using System.Text.Json;

namespace TidalManager.App.Services;

public sealed record PlayRecord(Song Song, DateTimeOffset Played);

// What was played, most recent first. Kept across sessions for "recent" and "for you".
public sealed class History(string path)
{
    private const int Limit = 500;
    private List<PlayRecord>? _records;

    public event Action? Changed;

    public IReadOnlyList<PlayRecord> Records => _records ??= Load();

    public void Played(Song song)
    {
        var records = _records ??= Load();
        if (records.Count > 0 && records[0].Song.Key == song.Key && DateTimeOffset.Now - records[0].Played < TimeSpan.FromMinutes(1))
            return;
        records.Insert(0, new(song with { PlaylistItemId = null }, DateTimeOffset.Now));
        if (records.Count > Limit) records.RemoveRange(Limit, records.Count - Limit);
        Save(records);
        Changed?.Invoke();
    }

    public IReadOnlyList<Song> RecentSongs(int count) =>
        Records.Select(record => record.Song).DistinctBy(song => song.Key).Take(count).ToArray();

    // Recently played albums, one representative song each.
    public IReadOnlyList<Song> RecentAlbums(int count) =>
        Records.Select(record => record.Song).DistinctBy(song => song.AlbumId ?? song.Artist + "/" + song.Album)
            .Take(count).ToArray();

    public IReadOnlyList<(Song Song, int Plays)> MostPlayed(int count) =>
        Records.GroupBy(record => record.Song.Key).Select(group => (group.First().Song, group.Count()))
            .OrderByDescending(entry => entry.Item2).Take(count).ToArray();

    public void Clear()
    {
        _records = [];
        Save(_records);
        Changed?.Invoke();
    }

    private List<PlayRecord> Load()
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<List<PlayRecord>>(File.ReadAllText(path)) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or JsonException) { return []; }
    }

    private void Save(List<PlayRecord> records)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(records));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
