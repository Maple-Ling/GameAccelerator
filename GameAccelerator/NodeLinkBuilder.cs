using System.Text;
using System.Text.Json;

namespace GameAccelerator;

/// <summary>
/// 把 NodeInfo.Fields 反向生成分享链接。
/// 用于手动节点的「字段编辑」：解析原链接 → 改字段 → 重新生成链接。
/// 只覆盖常用字段（server/port/凭据/加密/TLS/SNI/传输层），
/// 复杂参数（reality-opts 等）编辑时会提示改用粘贴方式。
/// </summary>
public static class NodeLinkBuilder
{
    public static string? Build(NodeInfo node) => node.Type switch
    {
        "ss" => BuildSS(node),
        "vmess" => BuildVmess(node),
        "vless" => BuildVless(node),
        "trojan" => BuildTrojan(node),
        "hysteria2" => BuildHy2(node),
        "tuic" => BuildTuic(node),
        "wireguard" => BuildWireGuard(node),
        "socks5" => BuildSocks(node),
        "http" => BuildHttp(node),
        _ => null
    };

    // ---------- 字段读取 ----------
    private static string S(NodeInfo n, string k) =>
        n.Fields.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
    private static int I(NodeInfo n, string k) =>
        int.TryParse(S(n, k), out var v) ? v : 0;
    private static bool B(NodeInfo n, string k) =>
        n.Fields.TryGetValue(k, out var v) && v is bool b && b;

    /// <summary>从嵌套字典取字符串：ws-opts → headers → Host</summary>
    private static string Nested(NodeInfo n, string outer, string inner, string? inner2 = null)
    {
        if (!n.Fields.TryGetValue(outer, out var o) || o is not Dictionary<string, object> d) return "";
        if (inner2 == null) return d.TryGetValue(inner, out var v) ? v?.ToString() ?? "" : "";
        if (!d.TryGetValue(inner, out var mid) || mid is not Dictionary<string, object> m) return "";
        return m.TryGetValue(inner2, out var v2) ? v2?.ToString() ?? "" : "";
    }

    private static string Enc(string s) => Uri.EscapeDataString(s);
    private static string B64Url(string s) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ---------- 各协议 ----------
    private static string BuildSS(NodeInfo n)
    {
        var cipher = string.IsNullOrEmpty(S(n, "cipher")) ? "aes-256-gcm" : S(n, "cipher");
        return $"ss://{B64Url($"{cipher}:{S(n, "password")}")}@{S(n, "server")}:{I(n, "port")}#{Enc(n.Name)}";
    }

    private static string BuildVmess(NodeInfo n)
    {
        var net = S(n, "network") is { Length: > 0 } v ? v : "tcp";
        var o = new Dictionary<string, object>
        {
            ["v"] = "2",
            ["ps"] = n.Name,
            ["add"] = S(n, "server"),
            ["port"] = I(n, "port").ToString(),
            ["id"] = S(n, "uuid"),
            ["aid"] = I(n, "alterId").ToString(),
            ["scy"] = string.IsNullOrEmpty(S(n, "cipher")) ? "auto" : S(n, "cipher"),
            ["net"] = net,
            ["type"] = "none",
            ["host"] = net == "ws" ? Nested(n, "ws-opts", "headers", "Host") : "",
            ["path"] = net == "ws" ? Nested(n, "ws-opts", "path") : "",
            ["tls"] = B(n, "tls") ? "tls" : "",
            ["sni"] = S(n, "servername"),
        };
        var json = JsonSerializer.Serialize(o);
        return "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static string BuildVless(NodeInfo n)
    {
        var q = new List<string> { "encryption=none" };
        var security = S(n, "security");
        if (B(n, "tls") || security is "tls" or "reality" or "xtls")
            q.Add("security=" + (security is "tls" or "reality" or "xtls" ? security : "tls"));
        var sni = S(n, "servername");
        if (!string.IsNullOrEmpty(sni)) q.Add("sni=" + Enc(sni));
        var net = S(n, "network");
        if (!string.IsNullOrEmpty(net) && net != "tcp") q.Add("type=" + net);
        if (net == "ws")
        {
            var path = Nested(n, "ws-opts", "path");
            var host = Nested(n, "ws-opts", "headers", "Host");
            if (!string.IsNullOrEmpty(path)) q.Add("path=" + Enc(path));
            if (!string.IsNullOrEmpty(host)) q.Add("host=" + Enc(host));
        }
        if (B(n, "skip-cert-verify")) q.Add("insecure=1");
        return $"vless://{S(n, "uuid")}@{S(n, "server")}:{I(n, "port")}?{string.Join("&", q)}#{Enc(n.Name)}";
    }

    private static string BuildTrojan(NodeInfo n)
    {
        var q = new List<string>();
        var sni = S(n, "sni");
        if (!string.IsNullOrEmpty(sni)) q.Add("sni=" + Enc(sni));
        if (B(n, "skip-cert-verify")) q.Add("allowInsecure=1");
        var qs = q.Count > 0 ? "?" + string.Join("&", q) : "";
        return $"trojan://{Enc(S(n, "password"))}@{S(n, "server")}:{I(n, "port")}{qs}#{Enc(n.Name)}";
    }

    private static string BuildHy2(NodeInfo n)
    {
        var q = new List<string>();
        var sni = S(n, "sni");
        if (!string.IsNullOrEmpty(sni)) q.Add("sni=" + Enc(sni));
        if (B(n, "skip-cert-verify")) q.Add("insecure=1");
        var qs = q.Count > 0 ? "?" + string.Join("&", q) : "";
        return $"hysteria2://{Enc(S(n, "password"))}@{S(n, "server")}:{I(n, "port")}{qs}#{Enc(n.Name)}";
    }

    private static string BuildTuic(NodeInfo n)
    {
        var q = new List<string> { "alpn=h3" };
        if (B(n, "skip-cert-verify")) q.Add("insecure=1");
        return $"tuic://{S(n, "uuid")}:{Enc(S(n, "password"))}@{S(n, "server")}:{I(n, "port")}?{string.Join("&", q)}#{Enc(n.Name)}";
    }

    /// <summary>
    /// wireguard:// 不是官方标准，但已有多家客户端/机场在用，格式为：
    ///   wireguard://私钥@服务器:端口?publickey=..&address=10.0.0.2/32&mtu=1420#名称
    /// 私钥/公钥里的 + / = 必须 URL 编码，否则会被当成路径或空格。
    /// </summary>
    private static string BuildWireGuard(NodeInfo n)
    {
        var q = new List<string>();
        var pub = S(n, "public-key");
        if (pub.Length > 0) q.Add("publickey=" + Enc(pub));
        var ip = S(n, "ip");
        if (ip.Length > 0) q.Add("address=" + Enc(ip));
        var ipv6 = S(n, "ipv6");
        if (ipv6.Length > 0) q.Add("ipv6=" + Enc(ipv6));
        var mtu = I(n, "mtu");
        if (mtu > 0) q.Add("mtu=" + mtu);
        var psk = S(n, "pre-shared-key");
        if (psk.Length > 0) q.Add("presharedkey=" + Enc(psk));
        var dns = ReadList(n, "dns");
        if (dns.Length > 0) q.Add("dns=" + Enc(dns));
        var qs = q.Count > 0 ? "?" + string.Join("&", q) : "";
        return $"wireguard://{Enc(S(n, "private-key"))}@{S(n, "server")}:{I(n, "port")}{qs}#{Enc(n.Name)}";
    }

    /// <summary>读取列表型字段（如 dns / reserved），拼成逗号分隔串</summary>
    private static string ReadList(NodeInfo n, string key)
    {
        if (!n.Fields.TryGetValue(key, out var v)) return "";
        if (v is string s) return s;
        if (v is System.Collections.IEnumerable list)
            return string.Join(",", list.Cast<object>().Select(x => x?.ToString() ?? ""));
        return "";
    }

    private static string BuildSocks(NodeInfo n)    {
        var user = S(n, "username");
        var auth = string.IsNullOrEmpty(user) ? "" : $"{Enc(user)}:{Enc(S(n, "password"))}@";
        return $"socks5://{auth}{S(n, "server")}:{I(n, "port")}#{Enc(n.Name)}";
    }

    private static string BuildHttp(NodeInfo n)
    {
        var user = S(n, "username");
        var auth = string.IsNullOrEmpty(user) ? "" : $"{Enc(user)}:{Enc(S(n, "password"))}@";
        var scheme = B(n, "tls") ? "https" : "http";
        return $"{scheme}://{auth}{S(n, "server")}:{I(n, "port")}#{Enc(n.Name)}";
    }
}
