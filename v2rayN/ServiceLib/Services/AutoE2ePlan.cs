namespace ServiceLib.Services;

public sealed record WebRouteSource(string Subscription, string PolicyGroup, bool Monthly)
{
    public static WebRouteSource Unknown { get; } = new("", "", false);

    public static WebRouteSource From(string? subscription, IEnumerable<string> groups)
    {
        static string Clean(string? value) => value?.Replace('\r', ' ').Replace('\n', ' ').Trim() ?? "";
        static bool HasLabel(string value, string label) =>
            Regex.IsMatch(value, $@"^[【\[]?{label}(?:$|[】\]\s:：|_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var names = groups.Select(Clean).Where(n => n.Length > 0).Distinct().ToList();
        var sub = Clean(subscription);
        var labels = names.Append(sub).ToList();
        // Only user-controlled names determine billing. Conflicting labels cancel the preference.
        var monthly = labels.Any(n => HasLabel(n, "(?:月付|monthly)"))
            && !labels.Any(n => HasLabel(n, "(?:不限时|不限期|payg)"));
        return new(sub, string.Join(" / ", names), monthly);
    }
}

// Snapshot of the active group. Never re-resolve a profile while its core is running.
public sealed class AutoE2ePlan
{
    public const string Inbound = "e2e-probe";
    public required ProfileItem Exit { get; init; }
    public required List<ProfileItem> Fronts { get; init; }
    public IReadOnlyDictionary<string, WebRouteSource> Sources { get; init; } = new Dictionary<string, WebRouteSource>();
    internal HashSet<string> GroupSubscriptions { get; init; } = [];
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
        var groups = new Dictionary<string, List<string>>();
        var fronts = CollectFronts(group, exit, context.AllProxiesMap, groups);
        if (fronts.Count == 0)
        {
            return null;
        }
        var subscriptions = (await AppManager.Instance.SubItems() ?? []).ToDictionary(s => s.Id, s => s.Remarks);
        return new AutoE2ePlan
        {
            Exit = exit,
            Fronts = fronts,
            GroupSubscriptions = context.AllProxiesMap.Values.Where(p => p.ConfigType == EConfigType.PolicyGroup)
                .Select(p => p.Subid).ToHashSet(),
            Sources = fronts.ToDictionary(f => f.IndexId, f => WebRouteSource.From(
                subscriptions.GetValueOrDefault(f.Subid ?? ""), groups[f.IndexId])),
            Port = Utils.GetFreePort(AppManager.Instance.GetLocalPort(EInboundProtocol.speedtest))
        };
    }

    public static List<ProfileItem> CollectFronts(ProfileItem group, ProfileItem exit,
        IReadOnlyDictionary<string, ProfileItem> profiles, Dictionary<string, List<string>>? groups = null)
    {
        var visited = new HashSet<string> { exit.IndexId };
        List<ProfileItem> Visit(ProfileItem item, string parent)
        {
            if (groups != null && item.ConfigType != EConfigType.PolicyGroup && item.IndexId != exit.IndexId)
            {
                if (!groups.TryGetValue(item.IndexId, out var names))
                {
                    groups[item.IndexId] = names = [];
                }
                names.Add(parent);
            }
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
                    Visit(profiles[id], item.Remarks).Select((node, position) => (node, position)))
                .OrderBy(pair => pair.position).Select(pair => pair.node).ToList();
        }

        return Visit(group, "");
    }
}
