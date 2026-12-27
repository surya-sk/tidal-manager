using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace TidalManager.App.Ui;

// A Windows Phone style panorama: lowercase section headings in the accent colour, content that runs
// past the right edge, headings that trail the content (parallax), an optional giant title and a
// background picture that moves slower still.
internal sealed class Panorama : Grid
{
    private readonly StackPanel _line = new() { Orientation = Orientation.Horizontal, Spacing = 64 };
    private readonly ScrollViewer _scroller;
    private readonly List<Action> _layouts = [];
    private readonly List<Action> _shifts = [];
    private readonly StackPanel _arrows;
    private readonly TextBlock? _title;
    private readonly FrameworkElement? _background;
    private readonly TranslateTransform _titleShift = new(), _backgroundShift = new();
    private double _top;

    // A faint title sits behind the content, huge, instead of above it (the hub's watermark).
    private readonly bool _faint;

    // Zune's artist title: the name so large it spans the window and runs past its edge.
    private readonly bool _giant;

    public FrameworkElement? Title => _title;

    private const double BackdropDrift = 160;

    public Panorama(string? title = null, string? background = null, double offset = 0, bool faint = false, bool giant = false)
    {
        _faint = faint;
        _giant = giant;
        if (background is not null)
        {
            // The picture sits on the right and fades away to the left and below.
            var backdrop = new Backdrop(new(0.7f, 0.3f), new(0.68f, 0.68f), top: 0.14f)
            {
                HorizontalAlignment = HorizontalAlignment.Right, RenderTransform = _backgroundShift,
                // It overhangs the right edge by as much as it can drift, so its edge never shows. Dimmed so
                // the content over it reads first.
                Margin = new Thickness(0, 0, -BackdropDrift, 0), Opacity = 0.62
            };
            _ = backdrop.LoadAsync(background);
            Children.Add(backdrop);
            _background = backdrop;
        }
        _line.Padding = new Thickness(Metro.Gutter, 0, 160, 0);
        _scroller = new ScrollViewer
        {
            Content = _line, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            ZoomMode = ZoomMode.Disabled, IsTabStop = false
        };
        if (title is not null)
        {
            // The title is wider than the window and slides slower than the content.
            _title = Metro.Text(title.ToLowerInvariant(), 132, Tone.Main, -60);
            _title.TextTrimming = TextTrimming.None;
            _title.IsHitTestVisible = false;
            _title.RenderTransform = _titleShift;
            _title.Margin = new Thickness(Metro.Gutter - 8, 96, 0, 0);
            _title.VerticalAlignment = VerticalAlignment.Top;
            _title.HorizontalAlignment = HorizontalAlignment.Left;
            if (faint) _title.Opacity = 0.1;
            Children.Add(_title);
        }
        Children.Add(_scroller);
        _arrows = Metro.Row(12, Metro.Circle("", "Scroll left", () => Page(-1)), Metro.Circle("", "Scroll right", () => Page(1)));
        _arrows.HorizontalAlignment = HorizontalAlignment.Right;
        _arrows.VerticalAlignment = VerticalAlignment.Bottom;
        _arrows.Margin = new Thickness(0, 0, Metro.Gutter, 10);
        Children.Add(_arrows);

        _scroller.ViewChanged += (_, _) => Update();
        _line.SizeChanged += (_, _) => Update();
        SizeChanged += (_, _) => Layout();
        Loaded += (_, _) =>
        {
            Layout();
            if (offset > 0) _scroller.ChangeView(offset, null, null, true);
        };
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, args) =>
        {
            var point = args.GetCurrentPoint(this).Properties;
            if (point.IsHorizontalMouseWheel || IsInsideVerticalList(args.OriginalSource as DependencyObject)) return;
            _scroller.ChangeView(Math.Clamp(_scroller.HorizontalOffset - point.MouseWheelDelta * 1.7, 0, _scroller.ScrollableWidth), null, null);
            args.Handled = true;
        }), true);
        KeyDown += (_, args) =>
        {
            if (args.Key is VirtualKey.PageDown or VirtualKey.PageUp)
            {
                Page(args.Key == VirtualKey.PageDown ? 1 : -1);
                args.Handled = true;
            }
        };
    }

    public double Offset => _scroller.HorizontalOffset;

    // Space above the sections when there is no giant title (the top bar sits there).
    public double TopInset { get; set; } = 112;

    public IEnumerable<UIElement> Sections => _line.Children;

    // Adds a section with an accent heading. Width null lets the content decide (tile grids).
    public StackPanel AddSection(string heading, FrameworkElement content, double? width = null, Action? more = null,
        string? note = null)
    {
        var section = new StackPanel { Spacing = 52 };
        var header = Metro.Row(14);
        var label = Metro.Text(heading.ToLowerInvariant(), 58, Tone.Accent, -38);
        header.Children.Add(label);
        if (more is not null) header.Children.Add(Metro.Circle("", "See all " + heading, more, 38));
        if (note is not null)
        {
            var caption = Metro.Text(note, 15, Tone.Quiet);
            caption.VerticalAlignment = VerticalAlignment.Bottom;
            caption.Margin = new Thickness(0, 0, 0, 10);
            header.Children.Add(caption);
        }
        var shift = new TranslateTransform();
        header.RenderTransform = shift;
        section.Children.Add(header);
        section.Children.Add(content);
        if (width is { } fixedWidth) section.Width = fixedWidth;
        _line.Children.Add(section);
        _layouts.Add(() =>
        {
            var available = _scroller.ActualHeight - _top;
            label.FontSize = available < 420 ? 40 : available < 600 ? 50 : 60;
            var body = Math.Max(120, available - label.FontSize * 1.42 - 66 - 56);
            switch (content)
            {
                case TileGrid grid: grid.Fit(body); break;
                case CoverList covers: covers.Fit(body); break;
                case IFitsHeight fits: fits.Fit(body); break;
                case FrameworkElement list when width is not null: list.Height = body; break;
            }
        });
        _shifts.Add(() =>
        {
            // Headings trail the content as it scrolls past, Windows Phone style.
            var x = section.TransformToVisual(_scroller).TransformPoint(new Point()).X;
            shift.X = Math.Clamp((Metro.Gutter - x) * 0.3, 0, Math.Max(0, section.ActualWidth - header.ActualWidth));
        });
        if (IsLoaded) Layout();
        return section;
    }

    public void Clear()
    {
        _line.Children.Clear();
        _layouts.Clear();
        _shifts.Clear();
    }

    public void Page(int direction) =>
        _scroller.ChangeView(Math.Clamp(_scroller.HorizontalOffset + direction * _scroller.ViewportWidth * 0.8, 0,
            _scroller.ScrollableWidth), null, null);

    private void Layout()
    {
        _top = _title is null || _faint ? TopInset : Math.Max(150, Math.Min(250, ActualHeight * 0.27));
        if (_title is not null && _faint)
        {
            // Big enough to run well past the window's edge, with its top behind the section headings.
            // Sharing the section headings' baseline, so it fills the band above the covers.
            _title.FontSize = Math.Clamp(ActualHeight * 0.24, 160, 300);
            var headingBaseline = _top + 60 * 0.92;
            _title.Margin = new Thickness(Metro.Gutter - 14, headingBaseline - _title.FontSize * 0.92, 0, 0);
        }
        else if (_title is not null && _giant)
        {
            var length = Math.Max(3, _title.Text.Length);
            _title.FontSize = Math.Clamp(ActualWidth * 1.08 / (length * 0.47), 110, Math.Max(110, ActualHeight * 0.27));
            _title.Margin = new Thickness(Metro.Gutter - _title.FontSize * 0.06, 46, 0, 0);
            _top = 46 + _title.FontSize * 1.24;
        }
        else if (_title is not null)
        {
            // The sections start below the title's descenders.
            _title.FontSize = Math.Clamp(ActualHeight * 0.13, 64, 132);
            _title.Margin = new Thickness(Metro.Gutter - 6, 70, 0, 0);
            _top = 70 + _title.FontSize * 1.22;
        }
        _scroller.Padding = new Thickness(0, _top, 0, 0);
        if (_background is FrameworkElement art)
        {
            art.Width = Math.Min(ActualWidth * 0.78, ActualHeight * 1.2) + BackdropDrift;
            art.Height = ActualHeight;
        }
        foreach (var layout in _layouts) layout();
        Update();
    }

    private void Update()
    {
        foreach (var shift in _shifts) shift();
        var offset = _scroller.HorizontalOffset;
        _titleShift.X = -offset * 0.45;
        _backgroundShift.X = -Math.Min(offset * 0.08, BackdropDrift);
        _arrows.Visibility = _scroller.ScrollableWidth > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool IsInsideVerticalList(DependencyObject? source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ListViewBase or ScrollViewer { VerticalScrollMode: not ScrollMode.Disabled, ScrollableHeight: > 0 }) return true;
        return false;
    }
}

// Square tiles laid out in as many rows as fit the height, running sideways.
internal sealed class TileGrid : Grid
{
    private readonly List<Button> _tiles = [];
    private readonly int _maxRows;

    public TileGrid(int maxRows = 3, bool hero = false, double maxSize = 420)
    {
        _maxRows = maxRows;
        _maxSize = maxSize;
        Hero = hero;
        ColumnSpacing = 12;
        RowSpacing = 12;
    }

    // The first tile is shown large, across two rows, with the rest beside it (Zune's hub layout).
    public bool Hero { get; set; }

    private readonly double _maxSize;

    public IReadOnlyList<Button> Tiles => _tiles;

    public void Add(Button tile)
    {
        _tiles.Add(tile);
        Children.Add(tile);
    }

    // Space kept free below the grid (the mini player sits there while music plays).
    public double Reserve { get; init; }

    public void Fit(double height)
    {
        if (_tiles.Count == 0) return;
        height = Math.Max(120, height - Reserve);
        // A tile is its square cover plus two lines of text.
        const double text = 45;
        var hero = Hero && _tiles.Count >= 3;
        // Jellyfin Metro's hub rule: three rows on a tall window, two on a medium one, one on a short one;
        // covers fill the height left after their captions.
        var fitRows = height >= 760 ? 3 : height >= 220 ? 2 : 1;
        var rows = hero ? 2 : Math.Min(Math.Min(_maxRows, fitRows), _tiles.Count);
        var size = Math.Clamp(Math.Floor((height - (rows - 1) * RowSpacing) / rows - text), 52, _maxSize);
        // Only whole columns: a lone cover trailing a section looks like a mistake.
        var shown = hero || _tiles.Count <= rows ? _tiles.Count : _tiles.Count / rows * rows;
        for (var i = 0; i < _tiles.Count; i++) _tiles[i].Visibility = i < shown ? Visibility.Visible : Visibility.Collapsed;
        var rest = hero ? _tiles.Count - 1 : shown;
        var columns = (hero ? 2 : 0) + (rest + rows - 1) / rows;
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        for (var r = 0; r < rows; r++) RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var c = 0; c < columns; c++) ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var start = 0;
        if (hero)
        {
            var first = _tiles[0];
            SetRow(first, 0);
            SetColumn(first, 0);
            SetRowSpan(first, rows);
            SetColumnSpan(first, 2);
            // Two small tiles plus the gap between them, less the hero's own caption.
            var big = size * 2 + ColumnSpacing;
            first.Width = big;
            first.VerticalAlignment = VerticalAlignment.Top;
            if (first.Tag is FrameworkElement cover) cover.Height = Math.Min(big, size * 2 + RowSpacing);
            start = 1;
        }
        for (var i = start; i < shown; i++)
        {
            var tile = _tiles[i];
            var index = i - start;
            SetRow(tile, index % rows);
            SetColumn(tile, (hero ? 2 : 0) + index / rows);
            SetRowSpan(tile, 1);
            SetColumnSpan(tile, 1);
            tile.Width = size;
            tile.VerticalAlignment = VerticalAlignment.Top;
            if (tile.Tag is FrameworkElement cover) cover.Height = size;
        }
    }
}

// A column of entries, each a square cover beside a title and caption. Covers are sized so the column
// fills the section's height, however tall the window is.
internal sealed class CoverList : StackPanel
{
    private const double Gap = 14;
    private readonly List<(Button Button, FrameworkElement Cover)> _rows = [];

    public CoverList() => Spacing = Gap;

    public void Add(Button row, FrameworkElement cover)
    {
        _rows.Add((row, cover));
        Children.Add(row);
    }

    public void Fit(double height)
    {
        if (_rows.Count == 0) return;
        var size = Math.Clamp(Math.Floor((height - (_rows.Count - 1) * Gap) / _rows.Count), 56, 150);
        foreach (var (_, cover) in _rows) cover.Width = cover.Height = size;
        Width = size + 18 + 400;
    }
}

// Content that sizes itself to the height a panorama section has.
internal interface IFitsHeight
{
    void Fit(double height);
}
