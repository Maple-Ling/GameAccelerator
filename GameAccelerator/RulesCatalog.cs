using System.Text.Json;

namespace GameAccelerator;

/// <summary>加速项目录 — 数据驱动（games.json），用户可自行添加游戏和规则</summary>
public static class RulesCatalog
{
    private static readonly string Root = AppContext.BaseDirectory;
    public static readonly string RulesDir = Path.Combine(Root, "rules");
    public static readonly string ImagesDir = Path.Combine(Root, "images");
    private static readonly string GamesJson = Path.Combine(Root, "games.json");

    private static List<AccelItem>? _items;

    /// <summary>内置加速项（首次运行时写入 games.json）</summary>
    private static List<AccelItem> BuiltIn() => new()
    {
        // ---- 游戏（进程名规则 + IP 规则，需 UDP）----
        // 进程名规则是主力：游戏服务器 IP 动态分配，静态 CIDR 会过期（PUBG 的 2019 年规则已经完全失效）
        new() { Key="PUBG", Name="绝地求生 PUBG", Icon="🎯", RequireUdp=true,
            ProcessNames={"TslGame.exe","TslGame_BE.exe","BEService.exe","ExecPubg.exe"},
            // 只保留域名规则（BattlEye 反作弊 / 登录服务）；IP 规则已移除（2019 年的数据全过期且会误伤其他服务）
            Sets={ new(){ Id="pubg_domain", Behavior="classical", File="PUBG-domain.yaml" } } },
        // LOL（Riot 外服）：对局服务器 IP 由 Riot 动态下发，静态 CIDR 不可靠 → 主力是进程名规则
        new() { Key="LOL", Name="英雄联盟 LOL", Icon="⚔️", RequireUdp=true,
            ProcessNames={"League of Legends.exe","LeagueClient.exe","LeagueClientUx.exe","LeagueClientUxRender.exe","RiotClientServices.exe"},
            Sets={ new(){ Id="lol_domain", Behavior="classical", File="LOL-domain.yaml" } } },
        // Apex 英雄：对局服务器 IP 由 EA/AWS 动态下发，旧 CIDR（2019）基本全过期 → 主力是进程名
        new() { Key="APEX", Name="Apex 英雄", Icon="🔫", RequireUdp=true,
            ProcessNames={"r5apex.exe","r5apex_dx12.exe","EAAntiCheat.GameService.exe","EAAntiCheat.GameServiceLauncher.exe","EasyAntiCheat.exe","EasyAntiCheat_EOS.exe","EADesktop.exe","EABackgroundService.exe","Origin.exe","OriginClientService.exe"},
            Sets={ new(){ Id="apex_domain", Behavior="classical", File="APEX-domain.yaml" } } },
        // ---- 网络服务（域名/IP 规则）----
        new() { Key="GOOGLE", Name="Google", Icon="🔍", Sets={ new(){ Id="google", Behavior="classical", File="google.yaml" } } },
        new() { Key="TELEGRAM", Name="Telegram", Icon="✈️", RequireUdp=true, Sets={ new(){ Id="telegram", Behavior="classical", File="telegram.yaml" } } },
        new() { Key="YOUTUBE", Name="YouTube", Icon="📺", Sets={ new(){ Id="youtube", Behavior="classical", File="youtube.yaml" } } },
        new() { Key="DISCORD", Name="Discord", Icon="💬", RequireUdp=true, Sets={ new(){ Id="discord", Behavior="classical", File="discord.yaml" } } },
        new() { Key="STEAM", Name="Steam", Icon="🎮", Sets={ new(){ Id="steam", Behavior="classical", File="steam.yaml" } } },
        // ---- 网页加速模式（无规则集，只改兜底路由策略）----
        // 平时上网页懒得逐个勾选时用这两个
        new() { Key="BYPASS_CN", Name="绕过中国大陆", Icon="🌏", RouteMode="bypass-cn" },
        new() { Key="GLOBAL", Name="全局代理", Icon="🌐", RouteMode="global" },
    };

    public static List<AccelItem> Load()
    {
        Directory.CreateDirectory(RulesDir);
        if (_items != null) return _items;

        if (File.Exists(GamesJson))
        {
            try
            {
                var json = File.ReadAllText(GamesJson);
                _items = JsonSerializer.Deserialize<List<AccelItem>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                         ?? new List<AccelItem>();
                // 升级兼容：把新增的内置项合并进来（用户自定义项保留）
                var builtIn = BuiltIn();
                var existingKeys = _items.Select(i => i.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                bool added = false;
                foreach (var bi in builtIn)
                {
                    if (!existingKeys.Contains(bi.Key)) { _items.Add(bi); added = true; continue; }

                    // 已存在的内置项：补上新增的规则集（旧版 games.json 也能升级）
                    var ex = _items.FirstOrDefault(i => i.Key.Equals(bi.Key, StringComparison.OrdinalIgnoreCase));
                    if (ex == null) continue;
                    foreach (var s in bi.Sets)
                    {
                        if (!ex.Sets.Any(x => x.Id == s.Id)) { ex.Sets.Add(s); added = true; }
                    }
                    // 补上新增的进程名（旧版 games.json 也能升级到进程名规则）
                    foreach (var pn in bi.ProcessNames)
                    {
                        if (!ex.ProcessNames.Any(x => x.Equals(pn, StringComparison.OrdinalIgnoreCase)))
                        { ex.ProcessNames.Add(pn); added = true; }
                    }
                }

                // 清理已废弃的内置 IP 规则集：
                // 这些 CIDR 是 2019 年的旧数据，既盖不到现在的对战服务器，
                // 又包含 3.0.0.0/15、13.32.x.x 这种大段，会误伤 GitHub 等其他服务。
                // 现已改用进程名规则，IP 规则全部移除。
                var deprecated = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "pubg_ip", "apex_ip", "csgo_ip", "valorant_ip", "ow2_ip", "dota2_ip", "fortnite_ip",
                    "r6s_ip", "destiny2_ip", "bf1_ip", "bfv_ip", "mhw_ip", "wt_ip", "hunt_ip"
                };
                foreach (var it in _items)
                {
                    if (it.Sets.RemoveAll(s => deprecated.Contains(s.Id)) > 0) added = true;
                }

                // 已移除的内置游戏（现在只保留 PUBG）：从旧 games.json 里清掉
                var removedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "CSGO", "VALORANT", "OVERWATCH2", "DOTA2", "FORTNITE", "R6S",
                    "DESTINY2", "BATTLEFIELD1", "BATTLEFIELDV", "MHW", "WARTHUNDER", "HUNTSHOWDOWN"
                };
                if (_items.RemoveAll(i => removedKeys.Contains(i.Key)) > 0) added = true;

                if (added) Save(_items);
                return _items;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"games.json 读取失败，将用内置列表。\n{ex.Message}", "警告");
            }
        }

        // 首次运行：写入内置列表
        _items = BuiltIn();
        Save(_items);
        return _items;
    }

    public static void Save(List<AccelItem> items)
    {
        var json = JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(GamesJson, json);
        _items = items;
    }

    /// <summary>添加一个自定义游戏；规则内容自动判断类型并保存为文件</summary>
    public static (bool ok, string msg) AddCustomGame(string key, string name, string icon, string ruleContent, string? imagePath = null, List<string>? processNames = null)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(name))
            return (false, "代号和名称不能为空");

        var items = Load();
        if (items.Any(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
            return (false, $"代号 {key} 已存在");

        var procs = (processNames ?? new())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrWhiteSpace(ruleContent) && procs.Count == 0)
            return (false, "进程名和规则内容至少填一个");

        // 判断规则类型：含 IP-CIDR 或纯 CIDR 行 → ipcidr；否则 classical
        bool isIp = !string.IsNullOrWhiteSpace(ruleContent) && ruleContent.Split('\n')
            .Select(l => l.Trim())
            .Any(l => l.StartsWith("IP-CIDR", StringComparison.OrdinalIgnoreCase)
                      || System.Text.RegularExpressions.Regex.IsMatch(l, @"^\d{1,3}(\.\d{1,3}){3}/\d{1,2}$"));

        // 只有填了规则内容才创建规则文件
        var sets = new List<RuleSetDef>();
        if (!string.IsNullOrWhiteSpace(ruleContent))
        {
            var behavior = isIp ? "ipcidr" : "classical";
            var fileName = $"{key}.yaml";
            var filePath = Path.Combine(RulesDir, fileName);

            // 兼容两种输入：完整 rule-provider（含 payload:） 或 纯规则行列表
            string finalContent;
            if (ruleContent.TrimStart().StartsWith("payload:", StringComparison.OrdinalIgnoreCase))
                finalContent = ruleContent.Trim();
            else
            {
                finalContent = "payload:\n";
                foreach (var line in ruleContent.Split('\n'))
                {
                    var t = line.Trim();
                    if (string.IsNullOrEmpty(t) || t.StartsWith("#")) continue;
                    finalContent += $"  - {t}\n";
                }
            }
            File.WriteAllText(filePath, finalContent);
            sets.Add(new RuleSetDef { Id = $"{key}_rule", Behavior = behavior, File = fileName });
        }

        // 复制自定义图片到 images/ 目录（统一存为 key + 原扩展名）
        string imageFile = "";
        if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
        {
            Directory.CreateDirectory(ImagesDir);
            var ext = Path.GetExtension(imagePath).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
            {
                imageFile = $"{key.Trim()}{ext}";
                File.Copy(imagePath, Path.Combine(ImagesDir, imageFile), true);
            }
        }

        var item = new AccelItem
        {
            Key = key.Trim(),
            Name = name.Trim(),
            Icon = string.IsNullOrWhiteSpace(icon) ? "🎮" : icon.Trim(),
            ImageFile = imageFile,
            RequireUdp = isIp || procs.Count > 0,  // 游戏类（IP 规则或进程名）默认按需要 UDP
            ProcessNames = procs,
            Sets = sets
        };
        items.Add(item);
        Save(items);

        var desc = new List<string>();
        if (procs.Count > 0) desc.Add($"进程名 {procs.Count} 个");
        if (sets.Count > 0) desc.Add($"规则 {sets[0].File}");
        if (!string.IsNullOrEmpty(imageFile)) desc.Add("含图片");
        return (true, $"已添加 {name}（{string.Join("，", desc)}）");
    }

    /// <summary>读取某个加速项的规则文本（去掉 payload: / "- " / 注释，方便直接编辑）</summary>
    public static string LoadRuleText(AccelItem item)
    {
        var lines = new List<string>();
        foreach (var s in item.Sets)
        {
            var path = Path.Combine(RulesDir, s.File);
            if (!File.Exists(path)) continue;
            foreach (var line in File.ReadLines(path))
            {
                var t = line.Trim();
                if (t.Length == 0 || t.StartsWith("#")) continue;
                if (t.Equals("payload:", StringComparison.OrdinalIgnoreCase)) continue;
                if (t.StartsWith("- ")) t = t[2..].Trim();
                if (t.Length > 0) lines.Add(t);
            }
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 编辑已有加速项。内置项也能改：改的是 games.json + rules/ 里的文件，
    /// 下次启动的升级合并只补缺失的规则集/进程名，不会覆盖用户改过的内容。
    /// </summary>
    public static (bool ok, string msg) UpdateGame(string key, string name, string icon,
        string ruleContent, string? imagePath, List<string>? processNames)
    {
        if (string.IsNullOrWhiteSpace(name)) return (false, "显示名称不能为空");

        var items = Load();
        var item = items.FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (item == null) return (false, $"未找到 {key}");

        var procs = (processNames ?? new())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        item.Name = name.Trim();
        item.Icon = string.IsNullOrWhiteSpace(icon) ? "🎮" : icon.Trim();
        item.ProcessNames = procs;

        // 规则内容：有内容才写，空则保留原文件（防止误清空）
        if (!string.IsNullOrWhiteSpace(ruleContent))
        {
            // 优先写回原来的规则文件（如内置的 PUBG-domain.yaml），没有规则集才新建
            var set = item.Sets.FirstOrDefault();
            var fileName = set?.File ?? $"{key}.yaml";
            var behavior = set?.Behavior ?? "classical";

            var filePath = Path.Combine(RulesDir, fileName);
            var finalContent = ruleContent.TrimStart().StartsWith("payload:", StringComparison.OrdinalIgnoreCase)
                ? ruleContent.Trim()
                : "payload:\n" + string.Join("\n", ruleContent.Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith("#"))
                    .Select(l => $"  - {l}"));
            File.WriteAllText(filePath, finalContent);

            if (set == null)
                item.Sets.Add(new RuleSetDef { Id = $"{key}_rule", Behavior = behavior, File = fileName });
        }

        // 图片：选了新图才替换，否则保留原图
        if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
        {
            Directory.CreateDirectory(ImagesDir);
            var ext = Path.GetExtension(imagePath).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
            {
                var imageFile = $"{key}{ext}";
                File.Copy(imagePath, Path.Combine(ImagesDir, imageFile), true);
                item.ImageFile = imageFile;
            }
        }

        Save(items);
        return (true, $"已更新 {item.Name}");
    }

    /// <summary>删除自定义游戏（内置项不可删）</summary>
    public static (bool ok, string msg) RemoveGame(string key)
    {
        var items = Load();
        var builtInKeys = BuiltIn().Select(i => i.Key).ToHashSet();
        if (builtInKeys.Contains(key)) return (false, "内置项目不能删除");

        var item = items.FirstOrDefault(i => i.Key == key);
        if (item == null) return (false, "未找到");
        items.Remove(item);
        Save(items);
        // 规则文件保留（防止误删），提示用户
        return (true, $"已移除 {item.Name}（规则文件保留在 rules/ 目录）");
    }

    /// <summary>统计某个加速项的规则条数</summary>
    public static int CountRules(AccelItem item)
    {
        int n = 0;
        foreach (var s in item.Sets)
        {
            var path = Path.Combine(RulesDir, s.File);
            if (!File.Exists(path)) continue;
            n += File.ReadLines(path).Count(l => l.TrimStart().StartsWith("- "));
        }
        return n;
    }
}
