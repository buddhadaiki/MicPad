// Installer tests that need no administrator rights: the FxProperties edits run against a
// scratch tree in HKCU\Software\MicPadTests\<pid> (deleted at the end), never HKLM.
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using MicPad.Audio;
using MicPad.Install;
using MicPad.ViewModels;
using Microsoft.Win32;
using static MicPad.Install.EndpointEffects;

static class InstallerTests
{
    private static int _failures;

    // Made-up but complete GUIDs standing in for the effects on the user's mic.
    private const string SoundpadSfx = "{27384E53-1111-4A4A-9B9B-000000000001}";
    private const string CMediaMfx = "{99407235-2222-4B4B-8C8C-000000000002}";
    private const string OnionEfx = "{5E7A3C11-3333-4C4C-9D9D-000000000003}";
    private const string CMediaLegacySfx = "{A1B2C3D4-4444-4D4D-8E8E-000000000004}";
    private const string CMediaLegacyMfx = "{A1B2C3D4-5555-4E4E-9F9F-000000000005}";
    private const string LateSfx = "{12345678-7777-4A4A-8B8B-000000000007}";
    private const string CMediaLegacyEfx = "{A1B2C3D4-9999-4A4A-8B8B-000000000009}";
    private const string NewDriverEfx = "{0F0E0D0C-AAAA-4B4B-9C9C-00000000000A}";
    private const string LateEfx = "{12345678-BBBB-4C4C-8D8D-00000000000B}";
    private const string ModeSpeech = "{FC1CFC9B-B9D6-4CFA-B5E0-4BB2166878B2}";
    private const string ModeCommunications = "{98951333-B9CD-48B1-A0A3-FF40682D73F7}";
    private const string OtherValue = "{a45c254e-df1c-4efd-8020-67d146a850e0},2";

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run()
    {
        _failures = 0;
        string rootPath = $@"Software\MicPadTests\{Environment.ProcessId}";
        try
        {
            using (var root = Registry.CurrentUser.CreateSubKey(rootPath))
            {
                EndpointRoundTrips(root);
                EffectsPacks(root);
                ComRegistrationWithoutDll(root);
            }
            EffectReach();
            StatusMessages();
            EndpointIds();
            CommandLine();
            OutdatedDetection();
            FolderSecurity();
            DllStillLoaded();
        }
        catch (Exception ex)
        {
            Check(false, $"installer tests threw: {ex}");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(rootPath, throwOnMissingSubKey: false);
            using var parent = Registry.CurrentUser.OpenSubKey(@"Software\MicPadTests", writable: true);
            if (parent != null && parent.SubKeyCount == 0 && parent.ValueCount == 0)
                Registry.CurrentUser.DeleteSubKey(@"Software\MicPadTests", throwOnMissingSubKey: false);
        }
        return _failures;
    }

    // ---- FxProperties ----------------------------------------------------------------

    /// <summary>The user's microphone: Soundpad (SFX), C-Media (MFX, legacy values), Onion Board (EFX).</summary>
    private static void UserMic(RegistryKey fx)
    {
        fx.SetValue(CompositeSfxKey, new[] { SoundpadSfx }, RegistryValueKind.MultiString);
        fx.SetValue(SfxModesKey, new[] { ModeDefault, ModeCommunications }, RegistryValueKind.MultiString);
        fx.SetValue(CompositeMfxKey, new[] { CMediaMfx }, RegistryValueKind.MultiString);
        fx.SetValue(MfxModesKey, new[] { ModeDefault, ModeSpeech, ModeCommunications }, RegistryValueKind.MultiString);
        fx.SetValue(CompositeEfxKey, new[] { OnionEfx }, RegistryValueKind.MultiString);
        fx.SetValue(EfxModesKey, new[] { ModeDefault, ModeRaw, ModeCommunications }, RegistryValueKind.MultiString);
        fx.SetValue(LegacySfxKey, CMediaLegacySfx, RegistryValueKind.String);
        fx.SetValue(LegacyMfxKey, CMediaLegacyMfx, RegistryValueKind.String);
        fx.SetValue(OtherValue, 3, RegistryValueKind.DWord);
    }

    /// <summary>What the mode-effect versions (1.0.x) saved before adding MicPad to the mode effects of <see cref="UserMic"/>.</summary>
    private static void ModeEffectBackup(RegistryKey backup)
    {
        backup.SetValue(CompositeSfxKey, new[] { SoundpadSfx }, RegistryValueKind.MultiString);
        backup.SetValue(SfxModesKey, new[] { ModeDefault, ModeCommunications }, RegistryValueKind.MultiString);
        backup.SetValue(DisableSysFxKey, AbsentMarkerForTests, RegistryValueKind.String);
        backup.SetValue(CompositeMfxKey, new[] { CMediaMfx }, RegistryValueKind.MultiString);
        backup.SetValue(MfxModesKey, new[] { ModeDefault, ModeSpeech, ModeCommunications }, RegistryValueKind.MultiString);
        backup.SetValue("Saved", 1, RegistryValueKind.DWord);
    }

    private static void EndpointRoundTrips(RegistryKey root)
    {
        var log = new List<string>();
        Action<string> logger = log.Add;
        int n = 0;

        // Like ApoInstaller: backup created writable to attach, opened read-only to detach,
        // and the whole state tree deleted after an uninstall.
        RegistryKey NewEndpoint(out string backupPath)
        {
            n++;
            backupPath = $@"ep{n}\Backup";
            return root.CreateSubKey($@"ep{n}\Fx");
        }
        void Attach(RegistryKey fx, string backupPath)
        {
            using var backup = root.CreateSubKey(backupPath);
            EndpointEffects.Attach(fx, backup, logger);
        }
        void Detach(RegistryKey fx, string backupPath)
        {
            using (var backup = root.OpenSubKey(backupPath)) EndpointEffects.Detach(fx, backup, logger);
            root.DeleteSubKeyTree(backupPath, throwOnMissingSubKey: false);
        }
        bool Attached(RegistryKey fx) => Placement(fx) == EffectPlacement.Endpoint;

        Console.WriteLine("[installer: user's microphone]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            var before = Snapshot(fx);
            Check(Placement(fx) == EffectPlacement.None, "not installed: no placement");
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeEfxKey), OnionEfx, ApoInstaller.Clsid), "MicPad after the other endpoint effect");
            Check(Same(ReadList(fx, CompositeSfxKey), SoundpadSfx) && Same(ReadList(fx, CompositeMfxKey), CMediaMfx),
                "Soundpad and the driver's mode effect untouched");
            Check(Same(ReadList(fx, MfxModesKey), ModeDefault, ModeSpeech, ModeCommunications) &&
                  Same(ReadList(fx, EfxModesKey), ModeDefault, ModeRaw, ModeCommunications), "mode lists untouched");
            Check(Placement(fx) == EffectPlacement.Endpoint, "placement: endpoint effect (runs for raw streams too)");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall restores every value");
        }

        Console.WriteLine("[installer: empty FxProperties]");
        using (var fx = NewEndpoint(out var backup))
        {
            var before = Snapshot(fx);
            Attach(fx, backup);
            Check(Attached(fx) && Same(ReadList(fx, CompositeEfxKey), ApoInstaller.Clsid), "MicPad alone in the endpoint effects");
            Check(fx.GetValue(MfxModesKey) == null && fx.GetValue(EfxModesKey) == null && fx.GetValue(CompositeMfxKey) == null,
                "no mode list and no mode effect created (an endpoint effect needs none)");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall leaves it empty again");
        }

        Console.WriteLine("[installer: no composite EFX, legacy ,7 present]");
        using (var fx = NewEndpoint(out var backup))
        {
            fx.SetValue(LegacyEfxKey, CMediaLegacyEfx, RegistryValueKind.String);
            fx.SetValue(LegacyMfxKey, CMediaLegacyMfx, RegistryValueKind.String);
            fx.SetValue(CompositeSfxKey, new[] { SoundpadSfx }, RegistryValueKind.MultiString);
            var before = Snapshot(fx);
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeEfxKey), CMediaLegacyEfx, ApoInstaller.Clsid), "legacy endpoint effect kept in the new list");
            Check(fx.GetValue(CompositeMfxKey) == null, "legacy mode effect left alone");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall removes the list it created");
        }

        Console.WriteLine("[installer: no composite EFX, legacy ,7, effect added later]");
        using (var fx = NewEndpoint(out var backup))
        {
            fx.SetValue(LegacyEfxKey, CMediaLegacyEfx, RegistryValueKind.String);
            Attach(fx, backup);
            fx.SetValue(CompositeEfxKey, new[] { CMediaLegacyEfx, ApoInstaller.Clsid, LateEfx }, RegistryValueKind.MultiString);
            Detach(fx, backup);
            Check(Same(ReadList(fx, CompositeEfxKey), CMediaLegacyEfx, LateEfx), "list kept when someone else uses it");
        }

        Console.WriteLine("[installer: DisableSysFx = 1]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            fx.SetValue(DisableSysFxKey, 1, RegistryValueKind.DWord);
            var before = Snapshot(fx);
            Attach(fx, backup);
            Check(fx.GetValue(DisableSysFxKey) is int v && v == 0, "effects re-enabled");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall disables them again");
        }

        Console.WriteLine("[installer: driver rewrites FxProperties between installs]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            Attach(fx, backup);
            // A driver update: FxProperties is written from scratch, MicPad is gone.
            foreach (var name in fx.GetValueNames()) fx.DeleteValue(name);
            fx.SetValue(CompositeEfxKey, new[] { NewDriverEfx }, RegistryValueKind.MultiString);
            fx.SetValue(MfxModesKey, new[] { ModeSpeech }, RegistryValueKind.MultiString);
            fx.SetValue(DisableSysFxKey, 0, RegistryValueKind.DWord);
            var afterDriver = Snapshot(fx);
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeEfxKey), NewDriverEfx, ApoInstaller.Clsid), "reinstalled after the new driver's effect");
            Check(log.Any(l => l.Contains("backup é refeito")), "backup redone (logged)");
            Detach(fx, backup);
            CheckSame(afterDriver, Snapshot(fx), "uninstall restores the new driver's values, not the old ones");
        }

        Console.WriteLine("[installer: install twice, uninstall once]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            var before = Snapshot(fx);
            Attach(fx, backup);
            var once = Snapshot(fx);
            Attach(fx, backup);
            CheckSame(once, Snapshot(fx), "second install changes nothing");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "one uninstall restores everything");
        }

        Console.WriteLine("[installer: effects added after the install stay]");
        using (var fx = NewEndpoint(out var backup))
        using (var expected = root.CreateSubKey($@"ep{n}\Expected"))
        {
            UserMic(fx);
            UserMic(expected);
            Attach(fx, backup);
            fx.SetValue(CompositeSfxKey, ReadList(fx, CompositeSfxKey).Append(LateSfx).ToArray(), RegistryValueKind.MultiString);
            fx.SetValue(CompositeEfxKey, ReadList(fx, CompositeEfxKey).Append(LateEfx).ToArray(), RegistryValueKind.MultiString);
            expected.SetValue(CompositeSfxKey, new[] { SoundpadSfx, LateSfx }, RegistryValueKind.MultiString);
            expected.SetValue(CompositeEfxKey, new[] { OnionEfx, LateEfx }, RegistryValueKind.MultiString);
            Detach(fx, backup);
            CheckSame(Snapshot(expected), Snapshot(fx), "other programs' effects kept, only MicPad removed");
        }

        Console.WriteLine("[installer: upgrade from the stream-effect version]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            var before = Snapshot(fx);
            using (var old = root.CreateSubKey(backup))
            {
                // What the SFX version saved before adding itself to the stream effects.
                old.SetValue(CompositeSfxKey, new[] { SoundpadSfx }, RegistryValueKind.MultiString);
                old.SetValue(SfxModesKey, new[] { ModeDefault, ModeCommunications }, RegistryValueKind.MultiString);
                old.SetValue(DisableSysFxKey, AbsentMarkerForTests, RegistryValueKind.String);
                old.SetValue("Saved", 1, RegistryValueKind.DWord);
            }
            fx.SetValue(CompositeSfxKey, new[] { SoundpadSfx, ApoInstaller.Clsid }, RegistryValueKind.MultiString);
            Check(Placement(fx) == EffectPlacement.Old, "stream effect: old placement");
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeSfxKey), SoundpadSfx) && Attached(fx), "moved from SFX to EFX");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall restores every value");
        }

        // The bug this placement fixes: as a mode effect MicPad was never created for RAW
        // streams, which is how Chromium-based programs (browsers, Electron) open the mic.
        Console.WriteLine("[installer: upgrade from the mode-effect version (raw streams skipped MicPad)]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            var before = Snapshot(fx);
            using (var old = root.CreateSubKey(backup)) ModeEffectBackup(old);
            fx.SetValue(CompositeMfxKey, new[] { CMediaMfx, ApoInstaller.Clsid }, RegistryValueKind.MultiString);
            Check(Placement(fx) == EffectPlacement.Old, "mode effect: old placement (raw streams skip it)");
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeMfxKey), CMediaMfx), "taken out of the mode effects (never in two lists: the sounds would be added twice)");
            Check(Same(ReadList(fx, CompositeEfxKey), OnionEfx, ApoInstaller.Clsid) && Placement(fx) == EffectPlacement.Endpoint,
                "moved from MFX to EFX");
            Check(Same(ReadList(fx, MfxModesKey), ModeDefault, ModeSpeech, ModeCommunications), "the driver's mode list is still there");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall restores every value");
        }

        Console.WriteLine("[installer: upgrade from the mode-effect version that had created the MFX list]");
        using (var fx = NewEndpoint(out var backup))
        {
            fx.SetValue(LegacyMfxKey, CMediaLegacyMfx, RegistryValueKind.String);
            var before = Snapshot(fx);
            using (var old = root.CreateSubKey(backup))
            {
                // 1.0.x on a microphone without composite lists: it created the mode-effect list
                // (seeded with the legacy effect) and the mode list.
                foreach (var name in new[] { CompositeSfxKey, SfxModesKey, DisableSysFxKey, CompositeMfxKey, MfxModesKey })
                    old.SetValue(name, AbsentMarkerForTests, RegistryValueKind.String);
                old.SetValue("MfxSeededFromLegacy", CMediaLegacyMfx, RegistryValueKind.String);
                old.SetValue("Saved", 1, RegistryValueKind.DWord);
            }
            fx.SetValue(CompositeMfxKey, new[] { CMediaLegacyMfx, ApoInstaller.Clsid }, RegistryValueKind.MultiString);
            fx.SetValue(MfxModesKey, new[] { ModeDefault }, RegistryValueKind.MultiString);
            Attach(fx, backup);
            Check(fx.GetValue(CompositeMfxKey) == null && fx.GetValue(MfxModesKey) == null,
                "the mode-effect list and mode list the old version created are gone");
            Check(Same(ReadList(fx, CompositeEfxKey), ApoInstaller.Clsid), "MicPad is an endpoint effect");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall leaves only the driver's legacy value");
        }

        Console.WriteLine("[installer: MicPad left in two lists by hand]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            var before = Snapshot(fx);
            using (var old = root.CreateSubKey(backup)) ModeEffectBackup(old);
            fx.SetValue(CompositeMfxKey, new[] { CMediaMfx, ApoInstaller.Clsid }, RegistryValueKind.MultiString);
            fx.SetValue(CompositeEfxKey, new[] { OnionEfx, ApoInstaller.Clsid }, RegistryValueKind.MultiString);
            Check(Placement(fx) == EffectPlacement.Old, "in two lists: old placement, so the app offers the fix");
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeMfxKey), CMediaMfx) && Same(ReadList(fx, CompositeEfxKey), OnionEfx, ApoInstaller.Clsid),
                "install leaves it in the endpoint effects only");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall removes it from every list");
        }

        Console.WriteLine("[installer: driver rewrites FxProperties, then the effect is removed instead of reinstalled]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            fx.SetValue(DisableSysFxKey, 1, RegistryValueKind.DWord);
            Attach(fx, backup);
            foreach (var name in fx.GetValueNames()) fx.DeleteValue(name);
            fx.SetValue(CompositeEfxKey, new[] { NewDriverEfx }, RegistryValueKind.MultiString);
            fx.SetValue(DisableSysFxKey, 0, RegistryValueKind.DWord);
            var afterDriver = Snapshot(fx);
            Detach(fx, backup);
            CheckSame(afterDriver, Snapshot(fx), "a microphone MicPad is no longer on is left alone (an old backup does not turn its effects off)");
        }

        Console.WriteLine("[installer: effects were off before the install, somebody changed that value later]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            fx.SetValue(DisableSysFxKey, 1, RegistryValueKind.DWord);
            Attach(fx, backup);
            fx.DeleteValue(DisableSysFxKey);
            Detach(fx, backup);
            Check(fx.GetValue(DisableSysFxKey) == null, "a value changed since the install is not put back");
        }

        Console.WriteLine("[installer: mode list changed by someone else after a 1.0.x install]");
        using (var fx = NewEndpoint(out var backup))
        using (var expected = root.CreateSubKey($@"ep{n}\Expected"))
        {
            UserMic(fx);
            UserMic(expected);
            using (var old = root.CreateSubKey(backup)) ModeEffectBackup(old);
            fx.SetValue(CompositeMfxKey, new[] { CMediaMfx, ApoInstaller.Clsid }, RegistryValueKind.MultiString);
            var changed = new[] { ModeDefault, ModeSpeech, ModeCommunications, ModeRaw };
            fx.SetValue(MfxModesKey, changed, RegistryValueKind.MultiString);
            expected.SetValue(MfxModesKey, changed, RegistryValueKind.MultiString);
            Detach(fx, backup);
            CheckSame(Snapshot(expected), Snapshot(fx), "the mode somebody else added stays");
        }

        Console.WriteLine("[installer: 1.0.x had added the default mode to the driver's mode list]");
        using (var fx = NewEndpoint(out var backup))
        {
            fx.SetValue(CompositeMfxKey, new[] { CMediaMfx }, RegistryValueKind.MultiString);
            fx.SetValue(MfxModesKey, new[] { ModeSpeech }, RegistryValueKind.MultiString);
            var before = Snapshot(fx);
            using (var old = root.CreateSubKey(backup))
            {
                foreach (var name in new[] { CompositeSfxKey, SfxModesKey, DisableSysFxKey })
                    old.SetValue(name, AbsentMarkerForTests, RegistryValueKind.String);
                old.SetValue(CompositeMfxKey, new[] { CMediaMfx }, RegistryValueKind.MultiString);
                old.SetValue(MfxModesKey, new[] { ModeSpeech }, RegistryValueKind.MultiString);
                old.SetValue("Saved", 1, RegistryValueKind.DWord);
            }
            fx.SetValue(CompositeMfxKey, new[] { CMediaMfx, ApoInstaller.Clsid }, RegistryValueKind.MultiString);
            fx.SetValue(MfxModesKey, new[] { ModeDefault, ModeSpeech }, RegistryValueKind.MultiString);
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "the mode MicPad had added is taken back");
        }
    }

    private const string AbsentMarkerForTests = "<absent>";

    private static bool Same(List<string> list, params string[] expected) =>
        list.Count == expected.Length && list.Zip(expected).All(p => p.First.Equals(p.Second, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, string> Snapshot(RegistryKey key) =>
        key.GetValueNames().ToDictionary(name => name, name =>
        {
            var kind = key.GetValueKind(name);
            object? value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            string data = value switch
            {
                string[] list => string.Join("|", list),
                byte[] bytes => Convert.ToHexString(bytes),
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
            };
            return $"{kind}:{data}";
        }, StringComparer.OrdinalIgnoreCase);

    private static void CheckSame(Dictionary<string, string> expected, Dictionary<string, string> actual, string what)
    {
        var diffs = expected.Keys.Union(actual.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(k => !(expected.TryGetValue(k, out var e) && actual.TryGetValue(k, out var a) && e == a))
            .Select(k => $"{k}: {(expected.TryGetValue(k, out var e) ? e : "(ausente)")} -> {(actual.TryGetValue(k, out var a) ? a : "(ausente)")}")
            .ToList();
        Check(diffs.Count == 0, diffs.Count == 0 ? what : $"{what}\n        {string.Join("\n        ", diffs)}");
    }

    // ---- Windows effects pack ("Audio enhancements") ----------------------------------

    private static void EffectsPacks(RegistryKey root)
    {
        Console.WriteLine("[installer: Windows effects pack selected for the microphone]");
        // Made-up ids: a registered pack, and the id Windows writes for "Device Default Effects".
        const string pack = "{7C1D9E20-AAAA-4B1B-9C2C-00000000000A}";
        const string deviceDefault = "{7C1D9E20-BBBB-4B1B-9C2C-00000000000B}";
        const string instance = @"SWD\DRIVERENUM\{7c1d9e20-cccc-4b1b-9c2c-00000000000c}#TestPack&1&2&0";

        using var props = root.CreateSubKey(@"pack\Properties");
        using var packs = root.CreateSubKey(@"pack\EffectsPacks");
        using var devices = root.CreateSubKey(@"pack\Enum");
        using (var registered = packs.CreateSubKey(pack.ToLowerInvariant()))
            registered.SetValue(PackDeviceKey, instance, RegistryValueKind.String);

        Check(SelectedEffectsPack(props, packs) == null, "no choice recorded: the device's effects are in use");
        props.SetValue(EffectsPackKey, deviceDefault, RegistryValueKind.String);
        Check(SelectedEffectsPack(props, packs) == null, "an id that names no pack (device default effects): none");
        props.SetValue(EffectsPackKey, pack, RegistryValueKind.String);
        Check(string.Equals(SelectedEffectsPack(props, packs), pack, StringComparison.OrdinalIgnoreCase),
            "a registered pack is found, whatever the letter case");
        Check(SelectedEffectsPack(props, null) == null, "no EffectsPacks key: none");
        Check(SelectedEffectsPack(null, packs) == null, "no Properties key: none");
        props.SetValue(EffectsPackKey, pack + @"\x", RegistryValueKind.String);
        Check(SelectedEffectsPack(props, packs) == null, "a value that is not a GUID: none");
        props.SetValue(EffectsPackKey, new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
        Check(SelectedEffectsPack(props, packs) == null, "a value of another type: none");

        string found = pack.ToLowerInvariant();
        Check(EffectsPackName(packs, found, devices) == null, "pack device not in Enum: no name");
        using (var device = devices.CreateSubKey(instance))
        {
            device.SetValue("DeviceDesc", "@oem00.inf,%apo.componentdesc%;Pacote de Teste", RegistryValueKind.String);
            Check(EffectsPackName(packs, found, devices) == "Pacote de Teste", "name taken from the end of DeviceDesc");
            device.SetValue("DeviceDesc", "@oem00.inf,%apo.componentdesc%", RegistryValueKind.String);
            Check(EffectsPackName(packs, found, devices) == null, "an unresolved resource reference is not a name");
            device.SetValue("FriendlyName", "  Nome Amigável  ", RegistryValueKind.String);
            Check(EffectsPackName(packs, found, devices) == "Nome Amigável", "FriendlyName comes first, trimmed");
            device.SetValue("FriendlyName", new string('x', 200), RegistryValueKind.String);
            Check(EffectsPackName(packs, found, devices)?.Length == 40, "a long name is cut to fit the status line");
        }
        Check(EffectsPackName(packs, deviceDefault, devices) == null, "unknown pack: no name");
        Check(EffectsPackName(null, found, devices) == null && EffectsPackName(packs, found, null) == null, "missing keys: no name");

        const string guid = "{1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d}";
        Check(ApoInstaller.SoundSettingsUri("{0.0.1.00000000}." + guid) == "ms-settings:sound-properties?endpointId={0.0.1.00000000}." + guid,
            "settings link opens the microphone's own page");
        foreach (var id in new[] { null, "", guid, "{0.0.1.00000000}." + guid + "&x=1", "{0.0.1.00000000}." + guid + @"\Properties" })
            Check(ApoInstaller.SoundSettingsUri(id) == "ms-settings:sound", $"settings link falls back to the sound page: {id ?? "(null)"}");
    }

    // ---- Microphone ids, command line ------------------------------------------------

    private static void EndpointIds()
    {
        Console.WriteLine("[installer: microphone id]");
        const string guid = "{1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d}";
        Check(ApoInstaller.TryGetEndpointKey("{0.0.1.00000000}." + guid, out var a) && a == guid, "full MMDevice id");
        Check(ApoInstaller.TryGetEndpointKey(guid, out var b) && b == guid, "endpoint GUID only");
        Check(ApoInstaller.TryGetEndpointKey(guid.ToUpperInvariant(), out _), "upper case");
        string[] bad =
        {
            "", guid + @"\Properties", "{0.0.1.00000000}." + guid + @"\Properties", @"..\" + guid, guid + "\n",
            "{0.0.1.00000000}.", "{1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5}", "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
            "{0.0.1.00000000}.{0.0.1.00000000}." + guid, @"x\{0.0.1.00000000}." + guid,
        };
        foreach (var id in bad)
            Check(!ApoInstaller.TryGetEndpointKey(id, out _), $"refused: {id.Replace("\n", "\\n")}");
        bool threw = false;
        try { ApoInstaller.EndpointKey(guid + @"\Properties"); }
        catch (ArgumentException) { threw = true; }
        Check(threw, "EndpointKey throws on an invalid id");
    }

    private static void CommandLine()
    {
        Console.WriteLine("[installer: command line]");
        const string id = "{0.0.1.00000000}.{1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d}";

        var r = InstallerCommand.Parse(new[] { "--install", id });
        Check(r.IsValid && r.Action == InstallerAction.Install && r.DeviceId == id && !r.Quiet, "--install <id>");
        r = InstallerCommand.Parse(new[] { "--install", id, "--quiet" });
        Check(r.IsValid && r.Quiet, "--install <id> --quiet");
        r = InstallerCommand.Parse(new[] { "--uninstall" });
        Check(r.IsValid && r.Action == InstallerAction.Uninstall, "--uninstall");
        r = InstallerCommand.Parse(new[] { "--quiet", "--update" });
        Check(r.IsValid && r.Action == InstallerAction.Update && r.Quiet, "--quiet --update");
        r = InstallerCommand.Parse(new[] { "--UPDATE" });
        Check(r.IsValid && r.Action == InstallerAction.Update, "upper case accepted");

        string[][] invalid =
        {
            new[] { "--install" }, new[] { "--install", "--quiet" }, new[] { "--install", id + @"\Properties" },
            new[] { "--update", "--uninstall" }, new[] { "--update", "extra" }, new[] { "--quiet" },
            new[] { "--install", id, id },
        };
        foreach (var args in invalid)
        {
            r = InstallerCommand.Parse(args);
            Check(!r.IsValid && r.Error != null, $"invalid: {string.Join(" ", args)} ({r.Error})");
        }
        Check(InstallerCommand.Parse(new[] { "--install", "x", "--quiet" }).Quiet, "--quiet seen even when the rest is invalid");

        Check(InstallerCommand.IsHelperMode(new[] { "--update" }) && InstallerCommand.IsHelperMode(new[] { "--quiet" }),
            "helper mode detected");
        Check(!InstallerCommand.IsHelperMode(Array.Empty<string>()) && !InstallerCommand.IsHelperMode(new[] { @"C:\som.wav" }),
            "no helper mode without its switches");

        // Invalid arguments stop before the mutex and anything elevated; --quiet shows no box.
        Check(InstallerCommand.Run(new[] { "--install", "nao-e-um-id", "--quiet" }) == InstallerCommand.ExitInvalidArguments,
            "Run returns 2 for invalid arguments");
    }

    // ---- Outdated --------------------------------------------------------------------

    private static void OutdatedDetection()
    {
        Console.WriteLine("[installer: outdated effect DLL]");
        string dir = Path.Combine(Path.GetTempPath(), $"micpad_apo_{Environment.ProcessId}");
        Directory.CreateDirectory(dir);
        try
        {
            string registered = Path.Combine(dir, "registered", "MicPadApo.dll");
            string bundled = Path.Combine(dir, "app", "apo", "MicPadApo.dll");
            bool emptyIsDifferent;
            try
            {
                emptyIsDifferent = !ApoDllCheck.SamePath("", registered) && !ApoDllCheck.SamePath(registered, " \"\" ");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"       {ex.GetType().Name}: {ex.Message}");
                emptyIsDifferent = false;
            }
            Check(emptyIsDifferent, "an empty registered path (broken InprocServer32) is a different path, not an exception");
            Directory.CreateDirectory(Path.GetDirectoryName(registered)!);
            Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
            File.WriteAllBytes(registered, new byte[] { 1, 2, 3, 4 });
            File.WriteAllBytes(bundled, new byte[] { 1, 2, 3, 4 });

            Check(!ApoDllCheck.IsOutdated(registered, registered, bundled), "same content: up to date");
            Check(!ApoDllCheck.IsOutdated(registered, registered.ToUpperInvariant(), bundled), "path compared without case");
            Check(ApoDllCheck.IsOutdated(registered, Path.Combine(dir, "other", "MicPadApo.dll"), bundled),
                "registered from an unexpected path: outdated");

            File.WriteAllBytes(bundled, new byte[] { 1, 2, 3, 5 });
            File.SetLastWriteTimeUtc(bundled, DateTime.UtcNow.AddMinutes(1));
            Check(ApoDllCheck.IsOutdated(registered, registered, bundled), "same size, other content: outdated");
            Check(ApoDllCheck.IsOutdated(registered, registered, bundled), "cached answer is the same");

            File.Copy(bundled, registered, overwrite: true); // what --update does
            Check(!ApoDllCheck.IsOutdated(registered, registered, bundled), "after the copy: up to date (cache follows the files)");

            File.WriteAllBytes(bundled, new byte[] { 9, 9 });
            Check(ApoDllCheck.IsOutdated(registered, registered, bundled), "other size: outdated");

            File.Delete(bundled);
            Check(!ApoDllCheck.IsOutdated(registered, Path.Combine(dir, "other.dll"), bundled), "no bundled DLL: never outdated");

            Check(ApoInstaller.BundledDllPath == Path.Combine(AppContext.BaseDirectory, "apo", "MicPadApo.dll"),
                "bundled DLL lives in apo\\ next to the app");
            Check(!ApoDllCheck.SamePath(ApoInstaller.BundledDllPath, ApoInstaller.InstalledDllPath),
                "bundled and registered DLL are different files");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>
    /// The DLL was deleted by hand (or by an antivirus) but its COM/APO keys stayed: regsvr32 /u
    /// cannot run without the file, so uninstalling must remove the keys itself, and leave every
    /// other CLSID alone.
    /// </summary>
    private static void ComRegistrationWithoutDll(RegistryKey root)
    {
        Console.WriteLine("[installer: COM registration with the DLL missing]");
        const string other = "{11111111-2222-3333-4444-555555555555}";
        string clsid = ApoInstaller.Clsid;
        using (var k = root.CreateSubKey($@"SOFTWARE\Classes\CLSID\{clsid}\InprocServer32"))
            k.SetValue("", @"C:\nao-existe\MicPadApo.dll");
        using (var k = root.CreateSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{clsid}"))
            k.SetValue("FriendlyName", "MicPad");
        root.CreateSubKey($@"SOFTWARE\Classes\CLSID\{other}\InprocServer32")?.Dispose();
        root.CreateSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{other}")?.Dispose();

        bool removed = ApoInstaller.RemoveComRegistration(root);
        Check(removed, "reports that it removed something");
        using (var k = root.OpenSubKey($@"SOFTWARE\Classes\CLSID\{clsid}"))
            Check(k == null, "MicPad's CLSID key is gone");
        using (var k = root.OpenSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{clsid}"))
            Check(k == null, "MicPad's APO key is gone");
        using (var k = root.OpenSubKey($@"SOFTWARE\Classes\CLSID\{other}\InprocServer32"))
            Check(k != null, "another CLSID is untouched");
        using (var k = root.OpenSubKey($@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\{other}"))
            Check(k != null, "another APO is untouched");
        Check(!ApoInstaller.RemoveComRegistration(root), "a second call has nothing to do");

        // What the app offers: "Remover efeito do microfone" stays available while any trace is left.
        Check(!new ApoInstallInfo(false, false, false).CanUninstall, "nothing left: nothing to remove");
        Check(new ApoInstallInfo(true, false, false).CanUninstall, "registered DLL: can remove");
        Check(new ApoInstallInfo(false, true, false).CanUninstall, "DLL gone but still on the mic list: can remove");
        Check(new ApoInstallInfo(false, false, false) { ClsidRegistered = true }.CanUninstall,
              "DLL gone but CLSID still registered: can remove");
    }

    /// <summary>
    /// The headphone copy of the sounds is muted only while the effect really runs: everything
    /// right in the registry is not enough (Windows may still not create it), and a MicPad in
    /// another Windows session holding the ring means this app's sounds go nowhere.
    /// </summary>
    private static void EffectReach()
    {
        Console.WriteLine("[status: when the effect really carries the sounds]");
        var ready = new ApoInstallInfo(true, true, false);
        var running = new MicLinkStatus(Connected: true, Listeners: 1);

        var r = MainViewModel.EffectReach(ready, running);
        Check(r.OnMic && r.InRaw, "ready, connected, an instance running: on the mic and in raw streams");
        r = MainViewModel.EffectReach(ready, new MicLinkStatus(true, 0));
        Check(!r.OnMic && !r.InRaw, "registry right but no instance running: not carried");
        r = MainViewModel.EffectReach(ready, new MicLinkStatus(false, 2, OtherWriter: true));
        Check(!r.OnMic && !r.InRaw, "another MicPad holds the ring: this app's sounds are not carried");
        r = MainViewModel.EffectReach(ready with { OldPlacement = true }, running);
        Check(r.OnMic && !r.InRaw, "old placement: normal streams only");
        r = MainViewModel.EffectReach(ready with { EffectsPack = "Voice Clarity" }, running);
        Check(!r.OnMic && !r.InRaw, "effects pack in use: not carried");
    }

    /// <summary>What the status bar says, and what its button does, in each state.</summary>
    private static void StatusMessages()
    {
        Console.WriteLine("[status: text and button for each state]");
        var ready = new ApoInstallInfo(true, true, false);
        var idle = new MicLinkStatus(true, 0);
        var busy = new MicLinkStatus(true, 3);

        void Expect(StatusView v, StatusKind kind, string text, StatusAction? action, string what)
        {
            bool ok = v.Kind == kind && v.Text == text && (action == null ? !v.NeedsInstall : v.NeedsInstall && v.Action == action);
            Check(ok, $"{what}: {v.Kind} “{v.Text}” {(v.NeedsInstall ? $"[{v.Button} -> {v.Action}]" : "")}");
        }

        Expect(MainViewModel.StatusFor(false, ready, busy), StatusKind.Problem, "Nenhum microfone encontrado", null, "no microphone");
        Expect(MainViewModel.StatusFor(true, ready, idle), StatusKind.Idle,
            "Efeito instalado · nenhum programa usando o microfone", null, "installed, nobody listening");
        Expect(MainViewModel.StatusFor(true, ready, busy), StatusKind.Active, "Efeito ativo · microfone em uso", null, "active");
        Expect(MainViewModel.StatusFor(true, new ApoInstallInfo(false, true, false), busy), StatusKind.Problem,
            "Efeito não instalado neste microfone", StatusAction.Install, "DLL missing");
        Expect(MainViewModel.StatusFor(true, new ApoInstallInfo(true, false, false), busy), StatusKind.Problem,
            "Efeito não instalado neste microfone", StatusAction.Install, "not on this mic");
        Expect(MainViewModel.StatusFor(true, new ApoInstallInfo(true, true, true), busy), StatusKind.Problem,
            "Efeitos de áudio desativados neste microfone", StatusAction.Install, "effects disabled");
        Expect(MainViewModel.StatusFor(true, ready with { EffectsPack = "Voice Clarity" }, busy), StatusKind.Problem,
            "Efeito parado: o Windows está usando “Voice Clarity”", StatusAction.SoundSettings, "named effects pack");
        Expect(MainViewModel.StatusFor(true, ready with { EffectsPack = "" }, busy), StatusKind.Problem,
            "Efeito parado: o Windows está usando outros efeitos", StatusAction.SoundSettings, "unnamed effects pack");
        Expect(MainViewModel.StatusFor(true, ready, new MicLinkStatus(false, 2, OtherWriter: true)), StatusKind.Problem,
            "Outro MicPad aberto neste PC está com o microfone", null, "another MicPad holds the ring");
        Expect(MainViewModel.StatusFor(true, ready with { OldPlacement = true }, busy), StatusKind.Active,
            "Efeito ativo · microfone em uso · atualize o efeito", StatusAction.Install, "old placement, in use (no program count)");
        Expect(MainViewModel.StatusFor(true, ready with { OldPlacement = true }, idle), StatusKind.Idle,
            "Efeito instalado · atualize para funcionar em navegadores", StatusAction.Install, "old placement, idle");
        Expect(MainViewModel.StatusFor(true, ready with { Outdated = true }, busy), StatusKind.Active,
            "Efeito ativo · microfone em uso · versão nova disponível", StatusAction.Update, "outdated DLL, in use");
        Expect(MainViewModel.StatusFor(true, ready with { Outdated = true }, idle), StatusKind.Idle,
            "Efeito instalado · há uma versão nova do efeito", StatusAction.Update, "outdated DLL, idle");
    }

    /// <summary>
    /// --uninstall with the effect DLL still loaded somewhere: it cannot be deleted. It used to
    /// be scheduled for deletion at the next restart under its own name, the same path the next
    /// --install writes to, so a reinstall in the same session lost its DLL at the reboot. A
    /// loaded DLL can be renamed, though: it goes out of the way and the path is free. Here the
    /// DLL is loaded in this process, from a temp folder; no administrator, log off.
    /// </summary>
    private static void DllStillLoaded()
    {
        Console.WriteLine("[installer: deleting the effect DLL while it is loaded]");
        string dir = Path.Combine(Path.GetTempPath(), $"micpad_dll_{Environment.ProcessId}");
        Directory.CreateDirectory(dir);
        string dll = Path.Combine(dir, "MicPadApo.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), dll, overwrite: true);
        var logDisabled = typeof(ApoInstaller).GetField("_logDisabled",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        bool wasDisabled = ApoInstaller.LogDisabled;
        IntPtr module = System.Runtime.InteropServices.NativeLibrary.Load(dll);
        try
        {
            logDisabled.SetValue(null, true);
            Check(Throws(() => File.Delete(dll)) != null, "a loaded DLL cannot be deleted (the situation)");
            ApoInstaller.DeleteDll(dll, attempts: 2, delayMs: 10);
            Check(!File.Exists(dll), "the registered path is free right away");
            Check(Directory.EnumerateFiles(dir, "MicPadApo.dll.*.old").Count() == 1,
                "the loaded DLL was moved aside under another name (deleted at the next restart)");
        }
        finally
        {
            System.Runtime.InteropServices.NativeLibrary.Free(module);
            logDisabled.SetValue(null, wasDisabled);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static Exception? Throws(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    // ---- C:\ProgramData\MicPad lockdown (on a temp folder, without taking ownership) ---

    private static void FolderSecurity()
    {
        Console.WriteLine("[installer: protected log folders]");
        string dir = Path.Combine(Path.GetTempPath(), $"micpad_acl_{Environment.ProcessId}");
        string target = Path.Combine(dir, "target");
        string junction = Path.Combine(dir, "junction");
        string locked = Path.Combine(dir, "locked");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(locked);
        string file = Path.Combine(locked, "install.log");
        File.WriteAllText(file, "x");
        var mine = new FileSecurity();
        mine.SetAccessRuleProtection(true, false);
        mine.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(file).SetAccessControl(mine);
        try
        {
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"")
                   { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            {
                mk.StandardOutput.ReadToEnd();
                mk.WaitForExit();
            }
            if (Directory.Exists(junction))
            {
                Check(Throws(() => SecureFolders.Secure(junction, null, takeOwnership: false).Dispose()) is UnsafeFolderException,
                    "junction refused with UnsafeFolderException");
            }
            else
            {
                Check(false, "could not create a junction to test with");
            }

            string aFile = Path.Combine(dir, "a-file");
            File.WriteAllText(aFile, "x");
            Check(Throws(() => SecureFolders.Secure(aFile, null, takeOwnership: false).Dispose()) is UnsafeFolderException,
                "a file in place of the folder: UnsafeFolderException");
            var other = Throws(() => SecureFolders.Secure(Path.Combine(aFile, "sub"), null, takeOwnership: false).Dispose());
            Check(other != null && other is not UnsafeFolderException, $"other failures are not UnsafeFolderException ({other?.GetType().Name})");

            // The policy the helper applies to those failures.
            Check(ApoInstaller.ProtectOrDisableLog(() => { }, unsafeIsFatal: true, out var e0) && e0 == null, "secured: log stays on");
            Check(!ApoInstaller.ProtectOrDisableLog(() => throw new UnauthorizedAccessException("acl"), unsafeIsFatal: true, out var e1) &&
                  e1 is UnauthorizedAccessException, "ACL failure on install/update: log off, install goes on");
            Check(!ApoInstaller.ProtectOrDisableLog(() => throw new System.ComponentModel.Win32Exception(5), unsafeIsFatal: true, out _),
                "open failure on install/update: log off, install goes on");
            Check(Throws(() => ApoInstaller.ProtectOrDisableLog(() => throw new UnsafeFolderException("j"), unsafeIsFatal: true, out _))
                    is UnsafeFolderException, "junction on install/update: stops");
            Check(!ApoInstaller.ProtectOrDisableLog(() => throw new UnsafeFolderException("j"), unsafeIsFatal: false, out var e2) &&
                  e2 is UnsafeFolderException, "junction on uninstall: log off, uninstall goes on");
            var logDisabled = typeof(ApoInstaller).GetField("_logDisabled",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            bool wasDisabled = ApoInstaller.LogDisabled;
            try
            {
                logDisabled.SetValue(null, false);
                Check(Throws(() => ApoInstaller.TrySecureDataDirs(() => throw new UnsafeFolderException("j"), unsafeIsFatal: true))
                        is UnsafeFolderException && ApoInstaller.LogDisabled,
                    "junction on install/update: log off before the error reaches the catch that logs it");
            }
            finally
            {
                logDisabled.SetValue(null, wasDisabled);
            }

            // install.log is never written through a link, hard links included.
            string plain = Path.Combine(dir, "plain.log");
            string linked = Path.Combine(dir, "linked.log");
            string secondName = Path.Combine(dir, "second-name.log");
            File.WriteAllText(plain, "x");
            File.WriteAllText(linked, "x");
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /H \"{secondName}\" \"{linked}\"")
                   { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            {
                mk.StandardOutput.ReadToEnd();
                mk.WaitForExit();
            }
            Check(File.Exists(secondName), "hard link created to test with");
            Check(!SecureFolders.IsLink(plain), "plain file is not a link");
            Check(SecureFolders.IsLink(linked) && SecureFolders.IsLink(secondName), "file with two hard links is a link (both names)");
            if (Directory.Exists(junction)) Check(SecureFolders.IsLink(junction), "junction is a link");

            using (SecureFolders.Secure(locked, SecureFolders.LocalService, takeOwnership: false))
            {
                var acl = new DirectoryInfo(locked).GetAccessControl();
                var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
                bool Has(WellKnownSidType sid, FileSystemRights rights) => rules.Any(x =>
                    x.IdentityReference.Equals(new SecurityIdentifier(sid, null)) && x.AccessControlType == AccessControlType.Allow &&
                    (x.FileSystemRights & rights) == rights && !x.IsInherited);
                Check(acl.AreAccessRulesProtected && rules.All(x => !x.IsInherited), "ACL protected, nothing inherited");
                Check(Has(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl) &&
                      Has(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl) &&
                      Has(WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute) &&
                      Has(WellKnownSidType.LocalServiceSid, FileSystemRights.Modify) && rules.Count == 4,
                    "SYSTEM/Administrators full, Users read, LocalService modify, nobody else");
                Check(!rules.Any(x => x.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)) &&
                                      (x.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.AppendData)) != 0),
                    "Users cannot write");

                bool moved = false;
                try { Directory.Move(locked, locked + "2"); moved = true; }
                catch (IOException) { }
                Check(!moved, "folder cannot be swapped while it is being secured");

                Check(SecureFolders.SanitizeFile(file, takeOwnership: false) == null, "existing log file checked");
                var fileAcl = new FileInfo(file).GetAccessControl();
                Check(!fileAcl.AreAccessRulesProtected &&
                      fileAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().All(x => x.IsInherited),
                    "existing log file now follows the folder's ACL");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(junction)) Directory.Delete(junction);
                // We still own the folder: give ourselves access back to delete it.
                var acl = new DirectorySecurity();
                acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                if (Directory.Exists(locked)) new DirectoryInfo(locked).SetAccessControl(acl);
                Directory.Delete(dir, true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  (não consegui apagar {dir}: {ex.Message})");
            }
        }
    }
}
