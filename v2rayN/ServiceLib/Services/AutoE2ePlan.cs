namespace ServiceLib.Services;

// Snapshot of the active group. Never re-resolve a profile while its core is running.
public sealed class AutoE2ePlan
{
    public const string Inbound = "e2e-probe";
    public required ProfileItem Exit { get; init; }
    public required List<ProfileItem> Fronts { get; init; }
    public required int Port { get; init; }
    public string Password { get; } = Guid.NewGuid().ToString("N");

    public static string Text(string suffix) => ResUI.ResourceManager.GetString("E2e" + suffix, ResUI.Culture)!;

    public string Tag(ProfileItem front)
    {
        var pair = JsonSerializer.SerializeToUtf8Bytes(new[] { front.IndexId, Exit.IndexId });
        return $"e2e-{Convert.ToHexString(SHA256.HashData(pair))[..16]}";
    }

    public static async Task<AutoE2ePlan?> ResolveAsync(CoreConfigContext context)
    {
        var group = context.Node;
        if (context.RunCoreType != ECoreType.sing_box || group.ConfigType != EConfigType.PolicyGroup
            || context.FullConfigTemplate?.Enabled == true)
        {
            return null;
        }

        var sub = await AppManager.Instance.GetSubItem(group.Subid);
        if (sub == null || sub.NextProfile.IsNullOrEmpty() || !sub.PrevProfile.IsNullOrEmpty())
        {
            return null;
        }
        var matches = await SQLiteHelper.Instance.TableAsync<ProfileItem>()
            .Where(p => p.Remarks == sub.NextProfile).Take(2).ToListAsync();
        if (matches.Count != 1 || !E2eRoute.CanUse(matches[0], ECoreType.sing_box))
        {
            return null;
        }

        var exit = matches[0];
        var (_, validation) = await CoreConfigContextBuilder.ResolveNodeAsync(context, exit, false);
        if (!validation.Success)
        {
            return null;
        }
        var fronts = CollectFronts(group, exit, context.AllProxiesMap);
        if (fronts.Count == 0)
        {
            return null;
        }
        return new AutoE2ePlan
        {
            Exit = exit,
            Fronts = fronts,
            Port = Utils.GetFreePort(AppManager.Instance.GetLocalPort(EInboundProtocol.speedtest))
        };
    }

    public static List<ProfileItem> CollectFronts(ProfileItem group, ProfileItem exit,
        IReadOnlyDictionary<string, ProfileItem> profiles)
    {
        var visited = new HashSet<string> { exit.IndexId };
        List<ProfileItem> Visit(ProfileItem item)
        {
            if (!visited.Add(item.IndexId))
            {
                return [];
            }
            if (item.ConfigType != EConfigType.PolicyGroup)
            {
                return E2eRoute.CanUse(item, ECoreType.sing_box) ? [item] : [];
            }

            // Interleave child groups so a large subscription cannot monopolize the first rounds.
            var children = Utils.String2List(item.GetProtocolExtra().ChildItems) ?? [];
            return children.Where(profiles.ContainsKey).SelectMany(id =>
                    Visit(profiles[id]).Select((node, position) => (node, position)))
                .OrderBy(pair => pair.position).Select(pair => pair.node).ToList();
        }

        return Visit(group);
    }
}
