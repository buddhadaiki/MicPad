using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using MicPad.Audio;
using MicPad.Install;
using MicPad.Models;
using NAudio.CoreAudioApi;

namespace MicPad.ViewModels;

public enum StatusKind
{
    Active,
    Idle,
    Problem,
}

/// <summary>What the status bar's action button does.</summary>
/// <summary>The status bar for one state; <see cref="NeedsInstall"/> shows the action button.</summary>
internal readonly record struct StatusView(StatusKind Kind, string Text, string? Button = null, StatusAction? ButtonAction = null)
{
    public bool NeedsInstall => ButtonAction != null;
    public StatusAction Action => ButtonAction ?? StatusAction.Install;
}

public enum StatusAction
{
    /// <summary>"--install" on the selected microphone (also what "Corrigir" runs, and "Atualizar efeito" for an old placement).</summary>
    Install,
    /// <summary>"--update": swaps the registered effect DLL.</summary>
    Update,
    /// <summary>Opens the microphone's page in Windows Settings; nothing is changed for the user.</summary>
    SoundSettings,
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AudioEngine _engine = new();
    private readonly LibraryData _data;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _progressTimer;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _micReloadTimer;
    private readonly Dictionary<string, SoundViewModel> _soundsById = new();
    private readonly HashSet<SoundViewModel> _playing = new();
    private readonly HashSet<SoundViewModel> _nowPlaying = new();
    private int _idleTicks;
    private int _pendingLoads;
    private int _playRequest;
    private int _importsRunning;
    private bool _dirty;
    private bool _minimized;
    private bool _disposed;

    private FolderViewModel? _selectedFolder;
    private MicDevice? _selectedMic;
    private double _micVolume;
    private double _phoneVolume;
    private double _monitorVolume;
    private bool _monitorEnabled;
    private string _statusText = "";
    private StatusKind _statusKind = StatusKind.Idle;
    private bool _needsInstall;
    private string _installButtonText = "Instalar no microfone";
    private StatusAction _statusAction; // What the status bar's action button does when it shows.
    private bool _canRemoveEffect;
    private bool _busy;
    private string _busyText = "";
    private string? _toast;
    private string? _monitorHint;
    private string? _stickyToast;

    public MainViewModel()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _data = LibraryStore.Load(out string? loadNotice);
        Folders = new ObservableCollection<FolderViewModel>(_data.Folders.Select(f => new FolderViewModel(f)));
        foreach (var f in Folders)
        foreach (var s in f.Sounds)
            _soundsById[s.Id] = s;
        _selectedFolder = Folders.FirstOrDefault(f => f.Entry.Id == _data.SelectedFolderId) ?? Folders.FirstOrDefault();

        _micVolume = _data.MicVolume * 100;
        _phoneVolume = _data.PhoneVolume * 100;
        _monitorVolume = _data.MonitorVolume * 100;
        _engine.MicGain = (float)_data.MicVolume;
        _engine.PhoneGain = (float)_data.PhoneVolume;
        _engine.MonitorGain = (float)_data.MonitorVolume;
        _saveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) => SaveNow(), _dispatcher);
        _saveTimer.Stop();
        _toastTimer = new DispatcherTimer(TimeSpan.FromSeconds(7), DispatcherPriority.Background, (_, _) => DismissToast(), _dispatcher);
        _toastTimer.Stop();
        // Plugging in a headset fires 2-4 device notifications in a row: reload the list once.
        _micReloadTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => OnMicDevicesSettled(), _dispatcher);
        _micReloadTimer.Stop();
        // Progress only runs while something plays or loads; status pauses while minimized.
        _progressTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) => OnProgressTick(), _dispatcher);
        _progressTimer.Stop();
        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => RefreshStatus(), _dispatcher);
        _statusTimer.Stop();

        _engine.Error += message => _dispatcher.BeginInvoke(() => ShowToast(message));
        _engine.CaptureDevicesChanged += () => _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _micReloadTimer.Stop();
            _micReloadTimer.Start();
        });

        ReloadMicDevices();
        _engine.Start();
        _monitorEnabled = _data.MonitorEnabled;
        if (_monitorEnabled) ApplyMonitor();

        RefreshStatus();
        _statusTimer.Start();
        // Stays until closed: the user has to see where the damaged library went.
        if (loadNotice != null) ShowToast(loadNotice, sticky: true);
        _ = StartupAsync();
    }

    private async Task StartupAsync()
    {
        // Two independent steps: a failure in the copy must not leave every sound without its
        // duration and its "file not found" mark (and nobody awaits this task to report it).
        try
        {
            await CopyOldSoundsIntoLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Não consegui copiar os sons antigos para a biblioteca: {ex.Message}");
        }
        try
        {
            await ProbeAllAsync(_soundsById.Values.ToList());
        }
        catch (Exception ex)
        {
            ShowToast($"Não consegui conferir os arquivos dos sons: {ex.Message}");
        }
    }

    /// <summary>Sounds added by older versions point at the original files; copy them in once.</summary>
    private async Task CopyOldSoundsIntoLibraryAsync()
    {
        var pending = _soundsById.Values
            .Where(s => !SoundStorage.IsInLibrary(s.Path) && File.Exists(s.Path))
            .ToList();
        if (pending.Count == 0) return;
        var copies = await Task.Run(() => pending.Select(s => (Sound: s, Copy: TryImport(s.Path, out _))).ToList());
        using var release = new ReleaseClaims(copies.Select(c => c.Copy));
        int copied = 0;
        foreach (var (sound, copy) in copies)
        {
            if (copy == null) continue;
            sound.Relocate(copy, sound.Path);
            copied++;
        }
        if (copied == 0) return;
        ScheduleSave();
        ShowToast(copied == 1
            ? "1 som foi copiado para a biblioteca do MicPad. O arquivo original já pode ser apagado."
            : $"{copied} sons foram copiados para a biblioteca do MicPad. Os arquivos originais já podem ser apagados.");
    }

    // ---- Bindable state --------------------------------------------------------------

    public ObservableCollection<FolderViewModel> Folders { get; }
    public ObservableCollection<MicDevice> MicDevices { get; } = new();

    public FolderViewModel? SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            if (!Set(ref _selectedFolder, value)) return;
            _data.SelectedFolderId = value?.Entry.Id;
            ScheduleSave();
        }
    }

    public MicDevice? SelectedMic
    {
        get => _selectedMic;
        set
        {
            if (value == null || !Set(ref _selectedMic, value)) return;
            _data.MicDeviceId = value.Id;
            ScheduleSave();
            if (_monitorEnabled) ApplyMonitor();
            RefreshStatus();
        }
    }

    public double MicVolume
    {
        get => _micVolume;
        set
        {
            if (!Set(ref _micVolume, value)) return;
            _engine.MicGain = (float)(value / 100);
            _data.MicVolume = value / 100;
            ScheduleSave();
        }
    }

    public double PhoneVolume
    {
        get => _phoneVolume;
        set
        {
            if (!Set(ref _phoneVolume, value)) return;
            _engine.PhoneGain = (float)(value / 100);
            _data.PhoneVolume = value / 100;
            ScheduleSave();
        }
    }

    public double MonitorVolume
    {
        get => _monitorVolume;
        set
        {
            if (!Set(ref _monitorVolume, value)) return;
            _engine.MonitorGain = (float)(value / 100);
            _data.MonitorVolume = value / 100;
            ScheduleSave();
        }
    }

    public bool MonitorEnabled
    {
        get => _monitorEnabled;
        set
        {
            if (!Set(ref _monitorEnabled, value)) return;
            _data.MonitorEnabled = value;
            ApplyMonitor();
            ScheduleSave();
            RefreshStatus();
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public StatusKind StatusKind { get => _statusKind; private set => Set(ref _statusKind, value); }
    public bool NeedsInstall { get => _needsInstall; private set => Set(ref _needsInstall, value); }
    public bool CanRemoveEffect { get => _canRemoveEffect; private set => Set(ref _canRemoveEffect, value); }
    public string InstallButtonText { get => _installButtonText; private set => Set(ref _installButtonText, value); }
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }

    private bool _isAnythingPlaying;

    /// <summary>A sound is playing or loading: "Parar tudo" lights up.</summary>
    public bool IsAnythingPlaying { get => _isAnythingPlaying; private set => Set(ref _isAnythingPlaying, value); }
    public string BusyText { get => _busyText; private set => Set(ref _busyText, value); }
    public string? MonitorHint { get => _monitorHint; private set => Set(ref _monitorHint, value); }

    public string? Toast
    {
        get => _toast;
        private set => Set(ref _toast, value);
    }

    // ---- Playback --------------------------------------------------------------------

    public async void Toggle(SoundViewModel sound)
    {
        if (!File.Exists(sound.Path))
        {
            sound.Exists = false;
            ShowToast($"Arquivo não encontrado: {sound.Path}");
            return;
        }
        sound.Exists = true;
        if (sound.IsPlaying || sound.IsLoading)
        {
            _engine.Stop(sound.Id);
            sound.IsLoading = false;
            return;
        }
        foreach (var s in _soundsById.Values) s.IsLoading = false;
        // A newer click on the same sound may still be loading when this one finishes:
        // only the latest request of a sound turns its "carregando…" off.
        int request = ++_playRequest;
        sound.LoadRequest = request;
        sound.IsLoading = true;
        _pendingLoads++;
        IsAnythingPlaying = true;
        StartProgressTimer();
        try
        {
            await _engine.PlayAsync(sound.Id, sound.Path);
        }
        finally
        {
            _pendingLoads--;
            if (sound.LoadRequest == request) sound.IsLoading = false;
            StartProgressTimer();
        }
    }

    public void StopAll()
    {
        _engine.StopAll();
        foreach (var s in _soundsById.Values) s.IsLoading = false;
    }

    private void StartProgressTimer()
    {
        if (_disposed) return;
        _idleTicks = 0;
        if (!_progressTimer.IsEnabled) _progressTimer.Start();
    }

    private void OnProgressTick()
    {
        var playing = _engine.GetPlaying();
        _nowPlaying.Clear();
        foreach (var (key, progress) in playing)
        {
            if (!_soundsById.TryGetValue(key, out var vm)) continue;
            _nowPlaying.Add(vm);
            vm.IsPlaying = true;
            vm.Progress = progress;
        }
        foreach (var vm in _playing)
        {
            if (_nowPlaying.Contains(vm)) continue;
            vm.IsPlaying = false;
            vm.Progress = 0;
        }
        _playing.Clear();
        _playing.UnionWith(_nowPlaying);
        IsAnythingPlaying = _playing.Count > 0 || _pendingLoads > 0;
        foreach (var folder in Folders)
            folder.HasPlaying = _playing.Count > 0 && folder.Sounds.Any(s => _playing.Contains(s));

        // Nothing audible and nothing loading: keep going a few more ticks so the engine
        // drops the voices that are still fading out, then stop until the next click.
        if (_playing.Count > 0 || _pendingLoads > 0)
            _idleTicks = 0;
        else if (++_idleTicks >= 10)
            _progressTimer.Stop();
    }

    // ---- Library editing ---------------------------------------------------------------

    /// <summary>Copies the files into the library (%APPDATA%\MicPad\sons) and adds them to a folder.</summary>
    public async void AddFiles(IEnumerable<string> paths, FolderViewModel? target = null)
    {
        _importsRunning++;
        try
        {
            var input = paths.ToList();
            target ??= SelectedFolder;
            // Snapshot of what the destination already has, taken here on the UI thread; the
            // folder scan and the duplicate check run in the background against it.
            var known = KnownPaths(target);
            var (fresh, skipped) = await Task.Run(() => CollectNewFiles(input, known));
            if (skipped > 0)
                ShowToast(skipped == 1 ? "1 arquivo ignorado: não é um formato de áudio suportado."
                    : $"{skipped} arquivos ignorados: não são formatos de áudio suportados.");
            if (fresh.Count == 0) return;
            if (fresh.Count > 5) ShowToast($"Copiando {fresh.Count} sons para a biblioteca…");

            // A file that does not open as audio is refused here, instead of becoming a button
            // that never plays.
            var copies = await Task.Run(() => fresh.Select(f =>
                ClipDecoder.CanOpen(f, out var why)
                    ? (Source: f, Copy: TryImport(f, out var err), Error: err)
                    : (Source: f, Copy: (string?)null, Error: $"não abre como áudio ({why})")).ToList());

            var added = new List<SoundViewModel>();
            var failed = new List<string>();
            HashSet<string>? inTarget = null;
            // Import claimed each copy against the background recycling; the claim ends once the
            // copy is in the library (or was not wanted after all).
            using var release = new ReleaseClaims(copies.Select(c => c.Copy));
            foreach (var (source, copy, error) in copies)
            {
                if (copy == null)
                {
                    failed.Add($"{Path.GetFileName(source)}: {error}");
                    continue;
                }
                // Only now, with something to add, pick (or create) the destination folder.
                if (inTarget == null)
                {
                    if (target == null || !Folders.Contains(target)) target = SelectedFolder ?? CreateFolder("Sons");
                    inTarget = KnownPaths(target);
                }
                if (inTarget.Contains(source) || inTarget.Contains(copy)) continue;
                inTarget.Add(source);
                inTarget.Add(copy);
                var entry = new SoundEntry { Name = Path.GetFileNameWithoutExtension(source), Path = copy, SourcePath = source };
                target!.Entry.Sounds.Add(entry);
                var vm = new SoundViewModel(entry);
                target.Sounds.Add(vm);
                _soundsById[vm.Id] = vm;
                added.Add(vm);
            }
            if (failed.Count > 0)
                ShowToast(failed.Count == 1 ? $"Não consegui adicionar {failed[0]}"
                    : $"Não consegui adicionar {failed.Count} arquivos (ex.: {failed[0]})");
            else if (fresh.Count > 5)
                DismissToast();
            if (added.Count > 0)
            {
                SelectedFolder = target;
                ScheduleSave();
                _ = ProbeAllAsync(added);
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Não consegui adicionar os sons: {ex.Message}");
        }
        finally
        {
            _importsRunning--;
        }
    }

    /// <summary>True while files are still being copied into the library.</summary>
    public bool IsImporting => _importsRunning > 0;

    private static HashSet<string> KnownPaths(FolderViewModel? folder)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (folder == null) return known;
        foreach (var s in folder.Sounds)
        {
            known.Add(s.Path);
            if (s.Entry.SourcePath != null) known.Add(s.Entry.SourcePath);
        }
        return known;
    }

    /// <summary>Runs in the background: expands folders, normalizes paths and drops repeats.</summary>
    private static (List<string> Fresh, int Skipped) CollectNewFiles(List<string> paths, HashSet<string> known)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fresh = new List<string>();
        int skipped = 0;

        void Consider(string file)
        {
            string full = Path.GetFullPath(file);
            if (!known.Contains(full) && seen.Add(full)) fresh.Add(full);
        }

        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                    if (ClipDecoder.IsSupported(file)) Consider(file);
            }
            else if (ClipDecoder.IsSupported(path))
            {
                Consider(path);
            }
            else
            {
                skipped++;
            }
        }
        return (fresh, skipped);
    }

    private static string? TryImport(string path, out string? error)
    {
        try
        {
            error = null;
            return SoundStorage.Import(path);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>Releases, at the end of a using block, the claims of the copies an import returned.</summary>
    private readonly struct ReleaseClaims : IDisposable
    {
        private readonly List<string> _paths;
        public ReleaseClaims(IEnumerable<string?> paths) => _paths = paths.OfType<string>().ToList();
        public void Dispose() => _paths.ForEach(SoundStorage.Release);
    }

    /// <summary>Sends library copies that no other sound uses to the Recycle Bin.</summary>
    private void RecycleUnused(IEnumerable<string> paths)
    {
        var inUse = new HashSet<string>(_soundsById.Values.Select(s => s.Path), StringComparer.OrdinalIgnoreCase);
        var orphans = paths.Where(p => !inUse.Contains(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (orphans.Count > 0) _ = Task.Run(() => orphans.ForEach(p => SoundStorage.Recycle(p, StillUsed)));
    }

    /// <summary>
    /// Asked by the background recycling right before each copy goes: the list above is from
    /// when the folder was deleted, and the same file may have been added again since.
    /// </summary>
    private bool StillUsed(string path)
    {
        try
        {
            return _dispatcher.Invoke(() => _soundsById.Values.Any(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase)));
        }
        catch
        {
            return true; // the window is gone: keep the copy, a stray file is harmless
        }
    }

    public FolderViewModel CreateFolder(string name)
    {
        var entry = new FolderEntry { Name = name };
        _data.Folders.Add(entry);
        var vm = new FolderViewModel(entry);
        Folders.Add(vm);
        SelectedFolder = vm;
        ScheduleSave();
        return vm;
    }

    public void RenameFolder(FolderViewModel folder, string name)
    {
        folder.Name = name;
        ScheduleSave();
    }

    public void DeleteFolder(FolderViewModel folder)
    {
        foreach (var s in folder.Sounds)
        {
            _engine.Stop(s.Id);
            _soundsById.Remove(s.Id);
        }
        RecycleUnused(folder.Sounds.Select(s => s.Path));
        int index = Folders.IndexOf(folder);
        _data.Folders.Remove(folder.Entry);
        Folders.Remove(folder);
        if (SelectedFolder == folder || SelectedFolder == null)
            SelectedFolder = Folders.Count == 0 ? null : Folders[Math.Clamp(index, 0, Folders.Count - 1)];
        ScheduleSave();
    }

    public void MoveFolder(FolderViewModel folder, int newIndex)
    {
        int old = Folders.IndexOf(folder);
        if (old < 0 || newIndex == old) return;
        newIndex = Math.Clamp(newIndex, 0, Folders.Count - 1);
        Folders.Move(old, newIndex);
        _data.Folders.Remove(folder.Entry);
        _data.Folders.Insert(newIndex, folder.Entry);
        ScheduleSave();
    }

    public void RenameSound(SoundViewModel sound, string name)
    {
        sound.Name = name;
        ScheduleSave();
    }

    public void RemoveSound(SoundViewModel sound)
    {
        _engine.Stop(sound.Id);
        foreach (var f in Folders)
        {
            if (!f.Sounds.Remove(sound)) continue;
            f.Entry.Sounds.Remove(sound.Entry);
        }
        _soundsById.Remove(sound.Id);
        RecycleUnused(new[] { sound.Path });
        ScheduleSave();
    }

    public void MoveSound(SoundViewModel sound, FolderViewModel to)
    {
        var from = Folders.FirstOrDefault(f => f.Sounds.Contains(sound));
        if (from == null || from == to) return;
        from.Sounds.Remove(sound);
        from.Entry.Sounds.Remove(sound.Entry);
        to.Sounds.Add(sound);
        to.Entry.Sounds.Add(sound.Entry);
        ScheduleSave();
    }

    public void MoveSoundWithin(SoundViewModel sound, int newIndex)
    {
        var folder = Folders.FirstOrDefault(f => f.Sounds.Contains(sound));
        if (folder == null) return;
        int old = folder.Sounds.IndexOf(sound);
        newIndex = Math.Clamp(newIndex, 0, folder.Sounds.Count - 1);
        if (old == newIndex) return;
        folder.Sounds.Move(old, newIndex);
        folder.Entry.Sounds.RemoveAt(old);
        folder.Entry.Sounds.Insert(newIndex, sound.Entry);
        ScheduleSave();
    }

    private async Task ProbeAllAsync(IReadOnlyList<SoundViewModel> sounds)
    {
        foreach (var s in sounds)
        {
            bool exists = File.Exists(s.Path);
            TimeSpan? duration = exists ? await _engine.ProbeDurationAsync(s.Path) : null;
            s.Exists = exists;
            s.Duration = duration;
        }
    }

    // ---- Microphone / installation -------------------------------------------------------

    public void ReloadMicDevices()
    {
        // The microphone the user picked (saved) wins; if it is unplugged right now another
        // one is shown, and the saved choice comes back when the device returns.
        string? keep = _data.MicDeviceId ?? _selectedMic?.Id;
        var list = new List<MicDevice>();
        string? defaultId = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                defaultId = def.ID;
            }
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                string name = d.FriendlyName;
                bool isVirtual = name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
                                 name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) ||
                                 name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
                list.Add(new MicDevice(d.ID, name, isVirtual, d.ID == defaultId));
                d.Dispose();
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Não consegui listar os microfones: {ex.Message}");
        }

        MicDevices.Clear();
        foreach (var d in list) MicDevices.Add(d);
        var pick = list.FirstOrDefault(d => d.Id == keep)
                   ?? list.FirstOrDefault(d => d.Id == defaultId && !d.IsVirtual)
                   ?? list.FirstOrDefault(d => !d.IsVirtual)
                   ?? list.FirstOrDefault();
        _selectedMic = pick;
        OnPropertyChanged(nameof(SelectedMic));
        if (pick != null && _data.MicDeviceId == null)
        {
            _data.MicDeviceId = pick.Id;
            ScheduleSave();
        }
        // Always, not only when the shown microphone changed: SetMonitor does nothing when the
        // capture already is what it should be, and reopens one that failed when the device
        // went away and came back.
        if (_monitorEnabled) ApplyMonitor();
    }

    /// <summary>
    /// The microphone "Ouvir meu mic" may play: the one the user chose, only while it is
    /// connected. The stand-in shown while it is gone is not played (a virtual cable, a webcam,
    /// the laptop mic sounding the room in the speakers); the monitor waits, switched on, for
    /// the chosen one to come back.
    /// </summary>
    private string? MonitorMicId =>
        _selectedMic != null && _selectedMic.Id == _data.MicDeviceId ? _selectedMic.Id : null;

    private bool ChosenMicMissing => _monitorEnabled && _data.MicDeviceId != null && MonitorMicId == null;

    private void ApplyMonitor() => _engine.SetMonitor(_monitorEnabled && MonitorMicId != null, MonitorMicId);

    private void OnMicDevicesSettled()
    {
        _micReloadTimer.Stop();
        if (_disposed) return;
        ReloadMicDevices();
        RefreshStatus();
    }

    /// <summary>The window reports when it is minimized: the status check pauses meanwhile.</summary>
    public void SetMinimized(bool minimized)
    {
        if (_disposed || minimized == _minimized) return;
        _minimized = minimized;
        if (minimized)
        {
            _statusTimer.Stop();
        }
        else
        {
            RefreshStatus();
            _statusTimer.Start();
        }
    }

    public void RefreshStatus()
    {
        try
        {
            RefreshStatusCore();
        }
        catch (Exception ex)
        {
            Show(StatusKind.Problem, $"Não consegui verificar o efeito: {ex.Message}", needsInstall: false);
        }
    }

    /// <summary>
    /// Whether this app's sounds really are in the microphone (and so in what "Ouvir meu mic"
    /// captures, which mutes the headphone copy): the registry must be right, this app must
    /// hold the ring, and an instance of the effect must be processing. A registry that looks
    /// right is not enough: Windows may still not create the effect.
    /// </summary>
    internal static (bool OnMic, bool InRaw) EffectReach(ApoInstallInfo info, MicLinkStatus link)
    {
        bool onMic = info.Ready && link.Connected && !link.OtherWriter && link.Listeners > 0;
        return (onMic, onMic && !info.OldPlacement);
    }

    private void RefreshStatusCore()
    {
        var info = ApoInstaller.GetInfo(_selectedMic?.Id);
        var link = _engine.LinkStatus;
        var reach = EffectReach(info, link);
        _engine.ApoOnMonitoredMic = reach.OnMic;
        _engine.ApoInRawStreams = reach.InRaw;
        CanRemoveEffect = info.CanUninstall;

        var status = StatusFor(_selectedMic != null, info, link);
        StatusKind = status.Kind;
        StatusText = status.Text;
        NeedsInstall = status.NeedsInstall;
        _statusAction = status.Action;
        if (status.Button != null) InstallButtonText = status.Button;

        bool windowsListen = _selectedMic != null && ApoInstaller.IsListenEnabled(_selectedMic.Id);
        bool packInUse = status.Action == StatusAction.SoundSettings;
        MonitorHint = ChosenMicMissing
                ? "O microfone que você escolheu não está conectado. “Ouvir meu mic” volta sozinho quando ele voltar " +
                  "(não toco outro microfone no seu fone)."
            : packInUse
                ? $"Com {(info.EffectsPack!.Length > 0 ? $"“{info.EffectsPack}”" : "um pacote de efeitos")} em “Aprimoramentos de áudio”, " +
                  "o Windows deixa o MicPad de fora deste microfone. Nas configurações do microfone, troque para “Efeitos Padrão do Dispositivo”."
            : link.OtherWriter && info.Ready
                ? "Só um MicPad por vez envia sons ao microfone, e há outro aberto em outra sessão do Windows (outro usuário deste PC). " +
                  "Feche o outro para usar este."
            : _monitorEnabled && _engine.MonitorError is { } error ? $"Não consegui ouvir este microfone: {error}"
            : _selectedMic != null && info is { Ready: true, OldPlacement: true }
                ? "Nesta instalação, navegadores (WhatsApp Web, Meet, Discord no navegador) e outros programas que abrem o microfone " +
                  "em modo raw não recebem os sons. Clique em “Atualizar efeito” para o MicPad entrar neles também."
            : _engine.MonitorCarriesSounds ? "Com “Ouvir meu mic” ligado, os sons chegam ao seu fone pelo próprio microfone, " +
                                             "do jeito que os outros ouvem: o volume “No fone” não vale para eles."
            : windowsListen ? "O Windows já repete este microfone no seu fone (opção “Escutar este dispositivo”). " +
                              "Se ouvir sua voz ou os sons duas vezes, desligue essa opção nas configurações de som e use “Ouvir meu mic”."
            : null;
    }

    private void Show(StatusKind kind, string text, bool needsInstall, string? buttonText = null,
        StatusAction action = StatusAction.Install)
    {
        StatusKind = kind;
        StatusText = text;
        NeedsInstall = needsInstall;
        _statusAction = action;
        if (buttonText != null) InstallButtonText = buttonText;
    }

    /// <summary>
    /// The status bar for a state: dot, text, and the action button (shown when
    /// <see cref="StatusView.NeedsInstall"/>). The status area shows ~60 characters at the
    /// default window width.
    /// </summary>
    internal static StatusView StatusFor(bool hasMic, ApoInstallInfo info, MicLinkStatus link)
    {
        if (!hasMic) return new(StatusKind.Problem, "Nenhum microfone encontrado");
        if (!info.Registered || !info.AttachedToMic)
            return new(StatusKind.Problem, "Efeito não instalado neste microfone", "Instalar no microfone", StatusAction.Install);
        if (info.EffectsDisabled)
            return new(StatusKind.Problem, "Efeitos de áudio desativados neste microfone", "Corrigir", StatusAction.Install);
        // Everything is installed, but Windows runs its effects pack in place of the
        // microphone's own effects. Only the user changes that, in Settings.
        if (info.EffectsPack != null)
            return new(StatusKind.Problem,
                info.EffectsPack.Length > 0 ? $"Efeito parado: o Windows está usando “{info.EffectsPack}”"
                    : "Efeito parado: o Windows está usando outros efeitos",
                "Abrir configurações", StatusAction.SoundSettings);
        // One ring for the whole machine, one writer: a MicPad in another Windows session
        // (fast user switching) has it, and this one's sounds go nowhere meanwhile.
        if (link.OtherWriter) return new(StatusKind.Problem, "Outro MicPad aberto neste PC está com o microfone");

        // The listener count is of effect instances (one per microphone for an endpoint effect,
        // one per capture mode for the old placement), never of programs, so it is not shown.
        // An old placement or an outdated DLL keeps working (the old placement only for programs
        // that do not open the microphone RAW): same dot color, a note and the button that fixes it.
        bool active = link.Listeners > 0;
        var kind = active ? StatusKind.Active : StatusKind.Idle;
        if (info.OldPlacement)
            return new(kind, active ? "Efeito ativo · microfone em uso · atualize o efeito"
                    : "Efeito instalado · atualize para funcionar em navegadores",
                "Atualizar efeito", StatusAction.Install);
        if (info.Outdated)
            return new(kind, active ? "Efeito ativo · microfone em uso · versão nova disponível"
                    : "Efeito instalado · há uma versão nova do efeito",
                "Atualizar efeito", StatusAction.Update);
        return new(kind, active ? "Efeito ativo · microfone em uso" : "Efeito instalado · nenhum programa usando o microfone");
    }

    /// <summary>The status bar's action button: installs on the mic, updates the DLL or opens Windows Settings, whichever it shows.</summary>
    public Task RunInstallButtonAsync() => _statusAction switch
    {
        StatusAction.Update => UpdateAsync(),
        StatusAction.SoundSettings => OpenSoundSettingsAsync(),
        _ => InstallAsync(),
    };

    /// <summary>
    /// Opens the selected microphone's page in Windows Settings. The choice there is the user's
    /// to make; the status check notices it on its next tick.
    /// </summary>
    private Task OpenSoundSettingsAsync()
    {
        try
        {
            var psi = new ProcessStartInfo(ApoInstaller.SoundSettingsUri(_selectedMic?.Id)) { UseShellExecute = true };
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            ShowToast($"Não consegui abrir as configurações de som: {ex.Message}");
        }
        return Task.CompletedTask;
    }

    public async Task UpdateAsync()
    {
        await RunElevatedAsync("--update",
            "Atualizando o efeito… o som do Windows reinicia por alguns segundos.",
            "Pronto! O efeito foi atualizado.");
    }

    public async Task InstallAsync()
    {
        if (_selectedMic == null) return;
        await RunElevatedAsync($"--install \"{_selectedMic.Id}\"",
            "Instalando o efeito no microfone… o som do Windows reinicia por alguns segundos.",
            "Pronto! Os sons agora entram direto no seu microfone.");
    }

    public async Task UninstallAsync()
    {
        await RunElevatedAsync("--uninstall",
            "Removendo o efeito… o som do Windows reinicia por alguns segundos.",
            "Efeito removido. Seu microfone voltou ao normal.");
    }

    private async Task RunElevatedAsync(string args, string busyText, string doneText)
    {
        Busy = true;
        BusyText = busyText;
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = "runas" };
            using var process = Process.Start(psi)!;
            await process.WaitForExitAsync();
            ShowToast(process.ExitCode == 0 ? doneText : $"Não deu certo (código {process.ExitCode}). Detalhes em {ApoInstaller.LogPath}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            ShowToast("Cancelado: o Windows precisa da sua permissão de administrador para instalar.");
        }
        catch (Exception ex)
        {
            ShowToast($"Erro: {ex.Message}");
        }
        finally
        {
            // Busy stays on until the devices are back: otherwise the button accepts another
            // click in the meantime and opens a second UAC prompt.
            try
            {
                await Task.Delay(800);
                await Task.Run(_engine.RestartDevices);
                RefreshStatus();
            }
            catch (Exception ex)
            {
                ShowToast($"Erro: {ex.Message}");
            }
            finally
            {
                Busy = false;
            }
        }
    }

    // ---- Misc ------------------------------------------------------------------------

    /// <summary>
    /// Shows a notice; it goes away after a few seconds unless <paramref name="sticky"/>. A
    /// sticky one stays until the user closes it: passing notices show over it and give way.
    /// </summary>
    public void ShowToast(string message, bool sticky = false)
    {
        if (sticky) _stickyToast = message;
        Toast = message;
        _toastTimer.Stop();
        if (!sticky) _toastTimer.Start();
    }

    /// <summary>Ends a passing notice (the sticky one, if any, comes back).</summary>
    public void DismissToast()
    {
        _toastTimer.Stop();
        Toast = _stickyToast;
    }

    /// <summary>The user closed the notice on screen.</summary>
    public void CloseToast()
    {
        if (Toast == _stickyToast) _stickyToast = null;
        DismissToast();
    }

    private void ScheduleSave()
    {
        _dirty = true;
        if (_disposed) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow()
    {
        if (Flush() is { } error) ShowToast($"Não consegui salvar a biblioteca: {error}");
    }

    /// <summary>
    /// Saves pending changes right away. Safe to call any number of times (closing, session
    /// end, exit): it only writes when something changed. Returns the error message, if any.
    /// </summary>
    public string? Flush()
    {
        _saveTimer.Stop();
        if (!_dirty) return null;
        try
        {
            LibraryStore.Save(_data);
            _dirty = false;
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _progressTimer.Stop();
        _statusTimer.Stop();
        _micReloadTimer.Stop();
        _toastTimer.Stop();
        Flush(); // The window already reported a failure of its own final save.
        _engine.Dispose();
    }
}
