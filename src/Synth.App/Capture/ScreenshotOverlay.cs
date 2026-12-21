using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace Synth.Capture;

/// <summary>A desktop snapshot and a Synth-owned selection toolbar.</summary>
internal sealed class ScreenshotOverlay : Window
{
    private enum CaptureMode { Rectangle, Window, Freeform, EntireScreen }
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(241, 173, 121));
    private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(242, 238, 232));
    private static readonly Brush Panel = new SolidColorBrush(Color.FromRgb(35, 39, 42));
    private static readonly Brush Edge = new SolidColorBrush(Color.FromRgb(99, 94, 89));
    private readonly Drawing.Rectangle _desktop;
    private readonly BitmapSource _snapshot;
    private readonly Canvas _surface = new() { Background = Brushes.Transparent, Focusable = true };
    private readonly System.Windows.Shapes.Path _shade = new()
    {
        Fill = new SolidColorBrush(Color.FromArgb(105, 0, 0, 0)), IsHitTestVisible = false
    };
    private readonly System.Windows.Shapes.Rectangle _outline = new()
    {
        Stroke = Accent, StrokeThickness = 2,
        Visibility = Visibility.Collapsed, IsHitTestVisible = false
    };
    private readonly Polyline _line = new()
    {
        Stroke = Accent, StrokeThickness = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false
    };
    private readonly TextBlock _instructions = new()
    {
        Foreground = Ink, FontSize = 12, Margin = new Thickness(5, 5, 5, 0),
        TextWrapping = TextWrapping.Wrap
    };
    private readonly List<Button> _modeButtons = [];
    private readonly List<Point> _points = [];
    private readonly TaskCompletionSource<byte[]?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _quality;
    private CaptureMode _mode;
    private Point _start;
    private Point _keyboardPoint;
    private Point? _keyboardStart;
    private bool _keyboardActive;
    private bool _dragging;

    private ScreenshotOverlay(BitmapSource snapshot, Drawing.Rectangle desktop, int quality)
    {
        _snapshot = snapshot;
        _desktop = desktop;
        _quality = quality;
        Title = "Synth screenshot";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        Topmost = true;
        Left = desktop.Left;
        Top = desktop.Top;
        Width = desktop.Width;
        Height = desktop.Height;
        Cursor = Cursors.Cross;
        Background = Brushes.Black;

        var root = new Grid();
        root.Children.Add(new Image { Source = snapshot, Stretch = Stretch.Fill, IsHitTestVisible = false });
        root.Children.Add(_shade);
        _surface.Children.Add(_outline);
        _surface.Children.Add(_line);
        root.Children.Add(_surface);
        var toolbar = CreateToolbar();
        root.Children.Add(toolbar);
        Content = root;

        _surface.MouseLeftButtonDown += OnDown;
        _surface.MouseMove += OnMove;
        _surface.MouseLeftButtonUp += OnUp;
        PreviewKeyDown += OnKey;
        _surface.SizeChanged += (_, _) => SetShade();
        Closed += (_, _) => _completion.TrySetResult(null);
        SourceInitialized += (_, _) =>
        {
            // Use physical pixels, including negative monitor coordinates.
            SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1),
                desktop.Left, desktop.Top, desktop.Width, desktop.Height, 0x0040);
        };
        Loaded += (_, _) =>
        {
            var monitor = Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
            var left = PointFromScreen(new Point(monitor.Left, monitor.Top));
            var right = PointFromScreen(new Point(monitor.Right, monitor.Top));
            toolbar.Margin = new Thickness(left.X + Math.Max(8, (right.X - left.X - toolbar.ActualWidth) / 2),
                left.Y + 12, 0, 0);
            Activate();
            _modeButtons[0].Focus();
        };
    }

    public static async Task<byte[]?> CaptureAsync(int quality, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var desktop = Forms.SystemInformation.VirtualScreen;
        if (desktop.Width <= 0 || desktop.Height <= 0 || desktop.Width > 16384 || desktop.Height > 16384 ||
            (long)desktop.Width * desktop.Height > 80_000_000)
            throw new InvalidOperationException("The combined screen area is too large to capture.");
        BitmapSource source;
        using (var pixels = new Drawing.Bitmap(desktop.Width, desktop.Height, Drawing.Imaging.PixelFormat.Format32bppRgb))
        {
            using (var graphics = Drawing.Graphics.FromImage(pixels))
                graphics.CopyFromScreen(desktop.Location, Drawing.Point.Empty, desktop.Size);
            var handle = pixels.GetHbitmap();
            try
            {
                source = Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
            }
            finally { DeleteObject(handle); }
        }
        var overlay = new ScreenshotOverlay(source, desktop, quality);
        using var cancel = token.Register(() => overlay.Dispatcher.BeginInvoke(() => overlay.Close()));
        overlay.Show();
        return await overlay._completion.Task;
    }

    private Border CreateToolbar()
    {
        var bar = new WrapPanel();
        AddMode(bar, "Rectangle (R)", CaptureMode.Rectangle);
        AddMode(bar, "Window (W)", CaptureMode.Window);
        AddMode(bar, "Freeform (F)", CaptureMode.Freeform);
        AddMode(bar, "Entire screen (A)", CaptureMode.EntireScreen);
        var copy = ToolButton("Copy", "Copy selection or screen (Ctrl+C)");
        copy.Click += (_, _) => CopyCurrentSelection();
        bar.Children.Add(copy);
        var save = ToolButton("Save", "Save selection or screen (Ctrl+S)");
        save.Click += (_, _) => SaveCurrentSelection();
        bar.Children.Add(save);
        var close = ToolButton("Cancel", "Cancel capture (Esc)");
        close.Click += (_, _) => Close();
        bar.Children.Add(close);
        SelectMode(CaptureMode.Rectangle);
        var controls = new StackPanel();
        controls.Children.Add(bar);
        controls.Children.Add(_instructions);
        return new Border
        {
            Child = controls, Background = Panel, BorderBrush = Edge, BorderThickness = new Thickness(1),
            Padding = new Thickness(8), CornerRadius = new CornerRadius(6), MaxWidth = 660,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Cursor = Cursors.Arrow
        };
    }

    private static Button ToolButton(string label, string tooltip)
    {
        var button = new Button
        {
            Content = label, ToolTip = tooltip, MinHeight = 34, Background = Brushes.Transparent,
            Foreground = Ink, FontSize = 13, Cursor = Cursors.Hand
        };
        var border = new FrameworkElementFactory(typeof(Border), "ButtonEdge");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        border.SetValue(Border.PaddingProperty, new Thickness(8, 5, 8, 5));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        button.BorderBrush = Brushes.Transparent;
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        foreach (var property in new[] { IsMouseOverProperty, IsKeyboardFocusedProperty })
        {
            var highlight = new System.Windows.Trigger { Property = property, Value = true };
            highlight.Setters.Add(new Setter(Border.BorderBrushProperty, Accent, "ButtonEdge"));
            template.Triggers.Add(highlight);
        }
        button.Template = template;
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        return button;
    }

    private void AddMode(Panel bar, string label, CaptureMode mode)
    {
        var button = ToolButton(label, label);
        _modeButtons.Add(button);
        button.Click += (_, _) => SelectMode(mode);
        bar.Children.Add(button);
    }

    private void SelectMode(CaptureMode mode)
    {
        _mode = mode;
        ResetSelection(updateInstructions: false);
        if (mode == CaptureMode.EntireScreen)
        {
            ShowOutline(new Rect(0, 0, Math.Max(0, _surface.ActualWidth), Math.Max(0, _surface.ActualHeight)));
            _instructions.Text = $"{_desktop.Width} × {_desktop.Height} px · Enter to ask · Ctrl+C Copy · Ctrl+S Save · Esc Cancel";
        }
        else
        {
            _instructions.Text = DefaultModeHint(mode);
        }
        for (int i = 0; i < _modeButtons.Count; i++)
        {
            bool selected = i == (int)mode;
            _modeButtons[i].Background = selected ? Accent : Brushes.Transparent;
            _modeButtons[i].Foreground = selected ? Brushes.Black : Ink;
        }
    }

    private static string DefaultModeHint(CaptureMode mode) => mode switch
    {
        CaptureMode.Rectangle => "Drag or Arrows (8px · Shift 1px · Ctrl 32px) + Enter · Backspace reset · Tab mode · Ctrl+C/S · Esc",
        CaptureMode.Window => "Click window or Arrows + Enter · R/W/F/A modes · Ctrl+C Copy · Ctrl+S Save · Esc Cancel",
        CaptureMode.Freeform => "Draw around area · Backspace reset · Tab/R/W/A mode · Ctrl+C Copy · Ctrl+S Save · Esc Cancel",
        CaptureMode.EntireScreen => "Entire screen selected · Enter or click to confirm · Ctrl+C Copy · Ctrl+S Save · Esc Cancel",
        _ => "Esc to cancel"
    };

    private void ResetSelection(bool updateInstructions = true)
    {
        _keyboardStart = null;
        _keyboardActive = false;
        _dragging = false;
        _points.Clear();
        _line.Points = [];
        _outline.Visibility = _line.Visibility = Visibility.Collapsed;
        SetShade();
        if (updateInstructions)
        {
            if (_mode == CaptureMode.EntireScreen)
                ShowOutline(new Rect(0, 0, Math.Max(0, _surface.ActualWidth), Math.Max(0, _surface.ActualHeight)));
            else
                _instructions.Text = DefaultModeHint(_mode);
        }
    }

    private (Int32Rect Bounds, Point[]? Polygon) CurrentSelectionOrFull()
    {
        if (_mode == CaptureMode.EntireScreen)
            return (new Int32Rect(0, 0, _desktop.Width, _desktop.Height), null);
        if (_mode == CaptureMode.Window && _keyboardActive && WindowBoundsAt(PointToScreen(_keyboardPoint)) is { } win)
            return (win, null);
        if (_mode == CaptureMode.Rectangle && _keyboardStart is Point start)
        {
            var pixels = PixelBounds([start, _keyboardPoint]);
            if (pixels.Width >= 2 && pixels.Height >= 2) return (pixels, null);
        }
        if (_mode == CaptureMode.Freeform && _points.Count >= 3)
        {
            var pixels = PixelBounds(_points);
            if (pixels.Width >= 2 && pixels.Height >= 2)
                return (pixels, _points.Select(ToPixel).ToArray());
        }
        return (new Int32Rect(0, 0, _desktop.Width, _desktop.Height), null);
    }

    private BitmapSource RenderSelection(Int32Rect bounds, Point[]? polygon)
    {
        BitmapSource selection = new CroppedBitmap(_snapshot, bounds);
        if (polygon != null)
        {
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(polygon[0].X - bounds.X, polygon[0].Y - bounds.Y), true, true);
                ctx.PolyLineTo(polygon.Skip(1).Select(p => new Point(p.X - bounds.X, p.Y - bounds.Y)).ToArray(), true, false);
            }
            var visual = new DrawingVisual();
            using (var draw = visual.RenderOpen())
            {
                draw.PushClip(geometry);
                draw.DrawImage(selection, new Rect(0, 0, bounds.Width, bounds.Height));
                draw.Pop();
            }
            var rendered = new RenderTargetBitmap(bounds.Width, bounds.Height, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(visual);
            selection = rendered;
        }
        return selection;
    }

    private void CopyCurrentSelection()
    {
        try
        {
            var (bounds, polygon) = CurrentSelectionOrFull();
            var bitmap = RenderSelection(bounds, polygon);
            Clipboard.SetImage(bitmap);
            _instructions.Text = $"Copied {bounds.Width} × {bounds.Height} px to clipboard.";
        }
        catch (Exception ex)
        {
            _instructions.Text = "Copy failed: " + ex.Message;
        }
    }

    private void SaveCurrentSelection()
    {
        try
        {
            var (bounds, polygon) = CurrentSelectionOrFull();
            var bitmap = RenderSelection(bounds, polygon);
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save screenshot",
                Filter = "PNG Image|*.png|JPEG Image|*.jpg",
                FileName = $"Synth-{DateTime.Now:yyyyMMdd-HHmmss}.png"
            };
            if (dialog.ShowDialog(this) != true) return;
            BitmapEncoder encoder = System.IO.Path.GetExtension(dialog.FileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                ? new JpegBitmapEncoder { QualityLevel = Math.Clamp(_quality, 1, 100) }
                : new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = System.IO.File.Create(dialog.FileName);
            encoder.Save(stream);
            _instructions.Text = $"Saved {System.IO.Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex)
        {
            _instructions.Text = "Save failed: " + ex.Message;
        }
    }

    private void CycleMode(int direction)
    {
        var values = Enum.GetValues<CaptureMode>();
        int next = ((int)_mode + direction + values.Length) % values.Length;
        SelectMode(values[next]);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }

        if ((mods & ModifierKeys.Control) != 0 && (mods & ModifierKeys.Alt) == 0)
        {
            if (e.Key == Key.C) { e.Handled = true; CopyCurrentSelection(); return; }
            if (e.Key == Key.S) { e.Handled = true; SaveCurrentSelection(); return; }
        }

        if (e.Key == Key.Back)
        {
            e.Handled = true;
            ResetSelection();
            return;
        }

        if (e.Key == Key.Tab)
        {
            e.Handled = true;
            CycleMode((mods & ModifierKeys.Shift) != 0 ? -1 : 1);
            return;
        }

        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
        {
            CaptureMode? directMode = e.Key switch
            {
                Key.R => CaptureMode.Rectangle,
                Key.W => CaptureMode.Window,
                Key.F => CaptureMode.Freeform,
                Key.A => CaptureMode.EntireScreen,
                _ => null
            };
            if (directMode is CaptureMode targetMode)
            {
                e.Handled = true;
                SelectMode(targetMode);
                return;
            }
        }

        if (e.Key == Key.Enter)
        {
            if (_mode == CaptureMode.EntireScreen)
            {
                e.Handled = true;
                Finish(new Int32Rect(0, 0, _desktop.Width, _desktop.Height), null);
                return;
            }
            if (_keyboardActive)
            {
                e.Handled = true;
                if (_mode == CaptureMode.Window)
                {
                    if (WindowBoundsAt(PointToScreen(_keyboardPoint)) is { } window) Finish(window, null);
                }
                else if (_mode == CaptureMode.Rectangle)
                {
                    if (_keyboardStart is Point start)
                    {
                        var pixels = PixelBounds([start, _keyboardPoint]);
                        if (pixels.Width >= 2 && pixels.Height >= 2) Finish(pixels, null);
                    }
                    else
                    {
                        _keyboardStart = _keyboardPoint;
                        _instructions.Text = "Move to the opposite corner and press Enter · Backspace to reset.";
                    }
                }
                return;
            }
            if (_mode == CaptureMode.Freeform && _points.Count >= 3)
            {
                e.Handled = true;
                var pixels = PixelBounds(_points);
                if (pixels.Width >= 2 && pixels.Height >= 2)
                    Finish(pixels, _points.Select(ToPixel).ToArray());
                return;
            }
        }

        if (_dragging || _mode is CaptureMode.Freeform or CaptureMode.EntireScreen) return;
        int x = e.Key == Key.Left ? -1 : e.Key == Key.Right ? 1 : 0;
        int y = e.Key == Key.Up ? -1 : e.Key == Key.Down ? 1 : 0;
        if (x != 0 || y != 0)
        {
            if (!_keyboardActive) _keyboardPoint = Mouse.GetPosition(_surface);
            _keyboardActive = true;
            _surface.Focus();
            int step = (mods & ModifierKeys.Control) != 0 ? 32
                : (mods & ModifierKeys.Shift) != 0 ? 1
                : 8;
            _keyboardPoint = new Point(Math.Clamp(_keyboardPoint.X + x * step, 0, _surface.ActualWidth),
                Math.Clamp(_keyboardPoint.Y + y * step, 0, _surface.ActualHeight));
            if (_mode == CaptureMode.Window) HighlightWindow(_keyboardPoint);
            else if (_keyboardStart is Point start) ShowOutline(new Rect(start, _keyboardPoint));
            else ShowOutline(new Rect(_keyboardPoint, new Size(5, 5)), false);
            e.Handled = true;
        }
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(_surface);
        _keyboardActive = false;
        _keyboardStart = null;
        if (_mode == CaptureMode.EntireScreen)
        {
            Finish(new Int32Rect(0, 0, _desktop.Width, _desktop.Height), null);
            return;
        }
        if (_mode == CaptureMode.Window)
        {
            var screen = PointToScreen(point);
            if (WindowBoundsAt(screen) is { } bounds) Finish(bounds, null);
            return;
        }
        _dragging = true;
        _start = point;
        _points.Clear();
        _points.Add(point);
        _surface.CaptureMouse();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        var point = e.GetPosition(_surface);
        if (_mode == CaptureMode.Window && !_dragging)
        {
            HighlightWindow(point);
            return;
        }
        if (!_dragging) return;
        if (_mode == CaptureMode.Rectangle) ShowOutline(new Rect(_start, point));
        else
        {
            _points.Add(point);
            _line.Points = new PointCollection(_points);
            _line.Visibility = Visibility.Visible;
        }
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _surface.ReleaseMouseCapture();
        var point = e.GetPosition(_surface);
        if (_mode == CaptureMode.Rectangle)
        {
            var pixels = PixelBounds([_start, point]);
            if (pixels.Width >= 2 && pixels.Height >= 2) Finish(pixels, null);
            else { _outline.Visibility = Visibility.Collapsed; SetShade(); }
        }
        else
        {
            _points.Add(point);
            var pixels = PixelBounds(_points);
            if (_points.Count >= 3 && pixels.Width >= 2 && pixels.Height >= 2)
                Finish(pixels, _points.Select(ToPixel).ToArray());
            else _line.Visibility = Visibility.Collapsed;
        }
    }

    private void HighlightWindow(Point point)
    {
        if (WindowBoundsAt(PointToScreen(point)) is not { } bounds)
        {
            _outline.Visibility = Visibility.Collapsed;
            SetShade();
            return;
        }
        var a = PointFromScreen(new Point(_desktop.Left + bounds.X, _desktop.Top + bounds.Y));
        var b = PointFromScreen(new Point(_desktop.Left + bounds.X + bounds.Width, _desktop.Top + bounds.Y + bounds.Height));
        ShowOutline(new Rect(a, b));
    }

    private void SetShade(Rect? selection = null)
    {
        var area = new RectangleGeometry(new Rect(0, 0, _surface.ActualWidth, _surface.ActualHeight));
        _shade.Data = selection is Rect hole
            ? new CombinedGeometry(GeometryCombineMode.Exclude, area, new RectangleGeometry(hole))
            : area;
    }

    private void ShowOutline(Rect bounds, bool selection = true)
    {
        Canvas.SetLeft(_outline, bounds.Left);
        Canvas.SetTop(_outline, bounds.Top);
        _outline.Width = Math.Max(0, bounds.Width);
        _outline.Height = Math.Max(0, bounds.Height);
        _outline.Visibility = Visibility.Visible;
        SetShade(selection ? bounds : null);
        if (_mode == CaptureMode.Rectangle && selection)
        {
            var pixels = PixelBounds([bounds.TopLeft, bounds.BottomRight]);
            _instructions.Text = $"{pixels.Width} × {pixels.Height} px · Esc to cancel";
        }
    }

    private Point ToPixel(Point point)
    {
        var screen = PointToScreen(point);
        return new Point(Math.Clamp(screen.X - _desktop.Left, 0, _desktop.Width),
            Math.Clamp(screen.Y - _desktop.Top, 0, _desktop.Height));
    }

    private Int32Rect PixelBounds(IEnumerable<Point> points)
    {
        var pixels = points.Select(ToPixel).ToArray();
        int left = (int)Math.Floor(pixels.Min(p => p.X)), top = (int)Math.Floor(pixels.Min(p => p.Y));
        int right = (int)Math.Ceiling(pixels.Max(p => p.X)), bottom = (int)Math.Ceiling(pixels.Max(p => p.Y));
        return new Int32Rect(left, top, right - left, bottom - top);
    }

    private void Finish(Int32Rect bounds, Point[]? polygon)
    {
        try
        {
            BitmapSource selection = RenderSelection(bounds, polygon);
            // Copy only after a selection succeeds; cancelling never touches the clipboard.
            Clipboard.SetImage(selection);
            var visualWhite = new DrawingVisual();
            using (var draw = visualWhite.RenderOpen())
            {
                draw.DrawRectangle(Brushes.White, null, new Rect(0, 0, bounds.Width, bounds.Height));
                draw.DrawImage(selection, new Rect(0, 0, bounds.Width, bounds.Height));
            }
            double scale = Math.Min(1, 1920d / Math.Max(bounds.Width, bounds.Height));
            int width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
            int height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
            var image = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            image.Render(visualWhite);
            var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(_quality, 1, 100) };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            _completion.TrySetResult(stream.ToArray());
            Close();
        }
        catch (Exception ex)
        {
            _completion.TrySetException(ex);
            Close();
        }
    }

    private Int32Rect? WindowBoundsAt(Point point)
    {
        var own = new WindowInteropHelper(this).Handle;
        Int32Rect? result = null;
        EnumWindows((window, _) =>
        {
            if (window == own || !IsWindowVisible(window) || IsIconic(window) || !GetWindowRect(window, out var rect))
                return true;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if (point.X < rect.Left || point.X >= rect.Right || point.Y < rect.Top || point.Y >= rect.Bottom) return true;
            int left = Math.Max(rect.Left, _desktop.Left), top = Math.Max(rect.Top, _desktop.Top);
            int right = Math.Min(rect.Right, _desktop.Right), bottom = Math.Min(rect.Bottom, _desktop.Bottom);
            if (right <= left || bottom <= top) return true;
            result = new Int32Rect(left - _desktop.Left, top - _desktop.Top, right - left, bottom - top);
            return false;
        }, IntPtr.Zero);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
}
