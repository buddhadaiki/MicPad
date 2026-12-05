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

        // A click on the volume track moves the slider straight to that point. The new volume
        // must come in as a ramp: one block at the old level and the next at the new one is a
        // step in the waveform, heard as a click in the microphone and in the headphones.
        Console.WriteLine("[volume: changing it while a sound plays]");
        using (var engine = new AudioEngine { MicGain = 1f, PhoneGain = 1f })
        {
            await engine.PlayAsync("a", a); // 440 Hz, amplitude 0.5: 0.029 between samples at most
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var renderMic = typeof(AudioEngine).GetMethod("RenderMic", flags)!;
            var renderPhone = typeof(AudioEngine).GetMethod("RenderPhone", flags)!;
            var mic = new List<float>();
            var phone = new List<float>();
            var block = new float[192 * 2];
            for (int b = 0; b < 40; b++)
            {
                if (b == 20) { engine.MicGain = 0.2f; engine.PhoneGain = 0.2f; }
                renderMic.Invoke(engine, new object[] { block, 192 });
                for (int i = 0; i < 192; i++) mic.Add(block[2 * i]);
                renderPhone.Invoke(engine, new object[] { block, 0, 192 });
                for (int i = 0; i < 192; i++) phone.Add(block[2 * i]);
            }
            static float MaxStep(List<float> x)
            {
                float worst = 0f;
                for (int i = 1; i < x.Count; i++) worst = Math.Max(worst, Math.Abs(x[i] - x[i - 1]));
                return worst;
            }
            check(MaxStep(mic) < 0.04f, $"microphone: no step when the volume changes (largest {MaxStep(mic):F4})");
            check(MaxStep(phone) < 0.04f, $"headphones: no step when the volume changes (largest {MaxStep(phone):F4})");
            float before = mic.Skip(19 * 192 - 480).Take(480).Max(Math.Abs), after = mic.Skip(22 * 192).Take(480).Max(Math.Abs);
            check(Math.Abs(before - 0.5f) < 0.01f && Math.Abs(after - 0.1f) < 0.01f,
                $"old level before ({before:F3}), new level two blocks later ({after:F3})");
        }

        // The engine is not started: the microphone copy is advanced by hand, the headphone
        // copy only when the mix is pulled, like a playback device that went away for a while.
        Console.WriteLine("[headphones: the playback device comes back in the middle of a sound]");
        using (var engine = new AudioEngine { MicGain = 1f, PhoneGain = 1f })
        {
            await engine.PlayAsync("a", a);
            var clip = ClipDecoder.Decode(a);
            var renderMic = typeof(AudioEngine).GetMethod("RenderMic",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var block = new float[960 * 2];
            const int micFrames = 3 * 48000; // 3 of the 5 seconds went to the microphone meanwhile
            for (int done = 0; done < micFrames; done += 960) renderMic.Invoke(engine, new object[] { block, 960 });

            engine.AlignPhoneWithMic(); // what reopening the playback device does
            var mix = Signal.Field<NAudio.Wave.ISampleProvider>(engine, "_phoneMix");
            var heard = new float[4800 * 2];
            mix.Read(heard, 0, heard.Length);
            double err = 0;
            for (int i = 0; i < heard.Length; i++)
            {
                double diff = heard[i] - clip.Samples[2L * micFrames + i];
                err += diff * diff;
            }
            check(err < 1e-9, $"the headphones continue from where the microphone is (error {err:E1})");

            long left = clip.Frames - micFrames - 4800;
            var rest = new float[(left + 4800) * 2];
            mix.Read(rest, 0, rest.Length);
            bool silentAfter = true;
            for (long i = left * 2; i < rest.Length; i++) if (rest[i] != 0f) silentAfter = false;
            check(rest[2 * (left - 100)] != 0f && silentAfter, "and end together with the microphone");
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
