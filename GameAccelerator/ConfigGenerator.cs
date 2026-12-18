using System.Text;

namespace GameAccelerator;

/// <summary>按勾选的加速项 + 节点，生成 mihomo 配置（只加速选中流量）</summary>
public static class ConfigGenerator
{
    /// <summary>主代理组名（GUI、测速、切换节点都用这一个常量，避免拼错导致 API 404）</summary>
    public const string MainGroupName = "🎯 加速节点";
    /// <summary>
    /// 自动选择组名。已不再生成 url-test 组（200 节点每 5 分钟全测一次纯属浪费），
    /// 保留常量只为兼容旧代码引用。
    /// </summary>
    [Obsolete("已移除自动选择组，改用【自动选最快】按钮直接切节点")]
    public const string AutoGroupName = "🚀 自动选择";

    /// <summary>
    /// 生成 mihomo 配置。
    /// probeMode=true 时生成"探测专用"配置：不开 TUN、不做 url-test 自动测速、
    /// 所有流量都走主组（否则探测测到的是 DIRECT 而不是节点）。
    /// 之前是靠字符串替换 yaml.Replace("interval: 300", ...) 打补丁，很脆弱。
    /// </summary>
    public static string Generate(AppConfig cfg, List<NodeInfo> nodes, List<AccelItem> allItems,
                                  string? defaultNode = null, bool probeMode = false,
                                  bool relaxCertVerify = false)
    {
        var selected = allItems.Where(i => cfg.SelectedItems.Contains(i.Key)).ToList();
        var sb = new StringBuilder();

        sb.AppendLine("# ===== 游戏加速器自动生成配置 =====");
        sb.AppendLine($"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"# 加速项: {string.Join(", ", selected.Select(i => i.Name))}");
        sb.AppendLine($"# 节点数: {nodes.Count}");
        sb.AppendLine();

        // 基础端口：只开 mixed-port（http+socks 混合）和 socks-port（供 UDP 探测用）
        // 不开额外的 port，减少与已装代理软件（Clash 等）的端口冲突
        sb.AppendLine($"mixed-port: {cfg.MixedPort}");
        sb.AppendLine($"socks-port: {cfg.MixedPort + 1}");
        sb.AppendLine("allow-lan: false");
        sb.AppendLine("mode: rule");
        // warning 级别：info 会记录每条连接的详细信息，I/O 开销不小，
        // 而界面上根本看不到内核日志（只在失败时读 tail）
        sb.AppendLine("log-level: warning");
        // always：连接页需要看到每个连接所属的进程名。
        // strict 只在规则里含 PROCESS-NAME 等情况才查进程；
        // “绕过中国大陆”这类纯 GEOIP/MATCH 规则下 metadata.process 会是空的，
        // 连接页就看不到是哪个程序在上网。测速探测配置（probeMode）不需要进程名，仍用 strict。
        sb.AppendLine(probeMode ? "find-process-mode: strict" : "find-process-mode: always");
        sb.AppendLine();

        // TUN
        if (cfg.EnableTun)
        {
            sb.AppendLine("tun:");
            sb.AppendLine("  enable: true");
            // 协议栈由用户配置决定（system / gvisor / mixed），默认 mixed。
            //
            // 历史教训：曾经把「进不去对局」归因为 gvisor 阻断 UDP，但那是错的 ——
            // system 栈下同样出现过 up>0/down=0，真因是节点出口到游戏服务器不通。
            // 所以排查这类问题请用 tools/诊断游戏链路.py 看 UDP 的 up/down 是否对等，
            // 而不是凭栈类型猜。
            var stack = (cfg.TunStack ?? "").Trim().ToLowerInvariant();
            if (stack is not ("system" or "gvisor" or "mixed")) stack = "mixed";
            sb.AppendLine($"  stack: {stack}");
            // MTU 不写会走内核默认 9000，游戏的大 UDP 包（握手/状态同步）超过路径 MTU 时
            // 会被静默丢弃，表现同样是“能测速、进不去对局”。1500 是绝大多数线路的安全值。
            sb.AppendLine("  mtu: 1500");
            sb.AppendLine("  auto-route: true");
            sb.AppendLine("  auto-detect-interface: true");
            // strict-route：严格执行路由规则 + 防火墙规则防 DNS 泄漏。
            // 默认不开：Windows 下它要改防火墙，且会让 VirtualBox 等虚拟网卡软件异常；
            // 游戏加速器不是隐私工具，DNS 泄漏不是主要矛盾，稳定性优先。
            // 需要时可在界面配置里开启（见 AppConfig.StrictRoute）。
            if (cfg.StrictRoute) sb.AppendLine("  strict-route: true");
            sb.AppendLine("  dns-hijack:");
            sb.AppendLine("    - any:53");
            sb.AppendLine();
        }

        // DNS
        //
        // 为什么主 DNS 用 UDP 而不是 DoH：
        //   实测 DoH（https://223.5.5.5/dns-query）首解析要 280~870ms，
        //   而 UDP DNS 只要几 ms —— DoH 要先建 TCP+TLS 握手。
        //   fake-ip 模式下解析是异步的，但首次访问任何域名仍会慢半秒。
        //   DoH 的价值是抗污染，放在 fallback 里当兜底就够了。
        sb.AppendLine("dns:");
        sb.AppendLine("  enable: true");
        sb.AppendLine("  enhanced-mode: fake-ip");
        sb.AppendLine("  fake-ip-range: 198.18.0.1/16");
        // default-nameserver：用来解析 DNS 服务器自身的域名。
        // 必须是纯 IP（不能再是域名，否则递归依赖），DoH 域名就靠它解析。
        sb.AppendLine("  default-nameserver:");
        sb.AppendLine("    - 223.5.5.5");
        sb.AppendLine("    - 119.29.29.29");
        sb.AppendLine("  nameserver:");
        sb.AppendLine("    - 223.5.5.5");
        sb.AppendLine("    - 119.29.29.29");
        // 域名分流：国内域名直用国内 DNS（快、无污染风险），
        // 其余域名才走 fallback（DoH 抗污染）。
        sb.AppendLine("  nameserver-policy:");
        sb.AppendLine("    \"+.cn\": [223.5.5.5, 119.29.29.29]");
        sb.AppendLine("    \"+.qq.com\": [119.29.29.29]");
        sb.AppendLine("    \"+.aliyun.com\": [223.5.5.5]");
        sb.AppendLine("    \"+.163.com\": [119.29.29.29]");
        sb.AppendLine("    \"+.bilibili.com\": [223.5.5.5, 119.29.29.29]");
        // fallback 只在“主 DNS 的结果可疑”时启用，必须配 fallback-filter，
        // 否则它会无条件参与解析，白白多一次 DoH 往返。
        //
        // 探测模式（测速）跳过这一段：fallback-filter.geoip 会强制内核加载 GeoIP 库，
        // 一旦工作目录里没有 geoip.metadb，内核就会尝试联网下载；
        // 下载失败（内网/超时）→ 配置校验失败 → 内核直接退出 → 测速全废。
        // 而测速只测延迟，根本不需要 DNS fallback。
        if (!probeMode)
        {
            sb.AppendLine("  fallback:");
            sb.AppendLine("    - https://223.5.5.5/dns-query");
            sb.AppendLine("    - https://doh.pub/dns-query");
            sb.AppendLine("  fallback-filter:");
            sb.AppendLine("    geoip: true");
            sb.AppendLine("    geoip-code: CN");
            sb.AppendLine("    ipcidr:");
            sb.AppendLine("      - 240.0.0.0/4");
        }
        // fake-ip-filter：这些域名返回真实 IP，不走 fake-ip。
        // 反作弊/语音/系统服务拿 fake-ip（198.18.x.x）会异常。
        sb.AppendLine("  fake-ip-filter:");
        // fake-ip-filter 的域名语法：`*` 必须占满整个 label（以 . 分隔的一段）。
        //   *.stun.*        ✅ 合法
        //   +.stun.*        ✅ 合法
        //   stun.l.google.com ✅ 合法（精确）
        //   *stun*          ❌ 非法！会让整份配置校验失败、内核直接退出
        // 曾因误改成 *stun* 导致“测速时内核启动直接退出”。
        sb.AppendLine("    - \"*.stun.*\"");
        sb.AppendLine("    - \"*.ntp.*\"");
        // 精确列出实际用到的探测服务器，避免依赖通配符的匹配细节
        sb.AppendLine("    - \"stun.l.google.com\"");
        sb.AppendLine("    - \"stun.cloudflare.com\"");
        sb.AppendLine("    - \"stun.nextcloud.com\"");
        sb.AppendLine("    - \"*.pool.ntp.org\"");
        sb.AppendLine("    - \"+.pubg.com\"");
        sb.AppendLine("    - \"+.pubg.org\"");
        sb.AppendLine("    - \"+.battleye.com\"");
        sb.AppendLine("    - \"+.ea.com\"");
        sb.AppendLine("    - \"+.easyanticheat.net\"");
        sb.AppendLine("    - \"+.easyanticheat.com\"");
        sb.AppendLine("    - \"+.epicgames.com\"");
        sb.AppendLine("    - \"+.riotgames.com\"");
        sb.AppendLine("    - \"+.steampowered.com\"");
        sb.AppendLine("    - \"+.valve.net\"");
        sb.AppendLine("    - \"+.discord.com\"");
        sb.AppendLine("    - \"+.microsoft.com\"");
        sb.AppendLine("    - \"+.windowsupdate.com\"");
        sb.AppendLine("    - \"+.msftconnecttest.com\"");
        sb.AppendLine("    - \"localhost.ptlogin2.qq.com\"");
        sb.AppendLine();

        // 节点
        sb.AppendLine("proxies:");
        if (nodes.Count == 0)
        {
            sb.AppendLine("  # 无节点（请添加订阅或手动节点）");
        }
        else
        {
            foreach (var node in nodes)
                sb.AppendLine(node.ToYaml(relaxCertVerify));
        }
        sb.AppendLine();

        // 代理组
        sb.AppendLine("proxy-groups:");
        sb.AppendLine($"  - name: \"{MainGroupName}\"");
        sb.AppendLine("    type: select");
        sb.AppendLine("    proxies:");
        // mihomo 的 select 组默认选中第一个成员：把用户选中的节点放第一位，
        // 即使后面 API 切换失败也不会静默跑到别的节点。
        //
        // 不再生成 url-test 自动选择组：200 个节点每 5 分钟全测一轮 = 200 个 HTTPS 请求，
        // 消耗节点流量和 CPU，而用户实际只用 1 个节点。
        // 需要“最快节点”时用界面上的【自动选最快】按钮（按已测结果直接切）。
        var hasDefault = !string.IsNullOrEmpty(defaultNode) && nodes.Any(n => n.Name == defaultNode);
        if (hasDefault)
            sb.AppendLine($"      - \"{defaultNode!.Replace("\"", "\\\"")}\"");
        foreach (var node in nodes)
        {
            if (hasDefault && node.Name == defaultNode) continue;
            var safeName = node.Name.Replace("\"", "\\\"");
            sb.AppendLine($"      - \"{safeName}\"");
        }
        sb.AppendLine("      - DIRECT");
        sb.AppendLine();

        // 路由模式：绕过中国大陆 / 全局代理（模式型项目没有规则集，只改兜底策略）
        bool globalMode = selected.Any(i => i.RouteMode == "global");
        bool bypassCn = selected.Any(i => i.RouteMode == "bypass-cn");
        var finalTarget = (globalMode || bypassCn) ? MainGroupName : "DIRECT";

        // Rule providers（只写选中项的规则集；模式型项目 Sets 为空，不会写出空块）
        var providers = new List<RuleSetDef>();
        foreach (var item in selected)
            foreach (var s in item.Sets)
                if (providers.All(p => p.Id != s.Id)) providers.Add(s);

        if (selected.Count == 0)
        {
            if (probeMode)
            {
                // 探测配置没有任何加速项：全部流量必须走节点组，否则测到的是 DIRECT
                sb.AppendLine("rules:");
                sb.AppendLine($"  - MATCH,{MainGroupName}");
            }
            else
            {
                // 显式写 MATCH,DIRECT，避免空 rules 导致 mihomo 行为不确定
                sb.AppendLine("# 未勾选任何加速项（全部直连）");
                sb.AppendLine("rules:");
                sb.AppendLine("  - MATCH,DIRECT");
            }
        }
        else
        {
            if (providers.Count > 0)
            {
                sb.AppendLine("rule-providers:");
                foreach (var s in providers)
                {
                    sb.AppendLine($"  {s.Id}:");
                    sb.AppendLine("    type: file");
                    sb.AppendLine($"    behavior: {s.Behavior}");
                    sb.AppendLine($"    path: ./rules/{s.File}");
                }
                sb.AppendLine();
            }

            sb.AppendLine("rules:");

            // ===== 规则顺序很重要，从上到下第一个命中生效 =====

            // 1) 局域网 / 本机直连（游戏内 LAN、本地服务）
            sb.AppendLine("  - IP-CIDR,127.0.0.0/8,DIRECT,no-resolve");
            sb.AppendLine("  - IP-CIDR,10.0.0.0/8,DIRECT,no-resolve");
            sb.AppendLine("  - IP-CIDR,172.16.0.0/12,DIRECT,no-resolve");
            sb.AppendLine("  - IP-CIDR,192.168.0.0/16,DIRECT,no-resolve");

            // 2) 域名类规则集（behavior=classical，精确匹配，不需要 DNS 解析）
            //    注意：规则行不能给目标组名加引号，否则 mihomo 会把引号当成名字的一部分
            var domainIds = new HashSet<string>();
            var ipIds = new HashSet<string>();
            foreach (var item in selected)
                foreach (var s in item.Sets)
                {
                    if (domainIds.Contains(s.Id) || ipIds.Contains(s.Id)) continue;
                    (s.Behavior == "ipcidr" ? ipIds : domainIds).Add(s.Id);
                }

            foreach (var id in domainIds)
                sb.AppendLine($"  - RULE-SET,{id},{MainGroupName}");

            // 3) 进程名规则：游戏流量全部走节点
            //    （连哪个服由节点出口地区决定，游戏自动按网络位置匹配服务器）
            //    重要：必须排在 GEOIP,CN 之前。否则游戏对局服务器的 IP 一旦被 GeoIP 判成 CN，
            //    就会先命中直连，进程名规则永远轮不到 → 大厅能进、对局进不去。
            foreach (var item in selected)
                foreach (var pn in item.ProcessNames)
                    sb.AppendLine($"  - PROCESS-NAME,{pn},{MainGroupName}");

            // 3.5) UDP 兜底：只在勾了依赖 UDP 的加速项时加
            //
            // 对局流量是 UDP 直连游戏服务器 IP：域名规则管不到（那 5 个域名只管登录/反作弊），
            // 而 IP 规则集（PUBG.yaml）因数据过期已被移除 —— 只剩进程名一条路。
            // 可 TUN + gvisor 栈下对 UDP 的进程反查偶尔会失效（UDP 无连接状态），
            // 一旦没命中就静默落到 GEOIP,CN / MATCH,DIRECT 直连，
            // 用户看到的是“加速中”但实际在直连，延迟直接暴露成裸连水平。
            // 这条兑底保证游戏 UDP 必定走节点。
            //
            // 但裸的 NETWORK,udp 会把所有 UDP 都送进节点 —— 包括国内 DNS(53)、
            // 时间同步(123)、局域网发现、国内游戏语音，它们被绕到国外节点后
            // 延迟从几 ms 变成几百 ms。所以先用 AND 把 53/123 排掉直连，
            // 再兜底其余 UDP（AND 限定 NETWORK,udp，不影响 TCP 53/123）。
            if (selected.Any(i => i.RequireUdp))
            {
                sb.AppendLine("  - AND,((NETWORK,udp),(DST-PORT,53)),DIRECT");
                sb.AppendLine("  - AND,((NETWORK,udp),(DST-PORT,123)),DIRECT");
                sb.AppendLine($"  - NETWORK,udp,{MainGroupName}");
            }

            // 4) 剩余 IP 规则集（兜底，不依赖进程识别，对 UDP 更可靠）
            foreach (var id in ipIds)
                sb.AppendLine($"  - RULE-SET,{id},{MainGroupName}");

            // 5) 国内 IP 直连（全局代理模式下不需要）
            //    绕过中国大陆：国内直连 + 其余走代理
            //    全局代理：不加这条，所有流量都走代理
            if (!globalMode)
                sb.AppendLine("  - GEOIP,CN,DIRECT");

            // 6) 兜底：默认只加速选中项 → 直连；绕过中国大陆 / 全局 → 走节点
            // GeoIP 库已随程序打包（assets/geoip.metadb），不会因下载失败而启动不了。
            sb.AppendLine($"  - MATCH,{finalTarget}");
        }
        sb.AppendLine();

        // 外部控制 API（供 GUI 查询状态/切节点）
        sb.AppendLine($"external-controller: 127.0.0.1:{cfg.ApiPort}");

        return sb.ToString();
    }
}
