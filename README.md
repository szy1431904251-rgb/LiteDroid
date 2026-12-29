# Android Play 模拟器启动器（Windows 11 WinUI 3 风格）

一款面向**电脑小白**的轻量级单文件 Windows 启动器（`.exe`），无需安装庞大的 Android Studio，也不用敲任何命令行。底层直接调用 **Google 官方 QEMU 模拟器 + Google Play 官方镜像**，纯净无广告，适合运行 **ChatGPT 等需要 Google Play 验证的软件** 以及 **流畅玩手游**。

已针对 **AMD 5900X + RX 7800 XT (32GB)** 与 **AMD AI Max 392+ (32GB)** 平台进行预设优化。

---

## 核心特性

* **单文件免安装**：单个 `.exe`（约 6~8 MB），双击直接弹出 **Windows 11 WinUI 3 风格**窗口，无需额外安装 Java / Python / .NET 运行库。
* **完全不占 C 盘**：所有下载的镜像和虚拟手机数据均保存在 `.exe` 同级目录的 `AndroidEmulatorData/` 下——**只要把 `.exe` 放在 D 盘空文件夹里运行，就不会占 C 盘空间**。
* **内置 Google Play 商店**：默认下载未 Root 的官方 `google_apis_playstore`（Android 14 / 13）镜像，可直接登录 Play 商店下载与更新软件。
* **清晰度与帧率自由控**：
  * 分辨率一键切换 **1080P（高清）** / **720P（流畅）**，自由搭配 **竖屏** / **横屏**。
  * 帧率上限支持 **30 / 60 / 90 / 120 FPS**。
  * 针对 32GB 内存预设三档性能：**省电静音（4核/6G）**、**流畅游戏（6核/8G，默认）**、**性能拉满（8核/12G）**。
  * 针对 AMD 显卡支持 **硬件加速（推荐）** 与 **ANGLE 兼容模式（防个别游戏花屏）** 一键切换。
* **一键代理 + 拖拽装 APK**：内置本机 HTTP 代理开关（同时用于下载镜像和模拟器内访问 Google Play / ChatGPT）；支持把 `.apk` 文件直接拖进窗口一键安装。

---

## 小白 3 步上手教程

### 第 1 步：下载启动器 `.exe`
1. 打开本仓库的 **Releases**（或顶部 **Actions → Build Windows Launcher EXE** 最新一次绿色构建的 Artifacts），下载 `PlayEmulatorLauncher.exe`。
2. 在 **D 盘**（或其他空间大于 25GB 的固态硬盘分区）新建一个英文文件夹，例如 `D:\PlayEmulator\`，把 `PlayEmulatorLauncher.exe` 放进去。
3. 双击运行（如果 Windows 弹出“已保护你的电脑”蓝色提示，点击 **「更多信息」→「仍要运行」** 即可）。

### 第 2 步：配置代理并「一键安装环境」
1. 如果你电脑需要代理才能访问 Google：先点左侧 **「网络与代理」**，打开开关，点一下常用端口（例如 Clash `127.0.0.1:7890`），再点 **「测试连通性」** 确认绿灯通过。
2. 回到 **「概览与启动」**，点击 **「一键安装环境」**。
3. 软件会自动下载便携版 Java、Google 官方引擎和 Android 14 (Google Play) 镜像（约 2GB），全程中文进度条，完成后状态会变成 **「准备就绪」**。

### 第 3 步：启动使用
* 点击 **「启动模拟器」**，等待手机开机进入桌面，即可打开 **Google Play 商店** 登录谷歌账号、安装 ChatGPT 或游戏。
* 想要调整 **1080P / 720P** 或 **帧率上限（30/60/90/120 FPS）**，点左侧 **「性能与画面」** 修改后，回首页点一次 **「冷启动开机」** 立即生效。

---

## 常见问题（AMD 平台小贴士）

1. **提示“未检测到虚拟化加速驱动”怎么办？**
   * 如果你电脑没开 WSL2 / Hyper-V：点左侧 **「维护与日志」→「安装 Google AEHD 加速驱动」**（在系统弹窗点“是”），即可让 AMD 处理器开启满血虚拟化加速。
   * 同时请确保主板 BIOS 中的 **AMD SVM Mode**（虚拟化）处于开启状态。
2. **个别游戏出现画面花屏或闪退？**
   * 在 **「性能与画面」** 中把显卡渲染模式从「硬件加速」改为 **「兼容模式（ANGLE 防花屏）」**，然后点「冷启动开机」。
3. **两台电脑之间怎么迁移？**
   * 直接把整个 `D:\PlayEmulator\` 文件夹（含 `.exe` 和 `AndroidEmulatorData`）拷贝到另一台电脑的相同路径即可继续使用。

---

## 本地一键编译（克隆仓库后直接运行）

克隆本仓库到 Windows 后，**直接双击根目录的 [`build.bat`](build.bat)** 即可自动在当前目录生成 `PlayEmulatorLauncher.exe`（如果电脑没装 Go，脚本会自动下载便携版 Go 完成编译，无需手动配置环境）。

也可以手动命令行编译：

```bash
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -trimpath -ldflags="-H windowsgui -s -w" -o PlayEmulatorLauncher.exe .
```