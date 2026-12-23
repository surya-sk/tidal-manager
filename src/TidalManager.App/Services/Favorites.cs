using TidalManager.Tidal;

namespace TidalManager.App.Services;

// The user's TIDAL favourites (My Collection). IDs are loaded once and kept in step with changes.
public sealed class Favorites
{
    private readonly Dictionary<FavoriteKind, List<string>> _ids = [];
    private readonly Dictionary<FavoriteKind, Task> _loading = [];

    public event Action<FavoriteKind>? Changed;

    public async Task<IReadOnlyList<string>> IdsAsync(FavoriteKind kind, CancellationToken ct = default)
    {
        if (_ids.TryGetValue(kind, out var known)) return known;
        if (!_loading.TryGetValue(kind, out var loading))
            _loading[kind] = loading = LoadAsync(kind);
        try { await loading.WaitAsync(ct); }
        catch { _loading.Remove(kind); throw; }
        return _ids.GetValueOrDefault(kind) ?? [];
    }

    public bool Contains(FavoriteKind kind, string id) => _ids.TryGetValue(kind, out var ids) && ids.Contains(id);

    public async Task<bool> ToggleAsync(FavoriteKind kind, string id)
    {
        var ids = (await IdsAsync(kind)).ToList();
        var add = !ids.Contains(id);
        await App.Catalog.SetFavoriteAsync(kind, id, add);
        if (add) _ids[kind].Insert(0, id);
        else _ids[kind].Remove(id);
        Changed?.Invoke(kind);
        return add;
    }

    public void Reset()
    {
        _ids.Clear();
        _loading.Clear();
    }

    private async Task LoadAsync(FavoriteKind kind) =>
        _ids[kind] = (await App.Catalog.GetFavoriteIdsAsync(kind)).ToList();
}
