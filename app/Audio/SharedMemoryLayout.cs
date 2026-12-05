using System.Runtime.CompilerServices;

// The tests drive the ring writer, the monitor reader and the downmix directly.
[assembly: InternalsVisibleTo("MicPad.Tests")]

namespace MicPad.Audio;

/// <summary>
/// Mirror of apo/micpad_shared.h. Offsets are in bytes from the start of the section.
/// Only the fields the app uses are named here; the layout itself is the one in the header.
/// </summary>
internal static class SharedMemoryLayout
{
    public const string SectionName = @"Global\MicPadMixV1";
    public const string SectionNameEnv = "MICPAD_SHM_NAME"; // test override

    public const int Magic = 0x4441504D; // 'MPAD'
    public const int Version = 1;
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int RingFrames = 32768;
    public const long RingMask = RingFrames - 1;
    public const int MaxSlots = 16;
    public const int RingOffset = 4096;
    public const int TotalBytes = RingOffset + RingFrames * Channels * sizeof(float);

    // Header
    public const int OffMagic = 0;
    public const int OffVersion = 4;
    public const int OffRingFrames = 16;
    public const int OffWriteFrame = 24;
    public const int OffAppHeartbeat = 32;
    public const int OffAppProcessId = 40;
    // 48: reserved (was micGain). The app must never write it.
    public const int OffSlots = 96;
    public const int SlotSize = 64;

    // Slot. Written only by the APO; the app just reads. State: 0 = free, 1 = in use,
    // 2 = busy (an APO instance is claiming or releasing it right now, transient). Every
    // transition out of 1 goes through a compare-exchange to 2. Offset 48 (formerly reserved)
    // holds the owner token of the APO instance using the slot, so an instance only frees its
    // own slot. Only state == 1 counts as a listener; 2 is skipped like a free slot.
    public const int SlotState = 0;
    public const int SlotHeartbeat = 16;

    /// <summary>A slot counts as a live listener if it was processed this recently.</summary>
    public const long SlotAliveMs = 1500;

    /// <summary>
    /// A writer whose heartbeat is older than this is gone: MICPAD_APP_TIMEOUT_MS in
    /// apo/micpad_shared.h, after which the APO stops mixing, too.
    /// </summary>
    public const long WriterAliveMs = 500;
}
