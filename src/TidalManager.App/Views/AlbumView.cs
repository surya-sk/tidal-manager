using Microsoft.UI.Xaml;
using TidalManager.App.Services;
using TidalManager.App.Ui;
using TidalManager.Local;
using TidalManager.Tidal;

namespace TidalManager.App.Views;

// An album: cover, release details and the track list. Works from TIDAL, or from the library offline.
internal sealed class AlbumView : DetailView
{
    private SongList? _list;
    private readonly string? _id;
    private readonly string? _artwork;
    private readonly LibraryAlbum? _local;
    private IReadOnlyList<Song> _songs = [];

    public AlbumView(string id, string? artwork = null)
    {
        _id = id;
        _artwork = artwork;
        SetArtwork(artwork, null);
    }

    public AlbumView(LibraryAlbum album)
    {
        _local = album;
        SetArtwork(album.Cover, album.Cover);
    }

    public override string Section => "collection";

    protected override async Task LoadAsync()
    {
        if (_local is not null)
        {
            ShowLocal(_local);
            return;
        }
        try
        {
            var albumTask = App.Catalog.GetAlbumAsync(_id!, Token);
            var tracksTask = App.Catalog.GetAlbumTrackListAsync(_id!, Token);
            var album = await albumTask ?? throw new InvalidOperationException("TIDAL doesn't have this album any more.");
            var tracks = await tracksTask;
            ShowOnline(album, tracks.Select(track => Song.From(track) with
            {
                Artwork = album.Artwork?.ToString() ?? track.AlbumArtwork?.ToString(),
                LargeArtwork = album.LargeArtwork?.ToString(), AlbumId = album.Id
            }).ToArray());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowError(Shell.Describe(ex), LoadAsync);
        }
    }

    private void ShowOnline(TidalAlbum album, IReadOnlyList<Song> songs)
    {
        _songs = songs;
        SetArtwork(album.Artwork?.ToString() ?? _artwork, album.LargeArtwork?.ToString());
        var meta = new List<string>();
        if (album.ReleaseDate is { } date) meta.Add(date.Year.ToString());
        meta.Add(album.Type == "ALBUM" ? Metro.Count(album.TrackCount, "song") : $"{album.Type.ToLowerInvariant()} · {Metro.Count(album.TrackCount, "song")}");
        if (album.Duration > TimeSpan.Zero) meta.Add(Metro.Length(album.Duration));
        if (album.MediaTags.Contains("HIRES_LOSSLESS")) meta.Add("HI-RES");
        else if (album.MediaTags.Contains("LOSSLESS")) meta.Add("LOSSLESS");
        if (Offline(songs) is { Length: > 0 } offline) meta.Add(offline);
        SetText(album.Title, album.Artist, string.Join("  /  ", meta));
        if (album.Artists.Count > 0) SetSubtitleLink(album.Artist, () => Shell.Open(new ArtistView(album.Artists[0].Id)));
        SetActions(
            Metro.Action("play", () => App.Player.Play(Player.Downloaded(songs), 0, album.Title), true, ""),
            Metro.Action("shuffle", () => App.Player.Play(Player.Downloaded(songs), -1, album.Title, shuffle: true), false, ""),
            DownloadButton(() => _songs),
            FavoriteButton(FavoriteKind.Albums, album.Id, album.Title),
            MoreButton(
                ("play next", "", _ => App.Player.PlayNext(songs)),
                ("add to now playing", "", _ => App.Player.AddToQueue(songs)),
                ("add to playlist…", "", target => ShowAddToPlaylist(target)),
                ("send to player", "", t => _ = PlayerSync.SendAsync(new SyncItem(SyncKind.Album, album.Id, album.Title, album.Artist, album.Artwork?.ToString()))),
                ("select songs", "", t => _list?.BeginSelection()),
                ("-", "", null),
                ("delete from library", "", _ => DeleteDownloaded(_songs, album.Title))));
        var list = _list = new SongList(songs, album.Title, subtitle: song => song.Artist + (song.Quality is { } q ? "  ·  " + q : ""));
        var body = Metro.Column(0);
        if (album.Copyright is { Length: > 0 } copyright || album.ReleaseDate is not null)
        {
            var note = Metro.Text(string.Join("   ", new[] { album.ReleaseDate?.ToString("d MMMM yyyy"), album.Copyright }.Where(x => x is not null)),
                12, Tone.Faint, wrap: true);
            note.Margin = new Thickness(40, 18, 0, 0);
            body.Children.Add(note);
        }
        body.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 140 });
        list.Footer = body;
        SetBody(list);
    }

    private void ShowLocal(LibraryAlbum album)
    {
        var songs = album.Tracks.Select(Song.From).ToArray();
        _songs = songs;
        var first = album.Tracks.FirstOrDefault();
        var meta = new List<string>();
        if (first?.Year is { Length: >= 4 } year) meta.Add(year[..4]);
        meta.Add(Metro.Count(songs.Length, "song"));
        meta.Add(Metro.Length(album.Duration));
        if (first?.Format is { Length: > 0 } format) meta.Add(format);
        meta.Add("in your library");
        SetText(album.Title, album.Artist, string.Join("  /  ", meta));
        SetActions(
            Metro.Action("play", () => App.Player.Play(Player.Downloaded(songs), 0, album.Title), true, ""),
            Metro.Action("shuffle", () => App.Player.Play(Player.Downloaded(songs), -1, album.Title, shuffle: true), false, ""),
            MoreButton(
                ("play next", "", _ => App.Player.PlayNext(songs)),
                ("add to now playing", "", _ => App.Player.AddToQueue(songs)),
                ("show in folder", "", _ => System.Diagnostics.Process.Start("explorer.exe", $"\"{album.Folder}\"")),
                ("select songs", "", t => _list?.BeginSelection()),
                ("-", "", null),
                ("delete from library", "", t => _ = DeleteLocalAsync(album))));
        var list = _list = new SongList(songs, album.Title, subtitle: song => song.Artist);
        list.Footer = new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 140 };
        SetBody(list);
    }

    private static async Task DeleteLocalAsync(LibraryAlbum album)
    {
        if (await LibraryActions.DeleteAlbumAsync(album)) Shell.Back();
    }

    private void ShowAddToPlaylist(FrameworkElement target) => _ = Shell.Run(async () =>
    {
        var menu = new Microsoft.UI.Xaml.Controls.MenuFlyout();
        var create = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "new playlist…" };
        create.Click += (_, _) => _ = Shell.Run(() => Playlists.CreateWithAsync(_songs));
        menu.Items.Add(create);
        foreach (var playlist in await Playlists.OwnedAsync())
        {
            var item = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = playlist.Name };
            item.Click += (_, _) => _ = Shell.Run(() => Playlists.AddAsync(playlist, _songs));
            menu.Items.Add(item);
        }
        menu.ShowAt(target);
    });
}
