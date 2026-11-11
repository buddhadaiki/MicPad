using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MicPad.Audio;

/// <summary>A sound fully decoded to 48 kHz interleaved stereo float.</summary>
public sealed class SoundClip
{
    public SoundClip(float[] samples) : this(samples, samples.Length / 2) { }

    /// <summary>
    /// <paramref name="samples"/> may be longer than the sound (decoding over-allocates and
    /// does not copy everything just to trim the tail); only the first <paramref name="frames"/> frames count.
    /// </summary>
    public SoundClip(float[] samples, long frames)
    {
        if (frames < 0 || frames * 2 > samples.LongLength) throw new ArgumentOutOfRangeException(nameof(frames));
        Samples = samples;
        Frames = frames;
    }

    /// <summary>Interleaved stereo; may have unused room after <see cref="Frames"/> frames.</summary>
    public float[] Samples { get; }
    public long Frames { get; }
    public TimeSpan Duration => TimeSpan.FromSeconds((double)Frames / SharedMemoryLayout.SampleRate);

    /// <summary>Memory held by the clip (the whole array, unused room included).</summary>
    public long Bytes => Samples.LongLength * sizeof(float);
}

/// <summary>Decodes audio files with Media Foundation and keeps recently used clips in memory.</summary>
public sealed class ClipDecoder
{
    private const long CacheLimitBytes = 192L * 1024 * 1024;

    /// <summary>Unused room at the end of a decoded clip above which the array is trimmed (~1 s).</summary>
    private const int MaxSlackSamples = SharedMemoryLayout.SampleRate * 2;

    private readonly object _sync = new();
    private readonly LinkedList<(string Key, SoundClip Clip)> _lru = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, SoundClip Clip)>> _index = new();
    private readonly Dictionary<string, PendingDecode> _pending = new();
    private long _cachedBytes;

    public static readonly string[] SupportedExtensions =
        { ".mp3", ".wav", ".m4a", ".aac", ".wma", ".flac", ".mp4", ".ogg", ".opus", ".aif", ".aiff" };

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public SoundClip GetOrDecode(string path, CancellationToken cancellationToken = default) =>
        GetOrDecodeAsync(path, cancellationToken).GetAwaiter().GetResult();

    /// <summary>
    /// Returns the cached clip, or decodes it on the thread pool. Requests for a file that
    /// is already being decoded share that decode. Cancelling stops waiting; the decode
    /// itself stops once every request waiting for it has been cancelled.
    /// </summary>
    public async Task<SoundClip> GetOrDecodeAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new FileInfo(path);
        string key = $"{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
        PendingDecode pending;
        lock (_sync)
        {
            if (_index.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Clip;
            }
            if (!_pending.TryGetValue(key, out pending!))
            {
                pending = new PendingDecode();
                var token = pending.Cancellation.Token;
                // With the token, a cancelled decode ends Canceled instead of Faulted.
                pending.Task = Task.Run(() => Decode(path, token), token);
                _pending[key] = pending;
                var started = pending;
                _ = pending.Task.ContinueWith(t => Finish(key, started, t), TaskScheduler.Default);
            }
            pending.Waiters++;
        }

        try
        {
            return await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (--pending.Waiters == 0 && !pending.Task.IsCompleted)
                {
                    // Nobody wants this sound any more: stop decoding it.
                    pending.Cancellation.Cancel();
                    if (_pending.TryGetValue(key, out var current) && current == pending) _pending.Remove(key);
                }
            }
        }
    }

    private void Finish(string key, PendingDecode pending, Task<SoundClip> task)
    {
        lock (_sync)
        {
            if (_pending.TryGetValue(key, out var current) && current == pending) _pending.Remove(key);
            pending.Cancellation.Dispose();
            // A failed decode whose requests were all cancelled has nobody left to observe
            // its exception, which would end up in UnobservedTaskException (crash.log).
            if (task.IsFaulted) _ = task.Exception;
            if (task.Status != TaskStatus.RanToCompletion || _index.ContainsKey(key)) return;

            var clip = task.Result;
            var node = _lru.AddFirst((key, clip));
            _index[key] = node;
            _cachedBytes += clip.Bytes;
            while (_cachedBytes > CacheLimitBytes && _lru.Count > 1)
            {
                var last = _lru.Last!;
                _lru.RemoveLast();
                _index.Remove(last.Value.Key);
                _cachedBytes -= last.Value.Clip.Bytes;
            }
        }
    }

    public static TimeSpan? ProbeDuration(string path)
    {
        try
        {
            using var reader = new MediaFoundationReader(path);
            return reader.TotalTime;
        }
        catch
        {
            return null;
        }
    }

    public static SoundClip Decode(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = new MediaFoundationReader(path);
        ISampleProvider source = reader.ToSampleProvider();
        source = source.WaveFormat.Channels switch
        {
            1 => new MonoToStereoSampleProvider(source),
            2 => source,
            _ => new StereoDownmixSampleProvider(source),
        };
        if (source.WaveFormat.SampleRate != SharedMemoryLayout.SampleRate)
            source = new WdlResamplingSampleProvider(source, SharedMemoryLayout.SampleRate);

        var chunk = new float[SharedMemoryLayout.SampleRate * 2];
        var samples = new float[Math.Max(chunk.Length, EstimateSamples(reader))];
        int count = 0;
        int read;
        while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count + read > samples.Length)
                Array.Resize(ref samples, Math.Max(samples.Length * 2, count + read));
            Array.Copy(chunk, 0, samples, count, read);
            count += read;
        }
        count -= count % 2;
        // Trimming copies the whole clip (twice the memory for a moment), so a little
        // unused room is kept; only a large over-allocation is worth giving back.
        if (samples.Length - count > MaxSlackSamples) Array.Resize(ref samples, count);
        return new SoundClip(samples, count / 2);
    }

    private static int EstimateSamples(WaveStream reader)
    {
        double seconds = reader.TotalTime.TotalSeconds;
        if (seconds <= 0 || seconds > 3600) return 0;
        return (int)(seconds * SharedMemoryLayout.SampleRate * 2) + 4096;
    }

    private sealed class PendingDecode
    {
        public readonly CancellationTokenSource Cancellation = new();
        public Task<SoundClip> Task = null!;
        public int Waiters;
    }
}

/// <summary>
/// Folds a multichannel source into stereo. 5.1 and 7.1 (FL, FR, C, LFE, SL, SR, ...) keep the
/// centre channel, where speech lives: L = FL + 0.707 C + 0.707 SL, R = FR + 0.707 C + 0.707 SR
/// (7.1 also adds its second surround pair, channels 6 and 7, at 0.707), scaled so a full-scale source cannot clip. LFE is
/// dropped. Other layouts keep their first two channels.
/// </summary>
internal sealed class StereoDownmixSampleProvider : ISampleProvider
{
    private const float Surround = 0.70710678f;
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly bool _surround;
    private readonly float _scale;
    private float[] _buffer = Array.Empty<float>();

    public StereoDownmixSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        _surround = _channels is 6 or 8;
        _scale = _channels switch
        {
            6 => 1f / (1f + 2 * Surround),
            8 => 1f / (1f + 3 * Surround),
            _ => 1f,
        };
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / 2;
        int needed = frames * _channels;
        if (_buffer.Length < needed) _buffer = new float[needed];
        int read = _source.Read(_buffer, 0, needed);
        int got = read / _channels;
        for (int i = 0; i < got; i++)
        {
            int s = i * _channels;
            float l = _buffer[s];
            float r = _buffer[s + 1];
            if (_surround)
            {
                float c = _buffer[s + 2] * Surround;
                l = (l + c + _buffer[s + 4] * Surround) * _scale;
                r = (r + c + _buffer[s + 5] * Surround) * _scale;
                if (_channels == 8)
                {
                    l += _buffer[s + 6] * Surround * _scale;
                    r += _buffer[s + 7] * Surround * _scale;
                }
            }
            buffer[offset + 2 * i] = l;
            buffer[offset + 2 * i + 1] = r;
        }
        return got * 2;
    }
}
