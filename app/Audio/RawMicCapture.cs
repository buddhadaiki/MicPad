using System.Runtime.InteropServices;

namespace MicPad.Audio;

/// <summary>
/// Captures a microphone through WASAPI (shared mode) and delivers 48 kHz stereo float.
/// It asks for the RAW processing mode, which skips the stream and mode effects of the
/// endpoint (noise suppression and the like), so the "hear my mic" monitor is the plain
/// microphone. The MicPad APO is an endpoint effect and is in RAW streams too: see
/// <see cref="AudioEngine.MonitorCarriesSounds"/> for how the sounds are kept from being
/// heard twice. <see cref="IsRaw"/> reports whether the device accepted RAW mode.
/// </summary>
internal sealed class RawMicCapture : IDisposable
{
    private readonly string? _deviceId;
    private readonly Action<float[], int> _onFrames;
    private Thread? _thread;
    private volatile bool _running;

    public RawMicCapture(string? deviceId, Action<float[], int> onFrames)
    {
        _deviceId = deviceId;
        _onFrames = onFrames;
    }

    private volatile bool _delivered;

    public bool IsRaw { get; private set; }
    public string? Error { get; private set; }

    /// <summary>True once the device delivered audio (the capture worked before any failure).</summary>
    public bool Delivered => _delivered;

    /// <summary>Raised on the capture thread when it stops because of an error (<see cref="Error"/> is set first).</summary>
    public event Action? Failed;

    public void Start()
    {
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "MicPad monitor capture", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1500);
    }

    private void Run()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient2? client = null;
        IAudioCaptureClient? capture = null;
        using var dataReady = new AutoResetEvent(false);
        try
        {
            // Created by CLSID rather than through a [ComImport] class: NAudio already maps that
            // CLSID to its own coclass type, and the runtime would hand us an RCW of that type.
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(MMDeviceEnumeratorClsid, true)!)!;
            int hr = _deviceId is { Length: > 0 }
                ? enumerator.GetDevice(_deviceId, out device)
                : enumerator.GetDefaultAudioEndpoint(EDataFlowCapture, ERoleConsole, out device);
            Check(hr, "abrir o microfone");

            Guid clientIid = typeof(IAudioClient2).GUID;
            Check(device!.Activate(ref clientIid, ClsCtxAll, IntPtr.Zero, out object clientObj), "ativar o microfone");
            client = (IAudioClient2)clientObj;

            var props = new AudioClientProperties
            {
                cbSize = (uint)Marshal.SizeOf<AudioClientProperties>(),
                bIsOffload = 0,
                eCategory = 0, // AudioCategory_Other
                Options = AudioClientStreamOptionsRaw,
            };
            IsRaw = client.SetClientProperties(ref props) >= 0;

            Check(client.GetMixFormat(out IntPtr formatPtr), "ler o formato do microfone");
            var format = ParseFormat(formatPtr);
            try
            {
                Check(client.Initialize(ShareModeShared, StreamFlagsEventCallback, 200_000, 0, formatPtr, IntPtr.Zero),
                    "iniciar a captura");
            }
            finally
            {
                Marshal.FreeCoTaskMem(formatPtr);
            }

            Check(client.SetEventHandle(dataReady.SafeWaitHandle.DangerousGetHandle()), "configurar a captura");
            Guid captureIid = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(ref captureIid, out object captureObj), "abrir o cliente de captura");
            capture = (IAudioCaptureClient)captureObj;

            var converter = new CaptureConverter(format);
            Check(client.Start(), "iniciar a captura");
            while (_running)
            {
                dataReady.WaitOne(100);
                while (_running)
                {
                    hr = capture.GetNextPacketSize(out uint packetFrames);
                    Check(hr, "ler o microfone");
                    if (packetFrames == 0) break;
                    Check(capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _), "ler o microfone");
                    bool silent = (flags & BufferFlagsSilent) != 0;
                    converter.Convert(data, (int)frames, silent, _onFrames);
                    capture.ReleaseBuffer(frames);
                    if (!_delivered && frames > 0) _delivered = true;
                }
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            if (_running) Failed?.Invoke();
        }
        finally
        {
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"Não foi possível {what} (0x{hr:X8}).");
    }

    private readonly record struct CaptureFormat(int Channels, int SampleRate, int BitsPerSample, bool IsFloat);

    private static CaptureFormat ParseFormat(IntPtr p)
    {
        ushort tag = (ushort)Marshal.ReadInt16(p, 0);
        int channels = (ushort)Marshal.ReadInt16(p, 2);
        int rate = Marshal.ReadInt32(p, 4);
        int bits = (ushort)Marshal.ReadInt16(p, 14);
        bool isFloat = tag == 3;
        if (tag == 0xFFFE)
        {
            var sub = Marshal.PtrToStructure<Guid>(p + 24);
            isFloat = sub == new Guid("00000003-0000-0010-8000-00aa00389b71");
        }
        return new CaptureFormat(channels, rate, bits, isFloat);
    }

    /// <summary>Converts captured packets to 48 kHz stereo float (linear resampling when needed).</summary>
    private sealed class CaptureConverter
    {
        private readonly CaptureFormat _format;
        private readonly double _step;
        private float[] _stereo = Array.Empty<float>();
        private float[] _output = Array.Empty<float>();
        private float _prevL, _prevR;
        private double _pos; // fractional position relative to the previous frame

        public CaptureConverter(CaptureFormat format)
        {
            _format = format;
            _step = (double)format.SampleRate / SharedMemoryLayout.SampleRate;
        }

        public unsafe void Convert(IntPtr data, int frames, bool silent, Action<float[], int> sink)
        {
            if (frames <= 0) return;
            if (_stereo.Length < frames * 2) _stereo = new float[frames * 2];
            int ch = Math.Max(1, _format.Channels);
            if (silent)
            {
                Array.Clear(_stereo, 0, frames * 2);
            }
            else
            {
                for (int i = 0; i < frames; i++)
                {
                    float l = Sample(data, i * ch);
                    float r = ch > 1 ? Sample(data, i * ch + 1) : l;
                    _stereo[2 * i] = l;
                    _stereo[2 * i + 1] = r;
                }
            }

            if (_format.SampleRate == SharedMemoryLayout.SampleRate)
            {
                sink(_stereo, frames);
                return;
            }

            int maxOut = (int)(frames / _step) + 4;
            if (_output.Length < maxOut * 2) _output = new float[maxOut * 2];
            int produced = 0;
            // Interpolate between the previous frame (index -1) and the current packet.
            while (true)
            {
                int i0 = (int)Math.Floor(_pos) - 1;
                if (i0 + 1 >= frames) break;
                float t = (float)(_pos - Math.Floor(_pos));
                float l0 = i0 < 0 ? _prevL : _stereo[2 * i0];
                float r0 = i0 < 0 ? _prevR : _stereo[2 * i0 + 1];
                float l1 = _stereo[2 * (i0 + 1)];
                float r1 = _stereo[2 * (i0 + 1) + 1];
                _output[2 * produced] = l0 + (l1 - l0) * t;
                _output[2 * produced + 1] = r0 + (r1 - r0) * t;
                produced++;
                _pos += _step;
            }
            _pos -= frames;
            _prevL = _stereo[2 * (frames - 1)];
            _prevR = _stereo[2 * (frames - 1) + 1];
            if (produced > 0) sink(_output, produced);
        }

        private unsafe float Sample(IntPtr data, int index)
        {
            if (_format.IsFloat && _format.BitsPerSample == 32) return ((float*)data)[index];
            return _format.BitsPerSample switch
            {
                16 => ((short*)data)[index] / 32768f,
                24 => Read24((byte*)data + index * 3),
                32 => ((int*)data)[index] / 2147483648f,
                _ => 0f,
            };
        }

        private static unsafe float Read24(byte* p) => ((p[0] << 8) | (p[1] << 16) | (p[2] << 24)) / 2147483648f;
    }

    // ---- COM interop ------------------------------------------------------------
    private const int EDataFlowCapture = 1;
    private const int ERoleConsole = 0;
    private const int ClsCtxAll = 23;
    private const int ShareModeShared = 0;
    private const int StreamFlagsEventCallback = 0x00040000;
    private const int AudioClientStreamOptionsRaw = 1;
    private const uint BufferFlagsSilent = 0x2;

    private static readonly Guid MMDeviceEnumeratorClsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProperties
    {
        public uint cbSize;
        public int bIsOffload;
        public int eCategory;
        public int Options;
    }

    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient2
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        [PreserveSig] int IsOffloadCapable(int category, [MarshalAs(UnmanagedType.Bool)] out bool capable);
        [PreserveSig] int SetClientProperties(ref AudioClientProperties properties);
        [PreserveSig] int GetBufferSizeLimits(IntPtr format, [MarshalAs(UnmanagedType.Bool)] bool eventDriven,
            out long minDuration, out long maxDuration);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition,
            out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
