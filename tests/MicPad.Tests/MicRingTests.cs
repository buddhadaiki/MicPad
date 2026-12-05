using System.IO;
using System.IO.MemoryMappedFiles;
using MicPad.Audio;
using static MicPad.Audio.SharedMemoryLayout;

namespace MicPad.Tests;

/// <summary>
/// The C# side of the shared ring, against a private Local\ section that plays the APO's
/// part (nothing reaches the real microphone): lead-in silence, ring contents equal to
/// clip x gain across the ring's wrap, the heartbeat cleared on shutdown, a section that
/// appears while a sound is playing, and one writer per section.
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
            InitializeHeader(view);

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
                // Past the lead-in and the fade-in that follows it: the clip must start at full level.
                int settled = MicRingWriter.LeadInSilenceFrames + MicRingWriter.FadeInFrames;
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (view.ReadInt64(OffWriteFrame) < settled && DateTime.UtcNow < deadline)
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

        await SectionAppearsMidSound(check, clipPath);
        await OneWriterPerSection(check);
        StallInsideRender(check);
        FrameClock(check);
    }

    /// <summary>
    /// The writer thread stops inside a render call (a page fault in a clip, a GC) for longer
    /// than the APO waits for the app. What it appends when it comes back is audio from before
    /// the stop: a fresh heartbeat on top of that makes the APO start ~40 ms back, in audio that
    /// was already heard. The heartbeat must only come back after the lead-in silence.
    /// </summary>
    private static void StallInsideRender(Action<bool, string> check)
    {
        Console.WriteLine("[mic ring: the writer thread stalls inside a render call]");
        string name = @"Local\MicPadTests_stall_" + Environment.ProcessId;
        string? previous = Environment.GetEnvironmentVariable(SectionNameEnv);
        Environment.SetEnvironmentVariable(SectionNameEnv, name);
        try
        {
            using var section = MemoryMappedFile.CreateNew(name, TotalBytes);
            using var view = section.CreateViewAccessor(0, TotalBytes);
            InitializeHeader(view);
            long stalledAt = -1;
            bool resumed = false;
            int calls = 0;
            using var writer = new MicRingWriter((buffer, frames) =>
            {
                Array.Fill(buffer, 0.25f, 0, frames * Channels);
                if (++calls != 200) return;
                Volatile.Write(ref stalledAt, view.ReadInt64(OffWriteFrame));
                Thread.Sleep(700);
                Volatile.Write(ref resumed, true);
            });
            writer.Start();

            bool freshOverOldAudio = false;
            long seen = -1;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 4000 && (seen < 0 || watch.ElapsedMilliseconds < seen + 400))
            {
                if (Volatile.Read(ref resumed))
                {
                    if (seen < 0) seen = watch.ElapsedMilliseconds;
                    long heartbeat = view.ReadInt64(OffAppHeartbeat);
                    long written = view.ReadInt64(OffWriteFrame);
                    bool fresh = heartbeat != 0 && Environment.TickCount64 - heartbeat < 100;
                    if (fresh && written < Volatile.Read(ref stalledAt) + MicRingWriter.LeadInSilenceFrames)
                        freshOverOldAudio = true;
                }
                Thread.SpinWait(50);
            }
            long age = Environment.TickCount64 - view.ReadInt64(OffAppHeartbeat);
            check(seen >= 0 && !freshOverOldAudio, "no fresh heartbeat until the lead-in silence is in the ring");
            check(age < 100 && view.ReadInt64(OffWriteFrame) > Volatile.Read(ref stalledAt) + MicRingWriter.LeadInSilenceFrames,
                $"the writer carries on afterwards (heartbeat {age} ms old)");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SectionNameEnv, previous);
        }
    }

    /// <summary>The writer's clock in frames: ticks x 48000 overflows 64 bits after ~222 days of uptime.</summary>
    private static void FrameClock(Action<bool, string> check)
    {
        Console.WriteLine("[mic ring: frame clock]");
        const long frequency = 10_000_000;
        check(MicRingWriter.FramesAt(frequency * 3 + frequency / 2, frequency) == 3 * SampleRate + SampleRate / 2,
            "3.5 s is 168000 frames");
        long year = 365L * 24 * 3600;
        check(MicRingWriter.FramesAt(year * frequency, frequency) == year * SampleRate,
            $"a year of uptime is {year * SampleRate} frames ({MicRingWriter.FramesAt(year * frequency, frequency)})");
    }

    /// <summary>What the APO does when it creates the section: the header, magic last.</summary>
    private static void InitializeHeader(MemoryMappedViewAccessor view)
    {
        view.Write(8, SampleRate);
        view.Write(12, Channels);
        view.Write(OffRingFrames, RingFrames);
        view.Write(20, RingOffset);
        view.Write(OffVersion, SharedMemoryLayout.Version);
        view.Write(OffMagic, Magic);
    }

    /// <summary>
    /// The app is open with a sound playing and only then a program opens the microphone (the
    /// APO creates the section): the sound must reach the ring soon, and come in as a ramp. The
    /// APO spends its own fade-in on the lead-in silence, so a sound entering at its
    /// instantaneous value is a click in the microphone.
    /// </summary>
    private static async Task SectionAppearsMidSound(Action<bool, string> check, string clipPath)
    {
        Console.WriteLine("[mic ring: the section appears while a sound is playing]");
        string name = @"Local\MicPadTests_late_" + Environment.ProcessId;
        string? previous = Environment.GetEnvironmentVariable(SectionNameEnv);
        Environment.SetEnvironmentVariable(SectionNameEnv, name);
        try
        {
            var engine = new AudioEngine { MicGain = 1f, PhoneGain = 0f };
            try
            {
                engine.Start();
                await engine.PlayAsync("tom", clipPath); // 880 Hz, amplitude 0.5, 1.5 s
                await Task.Delay(150);
                check(!engine.LinkStatus.Connected, "no section yet: not connected");

                using var section = MemoryMappedFile.CreateNew(name, TotalBytes);
                using var view = section.CreateViewAccessor(0, TotalBytes);
                InitializeHeader(view);
                var appeared = System.Diagnostics.Stopwatch.StartNew();
                while (!engine.LinkStatus.Connected && appeared.ElapsedMilliseconds < 3000) await Task.Delay(2);
                long waited = appeared.ElapsedMilliseconds;
                check(engine.LinkStatus.Connected && waited < 400, $"connected {waited} ms after the section appeared");

                await Task.Delay(250);
                long written = view.ReadInt64(OffWriteFrame);
                var left = new float[written];
                for (long f = 0; f < written; f++) left[f] = view.ReadSingle(RingOffset + (f & RingMask) * 2 * 4);

                int first = MicRingWriter.LeadInSilenceFrames;
                check(written > first && left.Take(first).All(x => x == 0f), "lead-in silence first");
                while (first < written && left[first] == 0f) first++;
                int ramp = MicRingWriter.FadeInFrames;
                bool enough = first + ramp + 960 <= written;
                check(enough, "the sound is in the ring after the lead-in");
                if (!enough) return;

                int worst = -1;
                for (int k = 0; k < ramp && worst < 0; k++)
                    if (Math.Abs(left[first + k]) > 0.5f * (k + 2) / ramp + 1e-4f) worst = k;
                check(worst < 0, worst < 0 ? "the sound comes in as a ramp (no click)"
                    : $"the sound comes in as a ramp (frame {worst} after the silence is {left[first + worst]:F3})");
                float peak = 0f;
                for (int k = ramp; k < ramp + 960; k++) peak = Math.Max(peak, Math.Abs(left[first + k]));
                check(peak > 0.45f, $"full level after the ramp (peak {peak:F3})");
            }
            finally
            {
                engine.Dispose();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(SectionNameEnv, previous);
        }
    }

    /// <summary>
    /// The section is one per machine and the single-instance lock is one per Windows session:
    /// a MicPad in another session is a second writer. Two writers interleave their blocks in
    /// the ring (choppy audio for everybody), so only one may write: the one named in the header.
    /// </summary>
    private static async Task OneWriterPerSection(Action<bool, string> check)
    {
        Console.WriteLine("[mic ring: another MicPad is already writing]");
        string name = @"Local\MicPadTests_owner_" + Environment.ProcessId;
        string? previous = Environment.GetEnvironmentVariable(SectionNameEnv);
        Environment.SetEnvironmentVariable(SectionNameEnv, name);
        const int other = 0x7FFF_FFF0; // no real process has this id
        try
        {
            using var section = MemoryMappedFile.CreateNew(name, TotalBytes);
            using var view = section.CreateViewAccessor(0, TotalBytes);
            InitializeHeader(view);
            view.Write(OffAppProcessId, other);
            view.Write(OffAppHeartbeat, Environment.TickCount64);
            bool otherAlive = true;
            var otherWriter = Task.Run(async () =>
            {
                while (Volatile.Read(ref otherAlive))
                {
                    view.Write(OffAppHeartbeat, Environment.TickCount64);
                    await Task.Delay(20);
                }
            });

            var engine = new AudioEngine { MicGain = 1f, PhoneGain = 0f };
            try
            {
                engine.Start();
                await Task.Delay(700);
                var status = engine.LinkStatus;
                check(view.ReadInt64(OffWriteFrame) == 0 && view.ReadInt32(OffAppProcessId) == other,
                    $"nothing written while the other MicPad is alive (writeFrame {view.ReadInt64(OffWriteFrame)})");
                check(!status.Connected && status.OtherWriter, "status says another MicPad has the microphone");

                Volatile.Write(ref otherAlive, false); // the other MicPad is gone: its heartbeat goes stale
                await otherWriter;
                var deadline = DateTime.UtcNow.AddSeconds(4);
                while (view.ReadInt64(OffWriteFrame) == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
                status = engine.LinkStatus;
                check(view.ReadInt64(OffWriteFrame) > 0 && view.ReadInt32(OffAppProcessId) == Environment.ProcessId,
                    "takes the section over once the other heartbeat is stale");
                check(status.Connected && !status.OtherWriter, "status back to connected");

                // A MicPad that started writing regardless (an older version in another session).
                view.Write(OffAppProcessId, other);
                await Task.Delay(100);
                long frozen = view.ReadInt64(OffWriteFrame);
                long heartbeat = Environment.TickCount64;
                view.Write(OffAppHeartbeat, heartbeat);
                await Task.Delay(200);
                check(view.ReadInt64(OffWriteFrame) == frozen && view.ReadInt64(OffAppHeartbeat) == heartbeat,
                    "steps aside when the header names another writer");
                check(engine.LinkStatus.OtherWriter, "status says so");
            }
            finally
            {
                Volatile.Write(ref otherAlive, false);
                engine.Dispose();
            }
            check(view.ReadInt32(OffAppProcessId) == other, "leaving does not clear another writer's claim");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SectionNameEnv, previous);
        }
    }
}
