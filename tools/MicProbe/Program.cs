// MicProbe: grava um microfone de verdade como um programa comum grava, e mede o que chegou.
//
// Uso: MicProbe <deviceId> <segundos> <other|comms|speech|raw> [saida.wav]
//
//   other   modo normal                                                -> efeitos de modo DEFAULT
//   comms   categoria de comunicação                                   -> modo COMMUNICATIONS
//   speech  categoria de fala                                          -> modo SPEECH
//   raw     sem efeitos de stream e de modo (navegadores Chromium, apps Electron e o "Ouvir meu
//           mic" abrem assim) -> o MicPad, que é efeito de endpoint, TEM que aparecer
// Que modo cada programa usa só vale medido; o Discord de desktop, Teams, Zoom e OBS não foram.
//
// Imprime, a cada 250 ms, rms, pico e a amplitude de 440 Hz e 880 Hz (Goertzel), e no fim uma
// linha "RESUMO" que o tools\test-real-mic.ps1 lê (pares chave=valor; descontinuidades = pacotes que o
// Windows marcou como perdidos). Um seno de amplitude 0,5 aparece como a440 = 0,50.
// Usa COM direto (não NAudio): o IAudioClient2 interno do NAudio tem a vtable errada para
// SetClientProperties.
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using L = MicPad.Audio.SharedMemoryLayout;

if (args.Length < 3)
{
    Console.Error.WriteLine("Uso: MicProbe <deviceId> <segundos> <other|comms|speech|raw> [saida.wav]");
    return 2;
}
string id = args[0];
int seconds = int.Parse(args[1]);
string cat = args[2];
string? outWav = args.Length > 3 ? args[3] : null;

var en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true)!)!;
Check(en.GetDevice(id, out var dev), "GetDevice");
Guid iid = typeof(IAudioClient2).GUID;
Check(dev.Activate(ref iid, 23, IntPtr.Zero, out object co), "Activate");
var client = (IAudioClient2)co;
var props = new AudioClientProperties
{
    cbSize = (uint)Marshal.SizeOf<AudioClientProperties>(),
    eCategory = cat switch { "comms" => 3, "speech" => 9, _ => 0 },
    Options = cat == "raw" ? 1 : 0,
};
Check(client.SetClientProperties(ref props), $"SetClientProperties({cat})");
Check(client.GetMixFormat(out IntPtr fmt), "GetMixFormat");
int ch, rate, bits;
try
{
    ushort tag = (ushort)Marshal.ReadInt16(fmt, 0);
    ch = Marshal.ReadInt16(fmt, 2);
    rate = Marshal.ReadInt32(fmt, 4);
    bits = Marshal.ReadInt16(fmt, 14);
    bool isFloat = tag == 3 || // WAVE_FORMAT_IEEE_FLOAT
        (tag == 0xFFFE && Marshal.PtrToStructure<Guid>(fmt + 24) == new Guid("00000003-0000-0010-8000-00aa00389b71"));
    if (!isFloat || bits != 32)
        throw new Exception($"formato de mixagem inesperado: {bits} bits, tag 0x{tag:X4} (esperava float de 32 bits)");
    Check(client.Initialize(0, 0, 2_000_000, 0, fmt, IntPtr.Zero), "Initialize");
}
finally
{
    Marshal.FreeCoTaskMem(fmt); // GetMixFormat aloca com CoTaskMemAlloc
}
Guid ciid = typeof(IAudioCaptureClient).GUID;
Check(client.GetService(ref ciid, out object cco), "GetService");
var cc = (IAudioCaptureClient)cco;
int listenersBefore = LiveEffectInstances();
Check(client.Start(), "Start");
Console.WriteLine($"modo {cat}: {rate} Hz, {ch} canal(is); gravando {seconds} s a partir de {DateTime.Now:HH:mm:ss.fff}");

var x = new List<float>(rate * seconds); // canal 0
var t0 = DateTime.Now;
bool sectionChecked = false;
int discontinuities = 0;
while ((DateTime.Now - t0).TotalSeconds < seconds)
{
    Thread.Sleep(10);
    while (cc.GetNextPacketSize(out uint n) >= 0 && n > 0)
    {
        cc.GetBuffer(out IntPtr p, out uint got, out uint flags, out _, out _);
        if ((flags & 1) != 0) discontinuities++; // AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY: pacotes perdidos
        if ((flags & 2) != 0) // AUDCLNT_BUFFERFLAGS_SILENT
        {
            for (int i = 0; i < got; i++) x.Add(0);
        }
        else
        {
            var tmp = new float[got * ch];
            Marshal.Copy(p, tmp, 0, tmp.Length);
            for (int i = 0; i < got; i++) x.Add(tmp[i * ch]);
        }
        cc.ReleaseBuffer(got);
    }
    if (!sectionChecked && (DateTime.Now - t0).TotalSeconds > 1)
    {
        sectionChecked = true;
        // A seção existir não basta: ela continua de pé enquanto alguém a mantém aberta (o
        // próprio MicPad, por exemplo). E contar instâncias só prova o negativo: com o
        // microfone aberto aqui, nenhuma instância viva = o efeito não está neste stream. Uma ou
        // mais não provam o positivo, porque podem ser de outro stream e porque um efeito de
        // modo é um só para todos os streams do mesmo modo (não nasce uma instância a mais). A
        // prova de que o som chega é o tom: tools\test-real-mic.ps1.
        int during = LiveEffectInstances();
        if (during < 0)
            Console.WriteLine("efeito: a memória compartilhada não existe -> o efeito NÃO está neste stream");
        else if (during == 0)
            Console.WriteLine("efeito: nenhuma instância processando -> o efeito NÃO está neste stream");
        else
            Console.WriteLine($"efeito: {during} instância(s) processando agora ({Math.Max(listenersBefore, 0)} antes de abrir o microfone); " +
                "pode ser deste ou de outro stream (a prova é o tom)");
    }
}
client.Stop();

int win = rate / 4;
double Goertzel(int s, int n, double f)
{
    double w = 2 * Math.PI * f / rate, c = 2 * Math.Cos(w), s1 = 0, s2 = 0;
    for (int i = 0; i < n; i++) { double s0 = x[s + i] + c * s1 - s2; s2 = s1; s1 = s0; }
    double pw = s1 * s1 + s2 * s2 - c * s1 * s2;
    return Math.Sqrt(Math.Max(pw, 0)) * 2 / n; // amplitude da senoide naquela frequência
}
Console.WriteLine("  t(s)    rms     pico    a440    a880");
double maxA440 = 0, toneSeconds = 0, sumSq = 0;
for (int s = 0; s + win <= x.Count; s += win)
{
    double sum = 0, pk = 0;
    for (int i = 0; i < win; i++) { sum += x[s + i] * x[s + i]; pk = Math.Max(pk, Math.Abs(x[s + i])); }
    double a440 = Goertzel(s, win, 440);
    maxA440 = Math.Max(maxA440, a440);
    if (a440 > 0.1) toneSeconds += 0.25;
    Console.WriteLine($"{s / (double)rate,6:F2}  {Math.Sqrt(sum / win),6:F4}  {pk,6:F4}  {a440,6:F4}  {Goertzel(s, win, 880),6:F4}");
}
foreach (var v in x) sumSq += v * v;
Console.WriteLine(FormattableString.Invariant(
    $"RESUMO modo={cat} a440_max={maxA440:F4} segundos_com_tom={toneSeconds:F2} rms_total={Math.Sqrt(sumSq / Math.Max(1, x.Count)):F4} descontinuidades={discontinuities}"));

if (outWav != null)
{
    WriteFloatWav(outWav, rate, x);
    Console.WriteLine($"salvo {x.Count / (double)rate:F2} s em {outWav}");
}
return 0;

static void WriteFloatWav(string path, int rate, List<float> samples)
{
    using var w = new BinaryWriter(File.Create(path));
    int dataBytes = samples.Count * 4;
    w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
    w.Write("fmt "u8); w.Write(16); w.Write((short)3); w.Write((short)1); // IEEE float, mono
    w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)32);
    w.Write("data"u8); w.Write(dataBytes);
    foreach (var v in samples) w.Write(v);
}

static void Check(int hr, string what) { if (hr < 0) throw new Exception($"{what} falhou: 0x{hr:X8}"); }

// Instâncias de processamento do efeito vivas agora (mesma regra do app, MicRingWriter: slot em
// uso com heartbeat recente); -1 sem a seção. Respeita MICPAD_SHM_NAME, como o app. O layout e
// o nome da seção vêm de app\Audio\SharedMemoryLayout.cs (ligado no .csproj).
static int LiveEffectInstances()
{
    string name = Environment.GetEnvironmentVariable(L.SectionNameEnv) is { Length: > 0 } n ? n : L.SectionName;
    try
    {
        using var m = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
        using var v = m.CreateViewAccessor(0, L.OffSlots + L.MaxSlots * L.SlotSize, MemoryMappedFileAccess.Read);
        if (v.ReadInt32(L.OffMagic) != L.Magic) return 0; // 'MPAD' ainda não escrito
        if (v.ReadInt32(L.OffVersion) != L.Version)
            throw new InvalidOperationException($"seção {name} com versão {v.ReadInt32(L.OffVersion)}, a sonda conhece a {L.Version}");
        long now = Environment.TickCount64;
        int live = 0;
        for (int i = 0; i < L.MaxSlots; i++)
        {
            long slot = L.OffSlots + i * L.SlotSize;
            long hb = v.ReadInt64(slot + L.SlotHeartbeat);
            if (v.ReadInt32(slot + L.SlotState) == 1 && hb != 0 && now - hb < L.SlotAliveMs) live++;
        }
        return live;
    }
    catch (FileNotFoundException)
    {
        return -1;
    }
}

[StructLayout(LayoutKind.Sequential)]
struct AudioClientProperties { public uint cbSize; public int bIsOffload; public int eCategory; public int Options; }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
}

[ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient2
{
    [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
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
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}
