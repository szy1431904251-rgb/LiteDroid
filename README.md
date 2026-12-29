# LiteDroid — 原生 Windows 11 轻量便携安卓模拟器启动器

一款面向普通用户的**纯原生 Windows 桌面程序**（`.NET 10 WPF`，单文件免安装 `LiteDroid.exe`）：**零浏览器、零 WebView、零本地 HTTP 端口、无套壳**，双击即开原生 Windows 11 Fluent / WinUI 3 风格界面，自动跟随系统浅色/深色主题。

底层直接调用 **Google 官方 QEMU 模拟器 + Google Play 官方未 Root 镜像**，适合日常应用测试、体验与游戏运行。

---

## 核心特性

* **纯原生单文件 EXE**：`v2.0.0` 起彻底告别浏览器套壳，自包含运行时，双击直接弹出原生窗口。
* **便携目录（不占 C 盘）**：所有下载的便携版 Java、Google 工具链和虚拟手机镜像均保存在 `.exe` 同级目录的 `LiteDroidData\` 下——将 `LiteDroid.exe` 放在 D 盘或其他剩余空间充足的分区文件夹中运行即可（如果同级目录已存在旧版 `AndroidEmulatorData\`，会自动复用，无需重新下载）。
* **内置 Google Play 商店**：默认下载未 Root 的官方 `google_apis_playstore`（Android 14 / 13）镜像，可登录 Google Play 商店下载与更新应用。
* **清晰度与帧率自由控**：
  * 分辨率一键切换 **1080P（高清）** / **720P（流畅）**，自由搭配 **竖屏** / **横屏**。
  * 帧率上限支持 **30 / 60 / 90 / 120 FPS**（写入 QEMU 参数并在开机后同步到安卓系统）。
  * 提供三档性能预设：**省电静音（4核/6G）**、**流畅游戏（6核/8G，默认）**、**性能拉满（8核/12G）**。
  * 显卡渲染模式支持 **硬件加速（推荐）**、**ANGLE 兼容模式** 与 **软件渲染（兜底）**。
* **本地 HTTP 代理 + 拖拽装 APK**：支持跟随主机代理、手动代理和直连测试；支持直接把本地 `.apk` 文件拖进窗口，通过目标模拟器序列号（`adb -s emulator-<port>`）安全安装。
* **下载校验与供应链安全**：下载前需确认同意上游组件许可协议；JDK 与 `cmdline-tools` 解压前均执行哈希校验；断点续传通过 `If-Range` / `ETag` 防混包；安装 AEHD 驱动前进行路径与重解析点校验并需用户二次确认。

---

## 3 步上手教程

### 第 1 步：下载并安装 `LiteDroid`
1. 打开本仓库的 **Releases** 页面，按需下载并校验 `SHA256SUMS.txt`：
   * **`LiteDroid-Setup.exe`（推荐安装包）**：标准 Windows 安装向导，免管理员权限，可在向导中自由选择安装位置（建议点「Browse...」选 `D:\LiteDroid`），自动创建桌面与开始菜单快捷方式，并支持在系统设置中一键卸载。
   * **`LiteDroid.exe`（免安装绿色版）**：放到 D 盘新建英文文件夹（如 `D:\LiteDroid\`）直接双击运行。
2. 可选但推荐：在 PowerShell 中校验 SHA-256 是否与 `SHA256SUMS.txt` 一致：
   ```powershell
   Get-FileHash .\LiteDroid-Setup.exe -Algorithm SHA256
   Get-FileHash .\LiteDroid.exe -Algorithm SHA256
   Get-Content .\SHA256SUMS.txt
   ```
3. 运行安装包或直接双击 `LiteDroid.exe`（如果 Windows 弹出“已保护你的电脑”提示，在确认来源与哈希无误后点击 **「更多信息」→「仍要运行」**）。

### 第 2 步：配置代理并「一键安装环境」
1. 在首页或 **「网络与代理」** 选择网络模式，组件下载和模拟器共用该设置。可点 **「测试连通性」** 检查当前路径。
   * **关闭** 使用主机默认路由，并在安卓开机后清除快照中的旧代理。
   * **跟随主机代理** 自动检测 Windows 或环境变量为下载站点指定的 HTTP 代理，端口在 1.5 秒内可连接时启用。未发现可用代理时走默认路由，适用于 TUN / 虚拟网卡。主机设置变化后点「刷新检测」重新同步。
   * **手动代理** 输入地址（例如 `127.0.0.1:7890`）并保存。安卓侧会将主机回环地址映射到 `10.0.2.2`。
   * 运行中更改设置会立即同步安卓系统代理。模拟器启动参数在下次开机时更新，少数不读取系统代理的应用可冷启动一次。旧配置的 `proxyEnabled` 自动迁移为手动或关闭。
2. 回到 **「概览与启动」**，点击 **「一键安装环境」**，阅读并确认同意上游组件许可协议。
3. 程序会自动下载并校验便携版 OpenJDK 17、Google 官方工具链、模拟器引擎及 Android 14 (Google Play) 镜像（约 2GB），完成后状态会变成 **「准备就绪」**。

### 第 3 步：启动使用
* 点击 **「启动模拟器」**，等待进入安卓桌面后即可使用 **Google Play 商店** 或拖拽本地 `.apk` 安装应用。
* 首页可开关 **一体化融合侧边栏**：自动隐藏官方自带侧边栏，将 LiteDroid 快捷栏无缝贴合在模拟器窗口边框上（保持原生 GPU 渲染，零白屏、零闪烁、无延迟跟随），并支持收起/展开快捷栏、临时显示/隐藏官方侧边栏、窗口置顶、导航、旋转、音量、电源、Google Play 商店、安卓设置与清理后台。
* 快捷栏截屏会复制到剪贴板并存入 `LiteDroidData/screenshots/`；点击文件按钮或直接把文件拖到快捷栏上即可安装 APK、发送图片和视频到 Pictures，其他文件保存至 Download。发送剪贴板文字前请先选中安卓输入框，仅支持 1–500 个可打印 ASCII 字符，不支持 `%s`。
* 修改 **1080P / 720P** 或 **帧率上限（30/60/90/120 FPS）** 后，回首页点一次 **「冷启动开机」** 立即生效。

---

## 减少偶发卡顿小贴士

1. **添加 Windows 安全中心排除项**：打开「Windows 安全中心 → 病毒和威胁防护 → 管理设置 → 排除项」，将整个 `LiteDroidData` 文件夹（或旧版 `AndroidEmulatorData`）加入排除，避免实时扫描反复校验虚拟磁盘镜像引发瞬间卡顿。
2. **合理分配 CPU 核心数**：在 WHPX / Hyper-V 环境下，**4 核或 6 核（流畅游戏档）** 的调度延迟往往比 8 核更稳、更少偶发微卡顿。
3. **优先使用稳定加速驱动**：如未开 WSL2 / Hyper-V，可在「维护与日志」安装 Google AEHD 驱动；若已开 Hyper-V / WSL2 / VBS，模拟器会自动走 WHPX。
4. **帧率上限与显示器对齐**：日常推荐 **60 FPS**；如显示器支持高刷再调至 90 / 120 FPS。首次进游戏时会有着色器编译带来的微卡顿，运行几分钟后通常会明显顺滑。

---

## 常见问题

1. **提示“未检测到虚拟化加速驱动”怎么办？**
   * 如果电脑未开启 Windows 虚拟机平台 / Hyper-V：点左侧 **「维护与日志」→「安装驱动」**，确认路径无误并在系统 UAC 弹窗点击“是”，即可安装 Google AEHD 加速驱动（适用于 AMD 与 Intel 处理器）。
   * 同时请确认主板 BIOS 中的虚拟化选项（**AMD SVM** / **Intel VT-x**）已开启。
2. **个别应用出现画面花屏或打开即闪退？**
   * `v2.4.2` 起默认开启 **「禁用模拟 Vulkan」**（保留 OpenGL ES 硬件加速，可修复 Edge/Chrome 等浏览器及多数应用闪退并稳定快速启动快照）。更新后请先回首页点一次 **「冷启动开机」** 生效；若仍有问题，可在 **「性能与画面」** 把显卡渲染模式改为 **「兼容模式（ANGLE 防花屏）」** 后再冷启动。
   * 如特定游戏或应用依然闪退，可在闪退后立刻到 **「维护与日志」** 点击 **「抓取闪退日志」**，自动诊断并复制报错堆栈。
3. **两台电脑之间怎么迁移？**
   * 直接把整个 `D:\LiteDroid\` 文件夹（含 `LiteDroid.exe` 和 `LiteDroidData`）拷贝到另一台电脑的相同路径即可继续使用。

---

## 安全与许可

* **开源许可**：本项目采用 [MIT License](LICENSE) 发布。
* **第三方上游组件**：运行「一键安装环境」时，程序会直接从官方渠道下载 Eclipse Temurin OpenJDK 17（GPLv2 with Classpath Exception）与 Google Android SDK 组件（Android SDK License Agreement），并在下载前请求用户明确同意。
* **安全策略**：请参见 [SECURITY.md](SECURITY.md) 了解漏洞私密披露流程与安全边界。

---

## 本地编译与测试

克隆本仓库到 Windows 后，**直接双击根目录的 [`build.bat`](build.bat)** 即可编译生成单文件原生 `LiteDroid.exe`（若电脑未安装 .NET 10 SDK，脚本会尝试通过 `winget` 自动安装）。

手动运行测试与编译：

```powershell
dotnet test tests\LiteDroid.Tests\LiteDroid.Tests.csproj -c Release
dotnet publish LiteDroid.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
```