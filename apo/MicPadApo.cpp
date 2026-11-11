// MicPad APO: a capture "stream effect" (SFX) that adds the sounds published by the
// MicPad app (shared-memory ring buffer, 48 kHz stereo float) to the microphone signal.
//
// It runs inside audiodg.exe. Everything in APOProcess is real-time safe: no locks,
// no allocations, no system calls besides GetTickCount64.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <sddl.h>
#include <audioenginebaseapo.h>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <new>

#include "micpad_shared.h"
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
// interactive and authenticated users may map it read/write (the MicPad app).
static const wchar_t* kSectionSddl =
    L"D:(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;NS)(A;;GA;;;BA)(A;;GRGW;;;IU)(A;;GRGW;;;AU)";

static HMODULE g_module = nullptr;
static volatile LONG g_objects = 0;
static volatile LONG g_serverLocks = 0;

// Diagnostics: debug output plus %ProgramData%\MicPad\apo\apo.log (the installer creates that
// folder writable by LocalService). Never called from APOProcess. Capped per process and in size.
static volatile LONG g_logLines = 0;
static const LONG kMaxLogLines = 300;
static const LONGLONG kMaxLogBytes = 1024 * 1024;

static void AppendToLogFile(const wchar_t* line) {
    wchar_t path[MAX_PATH];
    DWORD n = ExpandEnvironmentStringsW(L"%ProgramData%\\MicPad\\apo\\apo.log", path, MAX_PATH);
    if (n == 0 || n > MAX_PATH || path[0] == L'%') wcscpy_s(path, L"C:\\ProgramData\\MicPad\\apo\\apo.log");
    HANDLE f = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    LARGE_INTEGER size{};
    if (GetFileSizeEx(f, &size) && size.QuadPart < kMaxLogBytes) {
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
    }
    CloseHandle(f);
}

static void Log(const wchar_t* fmt, ...) {
    if (InterlockedIncrement(&g_logLines) > kMaxLogLines) return;
    wchar_t buf[512];
    va_list args;
    va_start(args, fmt);
    int n = _vsnwprintf_s(buf, _countof(buf), _TRUNCATE, fmt, args);
    va_end(args);
    if (n > 0) {
        OutputDebugStringW(L"[MicPadApo] ");
        OutputDebugStringW(buf);
        OutputDebugStringW(L"\n");
        AppendToLogFile(buf);
    }
}

// Per-process budgets for chatty messages: audiodg creates dozens of short-lived
// "discovery" instances every time the audio service starts.
static volatile LONG g_classObjectLogs = 0;
static volatile LONG g_createLogs = 0;
static volatile LONG g_discoveryLogs = 0;
static volatile LONG g_qiLogs = 0;
static bool Budget(volatile LONG* counter, LONG max) { return InterlockedIncrement(counter) <= max; }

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
        m_synced = false;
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
        m_synced = false;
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
        Log(L"UnlockForProcess(%p): %lld frames processed, %lld with sounds mixed, %ld resyncs", this,
            m_framesTotal, m_framesMixed, m_underruns);
        ReleaseSlot();
        m_locked = false;
        return S_OK;
    }

    // ---- IAudioProcessingObjectRT -----------------------------------------------
    STDMETHODIMP_(void) APOProcess(UINT32 nIn, APO_CONNECTION_PROPERTY** ppIn, UINT32 nOut,
                                   APO_CONNECTION_PROPERTY** ppOut) override {
        if (!m_locked || nIn < 1 || nOut < 1 || !ppIn || !ppOut) return;
        APO_CONNECTION_PROPERTY* in = ppIn[0];
        APO_CONNECTION_PROPERTY* out = ppOut[0];
        const UINT32 frames = in->u32ValidFrameCount;
        const UINT32 ch = m_channels;
        const size_t samples = static_cast<size_t>(frames) * ch;
        const float* src = reinterpret_cast<const float*>(in->pBuffer);
        float* dst = reinterpret_cast<float*>(out->pBuffer);
        const bool inSilent = in->u32BufferFlags == BUFFER_SILENT;
        const ULONGLONG now = GetTickCount64();

        MicPadHeader* h = m_shm;
        float micGain = 1.0f;
        bool canMix = false;
        if (h && h->magic == static_cast<LONG>(MICPAD_MAGIC) && h->version == MICPAD_VERSION) {
            const float g = h->micGain;
            if (g >= 0.0f && g <= 8.0f) micGain = g;  // also rejects NaN
            const LONG64 hb = AtomicLoad64(&h->appHeartbeatMs);
            canMix = hb != 0 && static_cast<LONG64>(now) - hb < MICPAD_APP_TIMEOUT_MS;
        }

        if (inSilent) {
            std::memset(dst, 0, samples * sizeof(float));
        } else if (micGain != 1.0f) {
            for (size_t i = 0; i < samples; ++i) dst[i] = src[i] * micGain;
        } else if (dst != src) {
            std::memcpy(dst, src, samples * sizeof(float));
        }

        bool mixed = false;
        if (canMix && frames > 0) {
            MixRing(h, dst, frames, ch);
            mixed = true;
            m_framesMixed += frames;
        } else {
            m_synced = false;
        }
        m_framesTotal += frames;

        out->u32ValidFrameCount = frames;
        out->u32BufferFlags = (inSilent && !mixed) ? BUFFER_SILENT : BUFFER_VALID;

        if (h && m_slot >= 0) {
            MicPadSlot& s = h->slots[m_slot];
            s.heartbeatMs = static_cast<LONG64>(now);
            s.framesProcessed += frames;
            s.readFrame = m_posInt;
            s.mixing = mixed ? 1 : 0;
            s.underruns = m_underruns;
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
        h->micGain = 1.0f;
        MemoryBarrier();
        InterlockedExchange(&h->magic, static_cast<LONG>(MICPAD_MAGIC));
    }

    void ClaimSlot() {
        if (!m_shm || m_slot >= 0) return;
        const LONG64 now = static_cast<LONG64>(GetTickCount64());
        for (int pass = 0; pass < 2 && m_slot < 0; ++pass) {
            for (int i = 0; i < MICPAD_MAX_SLOTS; ++i) {
                MicPadSlot& s = m_shm->slots[i];
                bool claimed = false;
                if (pass == 0) {
                    claimed = InterlockedCompareExchange(&s.state, 1, 0) == 0;
                } else {
                    const LONG64 hb = AtomicLoad64(&s.heartbeatMs);
                    claimed = now - hb > MICPAD_SLOT_TIMEOUT_MS &&
                              InterlockedCompareExchange64(&s.heartbeatMs, now, hb) == hb;
                }
                if (claimed) {
                    s.sampleRate = static_cast<LONG>(m_rate);
                    s.channels = static_cast<LONG>(m_channels);
                    s.processId = static_cast<LONG>(GetCurrentProcessId());
                    s.framesProcessed = 0;
                    s.underruns = 0;
                    s.mixing = 0;
                    InterlockedExchange64(&s.heartbeatMs, now);
                    InterlockedExchange(&s.state, 1);
                    m_slot = i;
                    break;
                }
            }
        }
    }

    void ReleaseSlot() {
        if (m_shm && m_slot >= 0) {
            MicPadSlot& s = m_shm->slots[m_slot];
            s.mixing = 0;
            InterlockedExchange64(&s.heartbeatMs, 0);
            InterlockedExchange(&s.state, 0);
        }
        m_slot = -1;
    }

    // Adds the ring audio to `dst` (interleaved, `ch` channels at m_rate Hz).
    // The read cursor trails the writer by ~40 ms; a tiny proportional rate correction
    // absorbs clock drift between the app's timer and the microphone's clock.
    void MixRing(MicPadHeader* h, float* dst, UINT32 frames, UINT32 ch) {
        const LONG64 w = AtomicLoad64(&h->writeFrame);
        const double baseStep = static_cast<double>(MICPAD_RATE) / m_rate;
        const double target = MICPAD_RATE * 0.040;
        const double block = frames * baseStep;

        double lead = static_cast<double>(w - m_posInt) - m_posFrac;
        if (!m_synced || lead < block + 2.0 || lead > MICPAD_RATE * 0.25) {
            const double start = static_cast<double>(w) - target - block;
            m_posInt = static_cast<LONG64>(std::floor(start));
            m_posFrac = start - static_cast<double>(m_posInt);
            if (m_synced) ++m_underruns;
            m_synced = true;
            lead = static_cast<double>(w - m_posInt) - m_posFrac;
        }

        double err = (lead - block - target) / target;  // > 0: too far behind, read faster
        if (err > 1.0) err = 1.0;
        if (err < -1.0) err = -1.0;
        const double step = baseStep * (1.0 + 0.005 * err);

        const float* ring = MicPadRing(h);
        LONG64 pi = m_posInt;
        double pf = m_posFrac;
        for (UINT32 i = 0; i < frames; ++i) {
            const size_t i0 = static_cast<size_t>(pi & MICPAD_RING_MASK) * 2;
            const size_t i1 = static_cast<size_t>((pi + 1) & MICPAD_RING_MASK) * 2;
            const float t = static_cast<float>(pf);
            const float l = ring[i0] + (ring[i1] - ring[i0]) * t;
            const float r = ring[i0 + 1] + (ring[i1 + 1] - ring[i0 + 1]) * t;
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
            pf += step;
            const LONG64 adv = static_cast<LONG64>(pf);
            pi += adv;
            pf -= static_cast<double>(adv);
        }
        m_posInt = pi;
        m_posFrac = pf;

        const size_t samples = static_cast<size_t>(frames) * ch;
        for (size_t i = 0; i < samples; ++i) {
            const float x = dst[i];
            if (x > 1.0f) dst[i] = 1.0f;
            else if (x < -1.0f) dst[i] = -1.0f;
            else if (x != x) dst[i] = 0.0f;
        }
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

    bool m_synced = false;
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
