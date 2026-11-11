using MicPad.Audio;

namespace MicPad.Tests;

/// <summary>
/// "Ouvir meu mic" with the microphone and the headphones on different clocks: one minute of
/// simulated audio must come out as one continuous sine, without cuts or holes.
/// </summary>
internal static class MonitorDriftTests
{
    private const int Rate = 48000;
    private const int Packet = 480;     // 10 ms, both sides
    private const double Freq = 440;
    private const float Amplitude = 0.5f;

    public static void Run(Action<bool, string> check)
    {
        foreach (double ppm in new[] { 500.0, -500.0, 0.0 })
        {
            Console.WriteLine($"[monitor: microphone clock {ppm:+0;-0;0} ppm against the headphones, 60 s]");
            Simulate(check, ppm, seconds: 60);
        }
    }

    private static long Ticks(double seconds) => (long)(seconds * System.Diagnostics.Stopwatch.Frequency);

    private static void Simulate(Action<bool, string> check, double ppm, int seconds)
    {
        var fifo = new StereoFifo(Rate);
        var reader = new MonitorReader(fifo);
        var random = new Random(1234);
        double drift = ppm * 1e-6;

        var packet = new float[Packet * 2];
        var block = new float[Packet * 2];
        var output = new float[seconds * Rate];
        long micFrame = 0;
        int outFrame = 0;
        double micTime = 0.0017;   // the two clocks start out of phase
        double outTime = 0.0;
        int maxLevel = 0, minLevel = int.MaxValue;
        double minStep = double.MaxValue, maxStep = double.MinValue;

        while (outFrame + Packet <= output.Length)
        {
            // Output callbacks arrive with up to ±2 ms of scheduling jitter.
            double outDue = outTime + (random.NextDouble() - 0.5) * 0.004;
            if (micTime <= outDue)
            {
                for (int i = 0; i < Packet; i++)
                {
                    float v = Amplitude * (float)Math.Sin(2 * Math.PI * Freq * (micFrame + i) / Rate);
                    packet[2 * i] = v;
                    packet[2 * i + 1] = v;
                }
                fifo.Write(packet, Packet, Ticks(micTime));
                micFrame += Packet;
                micTime += Packet / (Rate * (1 + drift));
            }
            else
            {
                Array.Clear(block);
                reader.Mix(block, 0, Packet, 1f, Ticks(outDue));
                for (int i = 0; i < Packet; i++) output[outFrame + i] = block[2 * i];
                outFrame += Packet;
                outTime += (double)Packet / Rate;
                if (outFrame > 5 * Rate)
                {
                    maxLevel = Math.Max(maxLevel, fifo.Count);
                    minLevel = Math.Min(minLevel, fifo.Count);
                }
                if (outFrame > 20 * Rate) // settled (the controller's time constant is ~6 s)
                {
                    minStep = Math.Min(minStep, reader.LastStep);
                    maxStep = Math.Max(maxStep, reader.LastStep);
                }
            }
        }

        // After the first two seconds (priming), the output must be a continuous sine: no
        // sample-to-sample step larger than the steepest slope of the sine itself (a cut or
        // a hole jumps by up to the full amplitude), and no run of silence.
        int start = 2 * Rate;
        double maxSlope = Amplitude * 2 * Math.PI * Freq / Rate * 1.01; // + room for the ±0.5 % speed change
        double worstStep = 0;
        int longestZeroRun = 0, run = 0;
        for (int i = start; i < output.Length; i++)
        {
            worstStep = Math.Max(worstStep, Math.Abs(output[i] - output[i - 1]));
            run = output[i] == 0 ? run + 1 : 0;
            longestZeroRun = Math.Max(longestZeroRun, run);
        }
        check(reader.Underruns == 0 && reader.Drops == 0, $"no hole and no cut ({reader.Underruns} underruns, {reader.Drops} drops)");
        check(worstStep <= maxSlope, $"continuous: largest step {worstStep:F4} <= {maxSlope:F4}");
        check(longestZeroRun <= 1, "no silent gap");
        check(Math.Abs(reader.LastStep - (1 + drift)) < 2e-4, $"read speed follows the clocks ({(reader.LastStep - 1) * 1e6:F0} ppm)");
        check(maxStep - minStep < 2e-4,
            $"read speed steady after settling ({(minStep - 1) * 1e6:F0}..{(maxStep - 1) * 1e6:F0} ppm, no audible wobble)");
        check(minLevel > 0 && maxLevel < MonitorReader.TargetFrames * 3,
            $"FIFO stays near the target ({minLevel}..{maxLevel} frames, target {MonitorReader.TargetFrames})");

        // The tone keeps its amplitude; its pitch moves only by the clock difference itself.
        double amp = Signal.Goertzel(output, output.Length - Rate, Rate, Freq * (1 + drift), Rate);
        check(Math.Abs(amp - Amplitude) < 0.01, $"tone intact at the end (amplitude {amp:F4})");
    }
}
