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

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AudioEngine _engine = new();
    private readonly LibraryData _data;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly Dictionary<string, SoundViewModel> _soundsById = new();
    private readonly HashSet<SoundViewModel> _playing = new();
    private int _tickCount;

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
    private bool _isInstalled;
    private bool _busy;
    private string _busyText = "";
    private string? _toast;
    private string? _monitorHint;

    public MainViewModel()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _data = LibraryStore.Load();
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
        _engine.Error += message => _dispatcher.BeginInvoke(() => ShowToast(message));
        _engine.CaptureDevicesChanged += () => _dispatcher.BeginInvoke(ReloadMicDevices);

        ReloadMicDevices();
        _engine.Start();
        _monitorEnabled = _data.MonitorEnabled;
        if (_monitorEnabled) _engine.SetMonitor(true, _selectedMic?.Id);

        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) => OnTick(), _dispatcher);
        _saveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) => SaveNow(), _dispatcher);
        _saveTimer.Stop();
        _toastTimer = new DispatcherTimer(TimeSpan.FromSeconds(7), DispatcherPriority.Background, (_, _) => Toast = null, _dispatcher);
        _toastTimer.Stop();
        RefreshStatus();
        _ = StartupAsync();
    }

    private async Task StartupAsync()
    {
        await CopyOldSoundsIntoLibraryAsync();
        await ProbeAllAsync(_soundsById.Values.ToList());
    }

    /// <summary>Sounds added by older versions point at the original files; copy them in once.</summary>
    private async Task CopyOldSoundsIntoLibraryAsync()
    {
        var pending = _soundsById.Values
            .Where(s => !SoundStorage.IsInLibrary(s.Path) && File.Exists(s.Path))
            .ToList();
        if (pending.Count == 0) return;
        var copies = await Task.Run(() => pending.Select(s => (Sound: s, Copy: TryImport(s.Path, out _))).ToList());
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
            if (_monitorEnabled) _engine.SetMonitor(true, value.Id);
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
            _engine.SetMonitor(value, _selectedMic?.Id);
            ScheduleSave();
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public StatusKind StatusKind { get => _statusKind; private set => Set(ref _statusKind, value); }
    public bool NeedsInstall { get => _needsInstall; private set => Set(ref _needsInstall, value); }
    public bool IsInstalled { get => _isInstalled; private set => Set(ref _isInstalled, value); }
    public string InstallButtonText { get => _installButtonText; private set => Set(ref _installButtonText, value); }
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }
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
        sound.IsLoading = true;
        await _engine.PlayAsync(sound.Id, sound.Path);
        sound.IsLoading = false;
    }

    public void StopAll()
    {
        _engine.StopAll();
        foreach (var s in _soundsById.Values) s.IsLoading = false;
    }

    private void OnTick()
    {
        var playing = _engine.GetPlaying();
        var now = new HashSet<SoundViewModel>();
        foreach (var (key, progress) in playing)
        {
            if (!_soundsById.TryGetValue(key, out var vm)) continue;
            now.Add(vm);
            vm.IsPlaying = true;
            vm.Progress = progress;
        }
        foreach (var vm in _playing)
        {
            if (now.Contains(vm)) continue;
            vm.IsPlaying = false;
            vm.Progress = 0;
        }
        _playing.Clear();
        _playing.UnionWith(now);

        if (++_tickCount % 15 == 0) RefreshStatus(); // ~2 Hz
    }

    // ---- Library editing ---------------------------------------------------------------

    /// <summary>Copies the files into the library (%APPDATA%\MicPad\sons) and adds them to a folder.</summary>
    public async void AddFiles(IEnumerable<string> paths, FolderViewModel? target = null)
    {
        target ??= SelectedFolder ?? CreateFolder("Sons");
        var files = new List<string>();
        int skipped = 0;
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                files.AddRange(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Where(ClipDecoder.IsSupported));
            }
            else if (ClipDecoder.IsSupported(path))
            {
                files.Add(path);
            }
            else
            {
                skipped++;
            }
        }
        if (skipped > 0)
            ShowToast(skipped == 1 ? "1 arquivo ignorado: não é um formato de áudio suportado."
                : $"{skipped} arquivos ignorados: não são formatos de áudio suportados.");

        static bool AlreadyIn(FolderViewModel f, string full) => f.Sounds.Any(s =>
            string.Equals(s.Path, full, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.Entry.SourcePath, full, StringComparison.OrdinalIgnoreCase));
        var fresh = files.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => !AlreadyIn(target, f)).ToList();
        if (fresh.Count == 0) return;
        if (fresh.Count > 5) ShowToast($"Copiando {fresh.Count} sons para a biblioteca…");

        var copies = await Task.Run(() => fresh.Select(f => (Source: f, Copy: TryImport(f, out var err), Error: err)).ToList());
        if (!Folders.Contains(target)) target = SelectedFolder ?? CreateFolder("Sons");

        var added = new List<SoundViewModel>();
        var failed = new List<string>();
        foreach (var (source, copy, error) in copies)
        {
            if (copy == null)
            {
                failed.Add($"{Path.GetFileName(source)}: {error}");
                continue;
            }
            if (AlreadyIn(target, source) || AlreadyIn(target, copy)) continue;
            var entry = new SoundEntry { Name = Path.GetFileNameWithoutExtension(source), Path = copy, SourcePath = source };
            target.Entry.Sounds.Add(entry);
            var vm = new SoundViewModel(entry);
            target.Sounds.Add(vm);
            _soundsById[vm.Id] = vm;
            added.Add(vm);
        }
        if (failed.Count > 0)
            ShowToast(failed.Count == 1 ? $"Não consegui copiar {failed[0]}"
                : $"Não consegui copiar {failed.Count} arquivos (ex.: {failed[0]})");
        else if (fresh.Count > 5)
            DismissToast();
        if (added.Count > 0)
        {
            SelectedFolder = target;
            ScheduleSave();
            _ = ProbeAllAsync(added);
        }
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

    /// <summary>Sends library copies that no other sound uses to the Recycle Bin.</summary>
    private void RecycleUnused(IEnumerable<string> paths)
    {
        var inUse = new HashSet<string>(_soundsById.Values.Select(s => s.Path), StringComparer.OrdinalIgnoreCase);
        var orphans = paths.Where(p => !inUse.Contains(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (orphans.Count > 0) _ = Task.Run(() => orphans.ForEach(SoundStorage.Recycle));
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
                list.Add(new MicDevice(d.ID, d.ID == defaultId ? $"{name} · padrão do Windows" : name, isVirtual));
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
        bool changed = pick?.Id != _selectedMic?.Id;
        _selectedMic = pick;
        OnPropertyChanged(nameof(SelectedMic));
        if (pick != null && _data.MicDeviceId == null)
        {
            _data.MicDeviceId = pick.Id;
            ScheduleSave();
        }
        if (changed && _monitorEnabled) _engine.SetMonitor(true, pick?.Id);
    }

    public void RefreshStatus()
    {
        var info = ApoInstaller.GetInfo(_selectedMic?.Id);
        var link = _engine.LinkStatus;
        _engine.ApoOnMonitoredMic = info.AttachedToMic;
        IsInstalled = info.Registered;

        if (_selectedMic == null)
        {
            Show(StatusKind.Problem, "Nenhum microfone encontrado", needsInstall: false);
        }
        else if (!info.Registered || !info.AttachedToMic)
        {
            Show(StatusKind.Problem, "Efeito não instalado neste microfone", needsInstall: true, "Instalar no microfone");
        }
        else if (info.EffectsDisabled)
        {
            Show(StatusKind.Problem, "Efeitos de áudio desativados neste microfone", needsInstall: true, "Corrigir");
        }
        else if (link.Listeners > 0)
        {
            Show(StatusKind.Active, link.Listeners == 1 ? "Efeito ativo · 1 programa ouvindo"
                : $"Efeito ativo · {link.Listeners} programas ouvindo", needsInstall: false);
        }
        else
        {
            Show(StatusKind.Idle, "Efeito instalado · nenhum programa usando o microfone", needsInstall: false);
        }

        bool windowsListen = _selectedMic != null && ApoInstaller.IsListenEnabled(_selectedMic.Id);
        MonitorHint = _monitorEnabled && _engine.MonitorError is { } error ? $"Não consegui ouvir este microfone: {error}"
            : _monitorEnabled && !_engine.MonitorIsRaw ? "Este microfone não aceita modo raw: no retorno você ouve os sons pelo próprio mic."
            : windowsListen ? "O Windows já repete este microfone no seu fone (opção “Escutar este dispositivo”). " +
                              "Se ouvir sua voz ou os sons duas vezes, desligue essa opção nas configurações de som e use “Ouvir meu mic”."
            : null;
    }

    private void Show(StatusKind kind, string text, bool needsInstall, string? buttonText = null)
    {
        StatusKind = kind;
        StatusText = text;
        NeedsInstall = needsInstall;
        if (buttonText != null) InstallButtonText = buttonText;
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
            Busy = false;
            await Task.Delay(800);
            _engine.RestartDevices();
            RefreshStatus();
        }
    }

    // ---- Misc ------------------------------------------------------------------------

    public void ShowToast(string message)
    {
        Toast = message;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void DismissToast()
    {
        _toastTimer.Stop();
        Toast = null;
    }

    private void ScheduleSave()
    {
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    private void SaveNow()
    {
        _saveTimer.Stop();
        try
        {
            LibraryStore.Save(_data);
        }
        catch (Exception ex)
        {
            ShowToast($"Não consegui salvar a biblioteca: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _tick.Stop();
        SaveNow();
        _engine.Dispose();
    }
}
