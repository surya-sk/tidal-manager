using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidalManager.App.Services;
using TidalManager.Tidal;

namespace TidalManager.App.Ui;

// A screen in the shell. Views are kept on the back stack and shown again as they were.
internal abstract class View : Grid
{
    private CancellationTokenSource _shown = new();

    protected View()
    {
        Loaded += (_, _) =>
        {
            _shown = new CancellationTokenSource();
            Shown(Shell.Forward);
        };
        Unloaded += (_, _) => _shown.Cancel();
    }

    // The top-level section this view belongs to: home, collection, search, downloads, device.
    public abstract string Section { get; }

    // Cancelled when the view leaves the screen.
    protected CancellationToken Token => _shown.Token;

    // Animates the view in; forward is false when returning with back.
    protected virtual void Shown(bool forward) { }

    protected Task Run(Func<Task> work) => Shell.Run(work, Token);

    // A "loading…" line, then the content or a retry.
    protected static StackPanel Spinner(string what = "loading") => Metro.Column(14,
        Metro.Text(what + "…", 26, Tone.Quiet), new ProgressBar { IsIndeterminate = true, Width = 240, HorizontalAlignment = HorizontalAlignment.Left });
}

// Static access to the window for views and services.
internal static class Shell
{
    public static MainWindow Window => App.CurrentWindow;
    public static bool Forward { get; set; } = true;

    public static void Open(View view) => Window.Open(view);
    public static void Root(View view) => Window.Root(view);
    public static void Back() => Window.Back();
    public static void Toast(string message) => Window.Toast(message);

    // Runs UI work, turning failures into a toast. Cancellation (leaving the view) is silent.
    public static async Task Run(Func<Task> work, CancellationToken token = default)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!token.IsCancellationRequested) { Toast(Describe(ex)); }
        catch (Exception) { }
    }

    public static string Describe(Exception ex) => ex switch
    {
        TidalAuthException auth => auth.Message,
        HttpRequestException http when http.Message.Contains("HTTP 401") => "TIDAL signed you out. Sign in again in settings.",
        HttpRequestException http when http.Message.Contains("HTTP 403") => "TIDAL didn't allow that for this app.",
        HttpRequestException { StatusCode: null } or TaskCanceledException => "Couldn't reach TIDAL. Your library still works offline.",
        _ => ex.Message
    };
}

// Playlists the user owns, and adding songs to them.
internal static class Playlists
{
    private static IReadOnlyList<TidalPlaylist>? _owned;

    public static async Task<IReadOnlyList<TidalPlaylist>> OwnedAsync()
    {
        if (_owned is not null) return _owned;
        var ids = await App.Favorites.IdsAsync(FavoriteKind.Playlists);
        return _owned = (await App.Catalog.GetPlaylistsByIdAsync(ids.Take(100).ToArray())).Where(playlist => playlist.IsOwned).ToArray();
    }

    public static void Forget() => _owned = null;

    public static async Task AddAsync(TidalPlaylist playlist, IReadOnlyList<Song> songs)
    {
        var ids = songs.Select(song => song.TidalId).OfType<string>().ToArray();
        if (ids.Length == 0) return;
        await App.Catalog.AddToPlaylistAsync(playlist.Id, ids);
        Shell.Toast(ids.Length == 1 ? $"Added to {playlist.Name}" : $"{ids.Length} songs added to {playlist.Name}");
    }

    public static async Task<TidalPlaylist?> CreateWithAsync(IReadOnlyList<Song> songs)
    {
        var name = await Ask("new playlist", "name", "");
        if (string.IsNullOrWhiteSpace(name)) return null;
        var playlist = await App.Catalog.CreatePlaylistAsync(name.Trim());
        Forget();
        App.Favorites.Reset();
        if (songs.Count > 0) await AddAsync(playlist, songs);
        else Shell.Toast($"Created {playlist.Name}");
        return playlist;
    }

    // A minimal Metro text prompt.
    public static async Task<string?> Ask(string title, string placeholder, string value)
    {
        var box = new TextBox { Text = value, PlaceholderText = placeholder, CornerRadius = new CornerRadius(0), FontSize = 20 };
        var dialog = new ContentDialog
        {
            Title = title, Content = box, PrimaryButtonText = "save", CloseButtonText = "cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = Shell.Window.Content.XamlRoot,
            RequestedTheme = ((FrameworkElement)Shell.Window.Content).ActualTheme
        };
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text : null;
    }

    public static async Task<bool> Confirm(string title, string message, string action)
    {
        var dialog = new ContentDialog
        {
            Title = title, Content = message, PrimaryButtonText = action, CloseButtonText = "cancel",
            XamlRoot = Shell.Window.Content.XamlRoot, RequestedTheme = ((FrameworkElement)Shell.Window.Content).ActualTheme
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
