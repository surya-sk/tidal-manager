namespace TidalManager.App.Ui;

// "Send to player": copies one album or playlist from the library to the player (downloading whatever
// isn't in the library yet). It only ever adds to the player; nothing is removed from the library.
internal static class PlayerSync
{
    private static readonly SyncEngine Engine = new();
    private static CancellationTokenSource? _running;

    public static bool IsRunning => _running is not null;

    public static async Task SendAsync(SyncItem item)
    {
        if (_running is not null)
        {
            Shell.Toast("Already sending music to your player. Wait for it to finish.");
            return;
        }
        var player = App.DownloadSettings.Load().PlayerFolder;
        if (string.IsNullOrWhiteSpace(player))
        {
            Shell.Toast("Choose your player or SD card in settings first.");
            Shell.Window.ShowSettings();
            return;
        }
        if (!Directory.Exists(player))
        {
            Shell.Toast($"Your player isn't connected ({player}).");
            return;
        }
        _running = new CancellationTokenSource();
        var last = DateTimeOffset.MinValue;
        var progress = new Progress<SyncUpdate>(update =>
        {
            // A toast per step would flicker; show progress every couple of seconds.
            if (DateTimeOffset.Now - last < TimeSpan.FromSeconds(2) && update.Fraction < 1) return;
            last = DateTimeOffset.Now;
            Shell.Toast($"{item.Title} → player: {update.Message} ({update.Fraction:P0})");
        });
        try
        {
            Shell.Toast($"Sending {item.Title} to your player…");
            var summary = await Engine.RunAsync([item], progress, _running.Token);
            Shell.Toast(summary);
        }
        catch (OperationCanceledException) { Shell.Toast("Sending to your player was cancelled."); }
        catch (Exception ex) { Shell.Toast($"Couldn't send {item.Title} to your player: {ex.Message}"); }
        finally
        {
            _running.Dispose();
            _running = null;
        }
    }
}
