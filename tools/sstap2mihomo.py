#!/usr/bin/env python3
"""
把 SSTap .rules 文件转换成 mihomo / Clash.Meta 的 rule-provider (ipcidr) YAML。

用法:
  python3 sstap2mihomo.py Apex.rules Apex.yaml
  python3 sstap2mihomo.py PUBG-INT.rules PUBG-INT.yaml

然后把生成的 YAML 放到配置指定目录，在 mihomo 配置里加:

rule-providers:
  apex:
    type: file
    behavior: ipcidr
    path: ./ruleset/Apex.yaml

rules:
  - RULE-SET,apex,"🎯 游戏节点"
"""

import sys
import re
import ipaddress
from pathlib import Path

CIDR_RE = re.compile(r"(\d{1,3}(?:\.\d{1,3}){3}/\d{1,2})")


def convert(src: str, dst: str) -> None:
    nets = set()
    skipped = 0

    with open(src, encoding="utf-8", errors="ignore") as f:
        for line in f:
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            cidr = line.split("#")[0].strip()
            m = CIDR_RE.search(cidr)
            if not m:
                skipped += 1
                continue
            try:
                nets.add(ipaddress.ip_network(m.group(1), strict=False))
            except ValueError:
                skipped += 1

    nets = sorted(nets)

    with open(dst, "w", encoding="utf-8") as f:
        f.write(f"# 从 {Path(src).name} 转换，共 {len(nets)} 条 CIDR\n")
        f.write("# 来源: FQrabbit/SSTap-Rule\n")
        f.write("payload:\n")
        for n in nets:
            f.write(f"  - {n}\n")

    print(f"OK: {src} -> {dst}  |  {len(nets)} 条 CIDR  |  跳过 {skipped} 行")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        print(__doc__)
        sys.exit(1)
    convert(sys.argv[1], sys.argv[2])
