namespace ServiceLib.Services;

public static class E2eSubscriptionSync
{
    // Only repair policy trees used by automatic routing. Removing a missing
    // hop from a fixed chain could silently change the intended path.
    public static List<ProfileItem> Repair(List<ProfileItem> profiles, HashSet<string> subscriptions)
    {
        var index = profiles.ToDictionary(p => p.IndexId);
        var changed = new List<ProfileItem>();
        var visited = new HashSet<string>();
        void Visit(ProfileItem group)
        {
            if (group.ConfigType != EConfigType.PolicyGroup || !visited.Add(group.IndexId))
            {
                return;
            }

            var extra = group.GetProtocolExtra();
            var children = Utils.String2List(extra.ChildItems) ?? [];
            var kept = children.Where(index.ContainsKey).ToList();
            var missing = !string.IsNullOrEmpty(extra.SubChildItems) && !subscriptions.Contains(extra.SubChildItems);
            if (missing || kept.Count != children.Count)
            {
                group.SetProtocolExtra(extra with
                {
                    ChildItems = Utils.List2String(kept),
                    SubChildItems = missing ? null : extra.SubChildItems
                });
                changed.Add(group);
            }
            foreach (var id in kept)
            {
                Visit(index[id]);
            }
        }

        foreach (var group in profiles.Where(p => p.ConfigType == EConfigType.PolicyGroup
            && p.GetProtocolExtra().MultipleLoad == EMultipleLoad.AutoE2e))
        {
            Visit(group);
        }
        return changed;
    }

    internal static async Task RepairAsync()
    {
        var subs = await AppManager.Instance.SubItems();
        var profiles = await AppManager.Instance.ProfileItems("");
        if (subs == null || profiles == null)
        {
            return;
        }
        var profilesById = profiles.ToDictionary(p => p.IndexId, p => p.ProtoExtra);
        foreach (var group in Repair(profiles, subs.Select(s => s.Id).ToHashSet()))
        {
            // Do not overwrite concurrent edits or write expanded runtime children.
            var original = profilesById[group.IndexId];
            await SQLiteHelper.Instance.ExecuteAsync(
                "UPDATE ProfileItem SET ProtoExtra = ? WHERE IndexId = ? AND ProtoExtra = ?",
                group.ProtoExtra, group.IndexId, original);
        }
    }

    public static ProfileItem? Pick(IEnumerable<E2eRoute> routes, string? previousId, long now, WebRouteSettings settings)
    {
        return routes.OrderBy(r => r.RetryAt > now)
            .ThenByDescending(r => r.Front.IndexId == previousId)
            .ThenBy(r => r.RankCost(settings))
            .Select(r => r.Front).FirstOrDefault();
    }
}
