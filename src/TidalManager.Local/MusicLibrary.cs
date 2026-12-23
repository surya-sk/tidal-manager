namespace TidalManager.Local;

public sealed record Song(string Path, string Title, string Artist, string Album, uint Disc, uint Track)
{
    internal LocalTrackTags? Tags { get; init; }
}

public static class MusicLibrary
{
    public static Song?[] Resolve(string folder, PlaylistTrackReference[] tracks, CancellationToken token)
    {
        if (!Directory.Exists(folder)) return new Song?[tracks.Length];
        var byAlbum = Scan(folder, token).ToLookup(s => LocalCatalogMatcher.Normalize(s.Album));
        return tracks.Select(track =>
        {
            token.ThrowIfCancellationRequested();
            return byAlbum[LocalCatalogMatcher.Normalize(track.Album)].FirstOrDefault(song =>
                song.Tags is { } tags && LocalCatalogMatcher.Matches(track, tags));
        }).ToArray();
    }

    public static Song[] Scan(string folder, CancellationToken token)
    {
        var songs = new List<Song>();
        var options = new EnumerationOptions { RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System };
        foreach (var path in Directory.EnumerateFiles(folder, "*.flac", options))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var data = FlacTagReader.TryRead(path);
                var tags = data?.Tags;
                songs.Add(new(path, tags?.Title ?? Path.GetFileNameWithoutExtension(path),
                    tags?.PrimaryArtist ?? "", tags?.Album ?? "", data?.Disc ?? 0, data?.Track ?? 0) { Tags=tags });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return songs.OrderBy(s => s.Album).ThenBy(s => s.Disc).ThenBy(s => s.Track).ThenBy(s => s.Title).ToArray();
    }
}
