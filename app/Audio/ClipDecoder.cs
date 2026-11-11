using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MicPad.Audio;

/// <summary>A sound fully decoded to 48 kHz interleaved stereo float.</summary>
public sealed class SoundClip
{
    public SoundClip(float[] samples) => Samples = samples;

    public float[] Samples { get; }
    public long Frames => Samples.Length / 2;
    public TimeSpan Duration => TimeSpan.FromSeconds((double)Frames / SharedMemoryLayout.SampleRate);
    public long Bytes => Samples.LongLength * sizeof(float);
}

/// <summary>Decodes audio files with Media Foundation and keeps recently used clips in memory.</summary>
public sealed class ClipDecoder
{
    private const long CacheLimitBytes = 512L * 1024 * 1024;
    private readonly object _sync = new();
    private readonly LinkedList<(string Key, SoundClip Clip)> _lru = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, SoundClip Clip)>> _index = new();
    private long _cachedBytes;

    public static readonly string[] SupportedExtensions =
        { ".mp3", ".wav", ".m4a", ".aac", ".wma", ".flac", ".mp4", ".ogg", ".opus", ".aif", ".aiff" };

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public SoundClip GetOrDecode(string path)
    {
        var info = new FileInfo(path);
        string key = $"{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
        lock (_sync)
        {
            if (_index.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Clip;
            }
        }

        SoundClip clip = Decode(path);

        lock (_sync)
        {
            if (!_index.ContainsKey(key))
            {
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
        return clip;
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

    public static SoundClip Decode(string path)
    {
        using var reader = new MediaFoundationReader(path);
        ISampleProvider source = reader.ToSampleProvider();
        source = source.WaveFormat.Channels switch
        {
            1 => new MonoToStereoSampleProvider(source),
            2 => source,
            _ => new FirstTwoChannelsSampleProvider(source),
        };
        if (source.WaveFormat.SampleRate != SharedMemoryLayout.SampleRate)
            source = new WdlResamplingSampleProvider(source, SharedMemoryLayout.SampleRate);

        var chunk = new float[SharedMemoryLayout.SampleRate * 2];
        var samples = new float[Math.Max(chunk.Length, EstimateSamples(reader))];
        int count = 0;
        int read;
        while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (count + read > samples.Length)
                Array.Resize(ref samples, Math.Max(samples.Length * 2, count + read));
            Array.Copy(chunk, 0, samples, count, read);
            count += read;
        }
        count -= count % 2;
        Array.Resize(ref samples, count);
        return new SoundClip(samples);
    }

    private static int EstimateSamples(WaveStream reader)
    {
        double seconds = reader.TotalTime.TotalSeconds;
        if (seconds <= 0 || seconds > 3600) return 0;
        return (int)(seconds * SharedMemoryLayout.SampleRate * 2) + 4096;
    }

    /// <summary>Keeps the front left/right channels of a multichannel source.</summary>
    private sealed class FirstTwoChannelsSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _buffer = Array.Empty<float>();

        public FirstTwoChannelsSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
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
                buffer[offset + 2 * i] = _buffer[i * _channels];
                buffer[offset + 2 * i + 1] = _buffer[i * _channels + 1];
            }
            return got * 2;
        }
    }
}
