using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MicPad.ViewModels;

namespace MicPad;

/// <summary>Non-empty string / non-null object → Visible. With ConverterParameter "bool" it returns a bool instead.</summary>
public sealed class NotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool has = value switch
        {
            null => false,
            string s => s.Length > 0,
            _ => true,
        };
        if (parameter as string == "bool") return has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string key = value is StatusKind kind
            ? kind switch
            {
                StatusKind.Active => "Ok",
                StatusKind.Idle => "Idle",
                _ => "Danger",
            }
            : "Idle";
        return Application.Current.FindResource(key);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal static class DarkTitleBar
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                int on = 1;
                DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            }
            catch
            {
                // Cosmetic only.
            }
        };
    }
}

/// <summary>Small dark text prompt used for "Nova pasta" and renaming.</summary>
internal static class InputDialog
{
    public static string? Ask(Window owner, string title, string label, string initial = "")
    {
        var res = Application.Current.Resources;
        var dialog = new Window
        {
            Title = title,
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = (Brush)res["BarBg"],
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            UseLayoutRounding = true,
        };
        DarkTitleBar.Apply(dialog);

        var box = new TextBox
        {
            Text = initial,
            Width = 340,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 8, 0, 0),
            Background = (Brush)res["Field"],
            Foreground = (Brush)res["Fg"],
            CaretBrush = (Brush)res["Fg"],
            SelectionBrush = (Brush)res["Accent"],
            BorderBrush = (Brush)res["TileLine"],
            BorderThickness = new Thickness(1),
        };
        var ok = new Button { Content = "OK", Style = (Style)res["AccentButton"], IsDefault = true, MinWidth = 84 };
        var cancel = new Button { Content = "Cancelar", IsCancel = true, MinWidth = 84, Margin = new Thickness(8, 0, 0, 0) };
        string? result = null;
        ok.Click += (_, _) =>
        {
            string text = box.Text.Trim();
            if (text.Length == 0)
            {
                box.Focus();
                return;
            }
            result = text;
            dialog.DialogResult = true;
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 18) };
        panel.Children.Add(new TextBlock { Text = label });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
            Keyboard.Focus(box);
        };
        return dialog.ShowDialog() == true ? result : null;
    }
}
