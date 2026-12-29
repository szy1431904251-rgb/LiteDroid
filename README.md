# Android Play 模拟器启动器（原生 Windows 11 WPF EXE）

一款面向普通用户的**纯原生 Windows 桌面程序**（`.NET 10 WPF`，单文件免安装 `.exe`）：**零浏览器、零 WebView、零本地 HTTP 端口、无套壳**，双击即开原生 Windows 11 Fluent / WinUI 3 风格界面，自动跟随系统浅色/深色主题。

底层直接调用 **Google 官方 QEMU 模拟器 + Google Play 官方未 Root 镜像**，适合日常应用测试、体验与游戏运行。

---

## 核心特性

* **纯原生单文件 EXE**：`v2.0.0` 起彻底告别浏览器套壳，自包含运行时，双击直接弹出原生窗口。
* **便携目录（不占 C 盘）**：所有下载的便携版 Java、Google 工具链和虚拟手机镜像均保存在 `.exe` 同级目录的 `AndroidEmulatorData\` 下——将 `.exe` 放在 D 盘或其他剩余空间充足的分区文件夹中运行即可。
* **内置 Google Play 商店**：默认下载未 Root 的官方 `google_apis_playstore`（Android 14 / 13）镜像，可登录 Google Play 商店下载与更新应用。
* **清晰度与帧率自由控**：
  * 分辨率一键切换 **1080P（高清）** / **720P（流畅）**，自由搭配 **竖屏** / **横屏**。
  * 帧率上限支持 **30 / 60 / 90 / 120 FPS**（写入 QEMU 参数并在开机后同步到安卓系统）。
  * 提供三档性能预设：**省电静音（4核/6G）**、**流畅游戏（6核/8G，默认）**、**性能拉满（8核/12G）**。
  * 显卡渲染模式支持 **硬件加速（推荐）**、**ANGLE 兼容模式** 与 **软件渲染（兜底）**。
* **本地 HTTP 代理 + 拖拽装 APK**：内置本机 HTTP 代理开关与连通性测试；支持直接把本地 `.apk` 文件拖进窗口，通过目标模拟器序列号（`adb -s emulator-<port>`）安全安装。
* **下载校验与供应链安全**：下载前需确认同意上游组件许可协议；JDK 与 `cmdline-tools` 解压前均执行哈希校验；断点续传通过 `If-Range` / `ETag` 防混包；安装 AEHD 驱动前进行路径与重解析点校验并需用户二次确认。

---

## 3 步上手教程

### 第 1 步：下载并校验启动器 `.exe`
1. 打开本仓库的 **Releases** 页面，下载最新版的 `PlayEmulatorLauncher.exe` 与 `SHA256SUMS.txt`。
2. 可选但推荐：在 PowerShell 中校验 SHA-256 是否与 `SHA256SUMS.txt` 一致：
   ```powershell
   Get-FileHash .\PlayEmulatorLauncher.exe -Algorithm SHA256
   Get-Content .\SHA256SUMS.txt
   ```
3. 在 **D 盘**（或其他剩余空间 > 25GB 的固态硬盘分区）新建一个英文文件夹，例如 `D:\PlayEmulator\`，把 `PlayEmulatorLauncher.exe` 放进去。
4. 双击运行（如果 Windows 弹出“已保护你的电脑”提示，在确认来源与哈希无误后点击 **「更多信息」→「仍要运行」**）。

### 第 2 步：配置代理并「一键安装环境」
1. 如当前网络环境无法直连 Google：点左侧 **「网络与代理」**，开启开关并填写本机 HTTP 代理地址（例如 `127.0.0.1:7890`），点 **「测试连通性」** 确认绿灯通过。
2. 回到 **「概览与启动」**，点击 **「一键安装环境」**，阅读并确认同意上游组件许可协议。
3. 程序会自动下载并校验便携版 OpenJDK 17、Google 官方工具链、模拟器引擎及 Android 14 (Google Play) 镜像（约 2GB），完成后状态会变成 **「准备就绪」**。

### 第 3 步：启动使用
* 点击 **「启动模拟器」**，等待进入安卓桌面后即可使用 **Google Play 商店** 或拖拽本地 `.apk` 安装应用。
* 修改 **1080P / 720P** 或 **帧率上限（30/60/90/120 FPS）** 后，回首页点一次 **「冷启动开机」** 立即生效。

---

## 常见问题

1. **提示“未检测到虚拟化加速驱动”怎么办？**
   * 如果电脑未开启 Windows 虚拟机平台 / Hyper-V：点左侧 **「维护与日志」→「安装驱动」**，确认路径无误并在系统 UAC 弹窗点击“是”，即可安装 Google AEHD 加速驱动（适用于 AMD 与 Intel 处理器）。
   * 同时请确认主板 BIOS 中的虚拟化选项（**AMD SVM** / **Intel VT-x**）已开启。
2. **个别应用出现画面花屏或闪退？**
   * 在 **「性能与画面」** 中把显卡渲染模式从「硬件加速」改为 **「兼容模式（ANGLE 防花屏）」**，然后点「冷启动开机」。
3. **两台电脑之间怎么迁移？**
   * 直接把整个 `D:\PlayEmulator\` 文件夹（含 `.exe` 和 `AndroidEmulatorData`）拷贝到另一台电脑的相同路径即可继续使用。

---

## 安全与许可

* **开源许可**：本项目采用 [MIT License](LICENSE) 发布。
* **第三方上游组件**：运行「一键安装环境」时，程序会直接从官方渠道下载 Eclipse Temurin OpenJDK 17（GPLv2 with Classpath Exception）与 Google Android SDK 组件（Android SDK License Agreement），并在下载前请求用户明确同意。
* **安全策略**：请参见 [SECURITY.md](SECURITY.md) 了解漏洞私密披露流程与安全边界。

---

## 本地编译与测试

克隆本仓库到 Windows 后，**直接双击根目录的 [`build.bat`](build.bat)** 即可编译生成单文件原生 `PlayEmulatorLauncher.exe`（若电脑未安装 .NET 10 SDK，脚本会尝试通过 `winget` 自动安装）。

手动运行测试与编译：

```powershell
dotnet test tests\PlayEmulatorLauncher.Tests\PlayEmulatorLauncher.Tests.csproj -c Release
dotnet publish PlayEmulatorLauncher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
```