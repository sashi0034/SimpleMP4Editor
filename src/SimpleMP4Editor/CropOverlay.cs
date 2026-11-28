using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SimpleMP4Editor;

public sealed class CropOverlay : FrameworkElement
{
    private static readonly Brush Accent = Brushes.Turquoise;
    private static readonly Brush Shade = new SolidColorBrush(Color.FromArgb(160, 8, 12, 18));
    private static readonly Brush MagnifierShade = new SolidColorBrush(Color.FromArgb(70, 8, 12, 18));
    private static readonly Pen MagnifierGuide = new(Accent, 1);
    private static readonly Pen MagnifierBorder = new(new SolidColorBrush(Color.FromRgb(105, 129, 137)), 1);
    private readonly DispatcherTimer magnifierTimer = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private Clip? clip;
    private Rect frame;
    private Grip selected, hover, drag;
    private PixelRect original;
    private Point origin;
    private Point gripPosition;
    private BitmapSource? magnifierImage;
    internal bool Mirror { get; set; }
    internal Visual? VideoVisual { get; set; }
    internal BitmapSource? MagnifierImage
    {
        get => magnifierImage;
        set { magnifierImage = value; InvalidateVisual(); }
    }
    internal bool IsMagnifierVisible =>
        IsVisible && (IsMouseCaptured && IsEdge(drag) || magnifierTimer.IsEnabled);
    internal event Action? Changed;
    internal event Action? MagnifierShown;

    public CropOverlay()
    {
        Focusable = true;
        ClipToBounds = true;
        FocusVisualStyle = null;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        magnifierTimer.Tick += (_, _) => HideKeyboardMagnifier();
        System.Windows.Automation.AutomationProperties.SetName(this, "切り抜き枠");
    }

    internal void SetFrame(Clip? current, Rect video)
    {
        if (!ReferenceEquals(current, clip)) ResetSelection();
        clip = current;
        frame = video;
        InvalidateVisual();
    }

    internal void ResetSelection()
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        selected = Grip.None;
        SetHover(Grip.None);
        HideKeyboardMagnifier();
    }

    private static bool IsEdge(Grip grip) => grip is not (Grip.None or Grip.Move or Grip.Draw);

    private void HideKeyboardMagnifier()
    {
        magnifierTimer.Stop();
        InvalidateVisual();
    }

    private Rect ViewRect(PixelRect p)
    {
        double sx = frame.Width / clip!.Media.Width, sy = frame.Height / clip.Media.Height;
        return new(frame.X + p.Left * sx, frame.Y + p.Top * sy, p.Width * sx, p.Height * sy);
    }

    private Point Pixel(Point point) => new(
        Math.Round((point.X - frame.Left) * clip!.Media.Width / frame.Width),
        Math.Round((point.Y - frame.Top) * clip.Media.Height / frame.Height));

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (clip == null || frame.IsEmpty) return;
        Rect r = ViewRect(clip.Crop);
        var mask = new GeometryGroup { FillRule = FillRule.EvenOdd };
        mask.Children.Add(new RectangleGeometry(frame));
        mask.Children.Add(new RectangleGeometry(r));
        dc.DrawGeometry(Shade, null, mask);
        void Line(Grip edge, Point a, Point b)
        {
            bool active = (selected & edge) != 0 || (hover & edge) != 0;
            dc.DrawLine(new Pen(Brushes.Black, active ? 4 : 2.5), a, b);
            dc.DrawLine(new Pen(active ? Accent : Brushes.White, active ? 2.8 : 1.3), a, b);
        }
        Line(Grip.Top, r.TopLeft, r.TopRight);
        Line(Grip.Left, r.TopLeft, r.BottomLeft);
        Line(Grip.Bottom, r.BottomLeft, r.BottomRight);
        Line(Grip.Right, r.TopRight, r.BottomRight);
        foreach (var p in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
            dc.DrawRoundedRectangle(Brushes.White, new Pen(Brushes.Black, 1), new Rect(p.X - 3, p.Y - 3, 6, 6), 1, 1);
        if (IsMagnifierVisible && VideoVisual != null) DrawMagnifier(dc, r);
    }

    private void DrawMagnifier(DrawingContext dc, Rect crop)
    {
        const double width = 156, height = 104, gap = 16, margin = 4;
        if (RenderSize.Width < width + 2 * margin || RenderSize.Height < height + 2 * margin) return;

        Grip grip = IsMouseCaptured ? drag : selected;
        Point edge = new(
            (grip & Grip.Left) != 0 ? crop.Left : (grip & Grip.Right) != 0 ? crop.Right : Math.Clamp(gripPosition.X, crop.Left, crop.Right),
            (grip & Grip.Top) != 0 ? crop.Top : (grip & Grip.Bottom) != 0 ? crop.Bottom : Math.Clamp(gripPosition.Y, crop.Top, crop.Bottom));
        Point pointer = IsMouseCaptured ? gripPosition : edge;
        double x = pointer.X + gap + width <= RenderSize.Width - margin ? pointer.X + gap : pointer.X - gap - width;
        double y = pointer.Y - gap - height >= margin ? pointer.Y - gap - height : pointer.Y + gap;
        var lens = new Rect(Math.Clamp(x, margin, RenderSize.Width - width - margin),
            Math.Clamp(y, margin, RenderSize.Height - height - margin), width, height);
        var center = new Point(lens.X + width / 2, lens.Y + height / 2);

        // Keep individual source pixels visible even when the preview is heavily downscaled.
        double zoom = Math.Max(2.5, 2 * Math.Max(clip!.Media.Width / frame.Width, clip.Media.Height / frame.Height));
        Rect Enlarge(Rect rect) => new(center.X + (rect.X - edge.X) * zoom, center.Y + (rect.Y - edge.Y) * zoom,
            rect.Width * zoom, rect.Height * zoom);
        Rect enlargedFrame = Enlarge(frame);
        Rect visibleVideo = Rect.Intersect(lens, enlargedFrame);
        Rect enlargedCrop = Enlarge(crop);
        var viewbox = new Rect((visibleVideo.X - enlargedFrame.X) / enlargedFrame.Width,
            (visibleVideo.Y - enlargedFrame.Y) / enlargedFrame.Height, visibleVideo.Width / enlargedFrame.Width,
            visibleVideo.Height / enlargedFrame.Height);
        TileBrush preview = MagnifierImage is { } image ? new ImageBrush(image) : new VisualBrush(VideoVisual);
        preview.Viewbox = viewbox;
        preview.Stretch = Stretch.Fill;

        var outline = new RectangleGeometry(lens, 6, 6);
        dc.PushClip(outline);
        dc.DrawRectangle(Brushes.Black, null, lens);
        dc.DrawRectangle(preview, null, visibleVideo);
        dc.DrawGeometry(MagnifierShade, null, new CombinedGeometry(GeometryCombineMode.Exclude,
            new RectangleGeometry(visibleVideo), new RectangleGeometry(enlargedCrop)));
        dc.DrawRectangle(null, MagnifierGuide, enlargedCrop);
        dc.Pop();
        dc.DrawGeometry(null, MagnifierBorder, outline);
    }

    private Grip Hit(Point p)
    {
        if (clip == null || frame.IsEmpty) return Grip.None;
        Rect r = ViewRect(clip.Crop);
        const int margin = 8;
        Rect near = r; near.Inflate(margin, margin);
        if (near.Contains(p))
        {
            double left = Math.Abs(p.X - r.Left), right = Math.Abs(p.X - r.Right);
            double top = Math.Abs(p.Y - r.Top), bottom = Math.Abs(p.Y - r.Bottom);
            Grip x = Math.Min(left, right) <= margin ? (left <= right ? Grip.Left : Grip.Right) : Grip.None;
            Grip y = Math.Min(top, bottom) <= margin ? (top <= bottom ? Grip.Top : Grip.Bottom) : Grip.None;
            if ((x | y) != Grip.None) return x | y;
            if (r.Contains(p)) return Grip.Move;
        }
        return frame.Contains(p) ? Grip.Draw : Grip.None;
    }

    private void SetHover(Grip grip)
    {
        hover = grip;
        Cursor = grip switch
        {
            Grip.Left or Grip.Right => Cursors.SizeWE,
            Grip.Top or Grip.Bottom => Cursors.SizeNS,
            (Grip.Left | Grip.Top) or (Grip.Right | Grip.Bottom) => Cursors.SizeNWSE,
            (Grip.Left | Grip.Bottom) or (Grip.Right | Grip.Top) => Cursors.SizeNESW,
            Grip.Move => Cursors.SizeAll, Grip.Draw => Cursors.Cross, _ => Cursors.Arrow
        };
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point view = e.GetPosition(this);
        if (!IsMouseCaptured || clip == null) { SetHover(Hit(view)); return; }
        gripPosition = view;
        Point p = Pixel(view);
        if (drag == Grip.Draw)
        {
            int w = clip.Media.Width, h = clip.Media.Height;
            int l = Math.Clamp((int)Math.Min(origin.X, p.X), 0, w - 1), t = Math.Clamp((int)Math.Min(origin.Y, p.Y), 0, h - 1);
            clip.Crop = new(l, t, Math.Clamp((int)Math.Max(origin.X, p.X), l + 1, w), Math.Clamp((int)Math.Max(origin.Y, p.Y), t + 1, h));
        }
        else clip.Crop = original.Adjust(drag, (int)(p.X - origin.X), (int)(p.Y - origin.Y), clip.Media.Width, clip.Media.Height, Mirror);
        InvalidateVisual();
        Changed?.Invoke();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (clip == null) return;
        var p = e.GetPosition(this);
        drag = Hit(p);
        if (drag == Grip.None) return;
        HideKeyboardMagnifier();
        Focus();
        original = clip.Crop;
        origin = Pixel(p);
        selected = drag;
        gripPosition = p;
        CaptureMouse();
        SetHover(drag);
        if (IsMagnifierVisible) MagnifierShown?.Invoke();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        SetHover(Hit(e.GetPosition(this)));
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        drag = Grip.None;
        SetHover(Grip.None);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        HideKeyboardMagnifier();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (!IsMouseCaptured) SetHover(Grip.None);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (clip == null || selected is Grip.None or Grip.Draw) return;
        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
        int dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
        int dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
        if (dx == 0 && dy == 0) return;
        clip.Crop = clip.Crop.Adjust(selected, dx, dy, clip.Media.Width, clip.Media.Height, Mirror);
        if (IsEdge(selected) && !IsMouseCaptured)
        {
            magnifierTimer.Stop();
            magnifierTimer.Start();
            MagnifierShown?.Invoke();
        }
        InvalidateVisual();
        Changed?.Invoke();
        e.Handled = true;
    }
}
