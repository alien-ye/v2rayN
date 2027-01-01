namespace ServiceLib.Services;

// Build once for the running core snapshot. Include siblings outside group filters
// so that a manual selection and an automatic group resolve duplicates identically.
public sealed class E2eProfileMap
{
    private readonly Dictionary<string, object> _identities = new();
    private readonly HashSet<string> _checked = [];

    private static bool Subscribed(ProfileItem p) =>
        p.IsSub && !string.IsNullOrWhiteSpace(p.Subid) && !string.IsNullOrWhiteSpace(p.Remarks);

    private static string NormalizeName(string name) =>
        Regex.Replace(name.Normalize(NormalizationForm.FormKC).Trim(), @"\s+", " ").ToUpperInvariant();

    private E2eProfileMap(IEnumerable<ProfileItem> profiles)
    {
        var named = profiles.Where(Subscribed).GroupBy(p => new
        {
            p.Subid,
            p.ConfigType,
            Name = NormalizeName(p.Remarks)
        });
        foreach (var group in named)
        {
            if (group.Count() == 1)
            {
                _identities[group.First().IndexId] = group.Key;
                continue;
            }

            foreach (var endpoint in group.GroupBy(p => new { Host = p.Address.Trim().ToUpperInvariant(), p.Port }))
            {
                if (endpoint.Count() == 1)
                {
                    _identities[endpoint.First().IndexId] = new { Node = group.Key, Endpoint = endpoint.Key };
                }
            }
        }
    }

    public static async Task<E2eProfileMap> CreateAsync(IEnumerable<ProfileItem> profiles)
    {
        var nodes = profiles.Where(Subscribed).DistinctBy(p => p.IndexId).ToList();
        var ids = nodes.Select(p => p.Subid).Distinct().ToList();
        foreach (var chunk in ids.Chunk(Global.SqliteMaxBatchSize))
        {
            // sqlite-net translates List.Contains directly. Array.Contains can bind to a span conversion.
            var subscriptions = chunk.ToList();
            var siblings = await SQLiteHelper.Instance.TableAsync<ProfileItem>()
                .Where(p => p.IsSub && subscriptions.Contains(p.Subid)).ToListAsync();
            nodes.AddRange(siblings);
        }
        return new E2eProfileMap(nodes.DistinctBy(p => p.IndexId));
    }

    // Upgrade exact digests while the original profiles are still available. Move
    // overall and all eight time windows together, including unprobed candidates.
    internal async Task MigrateHistoryAsync(Dictionary<string, (ProfileItem Front, ECoreType Core)> candidates,
        ProfileItem exit, SpeedTestItem settings, CancellationToken ct)
    {
        if (_identities.Count == 0)
        {
            return;
        }
        var db = SQLiteHelper.Instance;
        foreach (var chunk in candidates.Keys.Where(k => !_checked.Contains(k)).Chunk(Global.SqliteMaxBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var legacy = new Dictionary<string, string>();
            foreach (var key in chunk)
            {
                var (front, core) = candidates[key];
                var old = E2eRoute.Key(front, exit, core, settings);
                if (old != key)
                {
                    legacy[old] = key;
                }
            }
            var keys = legacy.Keys.ToList();
            if (keys.Count > 0)
            {
                var rows = await db.TableAsync<E2eRouteHistory>().Where(h => keys.Contains(h.RouteKey)).ToListAsync();
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var old = row.RouteKey;
                    await db.ExecuteAsync("UPDATE OR IGNORE E2eWebHistory SET RouteKey = ? || substr(RouteKey, ?) "
                        + "WHERE RouteKey = ? OR RouteKey GLOB ?", legacy[old], old.Length + 1, old, old + ":[0-7]");
                }
            }
            _checked.UnionWith(chunk);
        }
    }

    internal object Identity(ProfileItem profile) => _identities.GetValueOrDefault(profile.IndexId) ?? profile;
}
