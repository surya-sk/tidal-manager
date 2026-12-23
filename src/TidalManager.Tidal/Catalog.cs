using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace TidalManager.Tidal;

// The TIDAL catalogue and the signed-in user's collection, through TIDAL's public API (v2).
// Only metadata and artwork come from here; audio is downloaded separately by tiddl.
public sealed partial class LibraryClient
{
    private const int LargeArtworkSize = 1280;
    private const int PageSize = 20;

    public async Task<SearchResults> SearchAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return new([], [], [], []);
        var country = await GetCountryCodeAsync(ct);
        var path = "searchResults?filter%5Bquery%5D=" + Uri.EscapeDataString(query.Trim()) +
                   "&explicitFilter=INCLUDE&include=tracks,albums,artists,playlists" + Country(country);
        using var json = await GetJsonAsync(new Uri(ApiBase, path), ct);
        List<string> Ids(string relationship) => DataItems(json.RootElement)
            .SelectMany(result => RelationshipIds(result, relationship)).Distinct().ToList();
        var tracks = GetTracksByIdAsync(Ids("tracks"), ct);
        var albums = GetAlbumsByIdAsync(Ids("albums"), ct);
        var artists = GetArtistsByIdAsync(Ids("artists"), ct);
        var playlists = GetPlaylistsByIdAsync(Ids("playlists"), ct);
        await Task.WhenAll(tracks, albums, artists, playlists);
        return new(tracks.Result.Where(track => track.IsAvailable).ToArray(), albums.Result, artists.Result, playlists.Result);
    }

    // ---- albums ----

    public async Task<TidalAlbum?> GetAlbumAsync(string id, CancellationToken ct = default) =>
        (await GetAlbumsByIdAsync([id], ct)).FirstOrDefault(album => album.IsAvailable);

    public async Task<IReadOnlyList<TidalTrack>> GetAlbumTrackListAsync(string albumId, CancellationToken ct = default)
    {
        var tracks = await GetAllTracksAsync(false, albumId, ct);
        return tracks.OrderBy(track => track.VolumeNumber).ThenBy(track => track.TrackNumber).ToArray();
    }

    public async Task<IReadOnlyList<TidalAlbum>> GetAlbumsByIdAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var country = await GetCountryCodeAsync(ct);
        var result = new List<TidalAlbum>();
        foreach (var chunk in ids.Chunk(PageSize))
        {
            using var json = await GetJsonAsync(new Uri(ApiBase, "albums?filter%5Bid%5D=" +
                Uri.EscapeDataString(string.Join(',', chunk)) + "&include=artists,coverArt" + Country(country)), ct);
            var included = IncludedResources(json.RootElement);
            var byId = DataItems(json.RootElement).Select(item => ParseAlbum(item, included))
                .ToDictionary(album => album.Id);
            result.AddRange(chunk.Select(id => byId.GetValueOrDefault(id)).OfType<TidalAlbum>());
        }
        return result;
    }

    // ---- artists ----

    public async Task<TidalArtist?> GetArtistAsync(string id, CancellationToken ct = default) =>
        (await GetArtistsByIdAsync([id], ct)).FirstOrDefault();

    public async Task<IReadOnlyList<TidalTrack>> GetArtistTopTracksAsync(string artistId, int count = 20,
        CancellationToken ct = default)
    {
        var country = await GetCountryCodeAsync(ct);
        var ids = await GetIdsAsync(new Uri(ApiBase, "artists/" + Uri.EscapeDataString(artistId) +
            "/relationships/tracks?collapseBy=FINGERPRINT" + Country(country)), "tracks", count, ct);
        return (await GetTracksByIdAsync(ids, ct)).Where(track => track.IsAvailable).ToArray();
    }

    public async Task<IReadOnlyList<TidalAlbum>> GetArtistAlbumsAsync(string artistId, int max = 60,
        CancellationToken ct = default)
    {
        var country = await GetCountryCodeAsync(ct);
        var ids = await GetIdsAsync(new Uri(ApiBase, "artists/" + Uri.EscapeDataString(artistId) +
            "/relationships/albums?" + Country(country).TrimStart('&')), "albums", max, ct);
        var albums = await GetAlbumsByIdAsync(ids, ct);
        // Newest first, and one entry per title and type (TIDAL lists clean and explicit editions separately).
        return albums.Where(album => album.IsAvailable)
            .GroupBy(album => (album.Title.ToUpperInvariant(), album.Type))
            .Select(group => group.OrderByDescending(album => album.Explicit).First())
            .OrderByDescending(album => album.ReleaseDate ?? DateOnly.MinValue).ToArray();
    }

    public async Task<IReadOnlyList<TidalArtist>> GetSimilarArtistsAsync(string artistId, int count = 12,
        CancellationToken ct = default)
    {
        var country = await GetCountryCodeAsync(ct);
        var ids = await GetIdsAsync(new Uri(ApiBase, "artists/" + Uri.EscapeDataString(artistId) +
            "/relationships/similarArtists?" + Country(country).TrimStart('&')), "artists", count, ct);
        return await GetArtistsByIdAsync(ids, ct);
    }

    public async Task<IReadOnlyList<TidalArtist>> GetArtistsByIdAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var country = await GetCountryCodeAsync(ct);
        var result = new List<TidalArtist>();
        foreach (var chunk in ids.Chunk(PageSize))
        {
            using var json = await GetJsonAsync(new Uri(ApiBase, "artists?filter%5Bid%5D=" +
                Uri.EscapeDataString(string.Join(',', chunk)) + "&include=profileArt" + Country(country)), ct);
            var included = IncludedResources(json.RootElement);
            var byId = new Dictionary<string, TidalArtist>();
            foreach (var item in DataItems(json.RootElement))
            {
                if (String(item, "id") is not { } id) continue;
                byId[id] = new(id, Attribute(item, "name") ?? "Unknown artist",
                    Artwork(item, included, 320, "profileArt"), Artwork(item, included, LargeArtworkSize, "profileArt"))
                {
                    Followers = Count(item, "numberOfFollowers") ?? 0
                };
            }
            result.AddRange(chunk.Select(id => byId.GetValueOrDefault(id)).OfType<TidalArtist>());
        }
        return result;
    }

    // ---- tracks ----

    public async Task<IReadOnlyList<TidalTrack>> GetTracksByIdAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var result = new List<TidalTrack>();
        foreach (var chunk in ids.Chunk(PageSize)) result.AddRange(await GetTracksAsync(chunk, ct));
        return result;
    }

    // Tracks TIDAL considers similar; used for radio and "for you" on the home screen.
    public async Task<IReadOnlyList<TidalTrack>> GetSimilarTracksAsync(string trackId, int count = 20,
        CancellationToken ct = default)
    {
        var country = await GetCountryCodeAsync(ct);
        var ids = await GetIdsAsync(new Uri(ApiBase, "tracks/" + Uri.EscapeDataString(trackId) +
            "/relationships/similarTracks?" + Country(country).TrimStart('&')), "tracks", count, ct);
        return (await GetTracksByIdAsync(ids, ct)).Where(track => track.IsAvailable).ToArray();
    }

    // ---- playlists ----

    public async Task<TidalPlaylist?> GetPlaylistAsync(string id, CancellationToken ct = default) =>
        (await GetPlaylistsByIdAsync([id], ct)).FirstOrDefault();

    public async Task<IReadOnlyList<TidalPlaylist>> GetPlaylistsByIdAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var country = await GetCountryCodeAsync(ct);
        var result = new List<TidalPlaylist>();
        foreach (var chunk in ids.Chunk(PageSize))
        {
            using var json = await GetJsonAsync(new Uri(ApiBase, "playlists?filter%5Bid%5D=" +
                Uri.EscapeDataString(string.Join(',', chunk)) + "&include=coverArt,owners" + Country(country)), ct);
            var included = IncludedResources(json.RootElement);
            var byId = new Dictionary<string, TidalPlaylist>();
            foreach (var item in DataItems(json.RootElement))
            {
                if (String(item, "id") is not { } id) continue;
                byId[id] = new(id, Attribute(item, "name") ?? "Playlist",
                    Artwork(item, included, 320), Artwork(item, included, LargeArtworkSize))
                {
                    Description = Attribute(item, "description"),
                    TrackCount = Count(item, "numberOfItems") ?? 0,
                    Duration = IsoDuration(Attribute(item, "duration")),
                    IsMix = Attribute(item, "playlistType") == "MIX",
                    IsOwned = auth.UserId is { } user && RelationshipIds(item, "owners").Contains(user),
                    Updated = DateTimeOffset.TryParse(Attribute(item, "lastModifiedAt"), out var updated) ? updated : null
                };
            }
            result.AddRange(chunk.Select(id => byId.GetValueOrDefault(id)).OfType<TidalPlaylist>());
        }
        return result;
    }

    // Playlist tracks in order, each with the item id needed to remove or move it.
    public async Task<IReadOnlyList<TidalTrack>> GetPlaylistItemsAsync(string playlistId, CancellationToken ct = default)
    {
        var country = await GetCountryCodeAsync(ct);
        var entries = new List<(string Id, string? ItemId)>();
        Uri? next = new(ApiBase, "playlists/" + Uri.EscapeDataString(playlistId) + "/relationships/items?" +
            Country(country).TrimStart('&'));
        var seen = new HashSet<Uri>();
        while (next is not null && seen.Add(next))
        {
            using var json = await GetJsonAsync(next, ct);
            foreach (var item in DataItems(json.RootElement).Where(item => String(item, "type") == "tracks"))
                if (String(item, "id") is { } id)
                    entries.Add((id, item.TryGetProperty("meta", out var meta) ? String(meta, "itemId") : null));
            next = json.RootElement.TryGetProperty("links", out var links) ? Link(links, "next", next) : null;
        }
        var tracks = (await GetTracksByIdAsync(entries.Select(entry => entry.Id).Distinct().ToArray(), ct))
            .ToDictionary(track => track.Id);
        return entries.Select(entry => tracks.TryGetValue(entry.Id, out var track)
                ? track with { PlaylistItemId = entry.ItemId }
                : new TidalTrack(entry.Id, "Unavailable track", "Not available in catalog", "TIDAL ID " + entry.Id,
                    IsAvailable: false) { PlaylistItemId = entry.ItemId })
            .ToArray();
    }

    public async Task<TidalPlaylist> CreatePlaylistAsync(string name, string? description = null, CancellationToken ct = default)
    {
        var body = new { data = new { type = "playlists",
            attributes = new { name, description = description ?? "", accessType = "UNLISTED" } } };
        using var json = await SendJsonAsync(HttpMethod.Post, new Uri(ApiBase, "playlists"), body, ct);
        var id = json?.RootElement.TryGetProperty("data", out var data) == true ? String(data, "id") : null;
        if (id is null) throw new HttpRequestException("TIDAL did not return the new playlist.");
        return await GetPlaylistAsync(id, ct) ?? new TidalPlaylist(id, name, null, null) { IsOwned = true };
    }

    public async Task RenamePlaylistAsync(string playlistId, string name, string? description, CancellationToken ct = default)
    {
        var body = new { data = new { id = playlistId, type = "playlists",
            attributes = new { name, description = description ?? "" } } };
        using var _ = await SendJsonAsync(HttpMethod.Patch, PlaylistUri(playlistId, ""), body, ct);
    }

    public async Task DeletePlaylistAsync(string playlistId, CancellationToken ct = default)
    {
        using var _ = await SendJsonAsync(HttpMethod.Delete, PlaylistUri(playlistId, ""), null, ct);
    }

    public async Task AddToPlaylistAsync(string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct = default)
    {
        foreach (var chunk in trackIds.Chunk(50))
        {
            var body = new { data = chunk.Select(id => new { id, type = "tracks" }).ToArray() };
            using var _ = await SendJsonAsync(HttpMethod.Post, PlaylistUri(playlistId, "/relationships/items"), body, ct);
        }
    }

    public async Task RemoveFromPlaylistAsync(string playlistId, IReadOnlyList<TidalTrack> entries, CancellationToken ct = default)
    {
        foreach (var chunk in entries.Where(entry => entry.PlaylistItemId is not null).Chunk(50))
        {
            var body = new { data = chunk.Select(entry => new { id = entry.Id, type = "tracks",
                meta = new { itemId = entry.PlaylistItemId } }).ToArray() };
            using var _ = await SendJsonAsync(HttpMethod.Delete, PlaylistUri(playlistId, "/relationships/items"), body, ct);
        }
    }

    // Moves one entry so it sits before another (or to the end when before is null).
    public async Task MovePlaylistItemAsync(string playlistId, TidalTrack entry, TidalTrack? before, CancellationToken ct = default)
    {
        if (entry.PlaylistItemId is null) throw new InvalidOperationException("This playlist entry cannot be moved.");
        object meta = before?.PlaylistItemId is { } target
            ? new { mode = "INCREMENTAL", positionBefore = target }
            : new { mode = "INCREMENTAL" };
        var body = new { data = new[] { new { id = entry.Id, type = "tracks", meta = new { itemId = entry.PlaylistItemId } } }, meta };
        using var _ = await SendJsonAsync(HttpMethod.Patch, PlaylistUri(playlistId, "/relationships/items"), body, ct);
    }

    private static Uri PlaylistUri(string id, string suffix) =>
        new(ApiBase, "playlists/" + Uri.EscapeDataString(id) + suffix);

    // ---- favourites ----

    public async Task<IReadOnlyList<string>> GetFavoriteIdsAsync(FavoriteKind kind, int max = 2000,
        CancellationToken ct = default)
    {
        var (collection, type) = Collection(kind);
        return await GetIdsAsync(new Uri(ApiBase, collection + "/me/relationships/items"), type, max, ct);
    }

    public async Task SetFavoriteAsync(FavoriteKind kind, string id, bool favorite, CancellationToken ct = default)
    {
        var (collection, type) = Collection(kind);
        var body = new { data = new[] { new { id, type } } };
        using var _ = await SendJsonAsync(favorite ? HttpMethod.Post : HttpMethod.Delete,
            new Uri(ApiBase, collection + "/me/relationships/items"), body, ct);
    }

    private static (string Collection, string Type) Collection(FavoriteKind kind) => kind switch
    {
        FavoriteKind.Tracks => ("userCollectionTracks", "tracks"),
        FavoriteKind.Albums => ("userCollectionAlbums", "albums"),
        FavoriteKind.Artists => ("userCollectionArtists", "artists"),
        _ => ("userCollectionPlaylists", "playlists")
    };

    // ---- plumbing ----

    private async Task<List<string>> GetIdsAsync(Uri first, string type, int max, CancellationToken ct)
    {
        var ids = new List<string>();
        var seen = new HashSet<Uri>();
        Uri? next = first;
        while (next is not null && ids.Count < max && seen.Add(next))
        {
            var (page, following) = await GetRelationshipIdsAsync(next, type, ct);
            ids.AddRange(page);
            next = following;
        }
        return ids.Distinct().Take(max).ToList();
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CancellationToken ct)
    {
        using var response = await SendAsync(uri, ct);
        await EnsureSuccessAsync(response, ct);
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    private async Task<JsonDocument?> SendJsonAsync(HttpMethod method, Uri uri, object? body, CancellationToken ct)
    {
        var country = await GetCountryCodeAsync(ct);
        var target = country is null ? uri : new Uri(uri + (uri.Query.Length == 0 ? "?" : "&") + "countryCode=" + country);
        // One key for every retry of this change, so TIDAL applies it at most once.
        var idempotencyKey = Guid.NewGuid().ToString();
        using var response = await SendThrottledAsync(async () =>
        {
            var token = await auth.GetAccessTokenAsync(ct);
            var request = new HttpRequestMessage(method, target);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/vnd.api+json");
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            if (body is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.api+json");
            }
            return request;
        }, HttpCompletionOption.ResponseContentRead, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized && !auth.CanEdit)
            throw new TidalAuthException("Sign in again in settings to allow editing your TIDAL collection.", "insufficient_scope");
        await EnsureSuccessAsync(response, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
    }

    private static string Country(string? country) =>
        country is null ? "" : "&countryCode=" + Uri.EscapeDataString(country);

    private TidalAlbum ParseAlbum(JsonElement item, Dictionary<(string Type, string Id), JsonElement> included)
    {
        var artists = Related(item, "artists", included)
            .Select(artist => new ArtistRef(String(artist, "id") ?? "", Attribute(artist, "name") ?? "Unknown artist"))
            .ToArray();
        var copyright = item.TryGetProperty("attributes", out var attributes) &&
                        attributes.TryGetProperty("copyright", out var c)
            ? c.ValueKind == JsonValueKind.Object ? String(c, "text") : c.ValueKind == JsonValueKind.String ? c.GetString() : null
            : null;
        return new(String(item, "id")!, Attribute(item, "title") ?? "Unknown album", artists,
            Artwork(item, included, 320), Artwork(item, included, LargeArtworkSize))
        {
            ReleaseDate = DateOnly.TryParse(Attribute(item, "releaseDate"), out var date) ? date : null,
            Duration = IsoDuration(Attribute(item, "duration")),
            TrackCount = Count(item, "numberOfItems") ?? 0,
            Volumes = Count(item, "numberOfVolumes") ?? 1,
            Type = Attribute(item, "type") ?? Attribute(item, "albumType") ?? "ALBUM",
            Copyright = copyright,
            Explicit = Bool(item, "explicit"),
            MediaTags = Strings(item, "mediaTags"),
            IsAvailable = Attribute(item, "availability") is not { } availability || availability.Contains("STREAM")
        };
    }

    private static IReadOnlyList<string> RelationshipIds(JsonElement resource, string relationship) =>
        resource.TryGetProperty("relationships", out var relationships) &&
        relationships.TryGetProperty(relationship, out var relation) &&
        relation.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().Select(item => String(item, "id")).OfType<string>().ToArray()
            : [];

    private static JsonElement RelationshipMeta(JsonElement resource, string relationship) =>
        resource.TryGetProperty("relationships", out var relationships) &&
        relationships.TryGetProperty(relationship, out var relation) &&
        relation.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array &&
        data.GetArrayLength() > 0 && data[0].TryGetProperty("meta", out var meta)
            ? meta : default;

    private static int? MetaNumber(JsonElement meta, string name) =>
        meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty(name, out var value) &&
        value.TryGetInt32(out var number) ? number : null;

    private static TimeSpan IsoDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TimeSpan.Zero;
        try { return XmlConvert.ToTimeSpan(value); }
        catch (FormatException) { return TimeSpan.Zero; }
    }

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty("attributes", out var attributes) && attributes.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<string> Strings(JsonElement element, string name) =>
        element.TryGetProperty("attributes", out var attributes) && attributes.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(item => item.GetString()).OfType<string>().ToArray()
            : [];
}
