// Test harness for MicPadApo.dll: loads the DLL like audiodg would (COM class
// factory), drives the APO interfaces with synthetic microphone buffers, and plays
// the role of the MicPad app by writing a test tone into the shared ring.
//
// Usage: ApoHarness.exe <path-to-MicPadApo.dll>
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <audioenginebaseapo.h>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <vector>

#include "../micpad_shared.h"
#include "../simple_media_type.h"

static const CLSID CLSID_MicPadApo =
    {0xbb6dd259, 0xc6e6, 0x406e, {0x8d, 0x61, 0x22, 0x2d, 0x6c, 0xe8, 0x69, 0x00}};
static const double kPi = 3.14159265358979323846;

static int g_failures = 0;
#define CHECK(cond, ...)                                   \
    do {                                                   \
        if (cond) {                                        \
            printf("  ok   ");                             \
        } else {                                           \
            printf("  FAIL ");                             \
            ++g_failures;                                  \
        }                                                  \
        printf(__VA_ARGS__);                               \
        printf("\n");                                      \
    } while (0)

typedef HRESULT(STDAPICALLTYPE* GetClassObjectFn)(REFCLSID, REFIID, void**);
typedef HRESULT(STDAPICALLTYPE* CanUnloadFn)();

// Plays the app side: appends a stereo tone to the ring and refreshes the heartbeat.
struct FakeApp {
    MicPadHeader* h = nullptr;
    double phase = 0.0;
    double freq = 1000.0;
    float amp = 0.5f;

    void Write(int frames) {
        float* ring = MicPadRing(h);
        LONG64 w = h->writeFrame;
        for (int i = 0; i < frames; ++i) {
            const float v = amp * static_cast<float>(std::sin(phase));
            phase += 2.0 * kPi * freq / MICPAD_RATE;
            const size_t idx = static_cast<size_t>((w + i) & MICPAD_RING_MASK) * 2;
            ring[idx] = v;
            ring[idx + 1] = v;
        }
        MemoryBarrier();
        InterlockedExchange64(&h->writeFrame, w + frames);
        Touch();
    }
    // Appends a constant (possibly non-finite) value.
    void WriteRaw(float v, int frames) {
        float* ring = MicPadRing(h);
        LONG64 w = h->writeFrame;
        for (int i = 0; i < frames; ++i) {
            const size_t idx = static_cast<size_t>((w + i) & MICPAD_RING_MASK) * 2;
            ring[idx] = v;
            ring[idx + 1] = -v;
        }
        MemoryBarrier();
        InterlockedExchange64(&h->writeFrame, w + frames);
        Touch();
    }
    // Heartbeat only: the app is alive but its writer thread produced nothing.
    void Touch() { InterlockedExchange64(&h->appHeartbeatMs, static_cast<LONG64>(GetTickCount64())); }
};

struct ToneStats {
    double rms = 0.0;
    double freq = 0.0;
};

static ToneStats Analyze(const std::vector<float>& x, double rate) {
    ToneStats s;
    if (x.size() < 2) return s;
    double sum = 0.0;
    int crossings = 0;
    for (size_t i = 0; i < x.size(); ++i) {
        sum += x[i] * x[i];
        if (i > 0 && x[i - 1] < 0.0f && x[i] >= 0.0f) ++crossings;
    }
    s.rms = std::sqrt(sum / x.size());
    s.freq = crossings * rate / x.size();
    return s;
}

// One locked APO instance with its own buffers (10 ms blocks), like an audiodg stream.
struct Rig {
    IAudioProcessingObject* apo = nullptr;
    IAudioProcessingObjectRT* rt = nullptr;
    IAudioProcessingObjectConfiguration* cfg = nullptr;
    SimpleMediaType* fmt = nullptr;
    UINT32 ch = 0;
    UINT32 frames = 0;
    double rate = 0.0;
    int slot = -1;
    double voicePhase = 0.0;
    std::vector<float> in, out;
    APO_CONNECTION_PROPERTY inP{}, outP{};
    APO_CONNECTION_PROPERTY* ppIn = &inP;
    APO_CONNECTION_PROPERTY* ppOut = &outP;

    bool Create(IClassFactory* factory, MicPadHeader* h, UINT32 channels, float r) {
        ch = channels;
        rate = r;
        frames = static_cast<UINT32>(r / 100.0f + 0.5f);
        if (FAILED(factory->CreateInstance(nullptr, __uuidof(IAudioProcessingObject), reinterpret_cast<void**>(&apo))))
            return false;
        apo->QueryInterface(__uuidof(IAudioProcessingObjectRT), reinterpret_cast<void**>(&rt));
        apo->QueryInterface(__uuidof(IAudioProcessingObjectConfiguration), reinterpret_cast<void**>(&cfg));
        APOInitBaseStruct init{sizeof(APOInitBaseStruct), CLSID_MicPadApo};
        if (!rt || !cfg || apo->Initialize(sizeof(init), reinterpret_cast<BYTE*>(&init)) != S_OK) return false;
        fmt = SimpleMediaType::Create(ch, r, true, 32);
        in.assign(static_cast<size_t>(frames) * ch, 0.0f);
        out.assign(static_cast<size_t>(frames) * ch, 0.0f);
        bool before[MICPAD_MAX_SLOTS] = {};
        for (int i = 0; i < MICPAD_MAX_SLOTS; ++i) before[i] = h->slots[i].state != 0;
        if (Lock() != S_OK) return false;
        for (int i = 0; i < MICPAD_MAX_SLOTS; ++i)
            if (!before[i] && h->slots[i].state == 1) slot = i;
        return true;
    }
    HRESULT Lock() {
        APO_CONNECTION_DESCRIPTOR inD{APO_CONNECTION_BUFFER_TYPE_EXTERNAL, reinterpret_cast<UINT_PTR>(in.data()),
                                      frames, fmt, APO_CONNECTION_DESCRIPTOR_SIGNATURE};
        APO_CONNECTION_DESCRIPTOR outD{APO_CONNECTION_BUFFER_TYPE_EXTERNAL, reinterpret_cast<UINT_PTR>(out.data()),
                                       frames, fmt, APO_CONNECTION_DESCRIPTOR_SIGNATURE};
        APO_CONNECTION_DESCRIPTOR* pIn = &inD;
        APO_CONNECTION_DESCRIPTOR* pOut = &outD;
        inP = {reinterpret_cast<UINT_PTR>(in.data()), frames, BUFFER_VALID, APO_CONNECTION_PROPERTY_SIGNATURE};
        outP = {reinterpret_cast<UINT_PTR>(out.data()), 0, BUFFER_INVALID, APO_CONNECTION_PROPERTY_SIGNATURE};
        return cfg->LockForProcess(1, &pIn, 1, &pOut);
    }
    void Voice(float amp) {
        for (UINT32 i = 0; i < frames; ++i) {
            const float v = amp * static_cast<float>(std::sin(voicePhase));
            voicePhase += 2.0 * kPi * 300.0 / rate;
            for (UINT32 c = 0; c < ch; ++c) in[static_cast<size_t>(i) * ch + c] = v;
        }
    }
    void Process() { rt->APOProcess(1, &ppIn, 1, &ppOut); }
    LONG Underruns(MicPadHeader* h) const { return slot >= 0 ? h->slots[slot].underruns : -1; }
    bool OutputSane() const {
        for (float v : out)
            if (!(v >= -1.0f && v <= 1.0f)) return false;  // also catches NaN / Inf
        return true;
    }
    bool OutputEqualsInput() const {
        for (size_t i = 0; i < out.size(); ++i)
            if (out[i] != in[i]) return false;
        return true;
    }
    void Destroy() {
        if (cfg) cfg->UnlockForProcess();
        if (rt) rt->Release();
        if (cfg) cfg->Release();
        if (apo) apo->Release();
        if (fmt) fmt->Release();
        rt = nullptr;
        cfg = nullptr;
        apo = nullptr;
        fmt = nullptr;
    }
};

int wmain(int argc, wchar_t** argv) {
    if (argc < 2) {
        printf("usage: ApoHarness <MicPadApo.dll>\n");
        return 2;
    }
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);

    wchar_t shmName[64];
    swprintf_s(shmName, L"Local\\MicPadTest_%lu", GetCurrentProcessId());
    SetEnvironmentVariableW(MICPAD_SHM_NAME_ENV, shmName);

    // The effect logs to %ProgramData%\MicPad\apo: a private folder here, never the real one.
    wchar_t tempDir[MAX_PATH], logRoot[MAX_PATH], logMid[MAX_PATH], logDir[MAX_PATH], logFile[MAX_PATH],
        oldLogFile[MAX_PATH];
    GetTempPathW(MAX_PATH, tempDir);
    swprintf_s(logRoot, L"%sMicPadApoHarness_%lu", tempDir, GetCurrentProcessId());
    swprintf_s(logMid, L"%s\\MicPad", logRoot);
    swprintf_s(logDir, L"%s\\apo", logMid);
    swprintf_s(logFile, L"%s\\apo.log", logDir);
    swprintf_s(oldLogFile, L"%s\\apo.old.log", logDir);
    CreateDirectoryW(logRoot, nullptr);
    CreateDirectoryW(logMid, nullptr);
    CreateDirectoryW(logDir, nullptr);
    SetEnvironmentVariableW(L"ProgramData", logRoot);

    HMODULE dll = LoadLibraryW(argv[1]);
    if (!dll) {
        printf("cannot load %ls (%lu)\n", argv[1], GetLastError());
        return 2;
    }
    auto getClassObject = reinterpret_cast<GetClassObjectFn>(GetProcAddress(dll, "DllGetClassObject"));
    auto canUnload = reinterpret_cast<CanUnloadFn>(GetProcAddress(dll, "DllCanUnloadNow"));
    printf("[exports]\n");
    CHECK(getClassObject && canUnload, "DllGetClassObject / DllCanUnloadNow exported");
    CHECK(GetProcAddress(dll, "DllRegisterServer") != nullptr, "DllRegisterServer exported");
    if (!getClassObject || !canUnload) return 1;

    printf("[COM]\n");
    IClassFactory* factory = nullptr;
    HRESULT hr = getClassObject(CLSID_MicPadApo, __uuidof(IClassFactory), reinterpret_cast<void**>(&factory));
    CHECK(SUCCEEDED(hr) && factory, "class factory (hr=0x%08lx)", hr);
    IUnknown* bogus = nullptr;
    CHECK(getClassObject(GUID_NULL, __uuidof(IClassFactory), reinterpret_cast<void**>(&bogus)) ==
              CLASS_E_CLASSNOTAVAILABLE, "unknown CLSID rejected");

    // The log is rotated at 1 MB by renaming it. A reader that holds the file without delete
    // sharing makes the rename fail; the line must still be written, not dropped.
    printf("[log: full file held open by a reader]\n");
    {
        auto fileSize = [](const wchar_t* path) -> LONGLONG {
            WIN32_FILE_ATTRIBUTE_DATA d{};
            if (!GetFileAttributesExW(path, GetFileExInfoStandard, &d)) return -1;
            return (static_cast<LONGLONG>(d.nFileSizeHigh) << 32) | d.nFileSizeLow;
        };
        auto logLine = [&]() {  // an unknown CLSID is logged every time
            IUnknown* none = nullptr;
            getClassObject(GUID_NULL, __uuidof(IClassFactory), reinterpret_cast<void**>(&none));
        };
        CHECK(fileSize(logFile) > 0, "the effect logs into the private folder (%lld bytes)", fileSize(logFile));
        HANDLE fill = CreateFileW(logFile, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                  nullptr, OPEN_ALWAYS, 0, nullptr);
        std::vector<char> filler(1024 * 1024, 'x');
        DWORD written = 0;
        if (fill != INVALID_HANDLE_VALUE) {
            WriteFile(fill, filler.data(), static_cast<DWORD>(filler.size()), &written, nullptr);
            CloseHandle(fill);
        }
        const LONGLONG full = fileSize(logFile);
        HANDLE reader =
            CreateFileW(logFile, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
        logLine();
        const LONGLONG held = fileSize(logFile);
        CHECK(reader != INVALID_HANDLE_VALUE && full > 1024 * 1024 && held > full,
              "line written while the rename is blocked (%lld -> %lld bytes)", full, held);
        // Blocked for good (a reader that never lets go): the file stops growing at 4 MB.
        fill = CreateFileW(logFile, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_EXISTING, 0, nullptr);
        if (fill != INVALID_HANDLE_VALUE) {
            for (int i = 0; i < 3; ++i) WriteFile(fill, filler.data(), static_cast<DWORD>(filler.size()), &written, nullptr);
            CloseHandle(fill);
        }
        const LONGLONG capped = fileSize(logFile);
        logLine();
        CHECK(capped >= 4 * 1024 * 1024 && fileSize(logFile) == capped,
              "stops growing at 4 MB while the rename stays blocked (%lld -> %lld bytes)", capped, fileSize(logFile));
        if (reader != INVALID_HANDLE_VALUE) CloseHandle(reader);
        logLine();
        CHECK(fileSize(oldLogFile) == capped && fileSize(logFile) > 0 && fileSize(logFile) < 4096,
              "rotated once the reader is gone (apo.old.log %lld, apo.log %lld bytes)", fileSize(oldLogFile),
              fileSize(logFile));
    }

    // audiodg creates APOs as COM aggregates: CreateInstance(outer, IID_IUnknown), then it
    // reaches every interface through the outer object.
    printf("[COM aggregation (how audiodg creates APOs)]\n");
    {
        struct Outer final : IUnknown {
            LONG ref = 1;
            IUnknown* inner = nullptr;
            STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
                if (riid == __uuidof(IUnknown)) {
                    *ppv = this;
                    AddRef();
                    return S_OK;
                }
                return inner ? inner->QueryInterface(riid, ppv) : E_NOINTERFACE;
            }
            STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&ref); }
            STDMETHODIMP_(ULONG) Release() override { return InterlockedDecrement(&ref); }
        } outer;
        IUnknown* wrong = nullptr;
        CHECK(factory->CreateInstance(&outer, __uuidof(IAudioProcessingObject), reinterpret_cast<void**>(&wrong)) ==
                  CLASS_E_NOAGGREGATION,
              "aggregation asking for a non-IUnknown interface is refused");
        hr = factory->CreateInstance(&outer, __uuidof(IUnknown), reinterpret_cast<void**>(&outer.inner));
        CHECK(SUCCEEDED(hr) && outer.inner, "CreateInstance with an outer object (hr=0x%08lx)", hr);
        IAudioProcessingObject* aggApo = nullptr;
        IAudioProcessingObjectConfiguration* aggCfg = nullptr;
        outer.QueryInterface(__uuidof(IAudioProcessingObject), reinterpret_cast<void**>(&aggApo));
        outer.QueryInterface(__uuidof(IAudioProcessingObjectConfiguration), reinterpret_cast<void**>(&aggCfg));
        CHECK(aggApo && aggCfg, "interfaces reachable through the outer object");
        if (aggApo) {
            const LONG before = outer.ref;
            aggApo->AddRef();
            CHECK(outer.ref == before + 1, "AddRef on an inner interface goes to the outer object");
            aggApo->Release();
            IUnknown* identity = nullptr;
            aggApo->QueryInterface(__uuidof(IUnknown), reinterpret_cast<void**>(&identity));
            CHECK(identity == &outer, "IUnknown identity is the outer object");
            if (identity) identity->Release();
            APOInitBaseStruct aggInit{sizeof(APOInitBaseStruct), CLSID_MicPadApo};
            CHECK(aggApo->Initialize(sizeof(aggInit), reinterpret_cast<BYTE*>(&aggInit)) == S_OK,
                  "Initialize through the aggregate");
            aggApo->Release();
        }
        if (aggCfg) aggCfg->Release();
        CHECK(outer.inner->Release() == 0, "releasing the inner IUnknown destroys the APO");
        CHECK(outer.ref == 1, "outer reference count balanced (%ld)", outer.ref);
    }

    // audiodg also creates short-lived "discovery" instances (APOInitSystemEffects2 with
    // InitializeForDiscoveryOnly): they must not touch the shared ring.
    printf("[discovery-only instance]\n");
    {
        IAudioProcessingObject* disc = nullptr;
        factory->CreateInstance(nullptr, __uuidof(IAudioProcessingObject), reinterpret_cast<void**>(&disc));
        APOInitSystemEffects2 init2{};
        init2.APOInit.cbSize = sizeof(init2);
        init2.APOInit.clsid = CLSID_MicPadApo;
        init2.AudioProcessingMode = AUDIO_SIGNALPROCESSINGMODE_DEFAULT;
        init2.InitializeForDiscoveryOnly = TRUE;
        CHECK(disc && disc->Initialize(sizeof(init2), reinterpret_cast<BYTE*>(&init2)) == S_OK,
              "Initialize(APOInitSystemEffects2, discovery only)");
        HANDLE probe = OpenFileMappingW(FILE_MAP_READ, FALSE, shmName);
        CHECK(probe == nullptr, "discovery instance does not create the shared ring");
        if (probe) CloseHandle(probe);
        if (disc) disc->Release();
    }

    IAudioProcessingObject* apo = nullptr;
    hr = factory->CreateInstance(nullptr, __uuidof(IAudioProcessingObject), reinterpret_cast<void**>(&apo));
    CHECK(SUCCEEDED(hr) && apo, "CreateInstance (hr=0x%08lx)", hr);
    if (!apo) return 1;

    IAudioProcessingObjectRT* rt = nullptr;
    IAudioProcessingObjectConfiguration* cfg = nullptr;
    IAudioSystemEffects* sfx = nullptr;
    IAudioSystemEffects2* sfx2 = nullptr;
    apo->QueryInterface(__uuidof(IAudioProcessingObjectRT), reinterpret_cast<void**>(&rt));
    apo->QueryInterface(__uuidof(IAudioProcessingObjectConfiguration), reinterpret_cast<void**>(&cfg));
    apo->QueryInterface(__uuidof(IAudioSystemEffects), reinterpret_cast<void**>(&sfx));
    apo->QueryInterface(__uuidof(IAudioSystemEffects2), reinterpret_cast<void**>(&sfx2));
    CHECK(rt && cfg && sfx && sfx2, "QueryInterface RT / Configuration / SystemEffects / SystemEffects2");

    APO_REG_PROPERTIES* reg = nullptr;
    hr = apo->GetRegistrationProperties(&reg);
    CHECK(SUCCEEDED(hr) && reg && reg->clsid == CLSID_MicPadApo && reg->u32NumAPOInterfaces == 1,
          "GetRegistrationProperties");
    if (reg) CoTaskMemFree(reg);

    printf("[Initialize]\n");
    APOInitBaseStruct init{sizeof(APOInitBaseStruct), CLSID_MicPadApo};
    hr = apo->Initialize(sizeof(init), reinterpret_cast<BYTE*>(&init));
    CHECK(hr == S_OK, "Initialize (hr=0x%08lx)", hr);
    CHECK(apo->Initialize(sizeof(init), reinterpret_cast<BYTE*>(&init)) == APOERR_ALREADY_INITIALIZED,
          "second Initialize rejected");

    printf("[formats]\n");
    const float micRate = 44100.0f;
    const UINT32 micCh = 1;
    SimpleMediaType* fFloat = SimpleMediaType::Create(micCh, micRate, true, 32);
    SimpleMediaType* fInt16 = SimpleMediaType::Create(micCh, micRate, false, 16);
    SimpleMediaType* fFloat48 = SimpleMediaType::Create(micCh, 48000.0f, true, 32);
    IAudioMediaType* supported = nullptr;
    hr = apo->IsInputFormatSupported(nullptr, fFloat, &supported);
    CHECK(hr == S_OK && supported == fFloat, "float32 input accepted");
    if (supported) supported->Release();
    supported = nullptr;
    hr = apo->IsInputFormatSupported(nullptr, fInt16, &supported);
    UNCOMPRESSEDAUDIOFORMAT sug{};
    if (supported) supported->GetUncompressedAudioFormat(&sug);
    CHECK(hr == S_FALSE && supported && sug.guidFormatType == MICPAD_SUBTYPE_IEEE_FLOAT &&
              sug.dwSamplesPerFrame == micCh && sug.fFramesPerSecond == micRate,
          "int16 input -> float32 suggested");
    // Kept alive until the end: an object created by the DLL must keep it loaded.
    IAudioMediaType* dllSuggestion = supported;
    supported = nullptr;
    hr = apo->IsOutputFormatSupported(fFloat48, fFloat, &supported);
    CHECK(hr == S_FALSE && supported == fFloat48, "mismatched rate -> opposite format suggested");
    if (supported) supported->Release();

    printf("[LockForProcess]\n");
    const UINT32 blockFrames = 441;  // 10 ms at 44.1 kHz
    std::vector<float> inBuf(blockFrames * micCh), outBuf(blockFrames * micCh);
    APO_CONNECTION_DESCRIPTOR inDesc{APO_CONNECTION_BUFFER_TYPE_EXTERNAL,
                                     reinterpret_cast<UINT_PTR>(inBuf.data()), blockFrames, fFloat,
                                     APO_CONNECTION_DESCRIPTOR_SIGNATURE};
    APO_CONNECTION_DESCRIPTOR outDesc{APO_CONNECTION_BUFFER_TYPE_EXTERNAL,
                                      reinterpret_cast<UINT_PTR>(outBuf.data()), blockFrames, fFloat,
                                      APO_CONNECTION_DESCRIPTOR_SIGNATURE};
    APO_CONNECTION_DESCRIPTOR* pIn = &inDesc;
    APO_CONNECTION_DESCRIPTOR* pOut = &outDesc;
    {
        APO_CONNECTION_DESCRIPTOR i16{APO_CONNECTION_BUFFER_TYPE_EXTERNAL, reinterpret_cast<UINT_PTR>(inBuf.data()),
                                      blockFrames, fInt16, APO_CONNECTION_DESCRIPTOR_SIGNATURE};
        APO_CONNECTION_DESCRIPTOR o48{APO_CONNECTION_BUFFER_TYPE_EXTERNAL, reinterpret_cast<UINT_PTR>(outBuf.data()),
                                      blockFrames, fFloat48, APO_CONNECTION_DESCRIPTOR_SIGNATURE};
        APO_CONNECTION_DESCRIPTOR* pI16 = &i16;
        APO_CONNECTION_DESCRIPTOR* pO48 = &o48;
        CHECK(cfg->LockForProcess(1, &pI16, 1, &pI16) == APOERR_FORMAT_NOT_SUPPORTED, "int16 stream refused");
        CHECK(cfg->LockForProcess(1, &pIn, 1, &pO48) == APOERR_FORMAT_NOT_SUPPORTED,
              "input format != output format refused");
    }
    hr = cfg->LockForProcess(1, &pIn, 1, &pOut);
    CHECK(hr == S_OK, "LockForProcess (hr=0x%08lx)", hr);
    UINT32 chCount = 0;
    apo->GetInputChannelCount(&chCount);
    CHECK(chCount == micCh, "GetInputChannelCount = %u", chCount);

    HANDLE section = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, shmName);
    CHECK(section != nullptr, "APO created the shared section (%ls)", shmName);
    if (!section) return 1;
    auto* h = static_cast<MicPadHeader*>(MapViewOfFile(section, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, MICPAD_SHM_BYTES));
    CHECK(h && h->magic == static_cast<LONG>(MICPAD_MAGIC) && h->version == MICPAD_VERSION &&
              h->ringFrames == MICPAD_RING_FRAMES && h->reservedMicGain == 1.0f,
          "header initialised");
    if (!h) return 1;
    int usedSlot = -1;
    for (int i = 0; i < MICPAD_MAX_SLOTS; ++i)
        if (h->slots[i].state == 1) usedSlot = i;
    CHECK(usedSlot >= 0 && h->slots[usedSlot].sampleRate == 44100 && h->slots[usedSlot].channels == 1,
          "slot %d claimed with stream format", usedSlot);
    if (usedSlot < 0) return 1;

    APO_CONNECTION_PROPERTY inProp{reinterpret_cast<UINT_PTR>(inBuf.data()), blockFrames, BUFFER_VALID,
                                   APO_CONNECTION_PROPERTY_SIGNATURE};
    APO_CONNECTION_PROPERTY outProp{reinterpret_cast<UINT_PTR>(outBuf.data()), 0, BUFFER_INVALID,
                                    APO_CONNECTION_PROPERTY_SIGNATURE};
    APO_CONNECTION_PROPERTY* ppIn = &inProp;
    APO_CONNECTION_PROPERTY* ppOut = &outProp;

    double voicePhase = 0.0;
    auto fillVoice = [&](float amp) {
        for (UINT32 i = 0; i < blockFrames; ++i) {
            inBuf[i] = amp * static_cast<float>(std::sin(voicePhase));
            voicePhase += 2.0 * kPi * 300.0 / micRate;
        }
    };

    printf("[pass-through without app]\n");
    fillVoice(0.2f);
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    bool same = true;
    for (UINT32 i = 0; i < blockFrames; ++i) same &= outBuf[i] == inBuf[i];
    CHECK(same && outProp.u32ValidFrameCount == blockFrames && outProp.u32BufferFlags == BUFFER_VALID,
          "voice untouched while app heartbeat is missing");

    printf("[mixing 1 kHz tone into 44.1 kHz mono mic]\n");
    FakeApp app;
    app.h = h;
    app.Write(48000 / 10);  // pre-roll 100 ms
    std::vector<float> residual;
    for (int block = 0; block < 300; ++block) {  // 3 s
        app.Write(480);
        fillVoice(0.2f);
        rt->APOProcess(1, &ppIn, 1, &ppOut);
        if (block >= 20)
            for (UINT32 i = 0; i < blockFrames; ++i) residual.push_back(outBuf[i] - inBuf[i]);
    }
    ToneStats st = Analyze(residual, micRate);
    CHECK(std::fabs(st.freq - 1000.0) < 10.0, "tone frequency %.1f Hz", st.freq);
    CHECK(std::fabs(st.rms - 0.5 / std::sqrt(2.0)) < 0.02, "tone rms %.4f (expected %.4f)", st.rms, 0.5 / std::sqrt(2.0));
    CHECK(h->slots[usedSlot].underruns == 0, "no underruns in steady state (%ld)", h->slots[usedSlot].underruns);
    CHECK(h->slots[usedSlot].mixing == 1 && h->slots[usedSlot].heartbeatMs != 0, "slot reports mixing");

    printf("[clock drift: app clock 0.1%% slow, then 0.1%% fast, 60 s each]\n");
    LONG before = h->slots[usedSlot].underruns;
    for (int block = 0; block < 6000; ++block) {
        app.Write((block % 2 == 0) ? 479 : 480);  // ~0.1% slow
        fillVoice(0.0f);
        rt->APOProcess(1, &ppIn, 1, &ppOut);
    }
    LONG driftUnderruns = h->slots[usedSlot].underruns - before;
    CHECK(driftUnderruns == 0, "slow app clock absorbed without resync (%ld)", driftUnderruns);
    before = h->slots[usedSlot].underruns;
    for (int block = 0; block < 6000; ++block) {
        app.Write((block % 2 == 0) ? 481 : 480);  // ~0.1% fast
        fillVoice(0.0f);
        rt->APOProcess(1, &ppIn, 1, &ppOut);
    }
    driftUnderruns = h->slots[usedSlot].underruns - before;
    CHECK(driftUnderruns == 0, "fast app clock absorbed without resync (%ld)", driftUnderruns);

    printf("[silent input buffer]\n");
    app.Write(480);
    inProp.u32BufferFlags = BUFFER_SILENT;
    for (auto& v : inBuf) v = 123.0f;  // garbage that must be ignored
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    float peak = 0.0f;
    for (UINT32 i = 0; i < blockFrames; ++i) peak = (std::max)(peak, std::fabs(outBuf[i]));
    CHECK(outProp.u32BufferFlags == BUFFER_VALID && peak > 0.3f && peak <= 0.51f,
          "silent mic still carries the tone (peak %.3f, flags %d)", peak, outProp.u32BufferFlags);
    inProp.u32BufferFlags = BUFFER_VALID;

    printf("[in-place processing]\n");
    app.Write(480);
    fillVoice(0.2f);
    std::vector<float> voiceCopy(inBuf);
    outProp.pBuffer = inProp.pBuffer;
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    peak = 0.0f;
    float tonePeak = 0.0f;
    for (UINT32 i = 0; i < blockFrames; ++i) {
        peak = (std::max)(peak, std::fabs(inBuf[i]));
        tonePeak = (std::max)(tonePeak, std::fabs(inBuf[i] - voiceCopy[i]));
    }
    CHECK(peak > 0.5f && peak <= 0.71f && tonePeak > 0.45f && tonePeak <= 0.51f,
          "in-place keeps the voice and adds the tone (peak %.3f, tone %.3f)", peak, tonePeak);
    outProp.pBuffer = reinterpret_cast<UINT_PTR>(outBuf.data());

    printf("[app stops]\n");
    InterlockedExchange64(&h->appHeartbeatMs, static_cast<LONG64>(GetTickCount64()) - 2000);
    fillVoice(0.2f);
    rt->APOProcess(1, &ppIn, 1, &ppOut);  // fades the sounds out (5 ms)
    fillVoice(0.2f);
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    same = true;
    for (UINT32 i = 0; i < blockFrames; ++i) same &= outBuf[i] == inBuf[i];
    CHECK(same && h->slots[usedSlot].mixing == 0, "stale heartbeat -> voice only");

    // The app is open but nothing plays: the ring is silence and the voice passes bit-exact,
    // loud peaks included (the limiter is for the sum of voice and sounds).
    printf("[app connected, no sound playing]\n");
    app.amp = 0.0f;
    for (int i = 0; i < 40; ++i) {  // the cursor reaches the silent part, the limiter's hold runs out
        app.Write(480);
        fillVoice(0.0f);
        rt->APOProcess(1, &ppIn, 1, &ppOut);
    }
    auto loudVoice = [&]() {
        for (UINT32 i = 0; i < blockFrames; ++i) inBuf[i] = -2.0f + 4.0f * static_cast<float>(i) / (blockFrames - 1);
        inBuf[0] = std::numeric_limits<float>::quiet_NaN();
        inBuf[1] = std::numeric_limits<float>::infinity();
        inBuf[2] = -std::numeric_limits<float>::infinity();
    };
    app.Write(480);
    loudVoice();
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    CHECK(std::memcmp(outBuf.data(), inBuf.data(), blockFrames * sizeof(float)) == 0 && h->slots[usedSlot].mixing == 1,
          "voice bit-exact above the knee too while the ring is silent");

    // A sound that cancels out in a mono microphone (left = -right): the ring is not silent,
    // so the limiter runs, and what it does to the voice alone can be measured.
    printf("[limiter]\n");
    for (int i = 0; i < 20; ++i) {
        app.WriteRaw(0.25f, 480);
        fillVoice(0.0f);
        rt->APOProcess(1, &ppIn, 1, &ppOut);
    }
    app.WriteRaw(0.25f, 480);
    loudVoice();
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    bool exactBelowKnee = true, boundedAbove = true, monotonic = true;
    for (UINT32 i = 3; i < blockFrames; ++i) {
        const float x = inBuf[i], y = outBuf[i];
        if (std::fabs(x) <= 0.8f) exactBelowKnee &= y == x;
        else boundedAbove &= std::fabs(y) > 0.8f && std::fabs(y) <= 1.0f && (y > 0) == (x > 0);
        if (i > 3) monotonic &= outBuf[i] >= outBuf[i - 1];
    }
    CHECK(exactBelowKnee, "bit-exact below |x| = 0.8");
    CHECK(boundedAbove && monotonic, "soft knee above 0.8, never beyond 1.0, monotonic");
    CHECK(outBuf[0] == 0.0f && outBuf[1] == 1.0f && outBuf[2] == -1.0f, "NaN -> 0, +Inf -> 1, -Inf -> -1 (%g %g %g)",
          outBuf[0], outBuf[1], outBuf[2]);

    // A loud, steady voice (0.95) while a sound plays and then stops: the limiter must let go
    // without a step between blocks (0.95 limited is ~0.886), and give the voice back bit-exact.
    printf("[limiter release]\n");
    {
        float prev = 0.0f, maxStep = 0.0f;
        bool first = true;
        for (int b = 0; b < 60; ++b) {
            app.WriteRaw(b < 10 ? 0.25f : 0.0f, 480);  // cancels out in mono: only the limiter shows
            for (auto& v : inBuf) v = 0.95f;
            rt->APOProcess(1, &ppIn, 1, &ppOut);
            for (UINT32 i = 0; i < blockFrames; ++i) {
                if (!first) maxStep = (std::max)(maxStep, std::fabs(outBuf[i] - prev));
                prev = outBuf[i];
                first = false;
            }
        }
        CHECK(maxStep < 0.001f, "no step when the limiter lets go (largest step %.4f)", maxStep);
        CHECK(outBuf[0] == 0.95f && outBuf[blockFrames - 1] == 0.95f, "voice bit-exact again after the hold (%.4f)",
              outBuf[blockFrames - 1]);
    }

    printf("[clipping]\n");
    app.amp = 1.0f;
    for (int i = 0; i < 10; ++i) {
        app.Write(480);
        for (auto& v : inBuf) v = 0.9f;
        rt->APOProcess(1, &ppIn, 1, &ppOut);
    }
    float maxv = -10.f, minv = 10.f;
    for (UINT32 i = 0; i < blockFrames; ++i) {
        maxv = (std::max)(maxv, outBuf[i]);
        minv = (std::min)(minv, outBuf[i]);
    }
    CHECK(maxv <= 1.0f && minv >= -1.0f && maxv > 0.95f, "output limited to [-1, 1] (%.3f..%.3f)", minv, maxv);
    app.amp = 0.5f;

    printf("[teardown]\n");
    hr = cfg->UnlockForProcess();
    CHECK(hr == S_OK && h->slots[usedSlot].state == 0, "UnlockForProcess frees the slot");

    printf("[Lock / Unlock / Lock on the same object]\n");
    hr = cfg->LockForProcess(1, &pIn, 1, &pOut);
    CHECK(hr == S_OK, "second LockForProcess (hr=0x%08lx)", hr);
    residual.clear();
    for (int block = 0; block < 60; ++block) {
        app.Write(480);
        fillVoice(0.0f);
        rt->APOProcess(1, &ppIn, 1, &ppOut);
        if (block >= 10) residual.insert(residual.end(), outBuf.begin(), outBuf.end());
    }
    st = Analyze(residual, micRate);
    CHECK(std::fabs(st.rms - 0.5 / std::sqrt(2.0)) < 0.02 && std::fabs(st.freq - 1000.0) < 10.0,
          "mixes again after relock (rms %.4f, %.1f Hz)", st.rms, st.freq);
    CHECK(cfg->UnlockForProcess() == S_OK, "UnlockForProcess again");

    LPGUID effects = nullptr;
    UINT effectCount = 99;
    CHECK(sfx2->GetEffectsList(&effects, &effectCount, nullptr) == S_OK && effectCount == 0, "GetEffectsList empty");

    rt->Release();
    cfg->Release();
    sfx->Release();
    sfx2->Release();
    apo->Release();
    fInt16->Release();
    fFloat48->Release();
    fFloat->Release();

    // ---- Underflow: the app is alive (fresh heartbeat) but its writer stops ----------
    printf("[writer stalls with a fresh heartbeat]\n");
    {
        Rig r;
        CHECK(r.Create(factory, h, 2, 48000.0f), "48 kHz stereo instance");
        app.freq = 1000.0;
        app.amp = 0.5f;
        app.Write(4800);
        for (int b = 0; b < 50; ++b) {
            app.Write(480);
            r.Voice(0.0f);
            r.Process();
        }
        const LONG u0 = r.Underruns(h);
        int audible = 0;
        bool tailSilent = true;
        for (int b = 0; b < 20; ++b) {
            app.Touch();
            r.Process();
            bool any = false;
            for (float v : r.out) any |= v != 0.0f;
            if (any) ++audible;
            if (b >= 8 && any) tailSilent = false;
        }
        CHECK(tailSilent, "nothing replayed after the ring drains (blocks 8..19 silent)");
        CHECK(audible <= 6, "only the buffered audio plays (%d blocks)", audible);
        CHECK(r.Underruns(h) - u0 == 1, "stall counted once (%ld)", r.Underruns(h) - u0);
        std::vector<float> res;
        float maxStep = 0.0f, prev = 0.0f;
        LONG64 lastRead = h->slots[r.slot].readFrame, maxAdvance = 0;
        for (int b = 0; b < 100; ++b) {
            app.Write(480);
            r.Process();
            const LONG64 rf = h->slots[r.slot].readFrame;
            maxAdvance = (std::max)(maxAdvance, rf - lastRead);
            lastRead = rf;
            for (UINT32 i = 0; i < r.frames; ++i) {
                const float v = r.out[static_cast<size_t>(i) * 2];
                maxStep = (std::max)(maxStep, std::fabs(v - prev));
                prev = v;
                if (b >= 20) res.push_back(v);
            }
        }
        st = Analyze(res, 48000.0);
        CHECK(std::fabs(st.rms - 0.5 / std::sqrt(2.0)) < 0.02 && std::fabs(st.freq - 1000.0) < 10.0,
              "resumes when the writer comes back (rms %.4f, %.1f Hz)", st.rms, st.freq);
        CHECK(maxStep < 0.1f, "resume fades in without a click (max step %.4f)", maxStep);
        CHECK(maxAdvance <= 490, "short stall: the cursor continues where it stopped (max advance %lld / block)",
              maxAdvance);
        CHECK(r.Underruns(h) - u0 == 1, "no further underruns after resuming (%ld)", r.Underruns(h) - u0);
        r.Destroy();
    }

    // ---- Long stall: the writer comes back ~110 ms ahead (silence, then new audio) -------
    // The app skips forward after a long hiccup; the cursor must follow it instead of
    // keeping ~125 ms of extra delay that the 0.5% rate correction takes ~30 s to absorb.
    printf("[long stall, writer resumes ahead]\n");
    {
        Rig r;
        CHECK(r.Create(factory, h, 2, 48000.0f), "48 kHz stereo instance");
        app.freq = 1000.0;
        app.amp = 0.5f;
        app.Write(4800);
        for (int b = 0; b < 50; ++b) {
            app.Write(480);
            r.Voice(0.0f);
            r.Process();
        }
        bool sane = true, forward = true;
        float maxStep = 0.0f, prev = r.out[static_cast<size_t>(r.frames - 1) * 2];
        LONG64 lastRead = h->slots[r.slot].readFrame;
        auto step = [&]() {
            r.Process();
            sane &= r.OutputSane();
            const LONG64 rf = h->slots[r.slot].readFrame;
            forward &= rf >= lastRead;
            lastRead = rf;
            for (UINT32 i = 0; i < r.frames; ++i) {
                const float v = r.out[static_cast<size_t>(i) * 2];
                maxStep = (std::max)(maxStep, std::fabs(v - prev));
                prev = v;
            }
        };
        for (int b = 0; b < 30; ++b) {  // ~300 ms stalled, heartbeat fresh
            app.Touch();
            step();
        }
        const LONG64 held = lastRead;
        app.amp = 0.0f;
        app.Write(4800);  // 100 ms of silence...
        app.amp = 0.5f;
        app.freq = 600.0;
        app.phase = 0.0;  // the app ramps in what follows a lead-in (MicRingWriter.FadeInFrames)
        app.Write(480);   // ...then new audio, in one go
        int lagBlock = -1;
        LONG64 lag = 0;
        std::vector<float> res;
        for (int b = 0; b < 60; ++b) {
            if (b > 0) app.Write(480);
            step();
            lag = h->writeFrame - h->slots[r.slot].readFrame;
            if (lagBlock < 0 && lag < 1920 + 500) lagBlock = b;
            if (b >= 20)
                for (UINT32 i = 0; i < r.frames; ++i) res.push_back(r.out[static_cast<size_t>(i) * 2]);
        }
        CHECK(lastRead > held && forward, "cursor only moves forward (no frame played twice)");
        CHECK(lagBlock >= 0 && lagBlock <= 5, "lag back near the 40 ms target in %d blocks (now %lld frames)",
              lagBlock, lag);
        CHECK(std::llabs(lag - 1920) < 500, "lag stays near the target (%lld frames, target 1920)", lag);
        CHECK(sane && maxStep < 0.1f, "output finite, no step (max step %.4f)", maxStep);
        st = Analyze(res, 48000.0);
        CHECK(std::fabs(st.rms - 0.5 / std::sqrt(2.0)) < 0.02 && std::fabs(st.freq - 600.0) < 10.0,
              "new audio plays at full level (rms %.4f, %.1f Hz)", st.rms, st.freq);
        app.freq = 1000.0;
        r.Destroy();
    }

    // ---- Overflow: the ring gets far ahead of the cursor (engine stalled, second writer) ----
    printf("[overflow: the writer runs away from the cursor]\n");
    {
        Rig r;
        CHECK(r.Create(factory, h, 2, 48000.0f), "48 kHz stereo instance");
        app.freq = 1000.0;
        app.amp = 0.5f;
        app.Write(4800);
        for (int b = 0; b < 50; ++b) {
            app.Write(480);
            r.Voice(0.0f);
            r.Process();
        }
        const LONG u0 = r.Underruns(h);
        bool sane = true;
        for (int b = 0; b < 100; ++b) {  // twice real time: the lead passes the 250 ms limit every ~20 blocks
            app.Write(960);
            r.Process();
            sane &= r.OutputSane();
        }
        CHECK(sane && r.Underruns(h) - u0 >= 2, "every repositioning of the cursor is counted (%ld in 1 s)",
              r.Underruns(h) - u0);
        r.Destroy();
    }

    // ---- The heartbeat expires while a sound plays: fade out, no click -----------------
    printf("[heartbeat expires in the middle of a sound]\n");
    {
        Rig r;
        CHECK(r.Create(factory, h, 1, 48000.0f), "48 kHz mono instance");
        // Make sure this instance starts from silence (no stale heartbeat in between).
        InterlockedExchange64(&h->appHeartbeatMs, static_cast<LONG64>(GetTickCount64()) - 2000);
        r.Process();
        app.Write(4800);
        r.Process();
        float startPeak = 0.0f, startStep = 0.0f, prev = 0.0f;
        for (UINT32 i = 0; i < 24; ++i) startPeak = (std::max)(startPeak, std::fabs(r.out[i]));
        for (float v : r.out) {
            startStep = (std::max)(startStep, std::fabs(v - prev));
            prev = v;
        }
        CHECK(startPeak < 0.06f && startStep < 0.1f, "mixing starts with a fade-in (first 0.5 ms peak %.4f, max step %.4f)",
              startPeak, startStep);
        app.freq = 1030.0;  // not phase-locked to the 10 ms blocks
        for (int b = 0; b < 30 || (b < 80 && std::fabs(r.out[r.frames - 1]) < 0.3f); ++b) {
            app.Write(480);
            r.Process();
        }
        app.freq = 1000.0;
        prev = r.out[r.frames - 1];
        CHECK(std::fabs(prev) >= 0.3f, "heartbeat expires mid-waveform (last sample %.3f)", prev);
        InterlockedExchange64(&h->appHeartbeatMs, static_cast<LONG64>(GetTickCount64()) - 2000);
        float maxStep = 0.0f;
        bool restSilent = true;
        for (int b = 0; b < 3; ++b) {
            r.Process();
            for (UINT32 i = 0; i < r.frames; ++i) {
                maxStep = (std::max)(maxStep, std::fabs(r.out[i] - prev));
                prev = r.out[i];
                if ((b > 0 || i >= 250) && r.out[i] != 0.0f) restSilent = false;
            }
        }
        CHECK(maxStep < 0.1f, "decays without a step (max step %.4f, tone alone ~0.065)", maxStep);
        CHECK(restSilent, "silent after the 5 ms fade");
        r.Destroy();
    }

    // ---- Hostile values in the section -------------------------------------------------
    printf("[hostile shared memory]\n");
    {
        Rig r;
        CHECK(r.Create(factory, h, 2, 48000.0f), "48 kHz stereo instance");
        app.amp = 0.5f;
        app.Write(4800);
        auto run = [&](int blocks) {
            bool sane = true;
            for (int b = 0; b < blocks; ++b) {
                r.Voice(0.3f);
                r.Process();
                sane &= r.OutputSane();
            }
            return sane;
        };
        auto runWriting = [&](int blocks) {
            bool sane = true;
            for (int b = 0; b < blocks; ++b) {
                app.Write(480);
                r.Voice(0.3f);
                r.Process();
                sane &= r.OutputSane();
            }
            return sane;
        };
        CHECK(runWriting(20), "normal mixing");
        const LONG64 w0 = h->writeFrame;
        InterlockedExchange64(&h->writeFrame, -5);
        app.Touch();
        CHECK(run(5), "writeFrame negative");
        InterlockedExchange64(&h->writeFrame, (std::numeric_limits<LONG64>::max)());
        app.Touch();
        CHECK(run(5), "writeFrame = INT64_MAX");
        InterlockedExchange64(&h->writeFrame, w0);
        CHECK(runWriting(20), "writeFrame restored");
        InterlockedExchange64(&h->writeFrame, h->writeFrame - 10000);
        CHECK(runWriting(20), "writeFrame jumps back by 10000 frames");
        InterlockedExchange64(&h->writeFrame, h->writeFrame + 3000000);
        CHECK(runWriting(20), "writeFrame jumps ahead past the whole ring");
        const float nasty[] = {std::numeric_limits<float>::quiet_NaN(), std::numeric_limits<float>::infinity(),
                               -std::numeric_limits<float>::infinity(), 1e30f, -1e30f};
        bool sane = true;
        for (float v : nasty) {
            for (int b = 0; b < 8; ++b) {
                app.WriteRaw(v, 480);
                r.Voice(0.3f);
                r.Process();
                sane &= r.OutputSane();
            }
        }
        CHECK(sane, "NaN / Inf / 1e30 in the ring: output finite and within [-1, 1]");
        CHECK(runWriting(20), "recovers with a normal tone");

        // A heartbeat in the future (garbage) must not keep the mixing on.
        bool voiceOnly = false;
        sane = true;
        for (int b = 0; b < 5; ++b) {
            app.Write(480);
            InterlockedExchange64(&h->appHeartbeatMs, (std::numeric_limits<LONG64>::max)());
            r.Voice(0.3f);
            r.Process();
            sane &= r.OutputSane();
            voiceOnly = r.OutputEqualsInput();
        }
        CHECK(sane && voiceOnly, "heartbeat = INT64_MAX -> voice only");
        voiceOnly = false;
        for (int b = 0; b < 5; ++b) {
            app.Write(480);
            InterlockedExchange64(&h->appHeartbeatMs, static_cast<LONG64>(GetTickCount64()) + 60000);
            r.Voice(0.3f);
            r.Process();
            voiceOnly = r.OutputEqualsInput();
        }
        CHECK(voiceOnly, "heartbeat 60 s in the future -> voice only");

        // The old micGain field (offset 48) is ignored: the voice passes unchanged even
        // while the (silent) ring is being mixed in.
        app.amp = 0.0f;
        runWriting(20);
        const float gains[] = {0.0f, std::numeric_limits<float>::quiet_NaN(), 1e30f, -1.0f};
        bool untouched = true;
        for (float g : gains) {
            h->reservedMicGain = g;
            app.Write(480);
            r.Voice(0.3f);
            r.Process();
            untouched &= r.OutputEqualsInput() && h->slots[r.slot].mixing == 1;
        }
        h->reservedMicGain = 1.0f;
        app.amp = 0.5f;
        CHECK(untouched, "garbage at offset 48 (old micGain: 0, NaN, 1e30, -1) leaves the voice untouched");
        r.Destroy();
    }

    // ---- Formats ------------------------------------------------------------------------
    printf("[format matrix]\n");
    {
        struct Fmt {
            UINT32 ch;
            float rate;
        } fmts[] = {{2, 48000.0f}, {1, 48000.0f}, {1, 16000.0f}, {1, 44100.0f}, {2, 96000.0f}, {4, 48000.0f}};
        for (const Fmt& f : fmts) {
            Rig r;
            if (!r.Create(factory, h, f.ch, f.rate)) {
                CHECK(false, "%u ch @ %.0f Hz: create/lock", f.ch, f.rate);
                continue;
            }
            app.freq = 1000.0;
            app.amp = 0.5f;
            app.Write(4800);
            std::vector<float> res;
            bool channelsMatch = true, sane = true;
            for (int b = 0; b < 150; ++b) {
                app.Write(480);
                r.Voice(0.0f);
                r.Process();
                sane &= r.OutputSane() && r.outP.u32ValidFrameCount == r.frames;
                if (b < 20) continue;
                for (UINT32 i = 0; i < r.frames; ++i) {
                    const float v = r.out[static_cast<size_t>(i) * f.ch];
                    res.push_back(v);
                    for (UINT32 c = 1; c < f.ch; ++c)
                        channelsMatch &= std::fabs(r.out[static_cast<size_t>(i) * f.ch + c] - v) < 1e-6f;
                }
            }
            st = Analyze(res, f.rate);
            CHECK(sane && channelsMatch && std::fabs(st.freq - 1000.0) < 10.0 &&
                      std::fabs(st.rms - 0.5 / std::sqrt(2.0)) < 0.02 && r.Underruns(h) == 0,
                  "%u ch @ %.0f Hz: %.1f Hz, rms %.4f, underruns %ld", f.ch, f.rate, st.freq, st.rms, r.Underruns(h));
            r.Destroy();
        }
    }

    // ---- Resampler quality ---------------------------------------------------------------
    // 15 kHz at 48 kHz with the app clock 0.1% fast: the read position sweeps every
    // fractional phase. Linear interpolation drops to ~0.56 of the level at phase 0.5;
    // 4-point Hermite stays above ~0.75.
    printf("[resampler: 15 kHz tone, 48k -> 48k, 0.1%% drift]\n");
    {
        Rig r;
        CHECK(r.Create(factory, h, 1, 48000.0f), "48 kHz mono instance");
        app.freq = 15000.0;
        app.amp = 0.5f;
        app.Write(4800);
        std::vector<float> res;
        for (int b = 0; b < 600; ++b) {
            app.Write((b % 2 == 0) ? 481 : 480);
            r.Voice(0.0f);
            r.Process();
            if (b >= 300) res.insert(res.end(), r.out.begin(), r.out.end());
        }
        double lo = 1e9, hi = 0.0;
        for (size_t i = 0; i + 48 <= res.size(); i += 48) {
            double s = 0.0;
            for (size_t k = 0; k < 48; ++k) s += res[i + k] * res[i + k];
            const double rms = std::sqrt(s / 48.0);
            lo = (std::min)(lo, rms);
            hi = (std::max)(hi, rms);
        }
        const double ratio = hi > 0 ? lo / hi : 0.0;
        CHECK(ratio > 0.70, "level variation min/max = %.3f (linear ~0.56)", ratio);
        app.freq = 1000.0;
        r.Destroy();
    }

    // ---- DLL lifetime ----------------------------------------------------------------------
    printf("[DllCanUnloadNow]\n");
    {
        IAudioProcessingObject* live = nullptr;
        factory->CreateInstance(nullptr, __uuidof(IAudioProcessingObject), reinterpret_cast<void**>(&live));
        CHECK(live && canUnload() == S_FALSE, "S_FALSE while an APO is alive");
        if (live) live->Release();
        CHECK(dllSuggestion && canUnload() == S_FALSE, "S_FALSE while a suggested media type is alive");
        if (dllSuggestion) dllSuggestion->Release();
    }
    factory->Release();
    CHECK(canUnload() == S_OK, "DllCanUnloadNow after release");

    UnmapViewOfFile(h);
    CloseHandle(section);
    DeleteFileW(logFile);
    DeleteFileW(oldLogFile);
    RemoveDirectoryW(logDir);
    RemoveDirectoryW(logMid);
    RemoveDirectoryW(logRoot);
    printf("\n%s (%d failure%s)\n", g_failures ? "FAILED" : "ALL PASSED", g_failures, g_failures == 1 ? "" : "s");
    return g_failures ? 1 : 0;
}
