using System.Diagnostics;

namespace MicPad.Audio;

/// <summary>
/// Reads the "hear my mic" FIFO on the headphone thread. The microphone and the headphones
/// run on different clocks, so the FIFO slowly fills or drains. Instead of cutting a chunk
/// or leaving a hole when that happens, the read speed follows the FIFO level: a small
/// proportional correction (at most ±0.5 %, inaudible) keeps it near
/// <see cref="TargetFrames"/>, the same scheme the APO uses on the shared ring.
/// Dropping audio is left for the extreme case (the headphones stalled for a while).
/// </summary>
internal sealed class MonitorReader
{
    public const int TargetFrames = 1440; // 30 ms
    public const int MaxFrames = 9600;    // 200 ms: beyond this, drop back to the target
    private const double MaxCorrection = 0.005;
    private const double LevelSmoothing = 0.02; // per callback (~10 ms): ~0.5 s time constant
    private static readonly double FramesPerTick = (double)SharedMemoryLayout.SampleRate / Stopwatch.Frequency;

    private readonly StereoFifo _fifo;
    private bool _primed;
    private double _level;

    public MonitorReader(StereoFifo fifo) => _fifo = fifo;

    /// <summary>Times the FIFO ran dry and playback had to wait for it to refill.</summary>
    public int Underruns { get; private set; }

    /// <summary>Times audio was dropped because the FIFO grew past <see cref="MaxFrames"/>.</summary>
    public int Drops { get; private set; }

    /// <summary>Read speed used in the last call (1 = same as the writer).</summary>
    public double LastStep { get; private set; } = 1.0;

    /// <summary>Adds up to <paramref name="frames"/> monitor frames times <paramref name="gain"/> into <paramref name="dest"/>.</summary>
    public void Mix(float[] dest, int offset, int frames, float gain) =>
        Mix(dest, offset, frames, gain, Stopwatch.GetTimestamp());

    /// <param name="now">Current time in <see cref="Stopwatch"/> ticks (the clock <see cref="StereoFifo.Write(float[], int, long)"/> uses).</param>
    public void Mix(float[] dest, int offset, int frames, float gain, long now)
    {
        int available = _fifo.Count;
        if (available > MaxFrames)
        {
            _fifo.Discard(available - TargetFrames);
            available = TargetFrames;
            _primed = false; // restart the level estimate from the new fill
            Drops++;
        }
        double level = _fifo.SmoothedCount(now, FramesPerTick);
        if (!_primed)
        {
            if (available < TargetFrames) return;
            _primed = true;
            _level = level;
        }

        _level += LevelSmoothing * (level - _level);
        double error = Math.Clamp((_level - TargetFrames) / TargetFrames, -1.0, 1.0);
        double step = 1.0 + MaxCorrection * error; // > 1: FIFO too full, read faster
        LastStep = step;

        int got = _fifo.MixIntoResampled(dest, offset, frames, gain, step);
        if (got < frames)
        {
            _primed = false; // wait until it refills to the target
            Underruns++;
        }
    }
}
