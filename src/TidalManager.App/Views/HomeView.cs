using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidalManager.App.Services;
using TidalManager.App.Ui;
using TidalManager.Tidal;

namespace TidalManager.App.Views;

// Home, after the Zune desktop's quickplay: your own artwork fills the window, softly blurred and slowly
// drifting, and over it big lowercase headings with short lists of songs, albums and playlists in large
// light type. Sections run sideways as a panorama.
internal sealed class HomeView : View
{
    // How much each section lists; the arrow beside its heading opens the rest.
    private const int Shelf = 12;
    private readonly Panorama _panorama = new("music", faint: true);
    private bool _built;

    public HomeView() => Children.Add(_panorama);

    public override string Section => "home";

    protected override void Shown(bool forward)
    {
        if (_built) return;
        _built = true;
        _ = Run(BuildAsync);
    }

    private async Task BuildAsync()
    {
        var current = App.Player.Current;
        var recent = App.History.RecentSongs(40);

        var signedIn = await App.EnsureSessionAsync();
        var library = App.Index.Albums();
        if (!signedIn && library.Count == 0 && recent.Count == 0)
        {
            Welcome();
            return;
        }

        var online = signedIn && !App.IsOffline;
        var picks = online ? PicksAsync() : null;
        var albums = online ? FavoriteAlbumsAsync() : null;
        var playlists = online ? FavoritePlaylistsAsync() : null;
        var artists = online ? FavoriteArtistsAsync() : null;

        var forYou = picks is null ? [] : await Quietly(picks);
        if (current is not null)
            AddSection("now playing", Covers(LibraryView.SongTile(current, App.Player.Queue.ToList(), "now playing")));

        var history = recent.Where(song => song.Key != current?.Key).Take(Shelf).ToArray();
        if (history.Length > 0)
            AddSection("recent", new SongShelf(history, "recent"));

        if (forYou is { Count: > 0 } songs)
        {
            var shown = songs.Take(Shelf).ToArray();
            AddSection("for you", new SongShelf(shown, "for you"),
                () => Shell.Open(new LibraryView(LibraryKind.Songs)));
        }
        if (albums is not null && await Quietly(albums) is { Count: > 0 } favoriteAlbums)
        {
            AddSection("albums", Covers(favoriteAlbums.Take(Shelf).Select(album => LibraryView.AlbumTile(album)).ToArray()),
                () => Shell.Open(new LibraryView(LibraryKind.Albums)));
        }
        if (playlists is not null && await Quietly(playlists) is { Count: > 0 } favoritePlaylists)
            AddSection("playlists", Covers(favoritePlaylists.Take(Shelf).Select(LibraryView.PlaylistTile).ToArray()),
                () => Shell.Open(new LibraryView(LibraryKind.Playlists)));
        if (artists is not null && await Quietly(artists) is { Count: > 0 } favoriteArtists)
            AddSection("artists", Covers(favoriteArtists.Take(Shelf).Select(artist => Metro.RoundTile((artist.LargePicture ?? artist.Picture)?.ToString(),
                artist.Name.ToLowerInvariant(), () => Shell.Open(new ArtistView(artist.Id)))).ToArray()),
                () => Shell.Open(new LibraryView(LibraryKind.Artists)));
        if (library.Count > 0)
        {
            AddSection("on this pc", Covers(library.OrderByDescending(album => album.Added).Take(Shelf).Select(LibraryView.LocalTile).ToArray()),
                () => Shell.Open(new LibraryView(LibraryKind.OnThisPc)));
        }
        if (!signedIn)
        {
            var prompt = Metro.Column(14, Metro.Text("Sign in to TIDAL to search, browse and download.", 22, Tone.Quiet, wrap: true),
                Metro.Action("sign in", () => Shell.Window.ShowSettings(), true));
            prompt.Width = 380;
            AddSection("tidal", prompt);
        }
    }

    private void AddSection(string heading, FrameworkElement content, Action? more = null)
    {
        var section = _panorama.AddSection(heading, content, null, more);
        var index = _panorama.Sections.Count() - 1;
        var delay = Math.Min(index, 4) * 90;
        Motion.Enter(section, Shell.Forward ? 280 : -220, 0, delay, 800);
        if (content is Panel list) Motion.Cascade(list.Children, Shell.Forward ? 120 : -120, 0, delay + 120, 45, Shelf, 700);
    }

    // Rows of covers sized to the window's height, as Jellyfin Metro's hub does.
    private static TileGrid Covers(params Button[] tiles)
    {
        var grid = new TileGrid(3, maxSize: 405);
        foreach (var tile in tiles) grid.Add(tile);
        return grid;
    }

    // Songs as a list: a small cover beside the title and artist, in as many columns as the height needs.
    // Songs that aren't downloaded are dimmed; clicking one offers to download it rather than playing.
    private sealed class SongShelf : Grid, IFitsHeight
    {
        private const double Cover = 56, Gap = 12, ColumnWidth = 380;
        private readonly List<Button> _rows = [];

        public SongShelf(IReadOnlyList<Song> songs, string source)
        {
            ColumnSpacing = 28;
            RowSpacing = Gap;
            foreach (var song in songs)
            {
                var cover = Metro.Cover(Artwork.For(song), "", 120);
                cover.Width = cover.Height = Cover;
                var title = Metro.Text(song.DisplayTitle, 19);
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                var artist = Metro.Text(song.Artist, 14, Tone.Quiet);
                artist.TextTrimming = TextTrimming.CharacterEllipsis;
                var text = Metro.Column(1, title, artist);
                text.VerticalAlignment = VerticalAlignment.Center;
                var line = new Grid { ColumnSpacing = 14 };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition());
                line.Children.Add(cover);
                SetColumn(text, 1);
                line.Children.Add(text);
                var downloaded = Player.IsDownloaded(song);
                var button = new Button
                {
                    Content = line, Style = Metro.Resource("FlatButton"), Width = ColumnWidth,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, Opacity = downloaded ? 1 : 0.45
                };
                var menu = SongList.SongMenu(song, () => App.Player.Play(songs, songs.ToList().IndexOf(song), source));
                button.ContextFlyout = menu;
                button.Click += (_, _) =>
                {
                    if (Player.IsDownloaded(song)) App.Player.Play(songs, songs.ToList().IndexOf(song), source);
                    else menu.ShowAt(button);
                };
                button.PointerEntered += (_, _) => title.Style = Metro.Resource("AccentText");
                button.PointerExited += (_, _) => title.Style = Metro.Resource("MainText");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,
                    $"{song.DisplayTitle}, {song.Artist}" + (downloaded ? "" : ", not downloaded"));
                _rows.Add(button);
                Children.Add(button);
            }
        }

        public void Fit(double height)
        {
            var perColumn = Math.Max(1, (int)((height + Gap) / (Cover + Gap)));
            var columns = (_rows.Count + perColumn - 1) / perColumn;
            RowDefinitions.Clear();
            ColumnDefinitions.Clear();
            for (var r = 0; r < Math.Min(perColumn, _rows.Count); r++) RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < columns; c++) ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (var i = 0; i < _rows.Count; i++)
            {
                SetRow(_rows[i], i % perColumn);
                SetColumn(_rows[i], i / perColumn);
            }
        }
    }

    private void Welcome()
    {
        var stack = Metro.Column(16,
            Metro.Text("music", 120, Tone.Main, -60),
            Metro.Text("Sign in to TIDAL, then pick an album or playlist. Songs download into your library as you play them, so they keep playing offline and can go to your player.", 22, Tone.Quiet, wrap: true),
            Metro.Row(10, Metro.Action("sign in", () => Shell.Window.ShowSettings(), true), Metro.Action("search", () => Shell.Open(new SearchView()))));
        stack.MaxWidth = 720;
        stack.Margin = new Thickness(Metro.Gutter, 140, Metro.Gutter, 0);
        stack.HorizontalAlignment = HorizontalAlignment.Left;
        Children.Remove(_panorama);
        Children.Add(stack);
        Motion.Cascade(stack.Children, 200, 0, 0, 90);
    }

    // Songs TIDAL considers similar to what you played most recently.
    private async Task<IReadOnlyList<Song>> PicksAsync()
    {
        var seeds = App.History.RecentSongs(30).Where(song => song.TidalId is not null).Take(3).ToArray();
        if (seeds.Length == 0)
        {
            var favorites = await App.Favorites.IdsAsync(FavoriteKind.Tracks, Token);
            var tracks = await App.Catalog.GetTracksByIdAsync(favorites.Take(20).ToArray(), Token);
            return tracks.Where(track => track.IsAvailable).Select(Song.From).ToArray();
        }
        var played = App.History.Records.Select(record => record.Song.TidalId).ToHashSet();
        var lists = await Task.WhenAll(seeds.Select(seed => App.Catalog.GetSimilarTracksAsync(seed.TidalId!, 12, Token)));
        // Interleave the lists so every seed is represented near the top.
        var mixed = new List<TidalTrack>();
        for (var i = 0; i < 12; i++)
            foreach (var list in lists)
                if (i < list.Count) mixed.Add(list[i]);
        return mixed.DistinctBy(track => track.Id).Where(track => !played.Contains(track.Id) && track.IsAvailable)
            .Take(30).Select(Song.From).ToArray();
    }

    private async Task<IReadOnlyList<TidalAlbum>> FavoriteAlbumsAsync() =>
        await App.Catalog.GetAlbumsByIdAsync((await App.Favorites.IdsAsync(FavoriteKind.Albums, Token)).Take(Shelf).ToArray(), Token);

    private async Task<IReadOnlyList<TidalPlaylist>> FavoritePlaylistsAsync() =>
        await App.Catalog.GetPlaylistsByIdAsync((await App.Favorites.IdsAsync(FavoriteKind.Playlists, Token)).Take(Shelf).ToArray(), Token);

    private async Task<IReadOnlyList<TidalArtist>> FavoriteArtistsAsync() =>
        await App.Catalog.GetArtistsByIdAsync((await App.Favorites.IdsAsync(FavoriteKind.Artists, Token)).Take(Shelf).ToArray(), Token);

    // A section that fails to load is left out rather than breaking the page.
    private static async Task<IReadOnlyList<T>> Quietly<T>(Task<IReadOnlyList<T>> task)
    {
        try { return await task; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Shell.Toast(Shell.Describe(ex));
            return [];
        }
    }
}
