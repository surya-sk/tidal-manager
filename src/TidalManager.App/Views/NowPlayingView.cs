using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidalManager.App.Services;
using TidalManager.App.Ui;
using TidalManager.Local;

namespace TidalManager.App.Views;

// Full-screen now playing, after the Zune desktop: a slowly drifting mosaic of the queue's artwork, the
// artist's name in giant type gliding behind, the song big in the foreground with circular transport
// controls, and lyrics or the queue beside it.
internal sealed class NowPlayingView : Grid
{
    private readonly Action _close;
    private readonly Grid _mosaic = new() { IsHitTestVisible = false, Opacity = 0.5 };
    private readonly Grid _hero = new() { IsHitTestVisible = false };
    private readonly TextBlock _giant = Metro.Text("", 320, Tone.Main, -80);
    private readonly Grid _art = new();
    private readonly TextBlock _title = Metro.Text("", 46, Tone.Main, -30);
    private readonly Button _artist;
    private readonly TextBlock _album = Metro.Text("", 18, Tone.Quiet);
    private readonly TextBlock _state = Metro.Text("", 14, Tone.Accent);
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, StepFrequency = 0.001, IsThumbToolTipEnabled = false };
    private readonly TextBlock _elapsed = Metro.Text("0:00", 13, Tone.Quiet), _remaining = Metro.Text("", 13, Tone.Quiet);
    private readonly Button _play, _shuffle, _repeat;
    private readonly StackPanel _sidePivots = Metro.Row(26);
    private readonly Grid _side = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly ObservableCollection<QueueRow> _queue = [];
    private ListView? _queueList;
    private ScrollViewer? _lyricsScroller;
    private StackPanel? _lyricsPanel;
    private IReadOnlyList<LyricLine> _lyrics = [];
    private int _lyricIndex = -1;
    private string _sidePivot = "lyrics";
    private string? _shownKey;
    private bool _seeking;
    private int _queueVersion;

    public NowPlayingView(Action close)
    {
        _close = close;
        Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"];
        Children.Add(_mosaic);
        _hero.Opacity = 0.42;
        Children.Add(_hero);
        Children.Add(new Border { Style = Metro.Resource("ReadingShade"), IsHitTestVisible = false });
        Children.Add(new Border { Style = Metro.Resource("FloorShade"), IsHitTestVisible = false, Height = 420, VerticalAlignment = VerticalAlignment.Bottom });
        _giant.TextTrimming = TextTrimming.None;
        _giant.IsHitTestVisible = false;
        _giant.VerticalAlignment = VerticalAlignment.Top;
        _giant.Margin = new Thickness(-20, 60, 0, 0);
        // The type is faint background texture; its own animations run inside this layer's opacity.
        var giantLayer = new Grid { Opacity = 0.08, IsHitTestVisible = false };
        giantLayer.Children.Add(_giant);
        Children.Add(giantLayer);

        var layout = new Grid { Margin = new Thickness(Metro.Gutter, 34, Metro.Gutter, 30), ColumnSpacing = 56 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 320 });

        // Top: close, and the source this queue came from.
        var top = Metro.Row(14, Metro.Circle("", "Close now playing", close), Metro.Caps(App.Player.Source ?? "now playing", Tone.Quiet));
        ((FrameworkElement)top.Children[1]).VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumnSpan(top, 2);
        layout.Children.Add(top);

        // Left: art, song, progress, transport.
        var left = new Grid { RowSpacing = 0, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 10) };
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _art.HorizontalAlignment = HorizontalAlignment.Left;
        _art.Margin = new Thickness(0, 0, 0, 26);
        left.Children.Add(_art);
        var info = Metro.Column(2);
        _title.TextWrapping = TextWrapping.WrapWholeWords;
        _title.MaxLines = 2;
        _artist = Metro.Link("", OpenArtist, 28, Tone.Accent);
        _album.Margin = new Thickness(0, 2, 0, 0);
        info.Children.Add(_state);
        info.Children.Add(_title);
        info.Children.Add(_artist);
        info.Children.Add(_album);
        Grid.SetRow(info, 1);
        left.Children.Add(info);

        var controls = Metro.Column(6);
        controls.Margin = new Thickness(0, 22, 0, 0);
        var times = new Grid();
        times.Children.Add(_elapsed);
        _remaining.HorizontalAlignment = HorizontalAlignment.Right;
        times.Children.Add(_remaining);
        _seek.AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => _seeking = true), true);
        _seek.AddHandler(PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) =>
        {
            _seeking = false;
            App.Player.Seek(App.Player.Duration * _seek.Value);
        }), true);
        _seek.AddHandler(PointerCaptureLostEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) =>
        {
            if (!_seeking) return;
            _seeking = false;
            App.Player.Seek(App.Player.Duration * _seek.Value);
        }), true);
        _seek.KeyUp += (_, _) => App.Player.Seek(App.Player.Duration * _seek.Value);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_seek, "Seek");
        controls.Children.Add(_seek);
        controls.Children.Add(times);
        _play = Metro.Circle("", "Play", App.Player.TogglePlay, 78);
        _shuffle = Metro.Circle("", "Shuffle", () => App.Player.SetShuffle(!App.Player.Shuffle), 44);
        _repeat = Metro.Circle("", "Repeat", App.Player.CycleRepeat, 44);
        var volume = new Slider { Minimum = 0, Maximum = 100, Width = 140, Value = App.Player.Volume * 100, VerticalAlignment = VerticalAlignment.Center };
        volume.ValueChanged += (_, args) => App.Player.Volume = args.NewValue / 100;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(volume, "Volume");
        var transport = Metro.Row(16, _shuffle, Metro.Circle("", "Previous", App.Player.Previous, 58), _play,
            Metro.Circle("", "Next", () => App.Player.Next(), 58), _repeat,
            Metro.Row(6, new FontIcon { Glyph = "", FontSize = 16, VerticalAlignment = VerticalAlignment.Center }, volume));
        transport.Margin = new Thickness(0, 10, 0, 0);
        controls.Children.Add(transport);
        Grid.SetRow(controls, 2);
        left.Children.Add(controls);
        Grid.SetRow(left, 1);
        layout.Children.Add(left);

        // Right: lyrics or queue.
        var right = new Grid { RowSpacing = 12, Margin = new Thickness(0, 40, 0, 0) };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition());
        foreach (var name in new[] { "lyrics", "queue" })
        {
            var link = Metro.Link(name, () => ShowSide(name), 40, Tone.Faint);
            link.Tag = name;
            _sidePivots.Children.Add(link);
        }
        right.Children.Add(_sidePivots);
        Grid.SetRow(_side, 1);
        right.Children.Add(_side);
        Grid.SetRow(right, 1);
        Grid.SetColumn(right, 1);
        layout.Children.Add(right);
        Children.Add(layout);

        SizeChanged += (_, _) =>
        {
            var narrow = ActualWidth < 980;
            right.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumnSpan(left, narrow ? 2 : 1);
            var size = Math.Clamp(Math.Min(ActualHeight - 520, (narrow ? ActualWidth : ActualWidth * 0.55) - 2 * Metro.Gutter), 140, 520);
            _art.Width = _art.Height = size;
            _title.FontSize = ActualHeight < 760 ? 34 : 46;
            _giant.FontSize = Math.Clamp(ActualHeight * 0.36, 180, 420);
            LayoutMosaic();
        };

        Loaded += (_, _) =>
        {
            App.Player.Changed += Update;
            App.Player.QueueChanged += OnQueueChanged;
            App.Player.DownloadChanged += OnDownload;
            _clock.Tick += Tick;
            _clock.Start();
            Update();
            ShowSide(_sidePivot);
            BuildMosaic();
            Motion.StartConnected("now-playing-art", _art);
            Motion.Cascade([_state, _title, _artist, _album, controls], 0, 50, 140, 50, duration: 650);
            Motion.Cascade(_sidePivots.Children, 160, 0, 220, 60);
            Focus(FocusState.Programmatic);
        };
        Unloaded += (_, _) =>
        {
            App.Player.Changed -= Update;
            App.Player.QueueChanged -= OnQueueChanged;
            App.Player.DownloadChanged -= OnDownload;
            _clock.Stop();
            _clock.Tick -= Tick;
        };
    }

    private void OpenArtist()
    {
        if (App.Player.Current?.ArtistId is not { } id) return;
        _close();
        Shell.Open(new ArtistView(id));
    }

    private void Update()
    {
        var player = App.Player;
        if (player.Current is not { } song) { _close(); return; }
        if (_shownKey != song.Key)
        {
            var first = _shownKey is null;
            _shownKey = song.Key;
            _art.Children.Clear();
            _art.Children.Add(Metro.Cover(Artwork.For(song, large: true), decode: 640));
            _title.Text = song.DisplayTitle;
            ((TextBlock)_artist.Content).Text = song.Artist;
            _artist.IsEnabled = song.ArtistId is not null;
            _album.Text = song.Album + (song.Quality is { } quality ? "  ·  " + quality : "");
            _giant.Text = song.Artist.ToLowerInvariant();
            ShowHero(song);
            LoadLyrics(song);
            if (!first)
            {
                Motion.Enter(_art, 120, 0, 0, 700);
                Motion.Cascade([_title, _artist, _album], 160, 0, 40, 50, duration: 650);
                Motion.Enter(_giant, 400, 0, 0, 1200);
            }
            Motion.Glide(_giant, 600, 70);
            if (_sidePivot == "queue") SyncQueue();
        }
        _state.Text = player.State switch
        {
            PlayerState.Waiting => MiniPlayer.WaitingText(song),
            PlayerState.Paused => "paused",
            _ => player.Queue.Count > 1 ? $"{player.Index + 1} of {player.Queue.Count}" : ""
        };
        Metro.SetGlyph(_play, player.State == PlayerState.Playing ? "" : "", player.State == PlayerState.Playing ? "Pause" : "Play");
        _shuffle.Style = Metro.Resource(player.Shuffle ? "RoundAccentButton" : "RoundButton");
        _repeat.Style = Metro.Resource(player.Repeat == RepeatMode.Off ? "RoundButton" : "RoundAccentButton");
        Metro.SetGlyph(_repeat, player.Repeat == RepeatMode.One ? "" : "",
            player.Repeat switch { RepeatMode.All => "Repeat all", RepeatMode.One => "Repeat one", _ => "Repeat off" });
        Tick(null, null);
    }

    private void OnDownload(Queue.DownloadJob job)
    {
        if (job.TrackId != App.Player.Current?.TidalId) return;
        Update();
        // Lyrics arrive with the file.
        if (job.State == Queue.DownloadState.Completed && _lyrics.Count == 0 && App.Player.Current is { } song) LoadLyrics(song);
    }

    // The current artwork, large and drifting slowly (Ken Burns), behind everything.
    private void ShowHero(Song song)
    {
        var picture = Artwork.Image(Artwork.For(song, large: true), 1280);
        if (picture is null) { _hero.Children.Clear(); return; }
        var image = new Image { Source = picture, Stretch = Stretch.UniformToFill, Opacity = 0 };
        image.ImageOpened += (_, _) => Motion.FadeIn(image, 1200);
        var old = _hero.Children.ToArray();
        _hero.Children.Add(image);
        Motion.Drift(image, 1.16f, 50, 40);
        // Let the previous picture fade out under the new one.
        if (old.Length > 0)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(1300);
            timer.IsRepeating = false;
            timer.Tick += (_, _) => { foreach (var element in old) _hero.Children.Remove(element); };
            timer.Start();
        }
    }

    // The mosaic: every distinct cover in the queue, repeated to fill a wall wider than the window,
    // gliding slowly sideways.
    private void BuildMosaic()
    {
        _mosaic.Children.Clear();
        var covers = App.Player.Queue.Select(song => Artwork.For(song)).OfType<string>().Distinct().Take(40).ToArray();
        if (covers.Length < 3) return;
        var wall = new VariableSizedWrapGrid { Orientation = Orientation.Vertical, ItemHeight = 190, ItemWidth = 190, IsHitTestVisible = false };
        for (var i = 0; i < 60; i++)
        {
            var big = i % 7 == 0;
            var cover = Metro.Cover(covers[i % covers.Length], decode: big ? 380 : 190);
            if (big)
            {
                VariableSizedWrapGrid.SetColumnSpan(cover, 2);
                VariableSizedWrapGrid.SetRowSpan(cover, 2);
            }
            wall.Children.Add(cover);
        }
        var canvas = new Canvas { IsHitTestVisible = false };
        canvas.Children.Add(wall);
        _mosaic.Children.Add(canvas);
        _mosaic.Tag = wall;
        LayoutMosaic();
        Motion.Glide(wall, 900, 160);
    }

    private void LayoutMosaic()
    {
        if (_mosaic.Tag is VariableSizedWrapGrid wall) wall.Height = Math.Max(570, Math.Ceiling(ActualHeight / 190) * 190);
    }

    private void ShowSide(string pivot)
    {
        _sidePivot = pivot;
        foreach (var link in _sidePivots.Children.OfType<Button>())
            if (link.Content is TextBlock text) text.Style = Metro.Resource((string)link.Tag == pivot ? "MainText" : "FaintText");
        _side.Children.Clear();
        FrameworkElement content = pivot == "queue" ? QueuePanel() : LyricsPanel();
        _side.Children.Add(content);
        Motion.Enter(content, 160, 0, 0, 550);
    }

    private FrameworkElement LyricsPanel()
    {
        _lyricsPanel = Metro.Column(14);
        _lyricsPanel.Padding = new Thickness(0, 0, 0, 260);
        _lyricsScroller = Metro.VerticalScroll(_lyricsPanel, new Thickness(0));
        RenderLyrics();
        return _lyricsScroller;
    }

    private void LoadLyrics(Song song)
    {
        _lyrics = [];
        _lyricIndex = -1;
        if (Player.LocalFile(song) is { } path)
        {
            try { _lyrics = Lyrics.Read(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        RenderLyrics();
    }

    private void RenderLyrics()
    {
        if (_lyricsPanel is null) return;
        _lyricsPanel.Children.Clear();
        if (_lyrics.Count == 0)
        {
            var song = App.Player.Current;
            var message = song is not null && Player.LocalFile(song) is null
                ? "Lyrics appear once the song is in your library."
                : "No lyrics for this song.";
            _lyricsPanel.Children.Add(Metro.Text(message, 22, Tone.Quiet, wrap: true));
            return;
        }
        foreach (var line in _lyrics)
        {
            var text = Metro.Text(line.Text.Length == 0 ? " " : line.Text, 26, line.Time is null ? Tone.Main : Tone.Faint, wrap: true);
            _lyricsPanel.Children.Add(text);
        }
        Motion.Cascade(_lyricsPanel.Children, 0, 30, 0, 25, 12, 500);
        _lyricIndex = -1;
    }

    // Highlights the line being sung and keeps it a third of the way down.
    private void FollowLyrics(TimeSpan position)
    {
        if (_lyricsPanel is null || _lyricsScroller is null || _lyrics.Count == 0 || _lyrics[0].Time is null && _lyrics.All(line => line.Time is null)) return;
        var index = -1;
        for (var i = 0; i < _lyrics.Count; i++)
            if (_lyrics[i].Time is { } time && time <= position + TimeSpan.FromMilliseconds(150)) index = i;
        if (index == _lyricIndex || index >= _lyricsPanel.Children.Count) return;
        if (_lyricIndex >= 0 && _lyricIndex < _lyricsPanel.Children.Count && _lyricsPanel.Children[_lyricIndex] is TextBlock old)
            old.Style = Metro.Resource("FaintText");
        _lyricIndex = index;
        if (index < 0) return;
        if (_lyricsPanel.Children[index] is TextBlock line)
        {
            line.Style = Metro.Resource("AccentText");
            var y = line.TransformToVisual(_lyricsPanel).TransformPoint(new Windows.Foundation.Point()).Y;
            _lyricsScroller.ChangeView(null, Math.Max(0, y - _lyricsScroller.ViewportHeight / 3), null);
        }
    }

    private FrameworkElement QueuePanel()
    {
        _queueList = new ListView
        {
            ItemsSource = _queue, ItemTemplate = (DataTemplate)Application.Current.Resources["SongRowTemplate"],
            SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, CanReorderItems = true, CanDragItems = true, AllowDrop = true,
            Footer = new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 120 }
        };
        _queueList.ItemClick += (_, args) => App.Player.JumpTo(_queue.IndexOf((QueueRow)args.ClickedItem));
        var dragFrom = -1;
        _queueList.DragItemsStarting += (_, args) => dragFrom = _queue.IndexOf((QueueRow)args.Items[0]);
        _queueList.DragItemsCompleted += (_, args) =>
        {
            if (dragFrom < 0 || args.Items.Count == 0) return;
            var to = _queue.IndexOf((QueueRow)args.Items[0]);
            var from = dragFrom;
            dragFrom = -1;
            if (to >= 0 && to != from)
            {
                _queueVersion++;
                App.Player.Move(from, to);
            }
        };
        _queueList.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.ItemContainer.Tag is not null) return;
            args.ItemContainer.Tag = true;
            args.ItemContainer.ContextRequested += (sender, e) =>
            {
                if (((ListViewItem)sender).Content is QueueRow row) QueueMenu(row).ShowAt((FrameworkElement)sender);
                e.Handled = true;
            };
            args.ItemContainer.Loaded += (_, _) =>
            {
                if (FindMore(args.ItemContainer) is { } more && more.Tag is null)
                {
                    more.Tag = true;
                    more.Click += (_, _) => { if (args.ItemContainer.Content is QueueRow row) QueueMenu(row).ShowAt(more); };
                }
            };
        };
        SyncQueue();
        var grid = new Grid { RowSpacing = 6 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        var actions = Metro.Row(8, Metro.Action("clear upcoming", App.Player.ClearUpcoming, false, ""));
        grid.Children.Add(actions);
        Grid.SetRow(_queueList, 1);
        grid.Children.Add(_queueList);
        return grid;
    }

    private MenuFlyout QueueMenu(QueueRow row)
    {
        var index = _queue.IndexOf(row);
        var menu = SongList.SongMenu(row.Song, () => App.Player.JumpTo(index));
        var remove = new MenuFlyoutItem { Text = "remove from now playing", Icon = new FontIcon { Glyph = "" }, IsEnabled = index != App.Player.Index };
        remove.Click += (_, _) => App.Player.RemoveAt(index);
        menu.Items.Insert(3, remove);
        return menu;
    }

    private void OnQueueChanged()
    {
        if (_sidePivot == "queue") SyncQueue();
    }

    private void SyncQueue()
    {
        if (_queueList is null) return;
        var player = App.Player;
        var same = _queue.Count == player.Queue.Count && _queue.Select(row => row.Song.Key).SequenceEqual(player.Queue.Select(song => song.Key));
        if (!same)
        {
            _queue.Clear();
            for (var i = 0; i < player.Queue.Count; i++) _queue.Add(new QueueRow(player.Queue[i], i + 1));
        }
        for (var i = 0; i < _queue.Count; i++) _queue[i].Set(i + 1, i == player.Index, i < player.Index);
        if (!same && player.Index >= 0 && player.Index < _queue.Count)
            _queueList.ScrollIntoView(_queue[player.Index], ScrollIntoViewAlignment.Leading);
    }

    private void Tick(object? sender, object? args)
    {
        var player = App.Player;
        var duration = player.Duration;
        var position = player.State == PlayerState.Waiting ? TimeSpan.Zero : player.Position;
        if (!_seeking) _seek.Value = duration.TotalSeconds > 0 ? Math.Clamp(position / duration, 0, 1) : 0;
        _seek.IsEnabled = player.CanSeek && duration.TotalSeconds > 0;
        var shown = _seeking ? duration * _seek.Value : position;
        _elapsed.Text = Metro.Time(shown);
        _remaining.Text = duration.TotalSeconds > 0 ? "-" + Metro.Time(duration - shown) : "";
        if (_sidePivot == "lyrics") FollowLyrics(position);
    }

    private static Button? FindMore(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button { Name: "More" } button) return button;
            if (FindMore(child) is { } found) return found;
        }
        return null;
    }

    // A row in the queue, bound with the same template as song lists.
    public sealed class QueueRow(Song song, int number) : INotifyPropertyChanged
    {
        private bool _current, _played;
        public Song Song { get; } = song;
        public string Number { get; private set; } = number.ToString();
        public string Title => Song.DisplayTitle;
        public string Subtitle => $"{Song.Artist}  ·  {Song.Album}";
        public string Duration => Song.Seconds > 0 ? Metro.Time(Song.Duration) : "";
        public double RowOpacity => _played ? 0.5 : 1;
        public Visibility IsCurrent => _current ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NotCurrent => _current ? Visibility.Collapsed : Visibility.Visible;
        public string Glyph => _current ? "" : Player.LocalFile(Song) is not null ? "" : "";
        public Visibility GlyphVisible => Glyph.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        public Visibility Busy => Visibility.Collapsed;
        public bool Indeterminate => true;
        public double Percent => 0;

        public void Set(int number, bool current, bool played)
        {
            Number = number.ToString();
            _current = current;
            _played = played;
            PropertyChanged?.Invoke(this, new(null));
        }

        public override string ToString() => $"{Song.DisplayTitle}, {Song.Artist}" + (_current ? ", now playing" : "");

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
