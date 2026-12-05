// MicPad APO: a capture effect (registered as an endpoint effect, EFX) that adds the sounds
// published by the MicPad app (shared-memory ring buffer, 48 kHz stereo float) to the
// microphone signal.
//
// It runs inside audiodg.exe. Everything in APOProcess is real-time safe: no locks,
// no allocations, no logging, no system calls besides GetTickCount64, and bounded loops
// whatever the shared memory contains.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <sddl.h>
#include <audioenginebaseapo.h>
#include <pmmintrin.h>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <new>

#include "micpad_shared.h"

// Every object whose vtable lives in this DLL (APOs and the media types suggested by
// IsInputFormatSupported) keeps it loaded: see DllCanUnloadNow.
static volatile LONG g_objects = 0;
#define MICPAD_OBJECT_CREATED() InterlockedIncrement(&g_objects)
#define MICPAD_OBJECT_DESTROYED() InterlockedDecrement(&g_objects)
#include "simple_media_type.h"

// {BB6DD259-C6E6-406E-8D61-222D6CE86900}
static const CLSID CLSID_MicPadApo =
    {0xbb6dd259, 0xc6e6, 0x406e, {0x8d, 0x61, 0x22, 0x2d, 0x6c, 0xe8, 0x69, 0x00}};
static const wchar_t* kClsidString = L"{BB6DD259-C6E6-406E-8D61-222D6CE86900}";
static const wchar_t* kFriendlyName = L"MicPad";
static const wchar_t* kCopyright = L"MicPad (open source)";
static const UINT32 kApoFlags = APO_FLAG_SAMPLESPERFRAME_MUST_MATCH |
                                APO_FLAG_FRAMESPERSECOND_MUST_MATCH |
                                APO_FLAG_BITSPERSAMPLE_MUST_MATCH;

// Section DACL: SYSTEM, LocalService, NetworkService and Administrators full control;
// interactive users may map it read/write (the MicPad app).
static const wchar_t* kSectionSddl =
    L"D:(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;NS)(A;;GA;;;BA)(A;;GRGW;;;IU)";

static HMODULE g_module = nullptr;
static volatile LONG g_serverLocks = 0;

// Diagnostics: debug output plus %ProgramData%\MicPad\apo\apo.log (the installer creates that
// folder writable by LocalService). Never called from APOProcess. At most kLogLinesPerWindow
// lines every kLogWindowMs (audiodg lives for days, the log must not go mute for good), and
// the file is rotated to apo.old.log when it reaches kMaxLogBytes. While the rotation cannot
// happen (a reader holds one of the files without delete sharing) the lines still go to
// apo.log, up to kMaxLogBytes * kLogOverflowFactor.
static const LONG kLogLinesPerWindow = 100;
static const ULONGLONG kLogWindowMs = 10 * 60 * 1000;
static const LONGLONG kMaxLogBytes = 1024 * 1024;
static const LONGLONG kLogOverflowFactor = 4;
static SRWLOCK g_logLock = SRWLOCK_INIT;
static ULONGLONG g_logWindowStart = 0;  // all three guarded by g_logLock
static LONG g_logLines = 0;
static LONG g_logDropped = 0;

static bool LogPath(wchar_t (&path)[MAX_PATH], const wchar_t* file) {
    wchar_t dir[MAX_PATH];
    DWORD n = ExpandEnvironmentStringsW(L"%ProgramData%\\MicPad\\apo\\", dir, MAX_PATH);
    if (n == 0 || n > MAX_PATH || dir[0] == L'%') wcscpy_s(dir, L"C:\\ProgramData\\MicPad\\apo\\");
    return swprintf_s(path, L"%s%s", dir, file) > 0;
}

// Opens the log for appending without following links: a symlink, junction or hard link
// planted as apo.log would otherwise redirect writes made as LocalService.
static HANDLE OpenLogFile(const wchar_t* path) {
    HANDLE f = CreateFileW(path, FILE_APPEND_DATA | FILE_READ_ATTRIBUTES,
                           FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_ALWAYS,
                           FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (f == INVALID_HANDLE_VALUE) return f;
    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(f, &info) ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0 ||
        info.nNumberOfLinks > 1) {
        CloseHandle(f);
        return INVALID_HANDLE_VALUE;
    }
    return f;
}

// Called with g_logLock held.
static void AppendToLogFile(const wchar_t* line) {
    wchar_t path[MAX_PATH];
    if (!LogPath(path, L"apo.log")) return;
    HANDLE f = OpenLogFile(path);
    if (f == INVALID_HANDLE_VALUE) return;
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(f, &size)) {
        CloseHandle(f);
        return;
    }
    if (size.QuadPart >= kMaxLogBytes) {
        CloseHandle(f);
        wchar_t old[MAX_PATH];
        const bool rotated = LogPath(old, L"apo.old.log") && MoveFileExW(path, old, MOVEFILE_REPLACE_EXISTING);
        if (!rotated && size.QuadPart >= kMaxLogBytes * kLogOverflowFactor) return;
        f = OpenLogFile(path);
        if (f == INVALID_HANDLE_VALUE) return;
    }
    SYSTEMTIME t;
    GetLocalTime(&t);
    wchar_t full[700];
    int len = swprintf_s(full, L"%04u-%02u-%02u %02u:%02u:%02u.%03u pid %lu  %s\r\n", t.wYear, t.wMonth,
                         t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, GetCurrentProcessId(), line);
    if (len > 0) {
        char utf8[2100];
        int bytes = WideCharToMultiByte(CP_UTF8, 0, full, len, utf8, sizeof(utf8), nullptr, nullptr);
        DWORD written = 0;
        if (bytes > 0) WriteFile(f, utf8, static_cast<DWORD>(bytes), &written, nullptr);
    }
    CloseHandle(f);
}

static void Log(const wchar_t* fmt, ...) {
    wchar_t buf[512];
    va_list args;
    va_start(args, fmt);
    int n = _vsnwprintf_s(buf, _countof(buf), _TRUNCATE, fmt, args);
    va_end(args);
    if (n <= 0) return;

    AcquireSRWLockExclusive(&g_logLock);
    const ULONGLONG now = GetTickCount64();
    if (g_logWindowStart == 0 || now - g_logWindowStart >= kLogWindowMs) {
        if (g_logDropped > 0) {
            wchar_t note[96];
            swprintf_s(note, L"(%ld log lines suppressed in the last window)", g_logDropped);
            AppendToLogFile(note);
        }
        g_logWindowStart = now;
        g_logLines = 0;
        g_logDropped = 0;
    }
    if (g_logLines < kLogLinesPerWindow) {
        ++g_logLines;
        OutputDebugStringW(L"[MicPadApo] ");
        OutputDebugStringW(buf);
        OutputDebugStringW(L"\n");
        AppendToLogFile(buf);
    } else {
        ++g_logDropped;
    }
    ReleaseSRWLockExclusive(&g_logLock);
}

// Per-process budgets for chatty messages: audiodg creates dozens of short-lived
// "discovery" instances every time the audio service starts.
static volatile LONG g_classObjectLogs = 0;
static volatile LONG g_createLogs = 0;
static volatile LONG g_discoveryLogs = 0;
static volatile LONG g_qiLogs = 0;
static bool Budget(volatile LONG* counter, LONG max) { return InterlockedIncrement(counter) <= max; }

static volatile LONG g_claimSeq = 0;  // makes slot owner tokens unique within the process

static void Describe(IAudioMediaType* type, wchar_t* out, size_t cch);

static bool GetFormat(IAudioMediaType* type, UNCOMPRESSEDAUDIOFORMAT* fmt) {
    if (!type) return false;
    BOOL compressed = TRUE;
    if (FAILED(type->IsCompressedFormat(&compressed)) || compressed) return false;
    return SUCCEEDED(type->GetUncompressedAudioFormat(fmt));
}

static void Describe(IAudioMediaType* type, wchar_t* out, size_t cch) {
    UNCOMPRESSEDAUDIOFORMAT f{};
    if (!type) {
        swprintf_s(out, cch, L"(none)");
    } else if (!GetFormat(type, &f)) {
        swprintf_s(out, cch, L"(compressed/unknown)");
    } else {
        swprintf_s(out, cch, L"%lu ch %.0f Hz %lu/%lu bit %s", f.dwSamplesPerFrame, f.fFramesPerSecond,
                   f.dwValidBitsPerSample, f.dwBytesPerSampleContainer * 8,
                   f.guidFormatType == MICPAD_SUBTYPE_IEEE_FLOAT ? L"float" : L"int");
    }
}

static bool IsFloat32(const UNCOMPRESSEDAUDIOFORMAT& f) {
    return f.guidFormatType == MICPAD_SUBTYPE_IEEE_FLOAT && f.dwBytesPerSampleContainer == 4 &&
           f.dwValidBitsPerSample == 32 && f.dwSamplesPerFrame >= 1 &&
           f.dwSamplesPerFrame <= 64 && f.fFramesPerSecond >= 4000.0f &&
           f.fFramesPerSecond <= 768000.0f;
}

static bool SameFormat(const UNCOMPRESSEDAUDIOFORMAT& a, const UNCOMPRESSEDAUDIOFORMAT& b) {
    return a.guidFormatType == b.guidFormatType && a.dwSamplesPerFrame == b.dwSamplesPerFrame &&
           a.dwBytesPerSampleContainer == b.dwBytesPerSampleContainer &&
           a.dwValidBitsPerSample == b.dwValidBitsPerSample &&
           std::fabs(a.fFramesPerSecond - b.fFramesPerSecond) < 0.5f;
}

static inline LONG64 AtomicLoad64(volatile LONG64* p) {
    return InterlockedCompareExchange64(p, 0, 0);
}

// ---- Real-time helpers (APOProcess) -----------------------------------------------
static const double kFadeSeconds = 0.005;               // mix gain ramp when sounds start/stop
static const double kTargetLead = MICPAD_RATE * 0.040;  // cursor trails the writer by ~40 ms
static const double kMaxLead = MICPAD_RATE * 0.25;      // more than this: overflow, resync
static const LONG64 kMaxWriteFrame = 1LL << 62;         // millions of years at 48 kHz: garbage
static const LONG64 kHeartbeatSkewMs = 50;              // tolerated app heartbeat in the future
static const float kLimiterKnee = 0.8f;
static const double kLimiterHoldSeconds = 0.2;  // limiter stays on this long after the last sound
static const double kLimiterRampSeconds = 0.01; // and fades in and out over this, never in a step

// Turns on flush-to-zero and denormals-are-zero for the scope; restores MXCSR on exit.
class DenormalGuard {
public:
    DenormalGuard() : m_saved(_mm_getcsr()) { _mm_setcsr(m_saved | _MM_FLUSH_ZERO_ON | _MM_DENORMALS_ZERO_ON); }
    ~DenormalGuard() { _mm_setcsr(m_saved); }
    DenormalGuard(const DenormalGuard&) = delete;
    DenormalGuard& operator=(const DenormalGuard&) = delete;

private:
    unsigned int m_saved;
};

// 4-point, 3rd-order Hermite (Catmull-Rom) interpolation between x0 and x1, t in [0, 1).
static inline float Hermite(float xm1, float x0, float x1, float x2, float t) {
    const float c1 = 0.5f * (x1 - xm1);
    const float c2 = xm1 - 2.5f * x0 + 2.0f * x1 - 0.5f * x2;
    const float c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
    return ((c3 * t + c2) * t + c1) * t + x0;
}

// Ring samples come from another process: NaN becomes silence and absurd values are
// bounded before they reach the voice.
static inline float CleanSample(float x) {
    if (x >= -4.0f && x <= 4.0f) return x;
    return x > 4.0f ? 4.0f : (x < -4.0f ? -4.0f : 0.0f);
}

// Soft limiter: bit-exact up to |x| = kLimiterKnee, then a rational curve with slope 1 at
// the knee that approaches 1.0 and never exceeds it. NaN -> 0, +-Inf -> +-1.
static inline float SoftLimit(float x) {
    const float a = std::fabs(x);
    if (a <= kLimiterKnee) return x;
    if (a != a) return 0.0f;
    float y = 1.0f;
    if (a <= 1.0e30f) {  // beyond that (and for Inf) the curve is 1.0 to float precision
        const float u = (a - kLimiterKnee) * (1.0f / (1.0f - kLimiterKnee));
        y = kLimiterKnee + (1.0f - kLimiterKnee) * (u / (1.0f + u));
        if (y > 1.0f) y = 1.0f;
    }
    return x < 0.0f ? -y : y;
}

// The audio engine creates APOs as COM aggregates (CreateInstance with an outer IUnknown),
// so the object has two IUnknowns: the non-delegating one below (handed to the outer object)
// and the delegating one every interface inherits, which forwards to m_outer.
class MicPadApo final : public IAudioProcessingObject,
                        public IAudioProcessingObjectRT,
                        public IAudioProcessingObjectConfiguration,
                        public IAudioSystemEffects2 {
public:
    explicit MicPadApo(IUnknown* outer) : m_inner(this), m_outer(outer ? outer : &m_inner) {
        InterlockedIncrement(&g_objects);
    }

    IUnknown* Inner() { return &m_inner; }

    // ---- IUnknown (delegating) ----------------------------------------------------
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override { return m_outer->QueryInterface(riid, ppv); }
    STDMETHODIMP_(ULONG) AddRef() override { return m_outer->AddRef(); }
    STDMETHODIMP_(ULONG) Release() override { return m_outer->Release(); }

    // ---- IUnknown (non-delegating) ------------------------------------------------
    HRESULT NonDelegatingQueryInterface(REFIID riid, void** ppv) {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (riid == __uuidof(IUnknown)) {
            *ppv = &m_inner;
            m_inner.AddRef();
            return S_OK;
        }
        if (riid == __uuidof(IAudioProcessingObject))
            *ppv = static_cast<IAudioProcessingObject*>(this);
        else if (riid == __uuidof(IAudioProcessingObjectRT))
            *ppv = static_cast<IAudioProcessingObjectRT*>(this);
        else if (riid == __uuidof(IAudioProcessingObjectConfiguration))
            *ppv = static_cast<IAudioProcessingObjectConfiguration*>(this);
        else if (riid == __uuidof(IAudioSystemEffects))
            *ppv = static_cast<IAudioSystemEffects*>(static_cast<IAudioSystemEffects2*>(this));
        else if (riid == __uuidof(IAudioSystemEffects2))
            *ppv = static_cast<IAudioSystemEffects2*>(this);
        else {
            // Optional interfaces newer Windows versions probe for (IAudioSystemEffects3,
            // notifications, logging service...). Not needed; log the first few per process.
            if (Budget(&g_qiLogs, 10)) {
                wchar_t iid[64];
                StringFromGUID2(riid, iid, _countof(iid));
                Log(L"QueryInterface(%p): no %s", this, iid);
            }
            return E_NOINTERFACE;
        }
        static_cast<IUnknown*>(*ppv)->AddRef();  // through the delegating AddRef, per COM rules
        return S_OK;
    }
    ULONG NonDelegatingAddRef() { return InterlockedIncrement(&m_ref); }
    ULONG NonDelegatingRelease() {
        ULONG r = InterlockedDecrement(&m_ref);
        if (r == 0) delete this;
        return r;
    }

    // ---- IAudioProcessingObject -------------------------------------------------
    STDMETHODIMP Reset() override {
        StopMixing();
        return S_OK;
    }
    STDMETHODIMP GetLatency(HNSTIME* pTime) override {
        if (!pTime) return E_POINTER;
        *pTime = 0;
        return S_OK;
    }
    STDMETHODIMP GetRegistrationProperties(APO_REG_PROPERTIES** ppRegProps) override {
        if (!ppRegProps) return E_POINTER;
        auto* p = static_cast<APO_REG_PROPERTIES*>(CoTaskMemAlloc(sizeof(APO_REG_PROPERTIES)));
        if (!p) return E_OUTOFMEMORY;
        ZeroMemory(p, sizeof(*p));
        p->clsid = CLSID_MicPadApo;
        p->Flags = static_cast<APO_FLAG>(kApoFlags);
        wcscpy_s(p->szFriendlyName, kFriendlyName);
        wcscpy_s(p->szCopyrightInfo, kCopyright);
        p->u32MajorVersion = 1;
        p->u32MinorVersion = 0;
        p->u32MinInputConnections = 1;
        p->u32MaxInputConnections = 1;
        p->u32MinOutputConnections = 1;
        p->u32MaxOutputConnections = 1;
        p->u32MaxInstances = 0xffffffff;
        p->u32NumAPOInterfaces = 1;
        p->iidAPOInterfaceList[0] = __uuidof(IAudioProcessingObject);
        *ppRegProps = p;
        return S_OK;
    }
    STDMETHODIMP Initialize(UINT32 cbDataSize, BYTE* pbyData) override {
        if (m_initialized) return APOERR_ALREADY_INITIALIZED;
        // audiodg passes APOInitSystemEffects / 2 / 3. Only the base header is read, and a
        // size that differs from what this build expects is accepted (newer Windows versions
        // grow these structs).
        if (cbDataSize != 0 && !pbyData) return E_INVALIDARG;
        UINT32 baseSize = 0;
        if (pbyData && cbDataSize >= sizeof(APOInitBaseStruct))
            baseSize = reinterpret_cast<APOInitBaseStruct*>(pbyData)->cbSize;
        if (pbyData && cbDataSize >= sizeof(APOInitSystemEffects2)) {
            auto* init2 = reinterpret_cast<APOInitSystemEffects2*>(pbyData);
            // Discovery instances only answer questions (formats, effect lists) and are
            // released right away; they never process audio.
            m_discovery = init2->InitializeForDiscoveryOnly != FALSE;
            if (!m_discovery || Budget(&g_discoveryLogs, 2)) {
                wchar_t mode[64];
                StringFromGUID2(init2->AudioProcessingMode, mode, _countof(mode));
                Log(L"Initialize(%p): %u bytes, mode %s%s", this, cbDataSize, mode,
                    m_discovery ? L", discovery only" : L"");
            }
        } else {
            Log(L"Initialize(%p): %u bytes (base %u)", this, cbDataSize, baseSize);
        }
        m_initialized = true;
        // Processing instances create the ring now, so the app can connect before the
        // first stream starts.
        if (!m_discovery) OpenSharedMemory();
        return S_OK;
    }
    STDMETHODIMP IsInputFormatSupported(IAudioMediaType* pOpposite, IAudioMediaType* pRequested,
                                        IAudioMediaType** ppSupported) override {
        return CheckFormat(pOpposite, pRequested, ppSupported);
    }
    STDMETHODIMP IsOutputFormatSupported(IAudioMediaType* pOpposite, IAudioMediaType* pRequested,
                                         IAudioMediaType** ppSupported) override {
        return CheckFormat(pOpposite, pRequested, ppSupported);
    }
    STDMETHODIMP GetInputChannelCount(UINT32* pu32ChannelCount) override {
        if (!pu32ChannelCount) return E_POINTER;
        *pu32ChannelCount = m_channels;
        return S_OK;
    }

    // ---- IAudioProcessingObjectConfiguration ------------------------------------
    STDMETHODIMP LockForProcess(UINT32 nIn, APO_CONNECTION_DESCRIPTOR** ppIn, UINT32 nOut,
                                APO_CONNECTION_DESCRIPTOR** ppOut) override {
        if (!m_initialized) return APOERR_NOT_INITIALIZED;
        if (m_locked) return E_UNEXPECTED;
        if (nIn != 1 || nOut != 1 || !ppIn || !ppOut || !ppIn[0] || !ppOut[0]) return E_INVALIDARG;
        UNCOMPRESSEDAUDIOFORMAT fi{}, fo{};
        if (!GetFormat(ppIn[0]->pFormat, &fi) || !GetFormat(ppOut[0]->pFormat, &fo) ||
            !IsFloat32(fi) || !SameFormat(fi, fo)) {
            wchar_t a[96], b[96];
            Describe(ppIn[0]->pFormat, a, _countof(a));
            Describe(ppOut[0]->pFormat, b, _countof(b));
            Log(L"LockForProcess(%p): unsupported format in=[%s] out=[%s]", this, a, b);
            return APOERR_FORMAT_NOT_SUPPORTED;
        }
        m_channels = fi.dwSamplesPerFrame;
        m_rate = fi.fFramesPerSecond;
        StopMixing();
        m_underruns = 0;
        OpenSharedMemory();
        ClaimSlot();
        m_locked = true;
        m_framesTotal = 0;
        m_framesMixed = 0;
        Log(L"LockForProcess(%p): %u ch @ %.0f Hz, slot %d, shm %s", this, m_channels, m_rate, m_slot,
            m_shm ? L"ok" : L"missing");
        return S_OK;
    }
    STDMETHODIMP UnlockForProcess() override {
        if (!m_locked) return APOERR_NOT_INITIALIZED;
        Log(L"UnlockForProcess(%p): %lld frames processed, %lld with sounds mixed, %ld underruns", this,
            m_framesTotal, m_framesMixed, m_underruns);
        ReleaseSlot();
        m_locked = false;
        return S_OK;
    }

    // ---- IAudioProcessingObjectRT -----------------------------------------------
    STDMETHODIMP_(void) APOProcess(UINT32 nIn, APO_CONNECTION_PROPERTY** ppIn, UINT32 nOut,
                                   APO_CONNECTION_PROPERTY** ppOut) override {
        const DenormalGuard denormals;  // FTZ/DAZ for this call, MXCSR restored on every return
        if (!m_locked || nIn < 1 || nOut < 1 || !ppIn || !ppOut) return;
        APO_CONNECTION_PROPERTY* in = ppIn[0];
        APO_CONNECTION_PROPERTY* out = ppOut[0];
        const UINT32 frames = in->u32ValidFrameCount;
        const UINT32 ch = m_channels;
        const size_t samples = static_cast<size_t>(frames) * ch;
        const float* src = reinterpret_cast<const float*>(in->pBuffer);
        float* dst = reinterpret_cast<float*>(out->pBuffer);
        const bool inSilent = in->u32BufferFlags == BUFFER_SILENT;
        const LONG64 now = static_cast<LONG64>(GetTickCount64());

        MicPadHeader* h = m_shm;
        bool canMix = false;
        if (h && h->magic == static_cast<LONG>(MICPAD_MAGIC) && h->version == MICPAD_VERSION) {
            // Both positive, so the subtraction cannot overflow; a heartbeat in the future is
            // garbage (same clock as ours) and must not keep the mixing on.
            const LONG64 hb = AtomicLoad64(&h->appHeartbeatMs);
            const LONG64 age = hb > 0 ? now - hb : MICPAD_APP_TIMEOUT_MS;
            canMix = age >= -kHeartbeatSkewMs && age < MICPAD_APP_TIMEOUT_MS;
        }

        // The voice always passes unchanged; only a block a sound was added to goes through
        // the limiter (MixRing).
        if (inSilent) {
            std::memset(dst, 0, samples * sizeof(float));
        } else if (dst != src) {
            std::memcpy(dst, src, samples * sizeof(float));
        }

        bool mixed = false;
        bool audible = false;
        if (h && frames > 0) {
            mixed = MixRing(h, dst, frames, ch, canMix, audible);
            if (mixed) m_framesMixed += frames;
        } else if (!h) {
            StopMixing();
        }
        Limit(dst, frames, ch, audible);
        m_framesTotal += frames;

        out->u32ValidFrameCount = frames;
        out->u32BufferFlags = (inSilent && !mixed) ? BUFFER_SILENT : BUFFER_VALID;

        if (h && m_slot >= 0) {
            MicPadSlot& s = h->slots[m_slot];
            if (s.owner != m_slotToken) {
                m_slot = -1;  // taken over after we stopped processing for too long
            } else {
                s.heartbeatMs = now;
                s.framesProcessed += frames;
                s.readFrame = m_posInt;
                s.mixing = mixed ? 1 : 0;
                s.underruns = m_underruns;
            }
        }
    }
    STDMETHODIMP_(UINT32) CalcInputFrames(UINT32 u32OutputFrameCount) override {
        return u32OutputFrameCount;
    }
    STDMETHODIMP_(UINT32) CalcOutputFrames(UINT32 u32InputFrameCount) override {
        return u32InputFrameCount;
    }

    // ---- IAudioSystemEffects2 ---------------------------------------------------
    STDMETHODIMP GetEffectsList(LPGUID* ppEffectsIds, UINT* pcEffects, HANDLE) override {
        if (!ppEffectsIds || !pcEffects) return E_POINTER;
        *ppEffectsIds = nullptr;
        *pcEffects = 0;
        return S_OK;
    }

private:
    ~MicPadApo() {
        ReleaseSlot();
        if (m_shm) UnmapViewOfFile(m_shm);
        if (m_section) CloseHandle(m_section);
        InterlockedDecrement(&g_objects);
    }

    HRESULT CheckFormat(IAudioMediaType* pOpposite, IAudioMediaType* pRequested,
                        IAudioMediaType** ppSupported) {
        HRESULT hr = CheckFormatCore(pOpposite, pRequested, ppSupported);
        if (!m_discovery && m_formatLogs < 6) {
            ++m_formatLogs;
            wchar_t a[96], b[96];
            Describe(pRequested, a, _countof(a));
            Describe(pOpposite, b, _countof(b));
            Log(L"IsFormatSupported(%p): requested=[%s] opposite=[%s] -> 0x%08lX", this, a, b, hr);
        }
        return hr;
    }

    HRESULT CheckFormatCore(IAudioMediaType* pOpposite, IAudioMediaType* pRequested,
                            IAudioMediaType** ppSupported) {
        if (!pRequested || !ppSupported) return E_POINTER;
        *ppSupported = nullptr;
        UNCOMPRESSEDAUDIOFORMAT req{};
        if (!GetFormat(pRequested, &req)) return APOERR_FORMAT_NOT_SUPPORTED;

        UNCOMPRESSEDAUDIOFORMAT opp{};
        const bool haveOpp = GetFormat(pOpposite, &opp);
        if (IsFloat32(req) && (!haveOpp || SameFormat(req, opp))) {
            pRequested->AddRef();
            *ppSupported = pRequested;
            return S_OK;
        }
        // Suggest a float format: the opposite side's when it is float, otherwise the
        // requested channel count and rate as 32-bit float.
        if (haveOpp && IsFloat32(opp)) {
            pOpposite->AddRef();
            *ppSupported = pOpposite;
            return S_FALSE;
        }
        if (req.dwSamplesPerFrame < 1 || req.fFramesPerSecond < 4000.0f)
            return APOERR_FORMAT_NOT_SUPPORTED;
        SimpleMediaType* suggestion =
            SimpleMediaType::Create(req.dwSamplesPerFrame, req.fFramesPerSecond, true, 32);
        if (!suggestion) return E_OUTOFMEMORY;
        *ppSupported = suggestion;
        return S_FALSE;
    }

    void OpenSharedMemory() {
        if (m_shm) return;
        wchar_t name[128];
        DWORD n = GetEnvironmentVariableW(MICPAD_SHM_NAME_ENV, name, _countof(name));
        if (n == 0 || n >= _countof(name)) wcscpy_s(name, MICPAD_SHM_NAME);

        PSECURITY_DESCRIPTOR sd = nullptr;
        ConvertStringSecurityDescriptorToSecurityDescriptorW(kSectionSddl, SDDL_REVISION_1, &sd, nullptr);
        SECURITY_ATTRIBUTES sa{sizeof(sa), sd, FALSE};
        HANDLE section = CreateFileMappingW(INVALID_HANDLE_VALUE, sd ? &sa : nullptr, PAGE_READWRITE,
                                            0, static_cast<DWORD>(MICPAD_SHM_BYTES), name);
        DWORD err = GetLastError();
        if (sd) LocalFree(sd);
        if (!section) {
            Log(L"CreateFileMapping(%s) failed: %lu; trying to open", name, err);
            section = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name);
            if (!section) {
                Log(L"OpenFileMapping failed: %lu", GetLastError());
                return;
            }
            err = ERROR_ALREADY_EXISTS;
        }
        void* view = MapViewOfFile(section, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, MICPAD_SHM_BYTES);
        if (!view) {
            Log(L"MapViewOfFile failed: %lu", GetLastError());
            CloseHandle(section);
            return;
        }
        m_section = section;
        m_shm = static_cast<MicPadHeader*>(view);
        if (err != ERROR_ALREADY_EXISTS) InitializeHeader(m_shm);
        Log(L"Shared memory %s: %s", name, err == ERROR_ALREADY_EXISTS ? L"opened" : L"created");
    }

    static void InitializeHeader(MicPadHeader* h) {
        h->version = MICPAD_VERSION;
        h->sampleRate = MICPAD_RATE;
        h->channels = MICPAD_CHANNELS;
        h->ringFrames = MICPAD_RING_FRAMES;
        h->ringOffset = MICPAD_RING_OFFSET;
        h->reservedMicGain = 1.0f;
        MemoryBarrier();
        InterlockedExchange(&h->magic, static_cast<LONG>(MICPAD_MAGIC));
    }

    static bool SlotAbandoned(LONG64 hb, LONG64 now) {
        return hb <= 0 || hb > now || now - hb > MICPAD_SLOT_TIMEOUT_MS;
    }

    // Slot protocol: every transition out of "in use" (1) goes through a compare-exchange
    // to "busy" (2), so a claim and a release never interleave on the same slot. The
    // heartbeat and the owner token are written before the slot is published as in use.
    void ClaimSlot() {
        if (!m_shm || m_slot >= 0) return;
        const LONG64 now = static_cast<LONG64>(GetTickCount64());
        LONG token = 0;
        while (token == 0)
            token = static_cast<LONG>((GetCurrentProcessId() << 16) ^
                                      static_cast<DWORD>(InterlockedIncrement(&g_claimSeq)));
        for (int pass = 0; pass < 2 && m_slot < 0; ++pass) {
            for (int i = 0; i < MICPAD_MAX_SLOTS; ++i) {
                MicPadSlot& s = m_shm->slots[i];
                bool claimed = false;
                if (pass == 0) {
                    claimed = InterlockedCompareExchange(&s.state, 2, 0) == 0;
                } else if (s.state == 1 && SlotAbandoned(AtomicLoad64(&s.heartbeatMs), now) &&
                           InterlockedCompareExchange(&s.state, 2, 1) == 1) {
                    // Abandoned (its process died, or it stopped processing long ago).
                    claimed = SlotAbandoned(AtomicLoad64(&s.heartbeatMs), now);
                    if (!claimed) InterlockedExchange(&s.state, 1);  // came back to life meanwhile
                }
                if (claimed) {
                    s.sampleRate = static_cast<LONG>(m_rate);
                    s.channels = static_cast<LONG>(m_channels);
                    s.processId = static_cast<LONG>(GetCurrentProcessId());
                    s.framesProcessed = 0;
                    s.readFrame = 0;
                    s.underruns = 0;
                    s.mixing = 0;
                    InterlockedExchange(&s.owner, token);
                    InterlockedExchange64(&s.heartbeatMs, now);
                    InterlockedExchange(&s.state, 1);
                    m_slot = i;
                    m_slotToken = token;
                    break;
                }
            }
        }
    }

    // Frees the slot only if it is still ours.
    void ReleaseSlot() {
        if (m_shm && m_slot >= 0) {
            MicPadSlot& s = m_shm->slots[m_slot];
            for (int tries = 0; tries < 1000; ++tries) {
                const LONG state = InterlockedCompareExchange(&s.state, 2, 1);
                if (state == 1) {
                    if (s.owner == m_slotToken) {
                        s.mixing = 0;
                        InterlockedExchange(&s.owner, 0);
                        InterlockedExchange64(&s.heartbeatMs, 0);
                        InterlockedExchange(&s.state, 0);
                    } else {
                        InterlockedExchange(&s.state, 1);
                    }
                    break;
                }
                if (state != 2) break;  // free: nothing of ours to clear
                YieldProcessor();       // another instance is claiming or releasing it right now
            }
        }
        m_slot = -1;
        m_slotToken = 0;
    }

    // Silences the ring at once and forgets the cursor (next mix resynchronises).
    void StopMixing() {
        m_synced = false;
        m_priming = false;
        m_gain = 0.0f;
    }

    // Adds the ring audio to `dst` (interleaved, `ch` channels at m_rate Hz) and returns
    // whether anything was mixed into this block. `want` is false when the app is gone.
    //
    // The read cursor trails the writer by ~40 ms; a tiny proportional rate correction
    // absorbs clock drift between the app's timer and the microphone's clock. When the
    // writer falls behind, the cursor waits where it is ("priming") until ~40 ms are
    // buffered again and then continues, so audio already played is never repeated. Only
    // the first sync, an overflow and the end of a long stall (writer resumed more than
    // ~80 ms ahead, cursor jumps forward) reposition the cursor. The ring fades in and out over
    // kFadeSeconds (start, stop, underflow, before a resync).
    //
    // Whatever the shared memory holds, every read is masked into the ring and stays
    // strictly before the writeFrame loaded at the start of the block.
    // The limiter is for the sum of voice and sounds. It turns on with a block that carried
    // something other than silence from the ring (`audible`), stays on for kLimiterHoldSeconds
    // after the last one, and fades between the dry and the limited voice over
    // kLimiterRampSeconds, so a loud voice never jumps when a sound starts or stops. With the app
    // open and nothing playing it is off, and the voice stays bit-exact as with the app closed.
    void Limit(float* dst, UINT32 frames, UINT32 ch, bool audible) {
        if (audible) m_limitHold = static_cast<UINT32>(kLimiterHoldSeconds * m_rate);
        if (!audible && m_limitHold == 0 && m_limitMix <= 0.0f) return;
        const float step = static_cast<float>(1.0 / (kLimiterRampSeconds * m_rate));
        float mix = m_limitMix;
        for (UINT32 i = 0; i < frames; ++i) {
            const bool on = audible || m_limitHold > 0;
            if (!audible && m_limitHold > 0) --m_limitHold;
            if (on) {
                mix += step;
                if (mix > 1.0f) mix = 1.0f;
            } else {
                mix -= step;
                if (mix < 0.0f) mix = 0.0f;
            }
            if (mix <= 0.0f) continue;
            float* f = dst + static_cast<size_t>(i) * ch;
            for (UINT32 c = 0; c < ch; ++c) {
                const float x = f[c];
                const float y = SoftLimit(x);
                // Below the knee y == x, so the blend is bit-exact there; NaN/Inf take y. While
                // fading in, the blend is also kept within [-1, 1] (continuous in x).
                if (mix >= 1.0f || !std::isfinite(x)) {
                    f[c] = y;
                } else {
                    const float b = x + mix * (y - x);
                    f[c] = b > 1.0f ? 1.0f : (b < -1.0f ? -1.0f : b);
                }
            }
        }
        m_limitMix = mix;
    }

    bool MixRing(MicPadHeader* h, float* dst, UINT32 frames, UINT32 ch, bool want, bool& audible) {
        const LONG64 w = AtomicLoad64(&h->writeFrame);
        if (w < 0 || w > kMaxWriteFrame) {
            StopMixing();
            return false;
        }
        const double baseStep = static_cast<double>(MICPAD_RATE) / m_rate;
        const double block = frames * baseStep;
        // Ring frames one block may read past the cursor: the +0.5% rate correction plus
        // the two frames of interpolation look-ahead, rounded up.
        const double need = block * 1.01 + 4.0;
        const double fadeFrames = kFadeSeconds * MICPAD_RATE;

        double lead = 0.0;
        if (m_synced) {
            lead = static_cast<double>(w - m_posInt) - m_posFrac;  // m_posInt <= w here: no overflow
            // Lost: the writer went backwards or lapped the cursor, so the audio at the cursor
            // is gone and there is nothing valid to fade out with. Otherwise the cursor is
            // dropped or repositioned once the mix is inaudible.
            const bool lost = lead < 0.0 || lead > MICPAD_RING_FRAMES / 2;
            if (lost || (m_gain <= 0.0f && (!want || lead > kMaxLead))) {
                StopMixing();
                if (want) ++m_underruns;  // repositioned below: the audio in between is skipped
            }
        }
        if (!m_synced) {
            if (!want) return false;
            const double start = static_cast<double>(w) - kTargetLead - block;
            m_posInt = static_cast<LONG64>(std::floor(start));
            m_posFrac = start - static_cast<double>(m_posInt);
            m_synced = true;
            m_priming = false;
            lead = static_cast<double>(w - m_posInt) - m_posFrac;
        }

        const bool fadeOut = !want || lead > kMaxLead;
        if (!fadeOut) {
            if (lead < need + fadeFrames) {
                // Underflow: fade out with what is left and wait here for the writer.
                if (!m_priming) {
                    m_priming = true;
                    ++m_underruns;
                }
            } else if (m_priming && lead >= kTargetLead + block) {
                m_priming = false;
                if (m_gain <= 0.0f && lead > 2.0 * kTargetLead + block) {
                    // Long stall: the writer resumed far ahead (it skips forward after a
                    // hiccup). Holding the old cursor would keep that extra delay for tens of
                    // seconds; the mix is inaudible, so jump forward to the usual lead. Always
                    // forwards (lead > target here): nothing already played is read again.
                    const double start = static_cast<double>(w) - kTargetLead - block;
                    m_posInt = static_cast<LONG64>(std::floor(start));
                    m_posFrac = start - static_cast<double>(m_posInt);
                    lead = static_cast<double>(w - m_posInt) - m_posFrac;
                }
            }
        }
        const float goal = (fadeOut || m_priming) ? 0.0f : 1.0f;
        if (goal == 0.0f && m_gain <= 0.0f) return false;  // waiting: the cursor stays put

        double err = (lead - block - kTargetLead) / kTargetLead;  // > 0: too far behind, read faster
        if (err > 1.0) err = 1.0;
        if (err < -1.0) err = -1.0;
        const double step = baseStep * (1.0 + 0.005 * err);
        const float fadeStep = static_cast<float>(1.0 / (kFadeSeconds * m_rate));

        const float* ring = MicPadRing(h);
        LONG64 pi = m_posInt;
        double pf = m_posFrac;
        float gain = m_gain;
        bool mixed = false;
        for (UINT32 i = 0; i < frames; ++i) {
            if (gain < goal) {
                gain += fadeStep;
                if (gain > 1.0f) gain = 1.0f;
            } else if (gain > goal) {
                gain -= fadeStep;
                if (gain < 0.0f) gain = 0.0f;
            }
            if (gain <= 0.0f) break;  // faded out: the cursor stays on the next unplayed frame
            if (pi + 2 >= w) {        // never read writeFrame or beyond
                gain = 0.0f;
                break;
            }
            const size_t im1 = static_cast<size_t>((pi - 1) & MICPAD_RING_MASK) * 2;
            const size_t i0 = static_cast<size_t>(pi & MICPAD_RING_MASK) * 2;
            const size_t i1 = static_cast<size_t>((pi + 1) & MICPAD_RING_MASK) * 2;
            const size_t i2 = static_cast<size_t>((pi + 2) & MICPAD_RING_MASK) * 2;
            const float t = static_cast<float>(pf);
            const float l = gain * CleanSample(Hermite(ring[im1], ring[i0], ring[i1], ring[i2], t));
            const float r =
                gain * CleanSample(Hermite(ring[im1 + 1], ring[i0 + 1], ring[i1 + 1], ring[i2 + 1], t));
            if (l != 0.0f || r != 0.0f) audible = true;
            float* f = dst + static_cast<size_t>(i) * ch;
            if (ch == 1) {
                f[0] += 0.5f * (l + r);
            } else {
                f[0] += l;
                f[1] += r;
                if (ch > 2) {
                    const float m = 0.5f * (l + r);
                    for (UINT32 c = 2; c < ch; ++c) f[c] += m;
                }
            }
            mixed = true;
            pf += step;
            const LONG64 adv = static_cast<LONG64>(pf);
            pi += adv;
            pf -= static_cast<double>(adv);
        }
        m_posInt = pi;
        m_posFrac = pf;
        m_gain = gain;
        return mixed;  // the limiter runs after this, in Limit
    }

    class InnerUnknown final : public IUnknown {
    public:
        explicit InnerUnknown(MicPadApo* owner) : m_owner(owner) {}
        STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
            return m_owner->NonDelegatingQueryInterface(riid, ppv);
        }
        STDMETHODIMP_(ULONG) AddRef() override { return m_owner->NonDelegatingAddRef(); }
        STDMETHODIMP_(ULONG) Release() override { return m_owner->NonDelegatingRelease(); }

    private:
        MicPadApo* m_owner;
    };

    volatile LONG m_ref = 1;
    InnerUnknown m_inner;
    IUnknown* m_outer;  // the aggregating object, or m_inner when not aggregated (not AddRef'd)
    bool m_initialized = false;
    bool m_locked = false;
    UINT32 m_channels = 0;
    float m_rate = 48000.0f;

    HANDLE m_section = nullptr;
    MicPadHeader* m_shm = nullptr;
    int m_slot = -1;
    LONG m_slotToken = 0;

    bool m_synced = false;   // the cursor is positioned
    bool m_priming = false;  // underflow: waiting for the writer, cursor held
    float m_gain = 0.0f;     // ring mix gain, ramps between 0 and 1
    float m_limitMix = 0.0f; // 0 = dry voice, 1 = limited (Limit)
    UINT32 m_limitHold = 0;  // frames the limiter stays on after the last audible block
    LONG64 m_posInt = 0;
    double m_posFrac = 0.0;
    LONG m_underruns = 0;

    // Diagnostics (written by APOProcess, read when the stream stops).
    LONG64 m_framesTotal = 0;
    LONG64 m_framesMixed = 0;
    int m_formatLogs = 0;
    bool m_discovery = false;
};

// ---- Class factory --------------------------------------------------------------
class MicPadFactory final : public IClassFactory {
public:
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IClassFactory)) {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        if (Budget(&g_qiLogs, 10)) {
            wchar_t iid[64];
            StringFromGUID2(riid, iid, _countof(iid));
            Log(L"ClassFactory::QueryInterface: no %s", iid);
        }
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return 2; }
    STDMETHODIMP_(ULONG) Release() override { return 1; }
    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        wchar_t iid[64];
        StringFromGUID2(riid, iid, _countof(iid));
        // COM rule: an aggregated object can only be asked for its (non-delegating) IUnknown.
        if (outer && riid != __uuidof(IUnknown)) {
            Log(L"CreateInstance(outer %p, %s): aggregation needs IID_IUnknown", outer, iid);
            return CLASS_E_NOAGGREGATION;
        }
        auto* apo = new (std::nothrow) MicPadApo(outer);
        if (!apo) return E_OUTOFMEMORY;
        IUnknown* inner = apo->Inner();
        HRESULT hr = inner->QueryInterface(riid, ppv);
        inner->Release();
        if (FAILED(hr) || Budget(&g_createLogs, 3))
            Log(L"CreateInstance(outer %p, %s) -> %p, 0x%08lX", outer, iid, *ppv, hr);
        return hr;
    }
    STDMETHODIMP LockServer(BOOL lock) override {
        if (lock) InterlockedIncrement(&g_serverLocks);
        else InterlockedDecrement(&g_serverLocks);
        return S_OK;
    }
};
static MicPadFactory g_factory;

// ---- DLL exports ----------------------------------------------------------------
BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (clsid != CLSID_MicPadApo || Budget(&g_classObjectLogs, 1)) {
        wchar_t c[64], i[64];
        StringFromGUID2(clsid, c, _countof(c));
        StringFromGUID2(riid, i, _countof(i));
        Log(L"DllGetClassObject(%s, %s)", c, i);
    }
    if (clsid != CLSID_MicPadApo) return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(riid, ppv);
}

STDAPI DllCanUnloadNow() {
    return (g_objects == 0 && g_serverLocks == 0) ? S_OK : S_FALSE;
}

static LSTATUS SetString(HKEY key, const wchar_t* name, const wchar_t* value) {
    return RegSetValueExW(key, name, 0, REG_SZ, reinterpret_cast<const BYTE*>(value),
                          static_cast<DWORD>((wcslen(value) + 1) * sizeof(wchar_t)));
}

static LSTATUS SetDword(HKEY key, const wchar_t* name, DWORD value) {
    return RegSetValueExW(key, name, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&value), sizeof(value));
}

// Registers the COM class and the APO properties (HKLM, needs administrator rights).
// Attaching the APO to a microphone is done separately by the MicPad installer.
STDAPI DllRegisterServer() {
    wchar_t path[MAX_PATH];
    if (!GetModuleFileNameW(g_module, path, MAX_PATH)) return HRESULT_FROM_WIN32(GetLastError());

    wchar_t keyPath[256];
    swprintf_s(keyPath, L"SOFTWARE\\Classes\\CLSID\\%s", kClsidString);
    HKEY key = nullptr;
    LSTATUS st = RegCreateKeyExW(HKEY_LOCAL_MACHINE, keyPath, 0, nullptr, 0, KEY_WRITE, nullptr, &key, nullptr);
    if (st != ERROR_SUCCESS) return HRESULT_FROM_WIN32(st);
    SetString(key, nullptr, L"MicPad APO");
    RegCloseKey(key);

    swprintf_s(keyPath, L"SOFTWARE\\Classes\\CLSID\\%s\\InprocServer32", kClsidString);
    st = RegCreateKeyExW(HKEY_LOCAL_MACHINE, keyPath, 0, nullptr, 0, KEY_WRITE, nullptr, &key, nullptr);
    if (st != ERROR_SUCCESS) return HRESULT_FROM_WIN32(st);
    SetString(key, nullptr, path);
    SetString(key, L"ThreadingModel", L"Both");
    RegCloseKey(key);

    swprintf_s(keyPath, L"SOFTWARE\\Classes\\AudioEngine\\AudioProcessingObjects\\%s", kClsidString);
    st = RegCreateKeyExW(HKEY_LOCAL_MACHINE, keyPath, 0, nullptr, 0, KEY_WRITE, nullptr, &key, nullptr);
    if (st != ERROR_SUCCESS) return HRESULT_FROM_WIN32(st);
    SetString(key, L"FriendlyName", kFriendlyName);
    SetString(key, L"Copyright", kCopyright);
    SetDword(key, L"MajorVersion", 1);
    SetDword(key, L"MinorVersion", 0);
    SetDword(key, L"Flags", kApoFlags);
    SetDword(key, L"MinInputConnections", 1);
    SetDword(key, L"MaxInputConnections", 1);
    SetDword(key, L"MinOutputConnections", 1);
    SetDword(key, L"MaxOutputConnections", 1);
    SetDword(key, L"MaxInstances", 0xffffffff);
    SetDword(key, L"NumAPOInterfaces", 1);
    SetString(key, L"APOInterface0", L"{FD7F2B29-24D0-4B5C-B177-592C39F9CA10}");
    RegCloseKey(key);
    return S_OK;
}

STDAPI DllUnregisterServer() {
    wchar_t keyPath[256];
    swprintf_s(keyPath, L"SOFTWARE\\Classes\\AudioEngine\\AudioProcessingObjects\\%s", kClsidString);
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, keyPath);
    swprintf_s(keyPath, L"SOFTWARE\\Classes\\CLSID\\%s", kClsidString);
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, keyPath);
    return S_OK;
}
