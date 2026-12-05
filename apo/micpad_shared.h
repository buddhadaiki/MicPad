// MicPad shared-memory protocol (v1).
//
// One named section is shared between:
//   - the MicPad app (single writer): mixes the sounds at 48 kHz stereo float and
//     appends them to a ring buffer, publishing `writeFrame` after each chunk;
//   - every MicPad APO instance running inside audiodg.exe (many readers): each
//     instance keeps its own fractional read cursor, resamples to its stream rate
//     and adds the ring audio to the microphone signal.
//
// The APO (LocalService, has SeCreateGlobalPrivilege) creates the section with an
// explicit DACL that lets interactive users open it; the app only opens it.
//
// Keep this file in sync with app/Audio/SharedMemoryLayout.cs.
#pragma once
#include <windows.h>
#include <stddef.h>

#define MICPAD_SHM_NAME          L"Global\\MicPadMixV1"
#define MICPAD_SHM_NAME_ENV      L"MICPAD_SHM_NAME"   // test override only
#define MICPAD_MAGIC             0x4441504Du           // 'MPAD'
#define MICPAD_VERSION           1
#define MICPAD_RATE              48000
#define MICPAD_CHANNELS          2
#define MICPAD_RING_FRAMES       32768                 // power of two, ~683 ms
#define MICPAD_RING_MASK         (MICPAD_RING_FRAMES - 1)
#define MICPAD_MAX_SLOTS         16
#define MICPAD_RING_OFFSET       4096
#define MICPAD_SHM_BYTES         (MICPAD_RING_OFFSET + MICPAD_RING_FRAMES * MICPAD_CHANNELS * sizeof(float))

// The APO ignores the ring when the app has not refreshed its heartbeat lately.
#define MICPAD_APP_TIMEOUT_MS    500
// A slot whose heartbeat is older than this is considered abandoned.
#define MICPAD_SLOT_TIMEOUT_MS   3000

#pragma pack(push, 8)

// Status record that each APO instance keeps updated (64 bytes).
typedef struct MicPadSlot {
    volatile LONG   state;            // 0 = free, 1 = in use, 2 = being claimed/released (transient)
    volatile LONG   sampleRate;       // stream rate of this APO instance
    volatile LONG   channels;         // stream channel count
    volatile LONG   processId;        // audiodg.exe PID
    volatile LONG64 heartbeatMs;      // GetTickCount64() at the last APOProcess
    volatile LONG64 framesProcessed;
    volatile LONG64 readFrame;        // integer part of the read cursor (diagnostics)
    volatile LONG   underruns;        // times the ring ran dry (or the cursor was re-synchronised)
    volatile LONG   mixing;           // 1 while the ring is being mixed in
    volatile LONG   owner;            // claim token of the APO instance using the slot (was reserved0)
    volatile LONG   reserved1;
    volatile LONG64 reserved2;
} MicPadSlot;

typedef struct MicPadHeader {
    volatile LONG   magic;            // 0   set last by the creator
    volatile LONG   version;          // 4
    volatile LONG   sampleRate;       // 8   always MICPAD_RATE
    volatile LONG   channels;         // 12  always MICPAD_CHANNELS
    volatile LONG   ringFrames;       // 16
    volatile LONG   ringOffset;       // 20
    volatile LONG64 writeFrame;       // 24  total frames written by the app (monotonic)
    volatile LONG64 appHeartbeatMs;   // 32  GetTickCount64() of the app writer
    volatile LONG   appProcessId;     // 40  the app that writes the ring. One writer at a time: an app
                                      //     only takes over a writer whose heartbeat stopped.
    volatile LONG   flags;            // 44  reserved
    volatile float  reservedMicGain;  // 48  reserved (was micGain). Ignored by the APO: the voice
                                      //     always passes unchanged (a block with a sound added goes
                                      //     through the limiter). Initialised to 1.0 for old builds.
    volatile LONG   reserved[11];     // 52..95
    MicPadSlot      slots[MICPAD_MAX_SLOTS]; // 96..1119
} MicPadHeader;

#pragma pack(pop)

static_assert(sizeof(MicPadSlot) == 64, "slot layout");
static_assert(sizeof(MicPadHeader) == 96 + 64 * MICPAD_MAX_SLOTS, "header layout");
static_assert(sizeof(MicPadHeader) <= MICPAD_RING_OFFSET, "header must fit before the ring");

// Byte offsets shared with app/Audio/SharedMemoryLayout.cs (Off* and Slot* constants).
static_assert(offsetof(MicPadHeader, magic) == 0, "OffMagic");
static_assert(offsetof(MicPadHeader, version) == 4, "OffVersion");
static_assert(offsetof(MicPadHeader, sampleRate) == 8, "header sampleRate");
static_assert(offsetof(MicPadHeader, channels) == 12, "header channels");
static_assert(offsetof(MicPadHeader, ringFrames) == 16, "OffRingFrames");
static_assert(offsetof(MicPadHeader, ringOffset) == 20, "header ringOffset");
static_assert(offsetof(MicPadHeader, writeFrame) == 24, "OffWriteFrame");
static_assert(offsetof(MicPadHeader, appHeartbeatMs) == 32, "OffAppHeartbeat");
static_assert(offsetof(MicPadHeader, appProcessId) == 40, "OffAppProcessId");
static_assert(offsetof(MicPadHeader, flags) == 44, "header flags");
static_assert(offsetof(MicPadHeader, reservedMicGain) == 48, "header reservedMicGain");
static_assert(offsetof(MicPadHeader, reserved) == 52, "header reserved");
static_assert(offsetof(MicPadHeader, slots) == 96, "OffSlots");
static_assert(offsetof(MicPadSlot, state) == 0, "SlotState");
static_assert(offsetof(MicPadSlot, sampleRate) == 4, "slot sampleRate");
static_assert(offsetof(MicPadSlot, channels) == 8, "slot channels");
static_assert(offsetof(MicPadSlot, processId) == 12, "slot processId");
static_assert(offsetof(MicPadSlot, heartbeatMs) == 16, "SlotHeartbeat");
static_assert(offsetof(MicPadSlot, framesProcessed) == 24, "slot framesProcessed");
static_assert(offsetof(MicPadSlot, readFrame) == 32, "slot readFrame");
static_assert(offsetof(MicPadSlot, underruns) == 40, "slot underruns");
static_assert(offsetof(MicPadSlot, mixing) == 44, "slot mixing");
static_assert(offsetof(MicPadSlot, owner) == 48, "slot owner");
static_assert(offsetof(MicPadSlot, reserved1) == 52, "slot reserved1");
static_assert(offsetof(MicPadSlot, reserved2) == 56, "slot reserved2");

static inline float* MicPadRing(MicPadHeader* h) {
    return reinterpret_cast<float*>(reinterpret_cast<BYTE*>(h) + MICPAD_RING_OFFSET);
}
