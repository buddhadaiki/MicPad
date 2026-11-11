// Minimal IAudioMediaType implementation for uncompressed PCM / float formats.
// Used by the APO to suggest a float format, and by the test harness.
#pragma once
#include <windows.h>
#include <mmreg.h>
#include <ks.h>
#include <ksmedia.h>
#include <audiomediatype.h>
#include <new>

// The DLL defines these (before including this header) to count live objects for
// DllCanUnloadNow; the test programs leave them as no-ops.
#ifndef MICPAD_OBJECT_CREATED
#define MICPAD_OBJECT_CREATED() ((void)0)
#endif
#ifndef MICPAD_OBJECT_DESTROYED
#define MICPAD_OBJECT_DESTROYED() ((void)0)
#endif

static const GUID MICPAD_SUBTYPE_IEEE_FLOAT =
    {0x00000003, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}};
static const GUID MICPAD_SUBTYPE_PCM =
    {0x00000001, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}};

class SimpleMediaType final : public IAudioMediaType {
public:
    static SimpleMediaType* Create(UINT32 channels, float rate, bool isFloat, UINT32 bits) {
        return new (std::nothrow) SimpleMediaType(channels, rate, isFloat, bits);
    }

    // IUnknown
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IAudioMediaType)) {
            *ppv = static_cast<IAudioMediaType*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&m_ref); }
    STDMETHODIMP_(ULONG) Release() override {
        ULONG r = InterlockedDecrement(&m_ref);
        if (r == 0) delete this;
        return r;
    }

    // IAudioMediaType
    STDMETHODIMP IsCompressedFormat(BOOL* pfCompressed) override {
        if (!pfCompressed) return E_POINTER;
        *pfCompressed = FALSE;
        return S_OK;
    }
    STDMETHODIMP IsEqual(IAudioMediaType* other, DWORD* flags) override {
        if (!other || !flags) return E_POINTER;
        *flags = 0;
        UNCOMPRESSEDAUDIOFORMAT o{};
        if (FAILED(other->GetUncompressedAudioFormat(&o))) return S_OK;
        if (o.guidFormatType == m_fmt.guidFormatType &&
            o.dwSamplesPerFrame == m_fmt.dwSamplesPerFrame &&
            o.dwBytesPerSampleContainer == m_fmt.dwBytesPerSampleContainer &&
            o.dwValidBitsPerSample == m_fmt.dwValidBitsPerSample &&
            o.fFramesPerSecond == m_fmt.fFramesPerSecond) {
            *flags = 0x1 | 0x2 | 0x4;  // types, data and user data are equal
        }
        return S_OK;
    }
    STDMETHODIMP_(const WAVEFORMATEX*) GetAudioFormat() override { return &m_wfx.Format; }
    STDMETHODIMP GetUncompressedAudioFormat(UNCOMPRESSEDAUDIOFORMAT* p) override {
        if (!p) return E_POINTER;
        *p = m_fmt;
        return S_OK;
    }

private:
    SimpleMediaType(UINT32 channels, float rate, bool isFloat, UINT32 bits) {
        MICPAD_OBJECT_CREATED();
        m_fmt.guidFormatType = isFloat ? MICPAD_SUBTYPE_IEEE_FLOAT : MICPAD_SUBTYPE_PCM;
        m_fmt.dwSamplesPerFrame = channels;
        m_fmt.dwBytesPerSampleContainer = bits / 8;
        m_fmt.dwValidBitsPerSample = bits;
        m_fmt.fFramesPerSecond = rate;
        m_fmt.dwChannelMask = channels == 1 ? SPEAKER_FRONT_CENTER
                            : channels == 2 ? (SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT) : 0;

        m_wfx.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
        m_wfx.Format.nChannels = static_cast<WORD>(channels);
        m_wfx.Format.nSamplesPerSec = static_cast<DWORD>(rate);
        m_wfx.Format.wBitsPerSample = static_cast<WORD>(bits);
        m_wfx.Format.nBlockAlign = static_cast<WORD>(channels * bits / 8);
        m_wfx.Format.nAvgBytesPerSec = m_wfx.Format.nSamplesPerSec * m_wfx.Format.nBlockAlign;
        m_wfx.Format.cbSize = sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX);
        m_wfx.Samples.wValidBitsPerSample = static_cast<WORD>(bits);
        m_wfx.dwChannelMask = m_fmt.dwChannelMask;
        m_wfx.SubFormat = m_fmt.guidFormatType;
    }
    ~SimpleMediaType() { MICPAD_OBJECT_DESTROYED(); }

    volatile LONG m_ref = 1;
    UNCOMPRESSEDAUDIOFORMAT m_fmt{};
    WAVEFORMATEXTENSIBLE m_wfx{};
};
