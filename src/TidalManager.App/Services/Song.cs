using TidalManager.Local;
using TidalManager.Queue;
using TidalManager.Tidal;

namespace TidalManager.App.Services;

// A song as the player and the views see it: a TIDAL track (which may or may not be downloaded yet) or
// a file in the library that has no TIDAL id.
public sealed record Song
{
    public required string Title { get; init; }
    public required string Artist { get; init; }
    public required string Album { get; init; }
    public string? TidalId { get; init; }
    public string? Version { get; init; }
    public IReadOnlyList<string> Artists { get; init; } = [];
    public string? AlbumId { get; init; }
    public string? ArtistId { get; init; }
    public double Seconds { get; init; }
    public string? Artwork { get; init; }
    public string? LargeArtwork { get; init; }
    public string? LocalPath { get; init; }
    public int TrackNumber { get; init; }
    public int Disc { get; init; } = 1;
    public bool Explicit { get; init; }
    public string? Quality { get; init; }
    public bool Unavailable { get; init; }
    public string? PlaylistItemId { get; init; }

    public string Key => TidalId ?? LocalPath ?? $"{Artist}/{Album}/{Title}";
    public string DisplayTitle => string.IsNullOrWhiteSpace(Version) ? Title : $"{Title} ({Version})";
    public TimeSpan Duration => TimeSpan.FromSeconds(Seconds);

    public static Song From(TidalTrack track) => new()
    {
        Title = track.Title, Version = track.Version, Artist = track.Artist, Album = track.Album, TidalId = track.Id,
        Artists = track.Artists ?? [track.Artist], AlbumId = track.AlbumId, ArtistId = track.ArtistIds.FirstOrDefault(),
        Seconds = track.Duration.TotalSeconds, Artwork = track.AlbumArtwork?.ToString(),
        LargeArtwork = (track.LargeArtwork ?? track.AlbumArtwork)?.ToString(), TrackNumber = track.TrackNumber,
        Disc = track.VolumeNumber, Explicit = track.Explicit, Unavailable = !track.IsAvailable,
        Quality = track.MediaTags.Contains("HIRES_LOSSLESS") ? "HI-RES" : track.MediaTags.Contains("LOSSLESS") ? "LOSSLESS" : null,
        PlaylistItemId = track.PlaylistItemId
    };

    public static Song From(LibraryTrack track)
    {
        var cover = LibraryIndex.CoverIn(Path.GetDirectoryName(track.Path)!);
        return new()
        {
            Title = track.Title, Artist = track.Artist, Album = track.Album, TidalId = track.TidalId,
            Artists = track.Artists.Count > 0 ? track.Artists : [track.Artist], Seconds = track.Seconds,
            LocalPath = track.Path, Artwork = cover, LargeArtwork = cover, TrackNumber = (int)track.Track,
            Disc = (int)Math.Max(1, track.Disc)
        };
    }

    public DownloadRequest? ToDownload() => TidalId is null || Unavailable ? null :
        new(TidalId, Title, Artist, Album, Version, Artists, Artwork is { } art && art.StartsWith("https://") ? new Uri(art) : null, Seconds);

    public PlaylistTrackReference? Reference => TidalId is null ? null :
        new(TidalId, Title, Artist, Album, Version, Artists);
}
