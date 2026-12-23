using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidalManager.App.Services;
using TidalManager.Queue;

namespace TidalManager.App.Ui;

// The bar at the bottom of every view: what's playing, a thin seekable progress line and circular
// transport controls. Tapping the song opens the full-screen now playing.
internal sealed class MiniPlayer
{
    private readonly Grid _host;
    private readonly Grid _art = new() { Width = 60, Height = 60 };
    private readonly TextBlock _title = Metro.Text("", 18);
    private readonly TextBlock _detail = Metro.Text("", 13, Tone.Quiet);
    private readonly Border _fill = new() { Style = Metro.Resource("AccentBar"), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
    private readonly Grid _track = new() { Height = 14, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Button _play, _shuffle, _repeat;
    private readonly TextBlock _time = Metro.Text("", 13, Tone.Quiet);
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string? _shownKey;

    public MiniPlayer(Grid host, Action open)
    {
        _host = host;
        var root = new Grid { Padding = new Thickness(Metro.Gutter, 0, Metro.Gutter - 6, 14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Progress: a hairline that thickens under the pointer; click or drag to seek.
        var line = Metro.Line(2);
        line.VerticalAlignment = VerticalAlignment.Center;
        _fill.Height = 2;
        _fill.VerticalAlignment = VerticalAlignment.Center;
        _track.Children.Add(line);
        _track.Children.Add(_fill);
        _track.PointerEntered += (_, _) => line.Height = _fill.Height = 4;
        _track.PointerExited += (_, _) => line.Height = _fill.Height = 2;
        _track.PointerPressed += (_, args) =>
        {
            _track.CapturePointer(args.Pointer);
            SeekTo(args.GetCurrentPoint(_track).Position.X);
        };
        _track.PointerMoved += (_, args) =>
        {
            if (args.Pointer.IsInContact) SeekTo(args.GetCurrentPoint(_track).Position.X);
        };
        root.Children.Add(_track);

        var bar = new Grid { ColumnSpacing = 18, Margin = new Thickness(0, 6, 0, 0) };
        Grid.SetRow(bar, 1);
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var now = new Button { Style = Metro.Resource("FlatButton"), HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left };
        var nowRow = new Grid { ColumnSpacing = 14 };
        nowRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nowRow.ColumnDefinitions.Add(new ColumnDefinition());
        nowRow.Children.Add(_art);
        var text = Metro.Column(0, _title, _detail);
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        nowRow.Children.Add(text);
        now.Content = nowRow;
        now.Click += (_, _) =>
        {
            Motion.PrepareConnected("now-playing-art", _art);
            open();
        };
        Motion.Tilt(now);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(now, "Open now playing");
        bar.Children.Add(now);

        _play = Metro.Circle("", "Play", App.Player.TogglePlay, 52);
        var transport = Metro.Row(14,
            Metro.Circle("", "Previous", App.Player.Previous),
            _play,
            Metro.Circle("", "Next", () => App.Player.Next()));
        transport.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(transport, 1);
        bar.Children.Add(transport);

        _shuffle = Metro.Circle("", "Shuffle", () => App.Player.SetShuffle(!App.Player.Shuffle), 38);
        _repeat = Metro.Circle("", "Repeat", App.Player.CycleRepeat, 38);
        var volume = new Slider { Minimum = 0, Maximum = 100, Width = 160, Value = App.Player.Volume * 100 };
        volume.ValueChanged += (_, args) => App.Player.Volume = args.NewValue / 100;
        var volumeButton = Metro.Circle("", "Volume", () => { }, 38);
        volumeButton.Flyout = new Flyout { Content = volume };
        var right = Metro.Row(10, _time, _shuffle, _repeat, volumeButton,
            Metro.Circle("", "Now playing", () => { Motion.PrepareConnected("now-playing-art", _art); open(); }, 38));
        _time.VerticalAlignment = VerticalAlignment.Center;
        _time.Margin = new Thickness(0, 0, 8, 0);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(right, 2);
        bar.Children.Add(right);
        bar.SizeChanged += (_, _) =>
        {
            // Narrow windows keep only the essentials.
            var narrow = bar.ActualWidth < 860;
            _time.Visibility = _shuffle.Visibility = _repeat.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            text.MaxWidth = Math.Max(120, bar.ActualWidth / 2 - 200);
        };
        root.Children.Add(bar);
        host.Children.Add(root);
        host.Visibility = Visibility.Collapsed;

        App.Player.Changed += Update;
        App.Player.DownloadChanged += _ => Update();
        _clock.Tick += (_, _) => Tick();
        _clock.Start();
        Update();
    }

    private void SeekTo(double x)
    {
        if (App.Player.Duration.TotalSeconds <= 0 || _track.ActualWidth <= 0) return;
        App.Player.Seek(App.Player.Duration * Math.Clamp(x / _track.ActualWidth, 0, 1));
        Tick();
    }

    private void Update()
    {
        var player = App.Player;
        var song = player.Current;
        if (song is null)
        {
            _host.Visibility = Visibility.Collapsed;
            return;
        }
        if (_host.Visibility == Visibility.Collapsed)
        {
            _host.Visibility = Visibility.Visible;
            Motion.Enter(_host, 0, 60, 0, 600);
        }
        if (_shownKey != song.Key)
        {
            _shownKey = song.Key;
            _art.Children.Clear();
            _art.Children.Add(Metro.Cover(Artwork.For(song), decode: 120));
            _title.Text = song.DisplayTitle;
            Motion.Enter(_title, 40, 0, 0, 500);
            Motion.Enter(_art, -30, 0, 0, 500);
        }
        _detail.Text = player.State == PlayerState.Waiting ? WaitingText(song) : $"{song.Artist}  ·  {song.Album}";
        Metro.SetGlyph(_play, player.State == PlayerState.Playing ? "" : "", player.State == PlayerState.Playing ? "Pause" : "Play");
        _shuffle.Style = Metro.Resource(player.Shuffle ? "RoundAccentButton" : "RoundButton");
        _repeat.Style = Metro.Resource(player.Repeat == RepeatMode.Off ? "RoundButton" : "RoundAccentButton");
        Metro.SetGlyph(_repeat, player.Repeat == RepeatMode.One ? "" : "",
            player.Repeat switch { RepeatMode.All => "Repeat all", RepeatMode.One => "Repeat one", _ => "Repeat off" });
        Tick();
    }

    internal static string WaitingText(Song song)
    {
        var job = song.TidalId is null ? null : App.Downloads.Get(song.TidalId);
        return job switch
        {
            { State: DownloadState.Downloading, Bytes: > 0 } => $"downloading · {Metro.Size(job.Bytes)}",
            { State: DownloadState.Downloading } => "downloading…",
            { State: DownloadState.Queued, Attempts: > 0 } => $"retrying download · {job.Error}",
            { State: DownloadState.Failed } => "download failed · " + job.Error,
            _ => "waiting to download…"
        };
    }

    private void Tick()
    {
        var player = App.Player;
        if (player.Current is null) return;
        var duration = player.Duration;
        var position = player.State == PlayerState.Waiting ? TimeSpan.Zero : player.Position;
        _fill.Width = duration.TotalSeconds > 0 ? _track.ActualWidth * Math.Clamp(position / duration, 0, 1) : 0;
        _time.Text = duration.TotalSeconds > 0 ? $"{Metro.Time(position)} / {Metro.Time(duration)}" : "";
    }
}
