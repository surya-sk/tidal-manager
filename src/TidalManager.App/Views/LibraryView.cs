using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidalManager.App.Services;
using TidalManager.App.Ui;
using TidalManager.Local;
using TidalManager.Tidal;

namespace TidalManager.App.Views;

internal enum LibraryKind { Albums, Artists, Playlists, Songs, OnThisPc }

// A whole part of your music as one panorama, Windows Phone style: a giant lowercase title, then
// sections by letter ("a", "b", …) of artwork running off to the right. Albums, artists and playlists come
// from your TIDAL collection; "on this pc" is the downloaded library, which works offline.
internal sealed class LibraryView : View
{
    private readonly LibraryKind _kind;
    private Panorama? _panorama;
    private bool _built;

    public LibraryView(LibraryKind kind) => _kind = kind;

    public override string Section => "collection";

    private string Title => _kind switch
    {
        LibraryKind.Albums => "albums",
        LibraryKind.Artists => "artists",
        LibraryKind.Playlists => "playlists",
        LibraryKind.Songs => "songs",
        _ => "on this pc"
    };

    protected override void Shown(bool forward)
    {
        if (_built) return;
        _built = true;
        var loading = Spinner();
        loading.Margin = new Thickness(Metro.Gutter, 140, 0, 0);
        Children.Add(loading);
        _ = Run(BuildAsync);
    }

    private async Task BuildAsync()
    {
        try
        {
            switch (_kind)
            {
                case LibraryKind.Albums: await AlbumsAsync(); break;
                case LibraryKind.Artists: await ArtistsAsync(); break;
                case LibraryKind.Playlists: await PlaylistsAsync(); break;
                case LibraryKind.Songs: await SongsAsync(); break;
                default: OnThisPc(); break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Start(null);
            Message("couldn't load", Shell.Describe(ex), () => { Children.Clear(); _built = false; Shown(true); });
        }
    }

    // Replaces the spinner with the panorama, its background taken from the first artwork.
    private Panorama Start(string? background)
    {
        Children.Clear();
        _panorama = new Panorama(Title);
        Children.Add(_panorama);
        return _panorama;
    }

    private int _sections;

    private void Add(string heading, FrameworkElement content, double? width = null, string? note = null, Action? more = null)
    {
        var section = _panorama!.AddSection(heading, content, width, more, note);
        var index = _sections++;
        if (index < 5)
        {
            Motion.Enter(section, Shell.Forward ? 300 : -220, 0, 100 + index * 80, 800);
            if (content is TileGrid grid) Motion.Turnstile(grid.Tiles, Shell.Forward, 180 + index * 80);
        }
    }

    private void Message(string heading, string text, Action? retry = null)
    {
        var stack = Metro.Column(14, Metro.Text(text, 22, Tone.Quiet, wrap: true));
        if (retry is not null) stack.Children.Add(Metro.Action("try again", retry, true));
        stack.Width = 520;
        Add(heading, stack, 560);
    }

    // Groups by the first letter, Zune style; anything not a letter goes under "#".
    private static IEnumerable<IGrouping<string, T>> ByLetter<T>(IEnumerable<T> items, Func<T, string> key) =>
        items.OrderBy(key, StringComparer.CurrentCultureIgnoreCase)
            .GroupBy(item => Letter(key(item)));

    private static string Letter(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("The ", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[4..];
        var first = trimmed.Normalize(System.Text.NormalizationForm.FormD).FirstOrDefault(char.IsLetterOrDigit);
        return char.IsLetter(first) ? char.ToLower(first, CultureInfo.CurrentCulture).ToString() : "#";
    }

    private static string SortName(string text) =>
        text.Trim().StartsWith("The ", StringComparison.OrdinalIgnoreCase) ? text.Trim()[4..] : text.Trim();

    private async Task AlbumsAsync()
    {
        var ids = await App.Favorites.IdsAsync(FavoriteKind.Albums, Token);
        var albums = await App.Catalog.GetAlbumsByIdAsync(ids, Token);
        Start((albums.FirstOrDefault()?.LargeArtwork ?? albums.FirstOrDefault()?.Artwork)?.ToString());
        if (albums.Count == 0) { Message("none yet", "Albums you add to your TIDAL favourites appear here."); return; }
        foreach (var group in ByLetter(albums, album => SortName(album.Artist)))
        {
            var grid = new TileGrid();
            foreach (var album in group.OrderBy(album => SortName(album.Artist), StringComparer.CurrentCultureIgnoreCase).ThenBy(album => album.ReleaseDate))
                grid.Add(AlbumTile(album));
            Add(group.Key, grid);
        }
    }

    private async Task ArtistsAsync()
    {
        var ids = await App.Favorites.IdsAsync(FavoriteKind.Artists, Token);
        var artists = await App.Catalog.GetArtistsByIdAsync(ids, Token);
        Start((artists.FirstOrDefault()?.LargePicture ?? artists.FirstOrDefault()?.Picture)?.ToString());
        if (artists.Count == 0) { Message("none yet", "Artists you follow on TIDAL appear here."); return; }
        foreach (var group in ByLetter(artists, artist => SortName(artist.Name)))
        {
            var grid = new TileGrid();
            foreach (var artist in group)
                grid.Add(Metro.RoundTile((artist.LargePicture ?? artist.Picture)?.ToString(), artist.Name.ToLowerInvariant(), () => Shell.Open(new ArtistView(artist.Id))));
            Add(group.Key, grid);
        }
    }

    private async Task PlaylistsAsync()
    {
        IReadOnlyList<TidalPlaylist> playlists;
        var offline = false;
        try
        {
            var ids = await App.Favorites.IdsAsync(FavoriteKind.Playlists, Token);
            playlists = await App.Catalog.GetPlaylistsByIdAsync(ids, Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            playlists = PlaylistView.Cached();
            offline = true;
            if (playlists.Count == 0) throw;
        }
        var yours = playlists.Where(playlist => playlist.IsOwned).OrderByDescending(playlist => playlist.Updated).ToArray();
        var mixes = playlists.Where(playlist => playlist.IsMix).ToArray();
        var following = playlists.Except(yours).Except(mixes).ToArray();
        Start((yours.FirstOrDefault() ?? playlists.FirstOrDefault())?.LargeArtwork?.ToString());

        var mine = new TileGrid();
        if (!offline)
        {
            var create = Metro.Tile(null, "new playlist", "create", () => _ = Shell.Run(async () =>
            {
                if (await Playlists.CreateWithAsync([]) is { } created) Shell.Open(new PlaylistView(created with { IsOwned = true }));
            }), "");
            mine.Add(create);
        }
        foreach (var playlist in yours) mine.Add(PlaylistTile(playlist));
        Add("yours", mine, note: offline ? "offline copies" : Metro.Count(yours.Length, "playlist"));
        if (following.Length > 0)
        {
            var grid = new TileGrid();
            foreach (var playlist in following) grid.Add(PlaylistTile(playlist));
            Add("following", grid);
        }
        if (mixes.Length > 0)
        {
            var grid = new TileGrid();
            foreach (var playlist in mixes) grid.Add(PlaylistTile(playlist));
            Add("mixes", grid);
        }
    }

    private async Task SongsAsync()
    {
        var ids = await App.Favorites.IdsAsync(FavoriteKind.Tracks, Token);
        var tracks = await App.Catalog.GetTracksByIdAsync(ids.Take(500).ToArray(), Token);
        var songs = tracks.Select(Song.From).ToArray();
        Start(songs.FirstOrDefault()?.LargeArtwork);
        if (songs.Length == 0) { Message("none yet", "Songs you add to your TIDAL favourites appear here."); return; }
        Add("favourites", SongColumn(songs, "favourite songs"), 620, Metro.Count(songs.Length, "song"));
        // The same songs as artwork, newest favourites first.
        var recent = new TileGrid();
        foreach (var song in songs.Take(30)) recent.Add(SongTile(song, songs));
        Add("covers", recent);
    }

    private void OnThisPc()
    {
        var albums = App.Index.Albums();
        Start(albums.Select(album => album.Cover).FirstOrDefault(cover => cover is not null));
        if (albums.Count == 0)
        {
            Message("nothing yet", "Play or download an album and it lands here, ready to play offline and to sync to your player.");
            return;
        }
        var songs = App.Index.Tracks.OrderBy(track => SortName(track.Artist), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(track => track.Album).ThenBy(track => track.Disc).ThenBy(track => track.Track).Select(Song.From).ToArray();
        var newest = new TileGrid();
        foreach (var album in albums.OrderByDescending(album => album.Added).Take(12)) newest.Add(LocalTile(album));
        Add("newest", newest, note: $"{Metro.Count(songs.Length, "song")} · {Metro.Size(App.Index.TotalBytes)}");
        Add("songs", SongColumn(songs, "on this pc"), 620);
        foreach (var group in ByLetter(albums, album => SortName(album.Artist)))
        {
            var grid = new TileGrid();
            foreach (var album in group.OrderBy(album => SortName(album.Artist), StringComparer.CurrentCultureIgnoreCase).ThenBy(album => album.Title))
                grid.Add(LocalTile(album));
            Add(group.Key, grid);
        }
    }

    private static Grid SongColumn(IReadOnlyList<Song> songs, string source)
    {
        var column = new Grid { RowSpacing = 10 };
        column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        column.RowDefinitions.Add(new RowDefinition());
        var list = new SongList(songs, source, numbers: false) { Footer = new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 40 } };
        column.Children.Add(Metro.Row(8, Metro.Action("play", () => App.Player.Play(Player.Downloaded(songs), 0, source), true, ""),
            Metro.Action("shuffle", () => App.Player.Play(Player.Downloaded(songs), -1, source, true), false, ""),
            Metro.Action("select", list.BeginSelection, false, "")));
        Grid.SetRow(list, 1);
        column.Children.Add(list);
        return column;
    }

    public static Button AlbumTile(TidalAlbum album, string? caption = null)
    {
        Button? tile = null;
        tile = Metro.Tile((album.LargeArtwork ?? album.Artwork)?.ToString(), album.Title, caption ?? album.Artist, () =>
        {
            Motion.PrepareConnected("album-art", tile?.Tag as UIElement);
            Shell.Open(new AlbumView(album.Id, album.Artwork?.ToString()));
        });
        return tile;
    }

    public static Button LocalTile(LibraryAlbum album)
    {
        Button? tile = null;
        tile = Metro.Tile(album.Cover, album.Title, album.Artist, () =>
        {
            Motion.PrepareConnected("album-art", tile?.Tag as UIElement);
            Shell.Open(new AlbumView(album));
        }, context: target => Metro.Menu(
            ("play", "", () => App.Player.Play(album.Tracks.Select(Song.From).ToArray(), 0, album.Title)),
            ("shuffle", "", () => App.Player.Play(album.Tracks.Select(Song.From).ToArray(), -1, album.Title, true)),
            ("play next", "", () => App.Player.PlayNext(album.Tracks.Select(Song.From).ToArray())),
            ("add to now playing", "", () => App.Player.AddToQueue(album.Tracks.Select(Song.From).ToArray())),
            ("show in folder", "", () => System.Diagnostics.Process.Start("explorer.exe", $"\"{album.Folder}\"")),
            ("delete from library", "", () => _ = LibraryActions.DeleteAlbumAsync(album))).ShowAt(target));
        return tile;
    }

    public static Button PlaylistTile(TidalPlaylist playlist) =>
        Metro.Tile((playlist.LargeArtwork ?? playlist.Artwork)?.ToString(), playlist.Name, playlist.IsMix ? "mix" : Metro.Count(playlist.TrackCount, "song"),
            () => Shell.Open(new PlaylistView(playlist)), "");

    // A song shown as its album art; tapping plays it within its list.
    public static Button SongTile(Song song, IReadOnlyList<Song> context, string? source = null) =>
        Metro.Tile(Artwork.For(song, large: true), song.DisplayTitle, song.Artist, () =>
        {
            var list = context.Where(item => !item.Unavailable).ToList();
            App.Player.Play(list, Math.Max(0, list.IndexOf(song)), source);
        }, context: target => SongList.SongMenu(song).ShowAt(target));
}
