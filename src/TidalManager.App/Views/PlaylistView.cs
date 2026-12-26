using System.Collections.Specialized;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidalManager.App.Services;
using TidalManager.App.Ui;
using TidalManager.Tidal;

namespace TidalManager.App.Views;

// A playlist. Your own playlists can be renamed, deleted, reordered by dragging and trimmed. The last
// copy seen is kept so the playlist still opens offline.
internal sealed class PlaylistView : DetailView
{
    private TidalPlaylist _playlist;
    private IReadOnlyList<Song> _songs = [];
    private SongList? _list;
    private int _dragFrom = -1;

    public PlaylistView(TidalPlaylist playlist)
    {
        _playlist = playlist;
        SetArtwork(playlist.Artwork?.ToString(), playlist.LargeArtwork?.ToString(), "");
        SetText(playlist.Name, "", "");
    }

    public override string Section => "collection";

    private static string CachePath(string id) => Path.Combine(App.DataDirectory, "cache", $"playlist-{id}.json");

    protected override async Task LoadAsync()
    {
        IReadOnlyList<Song> songs;
        var offline = false;
        try
        {
            var details = App.Catalog.GetPlaylistAsync(_playlist.Id, Token);
            var items = await App.Catalog.GetPlaylistItemsAsync(_playlist.Id, Token);
            if (await details is { } fresh) _playlist = fresh with { IsOwned = fresh.IsOwned || _playlist.IsOwned };
            songs = items.Select(Song.From).ToArray();
            SaveCache(songs);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (LoadCache() is not { } cached)
            {
                ShowError(Shell.Describe(ex), LoadAsync);
                return;
            }
            songs = cached;
            offline = true;
        }
        Show(songs, offline);
    }

    private void Show(IReadOnlyList<Song> songs, bool offline)
    {
        _songs = songs;
        var playlist = _playlist;
        SetArtwork(playlist.Artwork?.ToString() ?? songs.FirstOrDefault()?.Artwork, playlist.LargeArtwork?.ToString(), "");
        var meta = new List<string> { Metro.Count(songs.Count, "song") };
        var length = TimeSpan.FromSeconds(songs.Sum(song => song.Seconds));
        if (length > TimeSpan.Zero) meta.Add(Metro.Length(length));
        if (playlist.IsOwned) meta.Add("yours");
        if (Offline(songs) is { Length: > 0 } local) meta.Add(local);
        if (offline) meta.Add("offline copy");
        SetText(playlist.Name, playlist.Description ?? "", string.Join("  /  ", meta));
        var more = new List<(string, string, Action<FrameworkElement>?)>
        {
            ("play next", "", _ => App.Player.PlayNext(_songs)),
            ("add to now playing", "", _ => App.Player.AddToQueue(_songs)),
            ("send to player", "", t => _ = PlayerSync.SendAsync(new SyncItem(SyncKind.Playlist, playlist.Id, playlist.Name, $"{songs.Count} songs", playlist.Artwork?.ToString())))
        };
        if (playlist.IsOwned)
        {
            more.Add(("rename", "", t => _ = Run(RenameAsync)));
            more.Add(("delete playlist", "", t => _ = Run(DeleteAsync)));
        }
        more.Add(("select songs", "", t => _list?.BeginSelection()));
        more.Add(("-", "", null));
        more.Add(("delete downloads from library", "", _ => DeleteDownloaded(_songs, playlist.Name)));
        var actions = new List<Button>
        {
            Metro.Action("play", () => App.Player.Play(Player.Downloaded(_songs), 0, playlist.Name), true, ""),
            Metro.Action("shuffle", () => App.Player.Play(Player.Downloaded(_songs), -1, playlist.Name, shuffle: true), false, ""),
            DownloadButton(() => _songs)
        };
        if (!playlist.IsOwned) actions.Add(FavoriteButton(FavoriteKind.Playlists, playlist.Id, playlist.Name));
        actions.Add(MoreButton(more.ToArray()));
        SetActions(actions.ToArray());

        if (songs.Count == 0)
        {
            SetBody(Metro.Text(playlist.IsOwned ? "This playlist is empty. Add songs from any album or search with \"add to playlist\"." : "This playlist is empty.",
                20, Tone.Quiet, wrap: true));
            return;
        }
        _list = new SongList(songs, playlist.Name, extend: playlist.IsOwned && !offline ? AddEditing : null)
        {
            Footer = new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 140 }
        };
        if (playlist.IsOwned && !offline)
        {
            // Drag to reorder; the move is sent to TIDAL when it lands.
            _list.CanDragItems = _list.CanReorderItems = _list.AllowDrop = true;
            _list.DragItemsStarting += (_, args) => _dragFrom = _list.Rows.IndexOf((SongRow)args.Items[0]);
            _list.DragItemsCompleted += (sender, args) =>
            {
                if (_dragFrom < 0 || args.Items.Count == 0) return;
                var row = (SongRow)args.Items[0];
                var to = _list.Rows.IndexOf(row);
                var from = _dragFrom;
                _dragFrom = -1;
                if (to == from || to < 0) return;
                _ = Run(() => MoveAsync(row, from, to));
            };
        }
        SetBody(_list);
    }

    private void AddEditing(Song song, MenuFlyout menu)
    {
        var remove = new MenuFlyoutItem { Text = "remove from playlist", Icon = new FontIcon { Glyph = "" } };
        remove.Click += (_, _) => _ = Run(() => RemoveAsync(song));
        menu.Items.Insert(3, remove);
    }

    private async Task MoveAsync(SongRow row, int from, int to)
    {
        var before = to + 1 < _list!.Rows.Count ? _list.Rows[to + 1].Song : null;
        try
        {
            await App.Catalog.MovePlaylistItemAsync(_playlist.Id, Entry(row.Song), before is null ? null : Entry(before), Token);
            Renumber();
            SaveCache(_list.Songs);
        }
        catch (Exception) when (!Token.IsCancellationRequested)
        {
            // Put it back where TIDAL still has it.
            _list.Rows.Move(to, from);
            Renumber();
            throw;
        }
    }

    private async Task RemoveAsync(Song song)
    {
        await App.Catalog.RemoveFromPlaylistAsync(_playlist.Id, [Entry(song)], Token);
        if (_list?.Rows.FirstOrDefault(row => ReferenceEquals(row.Song, song)) is { } row) _list.Rows.Remove(row);
        Renumber();
        _songs = _list?.Songs ?? [];
        SaveCache(_songs);
        Shell.Toast($"Removed {song.DisplayTitle} from {_playlist.Name}");
    }

    private async Task RenameAsync()
    {
        var name = await Playlists.Ask("rename playlist", "name", _playlist.Name);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == _playlist.Name) return;
        await App.Catalog.RenamePlaylistAsync(_playlist.Id, name.Trim(), _playlist.Description, Token);
        _playlist = _playlist with { Name = name.Trim() };
        Playlists.Forget();
        Show(_list?.Songs ?? _songs, false);
    }

    private async Task DeleteAsync()
    {
        if (!await Playlists.Confirm("delete playlist", $"Delete \"{_playlist.Name}\" from TIDAL? Songs already in your library stay there.", "delete")) return;
        await App.Catalog.DeletePlaylistAsync(_playlist.Id, Token);
        Playlists.Forget();
        App.Favorites.Reset();
        Shell.Toast($"Deleted {_playlist.Name}");
        Shell.Back();
    }

    private void Renumber()
    {
        if (_list is null) return;
        for (var i = 0; i < _list.Rows.Count; i++)
        {
            _list.Rows[i].NumberValue = i + 1;
            _list.Rows[i].Refresh();
        }
    }

    private static TidalTrack Entry(Song song) =>
        new(song.TidalId ?? "", song.Title, song.Artist, song.Album) { PlaylistItemId = song.PlaylistItemId };

    private void SaveCache(IReadOnlyList<Song> songs)
    {
        try
        {
            var path = CachePath(_playlist.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new Snapshot(_playlist, songs.ToArray())));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private IReadOnlyList<Song>? LoadCache()
    {
        try
        {
            var path = CachePath(_playlist.Id);
            if (!File.Exists(path)) return null;
            var cached = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path));
            if (cached is null) return null;
            _playlist = cached.Playlist;
            return cached.Songs;
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException) { return null; }
    }

    private sealed record Snapshot(TidalPlaylist Playlist, Song[] Songs);

    // Playlists opened before, for browsing offline.
    public static IReadOnlyList<TidalPlaylist> Cached()
    {
        var folder = Path.Combine(App.DataDirectory, "cache");
        if (!Directory.Exists(folder)) return [];
        var list = new List<TidalPlaylist>();
        foreach (var file in Directory.EnumerateFiles(folder, "playlist-*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(file))?.Playlist is { } playlist) list.Add(playlist);
            }
            catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException) { }
        }
        return list;
    }
}
