using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace TidalManager.App.Ui;

// Metro motion: fast exponential ease-outs, staggered entrances, turnstiles and parallax. All of it is
// skipped when Windows' "Animation effects" setting is off.
internal static class Motion
{
    private static readonly UISettings Settings = new();

    public static bool Enabled => Settings.AnimationsEnabled;

    private static Compositor? _compositor;
    private static CompositionEasingFunction? _ease, _soft;

    private static Compositor Compositor(UIElement element) =>
        _compositor ??= ElementCompositionPreview.GetElementVisual(element).Compositor;

    // Exponential-style ease out, the signature Metro curve.
    private static CompositionEasingFunction Ease(UIElement element) =>
        _ease ??= Compositor(element).CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));

    private static CompositionEasingFunction Soft(UIElement element) =>
        _soft ??= Compositor(element).CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(0.2f, 1f));

    // Slides and fades an element in from (dx, dy).
    public static void Enter(UIElement element, double dx, double dy = 0, int delay = 0, int duration = 700)
    {
        if (!Enabled) return;
        duration = Math.Max(duration, 20);
        delay = Math.Max(delay, 0);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = Compositor(element);
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0, new Vector3((float)dx, (float)dy, 0));
        slide.InsertKeyFrame(1, Vector3.Zero, Ease(element));
        slide.Duration = TimeSpan.FromMilliseconds(duration);
        slide.DelayTime = TimeSpan.FromMilliseconds(delay);
        slide.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1, Soft(element));
        fade.Duration = TimeSpan.FromMilliseconds(duration * 0.55);
        fade.DelayTime = TimeSpan.FromMilliseconds(delay);
        fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        visual.StartAnimation("Translation", slide);
        visual.StartAnimation("Opacity", fade);
    }

    // Staggers the children of a panel in, one after another.
    public static void Cascade(IEnumerable<UIElement> elements, double dx, double dy = 0, int start = 0, int step = 45,
        int max = 14, int duration = 700)
    {
        var index = 0;
        foreach (var element in elements)
        {
            if (index >= max) break;
            Enter(element, dx, dy, start + step * index++, duration);
        }
    }

    // Leaves quickly, then continues. Used before a page is replaced.
    public static void Exit(UIElement element, double dx, Action then, int duration = 170)
    {
        if (!Enabled) { then(); return; }
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = Compositor(element);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(1, new Vector3((float)dx, 0, 0), Soft(element));
        slide.Duration = TimeSpan.FromMilliseconds(duration);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1, 0);
        fade.Duration = TimeSpan.FromMilliseconds(duration);
        visual.StartAnimation("Translation", slide);
        visual.StartAnimation("Opacity", fade);
        batch.End();
        batch.Completed += (_, _) => then();
    }

    // Windows Phone's turnstile: tiles swing in around their left edge, one after another.
    public static void Turnstile(IEnumerable<FrameworkElement> elements, bool forward = true, int start = 60, int step = 35, int max = 18)
    {
        if (!Enabled) return;
        var index = 0;
        foreach (var element in elements)
        {
            if (index >= max) break;
            var projection = new PlaneProjection { CenterOfRotationX = forward ? 0 : 1, RotationY = forward ? -80 : 80 };
            element.Projection = projection;
            element.Opacity = 0;
            var delay = TimeSpan.FromMilliseconds(start + step * index++);
            var board = new Storyboard();
            var turn = new DoubleAnimation
            {
                From = forward ? -80 : 80, To = 0, BeginTime = delay, Duration = TimeSpan.FromMilliseconds(620),
                EasingFunction = new ExponentialEase { Exponent = 6, EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(turn, projection);
            Storyboard.SetTargetProperty(turn, nameof(PlaneProjection.RotationY));
            var show = new DoubleAnimation { From = 0, To = 1, BeginTime = delay, Duration = TimeSpan.FromMilliseconds(200) };
            Storyboard.SetTarget(show, element);
            Storyboard.SetTargetProperty(show, nameof(UIElement.Opacity));
            board.Children.Add(turn);
            board.Children.Add(show);
            board.Completed += (_, _) => { element.Projection = null; element.Opacity = 1; };
            board.Begin();
        }
    }

    public static void FadeIn(UIElement element, int duration = 300, int delay = 0)
    {
        if (!Enabled) { element.Opacity = 1; return; }
        var board = new Storyboard();
        var fade = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(duration), BeginTime = TimeSpan.FromMilliseconds(delay) };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
        board.Children.Add(fade);
        board.Begin();
    }

    // Press feedback for tiles: the tile sinks slightly towards the pointer, as on Windows Phone.
    public static void Tilt(FrameworkElement element)
    {
        void Press(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
        {
            if (!Enabled || element.ActualWidth <= 0) return;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var point = args.GetCurrentPoint(element).Position;
            var x = (float)(point.X / element.ActualWidth - 0.5);
            var y = (float)(point.Y / element.ActualHeight - 0.5);
            visual.CenterPoint = new Vector3((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
            // Lean away from the pressed point: rotate about the axis perpendicular to it.
            visual.RotationAxis = new Vector3(y, -x, 0) is var axis && axis.LengthSquared() > 0.0001f ? Vector3.Normalize(axis) : Vector3.UnitX;
            var compositor = Compositor(element);
            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(1, new Vector3(0.965f, 0.965f, 1), Ease(element));
            scale.Duration = TimeSpan.FromMilliseconds(120);
            var turn = compositor.CreateScalarKeyFrameAnimation();
            turn.InsertKeyFrame(1, 4f * MathF.Min(1, MathF.Sqrt(x * x + y * y) * 2), Ease(element));
            turn.Duration = TimeSpan.FromMilliseconds(120);
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("RotationAngleInDegrees", turn);
        }
        void Release()
        {
            if (!Enabled) return;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = Compositor(element);
            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(1, Vector3.One, Ease(element));
            scale.Duration = TimeSpan.FromMilliseconds(300);
            var turn = compositor.CreateScalarKeyFrameAnimation();
            turn.InsertKeyFrame(1, 0, Ease(element));
            turn.Duration = TimeSpan.FromMilliseconds(300);
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("RotationAngleInDegrees", turn);
        }
        element.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, args) => Press(args)), true);
        element.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Release()), true);
        element.PointerCaptureLost += (_, _) => Release();
        element.PointerExited += (_, _) => Release();
    }

    // A slow, endless drift and zoom for full-screen artwork.
    public static void Drift(UIElement element, float scale = 1.14f, float travel = 40, int seconds = 38)
    {
        if (!Enabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = Compositor(element);
        if (element is FrameworkElement framework)
        {
            void Center() => visual.CenterPoint = new Vector3((float)framework.ActualWidth / 2, (float)framework.ActualHeight / 2, 0);
            framework.SizeChanged += (_, _) => Center();
            Center();
        }
        var zoom = compositor.CreateVector3KeyFrameAnimation();
        zoom.InsertKeyFrame(0, Vector3.One);
        zoom.InsertKeyFrame(1, new Vector3(scale, scale, 1));
        zoom.Duration = TimeSpan.FromSeconds(seconds);
        zoom.IterationBehavior = AnimationIterationBehavior.Forever;
        zoom.Direction = AnimationDirection.Alternate;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var pan = compositor.CreateVector3KeyFrameAnimation();
        pan.InsertKeyFrame(0, new Vector3(-travel, 0, 0));
        pan.InsertKeyFrame(1, new Vector3(travel, -travel / 2, 0));
        pan.Duration = TimeSpan.FromSeconds(seconds * 0.8);
        pan.IterationBehavior = AnimationIterationBehavior.Forever;
        pan.Direction = AnimationDirection.Alternate;
        visual.StartAnimation("Scale", zoom);
        visual.StartAnimation("Translation", pan);
    }

    // Moves an element continuously across, for Zune's giant background type.
    public static void Glide(UIElement element, float distance, int seconds)
    {
        if (!Enabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = Compositor(element);
        var move = compositor.CreateVector3KeyFrameAnimation();
        move.InsertKeyFrame(0, Vector3.Zero);
        move.InsertKeyFrame(1, new Vector3(-distance, 0, 0), compositor.CreateLinearEasingFunction());
        move.Duration = TimeSpan.FromSeconds(seconds);
        move.IterationBehavior = AnimationIterationBehavior.Forever;
        move.Direction = AnimationDirection.Alternate;
        visual.StartAnimation("Translation", move);
    }

    public static void Stop(UIElement element)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Translation");
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
    }

    // Animated artwork between views: the tapped cover flies to its place on the next page.
    public static void PrepareConnected(string key, UIElement? source)
    {
        if (!Enabled || source is null) return;
        try { ConnectedAnimationService.GetForCurrentView().PrepareToAnimate(key, source); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    // True when a prepared animation flew to the destination. "grow" uses the slower curve, for a cover that
    // becomes a whole-window backdrop.
    public static bool StartConnected(string key, UIElement destination, bool grow = false)
    {
        try
        {
            var service = ConnectedAnimationService.GetForCurrentView();
            var animation = service.GetAnimation(key);
            if (animation is null) return false;
            animation.Configuration = grow ? new BasicConnectedAnimationConfiguration() : new DirectConnectedAnimationConfiguration();
            service.DefaultDuration = TimeSpan.FromMilliseconds(grow ? 520 : 300);
            return animation.TryStart(destination);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; }
    }
}
