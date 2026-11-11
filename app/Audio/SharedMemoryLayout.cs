namespace MicPad.Audio;

/// <summary>
/// Mirror of apo/micpad_shared.h. Offsets are in bytes from the start of the section.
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
    public const int OffMicGain = 48;
    public const int OffSlots = 96;
    public const int SlotSize = 64;

    // Slot
    public const int SlotState = 0;
    public const int SlotSampleRate = 4;
    public const int SlotChannels = 8;
    public const int SlotHeartbeat = 16;
    public const int SlotUnderruns = 40;
    public const int SlotMixing = 44;

    /// <summary>A slot counts as a live listener if it was processed this recently.</summary>
    public const long SlotAliveMs = 1500;
}
