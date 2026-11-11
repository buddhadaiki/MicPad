using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MicPad.Audio;
using MicPad.Install;
using MicPad.Models;
using MicPad.ViewModels;
using Microsoft.Win32;

namespace MicPad;

public partial class MainWindow : Window
{
    private const string SoundFormat = "MicPad.Sound";
    private const string FolderFormat = "MicPad.Folder";

    private readonly MainViewModel _vm;
    private Point _dragStart;
    private object? _dragCandidate;
    private bool _suppressClick;

    public MainWindow()
    {
        InitializeComponent();
        DarkTitleBar.Apply(this);
        _vm = new MainViewModel();
        DataContext = _vm;
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += (_, _) => _vm.Dispose();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.FocusedElement is not TextBox)
        {
            _vm.StopAll();
            e.Handled = true;
        }
    }

    // ---- Top bar -------------------------------------------------------------------

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Busy) return;
        await _vm.InstallAsync();
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Busy) return;
        var answer = MessageBox.Show(this,
            "Remover o efeito do MicPad do microfone e restaurar a configuração original do Windows?\n\n" +
            "Os sons deixam de entrar no microfone até você instalar de novo.",
            "MicPad", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) await _vm.UninstallAsync();
    }

    private void StopAll_Click(object sender, RoutedEventArgs e) => _vm.StopAll();

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = MoreButton.ContextMenu!;
        menu.DataContext = _vm;
        menu.PlacementTarget = MoreButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void MicCombo_DropDownOpened(object sender, EventArgs e)
    {
        // Pick up microphones plugged in after the app started.
        var current = _vm.SelectedMic;
        var before = _vm.MicDevices.Select(d => d.Id).ToList();
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var now = enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active)
            .Select(d => d.ID).ToList();
        if (!before.SequenceEqual(now)) _vm.ReloadMicDevices();
    }

    private void AddSounds_Click(object sender, RoutedEventArgs e)
    {
        string patterns = string.Join(";", ClipDecoder.SupportedExtensions.Select(x => "*" + x));
        var dialog = new OpenFileDialog
        {
            Title = "Adicionar sons",
            Multiselect = true,
            Filter = $"Arquivos de áudio|{patterns}|Todos os arquivos|*.*",
        };
        if (dialog.ShowDialog(this) == true) _vm.AddFiles(dialog.FileNames);
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(LibraryStore.DataDir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{LibraryStore.DataDir}\"") { UseShellExecute = true });
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(ApoInstaller.LogPath))
        {
            _vm.ShowToast("Ainda não existe log: o efeito nunca foi instalado ou removido neste PC.");
            return;
        }
        Process.Start(new ProcessStartInfo(ApoInstaller.LogPath) { UseShellExecute = true });
    }

    private void DismissToast_Click(object sender, RoutedEventArgs e) => _vm.DismissToast();

    // ---- Folders -------------------------------------------------------------------

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        string? name = InputDialog.Ask(this, "Nova pasta", "Nome da pasta");
        if (name != null) _vm.CreateFolder(name);
    }

    private void RenameFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedFolder is not { } folder) return;
        string? name = InputDialog.Ask(this, "Renomear pasta", "Novo nome", folder.Name);
        if (name != null) _vm.RenameFolder(folder, name);
    }

    private void DeleteFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedFolder is not { } folder) return;
        string detail = folder.Sounds.Count == 0 ? ""
            : $"\n\nAs cópias dos {folder.Sounds.Count} sons do MicPad vão para a Lixeira (os originais não são tocados).";
        var answer = MessageBox.Show(this, $"Apagar a pasta \"{folder.Name}\"?{detail}", "MicPad",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) _vm.DeleteFolder(folder);
    }

    private void Folder_RightDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item) item.IsSelected = true;
    }

    private void Folder_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _dragCandidate = (sender as FrameworkElement)?.DataContext as FolderViewModel;
    }

    private void Folder_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is not FolderViewModel folder || !PastDragThreshold(e)) return;
        _dragCandidate = null;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(FolderFormat, folder), DragDropEffects.Move);
    }

    private void Folder_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy
            : e.Data.GetDataPresent(SoundFormat) || e.Data.GetDataPresent(FolderFormat) ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Folder_Drop(object sender, DragEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FolderViewModel target) return;
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            _vm.AddFiles(files, target);
        }
        else if (e.Data.GetData(SoundFormat) is SoundViewModel sound)
        {
            _vm.MoveSound(sound, target);
        }
        else if (e.Data.GetData(FolderFormat) is FolderViewModel folder && folder != target)
        {
            _vm.MoveFolder(folder, _vm.Folders.IndexOf(target));
            _vm.SelectedFolder = folder;
        }
    }

    // ---- Sound tiles ---------------------------------------------------------------

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressClick)
        {
            _suppressClick = false;
            return;
        }
        if ((sender as FrameworkElement)?.DataContext is SoundViewModel sound) _vm.Toggle(sound);
    }

    private void Tile_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _suppressClick = false;
        _dragStart = e.GetPosition(this);
        _dragCandidate = (sender as FrameworkElement)?.DataContext as SoundViewModel;
    }

    private void Tile_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is not SoundViewModel sound || !PastDragThreshold(e)) return;
        _dragCandidate = null;
        _suppressClick = true;
        ((UIElement)sender).ReleaseMouseCapture();
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(SoundFormat, sound), DragDropEffects.Move);
        // The button never saw its MouseUp; make sure the next real click is not swallowed.
        Dispatcher.BeginInvoke(() => _suppressClick = false, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void Tile_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy
            : e.Data.GetDataPresent(SoundFormat) ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Tile_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            _vm.AddFiles(files);
        }
        else if (e.Data.GetData(SoundFormat) is SoundViewModel sound &&
                 (sender as FrameworkElement)?.DataContext is SoundViewModel target && target != sound &&
                 _vm.SelectedFolder is { } folder && folder.Sounds.Contains(sound))
        {
            _vm.MoveSoundWithin(sound, folder.Sounds.IndexOf(target));
        }
    }

    private void SoundArea_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy
            : e.Data.GetDataPresent(SoundFormat) ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void SoundArea_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            _vm.AddFiles(files);
        }
        else if (e.Data.GetData(SoundFormat) is SoundViewModel sound && _vm.SelectedFolder is { } folder && folder.Sounds.Contains(sound))
        {
            _vm.MoveSoundWithin(sound, folder.Sounds.Count - 1);
        }
    }

    private bool PastDragThreshold(MouseEventArgs e)
    {
        var delta = e.GetPosition(this) - _dragStart;
        return Math.Abs(delta.X) > SystemParameters.MinimumHorizontalDragDistance * 2 ||
               Math.Abs(delta.Y) > SystemParameters.MinimumVerticalDragDistance * 2;
    }

    // ---- Tile context menu ---------------------------------------------------------
    // Built in code: WPF cannot wire event handlers of a ContextMenu declared inside a Style.

    private void Tile_RightUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement tile || tile.DataContext is not SoundViewModel sound) return;
        e.Handled = true;

        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = tile };
        menu.Items.Add(MenuEntry("Renomear", () =>
        {
            string? name = InputDialog.Ask(this, "Renomear som", "Novo nome", sound.Name);
            if (name != null) _vm.RenameSound(sound, name);
        }));

        var move = new MenuItem { Header = "Mover para" };
        foreach (var folder in _vm.Folders.Where(f => !f.Sounds.Contains(sound)))
            move.Items.Add(MenuEntry(folder.Name, () => _vm.MoveSound(sound, folder)));
        move.IsEnabled = move.Items.Count > 0;
        menu.Items.Add(move);

        menu.Items.Add(MenuEntry("Mostrar no Explorer", () =>
        {
            if (File.Exists(sound.Path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{sound.Path}\"") { UseShellExecute = true });
            else
                _vm.ShowToast($"Arquivo não encontrado: {sound.Path}");
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("Remover", () => _vm.RemoveSound(sound)));
        menu.IsOpen = true;
    }

    private static MenuItem MenuEntry(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }
}
