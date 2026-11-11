using System.IO;
using NAudio.Wave;

namespace MicPad.Tests;

/// <summary>Test signals and measurements.</summary>
internal static class Signal
{
    /// <summary>Writes a 16-bit WAV with a sine of amplitude 0.5 on every channel.</summary>
    public static void WriteTone(string path, double freq, double seconds, int rate, int channels)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, channels));
        int frames = (int)(seconds * rate);
        for (int i = 0; i < frames; i++)
        {
            float v = 0.5f * (float)Math.Sin(2 * Math.PI * freq * i / rate);
            for (int c = 0; c < channels; c++) writer.WriteSample(v);
        }
    }

    /// <summary>Amplitude of the sine at <paramref name="freq"/> in x[start..start+n).</summary>
    public static double Goertzel(IReadOnlyList<float> x, int start, int n, double freq, int rate)
    {
        double w = 2 * Math.PI * freq / rate, c = 2 * Math.Cos(w), s1 = 0, s2 = 0;
        for (int i = 0; i < n; i++)
        {
            double s0 = x[start + i] + c * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        double power = s1 * s1 + s2 * s2 - c * s1 * s2;
        return Math.Sqrt(Math.Max(power, 0)) * 2 / n;
    }

    /// <summary>Reads a private field (the tests look inside the engine without widening its API).</summary>
    public static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(owner)!;
}
