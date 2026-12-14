using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using Path = System.Windows.Shapes.Path;

namespace LegionCtl.ScreenCapture;

public enum AnnotationTool
{
    None,
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    StepBadge,
    Text,
    Mosaic
}

public sealed class SnipOverlayWindow : Window
{
    private readonly BitmapSource _screenBmp;
    private readonly byte[] _rawPixelsBgra;
    private readonly int _stride;
    private readonly Int32Rect _virtBoundsPx;
    private readonly List<DetectedWindowRect> _windows;
    private readonly bool _windowSnapOnly;

    private readonly Grid _rootGrid;
    private readonly Path _dimMaskPath;
    private readonly RectangleGeometry _fullGeo;
    private readonly RectangleGeometry _holeGeo;
    private readonly Border _selectionBorder;
    private readonly Canvas _annotationCanvas;
    private readonly Canvas _uiOverlayCanvas;
    private readonly Border _sizeBadge;
    private readonly TextBlock _sizeBadgeText;

    // Magnifier Loupe
    private readonly Border _loupeCard;
    private readonly Image _loupeImage;
    private readonly Border _loupeColorSwatch;
    private readonly TextBlock _loupeHexText;
    private readonly TextBlock _loupeCoordText;
    private string _currentHexColor = "#000000";

    // Floating Annotation Toolbar + Style Subbar
    private readonly StackPanel _toolbarContainer;
    private readonly Border _styleSubBar;
    private readonly Dictionary<AnnotationTool, Border> _toolButtons = new();
    private readonly List<Border> _colorDots = new();
    private readonly List<Border> _strokeDots = new();

    // Selection & Interaction State
    private bool _hasSelection;
    private bool _isDraggingNew;
    private bool _isMovingSelection;
    private int _activeResizeHandle = -1; // 0..7
    private Point _mouseDownDip;
    private Rect _selectionDip;
    private Rect _selectionAtDragStartDip;
    private Rect? _hoveredWindowDip;
    private string _hoveredWindowTitle = string.Empty;

    private readonly Rectangle[] _handleRects = new Rectangle[8];

    // Annotation State
    private AnnotationTool _activeTool = AnnotationTool.None;
    private Color _strokeColor = Color.FromRgb(255, 59, 48);
    private double _strokeThickness = 3.0;
    private int _stepCounter = 1;
    private readonly Stack<UIElement> _undoStack = new();

    private bool _isDrawingShape;
    private Point _drawStartDip;
    private UIElement? _currentPreviewElement;
    private Polyline? _currentPenLine;
    private TextBox? _activeTextBox;

    public string CompletionMessage { get; private set; } = string.Empty;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpShowWindow = 0x0040;

    public SnipOverlayWindow(
        BitmapSource screenBmp,
        Int32Rect virtBoundsPx,
        List<DetectedWindowRect> windows,
        bool windowSnapOnly)
    {
        _screenBmp = screenBmp.Format == PixelFormats.Bgra32
            ? screenBmp
            : new FormatConvertedBitmap(screenBmp, PixelFormats.Bgra32, null, 0);
        if (!_screenBmp.IsFrozen) _screenBmp.Freeze();

        _virtBoundsPx = virtBoundsPx;
        _windows = windows;
        _windowSnapOnly = windowSnapOnly;

        _stride = _screenBmp.PixelWidth * 4;
        _rawPixelsBgra = new byte[_stride * _screenBmp.PixelHeight];
        _screenBmp.CopyPixels(_rawPixelsBgra, _stride, 0);

        Title = "Chụp màn hình — Legion Control";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        Cursor = Cursors.Cross;
        Background = Brushes.Black;
        Focusable = true;

        _rootGrid = new Grid { ClipToBounds = true };

        // 1. Frozen Screen Background Image
        var bgImage = new Image
        {
            Source = _screenBmp,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        RenderOptions.SetBitmapScalingMode(bgImage, BitmapScalingMode.HighQuality);
        _rootGrid.Children.Add(bgImage);

        // 2. Dimming Mask outside selection/hovered window
        _fullGeo = new RectangleGeometry(new Rect(0, 0, 4000, 3000));
        _holeGeo = new RectangleGeometry(new Rect(0, 0, 0, 0));
        var combinedGeo = new CombinedGeometry(GeometryCombineMode.Exclude, _fullGeo, _holeGeo);
        _dimMaskPath = new Path
        {
            Data = combinedGeo,
            Fill = new SolidColorBrush(Color.FromArgb(125, 0, 0, 0)),
            IsHitTestVisible = false
        };
        _rootGrid.Children.Add(_dimMaskPath);

        // 3. Annotation Canvas (clipped to selection during export, live drawn in DIPs)
        _annotationCanvas = new Canvas
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = false
        };
        _rootGrid.Children.Add(_annotationCanvas);

        // 4. UI Overlay Canvas (Selection border, handles, size badge, loupe, toolbar)
        _uiOverlayCanvas = new Canvas { Background = Brushes.Transparent };
        _rootGrid.Children.Add(_uiOverlayCanvas);

        _selectionBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0, 183, 255)),
            BorderThickness = new Thickness(2),
            Background = Brushes.Transparent,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _uiOverlayCanvas.Children.Add(_selectionBorder);

        for (int i = 0; i < 8; i++)
        {
            var h = new Rectangle
            {
                Width = 9,
                Height = 9,
                Fill = Brushes.White,
                Stroke = new SolidColorBrush(Color.FromRgb(0, 150, 255)),
                StrokeThickness = 1.5,
                RadiusX = 2,
                RadiusY = 2,
                Visibility = Visibility.Collapsed,
                Cursor = GetHandleCursor(i),
                Tag = i
            };
            _handleRects[i] = h;
            _uiOverlayCanvas.Children.Add(h);
        }

        _sizeBadgeText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium
        };
        _sizeBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(215, 22, 24, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _sizeBadgeText
        };
        _uiOverlayCanvas.Children.Add(_sizeBadge);

        // 5. Magnifier Loupe Card
        (_loupeCard, _loupeImage, _loupeColorSwatch, _loupeHexText, _loupeCoordText) = BuildLoupeCard();
        _uiOverlayCanvas.Children.Add(_loupeCard);

        // 6. Floating Annotation Toolbar + Style Subbar
        (_toolbarContainer, _styleSubBar) = BuildFloatingToolbar();
        _uiOverlayCanvas.Children.Add(_toolbarContainer);

        Content = _rootGrid;

        SourceInitialized += OnOverlaySourceInitialized;
        SizeChanged += (_, e) => _fullGeo.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
        };

        MouseDown += OnOverlayMouseDown;
        MouseMove += OnOverlayMouseMove;
        MouseUp += OnOverlayMouseUp;
        MouseDoubleClick += OnOverlayDoubleClick;
        KeyDown += OnOverlayKeyDown;
    }

    private void OnOverlaySourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        SetWindowPos(hwnd, HwndTopMost, _virtBoundsPx.X, _virtBoundsPx.Y, _virtBoundsPx.Width, _virtBoundsPx.Height, SwpShowWindow);
    }

    private double ScaleX => ActualWidth > 1 ? _screenBmp.PixelWidth / ActualWidth : 1.0;
    private double ScaleY => ActualHeight > 1 ? _screenBmp.PixelHeight / ActualHeight : 1.0;

    private Rect PxRectToDip(Int32Rect rPx)
    {
        double sx = ScaleX;
        double sy = ScaleY;
        return new Rect(
            (rPx.X - _virtBoundsPx.X) / sx,
            (rPx.Y - _virtBoundsPx.Y) / sy,
            rPx.Width / sx,
            rPx.Height / sy);
    }

    private Int32Rect DipRectToBmpPx(Rect rDip)
    {
        double sx = ScaleX;
        double sy = ScaleY;
        int x = Math.Clamp((int)Math.Round(rDip.X * sx), 0, _screenBmp.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Round(rDip.Y * sy), 0, _screenBmp.PixelHeight - 1);
        int w = Math.Clamp((int)Math.Round(rDip.Width * sx), 1, _screenBmp.PixelWidth - x);
        int h = Math.Clamp((int)Math.Round(rDip.Height * sy), 1, _screenBmp.PixelHeight - y);
        return new Int32Rect(x, y, w, h);
    }

    private static Cursor GetHandleCursor(int index) => index switch
    {
        0 or 7 => Cursors.SizeNWSE,
        2 or 5 => Cursors.SizeNESW,
        1 or 6 => Cursors.SizeNS,
        _ => Cursors.SizeWE
    };

    #region Loupe & Toolbar Construction

    private static (Border Card, Image Img, Border Swatch, TextBlock Hex, TextBlock Coord) BuildLoupeCard()
    {
        var img = new Image { Width = 124, Height = 92, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);

        var imgGrid = new Grid { Width = 124, Height = 92, ClipToBounds = true };
        imgGrid.Children.Add(img);
        imgGrid.Children.Add(new Line
        {
            X1 = 62, Y1 = 0, X2 = 62, Y2 = 92,
            Stroke = new SolidColorBrush(Color.FromArgb(180, 0, 195, 255)),
            StrokeThickness = 1
        });
        imgGrid.Children.Add(new Line
        {
            X1 = 0, Y1 = 46, X2 = 124, Y2 = 46,
            Stroke = new SolidColorBrush(Color.FromArgb(180, 0, 195, 255)),
            StrokeThickness = 1
        });

        var coordTxt = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(210, 215, 222)),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 3)
        };

        var swatch = new Border
        {
            Width = 13,
            Height = 13,
            CornerRadius = new CornerRadius(3),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var hexTxt = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(swatch);
        row.Children.Add(hexTxt);

        var hintTxt = new TextBlock
        {
            Text = "Nhấn C chép màu · Esc hủy",
            Foreground = new SolidColorBrush(Color.FromRgb(145, 152, 162)),
            FontSize = 10,
            Margin = new Thickness(0, 3, 0, 0)
        };

        var infoPanel = new StackPanel { Margin = new Thickness(8, 6, 8, 6) };
        infoPanel.Children.Add(coordTxt);
        infoPanel.Children.Add(row);
        infoPanel.Children.Add(hintTxt);

        var outerStack = new StackPanel();
        outerStack.Children.Add(imgGrid);
        outerStack.Children.Add(infoPanel);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(238, 24, 26, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            ClipToBounds = true,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = outerStack,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 4, Opacity = 0.45 }
        };

        return (card, img, swatch, hexTxt, coordTxt);
    }

    private (StackPanel Container, Border StyleSubBar) BuildFloatingToolbar()
    {
        var mainBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        AddToolBtn(mainBar, AnnotationTool.Rectangle, "\uE739", "Khung chữ nhật");
        AddToolBtn(mainBar, AnnotationTool.Ellipse, "\uEA3A", "Khoanh tròn / Elip");
        AddToolBtn(mainBar, AnnotationTool.Arrow, "\uE72A", "Mũi tên chỉ dẫn");
        AddToolBtn(mainBar, AnnotationTool.Pen, "\uEE56", "Bút vẽ tự do");
        AddToolBtn(mainBar, AnnotationTool.StepBadge, "①", "Đánh số thứ tự (1, 2, 3...)", isTextLabel: true);
        AddToolBtn(mainBar, AnnotationTool.Text, "T", "Chèn văn bản", isTextLabel: true);
        AddToolBtn(mainBar, AnnotationTool.Mosaic, "\uE80A", "Làm mờ thông tin nhạy cảm (Mosaic)");

        mainBar.Children.Add(MakeToolbarDivider());

        AddActionBtn(mainBar, "\uE7A7", "Hoàn tác (Ctrl+Z)", null, () => UndoLastAnnotation());
        AddActionBtn(mainBar, "\uE718", "Ghim ảnh nổi trên màn hình (Ctrl+P)", null, () => FinishWithPin());
        AddActionBtn(mainBar, "\uE74E", "Lưu thành file PNG (Ctrl+S)", null, () => FinishWithSave());
        AddActionBtn(mainBar, "\uE711", "Hủy chụp (Esc)", Color.FromRgb(255, 115, 115), () => CancelSnip());

        // Primary Copy/Done button
        var doneBtn = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(18, 132, 255)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(11, 5, 11, 5),
            Margin = new Thickness(5, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "Sao chép vào Clipboard (Enter / Nhấp đúp)",
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock
                    {
                        Text = "\uE73E",
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        Foreground = Brushes.White,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 5, 0)
                    },
                    new TextBlock
                    {
                        Text = "Copy",
                        Foreground = Brushes.White,
                        FontSize = 12.5,
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };
        doneBtn.MouseLeftButtonDown += (_, e) => { e.Handled = true; FinishWithCopy(); };
        mainBar.Children.Add(doneBtn);

        var mainBarBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(244, 30, 32, 37)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 5, 6, 5),
            Child = mainBar,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 4, Opacity = 0.45 }
        };

        // Style Subbar (Stroke sizes + Color palette)
        var styleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        double[] widths = [2.0, 3.5, 6.0];
        double[] dotSizes = [6, 9, 13];
        for (int i = 0; i < widths.Length; i++)
        {
            int idx = i;
            var dotOuter = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(2, 0, 2, 0),
                Background = idx == 1 ? new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)) : Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = new Ellipse
                {
                    Width = dotSizes[idx],
                    Height = dotSizes[idx],
                    Fill = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            dotOuter.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                _strokeThickness = widths[idx];
                for (int k = 0; k < _strokeDots.Count; k++)
                    _strokeDots[k].Background = k == idx ? new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)) : Brushes.Transparent;
            };
            _strokeDots.Add(dotOuter);
            styleRow.Children.Add(dotOuter);
        }

        styleRow.Children.Add(MakeToolbarDivider());

        Color[] palette =
        [
            Color.FromRgb(255, 59, 48),   // Red
            Color.FromRgb(255, 149, 0),   // Orange
            Color.FromRgb(255, 204, 0),   // Yellow
            Color.FromRgb(52, 199, 89),   // Green
            Color.FromRgb(10, 132, 255),  // Blue
            Color.FromRgb(255, 255, 255)  // White
        ];

        for (int i = 0; i < palette.Length; i++)
        {
            int idx = i;
            var col = palette[idx];
            var swatch = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(3, 0, 3, 0),
                Background = new SolidColorBrush(col),
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(idx == 0 ? 2.5 : 1),
                Cursor = Cursors.Hand
            };
            swatch.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                _strokeColor = col;
                for (int k = 0; k < _colorDots.Count; k++)
                    _colorDots[k].BorderThickness = new Thickness(k == idx ? 2.5 : 1);
            };
            _colorDots.Add(swatch);
            styleRow.Children.Add(swatch);
        }

        var subBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(240, 30, 32, 37)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 5, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed,
            Child = styleRow,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Opacity = 0.35 }
        };

        var container = new StackPanel
        {
            Visibility = Visibility.Collapsed
        };
        container.Children.Add(mainBarBorder);
        container.Children.Add(subBorder);

        return (container, subBorder);
    }

    private void AddToolBtn(StackPanel bar, AnnotationTool tool, string glyph, string tooltip, bool isTextLabel = false)
    {
        var txt = new TextBlock
        {
            Text = glyph,
            FontFamily = isTextLabel ? new FontFamily("Segoe UI Variable Display, Segoe UI") : new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = isTextLabel ? 14 : 14.5,
            FontWeight = isTextLabel ? FontWeights.Bold : FontWeights.Normal,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var btn = new Border
        {
            Width = 32,
            Height = 30,
            CornerRadius = new CornerRadius(5),
            Margin = new Thickness(1, 0, 1, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = txt
        };

        btn.MouseEnter += (_, _) =>
        {
            if (_activeTool != tool)
                btn.Background = new SolidColorBrush(Color.FromArgb(35, 255, 255, 255));
        };
        btn.MouseLeave += (_, _) =>
        {
            if (_activeTool != tool)
                btn.Background = Brushes.Transparent;
        };
        btn.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            CommitActiveTextBox();
            _activeTool = _activeTool == tool ? AnnotationTool.None : tool;
            RefreshToolHighlight();
        };

        _toolButtons[tool] = btn;
        bar.Children.Add(btn);
    }

    private static void AddActionBtn(StackPanel bar, string glyph, string tooltip, Color? tint, Action onClick)
    {
        var btn = new Border
        {
            Width = 32,
            Height = 30,
            CornerRadius = new CornerRadius(5),
            Margin = new Thickness(1, 0, 1, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
                Foreground = tint.HasValue ? new SolidColorBrush(tint.Value) : Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        btn.MouseEnter += (_, _) => btn.Background = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));
        btn.MouseLeave += (_, _) => btn.Background = Brushes.Transparent;
        btn.MouseLeftButtonDown += (_, e) => { e.Handled = true; onClick(); };
        bar.Children.Add(btn);
    }

    private static Border MakeToolbarDivider() => new()
    {
        Width = 1,
        Height = 18,
        Background = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
        Margin = new Thickness(5, 0, 5, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private void RefreshToolHighlight()
    {
        foreach (var (t, b) in _toolButtons)
        {
            b.Background = t == _activeTool
                ? new SolidColorBrush(Color.FromArgb(95, 18, 140, 255))
                : Brushes.Transparent;
        }
        _styleSubBar.Visibility = (_activeTool != AnnotationTool.None && _activeTool != AnnotationTool.Mosaic)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    #endregion

    #region Mouse & Selection Logic

    private int HitTestHandle(Point posDip)
    {
        if (!_hasSelection || _activeTool != AnnotationTool.None)
            return -1;

        for (int i = 0; i < 8; i++)
        {
            double hx = Canvas.GetLeft(_handleRects[i]) + 4.5;
            double hy = Canvas.GetTop(_handleRects[i]) + 4.5;
            if (Math.Abs(posDip.X - hx) <= 8 && Math.Abs(posDip.Y - hy) <= 8)
                return i;
        }
        return -1;
    }

    private void OnOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Right)
        {
            if (_hasSelection)
            {
                // Right-click resets current selection back to window/region picker
                ResetSelection();
            }
            else
            {
                CancelSnip();
            }
            return;
        }

        if (e.ChangedButton != MouseButton.Left)
            return;

        Point pos = e.GetPosition(_uiOverlayCanvas);
        CommitActiveTextBox();

        if (!_hasSelection)
        {
            _mouseDownDip = pos;
            if (!_windowSnapOnly)
            {
                _isDraggingNew = true;
                CaptureMouse();
            }
            else if (_hoveredWindowDip.HasValue)
            {
                _selectionDip = _hoveredWindowDip.Value;
                _hasSelection = true;
                _loupeCard.Visibility = Visibility.Collapsed;
                UpdateSelectionVisuals(showHandlesAndToolbar: true);
            }
            return;
        }

        // When an annotation tool is active and click is inside selection
        if (_activeTool != AnnotationTool.None && _selectionDip.Contains(pos))
        {
            StartAnnotationAt(pos);
            return;
        }

        int handle = HitTestHandle(pos);
        if (handle >= 0)
        {
            _activeResizeHandle = handle;
            _mouseDownDip = pos;
            _selectionAtDragStartDip = _selectionDip;
            _toolbarContainer.Visibility = Visibility.Collapsed;
            CaptureMouse();
            return;
        }

        if (_selectionDip.Contains(pos) && _activeTool == AnnotationTool.None)
        {
            _isMovingSelection = true;
            _mouseDownDip = pos;
            _selectionAtDragStartDip = _selectionDip;
            _toolbarContainer.Visibility = Visibility.Collapsed;
            CaptureMouse();
        }
    }

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        Point pos = e.GetPosition(_uiOverlayCanvas);

        if (_isDrawingShape)
        {
            UpdateAnnotationDrag(pos);
            return;
        }

        if (_isDraggingNew)
        {
            double dx = Math.Abs(pos.X - _mouseDownDip.X);
            double dy = Math.Abs(pos.Y - _mouseDownDip.Y);
            if (dx >= 4 || dy >= 4)
            {
                _hoveredWindowDip = null;
                _selectionDip = new Rect(_mouseDownDip, pos);
                UpdateSelectionVisuals(showHandlesAndToolbar: false);
            }
            UpdateLoupe(pos, _selectionDip.Width > 0 ? _selectionDip : (_hoveredWindowDip ?? Rect.Empty));
            return;
        }

        if (_activeResizeHandle >= 0)
        {
            _selectionDip = ComputeResizedRect(_selectionAtDragStartDip, _activeResizeHandle, pos - _mouseDownDip);
            UpdateSelectionVisuals(showHandlesAndToolbar: false);
            return;
        }

        if (_isMovingSelection)
        {
            Vector delta = pos - _mouseDownDip;
            double nx = Math.Clamp(_selectionAtDragStartDip.X + delta.X, 0, Math.Max(0, ActualWidth - _selectionAtDragStartDip.Width));
            double ny = Math.Clamp(_selectionAtDragStartDip.Y + delta.Y, 0, Math.Max(0, ActualHeight - _selectionAtDragStartDip.Height));
            _selectionDip = new Rect(nx, ny, _selectionAtDragStartDip.Width, _selectionAtDragStartDip.Height);
            UpdateSelectionVisuals(showHandlesAndToolbar: false);
            return;
        }

        if (!_hasSelection)
        {
            UpdateHoveredWindow(pos);
            UpdateLoupe(pos, _hoveredWindowDip ?? Rect.Empty);
        }
        else
        {
            int h = HitTestHandle(pos);
            if (h >= 0)
                Cursor = GetHandleCursor(h);
            else if (_selectionDip.Contains(pos))
                Cursor = _activeTool == AnnotationTool.None ? Cursors.SizeAll : Cursors.Cross;
            else
                Cursor = Cursors.Arrow;
        }
    }

    private void OnOverlayMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        if (_isDrawingShape)
        {
            FinishAnnotationDrag();
            return;
        }

        if (_isDraggingNew)
        {
            _isDraggingNew = false;
            ReleaseMouseCapture();

            Point pos = e.GetPosition(_uiOverlayCanvas);
            if (Math.Abs(pos.X - _mouseDownDip.X) < 4 && Math.Abs(pos.Y - _mouseDownDip.Y) < 4)
            {
                // Single click without drag -> Snap to hovered Win32 window
                if (_hoveredWindowDip.HasValue && _hoveredWindowDip.Value.Width >= 10)
                {
                    _selectionDip = _hoveredWindowDip.Value;
                    _hasSelection = true;
                }
            }
            else if (_selectionDip.Width >= 6 && _selectionDip.Height >= 6)
            {
                _hasSelection = true;
            }

            if (_hasSelection)
            {
                _loupeCard.Visibility = Visibility.Collapsed;
                UpdateSelectionVisuals(showHandlesAndToolbar: true);
            }
            return;
        }

        if (_activeResizeHandle >= 0 || _isMovingSelection)
        {
            _activeResizeHandle = -1;
            _isMovingSelection = false;
            ReleaseMouseCapture();
            UpdateSelectionVisuals(showHandlesAndToolbar: true);
        }
    }

    private void OnOverlayDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_hasSelection && _activeTool == AnnotationTool.None && _selectionDip.Contains(e.GetPosition(_uiOverlayCanvas)))
        {
            FinishWithCopy();
        }
    }

    private void UpdateHoveredWindow(Point posDip)
    {
        int screenPxX = _virtBoundsPx.X + (int)Math.Round(posDip.X * ScaleX);
        int screenPxY = _virtBoundsPx.Y + (int)Math.Round(posDip.Y * ScaleY);

        DetectedWindowRect? hit = null;
        foreach (var w in _windows)
        {
            if (screenPxX >= w.BoundsPx.X && screenPxX < w.BoundsPx.X + w.BoundsPx.Width &&
                screenPxY >= w.BoundsPx.Y && screenPxY < w.BoundsPx.Y + w.BoundsPx.Height)
            {
                hit = w;
                break;
            }
        }

        if (hit.HasValue)
        {
            Rect dip = PxRectToDip(hit.Value.BoundsPx);
            dip.Intersect(new Rect(0, 0, ActualWidth, ActualHeight));
            _hoveredWindowDip = dip;
            _hoveredWindowTitle = hit.Value.Title;
            _holeGeo.Rect = dip;

            _selectionBorder.Visibility = Visibility.Visible;
            _selectionBorder.Width = dip.Width;
            _selectionBorder.Height = dip.Height;
            Canvas.SetLeft(_selectionBorder, dip.X);
            Canvas.SetTop(_selectionBorder, dip.Y);

            var px = DipRectToBmpPx(dip);
            string titlePart = string.IsNullOrWhiteSpace(_hoveredWindowTitle)
                ? ""
                : $" · {(_hoveredWindowTitle.Length > 34 ? _hoveredWindowTitle[..34] + "…" : _hoveredWindowTitle)}";
            _sizeBadgeText.Text = $"{px.Width} × {px.Height} px{titlePart}";
            _sizeBadge.Visibility = Visibility.Visible;
            Canvas.SetLeft(_sizeBadge, Math.Max(4, dip.X));
            Canvas.SetTop(_sizeBadge, dip.Y >= 30 ? dip.Y - 28 : dip.Y + 6);
        }
        else
        {
            _hoveredWindowDip = null;
            _holeGeo.Rect = new Rect(0, 0, 0, 0);
            _selectionBorder.Visibility = Visibility.Collapsed;
            _sizeBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateLoupe(Point posDip, Rect activeRectDip)
    {
        int bx = Math.Clamp((int)Math.Round(posDip.X * ScaleX), 0, _screenBmp.PixelWidth - 1);
        int by = Math.Clamp((int)Math.Round(posDip.Y * ScaleY), 0, _screenBmp.PixelHeight - 1);

        int idx = by * _stride + bx * 4;
        byte b = _rawPixelsBgra[idx];
        byte g = _rawPixelsBgra[idx + 1];
        byte r = _rawPixelsBgra[idx + 2];
        _currentHexColor = $"#{r:X2}{g:X2}{b:X2}";

        _loupeColorSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
        _loupeHexText.Text = _currentHexColor;

        if (activeRectDip.Width > 0)
        {
            var px = DipRectToBmpPx(activeRectDip);
            _loupeCoordText.Text = $"{px.Width} × {px.Height}  ({bx}, {by})";
        }
        else
        {
            _loupeCoordText.Text = $"({bx}, {by})";
        }

        // Crop 31x23 region around cursor for crisp zoomed loupe
        int cropW = 31, cropH = 23;
        int cx = Math.Clamp(bx - cropW / 2, 0, Math.Max(0, _screenBmp.PixelWidth - cropW));
        int cy = Math.Clamp(by - cropH / 2, 0, Math.Max(0, _screenBmp.PixelHeight - cropH));
        if (cx + cropW <= _screenBmp.PixelWidth && cy + cropH <= _screenBmp.PixelHeight)
        {
            _loupeImage.Source = new CroppedBitmap(_screenBmp, new Int32Rect(cx, cy, cropW, cropH));
        }

        _loupeCard.Visibility = Visibility.Visible;
        double lx = posDip.X + 20;
        double ly = posDip.Y + 22;
        if (lx + 145 > ActualWidth) lx = posDip.X - 148;
        if (ly + 175 > ActualHeight) ly = posDip.Y - 178;
        Canvas.SetLeft(_loupeCard, Math.Max(4, lx));
        Canvas.SetTop(_loupeCard, Math.Max(4, ly));
    }

    private void UpdateSelectionVisuals(bool showHandlesAndToolbar)
    {
        _holeGeo.Rect = _selectionDip;

        _selectionBorder.Visibility = Visibility.Visible;
        _selectionBorder.Width = _selectionDip.Width;
        _selectionBorder.Height = _selectionDip.Height;
        Canvas.SetLeft(_selectionBorder, _selectionDip.X);
        Canvas.SetTop(_selectionBorder, _selectionDip.Y);

        var px = DipRectToBmpPx(_selectionDip);
        _sizeBadgeText.Text = $"{px.Width} × {px.Height} px";
        _sizeBadge.Visibility = Visibility.Visible;
        Canvas.SetLeft(_sizeBadge, Math.Max(4, _selectionDip.X));
        Canvas.SetTop(_sizeBadge, _selectionDip.Y >= 30 ? _selectionDip.Y - 28 : _selectionDip.Y + 6);

        Point[] pts =
        [
            new(_selectionDip.Left, _selectionDip.Top),
            new(_selectionDip.Left + _selectionDip.Width / 2, _selectionDip.Top),
            new(_selectionDip.Right, _selectionDip.Top),
            new(_selectionDip.Left, _selectionDip.Top + _selectionDip.Height / 2),
            new(_selectionDip.Right, _selectionDip.Top + _selectionDip.Height / 2),
            new(_selectionDip.Left, _selectionDip.Bottom),
            new(_selectionDip.Left + _selectionDip.Width / 2, _selectionDip.Bottom),
            new(_selectionDip.Right, _selectionDip.Bottom)
        ];

        for (int i = 0; i < 8; i++)
        {
            _handleRects[i].Visibility = showHandlesAndToolbar ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetLeft(_handleRects[i], pts[i].X - 4.5);
            Canvas.SetTop(_handleRects[i], pts[i].Y - 4.5);
        }

        if (showHandlesAndToolbar)
        {
            _toolbarContainer.Visibility = Visibility.Visible;
            _toolbarContainer.UpdateLayout();
            double tbW = Math.Max(410, _toolbarContainer.ActualWidth);
            double tbH = Math.Max(44, _toolbarContainer.ActualHeight);

            double tx = Math.Clamp(_selectionDip.Right - tbW, 8, Math.Max(8, ActualWidth - tbW - 8));
            double ty = _selectionDip.Bottom + 8;
            if (ty + tbH + 40 > ActualHeight)
            {
                ty = _selectionDip.Top >= tbH + 12 ? _selectionDip.Top - tbH - 8 : Math.Max(8, _selectionDip.Bottom - tbH - 8);
            }
            Canvas.SetLeft(_toolbarContainer, tx);
            Canvas.SetTop(_toolbarContainer, ty);
        }
        else
        {
            _toolbarContainer.Visibility = Visibility.Collapsed;
        }
    }

    private Rect ComputeResizedRect(Rect orig, int handle, Vector d)
    {
        double l = orig.Left, t = orig.Top, r = orig.Right, b = orig.Bottom;
        if (handle is 0 or 3 or 5) l += d.X;
        if (handle is 2 or 4 or 7) r += d.X;
        if (handle is 0 or 1 or 2) t += d.Y;
        if (handle is 5 or 6 or 7) b += d.Y;

        double x1 = Math.Clamp(Math.Min(l, r), 0, ActualWidth - 8);
        double y1 = Math.Clamp(Math.Min(t, b), 0, ActualHeight - 8);
        double x2 = Math.Clamp(Math.Max(l, r), x1 + 8, ActualWidth);
        double y2 = Math.Clamp(Math.Max(t, b), y1 + 8, ActualHeight);
        return new Rect(new Point(x1, y1), new Point(x2, y2));
    }

    private void ResetSelection()
    {
        CommitActiveTextBox();
        _hasSelection = false;
        _activeTool = AnnotationTool.None;
        _stepCounter = 1;
        _undoStack.Clear();
        _annotationCanvas.Children.Clear();
        RefreshToolHighlight();
        _toolbarContainer.Visibility = Visibility.Collapsed;
        foreach (var h in _handleRects) h.Visibility = Visibility.Collapsed;
        Cursor = Cursors.Cross;
    }

    #endregion

    #region Annotations (Rect, Ellipse, Arrow, Pen, StepBadge, Text, Mosaic)

    private void StartAnnotationAt(Point pos)
    {
        var brush = new SolidColorBrush(_strokeColor);
        brush.Freeze();

        if (_activeTool == AnnotationTool.StepBadge)
        {
            var badge = CreateStepBadgeElement(_stepCounter++, pos, brush);
            _annotationCanvas.Children.Add(badge);
            _undoStack.Push(badge);
            return;
        }

        if (_activeTool == AnnotationTool.Text)
        {
            CreateInlineTextBox(pos, brush);
            return;
        }

        _isDrawingShape = true;
        _drawStartDip = pos;
        CaptureMouse();

        switch (_activeTool)
        {
            case AnnotationTool.Rectangle:
                var rect = new Rectangle
                {
                    Stroke = brush,
                    StrokeThickness = _strokeThickness,
                    RadiusX = 2,
                    RadiusY = 2
                };
                Canvas.SetLeft(rect, pos.X);
                Canvas.SetTop(rect, pos.Y);
                _currentPreviewElement = rect;
                _annotationCanvas.Children.Add(rect);
                break;

            case AnnotationTool.Ellipse:
                var el = new Ellipse
                {
                    Stroke = brush,
                    StrokeThickness = _strokeThickness
                };
                Canvas.SetLeft(el, pos.X);
                Canvas.SetTop(el, pos.Y);
                _currentPreviewElement = el;
                _annotationCanvas.Children.Add(el);
                break;

            case AnnotationTool.Arrow:
                var arrowPath = new Path
                {
                    Fill = brush,
                    Stroke = brush,
                    StrokeThickness = 1
                };
                _currentPreviewElement = arrowPath;
                _annotationCanvas.Children.Add(arrowPath);
                break;

            case AnnotationTool.Pen:
                _currentPenLine = new Polyline
                {
                    Stroke = brush,
                    StrokeThickness = _strokeThickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                _currentPenLine.Points.Add(pos);
                _currentPreviewElement = _currentPenLine;
                _annotationCanvas.Children.Add(_currentPenLine);
                break;

            case AnnotationTool.Mosaic:
                var mosaicImg = new Image { Stretch = Stretch.Fill };
                RenderOptions.SetBitmapScalingMode(mosaicImg, BitmapScalingMode.NearestNeighbor);
                _currentPreviewElement = mosaicImg;
                _annotationCanvas.Children.Add(mosaicImg);
                break;
        }
    }

    private void UpdateAnnotationDrag(Point rawPos)
    {
        Point pos = new(
            Math.Clamp(rawPos.X, _selectionDip.Left, _selectionDip.Right),
            Math.Clamp(rawPos.Y, _selectionDip.Top, _selectionDip.Bottom));

        Rect box = new(_drawStartDip, pos);

        switch (_activeTool)
        {
            case AnnotationTool.Rectangle when _currentPreviewElement is Rectangle r:
                Canvas.SetLeft(r, box.X);
                Canvas.SetTop(r, box.Y);
                r.Width = box.Width;
                r.Height = box.Height;
                break;

            case AnnotationTool.Ellipse when _currentPreviewElement is Ellipse el:
                Canvas.SetLeft(el, box.X);
                Canvas.SetTop(el, box.Y);
                el.Width = box.Width;
                el.Height = box.Height;
                break;

            case AnnotationTool.Arrow when _currentPreviewElement is Path ap:
                ap.Data = BuildArrowGeometry(_drawStartDip, pos, _strokeThickness);
                break;

            case AnnotationTool.Pen when _currentPenLine is not null:
                _currentPenLine.Points.Add(pos);
                break;

            case AnnotationTool.Mosaic when _currentPreviewElement is Image mImg && box.Width >= 4 && box.Height >= 4:
                Canvas.SetLeft(mImg, box.X);
                Canvas.SetTop(mImg, box.Y);
                mImg.Width = box.Width;
                mImg.Height = box.Height;
                mImg.Source = CreateMosaicBitmap(box);
                break;
        }
    }

    private void FinishAnnotationDrag()
    {
        _isDrawingShape = false;
        ReleaseMouseCapture();

        if (_currentPreviewElement is not null)
        {
            _undoStack.Push(_currentPreviewElement);
            _currentPreviewElement = null;
            _currentPenLine = null;
        }
    }

    private BitmapSource CreateMosaicBitmap(Rect dipBox)
    {
        var px = DipRectToBmpPx(dipBox);
        var cropped = new CroppedBitmap(_screenBmp, px);
        // Downscale by 14x then NearestNeighbor upscale => instant crisp pixelation mosaic!
        int smallW = Math.Max(2, px.Width / 14);
        int smallH = Math.Max(2, px.Height / 14);
        var tb = new TransformedBitmap(cropped, new ScaleTransform((double)smallW / px.Width, (double)smallH / px.Height));
        tb.Freeze();
        return tb;
    }

    private static Geometry BuildArrowGeometry(Point start, Point end, double thickness)
    {
        Vector dir = end - start;
        double len = dir.Length;
        if (len < 3)
            return new LineGeometry(start, end);

        dir.Normalize();
        Vector perp = new(-dir.Y, dir.X);

        double headLen = Math.Min(len * 0.65, 10 + thickness * 2.8);
        double headHalfW = 4.5 + thickness * 1.45;
        double shaftEndHalfW = thickness * 0.55;
        double shaftStartHalfW = Math.Max(1.0, thickness * 0.22);

        Point neck = end - dir * headLen;
        var fig = new PathFigure { StartPoint = start + perp * shaftStartHalfW, IsClosed = true, IsFilled = true };
        fig.Segments.Add(new LineSegment(neck + perp * shaftEndHalfW, true));
        fig.Segments.Add(new LineSegment(neck + perp * headHalfW, true));
        fig.Segments.Add(new LineSegment(end, true));
        fig.Segments.Add(new LineSegment(neck - perp * headHalfW, true));
        fig.Segments.Add(new LineSegment(neck - perp * shaftEndHalfW, true));
        fig.Segments.Add(new LineSegment(start - perp * shaftStartHalfW, true));

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    private static Border CreateStepBadgeElement(int number, Point centerDip, Brush fill)
    {
        var badge = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = fill,
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(2),
            Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.45 },
            Child = new TextBlock
            {
                Text = number.ToString(),
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Canvas.SetLeft(badge, centerDip.X - 13);
        Canvas.SetTop(badge, centerDip.Y - 13);
        return badge;
    }

    private void CreateInlineTextBox(Point pos, Brush fg)
    {
        var tb = new TextBox
        {
            MinWidth = 90,
            FontSize = 14 + _strokeThickness * 1.4,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            CaretBrush = fg,
            Background = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(180, 0, 183, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 2, 4, 2),
            AcceptsReturn = false
        };
        Canvas.SetLeft(tb, pos.X);
        Canvas.SetTop(tb, pos.Y - 10);
        _annotationCanvas.IsHitTestVisible = true;
        _annotationCanvas.Children.Add(tb);
        _activeTextBox = tb;
        tb.Focus();

        tb.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitActiveTextBox();
                Focus();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _annotationCanvas.Children.Remove(tb);
                _activeTextBox = null;
                _annotationCanvas.IsHitTestVisible = false;
                Focus();
            }
        };
    }

    private void CommitActiveTextBox()
    {
        if (_activeTextBox is null)
            return;

        var tb = _activeTextBox;
        _activeTextBox = null;
        double x = Canvas.GetLeft(tb);
        double y = Canvas.GetTop(tb);
        string text = tb.Text.Trim();
        _annotationCanvas.Children.Remove(tb);
        _annotationCanvas.IsHitTestVisible = false;

        if (string.IsNullOrEmpty(text))
            return;

        var block = new TextBlock
        {
            Text = text,
            FontSize = tb.FontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = tb.Foreground,
            Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Opacity = 0.65, Color = Colors.Black }
        };
        Canvas.SetLeft(block, x + 4);
        Canvas.SetTop(block, y + 2);
        _annotationCanvas.Children.Add(block);
        _undoStack.Push(block);
    }

    private void UndoLastAnnotation()
    {
        CommitActiveTextBox();
        if (_undoStack.TryPop(out var el))
        {
            _annotationCanvas.Children.Remove(el);
            if (_stepCounter > 1 && el is Border { Width: 26, Height: 26 })
                _stepCounter--;
        }
    }

    #endregion

    #region Export (Copy / Save / Pin) & Keyboard Shortcuts

    private BitmapSource RenderCroppedResultBitmap()
    {
        CommitActiveTextBox();
        var cropPx = DipRectToBmpPx(_selectionDip);

        // Fast path when no annotations exist: pure lossless pixel crop!
        if (_annotationCanvas.Children.Count == 0)
        {
            var pure = new CroppedBitmap(_screenBmp, cropPx);
            pure.Freeze();
            return pure;
        }

        double dpiX = 96.0 * ScaleX;
        double dpiY = 96.0 * ScaleY;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var baseCrop = new CroppedBitmap(_screenBmp, cropPx);
            dc.DrawImage(baseCrop, new Rect(0, 0, _selectionDip.Width, _selectionDip.Height));

            var vb = new VisualBrush(_annotationCanvas)
            {
                Viewbox = _selectionDip,
                ViewboxUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.Fill
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, _selectionDip.Width, _selectionDip.Height));
        }

        var rtb = new RenderTargetBitmap(cropPx.Width, cropPx.Height, dpiX, dpiY, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private void FinishWithCopy()
    {
        if (!_hasSelection) return;
        var resultBmp = RenderCroppedResultBitmap();
        Clipboard.SetImage(resultBmp);
        CompletionMessage = $"Đã sao chép ảnh ({resultBmp.PixelWidth}×{resultBmp.PixelHeight} px) vào Clipboard.";
        DialogResult = true;
        Close();
    }

    private void FinishWithSave()
    {
        if (!_hasSelection) return;
        var resultBmp = RenderCroppedResultBitmap();

        Topmost = false;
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
            enc.Frames.Add(BitmapFrame.Create(resultBmp));
            enc.Save(fs);
            Clipboard.SetImage(resultBmp);
            CompletionMessage = $"Đã lưu {System.IO.Path.GetFileName(dlg.FileName)} & chép vào Clipboard.";
            DialogResult = true;
            Close();
            return;
        }
        Topmost = true;
    }

    private void FinishWithPin()
    {
        if (!_hasSelection) return;
        var resultBmp = RenderCroppedResultBitmap();
        double screenDipLeft = Left + _selectionDip.Left;
        double screenDipTop = Top + _selectionDip.Top;

        var pinWin = new PinnedImageWindow(resultBmp, screenDipLeft, screenDipTop, _selectionDip.Width, _selectionDip.Height);
        pinWin.Show();

        CompletionMessage = "Đã ghim ảnh nổi lên màn hình (lăn chuột thu phóng, chuột phải để lưu/đóng).";
        DialogResult = true;
        Close();
    }

    private void CancelSnip()
    {
        DialogResult = false;
        Close();
    }

    private void OnOverlayKeyDown(object sender, KeyEventArgs e)
    {
        if (_activeTextBox is not null)
            return;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelSnip();
        }
        else if (e.Key == Key.Enter && _hasSelection)
        {
            e.Handled = true;
            FinishWithCopy();
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.None && !_hasSelection)
        {
            e.Handled = true;
            Clipboard.SetText(_currentHexColor);
            CompletionMessage = $"Đã sao chép mã màu {_currentHexColor} vào Clipboard.";
            DialogResult = true;
            Close();
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _hasSelection)
        {
            e.Handled = true;
            FinishWithCopy();
        }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && _hasSelection)
        {
            e.Handled = true;
            UndoLastAnnotation();
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && _hasSelection)
        {
            e.Handled = true;
            FinishWithSave();
        }
        else if (e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.Control && _hasSelection)
        {
            e.Handled = true;
            FinishWithPin();
        }
    }

    #endregion
}
