using System.IO;
using System.Collections;
using MicPad.Audio;
using NAudio.Wave;

namespace MicPad.Tests;

/// <summary>Decoding: shared and cancellable decodes, clip length, multichannel downmix.</summary>
internal static class DecoderTests
{
    public static async Task Run(Action<bool, string> check, string tones)
    {
        Console.WriteLine("[decoder: clip length without trimming copies]");
        var clip = ClipDecoder.Decode(Path.Combine(tones, "tom880.wav"));
        check(clip.Frames == 72000, $"Frames = {clip.Frames} (1.5 s at 48 kHz)");
        check(clip.Samples.Length >= clip.Frames * 2 && clip.Samples.Length - clip.Frames * 2 <= 96000,
            $"array keeps at most ~1 s of unused room ({clip.Samples.Length - clip.Frames * 2} samples)");
        check(Math.Abs(clip.Duration.TotalSeconds - 1.5) < 1e-9, "Duration follows Frames");

        Console.WriteLine("[decoder: two requests for the same file share one decode]");
        string longTone = Path.Combine(tones, "longo60.wav");
        Signal.WriteTone(longTone, 440, 60, 48000, 2);
        var decoder = new ClipDecoder();
        var first = decoder.GetOrDecodeAsync(longTone);
        var second = decoder.GetOrDecodeAsync(longTone);
        int pending = Signal.Field<IDictionary>(decoder, "_pending").Count;
        var a = await first;
        var b = await second;
        check(ReferenceEquals(a, b) && pending <= 1, $"same clip, {pending} decode in flight");
        check(a.Frames == 60 * 48000, $"60 s decoded ({a.Frames} frames)");

        Console.WriteLine("[decoder: cancelling stops the decode]");
        string otherTone = Path.Combine(tones, "longo60b.wav");
        Signal.WriteTone(otherTone, 660, 60, 48000, 2);
        decoder = new ClipDecoder();
        using var cancel = new CancellationTokenSource();
        var task = decoder.GetOrDecodeAsync(otherTone, cancel.Token);
        cancel.Cancel();
        bool cancelled = false;
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        check(cancelled, "the request ends as cancelled");
        var pendingMap = Signal.Field<IDictionary>(decoder, "_pending");
        var index = Signal.Field<IDictionary>(decoder, "_index");
        for (int i = 0; i < 100 && pendingMap.Count > 0; i++) await Task.Delay(20);
        await Task.Delay(300); // a decode that ignored the cancellation would finish and land in the cache
        check(pendingMap.Count == 0 && index.Count == 0, "decode abandoned, nothing cached");
        var again = await decoder.GetOrDecodeAsync(otherTone);
        check(again.Frames == 60 * 48000, "a later request decodes it again normally");

        Console.WriteLine("[decoder: a decode cancelled mid-way leaves no unobserved exception]");
        string thirdTone = Path.Combine(tones, "longo60c.wav");
        Signal.WriteTone(thirdTone, 550, 60, 48000, 2);
        int unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, _) => Interlocked.Increment(ref unobserved);
        TaskScheduler.UnobservedTaskException += onUnobserved;
        try
        {
            string status = await CancelMidDecode(thirdTone);
            for (int i = 0; i < 2; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            check(unobserved == 0 && status == nameof(TaskStatus.Canceled), $"decode ended {status}, UnobservedTaskException fired {unobserved} time(s)");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }

        Console.WriteLine("[decoder: 5.1 and 7.1 downmix keep the centre channel]");
        var c = Downmix(6, 2, 0.5f);
        float k6 = 1f / (1f + 2 * 0.70710678f);
        check(Near(c.L, 0.5f * 0.70710678f * k6) && Near(c.R, c.L), $"5.1 centre -> L = R = {c.L:F4}");
        c = Downmix(6, 0, 1f);
        check(Near(c.L, k6) && c.R == 0, "5.1 front left only on the left");
        c = Downmix(6, 3, 1f);
        check(c.L == 0 && c.R == 0, "LFE dropped");
        c = Downmix(6, 5, 1f);
        check(c.L == 0 && Near(c.R, 0.70710678f * k6), "5.1 right surround on the right");
        var full = Downmix6All(1f);
        check(full.L <= 1.0001f && full.R <= 1.0001f && full.L > 0.99f, $"full-scale 5.1 does not clip (L = {full.L:F4})");
        c = Downmix(8, 6, 1f);
        float k8 = 1f / (1f + 3 * 0.70710678f);
        check(Near(c.L, 0.70710678f * k8) && c.R == 0, "7.1 channel 6 on the left");
        c = Downmix(4, 2, 1f);
        check(c.L == 0 && c.R == 0, "4 channels: first two kept as before");
    }

    /// <summary>
    /// Starts a decode, cancels its only request while it runs and waits for the shared
    /// decode to finish. Kept apart so no reference to the tasks survives for the GC.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<string> CancelMidDecode(string path)
    {
        var decoder = new ClipDecoder();
        using var cancel = new CancellationTokenSource();
        var request = decoder.GetOrDecodeAsync(path, cancel.Token);
        object pending = Signal.Field<IDictionary>(decoder, "_pending").Values.Cast<object>().Single();
        var shared = (Task)pending.GetType().GetField("Task")!.GetValue(pending)!;
        var started = DateTime.UtcNow;
        while (shared.Status != TaskStatus.Running && !shared.IsCompleted && DateTime.UtcNow - started < TimeSpan.FromSeconds(5))
            Thread.SpinWait(100);
        cancel.Cancel(); // the decode is running
        try
        {
            await request;
        }
        catch (OperationCanceledException)
        {
        }
        await Task.WhenAny(shared); // waits without observing the outcome
        for (int i = 0; i < 100 && Signal.Field<IDictionary>(decoder, "_pending").Count > 0; i++) await Task.Delay(20);
        await Task.Delay(50); // lets Finish run
        return shared.Status.ToString();
    }

    private static bool Near(float a, float b) => Math.Abs(a - b) < 1e-5f;

    private static (float L, float R) Downmix(int channels, int channel, float value)
    {
        var frame = new float[channels];
        frame[channel] = value;
        return Run(channels, frame);
    }

    private static (float L, float R) Downmix6All(float value)
    {
        var frame = new float[6];
        Array.Fill(frame, value);
        return Run(6, frame);
    }

    private static (float L, float R) Run(int channels, float[] frame)
    {
        var source = new ConstantSource(channels, frame);
        var mix = new StereoDownmixSampleProvider(source);
        var output = new float[8];
        int n = mix.Read(output, 0, output.Length);
        return n == output.Length && output[0] == output[6] ? (output[0], output[1]) : (float.NaN, float.NaN);
    }

    private sealed class ConstantSource : ISampleProvider
    {
        private readonly float[] _frame;

        public ConstantSource(int channels, float[] frame)
        {
            _frame = frame;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) buffer[offset + i] = _frame[i % _frame.Length];
            return count;
        }
    }
}
