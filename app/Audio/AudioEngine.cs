using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MicPad.Audio;

/// <summary>
/// Plays sounds on two paths at once:
///  - microphone: mixed at 48 kHz by <see cref="MicRingWriter"/> into the shared ring
///    that the MicPad APO adds to the real microphone;
///  - headphones: mixed by a WASAPI output on the default playback device, together
///    with the optional "hear my mic" monitor.
/// Clicking a new sound interrupts the previous one (short fade, no clicks).
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private const int FadeFrames = 480; // 10 ms
    private const int MonitorMaxRetries = 6;

    private readonly ClipDecoder _decoder = new();
    private readonly MicRingWriter _writer;
    private readonly PhoneMixProvider _phoneMix;
    private readonly StereoFifo _monitorFifo = new(SharedMemoryLayout.SampleRate);
    private readonly MonitorReader _monitorReader;
    private readonly object _sync = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly DeviceNotifications _notifications;

    private volatile Voice[] _voices = Array.Empty<Voice>();

    // Play requests. A newer request (or a stop that concerns it) discards the one still
    // decoding. Lock order: _requestSync, then _sync.
    private readonly object _requestSync = new();
    private int _requestSeq;
    private string? _pendingKey;
    private CancellationTokenSource? _pendingCancel;

    private WasapiOut? _output;
    private volatile bool _outputRunning;
    private int _outputRestartPending;
    private bool _outputErrorReported;

    private RawMicCapture? _capture;
    private string? _monitorDeviceId;
    private int _monitorAttempts;
    private volatile bool _disposed;

    private volatile float _micGain = 0.7f;
    private volatile float _phoneGain = 0.5f;
    private volatile float _monitorGain = 0.8f;
    private volatile bool _monitorEnabled;
    private volatile bool _apoOnMonitoredMic;
    private volatile bool _apoInRawStreams;

    // The volume each path used in its last block (NaN before the first): a new volume is
    // reached along a ramp over the next block, never as a step in the waveform.
    private float _micGainUsed = float.NaN;
    private float _phoneGainUsed = float.NaN;

    public AudioEngine()
    {
        _writer = new MicRingWriter(RenderMic);
        _writer.Error += message => Error?.Invoke(message);
        _monitorReader = new MonitorReader(_monitorFifo);
        _phoneMix = new PhoneMixProvider(this);
        _notifications = new DeviceNotifications(this);
    }

    /// <summary>Raised (on a background thread) with a user-facing message.</summary>
    public event Action<string>? Error;

    /// <summary>
    /// Raised (on a background thread) when a microphone is plugged in, removed, enabled or
    /// disabled, and when the Windows default microphone changes.
    /// </summary>
    public event Action? CaptureDevicesChanged;

    public float MicGain { get => _micGain; set => _micGain = Math.Clamp(value, 0f, 2f); }
    public float PhoneGain { get => _phoneGain; set => _phoneGain = Math.Clamp(value, 0f, 2f); }
    public float MonitorGain { get => _monitorGain; set => _monitorGain = Math.Clamp(value, 0f, 2f); }
    public bool MonitorEnabled => _monitorEnabled;

    public string? MonitorError => _capture?.Error;

    /// <summary>Set by the UI while the APO is running on the monitored microphone.</summary>
    public bool ApoOnMonitoredMic { get => _apoOnMonitoredMic; set => _apoOnMonitoredMic = value; }

    /// <summary>
    /// Set by the UI while the APO runs there as an endpoint effect, which RAW streams go
    /// through as well (the mode effect of earlier versions was left out of them).
    /// </summary>
    public bool ApoInRawStreams { get => _apoInRawStreams; set => _apoInRawStreams = value; }

    /// <summary>
    /// True while the monitor is what brings the sounds to the headphones: the microphone it
    /// captures already has them mixed in by the APO. The headphone copy is muted meanwhile,
    /// or every sound would be heard twice.
    /// </summary>
    public bool MonitorCarriesSounds =>
        _capture is { Error: null } capture &&
        SoundsComeThroughMonitor(_monitorEnabled, capture.IsRaw, _apoOnMonitoredMic, _apoInRawStreams);

    /// <summary>
    /// The rule behind <see cref="MonitorCarriesSounds"/>. A RAW capture (what the monitor asks
    /// for) only has the sounds when the APO is an endpoint effect; a microphone that refused
    /// RAW gives a normal stream, which has them wherever the APO is.
    /// </summary>
    internal static bool SoundsComeThroughMonitor(bool monitorOn, bool captureIsRaw, bool apoOnMic, bool apoInRawStreams) =>
        monitorOn && apoOnMic && (!captureIsRaw || apoInRawStreams);

    public MicLinkStatus LinkStatus => _writer.GetStatus();

    public void Start()
    {
        RealtimeTuning.ConfigureProcess();
        _writer.Start();
        StartOutput();
        try
        {
            _enumerator.RegisterEndpointNotificationCallback(_notifications);
        }
        catch
        {
            // Device-change following is a convenience; playback works without it.
        }
    }

    // ---- Playback control ---------------------------------------------------------

    public async Task PlayAsync(string key, string path)
    {
        var cancel = new CancellationTokenSource();
        int request;
        lock (_requestSync)
        {
            request = ++_requestSeq;
            _pendingCancel?.Cancel(); // the previous click no longer matters
            _pendingCancel = cancel;
            _pendingKey = key;
        }
        try
        {
            SoundClip clip;
            try
            {
                clip = await Task.Run(() => _decoder.GetOrDecodeAsync(path, cancel.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return; // superseded or stopped while loading
            }
            catch (Exception ex)
            {
                if (!cancel.IsCancellationRequested)
                    Error?.Invoke($"Não consegui abrir \"{Path.GetFileName(path)}\": {ex.Message}");
                return;
            }

            lock (_requestSync)
            {
                if (request != _requestSeq || _disposed) return; // superseded
                lock (_sync)
                {
                    // The new sound waits for the interrupted ones to fade out, so the two never
                    // overlap at full volume (that could clip the microphone for a moment).
                    bool interrupting = false;
                    foreach (var v in _voices)
                    {
                        if (v.Mic.Done == 0 || v.Phone.Done == 0) interrupting = true;
                        v.StopRequested = true;
                    }
                    var list = new List<Voice>(_voices) { new Voice(key, clip, interrupting ? FadeFrames : 0) };
                    _voices = list.ToArray();
                }
            }
        }
        finally
        {
            lock (_requestSync)
            {
                if (_pendingCancel == cancel)
                {
                    _pendingCancel = null;
                    _pendingKey = null;
                }
            }
            cancel.Dispose();
        }
    }

    /// <summary>Stops the sound <paramref name="key"/>, and discards it if it is still loading. Other sounds being loaded are not affected.</summary>
    public void Stop(string key)
    {
        lock (_requestSync)
        {
            if (_pendingKey == key) CancelPendingLocked();
            foreach (var v in _voices)
                if (v.Key == key) v.StopRequested = true;
        }
    }

    public void StopAll()
    {
        lock (_requestSync)
        {
            CancelPendingLocked();
            foreach (var v in _voices) v.StopRequested = true;
        }
    }

    private void CancelPendingLocked()
    {
        _requestSeq++;
        _pendingCancel?.Cancel();
        _pendingKey = null;
    }

    /// <summary>Sounds currently audible with their progress (0..1). Also drops finished voices.</summary>
    public IReadOnlyList<(string Key, double Progress)> GetPlaying()
    {
        var result = new List<(string, double)>();
        var finished = new List<Voice>();
        foreach (var v in _voices)
        {
            bool micDone = Volatile.Read(ref v.Mic.Done) != 0;
            bool phoneDone = Volatile.Read(ref v.Phone.Done) != 0 || !_outputRunning;
            if (micDone && phoneDone)
            {
                finished.Add(v);
                continue;
            }
            if (v.StopRequested) continue;
            long pos = Math.Max(Volatile.Read(ref v.Mic.Pos), Volatile.Read(ref v.Phone.Pos));
            result.Add((v.Key, v.Clip.Frames == 0 ? 1.0 : Math.Min(1.0, (double)pos / v.Clip.Frames)));
        }
        if (finished.Count > 0)
        {
            lock (_sync)
            {
                _voices = _voices.Where(v => !finished.Contains(v)).ToArray();
            }
        }
        return result;
    }

    public Task<TimeSpan?> ProbeDurationAsync(string path) => Task.Run(() => ClipDecoder.ProbeDuration(path));

    // ---- Monitor ("ouvir meu mic") ------------------------------------------------

    public void SetMonitor(bool enabled, string? micDeviceId)
    {
        lock (_sync)
        {
            // A capture that stopped with an error (device invalidated when the audio service
            // restarts, headset reconnected) is replaced even when nothing else changed.
            bool current = enabled ? _capture is { Error: null } : _capture == null;
            if (enabled == _monitorEnabled && micDeviceId == _monitorDeviceId && current)
                return;
            _capture?.Dispose();
            _capture = null;
            _monitorFifo.Clear();
            _monitorEnabled = enabled;
            _monitorDeviceId = micDeviceId;
            _monitorAttempts = 0;
            if (!enabled || _disposed) return;
            StartCaptureLocked();
        }
    }

    private void StartCaptureLocked()
    {
        var capture = new RawMicCapture(_monitorDeviceId, (buffer, frames) => _monitorFifo.Write(buffer, frames));
        // Raised on the capture thread, which Dispose (called under _sync) waits for: taking
        // _sync there could stall both for the whole Join timeout. Handle it on the pool.
        capture.Failed += () => ThreadPool.QueueUserWorkItem(_ => OnCaptureFailed(capture));
        capture.Start();
        _capture = capture;
    }

    /// <summary>
    /// The capture thread ended with an error. While the monitor stays on, it is reopened a
    /// few times with growing delays. The user hears about it when the microphone could not
    /// be opened at all, or when the retries run out.
    /// </summary>
    private void OnCaptureFailed(RawMicCapture failed)
    {
        int attempt;
        lock (_sync)
        {
            if (_disposed || !_monitorEnabled || _capture != failed) return;
            if (failed.Delivered) _monitorAttempts = 0; // it was working: a fresh series
            attempt = ++_monitorAttempts;
        }
        if ((attempt == 1 && !failed.Delivered) || attempt > MonitorMaxRetries)
            Error?.Invoke(failed.Error ?? "Falha ao ouvir o microfone.");
        if (attempt > MonitorMaxRetries) return;

        var delay = TimeSpan.FromMilliseconds(Math.Min(500 * (1 << (attempt - 1)), 8000));
        _ = Task.Delay(delay).ContinueWith(_ =>
        {
            lock (_sync)
            {
                if (_disposed || !_monitorEnabled || _capture != failed) return;
                failed.Dispose();
                _capture = null;
                _monitorFifo.Clear();
                StartCaptureLocked();
            }
        }, TaskScheduler.Default);
    }

    // ---- Mixing -------------------------------------------------------------------

    private void RenderMic(float[] buffer, int frames)
    {
        Array.Clear(buffer, 0, frames * 2);
        float gain = _micGain;
        float from = float.IsNaN(_micGainUsed) ? gain : _micGainUsed;
        _micGainUsed = gain;
        foreach (var v in _voices) MixVoice(v, ref v.Mic, buffer, 0, frames, from, gain);
    }

    private void RenderPhone(float[] buffer, int offset, int frames)
    {
        Array.Clear(buffer, offset, frames * 2);
        bool monitor = _monitorEnabled;
        float gain = MonitorCarriesSounds ? 0f : _phoneGain;
        float from = float.IsNaN(_phoneGainUsed) ? gain : _phoneGainUsed;
        _phoneGainUsed = gain;
        foreach (var v in _voices) MixVoice(v, ref v.Phone, buffer, offset, frames, from, gain);

        if (monitor) _monitorReader.Mix(buffer, offset, frames, _monitorGain);

        int end = offset + frames * 2;
        for (int i = offset; i < end; i++)
        {
            float x = buffer[i];
            if (x > 1f) buffer[i] = 1f;
            else if (x < -1f) buffer[i] = -1f;
        }
    }

    /// <summary>Adds one voice to the block; the volume goes from <paramref name="gainFrom"/> to <paramref name="gainTo"/> across the block.</summary>
    private static void MixVoice(Voice v, ref PathState s, float[] dest, int offset, int frames, float gainFrom, float gainTo)
    {
        if (s.Done != 0) return;
        bool stopping = v.StopRequested;
        float gainStep = (gainTo - gainFrom) / frames;
        int skipped = 0;
        if (s.Delay > 0)
        {
            if (stopping)
            {
                Volatile.Write(ref s.Done, 1);
                return;
            }
            int wait = Math.Min(frames, s.Delay);
            s.Delay -= wait;
            offset += wait * 2;
            frames -= wait;
            skipped = wait;
            if (frames == 0) return;
        }
        float[] data = v.Clip.Samples;
        long total = v.Clip.Frames;
        long remaining = total - s.Pos;
        int n = (int)Math.Min(frames, Math.Max(0, remaining));
        if (stopping) n = Math.Min(n, s.Fade);

        long src = s.Pos * 2;
        for (int i = 0; i < n; i++)
        {
            float gain = gainStep == 0f ? gainTo : gainFrom + gainStep * (skipped + i + 1);
            float g = stopping ? gain * (s.Fade - i) / FadeFrames : gain;
            dest[offset + 2 * i] += data[src + 2 * i] * g;
            dest[offset + 2 * i + 1] += data[src + 2 * i + 1] * g;
        }
        Volatile.Write(ref s.Pos, s.Pos + n);
        if (stopping) s.Fade -= n;
        if (s.Pos >= total || (stopping && s.Fade <= 0)) Volatile.Write(ref s.Done, 1);
    }

    // ---- Headphone output ---------------------------------------------------------

    private void StartOutput()
    {
        lock (_sync)
        {
            if (_disposed) return;
            StopOutputLocked();
            try
            {
                var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
                output.Init(new SampleToWaveProvider(_phoneMix));
                output.PlaybackStopped += OnPlaybackStopped;
                AlignPhoneWithMic();
                output.Play();
                _output = output;
                _outputRunning = true;
                _outputErrorReported = false;
            }
            catch (Exception ex)
            {
                _outputRunning = false;
                // Without a playback device every retry fails the same way: say it once.
                if (!_outputErrorReported)
                {
                    _outputErrorReported = true;
                    Error?.Invoke($"Sem saída de áudio para o fone: {ex.Message}");
                }
                ScheduleOutputRestart(TimeSpan.FromSeconds(3));
            }
        }
    }

    /// <summary>
    /// The microphone copy of a sound follows the clock; the headphone copy only advances
    /// while the playback device pulls it. After the device was away (headset unplugged,
    /// default output changed, audio service restarted) every sound continues on the
    /// headphones from where the microphone is, so the user hears what the others hear.
    /// Called with no playback device running.
    /// </summary>
    internal void AlignPhoneWithMic()
    {
        foreach (var v in _voices)
        {
            v.Phone.Delay = v.Mic.Delay;
            v.Phone.Fade = v.Mic.Fade;
            Volatile.Write(ref v.Phone.Pos, Volatile.Read(ref v.Mic.Pos));
            Volatile.Write(ref v.Phone.Done, Volatile.Read(ref v.Mic.Done));
        }
    }

    private void StopOutputLocked()
    {
        if (_output == null) return;
        _output.PlaybackStopped -= OnPlaybackStopped;
        try
        {
            _output.Stop();
        }
        catch
        {
            // The device may already be gone.
        }
        _output.Dispose();
        _output = null;
        _outputRunning = false;
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        _outputRunning = false;
        if (!_disposed) ScheduleOutputRestart(TimeSpan.FromSeconds(1));
    }

    /// <summary>Schedules one reopening of the playback device; requests made while one is pending are merged into it.</summary>
    private void ScheduleOutputRestart(TimeSpan delay)
    {
        if (Interlocked.Exchange(ref _outputRestartPending, 1) == 1) return;
        _ = Task.Delay(delay).ContinueWith(_ =>
        {
            Volatile.Write(ref _outputRestartPending, 0);
            if (!_disposed) StartOutput();
        }, TaskScheduler.Default);
    }

    /// <summary>Re-opens playback and monitor devices (after the audio service restarts).</summary>
    public void RestartDevices()
    {
        StartOutput();
        lock (_sync)
        {
            // One locked section: a microphone chosen meanwhile by the UI (SetMonitor) is the
            // one reopened, never the id read before it.
            _capture?.Dispose();
            _capture = null;
            _monitorFifo.Clear();
            _monitorAttempts = 0;
            if (!_monitorEnabled || _disposed) return;
            StartCaptureLocked();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        StopAll();
        try
        {
            _enumerator.UnregisterEndpointNotificationCallback(_notifications);
        }
        catch
        {
            // ignore
        }
        _writer.Dispose();
        lock (_sync)
        {
            StopOutputLocked();
            _capture?.Dispose();
            _capture = null;
        }
        _enumerator.Dispose();
    }

    // ---- Types --------------------------------------------------------------------

    internal struct PathState
    {
        public long Pos;
        public int Fade;
        public int Delay;
        public int Done;
    }

    internal sealed class Voice
    {
        public Voice(string key, SoundClip clip, int delayFrames)
        {
            Key = key;
            Clip = clip;
            Mic.Fade = FadeFrames;
            Phone.Fade = FadeFrames;
            Mic.Delay = delayFrames;
            Phone.Delay = delayFrames;
        }

        public readonly string Key;
        public readonly SoundClip Clip;
        public PathState Mic;
        public PathState Phone;
        public volatile bool StopRequested;
    }

    private sealed class PhoneMixProvider : ISampleProvider
    {
        private readonly AudioEngine _engine;

        public PhoneMixProvider(AudioEngine engine) => _engine = engine;

        public WaveFormat WaveFormat { get; } =
            WaveFormat.CreateIeeeFloatWaveFormat(SharedMemoryLayout.SampleRate, SharedMemoryLayout.Channels);

        private float[] _scratch = Array.Empty<float>();

        public int Read(float[] buffer, int offset, int count)
        {
            // NAudio passes a byte[] reinterpreted as float[] (WaveBuffer). Array.Clear/Copy
            // on it count bytes instead of floats, so 3/4 of the buffer kept old audio and
            // the mix piled up into loud noise. Mix into our own array and copy by element.
            int frames = count / 2;
            if (_scratch.Length < frames * 2) _scratch = new float[frames * 2];
            _engine.RenderPhone(_scratch, 0, frames);
            for (int i = 0; i < frames * 2; i++) buffer[offset + i] = _scratch[i];
            for (int i = frames * 2; i < count; i++) buffer[offset + i] = 0f;
            return count;
        }
    }

    private sealed class DeviceNotifications : IMMNotificationClient
    {
        private readonly AudioEngine _engine;

        public DeviceNotifications(AudioEngine engine) => _engine = engine;

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            // Windows reports each role separately; Console and Multimedia change together.
            if (flow == DataFlow.Render && role == Role.Multimedia)
                _engine.ScheduleOutputRestart(TimeSpan.FromMilliseconds(300));
            else if (flow == DataFlow.Capture && role == Role.Console)
                _engine.CaptureDevicesChanged?.Invoke(); // the "Windows default" label follows it
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Changed(deviceId);
        public void OnDeviceAdded(string pwstrDeviceId) => Changed(pwstrDeviceId);
        public void OnDeviceRemoved(string deviceId) => Changed(deviceId);

        // Capture endpoint IDs start with {0.0.1.
        private void Changed(string deviceId)
        {
            if (deviceId.StartsWith("{0.0.1.", StringComparison.Ordinal)) _engine.CaptureDevicesChanged?.Invoke();
        }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
