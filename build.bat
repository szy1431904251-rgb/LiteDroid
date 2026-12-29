@echo off
chcp 65001 >nul
setlocal EnableDelayedExpansion
cd /d "%~dp0"

echo ==================================================
echo   LiteDroid - 本地一键编译原生 EXE
echo   （.NET 10 WPF 原生桌面程序，无浏览器/无套壳）
echo ==================================================
echo.

set "DOTNET_BIN="

:: 1. Check PATH
where dotnet >nul 2>nul
if %errorlevel%==0 (
    set "DOTNET_BIN=dotnet"
)

:: 2. Check standard install path
if not defined DOTNET_BIN (
    if exist "C:\Program Files\dotnet\dotnet.exe" (
        set "DOTNET_BIN=C:\Program Files\dotnet\dotnet.exe"
    )
)

:: 3. Check if .NET 10 SDK is available
set "HAS_NET10=0"
if defined DOTNET_BIN (
    "%DOTNET_BIN%" --list-sdks 2>nul | findstr /B "10." >nul
    if !errorlevel!==0 set "HAS_NET10=1"
)

:: 4. Try auto-install .NET 10 SDK via winget if missing
if "!HAS_NET10!"=="0" (
    echo [提示] 未检测到 .NET 10 SDK，正在尝试通过 winget 自动安装...
    where winget >nul 2>nul
    if !errorlevel!==0 (
        winget install --id Microsoft.DotNet.SDK.10 -e --source winget --accept-package-agreements --accept-source-agreements
        if exist "C:\Program Files\dotnet\dotnet.exe" (
            set "DOTNET_BIN=C:\Program Files\dotnet\dotnet.exe"
            "!DOTNET_BIN!" --list-sdks 2>nul | findstr /B "10." >nul
            if !errorlevel!==0 set "HAS_NET10=1"
        )
    )
)

if "!HAS_NET10!"=="0" (
    echo.
    echo [错误] 未找到 .NET 10 SDK。
    echo 请先下载安装 Microsoft .NET 10 SDK（x64）：
    echo https://dotnet.microsoft.com/download/dotnet/10.0
    echo 安装完成后重新双击本脚本即可。
    pause
    exit /b 1
)

echo [1/2] 正在编译并打包单文件原生 Windows EXE（首次会下载运行时，约需 1-2 分钟）...
"%DOTNET_BIN%" publish "%~dp0LiteDroid.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%~dp0dist"
if %errorlevel% neq 0 (
    echo.
    echo [错误] 编译失败，请查看上面的错误信息。
    pause
    exit /b 1
)

echo [2/2] 正在复制 EXE 到仓库根目录...
copy /Y "%~dp0dist\LiteDroid.exe" "%~dp0LiteDroid.exe" >nul
if %errorlevel% neq 0 (
    echo [警告] 未能复制到根目录，请直接到 dist 文件夹取用 LiteDroid.exe
)

set "ISCC_BIN="
if exist "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" (
    set "ISCC_BIN=C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
) else (
    where ISCC.exe >nul 2>nul
    if %errorlevel%==0 set "ISCC_BIN=ISCC.exe"
)

if defined ISCC_BIN (
    echo.
    echo [额外] 检测到 Inno Setup，正在生成 Windows 安装包...
    "%ISCC_BIN%" "%~dp0installer\LiteDroid.iss"
    if %errorlevel%==0 (
        echo [完成] 已生成安装包：%~dp0dist\LiteDroid-Setup.exe
    ) else (
        echo [警告] 安装包生成失败，仍可直接使用单文件 EXE。
    )
)

echo.
echo [完成] 已生成原生 Windows 桌面单文件程序：
echo   %~dp0LiteDroid.exe
echo.
echo 建议将该 EXE 放到 D:\LiteDroid\ 等单独文件夹中双击运行（无需安装任何运行库，不占 C 盘）。
echo.
pause
