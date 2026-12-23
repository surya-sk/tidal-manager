using System.Text.Json;
using Microsoft.UI.Dispatching;
using TidalManager.Queue;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace TidalManager.App.Services;

public enum RepeatMode { Off, All, One }

public enum PlayerState { Stopped, Waiting, Playing, Paused }

// Plays full songs from the library. A song that isn't downloaded yet is fetched first (ahead of
// everything else in the download queue) and starts as soon as its file is in the library; the next
// song is fetched while the current one plays. Windows' media controls and hardware keys drive the
// same queue.
public sealed class Player : IDisposable
{
    private readonly MediaPlayer _media = new() { AutoPlay = false, AudioCategory = MediaPlayerAudioCategory.Media };
    private readonly DispatcherQueue _ui;
    private readonly string _sessionPath;
    private readonly List<Song> _queue = [];
    private List<Song>? _unshuffled;
    private int _index = -1;
    private int _generation;
    private bool _restoring;
    private TimeSpan _resumeAt;
    private readonly DispatcherQueueTimer _saveTimer;

    public Player(DispatcherQueue ui, string sessionPath)
    {
        _ui = ui;
        _sessionPath = sessionPath;
        _media.CommandManager.NextBehavior.EnablingRule = MediaCommandEnablingRule.Always;
        _media.CommandManager.PreviousBehavior.EnablingRule = MediaCommandEnablingRule.Always;
        _media.CommandManager.NextReceived += (_, args) => { args.Handled = true; _ui.TryEnqueue(() => Next()); };
        _media.CommandManager.PreviousReceived += (_, args) => { args.Handled = true; _ui.TryEnqueue(Previous); };
        _media.CommandManager.PlayReceived += (_, args) =>
        {
            if (_media.Source is not null) return;
            args.Handled = true;
            _ui.TryEnqueue(Resume);
        };
        _media.MediaEnded += (_, _) => _ui.TryEnqueue(() => Next(automatic: true));
        _media.MediaFailed += (_, args) => _ui.TryEnqueue(() =>
        {
            Notice?.Invoke($"Couldn't play {Current?.DisplayTitle}: {args.ErrorMessage}");
            Next(automatic: true);
        });
        _media.PlaybackSession.PlaybackStateChanged += (_, _) => _ui.TryEnqueue(() => { UpdateState(); Changed?.Invoke(); });
        _media.MediaOpened += (_, _) => _ui.TryEnqueue(() =>
        {
            if (_resumeAt > TimeSpan.Zero && _media.PlaybackSession.CanSeek)
                _media.PlaybackSession.Position = _resumeAt;
            _resumeAt = TimeSpan.Zero;
            Changed?.Invoke();
        });
        _saveTimer = ui.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromSeconds(5);
        _saveTimer.Tick += (_, _) => { if (State == PlayerState.Playing) Save(); };
        _saveTimer.Start();
        App.Downloads.JobChanged += job =>
        {
            if (job is not null && (job.TrackId == Current?.TidalId || _queue.Any(song => song.TidalId == job.TrackId)))
                _ui.TryEnqueue(() => DownloadChanged?.Invoke(job));
        };
    }

    // Raised on the UI thread when the song, queue, state or modes change.
    public event Action? Changed;
    public event Action? QueueChanged;
    public event Action<DownloadJob>? DownloadChanged;
    public event Action<string>? Notice;

    public IReadOnlyList<Song> Queue => _queue;
    public int Index => _index;
    public Song? Current => _index >= 0 && _index < _queue.Count ? _queue[_index] : null;
    public PlayerState State { get; private set; }
    public bool Shuffle => _unshuffled is not null;
    public RepeatMode Repeat { get; private set; }
    public string? Source { get; private set; }
    public TimeSpan Position => _disposed ? TimeSpan.Zero : _media.PlaybackSession.Position;
    public TimeSpan Duration => !_disposed && _media.PlaybackSession.NaturalDuration is { Ticks: > 0 } natural ? natural : Current?.Duration ?? TimeSpan.Zero;
    public bool CanSeek => !_disposed && _media.PlaybackSession.CanSeek;
    private bool _disposed;

    public double Volume
    {
        get => _media.Volume;
        set { _media.Volume = Math.Clamp(value, 0, 1); Changed?.Invoke(); }
    }

    public bool Muted
    {
        get => _media.IsMuted;
        set { _media.IsMuted = value; Changed?.Invoke(); }
    }

    // Replaces the queue and starts at `start`. Everything not yet in the library is queued for
    // download, the chosen song first.
    public void Play(IReadOnlyList<Song> songs, int start = 0, string? source = null, bool shuffle = false)
    {
        var playable = songs.Where(song => !song.Unavailable).ToList();
        if (playable.Count == 0) return;
        var first = start >= 0 && start < songs.Count && !songs[start].Unavailable ? playable.IndexOf(songs[start]) : 0;
        _queue.Clear();
        _queue.AddRange(playable);
        _unshuffled = null;
        _index = Math.Max(0, first);
        Source = source;
        if (shuffle) SetShuffle(true, keepCurrent: start >= 0);
        QueueDownloads();
        QueueChanged?.Invoke();
        StartCurrent(autoPlay: true);
    }

    public void PlayNext(IReadOnlyList<Song> songs)
    {
        if (Current is null) { Play(songs); return; }
        var insert = songs.Where(song => !song.Unavailable).ToArray();
        _queue.InsertRange(_index + 1, insert);
        _unshuffled?.AddRange(insert);
        Enqueue(insert, prioritize: true);
        QueueChanged?.Invoke();
        Notice?.Invoke(insert.Length == 1 ? $"{insert[0].DisplayTitle} plays next" : $"{insert.Length} songs play next");
        Save();
    }

    public void AddToQueue(IReadOnlyList<Song> songs)
    {
        if (Current is null) { Play(songs); return; }
        var add = songs.Where(song => !song.Unavailable).ToArray();
        _queue.AddRange(add);
        _unshuffled?.AddRange(add);
        Enqueue(add, prioritize: false);
        QueueChanged?.Invoke();
        Notice?.Invoke(add.Length == 1 ? $"{add[0].DisplayTitle} added to now playing" : $"{add.Length} songs added to now playing");
        Save();
    }

    public void JumpTo(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        _index = index;
        StartCurrent(autoPlay: true);
    }

    public void RemoveAt(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        var song = _queue[index];
        _queue.RemoveAt(index);
        _unshuffled?.Remove(song);
        if (index < _index) _index--;
        else if (index == _index)
        {
            if (_queue.Count == 0) { Stop(); return; }
            _index = Math.Min(_index, _queue.Count - 1);
            StartCurrent(State == PlayerState.Playing || State == PlayerState.Waiting);
        }
        QueueChanged?.Invoke();
        Save();
    }

    public void Move(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= _queue.Count || to >= _queue.Count) return;
        var song = _queue[from];
        _queue.RemoveAt(from);
        _queue.Insert(to, song);
        if (_index == from) _index = to;
        else if (from < _index && to >= _index) _index--;
        else if (from > _index && to <= _index) _index++;
        QueueChanged?.Invoke();
        Save();
    }

    public void ClearUpcoming()
    {
        if (_index < 0) return;
        _queue.RemoveRange(_index + 1, _queue.Count - _index - 1);
        _unshuffled = null;
        QueueChanged?.Invoke();
        Changed?.Invoke();
        Save();
    }

    public void TogglePlay()
    {
        if (State == PlayerState.Playing) _media.Pause();
        else Resume();
    }

    public void Resume()
    {
        if (Current is null) return;
        if (_media.Source is null) StartCurrent(autoPlay: true);
        else _media.Play();
    }

    public void Pause() => _media.Pause();

    public void Next(bool automatic = false)
    {
        if (_queue.Count == 0) return;
        if (automatic && Repeat == RepeatMode.One)
        {
            _media.PlaybackSession.Position = TimeSpan.Zero;
            _media.Play();
            return;
        }
        if (_index + 1 < _queue.Count) _index++;
        else if (Repeat == RepeatMode.All || !automatic) _index = 0;
        else
        {
            // End of the queue: stop on the last song, ready to play again.
            _media.Pause();
            _media.PlaybackSession.Position = TimeSpan.Zero;
            State = PlayerState.Paused;
            Changed?.Invoke();
            Save();
            return;
        }
        StartCurrent(autoPlay: true);
    }

    public void Previous()
    {
        if (_queue.Count == 0) return;
        if (_media.PlaybackSession.Position > TimeSpan.FromSeconds(3) || _index == 0)
        {
            _media.PlaybackSession.Position = TimeSpan.Zero;
            return;
        }
        _index--;
        StartCurrent(autoPlay: true);
    }

    public void Seek(TimeSpan position)
    {
        if (_media.PlaybackSession.CanSeek)
            _media.PlaybackSession.Position = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, Duration.Ticks));
    }

    public void SetShuffle(bool on, bool keepCurrent = true)
    {
        var current = Current;
        if (on && _unshuffled is null)
        {
            _unshuffled = [.. _queue];
            var rest = _queue.Where((_, i) => !keepCurrent || i != _index).ToList();
            Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rest));
            _queue.Clear();
            if (keepCurrent && current is not null) _queue.Add(current);
            _queue.AddRange(rest);
            _index = 0;
        }
        else if (!on && _unshuffled is not null)
        {
            _queue.Clear();
            _queue.AddRange(_unshuffled);
            _unshuffled = null;
            _index = current is null ? 0 : Math.Max(0, _queue.IndexOf(current));
        }
        QueueDownloads();
        QueueChanged?.Invoke();
        Changed?.Invoke();
        Save();
    }

    public void CycleRepeat()
    {
        Repeat = Repeat switch { RepeatMode.Off => RepeatMode.All, RepeatMode.All => RepeatMode.One, _ => RepeatMode.Off };
        Changed?.Invoke();
        Save();
    }

    public void Stop()
    {
        _generation++;
        _media.Pause();
        _media.Source = null;
        _queue.Clear();
        _unshuffled = null;
        _index = -1;
        State = PlayerState.Stopped;
        QueueChanged?.Invoke();
        Changed?.Invoke();
        Save();
    }

    // The current song's file if it's in the library.
    public static string? LocalFile(Song song)
    {
        if (song.LocalPath is { } path && File.Exists(path)) return path;
        if (song.TidalId is null) return null;
        var track = App.Index.FindById(song.TidalId) ?? (song.Reference is { } reference ? App.Index.Find(reference) : null);
        return track?.Path;
    }

    private async void StartCurrent(bool autoPlay)
    {
        var generation = ++_generation;
        var song = Current;
        if (song is null) return;
        _media.Pause();
        var path = LocalFile(song);
        if (path is null)
        {
            if (song.ToDownload() is not { } request)
            {
                Notice?.Invoke($"{song.DisplayTitle} is no longer in your library.");
                Skip(generation);
                return;
            }
            State = PlayerState.Waiting;
            _media.Source = null;
            Changed?.Invoke();
            // First time only: wait for tiddl's download access rather than failing every song in turn.
            if (!App.TiddlReady)
            {
                var ready = await App.EnsureTiddlAsync();
                if (generation != _generation) return;
                if (!ready)
                {
                    State = PlayerState.Paused;
                    Changed?.Invoke();
                    return;
                }
            }
            App.Downloads.Enqueue([request], prioritizeFirst: true);
            App.Downloads.Prioritize(request.TrackId);
            DownloadJob job;
            try { job = await App.Downloads.WaitAsync(request.TrackId); }
            catch (InvalidOperationException) { return; }
            if (generation != _generation) return;
            path = job.State == DownloadState.Completed ? job.Path : null;
            if (path is null || !File.Exists(path))
            {
                Notice?.Invoke(job.State == DownloadState.Cancelled
                    ? $"Download of {song.DisplayTitle} was cancelled."
                    : $"Couldn't download {song.DisplayTitle}. {job.Error}");
                State = PlayerState.Paused;
                Changed?.Invoke();
                if (job.State == DownloadState.Failed) Skip(generation);
                return;
            }
        }
        try
        {
            var item = new MediaPlaybackItem(MediaSource.CreateFromUri(new Uri(path)));
            var display = item.GetDisplayProperties();
            display.Type = MediaPlaybackType.Music;
            display.MusicProperties.Title = song.DisplayTitle;
            display.MusicProperties.Artist = song.Artist;
            display.MusicProperties.AlbumTitle = song.Album;
            display.MusicProperties.TrackNumber = (uint)Math.Max(0, song.TrackNumber);
            if (Artwork.ThumbnailFor(song, path) is { } thumbnail)
                display.Thumbnail = RandomAccessStreamReference.CreateFromUri(thumbnail);
            item.ApplyDisplayProperties(display);
            _media.Source = item;
            if (autoPlay)
            {
                _media.Play();
                State = PlayerState.Playing;
                App.History.Played(song);
            }
            else State = PlayerState.Paused;
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or System.Runtime.InteropServices.COMException)
        {
            Notice?.Invoke($"Couldn't open {Path.GetFileName(path)}: {ex.Message}");
            Skip(generation);
            return;
        }
        Changed?.Invoke();
        QueueChanged?.Invoke();
        PrefetchNext();
        Save();
    }

    private async void Skip(int generation)
    {
        await Task.Delay(1200);
        if (generation == _generation && _index + 1 < _queue.Count) Next();
    }

    private void UpdateState()
    {
        if (State == PlayerState.Waiting && _media.Source is null) return;
        State = _media.PlaybackSession.PlaybackState switch
        {
            MediaPlaybackState.Playing => PlayerState.Playing,
            MediaPlaybackState.Opening or MediaPlaybackState.Buffering => State == PlayerState.Playing ? PlayerState.Playing : State,
            _ => _media.Source is null ? PlayerState.Stopped : PlayerState.Paused
        };
    }

    // The song after this one is fetched next, so playback continues without a gap for the download.
    private void PrefetchNext()
    {
        var next = _index + 1 < _queue.Count ? _queue[_index + 1] : Repeat == RepeatMode.All && _queue.Count > 0 ? _queue[0] : null;
        if (next?.ToDownload() is { } request && LocalFile(next) is null)
        {
            App.Downloads.Enqueue([request]);
            App.Downloads.Prioritize(request.TrackId);
        }
    }

    private void QueueDownloads()
    {
        var upcoming = _queue.Skip(Math.Max(0, _index)).Concat(_queue.Take(Math.Max(0, _index)));
        Enqueue(upcoming.ToArray(), prioritize: false);
    }

    private static void Enqueue(IReadOnlyList<Song> songs, bool prioritize)
    {
        var requests = songs.Where(song => LocalFile(song) is null).Select(song => song.ToDownload()).OfType<DownloadRequest>().ToArray();
        if (requests.Length > 0) App.Downloads.Enqueue(requests, prioritize);
    }

    // ---- session ----

    private sealed record Session(List<Song> Queue, List<Song>? Unshuffled, int Index, double Position, RepeatMode Repeat,
        double Volume, string? Source);

    public void Save()
    {
        if (_restoring) return;
        try
        {
            var session = new Session([.. _queue], _unshuffled is null ? null : [.. _unshuffled], _index,
                _media.PlaybackSession.Position.TotalSeconds, Repeat, _media.Volume, Source);
            Directory.CreateDirectory(Path.GetDirectoryName(_sessionPath)!);
            var temporary = _sessionPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(session));
            File.Move(temporary, _sessionPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Restores the last queue, paused where it was.
    public void Restore()
    {
        try
        {
            if (!File.Exists(_sessionPath)) return;
            var session = JsonSerializer.Deserialize<Session>(File.ReadAllText(_sessionPath));
            if (session is null || session.Queue.Count == 0) return;
            _restoring = true;
            _queue.AddRange(session.Queue);
            _unshuffled = session.Unshuffled;
            _index = Math.Clamp(session.Index, 0, _queue.Count - 1);
            Repeat = session.Repeat;
            Source = session.Source;
            _media.Volume = session.Volume is > 0 and <= 1 ? session.Volume : 1;
            _resumeAt = TimeSpan.FromSeconds(session.Position);
            QueueChanged?.Invoke();
            if (Current is { } song && LocalFile(song) is not null) StartCurrent(autoPlay: false);
            else { State = PlayerState.Paused; Changed?.Invoke(); }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        finally { _restoring = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Save();
        _disposed = true;
        _saveTimer.Stop();
        _media.Dispose();
    }
}
