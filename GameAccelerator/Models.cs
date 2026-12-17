using System.Text;
using System.Text.RegularExpressions;

namespace GameAccelerator;

/// <summary>统一节点模型（对应 mihomo 的 proxies 项）</summary>
public class NodeInfo
{
    private string _name = "";
    public string Name
    {
        get => _name;
        // 改了名字地区缓存必须失效（导入时自动改名、编辑节点都会走到这里）
        set { _name = value ?? ""; _region = null; }
    }
    public string Type { get; set; } = "";
    public Dictionary<string, object> Fields { get; set; } = new();

    /// <summary>实测 TCP/HTTP 延迟（毫秒），-1 = 未测，0 = 不可用</summary>
    public int DelayMs { get; set; } = -1;
    /// <summary>是否已经测过 TCP</summary>
    public bool Tested { get; set; }

    /// <summary>实测 UDP 延迟（毫秒），-1 = 未测，0 = 不支持/不通</summary>
    public int UdpDelayMs { get; set; } = -1;
    public bool UdpTested { get; set; }
    /// <summary>UDP 测速的具体原因（如“仅放行 DNS(53)，游戏 UDP 端口不通”），不持久化</summary>
    public string UdpNote { get; set; } = "";
    /// <summary>UDP 抖动（ms）：同一节点连发多个包的延迟极差，对战看这个比看平均值更重要</summary>
    public int UdpJitterMs { get; set; } = -1;
    /// <summary>UDP 丢包率（%，0~100），-1 = 未统计</summary>
    public int UdpLossPercent { get; set; } = -1;

    /// <summary>真连接是怎么测出来的：TCP / QUIC / UDP（纯 UDP 协议走 QUIC 或 STUN）</summary>
    public string DelayMethod { get; set; } = "";
    /// <summary>真连接的抖动（ms），-1 = 未统计</summary>
    public int DelayJitterMs { get; set; } = -1;

    /// <summary>
    /// 纯 TCP 连通性（直接时 server:port 握手）：-1 未测，0 不通，&gt;0 为握手 RTT。
    /// 只说明“地址端口能建 TCP 连接”，不代表代理认证/协议可用。
    /// </summary>
    public int ReachMs { get; set; } = -1;
    public bool ReachTested { get; set; }
    /// <summary>连通性失败原因（不持久化）</summary>
    public string ReachNote { get; set; } = "";

    /// <summary>
    /// 实机观察到的“游戏 UDP 是否双向”。null = 还没观察过。
    /// true  = 有游戏 UDP 连接收到下行（能打对局）
    /// false = 游戏 UDP 持续只有上行、无下行（进不去对局，通常是节点出口问题）
    /// 不持久化：只在本次运行内有效，重启后重新观察。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool? GameUdpOk { get; set; }
    /// <summary>观察到的游戏 UDP 连接数（用于界面提示）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int GameUdpConns { get; set; }

    /// <summary>
    /// 这类协议默认走 TLS，证书校验失败就等于节点完全不可用。
    /// 自建节点（尤其 tuic / hysteria2）几乎清一色自签证书，而分享链接里通常不带
    /// allow_insecure 参数 —— 于是节点明明通、却全部显示“不可用”。
    /// 探测时对这类节点补一次 skip-cert-verify 复测，见 NodeProbe。
    /// </summary>
    public bool IsTlsProtocol => Type switch
    {
        "trojan" or "hysteria" or "hysteria2" or "tuic" or "anytls" => true,
        // vmess/vless 只有开了 TLS 才有证书校验这回事。
        // Reality 例外：它用 uTLS 伪装 + 服务端公钥验证，根本不校验证书链，
        // skip-cert-verify 对它无效（加上了也只是白跑一轮复测）。
        "vmess" or "vless" => Fields.TryGetValue("tls", out var t) && t is true
                               && !Fields.ContainsKey("reality-opts"),
        _ => false
    };

    /// <summary>已经显式关掉证书校验（链接里带了 allow_insecure / skip-cert-verify）</summary>
    public bool HasSkipCertVerify => Fields.ContainsKey("skip-cert-verify");

    /// <summary>该节点是否“值得用 skip-cert-verify 再测一次”（TLS 协议且尚未关闭校验）</summary>
    public bool NeedsCertRelax => IsTlsProtocol && !HasSkipCertVerify;

    /// <summary>关掉这个节点的证书校验（探测确认自签后调用，会随配置一起落盘）</summary>
    public void RelaxCertVerify() => Fields["skip-cert-verify"] = true;

    /// <summary>从节点名识别出口地区（用于按游戏服务器地区选节点）</summary>
    private string? _region;
    /// <summary>
    /// 地区代码（HK/JP/…；"?" = 未知）。判定顺序（先命中先返回）：
    ///   1) 节点名字里的旗帜 emoji（🇲🇦/🇸🇪/🇵🇹…，机场最常用的标注方式）
    ///   2) 节点名字里的国家/城市关键词（中英文、机场常用缩写）
    ///   3) 服务器域名里的地区码（hk1.xxx.com / jp-02.xxx.com / us-east.xxx）
    ///   4) GeoIP 补全（见 ApplyRegionHint；本地数据源暂不可用，接口先留着）
    /// 结果必须缓存：列表刷新一行会取好几次。
    /// </summary>
    public string Region => _region ??= DetectRegionFromNode();

    private string DetectRegionFromNode()
    {
        // 1) 名字里的旗帜 emoji 优先：机场最爱用 🇭🇰/🇸🇪/🇲🇦 标地区，
        //    一对区域指示符直接就是 ISO 3166-1 国家码，比任何关键词都准。
        var byEmoji = DetectRegionFromEmoji(Name);
        if (byEmoji != "?") return byEmoji;

        var byName = DetectRegion(Name);
        if (byName != "?") return byName;

        // 名字没写地区：看服务器主机名（纯 IP 对关键词匹配无意义，跳过）
        if (Fields.TryGetValue("server", out var sv) && sv is string host && host.Length > 0
            && !System.Net.IPAddress.TryParse(host, out _))
        {
            var byHost = DetectRegionFromHost(host);
            if (byHost != "?")
            {
                RegionFromHint = true;
                return byHost;
            }
        }
        return "?";
    }

    /// <summary>
    /// 从节点名里的旗帜 emoji 解出国家码。
    /// 区域指示符号（Regional Indicator Symbol）：U+1F1E6..U+1F1FF 依次对应 A..Z，
    /// 两个相邻的拼成一个国家码（🇭🇰 = U+1F1ED + U+1F1F0 = "HK"）。
    /// 这一步能盖住绝大部分机场命名，而且完全不依赖关键词表。
    /// </summary>
    public static string DetectRegionFromEmoji(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "?";
        var s = name.EnumerateRunes().ToArray();
        for (int i = 0; i < s.Length - 1; i++)
        {
            int a = s[i].Value, b = s[i + 1].Value;
            if (a is < 0x1F1E6 or > 0x1F1FF || b is < 0x1F1E6 or > 0x1F1FF) continue;
            var code = new string(new[] { (char)('A' + a - 0x1F1E6), (char)('A' + b - 0x1F1E6) });
            // 只有认识的国家码才返回（避免乱码/组合符号误判）
            if (KnownRegions.Contains(code)) return code;
        }
        return "?";
    }

    /// <summary>当前地区是不是靠 GeoIP 补的（名字本身没有地区信息）</summary>
    public bool RegionFromHint { get; private set; }

    /// <summary>
    /// 名字里没有任何地区信息（无 emoji、无关键词）时为 true。
    /// 此时列表才在名字前补地区前缀，避免 "🇭🇰 香港高速01" 前面又贴一个 "[香港]"。
    /// </summary>
    public bool NameHasNoRegion => DetectRegionFromEmoji(Name) == "?" && DetectRegion(Name) == "?";

    /// <summary>
    /// 列表展示名：名字自带地区（🇭🇰/香港/HK…）就原样显示，
    /// 只有名字完全看不出地区、靠服务器域名推出来时才补 "[日本] " 前缀。
    /// 旧实现搞成 "旗帜 emoji + 地区缩写"：部分字体把 🇭🇰 渲染成 "HK" 两个字母，
    /// 于是列表里变成 "HK HK"（用户看到的“双缩写”）。
    /// </summary>
    public string Label => RegionFromHint && Region != "?" && NameHasNoRegion
        ? $"{RegionFlag(Region)} {Name}"
        : Name;

    /// <summary>支持的地区代码（与 RegionNames / RegionFlag 保持一致）</summary>
    public static readonly HashSet<string> KnownRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "HK", "MO", "TW", "JP", "KR", "SG", "MY", "TH", "VN", "PH", "ID", "IN", "AE",
        "US", "CA", "MX", "BR", "AR", "CL",
        "DE", "UK", "FR", "NL", "SE", "NO", "FI", "DK", "IT", "ES", "PT", "CH", "AT",
        "IE", "BE", "PL", "CZ", "HU", "RO", "RU", "UA", "TR", "MA", "EG", "ZA",
        "AU", "NZ", "KZ", "IL", "SA", "CN"
    };

    /// <summary>地区代码 → 中文名（界面统一显示中文，比缩写好认）</summary>
    private static readonly Dictionary<string, string> RegionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HK"] = "香港", ["MO"] = "澳门", ["TW"] = "台湾", ["JP"] = "日本", ["KR"] = "韩国",
        ["SG"] = "新加坡", ["MY"] = "马来西亚", ["TH"] = "泰国", ["VN"] = "越南",
        ["PH"] = "菲律宾", ["ID"] = "印尼", ["IN"] = "印度", ["AE"] = "阿联酋",
        ["US"] = "美国", ["CA"] = "加拿大", ["MX"] = "墨西哥", ["BR"] = "巴西",
        ["AR"] = "阿根廷", ["CL"] = "智利",
        ["DE"] = "德国", ["UK"] = "英国", ["FR"] = "法国", ["NL"] = "荷兰",
        ["SE"] = "瑞典", ["NO"] = "挪威", ["FI"] = "芬兰", ["DK"] = "丹麦",
        ["IT"] = "意大利", ["ES"] = "西班牙", ["PT"] = "葡萄牙", ["CH"] = "瑞士",
        ["AT"] = "奥地利", ["IE"] = "爱尔兰", ["BE"] = "比利时", ["PL"] = "波兰",
        ["CZ"] = "捷克", ["HU"] = "匈牙利", ["RO"] = "罗马尼亚", ["RU"] = "俄罗斯",
        ["UA"] = "乌克兰", ["TR"] = "土耳其", ["MA"] = "摩洛哥", ["EG"] = "埃及",
        ["ZA"] = "南非", ["AU"] = "澳大利亚", ["NZ"] = "新西兰", ["KZ"] = "哈萨克斯坦",
        ["IL"] = "以色列", ["SA"] = "沙特", ["CN"] = "中国",
    };

    /// <summary>地区代码 → 中文名（未知返回“未知”）</summary>
    public static string RegionName(string? code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        return RegionNames.TryGetValue(c, out var n) ? n : "未知";
    }

    /// <summary>
    /// 用服务器 IP 的离线 GeoIP 结果补地区：只在名字本身没有地区信息时生效，
    /// 不覆盖名字里的地区（名字是机场自己标的，通常比 IP 归属可靠）。
    /// </summary>
    public void ApplyRegionHint(string? countryIso)
    {
        var code = (countryIso ?? "").Trim().ToUpperInvariant();
        if (!KnownRegions.Contains(code)) return;
        if (_region == null) _region = DetectRegionFromNode();
        if (_region != "?") return;      // 名字/域名已标地区：不覆盖
        _region = code;
        RegionFromHint = true;
    }

    /// <summary>
    /// 地区关键词规则表（预编译）。
    /// 旧实现用 Regex.IsMatch 静态调用：.NET 的正则缓存只有 15 条，而这里有 18 条，
    /// 缓存抖动导致每行节点都要重新解析正则 —— 切换节点分类要卡 1~2 秒。
    /// </summary>
    private static readonly (Regex Re, string Code)[] RegionPatterns = BuildRegionPatterns(strict: true);
    private static readonly (Regex Re, string Code)[] HostRegionPatterns = BuildRegionPatterns(strict: false);

    /// <summary>
    /// 构建地区规则。
    /// strict=true：给节点名字用，要求关键词前后是分隔符（避免 russia 里的 us、malaysia 里的 my 误判）。
    /// strict=false：给服务器域名用，很多机场主机名写成 hk1.xxx.com / jp-02.xxx.com / us-east.xxx，
    ///               关键词后面直接跟数字，严格边界会完全匹配不到。
    /// </summary>
    private static (Regex, string)[] BuildRegionPatterns(bool strict)
    {
        var pre = strict ? @"(^|[\s\-_\[\(])" : @"(?<![a-z])";
        var post = strict ? @"([\s\-_\]\)]|$)" : @"(?![a-z])";

        (string, string)[] defs =
        {
            (@"hk|hkg|hong[\s\-_]?kong", "HK"),
            (@"mo|macao|macau", "MO"),
            (@"jp|jpn|japan|tokyo|osaka|nrt|kix|tyo|oki", "JP"),
            (@"kr|kor|korea|seoul|icn|pus", "KR"),
            (@"tw\b|twn|taiwan|taipei|hinet|tpe", "TW"),
            (@"sg|sgp|singapore|sin", "SG"),
            (@"my|mys|malaysia|kuala|kl\b", "MY"),
            (@"th|tha|thailand|bangkok", "TH"),
            (@"vn|vnm|vietnam|hanoi|saigon", "VN"),
            (@"ph|phl|philippines|manila", "PH"),
            (@"id|idn|indonesia|jakarta|jkt", "ID"),
            (@"in\b|ind|india|mumbai|delhi|bom", "IN"),
            (@"ae|are|uae|emirates|dubai", "AE"),
            (@"us|usa|america|lax|sjc|nyc|sea|seattle|dallas|atlanta|los[\s\-_]?angeles"
              + @"|pdx|portland|san[\s\-_]?jose|chicago|miami|ashburn|phoenix|denver|new[\s\-_]?york", "US"),
            (@"ca|can|canada|toronto|yvr|montreal|vancouver", "CA"),
            (@"mx|mex|mexico", "MX"),
            (@"br|bra|brazil|sao[\s\-_]?paulo", "BR"),
            (@"ar|arg|argentina", "AR"),
            (@"cl|chl|chile", "CL"),
            (@"de|deu|germany|frankfurt|fra|berlin|munich", "DE"),
            (@"uk|gbr|britain|england|london|lon|manchester", "UK"),
            (@"fr|france|paris|marseille", "FR"),
            (@"nl|nld|netherlands|amsterdam|holland", "NL"),
            (@"se|swe|sweden|stockholm", "SE"),
            (@"no|nor|norway|oslo", "NO"),
            (@"fi|fin|finland|helsinki", "FI"),
            (@"dk|dnk|denmark|copenhagen", "DK"),
            (@"it|ita|italy|milan|rome", "IT"),
            (@"es|esp|spain|madrid|barcelona", "ES"),
            (@"pt|prt|portugal|lisbon", "PT"),
            (@"ch|che|switzerland|zurich|geneva", "CH"),
            (@"at|aut|austria|vienna", "AT"),
            (@"ie|irl|ireland|dublin", "IE"),
            (@"be|bel|belgium|brussels", "BE"),
            (@"pl|pol|poland|warsaw", "PL"),
            (@"cz|cze|czech|prague", "CZ"),
            (@"hu|hun|hungary|budapest", "HU"),
            (@"ro|rou|romania|bucharest", "RO"),
            (@"ru|rus|russia|moscow|st[\s\-_]?petersburg", "RU"),
            (@"ua|ukr|ukraine|kyiv|kiev", "UA"),
            (@"tr|tur|turkey|istanbul", "TR"),
            (@"ma|mar|morocco|casablanca", "MA"),
            (@"eg|egy|egypt|cairo", "EG"),
            (@"za|zaf|south[\s\-_]?africa|johannesburg", "ZA"),
            (@"au|aus|australia|sydney|melbourne|syd", "AU"),
            (@"nz|nzl|new[\s\-_]?zealand|auckland", "NZ"),
            (@"kz|kaz|kazakhstan|almaty", "KZ"),
            (@"il|isr|israel|tel[\s\-_]?aviv", "IL"),
            (@"sa|sau|saudi|riyadh", "SA"),
        };
        (string, string)[] cn =
        {
            ("香港", "HK"), ("澳门", "MO"), ("台湾", "TW"), ("日本", "JP"), ("韩国", "KR"),
            ("新加坡", "SG"), ("马来西亚", "MY"), ("泰国", "TH"), ("越南", "VN"),
            ("菲律宾", "PH"), ("印尼", "ID"), ("印度", "IN"), ("阿联酋", "AE"),
            ("美国", "US"), ("加拿大", "CA"), ("墨西哥", "MX"), ("巴西", "BR"),
            ("阿根廷", "AR"), ("智利", "CL"),
            ("德国", "DE"), ("英国", "UK"), ("法国", "FR"), ("荷兰", "NL"),
            ("瑞典", "SE"), ("挪威", "NO"), ("芬兰", "FI"), ("丹麦", "DK"),
            ("意大利", "IT"), ("西班牙", "ES"), ("葡萄牙", "PT"), ("瑞士", "CH"),
            ("奥地利", "AT"), ("爱尔兰", "IE"), ("比利时", "BE"), ("波兰", "PL"),
            ("捷克", "CZ"), ("匈牙利", "HU"), ("罗马尼亚", "RO"), ("俄罗斯", "RU"),
            ("乌克兰", "UA"), ("土耳其", "TR"), ("摩洛哥", "MA"), ("埃及", "EG"),
            ("南非", "ZA"), ("澳大利亚", "AU"), ("新西兰", "NZ"), ("哈萨克斯坦", "KZ"),
            ("以色列", "IL"), ("沙特", "SA"), ("中国", "CN"),
            // 城市名（机场常写城市不写国家）
            ("东京", "JP"), ("大阪", "JP"), ("首尔", "KR"), ("台北", "TW"),
            ("悉尼", "AU"), ("墨尔本", "AU"), ("法兰克福", "DE"), ("柏林", "DE"),
            ("伦敦", "UK"), ("曼彻斯特", "UK"), ("巴黎", "FR"), ("阿姆斯特丹", "NL"),
            ("斯德哥尔摩", "SE"), ("奥斯陆", "NO"), ("赫尔辛基", "FI"), ("哥本哈根", "DK"),
            ("雅加达", "ID"), ("吉隆坡", "MY"), ("曼谷", "TH"), ("马尼拉", "PH"),
            ("波特兰", "US"), ("洛杉矶", "US"), ("圣何塞", "US"), ("西雅图", "US"),
            ("达拉斯", "US"), ("芝加哥", "US"), ("迈阿密", "US"), ("纽约", "US"),
            ("多伦多", "CA"), ("温哥华", "CA"), ("蒙特利尔", "CA"),
            ("圣保罗", "BR"), ("迪拜", "AE"), ("孟买", "IN"), ("莫斯科", "RU"),
            ("伊斯坦布尔", "TR"), ("卡萨布兰卡", "MA"), ("开罗", "EG"),
        };

        var list = new List<(Regex, string)>();
        foreach (var (keys, code) in defs)
            list.Add((new Regex($@"{pre}({keys}){post}", RegexOptions.Compiled), code));
        if (strict)
            foreach (var (word, code) in cn)
                list.Add((new Regex(word, RegexOptions.Compiled), code));
        return list.ToArray();
    }

    public static string DetectRegion(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var n = " " + name.ToLowerInvariant() + " ";
        foreach (var (re, code) in RegionPatterns)
            if (re.IsMatch(n)) return code;
        return "?";
    }

    /// <summary>从服务器主机名推断地区（hk1.xxx.com / jp-02.xxx.com / us-east.xxx 这种）</summary>
    public static string DetectRegionFromHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "?";
        var h = " " + host.ToLowerInvariant() + " ";
        foreach (var (re, code) in HostRegionPatterns)
            if (re.IsMatch(h)) return code;
        return "?";
    }

    /// <summary>
    /// 地区代码 → 旗帜 emoji（🇭🇰/🇰🇿…）。
    /// 由区域指示符拼出（U+1F1E6 起依次为 A..Z），不靠字体表：
    /// 系统里只要装了 Segoe UI Emoji，ListView 里就是彩色旗帜（已实测截图验证）。
    /// 未知地区返回空串，调用方自带兑底。
    /// </summary>
    public static string RegionEmoji(string? region)
    {
        var c = (region ?? "").Trim().ToUpperInvariant();
        if (c.Length != 2 || !RegionNames.ContainsKey(c)) return "";
        // 英国内部码用 UK（跟其它两字母码保持一致、且中文习惯），
        // 但 ISO 3166-1 里英国的旗帜是 GB（🇬🇧）—— 直接拿 "UK" 算会得出 🇺🇰（用户看到的错旗帜）。
        if (c == "UK") c = "GB";
        return string.Concat(c.Select(ch => char.ConvertFromUtf32(0x1F1E6 + (ch - 'A'))));
    }

    /// <summary>
    /// 地区标签（如 "[香港]"）。用于给“名字里看不出地区”的节点补前缀；
    /// 故意用文字而不是旗帜：名字前再贴一个旗帜会显得重复。
    /// </summary>
    public static string RegionFlag(string region)
    {
        var c = (region ?? "").Trim().ToUpperInvariant();
        return RegionNames.TryGetValue(c, out var name) ? $"[{name}]" : "";
    }

    /// <summary>
    /// 地区显示文本（地区列专用）："🇭🇰 香港"。
    /// 地区列文本：只返回中文名（旗帜已画在行首图标位）。
    /// 旧版把旗帜 emoji 拼在文字里，但 ListView 的 GDI 绘制在 23px 行高下
    /// 会把旗帜插值成灰白一片，看不出是哪个国家 —— 现在改用矢量图标。
    /// 未知地区返回 "未知"。
    /// </summary>
    public static string RegionText(string? region)
    {
        var c = (region ?? "").Trim().ToUpperInvariant();
        return RegionNames.TryGetValue(c, out var name) ? name : "未知";
    }

    /// <summary>地区列需要的宽度（px）：只放中文名，不需为旗帜留位置</summary>
    public const int RegionColumnWidth = 88;

    /// <summary>节点地区 → PUBG 服务器区域（游戏按网络位置自动匹配，出口在哪国就匹配哪个区）</summary>
    public static string PubgRegionOf(string nodeRegion) => nodeRegion switch
    {
        "HK" or "MO" or "TW" or "JP" or "KR" => "AS",
        "SG" or "MY" or "TH" or "VN" or "PH" or "ID" => "SEA",
        "IN" or "AE" or "SA" or "IL" or "KZ" => "AS",
        "US" or "CA" or "MX" => "NA",
        "BR" or "AR" or "CL" => "SA",
        "DE" or "UK" or "FR" or "NL" or "SE" or "NO" or "FI" or "DK" or "IT" or "ES"
            or "PT" or "CH" or "AT" or "IE" or "BE" or "PL" or "CZ" or "HU" or "RO"
            or "RU" or "UA" or "TR" or "MA" or "EG" or "ZA" => "EU",
        "AU" or "NZ" => "OC",
        _ => "?"
    };

    /// <summary>
    /// 下拉框显示文本：同时展示 TCP 和 UDP 两个延迟，避免混淆。
    /// TCP = 网页/下载体验；UDP = 游戏/语音体验。
    /// </summary>
    public string Display
    {
        get
        {
            var parts = new List<string> { Label };
            if (Tested)
            {
                var m = string.IsNullOrEmpty(DelayMethod) ? "" : $" {DelayMethod}";
                parts.Add(DelayMs > 0 ? $"真连接{m} {DelayMs}ms" : "真连接 ✘");
            }
            if (UdpTested)
                parts.Add(UdpDelayMs > 0 ? $"UDP {UdpDelayMs}ms" : "UDP ✘");
            return string.Join("  ·  ", parts);
        }
    }

    /// <summary>
    /// 生成 mihomo proxy 的 YAML 文本（带 2 空格缩进，支持嵌套字典）。
    /// forceSkipCertVerify=true 时，对 TLS 协议补上 skip-cert-verify —— 仅用于
    /// “证书校验失败后重测一次”的场景，不改变节点自身的字段。
    /// </summary>
    public string ToYaml(bool forceSkipCertVerify = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"  - name: \"{Esc(Name)}\"");
        sb.AppendLine($"    type: {Type}");
        foreach (var kv in Fields)
            AppendField(sb, kv.Key, kv.Value, 4);
        if (forceSkipCertVerify && NeedsCertRelax)
            sb.AppendLine("    skip-cert-verify: true");
        return sb.ToString().TrimEnd();
    }

    private static void AppendField(StringBuilder sb, string key, object value, int indent)
    {
        var pad = new string(' ', indent);
        if (value is Dictionary<string, object> dict)
        {
            if (dict.Count == 0) return;          // 空嵌套字段（如解析不完整）不输出，避免生成 null 节点
            sb.AppendLine($"{pad}{key}:");
            foreach (var kv in dict) AppendField(sb, kv.Key, kv.Value, indent + 2);
            return;
        }
        // 列表值（alpn / reserved / ws-opts 里的 path 列表 / host 列表）
        // 之前所有非 bool/int 都走引号字符串分支，会把 alpn 写成 "h2,http/1.1" 一个假值，
        // 内核解析成单个非法 ALPN → TLS 握手失败。
        if (value is System.Collections.IEnumerable list and not string)
        {
            var items = new List<string>();
            foreach (var it in list) items.Add(Scalar(it));
            if (items.Count == 0) return;
            sb.AppendLine($"{pad}{key}:");
            foreach (var it in items) sb.AppendLine($"{pad}  - {it}");
            return;
        }
        var scalar = Scalar(value);
        if (scalar == "|")
        {
            // 多行块标量（OpenVPN 的 PEM 证书/私钥）：每行必须缩进到 key 之下
            sb.AppendLine($"{pad}{key}: |");
            var body = value.ToString() ?? "";
            foreach (var line in body.Replace("\r\n", "\n").Split('\n'))
                sb.AppendLine(line.Length == 0 ? "" : $"{pad}  {line}");
            return;
        }
        sb.AppendLine($"{pad}{key}: {scalar}");
    }

    /// <summary>
    /// 标量转 YAML：数字/布尔不加引号，其余加引号转义。
    /// 多行字符串（OpenVPN 的 ca/cert/key PEM）必须用 YAML 块标量，
    /// 用引号包成单行会被内核判成 "inline &lt;ca&gt; block is not PEM"。
    /// </summary>
    private static string Scalar(object? value)
    {
        if (value is bool b) return b ? "true" : "false";
        if (value is int i) return i.ToString();
        if (value is long l) return l.ToString();
        if (value is null) return "\"\"";

        var text = value.ToString() ?? "";
        // 多行内容用块标量，缩进由 AppendField 统一处理
        if (text.Contains('\n')) return "|";
        return $"\"{Esc(text)}\"";
    }

    private static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}

/// <summary>加速项定义</summary>
public class AccelItem
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    /// <summary>自定义图片文件名（位于 images/ 目录），为空则用 emoji 图标</summary>
    public string ImageFile { get; set; } = "";
    /// <summary>是否依赖 UDP（FPS/MMO 对战=true；纯网页服务=false）</summary>
    public bool RequireUdp { get; set; } = false;
    /// <summary>
    /// 进程名（如 TslGame.exe）：按进程匹配流量，不依赖会过期的 IP 规则。
    /// 游戏服务器 IP 动态分配，静态 CIDR 迟早失效，进程名才是稳定的。
    /// </summary>
    public List<string> ProcessNames { get; set; } = new();
    public List<RuleSetDef> Sets { get; set; } = new();
    /// <summary>
    /// 路由模式（模式型加速项，无需规则集）：
    /// "bypass-cn" = 绕过中国大陆（国内直连、其余走代理）；
    /// "global" = 全局代理（所有流量走代理）；空 = 默认只加速指定项。
    /// </summary>
    public string RouteMode { get; set; } = "";
}

public class RuleSetDef
{
    public string Id { get; set; } = "";
    public string Behavior { get; set; } = "classical"; // classical | ipcidr
    public string File { get; set; } = "";
}

/// <summary>用户配置（持久化到 config.json）</summary>
public class AppConfig
{
    public List<string> SelectedItems { get; set; } = new() { "PUBG", "APEX", "GOOGLE", "TELEGRAM" };
    public List<string> SubscriptionUrls { get; set; } = new();
    public List<string> ManualNodes { get; set; } = new(); // 节点分享链接
    /// <summary>手动节点备注：分享链接 → 用户备注（空则显示节点名）</summary>
    public Dictionary<string, string> ManualNodeNotes { get; set; } = new();
    /// <summary>订阅备注：订阅 URL → 用户起的名字（空则订阅列表显示脱敏链接）</summary>
    public Dictionary<string, string> SubNotes { get; set; } = new();
    /// <summary>被禁用（取消勾选）的订阅：不拉取节点</summary>
    public List<string> DisabledSubs { get; set; } = new();
    /// <summary>上次解析出的每个订阅的节点数（订阅 URL → 节点数），重启后直接显示</summary>
    public Dictionary<string, int> SubNodeCounts { get; set; } = new();

    /// <summary>累计流量统计：订阅 URL（手动节点为 “__manual__”）→ 累计上行/下行字节，与加速记录独立保存</summary>
    public Dictionary<string, TrafficStat> SubTraffic { get; set; } = new();
    /// <summary>节点名 → 所属订阅 URL（空串 = 手动节点），用于把流量归到订阅</summary>
    public Dictionary<string, string> NodeSubMap { get; set; } = new();
    /// <summary>流量自动清空周期：none / daily / weekly / monthly</summary>
    public string TrafficAutoClear { get; set; } = "none";
    /// <summary>上次清空流量统计的时间（自动清空地周期以此起算）</summary>
    public DateTime? TrafficLastClear { get; set; }
    /// <summary>上次加速用的节点（下次启动自动选中）</summary>
    public string LastAccelNode { get; set; } = "";
    /// <summary>加速记录：含时长和流量，最新的在前（最多 20 条）</summary>
    public List<AccelRecord> AccelRecords { get; set; } = new();
    /// <summary>旧版加速记录（仅节点名，启动时自动迁移到 AccelRecords）</summary>
    public List<string> AccelHistory { get; set; } = new();
    /// <summary>上次测速结果：节点名 → TCP 延迟（毫秒，-1 未测，0 不可用）</summary>
    public Dictionary<string, int> TcpDelays { get; set; } = new();
    /// <summary>上次测速结果：节点名 → UDP 延迟（毫秒）</summary>
    public Dictionary<string, int> UdpDelays { get; set; } = new();
    /// <summary>上次 TCP 连通测试结果：节点名 → 握手 RTT（0 = 不通）</summary>
    public Dictionary<string, int> ReachDelays { get; set; } = new();
    /// <summary>真连接测法：节点名 → TCP / UDP</summary>
    public Dictionary<string, string> DelayMethods { get; set; } = new();
    /// <summary>真连接抖动：节点名 → ms</summary>
    public Dictionary<string, int> DelayJitters { get; set; } = new();
    /// <summary>UDP 抖动：节点名 → ms</summary>
    public Dictionary<string, int> UdpJitters { get; set; } = new();
    /// <summary>UDP 丢包率：节点名 → %</summary>
    public Dictionary<string, int> UdpLosses { get; set; } = new();
    /// <summary>
    /// 探测确认是自签证书、需要跳过校验的节点名。
    /// 重启后从这份名单恢复 skip-cert-verify，否则“测速能通、重启后加速又失败”。
    /// </summary>
    public List<string> SelfSignedNodes { get; set; } = new();
    /// <summary>上次节点列表的排序：列索引（-1 = 不排序），及升/降序</summary>
    public int SortColumn { get; set; } = -1;
    public bool SortAscending { get; set; } = true;
    /// <summary>上次测速时间</summary>
    public DateTime? LastSpeedTestTime { get; set; }
    public string SelectedNode { get; set; } = "";
    public string MihomoPath { get; set; } = "bin\\mihomo.exe";
    public int MixedPort { get; set; } = 7890;
    /// <summary>mihomo 外部控制 API 端口</summary>
    public int ApiPort { get; set; } = 9097;
    public bool EnableTun { get; set; } = true;

    /// <summary>
    /// TUN 协议栈：system / gvisor / mixed。
    ///
    /// 官方定位（mihomo 文档）：
    ///   system 系统协议栈，最稳定、占用最低
    ///   gvisor 用户态实现，隔离性好
    ///   mixed  TCP 走 system、UDP 走 gvisor
    ///
    /// 注意：曾经有过「gvisor 阻断游戏 UDP」的结论，但后来被推翻 ——
    /// 真正原因是当时的节点出口到游戏服务器不通（system 栈下同样 up&gt;0/down=0）。
    /// 也就是说 gvisor 的 UDP 是否正常，至今没有在「可用节点」上验证过。
    /// 想验证请用 tools/诊断游戏链路.py 对比不同栈下 UDP 的 up/down 是否对等。
    /// </summary>
    public string TunStack { get; set; } = "mixed";
    /// <summary>
    /// TUN 严格路由（防 DNS 泄漏）。
    /// 默认关闭：Windows 下它要改防火墙规则，且可能让 VirtualBox 等虚拟网卡软件异常。
    /// 游戏加速器以稳定性优先，需要防泄漏时再开。
    /// </summary>
    public bool StrictRoute { get; set; } = false;

    /// <summary>
    /// 节点改名后，把按“节点名”存储的所有数据从旧名迁移到新名。
    ///
    /// 为什么必须有：加速记录、测速结果、订阅映射、自签名单全都以节点名为主键。
    /// 手动节点改名后如果不迁移，会出现：
    ///   - 加速记录里还是旧名字（甚至和新的对不上、变成两条）
    ///   - 测速结果丢失（新名字没数据）
    ///   - 备注反查不到（FindManualNodeNote 按新名找不到旧记录）
    /// </summary>
    /// <param name="oldName">改名前的节点名</param>
    /// <param name="newName">改名后的节点名</param>
    public void MigrateNodeName(string? oldName, string? newName)
    {
        if (string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName)) return;
        if (oldName == newName) return;

        // 1) 加速记录：改节点名。若新名已存在记录，合并到新记录（保留大的累计值）
        var oldRecs = AccelRecords.Where(r => r.NodeName == oldName).ToList();
        var newRec = AccelRecords.FirstOrDefault(r => r.NodeName == newName);
        if (oldRecs.Count > 0)
        {
            if (newRec == null)
            {
                // 没有新名记录：直接改名
                foreach (var r in oldRecs) r.NodeName = newName;
            }
            else
            {
                // 新名已存在：累加到新记录，删除旧记录
                foreach (var r in oldRecs)
                {
                    newRec.DurationSeconds += r.DurationSeconds;
                    newRec.UploadBytes += r.UploadBytes;
                    newRec.DownloadBytes += r.DownloadBytes;
                    if (r.SessionDurationSeconds > 0 || r.SessionUploadBytes > 0 || r.SessionDownloadBytes > 0)
                    {
                        newRec.SessionDurationSeconds = r.SessionDurationSeconds;
                        newRec.SessionUploadBytes = r.SessionUploadBytes;
                        newRec.SessionDownloadBytes = r.SessionDownloadBytes;
                    }
                    if (r.StartTime > newRec.StartTime) newRec.StartTime = r.StartTime;
                    AccelRecords.Remove(r);
                }
            }
        }

        // 2) 各类以节点名为键的字典：迁移值（新名已存在则保留新值）
        MigrateKey(TcpDelays, oldName, newName);
        MigrateKey(UdpDelays, oldName, newName);
        MigrateKey(ReachDelays, oldName, newName);
        MigrateKey(DelayMethods, oldName, newName);
        MigrateKey(DelayJitters, oldName, newName);
        MigrateKey(UdpJitters, oldName, newName);
        MigrateKey(UdpLosses, oldName, newName);
        MigrateKey(NodeSubMap, oldName, newName);

        // 3) 自签证书名单
        for (int i = 0; i < SelfSignedNodes.Count; i++)
            if (SelfSignedNodes[i] == oldName) SelfSignedNodes[i] = newName;

        // 4) 上次加速节点 / 当前选中节点
        if (LastAccelNode == oldName) LastAccelNode = newName;
        if (SelectedNode == oldName) SelectedNode = newName;
    }

    /// <summary>
    /// 删除手动节点时一并清掉它的加速记录（时长/流量归零）。
    /// 与“累计不会被自动清空”并不矛盾：累计只在用户主动删掉这个节点时才该消失。
    /// </summary>
    /// <param name="nodeName">被删节点的名字（用于定位记录）</param>
    public void RemoveNodeData(string? nodeName)
    {
        if (string.IsNullOrEmpty(nodeName)) return;

        // 加速记录（总时长 / 总流量就存在这里）
        AccelRecords.RemoveAll(r => r.NodeName == nodeName);

        // 测速结果 / 订阅映射 / 自签名单
        TcpDelays.Remove(nodeName);
        UdpDelays.Remove(nodeName);
        ReachDelays.Remove(nodeName);
        DelayMethods.Remove(nodeName);
        DelayJitters.Remove(nodeName);
        UdpJitters.Remove(nodeName);
        UdpLosses.Remove(nodeName);
        NodeSubMap.Remove(nodeName);
        SelfSignedNodes.RemoveAll(x => x == nodeName);

        if (LastAccelNode == nodeName) LastAccelNode = "";
        if (SelectedNode == nodeName) SelectedNode = "";
    }

    /// <summary>
    /// 清理/修复“已不存在的节点”的加速记录。
    ///
    /// 两种情况：
    ///  1) 能对应上当前节点（旧版改名遗留）：把记录名改成当前节点名，保留数据
    ///  2) 真的对应不上（节点已删/已退订）：删除记录
    ///
    /// 情况 1 的匹配依据：旧名里通常带服务器 IP（如 233boy-tuic-154.12.29.30），
    /// 拿它去比当前节点的 server 地址；同时校验协议（同一 IP 可能同时开 tuic 和 hysteria2）。
    /// </summary>
    /// <param name="currentNodes">当前解析出的节点列表</param>
    /// <param name="migratedCount">输出：改名迁移的记录数</param>
    /// <param name="purgedCount">输出：删除的记录数</param>
    public void ReconcileRecords(IEnumerable<NodeInfo> currentNodes, out int migratedCount, out int purgedCount)
    {
        migratedCount = 0;
        purgedCount = 0;

        var list = currentNodes as IList<NodeInfo> ?? currentNodes.ToList();
        var alive = new HashSet<string>(list.Select(n => n.Name), StringComparer.Ordinal);
        if (alive.Count == 0) return;   // 节点列表还没加载出来，不能当成“全部已删”

        // server 地址（小写）→ 节点列表，用于按 IP 匹配旧名
        var byHost = new Dictionary<string, List<NodeInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in list)
        {
            var host = n.Fields.TryGetValue("server", out var sv) ? sv?.ToString() : null;
            if (string.IsNullOrWhiteSpace(host)) continue;
            if (!byHost.TryGetValue(host, out var lst)) byHost[host] = lst = new List<NodeInfo>();
            lst.Add(n);
        }

        // 先尝试迁移（改名），再删除剩下的孤儿
        var orphans = new List<string>();
        foreach (var rec in AccelRecords.ToList())
        {
            if (alive.Contains(rec.NodeName)) continue;

            var target = FindRenameTarget(rec.NodeName, byHost);
            if (target != null && target != rec.NodeName)
            {
                MigrateNodeName(rec.NodeName, target);
                migratedCount++;
            }
            else if (!orphans.Contains(rec.NodeName))
            {
                orphans.Add(rec.NodeName);
            }
        }

        foreach (var name in orphans)
        {
            RemoveNodeData(name);
            purgedCount++;
        }
    }

    /// <summary>
    /// 从旧记录名里找它现在对应的节点名：拿名字里的服务器地址去比当前节点的 server，
    /// 同时要求协议一致（同一台机器可能同时开 tuic / hysteria2 两个服务）。
    /// 匹配不到返回 null。
    /// </summary>
    private static string? FindRenameTarget(string oldName, Dictionary<string, List<NodeInfo>> byHost)
    {
        if (string.IsNullOrEmpty(oldName)) return null;
        var lower = oldName.ToLowerInvariant();

        foreach (var kv in byHost)
        {
            // 旧名里必须真的出现这个服务器地址（防止短串误匹配）
            if (kv.Key.Length < 7 || !oldName.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)) continue;

            foreach (var node in kv.Value)
            {
                var type = (node.Type ?? "").ToLowerInvariant();
                if (type.Length == 0) continue;

                // 协议必须对得上；hysteria2 也常写作 hy2
                bool typeOk = lower.Contains(type)
                    || (type == "hysteria2" && (lower.Contains("hy2") || lower.Contains("hysteria2")))
                    || (type == "hysteria" && lower.Contains("hysteria"))
                    || (type == "tuic" && lower.Contains("tuic"))
                    || (type == "wireguard" && lower.Contains("wg"));
                if (!typeOk) continue;

                return node.Name;
            }
        }
        return null;
    }

    /// <summary>
    /// 用加速记录反推每个订阅的“总时长”。
    ///
    /// 为什么需要：TrafficStat.DurationSeconds 是后加的字段，历史数据里全是 0；
    /// 而加速记录里每条都存了 DurationSeconds，且通过 NodeSubMap 能知道节点属于哪个订阅。
    /// 所以直接把记录汇总回订阅维度，历史数据也就能显示真实总时长（而不是 0s）。
    /// 幂等：每次都重算，不会重复累加。
    /// </summary>
    public void SyncSubDurationFromRecords()
    {
        // 先清零（只清时长，流量仍由 RecordSession 累计，不碰）
        foreach (var stat in SubTraffic.Values) stat.DurationSeconds = 0;

        foreach (var rec in AccelRecords)
        {
            // 节点归属哪个订阅（空串 = 手动节点）
            var key = NodeSubMap.TryGetValue(rec.NodeName, out var url) && !string.IsNullOrEmpty(url)
                ? url
                : "__manual__";
            if (!SubTraffic.TryGetValue(key, out var stat))
            {
                stat = new TrafficStat();
                SubTraffic[key] = stat;
            }
            stat.DurationSeconds += rec.DurationSeconds;
        }
    }

    private static void MigrateKey<T>(Dictionary<string, T> dict, string oldName, string newName)
    {
        if (!dict.TryGetValue(oldName, out var val)) return;
        dict.Remove(oldName);
        if (!dict.ContainsKey(newName)) dict[newName] = val;   // 新名已有值就不覆盖
    }

    /// <summary>
    /// 按节点名反查手动节点的备注。
    ///
    /// 为什么需要：手动节点的备注存在 ManualNodeNotes（键是分享链接），
    /// 而加速记录只存了节点名 —— 两者没有直接关联，导致：
    ///   1) 给手动节点改备注后，加速记录里看不到备注（显示的是原始节点名）
    ///   2) 手动节点改名后，加速记录还显示旧名字
    /// 这里通过“链接 → 解析出节点名”建立映射，供加速记录渲染时查询。
    /// </summary>
    /// <param name="nodeName">加速记录里的节点名</param>
    /// <returns>备注（无备注或非手动节点返回空串）</returns>
    public string FindManualNodeNote(string? nodeName)
    {
        if (string.IsNullOrEmpty(nodeName)) return "";
        foreach (var link in ManualNodes)
        {
            if (!ManualNodeNotes.TryGetValue(link, out var note) || string.IsNullOrWhiteSpace(note)) continue;
            // 解析链接拿节点名（解析失败就跳过，不抛异常）
            var n = NodeParser.Parse(link);
            if (n != null && n.Name == nodeName) return note.Trim();
        }
        return "";
    }
}

/// <summary>累计流量（字节）</summary>
public class TrafficStat
{
    public long UploadBytes { get; set; }
    public long DownloadBytes { get; set; }
    /// <summary>累计加速时长（秒）。与流量一起展示为“总时长 / 总流量”，与手动节点、加速记录同口径。</summary>
    public int DurationSeconds { get; set; }
}

/// <summary>一次加速会话的记录</summary>
public class AccelRecord
{
    public string NodeName { get; set; } = "";
    public DateTime StartTime { get; set; }
    /// <summary>累计加速时长（秒，该节点所有会话之和）</summary>
    public int DurationSeconds { get; set; }
    /// <summary>累计上传字节数（该节点所有会话之和；只有手动删除这条记录才会归零）</summary>
    public long UploadBytes { get; set; }
    /// <summary>累计下载字节数（同上）</summary>
    public long DownloadBytes { get; set; }
    /// <summary>
    /// 最近一次会话的上传字节数（持久化，重启后“本次流量”列仍显示上次的量，不会看上去被清空）。
    /// 旧实现只有一对流量字段，会话中/会话结束时反复覆盖，导致“累计流量”每次加速都被清空。
    /// </summary>
    public long SessionUploadBytes { get; set; }
    /// <summary>最近一次会话的下载字节数</summary>
    public long SessionDownloadBytes { get; set; }
    /// <summary>最近一次会话的时长（秒）。与 DurationSeconds（累计）分开，界面上“时长”与“总时长”才不会重复</summary>
    public int SessionDurationSeconds { get; set; }
    /// <summary>用户备注（右键可编辑，持久化）</summary>
    public string Note { get; set; } = "";
    /// <summary>是否置顶到记录列表最前（右键可切换，持久化）</summary>
    public bool Pinned { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string DurationText
    {
        get
        {
            var t = TimeSpan.FromSeconds(DurationSeconds);
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}小时{t.Minutes}分" : $"{t.Minutes}分{t.Seconds}秒";
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string TrafficText => $"↑ {FormatBytes(SessionUploadBytes)}   ↓ {FormatBytes(SessionDownloadBytes)}";

    // ===================== 历史记录列用的紧凑格式 =====================
    // 历史列表把“时长 + 流量”合到同一栏，列宽有限，所以用单字母单位 + 无多余空格，
    // 保证常见值（如 "12h45m ↑999.9M↓999.9M"）能完整显示不截断。

    /// <summary>
    /// “时长 / 流量”合栏文本（本次会话）。
    /// 例："2h15m 1.2M/3.4M"（上行/下行用斜杠分隔，比 ↑↓ 省 2 字符，实测宽度从 148px 降到 141px）
    /// 无本次会话数据时返回 "-"（旧记录没有 Session* 字段，显示 0 会让人以为数据丢了）。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SessionText
    {
        get
        {
            bool empty = SessionDurationSeconds == 0 && SessionUploadBytes == 0 && SessionDownloadBytes == 0;
            return empty ? "-" : $"{FormatDuration(SessionDurationSeconds)} {FormatBytesShort(SessionUploadBytes)}/{FormatBytesShort(SessionDownloadBytes)}";
        }
    }

    /// <summary>“总时长 / 总流量”合栏文本（该节点所有会话累计）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string TotalText
        => $"{FormatDuration(DurationSeconds)} {FormatBytesShort(UploadBytes)}/{FormatBytesShort(DownloadBytes)}";

    /// <summary>紧凑时长：2h15m / 45m30s / 45s（比“2小时15分”省一半宽度）</summary>
    public static string FormatDuration(int seconds)
    {
        if (seconds <= 0) return "0s";
        var t = TimeSpan.FromSeconds(seconds);
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h{t.Minutes}m";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m{t.Seconds}s";
        return $"{t.Seconds}s";
    }

    /// <summary>紧凑流量：1.2M / 45K / 3.4G / 512B（去掉 B 后缀，单位单字母）</summary>
    public static string FormatBytesShort(long b)
    {
        if (b < 1024) return $"{b}B";
        if (b < 1024L * 1024) return $"{b / 1024.0:F0}K";
        if (b < 1024L * 1024 * 1024) return $"{b / 1024.0 / 1024:F1}M";
        return $"{b / 1024.0 / 1024 / 1024:F1}G";
    }

    public static string FormatBytes(long b)
    {
        if (b < 1024) return $"{b} B";
        if (b < 1024 * 1024) return $"{b / 1024.0:F1} KB";
        if (b < 1024L * 1024 * 1024) return $"{b / 1024.0 / 1024:F1} MB";
        return $"{b / 1024.0 / 1024 / 1024:F2} GB";
    }
}
