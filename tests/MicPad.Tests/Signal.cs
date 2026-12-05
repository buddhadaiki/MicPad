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

    /// <summary>
    /// Writes a 16-bit big-endian AIFF (what Logic, GarageBand and older Macs export) with a sine
    /// of amplitude 0.5 on every channel. Written by hand: nothing in the app may help make it.
    /// </summary>
    public static void WriteAiffTone(string path, double freq, double seconds, int rate, int channels)
    {
        int frames = (int)(seconds * rate);
        int dataBytes = frames * channels * 2;
        using var w = new BinaryWriter(File.Create(path));
        void Be32(int v) { w.Write((byte)(v >> 24)); w.Write((byte)(v >> 16)); w.Write((byte)(v >> 8)); w.Write((byte)v); }
        void Be16(int v) { w.Write((byte)(v >> 8)); w.Write((byte)v); }
        w.Write("FORM"u8); Be32(4 + (8 + 18) + (8 + 8 + dataBytes)); w.Write("AIFF"u8);
        w.Write("COMM"u8); Be32(18); Be16(channels); Be32(frames); Be16(16);
        // Sample rate as an 80-bit IEEE extended: exponent (bias 16383), then a 64-bit mantissa
        // with the integer bit set.
        int top = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)rate);
        Be16(16383 + top);
        ulong mantissa = (ulong)rate << (63 - top);
        Be32((int)(mantissa >> 32)); Be32((int)mantissa);
        w.Write("SSND"u8); Be32(8 + dataBytes); Be32(0); Be32(0);
        for (int i = 0; i < frames; i++)
        {
            short v = (short)Math.Round(0.5 * short.MaxValue * Math.Sin(2 * Math.PI * freq * i / rate));
            for (int c = 0; c < channels; c++) Be16(v);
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
