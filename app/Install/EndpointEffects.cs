using Microsoft.Win32;

namespace MicPad.Install;

/// <summary>
/// Adds MicPad to, and removes it from, one capture endpoint's FxProperties. It works on keys
/// passed in (the real HKLM keys in the installer, a scratch tree under HKCU in the tests), so
/// these rules can be tested without administrator rights.
///   fx     = ...\MMDevices\Audio\Capture\{endpoint}\FxProperties (read + set values)
///   backup = HKLM\SOFTWARE\MicPad\Backup\{endpoint} (writable for Attach; may be null for Detach)
/// </summary>
public static class EndpointEffects
{
    public const string Clsid = ApoInstaller.Clsid;

    public const string CompositeSfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},13";
    public const string CompositeMfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},14";
    public const string CompositeEfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},15";
    public const string LegacySfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},5";
    public const string LegacyMfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},6";
    public const string SfxModesKey = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},5";
    public const string MfxModesKey = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},6";
    public const string DisableSysFxKey = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";
    public const string ModeDefault = "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}";
    public const string ModeRaw = "{9E90EA20-B493-4FD1-A1A8-7E1361A956CF}";

    internal const string AbsentMarker = "<absent>";

    /// <summary>
    /// Backup value holding the legacy mode effect (",6") that Attach copied into a composite
    /// MFX list it had to create, so Detach can tell that list apart from one somebody else made.
    /// </summary>
    internal const string SeededFromLegacyValue = "MfxSeededFromLegacy";

    private static readonly string[] BackedUpValues = { CompositeSfxKey, SfxModesKey, DisableSysFxKey, CompositeMfxKey, MfxModesKey };
    private static readonly string[] CompositeLists = { CompositeSfxKey, CompositeMfxKey, CompositeEfxKey };

    /// <summary>True when MicPad's CLSID is in any of the endpoint's composite effect lists.</summary>
    public static bool HasMicPad(RegistryKey? fx) =>
        CompositeLists.Any(k => ReadList(fx, k).Contains(Clsid, StringComparer.OrdinalIgnoreCase));

    public static void Attach(RegistryKey fx, RegistryKey backup, Action<string> log)
    {
        if (!HasMicPad(fx))
        {
            // MicPad is in none of the lists: a first install, or the driver rewrote FxProperties
            // since the last one (a driver update does that). Back up what is there now; an
            // older backup would bring back settings from before the driver update.
            if (backup.GetValue("Saved") != null)
                log("O MicPad não estava mais neste microfone: o backup é refeito com a configuração atual");
            backup.DeleteValue(SeededFromLegacyValue, throwOnMissingValue: false);
            foreach (var name in BackedUpValues)
            {
                SaveValue(fx, backup, name);
                log($"Backup de {name}");
            }
        }
        else
        {
            // Each value is saved the first time MicPad touches it (older versions saved
            // fewer values; those originals are kept).
            foreach (var name in BackedUpValues)
            {
                if (backup.GetValue(name) == null)
                {
                    SaveValue(fx, backup, name);
                    log($"Backup de {name}");
                }
            }
        }
        backup.SetValue("Saved", 1, RegistryValueKind.DWord);

        // Older versions installed MicPad as a stream effect: take it out of there.
        RemoveFromStreamEffects(fx, backup, log);

        var effects = ReadList(fx, CompositeMfxKey);
        if (effects.Count == 0 && fx.GetValue(LegacyMfxKey) is string legacy && legacy.Length > 0)
        {
            effects.Add(legacy); // keep the driver's own mode effect running
            backup.SetValue(SeededFromLegacyValue, legacy, RegistryValueKind.String);
        }
        if (!effects.Contains(Clsid, StringComparer.OrdinalIgnoreCase)) effects.Add(Clsid);
        fx.SetValue(CompositeMfxKey, effects.ToArray(), RegistryValueKind.MultiString);
        log($"Efeitos de modo: {string.Join(", ", effects)}");

        // The mode effects run for the processing modes listed here. Keep the driver's list
        // when there is one (it describes what its own effects support); otherwise declare
        // the default mode, which is what apps use unless they ask for something else.
        var modes = ReadList(fx, MfxModesKey);
        if (!modes.Contains(ModeDefault, StringComparer.OrdinalIgnoreCase))
        {
            modes.Insert(0, ModeDefault);
            fx.SetValue(MfxModesKey, modes.ToArray(), RegistryValueKind.MultiString);
        }
        log($"Modos: {string.Join(", ", modes)}");

        if (fx.GetValue(DisableSysFxKey) is int disabled && disabled == 1)
        {
            fx.SetValue(DisableSysFxKey, 0, RegistryValueKind.DWord);
            log("Efeitos de áudio do microfone reativados");
        }
    }

    /// <summary>Takes MicPad out of the endpoint; returns the mode effects that are left.</summary>
    public static List<string> Detach(RegistryKey fx, RegistryKey? backup, Action<string> log)
    {
        RemoveFromStreamEffects(fx, backup, log);

        // When the composite MFX list did not exist, Attach created it with the legacy mode
        // effect in front of MicPad. Older versions did not record that; the legacy value
        // still in FxProperties is the same thing.
        string? seed = backup?.GetValue(SeededFromLegacyValue) as string ?? fx.GetValue(LegacyMfxKey) as string;
        var effects = RemoveFromList(fx, backup, CompositeMfxKey, MfxModesKey, seed);
        RemoveFromList(fx, backup, CompositeEfxKey, null, null);

        if (backup?.GetValue(DisableSysFxKey) is int wasDisabled && wasDisabled == 1)
            fx.SetValue(DisableSysFxKey, 1, RegistryValueKind.DWord);
        return effects;
    }

    private static void RemoveFromStreamEffects(RegistryKey fx, RegistryKey? backup, Action<string> log)
    {
        if (!ReadList(fx, CompositeSfxKey).Contains(Clsid, StringComparer.OrdinalIgnoreCase)) return;
        var rest = RemoveFromList(fx, backup, CompositeSfxKey, SfxModesKey, null);
        log($"Tirado dos efeitos de stream; restantes: {string.Join(", ", rest)}");
    }

    /// <summary>
    /// Removes MicPad from an effect list. The list's mode key is rolled back only when the
    /// remaining effects are exactly the ones that were there before MicPad (e.g. Soundpad's
    /// or the driver's), so nobody else's setup breaks.
    /// </summary>
    private static List<string> RemoveFromList(RegistryKey fx, RegistryKey? backup, string listKey, string? modesKey, string? seed)
    {
        var all = ReadList(fx, listKey);
        var effects = all.Where(c => !c.Equals(Clsid, StringComparison.OrdinalIgnoreCase)).ToList();
        if (effects.Count == all.Count) return effects;

        bool listWasAbsent = backup == null || backup.GetValue(listKey) == null || IsAbsent(backup, listKey);
        // Only what Attach itself put in the list is left: the list goes back to not existing.
        bool onlySeed = listWasAbsent && !string.IsNullOrEmpty(seed) && effects.Count == 1 &&
                        effects[0].Equals(seed, StringComparison.OrdinalIgnoreCase);
        if (listWasAbsent && (effects.Count == 0 || onlySeed))
            fx.DeleteValue(listKey, throwOnMissingValue: false);
        else
            fx.SetValue(listKey, effects.ToArray(), RegistryValueKind.MultiString);

        if (backup != null && modesKey != null && backup.GetValue(modesKey) != null)
        {
            var before = ReadList(backup, listKey);
            bool sameAsBefore = before.Count == effects.Count &&
                                before.All(b => effects.Contains(b, StringComparer.OrdinalIgnoreCase));
            if (sameAsBefore || onlySeed) RestoreValue(fx, backup, modesKey);
        }
        return effects;
    }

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

    /// <summary>A REG_MULTI_SZ (or single REG_SZ) effect/mode list; empty when absent.</summary>
    public static List<string> ReadList(RegistryKey? key, string name) =>
        key?.GetValue(name) switch
        {
            string[] list => list.Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
            string single when single.Length > 0 && single != AbsentMarker => new List<string> { single },
            _ => new List<string>(),
        };
}
