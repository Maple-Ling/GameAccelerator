# GitHub 游戏规则盘点与自建精细规则方案

## 1. GitHub 上到底有没有游戏规则

**你完全记得没错—— GitHub 上确实有现成的游戏 IP 段规则集，而且 PUBG/Apex 都有！** 我前面几轮都没找到，是因为关键词偏了。最终定位到 `FQrabbit/SSTap-Rule`（**6561 star**），这才是你说的那个东西。

### 1.1 【找到了】FQrabbit/SSTap-Rule：191 个游戏路由表规则（IP 段）

仓库描述直接写着「**支持更多游戏规则，让 SSTap 成为真正的网游加速器**」，README 说「**不定时更新各个游戏的路由表规则**」。

- 仓库：`https://github.com/FQrabbit/SSTap-Rule`（6561 star）
- 格式：`.rules` 文件，第一行是元数据注释，之后每行一个 CIDR
- 数量：`rules/` 目录下共 **191 个**规则文件

**PUBG / Apex 相关文件（直接可用）：**

| 文件 | 条数 | 说明 |
| --- | --- | --- |
| `Apex.rules` | 2080 行 | Apex 英雄，IP 段 |
| `Apex-uu.rules` | 1462 行 | 从 UU 加速器提取的 Apex 版本 |
| `PUBG-INT.rules` | 3091 行 | 绝地求生国际服 |
| `PUBG-Asia&-Southeast-Asia.rules` | — | 亚洲/东南亚服 |
| `PUBG-Asis.rules` / `PUBG-kakao.rules` | — | 其他区服 |
| `PlayerUnknown's-Battlegrounds-update.rules` | — | 更新服务器 |

另有 CSGO、Fortnite、Overwatch 2、Valorant、Dota2、彩虹六号、战地系列等大量游戏。

**Apex.rules 内容示例：**
```
#Apex,Apex英雄,0,0,1,0,1,0,By-Gambino
3.83.18.0/24
3.84.10.0/24
3.112.0.0/16
8.247.48.126/32
...
```

> 注意：这些规则最后更新于 SSTap 时代（SSTap 2017 年停更），IP 可能部分过期，但作为起点远比从零抓包强。建议配合自己的抓包结果补充。

**配套工具：**
- `oooldtoy/SSTAP_ip_crawl_tool`（669 star）— 自动抓取游戏远程 IP 并写成规则文件，支持 UDP、按进程名抓取，有 GUI 版。这正是我之前让你手写脚本做的事，它有现成实现。
- `Aethersailor/Custom_OpenClash_Rules` 的 `rule/game_rule/` 目录 — 按游戏分文件夹，规则明确标注「从 UU 加速器路由模式逐区服提取」，含 Battlefield-1/6、Overwatch2、微软模拟飞行，且已转成 mihomo 的 `*_IP.yaml` / `*.mrs` 格式。

### 1.2 老牌规则库里的游戏分类（域名级）

`ACL4SSR/ACL4SSR`（Clash 生态最经典的规则库之一）在 `Clash/Ruleset` 目录里有一整套游戏相关规则：

| 规则文件 | 覆盖内容 |
| --- | --- |
| `Steam.list` / `SteamCN.list` / `SteamRegionCheck.list` | Steam 商店、社区、CDN、区域检测 |
| `Blizzard.list` | 暴雪战网 |
| `Epic.list` | Epic Games |
| `Origin.list` | Origin（EA） |
| `Nintendo.list` / `Xbox.list` | 任天堂 / Xbox |
| `Discord.list` | Discord 语音 |
| `GameDownload.list` | EA/Ubisoft/Riot/Xbox 下载 CDN |
| `TencentLolm.list` | 腾讯 LOL 手游 |

**但内容是纯域名规则**，例如 `Steam.list` 的 17 条全是 `DOMAIN` / `DOMAIN-SUFFIX`（steamstatic.com、steamcommunity.com...）。**没有 PUBG.list、没有 Apex.list、没有任何 IP 段。**

### 1.3 主流规则库（star 高，但无游戏分类）

| 仓库 | Star | 游戏规则情况 |
| --- | --- | --- |
| `Loyalsoldier/clash-rules` | 29.6k | 通用分类（cn/proxy/private/google...），**无游戏** |
| `Loyalsoldier/v2ray-rules-dat` | 21.2k | geoip/geosite 增强版，**无游戏分类** |
| `SukkaW/Surge` | 4.8k | 分类里有 ai/apple/telegram/neteasemusic...，**无游戏** |

### 1.4 带"游戏"字样的小仓库（star 极少）

| 仓库 | Star | 实际内容 |
| --- | --- | --- |
| `BrownieCoder/proxy-rulesets` | 2 | 有 `InternationalGaming.yaml`，但**全是 DOMAIN-SUFFIX**（hoyoverse、kurogames 等），**没有 PUBG/Apex，没有 IP 段** |
| `blufish1234/clash-game-rules` | 2 | 只有 Gryphline、VRChat、Discord、Claude 四个规则 |
| `rbbt065/Clash-Game-Rules` / `Mr-jello/clash-game-rules` | 0 | 空壳或自用，无维护 |

### 1.5 结论

**GitHub 上有现成的 PUBG/Apex 对战 IP 段规则（SSTap-Rule），直接用即可，不用从零抓包。**

但要清楚各层的分工：
1. **SSTap-Rule** 提供对战 IP 段（这是核心），但规则年代较久，需验证时效性。
2. **ACL4SSR / Aethersailor** 提供域名层（登录/更新/CDN），补齐 SSTap 规则的盲区。
3. **`SSTAP_ip_crawl_tool`** 让你自己补充/刷新 IP 段。
4. **商业加速器的实时线路调度**仍然是闭源的，但静态规则层面已经够用。

---

## 2. 直接用现成的 SSTap 规则（推荐起点）

不用自己抓包，`FQrabbit/SSTap-Rule` 已经有 PUBG/Apex 的完整 IP 段。我写了个转换脚本：

`tools/sstap2mihomo.py`（本目录下）

```bash
# 1. 下载规则
curl -O https://raw.githubusercontent.com/FQrabbit/SSTap-Rule/master/rules/Apex.rules
curl -O "https://raw.githubusercontent.com/FQrabbit/SSTap-Rule/master/rules/PUBG-INT.rules"

# 2. 转成 mihomo 的 ipcidr 格式
python3 tools/sstap2mihomo.py Apex.rules Apex.yaml
python3 tools/sstap2mihomo.py PUBG-INT.rules PUBG.yaml

# 3. 放到 mihomo 配置目录，配置里引用
```

```yaml
rule-providers:
  apex:
    type: file
    behavior: ipcidr
    path: ./ruleset/Apex.yaml
  pubg:
    type: file
    behavior: ipcidr
    path: ./ruleset/PUBG.yaml

rules:
  - RULE-SET,apex,"🎯 游戏节点"
  - RULE-SET,pubg,"🎯 游戏节点"
  - GEOIP,CN,DIRECT
  - MATCH,DIRECT
```

> 注意：`PUBG-INT.rules` 里有 `3.0.0.0/15` 这种超宽 CIDR，会误伤大量 AWS 流量。转换脚本保留了原始 CIDR；如果实测发现误分流，可以删掉 /15、/16 之类的大段，只保留 /24 和 /32。

---

## 3. 精细规则的老办法——自己抓包生成（补充/刷新用）

现成规则可能过期，配合抓包补充。分四步：

### 第 1 步：先用"粗规则"跑起来（若已有 SSTap 规则可跳过）

先用简单规则让所有境外流量走代理，把游戏跑通：

```yaml
rules:
  - GEOIP,CN,DIRECT
  - MATCH,"🎯 游戏节点"
```

### 第 2 步：抓出游戏真实使用的 IP

**方法 A：用 Wireshark（最准）**

1. 安装 Wireshark + Npcap。
2. 过滤表达式设为 `udp`（PUBG/Apex 对战全是 UDP）。
3. 启动游戏，打 2–3 局（覆盖不同地图/区域）。
4. 停止抓包，导出目标 IP：

```bash
tshark -r 抓包文件.pcapng -Y "udp" -T fields -e ip.dst | sort -u > game_ips.txt
```

5. 过滤掉内网/广播地址（192.168.x、10.x、255.255.255.255 等）。

**方法 B：直接看 mihomo 连接日志（更省事）**

Clash Verge Rev / Mihomo Party 的连接面板会显示每条连接的目标 IP、端口、进程名。玩几局后筛选游戏进程（如 `TslGame.exe` = PUBG）的 UDP 连接，导出 IP。

### 第 3 步：归并成 CIDR

`@/32` 单条规则太多会拖慢匹配，用 Python 归并（不用装第三方库）：

```python
import ipaddress, sys
ips = [ipaddress.ip_address(l.strip()) for l in open("game_ips.txt") if l.strip()]
# 先按 /32 建网络，再逐级合并相邻段
nets = [ipaddress.ip_network((ip, 32)) for ip in ips]
for prefix in range(32, 15, -1):
    merged = list(ipaddress.collapse_addresses(nets))
    if len(merged) < len(nets):
        nets = merged
    else:
        break
with open("game-ipcidr.yaml", "w") as f:
    f.write("payload:\n")
    for n in sorted(nets):
        f.write(f"  - {n}\n")
```

> 注意：游戏服务器常在 AWS/Azure 大段里，**别把整个 /16 都加进去**，否则会误伤大量无关流量。优先保留 /32 或 /24 的精确条目。

### 第 4 步：接入配置，实现精细分流

```yaml
rule-providers:
  game_ip:
    type: file
    behavior: ipcidr
    path: ./rules/game-ipcidr.yaml
  game_domain:
    type: http
    behavior: classical
    url: https://raw.githubusercontent.com/BrownieCoder/proxy-rulesets/main/ruleset/Steam_No_Resolve.yaml
    path: ./ruleset/steam.yaml
    interval: 86400

rules:
  - RULE-SET,game_ip,"🎯 游戏节点"        # 对战 IP（自己抓包）
  - RULE-SET,game_domain,"🎯 游戏节点"    # 登录/更新域名（现成）
  - GEOIP,CN,DIRECT                        # 国内直连
  - MATCH,DIRECT                           # 其余直连，不浪费流量
```

---

## 4. 补充技巧：用端口规则兜底

某些游戏服务器 IP 来不及更新时，端口规则可以兜底（需配合 IP 规则，不要单独用）：

| 游戏 | 端口特征 |
| --- | --- |
| Apex Legends（Source 引擎） | UDP 27000–27050 |
| PUBG | UDP 7000–9000（随版本变动，以抓包为准） |

mihomo 规则写法：

```yaml
rules:
  - RULE-SET,game_ip,"🎯 游戏节点"
  - AND-SOURCE-IP,...   # 或用 PORT 规则配合
  - PORT,27000-27050,"🎯 游戏节点"   # 需实测，避免误伤
```

---

## 5. 推荐组合（最终答案）

| 流量类型 | 规则来源 | 可靠性 |
| --- | --- | --- |
| 登录 / 更新 / 匹配 | ACL4SSR Steam/Blizzard/Epic 等域名规则 | 高 |
| 对战 UDP 流量 | **SSTap-Rule 的 Apex/PUBG IP 段**（直接转换用） | 中高（规则较老，需验证） |
| 对战 IP 补充/刷新 | `SSTAP_ip_crawl_tool` 或自己抓包 | 高 |
| 兜底 | GeoIP + 端口 | 中 |
| 国内流量 | `GEOIP,CN,DIRECT` | 高 |

**一句话**：GitHub 上早就有现成的 PUBG/Apex 对战 IP 规则（`FQrabbit/SSTap-Rule`），用转换脚本挂到 mihomo 就能用；域名层用 ACL4SSR 补齐，过期 IP 用 `SSTAP_ip_crawl_tool` 刷新。

---

## 6. 要不要做自动化

如果你打算长期维护，建议把第 2、3 步做成脚本：

1. 定时用 `tshark` 抓一段游戏流量（或用 mihomo API 拉连接日志）。
2. 自动提取 IP → 归并 CIDR → 生成 `game-ipcidr.yaml`。
3. 提交到自己的 GitHub 仓库，用 GitHub Actions 定时更新。
4. 客户端通过 `rule-providers` 的 HTTP 类型拉取。

这样你的规则库就变成"自动更新的私有规则源"，比找现成的更靠谱。

---

*核实时间：2026-02 · 以上仓库 star 数与内容为实测结果。*
