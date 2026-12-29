# Android Play 模拟器启动器（原生 Windows 11 WPF EXE）

一款面向**电脑小白**的**纯原生 Windows 桌面程序**（`.NET 10 WPF`，单文件免安装 `.exe`）：**零浏览器、零 WebView、零本地 HTTP 端口、无套壳**，双击即开原生 Windows 11 Fluent / WinUI 3 风格界面，自动跟随系统浅色/深色主题。

底层直接调用 **Google 官方 QEMU 模拟器 + Google Play 官方未 Root 镜像**，适合运行 **ChatGPT 等需要 Google Play 验证的软件** 以及 **流畅玩手游**。已针对 **AMD 5900X + RX 7800 XT (32GB)** 与 **AMD Ryzen AI Max 392+ (32GB)** 预设优化。

---

## 核心特性

* **纯原生单文件 EXE**：`v2.0.0` 起彻底告别浏览器套壳，自包含运行时，双击直接弹出原生窗口，不会再出现 `127.0.0.1 拒绝连接` 等网络报错。
* **完全不占 C 盘**：所有下载的便携版 Java、Google 工具链和虚拟手机镜像均保存在 `.exe` 同级目录的 `AndroidEmulatorData\` 下——**把 `.exe` 放在 D 盘空文件夹运行即可**。
* **内置 Google Play 商店**：默认下载未 Root 的官方 `google_apis_playstore`（Android 14 / 13）镜像，可直接登录 Play 商店下载与更新软件。
* **清晰度与帧率自由控**：
  * 分辨率一键切换 **1080P（高清）** / **720P（流畅）**，自由搭配 **竖屏** / **横屏**。
  * 帧率上限支持 **30 / 60 / 90 / 120 FPS**（写入 QEMU 参数并在开机后同步到安卓系统）。
  * 针对 32GB 内存预设三档性能：**省电静音（4核/6G）**、**流畅游戏（6核/8G，默认）**、**性能拉满（8核/12G）**。
  * 针对 AMD 显卡支持 **硬件加速（推荐）** 与 **ANGLE 兼容模式（防个别游戏花屏）** 一键切换。
* **一键代理 + 原生拖拽装 APK**：内置本机 HTTP 代理开关与连通性测试；支持直接把本地 `.apk` 文件拖进窗口一键通过 ADB 安装。

---

## 小白 3 步上手教程

### 第 1 步：下载启动器 `.exe`
1. 打开本仓库的 **Releases** 页面下载最新版的 `PlayEmulatorLauncher.exe`。
2. 在 **D 盘**（或其他剩余空间 > 25GB 的固态硬盘分区）新建一个英文文件夹，例如 `D:\PlayEmulator\`，把 `PlayEmulatorLauncher.exe` 放进去。
3. 双击运行（如果 Windows 弹出“已保护你的电脑”蓝色提示，点击 **「更多信息」→「仍要运行」** 即可）。

### 第 2 步：配置代理并「一键安装环境」
1. 如需代理访问 Google：点左侧 **「网络与代理」**，开启开关并选择常用端口（如 Clash `127.0.0.1:7890`），点 **「测试连通性」** 确认绿灯通过。
2. 回到 **「概览与启动」**，点击 **「一键安装环境」**。
3. 程序会自动下载便携版 Java 17、Google 官方引擎和 Android 14 (Google Play) 镜像（约 2GB），完成后状态会变成 **「准备就绪」**。

### 第 3 步：启动使用
* 点击 **「启动模拟器」**，等待进入安卓桌面后即可登录 **Google Play 商店** 下载 ChatGPT 或游戏。
* 修改 **1080P / 720P** 或 **帧率上限（30/60/90/120 FPS）** 后，回首页点一次 **「冷启动开机」** 立即生效。

---

## 常见问题（AMD 平台小贴士）

1. **提示“未检测到虚拟化加速驱动”怎么办？**
   * 如果电脑没开 WSL2 / Hyper-V：点左侧 **「维护与日志」→「安装 Google AEHD 加速驱动」**（在系统弹窗点“是”），即可开启 AMD 满血虚拟化加速。
   * 同时请确认主板 BIOS 中的 **AMD SVM Mode**（虚拟化）已开启。
2. **个别游戏出现画面花屏或闪退？**
   * 在 **「性能与画面」** 中把显卡渲染模式从「硬件加速」改为 **「兼容模式（ANGLE 防花屏）」**，然后点「冷启动开机」。
3. **两台电脑之间怎么迁移？**
   * 直接把整个 `D:\PlayEmulator\` 文件夹（含 `.exe` 和 `AndroidEmulatorData`）拷贝到另一台电脑的相同路径即可继续使用。

---

## 本地一键编译（克隆仓库后直接运行）

克隆本仓库到 Windows 后，**直接双击根目录的 [`build.bat`](build.bat)** 即可自动编译生成单文件原生 `PlayEmulatorLauncher.exe`（若电脑未安装 .NET 10 SDK，脚本会尝试通过 `winget` 自动安装）。

手动命令行编译：

```powershell
dotnet publish PlayEmulatorLauncher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
```