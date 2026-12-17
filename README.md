# 无界游戏加速器

一款 Windows 平台的游戏网络加速器。只加速用户勾选的游戏与服务，不做全局代理。

> **项目仓库**：<https://github.com/Maple-Ling/GameAccelerator>（私有仓库）
> 后续同步 / 更新代码请推送至该仓库；本地目录 `D:/02_Projects/code/游戏加速器` 与远端 `origin` 对应。

## 它解决什么问题

常规代理工具按"域名/IP 规则"分流，对游戏无效——游戏对局走 UDP 直连游戏服务器 IP，
这些 IP 由厂商动态下发、静态规则必然过期。本项目改用**进程名匹配**作为主力分流手段：
命中进程名的流量走节点，其余直连。这样规则不会过期，也不会误伤其他程序。

## 主要能力

- **只加速选中项**：勾选游戏/服务后，仅这些进程的流量走节点
- **多协议节点**：Shadowsocks / VMess / VLESS / Trojan / Hysteria2 / TUIC / AnyTLS / Mieru / WireGuard / SSH / Snell / OpenVPN
- **订阅与手动节点**：支持 Clash YAML、base64、Xray 订阅；支持粘贴链接、手动填写、导入 WireGuard `.conf`
- **三类测速**：TCP 连通性、真连接延迟（按协议自适应 TCP/UDP）、游戏 UDP 质量（延迟/抖动/丢包）
- **加速记录**：按节点累计时长与流量，双击记录直接切换
- **地区识别**：旗帜 emoji → 国家/城市关键词 → 服务器域名，三级判定；旗帜用矢量绘制
- **TUN 全局接管**：基于 mihomo 内核，system 栈保证游戏 UDP 双向可用

## 快速开始

1. 运行 `dist\GameAccelerator.exe`（需要管理员权限，TUN 模式必需）
2. 在「节点」页添加订阅链接或手动节点，点【更新选中订阅】（右键订阅可选「更新此订阅」单独更新）
3. 在「加速」页勾选要加速的游戏/服务
4. 选中一个节点，点【开始加速】

## 环境要求

- Windows 10 / 11 x64
- .NET 8 桌面运行时
- 管理员权限（创建 TUN 网卡）

## 构建

```bash
./构建.sh              # 构建 + 自检
./构建.sh --no-test    # 只构建
```

产物输出到 `dist/`，每次覆盖。

## 目录

| 路径 | 说明 |
|---|---|
| `GameAccelerator/` | 源代码（C# / WinForms） |
| `rules/` | 域名与 IP 规则集，随程序发布 |
| `rules/legacy/` | 旧版规则存档，不随程序发布 |
| `core/`、`crawl_src/`、`tools/` | 游戏 IP 抓取与规则生成脚本 |
| `docs/` | 技术分析与方案文档 |
| `dist/` | 构建输出 |

## 更多

- 架构与模块说明见 [ARCHITECTURE.md](ARCHITECTURE.md)
- 项目仓库：<https://github.com/Maple-Ling/GameAccelerator>
