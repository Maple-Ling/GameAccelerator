#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
诊断游戏流量到底走没走节点。

原理：订阅 mihomo 的 /logs 流，抓取指定进程的连接归因日志。
mihomo 每条连接都会打一行：
    [UDP] 源地址(进程名) --> 目标地址 match 命中规则 using 组名[实际出口]

关键判断：
    using 🎯加速节点[节点名]   → 真的走了节点 ✅
    using 🎯加速节点[DIRECT]   → 规则命中了，但出口是直连 ❌（最常见的问题）
    match Match / GeoIP        → 规则没命中，直连 ❌

用法：
    python 诊断游戏链路.py                  # 默认监控游戏进程
    python 诊断游戏链路.py TslGame.exe      # 只监控指定进程
    python 诊断游戏链路.py --all            # 显示所有连接（调试用）
    python 诊断游戏链路.py --port 19090     # 手动指定 API 端口

先启动加速器并开始加速，再运行本脚本，然后进游戏打一局。
"""
import json, os, re, sys, urllib.request

API_PORT = 9097

def load_api_port():
    """从加速器配置读 API 端口"""
    global API_PORT
    p = os.path.join(os.environ.get('APPDATA', ''), 'GameAccelerator', 'config.json')
    try:
        with open(p, encoding='utf-8') as f:
            cfg = json.load(f)
        API_PORT = cfg.get('ApiPort') or cfg.get('apiPort') or API_PORT
    except Exception:
        pass

GAME_PROCS = ['tslgame.exe', 'tslgame_be.exe', 'beservice.exe', 'execpubg.exe',
              'r5apex.exe', 'r5apex_dx12.exe', 'easyanticheat.exe', 'easyanticheat_eos.exe',
              'league of legends.exe', 'leagueclient.exe', 'riotclientservices.exe']

# 组名可能含空格（"🎯 加速节点"），规则也可能没有括号（"Match"），
# 所以规则段和组名段都用非贪婪的 (.+?) 而不是 \S+?
LINE_RE = re.compile(r'\[(TCP|UDP)\]\s+(\S+?)\(([^)]*)\)\s+-->\s+(\S+)\s+match\s+(.+?)\s+using\s+(.+?)\[([^\]]*)\]')

def main():
    global API_PORT
    args = [a for a in sys.argv[1:]]
    show_all = '--all' in args
    # --port N 手动指定 API 端口（默认从加速器配置读）
    if '--port' in args:
        i = args.index('--port')
        if i + 1 < len(args):
            try:
                API_PORT = int(args[i + 1])
            except ValueError:
                pass
            args = args[:i] + args[i + 2:]
    procs = [a.lower() for a in args if not a.startswith('--')] or GAME_PROCS
    if API_PORT == 9097:      # 没手动指定才读配置
        load_api_port()

    url = f'http://127.0.0.1:{API_PORT}/logs?level=info'
    print(f'连接 {url}')
    print(f'监控进程: {", ".join(procs) if not show_all else "全部"}')
    print('=' * 78)
    print('提示：先在加速器里点【开始加速】，再进游戏打一局')
    print('      Ctrl+C 结束\n')

    stats = {'via_node': 0, 'direct': 0, 'udp_via_node': 0, 'udp_direct': 0}
    try:
        req = urllib.request.Request(url)
        with urllib.request.urlopen(req, timeout=None) as resp:
            for raw in resp:
                try:
                    obj = json.loads(raw.decode('utf-8', 'ignore'))
                except Exception:
                    continue
                payload = obj.get('payload') or ''
                m = LINE_RE.search(payload)
                if not m:
                    continue
                net, src, proc, dst, rule, group, exit_ = m.groups()
                proc_l = (proc or '').lower()
                if not show_all and proc_l and proc_l not in procs:
                    continue

                # 判断是否真的走了节点
                went_node = exit_.upper() not in ('DIRECT', 'REJECT')
                stats['via_node' if went_node else 'direct'] += 1
                if net == 'UDP':
                    stats['udp_via_node' if went_node else 'udp_direct'] += 1

                flag = '✅走节点' if went_node else '❌直连'
                rule_desc = rule
                print(f'[{net}] {flag}  {dst}')
                print(f'       进程={proc or "?"}  规则={rule_desc}  出口={group}[{exit_}]')

                if not went_node:
                    print('       ⚠ 这条没走节点！检查规则是否命中 / 组内是否选中了 DIRECT')

    except KeyboardInterrupt:
        pass
    except Exception as e:
        print(f'\n连接失败: {e}')
        print(f'请确认加速器正在加速中（API 端口 {API_PORT}）')
        return

    print('\n' + '=' * 78)
    print(f'汇总: 走节点 {stats["via_node"]} 条 / 直连 {stats["direct"]} 条')
    print(f'     其中 UDP: 走节点 {stats["udp_via_node"]} 条 / 直连 {stats["udp_direct"]} 条')
    if stats['udp_direct'] > 0:
        print('\n⚠ 有 UDP 走了直连 —— 这就是"看着加速中、对局进不去"的原因')
    elif stats['udp_via_node'] > 0:
        print('\n✅ UDP 都走了节点。若仍进不去对局，问题在节点/协议栈/MTU，不是规则')

if __name__ == '__main__':
    main()
