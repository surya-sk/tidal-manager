using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidalManager.App.Services;
using TidalManager.App.Ui;
using TidalManager.Queue;

namespace TidalManager.App.Views;

// One download in the list; updates in place.
public sealed class JobRow(DownloadJob job) : INotifyPropertyChanged
{
    private ImageSource? _picture;
    private bool _pictureLoaded;

    public DownloadJob Job { get; private set; } = job;
    public string Title => Job.Request.DisplayTitle;
    public string Detail => Job.State == DownloadState.Failed && Job.Error is { } error
        ? error
        : $"{Job.Request.Artist}  ·  {Job.Request.Album}" + (Job.Bytes > 0 ? $"  ·  {Metro.Size(Job.Bytes)}" : "");
    public string State => Job.State switch
    {
        DownloadState.Downloading => "downloading",
        DownloadState.Queued when Job.Attempts > 0 => "retrying",
        DownloadState.Queued => "waiting",
        DownloadState.Completed => "in library",
        DownloadState.Failed => "failed",
        _ => "cancelled"
    };
    public Visibility Active => Job.State == DownloadState.Downloading ? Visibility.Visible : Visibility.Collapsed;
    public bool Indeterminate => Job.Bytes == 0;
    public double Percent => Job.EstimatedFraction(App.DownloadSettings.Load().Quality) * 100;
    public string ActionGlyph => Job.State is DownloadState.Failed or DownloadState.Cancelled ? "" : Job.IsFinished ? "" : "";
    public string ActionName => Job.State is DownloadState.Failed or DownloadState.Cancelled ? "Retry" : Job.IsFinished ? "Play" : "Cancel";
    public ImageSource? Picture
    {
        get
        {
            if (!_pictureLoaded) { _pictureLoaded = true; _picture = Artwork.Image(Job.Request.Artwork?.ToString(), 96); }
            return _picture;
        }
    }

    public void Update(DownloadJob job)
    {
        Job = job;
        PropertyChanged?.Invoke(this, new(null));
    }

    public override string ToString() => $"{Title}, {Job.Request.Artist}, {State}";

    public event PropertyChangedEventHandler? PropertyChanged;
}

// The download queue and the library's storage: progress, pause, retry, cancel, quality and space.
internal sealed class DownloadsView : View
{
    private readonly ObservableCollection<JobRow> _rows = [];
    private readonly Panorama _panorama = new();
    private readonly TextBlock _status = Metro.Text("", 22, Tone.Main, wrap: true);
    private readonly StackPanel _queueActions = Metro.Row(8);
    private readonly StackPanel _storage = Metro.Column(10);
    private readonly StackPanel _manage = Metro.Column(4);
    private bool _byAge;
    // Albums ticked in "manage", by key, so several can be deleted with one confirmation.
    private readonly HashSet<string> _picked = [];
    private bool _built;

    public override string Section => "downloads";

    protected override void Shown(bool forward)
    {
        App.Downloads.JobChanged += OnJob;
        App.Index.Changed += OnIndex;
        if (!_built)
        {
            _built = true;
            Build(forward);
        }
        Reload();
        ShowStorage();
        ShowManage();
    }

    public DownloadsView()
    {
        Unloaded += (_, _) =>
        {
            App.Downloads.JobChanged -= OnJob;
            App.Index.Changed -= OnIndex;
        };
    }

    private void Build(bool forward)
    {
        Children.Add(_panorama);
        var list = new ListView
        {
            ItemsSource = _rows, ItemTemplate = (DataTemplate)Application.Current.Resources["JobTemplate"],
            SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
            Footer = new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 120 }
        };
        list.ItemClick += (_, args) => Act((JobRow)args.ClickedItem);
        list.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.ItemContainer.Tag is not null) return;
            args.ItemContainer.Tag = true;
            args.ItemContainer.Loaded += (_, _) =>
            {
                if (Find(args.ItemContainer) is { } button)
                    button.Click += (_, _) => { if (args.ItemContainer.Content is JobRow row) Act(row); };
            };
            args.ItemContainer.ContextRequested += (sender, e) =>
            {
                if (((ListViewItem)sender).Content is JobRow row) Menu(row).ShowAt((FrameworkElement)sender);
                e.Handled = true;
            };
        };
        var queue = new Grid { RowSpacing = 10 };
        queue.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        queue.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        queue.RowDefinitions.Add(new RowDefinition());
        queue.Children.Add(_status);
        Grid.SetRow(_queueActions, 1);
        queue.Children.Add(_queueActions);
        Grid.SetRow(list, 2);
        queue.Children.Add(list);
        var first = _panorama.AddSection("queue", queue, 640);
        var second = _panorama.AddSection("storage", Metro.VerticalScroll(_storage, new Thickness(0, 0, 0, 120)), 520);
        Motion.Enter(first, forward ? 260 : -200, 0, 0, 700);
        var third = _panorama.AddSection("manage", Metro.VerticalScroll(_manage, new Thickness(0, 0, 0, 120)), 620);
        Motion.Enter(second, forward ? 260 : -200, 0, 80, 700);
        Motion.Enter(third, forward ? 260 : -200, 0, 160, 700);
    }

    private void Act(JobRow row)
    {
        var job = row.Job;
        if (job.State is DownloadState.Failed or DownloadState.Cancelled) App.Downloads.Retry(job.TrackId);
        else if (!job.IsFinished) App.Downloads.Cancel(job.TrackId);
        else if (job.Path is { } path && File.Exists(path))
            App.Player.Play([Song.From(App.Index.FindByPath(path) ?? App.Index.Add(path, job.TrackId)!)]);
    }

    private static MenuFlyout Menu(JobRow row)
    {
        var job = row.Job;
        return Metro.Menu(
            ("download next", "", job.IsFinished ? null : () => App.Downloads.Prioritize(job.TrackId)),
            ("retry", "", job.State is DownloadState.Failed or DownloadState.Cancelled ? () => App.Downloads.Retry(job.TrackId) : null),
            ("cancel", "", job.IsFinished ? null : () => App.Downloads.Cancel(job.TrackId)),
            ("show in folder", "", job.Path is { } path && File.Exists(path)
                ? () => System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"") : null));
    }

    private void Reload()
    {
        var jobs = App.Downloads.Jobs.OrderBy(job => job.State switch
        {
            DownloadState.Downloading => 0, DownloadState.Queued => 1, DownloadState.Failed => 2, _ => 3
        }).ThenByDescending(job => job.State is DownloadState.Completed or DownloadState.Cancelled ? job.Finished?.Ticks ?? 0 : 0)
            .Take(400).ToArray();
        _rows.Clear();
        foreach (var job in jobs) _rows.Add(new JobRow(job));
        ShowStatus();
    }

    private void OnJob(DownloadJob? job) => DispatcherQueue.TryEnqueue(() =>
    {
        if (job is null) { Reload(); return; }
        var row = _rows.FirstOrDefault(row => row.Job.TrackId == job.TrackId);
        if (row is null) { Reload(); return; }
        // Only move rows when the state changes, so progress updates don't reshuffle the list.
        var moved = row.Job.State != job.State;
        row.Update(job);
        if (moved) Reload();
        else ShowStatus();
    });

    private bool _indexPending;

    // The index changes once per file during a rescan or delete; redraw once they settle.
    private void OnIndex()
    {
        if (_indexPending) return;
        _indexPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _indexPending = false;
            ShowStorage();
            ShowManage();
        });
    }

    private void ShowStatus()
    {
        var (active, queued, failed) = App.Downloads.Counts;
        var tiddlReady = ExternalCliDownloadService.IsSignedIn(App.TiddlFolder);
        _status.Text = !tiddlReady ? "tiddl isn't signed in, so nothing can download. Sign in to tiddl in settings."
            : App.Downloads.IsPaused ? $"Paused. {Metro.Count(active + queued, "song")} waiting."
            : active + queued > 0 ? $"Downloading {Metro.Count(active + queued, "song")} into your library."
            : failed > 0 ? $"{Metro.Count(failed, "download")} failed."
            : "Everything is downloaded.";
        _queueActions.Children.Clear();
        if (!tiddlReady) _queueActions.Children.Add(Metro.Action("settings", () => Shell.Window.ShowSettings(), true));
        if (active + queued > 0 || App.Downloads.IsPaused)
            _queueActions.Children.Add(Metro.Action(App.Downloads.IsPaused ? "resume" : "pause",
                () => { App.Downloads.SetPaused(!App.Downloads.IsPaused); ShowStatus(); }, false, App.Downloads.IsPaused ? "" : ""));
        if (failed > 0) _queueActions.Children.Add(Metro.Action("retry failed", App.Downloads.RetryFailed, false, ""));
        if (active + queued > 0) _queueActions.Children.Add(Metro.Action("cancel all", App.Downloads.CancelAll, false, ""));
        if (_rows.Any(row => row.Job.IsFinished)) _queueActions.Children.Add(Metro.Action("clear finished", App.Downloads.ClearFinished, false, ""));
    }

    // Every downloaded album with its size and when you last played it, biggest (or longest unplayed)
    // first, each with a delete button: the quick way to free space.
    private void ShowManage()
    {
        _manage.Children.Clear();
        var albums = App.Index.Albums();
        if (albums.Count == 0)
        {
            _manage.Children.Add(Metro.Text("Nothing downloaded yet.", 20, Tone.Quiet));
            return;
        }
        var lastPlayed = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in App.History.Records)
        {
            var key = record.Song.Album + "" + record.Song.Artist;
            if (!lastPlayed.TryGetValue(key, out var seen) || record.Played > seen) lastPlayed[key] = record.Played;
        }
        DateTimeOffset? Played(TidalManager.Local.LibraryAlbum album) =>
            album.Tracks.Select(track => lastPlayed.TryGetValue(track.Album + "" + track.Artist, out var at) ? at : (DateTimeOffset?)null)
                .Max();
        var sorted = _byAge
            ? albums.OrderBy(album => Played(album) ?? DateTimeOffset.MinValue).ThenByDescending(album => album.Added).ToArray()
            : albums.OrderByDescending(album => album.Tracks.Sum(track => track.Size)).ToArray();
        _picked.IntersectWith(albums.Select(album => album.Key));
        _manage.Children.Add(Metro.Row(8,
            Metro.Action("largest", () => { _byAge = false; ShowManage(); }, !_byAge),
            Metro.Action("not played lately", () => { _byAge = true; ShowManage(); }, _byAge)));
        var deleteSelected = Metro.Action("", () => _ = DeletePickedAsync(albums), false, "");
        var selectAll = Metro.Action("", () => { }, false, "");
        var checks = new List<CheckBox>();
        void UpdatePicked()
        {
            var bytes = albums.Where(album => _picked.Contains(album.Key)).Sum(album => album.Tracks.Sum(track => track.Size));
            SetLabel(deleteSelected, _picked.Count == 0 ? "delete selected" : $"delete {Metro.Count(_picked.Count, "album")} ({Metro.Size(bytes)})");
            deleteSelected.IsEnabled = _picked.Count > 0;
            SetLabel(selectAll, _picked.Count == albums.Count ? "select none" : "select all");
        }
        selectAll.Click += (_, _) =>
        {
            var all = _picked.Count != albums.Count;
            foreach (var check in checks) check.IsChecked = all;
        };
        var selection = Metro.Row(8, selectAll, deleteSelected);
        selection.Margin = new Thickness(0, 6, 0, 10);
        _manage.Children.Add(selection);
        foreach (var album in sorted.Take(200))
        {
            var cover = Metro.Cover(album.Cover, "", 96);
            cover.Width = cover.Height = 48;
            var played = Played(album);
            var detail = $"{album.Artist}  ·  {Metro.Size(album.Tracks.Sum(track => track.Size))}  ·  " +
                (played is { } at ? $"played {Ago(at)}" : "never played");
            var text = Metro.Column(0, Metro.Text(album.Title, 17), Metro.Text(detail, 13, Tone.Quiet));
            text.VerticalAlignment = VerticalAlignment.Center;
            ((TextBlock)text.Children[0]).TextTrimming = TextTrimming.CharacterEllipsis;
            var open = new Button { Content = Metro.Row(14, cover, text), Style = Metro.Resource("FlatButton"),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            open.Click += (_, _) => Shell.Open(new AlbumView(album));
            var delete = Metro.Circle("", $"Delete {album.Title} from library", () => _ = LibraryActions.DeleteAlbumAsync(album), 36);
            delete.VerticalAlignment = VerticalAlignment.Center;
            var check = new CheckBox { IsChecked = _picked.Contains(album.Key), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, $"Select {album.Title}");
            check.Checked += (_, _) => { _picked.Add(album.Key); UpdatePicked(); };
            check.Unchecked += (_, _) => { _picked.Remove(album.Key); UpdatePicked(); };
            checks.Add(check);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(check);
            Grid.SetColumn(open, 1);
            row.Children.Add(open);
            Grid.SetColumn(delete, 2);
            row.Children.Add(delete);
            _manage.Children.Add(row);
        }
        UpdatePicked();
    }

    private async Task DeletePickedAsync(IReadOnlyList<TidalManager.Local.LibraryAlbum> albums)
    {
        var picked = albums.Where(album => _picked.Contains(album.Key)).ToArray();
        if (picked.Length == 0) return;
        var name = picked.Length == 1 ? picked[0].Title : Metro.Count(picked.Length, "album");
        if (await LibraryActions.DeleteAsync(picked.SelectMany(album => album.Tracks).ToArray(), name)) _picked.Clear();
    }

    // Changes the text of a Metro.Action button (icon + label).
    private static void SetLabel(Button button, string text)
    {
        if (button.Content is StackPanel { Children.Count: 2 } content && content.Children[1] is TextBlock label) label.Text = text;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
    }

    private static string Ago(DateTimeOffset at)
    {
        var days = (DateTimeOffset.Now - at).TotalDays;
        return days < 1 ? "today" : days < 2 ? "yesterday" : days < 30 ? $"{(int)days} days ago" :
            days < 365 ? $"{(int)(days / 30)} months ago" : $"{(int)(days / 365)} years ago";
    }

    private void ShowStorage()
    {
        var settings = App.DownloadSettings.Load();
        var root = settings.OutputFolder;
        _storage.Children.Clear();
        _storage.Children.Add(Metro.Caps("library folder"));
        _storage.Children.Add(Metro.Text(root, 18, Tone.Main, wrap: true));
        _storage.Children.Add(Metro.Row(8, Metro.Action("open", () => System.Diagnostics.Process.Start("explorer.exe", $"\"{root}\""), false, ""),
            Metro.Action("rescan", () => _ = Run(async () =>
            {
                Shell.Toast("Scanning your library…");
                await App.Index.RefreshAsync(root, null, Token);
                Shell.Toast($"Library: {Metro.Count(App.Index.Count, "song")}");
            }), false, ""),
            Metro.Action("change", () => Shell.Window.ShowSettings())));
        _storage.Children.Add(Spacer());
        _storage.Children.Add(Metro.Caps("in your library"));
        _storage.Children.Add(Metro.Text($"{Metro.Count(App.Index.Count, "song")}  ·  {Metro.Count(App.Index.Albums().Count, "album")}", 30));
        _storage.Children.Add(Metro.Text(Metro.Size(App.Index.TotalBytes), 18, Tone.Quiet));
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
            if (drive.IsReady)
            {
                var used = 1 - drive.AvailableFreeSpace / (double)drive.TotalSize;
                _storage.Children.Add(Spacer());
                _storage.Children.Add(Metro.Caps($"drive {drive.Name.TrimEnd('\\')}"));
                _storage.Children.Add(Metro.Text($"{Metro.Size(drive.AvailableFreeSpace)} free of {Metro.Size(drive.TotalSize)}", 18));
                var bar = new Grid { Height = 6, Width = 420, HorizontalAlignment = HorizontalAlignment.Left };
                bar.Children.Add(Metro.Line(6));
                var fill = new Border { Style = Metro.Resource("AccentBar"), Width = 420 * used, HorizontalAlignment = HorizontalAlignment.Left };
                bar.Children.Add(fill);
                _storage.Children.Add(bar);
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        _storage.Children.Add(Spacer());
        _storage.Children.Add(Metro.Caps("download quality"));
        var quality = new ComboBox { MinWidth = 320, CornerRadius = new CornerRadius(0) };
        foreach (var (tag, label) in new[] { ("low", "low · AAC 96 kbps"), ("normal", "normal · AAC 320 kbps"),
                     ("high", "high · FLAC 16-bit 44.1 kHz"), ("max", "max · FLAC up to 24-bit 192 kHz") })
            quality.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
        quality.SelectedItem = quality.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == settings.Quality);
        quality.SelectionChanged += (_, _) =>
        {
            if (quality.SelectedItem is ComboBoxItem { Tag: string tag })
                App.DownloadSettings.Save(App.DownloadSettings.Load() with { Quality = tag });
        };
        _storage.Children.Add(quality);
        _storage.Children.Add(Metro.Text("Songs already in your library are never downloaded again, whatever the quality.", 13, Tone.Quiet, wrap: true));
        _storage.Children.Add(Spacer());
        _storage.Children.Add(Metro.Caps("player"));
        _storage.Children.Add(Metro.Text(string.IsNullOrWhiteSpace(settings.PlayerFolder) ? "not set" : settings.PlayerFolder, 18, Tone.Main, wrap: true));
        _storage.Children.Add(Metro.Text("Syncing copies from the library to your player. It never removes anything from your library.", 13, Tone.Quiet, wrap: true));
    }

    private static FrameworkElement Spacer() => new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 14 };

    private static Button? Find(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button { Name: "Action" } button) return button;
            if (Find(child) is { } found) return found;
        }
        return null;
    }
}
