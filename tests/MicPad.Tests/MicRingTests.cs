using System.IO;
using System.IO.MemoryMappedFiles;
using MicPad.Audio;
using static MicPad.Audio.SharedMemoryLayout;

namespace MicPad.Tests;

/// <summary>
/// The C# side of the shared ring, against a private Local\ section that plays the APO's
/// part (nothing reaches the real microphone): lead-in silence, ring contents equal to
/// clip x gain across the ring's wrap, and the heartbeat cleared on shutdown.
/// </summary>
internal static class MicRingTests
{
    public static async Task Run(Action<bool, string> check, string clipPath)
    {
        Console.WriteLine("[mic ring: what the APO would read]");
        string name = @"Local\MicPadTests_ring_" + Environment.ProcessId;
        string? previous = Environment.GetEnvironmentVariable(SectionNameEnv);
        Environment.SetEnvironmentVariable(SectionNameEnv, name);
        try
        {
            using var section = MemoryMappedFile.CreateNew(name, TotalBytes);
            using var view = section.CreateViewAccessor(0, TotalBytes);
            // A previous MicPad crashed: its last audio is still in the ring and its heartbeat looks fresh.
            for (int i = 0; i < RingFrames * Channels; i++) view.Write(RingOffset + i * 4L, 0.9f);
            view.Write(OffAppHeartbeat, Environment.TickCount64);
            view.Write(8, SampleRate);
            view.Write(12, Channels);
            view.Write(OffRingFrames, RingFrames);
            view.Write(20, RingOffset);
            view.Write(OffVersion, SharedMemoryLayout.Version);
            view.Write(OffMagic, Magic); // set last, like the APO

            var clip = ClipDecoder.Decode(clipPath);
            const float gain = 0.5f;
            var captured = new List<float>();
            long readFrame = 0;
            bool overrun = false;
            var buffer = new float[RingFrames * Channels];

            void Drain()
            {
                long w = view.ReadInt64(OffWriteFrame);
                long n = w - readFrame;
                if (n <= 0) return;
                if (n > RingFrames - 4096) overrun = true;
                for (long f = readFrame; f < w; f++)
                {
                    long idx = (f & RingMask) * 2;
                    captured.Add(view.ReadSingle(RingOffset + idx * 4));
                    captured.Add(view.ReadSingle(RingOffset + (idx + 1) * 4));
                }
                readFrame = w;
            }

            var engine = new AudioEngine { MicGain = gain, PhoneGain = 0f };
            try
            {
                engine.Start();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (view.ReadInt64(OffWriteFrame) < MicRingWriter.LeadInSilenceFrames && DateTime.UtcNow < deadline)
                    await Task.Delay(5);
                Drain();
                check(engine.LinkStatus.Connected, "writer connected to the test section");
                check(captured.Count >= MicRingWriter.LeadInSilenceFrames * 2 &&
                      captured.Take(MicRingWriter.LeadInSilenceFrames * 2).All(x => x == 0f),
                    "first 100 ms are silence (the previous session's audio is overwritten)");

                await engine.PlayAsync("tom", clipPath);
                var end = DateTime.UtcNow + clip.Duration + TimeSpan.FromMilliseconds(600);
                while (DateTime.UtcNow < end)
                {
                    Drain();
                    await Task.Delay(30);
                }
                Drain();
            }
            finally
            {
                engine.Dispose();
            }
            check(view.ReadInt64(OffAppHeartbeat) == 0, "heartbeat cleared on Dispose (the APO stops at once)");
            check(view.ReadSingle(48) == 0f, "reserved field at offset 48 (old micGain) never written");
            check(!overrun, "test kept up with the writer");

            long totalFrames = captured.Count / 2;
            check(totalFrames > RingFrames + clip.Frames / 2, $"ring wrapped around ({totalFrames} frames written, ring {RingFrames})");

            // Align: first non-zero frame of the clip against the first non-zero frame after the lead-in.
            int clipFirst = 0;
            while (clipFirst < clip.Frames && clip.Samples[2 * clipFirst] == 0f && clip.Samples[2 * clipFirst + 1] == 0f) clipFirst++;
            int ringFirst = MicRingWriter.LeadInSilenceFrames;
            while (ringFirst < totalFrames && captured[2 * ringFirst] == 0f && captured[2 * ringFirst + 1] == 0f) ringFirst++;
            long start = ringFirst - clipFirst;
            bool aligned = start >= 0 && start + clip.Frames <= totalFrames;
            check(aligned, "the whole clip is in the ring");
            if (!aligned) return;

            double err = 0, sig = 0;
            for (long i = 0; i < clip.Frames * 2; i++)
            {
                double e = clip.Samples[i] * gain;
                double d = captured[(int)(2 * start + i)] - e;
                err += d * d;
                sig += e * e;
            }
            double snr = 10 * Math.Log10(sig / Math.Max(err, 1e-30));
            check(snr > 100, $"ring holds clip x mic volume (SNR {snr:F0} dB)");
            bool silentAfter = true;
            for (long i = 2 * (start + clip.Frames); i < captured.Count; i++)
                if (captured[(int)i] != 0f) silentAfter = false;
            check(silentAfter, "silence after the clip");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SectionNameEnv, previous);
        }
    }
}
