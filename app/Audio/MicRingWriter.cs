using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using static MicPad.Audio.SharedMemoryLayout;

namespace MicPad.Audio;

/// <summary>Snapshot of what the APO side reports through the shared section.</summary>
public readonly record struct MicLinkStatus(bool Connected, int Listeners);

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
    private readonly RenderCallback _render;
    private readonly string _sectionName;
    private readonly object _sync = new();
    private Thread? _thread;
    private volatile bool _running;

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
            if (_base == null) return new MicLinkStatus(false, 0);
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
        var buffer = new float[MaxChunk * Channels];
        using var timer = new HighResTimer();
        var clock = Stopwatch.StartNew();
        long produced = 0;
        long lastConnectAttempt = -10_000;
        int pid = Environment.ProcessId;

        while (_running)
        {
            timer.Wait(4);

            long elapsedMs = clock.ElapsedMilliseconds;
            if (_base == null && elapsedMs - lastConnectAttempt >= 1000)
            {
                lastConnectAttempt = elapsedMs;
                TryConnect();
            }

            long target = clock.ElapsedTicks * SampleRate / Stopwatch.Frequency;
            long due = target - produced;
            if (due > SampleRate / 4)
            {
                // The thread was starved (sleep, debugger...). Skip ahead instead of bursting.
                produced = target - SampleRate / 100;
                due = SampleRate / 100;
            }

            while (due > 0)
            {
                int n = (int)Math.Min(due, MaxChunk);
                _render(buffer, n);
                lock (_sync)
                {
                    if (_base != null) Append(buffer, n);
                }
                due -= n;
                produced += n;
            }

            lock (_sync)
            {
                if (_base != null)
                {
                    *(int*)(_base + OffAppProcessId) = pid;
                    Volatile.Write(ref *(long*)(_base + OffAppHeartbeat), Environment.TickCount64);
                }
            }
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

    private void TryConnect()
    {
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            mmf = MemoryMappedFile.OpenExisting(_sectionName, MemoryMappedFileRights.ReadWrite);
            view = mmf.CreateViewAccessor(0, TotalBytes, MemoryMappedFileAccess.ReadWrite);
            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            ptr += view.PointerOffset;
            if (*(int*)(ptr + OffMagic) != Magic || *(int*)(ptr + OffVersion) != SharedMemoryLayout.Version ||
                *(int*)(ptr + OffRingFrames) != RingFrames)
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
                view.Dispose();
                mmf.Dispose();
                return; // not initialised yet, or an incompatible APO version
            }
            lock (_sync)
            {
                _mmf = mmf;
                _view = view;
                _base = ptr;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or IOException)
        {
            view?.Dispose();
            mmf?.Dispose();
        }
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1000);
        lock (_sync)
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
    }
}
