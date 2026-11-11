using System.Runtime;
using System.Runtime.InteropServices;

namespace MicPad.Audio;

/// <summary>
/// Keeps the mic writer on time. The APO reads only ~40 ms behind what the app wrote, so
/// a longer stall becomes a glitch on the real microphone. Every call fails silently:
/// without these hints the app still works, just with less margin.
/// </summary>
internal static class RealtimeTuning
{
    private const int ProcessPowerThrottling = 4; // PROCESS_INFORMATION_CLASS
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint PowerThrottlingExecutionSpeed = 0x1;
    private const uint PowerThrottlingIgnoreTimerResolution = 0x4;

    private static int _processConfigured;

    /// <summary>
    /// Opts the process out of EcoQoS / power throttling (which slows timers and the CPU
    /// when the window is in the background) and asks the GC to avoid blocking collections.
    /// </summary>
    public static void ConfigureProcess()
    {
        if (Interlocked.Exchange(ref _processConfigured, 1) == 1) return;
        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = PowerThrottlingCurrentVersion,
                ControlMask = PowerThrottlingExecutionSpeed | PowerThrottlingIgnoreTimerResolution,
                StateMask = 0, // controlled, and off
            };
            SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch
        {
            // Older Windows: no power throttling to turn off.
        }
        try
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        }
        catch
        {
            // Not available with this GC configuration.
        }
    }

    /// <summary>Registers the calling thread with MMCSS as "Pro Audio". Returns a handle for <see cref="LeaveProAudio"/>.</summary>
    public static IntPtr EnterProAudio()
    {
        try
        {
            uint taskIndex = 0;
            return AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    public static void LeaveProAudio(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            AvRevertMmThreadCharacteristics(handle);
        }
        catch
        {
            // ignore
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass,
        ref ProcessPowerThrottlingState information, uint size);

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
