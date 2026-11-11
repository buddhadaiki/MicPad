using System.Diagnostics;

namespace MicPad.Audio;

/// <summary>Thread-safe FIFO of interleaved stereo frames used for the mic monitor.</summary>
internal sealed class StereoFifo
{
    private readonly object _sync = new();
    private readonly float[] _data;
    private readonly int _capacityFrames;
    private int _readFrame;
    private int _countFrames;
    private double _frac; // fractional read position past _readFrame (MixIntoResampled)
    private long _lastWriteTime;
    private int _lastWriteFrames;

    public StereoFifo(int capacityFrames)
    {
        _capacityFrames = capacityFrames;
        _data = new float[capacityFrames * 2];
    }

    public int Count
    {
        get { lock (_sync) return _countFrames; }
    }

    public void Write(float[] source, int frames) => Write(source, frames, Stopwatch.GetTimestamp());

    /// <param name="timestamp">When the frames arrived, in <see cref="Stopwatch"/> ticks (see <see cref="SmoothedCount"/>).</param>
    public void Write(float[] source, int frames, long timestamp)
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
            if (frames > 0)
            {
                _lastWriteTime = timestamp;
                _lastWriteFrames = frames;
            }
        }
    }

    /// <summary>
    /// The fill level as if the writer delivered its audio continuously instead of in packets:
    /// the count plus what has "accrued" since the last packet, minus half a packet. Sampled at
    /// arbitrary times, <see cref="Count"/> jumps by a whole packet depending on whether a
    /// packet just arrived; this does not, so a rate controller can follow it without wobbling.
    /// </summary>
    public double SmoothedCount(long now, double framesPerTick)
    {
        lock (_sync)
        {
            if (_lastWriteFrames == 0) return _countFrames;
            double accrued = Math.Clamp((now - _lastWriteTime) * framesPerTick, 0, _lastWriteFrames);
            return _countFrames - _frac + accrued - _lastWriteFrames * 0.5;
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

    /// <summary>
    /// Like <see cref="MixInto"/>, but reads with a fractional cursor that advances
    /// <paramref name="step"/> frames per output frame (linear interpolation), so the reader
    /// can run slightly faster or slower than the writer. Stops early when fewer than two
    /// frames are buffered and returns the number of frames produced.
    /// </summary>
    public int MixIntoResampled(float[] dest, int offset, int frames, float gain, double step)
    {
        lock (_sync)
        {
            int produced = 0;
            while (produced < frames && _countFrames >= 2)
            {
                int r0 = _readFrame;
                int r1 = r0 + 1 == _capacityFrames ? 0 : r0 + 1;
                float t = (float)_frac;
                float l0 = _data[2 * r0], rr0 = _data[2 * r0 + 1];
                float l = l0 + (_data[2 * r1] - l0) * t;
                float r = rr0 + (_data[2 * r1 + 1] - rr0) * t;
                int d = offset + 2 * produced;
                dest[d] += l * gain;
                dest[d + 1] += r * gain;
                produced++;

                _frac += step;
                int advance = (int)_frac;
                if (advance > 0)
                {
                    _frac -= advance;
                    advance = Math.Min(advance, _countFrames);
                    _readFrame = (_readFrame + advance) % _capacityFrames;
                    _countFrames -= advance;
                }
            }
            return produced;
        }
    }

    public void Discard(int frames)
    {
        lock (_sync)
        {
            int n = Math.Min(frames, _countFrames);
            _readFrame = (_readFrame + n) % _capacityFrames;
            _countFrames -= n;
            _frac = 0;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _readFrame = 0;
            _countFrames = 0;
            _frac = 0;
            _lastWriteFrames = 0;
        }
    }
}
