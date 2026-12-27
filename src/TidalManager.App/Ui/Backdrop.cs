using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace TidalManager.App.Ui;

// Full-size artwork behind a page, as Zune's artist and album views have it. The picture itself fades
// out towards the page: the fade is baked into its pixels' alpha, cropped to the backdrop's shape, so
// there is no grey shade laid over it and it sits on Mica in light and dark themes alike. It zooms into
// place when it arrives, then breathes slowly.
internal sealed class Backdrop : Grid
{
    private static readonly Dictionary<string, byte[]> Recent = [];
    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
    private readonly Vector2 _centre, _radius;
    private readonly float _top;
    private readonly DispatcherTimer _resize = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private byte[]? _bytes;
    private double _aspect;
    private int _generation;
    private bool _arrived;

    // Centre and radius of the fade's ellipse, relative to the backdrop's size. Inside 55% of the radius
    // the picture is solid; it is gone at the rim, so any edge inside the window must be on or past the rim.
    // "top" also fades the uppermost part (that fraction of the height), so the buttons there stay readable.
    public Backdrop(Vector2 centre, Vector2 radius, float top = 0)
    {
        _centre = centre;
        _radius = radius;
        _top = top;
        IsHitTestVisible = false;
        _image.Opacity = 0;
        Children.Add(_image);
        // Re-crop when the shape changes a lot (window resized).
        _resize.Tick += (_, _) => { _resize.Stop(); _ = RenderAsync(); };
        SizeChanged += (_, _) =>
        {
            if (_bytes is null || ActualHeight <= 0) return;
            if (Math.Abs(ActualWidth / ActualHeight - _aspect) > 0.08) { _resize.Stop(); _resize.Start(); }
        };
    }

    public async Task LoadAsync(string? source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source) || !Uri.TryCreate(source, UriKind.Absolute, out var uri)) return;
        try
        {
            if (!Recent.TryGetValue(source, out var bytes))
            {
                bytes = uri.IsFile ? (File.Exists(uri.LocalPath) ? await File.ReadAllBytesAsync(uri.LocalPath, ct) : null)
                    : uri.Scheme == "https" ? await App.Http.GetByteArrayAsync(uri, ct) : null;
                if (bytes is null) return;
                if (Recent.Count > 6) Recent.Remove(Recent.Keys.First());
                Recent[source] = bytes;
            }
            _bytes = bytes;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException) { return; }
        if (ct.IsCancellationRequested) return;
        await RenderAsync();
    }

    private async Task RenderAsync()
    {
        if (_bytes is null) return;
        var generation = ++_generation;
        var aspect = ActualWidth > 0 && ActualHeight > 0 ? ActualWidth / ActualHeight : 1;
        WriteableBitmap? bitmap;
        try { bitmap = await FadeAsync(_bytes, aspect); }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException) { return; }
        if (bitmap is null || generation != _generation) return;
        _aspect = aspect;
        _image.Source = bitmap;
        if (!_arrived)
        {
            _arrived = true;
            Arrive();
        }
    }

    // Decodes the picture cropped to the backdrop's shape and multiplies the fade into every pixel.
    private async Task<WriteableBitmap?> FadeAsync(byte[] bytes, double aspect)
    {
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        double sourceW = decoder.OrientedPixelWidth, sourceH = decoder.OrientedPixelHeight;
        if (sourceW <= 0 || sourceH <= 0) return null;
        // Scale so the picture covers the target shape, at most 1400 px on its long side, then crop.
        var longSide = 1400.0;
        var targetW = aspect >= 1 ? longSide : longSide * aspect;
        var targetH = aspect >= 1 ? longSide / aspect : longSide;
        var scale = Math.Max(targetW / sourceW, targetH / sourceH);
        var scaledW = (uint)Math.Max(1, Math.Round(sourceW * scale));
        var scaledH = (uint)Math.Max(1, Math.Round(sourceH * scale));
        var cropW = (uint)Math.Min(scaledW, Math.Round(targetW));
        var cropH = (uint)Math.Min(scaledH, Math.Round(targetH));
        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW, ScaledHeight = scaledH, InterpolationMode = BitmapInterpolationMode.Fant,
            // Centred across, nearer the top down (faces are usually in the upper part of a photo).
            Bounds = new BitmapBounds { X = (scaledW - cropW) / 2, Y = (uint)((scaledH - cropH) * 0.25), Width = cropW, Height = cropH }
        };
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        var pixels = data.DetachPixelData();
        int w = (int)cropW, h = (int)cropH;
        var centre = _centre;
        var radius = _radius;
        var top = _top;
        await Task.Run(() =>
        {
            for (var y = 0; y < h; y++)
            {
                var dy = ((y + 0.5f) / h - centre.Y) / radius.Y;
                var u = top > 0 ? Math.Clamp((y + 0.5f) / h / top, 0, 1) : 1;
                var ceiling = 0.25f + 0.75f * u * u * (3 - 2 * u);
                for (var x = 0; x < w; x++)
                {
                    var dx = ((x + 0.5f) / w - centre.X) / radius.X;
                    var t = Math.Clamp((MathF.Sqrt(dx * dx + dy * dy) - 0.55f) / 0.45f, 0, 1);
                    var alpha = (1 - t * t * (3 - 2 * t)) * ceiling;
                    var i = (y * w + x) * 4;
                    pixels[i] = (byte)(pixels[i] * alpha);
                    pixels[i + 1] = (byte)(pixels[i + 1] * alpha);
                    pixels[i + 2] = (byte)(pixels[i + 2] * alpha);
                    pixels[i + 3] = (byte)(pixels[i + 3] * alpha);
                }
            }
        });
        var bitmap = new WriteableBitmap(w, h);
        using (var buffer = bitmap.PixelBuffer.AsStream()) await buffer.WriteAsync(pixels);
        bitmap.Invalidate();
        return bitmap;
    }

    // Zooms in from a little larger and fades up, then drifts by a few percent, endlessly.
    // Set when the tapped cover flew up into the backdrop: the picture then just settles, without its own zoom.
    public bool Flown { get; set; }

    private void Arrive()
    {
        if (!Motion.Enabled)
        {
            _image.Opacity = 1;
            return;
        }
        _image.Opacity = 1;
        var visual = ElementCompositionPreview.GetElementVisual(_image);
        var compositor = visual.Compositor;
        visual.CenterPoint = new Vector3((float)ActualWidth * 0.6f, (float)ActualHeight * 0.35f, 0);
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var zoom = compositor.CreateVector3KeyFrameAnimation();
        zoom.InsertKeyFrame(0, Flown ? new Vector3(1.03f, 1.03f, 1) : new Vector3(1.28f, 1.28f, 1));
        zoom.InsertKeyFrame(1, Vector3.One, ease);
        zoom.Duration = TimeSpan.FromMilliseconds(1700);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1, ease);
        fade.Duration = TimeSpan.FromMilliseconds(Flown ? 450 : 1100);
        visual.StartAnimation("Scale", zoom);
        visual.StartAnimation("Opacity", fade);
        batch.End();
        batch.Completed += (_, _) =>
        {
            var breathe = compositor.CreateVector3KeyFrameAnimation();
            breathe.InsertKeyFrame(0, Vector3.One);
            breathe.InsertKeyFrame(1, new Vector3(1.07f, 1.07f, 1), compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.55f, 1f)));
            breathe.Duration = TimeSpan.FromSeconds(26);
            breathe.IterationBehavior = AnimationIterationBehavior.Forever;
            breathe.Direction = AnimationDirection.Alternate;
            visual.StartAnimation("Scale", breathe);
        };
    }
}
