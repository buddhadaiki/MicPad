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

/// <summary>Decodes audio files (Media Foundation; AIFF with NAudio) and keeps recently used clips in memory.</summary>
public sealed class ClipDecoder
{
    private const long CacheLimitBytes = 192L * 1024 * 1024;

    /// <summary>Unused room at the end of a decoded clip above which the array is trimmed (~1 s).</summary>
    private const int MaxSlackSamples = SharedMemoryLayout.SampleRate * 2;

    private readonly long _cacheLimitBytes;
    private readonly object _sync = new();

    public ClipDecoder() : this(CacheLimitBytes) { }

    internal ClipDecoder(long cacheLimitBytes) => _cacheLimitBytes = cacheLimitBytes;
    private readonly LinkedList<(string Key, SoundClip Clip)> _lru = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, SoundClip Clip)>> _index = new();
    private readonly Dictionary<string, PendingDecode> _pending = new();
    private long _cachedBytes;

    /// <summary>
    /// What the import accepts: only formats that play. Media Foundation (desktop apps) has no
    /// source for AIFF, Ogg or Opus (0xC00D36C4, even with the Web Media Extensions installed);
    /// AIFF goes through NAudio's own reader, and Ogg/Opus stay out until a decoder comes with
    /// the app.
    /// </summary>
    public static readonly string[] SupportedExtensions =
        { ".mp3", ".wav", ".m4a", ".aac", ".wma", ".flac", ".mp4", ".aif", ".aiff" };

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Opens a file for reading: AIFF with NAudio's reader, everything else with Media Foundation.</summary>
    private static WaveStream OpenReader(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is ".aif" or ".aiff")
        {
            try
            {
                return new AiffFileReader(path);
            }
            catch (Exception) when (File.Exists(path))
            {
                // AIFF-C with compression and the like: Media Foundation's error is the clearer one.
            }
        }
        return new MediaFoundationReader(path);
    }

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
            // Larger than the whole cache (a song, a podcast): it plays, and its memory goes
            // back when it stops, instead of staying until another sound is decoded.
            if (clip.Bytes > _cacheLimitBytes) return;
            var node = _lru.AddFirst((key, clip));
            _index[key] = node;
            _cachedBytes += clip.Bytes;
            while (_cachedBytes > _cacheLimitBytes && _lru.Count > 1)
            {
                var last = _lru.Last!;
                _lru.RemoveLast();
                _index.Remove(last.Value.Key);
                _cachedBytes -= last.Value.Clip.Bytes;
            }
        }
    }

    /// <summary>
    /// Whether the file opens as audio; <paramref name="error"/> says why not. The import asks
    /// this before copying, so a file that cannot play never becomes a button.
    /// </summary>
    public static bool CanOpen(string path, out string? error)
    {
        try
        {
            using var reader = OpenReader(path);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static TimeSpan? ProbeDuration(string path)
    {
        try
        {
            using var reader = OpenReader(path);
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
        using var reader = OpenReader(path);
        ISampleProvider source = reader.ToSampleProvider();
        source = source.WaveFormat.Channels switch
        {
            1 => new MonoToStereoSampleProvider(source),
            2 => source,
            _ => new StereoDownmixSampleProvider(source),
        };
        if (source.WaveFormat.SampleRate != SharedMemoryLayout.SampleRate)
            source = new WdlResamplingSampleProvider(source, SharedMemoryLayout.SampleRate);

        var (samples, count) = ReadAll(source, EstimateSamples(reader), cancellationToken);
        return new SoundClip(samples, count / 2);
    }

    /// <summary>
    /// Reads the whole source into one array sized from <paramref name="estimate"/>; returns the
    /// array and how many samples (a whole number of stereo frames) it holds.
    /// </summary>
    internal static (float[] Samples, int Count) ReadAll(ISampleProvider source, int estimate, CancellationToken cancellationToken)
    {
        // The estimate comes from the reported duration, which can be short. What does not fit
        // goes into 1 s blocks, joined once at the end into an array of the exact size: at
        // most about 2x the clip at the peak. (Doubling the array and trimming it afterwards
        // reached ~3.7x with a duration reported 10% short.)
        int blockSize = SharedMemoryLayout.SampleRate * 2;
        var samples = new float[Math.Max(blockSize, estimate)];
        int count = 0;
        List<float[]>? overflow = null;
        float[]? block = null;
        int inBlock = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read;
            if (overflow == null)
            {
                read = source.Read(samples, count, Math.Min(blockSize, samples.Length - count));
                if (read <= 0) break;
                count += read;
                if (count == samples.Length) overflow = new List<float[]>();
                continue;
            }
            if (block == null || inBlock == block.Length)
            {
                block = new float[blockSize];
                overflow.Add(block);
                inBlock = 0;
            }
            read = source.Read(block, inBlock, block.Length - inBlock);
            if (read <= 0) break;
            inBlock += read;
        }

        if (overflow is { Count: > 0 })
        {
            long total = (long)count + (long)(overflow.Count - 1) * blockSize + inBlock;
            if (total > Array.MaxLength) throw new InvalidOperationException("Áudio longo demais para tocar.");
            var all = new float[total];
            Array.Copy(samples, all, count);
            samples = Array.Empty<float>(); // the estimate-sized array can go before the blocks are copied
            int at = count;
            for (int i = 0; i < overflow.Count; i++)
            {
                int n = i == overflow.Count - 1 ? inBlock : blockSize;
                Array.Copy(overflow[i], 0, all, at, n);
                at += n;
                overflow[i] = null!;
            }
            samples = all;
            count = at;
        }
        count -= count % 2;
        // Trimming copies the whole clip (twice the memory for a moment), so a little unused
        // room is kept; only a large over-allocation (a duration reported long) is given back.
        if (samples.Length - count > MaxSlackSamples) Array.Resize(ref samples, count);
        return (samples, count);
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
