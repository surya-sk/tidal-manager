using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidalManager.App.Services;

namespace TidalManager.App.Ui;

// Album and playlist pages, after Zune: the artwork fills the right of the window and fades away into
// it, the title is the page's heading, the artist under it is a link (accent, with a chevron), then the
// details, the actions and the songs, kept to the left so the picture stays in view.
internal abstract class DetailView : View
{
    private readonly Backdrop _backdrop = new(new(0.66f, 0.32f), new(0.64f, 0.66f), top: 0.2f)
    {
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
    };
    private readonly Grid _layout = new() { Margin = new Thickness(Metro.Gutter, 112, Metro.Gutter, 0), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _header = new() { Spacing = 4 };
    private readonly Grid _body = new();
    private readonly TextBlock _title = Metro.Text("", 84, Tone.Main, -40);
    private readonly TextBlock _subtitle = Metro.Text("", 26, Tone.Main);
    private readonly TextBlock _meta = Metro.Text("", 13, Tone.Quiet, 90);
    private readonly StackPanel _actions = Metro.Row(8);
    private string? _artwork;
    private bool _built;

    protected DetailView()
    {
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new RowDefinition());
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title.MaxLines = 2;
        _title.TextWrapping = TextWrapping.WrapWholeWords;
        _title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _title.Margin = new Thickness(-4, 0, 0, 22);
        _meta.Margin = new Thickness(0, 10, 0, 0);
        _actions.Margin = new Thickness(0, 18, 0, 20);
        _header.Children.Add(_title);
        _header.Children.Add(_subtitle);
        _header.Children.Add(_meta);
        _header.Children.Add(_actions);
        _layout.Children.Add(_header);
        Grid.SetRow(_body, 1);
        _layout.Children.Add(_body);
        Children.Add(_backdrop);
        Children.Add(_layout);
        _body.Children.Add(Spinner());
        SizeChanged += (_, _) => Fit();
        _actions.Loaded += (_, _) => Fit();
    }

    protected override void Shown(bool forward)
    {
        if (_built) return;
        _built = true;
        // The title sweeps in from well off to the side, the rest follows it in a fast cascade.
        Motion.Enter(_title, forward ? 700 : -500, 0, 0, 1200);
        Motion.Cascade(_header.Children.Skip(1), forward ? 420 : -320, 0, 120, 70, duration: 1000);
        Motion.Enter(_body, forward ? 300 : -240, 0, 320, 1000);
        // The tapped cover flies up and grows into the backdrop.
        _backdrop.Flown = Motion.StartConnected("album-art", _backdrop, grow: true);
        _ = Run(LoadAsync);
    }

    protected abstract Task LoadAsync();

    protected void SetArtwork(string? source, string? large, string glyph = "")
    {
        var best = large ?? source;
        if (best is null || best == _artwork) return;
        _artwork = best;
        _ = _backdrop.LoadAsync(best);
    }

    protected void SetText(string title, string subtitle, string meta)
    {
        _title.Text = title;
        _subtitle.Text = subtitle;
        _subtitle.Visibility = subtitle.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _meta.Text = meta.ToUpperInvariant();
        Fit();
    }

    // The artist (or owner) as a link: accent text with a chevron, underlined under the pointer.
    protected void SetSubtitleLink(string text, Action open)
    {
        var label = Metro.Text(text, 26, Tone.Accent);
        var chevron = new FontIcon { Glyph = "", FontSize = 16, Margin = new Thickness(0, 6, 0, 0) };
        chevron.Foreground = label.Foreground;
        var row = Metro.Row(10, label, chevron);
        var link = new Button { Content = row, Style = Metro.Resource("FlatButton"), Padding = new Thickness(0, 2, 0, 4), Tag = "subtitle" };
        link.Click += (_, _) => open();
        link.PointerEntered += (_, _) => label.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
        link.PointerExited += (_, _) => label.TextDecorations = Windows.UI.Text.TextDecorations.None;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(link, $"Go to {text}");
        ToolTipService.SetToolTip(link, $"Go to {text}");
        var index = _header.Children.IndexOf(_subtitle);
        _subtitle.Visibility = Visibility.Collapsed;
        if (_header.Children[index + 1] is Button { Tag: "subtitle" } old) _header.Children.Remove(old);
        _header.Children.Insert(index + 1, link);
        Motion.Enter(link, 260, 0, 0, 800);
    }

    // The "…" button's items. Those that fit beside the main actions are shown as buttons; the rest stay
    // in the menu. Deleting always stays in the menu, so it's never one stray click away.
    private sealed class Overflow((string Label, string Glyph, Action<FrameworkElement>? Action)[] items)
    {
        public (string Label, string Glyph, Action<FrameworkElement>? Action)[] Items { get; } = items;
        public List<(int Index, Button Button)> Inline { get; } = [];
    }

    private Button? _more;

    protected void SetActions(params Button[] buttons)
    {
        _actions.Children.Clear();
        _more = null;
        foreach (var button in buttons)
        {
            if (button.Tag is Overflow overflow)
            {
                _more = button;
                overflow.Inline.Clear();
                for (var i = 0; i < overflow.Items.Length; i++)
                {
                    var (label, glyph, act) = overflow.Items[i];
                    if (act is null || label == "-" || label.StartsWith("delete", StringComparison.Ordinal)) continue;
                    Button? inline = null;
                    // Icon circles, as Windows Phone's app bar, with the name as tooltip.
                    inline = Metro.Circle(glyph, label, () => act(inline!));
                    inline.Tag = "secondary";
                    overflow.Inline.Add((i, inline));
                    _actions.Children.Add(inline);
                }
            }
            _actions.Children.Add(button);
        }
        Fit();
    }

    // Shows as many of the "…" items as buttons as the row has room for, in order.
    private void FitActions(bool narrow)
    {
        static double Width(Button button)
        {
            button.Visibility = Visibility.Visible;
            button.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return button.DesiredSize.Width;
        }
        foreach (var button in _actions.Children.OfType<Button>())
            if (button.Tag as string != "secondary" && button.Content is StackPanel { Children.Count: 2 } content && content.Children[1] is TextBlock label)
                label.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        if (_more?.Tag is not Overflow overflow) return;
        var spacing = _actions.Spacing;
        var available = _layout.Width;
        var used = _actions.Children.OfType<Button>().Where(button => button != _more && button.Tag as string != "secondary")
            .Sum(button => Width(button) + spacing);
        var more = Width(_more) + spacing;
        var menuOnly = overflow.Items.Length - overflow.Inline.Count - overflow.Items.Count(item => item.Label == "-") > 0;
        var hidden = 0;
        for (var i = 0; i < overflow.Inline.Count; i++)
        {
            var button = overflow.Inline[i].Button;
            var width = Width(button) + spacing;
            var last = i == overflow.Inline.Count - 1;
            var reserve = menuOnly || !last ? more : 0;
            if (hidden == 0 && used + width + reserve <= available) used += width;
            else
            {
                button.Visibility = Visibility.Collapsed;
                hidden++;
            }
        }
        _more.Visibility = menuOnly || hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    protected void SetBody(UIElement body)
    {
        _body.Children.Clear();
        _body.Children.Add(body);
        Motion.Enter(body, 0, 60, 0, 800);
    }

    protected void ShowError(string message, Func<Task> retry)
    {
        SetBody(Metro.Column(14, Metro.Text(message, 20, Tone.Quiet, wrap: true),
            Metro.Action("try again", () => { SetBody(Spinner()); _ = Run(retry); })));
    }

    private void Fit()
    {
        if (ActualWidth <= 0) return;
        // The picture: as tall as the window, on the right. On a narrow window it's behind the text, so fainter.
        var wide = ActualWidth >= 1100;
        var size = Math.Min(ActualHeight * 1.05, ActualWidth * (wide ? 0.62 : 0.9));
        _backdrop.Width = _backdrop.Height = size;
        _backdrop.Opacity = wide ? 1 : 0.38;
        // Text and songs keep to the left of the picture's solid part.
        var room = wide ? ActualWidth - size * 0.78 - Metro.Gutter * 2 : ActualWidth - Metro.Gutter * 2;
        _layout.Width = Math.Max(320, Math.Min(room, 1000));
        _title.FontSize = Math.Clamp(ActualWidth * 0.05, 44, 92);
        _title.LineHeight = _title.FontSize * 1.02;
        // Narrow: the main buttons keep their icon only; "…" takes whatever else doesn't fit.
        FitActions(ActualWidth < 900);
        _layout.Margin = new Thickness(Metro.Gutter, ActualWidth < 800 ? 96 : 108, Metro.Gutter, 0);
    }

    // A favourite toggle that shows its state.
    protected static Button FavoriteButton(Tidal.FavoriteKind kind, string id, string name)
    {
        Button? button = null;
        void Show()
        {
            var on = App.Favorites.Contains(kind, id);
            Metro.SetGlyph(button!, on ? "" : "", on ? "Remove from favourites" : "Add to favourites");
            button!.Style = Metro.Resource(on ? "RoundAccentButton" : "RoundButton");
        }
        button = Metro.Circle("", "Add to favourites", () => _ = Shell.Run(async () =>
        {
            var added = await App.Favorites.ToggleAsync(kind, id);
            Show();
            Shell.Toast(added ? $"{name} added to favourites" : $"{name} removed from favourites");
        }));
        button.Loaded += async (_, _) =>
        {
            try { await App.Favorites.IdsAsync(kind); } catch (Exception) { }
            Show();
        };
        return button;
    }

    // Downloads every song that isn't in the library yet.
    // "download": everything here that isn't in the library yet. Only downloaded songs play.
    protected static Button DownloadButton(Func<IReadOnlyList<Song>> songs) => Metro.Action("download", () =>
        _ = App.DownloadAsync(songs().Select(song => song.ToDownload()).OfType<Queue.DownloadRequest>()), false, "");

    // Removes this collection's downloaded songs from the library (to the Recycle Bin, after asking).
    protected static void DeleteDownloaded(IReadOnlyList<Song> songs, string name)
    {
        var tracks = songs.Select(Player.LocalFile).OfType<string>().Select(App.Index.FindByPath).OfType<TidalManager.Local.LibraryTrack>()
            .DistinctBy(track => track.Path).ToArray();
        if (tracks.Length == 0) { Shell.Toast("Nothing here is downloaded."); return; }
        _ = LibraryActions.DeleteAsync(tracks, name);
    }

    // The less frequent actions, behind "…", so the main row stays short.
    protected static Button MoreButton(params (string Label, string Glyph, Action<FrameworkElement>? Action)[] items)
    {
        var overflow = new Overflow(items);
        Button? button = null;
        button = Metro.Circle("", "More", () =>
        {
            // Only what isn't already showing as a button, without doubled or dangling separators.
            var shown = overflow.Inline.Where(inline => inline.Button.Visibility == Visibility.Visible).Select(inline => inline.Index).ToHashSet();
            var entries = new List<(string, string, Action?)>();
            for (var i = 0; i < items.Length; i++)
            {
                if (shown.Contains(i)) continue;
                var (label, glyph, act) = items[i];
                if (label == "-" && (entries.Count == 0 || entries[^1].Item1 == "-")) continue;
                entries.Add((label, glyph, act is null ? null : () => act(button!)));
            }
            while (entries.Count > 0 && entries[^1].Item1 == "-") entries.RemoveAt(entries.Count - 1);
            Metro.Menu(entries.ToArray()).ShowAt(button!);
        });
        button.Tag = overflow;
        return button;
    }

    // "N of M in your library" for a set of songs.
    protected static string Offline(IReadOnlyList<Song> songs)
    {
        var local = songs.Count(song => Player.LocalFile(song) is not null);
        return local == songs.Count && local > 0 ? "in your library" : local > 0 ? $"{local} of {songs.Count} in your library" : "";
    }
}
