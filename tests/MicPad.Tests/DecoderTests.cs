using System.IO;
using System.Collections;
using System.Diagnostics;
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

        Formats(check, tones);
        await LongFiles(check, tones);
    }

    /// <summary>
    /// A long file (a song, a podcast) decodes to hundreds of MiB. The duration Media Foundation
    /// reports can be short (measured: 1333 s for a 1500 s MP3), and the array used to double
    /// and then be copied again to trim: ~3x the clip at the peak. And a clip larger than the
    /// whole cache stayed cached until another sound was decoded.
    /// </summary>
    private static async Task LongFiles(Action<bool, string> check, string tones)
    {
        Console.WriteLine("[decoder: duration reported 10% short]");
        const int samples = 4_800_000; // 50 s of stereo at 48 kHz, 19 MB
        var source = new CountingSource(samples);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var (data, count) = ClipDecoder.ReadAll(source, samples * 9 / 10, CancellationToken.None);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        bool exact = count == samples && data.Length - count <= 96000;
        bool intact = exact;
        for (int i = 0; intact && i < count; i += 4999) intact = data[i] == i % 1000;
        check(exact && intact, $"every sample read, in order ({count} of {samples})");
        double times = allocated / (samples * 4.0);
        check(times <= 2.2, $"memory used while decoding: {times:F2}x the clip (was ~3.7x)");

        Console.WriteLine("[decoder: a clip larger than the whole cache is not kept]");
        string big = Path.Combine(tones, "longo3.wav");
        Signal.WriteTone(big, 440, 3, 48000, 2); // 3 s = 1.1 MiB decoded
        var decoder = new ClipDecoder(cacheLimitBytes: 1024 * 1024);
        var clip = await decoder.GetOrDecodeAsync(big);
        var index = Signal.Field<IDictionary>(decoder, "_index");
        int cached = await CachedAfterFinish(decoder, index);
        check(clip.Frames == 3 * 48000 && cached == 0, $"it plays ({clip.Frames} frames), nothing cached ({cached})");
        var small = await decoder.GetOrDecodeAsync(Path.Combine(tones, "tom880.wav")); // 0.55 MiB
        cached = await CachedAfterFinish(decoder, index);
        check(small.Frames > 0 && cached == 1, $"a clip that fits is still cached ({cached})");
    }

    /// <summary>
    /// The cache is filled by a continuation (Finish) that runs after the awaited decode
    /// completes; waits, under the decoder's own lock, until no decode is pending, then counts.
    /// </summary>
    private static async Task<int> CachedAfterFinish(ClipDecoder decoder, IDictionary index)
    {
        object sync = Signal.Field<object>(decoder, "_sync");
        var pending = Signal.Field<IDictionary>(decoder, "_pending");
        var sw = Stopwatch.StartNew();
        while (true)
        {
            lock (sync)
            {
                if (pending.Count == 0) return index.Count;
            }
            if (sw.ElapsedMilliseconds > 10_000) throw new TimeoutException("decode never finished");
            await Task.Delay(5);
        }
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static void Encode(string wav, string path, Action<WaveFileReader, string, int> encode)
    {
        using var reader = new WaveFileReader(wav);
        encode(reader, path, 192000);
    }

    /// <summary>Stereo float source producing <c>i % 1000</c> at sample i.</summary>
    private sealed class CountingSource : ISampleProvider
    {
        private readonly int _total;
        private int _position;

        public CountingSource(int total) => _total = total;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, _total - _position);
            for (int i = 0; i < n; i++) buffer[offset + i] = (_position + i) % 1000;
            _position += n;
            return n;
        }
    }

    /// <summary>
    /// Every extension the import accepts has to play. Media Foundation in a desktop app has no
    /// source for AIFF, Ogg or Opus (measured: 0xC00D36C4), and those files used to be copied
    /// into the library as buttons that never played.
    /// </summary>
    private static void Formats(Action<bool, string> check, string tones)
    {
        Console.WriteLine("[decoder: AIFF plays]");
        string aiff = Path.Combine(tones, "tom440.aiff");
        Signal.WriteAiffTone(aiff, 440, 1.0, 44100, 1);
        string aif = Path.Combine(tones, "tom440.aif");
        File.Copy(aiff, aif, true);
        foreach (var file in new[] { aiff, aif })
        {
            string name = Path.GetFileName(file);
            SoundClip? clip = null;
            try
            {
                clip = ClipDecoder.Decode(file);
            }
            catch (Exception ex)
            {
                check(false, $"{name} decodes ({ex.GetType().Name}: {ex.Message})");
            }
            if (clip == null) continue;
            check(Math.Abs(clip.Frames - 48000) <= 64, $"{name}: 1 s at 48 kHz ({clip.Frames} frames)");
            var left = new float[clip.Frames];
            for (long i = 0; i < clip.Frames; i++) left[i] = clip.Samples[2 * i];
            double a440 = Signal.Goertzel(left, 4800, 38400, 440, 48000);
            check(Math.Abs(a440 - 0.5) < 0.02, $"{name}: the tone comes out (a440 = {a440:F3})");
            var probed = ClipDecoder.ProbeDuration(file);
            check(probed is { } d && Math.Abs(d.TotalSeconds - 1.0) < 0.01, $"{name}: duration {probed}");
        }

        Console.WriteLine("[decoder: every accepted format plays]");
        string wav = Path.Combine(tones, "fonte440.wav");
        Signal.WriteTone(wav, 440, 1, 48000, 2);
        var made = new Dictionary<string, Action<string>>
        {
            [".wav"] = path => File.Copy(wav, path, true),
            [".mp3"] = path => Encode(wav, path, MediaFoundationEncoder.EncodeToMp3),
            [".wma"] = path => Encode(wav, path, MediaFoundationEncoder.EncodeToWma),
            [".m4a"] = path => Encode(wav, path, MediaFoundationEncoder.EncodeToAac),
            [".mp4"] = path => Encode(wav, path, MediaFoundationEncoder.EncodeToAac),
            // Windows reads these but has no writer for them here: files made by ffmpeg.
            [".flac"] = path => File.Copy(Fixture("tom440.flac"), path, true),
            [".aac"] = path => File.Copy(Fixture("tom440.aac"), path, true),
        };
        foreach (var ext in ClipDecoder.SupportedExtensions)
        {
            if (ext is ".aif" or ".aiff") continue; // above, with a file written byte by byte
            if (!made.TryGetValue(ext, out var make))
            {
                check(false, $"{ext}: accepted with no file to test it (add one here)");
                continue;
            }
            string file = Path.Combine(tones, "formato" + ext);
            try
            {
                make(file);
                var c = ClipDecoder.Decode(file);
                var l = new float[c.Frames];
                for (long i = 0; i < c.Frames; i++) l[i] = c.Samples[2 * i];
                double a = Signal.Goertzel(l, 9600, Math.Min(38400, (int)c.Frames - 9600), 440, 48000);
                check(a > 0.4, $"{ext} plays the tone (a440 = {a:F3})");
            }
            catch (Exception ex)
            {
                check(false, $"{ext} plays ({ex.GetType().Name}: {ex.Message})");
            }
        }
        check(!ClipDecoder.IsSupported(@"C:\x\som.ogg") && !ClipDecoder.IsSupported(@"C:\x\som.OPUS"), "Ogg and Opus refused by extension");

        Console.WriteLine("[decoder: a file that does not open is refused before it becomes a button]");
        string fake = Path.Combine(tones, "nao-e-audio.mp3");
        File.WriteAllText(fake, "isto não é um mp3");
        check(!ClipDecoder.CanOpen(fake, out string? why) && !string.IsNullOrEmpty(why), $"garbage named .mp3 refused ({why})");
        check(ClipDecoder.CanOpen(Path.Combine(tones, "tom880.wav"), out why) && why == null, "a real WAV opens");
        check(ClipDecoder.CanOpen(aiff, out why), $"the AIFF opens ({why})");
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
