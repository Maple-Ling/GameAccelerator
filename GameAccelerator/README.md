# 无界游戏加速器 — .NET 8 版

桌面 GUI，勾选游戏/服务与节点，点击加速。只加速你勾选的流量，其余直连。

## 目录结构

```
游戏加速器/
├── GameAccelerator/       ← C# 项目源码
│   ├── *.cs               ← 代码
│   ├── kernel/mihomo.exe  ← 内核（构建时自动复制到输出目录的 bin\ 下）
│   └── GameAccelerator.csproj
└── rules/                 ← 全部规则（19 个文件，游戏 IP + 服务域名）
```

## 内置加速项（19 个）

**游戏（14 个，IP 规则，自动 UDP 检测）**：

| 游戏 | 规则条数 | 游戏 | 规则条数 |
| --- | --- | --- | --- |
| 绝地求生 PUBG | 3090 | 无畏契约 Valorant | 580 |
| Apex 英雄 | 2079 | 守望先锋 2 | 19 |
| CS2 / CSGO | 3112 | Dota 2 | 354 |
| 彩虹六号 围攻 | 780 | 堡垒之夜 | 193 |
| 战地 5 | 2056 | 命运 2 | 179 |
| 战地 1 | 740 | 怪物猎人 世界 | 279 |
| 猎杀 对决 | 931 | 战争雷霆 | 471 |

**网络服务（5 个）**：Google、Telegram、YouTube、Discord、Steam

> 规则来自 FQrabbit/SSTap-Rule（GitHub），已用 `tools/sstap2mihomo.py` 转成 mihomo 格式。规则较老需实测验证，过期部分用 `game-ip-crawler.py` 补。
> 想加更多游戏见第三节（GitHub 上还有 170+ 个现成规则）。

## 一、构建（Windows + .NET 8 SDK）

```powershell
cd GameAccelerator
# 重建单文件 exe（含规则 + 内核）
dotnet publish -c Release -r win-x64 --self-contained false

# 产物在 bin/Release/net8.0-windows/win-x64/publish/
```

发布目录结构（可直接整目录拷走使用）：

```
publish/
├── GameAccelerator.exe
├── games.json          ← 首次运行生成（加速项列表，可自己编辑）
├── rules/              ← 规则文件
├── geoip.metadb        ← GeoIP 库（首次联网时内核会自动下载）
└── bin/mihomo.exe      ← 内核（来自 kernel/mihomo.exe，构建时自动复制）
```

> 内核已随项目提供（`GameAccelerator/kernel/mihomo.exe`，v1.19.34 windows-amd64-compatible，带 gvisor 栈，支持 TUN）。
> 想升级内核：从 MetaCubeX/mihomo 的 GitHub Releases 下载 `mihomo-windows-amd64-compatible-v*.zip`，解压出的 exe 改名为 `mihomo.exe` 覆盖 `kernel/` 里的文件即可。

## 二、使用

1. 双击 `GameAccelerator.exe`
2. 【节点】页：粘贴机场订阅（支持 Clash / base64 / Xray，一行一个），或直接粘贴分享链接 → 点"刷新订阅节点"

   支持的分享链接（共 17 种，与内核 mihomo 1.19 的能力对齐）：

   | 类别 | 协议 |
   | --- | --- |
   | 经典 | `ss://`（含 obfs / v2ray-plugin / shadow-tls 插件）`ssr://` |
   | V2Ray 系 | `vmess://` `vless://`（含 Reality / xtls-rprx-vision）`trojan://` |
   | QUIC 系 | `hysteria2://`(`hy2://`) `hysteria://` `tuic://` |
   | 其他 | `anytls://` `mieru://` `wireguard://` `snell://` `ssh://` `openvpn://` `tailscale://` |
   | 上游代理 | `socks5://` `http(s)://` |

   传输层均支持 `ws / grpc / h2 / httpupgrade / tcp+http 伪装`。

   **不支持但会被安全跳过**：`juicity://`（sing-box 生态）、`masque://`（需要真实密钥对）。
   它们不会报错，只是不出现在节点列表里。

   > 为什么要"安全跳过"：mihomo 遇到不认识的 `type` 会直接拒绝**整份配置**，
   > 内核根本起不来。所以解析阶段就做了类型白名单 + 必填字段校验，
   > 一个坏节点不会拖垮整个加速器。
3. 【加速】页：勾选要加速的项目（PUBG/Apex/Google/TG…）
4. 选节点 → 点"🚀 开始加速"
5. 松开=全部直连，只有勾中的走代理

> **TUN 模式需要管理员权限**：程序用 TUN 接管流量，请右键"以管理员身份运行"，否则内核会启动失败（程序会弹出内核日志提示原因）。

## 三、★ 如何自己加新游戏 / 规则（不用改代码）

程序是**数据驱动**的：`games.json` 定义加速项，`rules/` 目录放规则文件。有两种方式：

### 方式 A：GUI 里直接加（最简单）

1. 点【+ 添加游戏/服务】
2. 填：
   - 代号：英文，如 `VALORANT`
   - 显示名称：如 `无畏契约`
   - 图标：一个 emoji，如 `🎯`
   - **图片（可选）**：点"选择图片..."选一张游戏封面/logo（png/jpg，建议正方形），窗口右侧可预览
   - 规则内容：**直接粘贴规则文本**
3. 点"添加" —— 程序自动：
   - 判断规则类型（含 IP-CIDR 或纯 CIDR → ipcidr；否则 → classical）
   - 保存成 `rules/VALORANT.yaml`
   - 图片存到 `images/VALORANT.png`（没选图片就用 emoji 画一个图标）
   - 写入 `games.json`
   - 主界面立即出现带图片的新选项

> 主界面加速列表是带勾选框 + 图片的列表，选了图片就显示图片，没选就显示 emoji 图标。图片统一缩放成 32x32 显示。

**规则内容支持两种格式**（任选其一）：

```yaml
# 格式 1：纯规则行（推荐，直接粘）
DOMAIN-SUFFIX,playvalorant.com
DOMAIN,valorant.secure.dyn.riotcdn.net
IP-CIDR,104.18.0.0/16,no-resolve
```

```yaml
# 格式 2：完整 rule-provider
payload:
  - DOMAIN-SUFFIX,playvalorant.com
  - IP-CIDR,104.18.0.0/16,no-resolve
```

### 方式 B：手动改文件（适合从 GitHub 拿规则）

1. 把规则文件放到 `rules/` 目录，如 `rules/VALORANT.yaml`（格式同上）
2. 用记事本打开 `games.json`，在列表里加一段：

```json
{
  "Key": "VALORANT",
  "Name": "无畏契约",
  "Icon": "🎯",
  "ImageFile": "VALORANT.png",
  "Sets": [
    { "Id": "valorant_rule", "Behavior": "classical", "File": "VALORANT.yaml" }
  ]
}
```

3. 把图片放到 `images/VALORANT.png`（`ImageFile` 留空则用 emoji）。
4. 重开程序即可。

> 一个加速项可以有多个规则集（比如 IP 层 + 域名层），在 `Sets` 数组里加多条即可：
> ```json
> "Sets": [
>   { "Id": "xxx_ip", "Behavior": "ipcidr", "File": "xxx-ip.yaml" },
>   { "Id": "xxx_domain", "Behavior": "classical", "File": "xxx-domain.yaml" }
> ]
> ```

### 规则从哪来

- **现成的游戏 IP 段**：`FQrabbit/SSTap-Rule`（GitHub，191 个游戏），`.rules` 文件转成 mihomo 格式：
  ```
  python tools/sstap2mihomo.py 某游戏.rules rules/某游戏.yaml
  ```
  （转换脚本在项目根目录的 `tools/` 下）
- **自己抓的**：`tools/game-ip-crawler.py` 或 `一键抓取游戏IP.bat`
- **域名规则**：ACL4SSR 等规则库的 `.list` 文件

### 删除自定义项

主界面选中自定义项 → 点"删除选中自定义项"。内置项不能删，规则文件保留不删（防误删）。

## 四、节点检测与游戏延迟

程序会在**开始加速时自动检测**，也可手动点按钮。三个测速按钮都是**左键测选中节点、右键测全部、测速中单击=停止**：

| 按钮 | 测什么 | 原理 | 什么时候用 |
| --- | --- | --- | --- |
| **TCP 连通** | 节点地址端口是否活着 | 直接对 `server:port` 建 TCP，**不用内核**，可全并发 | 秒级筛掉已失效的节点 |
| **真连接测速** | 经节点的真实往返延迟 | 起临时内核 → 经 SOCKS5 走节点 → HTTP keep-alive 连发多次取最小值 | 选节点前必测 |
| **UDP 测速** | 游戏 UDP 是否可用 + 抖动/丢包 | 经节点向多个公网 STUN 服务（19302/3478）发 UDP 包 | 玩 FPS/MOBA 前必测 |

### 真连接测速：按协议自适应

不同协议的"真实延迟"要用不同方式测，否则结果没有意义：

| 节点协议 | 测法 | 说明 |
| --- | --- | --- |
| TCP 系（ss / ssr / vmess / vless / trojan / socks5 / http / snell / ssh / anytls / mieru / openvpn / tailscale） | HTTP/1.1 keep-alive，连发 3 次取最小值 | 第一次含握手，之后只剩 1 个 RTT；失败时用 UDP 兜底 |
| 纯 UDP 系（hysteria2 / hysteria / tuic / wireguard） | UDP STUN 往返 | 这类协议本就没有 TCP 监听，用 HTTP 测必然"不可用" |

> 旧版所有协议一律硬编码 `http://:80`，导致 hysteria2 / tuic 全部显示"不可用" —— 而这恰恰是游戏最该用的协议。现已修正。
> 列表里 `192ms·U` 的 `U` 表示这个数是 UDP 测出来的，`·T` 表示 TCP。

### 多轮采样 + 抖动 + 丢包

单次测量会被线路抖动和本地排队污染（实测同一节点连续 6 次可从 751ms 飙到 5508ms）：

- **取最小值**：多轮采样取最小，才接近节点真实往返延迟
- **抖动**：同组采样极差，`±120ms` 以上打不了对战（列表里显示 ⚠）
- **丢包率**：STUN 探测的丢包比例，≥50% 才提示（样本量小时偶发丢 1 个包属正常）

### UDP 检测的三层递进

| 层级 | 目标 | 作用 |
| --- | --- | --- |
| 1 | 公网 STUN 组（19302 / 3478） | 任一通即说明机场**没有按端口白名单丢包**，游戏 UDP 大概率可用 |
| 2 | 多个 STUN 交叉验证 | 单点会因网络抖动误判，旧版就因此把好节点判死 |
| 3 | DNS(53) | 仅作辅助信息：公共 DNS 常被干扰，DNS 不通不代表游戏不通 |

**UDP 拦截逻辑**：
- 每个加速项有 `RequireUdp` 标记（游戏=true，纯网页=false）
- 勾选了需 UDP 的项目 → 启动时自动检测当前节点 UDP → 不支持则弹窗让你换节点
- 手动加的游戏：IP 类规则默认标记需 UDP，域名类默认不需要（可在 `games.json` 改 `RequireUdp`）

**关于"真实游戏延迟"的诚实说明**：
- 游戏对战流量走 **UDP**，精确的"游戏内 PING"需要游戏协议配合（要游戏服务器按它的私有格式回包），通用工具做不到。
- 本程序给出的是**经节点到公网 STUN 的 UDP 往返**（`UDP 测速` 列）和**到目标服务器的真连接往返**（`真连接` 列），两者都能反映线路质量。
- **最权威的游戏延迟仍然是进游戏后屏幕上显示的 PING**。
- 如果节点连 STUN 都不通，TCP 延迟再低游戏也玩不了 —— 所以 UDP 测速才是选节点的关键门槛。

## 五、协议支持矩阵

每种协议能测什么、怎么测，取决于它有没有 TCP 监听：

| 协议 | TCP 连通 | 真连接测法 | 游戏 UDP | 备注 |
| --- | --- | --- | --- | --- |
| `ss` | ✅ | HTTP | ✅ | 含 obfs / v2ray-plugin / shadow-tls 插件 |
| `ssr` | ✅ | HTTP | ✅ | 老机场常见 |
| `vmess` | ✅ | HTTP | ✅ | ws / grpc / h2 / httpupgrade |
| `vless` | ✅ | HTTP | ✅ | Reality 需 `pbk`+`sid`，已支持 |
| `trojan` | ✅ | HTTP | ✅ | 字段是 `sni` 不是 `servername` |
| `hysteria2` | — | **UDP** | ✅ | 端口跳跃 `ports` 已支持 |
| `hysteria`(v1) | — | **UDP** | ✅ | `up`/`down` 必填，缺失时用默认值 |
| `tuic` | — | **UDP** | ✅ | 仅 v5（内核已移除 v4）；`congestion_control` / `udp_relay_mode` |
| `anytls` | ✅ | HTTP | ✅ | |
| `mieru` | ✅ | HTTP | ✅ | `transport` / `username` 必填 |
| `wireguard` | — | **UDP** | ✅ | `private-key` 必填 |
| `socks5` | ✅ | HTTP | ✅ | 可把其他代理软件当上游 |
| `http(s)` | ✅ | HTTP | — | 普通网页 URL 不会被误判成节点 |
| `snell` | ✅ | HTTP | ✅ | `psk` 必填 |
| `ssh` | ✅ | HTTP | ✅ | |
| `openvpn` | ✅ | HTTP | ✅ | `ca` 必填（PEM，多行块标量输出） |
| `tailscale` | ✅ | HTTP | ✅ | 虚拟组网，可用 `auth-key` 或 `private-key` |

> `—` 表示该协议没有 TCP 监听，TCP 连通测试会标记为"不适用"而不是"不通"。

### 自签证书自动放行（自建节点必读）

自建节点（尤其 `tuic` / `hysteria2`）几乎清一色自签证书，而分享链接里通常不带
`allow_insecure` —— 于是节点完全健康，却全部显示"不可用"，内核日志里是
`x509: certificate signed by unknown authority`。

处理方式（自动，无需手工加参数）：

1. 第一轮按原样测速；
2. 失败、且是 TLS 协议、且链接没带 `skip-cert-verify` 的节点，自动用**放宽证书**的配置复测一轮；
3. 复测能通的 → 认定证书校验是唯一障碍 → 永久关掉该校验，结果标注"自签证书已自动放行"；
4. 节点名记入 `config.json` 的 `SelfSignedNodes`，重启后直接带着 `skip-cert-verify` 起配置，
   不会出现"测速能通、一加速又失败"。

> 只对**复测确实能通**的节点放行。证书正常但节点真不通的，不会被误放宽。

### 添加手动节点的容错

从终端 / 聊天窗口复制长链接经常被折断成多行，粘进去只有半截：

- **折行自动拼接**：含 `scheme://` 的行开新条目，其余行接到当前条目末尾（base64 段折断也能拼回）；
- **失败明确报错**：以前静默丢弃、只提示"已添加 0 个节点"；现在逐条说明原因
  （缺少 `@服务器:端口` / 不支持某协议 / 疑似被截断，并给出当前字符数）；
- **同名节点拦掉**：重复添加同名节点会让 mihomo 报 `duplicate proxy name` 直接拒绝整份配置，
  现在按节点名去重。

## 六、常见问题

**Q: 节点列表为空？**
A: 订阅链接写错，或网络不通。base64 订阅确保整段粘贴，Xray 订阅确保是 JSON。

**Q: 加速没生效？**
A: ① mihomo.exe 是否放在 `bin/`；② 是否以管理员运行（TUN 需要）；③ 检查 `mihomo-config.yaml` 里 rules 是否包含你勾选的项目。

**Q: 加了自建节点（tuic / hysteria2），测速全部显示不可用？**
A: 基本是自签证书。现在会自动放宽证书校验复测一轮，能通就标注"自签证书已自动放行"。
若仍不可用，看内核日志：端口/密码/ALPN 不匹配也会失败（`alpn` 必须与服务端一致，默认 `h3`）。

**Q: 粘贴节点链接后提示"有 N 条没能识别"？**
A: 链接被复制截断了。提示里会给出当前字符数和缺失的部分；重新完整复制一行，
或先粘到记事本确认是单行。折行（被换行拆开）的会自动拼回，字符真丢了的拼不回来。

**Q: 加速显示正常，但游戏延迟像裸连（没走节点）？**
A: 对局流量是 UDP 直连游戏服务器 IP，域名规则管不到，而 IP 规则集（`PUBG.yaml`）
因数据过期已移除 —— 只剩 `PROCESS-NAME` 一条路。TUN + gvisor 下对 UDP 的进程反查偶尔会失效，
一旦没命中就会静默落到 `GEOIP,CN` / `MATCH,DIRECT` 直连。
现在勾选依赖 UDP 的加速项时会自动补一条 `NETWORK,udp,🎯 加速节点` 兜底，
优先级在进程名之后，保证游戏 UDP 必定走节点（代价：其他 UDP 流量也会走节点）。

**Q: 怎么确认游戏流量真的走了节点？**
A: 加速中访问 `http://127.0.0.1:9097/connections`，找 `TslGame.exe` 的条目看 `chains`：
出现 `["节点名", "🎯 加速节点"]` 就是走了节点；出现 `["DIRECT"]` 就是直连泄漏。

**Q: 为什么换了节点，游戏连的服务器 IP 还是那一批？**
A: `:8081` 那批是 PUBG 的固定后端服务（登录/匹配/反作弊，Azure 全球部署）。
真正的对局服务器看**流量最大的 UDP 连接**（如 `20.24.49.104:24644`），
那个 IP 的地区才决定你的实际延迟。

**Q: 既想加速游戏又想加速 Google/TG？**
A: 直接都勾选即可，程序会把它们的规则都写进配置，合并加速。

**Q: 只加速游戏、Google 走直连？**
A: 只勾游戏项。未勾选的服务规则根本不会写进配置，天然直连。
