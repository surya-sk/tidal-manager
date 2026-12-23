using System.Text;
using TidalManager.Local;
using TidalManager.Queue;

// This executable also acts as a harmless tiddl stand-in for the process tests.
if (args.Length > 0 && args[0] == "download" && args[1] == "--track-quality")
{
    // download --track-quality q --path STAGING --scan-path LIBRARY --output TEMPLATE url URL (11 arguments)
    if (args.Length != 11 || args[2] != "high" || args[3] != "--path" || args[5] != "--scan-path" || args[7] != "--output" ||
        args[9] != "url" || args[10] != "https://tidal.com/browse/track/555" ||
        args[8] != ExternalCliDownloadService.FileTemplate || Environment.GetEnvironmentVariable("TIDDL_PATH") is null)
    {
        Console.Error.WriteLine("Unexpected tiddl arguments: " + string.Join(' ', args));
        Environment.ExitCode = 2;
        return;
    }
    var folder = Path.Combine(args[4], "Stand-in Artist", "Stand-in Album");
    Directory.CreateDirectory(folder);
    File.WriteAllBytes(Path.Combine(folder, "1-01 Stand-in [555].flac"),
        Fixtures.Flac("Stand-in", "Stand-in Album", "Stand-in Artist", 1));
    File.WriteAllText(Path.Combine(folder, "1-01 Stand-in [555].lrc"), "[00:01.00] hello");
    Console.WriteLine("Downloaded Stand-in");
    return;
}
if (args.Length > 0 && args[0] == "download")
{
    if (args.Length < 7 || args[1] != "--path" || args[3] != "--scan-path" || args[2] != args[4] || args[5] != "url" ||
        args.Skip(6).Any(url => !url.StartsWith("https://tidal.com/browse/track/", StringComparison.Ordinal)))
    {
        Console.Error.WriteLine("Unexpected tiddl arguments.");
        Environment.ExitCode = 2;
        return;
    }
    if (Environment.GetEnvironmentVariable("PYTHONIOENCODING") != "utf-8")
    {
        Console.Error.WriteLine("UTF-8 output not requested.");
        Environment.ExitCode = 3;
        return;
    }
    Console.WriteLine($"Received {args.Length - 6} URLs in {args[2]}");
    return;
}

var downloader = new ExternalCliDownloadService();
string[] urls = [ExternalCliDownloadService.TrackUrl("101"), ExternalCliDownloadService.TrackUrl("102")];
Check(urls[0] == "https://tidal.com/browse/track/101", "track URL format");

await Expect<DownloadBackendNotConfiguredException>(() =>
    downloader.DownloadAsync(new("", ""), urls), "missing settings ask for configuration");
await Expect<FileNotFoundException>(() =>
    downloader.DownloadAsync(new(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe"), Path.GetTempPath()), urls),
    "missing executable reports a clear failure");
await Expect<ArgumentException>(() =>
    downloader.DownloadAsync(new("tiddl", Path.GetTempPath()), ["https://example.com/x"]), "non-TIDAL URLs rejected");

var testTool = Path.Combine(AppContext.BaseDirectory, "TidalManager.Queue.Tests.exe");
var work = Directory.CreateTempSubdirectory("tidal-manager-queue-");
try
{
    if (File.Exists(testTool))
    {
        var lines = new List<string>();
        await downloader.DownloadAsync(new(testTool, Path.GetTempPath()), urls, new SyncProgress(lines));
        Check(lines.Any(line => line.StartsWith("Received 2 URLs")), "all URLs passed to one tiddl run");

        var previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", AppContext.BaseDirectory + Path.PathSeparator + previousPath);
            await downloader.DownloadAsync(new("TidalManager.Queue.Tests", Path.GetTempPath()), urls);
        }
        finally { Environment.SetEnvironmentVariable("PATH", previousPath); }
    }

    // ---- library index ----
    var libraryRoot = Directory.CreateDirectory(Path.Combine(work.FullName, "library")).FullName;
    var indexPath = Path.Combine(work.FullName, "library.json");
    var oldAlbum = Directory.CreateDirectory(Path.Combine(libraryRoot, "Old Artist", "Old Album")).FullName;
    var oldFile = Path.Combine(oldAlbum, "Old Song.flac");
    File.WriteAllBytes(oldFile, Fixtures.Flac("Old Song", "Old Album", "Old Artist", 2, seconds: 61));
    var index = new LibraryIndex(indexPath);
    await index.RefreshAsync(libraryRoot);
    Check(index.Count == 1 && index.Tracks[0].Title == "Old Song" && Math.Abs(index.Tracks[0].Seconds - 61) < 0.01 &&
          index.Tracks[0].Format == "FLAC 16-bit 44.1 kHz", "library reads tags, duration and format");
    var oldReference = new PlaylistTrackReference("900", "Old Song", "Old Artist", "Old Album");
    Check(index.Find(oldReference)?.Path == oldFile, "untagged-ID file matched by tags");
    var reopened = new LibraryIndex(indexPath);
    Check(reopened.FindById("900")?.Path == oldFile, "tag match remembered by TIDAL ID across restarts");
    Check(LibraryIndex.IdFromFileName(@"C:\x\1-01 Song (Live) [12345].flac") == "12345" &&
          LibraryIndex.IdFromFileName(@"C:\x\Song [Live].flac") is null, "TIDAL IDs read from file names");

    // ---- download manager ----
    var fetcher = new FakeFetcher();
    var stagingRoot = Path.Combine(work.FullName, "staging");
    var statePath = Path.Combine(work.FullName, "downloads.json");
    using (var manager = new DownloadManager(statePath, stagingRoot, reopened, () => libraryRoot, fetcher)
           { MaxConcurrent = 1, RetryDelay = TimeSpan.Zero })
    {
        manager.SetPaused(true);
        manager.Enqueue([Request("1"), Request("2"), Request("3")]);
        manager.Prioritize("3");
        manager.SetPaused(false);
        var third = await manager.WaitAsync("3").WaitAsync(TimeSpan.FromSeconds(20));
        await manager.WaitAsync("1").WaitAsync(TimeSpan.FromSeconds(20));
        await manager.WaitAsync("2").WaitAsync(TimeSpan.FromSeconds(20));
        Check(fetcher.Order.SequenceEqual(["3", "1", "2"]), "prioritised track downloads first, then queue order: " + string.Join(",", fetcher.Order));
        Check(third.State == DownloadState.Completed && third.Path!.StartsWith(libraryRoot) && File.Exists(third.Path) &&
              reopened.FindById("3")?.Path == third.Path, "download moved from staging into the indexed library");
        Check(!Directory.Exists(stagingRoot) || !Directory.EnumerateFileSystemEntries(stagingRoot).Any(),
            "staging folders removed after import");

        manager.Enqueue([Request("3")]);
        Check(manager.Get("3")!.State == DownloadState.Completed && fetcher.Order.Count == 3, "a track in the library is never downloaded twice");
        manager.Enqueue([new DownloadRequest("900", "Old Song", "Old Artist", "Old Album")]);
        Check(manager.Get("900")!.State == DownloadState.Completed && manager.Get("900")!.Path == oldFile && fetcher.Order.Count == 3,
            "existing library file satisfies a request without tiddl");

        fetcher.FailuresLeft["4"] = 2;
        manager.Enqueue([Request("4")]);
        var retried = await manager.WaitAsync("4").WaitAsync(TimeSpan.FromSeconds(20));
        Check(retried.State == DownloadState.Completed && retried.Attempts == 2, "failed downloads are retried");

        fetcher.FailuresLeft["5"] = 9;
        manager.Enqueue([Request("5")]);
        var failed = await manager.WaitAsync("5").WaitAsync(TimeSpan.FromSeconds(20));
        Check(failed.State == DownloadState.Failed && failed.Attempts == 3 && failed.Error!.Contains("simulated"),
            "downloads give up after three attempts with the reason");

        fetcher.Block.Add("6");
        manager.Enqueue([Request("6")]);
        var waiting = manager.WaitAsync("6");
        while (manager.Get("6")!.State != DownloadState.Downloading) await Task.Delay(20);
        manager.Cancel("6");
        Check((await waiting.WaitAsync(TimeSpan.FromSeconds(10))).State == DownloadState.Cancelled, "a running download can be cancelled");
        fetcher.Block.Remove("6");
        manager.Retry("6");
        Check((await manager.WaitAsync("6").WaitAsync(TimeSpan.FromSeconds(20))).State == DownloadState.Completed,
            "a cancelled download can be retried");

        manager.SetPaused(true);
        manager.Enqueue([Request("7")]);
    }
    using (var restarted = new DownloadManager(statePath, stagingRoot, new LibraryIndex(indexPath), () => libraryRoot, fetcher)
           { RetryDelay = TimeSpan.Zero })
    {
        Check(restarted.Get("7")?.State == DownloadState.Queued, "queued downloads survive a restart");
        Check((await restarted.WaitAsync("7").WaitAsync(TimeSpan.FromSeconds(20))).State == DownloadState.Completed,
            "restored queue resumes");
    }

    // ---- real process: tiddl's per-track arguments, staging and lyrics ----
    if (File.Exists(testTool))
    {
        var config = Path.Combine(work.FullName, "tiddl-config");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "auth.json"), """{"token":"x"}""");
        var options = new ExternalDownloadOptions(testTool, libraryRoot, ConfigFolder: config);
        using var real = new DownloadManager(Path.Combine(work.FullName, "real.json"), stagingRoot, new LibraryIndex(indexPath),
            () => libraryRoot, new TiddlFetcher(() => options));
        real.Enqueue([new DownloadRequest("555", "Stand-in", "Stand-in Artist", "Stand-in Album")]);
        var done = await real.WaitAsync("555").WaitAsync(TimeSpan.FromSeconds(30));
        Check(done.State == DownloadState.Completed, "tiddl stand-in download completed: " + done.Error);
        Check(File.Exists(Path.ChangeExtension(done.Path!, ".lrc")) && Lyrics.Read(done.Path!)[0].Text == "hello",
            "synced lyrics travel with the track");
        Check(File.ReadAllText(Path.Combine(config, "config.toml")).Contains("write_lrc_file = true"), "tiddl config written");
        File.Delete(Path.Combine(config, "auth.json"));
        await Expect<TiddlNotSignedInException>(() => new ExternalCliDownloadService()
            .DownloadTrackAsync(options, "556", stagingRoot), "signed-out tiddl reported before running");
    }

    var parsed = Lyrics.Parse("[ar:x]\n[00:12.50]one\n[00:05.00][00:20.1]two\n");
    Check(parsed.Count == 3 && parsed[0].Text == "two" && parsed[0].Time == TimeSpan.FromSeconds(5) &&
          parsed[2].Time == TimeSpan.FromMilliseconds(20_100), "LRC lyrics parsed and ordered");
    Check(Lyrics.Parse("\nplain\nwords\n").Select(line => line.Text).SequenceEqual(["plain", "words"]), "plain lyrics kept");
}
finally
{
    try { work.Delete(true); } catch (IOException) { }
}

Console.WriteLine("tiddl downloader, download queue and library index checks passed.");

static DownloadRequest Request(string id) => new(id, "Song " + id, "Artist", "Album", Seconds: 100);

static async Task Expect<T>(Func<Task> action, string description) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Failed: {description}");
}

static void Check(bool condition, string description)
{
    if (!condition) throw new Exception($"Failed: {description}");
}

// Reports synchronously so the test sees every line once the download returns.
sealed class SyncProgress(List<string> lines) : IProgress<string>
{
    public void Report(string value) { lock (lines) lines.Add(value); }
}

sealed class FakeFetcher : ITrackFetcher
{
    public List<string> Order { get; } = [];
    public Dictionary<string, int> FailuresLeft { get; } = [];
    public HashSet<string> Block { get; } = [];

    public async Task<TiddlOutcome> FetchAsync(string trackId, string stagingFolder, IProgress<string>? output, CancellationToken ct)
    {
        lock (Order) Order.Add(trackId);
        if (Block.Contains(trackId)) await Task.Delay(Timeout.Infinite, ct);
        if (FailuresLeft.TryGetValue(trackId, out var left) && left > 0)
        {
            FailuresLeft[trackId] = left - 1;
            return new(1, ["Error: simulated network failure"]);
        }
        var folder = Path.Combine(stagingFolder, "Artist", "Album");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"1-0{trackId} Song {trackId} [{trackId}].flac"),
            Fixtures.Flac("Song " + trackId, "Album", "Artist", uint.Parse(trackId)), ct);
        return new(0, ["Downloaded"]);
    }
}

static class Fixtures
{
    // A FLAC with STREAMINFO and Vorbis comments but no audio frames: enough for tag reading.
    public static byte[] Flac(string title, string album, string artist, uint track, double seconds = 10)
    {
        using var stream = new MemoryStream();
        stream.Write("fLaC"u8);
        var info = new byte[34];
        const int rate = 44100;
        var samples = (long)(seconds * rate);
        info[10] = (byte)(rate >> 12);
        info[11] = unchecked((byte)(rate >> 4));
        info[12] = (byte)(((rate & 0xF) << 4) | (1 << 1) | ((15 >> 4) & 1)); // 2 channels, 16-bit
        info[13] = (byte)(((15 & 0xF) << 4) | (int)((samples >> 32) & 0xF));
        info[14] = (byte)(samples >> 24);
        info[15] = (byte)(samples >> 16);
        info[16] = (byte)(samples >> 8);
        info[17] = (byte)samples;
        Block(stream, 0, info, false);
        var comments = new MemoryStream();
        void Int(int value) => comments.Write(BitConverter.GetBytes(value));
        var vendor = "fixture"u8.ToArray();
        Int(vendor.Length);
        comments.Write(vendor);
        string[] entries = [$"TITLE={title}", $"ALBUM={album}", $"ARTIST={artist}", $"ALBUMARTIST={artist}", $"TRACKNUMBER={track}"];
        Int(entries.Length);
        foreach (var entry in entries)
        {
            var bytes = Encoding.UTF8.GetBytes(entry);
            Int(bytes.Length);
            comments.Write(bytes);
        }
        Block(stream, 4, comments.ToArray(), true);
        return stream.ToArray();
    }

    private static void Block(Stream stream, int type, byte[] data, bool last)
    {
        stream.WriteByte((byte)((last ? 0x80 : 0) | type));
        stream.WriteByte((byte)(data.Length >> 16));
        stream.WriteByte((byte)(data.Length >> 8));
        stream.WriteByte((byte)data.Length);
        stream.Write(data);
    }
}
