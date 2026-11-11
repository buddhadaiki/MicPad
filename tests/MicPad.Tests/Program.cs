// App-side tests (no audio is played: all volumes are 0 or the mix is pulled directly).
//   dotnet run --project tests\MicPad.Tests -c Release
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using MicPad.Audio;
using MicPad.ViewModels;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
    if (!ok) failures++;
}

string root = Path.Combine(Path.GetTempPath(), "micpad_tests_" + Environment.ProcessId);
string tones = Path.Combine(root, "tones");
Directory.CreateDirectory(tones);
WriteTone(Path.Combine(tones, "tom440.wav"), 440, 2.5, 44100, 1);
WriteTone(Path.Combine(tones, "tom880.wav"), 880, 1.5, 48000, 2);

try
{
    await HeadphoneMixMatchesClip(Path.Combine(tones, "tom440.wav"));
    await HeadphoneMixMatchesClip(Path.Combine(tones, "tom880.wav"));
    LibraryKeepsCopies();
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}
Console.WriteLine(failures == 0 ? "\nALL PASSED (0 failures)" : $"\n{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;

// Pulls the headphone mix the way NAudio's WasapiOut does (SampleToWaveProvider over one
// reused byte[]); this caught the bug where 3/4 of the buffer was never cleared.
async Task HeadphoneMixMatchesClip(string path)
{
    Console.WriteLine($"[headphone mix: {Path.GetFileName(path)}]");
    using var engine = new AudioEngine { PhoneGain = 0.5f };
    await engine.PlayAsync("k", path);
    var mix = (ISampleProvider)typeof(AudioEngine).GetField("_phoneMix", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;
    var wave = new SampleToWaveProvider(mix);
    var expected = ClipDecoder.Decode(path).Samples;

    var buf = new byte[2400 * 8];
    var got = new List<float>(expected.Length + buf.Length);
    while (got.Count < expected.Length + 4800)
    {
        int bytes = wave.Read(buf, 0, buf.Length);
        got.AddRange(MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, bytes)).ToArray());
    }
    double err = 0, sig = 0;
    for (int i = 0; i < expected.Length; i++)
    {
        double e = expected[i] * 0.5;
        err += (got[i] - e) * (got[i] - e);
        sig += e * e;
    }
    double tail = got.Skip(expected.Length).Max(x => Math.Abs(x));
    double snr = 10 * Math.Log10(sig / Math.Max(err, 1e-30));
    Check(snr > 100, $"output equals clip x volume (SNR {snr:F0} dB)");
    Check(tail == 0, "silence after the sound ends");
}

void LibraryKeepsCopies()
{
    string data = Path.Combine(root, "data"), orig = Path.Combine(root, "orig"), orig2 = Path.Combine(root, "orig2");
    Directory.CreateDirectory(data);
    Directory.CreateDirectory(orig);
    Directory.CreateDirectory(orig2);
    File.Copy(Path.Combine(tones, "tom440.wav"), Path.Combine(orig, "a.wav"));
    File.Copy(Path.Combine(tones, "tom880.wav"), Path.Combine(orig, "b.wav"));
    File.Copy(Path.Combine(tones, "tom880.wav"), Path.Combine(orig2, "a.wav")); // same name, other sound
    Environment.SetEnvironmentVariable("MICPAD_DATA_DIR", data);
    Environment.SetEnvironmentVariable("MICPAD_SHM_NAME", @"Local\MicPadTests_" + Environment.ProcessId);
    File.WriteAllText(Path.Combine(data, "library.json"), JsonSerializer.Serialize(new
    {
        Folders = new[] { new { Id = "f1", Name = "Teste", Sounds = new[] { new { Id = "s1", Name = "a", Path = Path.Combine(orig, "a.wav") } } } },
        MicVolume = 0.0, PhoneVolume = 0.0, MonitorEnabled = false, MonitorVolume = 0.0,
    }));
    string sons = Path.Combine(data, "sons");

    var thread = new Thread(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var vm = new MainViewModel();
        try
        {
            Pump(() => vm.Folders[0].Sounds[0].Path.StartsWith(sons));
            var folder = vm.Folders[0];
            var a = folder.Sounds[0];
            Console.WriteLine("[library: sound added by an older version]");
            Check(a.Path == Path.Combine(sons, "a.wav") && File.Exists(a.Path), "copied into the library");
            Check(a.Entry.SourcePath == Path.Combine(orig, "a.wav"), "original location remembered");

            Console.WriteLine("[library: add files]");
            vm.AddFiles(new[] { Path.Combine(orig, "b.wav"), Path.Combine(orig2, "a.wav"), Path.Combine(orig, "a.wav") }, folder);
            Pump(() => folder.Sounds.Count >= 3);
            var names = folder.Sounds.Select(s => Path.GetFileName(s.Path)).ToList();
            Check(folder.Sounds.Count == 3, $"duplicate skipped ({string.Join(", ", names)})");
            Check(names.Contains("a (2).wav"), "same file name gets ' (2)'");
            Check(folder.Sounds.All(s => s.Path.StartsWith(sons)), "every sound plays from the library");

            Directory.Delete(orig, true);
            Directory.Delete(orig2, true);
            Check(folder.Sounds.All(s => File.Exists(s.Path)), "copies survive deleting the originals");
        }
        finally
        {
            vm.Dispose();
        }
        string json = File.ReadAllText(Path.Combine(data, "library.json"));
        Check(json.Contains("SourcePath") && json.Contains("a (2).wav"), "library.json saved with the copies");
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
}

static void Pump(Func<bool> until, int timeoutMs = 5000)
{
    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
    while (!until() && DateTime.UtcNow < deadline)
    {
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background,
            (s, _) => { frame.Continue = false; ((DispatcherTimer)s!).Stop(); }, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
    }
}

static void WriteTone(string path, double freq, double seconds, int rate, int channels)
{
    using var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, channels));
    int frames = (int)(seconds * rate);
    for (int i = 0; i < frames; i++)
    {
        float v = 0.5f * (float)Math.Sin(2 * Math.PI * freq * i / rate);
        for (int c = 0; c < channels; c++) writer.WriteSample(v);
    }
}
