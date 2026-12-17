"""
core/rules.py — 加速项目录与规则管理

每个加速项 = 一组 rule-provider（规则集）。
勾选加速项 → 把它的规则集写进 mihomo 配置 → 只加速这些流量。
"""

import os
import yaml
from pathlib import Path

ROOT = Path(__file__).parent.parent
RULES_DIR = ROOT / "rules"

# ---------------------------------------------------------------------------
# 加速项目录
# ---------------------------------------------------------------------------
# behavior: ipcidr  |  classical（域名）
# source:  local（本地文件）  |  http（远程 URL，自动下载缓存）
#
# 每一项可以包含多个 ruleset（IP 层 + 域名层）

CC = {
    "PUBG": {
        "name": "绝地求生 PUBG",
        "icon": "🎯",
        "sets": [
            {"id": "pubg_ip", "behavior": "ipcidr", "source": "local", "file": "PUBG-INT.yaml"},
        ],
    },
    "APEX": {
        "name": "Apex 英雄",
        "icon": "🔫",
        "sets": [
            {"id": "apex_ip", "behavior": "ipcidr", "source": "local", "file": "Apex.yaml"},
        ],
    },
    "GOOGLE": {
        "name": "Google",
        "icon": "🔍",
        "sets": [
            {"id": "google", "behavior": "classical", "source": "local", "file": "google.yaml"},
        ],
    },
    "TELEGRAM": {
        "name": "Telegram",
        "icon": "✈️",
        "sets": [
            {"id": "telegram", "behavior": "classical", "source": "local", "file": "telegram.yaml"},
        ],
    },
    "YOUTUBE": {
        "name": "YouTube",
        "icon": "📺",
        "sets": [
            {"id": "youtube", "behavior": "classical", "source": "local", "file": "youtube.yaml"},
        ],
    },
    "DISCORD": {
        "name": "Discord",
        "icon": "💬",
        "sets": [
            {"id": "discord", "behavior": "classical", "source": "local", "file": "discord.yaml"},
        ],
    },
    "STEAM": {
        "name": "Steam",
        "icon": "🎮",
        "sets": [
            {"id": "steam", "behavior": "classical", "source": "local", "file": "steam.yaml"},
        ],
    },
}

# 默认勾选
DEFAULT_SELECTED = ["PUBG", "APEX", "GOOGLE", "TELEGRAM"]


def ensure_rules_dir():
    RULES_DIR.mkdir(parents=True, exist_ok=True)


def get_all_rulefiles():
    """返回本程序需要的所有规则集定义（去重）"""
    seen = {}
    for key, item in CC.items():
        for s in item["sets"]:
            seen[s["id"]] = s
    return list(seen.values())


def build_rule_providers(selected_ids):
    """
    根据勾选的加速项，生成 mihomo 的 rule-providers 配置片段。
    返回 (providers_dict, rule_lines)

    selected_ids: 加速项 ID 列表，如 ["PUBG", "GOOGLE"]
    """
    providers = {}
    rule_lines = []

    for key in selected_ids:
        item = CC.get(key)
        if not item:
            continue
        for s in item["sets"]:
            rid = s["id"]
            if rid in providers:
                continue  # 去重
            # 本地规则文件路径（mihomo 运行时相对于配置目录）
            path = f"./rules/{s['file']}"
            providers[rid] = {
                "type": "file",
                "behavior": s["behavior"],
                "path": path,
            }
            rule_lines.append(f"  - RULE-SET,{rid},\"🎯 加速节点\"")

    return providers, rule_lines


def check_rules_available():
    """检查本地规则文件是否齐全，返回缺失列表"""
    missing = []
    for s in get_all_rulefiles():
        if s["source"] == "local":
            if not (RULES_DIR / s["file"]).exists():
                missing.append(s["file"])
    return missing


def copy_seed_rules():
    """把项目根目录已有的 PUBG/Apex 规则拷到 rules/ 目录（首次运行）"""
    ensure_rules_dir()
    moved = []
    for src_name in ["PUBG-INT.yaml", "Apex.yaml"]:
        src = ROOT / src_name
        dst = RULES_DIR / src_name
        if src.exists() and not dst.exists():
            import shutil
            shutil.copy2(src, dst)
            moved.append(src_name)
    return moved


def count_rules(selected_ids):
    """统计勾选加速项覆盖的规则条数（用于 UI 显示）"""
    total = 0
    for key in selected_ids:
        item = CC.get(key, {})
        for s in item.get("sets", []):
            path = RULES_DIR / s["file"]
            if path.exists():
                try:
                    with open(path, encoding="utf-8") as f:
                        data = yaml.safe_load(f) or {}
                    total += len(data.get("payload", []))
                except Exception:
                    pass
    return total
