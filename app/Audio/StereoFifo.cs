namespace MicPad.Audio;

/// <summary>Thread-safe FIFO of interleaved stereo frames used for the mic monitor.</summary>
internal sealed class StereoFifo
{
    private readonly object _sync = new();
    private readonly float[] _data;
    private readonly int _capacityFrames;
    private int _readFrame;
    private int _countFrames;

    public StereoFifo(int capacityFrames)
    {
        _capacityFrames = capacityFrames;
        _data = new float[capacityFrames * 2];
    }

    public int Count
    {
        get { lock (_sync) return _countFrames; }
    }

    public void Write(float[] source, int frames)
    {
        lock (_sync)
        {
            for (int i = 0; i < frames; i++)
            {
                if (_countFrames == _capacityFrames)
                {
                    _readFrame = (_readFrame + 1) % _capacityFrames; // drop oldest
                    _countFrames--;
                }
                int w = (_readFrame + _countFrames) % _capacityFrames;
                _data[2 * w] = source[2 * i];
                _data[2 * w + 1] = source[2 * i + 1];
                _countFrames++;
            }
        }
    }

    /// <summary>Adds up to <paramref name="frames"/> frames times <paramref name="gain"/> into the destination.</summary>
    public int MixInto(float[] dest, int offset, int frames, float gain)
    {
        lock (_sync)
        {
            int n = Math.Min(frames, _countFrames);
            for (int i = 0; i < n; i++)
            {
                int r = (_readFrame + i) % _capacityFrames;
                dest[offset + 2 * i] += _data[2 * r] * gain;
                dest[offset + 2 * i + 1] += _data[2 * r + 1] * gain;
            }
            _readFrame = (_readFrame + n) % _capacityFrames;
            _countFrames -= n;
            return n;
        }
    }

    public void Discard(int frames)
    {
        lock (_sync)
        {
            int n = Math.Min(frames, _countFrames);
            _readFrame = (_readFrame + n) % _capacityFrames;
            _countFrames -= n;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _readFrame = 0;
            _countFrames = 0;
        }
    }
}
