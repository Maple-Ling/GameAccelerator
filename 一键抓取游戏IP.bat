@echo off
chcp 65001 >nul
title 游戏 IP 抓取工具 - game-ip-crawler

echo ============================================
echo   游戏 IP 抓取工具（精准版 / 不碰防火墙）
echo ============================================
echo.

cd /d "%~dp0"

REM 检查 Python
where python >nul 2>nul
if errorlevel 1 (
    echo [错误] 未找到 Python，请先安装: https://www.python.org/downloads/
    echo 安装时务必勾选 "Add Python to PATH"
    pause
    exit /b 1
)

REM 检查 psutil
python -c "import psutil" >nul 2>nul
if errorlevel 1 (
    echo [提示] 首次运行需要安装依赖 psutil，正在安装...
    python -m pip install psutil
    if errorlevel 1 (
        echo [错误] 安装失败，请手动运行: pip install psutil
        pause
        exit /b 1
    )
)

echo.
echo 常见游戏进程名（手动模式才需要）:
echo   PUBG       : TslGame.exe
echo   Apex       : r5apex.exe
echo   CS2        : cs2.exe
echo   Overwatch2 : Overwatch.exe
echo   Valorant   : VALORANT-Win64-Shipping.exe
echo.
echo 模式选择:
echo   1 = 自动扫描进程并勾选（推荐，不怕选错）
echo   2 = 手动输入进程名
set /p MODE="请输入 1 或 2（默认 1）: "

if "%MODE%"=="2" goto MANUAL

REM ---------- 自动扫描模式 ----------
set /p NAME="请输入输出文件名（不含扩展名，如 PUBG）: "
if "%NAME%"=="" set NAME=game-ips
echo.
echo ============================================
echo 输出文件: %NAME%.yaml
echo.
echo 【正确顺序】
echo   1. 先启动游戏到登录界面/大厅（不要急着进对战）
echo   2. 开启全局代理
echo   3. 按任意键 → 脚本扫描并列出进程 → 按序号勾选
echo   4. 勾选后脚本开始抓取，这时你再进对战多玩几分钟
echo   5. 抓够了按 Ctrl+C 保存
echo.
echo 如果此时还没启动游戏也没关系：脚本会每3秒自动重扫，
echo 等你启动游戏后自动列出清单。
echo 技巧: 游戏主进程 IP 数最多（几十~几千），反作弊/启动器 IP 少。
echo ============================================
pause
python tools\game-ip-crawler.py -o %NAME%.yaml -v
goto DONE

:MANUAL
REM ---------- 手动输入模式 ----------
set /p PROC="请输入游戏进程名（多个用英文逗号分隔）: "
set /p NAME="请输入输出文件名（不含扩展名，如 PUBG）: "
if "%PROC%"=="" (
    echo [错误] 进程名不能为空
    pause
    exit /b 1
)
if "%NAME%"=="" set NAME=game-ips
set PROC=%PROC:,= %
echo.
echo ============================================
echo 准备抓取: %PROC%
echo 输出文件: %NAME%.yaml
echo.
echo 请现在:
echo   1. 开启全局代理
echo   2. 启动游戏，进入对战多玩几分钟
echo   3. 抓够了按 Ctrl+C 停止并保存
echo ============================================
echo.
python tools\game-ip-crawler.py %PROC% -o %NAME%.yaml -v

:DONE
echo.
echo 完成！规则文件: %~dp0%NAME%.yaml
echo 打开看文件顶部的 # Per-process breakdown，
echo 能看出各进程贡献了多少 IP，判断是否选对。
echo.
pause
