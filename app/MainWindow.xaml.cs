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
        // A press anywhere starts from a clean slate; a release ends any drag that never began.
        PreviewMouseLeftButtonDown += (_, _) => _dragCandidate = null;
        PreviewMouseLeftButtonUp += (_, _) => _dragCandidate = null;
        StateChanged += (_, _) => _vm.SetMinimized(WindowState == WindowState.Minimized);
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Busy)) OnBusyChanged();
        };
        Closing += OnClosing;
        Closed += (_, _) => _vm.Dispose();
    }

    /// <summary>Saves the library now. Used when Windows logs off and when the app exits.</summary>
    internal string? SaveLibrary() => _vm.Flush();

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        bool sessionEnding = App.SessionIsEnding;
        if (_vm.IsImporting && !sessionEnding)
        {
            var answer = MessageBox.Show(this,
                "O MicPad ainda está copiando sons para a biblioteca. Se fechar agora, os que faltam não entram.\n\n" +
                "Fechar mesmo assim?",
                "MicPad", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true; // Keep copying.
                return;
            }
        }
        // The toast would never be seen with the window closing: report a failed save in a box.
        if (_vm.Flush() is { } error && !sessionEnding)
            MessageBox.Show(this, $"Não consegui salvar a biblioteca: {error}", "MicPad",
                MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private IInputElement? _focusBeforeBusy;

    private void OnBusyChanged()
    {
        // While the audio service restarts nothing behind the overlay may be triggered by the
        // keyboard: focus moves to the overlay (keys are swallowed in OnPreviewKeyDown).
        if (_vm.Busy)
        {
            _focusBeforeBusy = Keyboard.FocusedElement;
            // After the overlay's Visibility binding has updated (collapsed elements take no focus).
            Dispatcher.BeginInvoke(() =>
            {
                if (_vm.Busy) BusyOverlay.Focus();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
        else
        {
            if (Keyboard.FocusedElement == BusyOverlay)
            {
                if (_focusBeforeBusy is UIElement { IsVisible: true, IsEnabled: true } previous) previous.Focus();
                else Keyboard.ClearFocus();
            }
            _focusBeforeBusy = null;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm.Busy)
        {
            // Alt+F4 and other system keys still work; everything else stays behind the overlay.
            if (e.Key != Key.System) e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && Keyboard.FocusedElement is not TextBox &&
            FindAncestor<ComboBox>(e.OriginalSource as DependencyObject) is not { IsDropDownOpen: true })
        {
            _vm.StopAll();
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T found) return found;
            // The open combo list lives in a Popup, a separate visual tree: its root element's
            // logical parent is the Popup, which sits inside the ComboBox template.
            node = node is FrameworkElement { Parent: System.Windows.Controls.Primitives.Popup popup } ? popup
                : node is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    // ---- Top bar -------------------------------------------------------------------

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Busy) return;
        await _vm.InstallAsync();
    }

    // The status bar button: "Instalar no microfone", "Corrigir", "Atualizar efeito" or "Abrir configurações".
    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Busy) return;
        await _vm.RunInstallButtonAsync();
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
        // The button sits at the window's right edge: the menu opens under it, right edges
        // aligned (the template's 8 px shadow margin sits past that edge).
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        // The callback works in device pixels: scale the DIP constants.
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(MoreButton);
        menu.CustomPopupPlacementCallback = (popup, target, _) => new[]
        {
            new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new Point(target.Width - popup.Width + 8 * dpi.DpiScaleX, target.Height + 4 * dpi.DpiScaleY),
                System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal),
        };
        menu.IsOpen = true;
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

    private void DismissToast_Click(object sender, RoutedEventArgs e) => _vm.CloseToast();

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
        // The candidate must be the item under the pointer: the press may have started elsewhere.
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is not FolderViewModel folder ||
            (sender as FrameworkElement)?.DataContext != folder || !PastDragThreshold(e)) return;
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
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is not SoundViewModel sound ||
            (sender as FrameworkElement)?.DataContext != sound || !PastDragThreshold(e)) return;
        _dragCandidate = null;
        _suppressClick = true;
        ((UIElement)sender).ReleaseMouseCapture();
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(SoundFormat, sound), DragDropEffects.Move);
        // The button never saw its MouseUp; make sure the next real click is not swallowed.
        Dispatcher.BeginInvoke(() => _suppressClick = false, System.Windows.Threading.DispatcherPriority.Input);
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

    /// <summary>Drag feedback for the sound area and for each tile in it.</summary>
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
        ShowTileMenu(tile, sound, fromKeyboard: false);
    }

    /// <summary>Menu key and Shift+F10 open the same menu as the right click.</summary>
    private void Tile_KeyDown(object sender, KeyEventArgs e)
    {
        bool menuKey = e.Key == Key.Apps ||
                       (e.Key == Key.System && e.SystemKey == Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        if (!menuKey || sender is not FrameworkElement tile || tile.DataContext is not SoundViewModel sound) return;
        e.Handled = true;
        ShowTileMenu(tile, sound, fromKeyboard: true);
    }

    private void ShowTileMenu(FrameworkElement tile, SoundViewModel sound, bool fromKeyboard)
    {
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = tile };
        // From the keyboard there is no pointer position: open under the tile instead.
        if (fromKeyboard) menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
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
