using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LegionCtl.Models;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;
using Color = Windows.UI.Color;

namespace LegionCtl.ScreenCapture;

public sealed class PinnedImageWindow : Window
{
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const uint WM_NCLBUTTONDOWN = 0x00A1;
    private const nuint HTCAPTION = 2;

    private readonly Bitmap _bitmap;
    private readonly IntPtr _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly Border _scaleBadge;
    private readonly TextBlock _scaleText;
    private readonly int _baseWidthPx;
    private readonly int _baseHeightPx;
    private double _zoom = 1.0;

    public PinnedImageWindow(Bitmap bitmap, int screenLeftPx, int screenTopPx)
    {
        _bitmap = bitmap;
        _baseWidthPx = Math.Max(48, bitmap.Width);
        _baseHeightPx = Math.Max(36, bitmap.Height);

        Title = "Ghim ảnh — Legion Control";
        _hwnd = WindowNative.GetWindowHandle(this);

        _presenter = OverlappedPresenter.CreateForContextMenu();
        _presenter.SetBorderAndTitleBar(false, false);
        _presenter.IsAlwaysOnTop = true;
        _presenter.IsResizable = false;
        _presenter.IsMaximizable = false;
        _presenter.IsMinimizable = false;
        AppWindow.SetPresenter(_presenter);
        AppWindow.IsShownInSwitchers = false;

        int cornerPref = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(_hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref cornerPref, sizeof(int));

        AppWindow.MoveAndResize(new RectInt32(screenLeftPx, screenTopPx, _baseWidthPx + 4, _baseHeightPx + 4));

        var wb = Win32ClipboardAndDialog.BitmapToWriteableBitmap(_bitmap);
        var img = new Microsoft.UI.Xaml.Controls.Image
        {
            Source = wb,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _scaleText = new TextBlock
        {
            Text = "100%",
            Foreground = new SolidColorBrush(Colors.White),
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };

        _scaleBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(205, 24, 24, 28)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            Child = _scaleText
        };

        var closeBtn = new Button
        {
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(185, 28, 28, 32)),
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
            Content = new FontIcon { Glyph = "\uE711", FontSize = 10, Foreground = new SolidColorBrush(Colors.White) }
        };
        closeBtn.Click += (_, _) => Close();

        var grid = new Grid();
        grid.Children.Add(img);
        grid.Children.Add(_scaleBadge);
        grid.Children.Add(closeBtn);

        var outerBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(220, 96, 205, 255)),
            BorderThickness = new Thickness(2),
            Background = new SolidColorBrush(Color.FromArgb(255, 24, 24, 28)),
            Child = grid
        };

        outerBorder.PointerEntered += (_, _) => closeBtn.Visibility = Visibility.Visible;
        outerBorder.PointerExited += (_, _) => closeBtn.Visibility = Visibility.Collapsed;

        // Native WinUI 3 MenuFlyout
        var flyout = new MenuFlyout();
        var miCopy = new MenuFlyoutItem { Text = Loc.T("Sao chép ảnh", "Copy Image"), Icon = new FontIcon { Glyph = "\uE8C8" } };
        miCopy.Click += (_, _) => Win32ClipboardAndDialog.SetClipboardBitmap(_bitmap);

        var miSave = new MenuFlyoutItem { Text = Loc.T("Lưu thành file PNG...", "Save as PNG..."), Icon = new FontIcon { Glyph = "\uE74E" } };
        miSave.Click += (_, _) => SaveToFile();

        var miReset = new MenuFlyoutItem { Text = Loc.T("Kích thước gốc (100%)", "Actual Size (100%)"), Icon = new FontIcon { Glyph = "\uE740" } };
        miReset.Click += (_, _) => ApplyZoom(1.0);

        var miTopmost = new ToggleMenuFlyoutItem { Text = Loc.T("Luôn nổi trên cùng", "Always on Top"), IsChecked = true };
        miTopmost.Click += (_, _) => _presenter.IsAlwaysOnTop = miTopmost.IsChecked;

        var miClose = new MenuFlyoutItem { Text = Loc.T("Đóng ghim", "Close Pin"), Icon = new FontIcon { Glyph = "\uE711" } };
        miClose.Click += (_, _) => Close();

        flyout.Items.Add(miCopy);
        flyout.Items.Add(miSave);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(miReset);
        flyout.Items.Add(miTopmost);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(miClose);
        outerBorder.ContextFlyout = flyout;

        outerBorder.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(outerBorder).Properties.IsLeftButtonPressed)
            {
                ReleaseCapture();
                SendMessageW(_hwnd, WM_NCLBUTTONDOWN, HTCAPTION, 0);
            }
        };

        outerBorder.DoubleTapped += (_, _) =>
        {
            Win32ClipboardAndDialog.SetClipboardBitmap(_bitmap);
            Close();
        };

        outerBorder.PointerWheelChanged += (_, e) =>
        {
            int delta = e.GetCurrentPoint(outerBorder).Properties.MouseWheelDelta;
            double factor = delta > 0 ? 1.12 : (1.0 / 1.12);
            ApplyZoom(Math.Clamp(_zoom * factor, 0.25, 3.5));
        };

        outerBorder.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
                Close();
        };

        Content = outerBorder;
        Closed += (_, _) => _bitmap.Dispose();
    }

    private async void ApplyZoom(double newZoom)
    {
        _zoom = newZoom;
        int nw = Math.Max(48, (int)Math.Round(_baseWidthPx * _zoom) + 4);
        int nh = Math.Max(36, (int)Math.Round(_baseHeightPx * _zoom) + 4);
        AppWindow.Resize(new SizeInt32(nw, nh));

        _scaleText.Text = $"{(int)Math.Round(_zoom * 100)}%";
        _scaleBadge.Visibility = Visibility.Visible;
        await Task.Delay(900);
        _scaleBadge.Visibility = Visibility.Collapsed;
    }

    private void SaveToFile()
    {
        string? path = Win32ClipboardAndDialog.ShowSavePngDialog(_hwnd, $"LegionSnap_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        if (!string.IsNullOrEmpty(path))
        {
            _bitmap.Save(path, ImageFormat.Png);
        }
    }
}
