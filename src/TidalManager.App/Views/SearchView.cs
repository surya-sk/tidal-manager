using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidalManager.App.Services;
using TidalManager.App.Ui;
using TidalManager.Local;
using TidalManager.Tidal;

namespace TidalManager.App.Views;

// One search over TIDAL and the library. Results arrive as you type, as a panorama of songs, albums,
// artists and playlists. Offline, only the library is searched.
internal sealed class SearchView : View
{
    private static string _lastQuery = "";
    private readonly TextBox _box;
    private readonly Panorama _results = new() { TopInset = 196 };
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(380) };
    private CancellationTokenSource? _search;
    private bool _built;

    public SearchView()
    {
        _box = new TextBox
        {
            PlaceholderText = "search for songs, albums, artists, playlists", FontSize = 34, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI Light"),
            BorderThickness = new Thickness(0, 0, 0, 2), CornerRadius = new CornerRadius(0), Background = null,
            Margin = new Thickness(Metro.Gutter, 106, Metro.Gutter, 0), VerticalAlignment = VerticalAlignment.Top, MaxWidth = 900,
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 320, Text = _lastQuery
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_box, "Search");
        _box.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _box.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            _debounce.Stop();
            Search();
            args.Handled = true;
        };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Search(); };
        SizeChanged += (_, _) => _box.Width = Math.Min(900, ActualWidth - 2 * Metro.Gutter);
        Children.Add(_results);
        Children.Add(_box);
    }

    public override string Section => "search";

    protected override void Shown(bool forward)
    {
        _box.Focus(FocusState.Programmatic);
        _box.SelectionStart = _box.Text.Length;
        if (_built) return;
        _built = true;
        Motion.Enter(_box, forward ? 200 : -200, 0, 0, 700);
        if (_box.Text.Length > 0) Search();
        else Hint();
    }

    private void Hint()
    {
        _results.Clear();
        var recent = App.History.RecentSongs(12);
        if (recent.Count == 0) return;
        var list = new SongList(recent, "recently played", numbers: false);
        var section = _results.AddSection("recently played", list, 560);
        Motion.Enter(section, 200, 0, 100, 700);
    }

    private void Search()
    {
        var query = _box.Text.Trim();
        _lastQuery = query;
        _search?.Cancel();
        if (query.Length == 0) { Hint(); return; }
        _search = new CancellationTokenSource();
        var token = _search.Token;
        _ = Run(() => SearchAsync(query, token));
    }

    private async Task SearchAsync(string query, CancellationToken token)
    {
        var local = SearchLibrary(query);
        SearchResults? online = null;
        string? problem = null;
        if (App.IsSignedIn && !App.IsOffline)
        {
            try { online = await App.Catalog.SearchAsync(query, CancellationTokenSource.CreateLinkedTokenSource(token, Token).Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { problem = Shell.Describe(ex); }
        }
        if (token.IsCancellationRequested) return;

        _results.Clear();
        var index = 0;
        void Add(string heading, FrameworkElement content, double? width = null, string? note = null)
        {
            var section = _results.AddSection(heading, content, width, note: note);
            Motion.Enter(section, 220, 0, Math.Min(index, 4) * 70, 650);
            if (content is TileGrid grid) Motion.Turnstile(grid.Tiles, true, 80 + Math.Min(index, 4) * 70, 25);
            index++;
        }

        if (online is not null)
        {
            if (online.Tracks.Count > 0)
                Add("songs", new SongList(online.Tracks.Select(Song.From).ToArray(), $"search: {query}", numbers: false), 600);
            if (online.Artists.Count > 0)
            {
                var grid = new TileGrid(2);
                foreach (var artist in online.Artists)
                    grid.Add(Metro.RoundTile((artist.LargePicture ?? artist.Picture)?.ToString(), artist.Name.ToLowerInvariant(), () => Shell.Open(new ArtistView(artist.Id))));
                Add("artists", grid);
            }
            if (online.Albums.Count > 0)
            {
                var grid = new TileGrid(2);
                foreach (var album in online.Albums)
                {
                    Button? tile = null;
                    tile = Metro.Tile(album.Artwork?.ToString(), album.Title,
                        album.Artist + (album.ReleaseDate is { } date ? $" · {date.Year}" : ""), () =>
                        {
                            Motion.PrepareConnected("album-art", tile?.Tag as UIElement);
                            Shell.Open(new AlbumView(album.Id, album.Artwork?.ToString()));
                        });
                    grid.Add(tile);
                }
                Add("albums", grid);
            }
            if (online.Playlists.Count > 0)
            {
                var grid = new TileGrid(2);
                foreach (var playlist in online.Playlists)
                    grid.Add(Metro.Tile(playlist.Artwork?.ToString(), playlist.Name, (playlist.IsMix ? "mix" : Metro.Count(playlist.TrackCount, "song")),
                        () => Shell.Open(new PlaylistView(playlist)), ""));
                Add("playlists", grid);
            }
        }
        if (local.Songs.Count > 0)
            Add("on this pc", new SongList(local.Songs, $"library: {query}", numbers: false), 600, Metro.Count(local.Songs.Count, "song"));
        if (local.Albums.Count > 0)
        {
            var grid = new TileGrid(2);
            foreach (var album in local.Albums)
                grid.Add(Metro.Tile(album.Cover, album.Title, album.Artist, () => Shell.Open(new AlbumView(album))));
            Add("library albums", grid);
        }
        if (index == 0)
        {
            var message = problem ?? (App.IsSignedIn ? $"Nothing found for \"{query}\"." : $"Nothing in your library matches \"{query}\". Sign in to TIDAL to search everything.");
            var text = Metro.Text(message, 22, Tone.Quiet, wrap: true);
            text.Width = 520;
            Add("no results", text, 560);
        }
        else if (problem is not null) Shell.Toast(problem);
    }

    // Case- and accent-insensitive text for matching.
    private static string Fold(string value)
    {
        var decomposed = value.Normalize(System.Text.NormalizationForm.FormD);
        var builder = new System.Text.StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                builder.Append(char.ToLowerInvariant(c));
        return builder.ToString();
    }

    private static (IReadOnlyList<Song> Songs, IReadOnlyList<LibraryAlbum> Albums) SearchLibrary(string query)
    {
        var words = Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return ([], []);
        bool Matches(params string?[] fields)
        {
            var text = Fold(string.Join(' ', fields.Where(field => field is not null)));
            return words.All(text.Contains);
        }
        var songs = App.Index.Tracks.Where(track => Matches(track.Title, track.Artist, track.Album))
            .OrderBy(track => track.Artist).ThenBy(track => track.Album).ThenBy(track => track.Disc).ThenBy(track => track.Track)
            .Take(60).Select(Song.From).ToArray();
        var albums = App.Index.Albums().Where(album => Matches(album.Title, album.Artist)).Take(30).ToArray();
        return (songs, albums);
    }
}
