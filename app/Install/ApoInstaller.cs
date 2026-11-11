using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.ServiceProcess;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MicPad.Install;

public readonly record struct ApoInstallInfo(bool Registered, bool AttachedToMic, bool EffectsDisabled)
{
    public bool Ready => Registered && AttachedToMic && !EffectsDisabled;
}

/// <summary>
/// Installs the MicPad APO the same way Windows audio effects are installed:
///  1. copies MicPadApo.dll to Program Files\MicPad and registers it (COM + APO keys);
///  2. appends its CLSID to the microphone's composite mode-effect list
///     (PKEY_CompositeFX_ModeEffectClsid, Windows 11) after backing up the values it touches.
///     A mode effect (MFX) runs once per processing mode for every app that opens the mic in
///     that mode; RAW is left out, so MicPad's own monitor hears the voice without the sounds.
///     Earlier versions used the stream-effect list (SFX), which some drivers/setups never run;
///     the installer moves MicPad out of it;
///  3. restarts the Windows audio service so audiodg.exe loads it.
/// Everything except <see cref="GetInfo"/> needs administrator rights.
/// </summary>
public static class ApoInstaller
{
    public const string Clsid = "{BB6DD259-C6E6-406E-8D61-222D6CE86900}";

    private const string CompositeSfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},13";
    private const string CompositeMfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},14";
    private const string CompositeEfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},15";
    private const string LegacySfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},5";
    private const string LegacyMfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},6";
    private const string SfxModesKey = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},5";
    private const string MfxModesKey = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},6";
    private const string DisableSysFxKey = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";
    private const string ModeDefault = "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}";
    private const string ModeRaw = "{9E90EA20-B493-4FD1-A1A8-7E1361A956CF}";

    private const string CaptureRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture";
    private const string StateRoot = @"SOFTWARE\MicPad";
    private const string AbsentMarker = "<absent>";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MicPad");

    public static string InstalledDllPath => Path.Combine(InstallDir, "MicPadApo.dll");

    public static string LogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MicPad", "install.log");

    /// <summary>Where the effect (running inside audiodg as LocalService) writes its own log.</summary>
    public static string ApoLogDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MicPad", "apo");

    public static string ApoLogPath => Path.Combine(ApoLogDir, "apo.log");

    private static void PrepareApoLogDir()
    {
        try
        {
            var dir = Directory.CreateDirectory(ApoLogDir);
            var acl = dir.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalServiceSid, null),
                FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(acl);
            if (File.Exists(ApoLogPath) && new FileInfo(ApoLogPath).Length > 512 * 1024) File.Delete(ApoLogPath);
        }
        catch (Exception ex)
        {
            Log($"Aviso: não consegui preparar a pasta de log do efeito: {ex.Message}");
        }
    }

    /// <summary>"{0.0.1.00000000}.{guid}" → "{guid}"</summary>
    public static string EndpointKey(string deviceId)
    {
        int i = deviceId.LastIndexOf('{');
        return i >= 0 ? deviceId[i..] : deviceId;
    }

    public static ApoInstallInfo GetInfo(string? deviceId)
    {
        bool registered = false;
        using (var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{Clsid}\InprocServer32"))
        {
            if (key?.GetValue(null) is string path && File.Exists(path)) registered = true;
        }
        if (deviceId == null) return new ApoInstallInfo(registered, false, false);

        using var fx = Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{EndpointKey(deviceId)}\FxProperties");
        bool attached = ReadList(fx, CompositeMfxKey).Contains(Clsid, StringComparer.OrdinalIgnoreCase);
        bool disabled = fx?.GetValue(DisableSysFxKey) is int v && v == 1;
        return new ApoInstallInfo(registered, attached, disabled);
    }

    /// <summary>
    /// True when Windows' own "Listen to this device" is on for this microphone
    /// (PKEY_MonitorEnabled, a serialized VT_BOOL under the endpoint's Properties).
    /// </summary>
    public static bool IsListenEnabled(string deviceId)
    {
        try
        {
            using var props = Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{EndpointKey(deviceId)}\Properties");
            return props?.GetValue("{24dbb0fc-9311-4b3d-9cf0-18ff155639d4},1") is byte[] { Length: >= 10 } v &&
                   v[0] == 0x0B && (v[8] != 0 || v[9] != 0);
        }
        catch
        {
            return false;
        }
    }

    public static void Install(string deviceId)
    {
        if (Environment.OSVersion.Version.Build < 22000)
            throw new PlatformNotSupportedException("O MicPad precisa do Windows 11 (efeitos de áudio compostos).");

        string source = Path.Combine(AppContext.BaseDirectory, "MicPadApo.dll");
        if (!File.Exists(source)) throw new FileNotFoundException("MicPadApo.dll não está ao lado do MicPad.exe.", source);
        string endpoint = EndpointKey(deviceId);
        using (var ep = Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{endpoint}"))
        {
            if (ep == null) throw new InvalidOperationException($"Microfone {endpoint} não encontrado.");
        }

        Log($"Instalando no microfone {endpoint}");
        WithAudioServiceStopped(() =>
        {
            Directory.CreateDirectory(InstallDir);
            File.Copy(source, InstalledDllPath, overwrite: true);
            Log($"Copiado para {InstalledDllPath}");
            PrepareApoLogDir();
            RunRegsvr32(InstalledDllPath, register: true);
            AttachToEndpoint(endpoint);
        });

        using var state = Registry.LocalMachine.CreateSubKey(StateRoot);
        var endpoints = ReadList(state, "Endpoints");
        if (!endpoints.Contains(endpoint, StringComparer.OrdinalIgnoreCase)) endpoints.Add(endpoint);
        state.SetValue("Endpoints", endpoints.ToArray(), RegistryValueKind.MultiString);
        state.SetValue("DllPath", InstalledDllPath);
        Log("Instalação concluída");
    }

    public static void Uninstall()
    {
        Log("Desinstalando");
        WithAudioServiceStopped(() =>
        {
            var endpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var state = Registry.LocalMachine.OpenSubKey(StateRoot))
            {
                foreach (var e in ReadList(state, "Endpoints")) endpoints.Add(e);
            }
            // Also catch endpoints that were edited by hand or by an older install.
            using (var capture = Registry.LocalMachine.OpenSubKey(CaptureRoot))
            {
                foreach (var name in capture?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    using var fx = capture!.OpenSubKey($@"{name}\FxProperties");
                    if (new[] { CompositeSfxKey, CompositeMfxKey, CompositeEfxKey }
                        .Any(k => ReadList(fx, k).Contains(Clsid, StringComparer.OrdinalIgnoreCase))) endpoints.Add(name);
                }
            }
            foreach (var endpoint in endpoints) DetachFromEndpoint(endpoint);

            if (File.Exists(InstalledDllPath))
            {
                RunRegsvr32(InstalledDllPath, register: false);
                try
                {
                    File.Delete(InstalledDllPath);
                    if (!Directory.EnumerateFileSystemEntries(InstallDir).Any()) Directory.Delete(InstallDir);
                }
                catch (Exception ex)
                {
                    Log($"Não foi possível apagar a DLL agora: {ex.Message}");
                }
            }
        });
        Registry.LocalMachine.DeleteSubKeyTree(StateRoot, throwOnMissingSubKey: false);
        Log("Desinstalação concluída");
    }

    // ---- Endpoint edits --------------------------------------------------------------

    private static void AttachToEndpoint(string endpoint)
    {
        using var fx = OpenFx(endpoint) ?? CreateKeyWithRestorePrivilege($@"{CaptureRoot}\{endpoint}\FxProperties");

        using (var backup = Registry.LocalMachine.CreateSubKey($@"{StateRoot}\Backup\{endpoint}"))
        {
            // Each value is saved the first time MicPad touches it (older versions saved
            // fewer values; those originals are kept).
            foreach (var name in new[] { CompositeSfxKey, SfxModesKey, DisableSysFxKey, CompositeMfxKey, MfxModesKey })
            {
                if (backup.GetValue(name) == null)
                {
                    SaveValue(fx, backup, name);
                    Log($"Backup de {name}");
                }
            }
            backup.SetValue("Saved", 1, RegistryValueKind.DWord);
        }

        // Older versions installed MicPad as a stream effect: take it out of there.
        RemoveFromStreamEffects(fx, endpoint);

        var effects = ReadList(fx, CompositeMfxKey);
        if (effects.Count == 0 && fx.GetValue(LegacyMfxKey) is string legacy && legacy.Length > 0)
            effects.Add(legacy); // keep the driver's own mode effect running
        if (!effects.Contains(Clsid, StringComparer.OrdinalIgnoreCase)) effects.Add(Clsid);
        fx.SetValue(CompositeMfxKey, effects.ToArray(), RegistryValueKind.MultiString);
        Log($"Efeitos de modo: {string.Join(", ", effects)}");

        // The mode effects run for the processing modes listed here. Keep the driver's list
        // when there is one (it describes what its own effects support); otherwise declare
        // the default mode, which is what apps use unless they ask for something else.
        var modes = ReadList(fx, MfxModesKey);
        if (!modes.Contains(ModeDefault, StringComparer.OrdinalIgnoreCase))
        {
            modes.Insert(0, ModeDefault);
            fx.SetValue(MfxModesKey, modes.ToArray(), RegistryValueKind.MultiString);
        }
        Log($"Modos: {string.Join(", ", modes)}");

        if (fx.GetValue(DisableSysFxKey) is int disabled && disabled == 1)
        {
            fx.SetValue(DisableSysFxKey, 0, RegistryValueKind.DWord);
            Log("Efeitos de áudio do microfone reativados");
        }
    }

    private static void DetachFromEndpoint(string endpoint)
    {
        using var fx = OpenFx(endpoint);
        if (fx == null) return;
        using var backup = Registry.LocalMachine.OpenSubKey($@"{StateRoot}\Backup\{endpoint}");

        RemoveFromStreamEffects(fx, endpoint);
        var effects = RemoveFromList(fx, backup, CompositeMfxKey, MfxModesKey);
        RemoveFromList(fx, backup, CompositeEfxKey, null);

        if (backup?.GetValue(DisableSysFxKey) is int wasDisabled && wasDisabled == 1)
            fx.SetValue(DisableSysFxKey, 1, RegistryValueKind.DWord);
        Log($"Removido de {endpoint}; efeitos de modo restantes: {string.Join(", ", effects)}");
    }

    private static void RemoveFromStreamEffects(RegistryKey fx, string endpoint)
    {
        if (!ReadList(fx, CompositeSfxKey).Contains(Clsid, StringComparer.OrdinalIgnoreCase)) return;
        using var backup = Registry.LocalMachine.OpenSubKey($@"{StateRoot}\Backup\{endpoint}");
        var rest = RemoveFromList(fx, backup, CompositeSfxKey, SfxModesKey);
        Log($"Tirado dos efeitos de stream; restantes: {string.Join(", ", rest)}");
    }

    /// <summary>
    /// Removes MicPad from an effect list. The list's mode key is rolled back only when the
    /// remaining effects are exactly the ones that were there before MicPad (e.g. Soundpad's
    /// or the driver's), so nobody else's setup breaks.
    /// </summary>
    private static List<string> RemoveFromList(RegistryKey fx, RegistryKey? backup, string listKey, string? modesKey)
    {
        var all = ReadList(fx, listKey);
        var effects = all.Where(c => !c.Equals(Clsid, StringComparison.OrdinalIgnoreCase)).ToList();
        if (effects.Count == all.Count) return effects;

        bool listWasAbsent = backup == null || backup.GetValue(listKey) == null || IsAbsent(backup, listKey);
        if (effects.Count == 0 && listWasAbsent)
            fx.DeleteValue(listKey, throwOnMissingValue: false);
        else
            fx.SetValue(listKey, effects.ToArray(), RegistryValueKind.MultiString);

        if (backup != null && modesKey != null && backup.GetValue(modesKey) != null)
        {
            var before = ReadList(backup, listKey);
            bool sameAsBefore = before.Count == effects.Count &&
                                before.All(b => effects.Contains(b, StringComparer.OrdinalIgnoreCase));
            if (sameAsBefore) RestoreValue(fx, backup, modesKey);
        }
        return effects;
    }

    // Administrators may read and set values under MMDevices but not create subkeys
    // (only the audio services can), so ask for exactly those rights.
    private static RegistryKey? OpenFx(string endpoint) =>
        Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{endpoint}\FxProperties",
            RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ReadKey | RegistryRights.SetValue);

    /// <summary>
    /// Creates a key the ACL does not let administrators create, using the restore
    /// privilege an elevated administrator holds (REG_OPTION_BACKUP_RESTORE). The key's
    /// permissions are left untouched.
    /// </summary>
    private static RegistryKey CreateKeyWithRestorePrivilege(string path)
    {
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeBackupPrivilege");
        int rc = RegCreateKeyExW(new IntPtr(unchecked((int)0x80000002)), path, 0, null, RegOptionBackupRestore, 0,
            IntPtr.Zero, out var handle, out _);
        if (rc != 0) throw new Win32Exception(rc, $@"Não consegui criar HKLM\{path}");
        Log($"Criada a chave {path}");
        return RegistryKey.FromHandle(handle);
    }

    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TokenAdjustPrivileges | TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!LookupPrivilegeValueW(null, name, out long luid)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Privilégio {name} indisponível");
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private const int RegOptionBackupRestore = 0x4;
    private const int TokenAdjustPrivileges = 0x20;
    private const int TokenQuery = 0x8;
    private const int SePrivilegeEnabled = 0x2;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(IntPtr hKey, string subKey, int reserved, string? cls, int options,
        int samDesired, IntPtr securityAttributes, out SafeRegistryHandle result, out int disposition);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges newState,
        int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static void SaveValue(RegistryKey from, RegistryKey to, string name)
    {
        object? value = from.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value == null)
        {
            to.SetValue(name, AbsentMarker, RegistryValueKind.String);
            return;
        }
        to.SetValue(name, value, from.GetValueKind(name));
    }

    private static bool IsAbsent(RegistryKey backup, string name) => backup.GetValue(name) as string == AbsentMarker;

    private static void RestoreValue(RegistryKey to, RegistryKey backup, string name)
    {
        object? value = backup.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value == null) return;
        if (value as string == AbsentMarker) to.DeleteValue(name, throwOnMissingValue: false);
        else to.SetValue(name, value, backup.GetValueKind(name));
    }

    private static List<string> ReadList(RegistryKey? key, string name) =>
        key?.GetValue(name) switch
        {
            string[] list => list.Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
            string single when single.Length > 0 && single != AbsentMarker => new List<string> { single },
            _ => new List<string>(),
        };

    // ---- System helpers --------------------------------------------------------------

    private static void RunRegsvr32(string path, bool register)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "regsvr32.exe"),
            register ? $"/s \"{path}\"" : $"/u /s \"{path}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit(30_000);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"regsvr32 {(register ? "" : "/u ")}falhou (código {p.ExitCode}).");
        Log($"regsvr32 {(register ? "registrou" : "removeu")} {path}");
    }

    /// <summary>Stops Windows Audio (audiodg.exe exits and unloads APOs), runs the action, restarts it.</summary>
    private static void WithAudioServiceStopped(Action action)
    {
        using var audio = new ServiceController("Audiosrv");
        var dependents = audio.DependentServices
            .Where(s => s.Status == ServiceControllerStatus.Running)
            .Select(s => s.ServiceName)
            .ToList();
        if (audio.Status != ServiceControllerStatus.Stopped)
        {
            Log("Parando o serviço de áudio do Windows");
            audio.Stop();
            audio.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        }
        try
        {
            action();
        }
        finally
        {
            Log("Iniciando o serviço de áudio do Windows");
            audio.Refresh();
            if (audio.Status != ServiceControllerStatus.Running)
            {
                audio.Start();
                audio.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            foreach (var name in dependents)
            {
                try
                {
                    using var dep = new ServiceController(name);
                    if (dep.Status == ServiceControllerStatus.Stopped) dep.Start();
                }
                catch (Exception ex)
                {
                    Log($"Não foi possível reiniciar {name}: {ex.Message}");
                }
            }
        }
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never break installation.
        }
    }
}
