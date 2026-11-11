// End-to-end host: runs MicPadApo.dll in real time the way audiodg would (48 kHz
// stereo, 10 ms blocks, silent microphone) while the real MicPad app writes into
// the shared ring. Prints what the "microphone" carries every half second.
//
// Usage: E2EHost.exe <MicPadApo.dll> <section name> <seconds>
//   Run MicPad.exe with the same MICPAD_SHM_NAME to connect it to this host.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <audioenginebaseapo.h>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <vector>

#include "../micpad_shared.h"
#include "../simple_media_type.h"

static const CLSID CLSID_MicPadApo =
    {0xbb6dd259, 0xc6e6, 0x406e, {0x8d, 0x61, 0x22, 0x2d, 0x6c, 0xe8, 0x69, 0x00}};
typedef HRESULT(STDAPICALLTYPE* GetClassObjectFn)(REFCLSID, REFIID, void**);

int wmain(int argc, wchar_t** argv) {
    if (argc < 4) {
        printf("usage: E2EHost <MicPadApo.dll> <section name> <seconds>\n");
        return 2;
    }
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    SetEnvironmentVariableW(MICPAD_SHM_NAME_ENV, argv[2]);
    const int seconds = _wtoi(argv[3]);

    HMODULE dll = LoadLibraryW(argv[1]);
    if (!dll) return printf("cannot load dll (%lu)\n", GetLastError()), 2;
    auto getClassObject = reinterpret_cast<GetClassObjectFn>(GetProcAddress(dll, "DllGetClassObject"));
    IClassFactory* factory = nullptr;
    IAudioProcessingObject* apo = nullptr;
    IAudioProcessingObjectRT* rt = nullptr;
    IAudioProcessingObjectConfiguration* cfg = nullptr;
    if (FAILED(getClassObject(CLSID_MicPadApo, __uuidof(IClassFactory), reinterpret_cast<void**>(&factory))) ||
        FAILED(factory->CreateInstance(nullptr, __uuidof(IAudioProcessingObject), reinterpret_cast<void**>(&apo))))
        return printf("cannot create APO\n"), 1;
    apo->QueryInterface(__uuidof(IAudioProcessingObjectRT), reinterpret_cast<void**>(&rt));
    apo->QueryInterface(__uuidof(IAudioProcessingObjectConfiguration), reinterpret_cast<void**>(&cfg));
    APOInitBaseStruct init{sizeof(APOInitBaseStruct), CLSID_MicPadApo};
    apo->Initialize(sizeof(init), reinterpret_cast<BYTE*>(&init));

    const UINT32 ch = 2, block = 480;
    SimpleMediaType* fmt = SimpleMediaType::Create(ch, 48000.0f, true, 32);
    std::vector<float> in(block * ch, 0.0f), out(block * ch, 0.0f);
    APO_CONNECTION_DESCRIPTOR inD{APO_CONNECTION_BUFFER_TYPE_EXTERNAL, reinterpret_cast<UINT_PTR>(in.data()), block, fmt,
                                  APO_CONNECTION_DESCRIPTOR_SIGNATURE};
    APO_CONNECTION_DESCRIPTOR outD{APO_CONNECTION_BUFFER_TYPE_EXTERNAL, reinterpret_cast<UINT_PTR>(out.data()), block, fmt,
                                   APO_CONNECTION_DESCRIPTOR_SIGNATURE};
    APO_CONNECTION_DESCRIPTOR* pIn = &inD;
    APO_CONNECTION_DESCRIPTOR* pOut = &outD;
    HRESULT hr = cfg->LockForProcess(1, &pIn, 1, &pOut);
    if (FAILED(hr)) return printf("LockForProcess failed 0x%08lx\n", hr), 1;
    printf("APO ready on %ls; waiting for MicPad...\n", argv[2]);
    fflush(stdout);

    APO_CONNECTION_PROPERTY inP{reinterpret_cast<UINT_PTR>(in.data()), block, BUFFER_SILENT, APO_CONNECTION_PROPERTY_SIGNATURE};
    APO_CONNECTION_PROPERTY outP{reinterpret_cast<UINT_PTR>(out.data()), 0, BUFFER_INVALID, APO_CONNECTION_PROPERTY_SIGNATURE};
    APO_CONNECTION_PROPERTY* ppIn = &inP;
    APO_CONNECTION_PROPERTY* ppOut = &outP;

    HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    LARGE_INTEGER freq, start, now;
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&start);
    long long blocksDone = 0;
    double sum = 0, peak = 0, lastSample = 0, globalPeak = 0;
    long long frames = 0, crossings = 0, glitches = 0;
    int windows = 0, loudWindows = 0;
    const long long total = static_cast<long long>(seconds) * 100;

    while (blocksDone < total) {
        QueryPerformanceCounter(&now);
        const long long due = (now.QuadPart - start.QuadPart) * 100 / freq.QuadPart;
        if (blocksDone >= due) {
            LARGE_INTEGER t{};
            t.QuadPart = -10000;  // 1 ms
            SetWaitableTimer(timer, &t, 0, nullptr, nullptr, FALSE);
            WaitForSingleObject(timer, INFINITE);
            continue;
        }
        inP.u32BufferFlags = BUFFER_SILENT;
        rt->APOProcess(1, &ppIn, 1, &ppOut);
        ++blocksDone;
        for (UINT32 i = 0; i < block; ++i) {
            const double l = out[i * ch], r = out[i * ch + 1];
            sum += l * l;
            if (std::fabs(l) > peak) peak = std::fabs(l);
            if (lastSample < 0 && l >= 0) ++crossings;
            // A jump this large inside a smooth tone means a dropout or discontinuity.
            if (std::fabs(l - lastSample) > 0.25 && std::fabs(lastSample) > 1e-6) ++glitches;
            if (std::fabs(l - r) > 1e-6) ++glitches;
            lastSample = l;
            ++frames;
        }
        if (blocksDone % 50 == 0) {
            const double rms = std::sqrt(sum / frames);
            const double hz = crossings * 48000.0 / frames;
            printf("t=%5.1fs  rms=%.3f  peak=%.3f  freq=%6.1f Hz  %s\n", blocksDone / 100.0, rms, peak, hz,
                   (outP.u32BufferFlags == BUFFER_SILENT) ? "silent" : "valid");
            fflush(stdout);
            ++windows;
            if (rms > 0.05) ++loudWindows;
            if (peak > globalPeak) globalPeak = peak;
            sum = peak = 0;
            frames = crossings = 0;
        }
    }
    printf("SUMMARY windows=%d loud=%d peak=%.3f glitches=%lld\n", windows, loudWindows, globalPeak, glitches);
    cfg->UnlockForProcess();
    rt->Release();
    cfg->Release();
    apo->Release();
    factory->Release();
    fmt->Release();
    CloseHandle(timer);
    return loudWindows > 0 ? 0 : 1;
}
