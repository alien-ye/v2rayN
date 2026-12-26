using ServiceLib.Tests.CoreConfig;

namespace ServiceLib.Tests.Handler;

public class ClashSubscriptionTests
{
    private const string Feed = """
        mixed-port: 9080
        external-controller: 127.0.0.1:9090
        proxies:
          - {name: '東 01', type: vmess, server: a.example.com, port: 443, uuid: 00000000-0000-0000-0000-000000000001, alterId: 1, cipher: auto, tls: true, skip-cert-verify: false, udp: true}
          - name: West
            type: vmess
            server: b.example.com
            port: '80'
            uuid: 00000000-0000-0000-0000-000000000002
            tls: false
        proxy-groups:
          - {name: ABC, type: select, proxies: ['東 01', West]}
        rules:
          - MATCH,ABC
        """;

    [Test]
    public async Task ReadOnlyProxies_KeepVmessFieldsAndDefaultTransport()
    {
        var nodes = ClashFmt.ResolveProxies("\uFEFF" + Feed, out var total);
        await total.Should().BeEqualTo(2);
        await nodes.Should().HaveCount(2);
        await nodes[0].Remarks.Should().BeEqualTo("東 01");
        await nodes[0].Address.Should().BeEqualTo("a.example.com");
        await nodes[0].GetProtocolExtra().AlterId.Should().BeEqualTo("1");
        await nodes[0].GetProtocolExtra().VmessSecurity.Should().BeEqualTo("auto");
        await nodes[0].GetNetwork().Should().BeEqualTo(Global.DefaultNetwork);
        await nodes[0].StreamSecurity.Should().BeEqualTo(Global.StreamSecurity);
        await nodes[0].GetAllowInsecure().Should().BeFalse();
        await nodes[1].StreamSecurity.Should().BeEqualTo("");
        await nodes[1].Port.Should().BeEqualTo(80);
        await nodes.All(n => n.IsValid()).Should().BeTrue();
    }

    [Test]
    public async Task ReadMixedNodes_SkipUnsupportedOptionsWithoutDowngrading()
    {
        const string content = """
            proxies:
              - {name: w, type: vless, server: a.example.com, port: 443, uuid: 00000000-0000-0000-0000-000000000001, network: ws, tls: true, servername: s.example.com, ws-opts: {path: /ws, headers: {Host: h.example.com}}}
              - {name: g, type: trojan, server: b.example.com, port: 443, password: test, network: grpc, grpc-opts: {grpc-service-name: demo}, alpn: [h2]}
              - {name: s, type: ss, server: c.example.com, port: 1234, password: test, cipher: aes-128-gcm}
              - {name: plugin, type: ss, server: c.example.com, port: 1234, password: test, cipher: aes-128-gcm, plugin: obfs}
              - {name: chained, type: trojan, server: c.example.com, port: 443, password: test, dialer-proxy: w}
              - {name: bad, type: vmess, server: c.example.com, port: 443, uuid: invalid}
              - {name: port, type: trojan, server: c.example.com, port: 65536, password: test}
              - {name: unsupported, type: trojan, server: c.example.com, port: 443, password: test, network: http}
              - {name: direct, type: direct}
            """;
        var nodes = ClashFmt.ResolveProxies(content, out var total);
        await total.Should().BeEqualTo(9);
        await nodes.Should().HaveCount(3);
        await nodes[0].Sni.Should().BeEqualTo("s.example.com");
        await nodes[0].GetTransportExtra().Host.Should().BeEqualTo("h.example.com");
        await nodes[0].GetTransportExtra().Path.Should().BeEqualTo("/ws");
        await nodes[1].GetTransportExtra().GrpcServiceName.Should().BeEqualTo("demo");
        await nodes[1].Alpn.Should().BeEqualTo("h2");
        await nodes[1].StreamSecurity.Should().BeEqualTo("tls");
        await nodes[2].GetProtocolExtra().SsMethod.Should().BeEqualTo("aes-128-gcm");
    }

    [Test]
    public async Task Migration_DefaultsToFullConfig()
    {
        using var db = new SQLiteConnection(":memory:", false);
        db.Execute("CREATE TABLE SubItem (Id TEXT PRIMARY KEY)");
        db.Execute("INSERT INTO SubItem (Id) VALUES ('legacy')");
        db.CreateTable<SubItem>();
        await db.Find<SubItem>("legacy").ImportClashProxies.Should().BeFalse();
    }

    [Test]
    public async Task Refresh_KeepUniqueIdsManualEntriesAndLastGoodSnapshot()
    {
        var config = CoreConfigTestFactory.CreateConfig();
        var db = SQLiteHelper.Instance;
        db.CreateTable<SubItem>();
        db.CreateTable<ProfileItem>();
        var sub = new SubItem { Id = Utils.GetGuid(), Remarks = "example" };
        await db.ReplaceAsync(sub);
        sub.ImportClashProxies = true;
        await ConfigHandler.AddSubItem(config, sub);
        var saved = await AppManager.Instance.GetSubItem(sub.Id);
        await saved!.ImportClashProxies.Should().BeTrue();
        var manual = new ProfileItem { IndexId = Utils.GetGuid(), Subid = sub.Id, IsSub = false, Remarks = "東 01" };
        await db.ReplaceAsync(manual);
        var first = await ConfigHandler.ImportClashProxies(config, saved, Feed);
        await first.Imported.Should().BeEqualTo(2);
        var id = (await AppManager.Instance.ProfileItems(sub.Id))!.Single(p => p.IsSub && p.Remarks == manual.Remarks).IndexId;
        saved.Filter = "^東";
        var next = await ConfigHandler.ImportClashProxies(config, saved, Feed.Replace("a.example.com", "new.example.com"));
        await next.Imported.Should().BeEqualTo(1);
        await next.Total.Should().BeEqualTo(2);

        foreach (var invalid in new[] { "proxies: [", "proxies: []", "error", "proxies: [{type: direct}]", Feed })
        {
            saved.Filter = "^no-match$";
            var failed = await ConfigHandler.ImportClashProxies(config, saved, invalid);
            await failed.Imported.Should().BeEqualTo(0);
        }
        var profiles = await AppManager.Instance.ProfileItems(sub.Id);
        await profiles!.Should().HaveCount(2);
        await E2eRoute.CanUse(profiles.Single(p => p.IsSub), ECoreType.sing_box).Should().BeTrue();
        await profiles.Single(p => p.IsSub).IndexId.Should().BeEqualTo(id);
        await profiles.Single(p => p.IsSub).Address.Should().BeEqualTo("new.example.com");
        await profiles.Single(p => !p.IsSub).IndexId.Should().BeEqualTo(manual.IndexId);
    }

    [Test]
    public async Task SubscriptionUpdate_UsesOriginalQueryAndDoesNotEchoResponses()
    {
        var config = CoreConfigTestFactory.CreateConfig();
        await CertPemManager.Instance.Init(config);
        var db = SQLiteHelper.Instance;
        db.CreateTable<SubItem>();
        db.CreateTable<ProfileItem>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        const string path = "/sub?clash=3&extend=1";
        var sub = new SubItem
        {
            Id = Utils.GetGuid(),
            Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{path}",
            Remarks = "test",
            ImportClashProxies = true
        };
        await db.ReplaceAsync(sub);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var response in new[] { Feed, "invalid-response-marker" })
        {
            List<string> messages = [];
            var changed = false;
            var update = SubscriptionHandler.UpdateProcess(config, sub.Id, false, (refresh, message) =>
            {
                messages.Add(message);
                changed |= refresh;
                return Task.CompletedTask;
            });
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            var request = await reader.ReadLineAsync(timeout.Token);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token)))
            {
            }
            var bytes = Encoding.UTF8.GetBytes(response);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), timeout.Token);
            await stream.WriteAsync(bytes, timeout.Token);
            await update.WaitAsync(timeout.Token);
            await request!.Split(' ')[1].Should().BeEqualTo(path);
            await changed.Should().BeEqualTo(response == Feed);
            await messages.Any(m => m.Contains(response) || m.Contains(path)).Should().BeFalse();
            await (await AppManager.Instance.ProfileItems(sub.Id))!.Should().HaveCount(2);
        }
    }
}
