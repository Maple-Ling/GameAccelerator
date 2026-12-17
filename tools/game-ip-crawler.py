#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
game-ip-crawler.py — 精准游戏服务器 IP 抓取工具

相比 SSTAP_ip_crawl_tool 的改进：
  1. 默认输出 /32（原工具强制 /24，误伤严重）；可选相近 IP 合并成 CIDR
  2. 默认零配置：纯 psutil 直读 TCP+UDP，不碰防火墙（PUBG/Apex 的 UDP
     socket 都是 connect() 过的，psutil 能直接拿到远程 IP）
  3. 直接输出 mihomo rule-provider 格式，无需二次转换
  4. 防火墙日志作为可选增强（--firewall），需自己先开启
  5. 完整过滤内网 / 保留 / 组播地址

用法:
  python game-ip-crawler.py TslGame.exe -o PUBG.yaml
  python game-ip-crawler.py r5apex.exe -o Apex.yaml --collapse --prefix 24
  python game-ip-crawler.py TslGame.exe EasyAntiCheat.exe -o PUBG.yaml -v

运行要求:
  - pip install psutil
  - 建议管理员权限（非必需；管理员能读到更多进程的连接）
  - 防火墙不需要开启（除非用 --firewall 增强通道）

LICENSE: MIT
"""

import argparse
import ipaddress
import os
import platform
import re
import subprocess
import sys
import time
from datetime import datetime
from pathlib import Path

try:
    import psutil
except ImportError:
    print("[错误] 缺少 psutil，请先运行: pip install psutil")
    sys.exit(1)


# ---------------------------------------------------------------------------
# 配置
# ---------------------------------------------------------------------------

FIREWALL_LOG = os.path.join(
    os.environ.get("SystemRoot", r"C:\Windows"),
    "System32", "LogFiles", "Firewall", "pfirewall.log",
)

# 需要排除的网段（内网 / 组播 / 保留 /  loopback）
EXCLUDE_NETS = [
    ipaddress.ip_network(n) for n in (
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8",
        "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24",
        "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24",
        "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4", "255.255.255.255/32",
    )
]

IPV4_RE = re.compile(r"^(\d{1,3}(?:\.\d{1,3}){3})$")


def is_external(ip_str):
    """判断是否为有效的公网 IPv4 地址"""
    m = IPV4_RE.match(ip_str.strip())
    if not m:
        return False
    try:
        ip = ipaddress.ip_address(m.group(1))
    except ValueError:
        return False
    return ip.version == 4 and not any(ip in net for net in EXCLUDE_NETS)


def is_admin():
    if platform.system() != "Windows":
        return True  # 非 Windows 不检查
    try:
        import ctypes
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def find_pids(proc_names):
    """按进程名查找 PID，返回 {进程名: [pid, ...]}"""
    result = {name: [] for name in proc_names}
    for proc in psutil.process_iter(["pid", "name"]):
        try:
            name = proc.info["name"]
            if name in result:
                result[name].append(proc.info["pid"])
        except (psutil.NoSuchProcess, psutil.AccessDenied):
            pass
    return result


def scan_active_processes(min_conns=1):
    """
    扫描当前有公网连接的所有进程，按连接数排序。
    返回 {"rows": [(进程名, PID数, IP数, 示例IP), ...], "ip_map": {进程名: set(全部IP)}}

    ip_map 很关键：扫描阶段发现的 IP 会被缓存，勾选后预填进结果，
    避免"只在启动瞬间出现、勾选时已断开"的连接被漏掉。
    """
    stats = {}  # name -> {"pids":set, "ips":set}
    try:
        conns = psutil.net_connections(kind="all")
    except (psutil.AccessDenied, OSError):
        conns = []

    for conn in conns:
        if not conn.raddr or not conn.pid:
            continue
        ip = conn.raddr.ip
        if ":" in ip or not is_external(ip):
            continue
        try:
            name = psutil.Process(conn.pid).name()
        except (psutil.NoSuchProcess, psutil.AccessDenied):
            name = f"PID:{conn.pid}"
        s = stats.setdefault(name, {"pids": set(), "ips": set()})
        s["pids"].add(conn.pid)
        s["ips"].add(ip)

    ip_map = {name: set(s["ips"]) for name, s in stats.items()}
    rows = [
        (name, len(s["pids"]), len(s["ips"]), sorted(s["ips"])[:2])
        for name, s in stats.items()
        if len(s["ips"]) >= min_conns
    ]
    rows.sort(key=lambda x: -x[2])
    return {"rows": rows, "ip_map": ip_map}


def select_processes_interactive():
    """
    交互扫描 + 勾选，返回 (选中的进程名列表, 扫描阶段缓存的 IP 集合)。
    扫不到会循环等待游戏启动。
    """
    print("\n[*] 扫描当前有公网连接的进程...")
    scan = scan_active_processes()
    rows, ip_map = scan["rows"], scan["ip_map"]

    # 关键改进：扫不到不退出，循环等待用户启动游戏
    wait_count = 0
    while not rows:
        wait_count += 1
        if wait_count == 1:
            print("[!] 当前没有公网连接。")
            print("    请现在: ① 启动游戏到登录界面  ② 开启全局代理")
            print("    脚本会每 3 秒自动重扫，发现后列出清单供勾选...\n")
        time.sleep(3)
        scan = scan_active_processes()
        rows, ip_map = scan["rows"], scan["ip_map"]

    # 缓存所有扫描到的 IP（按进程名），勾选后只取对应进程的
    pre_scan_ips = dict(ip_map)

    print("\n" + "=" * 72)
    print(f"  {'序号':<5} {'进程名':<36} {'实例':<5} {'公网IP数':<8} 示例")
    print("-" * 72)
    for i, (name, npids, nips, samples) in enumerate(rows, 1):
        sample_str = ", ".join(samples[:2])
        print(f"  {i:<5} {name:<36} {npids:<5} {nips:<8} {sample_str}")
    print("=" * 72)
    print("提示: 游戏主进程通常 IP 数最多（几十~几千）；反作弊/启动器 IP 少。\n")

    while True:
        raw = input("输入序号选择（空格分隔，如: 1 3 5；输入 all 全选，r 重新扫描，q 退出）: ").strip()
        if raw.lower() == "q":
            return [], {}
        if raw.lower() == "r":
            return select_processes_interactive()
        if raw.lower() == "all":
            selected = [r[0] for r in rows]
            break
        try:
            idxs = [int(x) for x in raw.split()]
            selected = [rows[i - 1][0] for i in idxs if 1 <= i <= len(rows)]
            if selected:
                break
            print("[!] 无效序号，请重新输入")
        except ValueError:
            print("[!] 输入格式错误，请重新输入")

    print(f"\n[✓] 已选择: {', '.join(selected)}")
    # 二次确认：显示每个选中进程的 PID 数
    pid_map = find_pids(selected)
    for name, pids in pid_map.items():
        print(f"    {name}: {len(pids)} 个实例 (PID {pids[:5]})")
    confirm = input("确认使用这些进程？(Y/n): ").strip().lower()
    if confirm == "n":
        return select_processes_interactive()

    # 汇总选中进程的扫描期 IP
    cached = set()
    for name in selected:
        cached |= pre_scan_ips.get(name, set())
    print(f"[✓] 已缓存扫描阶段发现的 {len(cached)} 个 IP（含启动瞬间连接，不会漏掉）")
    return selected, cached


def get_local_ports(pids):
    """获取目标进程占用的本地 UDP 端口（用于关联防火墙日志）"""
    ports = set()
    for conn in psutil.net_connections(kind="udp"):
        if conn.pid in pids and conn.laddr:
            ports.add(str(conn.laddr.port))
    return ports


# ---------------------------------------------------------------------------
# 通道 1：psutil 直读（TCP + 已 connect 的 UDP）
# ---------------------------------------------------------------------------

def crawl_psutil(pid_map, found, seen, verbose):
    """从 psutil.net_connections 提取远程 IP"""
    target_pids = {pid for pids in pid_map.values() for pid in pids}
    new_count = 0

    for conn in psutil.net_connections(kind="all"):
        if conn.pid not in target_pids:
            continue
        if not conn.raddr:
            continue
        ip = conn.raddr.ip
        if ":" in ip or not is_external(ip):  # 跳过 IPv6 / 内网
            continue
        if ip in seen:
            continue
        seen.add(ip)
        proto = "TCP" if conn.type == psutil.SOCK_STREAM else "UDP"
        proc_name = next((n for n, ps in pid_map.items() if conn.pid in ps), "?")
        found.append((ip, proto, proc_name))
        new_count += 1
        if verbose:
            print(f"  [+] {ip:<18} {proto:<4} {proc_name}")

    return new_count


# ---------------------------------------------------------------------------
# 通道 2：Windows 防火墙日志（补齐未 connect 的 UDP）
# ---------------------------------------------------------------------------

def setup_firewall_log():
    """开启防火墙日志（现代 advfirewall 命令），返回是否成功"""
    if platform.system() != "Windows":
        return False
    cmds = [
        ["netsh", "advfirewall", "set", "allprofiles", "logging",
         "filename", FIREWALL_LOG],
        ["netsh", "advfirewall", "set", "allprofiles", "logging",
         "maxfilesize", "1024"],
        ["netsh", "advfirewall", "set", "allprofiles", "logging",
         "droppedconnections", "enable"],
        ["netsh", "advfirewall", "set", "allprofiles", "logging",
         "allowedconnections", "enable"],
    ]
    ok = True
    for cmd in cmds:
        ret = subprocess.run(cmd, capture_output=True, text=True)
        if ret.returncode != 0:
            ok = False
    return ok and os.path.exists(FIREWALL_LOG)


def parse_firewall_log(local_ports, found, seen, verbose):
    """
    解析 Windows 防火墙日志。

    日志字段顺序: date time action protocol src-ip dst-ip src-port dst-port ...
      - 出站: dst-ip=远程, src-port=本地端口
      - 入站: src-ip=远程, dst-port=本地端口
    """
    if not os.path.exists(FIREWALL_LOG):
        return 0

    new_count = 0
    try:
        with open(FIREWALL_LOG, "r", encoding="utf-8", errors="ignore") as f:
            for line in f:
                if "UDP" not in line:
                    continue
                parts = line.split()
                if len(parts) < 8:
                    continue
                src_ip, dst_ip = parts[4], parts[5]
                src_port, dst_port = parts[6], parts[7]

                remote_ip = None
                if is_external(dst_ip) and src_port in local_ports:
                    remote_ip = dst_ip          # 出站
                elif is_external(src_ip) and dst_port in local_ports:
                    remote_ip = src_ip          # 入站

                if remote_ip and remote_ip not in seen:
                    seen.add(remote_ip)
                    found.append((remote_ip, "UDP-LOG", "firewall"))
                    new_count += 1
                    if verbose:
                        print(f"  [+] {remote_ip:<18} UDP-LOG")
    except PermissionError:
        pass  # 日志文件被占用，下一轮再试
    return new_count


# ---------------------------------------------------------------------------
# CIDR 合并
# ---------------------------------------------------------------------------

def collapse_ips(ips, target_prefix):
    """把相邻 /32 合并成更大的 CIDR，减少规则条数（注意：会扩大范围）"""
    nets = [ipaddress.ip_network((ip, 32)) for ip in ips]
    # 从 /32 逐级向上合并
    for prefix in range(32, target_prefix - 1, -1):
        nets = list(ipaddress.collapse_addresses(nets))
        if prefix == target_prefix:
            break
        # 只合并能整数对齐的段
        merged = []
        for net in nets:
            if net.prefixlen < target_prefix:
                merged.append(net)
            else:
                merged.append(net)
        nets = merged
    return sorted(set(nets))


# ---------------------------------------------------------------------------
# 输出 mihomo 规则
# ---------------------------------------------------------------------------

def write_mihomo_yaml(found, output, proc_names, collapse, prefix):
    """输出 mihomo rule-provider (ipcidr) 格式，注释里带进程归属统计"""
    ips = sorted({ip for ip, _, _ in found})
    if collapse:
        entries = [str(n) for n in collapse_ips(ips, prefix)]
    else:
        entries = [f"{ip}/32" for ip in ips]

    # 按进程统计（方便你判断哪些进程贡献了 IP，是否选错）
    proc_stats = {}
    for ip, proto, proc in found:
        proc_stats.setdefault(proc, {"ips": set(), "tcp": 0, "udp": 0})
        proc_stats[proc]["ips"].add(ip)
        if proto == "TCP":
            proc_stats[proc]["tcp"] += 1
        else:
            proc_stats[proc]["udp"] += 1

    now = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    with open(output, "w", encoding="utf-8") as f:
        f.write(f"# Game IP rules — generated by game-ip-crawler.py\n")
        f.write(f"# Process: {', '.join(proc_names)}\n")
        f.write(f"# Generated: {now}\n")
        f.write(f"# Total: {len(entries)} entries ({len(ips)} unique IPs)\n")
        f.write("# Per-process breakdown:\n")
        for proc, st in sorted(proc_stats.items(), key=lambda x: -len(x[1]["ips"])):
            f.write(f"#   {proc}: {len(st['ips'])} IPs (TCP {st['tcp']} / UDP {st['udp']})\n")
        f.write("payload:\n")
        for entry in entries:
            f.write(f"  - '{entry}'\n")

    return len(entries)


# ---------------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------------

def main():
    parser = argparse.ArgumentParser(
        description="精准抓取游戏服务器 IP，直接输出 mihomo 规则",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="""
示例:
  python game-ip-crawler.py TslGame.exe -o PUBG.yaml
  python game-ip-crawler.py r5apex.exe -o Apex.yaml --collapse --prefix 24
  python game-ip-crawler.py TslGame.exe EasyAntiCheat.exe -o PUBG.yaml -v
  python game-ip-crawler.py -o PUBG.yaml        ← 自动扫描 + 交互勾选（推荐）
  (默认不碰防火墙，直接 psutil 抓 TCP+UDP)
        """,
    )
    parser.add_argument("processes", nargs="*", help="游戏进程名（留空则自动扫描并交互勾选）")
    parser.add_argument("-o", "--output", default="game-ips.yaml", help="输出 YAML 文件")
    parser.add_argument("--firewall", action="store_true", help="启用防火墙日志增强通道（需自行开启防火墙）")
    parser.add_argument("--collapse", action="store_true", help="合并相近 IP 为 CIDR（会扩大范围）")
    parser.add_argument("--prefix", type=int, default=24, help="合并目标前缀，默认 24")
    parser.add_argument("-v", "--verbose", action="store_true", help="实时打印发现的 IP")
    parser.add_argument("-t", "--timeout", type=int, default=0, help="自动停止秒数，0=手动 Ctrl+C")
    args = parser.parse_args()

    print("=" * 60)
    print("game-ip-crawler — 精准游戏 IP 抓取")
    print("=" * 60)

    if platform.system() == "Windows" and not is_admin():
        print("[提示] 非管理员权限，部分进程连接可能读不到；建议右键管理员运行")

    # 选择进程：没传参数就自动扫描 + 交互勾选
    proc_names = args.processes
    pre_cached_ips = set()
    if not proc_names:
        proc_names, pre_cached_ips = select_processes_interactive()
        if not proc_names:
            print("[退出] 未选择进程")
            sys.exit(0)
    else:
        print(f"[*] 指定进程: {', '.join(proc_names)}")
        print("    [提示] 不确定进程名？去掉进程参数运行，可自动扫描勾选\n")

    # 检查进程
    pid_map = find_pids(proc_names)
    total = sum(len(v) for v in pid_map.values())
    if total == 0:
        print(f"[警告] 未找到进程: {', '.join(proc_names)}")
        print("请先启动游戏，或去掉进程参数用自动扫描")
    else:
        for name, pids in pid_map.items():
            print(f"  找到 {name}: PID {pids}")

    # 防火墙日志（默认关闭，不碰用户系统设置）
    firewall_on = False
    if args.firewall and platform.system() == "Windows":
        firewall_on = setup_firewall_log()
        print(f"  防火墙日志增强: {'已开启' if firewall_on else '不可用（仅用 psutil 通道）'}")
        if not firewall_on:
            print("  提示: 需自行开启 Windows 防火墙后重试，或去掉 --firewall 参数")

    print("\n[*] 开始抓取。现在请进入游戏【对战/大厅】多玩几分钟，")
    print("    让游戏连接各地服务器；抓够后按 Ctrl+C 停止并保存。\n")

    found = []
    seen = set()
    # 预填扫描阶段缓存的 IP（ proto 标记为 SCAN，表示来自启动期快照）
    for ip in sorted(pre_cached_ips):
        seen.add(ip)
        found.append((ip, "SCAN", "prescan"))
    if pre_cached_ips:
        print(f"[*] 已从启动期快照载入 {len(pre_cached_ips)} 个 IP\n")

    start = time.time()
    last_save = 0

    try:
        while True:
            # 刷新 PID（游戏可能重启）
            pid_map = find_pids(proc_names)
            all_pids = {pid for pids in pid_map.values() for pid in pids}

            n1 = crawl_psutil(pid_map, found, seen, args.verbose)

            n2 = 0
            if firewall_on and all_pids:
                local_ports = get_local_ports(all_pids)
                n2 = parse_firewall_log(local_ports, found, seen, args.verbose)

            # 每发现新 IP 或每 30 秒自动保存一次（防止意外退出丢失）
            if (n1 + n2 > 0) or (time.time() - last_save > 30):
                if found:
                    write_mihomo_yaml(found, args.output, proc_names,
                                      args.collapse, args.prefix)
                    last_save = time.time()

            if args.timeout and time.time() - start >= args.timeout:
                print(f"\n[*] 达到设定时间 {args.timeout}s，停止")
                break

            time.sleep(1)

    except KeyboardInterrupt:
        print("\n[*] 用户中断，正在保存...")

    if not found:
        print("[!] 未抓到任何 IP。检查: 进程名 / 管理员权限 / 是否开了全局 / 是否进了游戏")
        sys.exit(1)

    count = write_mihomo_yaml(found, args.output, proc_names,
                              args.collapse, args.prefix)
    tcp_n = sum(1 for _, p, _ in found if p == "TCP")
    udp_n = sum(1 for _, p, _ in found if p.startswith("UDP"))
    scan_n = sum(1 for _, p, _ in found if p == "SCAN")

    print(f"\n[完成] 共 {len(found)} 条记录 (TCP {tcp_n} / UDP {udp_n} / 启动快照 {scan_n})")
    print(f"[完成] 输出 {count} 条规则 → {args.output}")
    print("\n在 mihomo 配置中引用:")
    print("  rule-providers:")
    print("    game_ip:")
    print("      type: file")
    print("      behavior: ipcidr")
    print(f"      path: ./ruleset/{os.path.basename(args.output)}")
    print("  rules:")
    print('    - RULE-SET,game_ip,"🎯 游戏节点"')


if __name__ == "__main__":
    main()
