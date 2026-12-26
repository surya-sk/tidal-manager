using System.Text.Json;
using Microsoft.UI.Xaml;
using TidalManager.App.Services;
using TidalManager.Local;
using TidalManager.Queue;
using TidalManager.Tidal;

namespace TidalManager.App;

public partial class App : Application
{
    private Window? _window;
    internal static MainWindow CurrentWindow { get; private set; } = null!;
    internal static HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(30) };
    internal static BrowserAuthService Auth { get; private set; } = null!;
    internal static LibraryClient Library { get; private set; } = null!;
    internal static LibraryClient Catalog => Library;
    // TIDALMANAGER_DATA points a separate instance (tests, a second profile) at its own data folder.
    internal static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable("TIDALMANAGER_DATA") is { Length: > 0 } custom ? Path.GetFullPath(custom)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidalManager");
    internal static string SettingsPath { get; } = Path.Combine(DataDirectory, "settings.json");
    internal static string TiddlFolder { get; } = Path.Combine(DataDirectory, "tiddl");
    internal static DownloadSettingsStore DownloadSettings { get; } =
        new(Path.Combine(DataDirectory, "download-settings.json"), TiddlFolder);
    internal static SyncSetStore SyncSet { get; } = new(Path.Combine(DataDirectory, "sync-set.json"));

    // The permanent listening library, its download queue, the player and listening history.
    internal static LibraryIndex Index { get; } = new(Path.Combine(DataDirectory, "library.json"));
    internal static DownloadManager Downloads { get; private set; } = null!;
    internal static Player Player { get; private set; } = null!;
    internal static History History { get; } = new(Path.Combine(DataDirectory, "history.json"));
    internal static Favorites Favorites { get; } = new();

    // Raised after signing in or out so pages can reload.
    internal static event Action? SessionChanged;

    private static Task<bool>? _sessionRestore;

    public App()
    {
        UnhandledException += (_, args) =>
        {
            // Record it, and keep the music playing: a failed animation or view must not close the app.
            try
            {
                Directory.CreateDirectory(DataDirectory);
                File.AppendAllText(Path.Combine(DataDirectory, "errors.log"), $"{DateTimeOffset.Now:u}{Environment.NewLine}{args.Exception}{Environment.NewLine}{Environment.NewLine}");
            }
            catch (IOException) { }
            if (CurrentWindow is not null)
            {
                args.Handled = true;
                CurrentWindow.DispatcherQueue.TryEnqueue(() => CurrentWindow.Toast("Something went wrong: " + args.Exception.Message));
            }
        };
        InitializeComponent();
        Auth = new(Http, new ProtectedSessionStore(Path.Combine(DataDirectory, "session.dat")));
        Library = new(Http, Auth);
        AdoptExistingTiddlSignIn();
        Downloads = new(Path.Combine(DataDirectory, "downloads.json"), Path.Combine(DataDirectory, "staging"), Index,
            () => DownloadSettings.Load().OutputFolder, new TiddlFetcher(DownloadSettings.Load), Artwork.SaveCoverAsync);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        CurrentWindow = new MainWindow();
        _window = CurrentWindow;
        Player = new Player(CurrentWindow.DispatcherQueue, Path.Combine(DataDirectory, "session-player.json"));
        _window.Activate();
        CurrentWindow.Start();
        _ = Index.RefreshAsync(DownloadSettings.Load().OutputFolder);
    }

    internal static void Shutdown()
    {
        Player?.Dispose();
        Downloads?.Dispose();
    }

    // Restores the saved TIDAL session once, whichever page needs it first.
    internal static Task<bool> EnsureSessionAsync() => _sessionRestore ??= RestoreSessionAsync();

    internal static bool IsSignedIn => Auth.ClientId is not null;

    // Without a network or a TIDAL session the app shows only the library.
    internal static bool IsOffline =>
        !IsSignedIn || Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile()?
            .GetNetworkConnectivityLevel() != Windows.Networking.Connectivity.NetworkConnectivityLevel.InternetAccess;

    internal static void NotifySessionChanged()
    {
        _sessionRestore = Task.FromResult(IsSignedIn);
        Favorites.Reset();
        SessionChanged?.Invoke();
    }

    private static async Task<bool> RestoreSessionAsync()
    {
        try
        {
            var (clientId, _) = await LoadAccountSettingsAsync();
            return !string.IsNullOrWhiteSpace(clientId) && await Auth.RestoreAsync(clientId);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return false; }
    }

    internal static async Task<(string? ClientId, string? RedirectUri)> LoadAccountSettingsAsync()
    {
        if (!File.Exists(SettingsPath)) return (null, null);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(SettingsPath));
        var root = json.RootElement;
        return (root.TryGetProperty("clientId", out var id) ? id.GetString() : null,
            root.TryGetProperty("redirectUri", out var redirect) ? redirect.GetString() : null);
    }

    internal static async Task SaveAccountSettingsAsync(string clientId, string redirectUri)
    {
        Directory.CreateDirectory(DataDirectory);
        await File.WriteAllTextAsync(SettingsPath, JsonSerializer.Serialize(new { clientId, redirectUri }));
    }

    private static Task<bool>? _tiddlSignIn;

    // An explicit download (a song, album or playlist): gets tiddl's access first if needed, then queues
    // whatever isn't in the library yet.
    internal static async Task DownloadAsync(IEnumerable<DownloadRequest> requests, bool prioritizeFirst = false)
    {
        var missing = requests.Where(request => Index.FindById(request.TrackId) is null).ToArray();
        if (missing.Length == 0) { CurrentWindow.Toast("Already downloaded."); return; }
        if (!await EnsureTiddlAsync()) return;
        Downloads.Enqueue(missing, prioritizeFirst);
        CurrentWindow.Toast(missing.Length == 1 ? $"Downloading {missing[0].Title}" : $"Downloading {missing.Length} songs");
    }

    internal static bool TiddlReady => ExternalCliDownloadService.IsSignedIn(TiddlFolder);

    // tiddl, which does the downloading, needs its own one-time approval on TIDAL (it can't reuse the app's
    // sign-in). Started the first time music is needed: the browser opens TIDAL's approval page, and failed
    // downloads retry as soon as it's approved.
    internal static Task<bool> EnsureTiddlAsync() =>
        TiddlReady ? Task.FromResult(true) : _tiddlSignIn ??= TiddlSignInAsync();

    private static async Task<bool> TiddlSignInAsync()
    {
        try
        {
            CurrentWindow.Toast("Starting TIDAL download access…");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            await new ExternalCliDownloadService().SignInAsync(DownloadSettings.Load(), uri =>
            {
                CurrentWindow.DispatcherQueue.TryEnqueue(() =>
                    CurrentWindow.Toast("One-time step: approve download access in your browser, then music starts."));
                _ = Windows.System.Launcher.LaunchUriAsync(uri);
            }, null, timeout.Token);
            Downloads.RetryFailed();
            CurrentWindow.Toast("Download access approved.");
            return true;
        }
        catch (Exception ex)
        {
            CurrentWindow.Toast("Couldn't get download access: " + ex.Message);
            return false;
        }
        finally { _tiddlSignIn = null; }
    }

    // The app keeps tiddl's settings in its own folder. Someone who already ran "tiddl auth login"
    // keeps that sign-in: it is copied once (the original stays where it is).
    private static void AdoptExistingTiddlSignIn()
    {
        try
        {
            var mine = Path.Combine(TiddlFolder, "auth.json");
            var theirs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tiddl", "auth.json");
            if (File.Exists(mine) || !File.Exists(theirs)) return;
            Directory.CreateDirectory(TiddlFolder);
            File.Copy(theirs, mine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
