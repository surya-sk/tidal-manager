using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidalManager.App.Services;

namespace TidalManager.App.Ui;

// Album and playlist pages: the artwork fills the background behind a reading shade, the square cover
// sits on the left, and the title, an accent metadata line, actions and the songs sit beside it.
internal abstract class DetailView : View
{
    private readonly Grid _layout = new() { Margin = new Thickness(Metro.Gutter, 112, Metro.Gutter, 0), ColumnSpacing = 40 };
    private readonly Grid _cover = new() { VerticalAlignment = VerticalAlignment.Top };
    private readonly StackPanel _header = new() { Spacing = 6 };
    private readonly Grid _body = new();
    private readonly TextBlock _title = Metro.Text("", 62, Tone.Main, -38);
    private readonly TextBlock _subtitle = Metro.Text("", 24, Tone.Main);
    private readonly TextBlock _meta = Metro.Text("", 16, Tone.Accent);
    private readonly StackPanel _actions = Metro.Row(8);
    private bool _built;

    protected DetailView()
    {
        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _layout.ColumnDefinitions.Add(new ColumnDefinition());
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new RowDefinition());
        _layout.Children.Add(_cover);
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title.MaxLines = 2;
        _title.TextWrapping = TextWrapping.WrapWholeWords;
        _actions.Margin = new Thickness(0, 14, 0, 18);
        _header.Children.Add(_title);
        _header.Children.Add(_subtitle);
        _header.Children.Add(_meta);
        _header.Children.Add(_actions);
        Grid.SetColumn(_header, 1);
        _layout.Children.Add(_header);
        Grid.SetColumn(_body, 1);
        Grid.SetRow(_body, 1);
        _layout.Children.Add(_body);
        Children.Add(_layout);
        _body.Children.Add(Spinner());
        SizeChanged += (_, _) => Fit();
    }

    protected override void Shown(bool forward)
    {
        if (_built) return;
        _built = true;
        Motion.Cascade([_title, _subtitle, _meta, _actions, _body], forward ? 240 : -200, 0, 80, 60, duration: 700);
        Motion.Enter(_cover, forward ? 120 : -120, 0, 0, 700);
        _ = Run(LoadAsync);
    }

    protected abstract Task LoadAsync();

    protected void SetArtwork(string? source, string? large, string glyph = "")
    {
        _cover.Children.Clear();
        _cover.Children.Add(Metro.Cover(large ?? source, glyph, 600));
        Motion.StartConnected("album-art", _cover);
        Fit();
    }

    protected void SetText(string title, string subtitle, string meta)
    {
        _title.Text = title;
        _subtitle.Text = subtitle;
        _subtitle.Visibility = subtitle.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _meta.Text = meta;
    }

    protected void SetSubtitleLink(string text, Action open)
    {
        var link = Metro.Link(text, open, 24);
        var index = _header.Children.IndexOf(_subtitle);
        _subtitle.Visibility = Visibility.Collapsed;
        if (_header.Children[index + 1] is Button old && old.Tag as string == "subtitle") _header.Children.Remove(old);
        link.Tag = "subtitle";
        _header.Children.Insert(index + 1, link);
    }

    protected void SetActions(params Button[] buttons)
    {
        _actions.Children.Clear();
        foreach (var button in buttons) _actions.Children.Add(button);
        Fit();
    }

    protected void SetBody(UIElement body)
    {
        _body.Children.Clear();
        _body.Children.Add(body);
        Motion.Enter(body, 0, 40, 0, 600);
    }

    protected void ShowError(string message, Func<Task> retry)
    {
        SetBody(Metro.Column(14, Metro.Text(message, 20, Tone.Quiet, wrap: true),
            Metro.Action("try again", () => { SetBody(Spinner()); _ = Run(retry); })));
    }

    private void Fit()
    {
        // Wide windows: cover beside everything. Narrow ones: smaller cover beside the header only.
        var wide = ActualWidth >= 1000;
        var size = wide ? Math.Clamp(Math.Min(ActualHeight - 300, ActualWidth * 0.32), 220, 520) : Math.Clamp(ActualWidth * 0.28, 120, 220);
        _cover.Width = _cover.Height = size;
        Grid.SetRowSpan(_cover, wide ? 2 : 1);
        Grid.SetColumn(_body, wide ? 1 : 0);
        Grid.SetColumnSpan(_body, wide ? 1 : 2);
        _title.FontSize = ActualWidth < 800 ? 40 : 62;
        // Narrow: text buttons keep their icon only, so the whole row stays on screen.
        foreach (var button in _actions.Children.OfType<Button>())
            if (button.Content is StackPanel { Children.Count: 2 } content && content.Children[1] is TextBlock label)
                label.Visibility = ActualWidth < 900 ? Visibility.Collapsed : Visibility.Visible;
        _layout.Margin = new Thickness(Metro.Gutter, ActualWidth < 800 ? 96 : 112, Metro.Gutter, 0);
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
        Button? button = null;
        button = Metro.Circle("", "More", () =>
        {
            var menu = Metro.Menu(items.Select(item => (item.Label, item.Glyph,
                item.Action is { } act ? (Action)(() => act(button!)) : null)).ToArray());
            menu.ShowAt(button!);
        });
        return button;
    }

    // "N of M in your library" for a set of songs.
    protected static string Offline(IReadOnlyList<Song> songs)
    {
        var local = songs.Count(song => Player.LocalFile(song) is not null);
        return local == songs.Count && local > 0 ? "in your library" : local > 0 ? $"{local} of {songs.Count} in your library" : "";
    }
}
