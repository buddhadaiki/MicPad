// App-side tests (no audio is played: all volumes are 0 or the mix is pulled directly).
//   dotnet run --project tests\MicPad.Tests -c Release
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using MicPad.Audio;
using MicPad.Tests;
using MicPad.ViewModels;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

string root = Path.Combine(Path.GetTempPath(), "micpad_tests_" + Environment.ProcessId);

// Before anything else: no test may touch the user's library or write into the real
// shared section (Global\MicPadMixV1 is what the APO adds to the real microphone).
Environment.SetEnvironmentVariable("MICPAD_DATA_DIR", Path.Combine(root, "data"));
Environment.SetEnvironmentVariable("MICPAD_SHM_NAME", @"Local\MicPadTests_" + Environment.ProcessId);

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
    if (!ok) failures++;
}

string tones = Path.Combine(root, "tones");
Directory.CreateDirectory(tones);
WriteTone(Path.Combine(tones, "tom440.wav"), 440, 2.5, 44100, 1);
WriteTone(Path.Combine(tones, "tom880.wav"), 880, 1.5, 48000, 2);

try
{
    await HeadphoneMixMatchesClip(Path.Combine(tones, "tom440.wav"), 440, 2.5);
    await HeadphoneMixMatchesClip(Path.Combine(tones, "tom880.wav"), 880, 1.5);
    LibraryKeepsCopies();
    LibraryStoreTests.Run(Check, Path.Combine(root, "store"));
    await DecoderTests.Run(Check, tones);
    await PlaybackTests.Run(Check, tones);
    MonitorDriftTests.Run(Check);
    MonitorMutesHeadphoneCopy();
    MonitorStaysOnTheChosenMic();
    OneBrokenEntryDoesNotStopStartup();
    ReAddWhileRecycling();
    DamagedLibraryIsAnnounced();
    await MicRingTests.Run(Check, Path.Combine(tones, "tom880.wav"));
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}
failures += InstallerTests.Run();
Console.WriteLine(failures == 0 ? "\nALL PASSED (0 failures)" : $"\n{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;

// With "Ouvir meu mic" on, a sound must reach the headphones once: through the monitor when
// the microphone it captures already has the sounds, through the headphone copy otherwise.
void MonitorMutesHeadphoneCopy()
{
    Console.WriteLine("[monitor: which path brings the sounds to the headphones]");
    bool Monitor(bool on, bool raw, bool apo, bool apoInRaw) => AudioEngine.SoundsComeThroughMonitor(on, raw, apo, apoInRaw);
    Check(Monitor(true, raw: true, apo: true, apoInRaw: true), "endpoint effect: a RAW monitor carries the sounds (headphone copy muted)");
    Check(!Monitor(true, raw: true, apo: true, apoInRaw: false), "old mode effect: a RAW monitor is voice only (headphone copy plays)");
    Check(Monitor(true, raw: false, apo: true, apoInRaw: false) && Monitor(true, raw: false, apo: true, apoInRaw: true),
        "microphone that refused RAW: the monitor carries the sounds wherever the effect is");
    Check(!Monitor(true, raw: true, apo: false, apoInRaw: false) && !Monitor(true, raw: false, apo: false, apoInRaw: true),
        "effect not running on the microphone: headphone copy plays");
    Check(!Monitor(false, raw: true, apo: true, apoInRaw: true) && !Monitor(false, raw: false, apo: true, apoInRaw: true),
        "monitor off: headphone copy plays");
}

// "Ouvir meu mic" plays the chosen microphone in the headphones. When that microphone is gone
// (headset switched off) the list shows a stand-in, and the monitor must not follow it: on this
// PC the stand-in is the virtual cable, elsewhere a webcam or the laptop mic playing the room
// into the speakers. It comes back by itself with the chosen microphone. Every volume is 0.
void MonitorStaysOnTheChosenMic()
{
    Console.WriteLine("[monitor: the chosen microphone is unplugged]");
    string data = Path.Combine(root, "data-monitor");
    Directory.CreateDirectory(data);
    const string gone = "{0.0.1.00000000}.{00000000-0000-0000-0000-00000000dead}";
    File.WriteAllText(Path.Combine(data, "library.json"), JsonSerializer.Serialize(new
    {
        Folders = Array.Empty<object>(), MicDeviceId = gone,
        MicVolume = 0.0, PhoneVolume = 0.0, MonitorEnabled = true, MonitorVolume = 0.0,
    }));
    WithViewModel(data, vm =>
    {
        var engine = Signal.Field<AudioEngine>(vm, "_engine");
        object library = Signal.Field<object>(vm, "_data");
        string? Saved() => (string?)library.GetType().GetProperty("MicDeviceId")!.GetValue(library);
        if (vm.SelectedMic == null)
        {
            Console.WriteLine("  (no microphone on this PC: nothing to stand in; skipped)");
            return;
        }
        Check(vm.SelectedMic.Id != gone, $"a stand-in is shown in the list ({vm.SelectedMic.Name})");
        Check(!engine.MonitorEnabled, "the monitor does not open the stand-in");
        Check(vm.MonitorEnabled && Saved() == gone, "\"Ouvir meu mic\" and the chosen microphone stay saved");
        Check(vm.MonitorHint?.Contains("não está conectado") == true, $"the hint says why ({vm.MonitorHint})");

        // The chosen microphone comes back (here: the one shown is now the saved choice).
        library.GetType().GetProperty("MicDeviceId")!.SetValue(library, vm.SelectedMic.Id);
        vm.ReloadMicDevices();
        Check(engine.MonitorEnabled, "the monitor comes back with the chosen microphone");
    });
}

// The library accepts a sound with no path (hand-edited or damaged library.json, still valid
// JSON). It used to throw inside the startup work, which then stopped for every sound: no
// durations, no "file not found" greying, no copy of sounds from older versions.
void OneBrokenEntryDoesNotStopStartup()
{
    Console.WriteLine("[library: a sound with an empty path]");
    string data = Path.Combine(root, "data-empty-path");
    Directory.CreateDirectory(data);
    string good = Path.Combine(root, "orig-empty-path", "bom.wav");
    Directory.CreateDirectory(Path.GetDirectoryName(good)!);
    File.Copy(Path.Combine(tones, "tom880.wav"), good, true);
    File.WriteAllText(Path.Combine(data, "library.json"), JsonSerializer.Serialize(new
    {
        Folders = new[]
        {
            new { Id = "f1", Name = "Teste", Sounds = new[]
            {
                new { Id = "s0", Name = "vazio", Path = "" },
                new { Id = "s1", Name = "bom", Path = good },
            } },
        },
        MicVolume = 0.0, PhoneVolume = 0.0, MonitorEnabled = false, MonitorVolume = 0.0,
    }));
    WithViewModel(data, vm =>
    {
        var sounds = vm.Folders[0].Sounds;
        var empty = sounds.First(s => s.Name == "vazio");
        var valid = sounds.First(s => s.Name == "bom");
        Pump(() => valid.Duration != null && !empty.Exists);
        Check(valid.Duration is { } d && Math.Abs(d.TotalSeconds - 1.5) < 0.01, $"the other sound gets its duration ({valid.Duration})");
        Check(valid.Path.StartsWith(Path.Combine(data, "sons")), "and is still copied into the library");
        Check(!empty.Exists, "the empty one shows as missing");
    });
}

// Deleting a folder sends its copies to the Recycle Bin in the background, one by one (~55 ms
// each with the real shell). Dropping the same files again meanwhile reuses those copies (same
// content), and the background work used to recycle them anyway: sounds pointing at files that
// were gone. The bin is swapped for a slow delete here; the user's bin is never touched.
void ReAddWhileRecycling()
{
    Console.WriteLine("[library: delete a folder and drop the same files again at once]");
    string data = Path.Combine(root, "data-recycle"), orig = Path.Combine(root, "orig-recycle");
    Directory.CreateDirectory(data);
    Directory.CreateDirectory(orig);
    const int count = 12;
    var files = new List<string>();
    for (int i = 0; i < count; i++)
    {
        string f = Path.Combine(orig, $"som{i:00}.wav");
        Signal.WriteTone(f, 300 + 20 * i, 0.2, 48000, 1); // all different, so no copy is shared
        files.Add(f);
    }
    File.WriteAllText(Path.Combine(data, "library.json"), JsonSerializer.Serialize(new
    {
        Folders = Array.Empty<object>(), MicVolume = 0.0, PhoneVolume = 0.0, MonitorEnabled = false, MonitorVolume = 0.0,
    }));
    var recycleBin = MicPad.Models.SoundStorage.SendToRecycleBin;
    int recycled = 0;
    MicPad.Models.SoundStorage.SendToRecycleBin = p => { Thread.Sleep(40); File.Delete(p); Interlocked.Increment(ref recycled); };
    WithViewModel(data, vm =>
    {
        var first = vm.CreateFolder("Primeira");
        vm.AddFiles(files, first);
        Pump(() => first.Sounds.Count == count && !vm.IsImporting);
        Check(first.Sounds.Count == count, $"{count} sounds copied into the library");

        vm.DeleteFolder(first);
        var second = vm.CreateFolder("Segunda");
        vm.AddFiles(files, second);
        Pump(() => second.Sounds.Count == count && !vm.IsImporting);
        Pump(() => false, 40 * count + 1500); // lets the background recycling finish
        int missing = second.Sounds.Count(s => !File.Exists(s.Path));
        Check(second.Sounds.Count == count && missing == 0,
            $"every re-added sound still has its file ({missing} of {second.Sounds.Count} gone, {recycled} recycled)");
    });
    MicPad.Models.SoundStorage.SendToRecycleBin = recycleBin;
}

// A damaged library.json used to be replaced by the default library with nothing on screen.
void DamagedLibraryIsAnnounced()
{
    Console.WriteLine("[library: damaged library.json, no backup]");
    string data = Path.Combine(root, "data-damaged");
    Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "library.json"), "{\"Folders\":[{\"Name\":\"Minha pas");
    WithViewModel(data, vm =>
    {
        string? notice = vm.Toast;
        Check(notice != null && notice.Contains("corrompido-"), $"a notice says what happened and where the old file is ({notice})");
        vm.ShowToast("outro aviso");
        vm.DismissToast(); // what the 7 s timer does
        Check(vm.Toast == notice, "a passing notice gives way back to it");
        vm.CloseToast();
        Check(vm.Toast == null, "it goes away when the user closes it");
    });
}

// Runs body with a view model on an STA thread with a dispatcher (as the window does), over
// the library in data; MICPAD_DATA_DIR is restored afterwards.
void WithViewModel(string data, Action<MainViewModel> body)
{
    string? previous = Environment.GetEnvironmentVariable("MICPAD_DATA_DIR");
    Environment.SetEnvironmentVariable("MICPAD_DATA_DIR", data);
    var thread = new Thread(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var vm = new MainViewModel();
        try
        {
            body(vm);
        }
        finally
        {
            vm.Dispose();
        }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    Environment.SetEnvironmentVariable("MICPAD_DATA_DIR", previous);
}

// Pulls the headphone mix the way NAudio's WasapiOut does (SampleToWaveProvider over one
// reused byte[]); this caught the bug where 3/4 of the buffer was never cleared.
async Task HeadphoneMixMatchesClip(string path, double freq, double seconds)
{
    Console.WriteLine($"[headphone mix: {Path.GetFileName(path)}]");
    using var engine = new AudioEngine { PhoneGain = 0.5f };
    await engine.PlayAsync("k", path);
    var mix = (ISampleProvider)typeof(AudioEngine).GetField("_phoneMix", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;
    var wave = new SampleToWaveProvider(mix);
    var clip = ClipDecoder.Decode(path);
    var expected = clip.Samples;
    int expectedCount = (int)clip.Frames * 2;

    var buf = new byte[2400 * 8];
    var got = new List<float>(expectedCount + buf.Length);
    while (got.Count < expectedCount + 4800)
    {
        int bytes = wave.Read(buf, 0, buf.Length);
        got.AddRange(MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, bytes)).ToArray());
    }
    double err = 0, sig = 0;
    for (int i = 0; i < expectedCount; i++)
    {
        double e = expected[i] * 0.5;
        err += (got[i] - e) * (got[i] - e);
        sig += e * e;
    }
    double tail = got.Skip(expectedCount).Max(x => Math.Abs(x));
    double snr = 10 * Math.Log10(sig / Math.Max(err, 1e-30));
    Check(snr > 100, $"output equals clip x volume (SNR {snr:F0} dB)");
    Check(tail == 0, "silence after the sound ends");

    // Independent of the decoder: the file is a `seconds` long sine of amplitude 0.5.
    double expectedFrames = seconds * 48000;
    Check(Math.Abs(clip.Frames - expectedFrames) <= expectedFrames * 0.002 + 64,
        $"duration {clip.Frames} frames (expected ~{expectedFrames:F0})");
    var left = new float[24000];
    int mid = (int)(expectedFrames / 2) - left.Length / 2;
    for (int i = 0; i < left.Length; i++) left[i] = got[2 * (mid + i)];
    double amp = Signal.Goertzel(left, 0, left.Length, freq, 48000);
    Check(Math.Abs(amp - 0.25) < 0.01, $"tone amplitude {amp:F4} at {freq} Hz (expected 0.25 = 0.5 x volume 0.5)");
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
            Check(!Directory.EnumerateFiles(sons, "*.part").Any(), "no partial copies left behind");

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

static void WriteTone(string path, double freq, double seconds, int rate, int channels) =>
    Signal.WriteTone(path, freq, seconds, rate, channels);
