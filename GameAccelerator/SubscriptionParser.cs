using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameAccelerator;

/// <summary>订阅解析器：Clash YAML / base64 分享链接 / Xray JSON</summary>
public static class SubscriptionParser
{
    public static (List<NodeInfo> nodes, string error) Parse(string content)
    {
        content = content.Trim();
        if (string.IsNullOrEmpty(content)) return (new(), "内容为空");

        try
        {
            // 1) Clash YAML 订阅（含 proxies:）
            if (Regex.IsMatch(content, @"^proxies\s*:", RegexOptions.Multiline))
                return (FilterAds(ParseClashYaml(content)), "");

            // 2) Xray / v2ray JSON 订阅（含 outbounds）
            if (content.StartsWith("{") && content.Contains("outbounds"))
                return (FilterAds(ParseXrayJson(content)), "");

            // 3) base64 订阅（解码后是分享链接列表）
            var decoded = TryBase64(content);
            if (decoded != null)
                return (FilterAds(ParseShareLinks(decoded)), "");

            // 4) 纯分享链接列表
            if (content.Contains("://"))
                return (FilterAds(ParseShareLinks(content)), "");

            return (new(), "无法识别的订阅格式（支持 Clash YAML / base64 / Xray JSON）");
        }
        catch (Exception ex)
        {
            return (new(), $"解析失败: {ex.Message}");
        }
    }

    /// <summary>机场会在订阅里塞“剩余流量 / 套餐到期”这类条目（也是真节点格式），点了连不上还会干扰选择</summary>
    private static readonly string[] AdMarkers =
    {
        "剩余流量", "套餐到期", "到期时间", "流量重置", "距离下次",
        "官网", "购买套餐", "续费", "客服"
    };

    /// <summary>过滤广告/信息占位节点</summary>
    private static List<NodeInfo> FilterAds(List<NodeInfo> nodes)
        => nodes.Where(n => !AdMarkers.Any(m => n.Name.Contains(m, StringComparison.Ordinal))).ToList();

    private static string? TryBase64(string s)
    {
        try
        {
            s = s.Replace("\r", "").Replace("\n", "").Replace(" ", "");
            s = s.Replace('-', '+').Replace('_', '/');
            while (s.Length % 4 != 0) s += '=';
            var bytes = Convert.FromBase64String(s);
            var text = Encoding.UTF8.GetString(bytes);
            // 解码后应包含分享链接
            if (text.Contains("://")) return text;
        }
        catch { }
        return null;
    }

    private static List<NodeInfo> ParseShareLinks(string text)
    {
        var result = new List<NodeInfo>();
        foreach (var line in text.Split('\n'))
        {
            var link = line.Trim();
            var node = NodeParser.Parse(link);
            if (node != null) result.Add(node);
        }
        return result;
    }

    /// <summary>轻量 Clash YAML 解析：只提取 proxies 块的常见字段（零第三方依赖）</summary>
    private static List<NodeInfo> ParseClashYaml(string content)
    {
        var nodes = new List<NodeInfo>();
        var lines = content.Replace("\r", "").Split('\n');
        int i = 0;

        // 找到 proxies: 行
        while (i < lines.Length && !Regex.IsMatch(lines[i], @"^proxies\s*:")) i++;
        if (i >= lines.Length) return nodes;
        i++;

        while (i < lines.Length)
        {
            var line = lines[i];
            // 遇到下一个顶级块则停止
            if (Regex.IsMatch(line, @"^\S")) break;
            var tm = Regex.Match(line, @"^\s*-\s*(.+)$");
            if (!tm.Success) { i++; continue; }

            var fields = new Dictionary<string, object>();
            string first = tm.Groups[1].Value.Trim();

            bool isFlowMap = first.StartsWith("{");
            if (isFlowMap)
            {
                // 行内 flow map 格式，单行已表达全部字段：
                //   - {name: "xxx", server: 1.2.3.4, type: vless, ws-opts: {path: /a}}
                // 注意：不能再往下读"后续缩进行"，否则会把下一个 "- { ... }" 项当成子字段吞掉
                // （导致整份订阅被合并成 1 个节点，还多出 "- { name" 这种垃圾字段）。
                foreach (var kv in ParseFlowMap(first)) fields[kv.Key] = kv.Value;
                i++;
            }
            else
            {
                var kv0 = first.Split(':', 2);
                if (kv0.Length == 2) fields[kv0[0].Trim()] = CleanYamlValue(kv0[1]);

                int itemIndent = line.Length - line.TrimStart().Length;   // 项目符号 “-” 的缩进
                i++;

                // 块状格式：按缩进层级解析，支持嵌套 map 与字符串列表。
                //   例如：  reality-opts:
                //              public-key: ...
                //   或者：  alpn:
                //              - h2
                //              - http/1.1
                // 旧实现遇到 "- " 开头的行就 break，于是 alpn/dns 这类列表
                // 会把当前节点提前截断，后面的字段（uuid / reality-opts / ws-opts）全丢，
                // 节点看起来存在但永远连不上。现在改为把列表项归给最近声明的 key。
                var stack = new Stack<(int indent, Dictionary<string, object> dict)>();
                stack.Push((itemIndent, fields));

                // 延迟判定：`key:` 后面既可能是嵌套 map 也可能是列表，
                // 由下一行的形态（是 "- xxx" 还是 "k: v"）决定。
                string pendingKey = "";
                int pendingIndent = -1;
                Dictionary<string, object> pendingParent = fields;
                // 正在填充的列表（alpn: 下连续多个 "- h2" / "- http/1.1"）
                List<object>? activeList = null;
                int activeListIndent = -1;

                while (i < lines.Length)
                {
                    var l = lines[i];
                    if (l.Trim().Length == 0) { i++; continue; }

                    int ind = l.Length - l.TrimStart().Length;
                    if (ind <= itemIndent) break;                    // 回到项目同级/更浅 → 新项或新顶级块
                    var trimmed = l.TrimStart();

                    // ---- 列表项 ----
                    if (trimmed.StartsWith("- ") || trimmed == "-")
                    {
                        var item = CleanYamlValue(trimmed.TrimStart('-').Trim());
                        if (activeList != null && ind == activeListIndent)
                        {
                            // 同一列表的后续项（alpn 的第二、三个值）
                            activeList.Add(item);
                        }
                        else if (pendingKey.Length > 0 && ind > pendingIndent)
                        {
                            List<object> lst;
                            if (pendingParent.TryGetValue(pendingKey, out var cur) && cur is List<object> exist)
                                lst = exist;
                            else
                            {
                                lst = new List<object>();
                                pendingParent[pendingKey] = lst;
                            }
                            lst.Add(item);
                            activeList = lst;
                            activeListIndent = ind;
                            // 已经定型为列表，后续同缩进的键不能再把它覆盖成空串
                            pendingKey = "";
                        }
                        // 不属于任何 key 的游离列表项：跳过，绝不能 break
                        i++;
                        continue;
                    }

                    // ---- 键值行 ----
                    var km = Regex.Match(l, @"^(\s*)([^:]+):\s*(.*)$");
                    if (!km.Success) { i++; continue; }

                    int indent = km.Groups[1].Length;
                    var key = km.Groups[2].Value.Trim();
                    var val = km.Groups[3].Value.Trim();

                    // 回到列表同级或更浅 → 列表结束
                    if (activeList != null && indent <= activeListIndent) activeList = null;

                    // 上一行的 pending 现在可以定型了
                    if (pendingKey.Length > 0)
                    {
                        bool already = pendingParent.TryGetValue(pendingKey, out var pv2)
                                       && pv2 is Dictionary<string, object> or List<object>;
                        if (indent > pendingIndent)
                        {
                            // 更深缩进 → 是嵌套 map
                            var child = new Dictionary<string, object>();
                            pendingParent[pendingKey] = child;
                            stack.Push((pendingIndent, child));
                        }
                        else if (!already)
                        {
                            pendingParent[pendingKey] = "";
                        }
                        pendingKey = "";
                    }

                    while (stack.Count > 1 && indent <= stack.Peek().indent) stack.Pop();
                    var parent = stack.Peek().dict;

                    if (val.Length == 0)
                    {
                        pendingKey = key;
                        pendingIndent = indent;
                        pendingParent = parent;
                    }
                    else if (val.StartsWith("{"))
                    {
                        parent[key] = ParseFlowMap(val);
                    }
                    else if (val.StartsWith("["))
                    {
                        parent[key] = ParseInlineList(val);   // 解析成真正的列表
                    }
                    else
                    {
                        parent[key] = CleanYamlValue(val);
                    }
                    i++;
                }

                // 结尾还留着的 pending（`key:` 后面什么都没有）按空字符串处理
                if (pendingKey.Length > 0
                    && !(pendingParent.TryGetValue(pendingKey, out var pvEnd)
                         && pvEnd is Dictionary<string, object> or List<object>))
                    pendingParent[pendingKey] = "";
            }

            var type = fields.TryGetValue("type", out var t) ? t.ToString() ?? "" : "";
            var name = fields.TryGetValue("name", out var n) ? n.ToString() ?? "节点" : "节点";
            if (string.IsNullOrEmpty(type)) continue;

            // 规整字段：mihomo 需要的
            var node = new NodeInfo { Name = name, Type = type.Trim().ToLowerInvariant() };
            foreach (var kv in fields)
            {
                if (kv.Key is "type" or "name") continue;
                node.Fields[kv.Key] = kv.Value;
            }
            if (!node.Fields.ContainsKey("udp")) node.Fields["udp"] = true;
            NormalizeNode(node);
            // 类型/必填字段不合法就丢弃：一个坏节点会让 mihomo 拒绝整份配置、内核起不来
            if (!NodeParser.IsUsable(node)) continue;
            nodes.Add(node);
        }
        return nodes;
    }

    /// <summary>解析行内 flow map：{k: v, k: {k2: v2}, k3: "带,逗号的值"}</summary>
    private static Dictionary<string, object> ParseFlowMap(string s)
    {
        var result = new Dictionary<string, object>();
        s = s.Trim();
        if (!s.StartsWith("{")) return result;

        // 去掉最外层 {}
        s = s[1..];
        var last = s.LastIndexOf('}');
        if (last >= 0) s = s[..last];

        foreach (var pair in SplitFlowItems(s))
        {
            var idx = pair.IndexOf(':');
            if (idx <= 0) continue;
            var key = pair[..idx].Trim().Trim('"', '\'');
            var val = pair[(idx + 1)..].Trim();
            if (key.Length == 0) continue;

            if (val.StartsWith("{"))
                result[key] = ParseFlowMap(val);
            else if (val.StartsWith("["))
                result[key] = ParseInlineList(val);   // 解析成真正的列表，否则 alpn 会变成一个假字符串
            else
                result[key] = CleanYamlValue(val);
        }
        return result;
    }

    /// <summary>按顶层逗号分割（忽略引号内、{} 和 [] 内的逗号）</summary>
    private static IEnumerable<string> SplitFlowItems(string s)
    {
        int depth = 0, start = 0;
        bool inQuote = false;
        char quoteChar = '\0';

        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (inQuote)
            {
                if (c == quoteChar) inQuote = false;
                continue;
            }
            if (c == '"' || c == '\'') { inQuote = true; quoteChar = c; continue; }
            if (c == '{' || c == '[') depth++;
            else if (c == '}' || c == ']') depth--;
            else if (c == ',' && depth == 0)
            {
                yield return s[start..i];
                start = i + 1;
            }
        }
        if (start < s.Length) yield return s[start..];
    }

    /// <summary>解析内联列表：[h2, http/1.1] / ["a", "b"] / [1, 2]</summary>
    private static List<object> ParseInlineList(string v)
    {
        var list = new List<object>();
        v = v.Trim().TrimStart('[').TrimEnd(']');
        foreach (var part in SplitFlowItems(v))
        {
            var t = part.Trim();
            if (t.Length == 0) continue;
            list.Add(CleanYamlValue(t));
        }
        return list;
    }

    /// <summary>
    /// 规整 Clash 订阅里的字段名，让它们符合 mihomo 的实际字段：
    ///   - trojan 用 sni（订阅里常写成 servername，mihomo 会忽略 → 握手失败）
    ///   - vless/vmess 的 ws 参数必须放在 ws-opts 里（平铺的 path/host 无效）
    ///   - reality-opts 缺失时用平铺的 public-key/short-id 补回来
    /// </summary>
    /// <summary>
    /// 某些客户端/机场的私有字段，mihomo 不认（部分会导致配置校验失败）。
    /// 例如 hysteria2 同时给 ports 和 mport，mport 只是别的客户端的写法。
    /// </summary>
    private static readonly string[] JunkFields =
    {
        "mport", "mport-range", "obfsParam", "obfs_param",
        "client-fingerprint-name", "handshake-mode",
        "plugin-opts-name", "upmbps", "downmbps"
    };

    private static void NormalizeNode(NodeInfo node)
    {
        var f = node.Fields;

        foreach (var junk in JunkFields)
            f.Remove(junk);

        // trojan：servername → sni
        if (node.Type == "trojan" && !f.ContainsKey("sni") && f.TryGetValue("servername", out var sn))
        {
            f["sni"] = sn;
            f.Remove("servername");
        }

        // reality：平铺的 public-key / short-id 折叠回 reality-opts
        if (!f.ContainsKey("reality-opts"))
        {
            var pbk = f.TryGetValue("public-key", out var pk) ? pk?.ToString() : null;
            if (!string.IsNullOrEmpty(pbk))
            {
                var ro = new Dictionary<string, object> { ["public-key"] = pbk };
                if (f.TryGetValue("short-id", out var sid) && sid?.ToString() is { Length: > 0 } sidStr)
                    ro["short-id"] = sidStr;
                f["reality-opts"] = ro;
                f.Remove("public-key");
                f.Remove("short-id");
            }
        }

        // 平铺的 path/host 落到 ws-opts（只对 ws 系有效；grpc 的 path 就是 service-name）
        var net = f.TryGetValue("network", out var nv) ? nv?.ToString()?.ToLowerInvariant() ?? "" : "";
        if (net is "ws" or "websocket" or "httpupgrade")
        {
            var hasPath = f.TryGetValue("path", out var pv) && pv?.ToString() is { Length: > 0 };
            var hasHost = f.TryGetValue("host", out var hv) && hv?.ToString() is { Length: > 0 };
            if (hasPath || hasHost)
            {
                var ws = f.TryGetValue("ws-opts", out var wo) && wo is Dictionary<string, object> d
                    ? d : new Dictionary<string, object>();
                if (hasPath && !ws.ContainsKey("path")) ws["path"] = pv!.ToString()!;
                if (hasHost && !ws.ContainsKey("headers"))
                    ws["headers"] = new Dictionary<string, object> { ["Host"] = hv!.ToString()! };
                if (ws.Count > 0) f["ws-opts"] = ws;
                f.Remove("path");
                f.Remove("host");
            }
            if (net == "httpupgrade")
            {
                if (f["ws-opts"] is Dictionary<string, object> w2) w2["v2ray-http-upgrade"] = true;
                f["network"] = "ws";
            }
        }
        else if (net == "grpc" && !f.ContainsKey("grpc-opts"))
        {
            var svc = f.TryGetValue("service-name", out var s1) ? s1?.ToString()
                    : f.TryGetValue("serviceName", out var s2) ? s2?.ToString() : null;
            if (!string.IsNullOrEmpty(svc))
                f["grpc-opts"] = new Dictionary<string, object> { ["grpc-service-name"] = svc };
            f.Remove("service-name");
            f.Remove("serviceName");
        }
    }

    private static object CleanYamlValue(string v)
    {
        v = v.Trim();
        v = v.Trim('"', '\'');
        if (bool.TryParse(v, out var b)) return b;
        if (int.TryParse(v, out var n)) return n;
        return v;
    }

    private static List<NodeInfo> ParseXrayJson(string content)
    {
        var nodes = new List<NodeInfo>();
        using var doc = JsonDocument.Parse(content);
        if (!doc.RootElement.TryGetProperty("outbounds", out var outbounds)) return nodes;

        foreach (var ob in outbounds.EnumerateArray())
        {
            if (!ob.TryGetProperty("protocol", out var proto)) continue;
            var protocol = proto.GetString() ?? "";
            if (protocol == "freedom" || protocol == "block" || protocol == "blackhole") continue;

            try
            {
                var settings = ob.TryGetProperty("settings", out var s) ? s : default(JsonElement);
                var stream = ob.TryGetProperty("streamSettings", out var ss) ? ss : default(JsonElement);
                string GetS(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) ? v.ToString() : "";

                var node = new NodeInfo { Name = "Xray节点", Type = protocol };

                if (protocol == "vmess" && settings.ValueKind == JsonValueKind.Object)
                {
                    var vnext = settings.GetProperty("vnext")[0];
                    node.Fields["server"] = GetS(vnext, "address");
                    node.Fields["port"] = vnext.TryGetProperty("port", out var pt) ? pt.GetInt32() : 443;
                    var user = vnext.GetProperty("users")[0];
                    node.Fields["uuid"] = GetS(user, "id");
                    node.Fields["alterId"] = user.TryGetProperty("alterId", out var aid) ? aid.GetInt32() : 0;
                    node.Fields["cipher"] = "auto";
                    node.Name = GetS(user, "ps");
                    if (string.IsNullOrEmpty(node.Name)) node.Name = "VMess节点";
                }
                else if (protocol == "trojan" && settings.ValueKind == JsonValueKind.Object)
                {
                    var srv = settings.GetProperty("servers")[0];
                    node.Fields["server"] = GetS(srv, "address");
                    node.Fields["port"] = srv.TryGetProperty("port", out var pt) ? pt.GetInt32() : 443;
                    node.Fields["password"] = GetS(srv, "password");
                    node.Name = GetS(srv, "ps");
                    if (string.IsNullOrEmpty(node.Name)) node.Name = "Trojan节点";
                }
                else if (protocol == "vless" && settings.ValueKind == JsonValueKind.Object)
                {
                    var vnext = settings.GetProperty("vnext")[0];
                    node.Fields["server"] = GetS(vnext, "address");
                    node.Fields["port"] = vnext.TryGetProperty("port", out var pt) ? pt.GetInt32() : 443;
                    var user = vnext.GetProperty("users")[0];
                    node.Fields["uuid"] = GetS(user, "id");
                    node.Name = GetS(user, "ps");
                    if (string.IsNullOrEmpty(node.Name)) node.Name = "VLESS节点";
                }
                else continue;

                if (stream.ValueKind == JsonValueKind.Object)
                {
                    var net = GetS(stream, "network");
                    if (!string.IsNullOrEmpty(net) && net != "tcp") node.Fields["network"] = net;

                    var security = GetS(stream, "security");
                    if (security is "tls" or "reality" or "xtls") node.Fields["tls"] = true;

                    // 证书/SNI
                    var tls = stream.TryGetProperty("tlsSettings", out var ts) ? ts : default(JsonElement);
                    var sni = GetS(tls, "serverName");
                    if (!string.IsNullOrEmpty(sni)) node.Fields["servername"] = sni;
                    var fp = GetS(tls, "fingerprint");
                    if (!string.IsNullOrEmpty(fp)) node.Fields["client-fingerprint"] = fp;
                    if (GetS(tls, "allowInsecure") is "true" or "1") node.Fields["skip-cert-verify"] = true;
                    if (tls.ValueKind == JsonValueKind.Object && tls.TryGetProperty("alpn", out var alpnEl)
                        && alpnEl.ValueKind == JsonValueKind.Array)
                        node.Fields["alpn"] = alpnEl.EnumerateArray()
                            .Select(x => (object)(x.GetString() ?? "")).Where(x => (string)x != "").ToList();

                    // Reality：Xray 把参数放在 realitySettings 里，不转成 reality-opts 会必然握手失败
                    if (security == "reality" && stream.TryGetProperty("realitySettings", out var rs))
                    {
                        var pbk = GetS(rs, "publicKey");
                        var sid = GetS(rs, "shortId");
                        var rname = GetS(rs, "serverName");
                        if (!string.IsNullOrEmpty(rname)) node.Fields["servername"] = rname;
                        if (!string.IsNullOrEmpty(pbk))
                        {
                            var ro = new Dictionary<string, object> { ["public-key"] = pbk };
                            if (!string.IsNullOrEmpty(sid)) ro["short-id"] = sid;
                            node.Fields["reality-opts"] = ro;
                        }
                        var rfp = GetS(rs, "fingerprint");
                        if (!string.IsNullOrEmpty(rfp)) node.Fields["client-fingerprint"] = rfp;
                    }

                    // 传输层参数
                    if (net is "ws" or "httpupgrade" && stream.TryGetProperty("wsSettings", out var ws))
                    {
                        var o = new Dictionary<string, object>();
                        var path = GetS(ws, "path");
                        if (!string.IsNullOrEmpty(path)) o["path"] = path;
                        var host = GetS(ws, "host");
                        if (string.IsNullOrEmpty(host) && ws.TryGetProperty("headers", out var hdrs)
                            && hdrs.ValueKind == JsonValueKind.Object && hdrs.TryGetProperty("Host", out var hv))
                            host = hv.ToString();
                        if (!string.IsNullOrEmpty(host))
                            o["headers"] = new Dictionary<string, object> { ["Host"] = host };
                        if (net == "httpupgrade") o["v2ray-http-upgrade"] = true;
                        if (o.Count > 0) node.Fields["ws-opts"] = o;
                        node.Fields["network"] = "ws";
                    }
                    else if (net == "grpc" && stream.TryGetProperty("grpcSettings", out var grpc))
                    {
                        var svc = GetS(grpc, "serviceName");
                        if (!string.IsNullOrEmpty(svc))
                            node.Fields["grpc-opts"] = new Dictionary<string, object> { ["grpc-service-name"] = svc };
                    }
                    else if (net is "h2" or "http" && stream.TryGetProperty("httpSettings", out var h2))
                    {
                        node.Fields["network"] = "h2";
                        var o = new Dictionary<string, object>();
                        var path = GetS(h2, "path");
                        if (!string.IsNullOrEmpty(path)) o["path"] = path;
                        if (h2.TryGetProperty("host", out var hh) && hh.ValueKind == JsonValueKind.Array)
                            o["host"] = hh.EnumerateArray().Select(x => (object)(x.GetString() ?? "")).ToList();
                        if (o.Count > 0) node.Fields["h2-opts"] = o;
                    }
                }
                node.Fields["udp"] = true;
                NormalizeNode(node);
                if (!NodeParser.IsUsable(node)) continue;
                nodes.Add(node);
            }
            catch { /* 跳过异常节点 */ }
        }
        return nodes;
    }
}
