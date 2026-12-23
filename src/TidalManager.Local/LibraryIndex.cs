using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidalManager.Local;

// One audio file in the listening library.
public sealed record LibraryTrack
{
    public required string Path { get; init; }
    public required string Title { get; init; }
    public required string Artist { get; init; }
    public IReadOnlyList<string> Artists { get; init; } = [];
    public required string Album { get; init; }
    public required string AlbumArtist { get; init; }
    public uint Disc { get; init; }
    public uint Track { get; init; }
    public double Seconds { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public DateTimeOffset Added { get; init; }
    public string? TidalId { get; init; }
    public string? Isrc { get; init; }
    public string? Year { get; init; }
    // "FLAC 24-bit 96 kHz", "AAC" …
    public string Format { get; init; } = "";

    public TimeSpan Duration => TimeSpan.FromSeconds(Seconds);
    public string AlbumKey => LocalCatalogMatcher.Normalize(AlbumArtist) + "\u001f" + LocalCatalogMatcher.Normalize(Album);
}

public sealed record LibraryAlbum(string Key, string Title, string Artist, string Folder, string? Cover,
    IReadOnlyList<LibraryTrack> Tracks)
{
    public DateTimeOffset Added => Tracks.Max(track => track.Added);
    public TimeSpan Duration => TimeSpan.FromSeconds(Tracks.Sum(track => track.Seconds));
}

public sealed record LibraryScanProgress(int Done, int Total, string Message);

// The permanent, indexed listening library: every FLAC/M4A under the library folder, read once and
// remembered by size and modification time. Tracks downloaded by this app carry their TIDAL ID in the
// file name ("… [12345].flac"); older files are matched by tags and the ID is remembered.
public sealed partial class LibraryIndex(string indexPath)
{
    private static readonly string[] Extensions = [".flac", ".m4a"];
    private static readonly string[] CoverNames = ["cover.jpg", "folder.jpg", "cover.png", "folder.png", "cover.jpeg", "folder.jpeg"];
    private readonly Lock _gate = new();
    private Dictionary<string, LibraryTrack> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _ids = new(StringComparer.Ordinal); // TIDAL id → path
    private string _root = "";
    private bool _loaded;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public event Action? Changed;

    public string Root { get { lock (_gate) return _root; } }

    public IReadOnlyList<LibraryTrack> Tracks
    {
        get
        {
            EnsureLoaded();
            lock (_gate) return _byPath.Values.ToArray();
        }
    }

    public int Count { get { EnsureLoaded(); lock (_gate) return _byPath.Count; } }

    public long TotalBytes { get { EnsureLoaded(); lock (_gate) return _byPath.Values.Sum(track => track.Size); } }

    [GeneratedRegex(@"\[(\d+)\]$")]
    private static partial Regex IdInName();

    public static string? IdFromFileName(string path) =>
        IdInName().Match(System.IO.Path.GetFileNameWithoutExtension(path)) is { Success: true } match
            ? match.Groups[1].Value : null;

    public static bool IsAudio(string path) =>
        Extensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // Finds the local file for a TIDAL track: by ID first, then by tags. A tag match is remembered.
    public LibraryTrack? Find(PlaylistTrackReference track)
    {
        EnsureLoaded();
        lock (_gate)
        {
            if (_ids.TryGetValue(track.Id, out var path) && _byPath.TryGetValue(path, out var known) && File.Exists(known.Path))
                return known;
            var key = LocalCatalogMatcher.Normalize(track.Album);
            var match = _byPath.Values.FirstOrDefault(candidate =>
                (candidate.TidalId is null || candidate.TidalId == track.Id) &&
                LocalCatalogMatcher.Normalize(candidate.Album) == key &&
                LocalCatalogMatcher.Matches(track, Tags(candidate)));
            if (match is null || !File.Exists(match.Path)) return null;
            _ids[track.Id] = match.Path;
            if (match.TidalId is null) _byPath[match.Path] = match = match with { TidalId = track.Id };
            SaveLocked();
            return match;
        }
    }

    public LibraryTrack? FindById(string tidalId)
    {
        EnsureLoaded();
        lock (_gate)
            return _ids.TryGetValue(tidalId, out var path) && _byPath.TryGetValue(path, out var track) && File.Exists(track.Path)
                ? track : null;
    }

    public LibraryTrack? FindByPath(string path)
    {
        EnsureLoaded();
        lock (_gate) return _byPath.GetValueOrDefault(System.IO.Path.GetFullPath(path));
    }

    public IReadOnlyList<LibraryAlbum> Albums()
    {
        var tracks = Tracks;
        return tracks.GroupBy(track => track.AlbumKey)
            .Select(group =>
            {
                var ordered = group.OrderBy(track => track.Disc).ThenBy(track => track.Track)
                    .ThenBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
                var folder = System.IO.Path.GetDirectoryName(ordered[0].Path)!;
                return new LibraryAlbum(group.Key, ordered[0].Album, ordered[0].AlbumArtist, folder, CoverIn(folder), ordered);
            })
            .OrderByDescending(album => album.Added).ToArray();
    }

    public static string? CoverIn(string folder) =>
        CoverNames.Select(name => System.IO.Path.Combine(folder, name)).FirstOrDefault(File.Exists);

    // Adds or refreshes one file, e.g. right after a download.
    public LibraryTrack? Add(string path, string? tidalId = null)
    {
        EnsureLoaded();
        var full = System.IO.Path.GetFullPath(path);
        var track = Read(full, tidalId, DateTimeOffset.Now);
        if (track is null) return null;
        lock (_gate)
        {
            if (_byPath.TryGetValue(full, out var existing)) track = track with { Added = existing.Added };
            _byPath[full] = track;
            if (track.TidalId is not null) _ids[track.TidalId] = full;
            SaveLocked();
        }
        Changed?.Invoke();
        return track;
    }

    public void Remove(string path)
    {
        EnsureLoaded();
        lock (_gate)
        {
            if (!_byPath.Remove(System.IO.Path.GetFullPath(path), out var track)) return;
            if (track.TidalId is not null) _ids.Remove(track.TidalId);
            SaveLocked();
        }
        Changed?.Invoke();
    }

    // Brings the index up to date with the folder. Unchanged files are not read again.
    public async Task RefreshAsync(string root, IProgress<LibraryScanProgress>? progress = null, CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        try { await Task.Run(() => Scan(root, progress, ct), ct); }
        finally { _scanGate.Release(); }
        Changed?.Invoke();
    }

    private void Scan(string root, IProgress<LibraryScanProgress>? progress, CancellationToken ct)
    {
        EnsureLoaded();
        root = string.IsNullOrWhiteSpace(root) ? "" : System.IO.Path.GetFullPath(root);
        Dictionary<string, LibraryTrack> previous;
        lock (_gate)
        {
            previous = new(_byPath, StringComparer.OrdinalIgnoreCase);
            if (!string.Equals(_root, root, StringComparison.OrdinalIgnoreCase)) previous.Clear();
        }
        var files = new List<string>();
        if (root.Length > 0 && Directory.Exists(root))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System };
            files.AddRange(Directory.EnumerateFiles(root, "*", options).Where(IsAudio));
        }
        var next = new Dictionary<string, LibraryTrack>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var path = files[index];
            try
            {
                var info = new FileInfo(path);
                if (previous.TryGetValue(path, out var known) && known.Size == info.Length &&
                    known.Modified == info.LastWriteTimeUtc)
                {
                    next[path] = known;
                    continue;
                }
                if (index % 25 == 0) progress?.Report(new(index, files.Count, $"Reading {info.Name}"));
                if (Read(path, null, info.CreationTime) is { } track) next[path] = track;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        lock (_gate)
        {
            _root = root;
            _byPath = next;
            _ids = _ids.Where(pair => next.ContainsKey(pair.Value)).ToDictionary(StringComparer.Ordinal);
            foreach (var track in next.Values.Where(track => track.TidalId is not null)) _ids[track.TidalId!] = track.Path;
            SaveLocked();
        }
        progress?.Report(new(files.Count, files.Count, $"{files.Count} songs"));
    }

    private static LibraryTrack? Read(string path, string? tidalId, DateTimeOffset added)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            tidalId ??= IdFromFileName(path);
            var name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase))
            {
                var data = FlacTagReader.TryRead(path);
                if (data is null) return null;
                var tags = data.Tags;
                return new LibraryTrack
                {
                    Path = path, Title = tags?.Title ?? CleanName(name), Artist = tags?.PrimaryArtist ?? "Unknown artist",
                    Artists = tags?.Artists ?? [], Album = tags?.Album ?? "Unknown album",
                    AlbumArtist = tags?.AlbumArtist ?? tags?.PrimaryArtist ?? "Unknown artist",
                    Disc = data.Disc, Track = data.Track, Seconds = data.Duration.TotalSeconds, Size = info.Length,
                    Modified = info.LastWriteTimeUtc, Added = added, TidalId = tidalId, Isrc = data.Isrc,
                    Year = data.Date is { Length: >= 4 } date ? date[..4] : null,
                    Format = data.SampleRate > 0
                        ? $"FLAC {data.BitsPerSample}-bit {data.SampleRate / 1000.0:0.#} kHz" : "FLAC"
                };
            }
            using var file = TagLib.File.Create(path);
            var tag = file.Tag;
            var performers = tag.Performers.Where(value => !string.IsNullOrWhiteSpace(value))
                .SelectMany(value => value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToArray();
            var albumArtist = tag.AlbumArtists.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            return new LibraryTrack
            {
                Path = path, Title = string.IsNullOrWhiteSpace(tag.Title) ? CleanName(name) : tag.Title,
                Artist = performers.FirstOrDefault() ?? albumArtist ?? "Unknown artist", Artists = performers,
                Album = string.IsNullOrWhiteSpace(tag.Album) ? "Unknown album" : tag.Album,
                AlbumArtist = albumArtist ?? performers.FirstOrDefault() ?? "Unknown artist",
                Disc = tag.Disc, Track = tag.Track, Seconds = file.Properties.Duration.TotalSeconds, Size = info.Length,
                Modified = info.LastWriteTimeUtc, Added = added, TidalId = tidalId, Isrc = tag.ISRC,
                Year = tag.Year > 0 ? tag.Year.ToString() : null,
                Format = file.Properties.AudioBitrate > 0 ? $"AAC {file.Properties.AudioBitrate} kbps" : "AAC"
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            return null;
        }
    }

    private static string CleanName(string name) => IdInName().Replace(name, "").Trim();

    private static LocalTrackTags Tags(LibraryTrack track) =>
        new(track.Title, track.Album, track.Artist, track.AlbumArtist,
            track.Artists.Count > 0 ? track.Artists : [track.Artist]);

    private sealed record Stored(string Root, List<LibraryTrack> Tracks, Dictionary<string, string> Ids);

    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(indexPath)) return;
                var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(indexPath));
                if (stored is null) return;
                _root = stored.Root;
                _byPath = stored.Tracks.ToDictionary(track => track.Path, StringComparer.OrdinalIgnoreCase);
                _ids = new(stored.Ids, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(indexPath)!);
            var temporary = indexPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(_root, _byPath.Values.ToList(), _ids)));
            File.Move(temporary, indexPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
