using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TidalManager.App.Ui;
using TidalManager.App.Views;
using Windows.System;

namespace TidalManager.App;

public sealed partial class MainWindow : Window
{
    private readonly SyncEngine _engine = new();
    private readonly Stack<View> _history = new();
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4.5) };
    private CancellationTokenSource? _sync;
    private double _fraction;
    private View? _current;
    private Button _back = null!;
    private Button _downloadsTool = null!;
    private MiniPlayer _mini = null!;
    private NowPlayingView? _nowPlaying;

    public MainWindow()
    {
        InitializeComponent();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        RootGrid.ActualThemeChanged += (_, _) => UpdateTitleBarTheme();
        RootGrid.Loaded += (_, _) => UpdateTitleBarTheme();
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 560;
            presenter.PreferredMinimumHeight = 520;
            // Applied once the window is first shown too: Windows' default first-show placement wins otherwise.
            RestorePlacement(presenter);
            var placed = false;
            Activated += (_, _) =>
            {
                if (placed) return;
                placed = true;
                RestorePlacement(presenter);
            };
            AppWindow.Closing += (_, _) => SavePlacement(presenter);
        }
        SizeChanged += (_, _) => PlaceSettings();
        App.SyncSet.Changed += ShowReadyState;
        ShowReadyState();
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBorder.Visibility = Visibility.Collapsed; };
        Closed += (_, _) => App.Shutdown();
    }

    // Called once the app's services exist.
    internal void Start()
    {
        BuildTopBar();
        _mini = new MiniPlayer(MiniPlayer, ShowNowPlaying);
        App.Player.Notice += Toast;
        App.SessionChanged += () => { if (_current is HomeView) Root(new HomeView()); };
        App.Downloads.JobChanged += _ => DispatcherQueue.TryEnqueue(UpdateDownloadsTool);
        UpdateDownloadsTool();
        RootGrid.KeyDown += OnKey;
        AddAccelerator(VirtualKey.F, VirtualKeyModifiers.Control, () => Open(new SearchView()));
        AddAccelerator(VirtualKey.Right, VirtualKeyModifiers.Control, () => App.Player.Next());
        AddAccelerator(VirtualKey.Left, VirtualKeyModifiers.Control, App.Player.Previous);
        AddAccelerator(VirtualKey.P, VirtualKeyModifiers.Control, App.Player.TogglePlay);
        AddAccelerator(VirtualKey.Left, VirtualKeyModifiers.Menu, Back);
        Root(new HomeView());
        // The last session comes back paused, once the window is up.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try { App.Player.Restore(); }
            catch (Exception ex) { File.AppendAllText(Path.Combine(App.DataDirectory, "errors.log"), $"restore: {ex}{Environment.NewLine}"); }
        });
    }

    private void AddAccelerator(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) => { action(); args.Handled = true; };
        RootGrid.KeyboardAccelerators.Add(accelerator);
    }

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Escape or VirtualKey.GoBack)
        {
            if (_nowPlaying is not null) HideNowPlaying();
            else Back();
            args.Handled = true;
        }
        else if (args.Key == VirtualKey.Space && FocusManager.GetFocusedElement(Content.XamlRoot) is not (TextBox or PasswordBox or AutoSuggestBox))
        {
            App.Player.TogglePlay();
            args.Handled = true;
        }
    }

    // Jellyfin Metro's top row: back, the brand, and circular tools. Everything else is reached from the
    // panoramas themselves.
    private void BuildTopBar()
    {
        _back = Metro.Circle("", "Back", Back);
        _back.Visibility = Visibility.Collapsed;
        Brand.Children.Add(_back);
        var home = _homeButton = new Button { Style = Metro.Resource("FlatButton") };
        var mark = Metro.Row(12, new FontIcon { Glyph = "", FontSize = 20, Style = Metro.Resource("AccentGlyph") },
            Metro.Text("MUSIC", 16, Tone.Main, 170));
        ((FrameworkElement)mark.Children[1]).VerticalAlignment = VerticalAlignment.Center;
        home.Content = mark;
        home.Click += (_, _) => Root(new HomeView());
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(home, "Home");
        Brand.Children.Add(home);
        Tools.Children.Add(Metro.Circle("", "Search", () => Open(new SearchView())));
        _downloadsTool = Metro.Circle("", "Downloads", () => Open(new DownloadsView()));
        Tools.Children.Add(_downloadsTool);
        Tools.Children.Add(Metro.Circle("", "Settings", ShowSettings));
    }

    // Back to the start: the hub, with an empty back stack.
    internal void Root(View view)
    {
        _history.Clear();
        Show(view, forward: _current is not HomeView || view is not HomeView);
    }

    internal void Open(View view)
    {
        if (_current is not null) _history.Push(_current);
        Show(view, forward: true);
    }

    internal void Back()
    {
        if (_nowPlaying is not null) { HideNowPlaying(); return; }
        if (DeviceView.Visibility == Visibility.Visible && _current is not null)
        {
            Show(_current, forward: false);
            return;
        }
        if (_history.TryPop(out var previous)) Show(previous, forward: false);
    }

    private Button? _homeButton;

    private sealed record Placement(int X, int Y, int Width, int Height, bool Maximized);

    private static string PlacementPath => Path.Combine(App.DataDirectory, "window.json");

    // Opens where it was last closed; the first time, a comfortable window centred on the screen.
    private void RestorePlacement(OverlappedPresenter presenter)
    {
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        Placement? saved = null;
        try { if (File.Exists(PlacementPath)) saved = System.Text.Json.JsonSerializer.Deserialize<Placement>(File.ReadAllText(PlacementPath)); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { }
        var onScreen = saved is not null && saved.Width >= 400 && saved.Height >= 300 &&
            saved.X < area.X + area.Width - 100 && saved.Y < area.Y + area.Height - 100 &&
            saved.X + saved.Width > area.X + 100 && saved.Y >= area.Y - 20;
        if (onScreen)
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(saved!.X, saved.Y, saved.Width, saved.Height));
        else
        {
            var width = (int)(area.Width * 0.72);
            var height = (int)(area.Height * 0.78);
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        }
        if (saved?.Maximized == true) presenter.Maximize();
    }

    private void SavePlacement(OverlappedPresenter presenter)
    {
        try
        {
            var maximized = presenter.State == OverlappedPresenterState.Maximized;
            if (maximized || presenter.State == OverlappedPresenterState.Minimized)
            {
                // Keep the last normal size, so un-maximizing next time goes back to it.
                var previous = File.Exists(PlacementPath) ? System.Text.Json.JsonSerializer.Deserialize<Placement>(File.ReadAllText(PlacementPath)) : null;
                if (previous is not null)
                {
                    File.WriteAllText(PlacementPath, System.Text.Json.JsonSerializer.Serialize(previous with { Maximized = maximized }));
                    return;
                }
                if (!maximized) return;
            }
            var (position, size) = (AppWindow.Position, AppWindow.Size);
            File.WriteAllText(PlacementPath, System.Text.Json.JsonSerializer.Serialize(new Placement(position.X, position.Y, size.Width, size.Height, maximized)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
    }

    private void Show(View view, bool forward)
    {
        // Home carries its own giant "music" title; elsewhere the small mark leads back to it.
        if (_homeButton is not null) _homeButton.Visibility = view is HomeView ? Visibility.Collapsed : Visibility.Visible;
        DeviceView.Visibility = Visibility.Collapsed;
        Stage.Visibility = Visibility.Visible;
        var outgoing = Stage.Children.Count > 0 ? (UIElement)Stage.Children[0] : null;
        _current = view;
        _back.Visibility = _history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        void Swap()
        {
            if (_current != view) return;
            Shell.Forward = forward;
            Stage.Children.Clear();
            if (view.Parent is Panel parent) parent.Children.Remove(view);
            Stage.Children.Add(view);
            Motion.Enter(view, forward ? 320 : -260, 0, 0, 650);
        }
        if (outgoing is null || outgoing == view) Swap();
        else Motion.Exit(outgoing, forward ? -90 : 90, Swap, 150);
    }

    private void ShowDevice()
    {
        if (ContentFrame.Content is null) ContentFrame.Navigate(typeof(HubPage));
        Stage.Visibility = Visibility.Collapsed;
        DeviceView.Visibility = Visibility.Visible;
        _back.Visibility = Visibility.Visible;
        ShowReadyState();
        Motion.Enter(DeviceView, 320, 0, 0, 650);
    }

    internal void Toast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        Motion.Enter(ToastBorder, 0, 24, 0, 450);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void UpdateDownloadsTool()
    {
        var (active, queued, failed) = App.Downloads.Counts;
        var pending = active + queued;
        Metro.SetGlyph(_downloadsTool, failed > 0 && pending == 0 ? "" : "",
            pending > 0 ? $"Downloads: {pending} to go" : failed > 0 ? $"Downloads: {failed} failed" : "Downloads");
        _downloadsTool.Style = Metro.Resource(pending > 0 ? "RoundAccentButton" : "RoundButton");
    }

    internal void ShowNowPlaying()
    {
        if (_nowPlaying is not null || App.Player.Current is null) return;
        _nowPlaying = new NowPlayingView(HideNowPlaying);
        NowPlayingLayer.Children.Clear();
        NowPlayingLayer.Children.Add(_nowPlaying);
        NowPlayingLayer.Visibility = Visibility.Visible;
        TopBar.Visibility = Visibility.Collapsed;
        Motion.Enter(_nowPlaying, 0, 160, 0, 650);
    }

    internal void HideNowPlaying()
    {
        if (_nowPlaying is not { } view) return;
        _nowPlaying = null;
        Motion.Exit(view, 0, () =>
        {
            NowPlayingLayer.Children.Clear();
            NowPlayingLayer.Visibility = Visibility.Collapsed;
        }, 160);
        TopBar.Visibility = Visibility.Visible;
        Motion.Enter(TopBar, 0, -30, 60, 500);
    }

    private void UpdateTitleBarTheme()
    {
        var dark = RootGrid.ActualTheme == ElementTheme.Dark;
        var foreground = dark ? Colors.White : Colors.Black;
        AppWindow.TitleBar.ButtonForegroundColor = foreground;
        AppWindow.TitleBar.ButtonHoverForegroundColor = foreground;
        AppWindow.TitleBar.ButtonPressedForegroundColor = foreground;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = dark
            ? Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0x1A, 0, 0, 0);
    }

    // The original sync hub navigates within the device section.
    internal void Navigate(Type page, object? parameter = null) => ContentFrame.Navigate(page, parameter);

    internal void GoBack()
    {
        if (ContentFrame.CanGoBack) ContentFrame.GoBack();
    }

    internal void ShowSettings()
    {
        PlaceSettings();
        Settings.Refresh();
        SettingsPopup.IsOpen = true;
    }

    private void PlaceSettings()
    {
        if (RootGrid.XamlRoot is null) return;
        SettingsPopup.HorizontalOffset = RootGrid.ActualWidth - Settings.Width;
        Settings.Height = RootGrid.ActualHeight;
    }

    private void Settings_BackRequested(object? sender, EventArgs e) => SettingsPopup.IsOpen = false;

    private void SettingsPopup_Closed(object? sender, object e)
    {
        Settings.Save();
        ShowReadyState();
        _ = App.Index.RefreshAsync(App.DownloadSettings.Load().OutputFolder);
    }

    private async void Sync_Click(object sender, RoutedEventArgs e)
    {
        if (_sync is not null)
        {
            _sync.Cancel();
            return;
        }
        _sync = new CancellationTokenSource();
        var syncing = App.SyncSet.Items.ToArray();
        SyncButton.Content = "cancel";
        SyncButton.Tag = "";
        DetailText.Text = "";
        var progress = new Progress<SyncUpdate>(update =>
        {
            SetProgress(update.Fraction);
            StatusText.Text = update.Message;
        });
        try
        {
            var summary = await _engine.RunAsync(syncing, progress, _sync.Token);
            App.SyncSet.RemoveSynced(syncing);
            StatusText.Text = "Your player is up to date";
            DetailText.Text = summary;
            DetailText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["MetroDimTextBrush"];
        }
        catch (OperationCanceledException)
        {
            SetProgress(0);
            StatusText.Text = "Sync cancelled";
        }
        catch (Exception ex)
        {
            SetProgress(0);
            StatusText.Text = "Couldn't sync";
            DetailText.Text = ex.Message;
            DetailText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["MetroErrorBrush"];
        }
        finally
        {
            _sync.Dispose();
            _sync = null;
            SyncButton.Content = "sync";
            SyncButton.Tag = "";
        }
    }

    private void ShowReadyState()
    {
        if (_sync is not null) return;
        var items = App.SyncSet.Items;
        var playlists = items.Count(item => item.Kind == SyncKind.Playlist);
        var albums = items.Count - playlists;
        StatusText.Text = items.Count == 0
            ? "Tap playlists or albums to put them on your player"
            : $"{playlists} playlist{(playlists == 1 ? "" : "s")} and {albums} album{(albums == 1 ? "" : "s")} ready to sync";
        if (string.IsNullOrEmpty(DetailText.Text) || DetailText.Text.StartsWith("Player:", StringComparison.Ordinal))
        {
            var player = App.DownloadSettings.Load().PlayerFolder;
            DetailText.Text = string.IsNullOrWhiteSpace(player) ? "Player: not set — open settings"
                : Directory.Exists(player) ? $"Player: {player}" : $"Player: {player} (not connected)";
            DetailText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["MetroDimTextBrush"];
        }
    }

    private void SetProgress(double fraction)
    {
        _fraction = Math.Clamp(fraction, 0, 1);
        ProgressFill.Width = ProgressTrack.ActualWidth * _fraction;
    }

    private void ProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e) => SetProgress(_fraction);
}
