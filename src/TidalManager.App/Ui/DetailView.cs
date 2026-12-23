using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidalManager.App.Services;

namespace TidalManager.App.Ui;

// Album and playlist pages: the artwork fills the background behind a reading shade, the square cover
// sits on the left, and the title, an accent metadata line, actions and the songs sit beside it.
internal abstract class DetailView : View
{
    private readonly Grid _backdrop = new() { IsHitTestVisible = false, Opacity = 0.55 };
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
        Children.Add(_backdrop);
        Children.Add(new Border { Style = Metro.Resource("ReadingShade"), IsHitTestVisible = false });
        Children.Add(new Border { Style = Metro.Resource("FloorShade"), IsHitTestVisible = false, Height = 320, VerticalAlignment = VerticalAlignment.Bottom });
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
        _cover.Children.Add(Metro.Cover(source, glyph, 600));
        Motion.StartConnected("album-art", _cover);
        _backdrop.Children.Clear();
        if (Artwork.Image(large ?? source, 1280) is { } picture)
        {
            var image = new Image { Source = picture, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center, Opacity = 0 };
            image.ImageOpened += (_, _) => Motion.FadeIn(image, 900);
            _backdrop.Children.Add(image);
            Motion.Drift(image, 1.08f, 18, 60);
        }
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
    protected static Button DownloadButton(Func<IReadOnlyList<Song>> songs) => Metro.Circle("", "Download all", () =>
    {
        var missing = songs().Where(song => Player.LocalFile(song) is null).Select(song => song.ToDownload()).OfType<Queue.DownloadRequest>().ToArray();
        if (missing.Length == 0) { Shell.Toast("Everything here is already in your library."); return; }
        App.Downloads.Enqueue(missing);
        Shell.Toast($"Downloading {Metro.Count(missing.Length, "song")} into your library");
    });

    // "N of M in your library" for a set of songs.
    protected static string Offline(IReadOnlyList<Song> songs)
    {
        var local = songs.Count(song => Player.LocalFile(song) is not null);
        return local == songs.Count && local > 0 ? "in your library" : local > 0 ? $"{local} of {songs.Count} in your library" : "";
    }
}
