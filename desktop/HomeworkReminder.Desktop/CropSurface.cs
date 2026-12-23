using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HomeworkReminder.Desktop;

internal sealed class CropSurface : FrameworkElement
{
    private BitmapSource? source;
    private double[]? selection;
    private Point? start;

    public event Action<double[]>? RegionDrawn;

    public void Show(BitmapSource? image, double[]? box)
    {
        source = image;
        selection = box;
        InvalidateVisual();
    }

    private Rect ImageBounds()
    {
        if (source is null || ActualWidth <= 0 || ActualHeight <= 0) return Rect.Empty;
        var scale = Math.Min(ActualWidth / source.PixelWidth, ActualHeight / source.PixelHeight);
        var width = source.PixelWidth * scale;
        var height = source.PixelHeight * scale;
        return new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(Brushes.Gainsboro, null, new Rect(RenderSize));
        var bounds = ImageBounds();
        if (source is null || bounds.IsEmpty) return;
        drawingContext.DrawImage(source, bounds);
        if (selection is not { Length: 4 } box) return;
        var region = new Rect(bounds.Left + box[0] * bounds.Width, bounds.Top + box[1] * bounds.Height,
            (box[2] - box[0]) * bounds.Width, (box[3] - box[1]) * bounds.Height);
        drawingContext.DrawRectangle(new SolidColorBrush(Color.FromArgb(60, 216, 120, 59)), new Pen(Brushes.DarkOrange, 2), region);
    }

    private static Point Normalize(Point point, Rect bounds) => new(
        Math.Clamp((point.X - bounds.Left) / bounds.Width, 0, 1),
        Math.Clamp((point.Y - bounds.Top) / bounds.Height, 0, 1));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var bounds = ImageBounds();
        var pointer = e.GetPosition(this);
        if (!bounds.Contains(pointer) || !CaptureMouse()) return;
        start = Normalize(pointer, bounds);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (BoxAt(e.GetPosition(this)) is not { } box) return;
        selection = box;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (start is null) return;
        var box = BoxAt(e.GetPosition(this));
        start = null;
        ReleaseMouseCapture();
        if (box is not null && box[0] < box[2] && box[1] < box[3])
            RegionDrawn?.Invoke(box);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        start = null;
        base.OnLostMouseCapture(e);
    }

    private double[]? BoxAt(Point pointer)
    {
        var bounds = ImageBounds();
        if (start is not { } anchor || bounds.IsEmpty) return null;
        var end = Normalize(pointer, bounds);
        return [Math.Min(anchor.X, end.X), Math.Min(anchor.Y, end.Y), Math.Max(anchor.X, end.X), Math.Max(anchor.Y, end.Y)];
    }
}
