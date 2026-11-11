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
    private const int MonitorTargetFrames = 1440; // 30 ms
    private const int MonitorMaxFrames = 4800; // 100 ms

    private readonly ClipDecoder _decoder = new();
    private readonly MicRingWriter _writer;
    private readonly PhoneMixProvider _phoneMix;
    private readonly StereoFifo _monitorFifo = new(SharedMemoryLayout.SampleRate);
    private readonly object _sync = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly DeviceNotifications _notifications;

    private volatile Voice[] _voices = Array.Empty<Voice>();
    private int _requestSeq;
    private WasapiOut? _output;
    private volatile bool _outputRunning;
    private RawMicCapture? _capture;
    private string? _monitorDeviceId;
    private bool _disposed;

    private volatile float _micGain = 0.7f;
    private volatile float _phoneGain = 0.5f;
    private volatile float _monitorGain = 0.8f;
    private volatile bool _monitorEnabled;
    private volatile bool _monitorCarriesSounds;

    public AudioEngine()
    {
        _writer = new MicRingWriter(RenderMic);
        _phoneMix = new PhoneMixProvider(this);
        _notifications = new DeviceNotifications(this);
    }

    /// <summary>Raised (on a background thread) with a user-facing message.</summary>
    public event Action<string>? Error;

    /// <summary>Raised (on a background thread) when a microphone is plugged in, removed, enabled or disabled.</summary>
    public event Action? CaptureDevicesChanged;

    public float MicGain { get => _micGain; set => _micGain = Math.Clamp(value, 0f, 2f); }
    public float PhoneGain { get => _phoneGain; set => _phoneGain = Math.Clamp(value, 0f, 2f); }
    public float MonitorGain { get => _monitorGain; set => _monitorGain = Math.Clamp(value, 0f, 2f); }
    public bool MonitorEnabled => _monitorEnabled;

    /// <summary>False when the microphone refused RAW mode, so the monitor also carries the APO mix.</summary>
    public bool MonitorIsRaw => _capture is not { Error: null } || _capture.IsRaw;
    public string? MonitorError => _capture?.Error;

    /// <summary>
    /// Set by the UI when the APO is installed on the monitored microphone. Combined with a
    /// non-RAW monitor it means the sounds already come back through the monitor, so the
    /// headphone copy is muted to avoid hearing them twice.
    /// </summary>
    public bool ApoOnMonitoredMic { get => _monitorCarriesSounds; set => _monitorCarriesSounds = value; }

    public MicLinkStatus LinkStatus => _writer.GetStatus();

    public void Start()
    {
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
        int request = Interlocked.Increment(ref _requestSeq);
        SoundClip clip;
        try
        {
            clip = await Task.Run(() => _decoder.GetOrDecode(path)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Error?.Invoke($"Não consegui abrir \"{Path.GetFileName(path)}\": {ex.Message}");
            return;
        }
        if (request != Volatile.Read(ref _requestSeq) || _disposed) return; // superseded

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

    public void Stop(string key)
    {
        Interlocked.Increment(ref _requestSeq);
        foreach (var v in _voices)
            if (v.Key == key) v.StopRequested = true;
    }

    public void StopAll()
    {
        Interlocked.Increment(ref _requestSeq);
        foreach (var v in _voices) v.StopRequested = true;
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
            if (enabled == _monitorEnabled && micDeviceId == _monitorDeviceId && (_capture != null) == enabled)
                return;
            _capture?.Dispose();
            _capture = null;
            _monitorFifo.Clear();
            _monitorEnabled = enabled;
            _monitorDeviceId = micDeviceId;
            if (!enabled) return;

            var capture = new RawMicCapture(micDeviceId, (buffer, frames) => _monitorFifo.Write(buffer, frames));
            capture.Failed += () => Error?.Invoke(capture.Error ?? "Falha ao ouvir o microfone.");
            capture.Start();
            _capture = capture;
        }
    }

    // ---- Mixing -------------------------------------------------------------------

    private void RenderMic(float[] buffer, int frames)
    {
        Array.Clear(buffer, 0, frames * 2);
        float gain = _micGain;
        foreach (var v in _voices) MixVoice(v, ref v.Mic, buffer, 0, frames, gain);
    }

    private void RenderPhone(float[] buffer, int offset, int frames)
    {
        Array.Clear(buffer, offset, frames * 2);
        bool monitor = _monitorEnabled;
        bool soundsViaMonitor = monitor && _monitorCarriesSounds && _capture is { IsRaw: false };
        float gain = soundsViaMonitor ? 0f : _phoneGain;
        foreach (var v in _voices) MixVoice(v, ref v.Phone, buffer, offset, frames, gain);

        if (monitor) _phoneMix.MixMonitor(buffer, offset, frames);

        int end = offset + frames * 2;
        for (int i = offset; i < end; i++)
        {
            float x = buffer[i];
            if (x > 1f) buffer[i] = 1f;
            else if (x < -1f) buffer[i] = -1f;
        }
    }

    private static void MixVoice(Voice v, ref PathState s, float[] dest, int offset, int frames, float gain)
    {
        if (s.Done != 0) return;
        bool stopping = v.StopRequested;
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
                output.Play();
                _output = output;
                _outputRunning = true;
            }
            catch (Exception ex)
            {
                _outputRunning = false;
                Error?.Invoke($"Sem saída de áudio para o fone: {ex.Message}");
                ScheduleOutputRestart(TimeSpan.FromSeconds(3));
            }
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

    private void ScheduleOutputRestart(TimeSpan delay)
    {
        _ = Task.Delay(delay).ContinueWith(_ => { if (!_disposed) StartOutput(); }, TaskScheduler.Default);
    }

    /// <summary>Re-opens playback and monitor devices (after the audio service restarts).</summary>
    public void RestartDevices()
    {
        StartOutput();
        bool monitor;
        string? id;
        lock (_sync)
        {
            monitor = _monitorEnabled;
            id = _monitorDeviceId;
            _capture?.Dispose();
            _capture = null;
            _monitorEnabled = false;
        }
        if (monitor) SetMonitor(true, id);
    }

    public void Dispose()
    {
        _disposed = true;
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
        private bool _primed;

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

        public void MixMonitor(float[] buffer, int offset, int frames)
        {
            var fifo = _engine._monitorFifo;
            int available = fifo.Count;
            if (available > MonitorMaxFrames)
            {
                fifo.Discard(available - MonitorTargetFrames);
                available = MonitorTargetFrames;
            }
            if (!_primed && available >= MonitorTargetFrames / 2) _primed = true;
            if (!_primed) return;
            int got = fifo.MixInto(buffer, offset, frames, _engine._monitorGain);
            if (got < frames) _primed = false;
        }
    }

    private sealed class DeviceNotifications : IMMNotificationClient
    {
        private readonly AudioEngine _engine;

        public DeviceNotifications(AudioEngine engine) => _engine = engine;

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (role != Role.Multimedia) return;
            if (flow == DataFlow.Render)
                _engine.ScheduleOutputRestart(TimeSpan.FromMilliseconds(300));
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
