using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using LegionCtl.Models;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;
using Color = Windows.UI.Color;
using Point = Windows.Foundation.Point;
using Rect = Windows.Foundation.Rect;
using XamlImage = Microsoft.UI.Xaml.Controls.Image;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;
using XamlRectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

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
    private sealed class AnnotationRecord
    {
        public required AnnotationTool Tool { get; init; }
        public required UIElement VisualElement { get; init; }
        public required Color Color { get; init; }
        public double ThicknessDip { get; init; }
        public Rect BoundsDip { get; set; }
        public Point StartDip { get; init; }
        public Point EndDip { get; set; }
        public List<Point> PenPointsDip { get; } = [];
        public int StepNumber { get; init; }
        public string TextContent { get; init; } = string.Empty;
        public double FontSizeDip { get; init; }
    }

    private delegate IntPtr OverlayWndProcDelegate(IntPtr hWnd, uint msg, nuint wParam, nint lParam);
    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, long dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProcW(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static readonly IntPtr HwndTopMost = new(-1);
    private const int GWLP_WNDPROC = -4;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const uint WM_NCCALCSIZE = 0x0083;
    private const uint WM_NCHITTEST = 0x0084;
    private const long WS_POPUP = 0x80000000L;
    private const long WS_VISIBLE = 0x10000000L;
    private const long WS_EX_TOPMOST = 0x00000008L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const uint SwpFrameChangedAndShow = 0x0020 | 0x0040;

    private OverlayWndProcDelegate? _wndProcDelegate;
    private IntPtr _origWndProc;

    private readonly TaskCompletionSource<bool> _tcs = new();
    private bool _completedOk;

    private readonly IntPtr _hwnd;
    private readonly Bitmap _screenGdiBmp;
    private readonly byte[] _rawPixelsBgra;
    private readonly int _stride;
    private readonly int _bmpWidth;
    private readonly int _bmpHeight;
    private readonly RectInt32 _virtBoundsPx;
    private readonly List<DetectedWindowRect> _windows;
    private readonly bool _windowSnapOnly;

    private readonly Grid _rootGrid;
    private readonly XamlRectangle _dimTop;
    private readonly XamlRectangle _dimBottom;
    private readonly XamlRectangle _dimLeft;
    private readonly XamlRectangle _dimRight;

    private readonly Canvas _annotationCanvas;
    private readonly Canvas _uiOverlayCanvas;
    private readonly Border _selectionBorder;
    private readonly Border _sizeBadge;
    private readonly TextBlock _sizeBadgeText;

    // Magnifier Loupe
    private readonly Border _loupeCard;
    private readonly WriteableBitmap _loupeWb;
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

    private readonly XamlRectangle[] _handleRects = new XamlRectangle[8];

    // Selection State
    private bool _hasSelection;
    private bool _isDraggingNew;
    private bool _isMovingSelection;
    private int _activeResizeHandle = -1;
    private Point _pointerDownDip;
    private Rect _selectionDip;
    private Rect _selectionAtDragStartDip;
    private Rect? _hoveredWindowDip;
    private string _hoveredWindowTitle = string.Empty;

    // Annotation State
    private AnnotationTool _activeTool = AnnotationTool.None;
    private Color _strokeColor = Color.FromArgb(255, 255, 59, 48);
    private double _strokeThickness = 3.0;
    private int _stepCounter = 1;
    private readonly Stack<AnnotationRecord> _undoStack = new();

    private bool _isDrawingShape;
    private AnnotationRecord? _activeRecord;
    private Polyline? _currentPenLine;
    private TextBox? _activeTextBox;

    public string CompletionMessage { get; private set; } = string.Empty;

    public SnipOverlayWindow(
        Bitmap screenGdiBmp,
        RectInt32 virtBoundsPx,
        List<DetectedWindowRect> windows,
        bool windowSnapOnly)
    {
        _screenGdiBmp = screenGdiBmp;
        _bmpWidth = screenGdiBmp.Width;
        _bmpHeight = screenGdiBmp.Height;
        _virtBoundsPx = virtBoundsPx;
        _windows = windows;
        _windowSnapOnly = windowSnapOnly;

        _stride = _bmpWidth * 4;
        _rawPixelsBgra = new byte[_stride * _bmpHeight];
        var lockData = _screenGdiBmp.LockBits(new System.Drawing.Rectangle(0, 0, _bmpWidth, _bmpHeight), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < _bmpHeight; y++)
                Marshal.Copy(lockData.Scan0 + y * lockData.Stride, _rawPixelsBgra, y * _stride, _stride);
        }
        finally
        {
            _screenGdiBmp.UnlockBits(lockData);
        }

        Title = "Chụp màn hình — Legion Control";
        _hwnd = WindowNative.GetWindowHandle(this);

        // FullScreen presenter removes OverlappedPresenter's 8-12px corner/edge resize hit-test dead zones
        AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        AppWindow.IsShownInSwitchers = false;

        _wndProcDelegate = OverlayWndProc;
        _origWndProc = SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));

        _rootGrid = new Grid
        {
            Background = new SolidColorBrush(Colors.Black),
            IsTabStop = true
        };

        var screenWb = new WriteableBitmap(_bmpWidth, _bmpHeight);
        using (var s = screenWb.PixelBuffer.AsStream())
        {
            s.Write(_rawPixelsBgra, 0, _rawPixelsBgra.Length);
        }
        screenWb.Invalidate();

        var bgImage = new XamlImage
        {
            Source = screenWb,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _rootGrid.Children.Add(bgImage);

        // 4 Dimming bands around clear selection hole
        var dimCanvas = new Canvas { IsHitTestVisible = false };
        var dimBrush = new SolidColorBrush(Color.FromArgb(128, 0, 0, 0));
        _dimTop = new XamlRectangle { Fill = dimBrush };
        _dimBottom = new XamlRectangle { Fill = dimBrush };
        _dimLeft = new XamlRectangle { Fill = dimBrush };
        _dimRight = new XamlRectangle { Fill = dimBrush };
        dimCanvas.Children.Add(_dimTop);
        dimCanvas.Children.Add(_dimBottom);
        dimCanvas.Children.Add(_dimLeft);
        dimCanvas.Children.Add(_dimRight);
        _rootGrid.Children.Add(dimCanvas);

        _annotationCanvas = new Canvas { Background = new SolidColorBrush(Colors.Transparent), IsHitTestVisible = false };
        _rootGrid.Children.Add(_annotationCanvas);

        _uiOverlayCanvas = new Canvas { Background = new SolidColorBrush(Colors.Transparent) };
        _rootGrid.Children.Add(_uiOverlayCanvas);

        _selectionBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0, 183, 255)),
            BorderThickness = new Thickness(2),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _uiOverlayCanvas.Children.Add(_selectionBorder);

        for (int i = 0; i < 8; i++)
        {
            var h = new XamlRectangle
            {
                Width = 9,
                Height = 9,
                Fill = new SolidColorBrush(Colors.White),
                Stroke = new SolidColorBrush(Color.FromArgb(255, 0, 150, 255)),
                StrokeThickness = 1.5,
                RadiusX = 2,
                RadiusY = 2,
                Visibility = Visibility.Collapsed
            };
            _handleRects[i] = h;
            _uiOverlayCanvas.Children.Add(h);
        }

        _sizeBadgeText = new TextBlock
        {
            Foreground = new SolidColorBrush(Colors.White),
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        _sizeBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 22, 24, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _sizeBadgeText
        };
        _uiOverlayCanvas.Children.Add(_sizeBadge);

        _loupeWb = new WriteableBitmap(31, 23);
        (_loupeCard, _loupeColorSwatch, _loupeHexText, _loupeCoordText) = BuildLoupeCard(_loupeWb);
        _uiOverlayCanvas.Children.Add(_loupeCard);

        (_toolbarContainer, _styleSubBar) = BuildFloatingToolbar();
        _uiOverlayCanvas.Children.Add(_toolbarContainer);

        Content = _rootGrid;

        _rootGrid.Loaded += (_, _) => EnforceEdgeToEdgeClientBounds();
        _rootGrid.SizeChanged += (_, _) => UpdateDimBands(_hasSelection ? _selectionDip : (_hoveredWindowDip ?? new Rect(0, 0, 0, 0)));
        _rootGrid.PointerPressed += OnOverlayPointerPressed;
        _rootGrid.PointerMoved += OnOverlayPointerMoved;
        _rootGrid.PointerReleased += OnOverlayPointerReleased;
        _rootGrid.DoubleTapped += OnOverlayDoubleTapped;
        _rootGrid.KeyDown += OnOverlayKeyDown;

        Closed += (_, _) =>
        {
            if (_origWndProc != IntPtr.Zero && _hwnd != IntPtr.Zero)
            {
                SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, _origWndProc);
                _origWndProc = IntPtr.Zero;
            }
            _screenGdiBmp.Dispose();
            _tcs.TrySetResult(_completedOk);
        };
    }

    private IntPtr OverlayWndProc(IntPtr hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_NCCALCSIZE)
            return IntPtr.Zero; // 0px non-client frame on all 4 edges & corners

        if (msg == WM_NCHITTEST)
            return new IntPtr(1); // HTCLIENT everywhere, including (0,0) and all 4 corners

        return CallWindowProcW(_origWndProc, hWnd, msg, wParam, lParam);
    }

    public Task<bool> ShowAndWaitAsync()
    {
        int cornerNone = 1; // DWMWCP_DONOTROUND — true edge-to-edge fullscreen with 0px border inset
        DwmSetWindowAttribute(_hwnd, 33, ref cornerNone, sizeof(int));

        Activate();
        EnforceEdgeToEdgeClientBounds();
        SetForegroundWindow(_hwnd);
        _rootGrid.Focus(FocusState.Programmatic);
        return _tcs.Task;
    }

    private void EnforceEdgeToEdgeClientBounds()
    {
        SetWindowLongPtrW(_hwnd, GWL_STYLE, WS_POPUP | WS_VISIBLE);
        SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, WS_EX_TOPMOST | WS_EX_TOOLWINDOW);
        SetWindowPos(_hwnd, HwndTopMost, _virtBoundsPx.X, _virtBoundsPx.Y, _virtBoundsPx.Width, _virtBoundsPx.Height, SwpFrameChangedAndShow);

        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            nonClient.ClearAllRegionRects();
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, [new RectInt32(0, 0, _virtBoundsPx.Width, _virtBoundsPx.Height)]);
        }
        catch { }

        EnumChildWindows(_hwnd, (childHwnd, _) =>
        {
            SetWindowPos(childHwnd, IntPtr.Zero, 0, 0, _virtBoundsPx.Width, _virtBoundsPx.Height, 0x0014 /* SWP_NOZORDER | SWP_NOACTIVATE */);
            return true;
        }, IntPtr.Zero);
    }

    private double ScaleX => _rootGrid.ActualWidth > 1 ? _bmpWidth / _rootGrid.ActualWidth : 1.0;
    private double ScaleY => _rootGrid.ActualHeight > 1 ? _bmpHeight / _rootGrid.ActualHeight : 1.0;

    private Rect PxRectToDip(RectInt32 rPx)
    {
        double sx = ScaleX;
        double sy = ScaleY;
        return new Rect(
            (rPx.X - _virtBoundsPx.X) / sx,
            (rPx.Y - _virtBoundsPx.Y) / sy,
            rPx.Width / sx,
            rPx.Height / sy);
    }

    private RectInt32 DipRectToBmpPx(Rect rDip)
    {
        double sx = ScaleX;
        double sy = ScaleY;
        int x = Math.Clamp((int)Math.Round(rDip.X * sx), 0, _bmpWidth - 1);
        int y = Math.Clamp((int)Math.Round(rDip.Y * sy), 0, _bmpHeight - 1);
        int w = Math.Clamp((int)Math.Round(rDip.Width * sx), 1, _bmpWidth - x);
        int h = Math.Clamp((int)Math.Round(rDip.Height * sy), 1, _bmpHeight - y);
        return new RectInt32(x, y, w, h);
    }

    private void UpdateDimBands(Rect hole)
    {
        double W = Math.Max(0, _rootGrid.ActualWidth);
        double H = Math.Max(0, _rootGrid.ActualHeight);

        if (hole.Width <= 0 || hole.Height <= 0)
        {
            Canvas.SetLeft(_dimTop, 0); Canvas.SetTop(_dimTop, 0);
            _dimTop.Width = W; _dimTop.Height = H;
            _dimBottom.Width = _dimLeft.Width = _dimRight.Width = 0;
            return;
        }

        double l = Math.Clamp(hole.Left, 0, W);
        double t = Math.Clamp(hole.Top, 0, H);
        double r = Math.Clamp(hole.Right, l, W);
        double b = Math.Clamp(hole.Bottom, t, H);

        Canvas.SetLeft(_dimTop, 0); Canvas.SetTop(_dimTop, 0);
        _dimTop.Width = W; _dimTop.Height = t;

        Canvas.SetLeft(_dimBottom, 0); Canvas.SetTop(_dimBottom, b);
        _dimBottom.Width = W; _dimBottom.Height = Math.Max(0, H - b);

        Canvas.SetLeft(_dimLeft, 0); Canvas.SetTop(_dimLeft, t);
        _dimLeft.Width = l; _dimLeft.Height = Math.Max(0, b - t);

        Canvas.SetLeft(_dimRight, r); Canvas.SetTop(_dimRight, t);
        _dimRight.Width = Math.Max(0, W - r); _dimRight.Height = Math.Max(0, b - t);
    }

    #region Loupe & Floating Toolbar Construction

    private static (Border Card, Border Swatch, TextBlock Hex, TextBlock Coord) BuildLoupeCard(WriteableBitmap loupeWb)
    {
        var img = new XamlImage { Source = loupeWb, Width = 124, Height = 92, Stretch = Stretch.Fill };
        var imgGrid = new Grid { Width = 124, Height = 92 };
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
            Foreground = new SolidColorBrush(Color.FromArgb(255, 210, 215, 222)),
            FontSize = 11
        };

        var swatch = new Border
        {
            Width = 13,
            Height = 13,
            CornerRadius = new CornerRadius(3),
            BorderBrush = new SolidColorBrush(Colors.White),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };

        var hexTxt = new TextBlock
        {
            Foreground = new SolidColorBrush(Colors.White),
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(swatch);
        row.Children.Add(hexTxt);

        var hintTxt = new TextBlock
        {
            Text = Loc.T("Nhấn C chép màu · Esc hủy", "Press C to copy HEX · Esc to cancel"),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 145, 152, 162)),
            FontSize = 10
        };

        var infoPanel = new StackPanel { Padding = new Thickness(8, 6, 8, 6), Spacing = 3 };
        infoPanel.Children.Add(coordTxt);
        infoPanel.Children.Add(row);
        infoPanel.Children.Add(hintTxt);

        var outerStack = new StackPanel();
        outerStack.Children.Add(imgGrid);
        outerStack.Children.Add(infoPanel);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(242, 24, 26, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = outerStack
        };

        return (card, swatch, hexTxt, coordTxt);
    }

    private (StackPanel Container, Border StyleSubBar) BuildFloatingToolbar()
    {
        var mainBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };

        AddToolBtn(mainBar, AnnotationTool.Rectangle, "\uE739", Loc.T("Khung chữ nhật", "Rectangle"));
        AddToolBtn(mainBar, AnnotationTool.Ellipse, "\uEA3A", Loc.T("Khoanh tròn / Elip", "Ellipse"));
        AddToolBtn(mainBar, AnnotationTool.Arrow, "\uE72A", Loc.T("Mũi tên chỉ dẫn", "Arrow"));
        AddToolBtn(mainBar, AnnotationTool.Pen, "\uEE56", Loc.T("Bút vẽ tự do", "Freehand Pen"));
        AddToolBtn(mainBar, AnnotationTool.StepBadge, "①", Loc.T("Đánh số thứ tự (1, 2, 3...)", "Step Counter (1, 2, 3...)"), isTextLabel: true);
        AddToolBtn(mainBar, AnnotationTool.Text, "T", Loc.T("Chèn văn bản", "Text"), isTextLabel: true);
        AddToolBtn(mainBar, AnnotationTool.Mosaic, "\uE80A", Loc.T("Làm mờ thông tin nhạy cảm (Mosaic)", "Mosaic Pixelate Blur"));

        mainBar.Children.Add(MakeToolbarDivider());

        AddActionBtn(mainBar, "\uE7A7", Loc.T("Hoàn tác (Ctrl+Z)", "Undo (Ctrl+Z)"), null, UndoLastAnnotation);
        AddActionBtn(mainBar, "\uE718", Loc.T("Ghim ảnh nổi trên màn hình (Ctrl+P)", "Pin to Screen (Ctrl+P)"), null, FinishWithPin);
        AddActionBtn(mainBar, "\uE74E", Loc.T("Lưu thành file PNG (Ctrl+S)", "Save as PNG (Ctrl+S)"), null, FinishWithSave);
        AddActionBtn(mainBar, "\uE711", Loc.T("Hủy chụp (Esc)", "Cancel (Esc)"), Color.FromArgb(255, 255, 115, 115), CancelSnip);

        // Primary Copy/Done button
        var doneStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        doneStack.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 12, Foreground = new SolidColorBrush(Colors.White) });
        doneStack.Children.Add(new TextBlock
        {
            Text = "Copy",
            Foreground = new SolidColorBrush(Colors.White),
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var doneBtn = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 18, 132, 255)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(4, 0, 0, 0),
            Child = doneStack
        };
        ToolTipService.SetToolTip(doneBtn, Loc.T("Sao chép vào Clipboard (Enter / Nhấp đúp)", "Copy to Clipboard (Enter / Double-click)"));
        doneBtn.PointerPressed += (_, e) => { e.Handled = true; FinishWithCopy(); };
        mainBar.Children.Add(doneBtn);

        var mainBarBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(245, 30, 32, 37)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 5, 6, 5),
            Child = mainBar
        };

        var styleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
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
                Background = idx == 1 ? new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)) : new SolidColorBrush(Colors.Transparent),
                Child = new Ellipse
                {
                    Width = dotSizes[idx],
                    Height = dotSizes[idx],
                    Fill = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            dotOuter.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                _strokeThickness = widths[idx];
                for (int k = 0; k < _strokeDots.Count; k++)
                    _strokeDots[k].Background = k == idx ? new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)) : new SolidColorBrush(Colors.Transparent);
            };
            _strokeDots.Add(dotOuter);
            styleRow.Children.Add(dotOuter);
        }

        styleRow.Children.Add(MakeToolbarDivider());

        Color[] palette =
        [
            Color.FromArgb(255, 255, 59, 48),
            Color.FromArgb(255, 255, 149, 0),
            Color.FromArgb(255, 255, 204, 0),
            Color.FromArgb(255, 52, 199, 89),
            Color.FromArgb(255, 10, 132, 255),
            Color.FromArgb(255, 255, 255, 255)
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
                Background = new SolidColorBrush(col),
                BorderBrush = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(idx == 0 ? 2.5 : 1)
            };
            swatch.PointerPressed += (_, e) =>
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
            Background = new SolidColorBrush(Color.FromArgb(242, 30, 32, 37)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed,
            Child = styleRow
        };

        var container = new StackPanel { Spacing = 5, Visibility = Visibility.Collapsed };
        container.Children.Add(mainBarBorder);
        container.Children.Add(subBorder);

        return (container, subBorder);
    }

    private void AddToolBtn(StackPanel bar, AnnotationTool tool, string glyph, string tooltip, bool isTextLabel = false)
    {
        UIElement iconEl = isTextLabel
            ? new TextBlock
            {
                Text = glyph,
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
            : new FontIcon
            {
                Glyph = glyph,
                FontSize = 14.5,
                Foreground = new SolidColorBrush(Colors.White)
            };

        var btn = new Border
        {
            Width = 32,
            Height = 30,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Colors.Transparent),
            Child = iconEl
        };
        ToolTipService.SetToolTip(btn, tooltip);

        btn.PointerEntered += (_, _) =>
        {
            if (_activeTool != tool)
                btn.Background = new SolidColorBrush(Color.FromArgb(35, 255, 255, 255));
        };
        btn.PointerExited += (_, _) =>
        {
            if (_activeTool != tool)
                btn.Background = new SolidColorBrush(Colors.Transparent);
        };
        btn.PointerPressed += (_, e) =>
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
            Background = new SolidColorBrush(Colors.Transparent),
            Child = new FontIcon
            {
                Glyph = glyph,
                FontSize = 14,
                Foreground = new SolidColorBrush(tint ?? Colors.White)
            }
        };
        ToolTipService.SetToolTip(btn, tooltip);
        btn.PointerEntered += (_, _) => btn.Background = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));
        btn.PointerExited += (_, _) => btn.Background = new SolidColorBrush(Colors.Transparent);
        btn.PointerPressed += (_, e) => { e.Handled = true; onClick(); };
        bar.Children.Add(btn);
    }

    private static Border MakeToolbarDivider() => new()
    {
        Width = 1,
        Height = 18,
        Background = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
        Margin = new Thickness(4, 0, 4, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private void RefreshToolHighlight()
    {
        foreach (var (t, b) in _toolButtons)
        {
            b.Background = t == _activeTool
                ? new SolidColorBrush(Color.FromArgb(95, 18, 140, 255))
                : new SolidColorBrush(Colors.Transparent);
        }
        _styleSubBar.Visibility = (_activeTool != AnnotationTool.None && _activeTool != AnnotationTool.Mosaic)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    #endregion

    #region Pointer & Selection Logic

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

    private Point SnapToScreenEdge(Point rawPos)
    {
        double maxW = Math.Max(1, _rootGrid.ActualWidth);
        double maxH = Math.Max(1, _rootGrid.ActualHeight);
        double x = rawPos.X <= 3.0 ? 0.0 : (rawPos.X >= maxW - 3.0 ? maxW : rawPos.X);
        double y = rawPos.Y <= 3.0 ? 0.0 : (rawPos.Y >= maxH - 3.0 ? maxH : rawPos.Y);
        return new Point(x, y);
    }

    private void OnOverlayPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_uiOverlayCanvas);
        if (pt.Properties.IsRightButtonPressed)
        {
            if (_hasSelection)
                ResetSelection();
            else
                CancelSnip();
            return;
        }

        if (!pt.Properties.IsLeftButtonPressed)
            return;

        Point pos = pt.Position;
        CommitActiveTextBox();

        if (!_hasSelection)
        {
            _pointerDownDip = SnapToScreenEdge(pos);
            if (!_windowSnapOnly)
            {
                _isDraggingNew = true;
                _rootGrid.CapturePointer(e.Pointer);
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

        if (_activeTool != AnnotationTool.None && _selectionDip.Contains(pos))
        {
            StartAnnotationAt(pos, e.Pointer);
            return;
        }

        int handle = HitTestHandle(pos);
        if (handle >= 0)
        {
            _activeResizeHandle = handle;
            _pointerDownDip = pos;
            _selectionAtDragStartDip = _selectionDip;
            _toolbarContainer.Visibility = Visibility.Collapsed;
            _rootGrid.CapturePointer(e.Pointer);
            return;
        }

        if (_selectionDip.Contains(pos) && _activeTool == AnnotationTool.None)
        {
            _isMovingSelection = true;
            _pointerDownDip = pos;
            _selectionAtDragStartDip = _selectionDip;
            _toolbarContainer.Visibility = Visibility.Collapsed;
            _rootGrid.CapturePointer(e.Pointer);
        }
    }

    private void OnOverlayPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_uiOverlayCanvas);
        Point pos = pt.Position;

        if (_isDrawingShape)
        {
            UpdateAnnotationDrag(pos);
            return;
        }

        if (_isDraggingNew)
        {
            Point snappedPos = SnapToScreenEdge(pos);
            double dx = Math.Abs(snappedPos.X - _pointerDownDip.X);
            double dy = Math.Abs(snappedPos.Y - _pointerDownDip.Y);
            if (dx >= 3 || dy >= 3)
            {
                _hoveredWindowDip = null;
                _selectionDip = MakeNormalizedRect(_pointerDownDip, snappedPos);
                UpdateSelectionVisuals(showHandlesAndToolbar: false);
            }
            UpdateLoupe(pos, _selectionDip.Width > 0 ? _selectionDip : (_hoveredWindowDip ?? default));
            return;
        }

        if (_activeResizeHandle >= 0)
        {
            _selectionDip = ComputeResizedRect(_selectionAtDragStartDip, _activeResizeHandle, pos.X - _pointerDownDip.X, pos.Y - _pointerDownDip.Y);
            UpdateSelectionVisuals(showHandlesAndToolbar: false);
            return;
        }

        if (_isMovingSelection)
        {
            double nx = Math.Clamp(_selectionAtDragStartDip.X + (pos.X - _pointerDownDip.X), 0, Math.Max(0, _rootGrid.ActualWidth - _selectionAtDragStartDip.Width));
            double ny = Math.Clamp(_selectionAtDragStartDip.Y + (pos.Y - _pointerDownDip.Y), 0, Math.Max(0, _rootGrid.ActualHeight - _selectionAtDragStartDip.Height));
            _selectionDip = new Rect(nx, ny, _selectionAtDragStartDip.Width, _selectionAtDragStartDip.Height);
            UpdateSelectionVisuals(showHandlesAndToolbar: false);
            return;
        }

        if (!_hasSelection)
        {
            if (_windowSnapOnly)
            {
                UpdateHoveredWindow(pos);
                UpdateLoupe(pos, _hoveredWindowDip ?? default);
            }
            else
            {
                // Pure Region Snip mode (Ctrl+Shift+A): wait cleanly for the user to drag-select their area
                UpdateLoupe(pos, default);
            }
        }
    }

    private void OnOverlayPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDrawingShape)
        {
            FinishAnnotationDrag(e.Pointer);
            return;
        }

        if (_isDraggingNew)
        {
            _isDraggingNew = false;
            _rootGrid.ReleasePointerCapture(e.Pointer);

            if (_selectionDip.Width >= 6 && _selectionDip.Height >= 6)
            {
                _hasSelection = true;
                _loupeCard.Visibility = Visibility.Collapsed;
                UpdateSelectionVisuals(showHandlesAndToolbar: true);
            }
            else
            {
                _selectionDip = default;
                UpdateDimBands(default);
                _selectionBorder.Visibility = Visibility.Collapsed;
                _sizeBadge.Visibility = Visibility.Collapsed;
            }
            return;
        }

        if (_activeResizeHandle >= 0 || _isMovingSelection)
        {
            _activeResizeHandle = -1;
            _isMovingSelection = false;
            _rootGrid.ReleasePointerCapture(e.Pointer);
            UpdateSelectionVisuals(showHandlesAndToolbar: true);
        }
    }

    private void OnOverlayDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_hasSelection && _activeTool == AnnotationTool.None && _selectionDip.Contains(e.GetPosition(_uiOverlayCanvas)))
        {
            FinishWithCopy();
        }
    }

    private static Rect MakeNormalizedRect(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));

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
            double maxW = _rootGrid.ActualWidth;
            double maxH = _rootGrid.ActualHeight;
            double x1 = Math.Clamp(dip.Left, 0, maxW);
            double y1 = Math.Clamp(dip.Top, 0, maxH);
            double x2 = Math.Clamp(dip.Right, x1, maxW);
            double y2 = Math.Clamp(dip.Bottom, y1, maxH);
            dip = new Rect(x1, y1, x2 - x1, y2 - y1);

            _hoveredWindowDip = dip;
            _hoveredWindowTitle = hit.Value.Title;
            UpdateDimBands(dip);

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
            UpdateDimBands(new Rect(0, 0, 0, 0));
            _selectionBorder.Visibility = Visibility.Collapsed;
            _sizeBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateLoupe(Point posDip, Rect activeRectDip)
    {
        int bx = Math.Clamp((int)Math.Round(posDip.X * ScaleX), 0, _bmpWidth - 1);
        int by = Math.Clamp((int)Math.Round(posDip.Y * ScaleY), 0, _bmpHeight - 1);

        int idx = by * _stride + bx * 4;
        byte b = _rawPixelsBgra[idx];
        byte g = _rawPixelsBgra[idx + 1];
        byte r = _rawPixelsBgra[idx + 2];
        _currentHexColor = $"#{r:X2}{g:X2}{b:X2}";

        _loupeColorSwatch.Background = new SolidColorBrush(Color.FromArgb(255, r, g, b));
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

        const int cw = 31, ch = 23;
        int cx = Math.Clamp(bx - cw / 2, 0, Math.Max(0, _bmpWidth - cw));
        int cy = Math.Clamp(by - ch / 2, 0, Math.Max(0, _bmpHeight - ch));
        byte[] patch = new byte[cw * ch * 4];
        for (int row = 0; row < ch; row++)
        {
            Buffer.BlockCopy(_rawPixelsBgra, (cy + row) * _stride + cx * 4, patch, row * cw * 4, cw * 4);
        }
        using (var s = _loupeWb.PixelBuffer.AsStream())
        {
            s.Write(patch, 0, patch.Length);
        }
        _loupeWb.Invalidate();

        _loupeCard.Visibility = Visibility.Visible;
        double lx = posDip.X + 20;
        double ly = posDip.Y + 22;
        if (lx + 145 > _rootGrid.ActualWidth) lx = posDip.X - 148;
        if (ly + 175 > _rootGrid.ActualHeight) ly = posDip.Y - 178;
        Canvas.SetLeft(_loupeCard, Math.Max(4, lx));
        Canvas.SetTop(_loupeCard, Math.Max(4, ly));
    }

    private void UpdateSelectionVisuals(bool showHandlesAndToolbar)
    {
        UpdateDimBands(_selectionDip);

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
            double tbW = Math.Max(415, _toolbarContainer.ActualWidth);
            double tbH = Math.Max(44, _toolbarContainer.ActualHeight);

            double tx = Math.Clamp(_selectionDip.Right - tbW, 8, Math.Max(8, _rootGrid.ActualWidth - tbW - 8));
            double ty = _selectionDip.Bottom + 8;
            if (ty + tbH + 40 > _rootGrid.ActualHeight)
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

    private Rect ComputeResizedRect(Rect orig, int handle, double dx, double dy)
    {
        double l = orig.Left, t = orig.Top, r = orig.Right, b = orig.Bottom;
        if (handle is 0 or 3 or 5) l += dx;
        if (handle is 2 or 4 or 7) r += dx;
        if (handle is 0 or 1 or 2) t += dy;
        if (handle is 5 or 6 or 7) b += dy;

        double maxW = _rootGrid.ActualWidth;
        double maxH = _rootGrid.ActualHeight;
        double x1 = Math.Clamp(Math.Min(l, r), 0, maxW - 8);
        double y1 = Math.Clamp(Math.Min(t, b), 0, maxH - 8);
        double x2 = Math.Clamp(Math.Max(l, r), x1 + 8, maxW);
        double y2 = Math.Clamp(Math.Max(t, b), y1 + 8, maxH);
        return new Rect(x1, y1, x2 - x1, y2 - y1);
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
        UpdateDimBands(new Rect(0, 0, 0, 0));
        _selectionBorder.Visibility = Visibility.Collapsed;
        _sizeBadge.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Live WinUI 3 Annotations + Native Physical-Pixel GDI+ Export

    private void StartAnnotationAt(Point pos, Pointer pointer)
    {
        var brush = new SolidColorBrush(_strokeColor);

        if (_activeTool == AnnotationTool.StepBadge)
        {
            int num = _stepCounter++;
            var badge = CreateStepBadgeElement(num, pos, brush);
            _annotationCanvas.Children.Add(badge);
            _undoStack.Push(new AnnotationRecord
            {
                Tool = AnnotationTool.StepBadge,
                VisualElement = badge,
                Color = _strokeColor,
                StartDip = pos,
                StepNumber = num
            });
            return;
        }

        if (_activeTool == AnnotationTool.Text)
        {
            CreateInlineTextBox(pos, brush);
            return;
        }

        _isDrawingShape = true;
        _rootGrid.CapturePointer(pointer);

        switch (_activeTool)
        {
            case AnnotationTool.Rectangle:
                var rect = new XamlRectangle { Stroke = brush, StrokeThickness = _strokeThickness, RadiusX = 2, RadiusY = 2 };
                Canvas.SetLeft(rect, pos.X);
                Canvas.SetTop(rect, pos.Y);
                _annotationCanvas.Children.Add(rect);
                _activeRecord = new AnnotationRecord
                {
                    Tool = AnnotationTool.Rectangle,
                    VisualElement = rect,
                    Color = _strokeColor,
                    ThicknessDip = _strokeThickness,
                    StartDip = pos,
                    BoundsDip = new Rect(pos.X, pos.Y, 0, 0)
                };
                break;

            case AnnotationTool.Ellipse:
                var el = new Ellipse { Stroke = brush, StrokeThickness = _strokeThickness };
                Canvas.SetLeft(el, pos.X);
                Canvas.SetTop(el, pos.Y);
                _annotationCanvas.Children.Add(el);
                _activeRecord = new AnnotationRecord
                {
                    Tool = AnnotationTool.Ellipse,
                    VisualElement = el,
                    Color = _strokeColor,
                    ThicknessDip = _strokeThickness,
                    StartDip = pos,
                    BoundsDip = new Rect(pos.X, pos.Y, 0, 0)
                };
                break;

            case AnnotationTool.Arrow:
                var arrowPath = new XamlPath { Fill = brush, Stroke = brush, StrokeThickness = 1 };
                _annotationCanvas.Children.Add(arrowPath);
                _activeRecord = new AnnotationRecord
                {
                    Tool = AnnotationTool.Arrow,
                    VisualElement = arrowPath,
                    Color = _strokeColor,
                    ThicknessDip = _strokeThickness,
                    StartDip = pos,
                    EndDip = pos
                };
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
                _annotationCanvas.Children.Add(_currentPenLine);
                _activeRecord = new AnnotationRecord
                {
                    Tool = AnnotationTool.Pen,
                    VisualElement = _currentPenLine,
                    Color = _strokeColor,
                    ThicknessDip = _strokeThickness,
                    StartDip = pos
                };
                _activeRecord.PenPointsDip.Add(pos);
                break;

            case AnnotationTool.Mosaic:
                var mImg = new XamlImage { Stretch = Stretch.Fill };
                _annotationCanvas.Children.Add(mImg);
                _activeRecord = new AnnotationRecord
                {
                    Tool = AnnotationTool.Mosaic,
                    VisualElement = mImg,
                    Color = _strokeColor,
                    StartDip = pos,
                    BoundsDip = new Rect(pos.X, pos.Y, 0, 0)
                };
                break;
        }
    }

    private void UpdateAnnotationDrag(Point rawPos)
    {
        if (_activeRecord is null) return;

        Point pos = new(
            Math.Clamp(rawPos.X, _selectionDip.Left, _selectionDip.Right),
            Math.Clamp(rawPos.Y, _selectionDip.Top, _selectionDip.Bottom));

        Rect box = MakeNormalizedRect(_activeRecord.StartDip, pos);

        switch (_activeRecord.Tool)
        {
            case AnnotationTool.Rectangle when _activeRecord.VisualElement is XamlRectangle r:
                Canvas.SetLeft(r, box.X);
                Canvas.SetTop(r, box.Y);
                r.Width = box.Width;
                r.Height = box.Height;
                _activeRecord.BoundsDip = box;
                break;

            case AnnotationTool.Ellipse when _activeRecord.VisualElement is Ellipse el:
                Canvas.SetLeft(el, box.X);
                Canvas.SetTop(el, box.Y);
                el.Width = box.Width;
                el.Height = box.Height;
                _activeRecord.BoundsDip = box;
                break;

            case AnnotationTool.Arrow when _activeRecord.VisualElement is XamlPath ap:
                ap.Data = BuildArrowXamlGeometry(_activeRecord.StartDip, pos, _strokeThickness);
                _activeRecord.EndDip = pos;
                break;

            case AnnotationTool.Pen when _currentPenLine is not null:
                _currentPenLine.Points.Add(pos);
                _activeRecord.PenPointsDip.Add(pos);
                break;

            case AnnotationTool.Mosaic when _activeRecord.VisualElement is XamlImage mImg && box.Width >= 6 && box.Height >= 6:
                Canvas.SetLeft(mImg, box.X);
                Canvas.SetTop(mImg, box.Y);
                mImg.Width = box.Width;
                mImg.Height = box.Height;
                _activeRecord.BoundsDip = box;
                mImg.Source = BuildMosaicPreviewWb(box);
                break;
        }
    }

    private void FinishAnnotationDrag(Pointer pointer)
    {
        _isDrawingShape = false;
        _rootGrid.ReleasePointerCapture(pointer);

        if (_activeRecord is not null)
        {
            _undoStack.Push(_activeRecord);
            _activeRecord = null;
            _currentPenLine = null;
        }
    }

    private WriteableBitmap BuildMosaicPreviewWb(Rect dipBox)
    {
        var px = DipRectToBmpPx(dipBox);
        int block = 14;
        int gw = Math.Max(1, px.Width / block);
        int gh = Math.Max(1, px.Height / block);

        var wb = new WriteableBitmap(gw, gh);
        byte[] small = new byte[gw * gh * 4];
        for (int y = 0; y < gh; y++)
        {
            int sy = Math.Clamp(px.Y + y * block + block / 2, 0, _bmpHeight - 1);
            for (int x = 0; x < gw; x++)
            {
                int sx = Math.Clamp(px.X + x * block + block / 2, 0, _bmpWidth - 1);
                Buffer.BlockCopy(_rawPixelsBgra, sy * _stride + sx * 4, small, (y * gw + x) * 4, 4);
            }
        }
        using (var s = wb.PixelBuffer.AsStream())
        {
            s.Write(small, 0, small.Length);
        }
        wb.Invalidate();
        return wb;
    }

    private static PathGeometry BuildArrowXamlGeometry(Point start, Point end, double thickness)
    {
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        var geo = new PathGeometry();
        if (len < 3) return geo;

        double ux = dx / len, uy = dy / len;
        double px = -uy, py = ux;

        double headLen = Math.Min(len * 0.65, 10 + thickness * 2.8);
        double headHalfW = 4.5 + thickness * 1.45;
        double shaftEndHalfW = thickness * 0.55;
        double shaftStartHalfW = Math.Max(1.0, thickness * 0.22);

        double nx = end.X - ux * headLen;
        double ny = end.Y - uy * headLen;

        var fig = new PathFigure
        {
            StartPoint = new Point(start.X + px * shaftStartHalfW, start.Y + py * shaftStartHalfW),
            IsClosed = true,
            IsFilled = true
        };
        fig.Segments.Add(new LineSegment { Point = new Point(nx + px * shaftEndHalfW, ny + py * shaftEndHalfW) });
        fig.Segments.Add(new LineSegment { Point = new Point(nx + px * headHalfW, ny + py * headHalfW) });
        fig.Segments.Add(new LineSegment { Point = end });
        fig.Segments.Add(new LineSegment { Point = new Point(nx - px * headHalfW, ny - py * headHalfW) });
        fig.Segments.Add(new LineSegment { Point = new Point(nx - px * shaftEndHalfW, ny - py * shaftEndHalfW) });
        fig.Segments.Add(new LineSegment { Point = new Point(start.X - px * shaftStartHalfW, start.Y - py * shaftStartHalfW) });
        geo.Figures.Add(fig);
        return geo;
    }

    private static Border CreateStepBadgeElement(int number, Point centerDip, SolidColorBrush fill)
    {
        var badge = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = fill,
            BorderBrush = new SolidColorBrush(Colors.White),
            BorderThickness = new Thickness(2),
            Child = new TextBlock
            {
                Text = number.ToString(),
                Foreground = new SolidColorBrush(Colors.White),
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Canvas.SetLeft(badge, centerDip.X - 13);
        Canvas.SetTop(badge, centerDip.Y - 13);
        return badge;
    }

    private void CreateInlineTextBox(Point pos, SolidColorBrush fg)
    {
        double fontSz = 14 + _strokeThickness * 1.4;
        var tb = new TextBox
        {
            MinWidth = 100,
            FontSize = fontSz,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = fg,
            Background = new SolidColorBrush(Color.FromArgb(140, 20, 22, 26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(200, 0, 183, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 3, 6, 3)
        };
        Canvas.SetLeft(tb, pos.X);
        Canvas.SetTop(tb, pos.Y - 12);
        _annotationCanvas.IsHitTestVisible = true;
        _annotationCanvas.Children.Add(tb);
        _activeTextBox = tb;
        tb.Focus(FocusState.Programmatic);

        tb.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                CommitActiveTextBox();
                _rootGrid.Focus(FocusState.Programmatic);
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                _annotationCanvas.Children.Remove(tb);
                _activeTextBox = null;
                _annotationCanvas.IsHitTestVisible = false;
                _rootGrid.Focus(FocusState.Programmatic);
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
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = tb.Foreground
        };
        Point textPt = new(x + 4, y + 3);
        Canvas.SetLeft(block, textPt.X);
        Canvas.SetTop(block, textPt.Y);
        _annotationCanvas.Children.Add(block);

        _undoStack.Push(new AnnotationRecord
        {
            Tool = AnnotationTool.Text,
            VisualElement = block,
            Color = _strokeColor,
            StartDip = textPt,
            TextContent = text,
            FontSizeDip = tb.FontSize
        });
    }

    private void UndoLastAnnotation()
    {
        CommitActiveTextBox();
        if (_undoStack.TryPop(out var rec))
        {
            _annotationCanvas.Children.Remove(rec.VisualElement);
            if (rec.Tool == AnnotationTool.StepBadge && _stepCounter > 1)
                _stepCounter--;
        }
    }

    private Bitmap RenderFinalCroppedBitmap()
    {
        CommitActiveTextBox();
        var cropPx = DipRectToBmpPx(_selectionDip);
        var outBmp = new Bitmap(cropPx.Width, cropPx.Height, PixelFormat.Format32bppArgb);

        double sx = ScaleX;
        double sy = ScaleY;

        using var g = Graphics.FromImage(outBmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        g.DrawImage(
            _screenGdiBmp,
            new System.Drawing.Rectangle(0, 0, cropPx.Width, cropPx.Height),
            new System.Drawing.Rectangle(cropPx.X, cropPx.Y, cropPx.Width, cropPx.Height),
            GraphicsUnit.Pixel);

        // Replay annotations in chronological order at native physical pixel resolution
        var ordered = _undoStack.Reverse().ToArray();
        foreach (var rec in ordered)
        {
            var gdiCol = System.Drawing.Color.FromArgb(rec.Color.A, rec.Color.R, rec.Color.G, rec.Color.B);
            float penW = (float)(rec.ThicknessDip * sx);

            switch (rec.Tool)
            {
                case AnnotationTool.Mosaic:
                    RenderMosaicGdi(outBmp, g, rec.BoundsDip, cropPx, sx, sy);
                    break;

                case AnnotationTool.Rectangle:
                {
                    using var pen = new Pen(gdiCol, penW);
                    float rx = (float)((rec.BoundsDip.X - _selectionDip.X) * sx);
                    float ry = (float)((rec.BoundsDip.Y - _selectionDip.Y) * sy);
                    float rw = (float)(rec.BoundsDip.Width * sx);
                    float rh = (float)(rec.BoundsDip.Height * sy);
                    if (rw > 1 && rh > 1) g.DrawRectangle(pen, rx, ry, rw, rh);
                    break;
                }

                case AnnotationTool.Ellipse:
                {
                    using var pen = new Pen(gdiCol, penW);
                    float rx = (float)((rec.BoundsDip.X - _selectionDip.X) * sx);
                    float ry = (float)((rec.BoundsDip.Y - _selectionDip.Y) * sy);
                    float rw = (float)(rec.BoundsDip.Width * sx);
                    float rh = (float)(rec.BoundsDip.Height * sy);
                    if (rw > 1 && rh > 1) g.DrawEllipse(pen, rx, ry, rw, rh);
                    break;
                }

                case AnnotationTool.Arrow:
                {
                    PointF p1 = new((float)((rec.StartDip.X - _selectionDip.X) * sx), (float)((rec.StartDip.Y - _selectionDip.Y) * sy));
                    PointF p2 = new((float)((rec.EndDip.X - _selectionDip.X) * sx), (float)((rec.EndDip.Y - _selectionDip.Y) * sy));
                    DrawArrowGdi(g, gdiCol, p1, p2, penW);
                    break;
                }

                case AnnotationTool.Pen when rec.PenPointsDip.Count >= 2:
                {
                    using var pen = new Pen(gdiCol, penW)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = System.Drawing.Drawing2D.LineJoin.Round
                    };
                    var pts = rec.PenPointsDip
                        .Select(p => new PointF((float)((p.X - _selectionDip.X) * sx), (float)((p.Y - _selectionDip.Y) * sy)))
                        .ToArray();
                    g.DrawLines(pen, pts);
                    break;
                }

                case AnnotationTool.StepBadge:
                {
                    float cx = (float)((rec.StartDip.X - _selectionDip.X) * sx);
                    float cy = (float)((rec.StartDip.Y - _selectionDip.Y) * sy);
                    float r = (float)(13 * sx);
                    using var fill = new SolidBrush(gdiCol);
                    using var whitePen = new Pen(System.Drawing.Color.White, (float)(2 * sx));
                    g.FillEllipse(fill, cx - r, cy - r, r * 2, r * 2);
                    g.DrawEllipse(whitePen, cx - r, cy - r, r * 2, r * 2);

                    using var font = new Font("Segoe UI", (float)(12.5 * sx), System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                    using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString(rec.StepNumber.ToString(), font, Brushes.White, new RectangleF(cx - r, cy - r, r * 2, r * 2), sf);
                    break;
                }

                case AnnotationTool.Text when !string.IsNullOrEmpty(rec.TextContent):
                {
                    float tx = (float)((rec.StartDip.X - _selectionDip.X) * sx);
                    float ty = (float)((rec.StartDip.Y - _selectionDip.Y) * sy);
                    using var font = new Font("Segoe UI", (float)(rec.FontSizeDip * sx), System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                    using var shadowBrush = new SolidBrush(System.Drawing.Color.FromArgb(160, 0, 0, 0));
                    using var fgBrush = new SolidBrush(gdiCol);
                    g.DrawString(rec.TextContent, font, shadowBrush, tx + 1.5f, ty + 1.5f);
                    g.DrawString(rec.TextContent, font, fgBrush, tx, ty);
                    break;
                }
            }
        }

        return outBmp;
    }

    private void RenderMosaicGdi(Bitmap outBmp, Graphics g, Rect dipBox, RectInt32 cropPx, double sx, double sy)
    {
        int mx = Math.Clamp((int)Math.Round((dipBox.X - _selectionDip.X) * sx), 0, outBmp.Width - 1);
        int my = Math.Clamp((int)Math.Round((dipBox.Y - _selectionDip.Y) * sy), 0, outBmp.Height - 1);
        int mw = Math.Clamp((int)Math.Round(dipBox.Width * sx), 1, outBmp.Width - mx);
        int mh = Math.Clamp((int)Math.Round(dipBox.Height * sy), 1, outBmp.Height - my);

        const int block = 14;
        for (int by = 0; by < mh; by += block)
        {
            for (int bx = 0; bx < mw; bx += block)
            {
                int srcX = Math.Clamp(cropPx.X + mx + bx + block / 2, 0, _bmpWidth - 1);
                int srcY = Math.Clamp(cropPx.Y + my + by + block / 2, 0, _bmpHeight - 1);
                int pIdx = srcY * _stride + srcX * 4;
                var c = System.Drawing.Color.FromArgb(255, _rawPixelsBgra[pIdx + 2], _rawPixelsBgra[pIdx + 1], _rawPixelsBgra[pIdx]);
                using var sb = new SolidBrush(c);
                g.FillRectangle(sb, mx + bx, my + by, Math.Min(block, mw - bx), Math.Min(block, mh - by));
            }
        }
    }

    private static void DrawArrowGdi(Graphics g, System.Drawing.Color col, PointF start, PointF end, float thickness)
    {
        float dx = end.X - start.X;
        float dy = end.Y - start.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 3) return;

        float ux = dx / len, uy = dy / len;
        float px = -uy, py = ux;

        float headLen = MathF.Min(len * 0.65f, 10f + thickness * 2.8f);
        float headHalfW = 4.5f + thickness * 1.45f;
        float shaftEndHalfW = thickness * 0.55f;
        float shaftStartHalfW = MathF.Max(1.0f, thickness * 0.22f);

        float nx = end.X - ux * headLen;
        float ny = end.Y - uy * headLen;

        PointF[] poly =
        [
            new(start.X + px * shaftStartHalfW, start.Y + py * shaftStartHalfW),
            new(nx + px * shaftEndHalfW, ny + py * shaftEndHalfW),
            new(nx + px * headHalfW, ny + py * headHalfW),
            end,
            new(nx - px * headHalfW, ny - py * headHalfW),
            new(nx - px * shaftEndHalfW, ny - py * shaftEndHalfW),
            new(start.X - px * shaftStartHalfW, start.Y - py * shaftStartHalfW)
        ];
        using var fill = new SolidBrush(col);
        g.FillPolygon(fill, poly);
    }

    #endregion

    #region Output Actions & Keyboard Shortcuts

    private void FinishWithCopy()
    {
        if (!_hasSelection) return;
        using var finalBmp = RenderFinalCroppedBitmap();
        Win32ClipboardAndDialog.SetClipboardBitmap(finalBmp);
        CompletionMessage = Loc.T(
            $"Đã sao chép ảnh ({finalBmp.Width}×{finalBmp.Height} px) vào Clipboard.",
            $"Copied image ({finalBmp.Width}×{finalBmp.Height} px) to Clipboard.");
        _completedOk = true;
        Close();
    }

    private void FinishWithSave()
    {
        if (!_hasSelection) return;
        using var finalBmp = RenderFinalCroppedBitmap();
        string? path = Win32ClipboardAndDialog.ShowSavePngDialog(_hwnd, $"LegionSnap_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        if (!string.IsNullOrEmpty(path))
        {
            finalBmp.Save(path, ImageFormat.Png);
            Win32ClipboardAndDialog.SetClipboardBitmap(finalBmp);
            CompletionMessage = Loc.T(
                $"Đã lưu {System.IO.Path.GetFileName(path)} & chép vào Clipboard.",
                $"Saved {System.IO.Path.GetFileName(path)} & copied to Clipboard.");
            _completedOk = true;
            Close();
        }
    }

    private void FinishWithPin()
    {
        if (!_hasSelection) return;
        var finalBmp = RenderFinalCroppedBitmap(); // Ownership transferred to PinnedImageWindow
        var cropPx = DipRectToBmpPx(_selectionDip);
        int screenLeftPx = _virtBoundsPx.X + cropPx.X;
        int screenTopPx = _virtBoundsPx.Y + cropPx.Y;

        var pinWin = new PinnedImageWindow(finalBmp, screenLeftPx, screenTopPx);
        pinWin.Activate();

        CompletionMessage = Loc.T(
            "Đã ghim ảnh nổi lên màn hình (lăn chuột thu phóng, chuột phải để lưu/đóng).",
            "Pinned to screen (scroll wheel to zoom, right-click to save/close).");
        _completedOk = true;
        Close();
    }

    private void CancelSnip()
    {
        _completedOk = false;
        Close();
    }

    private void OnOverlayKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_activeTextBox is not null)
            return;

        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CancelSnip();
        }
        else if (e.Key == VirtualKey.Enter && _hasSelection)
        {
            e.Handled = true;
            FinishWithCopy();
        }
        else if (e.Key == VirtualKey.C && !ctrl && !_hasSelection)
        {
            e.Handled = true;
            Win32ClipboardAndDialog.SetClipboardText(_currentHexColor);
            CompletionMessage = Loc.T(
                $"Đã sao chép mã màu {_currentHexColor} vào Clipboard.",
                $"Copied color {_currentHexColor} to Clipboard.");
            _completedOk = true;
            Close();
        }
        else if (e.Key == VirtualKey.C && ctrl && _hasSelection)
        {
            e.Handled = true;
            FinishWithCopy();
        }
        else if (e.Key == VirtualKey.Z && ctrl && _hasSelection)
        {
            e.Handled = true;
            UndoLastAnnotation();
        }
        else if (e.Key == VirtualKey.S && ctrl && _hasSelection)
        {
            e.Handled = true;
            FinishWithSave();
        }
        else if (e.Key == VirtualKey.P && ctrl && _hasSelection)
        {
            e.Handled = true;
            FinishWithPin();
        }
    }

    #endregion
}
