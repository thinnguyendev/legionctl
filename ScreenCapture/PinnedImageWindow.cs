using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace LegionCtl.ScreenCapture;

public sealed class PinnedImageWindow : Window
{
    private readonly BitmapSource _bitmap;
    private readonly Image _image;
    private readonly Border _scaleBadge;
    private readonly TextBlock _scaleText;
    private double _zoom = 1.0;
    private readonly double _baseDipWidth;
    private readonly double _baseDipHeight;

    public PinnedImageWindow(BitmapSource bitmap, double initialLeftDip, double initialTopDip, double baseDipWidth, double baseDipHeight)
    {
        _bitmap = bitmap;
        _baseDipWidth = Math.Max(48, baseDipWidth);
        _baseDipHeight = Math.Max(36, baseDipHeight);

        Title = "Ghim ảnh — Legion Control";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = initialLeftDip - 12;
        Top = initialTopDip - 12;

        _image = new Image
        {
            Source = _bitmap,
            Width = _baseDipWidth,
            Height = _baseDipHeight,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);

        _scaleText = new TextBlock
        {
            Text = "100%",
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold
        };

        _scaleBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(190, 24, 24, 28)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 3, 7, 3),
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            Child = _scaleText
        };

        var closeBtn = new Button
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(180, 28, 28, 32)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            Visibility = Visibility.Collapsed,
            Content = new TextBlock
            {
                Text = "\uE711",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        closeBtn.Click += (_, _) => Close();

        var innerGrid = new Grid();
        innerGrid.Children.Add(_image);
        innerGrid.Children.Add(_scaleBadge);
        innerGrid.Children.Add(closeBtn);

        var frame = new Border
        {
            Margin = new Thickness(12),
            BorderBrush = new SolidColorBrush(Color.FromArgb(210, 96, 205, 255)),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromRgb(24, 24, 28)),
            Child = innerGrid,
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = 0.48,
                Color = Colors.Black
            }
        };

        frame.MouseEnter += (_, _) => closeBtn.Visibility = Visibility.Visible;
        frame.MouseLeave += (_, _) => closeBtn.Visibility = Visibility.Collapsed;

        var menu = new ContextMenu();
        var miCopy = new MenuItem { Header = "Sao chép ảnh (Ctrl+C)" };
        miCopy.Click += (_, _) => CopyToClipboard();
        var miSave = new MenuItem { Header = "Lưu thành file PNG... (Ctrl+S)" };
        miSave.Click += (_, _) => SaveToFile();
        var miResetZoom = new MenuItem { Header = "Kích thước gốc (100%)" };
        miResetZoom.Click += (_, _) => SetZoom(1.0);
        var miTopmost = new MenuItem { Header = "Luôn nổi trên cùng", IsCheckable = true, IsChecked = true };
        miTopmost.Click += (_, _) => Topmost = miTopmost.IsChecked;
        var miClose = new MenuItem { Header = "Đóng ghim (Esc)" };
        miClose.Click += (_, _) => Close();

        menu.Items.Add(miCopy);
        menu.Items.Add(miSave);
        menu.Items.Add(new Separator());
        menu.Items.Add(miResetZoom);
        menu.Items.Add(miTopmost);
        menu.Items.Add(new Separator());
        menu.Items.Add(miClose);
        frame.ContextMenu = menu;

        Content = frame;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                CopyToClipboard();
                Close();
                return;
            }
            try { DragMove(); } catch { }
        };

        MouseWheel += (_, e) =>
        {
            double factor = e.Delta > 0 ? 1.1 : (1.0 / 1.1);
            SetZoom(Math.Clamp(_zoom * factor, 0.25, 3.5));
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) CopyToClipboard();
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) SaveToFile();
        };
    }

    private async void SetZoom(double newZoom)
    {
        _zoom = newZoom;
        _image.Width = _baseDipWidth * _zoom;
        _image.Height = _baseDipHeight * _zoom;
        _scaleText.Text = $"{(int)Math.Round(_zoom * 100)}%";
        _scaleBadge.Visibility = Visibility.Visible;
        await Task.Delay(900);
        _scaleBadge.Visibility = Visibility.Collapsed;
    }

    private void CopyToClipboard()
    {
        try { Clipboard.SetImage(_bitmap); } catch { }
    }

    private void SaveToFile()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "PNG Image (*.png)|*.png",
            FileName = $"LegionSnap_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };
        if (dlg.ShowDialog(this) == true)
        {
            using var fs = new FileStream(dlg.FileName, FileMode.Create, FileAccess.Write);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(_bitmap));
            enc.Save(fs);
        }
    }
}
