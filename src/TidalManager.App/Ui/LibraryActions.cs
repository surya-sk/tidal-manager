using TidalManager.App.Services;
using TidalManager.Local;

namespace TidalManager.App.Ui;

// Removing music from the listening library, only when asked. Files go to the Recycle Bin (so a mistake
// can be undone), only files inside the library folder are touched, and the player is never touched.
internal static class LibraryActions
{
    public static Task<bool> DeleteSongAsync(Song song) =>
        Player.LocalFile(song) is { } path && App.Index.FindByPath(path) is { } track
            ? DeleteAsync([track], song.DisplayTitle)
            : Task.FromResult(false);

    public static Task<bool> DeleteAlbumAsync(LibraryAlbum album) => DeleteAsync(album.Tracks, album.Title);

    public static async Task<bool> DeleteAsync(IReadOnlyList<LibraryTrack> tracks, string name)
    {
        if (tracks.Count == 0) return false;
        var bytes = tracks.Sum(track => track.Size);
        var what = tracks.Count == 1 ? $"\"{name}\"" : $"\"{name}\" ({Metro.Count(tracks.Count, "song")})";
        if (!await Playlists.Confirm("delete from library?",
                $"{what} will be moved to the Recycle Bin, freeing {Metro.Size(bytes)}. Copies on your player aren't touched.",
                "delete")) return false;
        var root = Path.GetFullPath(App.DownloadSettings.Load().OutputFolder ?? App.Index.Root);
        var playing = App.Player.Current is { } current ? Player.LocalFile(current) : null;
        var failed = 0;
        await Task.Run(() =>
        {
            foreach (var track in tracks)
            {
                var path = Path.GetFullPath(track.Path);
                if (!Inside(root, path)) { failed++; continue; }
                if (string.Equals(path, playing, StringComparison.OrdinalIgnoreCase)) { failed++; continue; }
                try
                {
                    if (File.Exists(path)) Recycle(path);
                    // Lyrics saved beside the song go with it.
                    var lyrics = Path.ChangeExtension(path, ".lrc");
                    if (File.Exists(lyrics)) Recycle(lyrics);
                    App.Index.Remove(path);
                    RemoveEmptyFolder(Path.GetDirectoryName(path)!, root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { failed++; }
            }
        });
        Shell.Toast(failed == 0 ? $"Deleted {name} from your library" :
            $"Deleted {tracks.Count - failed} of {tracks.Count}. {failed} couldn't be removed (playing, or outside the library folder).");
        return failed < tracks.Count;
    }

    private static bool Inside(string root, string path) =>
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void Recycle(string path) =>
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

    // An album folder left with only its cover (and an empty artist folder above it) is removed too.
    private static void RemoveEmptyFolder(string folder, string root)
    {
        for (var current = folder; Inside(root, current); current = Path.GetDirectoryName(current)!)
        {
            if (!Directory.Exists(current)) continue;
            var files = Directory.GetFiles(current);
            if (Directory.GetDirectories(current).Length > 0) return;
            if (files.Any(file => !IsLeftover(file))) return;
            foreach (var file in files) Recycle(file);
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(current, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
    }

    private static bool IsLeftover(string file)
    {
        var name = Path.GetFileName(file).ToLowerInvariant();
        return name is "cover.jpg" or "cover.jpeg" or "cover.png" or "folder.jpg" or "desktop.ini" ||
               name.EndsWith(".lrc");
    }
}
