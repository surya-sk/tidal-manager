using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidalManager.Queue;

public sealed record TiddlOutcome(int ExitCode, IReadOnlyList<string> Lines);

public sealed class TiddlNotSignedInException() :
    Exception("tiddl isn't signed in to TIDAL. Sign in from settings (downloads → sign in to tiddl).");

// tiddl-specific pieces: per-track downloads into a staging folder, its config and its sign-in.
public sealed partial class ExternalCliDownloadService
{
    // "{artist}/{album}/1-03 Title (Version) [12345]": the TIDAL id in the name makes every download
    // identifiable without guessing from tags.
    public const string FileTemplate = "{album.artist}/{album.title}/{item.volume}-{item.number:02d} {item.title_version} [{item.id}]";

    public static readonly IReadOnlyList<string> Qualities = ["low", "normal", "high", "max"];

    // Downloads one track into staging. tiddl skips it if the same file already exists in the library
    // (scan path); nothing is written to the library by tiddl itself.
    public async Task<TiddlOutcome> DownloadTrackAsync(ExternalDownloadOptions options, string trackId, string stagingFolder,
        IProgress<string>? output = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.OutputFolder))
            throw new DownloadBackendNotConfiguredException("Set the library folder in settings.");
        if (!trackId.All(char.IsAsciiDigit)) throw new ArgumentException("Not a TIDAL track id.", nameof(trackId));
        if (options.ConfigFolder is { } config && !IsSignedIn(config)) throw new TiddlNotSignedInException();
        var library = Path.GetFullPath(options.OutputFolder);
        Directory.CreateDirectory(library);
        Directory.CreateDirectory(stagingFolder);
        var quality = Qualities.Contains(options.Quality) ? options.Quality : "high";
        return await RunAsync(options, ["download", "--track-quality", quality, "--path", Path.GetFullPath(stagingFolder),
            "--scan-path", library, "--output", FileTemplate, "url", TrackUrl(trackId)], output, cancellationToken);
    }

    // Device sign-in: tiddl prints a link.tidal.com address that the user opens to approve.
    public async Task SignInAsync(ExternalDownloadOptions options, Action<Uri> openVerification,
        IProgress<string>? output = null, CancellationToken cancellationToken = default)
    {
        if (options.ConfigFolder is null) throw new InvalidOperationException("tiddl's folder isn't set.");
        var opened = false;
        var lines = new Progress<string>(line =>
        {
            output?.Report(line);
            if (!opened && VerificationLink().Match(line) is { Success: true } match &&
                Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) && uri.Host.EndsWith("tidal.com", StringComparison.OrdinalIgnoreCase))
            {
                opened = true;
                openVerification(uri);
            }
        });
        var outcome = await RunAsync(options, ["auth", "login", "--no-browser"], lines, cancellationToken);
        if (!IsSignedIn(options.ConfigFolder))
            throw new InvalidOperationException("tiddl sign-in didn't finish. " + string.Join(" ", outcome.Lines.TakeLast(2)));
    }

    public async Task SignOutAsync(ExternalDownloadOptions options, CancellationToken cancellationToken = default)
    {
        await RunAsync(options, ["auth", "logout"], null, cancellationToken);
    }

    [GeneratedRegex(@"https://\S*tidal\.com/[^\s'""]+")]
    private static partial Regex VerificationLink();

    public static bool IsSignedIn(string configFolder)
    {
        try
        {
            var path = Path.Combine(configFolder, "auth.json");
            if (!File.Exists(path)) return false;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            return json.RootElement.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String &&
                   token.GetString()!.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    // tiddl's config for this app: embed the cover and lyrics, and save synced lyrics beside each track.
    public static void WriteConfig(string configFolder)
    {
        Directory.CreateDirectory(configFolder);
        const string config = """
            # Written by Tidal Manager. Downloads go to a staging folder first; see the app's settings.
            [metadata]
            enable = true
            lyrics = true
            cover = true

            [download]
            threads_count = 1
            write_lrc_file = true
            """;
        var path = Path.Combine(configFolder, "config.toml");
        if (!File.Exists(path) || File.ReadAllText(path) != config) File.WriteAllText(path, config);
    }

    private static void PrepareEnvironment(ProcessStartInfo startInfo, ExternalDownloadOptions options)
    {
        // tiddl is Python: with redirected output it would otherwise encode with the ANSI code page
        // and crash on track names outside it.
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";
        // Plain output: rich's live panels are meant for terminals.
        startInfo.Environment["TERM"] = "dumb";
        startInfo.Environment["NO_COLOR"] = "1";
        startInfo.Environment["COLUMNS"] = "200";
        if (options.ConfigFolder is { } config)
        {
            WriteConfig(config);
            startInfo.Environment["TIDDL_PATH"] = config;
        }
        // ffmpeg installed by winget lives in a folder an already-running app may not have on PATH yet.
        var path = startInfo.Environment.TryGetValue("PATH", out var current) ? current ?? "" : "";
        var extra = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? ""
        };
        startInfo.Environment["PATH"] = string.Join(Path.PathSeparator, new[] { path }.Concat(extra).Where(part => part.Length > 0));
    }

    // pip installs scripts here when its folder is not on PATH (the common "--user" case).
    private static IEnumerable<string> PythonScriptFolders()
    {
        foreach (var root in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Python"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python")
                 })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var version in Directory.EnumerateDirectories(root, "Python3*").OrderDescending())
                yield return Path.Combine(version, "Scripts");
        }
    }

    private static async Task<TiddlOutcome> RunAsync(ExternalDownloadOptions options, IReadOnlyList<string> arguments,
        IProgress<string>? output, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.ToolPath))
            throw new DownloadBackendNotConfiguredException("Set the tiddl command in settings.");
        var toolPath = ResolveExecutable(options.ToolPath);
        var startInfo = new ProcessStartInfo(toolPath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        PrepareEnvironment(startInfo, options);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Could not start tiddl: {toolPath}");
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Could not start tiddl '{toolPath}': {ex.Message}", ex);
        }
        process.StandardInput.Close();
        var lines = new Queue<string>();
        var stdout = ReadLinesAsync(process.StandardOutput, lines, output, CancellationToken.None);
        var stderr = ReadLinesAsync(process.StandardError, lines, output, CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        lock (lines) return new(process.ExitCode, lines.ToArray());
    }
}
