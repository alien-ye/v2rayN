namespace ServiceLib.Tests.Services;

public class WebTrafficStallTests
{
    private readonly WebTrafficStall _monitor = new();
    private static readonly WebStallSettings Defaults = new();
    private static List<WebTrafficDelta> Burst(string tag = "a") =>
        Enumerable.Range(1, 5).Select(i => new WebTrafficDelta(tag, $"site{i}.example", 3, 20, 0)).ToList();

    private WebStallEvidence? Tick(int second, List<WebTrafficDelta> rows, string? tag = "a", WebStallSettings? settings = null) =>
        _monitor.Observe(tag, rows, DateTimeOffset.UnixEpoch.AddSeconds(second), settings ?? Defaults, 3);

    [Test]
    public async Task OnlyActiveTrafficTriggersAfterFullWindowAndRespectsRecheck()
    {
        for (var t = 0; t <= 90; t += 3)
        {
            var result = Tick(t, [.. Burst(), new("direct", "direct.example", 1, 10, 100), new("old", "", 0, 0, 1)]);
            if (t is 30 or 90)
            {
                await result!.Connections.Should().BeEqualTo(150L);
                await result.Domains.Should().BeEqualTo(5);
                await JsonSerializer.Serialize(result).Contains("example").Should().BeFalse();
            }
            else
            {
                await result.Should().BeNull();
            }
        }
    }

    [Test]
    public async Task DownloadOnExistingConnectionRestartsWindow()
    {
        for (var t = 0; t <= 60; t += 3)
        {
            var rows = Burst();
            if (t == 30)
            {
                rows.Add(new("a", "", 0, 0, 1));
            }
            await (Tick(t, rows) != null).Should().BeEqualTo(t == 60);
        }
    }

    [Test]
    public async Task IdleSingleHostOldRouteAndExpiredBurstsCannotTrigger()
    {
        Tick(0, Burst());
        Tick(3, Burst());
        for (var t = 6; t <= 90; t += 3)
        {
            var rows = Burst("old");
            rows.Add(new("a", "", 100, 10, 0));
            rows.Add(new("a", "one.example", 20, 0, 0));
            rows.Add(new("a", $"existing{t}.example", 0, 10, 0));
            await Tick(t, rows, settings: Defaults with { MinConnections = 2000 }).Should().BeNull();
        }
        await Tick(93, []).Should().BeNull();
        for (var t = 96; t <= 135; t += 3)
        {
            await Tick(t, [.. Burst("old"), new("a", "one.example", 20, 0, 0), new("a", "", 100, 0, 0)]).Should().BeNull();
        }
    }

    [Test]
    public async Task FreshBaselineAfterGapSwitchDisableAndTuning()
    {
        for (var t = 0; t <= 129; t += 3)
        {
            if (t is >= 24 and < 36)
            {
                continue;
            }
            var tag = t < 60 ? "a" : "b";
            var opts = Defaults with { Enabled = t != 84, WindowSeconds = t < 108 ? 30 : 25 };
            await Tick(t, Burst(tag), tag, opts).Should().BeNull();
        }
    }

    [Test]
    public async Task LiveReloadRejectsInvalidSettingsAndPreservesFutureFields()
    {
        var path = Path.GetTempFileName();
        try
        {
            var file = new WebRouteSettingsFile(path);
            await File.WriteAllTextAsync(path, """{"TrafficStall":{"WindowSeconds":45,"Future":true}}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Applied);
            await file.Current.Live().Should().BeEqualTo(new WebRouteSettings().Live());
            await file.UnknownFields.Should().BeEqualTo(1);
            await File.WriteAllTextAsync(path, """{"TrafficStall":{"WindowSeconds":0}}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Invalid);
            await file.Current.TrafficStall.WindowSeconds.Should().BeEqualTo(45);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
