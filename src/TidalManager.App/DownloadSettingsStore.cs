using System.Text.Json;
using TidalManager.Queue;

namespace TidalManager.App;

// OutputFolder is the permanent listening library. Everything the app downloads ends up there, and
// syncing to a player only ever copies from it.
internal sealed class DownloadSettingsStore(string path, string tiddlFolder)
{
    private const string DefaultTool = "tiddl";
    private static string DefaultOutputFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "tiddl");

    public event Action? Changed;

    public ExternalDownloadOptions Load()
    {
        ExternalDownloadOptions? options = null;
        try
        {
            if (File.Exists(path)) options = JsonSerializer.Deserialize<ExternalDownloadOptions>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        options ??= new(DefaultTool, DefaultOutputFolder);
        var tool = options.ToolPath;
        var oldName = string.IsNullOrWhiteSpace(tool) ? "" : Path.GetFileNameWithoutExtension(tool);
        if (string.IsNullOrWhiteSpace(tool) ||
            oldName.Equals("tdl", StringComparison.OrdinalIgnoreCase) ||
            oldName.Equals("tidal-dl-ng", StringComparison.OrdinalIgnoreCase))
            tool = DefaultTool;
        return options with
        {
            ToolPath = tool,
            OutputFolder = string.IsNullOrWhiteSpace(options.OutputFolder) ? DefaultOutputFolder : options.OutputFolder,
            Quality = ExternalCliDownloadService.Qualities.Contains(options.Quality) ? options.Quality : "high",
            ConfigFolder = tiddlFolder,
            // The library is permanent: syncing never deletes from it.
            DeleteAfterSync = false
        };
    }

    public void Save(ExternalDownloadOptions options)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(options with { DeleteAfterSync = false, ConfigFolder = null }));
        Changed?.Invoke();
    }
}
