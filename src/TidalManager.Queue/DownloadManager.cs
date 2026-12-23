using System.Text.Json;
using TidalManager.Local;

namespace TidalManager.Queue;

public enum DownloadState { Queued, Downloading, Completed, Failed, Cancelled }

// What to download, with enough metadata to show it and to recognise an existing file.
public sealed record DownloadRequest(string TrackId, string Title, string Artist, string Album,
    string? Version = null, IReadOnlyList<string>? Artists = null, Uri? Artwork = null, double Seconds = 0)
{
    [System.Text.Json.Serialization.JsonIgnore] public PlaylistTrackReference Reference => new(TrackId, Title, Artist, Album, Version, Artists, Artwork);
    [System.Text.Json.Serialization.JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(Version) ? Title : $"{Title} ({Version})";
}

public sealed record DownloadJob(DownloadRequest Request, DownloadState State, long Priority, long Sequence)
{
    [System.Text.Json.Serialization.JsonIgnore] public string TrackId => Request.TrackId;
    public int Attempts { get; init; }
    public string? Error { get; init; }
    public long Bytes { get; init; }
    public string? Path { get; init; }
    public DateTimeOffset Added { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? Finished { get; init; }
    public DateTimeOffset NotBefore { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool IsFinished => State is DownloadState.Completed or DownloadState.Failed or DownloadState.Cancelled;

    // Rough progress from bytes so far: TIDAL lossless averages ~900 kbps, hi-res ~3 Mbps, AAC 320 kbps.
    public double EstimatedFraction(string quality) => State == DownloadState.Completed ? 1 :
        Request.Seconds <= 0 || Bytes <= 0 ? 0 :
        Math.Min(0.97, Bytes / (Request.Seconds * quality switch
        {
            "max" => 260_000.0, "low" => 12_000.0, "normal" => 40_000.0, _ => 110_000.0
        }));
}

// Fetches one track into a staging folder. The real implementation runs tiddl; tests use a stand-in.
public interface ITrackFetcher
{
    Task<TiddlOutcome> FetchAsync(string trackId, string stagingFolder, IProgress<string>? output, CancellationToken ct);
}

public sealed class TiddlFetcher(Func<ExternalDownloadOptions> options) : ITrackFetcher
{
    private readonly ExternalCliDownloadService _tiddl = new();

    public Task<TiddlOutcome> FetchAsync(string trackId, string stagingFolder, IProgress<string>? output, CancellationToken ct) =>
        _tiddl.DownloadTrackAsync(options(), trackId, stagingFolder, output, ct);
}

// A persistent download queue that feeds the listening library. Each track is fetched into its own
// temporary staging folder and only moved into the library once complete, so the library never holds a
// partial file. A track already in the library is never downloaded again.
public sealed class DownloadManager : IDisposable
{
    private const int MaxAttempts = 3;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DownloadJob> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TaskCompletionSource<DownloadJob>>> _waiters = new(StringComparer.Ordinal);
    private readonly string _statePath;
    private readonly string _stagingRoot;
    private readonly LibraryIndex _library;
    private readonly Func<string> _libraryRoot;
    private readonly ITrackFetcher _fetcher;
    private readonly Func<Uri, string, CancellationToken, Task>? _saveCover;
    private readonly Timer _pump;
    private long _sequence, _topPriority;
    private bool _disposed;

    public DownloadManager(string statePath, string stagingRoot, LibraryIndex library, Func<string> libraryRoot,
        ITrackFetcher fetcher, Func<Uri, string, CancellationToken, Task>? saveCover = null)
    {
        _statePath = statePath;
        _stagingRoot = stagingRoot;
        _library = library;
        _libraryRoot = libraryRoot;
        _fetcher = fetcher;
        _saveCover = saveCover;
        Load();
        // Wakes the queue for retries that are waiting out their back-off.
        _pump = new Timer(_ => Pump(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public int MaxConcurrent { get; set; } = 2;

    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    public bool IsPaused { get; private set; }

    // Raised on a worker thread whenever a job changes.
    public event Action<DownloadJob?>? JobChanged;

    public IReadOnlyList<DownloadJob> Jobs
    {
        get { lock (_gate) return Ordered(_jobs.Values).ToArray(); }
    }

    public DownloadJob? Get(string trackId)
    {
        lock (_gate) return _jobs.GetValueOrDefault(trackId);
    }

    public (int Active, int Queued, int Failed) Counts
    {
        get
        {
            lock (_gate)
                return (_jobs.Values.Count(job => job.State == DownloadState.Downloading),
                    _jobs.Values.Count(job => job.State == DownloadState.Queued),
                    _jobs.Values.Count(job => job.State == DownloadState.Failed));
        }
    }

    // Queues tracks in order. With prioritizeFirst the first one jumps ahead of everything else.
    public void Enqueue(IEnumerable<DownloadRequest> requests, bool prioritizeFirst = false)
    {
        var changed = new List<DownloadJob>();
        lock (_gate)
        {
            var first = true;
            foreach (var request in requests)
            {
                var priority = first && prioritizeFirst ? ++_topPriority : 0;
                first = false;
                if (_library.FindById(request.TrackId) is { } local)
                {
                    // Already in the library: record it as done without starting tiddl.
                    if (_jobs.TryGetValue(request.TrackId, out var done) && done.State == DownloadState.Completed) continue;
                    changed.Add(_jobs[request.TrackId] = new DownloadJob(request, DownloadState.Completed, priority, ++_sequence)
                        { Path = local.Path, Finished = DateTimeOffset.Now });
                    continue;
                }
                if (_jobs.TryGetValue(request.TrackId, out var existing))
                {
                    if (existing.State is DownloadState.Queued or DownloadState.Downloading)
                    {
                        if (priority > existing.Priority) changed.Add(_jobs[request.TrackId] = existing with { Priority = priority });
                        continue;
                    }
                    if (existing.State == DownloadState.Completed && existing.Path is { } path && File.Exists(path)) continue;
                }
                changed.Add(_jobs[request.TrackId] = new DownloadJob(request, DownloadState.Queued, priority, ++_sequence));
            }
            SaveLocked();
        }
        foreach (var job in changed) Raise(job);
        Pump();
    }

    // Moves a queued (or failed) track to the front.
    public void Prioritize(string trackId)
    {
        DownloadJob? job;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(trackId, out job) || job.State is DownloadState.Downloading or DownloadState.Completed) return;
            job = _jobs[trackId] = job with { State = DownloadState.Queued, Priority = ++_topPriority, NotBefore = default,
                Attempts = job.State == DownloadState.Queued ? job.Attempts : 0, Error = null };
            SaveLocked();
        }
        Raise(job);
        Pump();
    }

    public void Cancel(string trackId)
    {
        DownloadJob? job = null;
        lock (_gate)
        {
            if (_running.TryGetValue(trackId, out var running)) running.Cancel();
            else if (_jobs.TryGetValue(trackId, out var queued) && queued.State == DownloadState.Queued)
                job = _jobs[trackId] = queued with { State = DownloadState.Cancelled, Finished = DateTimeOffset.Now };
            SaveLocked();
        }
        if (job is not null) Finish(job);
    }

    public void CancelAll()
    {
        foreach (var job in Jobs.Where(job => !job.IsFinished)) Cancel(job.TrackId);
    }

    public void Retry(string trackId)
    {
        DownloadJob? job;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(trackId, out job) || job.State is not (DownloadState.Failed or DownloadState.Cancelled)) return;
            job = _jobs[trackId] = job with { State = DownloadState.Queued, Attempts = 0, Error = null, NotBefore = default,
                Sequence = ++_sequence };
            SaveLocked();
        }
        Raise(job);
        Pump();
    }

    public void RetryFailed()
    {
        foreach (var job in Jobs.Where(job => job.State is DownloadState.Failed or DownloadState.Cancelled)) Retry(job.TrackId);
    }

    public void ClearFinished()
    {
        lock (_gate)
        {
            foreach (var job in _jobs.Values.Where(job => job.IsFinished).ToArray()) _jobs.Remove(job.TrackId);
            SaveLocked();
        }
        JobChanged?.Invoke(null);
    }

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
        if (!paused) Pump();
        JobChanged?.Invoke(null);
    }

    // Completes once the track is in the library (returns its job) or its download has failed or was cancelled.
    public Task<DownloadJob> WaitAsync(string trackId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_jobs.TryGetValue(trackId, out var job) && job.IsFinished) return Task.FromResult(job);
            if (job is null) return Task.FromException<DownloadJob>(new InvalidOperationException("That track isn't queued."));
            var waiter = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_waiters.TryGetValue(trackId, out var list)) _waiters[trackId] = list = [];
            list.Add(waiter);
            return waiter.Task.WaitAsync(ct);
        }
    }

    private void Pump()
    {
        var start = new List<(DownloadJob Job, CancellationTokenSource Cancel)>();
        lock (_gate)
        {
            if (_disposed || IsPaused) return;
            var now = DateTimeOffset.Now;
            foreach (var job in Ordered(_jobs.Values.Where(job => job.State == DownloadState.Queued && job.NotBefore <= now)))
            {
                if (_running.Count >= MaxConcurrent) break;
                var cancel = new CancellationTokenSource();
                _running[job.TrackId] = cancel;
                var started = _jobs[job.TrackId] = job with { State = DownloadState.Downloading, Bytes = 0, Error = null };
                start.Add((started, cancel));
            }
            if (start.Count > 0) SaveLocked();
        }
        foreach (var (job, cancel) in start)
        {
            Raise(job);
            _ = Task.Run(() => RunAsync(job, cancel));
        }
    }

    private static IEnumerable<DownloadJob> Ordered(IEnumerable<DownloadJob> jobs) =>
        jobs.OrderBy(job => job.State switch { DownloadState.Downloading => 0, DownloadState.Queued => 1, DownloadState.Failed => 2, _ => 3 })
            .ThenByDescending(job => job.Priority).ThenBy(job => job.Sequence);

    private async Task RunAsync(DownloadJob job, CancellationTokenSource cancel)
    {
        var staging = Path.Combine(_stagingRoot, job.TrackId + "-" + Guid.NewGuid().ToString("N")[..8]);
        DownloadJob result;
        using var watch = new Timer(_ => ReportBytes(job.TrackId, staging), null, 400, 400);
        try
        {
            var root = _libraryRoot();
            if (string.IsNullOrWhiteSpace(root)) throw new DownloadBackendNotConfiguredException("Set the library folder in settings.");
            var path = _library.Find(job.Request.Reference)?.Path;
            TiddlOutcome? outcome = null;
            if (path is null)
            {
                outcome = await _fetcher.FetchAsync(job.TrackId, staging, null, cancel.Token);
                path = Import(staging, root, job.TrackId);
            }
            if (path is null) throw new InvalidOperationException(Explain(outcome));
            var track = _library.Add(path, job.TrackId);
            if (_saveCover is not null && job.Request.Artwork is { } art && LibraryIndex.CoverIn(Path.GetDirectoryName(path)!) is null)
            {
                try { await _saveCover(art, Path.GetDirectoryName(path)!, cancel.Token); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* The track is fine without a cover file. */ }
            }
            result = job with { State = DownloadState.Completed, Path = track?.Path ?? path, Finished = DateTimeOffset.Now,
                Bytes = new FileInfo(path).Length };
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            result = job with { State = DownloadState.Cancelled, Finished = DateTimeOffset.Now, Bytes = 0 };
        }
        catch (Exception ex)
        {
            var attempts = job.Attempts + 1;
            var permanent = ex is TiddlNotSignedInException or DownloadBackendNotConfiguredException or FileNotFoundException;
            result = !permanent && attempts < MaxAttempts
                ? job with { State = DownloadState.Queued, Attempts = attempts, Error = ex.Message, Bytes = 0,
                    NotBefore = DateTimeOffset.Now + RetryDelay * attempts }
                : job with { State = DownloadState.Failed, Attempts = attempts, Error = ex.Message, Bytes = 0,
                    Finished = DateTimeOffset.Now };
        }
        finally
        {
            TryDelete(staging);
        }
        lock (_gate)
        {
            _running.Remove(job.TrackId);
            cancel.Dispose();
            // A newer priority set while downloading is kept.
            if (_jobs.TryGetValue(job.TrackId, out var current)) result = result with { Priority = Math.Max(result.Priority, current.Priority) };
            _jobs[job.TrackId] = result;
            SaveLocked();
        }
        if (result.IsFinished) Finish(result);
        else Raise(result);
        Pump();
    }

    // Moves the finished files from staging into the library at the same relative path.
    private string? Import(string staging, string root, string trackId)
    {
        string? audio = null;
        if (Directory.Exists(staging))
        {
            foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                var isAudio = LibraryIndex.IsAudio(file) && LibraryIndex.IdFromFileName(file) == trackId;
                if (!isAudio && !name.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(root, Path.GetRelativePath(staging, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (!File.Exists(destination)) File.Move(file, destination);
                if (isAudio) audio = destination;
            }
        }
        if (audio is not null) return audio;
        // tiddl found the file already in the library (it skips existing files).
        if (_library.FindById(trackId) is { } known) return known.Path;
        return Directory.Exists(root)
            ? Directory.EnumerateFiles(root, $"*[[]{trackId}].*", SearchOption.AllDirectories).FirstOrDefault(LibraryIndex.IsAudio)
            : null;
    }

    private static string Explain(TiddlOutcome? outcome)
    {
        var lines = outcome?.Lines ?? [];
        var reason = lines.LastOrDefault(line => line.Contains("Can't stream", StringComparison.OrdinalIgnoreCase) ||
                                                 line.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                                                 line.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) ||
                                                 line.Contains("Skipping", StringComparison.OrdinalIgnoreCase));
        if (reason?.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) == true) throw new TiddlNotSignedInException();
        if (reason?.Contains("Can't stream", StringComparison.OrdinalIgnoreCase) == true)
            return "TIDAL won't stream this track to your account (subscription or region).";
        if (outcome is { ExitCode: not 0 })
            return $"tiddl exited with code {outcome.ExitCode}. {reason ?? string.Join(" ", lines.TakeLast(2))}".Trim();
        return "tiddl finished without saving the track. " + (reason ?? string.Join(" ", lines.TakeLast(2)));
    }

    private void ReportBytes(string trackId, string staging)
    {
        long bytes;
        try
        {
            bytes = Directory.Exists(staging)
                ? Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        DownloadJob? job;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(trackId, out job) || job.State != DownloadState.Downloading || job.Bytes == bytes) return;
            job = _jobs[trackId] = job with { Bytes = bytes };
        }
        Raise(job);
    }

    private void Finish(DownloadJob job)
    {
        List<TaskCompletionSource<DownloadJob>>? waiters;
        lock (_gate) _waiters.Remove(job.TrackId, out waiters);
        foreach (var waiter in waiters ?? []) waiter.TrySetResult(job);
        Raise(job);
    }

    private void Raise(DownloadJob job) => JobChanged?.Invoke(job);

    private void TryDelete(string staging)
    {
        try
        {
            if (Directory.Exists(staging) && Path.GetFullPath(staging).StartsWith(Path.GetFullPath(_stagingRoot), StringComparison.OrdinalIgnoreCase))
                Directory.Delete(staging, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed record Stored(List<DownloadJob> Jobs, long Sequence, long TopPriority);

    private void Load()
    {
        try
        {
            if (Directory.Exists(_stagingRoot))
                foreach (var leftover in Directory.EnumerateDirectories(_stagingRoot)) TryDelete(leftover);
            if (!File.Exists(_statePath)) return;
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_statePath));
            if (stored is null) return;
            _sequence = stored.Sequence;
            _topPriority = stored.TopPriority;
            foreach (var job in stored.Jobs)
                // A download interrupted by closing the app starts again.
                _jobs[job.TrackId] = job.State == DownloadState.Downloading ? job with { State = DownloadState.Queued, Bytes = 0 } : job;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private void SaveLocked()
    {
        try
        {
            // Keep unfinished work and the most recent history.
            var keep = _jobs.Values.Where(job => !job.IsFinished)
                .Concat(_jobs.Values.Where(job => job.IsFinished).OrderByDescending(job => job.Finished).Take(300)).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            var temporary = _statePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(keep, _sequence, _topPriority)));
            File.Move(temporary, _statePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var cancel in _running.Values) cancel.Cancel();
        }
        _pump.Dispose();
    }
}
