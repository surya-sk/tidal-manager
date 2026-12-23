namespace TidalManager.Tidal;

public sealed record BrowserAuthorization(
    string ClientId,
    Uri RedirectUri,
    Uri AuthorizationUri,
    string CodeVerifier,
    string State);

public sealed record TidalSession(
    string ClientId,
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAt,
    string? UserId);

public sealed record TidalTrack(string Id, string Title, string Artist, string Album,
    string? Version = null, IReadOnlyList<string>? Artists = null, Uri? AlbumArtwork = null,
    bool IsAvailable = true)
{
    // TIDAL's display title includes the version, e.g. "Song (Remastered)".
    public string DisplayTitle => string.IsNullOrWhiteSpace(Version) ? Title : $"{Title} ({Version})";
    public TimeSpan Duration { get; init; }
    public string? AlbumId { get; init; }
    public IReadOnlyList<string> ArtistIds { get; init; } = [];
    public int TrackNumber { get; init; }
    public int VolumeNumber { get; init; } = 1;
    public bool Explicit { get; init; }
    public IReadOnlyList<string> MediaTags { get; init; } = [];
    public string? Isrc { get; init; }
    // Up to 1280px, for full-screen views.
    public Uri? LargeArtwork { get; init; }
    // Set for playlist entries; identifies this occurrence when editing the playlist.
    public string? PlaylistItemId { get; init; }
}

public sealed record ArtistRef(string Id, string Name);

public sealed record TidalAlbum(string Id, string Title, IReadOnlyList<ArtistRef> Artists, Uri? Artwork, Uri? LargeArtwork)
{
    public string Artist => Artists.Count > 0 ? Artists[0].Name : "Unknown artist";
    public DateOnly? ReleaseDate { get; init; }
    public TimeSpan Duration { get; init; }
    public int TrackCount { get; init; }
    public int Volumes { get; init; } = 1;
    // ALBUM, EP or SINGLE.
    public string Type { get; init; } = "ALBUM";
    public string? Copyright { get; init; }
    public bool Explicit { get; init; }
    public IReadOnlyList<string> MediaTags { get; init; } = [];
    public bool IsAvailable { get; init; } = true;
}

public sealed record TidalArtist(string Id, string Name, Uri? Picture, Uri? LargePicture)
{
    public int Followers { get; init; }
}

public sealed record TidalPlaylist(string Id, string Name, Uri? Artwork, Uri? LargeArtwork)
{
    public string? Description { get; init; }
    public int TrackCount { get; init; }
    public TimeSpan Duration { get; init; }
    public bool IsMix { get; init; }
    public bool IsOwned { get; init; }
    public DateTimeOffset? Updated { get; init; }
}

public sealed record SearchResults(IReadOnlyList<TidalTrack> Tracks, IReadOnlyList<TidalAlbum> Albums,
    IReadOnlyList<TidalArtist> Artists, IReadOnlyList<TidalPlaylist> Playlists);

public enum FavoriteKind { Tracks, Albums, Artists, Playlists }

public sealed record TrackPage(IReadOnlyList<TidalTrack> Tracks, Uri? NextPage);

// A playlist or album. Artwork is a small image suitable for a tile.
public sealed record CollectionItem(string Id, string Title, string Subtitle, Uri? Artwork = null);

public sealed record CollectionItemPage(IReadOnlyList<CollectionItem> Items, Uri? NextPage);

public sealed class TidalAuthException(string message, string? errorCode = null) : Exception(message)
{
    public string? ErrorCode { get; } = errorCode;
}
