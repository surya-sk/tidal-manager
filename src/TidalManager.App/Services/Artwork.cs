using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TidalManager.Local;

namespace TidalManager.App.Services;

// Album art: TIDAL's images online, cover.jpg beside downloaded albums offline.
internal static class Artwork
{
    private static readonly Dictionary<(string, int), WeakReference<BitmapImage>> Cache = [];

    public static ImageSource? Image(string? source, int decodeWidth = 0)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri)) return null;
        if (uri.IsFile && !File.Exists(uri.LocalPath)) return null;
        var key = (source, decodeWidth);
        if (Cache.TryGetValue(key, out var weak) && weak.TryGetTarget(out var cached)) return cached;
        var image = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
        if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth;
        image.UriSource = uri;
        Cache[key] = new(image);
        return image;
    }

    // The best picture for a song: the album's TIDAL art, or the cover saved beside the file.
    public static string? For(Song song, bool large = false)
    {
        var online = large ? song.LargeArtwork ?? song.Artwork : song.Artwork;
        if (!App.IsOffline && online is not null) return online;
        var path = song.LocalPath ?? Player.LocalFile(song);
        var cover = path is null ? null : LibraryIndex.CoverIn(Path.GetDirectoryName(path)!);
        return cover ?? online;
    }

    // The cover for Windows' media controls, as bytes in memory: a cover file beside the song, the picture
    // embedded in it, or TIDAL's image. (Windows often can't load a file:// or https thumbnail itself.)
    public static async Task<Windows.Storage.Streams.IRandomAccessStream?> ThumbnailStreamAsync(Song song, string path)
    {
        byte[]? bytes = null;
        try
        {
            if (LibraryIndex.CoverIn(Path.GetDirectoryName(path)!) is { } cover) bytes = await File.ReadAllBytesAsync(cover);
            else
            {
                bytes = await Task.Run(() =>
                {
                    using var file = TagLib.File.Create(path);
                    return file.Tag.Pictures.FirstOrDefault()?.Data?.Data;
                });
                if (bytes is null && (song.LargeArtwork ?? song.Artwork) is { } online &&
                    Uri.TryCreate(online, UriKind.Absolute, out var uri) && uri.Scheme == "https")
                    bytes = await App.Http.GetByteArrayAsync(uri);
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException
                                       or TagLib.CorruptFileException or TagLib.UnsupportedFormatException) { }
        if (bytes is not { Length: > 0 }) return null;
        var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new Windows.Storage.Streams.DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        return stream;
    }

    public static Uri? ThumbnailFor(Song song, string path)
    {
        var cover = LibraryIndex.CoverIn(Path.GetDirectoryName(path)!);
        if (cover is not null) return new Uri(cover);
        return song.Artwork is { } art && Uri.TryCreate(art, UriKind.Absolute, out var uri) ? uri : null;
    }

    // Saves the album's TIDAL cover as cover.jpg beside a download, for offline browsing.
    public static async Task SaveCoverAsync(Uri artwork, string folder, CancellationToken ct)
    {
        if (artwork.Scheme != "https" || !artwork.Host.EndsWith("tidal.com", StringComparison.OrdinalIgnoreCase)) return;
        // Ask for TIDAL's 1280px rendition when the queue only knows a smaller one.
        var large = new Uri(System.Text.RegularExpressions.Regex.Replace(artwork.ToString(), @"/\d+x\d+\.jpg$", "/1280x1280.jpg"));
        byte[] bytes;
        try { bytes = await App.Http.GetByteArrayAsync(large, ct); }
        catch (HttpRequestException) { bytes = await App.Http.GetByteArrayAsync(artwork, ct); }
        var path = Path.Combine(folder, "cover.jpg");
        if (File.Exists(path)) return;
        var temporary = path + ".tmp";
        await File.WriteAllBytesAsync(temporary, bytes, ct);
        File.Move(temporary, path, false);
    }
}
