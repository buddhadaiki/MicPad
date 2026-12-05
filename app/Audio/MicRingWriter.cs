using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using static MicPad.Audio.SharedMemoryLayout;

namespace MicPad.Audio;

/// <summary>
/// Snapshot of what the APO side reports through the shared section. <paramref name="OtherWriter"/>:
/// the section exists but another MicPad (another Windows session) is the one writing to it.
/// </summary>
public readonly record struct MicLinkStatus(bool Connected, int Listeners, bool OtherWriter = false);

/// <summary>
/// Owns the app side of the shared section: a real-time paced thread that asks the
/// mixer for 48 kHz stereo audio and appends it to the ring the APO instances read.
/// The thread keeps running (and keeps advancing the sounds) even while no APO has
/// created the section yet, so the microphone and headphone paths stay in step.
/// </summary>
internal sealed unsafe class MicRingWriter : IDisposable
{
    public delegate void RenderCallback(float[] interleavedStereo, int frames);

    private const int MaxChunk = 960; // 20 ms

    /// <summary>
    /// Silence written before the first heartbeat (on connecting, and after the thread was
    /// starved). When the APO starts or re-synchronises it reads ~40 ms behind the write
    /// position; that stretch must be silence, not old audio from an earlier session.
    /// </summary>
    internal const int LeadInSilenceFrames = SampleRate / 10; // 100 ms

    /// <summary>
    /// Ramp on the audio that follows a lead-in. The APO fades in when it starts mixing, but
    /// by then it is reading the lead-in silence: a sound that is already playing would enter
    /// the microphone at its instantaneous value, which is a click.
    /// </summary>
    internal const int FadeInFrames = SampleRate / 100; // 10 ms

    /// <summary>
    /// How often the section is looked for while it does not exist. The APO creates it when a
    /// program opens the microphone, and the sounds only reach that stream once the app is
    /// connected: at one try per second the first second of the stream had none.
    /// </summary>
    private const int ConnectProbeMs = 50;

    /// <summary>How often a section that another MicPad is writing to is looked at again.</summary>
    private const int OtherWriterRetryMs = 250;


    /// <summary>This far behind the clock the thread was starved: it skips ahead instead of bursting.</summary>
    private const int StarvedFrames = SampleRate / 4; // 250 ms

    private enum ConnectResult { Missing, OtherWriter, Connected }

    private readonly RenderCallback _render;
    private readonly string _sectionName;
    private readonly int _pid = Environment.ProcessId;
    private readonly object _sync = new();
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _otherWriter;
    private bool _errorReported;

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private byte* _base;

    public MicRingWriter(RenderCallback render)
    {
        _render = render;
        _sectionName = Environment.GetEnvironmentVariable(SectionNameEnv) is { Length: > 0 } custom
            ? custom
            : SectionName;
    }

    /// <summary>Raised once (on the writer thread) if mixing for the microphone throws.</summary>
    public event Action<string>? Error;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "MicPad mic writer", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public MicLinkStatus GetStatus()
    {
        lock (_sync)
        {
            if (_base == null) return new MicLinkStatus(false, 0, _otherWriter);
            long now = Environment.TickCount64;
            int listeners = 0;
            for (int i = 0; i < MaxSlots; i++)
            {
                byte* slot = _base + OffSlots + i * SlotSize;
                int state = Volatile.Read(ref *(int*)(slot + SlotState));
                long hb = Volatile.Read(ref *(long*)(slot + SlotHeartbeat));
                if (state == 1 && hb != 0 && now - hb < SlotAliveMs) listeners++;
            }
            return new MicLinkStatus(true, listeners);
        }
    }

    private void Loop()
    {
        IntPtr mmcss = RealtimeTuning.EnterProAudio();
        try
        {
            var buffer = new float[MaxChunk * Channels];
            using var timer = new HighResTimer();
            var clock = Stopwatch.StartNew();
            long produced = 0;
            long nextConnectAttempt = 0;
            int fadeIn = 0;

            while (_running)
            {
                timer.Wait(4);
                try
                {
                    Step();
                }
                catch (Exception ex)
                {
                    // Nothing here may end the thread: the sounds would freeze on both paths.
                    ReportOnce($"Erro no envio do som para o microfone: {ex.Message}");
                }
            }

            void Step()
            {
                long elapsedMs = clock.ElapsedMilliseconds;
                lock (_sync)
                {
                    // The header names another writer: this thread was starved past the heartbeat
                    // timeout and a MicPad in another session took over, or one that does not
                    // know the rule (an older version) started writing. Two writers interleave
                    // their blocks, so this one steps aside and leaves the header alone.
                    if (_base != null && Volatile.Read(ref *(int*)(_base + OffAppProcessId)) != _pid)
                    {
                        DisconnectLocked();
                        _otherWriter = true;
                        nextConnectAttempt = elapsedMs + OtherWriterRetryMs;
                    }
                }
                if (_base == null && elapsedMs >= nextConnectAttempt)
                {
                    var result = TryConnect(buffer);
                    _otherWriter = result == ConnectResult.OtherWriter;
                    nextConnectAttempt = elapsedMs + (result == ConnectResult.OtherWriter ? OtherWriterRetryMs : ConnectProbeMs);
                    if (result == ConnectResult.Connected) fadeIn = FadeInFrames;
                }

                long target = FramesAt(clock.ElapsedTicks, Stopwatch.Frequency);
                long due = target - produced;
                if (due > StarvedFrames)
                {
                    // The thread was starved (sleep, debugger...). Skip ahead instead of bursting,
                    // and put silence where the APO will re-synchronise.
                    produced = target - SampleRate / 100;
                    due = SampleRate / 100;
                    lock (_sync)
                    {
                        if (_base != null)
                        {
                            WriteLeadInSilenceLocked(buffer);
                            fadeIn = FadeInFrames;
                        }
                    }
                }

                while (due > 0)
                {
                    int n = (int)Math.Min(due, MaxChunk);
                    Render(buffer, n);
                    if (fadeIn > 0) fadeIn = ApplyFadeIn(buffer, n, fadeIn);
                    lock (_sync)
                    {
                        if (_base != null) Append(buffer, n);
                    }
                    due -= n;
                    produced += n;
                }

                // The thread stopped inside this step (a page fault in a clip, a GC) for so long
                // that the next one skips ahead: what was just appended is audio from before the
                // stop. No heartbeat for it, or the APO would start ~40 ms back, in audio already
                // heard. The next step writes the lead-in and brings the heartbeat back.
                if (FramesAt(clock.ElapsedTicks, Stopwatch.Frequency) - produced > StarvedFrames) return;
                lock (_sync)
                {
                    if (_base != null) Volatile.Write(ref *(long*)(_base + OffAppHeartbeat), Environment.TickCount64);
                }
            }
        }
        finally
        {
            RealtimeTuning.LeaveProAudio(mmcss);
        }
    }

    /// <summary>Frames of 48 kHz audio due after <paramref name="ticks"/> of a clock with <paramref name="frequency"/> ticks a second.</summary>
    internal static long FramesAt(long ticks, long frequency) =>
        // Whole seconds and the rest apart: ticks x 48000 overflows after ~222 days of uptime.
        ticks / frequency * SampleRate + ticks % frequency * SampleRate / frequency;

    /// <summary>Asks the mixer for audio; an exception turns the block into silence instead of ending the thread.</summary>
    private void Render(float[] buffer, int frames)
    {
        try
        {
            _render(buffer, frames);
        }
        catch (Exception ex)
        {
            Array.Clear(buffer, 0, frames * Channels);
            ReportOnce($"Erro ao mixar o som para o microfone: {ex.Message}");
        }
    }

    /// <summary>
    /// Scales the start of <paramref name="buffer"/> along the ramp that has <paramref name="left"/>
    /// of its <see cref="FadeInFrames"/> still to go, and returns what is left after this block.
    /// </summary>
    internal static int ApplyFadeIn(float[] buffer, int frames, int left)
    {
        int n = Math.Min(frames, left);
        for (int i = 0; i < n; i++)
        {
            float gain = (float)(FadeInFrames - left + i) / FadeInFrames;
            buffer[2 * i] *= gain;
            buffer[2 * i + 1] *= gain;
        }
        return left - n;
    }

    private void ReportOnce(string message)
    {
        if (_errorReported) return;
        _errorReported = true;
        try
        {
            Error?.Invoke(message);
        }
        catch
        {
            // A faulty handler must not stop the writer either.
        }
    }

    private void Append(float[] buffer, int frames)
    {
        long* writeFrame = (long*)(_base + OffWriteFrame);
        long w = Volatile.Read(ref *writeFrame);
        float* ring = (float*)(_base + RingOffset);
        for (int i = 0; i < frames; i++)
        {
            long idx = ((w + i) & RingMask) * 2;
            ring[idx] = buffer[2 * i];
            ring[idx + 1] = buffer[2 * i + 1];
        }
        Volatile.Write(ref *writeFrame, w + frames);
    }

    /// <summary>
    /// Stops the APO mixing (heartbeat 0, so it re-synchronises when the heartbeat comes
    /// back) and appends <see cref="LeadInSilenceFrames"/> of silence. Clears <paramref name="scratch"/>.
    /// </summary>
    private void WriteLeadInSilenceLocked(float[] scratch)
    {
        Volatile.Write(ref *(long*)(_base + OffAppHeartbeat), 0L);
        int chunk = scratch.Length / Channels;
        Array.Clear(scratch);
        for (int left = LeadInSilenceFrames; left > 0; left -= chunk)
            Append(scratch, Math.Min(left, chunk));
    }

    private ConnectResult TryConnect(float[] scratch)
    {
        // Asked 20 times a second while no program has the microphone open: without an exception.
        if (SectionMissing()) return ConnectResult.Missing;

        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? view = null;
        bool pointerAcquired = false;
        try
        {
            mmf = MemoryMappedFile.OpenExisting(_sectionName, MemoryMappedFileRights.ReadWrite);
            view = mmf.CreateViewAccessor(0, TotalBytes, MemoryMappedFileAccess.ReadWrite);
            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            pointerAcquired = true;
            ptr += view.PointerOffset;
            if (*(int*)(ptr + OffMagic) != Magic || *(int*)(ptr + OffVersion) != SharedMemoryLayout.Version ||
                *(int*)(ptr + OffRingFrames) != RingFrames)
            {
                throw new InvalidDataException("section not initialised yet, or an incompatible APO version");
            }
            if (TryBecomeWriter(ptr))
            {
                lock (_sync)
                {
                    _mmf = mmf;
                    _view = view;
                    _base = ptr;
                    // A previous MicPad may have left a fresh heartbeat and its last audio behind.
                    WriteLeadInSilenceLocked(scratch);
                }
                return ConnectResult.Connected;
            }
            Release();
            return ConnectResult.OtherWriter;
        }
        catch
        {
            // No access, a section smaller than expected, not initialised yet...: try again later.
            Release();
            return ConnectResult.Missing;
        }

        void Release()
        {
            if (pointerAcquired) view!.SafeMemoryMappedViewHandle.ReleasePointer();
            view?.Dispose();
            mmf?.Dispose();
        }
    }

    /// <summary>
    /// Puts this process in the header as the section's writer. Refused while another process
    /// is named there with a fresh heartbeat. A process id nobody wrote (0), this one's, or one
    /// whose heartbeat stopped (closed, crashed) is replaced.
    /// </summary>
    private bool TryBecomeWriter(byte* header)
    {
        ref int writer = ref *(int*)(header + OffAppProcessId);
        int current = Volatile.Read(ref writer);
        if (current != 0 && current != _pid)
        {
            long heartbeat = Volatile.Read(ref *(long*)(header + OffAppHeartbeat));
            long age = Environment.TickCount64 - heartbeat;
            if (heartbeat != 0 && age >= 0 && age < WriterAliveMs) return false;
        }
        return Interlocked.CompareExchange(ref writer, _pid, current) == current;
    }

    private bool SectionMissing()
    {
        IntPtr handle = OpenFileMappingW(FileMapRead, false, _sectionName);
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
            return false;
        }
        return Marshal.GetLastWin32Error() == ErrorFileNotFound;
    }

    /// <summary>Lets go of the section without touching it (it may be another writer's by now).</summary>
    private void DisconnectLocked()
    {
        if (_view != null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
        }
        _mmf?.Dispose();
        _view = null;
        _mmf = null;
        _base = null;
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1000);
        lock (_sync)
        {
            if (_base != null)
            {
                // Tell the APO right away that nobody is writing, so it does not keep re-reading
                // the last ~40 ms until the heartbeat times out, and let another MicPad take the
                // section. Only while it still is this process's: never another writer's heartbeat.
                ref int writer = ref *(int*)(_base + OffAppProcessId);
                if (Volatile.Read(ref writer) == _pid)
                {
                    Volatile.Write(ref *(long*)(_base + OffAppHeartbeat), 0L);
                    Interlocked.CompareExchange(ref writer, 0, _pid);
                }
            }
            DisconnectLocked();
        }
    }

    private const uint FileMapRead = 0x0004;
    private const int ErrorFileNotFound = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMappingW(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
