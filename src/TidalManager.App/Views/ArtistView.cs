using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidalManager.App.Services;
using TidalManager.App.Ui;
using TidalManager.Tidal;

namespace TidalManager.App.Views;

// An artist panorama, Zune style: the name runs huge across the top over their picture, with popular
// songs, albums, singles and similar artists to the right.
internal sealed class ArtistView : View
{
    private readonly string _id;
    private bool _built;

    public ArtistView(string id) => _id = id;

    public override string Section => "collection";

    protected override void Shown(bool forward)
    {
        if (_built) return;
        _built = true;
        var loading = Spinner();
        loading.Margin = new Thickness(Metro.Gutter, 140, 0, 0);
        Children.Add(loading);
        _ = Run(LoadAsync);
    }

    private async Task LoadAsync()
    {
        TidalArtist? artist;
        Task<IReadOnlyList<TidalTrack>> top;
        Task<IReadOnlyList<TidalAlbum>> albums;
        Task<IReadOnlyList<TidalArtist>> similar;
        try
        {
            artist = await App.Catalog.GetArtistAsync(_id, Token) ?? throw new InvalidOperationException("TIDAL doesn't have this artist any more.");
            top = App.Catalog.GetArtistTopTracksAsync(_id, 20, Token);
            albums = App.Catalog.GetArtistAlbumsAsync(_id, 60, Token);
            similar = App.Catalog.GetSimilarArtistsAsync(_id, 12, Token);
            await Task.WhenAll(top, albums);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Children.Clear();
            var error = Metro.Column(14, Metro.Text(Shell.Describe(ex), 20, Tone.Quiet, wrap: true),
                Metro.Action("try again", () => { Children.Clear(); _built = false; Shown(true); }));
            error.Margin = new Thickness(Metro.Gutter, 140, Metro.Gutter, 0);
            Children.Add(error);
            return;
        }

        Children.Clear();
        var panorama = new Panorama(artist.Name, (artist.LargePicture ?? artist.Picture)?.ToString(), giant: true);
        Children.Add(panorama);
        // The name sweeps in from far off to the right, ahead of everything else, as on the Zune.
        if (panorama.Title is { } title) Motion.Enter(title, Shell.Forward ? 1100 : -700, 0, 0, 1400);
        var index = 0;
        void Add(string heading, FrameworkElement content, double? width = null, string? note = null)
        {
            var section = panorama.AddSection(heading, content, width, note: note);
            var delay = 260 + Math.Min(index, 4) * 130;
            Motion.Enter(section, Shell.Forward ? 620 : -320, 0, delay, 1100);
            if (content is TileGrid grid) Motion.Turnstile(grid.Tiles, Shell.Forward, delay + 160, 45);
            index++;
        }

        var songs = (await top).Select(Song.From).ToArray();
        if (songs.Length > 0)
        {
            var list = new SongList(songs, artist.Name, numbers: true, subtitle: song => song.Album);
            var actions = Metro.Row(8,
                Metro.Action("play", () => App.Player.Play(Player.Downloaded(songs), 0, artist.Name), true, ""),
                Metro.Action("shuffle", () => App.Player.Play(Player.Downloaded(songs), -1, artist.Name, shuffle: true), false, ""),
                ArtistFavorite(artist),
                Metro.Circle("", "Download popular songs", () =>
                {
                    _ = App.DownloadAsync(songs.Select(song => song.ToDownload()).OfType<Queue.DownloadRequest>());
                }));
            var column = new Grid { RowSpacing = 12 };
            column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            column.RowDefinitions.Add(new RowDefinition());
            column.Children.Add(actions);
            Grid.SetRow(list, 1);
            column.Children.Add(list);
            Add("popular", column, 600);
        }

        var all = await albums;
        var full = all.Where(album => album.Type == "ALBUM").ToArray();
        var singles = all.Where(album => album.Type != "ALBUM").ToArray();
        if (full.Length > 0) Add("albums", Tiles(full), note: Metro.Count(full.Length, "album"));
        if (singles.Length > 0) Add("singles & eps", Tiles(singles));
        try
        {
            if (await similar is { Count: > 0 } others)
            {
                var grid = new TileGrid(2);
                foreach (var other in others)
                    grid.Add(Metro.RoundTile((other.LargePicture ?? other.Picture)?.ToString(), other.Name.ToLowerInvariant(), () => Shell.Open(new ArtistView(other.Id))));
                Add("related", grid);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    private static TileGrid Tiles(IEnumerable<TidalAlbum> albums)
    {
        var grid = new TileGrid(2);
        foreach (var album in albums)
        {
            var year = album.ReleaseDate?.Year.ToString() ?? "";
            var caption = album.Type == "ALBUM" ? year : $"{year} · {album.Type.ToLowerInvariant()}".Trim(' ', '·');
            Button? tile = null;
            tile = Metro.Tile(album.Artwork?.ToString(), album.Title, caption, () =>
            {
                Motion.PrepareConnected("album-art", tile?.Tag as UIElement);
                Shell.Open(new AlbumView(album.Id, album.Artwork?.ToString()));
            });
            grid.Add(tile);
        }
        return grid;
    }

    private static Button ArtistFavorite(TidalArtist artist)
    {
        Button? button = null;
        void Show()
        {
            var on = App.Favorites.Contains(FavoriteKind.Artists, artist.Id);
            Metro.SetGlyph(button!, on ? "" : "", on ? "Unfollow" : "Follow");
            button!.Style = Metro.Resource(on ? "RoundAccentButton" : "RoundButton");
        }
        button = Metro.Circle("", "Follow", () => _ = Shell.Run(async () =>
        {
            var on = await App.Favorites.ToggleAsync(FavoriteKind.Artists, artist.Id);
            Show();
            Shell.Toast(on ? $"Following {artist.Name}" : $"Stopped following {artist.Name}");
        }));
        button.Loaded += async (_, _) =>
        {
            try { await App.Favorites.IdsAsync(FavoriteKind.Artists); } catch (Exception) { }
            Show();
        };
        return button;
    }
}
