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
#include <cstdio>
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
        InterlockedExchange64(&h->appHeartbeatMs, static_cast<LONG64>(GetTickCount64()));
    }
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

int wmain(int argc, wchar_t** argv) {
    if (argc < 2) {
        printf("usage: ApoHarness <MicPadApo.dll>\n");
        return 2;
    }
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);

    wchar_t shmName[64];
    swprintf_s(shmName, L"Local\\MicPadTest_%lu", GetCurrentProcessId());
    SetEnvironmentVariableW(MICPAD_SHM_NAME_ENV, shmName);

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
    if (!getClassObject) return 1;

    printf("[COM]\n");
    IClassFactory* factory = nullptr;
    HRESULT hr = getClassObject(CLSID_MicPadApo, __uuidof(IClassFactory), reinterpret_cast<void**>(&factory));
    CHECK(SUCCEEDED(hr) && factory, "class factory (hr=0x%08lx)", hr);
    IUnknown* bogus = nullptr;
    CHECK(getClassObject(GUID_NULL, __uuidof(IClassFactory), reinterpret_cast<void**>(&bogus)) ==
              CLASS_E_CLASSNOTAVAILABLE, "unknown CLSID rejected");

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
    if (supported) supported->Release();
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
              h->ringFrames == MICPAD_RING_FRAMES && h->micGain == 1.0f,
          "header initialised");
    int usedSlot = -1;
    for (int i = 0; i < MICPAD_MAX_SLOTS; ++i)
        if (h->slots[i].state == 1) usedSlot = i;
    CHECK(usedSlot >= 0 && h->slots[usedSlot].sampleRate == 44100 && h->slots[usedSlot].channels == 1,
          "slot %d claimed with stream format", usedSlot);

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

    printf("[in-place processing + mic gain]\n");
    app.Write(480);
    h->micGain = 0.0f;
    fillVoice(0.2f);
    outProp.pBuffer = inProp.pBuffer;
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    peak = 0.0f;
    for (UINT32 i = 0; i < blockFrames; ++i) peak = (std::max)(peak, std::fabs(inBuf[i]));
    CHECK(peak > 0.3f && peak <= 0.51f, "in-place with voice muted keeps only the tone (peak %.3f)", peak);
    h->micGain = 1.0f;
    outProp.pBuffer = reinterpret_cast<UINT_PTR>(outBuf.data());

    printf("[app stops]\n");
    InterlockedExchange64(&h->appHeartbeatMs, static_cast<LONG64>(GetTickCount64()) - 2000);
    fillVoice(0.2f);
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    same = true;
    for (UINT32 i = 0; i < blockFrames; ++i) same &= outBuf[i] == inBuf[i];
    CHECK(same && h->slots[usedSlot].mixing == 0, "stale heartbeat -> voice only");

    printf("[clipping]\n");
    app.amp = 1.0f;
    app.Write(480);
    for (auto& v : inBuf) v = 0.9f;
    rt->APOProcess(1, &ppIn, 1, &ppOut);
    float maxv = -10.f, minv = 10.f;
    for (UINT32 i = 0; i < blockFrames; ++i) {
        maxv = (std::max)(maxv, outBuf[i]);
        minv = (std::min)(minv, outBuf[i]);
    }
    CHECK(maxv <= 1.0f && minv >= -1.0f, "output clamped to [-1, 1] (%.3f..%.3f)", minv, maxv);

    printf("[teardown]\n");
    hr = cfg->UnlockForProcess();
    CHECK(hr == S_OK && h->slots[usedSlot].state == 0, "UnlockForProcess frees the slot");

    LPGUID effects = nullptr;
    UINT effectCount = 99;
    CHECK(sfx2->GetEffectsList(&effects, &effectCount, nullptr) == S_OK && effectCount == 0, "GetEffectsList empty");

    rt->Release();
    cfg->Release();
    sfx->Release();
    sfx2->Release();
    apo->Release();
    factory->Release();
    fFloat->Release();
    fInt16->Release();
    fFloat48->Release();
    CHECK(canUnload() == S_OK, "DllCanUnloadNow after release");

    UnmapViewOfFile(h);
    CloseHandle(section);
    printf("\n%s (%d failure%s)\n", g_failures ? "FAILED" : "ALL PASSED", g_failures, g_failures == 1 ? "" : "s");
    return g_failures ? 1 : 0;
}
