@echo off
chcp 65001 >nul
setlocal EnableDelayedExpansion
cd /d "%~dp0"

echo ==================================================
echo   Android Play 模拟器启动器 - 本地一键编译 EXE
echo ==================================================
echo.

set "GO_BIN="

:: 1. Check PATH
where go >nul 2>nul
if %errorlevel%==0 (
    set "GO_BIN=go"
)

:: 2. Check standard Go install path
if not defined GO_BIN (
    if exist "C:\Program Files\Go\bin\go.exe" (
        set "GO_BIN=C:\Program Files\Go\bin\go.exe"
    )
)

:: 3. Check local portable Go cache
if not defined GO_BIN (
    if exist "%~dp0.build-go\go\bin\go.exe" (
        set "GO_BIN=%~dp0.build-go\go\bin\go.exe"
    )
)

:: 4. Auto-download portable Go if not found
if not defined GO_BIN (
    echo [提示] 未检测到 Go 编译环境，正在自动下载便携版 Go 1.24（约 70MB，仅首次需要）...
    if not exist "%~dp0.build-go" mkdir "%~dp0.build-go"
    powershell -NoProfile -ExecutionPolicy Bypass -Command ^
        "$ProgressPreference='SilentlyContinue'; " ^
        "Invoke-WebRequest -Uri 'https://go.dev/dl/go1.24.3.windows-amd64.zip' -OutFile '%~dp0.build-go\go.zip'; " ^
        "Expand-Archive -Path '%~dp0.build-go\go.zip' -DestinationPath '%~dp0.build-go' -Force; " ^
        "Remove-Item '%~dp0.build-go\go.zip' -Force"
    if exist "%~dp0.build-go\go\bin\go.exe" (
        set "GO_BIN=%~dp0.build-go\go\bin\go.exe"
        echo [完成] 便携版 Go 已就绪！
    ) else (
        echo.
        echo [错误] 自动下载 Go 失败（可能是网络未连通 go.dev）。
        echo 你可以手动安装 Go 后再双击本脚本：https://go.dev/dl/
        pause
        exit /b 1
    )
)

echo [1/2] 正在编译 Windows 64 位单文件启动器...
set "GOOS=windows"
set "GOARCH=amd64"
set "CGO_ENABLED=0"

"%GO_BIN%" build -trimpath -ldflags="-H windowsgui -s -w" -o "%~dp0PlayEmulatorLauncher.exe" .
if %errorlevel% neq 0 (
    echo.
    echo [错误] 编译失败，请查看上面的错误信息。
    pause
    exit /b 1
)

echo [2/2] 编译成功！
echo.
echo 已生成文件：%~dp0PlayEmulatorLauncher.exe
echo 建议将该 EXE 放到 D 盘单独文件夹中双击运行。
echo.
pause
