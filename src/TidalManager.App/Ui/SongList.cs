using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TidalManager.App.Services;
using TidalManager.Queue;
using TidalManager.Tidal;

namespace TidalManager.App.Ui;

// One row of a song list. Download state and "now playing" update live.
public sealed class SongRow : INotifyPropertyChanged
{
    private DownloadJob? _job;
    private bool _local, _current;

    public SongRow(Song song, int number)
    {
        Song = song;
        NumberValue = number;
        _local = Player.LocalFile(song) is not null;
        if (song.TidalId is { } id) _job = App.Downloads.Get(id);
        _current = App.Player.Current?.Key == song.Key;
    }

    public Song Song { get; private set; }
    public int NumberValue { get; set; }
    public string Number => NumberValue > 0 ? NumberValue.ToString() : "";
    public string Title => Song.DisplayTitle + (Song.Explicit ? "  🅴" : "");
    public string Subtitle { get; init; } = "";
    public string Duration => Song.Seconds > 0 ? Metro.Time(Song.Duration) : "";
    // Not downloaded: greyed, because only the library plays.
    public double RowOpacity => Song.Unavailable ? 0.3 : _local || Busy_ ? 1 : 0.42;
    public Visibility IsCurrent => _current ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NotCurrent => _current ? Visibility.Collapsed : Visibility.Visible;

    private bool Busy_ => !_local && _job is { State: DownloadState.Downloading or DownloadState.Queued };
    public Visibility Busy => Busy_ ? Visibility.Visible : Visibility.Collapsed;
    public bool Indeterminate => _job?.State != DownloadState.Downloading || _job.Bytes == 0;
    public double Percent => (_job?.EstimatedFraction(App.DownloadSettings.Load().Quality) ?? 0) * 100;
    public Visibility GlyphVisible => Busy_ || Glyph.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    // Playing, or ! failed; brightness already shows what is downloaded.
    public string Glyph => _current && App.Player.State == PlayerState.Playing ? "" :
        _local ? "" : _job?.State == DownloadState.Failed ? "" : "";

    public void Refresh(DownloadJob? job = null)
    {
        if (job is not null) _job = job;
        _local = Player.LocalFile(Song) is not null;
        _current = App.Player.Current?.Key == Song.Key;
        PropertyChanged?.Invoke(this, new(null));
    }

    // What screen readers announce for the row.
    public override string ToString() => $"{Song.DisplayTitle}, {Song.Artist}" + (Duration.Length > 0 ? $", {Duration}" : "");

    public event PropertyChangedEventHandler? PropertyChanged;
}

// A list of songs: click to play from that song, right-click or "…" for more.
internal sealed class SongList : ListView
{
    private readonly ObservableCollection<SongRow> _rows = [];
    private readonly Func<IReadOnlyList<Song>> _context;
    private readonly string? _source;
    private readonly Action<Song, MenuFlyout>? _extend;

    public SongList(IEnumerable<Song> songs, string? source = null, bool numbers = true, Func<Song, string>? subtitle = null,
        Action<Song, MenuFlyout>? extend = null)
    {
        _source = source;
        _extend = extend;
        var index = 0;
        foreach (var song in songs)
        {
            index++;
            _rows.Add(new SongRow(song, numbers ? song.TrackNumber > 0 && subtitle is null ? song.TrackNumber : index : 0)
            {
                Subtitle = subtitle?.Invoke(song) ?? $"{song.Artist}  ·  {song.Album}"
            });
        }
        _context = () => _rows.Select(row => row.Song).ToArray();
        ItemsSource = _rows;
        ItemTemplate = (DataTemplate)Application.Current.Resources["SongRowTemplate"];
        ItemContainerStyle = (Style)Application.Current.Resources["SongRowContainer"];
        Padding = new Thickness(0);
        // Rows sweep in one after another from the right when the list appears.
        ItemContainerTransitions =
        [
            new Microsoft.UI.Xaml.Media.Animation.EntranceThemeTransition { IsStaggeringEnabled = true, FromHorizontalOffset = 220, FromVerticalOffset = 0 },
            new Microsoft.UI.Xaml.Media.Animation.AddDeleteThemeTransition(),
            new Microsoft.UI.Xaml.Media.Animation.ReorderThemeTransition()
        ];
        SelectionMode = ListViewSelectionMode.None;
        IsItemClickEnabled = true;
        ItemClick += (_, args) => Play((SongRow)args.ClickedItem);
        ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.ItemContainer.Tag is not null) return;
            args.ItemContainer.Tag = true;
            args.ItemContainer.Loaded += (_, _) => HookMore(args.ItemContainer);
            args.ItemContainer.ContextRequested += (sender, e) =>
            {
                if (((ListViewItem)sender).Content is SongRow row) ShowMenu(row, (FrameworkElement)sender, e);
                e.Handled = true;
            };
        };
        Loaded += (_, _) =>
        {
            App.Downloads.JobChanged += OnJob;
            App.Player.Changed += OnPlayer;
            App.Index.Changed += OnLibrary;
        };
        Unloaded += (_, _) =>
        {
            App.Downloads.JobChanged -= OnJob;
            App.Player.Changed -= OnPlayer;
            App.Index.Changed -= OnLibrary;
        };
    }

    public IReadOnlyList<Song> Songs => _context();

    public bool Selecting { get; private set; }

    // Select mode: tick any number of songs, then download or delete them all at once (one confirmation).
    public void BeginSelection()
    {
        if (Selecting) return;
        Selecting = true;
        SelectionMode = ListViewSelectionMode.Multiple;
        IsItemClickEnabled = false;
        var download = Metro.Action("download", () =>
            _ = App.DownloadAsync(SelectedSongs().Select(song => song.ToDownload()).OfType<DownloadRequest>()), false, "");
        var delete = Metro.Action("delete", () =>
        {
            var tracks = SelectedSongs().Select(Player.LocalFile).OfType<string>().Select(App.Index.FindByPath)
                .OfType<TidalManager.Local.LibraryTrack>().DistinctBy(track => track.Path).ToArray();
            if (tracks.Length == 0) { Shell.Toast("None of the selected songs are downloaded."); return; }
            _ = Delete(tracks);
        }, false, "");
        var all = Metro.Action("select all", () => { if (SelectedItems.Count == _rows.Count) DeselectRange(new(0, (uint)_rows.Count)); else SelectAll(); });
        var done = Metro.Action("done", EndSelection, true);
        var count = Metro.Text("", 16, Tone.Accent);
        count.VerticalAlignment = VerticalAlignment.Center;
        void Update()
        {
            var n = SelectedItems.Count;
            count.Text = n == 0 ? "tick songs to select them" : Metro.Count(n, "song") + " selected";
            download.IsEnabled = delete.IsEnabled = n > 0;
        }
        SelectionChanged += (_, _) => Update();
        var bar = Metro.Row(8, done, all, download, delete, count);
        bar.Margin = new Thickness(0, 0, 0, 10);
        Header = bar;
        Update();

        async Task Delete(IReadOnlyList<TidalManager.Local.LibraryTrack> tracks)
        {
            if (await LibraryActions.DeleteAsync(tracks, Metro.Count(tracks.Count, "song"))) EndSelection();
        }
    }

    public void EndSelection()
    {
        if (!Selecting) return;
        Selecting = false;
        SelectionMode = ListViewSelectionMode.None;
        IsItemClickEnabled = true;
        Header = null;
    }

    private IReadOnlyList<Song> SelectedSongs() => SelectedItems.OfType<SongRow>().Select(row => row.Song).ToArray();

    public ObservableCollection<SongRow> Rows => _rows;

    public void Play(SongRow row)
    {
        if (row.Song.Unavailable) return;
        var songs = _context();
        App.Player.Play(songs, songs.ToList().IndexOf(row.Song), _source);
    }

    private void HookMore(Microsoft.UI.Xaml.Controls.Primitives.SelectorItem container)
    {
        if (FindChild<Button>(container, "More") is not { } more || more.Tag is not null) return;
        more.Tag = true;
        more.Click += (_, _) =>
        {
            if (container.Content is SongRow row) ShowMenu(row, more, null);
        };
    }

    private void ShowMenu(SongRow row, FrameworkElement target, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs? args)
    {
        var menu = SongMenu(row.Song, () => Play(row));
        _extend?.Invoke(row.Song, menu);
        if (args is not null && args.TryGetPosition(target, out var point))
            menu.ShowAt(target, new FlyoutShowOptions { Position = point });
        else menu.ShowAt(target);
    }

    // The actions every song offers, wherever it's listed.
    public static MenuFlyout SongMenu(Song song, Action? play = null)
    {
        // Only downloaded songs play; the rest offer "download".
        var playable = !song.Unavailable && Player.IsDownloaded(song);
        var menu = Metro.Menu(
            ("play", "", !playable ? null : play ?? (() => App.Player.Play([song]))),
            ("play next", "", !playable ? null : () => App.Player.PlayNext([song])),
            ("add to now playing", "", !playable ? null : () => App.Player.AddToQueue([song])),
            ("-", "", null));
        if (song.TidalId is { } id && !song.Unavailable)
        {
            var local = Player.LocalFile(song) is not null;
            if (!local && song.ToDownload() is { } request)
                menu.Items.Add(MenuItem("download", "", () => _ = App.DownloadAsync([request], prioritizeFirst: true)));
            var favorite = App.Favorites.Contains(FavoriteKind.Tracks, id);
            menu.Items.Add(MenuItem(favorite ? "remove from favourites" : "add to favourites", favorite ? "" : "",
                () => _ = Shell.Run(async () =>
                {
                    var added = await App.Favorites.ToggleAsync(FavoriteKind.Tracks, id);
                    Shell.Toast(added ? $"{song.DisplayTitle} added to favourites" : $"{song.DisplayTitle} removed from favourites");
                })));
            var add = new MenuFlyoutSubItem { Text = "add to playlist", Icon = new FontIcon { Glyph = "" } };
            add.Items.Add(MenuItem("new playlist…", "", () => _ = Shell.Run(() => Playlists.CreateWithAsync([song]))));
            add.Loaded += async (_, _) =>
            {
                if (add.Items.Count > 1) return;
                foreach (var playlist in await Playlists.OwnedAsync())
                    add.Items.Add(MenuItem(playlist.Name, "", () => _ = Shell.Run(() => Playlists.AddAsync(playlist, [song]))));
            };
            menu.Items.Add(add);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        if (song.AlbumId is { } albumId)
            menu.Items.Add(MenuItem("go to album", "", () => Shell.Open(new Views.AlbumView(albumId, song.Artwork))));
        if (song.ArtistId is { } artistId)
            menu.Items.Add(MenuItem("go to artist", "", () => Shell.Open(new Views.ArtistView(artistId))));
        if (Player.LocalFile(song) is { } path)
        {
            menu.Items.Add(MenuItem("show in folder", "", () =>
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"")));
            menu.Items.Add(MenuItem("delete from library", "", () => _ = LibraryActions.DeleteSongAsync(song)));
        }
        return menu;
    }

    private static MenuFlyoutItem MenuItem(string text, string glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => action();
        return item;
    }

    private void OnJob(DownloadJob? job)
    {
        if (job is null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var row in _rows)
                if (row.Song.TidalId == job.TrackId) row.Refresh(job);
        });
    }

    private void OnPlayer()
    {
        foreach (var row in _rows) row.Refresh();
    }

    private void OnLibrary() => DispatcherQueue.TryEnqueue(OnPlayer);

    private static T? FindChild<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match && match.Name == name) return match;
            if (FindChild<T>(child, name) is { } found) return found;
        }
        return null;
    }
}
