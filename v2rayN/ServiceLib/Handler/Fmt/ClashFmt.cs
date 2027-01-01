using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace ServiceLib.Handler.Fmt;

public class ClashFmt : BaseFmt
{
    public static ProfileItem? ResolveFull(string strData, string? subRemarks)
    {
        if (Contains(strData, "rules", "-port", "proxies"))
        {
            var fileName = WriteAllText(strData, "yaml");

            var profileItem = new ProfileItem
            {
                CoreType = ECoreType.mihomo,
                Address = fileName,
                Remarks = subRemarks ?? "clash_custom"
            };
            return profileItem;
        }

        return null;
    }

    // Only import explicit endpoints. Provider routes, groups and controller settings
    // must never become part of the local core configuration in this mode.
    public static List<ProfileItem> ResolveProxies(string content, out int total)
    {
        total = 0;
        var yaml = new YamlStream();
        try
        {
            yaml.Load(new StringReader(content.TrimStart('\uFEFF')));
        }
        catch (YamlException)
        {
            // Parser errors may include credentials from the offending line.
            return [];
        }

        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode root
            || Get(root, "proxies") is not YamlSequenceNode proxies)
        {
            return [];
        }

        total = proxies.Children.Count;
        List<ProfileItem> result = [];
        foreach (var proxy in proxies.Children.OfType<YamlMappingNode>())
        {
            if (ReadProxy(proxy) is { } profile && profile.IsValid())
            {
                result.Add(profile);
            }
        }
        return result;
    }

    private static YamlNode? Get(YamlMappingNode? map, string key)
        => map != null && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string? Scalar(YamlMappingNode? map, string key)
        => (Get(map, key) as YamlScalarNode)?.Value;

    private static ProfileItem? ReadProxy(YamlMappingNode proxy)
    {
        string? Field(string key) => Scalar(proxy, key);
        var name = Field("name")?.Trim();
        var server = Field("server")?.Trim();
        var type = Field("type")?.ToLowerInvariant();
        var network = Field("network")?.ToLowerInvariant() ?? "tcp";
        if (string.IsNullOrEmpty(name) || name.Any(char.IsControl)
            || string.IsNullOrEmpty(server) || Uri.CheckHostName(server) == UriHostNameType.Unknown
            || !ushort.TryParse(Field("port"), out var port) || port == 0
            || type is not ("vmess" or "vless" or "ss" or "trojan")
            || network is not ("tcp" or "ws" or "grpc")
            || !bool.TryParse(Field("tls") ?? (type == "trojan" ? "true" : "false"), out var tls)
            || !bool.TryParse(Field("skip-cert-verify") ?? "false", out var insecure)
            || type == "trojan" && !tls || type == "ss" && (tls || network != "tcp"))
        {
            return null;
        }

        // Do not flatten chained endpoints or silently drop plugins, certificate pins,
        // unsupported transports or other options that change how a connection is made.
        if (proxy.Children.Any(pair => pair.Key is not YamlScalarNode key || key.Value switch
        {
            "ws-opts" => network != "ws" || pair.Value is not YamlMappingNode,
            "grpc-opts" => network != "grpc" || pair.Value is not YamlMappingNode,
            "alpn" => pair.Value is not YamlSequenceNode,
            "name" or "server" or "port" or "type" or "network" or "udp" or "tls" or "skip-cert-verify"
                or "servername" or "sni" or "client-fingerprint" or "uuid" or "password" or "cipher"
                or "alterId" or "flow" or "tfo" => pair.Value is not YamlScalarNode,
            _ => true,
        }))
        {
            return null;
        }

        var item = new ProfileItem
        {
            Remarks = name,
            Address = server,
            Port = port,
            Network = network == "tcp" ? Global.DefaultNetwork : network,
            Password = (type is "vmess" or "vless" ? Field("uuid") : Field("password")) ?? "",
            StreamSecurity = tls ? Global.StreamSecurity : "",
            AllowInsecure = insecure ? Global.StringTrue : Global.StringFalse,
            Sni = Field("servername") ?? Field("sni") ?? "",
            Fingerprint = Field("client-fingerprint") ?? ""
        };
        if (string.IsNullOrWhiteSpace(item.Password) || item.Password != item.Password.Trim())
        {
            return null;
        }
        if (Get(proxy, "alpn") is YamlSequenceNode alpn)
        {
            if (alpn.Children.Any(v => v is not YamlScalarNode))
            {
                return null;
            }
            item.Alpn = string.Join(",", alpn.Children.Cast<YamlScalarNode>().Select(v => v.Value));
        }
        switch (type)
        {
            case "vmess":
                var cipher = Field("cipher") ?? "auto";
                if (!Global.VmessSecurities.Contains(cipher) || !ushort.TryParse(Field("alterId") ?? "0", out var alterId))
                {
                    return null;
                }
                item.ConfigType = EConfigType.VMess;
                item.SetProtocolExtra(new ProtocolExtraItem { VmessSecurity = cipher, AlterId = alterId.ToString() });
                break;

            case "vless":
                item.ConfigType = EConfigType.VLESS;
                item.SetProtocolExtra(new ProtocolExtraItem { VlessEncryption = Global.None, Flow = Field("flow") ?? "" });
                break;

            case "ss":
                item.ConfigType = EConfigType.Shadowsocks;
                item.SetProtocolExtra(new ProtocolExtraItem { SsMethod = Field("cipher") });
                break;

            case "trojan":
                item.ConfigType = EConfigType.Trojan;
                break;
        }

        if (Get(proxy, "ws-opts") is YamlMappingNode ws)
        {
            var headers = Get(ws, "headers") as YamlMappingNode;
            if (ws.Children.Any(p => p.Key is not YamlScalarNode { Value: "headers" or "path" })
                || Get(ws, "path") is not (null or YamlScalarNode)
                || Get(ws, "headers") is not (null or YamlMappingNode)
                || headers?.Children.Any(p => p.Key is not YamlScalarNode { Value: "Host" or "host" }
                    || p.Value is not YamlScalarNode) == true)
            {
                return null;
            }
            item.SetTransportExtra(new TransportExtraItem
            {
                Path = Scalar(ws, "path") ?? "/",
                Host = Scalar(headers, "Host") ?? Scalar(headers, "host") ?? ""
            });
        }
        if (Get(proxy, "grpc-opts") is YamlMappingNode grpc)
        {
            if (grpc.Children.Any(p => p.Key is not YamlScalarNode { Value: "grpc-service-name" }
                || p.Value is not YamlScalarNode))
            {
                return null;
            }
            item.SetTransportExtra(new TransportExtraItem { GrpcServiceName = Scalar(grpc, "grpc-service-name") ?? "" });
        }
        return item;
    }
}
