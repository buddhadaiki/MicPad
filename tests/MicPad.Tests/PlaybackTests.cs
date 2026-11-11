using System.IO;
using MicPad.Audio;

namespace MicPad.Tests;

/// <summary>Which stop discards a sound that is still loading (the engine is not started: nothing is heard).</summary>
internal static class PlaybackTests
{
    public static async Task Run(Action<bool, string> check, string tones)
    {
        Console.WriteLine("[playback: stopping another sound keeps the pending load]");
        string a = Path.Combine(tones, "carregando_a.wav");
        string c = Path.Combine(tones, "carregando_c.wav");
        string d = Path.Combine(tones, "carregando_d.wav");
        Signal.WriteTone(a, 440, 5, 44100, 1);
        Signal.WriteTone(c, 550, 5, 44100, 1);
        Signal.WriteTone(d, 660, 5, 44100, 1);

        using (var engine = new AudioEngine())
        {
            var load = engine.PlayAsync("a", a);
            check(!load.IsCompleted, "sound A is still loading");
            engine.Stop("b"); // the user stops a different sound meanwhile
            await load;
            check(engine.GetPlaying().Any(p => p.Key == "a"), "A plays after B was stopped");
        }

        using (var engine = new AudioEngine())
        {
            var load = engine.PlayAsync("c", c);
            engine.Stop("c"); // second click on the same sound while it loads
            await load;
            check(!engine.GetPlaying().Any(p => p.Key == "c"), "stopping the loading sound itself discards it");
        }

        using (var engine = new AudioEngine())
        {
            var load = engine.PlayAsync("d", d);
            engine.StopAll();
            await load;
            check(engine.GetPlaying().Count == 0, "Parar tudo discards the loading sound");
        }

        // A device id that does not exist: the capture thread fails at once, no microphone is opened.
        Console.WriteLine("[monitor: a capture failing while the engine lock is held does not stall Dispose]");
        using (var engine = new AudioEngine())
        {
            engine.SetMonitor(true, "{0.0.1.00000000}.{micpad-test-missing-a}");
            var sync = Signal.Field<object>(engine, "_sync");
            var capture = Signal.Field<RawMicCapture>(engine, "_capture");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            lock (sync) // what SetMonitor / RestartDevices do around Dispose
            {
                Thread.Sleep(300); // the capture thread fails meanwhile and raises Failed
                watch.Restart();
                capture.Dispose();
                watch.Stop();
            }
            check(capture.Error != null && watch.ElapsedMilliseconds < 1000,
                $"capture thread ended without waiting for the lock (Dispose {watch.ElapsedMilliseconds} ms)");
            engine.SetMonitor(false, null);
        }

        Console.WriteLine("[monitor: restarting the devices reopens the microphone chosen last]");
        using (var engine = new AudioEngine())
        {
            engine.SetMonitor(true, "{0.0.1.00000000}.{micpad-test-missing-a}");
            engine.SetMonitor(true, "{0.0.1.00000000}.{micpad-test-missing-b}");
            engine.RestartDevices();
            var capture = Signal.Field<RawMicCapture?>(engine, "_capture");
            string? id = capture == null ? null : Signal.Field<string?>(capture, "_deviceId");
            check(engine.MonitorEnabled && id == "{0.0.1.00000000}.{micpad-test-missing-b}",
                $"monitor on, capture reopened on {id ?? "(none)"}");
            engine.SetMonitor(false, null);
        }
    }
}
