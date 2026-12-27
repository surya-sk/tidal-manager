using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidalManager.App.Services;

namespace TidalManager.App.Ui;

// One tile in a wall. The picture is only decoded when the tile is realised on screen.
public sealed class WallItem : INotifyPropertyChanged
{
    private double _size = 180;
    private ImageSource? _picture;
    private bool _pictureLoaded;

    public required string Title { get; init; }
    public string Caption { get; init; } = "";
    public string? Artwork { get; init; }
    public string Glyph { get; init; } = "";
    public required Action Open { get; init; }
    public Action<FrameworkElement>? Menu { get; init; }

    public double Size
    {
        get => _size;
        set { if (_size == value) return; _size = value; PropertyChanged?.Invoke(this, new(nameof(Size))); }
    }

    public ImageSource? Picture
    {
        get
        {
            if (!_pictureLoaded) { _pictureLoaded = true; _picture = Services.Artwork.Image(Artwork, 360); }
            return _picture;
        }
    }

    public override string ToString() => Caption.Length > 0 ? $"{Title}, {Caption}" : Title;

    public event PropertyChangedEventHandler? PropertyChanged;
}

// A virtualised wall of tiles that fills the height and scrolls sideways, like a panorama section
// that never ends. Large libraries stay smooth because only visible tiles exist.
internal sealed class TileWall : GridView
{
    private readonly ObservableCollection<WallItem> _items = [];
    private readonly bool _names;

    public TileWall(IEnumerable<WallItem> items, bool names = false)
    {
        _names = names;
        foreach (var item in items) _items.Add(item);
        ItemsSource = _items;
        ItemTemplate = (DataTemplate)Application.Current.Resources[names ? "NameTemplate" : "TileTemplate"];
        SelectionMode = ListViewSelectionMode.None;
        IsItemClickEnabled = true;
        ItemClick += (_, args) => ((WallItem)args.ClickedItem).Open();
        ItemsPanel = (ItemsPanelTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            """
            <ItemsPanelTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <ItemsWrapGrid Orientation="Vertical" />
            </ItemsPanelTemplate>
            """);
        ScrollViewer.SetHorizontalScrollMode(this, ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(this, ScrollBarVisibility.Hidden);
        ScrollViewer.SetVerticalScrollMode(this, ScrollMode.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(this, ScrollBarVisibility.Disabled);
        Padding = new Thickness(Metro.Gutter, 0, 160, 0);
        ItemContainerStyle = ContainerStyle();
        SizeChanged += (_, _) => Fit();
        ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.ItemContainer.Tag is not null) return;
            args.ItemContainer.Tag = true;
            Motion.Tilt(args.ItemContainer);
            args.ItemContainer.ContextRequested += (sender, e) =>
            {
                if (((GridViewItem)sender).Content is WallItem { Menu: { } menu }) menu((FrameworkElement)sender);
                e.Handled = true;
            };
        };
        // The mouse wheel scrolls sideways.
        // Hooked on the scroller's content once the template exists, so it runs before the scroller's own wheel.
        var wheelAttached = false;
        Loaded += (_, _) =>
        {
            if (wheelAttached || FindScroller(this) is not { Content: UIElement content } scroller) return;
            wheelAttached = true;
            WheelGlide.For(scroller).Attach(content, this, 1.7);
        };
    }

    public ObservableCollection<WallItem> Entries => _items;

    private void Fit()
    {
        var height = ActualHeight - 8;
        if (height <= 0) return;
        double size;
        if (_names) size = 320;
        else
        {
            const double text = 60;
            var rows = Math.Clamp((int)(height / (170 + text)), 1, 3);
            size = Math.Clamp(Math.Floor(height / rows - text - 14), 110, 380);
        }
        foreach (var item in _items) item.Size = size;
    }

    private static Style ContainerStyle()
    {
        var style = new Style(typeof(GridViewItem));
        style.Setters.Add(new Setter(MarginProperty, new Thickness(0, 0, 14, 14)));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(CornerRadiusProperty, new CornerRadius(0)));
        style.Setters.Add(new Setter(MinWidthProperty, 0d));
        style.Setters.Add(new Setter(MinHeightProperty, 0d));
        return style;
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroller) return scroller;
            if (FindScroller(child) is { } found) return found;
        }
        return null;
    }
}
