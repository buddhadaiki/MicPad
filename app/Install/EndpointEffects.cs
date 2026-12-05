using Microsoft.Win32;

namespace MicPad.Install;

/// <summary>
/// Adds MicPad to, and removes it from, one capture endpoint's FxProperties. It works on keys
/// passed in (the real HKLM keys in the installer, a scratch tree under HKCU in the tests), so
/// these rules can be tested without administrator rights.
///   fx     = ...\MMDevices\Audio\Capture\{endpoint}\FxProperties (read + set values)
///   backup = HKLM\SOFTWARE\MicPad\Backup\{endpoint} (writable for Attach; may be null for Detach)
/// </summary>
public enum EffectPlacement
{
    /// <summary>MicPad is in none of the microphone's effect lists.</summary>
    None,

    /// <summary>
    /// Where earlier versions put it: a stream effect (SFX, never created on some setups) or a
    /// mode effect (MFX, 1.0.x). Windows creates neither for RAW streams, and that is how
    /// Chromium (browsers, Electron apps) opens the microphone: those programs never got the
    /// sounds. Also MicPad in more than one list, which would add the sounds twice. Installing
    /// again moves it.
    /// </summary>
    Old,

    /// <summary>An endpoint effect (EFX): one instance for every stream of the microphone, RAW included.</summary>
    Endpoint,
}

public static class EndpointEffects
{
    public const string Clsid = ApoInstaller.Clsid;

    public const string CompositeSfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},13";
    public const string CompositeMfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},14";
    public const string CompositeEfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},15";
    public const string LegacySfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},5";
    public const string LegacyMfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},6";
    public const string LegacyEfxKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7";
    public const string SfxModesKey = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},5";
    public const string MfxModesKey = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},6";
    public const string EfxModesKey = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},7";
    public const string DisableSysFxKey = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";
    public const string ModeDefault = "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}";
    public const string ModeRaw = "{9E90EA20-B493-4FD1-A1A8-7E1361A956CF}";

    internal const string AbsentMarker = "<absent>";

    /// <summary>
    /// Backup value holding the legacy mode effect (",6") that the mode-effect versions (1.0.x)
    /// copied into a composite MFX list they had to create, so that list can be told apart from
    /// one somebody else made.
    /// </summary>
    internal const string MfxSeededFromLegacyValue = "MfxSeededFromLegacy";

    /// <summary>The same for the endpoint-effect list: the legacy endpoint effect (",7") Attach copied into it.</summary>
    internal const string EfxSeededFromLegacyValue = "EfxSeededFromLegacy";

    private static readonly string[] BackedUpValues =
        { CompositeSfxKey, SfxModesKey, DisableSysFxKey, CompositeMfxKey, MfxModesKey, CompositeEfxKey };
    private static readonly string[] CompositeLists = { CompositeSfxKey, CompositeMfxKey, CompositeEfxKey };

    /// <summary>True when MicPad's CLSID is in any of the endpoint's composite effect lists.</summary>
    public static bool HasMicPad(RegistryKey? fx) => CompositeLists.Any(k => IsIn(fx, k));

    private static bool IsIn(RegistryKey? fx, string listKey) =>
        ReadList(fx, listKey).Contains(Clsid, StringComparer.OrdinalIgnoreCase);

    /// <summary>Where MicPad sits among the endpoint's effects; see <see cref="EffectPlacement"/>.</summary>
    public static EffectPlacement Placement(RegistryKey? fx) =>
        !HasMicPad(fx) ? EffectPlacement.None
        : IsIn(fx, CompositeEfxKey) && !IsIn(fx, CompositeMfxKey) && !IsIn(fx, CompositeSfxKey) ? EffectPlacement.Endpoint
        : EffectPlacement.Old;

    /// <summary>
    /// Makes MicPad an endpoint effect of the microphone, and only that: it is taken out of the
    /// stream and mode effects, where earlier versions put it (see <see cref="EffectPlacement"/>).
    /// No mode list is written: an endpoint effect runs below the point where Windows splits the
    /// microphone into processing modes, so it is in every stream, RAW included.
    /// </summary>
    public static void Attach(RegistryKey fx, RegistryKey backup, Action<string> log)
    {
        if (!HasMicPad(fx))
        {
            // MicPad is in none of the lists: a first install, or the driver rewrote FxProperties
            // since the last one (a driver update does that). Back up what is there now; an
            // older backup would bring back settings from before the driver update.
            if (backup.GetValue("Saved") != null)
                log("O MicPad não estava mais neste microfone: o backup é refeito com a configuração atual");
            backup.DeleteValue(MfxSeededFromLegacyValue, throwOnMissingValue: false);
            backup.DeleteValue(EfxSeededFromLegacyValue, throwOnMissingValue: false);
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

        // Older versions installed MicPad as a stream effect, then as a mode effect: take it out
        // of both. Left in two lists it would add the sounds twice.
        RemoveFromStreamEffects(fx, backup, log);
        RemoveFromModeEffects(fx, backup, log);
        backup.DeleteValue(MfxSeededFromLegacyValue, throwOnMissingValue: false);

        var effects = ReadList(fx, CompositeEfxKey);
        if (effects.Count == 0 && fx.GetValue(LegacyEfxKey) is string legacy && legacy.Length > 0)
        {
            effects.Add(legacy); // keep the driver's own endpoint effect running
            backup.SetValue(EfxSeededFromLegacyValue, legacy, RegistryValueKind.String);
        }
        if (!effects.Contains(Clsid, StringComparer.OrdinalIgnoreCase)) effects.Add(Clsid);
        fx.SetValue(CompositeEfxKey, effects.ToArray(), RegistryValueKind.MultiString);
        log($"Efeitos de endpoint: {string.Join(", ", effects)}");

        if (fx.GetValue(DisableSysFxKey) is int disabled && disabled == 1)
        {
            fx.SetValue(DisableSysFxKey, 0, RegistryValueKind.DWord);
            log("Efeitos de áudio do microfone reativados");
        }
    }

    /// <summary>Takes MicPad out of the endpoint; returns the endpoint effects that are left.</summary>
    public static List<string> Detach(RegistryKey fx, RegistryKey? backup, Action<string> log)
    {
        // A microphone MicPad is no longer on (the driver rewrote FxProperties) is not this
        // install's to restore: the backup describes the settings from before that.
        bool wasOnMic = HasMicPad(fx);
        RemoveFromStreamEffects(fx, backup, log);
        RemoveFromModeEffects(fx, backup, log);
        var effects = RemoveFromList(fx, backup, CompositeEfxKey, null, backup?.GetValue(EfxSeededFromLegacyValue) as string);

        // The effects were off before the install and Attach turned them on: off again, unless
        // somebody changed the value since (it is no longer the 0 Attach wrote).
        if (wasOnMic && backup?.GetValue(DisableSysFxKey) is int wasDisabled && wasDisabled == 1 &&
            fx.GetValue(DisableSysFxKey) is int now && now == 0)
        {
            fx.SetValue(DisableSysFxKey, 1, RegistryValueKind.DWord);
            log("Efeitos de áudio do microfone desativados de novo, como estavam antes da instalação");
        }
        return effects;
    }

    private static void RemoveFromStreamEffects(RegistryKey fx, RegistryKey? backup, Action<string> log)
    {
        if (!IsIn(fx, CompositeSfxKey)) return;
        var rest = RemoveFromList(fx, backup, CompositeSfxKey, SfxModesKey, null);
        log($"Tirado dos efeitos de stream; restantes: {string.Join(", ", rest)}");
    }

    private static void RemoveFromModeEffects(RegistryKey fx, RegistryKey? backup, Action<string> log)
    {
        if (!IsIn(fx, CompositeMfxKey)) return;
        // When the composite MFX list did not exist, the mode-effect versions created it with
        // the legacy mode effect in front of MicPad. The first of them did not record that; the
        // legacy value still in FxProperties is the same thing.
        string? seed = backup?.GetValue(MfxSeededFromLegacyValue) as string ?? fx.GetValue(LegacyMfxKey) as string;
        var rest = RemoveFromList(fx, backup, CompositeMfxKey, MfxModesKey, seed);
        log($"Tirado dos efeitos de modo; restantes: {string.Join(", ", rest)}");
    }

    /// <summary>
    /// Removes MicPad from an effect list. The list's mode key is rolled back only when the
    /// remaining effects are exactly the ones that were there before MicPad (e.g. Soundpad's
    /// or the driver's) and the mode list still is what the install left, so nobody else's
    /// setup breaks.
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
            if ((sameAsBefore || onlySeed) && ModesAreAsInstalled(fx, backup, modesKey)) RestoreValue(fx, backup, modesKey);
        }
        return effects;
    }

    /// <summary>
    /// True when the mode list is what the versions that wrote one left there: the list from
    /// before the install, with the default mode put in front when it was missing. A list
    /// somebody changed since then (a mode added by a driver update or another program) is theirs.
    /// </summary>
    private static bool ModesAreAsInstalled(RegistryKey fx, RegistryKey backup, string modesKey)
    {
        var installed = ReadList(backup, modesKey);
        if (!installed.Contains(ModeDefault, StringComparer.OrdinalIgnoreCase)) installed.Insert(0, ModeDefault);
        return ReadList(fx, modesKey).SequenceEqual(installed, StringComparer.OrdinalIgnoreCase);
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

    // ---- Windows effects pack -----------------------------------------------------------

    /// <summary>
    /// Windows' "Audio enhancements" choice for an endpoint (Settings > System > Sound > device
    /// properties), a GUID string in the endpoint's Properties key. An effects pack such as
    /// Voice Clarity is registered under MMDevices\EffectsPacks; "Device Default Effects" writes
    /// an id that names no pack.
    /// </summary>
    public const string EffectsPackKey = "{c876062a-a276-4ed6-b15b-3962e69007f8},2";

    /// <summary>In EffectsPacks\{pack}: the instance id of the pack's software device.</summary>
    public const string PackDeviceKey = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},27";

    private const int MaxPackNameLength = 40;

    /// <summary>
    /// The effects pack Windows runs on this endpoint instead of the device's effect lists, as
    /// the name of its key under <paramref name="packs"/>; null when the device's own effects
    /// are in use. With a pack selected audiodg creates only the pack's effect and never reads
    /// FxProperties: MicPad stays attached and registered, and is silently left out.
    ///   properties = ...\MMDevices\Audio\Capture\{endpoint}\Properties
    ///   packs      = ...\MMDevices\EffectsPacks
    /// </summary>
    public static string? SelectedEffectsPack(RegistryKey? properties, RegistryKey? packs)
    {
        if (packs == null || properties?.GetValue(EffectsPackKey) is not string id || !Guid.TryParseExact(id, "B", out _))
            return null;
        return packs.GetSubKeyNames().FirstOrDefault(name => name.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The pack's display name ("Voice Clarity"), read from its software device under
    /// <paramref name="deviceEnum"/> (HKLM\SYSTEM\CurrentControlSet\Enum); null when unknown.
    /// </summary>
    public static string? EffectsPackName(RegistryKey? packs, string pack, RegistryKey? deviceEnum)
    {
        using var key = packs?.OpenSubKey(pack);
        if (key?.GetValue(PackDeviceKey) is not string instance || instance.Length == 0) return null;
        using var device = deviceEnum?.OpenSubKey(instance);
        foreach (var value in new[] { "FriendlyName", "DeviceDesc" })
        {
            if (device?.GetValue(value) is not string text) continue;
            // "@oem65.inf,%apo.componentdesc%;Voice Clarity": the text after the last ';'.
            string name = text[(text.LastIndexOf(';') + 1)..].Trim();
            if (name.Length == 0 || name.StartsWith('@')) continue;
            return name.Length > MaxPackNameLength ? name[..MaxPackNameLength] : name;
        }
        return null;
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
