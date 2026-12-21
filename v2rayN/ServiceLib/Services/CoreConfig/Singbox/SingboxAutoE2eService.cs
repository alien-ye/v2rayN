namespace ServiceLib.Services.CoreConfig;

public partial class CoreConfigSingboxService
{
    private void GenAutomaticRoutes(AutoE2ePlan plan)
    {
        // Only complete two-hop routes are selectable. No urltest group runs in parallel.
        var selector = new Outbound4Sbox
        {
            type = "selector",
            tag = Global.ProxyTag,
            outbounds = [],
            interrupt_exist_connections = false
        };
        var exitService = new CoreConfigSingboxService(context with { Node = plan.Exit });
        var outbounds = new List<BaseServer4Sbox> { selector };
        foreach (var front in plan.Fronts)
        {
            var tag = plan.Tag(front);
            var first = new CoreConfigSingboxService(context with { Node = front }).BuildProxyOutbound($"front-{tag}");
            var last = exitService.BuildProxyOutbound(tag);
            last.detour = first.tag;
            outbounds.Add(first);
            outbounds.Add(last);
            selector.outbounds.Add(tag);
        }
        FillRangeProxy(outbounds, _coreConfig);
    }

    private void GenProbeInbound(AutoE2ePlan plan)
    {
        // The running core handles probes even under TUN. An authenticated loopback
        // request pins one route without moving the live selector for other traffic.
        var probe = new Inbound4Sbox
        {
            type = "socks",
            tag = AutoE2ePlan.Inbound,
            listen = Global.Loopback,
            listen_port = plan.Port,
            users = []
        };
        var rules = new List<Rule4Sbox>();
        foreach (var front in plan.Fronts)
        {
            var tag = plan.Tag(front);
            probe.users.Add(new User4Sbox { username = tag, password = plan.Password });
            rules.Add(new Rule4Sbox
            {
                inbound = [probe.tag],
                auth_user = [tag],
                action = "route",
                outbound = tag
            });
        }
        rules.Add(new Rule4Sbox { inbound = [probe.tag], action = "reject" });
        _coreConfig.inbounds.Add(probe);
        _coreConfig.route.rules.InsertRange(0, rules);
    }
}
