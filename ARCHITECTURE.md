# 架构地图

## 分层视图

```
┌─────────────────────────────────────────────────────────────────────┐
│                          表现层 (WinForms)                          │
│  MainForm            主窗口：加速页 / 节点页                          │
│  NodeEditForm        手动节点字段编辑                                │
│  AddGameForm         添加自定义游戏（含 ProcessPickerForm 进程选择）   │
│  NodeListDialog      节点放大窗口（与主列表渲染一致）                 │
│  ScrollableListView  框选 + 边缘自动滚动的 ListView                   │
│  Prompt              通用多行输入对话框                              │
└────────────────────────────┬────────────────────────────────────────┘
                             │ 调用
┌────────────────────────────▼────────────────────────────────────────┐
│                          业务编排层                                  │
│  ConfigGenerator   生成 mihomo 配置（proxies / groups / rules）      │
│  RulesCatalog      加速项目录（games.json 数据驱动）                  │
│  MihomoManager     内核进程生命周期 + RESTful API 封装               │
│  ProcessGuard      Job Object 绑定内核到本进程（防孤儿进程）          │
└────────────────────────────┬────────────────────────────────────────┘
                             │ 调用
┌────────────────────────────▼────────────────────────────────────────┐
│                        协议与数据层                                  │
│  NodeParser          节点链接 → NodeInfo（13 种协议 + WG .conf）     │
│  NodeLinkBuilder     NodeInfo → 分享链接（字段编辑往返）             │
│  SubscriptionParser  订阅内容 → NodeInfo[]（Clash/base64/Xray）      │
│  NodeProbe           连通性 / 延迟 / UDP 质量探测                    │
│  RegionFlags         矢量旗帜绘制（GDI+，50 个地区）                 │
└────────────────────────────┬────────────────────────────────────────┘
                             │ 序列化
┌────────────────────────────▼────────────────────────────────────────┐
│                          数据模型层                                  │
│  NodeInfo      单个节点（Type + Fields → mihomo YAML）               │
│  AccelItem     加速项（进程名 / 规则集 / 路由模式）                   │
│  RuleSetDef    规则集定义（id / behavior / file）                    │
│  AppConfig     全部持久化配置                                        │
│  AccelRecord   单节点累计时长与流量                                   │
│  TrafficStat   订阅维度累计流量                                      │
└─────────────────────────────────────────────────────────────────────┘
                             │
┌────────────────────────────▼────────────────────────────────────────┐
│                       外部依赖（随程序发布）                          │
│  kernel/mihomo.exe    Clash.Meta 内核（代理 + TUN）                  │
│  assets/geoip.metadb  GeoIP 库（GEOIP,CN 规则）                      │
│  rules/*.yaml         域名 / IP 规则集                               │
│  games.json           加速项目录（首次运行生成）                       │
└─────────────────────────────────────────────────────────────────────┘
```

## 模块依赖关系

箭头 = 「调用方 → 被调用方」。无循环依赖。

```
Program ──────────────► MainForm
                          │
   ┌──────────────────────┼──────────────────────────┐
   ▼                      ▼                          ▼
NodeProbe            ConfigGenerator            RulesCatalog ◄── AddGameForm
   │                      │                          │
   │                      │                          ▼
   ├──────────────► NodeParser ◄──────┐          NodeInfo
   │                      ▲           │              ▲
   │                      │           │              │
   │              SubscriptionParser   │        NodeLinkBuilder ◄── NodeEditForm
   │                                  │              │
   └──────────────► MihomoManager ────┴──────────────┘
                        │
                        ▼
                   ProcessGuard
```

| 模块 | 被谁调用 | 说明 |
|---|---|---|
| `NodeParser` | MainForm, NodeEditForm, NodeProbe, SubscriptionParser | 唯一的节点解析入口 |
| `NodeLinkBuilder` | MainForm, NodeEditForm | 与 NodeParser 构成往返 |
| `ConfigGenerator` | MainForm, NodeProbe | 探测时也生成"探测专用配置" |
| `NodeProbe` | MainForm, Program | Program 只用它的内核清理 |
| `MihomoManager` | MainForm | 内核唯一控制点 |
| `RulesCatalog` | MainForm, AddGameForm | |
| `RegionFlags` | MainForm | 只被列表渲染使用 |
| `ProcessGuard` | MihomoManager, NodeProbe | 底层保障，无业务逻辑 |

## 核心数据流

### 1. 节点从哪来

```
订阅 URL ──► SubscriptionParser.Parse ──┐
                                        ├──► NodeInfo[] ──► MainForm._nodes
分享链接 ──► NodeParser.Parse ──────────┤                      │
                                        │                      ▼
WG .conf ──► NodeParser.ParseWireGuardConf                   列表渲染
                                        │                 (RegionFlags 旗帜)
手动填写 ──► NodeEditForm ──► NodeLinkBuilder.Build ──► 存为链接
```

所有来源最终统一成 `NodeInfo`，`Fields` 字典的 key **直接对应 mihomo YAML 字段名**，
所以新增协议只需产出正确字段，不需要改配置生成器。

### 2. 加速怎么生效

```
勾选加速项 (AppConfig.SelectedItems)
        │
        ▼
ConfigGenerator.Generate(cfg, nodes, items, defaultNode)
        │  产出 mihomo-config.yaml
        ▼
MihomoManager.ReloadConfigAsync() ──► 内核热加载
        │
        ▼
MihomoManager.SelectNodeAsync(主组, 节点名) ──► 切换到目标节点
        │
        ▼
TUN 接管流量 ──► 按规则分流 ──► 游戏进程命中 → 走节点
```

### 3. 规则分流顺序（顺序即优先级）

```
1. 局域网/本机        IP-CIDR 127/10/172.16/192.168 → DIRECT
2. 域名规则集         RULE-SET,<domain>,加速组
3. 进程名规则         PROCESS-NAME,<exe>,加速组     ← 游戏主力
4. UDP 兜底           NETWORK,udp,加速组            ← 仅当加速项依赖 UDP
5. IP 规则集          RULE-SET,<ipcidr>,加速组
6. 国内直连           GEOIP,CN,DIRECT               ← 全局模式不加
7. 兜底               MATCH,<加速组 或 DIRECT>
```

**进程名规则必须排在 `GEOIP,CN` 之前**：否则游戏对局服务器 IP 一旦被判成 CN，
就会先命中直连，进程名规则永远轮不到 → 大厅能进、对局进不去。

## 关键设计决策

| 决策 | 原因 |
|---|---|
| TUN 用 `stack: system`，不用 gvisor | 实测 gvisor 栈下游戏 UDP 只有上行没有下行，对局进不去 |
| TUN `mtu: 1500` | 不写会走内核默认 9000，大 UDP 包超路径 MTU 被静默丢弃 |
| 进程名规则优先于 IP 规则 | 游戏服务器 IP 动态下发，静态 CIDR 必然过期 |
| `ProcessGuard` 用 Job Object | 父进程被强杀/崩溃时内核立即被系统回收，不依赖清理代码执行到 |
| 旗帜用矢量绘制而非 emoji | ListView 行高 23px 下 emoji 旗帜被插值成灰白，看不出国别 |
| 地区三级判定（emoji → 关键词 → 域名） | 机场命名五花八门，单一手段覆盖率不足 |
| `NodeInfo.Fields` 直接用 mihomo 字段名 | 新增协议零成本，不改配置生成器 |
| 累计流量存"累计值"而非"本次值" | 会话中反复覆盖会把历史流量抹掉（旧版 bug） |

## 线程模型

| 场景 | 线程 |
|---|---|
| 订阅拉取 | 后台 `Task`，结果回 UI 线程 |
| 节点探测 | 后台并发，逐节点回调 `onResult` |
| 流量统计 | 后台读 mihomo `/traffic` 流，`Interlocked` 累加，`BeginInvoke` 更新 UI |
| 内核日志 | 后台异步读 stdout |

UI 更新一律走 `BeginInvoke`；跨线程计数器用 `Interlocked`。

## 文件职责速查

| 文件 | 行数 | 职责 |
|---|---|---|
| `MainForm.cs` | 3633 | 主窗口全部交互（列表/加速/订阅/记录/测速） |
| `NodeParser.cs` | 1353 | 13 种协议链接解析 + WG .conf |
| `NodeProbe.cs` | 1272 | TCP/UDP/QUIC 探测，内核清理 |
| `Models.cs` | 619 | 数据模型 + 地区识别 |
| `SubscriptionParser.cs` | 555 | 订阅格式解析 |
| `RegionFlags.cs` | 459 | 50 个地区矢量旗帜 |
| `RulesCatalog.cs` | 315 | 加速项目录管理 |
| `ScrollableListView.cs` | 261 | 自定义 ListView |
| `NodeEditForm.cs` | 248 | 手动节点编辑 |
| `ConfigGenerator.cs` | 238 | mihomo 配置生成 |
| `AddGameForm.cs` | 217 | 添加自定义游戏 |
| `MihomoManager.cs` | 192 | 内核进程与 API |
| `NodeLinkBuilder.cs` | 174 | 节点 → 链接 |
| `Program.cs` | 147 | 入口：单实例 / 提权 / 兜底清理 |
| `ProcessGuard.cs` | 134 | Job Object 绑定 |
| `NodeListDialog.cs` | 68 | 节点放大窗口 |
