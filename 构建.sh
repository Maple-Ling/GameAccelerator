#!/bin/bash
# 构建 + 自检（输出固定到 dist/，每次覆盖）
# 用法: ./构建.sh          构建并自检
#       ./构建.sh --no-test  只构建不自检
set -u
ROOT="$(cd "$(dirname "$0")" && pwd)"
OUT="$ROOT/dist"
EXE="$OUT/GameAccelerator.exe"
DO_TEST=1
[ "${1:-}" = "--no-test" ] && DO_TEST=0

echo "=== 1. 清理旧产物并发布到 dist/ ==="
rm -rf "$OUT"
dotnet publish "$ROOT/GameAccelerator/GameAccelerator.csproj" -c Release -r win-x64 -o "$OUT" -v q --nologo 2>&1 | grep -iE "error|个错误" | head -10
if [ ! -f "$EXE" ]; then echo "❌ 构建失败"; exit 1; fi
echo "✅ 构建完成"
ls -l "$OUT"

# 构建完成后清理中间产物，保持源码目录干净（bin/obj 每次都能重新生成）
cleanup_mid() {
    rm -rf "$ROOT/GameAccelerator/bin" "$ROOT/GameAccelerator/obj"
    echo "✅ 已清理 bin/obj 中间产物"
}

if [ "$DO_TEST" = "0" ]; then cleanup_mid; exit 0; fi

echo "=== 2. 启动自检（GA_NO_ELEVATE=1 → 不提权，能关掉）==="
GA_NO_ELEVATE=1 nohup "$EXE" > /tmp/ga_smoke.log 2>&1 &
sleep 8

if powershell -NoProfile -Command "Get-Process GameAccelerator -ErrorAction SilentlyContinue" 2>/dev/null | grep -q GameAccelerator; then
    echo "✅ 启动成功（games.json: $([ -f "$OUT/games.json" ] && echo 已生成 || echo 未生成)）"
else
    echo "❌ 启动失败"; head -20 /tmp/ga_smoke.log; exit 1
fi

echo "=== 3. 关闭自检进程 ==="
powershell -NoProfile -Command "Get-Process GameAccelerator -ErrorAction SilentlyContinue | ForEach-Object { \$_.CloseMainWindow() | Out-Null }; Start-Sleep -Seconds 2; Get-Process GameAccelerator -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue" 2>&1 | head -3
sleep 2

if tasklist //FI "IMAGENAME eq GameAccelerator.exe" 2>/dev/null | grep -q GameAccelerator; then
    echo "⚠️ 仍有残留，请手动关闭"
else
    echo "✅ 已关闭，无残留"
fi

cleanup_mid
