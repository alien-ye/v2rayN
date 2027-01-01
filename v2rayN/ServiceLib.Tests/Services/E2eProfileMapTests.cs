using ServiceLib.Tests.CoreConfig;

namespace ServiceLib.Tests.Services;

[NotInParallel]
public class E2eProfileMapTests
{
    private const ECoreType Core = ECoreType.sing_box;
    private readonly SpeedTestItem _settings = CoreConfigTestFactory.CreateConfig(Core).SpeedTestItem;

    private static ProfileItem Node(string sub, string name)
    {
        var node = CoreConfigTestFactory.CreateSocksNode(Core, Guid.NewGuid().ToString("N"), name);
        node.Subid = sub;
        node.IsSub = true;
        return node;
    }

    [Test]
    public async Task Refresh_ShouldKeepLegacyHistoryForAllPeriodsAndGlobalCooldownAcrossReloads()
    {
        var db = SQLiteHelper.Instance;
        db.CreateTable<ProfileItem>();
        db.CreateTable<E2eRouteHistory>();
        var sub = Guid.NewGuid().ToString("N");
        var front = Node(sub, "  US   ０１ ");
        var exit = Node(sub + "-exit", "exit");
        exit.Port = 2080;
        await db.InsertAllAsync(new[] { front, exit });
        var local = DateTimeOffset.Now;
        var now = local.ToUnixTimeSeconds();
        var oldKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            front,
            exit,
            core = Core,
            _settings.SpeedPingTestUrl
        })));
        var overall = new E2eRouteHistory { RouteKey = oldKey };
        for (var i = 0; i < 10; i++)
        {
            overall.Record(now, 0, false);
        }
        await db.ReplaceAsync(overall);
        for (var i = 0; i < 8; i++)
        {
            var period = new E2eRouteHistory { RouteKey = $"{oldKey}:{i}" };
            period.Record(now, 100 + i, false);
            await db.ReplaceAsync(period);
        }

        async Task<E2eRoute> Reload(DateTimeOffset time) =>
            (await E2eSpeedtestService.LoadRoutesAsync([front], exit, _settings, Core, time, default)).Single();
        var before = await Reload(local);
        await before.Overall!.Samples.Should().BeEqualTo(10);
        await (before.Overall.RouteKey != oldKey).Should().BeTrue();
        await db.DeleteAsync(front);
        await db.DeleteAsync(exit);
        front = Node(sub, "us 01");
        front.Address = "replacement.example";
        front.Password = "rotated";
        exit = Node(sub + "-exit", "exit");
        exit.Port = 2080;
        await db.InsertAllAsync(new[] { front, exit });
        for (var i = 0; i < 8; i++)
        {
            var time = local.AddHours(i * 3);
            var after = await Reload(time);
            await after.Front.IndexId.Should().BeEqualTo(front.IndexId);
            await after.Overall!.RouteKey.Should().BeEqualTo(before.Overall.RouteKey);
            await after.History.TypicalMs.Should().BeEqualTo(100d + (time.Hour / 3));
            await after.RetryAt.Should().BeEqualTo(now + (48 * 3600));
        }
        var afterExpiry = await Reload(local.AddHours(48));
        await new WebRoutePolicy().Select([afterExpiry], now + (48 * 3600)).Count.Should().BeEqualTo(1);
    }

    [Test]
    public async Task Mapping_ShouldIsolateSubscriptionsProtocolsNumbersAndManualProfiles()
    {
        SQLiteHelper.Instance.CreateTable<ProfileItem>();
        var sub = Guid.NewGuid().ToString("N");
        var exit = Node("", "exit");
        async Task<string> Key(ProfileItem front) =>
            E2eRoute.Key(front, exit, Core, _settings, await E2eProfileMap.CreateAsync([front, exit]));
        var key = await Key(Node(sub, "Asia 01"));
        await (key != await Key(Node("other-" + sub, "Asia 01"))).Should().BeTrue();
        await (key != await Key(Node(sub, "Asia 02"))).Should().BeTrue();
        var changed = Node(sub, "Asia 01");
        changed.ConfigType = EConfigType.VLESS;
        await (key != await Key(changed)).Should().BeTrue();
        changed.ConfigType = EConfigType.SOCKS;
        changed.IsSub = false;
        await (await Key(changed)).Should().BeEqualTo(E2eRoute.Key(changed, exit, Core, _settings));
        await (await Key(Node(sub, "")) != await Key(Node(sub, ""))).Should().BeTrue();
    }

    [Test]
    public async Task DuplicateNames_ShouldUseEndpointEvenWhenOnlyOneSiblingIsSelected()
    {
        var db = SQLiteHelper.Instance;
        db.CreateTable<ProfileItem>();
        var sub = Guid.NewGuid().ToString("N");
        var exit = Node("", "exit");
        var a = Node(sub, "US");
        var b = Node(sub, "us");
        b.Port++;
        await db.InsertAllAsync(new[] { a, b });
        string Key(ProfileItem item, E2eProfileMap map) => E2eRoute.Key(item, exit, Core, _settings, map);
        var together = await E2eProfileMap.CreateAsync([a, b]);
        await (Key(a, together) != Key(b, together)).Should().BeTrue();
        await Key(a, await E2eProfileMap.CreateAsync([a])).Should().BeEqualTo(Key(a, together));
        await db.DeleteAsync(a);
        var updated = Node(sub, "US");
        await Key(updated, await E2eProfileMap.CreateAsync([updated])).Should().BeEqualTo(Key(a, together));
        var same = Node(sub, "US");
        var ambiguous = await E2eProfileMap.CreateAsync([updated, same]);
        await (Key(updated, ambiguous) != Key(same, ambiguous)).Should().BeTrue();
    }
}
