using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MicPad.Install;

public readonly record struct ApoInstallInfo(bool Registered, bool AttachedToMic, bool EffectsDisabled)
{
    public bool Ready => Registered && AttachedToMic && !EffectsDisabled && EffectsPack == null;

    /// <summary>
    /// MicPad's CLSID has an InprocServer32 key, whether or not the file it names exists
    /// (<see cref="Registered"/> needs the file).
    /// </summary>
    public bool ClsidRegistered { get; init; }

    /// <summary>
    /// Something of the effect is left to remove: the DLL, its registration, or MicPad on this
    /// microphone's effect list (which stays there when the DLL is deleted by hand).
    /// </summary>
    public bool CanUninstall => Registered || ClsidRegistered || AttachedToMic;

    /// <summary>
    /// Set when Windows runs an effects pack on this microphone ("Audio enhancements" = Voice
    /// Clarity) in place of the device's effect lists, which leaves MicPad out without any
    /// error: the pack's name, or "" when it has none. Null when the device's effects are in use.
    /// </summary>
    public string? EffectsPack { get; init; }

    /// <summary>
    /// MicPad is on this microphone the way an earlier version installed it
    /// (<see cref="EffectPlacement.Old"/>). It works for programs that open the microphone in a
    /// normal mode; programs that open it RAW (browsers, Electron apps) never get the sounds.
    /// Installing again on the microphone moves it.
    /// </summary>
    public bool OldPlacement { get; init; }

    /// <summary>
    /// The effect is registered, but not from the expected place or with a DLL different from the
    /// one that ships with this app (an app update is waiting to replace it: "--update").
    /// False when the app has no DLL to compare with.
    /// </summary>
    public bool Outdated { get; init; }
}

/// <summary>
/// Installs the MicPad APO the same way Windows audio effects are installed:
///  1. copies apo\MicPadApo.dll (shipped with the app) to Program Files\MicPad and registers it
///     (COM + APO keys);
///  2. appends its CLSID to the microphone's composite endpoint-effect list
///     (PKEY_CompositeFX_EndpointEffectClsid, Windows 11) after backing up the values it touches.
///     An endpoint effect (EFX) runs once for the microphone, below the point where Windows
///     splits it into processing modes, so every program gets the sounds, including the ones
///     that open the microphone RAW (Chromium: browsers and Electron apps). MicPad's own
///     monitor reads RAW too, so it also hears the sounds (see AudioEngine.MonitorCarriesSounds).
///     Earlier versions used the stream-effect list (SFX), which some drivers/setups never run,
///     and then the mode-effect list (MFX), which Windows skips for RAW streams; the installer
///     moves MicPad out of both (see <see cref="EndpointEffects"/>);
///  3. restarts the Windows audio service so audiodg.exe loads it.
/// Everything except <see cref="GetInfo"/> and <see cref="IsListenEnabled"/> needs administrator rights.
/// </summary>
public static class ApoInstaller
{
    public const string Clsid = "{BB6DD259-C6E6-406E-8D61-222D6CE86900}";

    private const string CaptureRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture";
    private const string EffectsPacksRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\EffectsPacks";
    private const string DeviceEnumRoot = @"SYSTEM\CurrentControlSet\Enum";
    private const string StateRoot = @"SOFTWARE\MicPad";
    private const string InprocServerKey = $@"SOFTWARE\Classes\CLSID\{Clsid}\InprocServer32";
    private const long MaxLogBytes = 1024 * 1024;

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MicPad");

    /// <summary>Where the registered effect DLL lives (the path in InprocServer32).</summary>
    public static string InstalledDllPath => Path.Combine(InstallDir, "MicPadApo.dll");

    /// <summary>
    /// The effect DLL that ships with the app, in a subfolder: the app may itself be installed
    /// in Program Files\MicPad, next to <see cref="InstalledDllPath"/>.
    /// </summary>
    public static string BundledDllPath => Path.Combine(AppContext.BaseDirectory, "apo", "MicPadApo.dll");

    /// <summary>C:\ProgramData\MicPad: install.log and the effect's log folder.</summary>
    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MicPad");

    public static string LogPath => Path.Combine(DataDir, "install.log");

    /// <summary>install.log is moved here when it passes 1 MB.</summary>
    public static string OldLogPath => Path.Combine(DataDir, "install.old.log");

    /// <summary>Where the effect (running inside audiodg as LocalService) writes its own log.</summary>
    public static string ApoLogDir => Path.Combine(DataDir, "apo");

    public static string ApoLogPath => Path.Combine(ApoLogDir, "apo.log");

    private static bool _dataDirsSecured;

    /// <summary>
    /// Creates C:\ProgramData\MicPad and \apo, or takes over the existing ones, and locks them
    /// down (<see cref="SecureFolders"/>): refuses junctions/links, protected ACL (SYSTEM and
    /// Administrators full control, Users read, LocalService Modify on \apo only). Elevated
    /// only; called before anything is written there.
    /// </summary>
    public static void SecureDataDirs()
    {
        if (_dataDirsSecured) return;
        TryEnablePrivilege("SeTakeOwnershipPrivilege");
        TryEnablePrivilege("SeRestorePrivilege");
        TryEnablePrivilege("SeBackupPrivilege");
        using (SecureFolders.Secure(DataDir, modifier: null, takeOwnership: true))
        using (SecureFolders.Secure(ApoLogDir, SecureFolders.LocalService, takeOwnership: true))
        {
            var warnings = new[] { LogPath, OldLogPath, ApoLogPath }
                .Select(f => SecureFolders.SanitizeFile(f, takeOwnership: true))
                .Where(w => w != null)
                .ToList();
            _dataDirsSecured = true;
            _logDisabled = false;
            foreach (var warning in warnings) Log($"Aviso: {warning}");
        }
    }

    /// <summary>
    /// <see cref="SecureDataDirs"/> as the helper commands use it: a log folder must never keep
    /// the effect from being installed, updated or removed. Any failure turns the log off and
    /// the command goes on (nothing more is created or granted in those folders). Only a folder
    /// that is a junction/link or not a folder (<see cref="UnsafeFolderException"/>) is thrown,
    /// and only when <paramref name="unsafeIsFatal"/> (install, update; not the uninstall, which
    /// is how a broken microphone gets fixed). Tried once per process.
    /// </summary>
    public static bool TrySecureDataDirs(bool unsafeIsFatal = false) => TrySecureDataDirs(SecureDataDirs, unsafeIsFatal);

    /// <summary><see cref="TrySecureDataDirs(bool)"/> with the securing step passed in (tests).</summary>
    internal static bool TrySecureDataDirs(Action secure, bool unsafeIsFatal)
    {
        if (_dataDirsSecured) return true;
        if (_dataDirsFailed) return false;
        bool ok;
        Exception? error;
        try
        {
            ok = ProtectOrDisableLog(secure, unsafeIsFatal, out error);
        }
        catch
        {
            // Unsafe folder on install/update: the command stops, and its error must not be
            // written (as administrator) into the folder that was just found unsafe.
            _logDisabled = true;
            throw;
        }
        if (!ok)
        {
            _dataDirsFailed = true;
            _logDisabled = true;
            Debug.WriteLine($"Pasta de log não protegida, log desligado: {error?.Message}");
        }
        return ok;
    }

    /// <summary>
    /// The decision behind <see cref="TrySecureDataDirs(bool)"/>, apart so it can be tested without
    /// administrator rights: runs <paramref name="secure"/>; false (log off, go on) on any
    /// failure, except <see cref="UnsafeFolderException"/> when <paramref name="unsafeIsFatal"/>,
    /// which is rethrown.
    /// </summary>
    public static bool ProtectOrDisableLog(Action secure, bool unsafeIsFatal, out Exception? error)
    {
        error = null;
        try
        {
            secure();
            return true;
        }
        catch (UnsafeFolderException) when (unsafeIsFatal)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    private static bool _dataDirsFailed;
    private static bool _logDisabled;

    /// <summary>True once the log was turned off (folder not secured or found unsafe).</summary>
    internal static bool LogDisabled => _logDisabled;

    private static void TrimApoLog()
    {
        if (!_dataDirsSecured) return; // never touch a log folder that could not be locked down
        try
        {
            if (File.Exists(ApoLogPath) && new FileInfo(ApoLogPath).Length > 512 * 1024) File.Delete(ApoLogPath);
        }
        catch (Exception ex)
        {
            Log($"Aviso: não consegui limpar o log do efeito: {ex.Message}");
        }
    }

    // ---- Microphone ids --------------------------------------------------------------

    private static readonly Regex EndpointGuid = new(
        @"^\{[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\}\z", RegexOptions.CultureInvariant);

    private static readonly Regex DeviceIdPrefix = new(
        @"^\{[0-9]+\.[0-9]+\.[0-9]+\.[0-9a-fA-F]{8}\}\.", RegexOptions.CultureInvariant);

    /// <summary>
    /// Accepts the full MMDevice id ("{0.0.1.00000000}.{guid}") or just "{guid}" and gives the
    /// "{guid}" that names the endpoint's key under MMDevices. Anything else is refused: the id
    /// becomes part of registry paths written with the restore privilege.
    /// </summary>
    public static bool TryGetEndpointKey(string? deviceId, out string endpoint)
    {
        endpoint = "";
        if (string.IsNullOrEmpty(deviceId)) return false;
        var prefix = DeviceIdPrefix.Match(deviceId);
        string candidate = prefix.Success ? deviceId[prefix.Length..] : deviceId;
        if (!EndpointGuid.IsMatch(candidate)) return false;
        endpoint = candidate;
        return true;
    }

    /// <summary>"{0.0.1.00000000}.{guid}" → "{guid}"; throws <see cref="ArgumentException"/> for anything else.</summary>
    public static string EndpointKey(string deviceId) =>
        TryGetEndpointKey(deviceId, out var endpoint)
            ? endpoint
            : throw new ArgumentException($"ID de microfone inválido: {deviceId}", nameof(deviceId));

    // ---- Status (no admin needed) ----------------------------------------------------

    public static ApoInstallInfo GetInfo(string? deviceId)
    {
        string? path = RegisteredDllPath();
        bool registered = !string.IsNullOrEmpty(path) && File.Exists(path);
        bool outdated = registered && ApoDllCheck.IsOutdated(path!, InstalledDllPath, BundledDllPath);
        bool clsid = path != null;
        if (deviceId == null || !TryGetEndpointKey(deviceId, out var endpoint))
            return new ApoInstallInfo(registered, false, false) { Outdated = outdated, ClsidRegistered = clsid };

        using var fx = Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{endpoint}\FxProperties");
        var placement = EndpointEffects.Placement(fx);
        bool attached = placement != EffectPlacement.None;
        bool disabled = fx?.GetValue(EndpointEffects.DisableSysFxKey) is int v && v == 1;
        return new ApoInstallInfo(registered, attached, disabled)
        {
            Outdated = outdated,
            ClsidRegistered = clsid,
            OldPlacement = placement == EffectPlacement.Old,
            EffectsPack = attached ? SelectedEffectsPackName(endpoint) : null,
        };
    }

    /// <summary>See <see cref="ApoInstallInfo.EffectsPack"/>. A read that fails counts as no pack.</summary>
    private static string? SelectedEffectsPackName(string endpoint)
    {
        try
        {
            using var properties = Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{endpoint}\Properties");
            using var packs = Registry.LocalMachine.OpenSubKey(EffectsPacksRoot);
            string? pack = EndpointEffects.SelectedEffectsPack(properties, packs);
            if (pack == null) return null;
            using var devices = Registry.LocalMachine.OpenSubKey(DeviceEnumRoot);
            return EndpointEffects.EffectsPackName(packs, pack, devices) ?? "";
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The Windows Settings page with this microphone's properties (where "Audio enhancements"
    /// is), or the general sound page when the id is not a full MMDevice id.
    /// </summary>
    public static string SoundSettingsUri(string? deviceId) =>
        deviceId != null && DeviceIdPrefix.IsMatch(deviceId) && TryGetEndpointKey(deviceId, out _)
            ? $"ms-settings:sound-properties?endpointId={deviceId}"
            : "ms-settings:sound";

    /// <summary>The DLL path registered for MicPad's CLSID; null when the CLSID has no InprocServer32 key.</summary>
    public static string? RegisteredDllPath()
    {
        using var key = Registry.LocalMachine.OpenSubKey(InprocServerKey);
        if (key == null) return null;
        return key.GetValue(null) as string ?? "";
    }

    /// <summary>
    /// True when Windows' own "Listen to this device" is on for this microphone
    /// (PKEY_MonitorEnabled, a serialized VT_BOOL under the endpoint's Properties).
    /// </summary>
    public static bool IsListenEnabled(string deviceId)
    {
        try
        {
            if (!TryGetEndpointKey(deviceId, out var endpoint)) return false;
            using var props = Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{endpoint}\Properties");
            return props?.GetValue("{24dbb0fc-9311-4b3d-9cf0-18ff155639d4},1") is byte[] { Length: >= 10 } v &&
                   v[0] == 0x0B && (v[8] != 0 || v[9] != 0);
        }
        catch
        {
            return false;
        }
    }

    // ---- Install / update / uninstall (admin) ------------------------------------------

    public static void Install(string deviceId)
    {
        if (Environment.OSVersion.Version.Build < 22000)
            throw new PlatformNotSupportedException("O MicPad precisa do Windows 11 (efeitos de áudio compostos).");

        string endpoint = EndpointKey(deviceId);
        string source = BundledDllPath;
        if (!File.Exists(source))
            throw new FileNotFoundException($"A DLL do efeito não está em {source}. Reinstale o MicPad.", source);
        using (var ep = Registry.LocalMachine.OpenSubKey($@"{CaptureRoot}\{endpoint}"))
        {
            if (ep == null) throw new InvalidOperationException($"Microfone {endpoint} não encontrado.");
        }

        TrySecureDataDirs(unsafeIsFatal: true);
        Log($"Instalando no microfone {endpoint}");
        WithAudioServiceStopped(() =>
        {
            Directory.CreateDirectory(InstallDir);
            ReplaceDll(source, InstalledDllPath);
            TrimApoLog();
            RunRegsvr32(InstalledDllPath, register: true);
            AttachToEndpoint(endpoint);
        });

        using var state = Registry.LocalMachine.CreateSubKey(StateRoot);
        var endpoints = EndpointEffects.ReadList(state, "Endpoints");
        if (!endpoints.Contains(endpoint, StringComparer.OrdinalIgnoreCase)) endpoints.Add(endpoint);
        state.SetValue("Endpoints", endpoints.ToArray(), RegistryValueKind.MultiString);
        // Older versions wrote "DllPath" and never read it; InprocServer32 is the source of truth.
        state.DeleteValue("DllPath", throwOnMissingValue: false);
        Log("Instalação concluída");
    }

    /// <summary>
    /// Replaces the registered DLL with the one that ships with the app, without touching any
    /// microphone's FxProperties. Does nothing (and keeps the audio running) when the effect is
    /// not registered or the registered DLL already is that one. True when the DLL was replaced.
    /// </summary>
    public static bool Update()
    {
        TrySecureDataDirs(unsafeIsFatal: true);
        string? registered = RegisteredDllPath();
        if (registered == null)
        {
            Log("Atualização: o efeito não está instalado; nada a fazer");
            return false;
        }
        string source = BundledDllPath;
        if (!File.Exists(source))
            throw new FileNotFoundException($"A DLL do efeito não está em {source}. Reinstale o MicPad.", source);
        if (ApoDllCheck.SamePath(registered, InstalledDllPath) && File.Exists(InstalledDllPath) &&
            ApoDllCheck.SameContent(InstalledDllPath, source))
        {
            Log("Atualização: o efeito instalado já é o desta versão; nada a fazer");
            return false;
        }

        Log($"Atualizando o efeito (registrado: {(registered.Length > 0 ? registered : "(vazio)")})");
        WithAudioServiceStopped(() =>
        {
            Directory.CreateDirectory(InstallDir);
            ReplaceDll(source, InstalledDllPath);
            TrimApoLog();
            RunRegsvr32(InstalledDllPath, register: true);
        });
        Log("Atualização concluída");
        return true;
    }

    /// <summary>
    /// Deletes MicPad's CLSID and APO keys under <paramref name="root"/> (HKLM in real use, a
    /// scratch tree in tests), the same ones DllUnregisterServer deletes. True when any existed.
    /// </summary>
    internal static bool RemoveComRegistration(RegistryKey root)
    {
        bool any = false;
        foreach (var path in new[] { $@"SOFTWARE\Classes\CLSID\{Clsid}",
                                     $@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{Clsid}" })
        {
            using (var k = root.OpenSubKey(path)) { if (k == null) continue; }
            root.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            any = true;
        }
        return any;
    }

    public static void Uninstall()
    {
        TrySecureDataDirs();
        Log("Desinstalando");

        var endpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var state = Registry.LocalMachine.OpenSubKey(StateRoot))
        {
            foreach (var e in EndpointEffects.ReadList(state, "Endpoints")) endpoints.Add(e);
        }
        // Also catch endpoints that were edited by hand or by an older install.
        using (var capture = Registry.LocalMachine.OpenSubKey(CaptureRoot))
        {
            foreach (var name in capture?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var fx = capture!.OpenSubKey($@"{name}\FxProperties");
                if (EndpointEffects.HasMicPad(fx)) endpoints.Add(name);
            }
        }

        bool stateExists;
        using (var state = Registry.LocalMachine.OpenSubKey(StateRoot)) stateExists = state != null;
        if (endpoints.Count == 0 && !stateExists && RegisteredDllPath() == null && !File.Exists(InstalledDllPath))
        {
            Log("O efeito não está instalado; nada a remover");
            return;
        }

        WithAudioServiceStopped(() =>
        {
            foreach (var endpoint in endpoints)
            {
                if (TryGetEndpointKey(endpoint, out var key)) DetachFromEndpoint(key);
                else Log($"Ignorado o microfone com nome inválido: {endpoint}");
            }

            if (File.Exists(InstalledDllPath))
            {
                RunRegsvr32(InstalledDllPath, register: false);
                DeleteDll(InstalledDllPath);
            }
            // regsvr32 /u needs the file; with the DLL gone (or registered from another path)
            // the keys stay unless removed here.
            if (RemoveComRegistration(Registry.LocalMachine))
                Log("Registro COM do efeito removido sem a DLL");
        });
        Registry.LocalMachine.DeleteSubKeyTree(StateRoot, throwOnMissingSubKey: false);
        Log("Desinstalação concluída");
    }

    // ---- Endpoint edits --------------------------------------------------------------

    private static void AttachToEndpoint(string endpoint)
    {
        using var fx = OpenFx(endpoint) ?? CreateKeyWithRestorePrivilege($@"{CaptureRoot}\{endpoint}\FxProperties");
        using var backup = Registry.LocalMachine.CreateSubKey($@"{StateRoot}\Backup\{endpoint}");
        EndpointEffects.Attach(fx, backup, Log);
    }

    private static void DetachFromEndpoint(string endpoint)
    {
        using var fx = OpenFx(endpoint);
        if (fx == null) return;
        using var backup = Registry.LocalMachine.OpenSubKey($@"{StateRoot}\Backup\{endpoint}");
        var effects = EndpointEffects.Detach(fx, backup, Log);
        Log($"Removido de {endpoint}; efeitos de endpoint restantes: {string.Join(", ", effects)}");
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

    private static void TryEnablePrivilege(string name)
    {
        try
        {
            EnablePrivilege(name);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"{name}: {ex.Message}");
        }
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
    private const int MoveFileDelayUntilReboot = 0x4;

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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileExW(string existing, string? newName, int flags);

    // ---- Files -----------------------------------------------------------------------

    /// <summary>
    /// Puts <paramref name="source"/> in place of <paramref name="target"/>: copies it next to the
    /// target and swaps it in, retrying for a few seconds while the old DLL is still held
    /// (audiodg takes a moment to let go after the service stops).
    /// </summary>
    private static void ReplaceDll(string source, string target)
    {
        if (ApoDllCheck.SamePath(source, target))
            throw new InvalidOperationException(
                $"A DLL do efeito que acompanha o app ({source}) é a própria DLL registrada: não há de onde copiar. Reinstale o MicPad.");

        string temp = target + ".new";
        try
        {
            File.Copy(source, temp, overwrite: true);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, target, overwrite: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= 10)
                        throw new IOException(
                            $"Não consegui substituir {target}: o arquivo continua em uso. " +
                            "Feche os programas que usam o microfone ou reinicie o PC e tente de novo.", ex);
                    Log($"A DLL do efeito ainda está em uso; tentando de novo ({attempt})");
                    Thread.Sleep(500);
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // Only a leftover copy; the next install overwrites it.
            }
        }
        Log($"Copiado para {target}");
    }

    /// <summary>
    /// Deletes the DLL, or schedules it for the next restart when it is still in use. The folder
    /// goes only when it is empty (the app may be installed in it), and never recursively.
    /// </summary>
    internal static void DeleteDll(string path, int attempts = 10, int delayMs = 500)
    {
        // The same patience as ReplaceDll: audiodg may take a moment to let go of it.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Delete(path);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < attempts)
                {
                    Thread.Sleep(delayMs);
                    continue;
                }
                // Still loaded. A loaded DLL can be renamed, only not deleted: move it out of
                // the way and delete THAT at the restart. Scheduling the registered path itself
                // would delete the DLL a reinstall puts there before the restart.
                string aside = $"{path}.{Guid.NewGuid():N}.old";
                try
                {
                    File.Move(path, aside);
                }
                catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
                {
                    Log($"Não foi possível apagar nem mover a DLL agora ({ex.Message}); ela fica onde está");
                    return;
                }
                if (MoveFileExW(aside, null, MoveFileDelayUntilReboot))
                    Log($"A DLL ainda está em uso; foi movida para {aside} e será apagada no próximo reinício");
                else
                    Log($"A DLL ainda está em uso; foi movida para {aside}, mas não consegui agendar a exclusão (erro {Marshal.GetLastWin32Error()})");
                return;
            }
        }
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (dir != null && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, recursive: false);
        }
        catch (Exception ex)
        {
            Log($"Não foi possível apagar a pasta {InstallDir}: {ex.Message}");
        }
    }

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
        if (!p.WaitForExit(30_000))
        {
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                Log($"Não consegui encerrar o regsvr32: {ex.Message}");
            }
            throw new System.TimeoutException($"regsvr32 {(register ? "" : "/u ")}não terminou em 30 s.");
        }
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"regsvr32 {(register ? "" : "/u ")}falhou (código {p.ExitCode}).");
        Log($"regsvr32 {(register ? "registrou" : "removeu")} {path}");
    }

    /// <summary>
    /// Stops Windows Audio (audiodg.exe exits and unloads APOs), runs the action, restarts it.
    /// The restart always runs, whatever failed before it; the first error is the one thrown.
    /// </summary>
    private static void WithAudioServiceStopped(Action action)
    {
        using var audio = new ServiceController("Audiosrv");
        var dependents = audio.DependentServices
            .Where(s => s.Status == ServiceControllerStatus.Running)
            .Select(s => s.ServiceName)
            .ToList();

        ExceptionDispatchInfo? failure = null;
        try
        {
            audio.Refresh();
            if (audio.Status != ServiceControllerStatus.Stopped)
            {
                Log("Parando o serviço de áudio do Windows");
                audio.Stop();
                audio.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            action();
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
            Log($"Erro com o áudio parado: {ex.Message}");
        }

        Exception? restartError = StartAudioService(audio, dependents);
        failure?.Throw();
        if (restartError != null)
            throw new InvalidOperationException(
                "O serviço de áudio do Windows não voltou a funcionar. Reinicie o PC para o som voltar.", restartError);
    }

    /// <summary>Starts Audiosrv and the services that were running on it. Never throws; returns the error.</summary>
    private static Exception? StartAudioService(ServiceController audio, List<string> dependents)
    {
        Exception? error = null;
        Log("Iniciando o serviço de áudio do Windows");
        try
        {
            audio.Refresh();
            if (audio.Status == ServiceControllerStatus.StopPending)
            {
                Log("O serviço de áudio ainda está parando; esperando");
                try
                {
                    audio.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
                }
                catch (System.ServiceProcess.TimeoutException)
                {
                    Log("O serviço de áudio não terminou de parar em 60 s; tentando iniciar mesmo assim");
                }
                audio.Refresh();
            }
            if (audio.Status != ServiceControllerStatus.Running)
            {
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        audio.Refresh();
                        if (audio.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
                            audio.Start();
                        break;
                    }
                    catch (InvalidOperationException ex) when (attempt < 3)
                    {
                        Log($"Não consegui iniciar o serviço de áudio ({ex.Message}); tentando de novo");
                        Thread.Sleep(2000);
                    }
                }
                audio.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            Log("Serviço de áudio do Windows em execução");
        }
        catch (Exception ex)
        {
            error = ex;
            Log($"ERRO: o serviço de áudio do Windows não iniciou: {ex.Message}");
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
        return error;
    }

    /// <summary>
    /// Appends to install.log (moved to install.old.log past 1 MB). Writes only into the folder
    /// <see cref="SecureDataDirs"/> prepared: it never creates it and never writes through a link.
    /// </summary>
    public static void Log(string message)
    {
        try
        {
            if (_logDisabled || !Directory.Exists(DataDir) || IsReparsePoint(DataDir)) return;
            if (File.Exists(LogPath))
            {
                if (SecureFolders.IsLink(LogPath)) return; // reparse point or extra hard link
                if (new FileInfo(LogPath).Length > MaxLogBytes) File.Move(LogPath, OldLogPath, overwrite: true);
            }
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never break installation.
        }
    }

    private static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
