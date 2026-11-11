// Installer tests that need no administrator rights: the FxProperties edits run against a
// scratch tree in HKCU\Software\MicPadTests\<pid> (deleted at the end), never HKLM.
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using MicPad.Install;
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
    private const string NewDriverMfx = "{0F0E0D0C-6666-4F4F-8A8A-000000000006}";
    private const string LateSfx = "{12345678-7777-4A4A-8B8B-000000000007}";
    private const string LateMfx = "{12345678-8888-4B4B-9C9C-000000000008}";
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
            }
            EndpointIds();
            CommandLine();
            OutdatedDetection();
            FolderSecurity();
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
        fx.SetValue(LegacySfxKey, CMediaLegacySfx, RegistryValueKind.String);
        fx.SetValue(LegacyMfxKey, CMediaLegacyMfx, RegistryValueKind.String);
        fx.SetValue(OtherValue, 3, RegistryValueKind.DWord);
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
        bool Attached(RegistryKey fx) => ReadList(fx, CompositeMfxKey).Contains(ApoInstaller.Clsid, StringComparer.OrdinalIgnoreCase);

        Console.WriteLine("[installer: user's microphone]");
        using (var fx = NewEndpoint(out var backup))
        {
            UserMic(fx);
            var before = Snapshot(fx);
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeMfxKey), CMediaMfx, ApoInstaller.Clsid), "MicPad after the driver's mode effect");
            Check(Same(ReadList(fx, CompositeSfxKey), SoundpadSfx) && Same(ReadList(fx, CompositeEfxKey), OnionEfx),
                "Soundpad and Onion Board untouched");
            Check(Same(ReadList(fx, MfxModesKey), ModeDefault, ModeSpeech, ModeCommunications), "mode list untouched");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall restores every value");
        }

        Console.WriteLine("[installer: empty FxProperties]");
        using (var fx = NewEndpoint(out var backup))
        {
            var before = Snapshot(fx);
            Attach(fx, backup);
            Check(Attached(fx) && Same(ReadList(fx, MfxModesKey), ModeDefault), "MicPad added with the default mode");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall leaves it empty again");
        }

        Console.WriteLine("[installer: no composite MFX, legacy ,6 present]");
        using (var fx = NewEndpoint(out var backup))
        {
            fx.SetValue(LegacyMfxKey, CMediaLegacyMfx, RegistryValueKind.String);
            fx.SetValue(CompositeSfxKey, new[] { SoundpadSfx }, RegistryValueKind.MultiString);
            var before = Snapshot(fx);
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeMfxKey), CMediaLegacyMfx, ApoInstaller.Clsid), "legacy effect kept in the new list");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall removes the list and the mode it created");
        }

        Console.WriteLine("[installer: no composite MFX, legacy ,6, effect added later]");
        using (var fx = NewEndpoint(out var backup))
        {
            fx.SetValue(LegacyMfxKey, CMediaLegacyMfx, RegistryValueKind.String);
            Attach(fx, backup);
            fx.SetValue(CompositeMfxKey, new[] { CMediaLegacyMfx, ApoInstaller.Clsid, LateMfx }, RegistryValueKind.MultiString);
            Detach(fx, backup);
            Check(Same(ReadList(fx, CompositeMfxKey), CMediaLegacyMfx, LateMfx), "list kept when someone else uses it");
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
            fx.SetValue(CompositeMfxKey, new[] { NewDriverMfx }, RegistryValueKind.MultiString);
            fx.SetValue(MfxModesKey, new[] { ModeSpeech }, RegistryValueKind.MultiString);
            fx.SetValue(DisableSysFxKey, 0, RegistryValueKind.DWord);
            var afterDriver = Snapshot(fx);
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeMfxKey), NewDriverMfx, ApoInstaller.Clsid), "reinstalled after the new driver's effect");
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
            fx.SetValue(CompositeMfxKey, ReadList(fx, CompositeMfxKey).Append(LateMfx).ToArray(), RegistryValueKind.MultiString);
            expected.SetValue(CompositeSfxKey, new[] { SoundpadSfx, LateSfx }, RegistryValueKind.MultiString);
            expected.SetValue(CompositeMfxKey, new[] { CMediaMfx, LateMfx }, RegistryValueKind.MultiString);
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
            Attach(fx, backup);
            Check(Same(ReadList(fx, CompositeSfxKey), SoundpadSfx) && Attached(fx), "moved from SFX to MFX");
            Detach(fx, backup);
            CheckSame(before, Snapshot(fx), "uninstall restores every value");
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
