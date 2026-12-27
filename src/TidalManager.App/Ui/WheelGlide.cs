using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidalManager.App.Ui;

// Smooth sideways scrolling of a panorama with the mouse wheel.
//
// An animated ChangeView per wheel event makes the wheel crawl and judder: each call starts a fresh animation
// from wherever the last one had got to, and a high-resolution wheel (the Surface Arc's touch strip, a
// free-spinning wheel, a touchpad) sends events faster than that animation runs, so it never gets going. The
// ScrollViewer's own wheel handling also ran first and fought it. Here the wheel moves a target, and every frame
// the view closes on it by an amount based on the time elapsed, so it glides the same at 60 Hz as at 240 Hz.
internal sealed class WheelGlide
{
    private static readonly ConditionalWeakTable<ScrollViewer, WheelGlide> All = new();

    // The same wheel event reaches several hooks (and nested panoramas): only the first one acts on it.
    private static ulong _lastEvent;

    // How fast the view closes the gap: about 95% of it in 3 / Speed seconds.
    private const double Speed = 16;

    private readonly ScrollViewer _scroller;
    private double _target, _position;
    private TimeSpan _lastFrame;
    private bool _running;

    private WheelGlide(ScrollViewer scroller)
    {
        _scroller = scroller;
        // Touch or the scroll bar take over from a glide in progress.
        scroller.DirectManipulationStarted += (_, _) => Stop();
        scroller.Unloaded += (_, _) => Stop();
    }

    public static WheelGlide For(ScrollViewer scroller) => All.GetValue(scroller, s => new WheelGlide(s));

    // False jumps instead of gliding (animations turned off).
    public Func<bool> Animate { get; set; } = () => true;

    // Where the view is heading, so quick wheel turns and button presses add up instead of restarting.
    public double Target => _running ? _target : _scroller.HorizontalOffset;

    public void By(double pixels) => To(Target + pixels);

    public void To(double offset)
    {
        _target = Math.Clamp(offset, 0, _scroller.ScrollableWidth);
        if (!Animate())
        {
            Stop();
            _scroller.ChangeView(_target, null, null, true);
            return;
        }
        if (_running) return;
        _position = _scroller.HorizontalOffset;
        _lastFrame = TimeSpan.Zero;
        _running = true;
        CompositionTarget.Rendering += OnFrame;
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    // Routes the wheel to this panorama. Hooked on the scroller's content, so it runs before the ScrollViewer's
    // own wheel handling, and on an element around the scroller for the parts the content doesn't cover. Seen
    // even when handled: lists mark wheels handled although they can't use them. skip leaves a vertical wheel
    // alone, for a list under the pointer that scrolls by itself.
    public void Attach(UIElement content, UIElement outer, double perUnit, Func<PointerRoutedEventArgs, bool>? skip = null)
    {
        var handler = new PointerEventHandler((_, e) =>
        {
            var point = e.GetCurrentPoint(null);
            if (point.Timestamp == _lastEvent)
            {
                e.Handled = true;
                return;
            }
            var wheel = point.Properties;
            if (!wheel.IsHorizontalMouseWheel && skip?.Invoke(e) == true) return;
            _lastEvent = point.Timestamp;
            // A vertical wheel turned towards you, or a horizontal one pushed right, moves on to the right.
            By((wheel.IsHorizontalMouseWheel ? wheel.MouseWheelDelta : -wheel.MouseWheelDelta) * perUnit);
            e.Handled = true;
        });
        content.AddHandler(UIElement.PointerWheelChangedEvent, handler, true);
        if (!ReferenceEquals(content, outer)) outer.AddHandler(UIElement.PointerWheelChangedEvent, handler, true);
    }

    private void OnFrame(object? sender, object args)
    {
        var now = ((RenderingEventArgs)args).RenderingTime;
        if (now == _lastFrame) return;
        var seconds = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - _lastFrame).TotalSeconds, 0.05);
        _lastFrame = now;
        _target = Math.Clamp(_target, 0, _scroller.ScrollableWidth);
        _position += (_target - _position) * (1 - Math.Exp(-Speed * seconds));
        if (Math.Abs(_target - _position) < 0.5)
        {
            _position = _target;
            Stop();
        }
        _scroller.ChangeView(_position, null, null, true);
    }
}
