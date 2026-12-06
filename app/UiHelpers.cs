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

/// <summary>(ActualWidth, ActualHeight) → a rounded clip, so a tile's progress fill follows its corners.</summary>
public sealed class RoundedClipConverter : IMultiValueConverter
{
    public double Radius { get; set; } = 8;

    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not double w || values[1] is not double h || w <= 0 || h <= 0)
            return Geometry.Empty;
        var clip = new RectangleGeometry(new Rect(0, 0, w, h), Radius, Radius);
        clip.Freeze();
        return clip;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// The sound grid: as many equal columns as fit at <see cref="MinItemWidth"/>, stretched to
/// fill the whole width (a WrapPanel of fixed tiles left an empty strip on the right).
/// </summary>
public sealed class TileGrid : Panel
{
    public static readonly DependencyProperty MinItemWidthProperty = DependencyProperty.Register(
        nameof(MinItemWidth), typeof(double), typeof(TileGrid),
        new FrameworkPropertyMetadata(200.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(TileGrid),
        new FrameworkPropertyMetadata(104.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
        nameof(Gap), typeof(double), typeof(TileGrid),
        new FrameworkPropertyMetadata(8.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinItemWidth { get => (double)GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
    public double ItemHeight { get => (double)GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }
    public double Gap { get => (double)GetValue(GapProperty); set => SetValue(GapProperty, value); }

    private (int Columns, double ItemWidth) Layout(double width)
    {
        if (double.IsInfinity(width) || double.IsNaN(width)) width = MinItemWidth * 4 + Gap * 3;
        int columns = Math.Max(1, (int)Math.Floor((width + Gap) / (MinItemWidth + Gap)));
        double itemWidth = Math.Max(0, (width - Gap * (columns - 1)) / columns);
        return (columns, itemWidth);
    }

    protected override Size MeasureOverride(Size available)
    {
        var (columns, itemWidth) = Layout(available.Width);
        foreach (UIElement child in InternalChildren) child.Measure(new Size(itemWidth, ItemHeight));
        int rows = (InternalChildren.Count + columns - 1) / columns;
        double height = rows == 0 ? 0 : rows * ItemHeight + (rows - 1) * Gap;
        double width = double.IsInfinity(available.Width) ? columns * itemWidth + (columns - 1) * Gap : available.Width;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var (columns, itemWidth) = Layout(final.Width);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int row = i / columns, column = i % columns;
            InternalChildren[i].Arrange(new Rect(column * (itemWidth + Gap), row * (ItemHeight + Gap), itemWidth, ItemHeight));
        }
        return final;
    }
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
