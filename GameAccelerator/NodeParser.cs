using System.Text;
using System.Text.Json;

namespace GameAccelerator;

/// <summary>
/// 节点分享链接解析器。
/// 支持：ss / ssr / vmess / vless / trojan / hysteria2 / hysteria / tuic /
///       anytls / juicity / wireguard / socks5 / http(s) / snell
///
/// 输出统一为 mihomo proxies 项（NodeInfo.Fields 的 key 直接对应 mihomo 的 YAML 字段名），
/// 因此新增协议只需要产出正确的字段名，不需要改配置生成器。
/// </summary>
public static class NodeParser
{
    public const string SupportedHint =
        "ss://  ssr://  vmess://  vless://  trojan://\n" +
        "hysteria2://(hy2://)  hysteria://  tuic://  anytls://  mieru://\n" +
        "wireguard://  socks5://  http(s)://  snell://  ssh://\n" +
        "openvpn://  tailscale://";

    /// <summary>
    /// 当前内核（mihomo 1.19.x）真正支持的代理类型白名单。
    /// 必须在这里卡一道：只要出现一个内核不认识的 type，
    /// mihomo 会 "unsupport proxy type: xxx" 直接拒绝整份配置 → 内核根本起不来，
    /// 用户看到的是"加速器坏了"而不是"某个节点不支持"。
    /// juicity / shadow-tls(独立 type) / restls 属于其他内核生态，故意不放进来。
    /// </summary>
    public static readonly HashSet<string> SupportedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ss", "ssr", "vmess", "vless", "trojan",
        "hysteria", "hysteria2", "tuic", "anytls", "mieru",
        "wireguard", "socks5", "http", "snell", "ssh", "openvpn", "tailscale"
    };

    /// <summary>纯 UDP 协议（没有 TCP 监听，TCP 连通性测试对其无意义）</summary>
    public static readonly string[] UdpOnlyTypes =
        { "hysteria2", "hysteria", "tuic", "wireguard" };

    public static NodeInfo? Parse(string link)
    {
        if (string.IsNullOrWhiteSpace(link)) return null;
        link = link.Trim();
        int sep = link.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0) return null;

        var scheme = link[..sep].ToLowerInvariant();
        try
        {
            var parsed = scheme switch
            {
                "ss" => ParseSS(link),
                "ssr" => ParseSSR(link),
                "vmess" => ParseVmess(link),
                "vless" => ParseVless(link),
                "trojan" => ParseTrojan(link),
                "hysteria2" or "hy2" => ParseHysteria2(link),
                "hysteria" => ParseHysteria1(link),
                "tuic" => ParseTuic(link),
                "anytls" => ParseAnyTls(link),
                "mieru" => ParseMieru(link),
                "wireguard" or "wg" => ParseWireGuard(link),
                "ssh" => ParseSsh(link),
                "socks5" or "socks" => ParseSocks(link),
                "http" or "https" => ParseHttp(link),
                "snell" => ParseSnell(link),
                "openvpn" => ParseOpenVpn(link),
                "tailscale" or "ts" => ParseTailscale(link),
                _ => null
            };

            // 内核不支持的类型一律丢弃（否则会让整份配置校验失败、内核起不来）
            if (parsed == null || !SupportedTypes.Contains(parsed.Type)) return null;

            // 必填字段缺失同样会让整份配置校验失败（mihomo 报 "has unset fields" 后拒绝启动），
            // 而机场订阅里经常混着残缺节点 —— 一个坏节点就能让整个加速器打不开。
            if (!HasRequiredFields(parsed)) return null;

            return parsed;
        }
        catch { /* 解析失败返回 null，绝不抛到调用方（否则一条坏链接会让整个订阅失败） */ }
        return null;
    }

    /// <summary>
    /// 把粘贴进来的多行文本拆成一条条链接，并自动修复“折行”：
    /// 从终端 / 聊天窗口复制长链接时经常被折成几行，粘进输入框后第一行只有半截，
    /// 后半截成了单独一行 —— 直接按行解析会把整条链接判成“格式错误”然后静默丢弃。
    ///
    /// 规则：含 scheme:// 的行开新条目，其余行拼到当前条目末尾。
    /// base64 段被折断也能拼回（B64D 会忽略空白）；query 参数同理。
    /// </summary>
    public static List<string> SplitLinks(string raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var sb = new StringBuilder();
        foreach (var rawLine in raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.Contains("://", StringComparison.Ordinal))
            {
                // 新链接开头：先把上一条收尾
                if (sb.Length > 0) result.Add(sb.ToString());
                sb.Clear();
                sb.Append(line);
            }
            else if (sb.Length > 0)
            {
                // 续行（被折断的后半截）：接上去
                sb.Append(line);
            }
            else
            {
                // 开头就没有 scheme 的残行，单独成条，交给 Explain 报错
                result.Add(line);
            }
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }

    /// <summary>
    /// 解析失败时给出人能看懂的原因（解析成功返回 null）。
    /// 之前所有失败都被静默丢弃：用户点了“确定”、提示“已添加 0 个节点”，
    /// 却完全不知道是链接被复制截断了 —— 这才是“自建节点加不进去”的真正原因。
    /// </summary>
    public static string? Explain(string link)
    {
        if (string.IsNullOrWhiteSpace(link)) return "空行";
        var l = link.Trim();
        if (l.Length < 10) return $"内容太短（{l.Length} 字符），不是完整链接";

        int sep = l.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0)
            return $"缺少 scheme:// 前缀（当前开头：{Preview(l)}）";

        var scheme = l[..sep].ToLowerInvariant();
        bool known = scheme is "ss" or "ssr" or "vmess" or "vless" or "trojan"
            or "hysteria2" or "hy2" or "hysteria" or "tuic" or "anytls" or "mieru"
            or "wireguard" or "wg" or "ssh" or "socks5" or "socks" or "http" or "https"
            or "snell" or "openvpn" or "tailscale" or "ts";
        if (!known)
            return $"不支持的协议 {scheme}://（内核不认识，会让整份配置校验失败，所以丢弃）";

        // vmess / ssr / openvpn 的整体是 base64 或自定义块，没有 @host:port 结构
        if (scheme is "vmess" or "ssr" or "openvpn")
            return $"{scheme} 内容不完整或已损坏（当前 {l.Length} 字符，疑似复制时被截断）";

        if (!System.Text.RegularExpressions.Regex.IsMatch(l, @"@[^/?]+:\d+"))
            return $"链接不完整：缺少 @服务器:端口（当前 {l.Length} 字符，疑似复制时被折行截断）";

        return $"字段缺失或格式有误（当前 {l.Length} 字符，疑似复制时被截断）";
    }

    private static string Preview(string s) => s.Length <= 32 ? s : s[..32] + "…";

    /// <summary>
    /// 每种协议在内核里的必填字段（实测 mihomo 1.19 的 "has unset fields" 行为）。
    /// 缺任何一个都会让整份配置校验失败，所以必须在解析阶段就拦掉。
    /// </summary>
    private static readonly Dictionary<string, string[]> RequiredFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ss"] = new[] { "server", "port", "cipher", "password" },
        ["ssr"] = new[] { "server", "port", "cipher", "password", "obfs", "protocol" },
        ["vmess"] = new[] { "server", "port", "uuid" },
        ["vless"] = new[] { "server", "port", "uuid" },
        ["trojan"] = new[] { "server", "port", "password" },
        ["hysteria"] = new[] { "server", "port", "up", "down" },
        ["hysteria2"] = new[] { "server", "port" },
        ["tuic"] = new[] { "server", "port" },
        ["anytls"] = new[] { "server", "port", "password" },
        ["mieru"] = new[] { "server", "port", "transport", "username", "password" },
        ["wireguard"] = new[] { "server", "port", "private-key" },
        ["socks5"] = new[] { "server", "port" },
        ["http"] = new[] { "server", "port" },
        ["snell"] = new[] { "server", "port", "psk" },
        ["ssh"] = new[] { "server", "port", "username" },
        ["openvpn"] = new[] { "server", "port", "ca" },
        // tailscale 没有必填字段：用 auth-key 自动注册，或靠 private-key 加入已有网络
        ["tailscale"] = Array.Empty<string>(),
    };

    /// <summary>
    /// 这个节点能否安全写进内核配置（类型受支持 + 必填字段齐全）。
    /// 订阅解析（Clash YAML / Xray JSON）也要走这道校验，不只是分享链接。
    /// </summary>
    public static bool IsUsable(NodeInfo node)
        => node != null && SupportedTypes.Contains(node.Type) && HasRequiredFields(node);

    private static bool HasRequiredFields(NodeInfo node)
    {
        if (!RequiredFields.TryGetValue(node.Type, out var reqs)) return true;

        foreach (var key in reqs)
        {
            if (!node.Fields.TryGetValue(key, out var v) || v == null) return false;
            // port 必须是有效数字
            if (key == "port" && (!int.TryParse(v.ToString(), out var port) || port <= 0)) return false;
            // 其余字符串字段不能为空
            if (key != "port" && string.IsNullOrWhiteSpace(v.ToString())) return false;
        }
        return true;
    }

    // ===================== 通用工具 =====================

    /// <summary>URL 结构拆解结果：scheme://userinfo@host:port/path?query#fragment</summary>
    private sealed class Parts
    {
        public string UserInfo = "";
        public string Host = "";
        public int Port;
        public string Path = "";
        public readonly Dictionary<string, string> Query = new(StringComparer.OrdinalIgnoreCase);
        public string Fragment = "";

        /// <summary>取第一个存在的 query 键（不同客户端/机场用的键名不一样）</summary>
        public string QAny(params string[] keys)
        {
            foreach (var k in keys)
                if (Query.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v)) return v;
            return "";
        }

        public bool Flag(params string[] keys)
        {
            foreach (var k in keys)
                if (Query.TryGetValue(k, out var v) && v.ToLowerInvariant() is "1" or "true" or "yes" or "on")
                    return true;
            return false;
        }
    }

    /// <summary>
    /// 手工拆 URL。不用 System.Uri：它会在密码含特殊字符、
    /// 端口后带 "/?plugin=..."（ss 的 SIP002 写法）等情况下抛异常或解析出错。
    /// </summary>
    private static Parts Split(string link, string scheme)
    {
        var p = new Parts();
        var rest = link[(scheme.Length + 3)..];

        int fi = rest.IndexOf('#');
        if (fi >= 0) { p.Fragment = rest[(fi + 1)..]; rest = rest[..fi]; }

        int qi = rest.IndexOf('?');
        if (qi >= 0)
        {
            foreach (var pair in rest[(qi + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                var k = Unescape(kv[0]).Trim();
                if (k.Length == 0) continue;
                p.Query[k] = kv.Length > 1 ? Unescape(kv[1]) : "";
            }
            rest = rest[..qi];
        }

        int pi = rest.IndexOf('/');
        if (pi >= 0) { p.Path = rest[pi..]; rest = rest[..pi]; }

        int at = rest.LastIndexOf('@');
        var hostPort = rest;
        if (at >= 0) { p.UserInfo = rest[..at]; hostPort = rest[(at + 1)..]; }

        if (hostPort.StartsWith('['))
        {
            // IPv6：[2001:db8::1]:443
            int rb = hostPort.IndexOf(']');
            if (rb < 0) p.Host = hostPort.Trim('[', ']');
            else
            {
                p.Host = hostPort[1..rb];
                var tail = hostPort[(rb + 1)..];
                if (tail.StartsWith(':') && int.TryParse(tail[1..], out var v6p)) p.Port = v6p;
            }
        }
        else
        {
            int c = hostPort.LastIndexOf(':');
            if (c >= 0 && int.TryParse(hostPort[(c + 1)..], out var v4p)) { p.Host = hostPort[..c]; p.Port = v4p; }
            else p.Host = hostPort;
        }
        return p;
    }

    private static string Unescape(string s)
    {
        if (string.IsNullOrEmpty(s) || !s.Contains('%')) return s;
        try { return Uri.UnescapeDataString(s); } catch { return s; }
    }

    /// <summary>宽容的 base64 解码（支持 URL-safe、缺 padding、夹杂空白/换行）</summary>
    private static string? B64D(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (char.IsLetterOrDigit(c) || c is '+' or '/' or '=' or '-' or '_') sb.Append(c);
        var t = sb.ToString().Replace('-', '+').Replace('_', '/').TrimEnd('=');
        if (t.Length == 0) return null;
        int rem = t.Length % 4;
        if (rem == 1) return null;                       // 长度 %4==1 不可能是 base64
        if (rem > 0) t += new string('=', 4 - rem);
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(t)); }
        catch { return null; }
    }

    private static string PickName(string fragment, string fallback)
    {
        var f = Unescape(fragment ?? "").Trim();
        return string.IsNullOrWhiteSpace(f) ? fallback : f;
    }

    /// <summary>把 "h2,http/1.1" / "h2|http/1.1" 拆成 YAML 列表值</summary>
    private static List<object>? SplitList(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var items = v.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries)
                     .Select(x => x.Trim())
                     .Where(x => x.Length > 0)
                     .Select(x => (object)x)
                     .ToList();
        return items.Count > 0 ? items : null;
    }

    private static void PutIfAny(Dictionary<string, object> f, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) f[key] = value.Trim();
    }

    /// <summary>
    /// 写入传输层参数。mihomo 的写法是 network + xxx-opts，
    /// 不能自造 opt 字段，否则内核直接忽略（节点能连但握手失败）。
    /// </summary>
    private static void AddTransport(NodeInfo node, string net, string path, string host,
                                     string serviceName = "", string headerType = "",
                                     string earlyData = "", string earlyDataHeader = "")
    {
        net = (net ?? "").Trim().ToLowerInvariant();
        if (net.Length == 0 || net == "tcp" || net == "raw")
        {
            // tcp + http 伪装（老机场常见），mihomo 用 network: http + http-opts
            if (headerType.Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                node.Fields["network"] = "http";
                var hopts = new Dictionary<string, object>
                {
                    ["method"] = "GET",
                    ["path"] = new List<object> { string.IsNullOrEmpty(path) ? "/" : path }
                };
                if (!string.IsNullOrEmpty(host))
                    hopts["headers"] = new Dictionary<string, object> { ["Host"] = new List<object> { host } };
                node.Fields["http-opts"] = hopts;
            }
            return;
        }

        switch (net)
        {
            case "ws":
            case "websocket":
                {
                    node.Fields["network"] = "ws";
                    var o = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(path)) o["path"] = path;
                    if (!string.IsNullOrEmpty(host))
                        o["headers"] = new Dictionary<string, object> { ["Host"] = host };
                    if (int.TryParse(earlyData, out var ed) && ed > 0)
                    {
                        o["max-early-data"] = ed;
                        o["early-data-header-name"] = string.IsNullOrEmpty(earlyDataHeader)
                            ? "Sec-WebSocket-Protocol" : earlyDataHeader;
                    }
                    if (o.Count > 0) node.Fields["ws-opts"] = o;
                    break;
                }
            case "httpupgrade":
                {
                    // mihomo 没有独立的 httpupgrade network，用 ws + v2ray-http-upgrade 开关
                    node.Fields["network"] = "ws";
                    var o = new Dictionary<string, object> { ["v2ray-http-upgrade"] = true };
                    if (!string.IsNullOrEmpty(path)) o["path"] = path;
                    if (!string.IsNullOrEmpty(host))
                        o["headers"] = new Dictionary<string, object> { ["Host"] = host };
                    node.Fields["ws-opts"] = o;
                    break;
                }
            case "grpc":
                {
                    node.Fields["network"] = "grpc";
                    var name = !string.IsNullOrEmpty(serviceName) ? serviceName : path.TrimStart('/');
                    if (!string.IsNullOrEmpty(name))
                        node.Fields["grpc-opts"] = new Dictionary<string, object> { ["grpc-service-name"] = name };
                    break;
                }
            case "h2":
            case "http":
                {
                    node.Fields["network"] = "h2";
                    var o = new Dictionary<string, object>();
                    var hosts = SplitList(host);
                    if (hosts != null) o["host"] = hosts;
                    if (!string.IsNullOrEmpty(path)) o["path"] = path;
                    if (o.Count > 0) node.Fields["h2-opts"] = o;
                    break;
                }
            default:
                // kcp / quic / xhttp / splithttp 等 mihomo 不支持或字段差异过大：
                // 保留 network 名（内核会自己报错而不是静默走 tcp），但不写错误参数
                node.Fields["network"] = net;
                break;
        }
    }

    // ===================== Shadowsocks =====================

    private static NodeInfo ParseSS(string link)
    {
        var p = Split(link, "ss");
        string method, password, server;
        int port;

        if (p.Host.Length > 0 && p.Port > 0)
        {
            // SIP002：ss://base64(method:password)@host:port 或 ss://method:password@host:port（SS2022）
            server = p.Host; port = p.Port;
            if (p.UserInfo.Contains(':'))
            {
                var c = p.UserInfo.Split(':', 2);
                method = c[0]; password = Unescape(c[1]);
            }
            else
            {
                var dec = B64D(p.UserInfo) ?? "";
                var c = dec.Split(':', 2);
                if (c.Length < 2) throw new FormatException("SS userinfo 无法解析");
                method = c[0]; password = c[1];
            }
        }
        else
        {
            // legacy：ss://base64(method:password@host:port)
            var body = (p.UserInfo.Length > 0 ? p.UserInfo : link[(link.IndexOf("://", StringComparison.Ordinal) + 3)..])
                       .Split('#')[0].Split('?')[0].TrimEnd('/');
            var dec = B64D(body) ?? throw new FormatException("SS 链接不是合法 base64");
            var at = dec.LastIndexOf('@');
            if (at < 0) throw new FormatException("SS 链接缺少 @");
            var cred = dec[..at].Split(':', 2);
            method = cred[0]; password = cred.Length > 1 ? cred[1] : "";
            var hp = dec[(at + 1)..];
            var colon = hp.LastIndexOf(':');
            server = colon > 0 ? hp[..colon] : hp;
            port = colon > 0 && int.TryParse(hp[(colon + 1)..], out var pt) ? pt : 0;
        }

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "SS节点"),
            Type = "ss",
            Fields = new()
            {
                ["server"] = server,
                ["port"] = port,
                ["cipher"] = method,
                ["password"] = password,
                ["udp"] = true
            }
        };

        AddSsPlugin(node, p.QAny("plugin"));
        return node;
    }

    /// <summary>
    /// 解析 ss 的 plugin 参数并转成 mihomo 的 plugin / plugin-opts。
    /// 写法：plugin=obfs-local;obfs=http;obfs-host=bing.com
    ///      plugin=v2ray-plugin;mode=websocket;host=a.com;path=/x;tls
    ///      plugin=shadow-tls;host=a.com;password=xxx;version=3
    /// </summary>
    private static void AddSsPlugin(NodeInfo node, string plugin)
    {
        if (string.IsNullOrWhiteSpace(plugin)) return;

        var seg = plugin.Split(';');
        var name = seg[0].Trim().ToLowerInvariant();
        var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in seg.Skip(1))
        {
            var kv = s.Split('=', 2);
            var k = kv[0].Trim();
            if (k.Length == 0) continue;
            opts[k] = kv.Length > 1 ? kv[1].Trim() : "true";
        }

        switch (name)
        {
            case "obfs-local":
            case "simple-obfs":
            case "obfs":
                {
                    node.Fields["plugin"] = "obfs";
                    var o = new Dictionary<string, object>
                    {
                        ["mode"] = opts.TryGetValue("obfs", out var m) && m.Length > 0 ? m : "http"
                    };
                    if (opts.TryGetValue("obfs-host", out var host) && host.Length > 0) o["host"] = host;
                    node.Fields["plugin-opts"] = o;
                    break;
                }
            case "v2ray-plugin":
                {
                    node.Fields["plugin"] = "v2ray-plugin";
                    var o = new Dictionary<string, object>
                    {
                        ["mode"] = opts.TryGetValue("mode", out var m) && m.Length > 0 ? m : "websocket"
                    };
                    if (opts.ContainsKey("tls")) o["tls"] = true;
                    if (opts.TryGetValue("host", out var host) && host.Length > 0) o["host"] = host;
                    if (opts.TryGetValue("path", out var path) && path.Length > 0) o["path"] = path;
                    if (opts.ContainsKey("mux")) o["mux"] = true;
                    node.Fields["plugin-opts"] = o;
                    break;
                }
            case "shadow-tls":
                {
                    node.Fields["plugin"] = "shadow-tls";
                    var o = new Dictionary<string, object>();
                    if (opts.TryGetValue("host", out var host) && host.Length > 0) o["host"] = host;
                    if (opts.TryGetValue("password", out var pwd) && pwd.Length > 0) o["password"] = pwd;
                    o["version"] = int.TryParse(opts.TryGetValue("version", out var vs) ? vs : "3", out var ver) ? ver : 3;
                    node.Fields["plugin-opts"] = o;
                    break;
                }
            default:
                // 未知插件：不写，避免内核因为不认识的 plugin 直接拒绝整个配置
                break;
        }
    }

    // ===================== ShadowsocksR =====================

    private static NodeInfo ParseSSR(string link)
    {
        var body = link[(link.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var frag = "";
        int fi = body.IndexOf('#');
        if (fi >= 0) { frag = body[(fi + 1)..]; body = body[..fi]; }
        var dec = B64D(body) ?? throw new FormatException("SSR 链接不是合法 base64");

        // host:port:protocol:method:obfs:base64(password)/?obfsparam=..&protoparam=..&remarks=..
        var qidx = dec.IndexOf("/?", StringComparison.Ordinal);
        var head = qidx >= 0 ? dec[..qidx] : dec;
        var query = qidx >= 0 ? dec[(qidx + 2)..] : "";

        var seg = head.Split(':');
        if (seg.Length < 6) throw new FormatException("SSR 字段不足");
        var server = seg[0];
        var port = int.TryParse(seg[1], out var pt) ? pt : 0;
        var protocol = seg[2];
        var method = seg[3];
        var obfs = seg[4];
        var password = B64D(seg[5]) ?? seg[5];

        var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2) q[kv[0].Trim()] = B64D(kv[1]) ?? kv[1];
        }

        var name = q.TryGetValue("remarks", out var rm) && !string.IsNullOrWhiteSpace(rm) ? rm : PickName(frag, "SSR节点");

        var node = new NodeInfo
        {
            Name = name,
            Type = "ssr",
            Fields = new()
            {
                ["server"] = server,
                ["port"] = port,
                ["cipher"] = method,
                ["password"] = password,
                ["obfs"] = string.IsNullOrEmpty(obfs) ? "plain" : obfs,
                ["protocol"] = string.IsNullOrEmpty(protocol) ? "origin" : protocol,
                ["udp"] = true
            }
        };
        if (q.TryGetValue("obfsparam", out var op) && !string.IsNullOrEmpty(op)) node.Fields["obfs-param"] = op;
        if (q.TryGetValue("protoparam", out var pp) && !string.IsNullOrEmpty(pp)) node.Fields["protocol-param"] = pp;
        return node;
    }

    // ===================== VMess =====================

    private static NodeInfo ParseVmess(string link)
    {
        var json = B64D(link[(link.IndexOf("://", StringComparison.Ordinal) + 3)..])
                   ?? throw new FormatException("VMess 链接不是合法 base64");
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;

        string Get(string k)
        {
            if (!r.TryGetProperty(k, out var v)) return "";
            return v.ValueKind switch
            {
                JsonValueKind.Number => v.ToString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.String => v.GetString() ?? "",
                _ => ""
            };
        }

        var net = Get("net").ToLowerInvariant();
        var headerType = Get("type").ToLowerInvariant();
        var tls = Get("tls").ToLowerInvariant();

        var node = new NodeInfo
        {
            Name = string.IsNullOrWhiteSpace(Get("ps")) ? "VMess节点" : Get("ps"),
            Type = "vmess",
            Fields = new()
            {
                ["server"] = Get("add"),
                ["port"] = int.TryParse(Get("port"), out var port) ? port : 443,
                ["uuid"] = Get("id"),
                ["alterId"] = int.TryParse(Get("aid"), out var aid) ? aid : 0,
                ["cipher"] = string.IsNullOrWhiteSpace(Get("scy")) ? "auto" : Get("scy"),
                ["udp"] = true
            }
        };

        if (tls is "tls" or "1" or "true" or "reality")
        {
            node.Fields["tls"] = true;
            var sni = Get("sni");
            if (string.IsNullOrEmpty(sni)) sni = Get("host");
            PutIfAny(node.Fields, "servername", sni);
        }
        var alpn = SplitList(Get("alpn"));
        if (alpn != null) node.Fields["alpn"] = alpn;
        PutIfAny(node.Fields, "client-fingerprint", Get("fp"));
        if (Get("verify_cert").Equals("false", StringComparison.OrdinalIgnoreCase) ||
            Get("allowInsecure") is "1" or "true")
            node.Fields["skip-cert-verify"] = true;
        if (Get("global_padding") is "true" or "1") node.Fields["global-padding"] = true;
        if (Get("authenticated_length") is "true" or "1") node.Fields["authenticated-length"] = true;

        AddTransport(node, net, Get("path"), Get("host"), Get("path"),
                     headerType, Get("maxEarlyData"), Get("earlyDataHeaderName"));
        return node;
    }

    // ===================== VLESS =====================

    private static NodeInfo ParseVless(string link)
    {
        var p = Split(link, "vless");

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "VLESS节点"),
            Type = "vless",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 443,
                ["uuid"] = Unescape(p.UserInfo),
                ["udp"] = true
            }
        };

        var security = p.QAny("security").ToLowerInvariant();
        if (security is "tls" or "reality" or "xtls")
            node.Fields["tls"] = true;

        // Reality：缺少 reality-opts 的节点在 mihomo 里必然握手失败，
        // 这是之前"主流机场节点全部连不上"的直接原因。
        if (security == "reality")
        {
            var pbk = p.QAny("pbk", "publicKey", "public-key");
            var sid = p.QAny("sid", "shortId", "short-id");
            if (!string.IsNullOrEmpty(pbk))
            {
                var ro = new Dictionary<string, object> { ["public-key"] = pbk };
                if (!string.IsNullOrEmpty(sid)) ro["short-id"] = sid;
                node.Fields["reality-opts"] = ro;
            }
        }

        PutIfAny(node.Fields, "servername", p.QAny("sni", "peer", "servername"));
        PutIfAny(node.Fields, "client-fingerprint", p.QAny("fp"));
        PutIfAny(node.Fields, "flow", p.QAny("flow"));
        PutIfAny(node.Fields, "packet-encoding", p.QAny("packetEncoding", "packet-encoding"));
        var enc = p.QAny("encryption");
        if (!string.IsNullOrEmpty(enc) && enc != "none") node.Fields["encryption"] = enc;

        var alpn = SplitList(p.QAny("alpn"));
        if (alpn != null) node.Fields["alpn"] = alpn;
        if (p.Flag("allowInsecure", "insecure", "skip-cert-verify"))
            node.Fields["skip-cert-verify"] = true;

        var net = p.QAny("type", "network").ToLowerInvariant();
        AddTransport(node, net, p.QAny("path"),
                     p.QAny("host"), p.QAny("serviceName", "service-name"),
                     p.QAny("headerType"), p.QAny("ed", "maxEarlyData"), p.QAny("eh", "earlyDataHeaderName"));
        return node;
    }

    // ===================== Trojan =====================

    private static NodeInfo ParseTrojan(string link)
    {
        var p = Split(link, "trojan");
        var sni = p.QAny("sni", "peer", "servername");

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "Trojan节点"),
            Type = "trojan",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 443,
                ["password"] = Unescape(p.UserInfo),
                // mihomo 的 trojan 用 sni（不是 servername），写错会退回默认 SNI 导致握手失败
                ["sni"] = string.IsNullOrEmpty(sni) ? p.Host : sni,
                ["udp"] = true
            }
        };

        if (p.Flag("allowInsecure", "insecure", "skip-cert-verify"))
            node.Fields["skip-cert-verify"] = true;
        var alpn = SplitList(p.QAny("alpn"));
        if (alpn != null) node.Fields["alpn"] = alpn;
        PutIfAny(node.Fields, "client-fingerprint", p.QAny("fp"));

        var net = p.QAny("type", "network").ToLowerInvariant();
        AddTransport(node, net, p.QAny("path"), p.QAny("host"),
                     p.QAny("serviceName", "service-name"), p.QAny("headerType"));
        return node;
    }

    // ===================== Hysteria2 =====================

    private static NodeInfo ParseHysteria2(string link)
    {
        var scheme = link[..link.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant();
        var p = Split(link, scheme);

        // hy2 的 auth 就是 userinfo 整体（可能是 user:pass 形式，取 pass 更通用）
        var auth = Unescape(p.UserInfo);
        if (auth.Contains(':')) auth = auth[(auth.IndexOf(':') + 1)..];

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "Hysteria2节点"),
            Type = "hysteria2",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 443,
                ["password"] = auth,
                ["udp"] = true
            }
        };

        PutIfAny(node.Fields, "sni", p.QAny("sni", "peer", "servername"));
        // 机场链接几乎都用 insecure=1，旧代码只认 skip-cert-verify=true → 证书校验一直开着
        if (p.Flag("insecure", "allowInsecure", "skip-cert-verify"))
            node.Fields["skip-cert-verify"] = true;
        PutIfAny(node.Fields, "obfs", p.QAny("obfs"));
        PutIfAny(node.Fields, "obfs-password", p.QAny("obfs-password", "obfs_password", "obfsParam"));
        PutIfAny(node.Fields, "ports", p.QAny("ports", "mport"));   // 端口跳跃
        PutIfAny(node.Fields, "fingerprint", p.QAny("pinSHA256", "fingerprint"));
        PutIfAny(node.Fields, "up", FormatBw(p.QAny("up", "upmbps"), "Mbps"));
        PutIfAny(node.Fields, "down", FormatBw(p.QAny("down", "downmbps"), "Mbps"));
        var alpn = SplitList(p.QAny("alpn"));
        if (alpn != null) node.Fields["alpn"] = alpn;
        return node;
    }

    // ===================== Hysteria v1 =====================

    private static NodeInfo ParseHysteria1(string link)
    {
        var p = Split(link, "hysteria");

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "Hysteria节点"),
            Type = "hysteria",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 443,
                ["protocol"] = p.QAny("protocol") is { Length: > 0 } pr ? pr : "udp",
                ["udp"] = true
            }
        };

        var auth = p.QAny("auth", "auth-str", "authStr");
        if (string.IsNullOrEmpty(auth)) auth = Unescape(p.UserInfo);
        PutIfAny(node.Fields, "auth-str", auth);

        // mihomo 的 hysteria 把 up/down 当必填项，缺失会让整份配置校验失败（内核起不来），
        // 链接里没写带宽时给一个保守默认值。
        var up = FormatBw(p.QAny("upmbps", "up"), "Mbps");
        var down = FormatBw(p.QAny("downmbps", "down"), "Mbps");
        node.Fields["up"] = string.IsNullOrEmpty(up) ? "50 Mbps" : up;
        node.Fields["down"] = string.IsNullOrEmpty(down) ? "100 Mbps" : down;
        PutIfAny(node.Fields, "sni", p.QAny("peer", "sni", "servername"));
        if (p.Flag("insecure", "allowInsecure", "skip-cert-verify"))
            node.Fields["skip-cert-verify"] = true;
        PutIfAny(node.Fields, "obfs", p.QAny("obfs"));
        var alpn = SplitList(p.QAny("alpn"));
        node.Fields["alpn"] = alpn ?? new List<object> { "hysteria" };
        return node;
    }

    /// <summary>把 "100" / "100Mbps" / "100 mbps" 统一成 mihomo 要的 "100 Mbps"</summary>
    private static string FormatBw(string v, string unit)
    {
        if (string.IsNullOrWhiteSpace(v)) return "";
        v = v.Trim();
        if (v.All(char.IsDigit)) return $"{v} {unit}";
        return v;
    }

    // ===================== TUIC =====================

    private static NodeInfo ParseTuic(string link)
    {
        var p = Split(link, "tuic");
        var ui = Unescape(p.UserInfo).Split(':', 2);

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "TUIC节点"),
            Type = "tuic",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 443,
                ["uuid"] = ui.Length > 0 ? ui[0] : "",
                ["password"] = ui.Length > 1 ? ui[1] : "",
                ["udp"] = true
            }
        };

        PutIfAny(node.Fields, "sni", p.QAny("sni", "peer", "servername"));
        PutIfAny(node.Fields, "congestion-controller", p.QAny("congestion_control", "congestion-controller", "congestion"));
        PutIfAny(node.Fields, "udp-relay-mode", p.QAny("udp_relay_mode", "udp-relay-mode"));
        node.Fields["alpn"] = SplitList(p.QAny("alpn")) ?? new List<object> { "h3" };
        if (p.Flag("allow_insecure", "allowInsecure", "insecure", "skip-cert-verify"))
            node.Fields["skip-cert-verify"] = true;
        if (p.Flag("disable_sni", "disable-sni")) node.Fields["disable-sni"] = true;
        if (p.Flag("reduce_rtt", "reduce-rtt")) node.Fields["reduce-rtt"] = true;
        return node;
    }

    // ===================== AnyTLS =====================

    private static NodeInfo ParseAnyTls(string link)
    {
        var p = Split(link, "anytls");

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "AnyTLS节点"),
            Type = "anytls",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 443,
                ["password"] = Unescape(p.UserInfo),
                ["udp"] = true
            }
        };

        PutIfAny(node.Fields, "sni", p.QAny("sni", "peer", "servername"));
        PutIfAny(node.Fields, "client-fingerprint", p.QAny("fp", "client-fingerprint"));
        if (p.Flag("insecure", "allowInsecure", "allow_insecure", "skip-cert-verify"))
            node.Fields["skip-cert-verify"] = true;
        var alpn = SplitList(p.QAny("alpn"));
        if (alpn != null) node.Fields["alpn"] = alpn;
        return node;
    }

    // ===================== Mieru =====================

    /// <summary>mieru://username:password@host:port?transport=TCP&amp;multiplexing=... </summary>
    private static NodeInfo ParseMieru(string link)
    {
        var p = Split(link, "mieru");
        var ui = Unescape(p.UserInfo).Split(':', 2);

        var transport = p.QAny("transport", "protocol").ToUpperInvariant();
        if (transport is not ("TCP" or "UDP")) transport = "TCP";

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "Mieru节点"),
            Type = "mieru",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 0,
                ["transport"] = transport,
                ["username"] = ui.Length > 0 ? ui[0] : "",
                ["password"] = ui.Length > 1 ? ui[1] : "",
                ["udp"] = true
            }
        };

        var mux = p.QAny("multiplexing", "mux");
        if (!string.IsNullOrEmpty(mux))
        {
            if (!mux.StartsWith("MULTIPLEXING_", StringComparison.OrdinalIgnoreCase))
                mux = "MULTIPLEXING_" + mux.ToUpperInvariant();
            node.Fields["multiplexing"] = mux.ToUpperInvariant();
        }
        return node;
    }

    // ===================== SSH =====================

    private static NodeInfo ParseSsh(string link)
    {
        var p = Split(link, "ssh");
        var ui = Unescape(p.UserInfo).Split(':', 2);

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "SSH节点"),
            Type = "ssh",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 22,
                ["username"] = ui.Length > 0 ? ui[0] : "",
                ["password"] = ui.Length > 1 ? ui[1] : "",
                ["udp"] = true
            }
        };
        PutIfAny(node.Fields, "private-key", p.QAny("private-key", "privateKey", "key"));
        PutIfAny(node.Fields, "host-key", p.QAny("host-key", "hostKey"));
        var algo = p.QAny("host-key-algorithms", "hostKeyAlgorithms");
        if (!string.IsNullOrEmpty(algo)) node.Fields["host-key-algorithms"] = algo;
        return node;
    }

    // ===================== WireGuard =====================

    private static NodeInfo ParseWireGuard(string link)
    {
        var scheme = link[..link.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant();
        var p = Split(link, scheme);

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "WireGuard节点"),
            Type = "wireguard",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 51820,
                ["private-key"] = Unescape(p.UserInfo),
                ["udp"] = true
            }
        };

        PutIfAny(node.Fields, "public-key", p.QAny("publickey", "public-key", "peer_public_key"));
        PutIfAny(node.Fields, "pre-shared-key", p.QAny("presharedkey", "pre-shared-key", "psk"));
        // 本机隧道地址只认 address/ip。allowed-ips 是 peer 的路由范围（通常是 0.0.0.0/0），
        // 把它当 ip 写进内核会直接连不上。
        // mihomo 的 wireguard.ip 只能是单个字符串（实测给列表会报
        // "'ip' expected type 'string', got unconvertible type '[]interface {}'"），
        // 所以按地址族拆开写：IPv4 → ip，IPv6 → ipv6。
        AddWireGuardAddress(node.Fields, p.QAny("address", "ip"));
        PutIfAny(node.Fields, "ipv6", p.QAny("ipv6"));
        var wgDns = SplitList(p.QAny("dns"));
        if (wgDns != null) node.Fields["dns"] = wgDns;
        if (int.TryParse(p.QAny("mtu"), out var mtu) && mtu > 0) node.Fields["mtu"] = mtu;

        var reserved = p.QAny("reserved");
        if (!string.IsNullOrEmpty(reserved))
        {
            var list = reserved.Split(',', StringSplitOptions.RemoveEmptyEntries)
                               .Select(x => int.TryParse(x.Trim(), out var v) ? (object)v : 0)
                               .ToList();
            if (list.Count == 3) node.Fields["reserved"] = list;
        }
        return node;
    }

    /// <summary>
    /// 判断一段文本是不是 WireGuard 标准客户端配置（.conf 的 [Interface]/[Peer]）。
    /// 分享链接里不会出现这种方括号节名，所以这个判断不会误伤 xx:// 链接。
    /// </summary>
    public static bool LooksLikeWireGuardConf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length < 2 || line[0] != '[') continue;
            if (line.StartsWith("[interface]", StringComparison.OrdinalIgnoreCase)) return true;
            if (line.StartsWith("[peer]", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 解析 WireGuard 标准客户端配置（.conf：[Interface] / [Peer]）。
    /// 一个文件可能包含多个 [Peer]（WARP、自建多节点常见），每个 Peer 生成一个独立节点。
    /// 字段名大小写不敏感、忽略 # / ; 注释（Peer 段上方的注释常被当成节点名，如 "# hk-cn2-1"）。
    /// 不设置 remote-dns-resolve：Endpoint 用本地 DNS 解析最稳（远端解析要依赖隧道内 DNS）。
    /// </summary>
    /// <param name="fallbackName">节点名兜底值（通常是配置文件名），Peer 有注释名时优先用注释。</param>
    /// <param name="warnings">解析过程中被跳过的原因，供界面提示“为什么少了节点”。</param>
    public static List<NodeInfo> ParseWireGuardConf(string? text, string? fallbackName, out List<string> warnings)
    {
        var nodes = new List<NodeInfo>();
        warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return nodes;

        var iface = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var peers = new List<(Dictionary<string, string> Kv, string Comment)>();
        Dictionary<string, string>? cur = null;
        var pendingComment = "";

        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line[0] is '#' or ';') { pendingComment = line[1..].Trim(); continue; }

            if (line[0] == '[')
            {
                int rb = line.IndexOf(']');
                var section = (rb > 1 ? line[1..rb] : line.Trim('[', ']')).Trim().ToLowerInvariant();
                if (section == "peer")
                {
                    cur = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    peers.Add((cur, pendingComment));
                    pendingComment = "";
                }
                else cur = section == "interface" ? iface : null;
                continue;
            }

            if (cur == null) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = StripInlineComment(line[(eq + 1)..]).Trim();
            if (key.Length > 0) cur[key] = val;
        }

        if (peers.Count == 0)
        {
            warnings.Add("没有找到 [Peer] 段，配置至少要有一个 Peer 才能连服务端");
            return nodes;
        }

        var priv = Get(iface, "PrivateKey");
        if (string.IsNullOrWhiteSpace(priv))
            warnings.Add("缺少 [Interface] PrivateKey（客户端私钥），无法生成节点");

        var addrFields = new Dictionary<string, object>();
        AddWireGuardAddress(addrFields, Get(iface, "Address"));
        if (!addrFields.ContainsKey("ip"))
            warnings.Add("[Interface] 没有 IPv4 Address（如 10.0.0.2/32），内核会因 ip 缺失拒绝这个节点");

        int mtu = 0;
        if (int.TryParse(Get(iface, "MTU"), out var m) && m > 0) mtu = m;
        var dns = SplitList(Get(iface, "DNS"));
        var baseName = string.IsNullOrWhiteSpace(fallbackName) ? "WireGuard" : fallbackName.Trim();

        for (int i = 0; i < peers.Count; i++)
        {
            var (kv, comment) = peers[i];
            var endpoint = Get(kv, "Endpoint");
            var (host, port) = SplitHostPort(endpoint);
            if (host.Length == 0 || port <= 0)
            {
                warnings.Add($"第 {i + 1} 个 Peer 的 Endpoint 无法解析（{endpoint}），已跳过");
                continue;
            }

            var pub = Get(kv, "PublicKey");
            if (string.IsNullOrWhiteSpace(pub))
            {
                warnings.Add($"第 {i + 1} 个 Peer 缺少 PublicKey（服务端公钥），已跳过 —— 没有它无法完成握手");
                continue;
            }
            if (string.IsNullOrWhiteSpace(priv)) continue;

            var name = string.IsNullOrWhiteSpace(comment) ? baseName : comment;
            if (peers.Count > 1) name = $"{name}-{i + 1}";

            var f = new Dictionary<string, object>
            {
                ["server"] = host,
                ["port"] = port,
                ["private-key"] = priv,
                ["public-key"] = pub,
                ["udp"] = true
            };
            foreach (var kv2 in addrFields) f[kv2.Key] = kv2.Value;
            if (mtu > 0) f["mtu"] = mtu;
            if (dns != null) f["dns"] = dns;
            var psk = Get(kv, "PresharedKey");
            if (!string.IsNullOrWhiteSpace(psk)) f["pre-shared-key"] = psk;

            var node = new NodeInfo { Name = name, Type = "wireguard", Fields = f };
            if (!IsUsable(node))
            {
                warnings.Add($"第 {i + 1} 个 Peer 字段不完整（server/port/private-key），已跳过");
                continue;
            }
            nodes.Add(node);
        }

        return nodes;
    }

    /// <summary>
    /// 把 "10.0.0.2/32, fd00::2/128" 这类地址串拆成 mihomo 的 ip / ipv6（两个字段各自只能单值）。
    /// 同类地址出现多个时取第一个（mihomo 出站只支持一个 IPv4 和一个 IPv6）。
    /// </summary>
    private static void AddWireGuardAddress(Dictionary<string, object> f, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        foreach (var part in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var a = part.Trim();
            if (a.Length == 0) continue;
            if (a.Contains(':'))
            {
                if (!f.ContainsKey("ipv6")) f["ipv6"] = a;
            }
            else if (!f.ContainsKey("ip")) f["ip"] = a;
        }
    }

    /// <summary>"host:port" / "[v6]:port" → (host, port)；端口缺失时返回 port=0</summary>
    private static (string Host, int Port) SplitHostPort(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return ("", 0);

        if (s.StartsWith('['))
        {
            int rb = s.IndexOf(']');
            if (rb < 0) return (s.Trim('[', ']'), 0);
            var tail = s[(rb + 1)..];
            return (s[1..rb], tail.StartsWith(':') && int.TryParse(tail[1..], out var p6) ? p6 : 0);
        }

        int c = s.LastIndexOf(':');
        if (c > 0 && int.TryParse(s[(c + 1)..], out var p)) return (s[..c], p);
        return (s, 0);
    }

    /// <summary>取 ini 风格配置里的值（键名大小写不敏感，缺省返回空串）</summary>
    private static string Get(Dictionary<string, string> d, string key)
        => d.TryGetValue(key, out var v) ? v ?? "" : "";

    /// <summary>去掉行尾注释：WireGuard 配置里 " # 注释" / " ; 注释" 都合法</summary>
    private static string StripInlineComment(string v)
    {
        int i = v.IndexOf(" #", StringComparison.Ordinal);
        int j = v.IndexOf(" ;", StringComparison.Ordinal);
        if (i < 0 || (j >= 0 && j < i)) i = j;
        return i >= 0 ? v[..i] : v;
    }

    // ===================== OpenVPN =====================

    /// <summary>
    /// openvpn:// 分享链接（非标准，各家写法不一）。
    /// mihomo 的 openvpn 必须有 ca（PEM），所以链接里必须带 ca 参数，否则节点会被丢弃。
    /// </summary>
    private static NodeInfo ParseOpenVpn(string link)
    {
        var p = Split(link, "openvpn");
        var ui = Unescape(p.UserInfo).Split(':', 2);

        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "OpenVPN节点"),
            Type = "openvpn",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 1194,
                ["udp"] = true
            }
        };

        PutIfAny(node.Fields, "username", ui.Length > 0 ? ui[0] : "");
        PutIfAny(node.Fields, "password", ui.Length > 1 ? ui[1] : "");
        PutIfAny(node.Fields, "ca", p.QAny("ca", "ca-cert", "cacert").Replace("\\n", "\n"));
        PutIfAny(node.Fields, "cert", p.QAny("cert", "client-cert").Replace("\\n", "\n"));
        PutIfAny(node.Fields, "key", p.QAny("key", "client-key").Replace("\\n", "\n"));
        PutIfAny(node.Fields, "tls-auth", p.QAny("tls-auth", "ta").Replace("\\n", "\n"));
        PutIfAny(node.Fields, "cipher", p.QAny("cipher"));
        PutIfAny(node.Fields, "auth", p.QAny("auth"));
        PutIfAny(node.Fields, "proto", p.QAny("proto"));
        if (p.Flag("tls-crypt")) node.Fields["tls-crypt"] = true;
        return node;
    }

    // ===================== Tailscale =====================

    /// <summary>
    /// tailscale:// 分享链接。属于虚拟组网（内网穿透），不是机场节点协议，
    /// 但内核支持，加入后可以拿 Tailscale 出口当加速线路。
    /// </summary>
    private static NodeInfo ParseTailscale(string link)
    {
        var p = Split(link, "tailscale");
        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "Tailscale节点"),
            Type = "tailscale",
            Fields = new()
            {
                ["udp"] = true
            }
        };

        // userinfo 可能是 auth-key 或 private-key。
        // 注意：Split 把 "tailscale://tskey-auth-xxx" 整段当成了 host（没有 @ 时），
        // 所以要先判断 host 是不是密钥，不能无条件当 server。
        var ui = Unescape(p.UserInfo);
        var host = p.Host;
        if (string.IsNullOrEmpty(ui) && host.StartsWith("tskey-", StringComparison.OrdinalIgnoreCase))
        {
            ui = host;
            host = "";
        }
        if (!string.IsNullOrEmpty(host))
        {
            node.Fields["server"] = host;
            if (p.Port > 0) node.Fields["port"] = p.Port;
        }
        var authKey = p.QAny("auth-key", "authkey");
        var privKey = p.QAny("private-key", "privatekey");
        if (!string.IsNullOrEmpty(authKey)) node.Fields["auth-key"] = authKey;
        else if (!string.IsNullOrEmpty(privKey)) node.Fields["private-key"] = privKey;
        else if (ui.StartsWith("tskey-", StringComparison.OrdinalIgnoreCase)) node.Fields["auth-key"] = ui;
        else if (!string.IsNullOrEmpty(ui)) node.Fields["private-key"] = ui;

        PutIfAny(node.Fields, "hostname", p.QAny("hostname"));
        PutIfAny(node.Fields, "control-url", p.QAny("control-url", "control"));
        PutIfAny(node.Fields, "state-dir", p.QAny("state-dir"));
        if (p.Flag("ephemeral")) node.Fields["ephemeral"] = true;
        if (p.Flag("accept-routes", "acceptroutes")) node.Fields["accept-routes"] = true;
        return node;
    }

    // ===================== SOCKS5 / HTTP 上游代理 =====================

    private static NodeInfo ParseSocks(string link)
    {
        var scheme = link[..link.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant();
        var p = Split(link, scheme);
        var ui = Unescape(p.UserInfo).Split(':', 2);

        return new NodeInfo
        {
            Name = PickName(p.Fragment, "SOCKS5节点"),
            Type = "socks5",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 1080,
                ["username"] = ui.Length > 0 ? ui[0] : "",
                ["password"] = ui.Length > 1 ? ui[1] : "",
                ["udp"] = true
            }
        };
    }

    private static NodeInfo? ParseHttp(string link)
    {
        var scheme = link[..link.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant();
        var p = Split(link, scheme);

        // 保护：普通网页 URL（无显式端口 / 带路径）不能被当成节点
        if (p.Port <= 0) return null;
        if (p.Path.Length > 1) return null;

        var ui = Unescape(p.UserInfo).Split(':', 2);
        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, scheme == "https" ? "HTTPS节点" : "HTTP节点"),
            Type = "http",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port,
                ["username"] = ui.Length > 0 ? ui[0] : "",
                ["password"] = ui.Length > 1 ? ui[1] : ""
            }
        };
        if (scheme == "https")
        {
            node.Fields["tls"] = true;
            PutIfAny(node.Fields, "sni", p.QAny("sni", "servername"));
            if (p.Flag("allowInsecure", "insecure", "skip-cert-verify"))
                node.Fields["skip-cert-verify"] = true;
        }
        return node;
    }

    // ===================== Snell =====================

    private static NodeInfo ParseSnell(string link)
    {
        var p = Split(link, "snell");
        var node = new NodeInfo
        {
            Name = PickName(p.Fragment, "Snell节点"),
            Type = "snell",
            Fields = new()
            {
                ["server"] = p.Host,
                ["port"] = p.Port > 0 ? p.Port : 443,
                ["psk"] = Unescape(p.UserInfo),
                ["version"] = int.TryParse(p.QAny("version"), out var ver) && ver > 0 ? ver : 3,
                ["udp"] = true
            }
        };
        var obfs = p.QAny("obfs");
        if (!string.IsNullOrEmpty(obfs))
        {
            var o = new Dictionary<string, object> { ["mode"] = obfs };
            PutIfAny(o, "host", p.QAny("obfs-host", "obfs_host"));
            node.Fields["obfs-opts"] = o;
        }
        return node;
    }
}
