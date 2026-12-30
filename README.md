# Mirage Windows WPF

[![Windows build](https://github.com/SXM081115/Mirage-Windows-WPF/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/SXM081115/Mirage-Windows-WPF/actions/workflows/release.yml)

用于小米手环和手表模拟器的 Windows x64 桌面工作台。基于 [AstralSight Studios 的 Mirage](https://github.com/AstralSightStudios/Mirage) 独立开发，采用 .NET 10 WPF、Swift MirageKit 和 qemu-miwear。

## 使用

1. 安装 [.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/10.0)，从 [Releases](https://github.com/SXM081115/Mirage-Windows-WPF/releases) 下载 `Mirage-Windows-WPF-x64.zip`。开发构建可从 [Actions](https://github.com/SXM081115/Mirage-Windows-WPF/actions/workflows/release.yml) 的成功记录下载。
2. 完整解压后保留 `backend` 和 `qemu` 目录。切换前端前，在原窗口正常关闭正在运行的模拟设备。
3. 运行 `Mirage.exe`，选择已有设备，或打开固件中心。在线固件页可筛选机型与版本，从 [MiWear Firmware Archives](https://github.com/AstralSightStudios/MiWearFirmwareArchives/releases) 下载完整包，校验 SHA-256 后导入并新建设备。也可在本地固件页导入完整 OTA 包或解压目录。默认设备库为 `%LOCALAPPDATA%\Mirage`，沿用 MirageKit 配置，发行包不含固件。

左上角可切换深浅外观，默认深色。缩放栏左侧的旋转按钮每次逆时针旋转 90°，触控与截图随屏幕方向调整。模拟区右侧按机型显示实体键，底部提供 AstroBox 连接。

F5 启动或关闭选中的设备，Ctrl+F 搜索，Ctrl+S 保存截图。文件页在关机时读取离线分区，运行时通过 NSH 操作文件。AstroBox 按钮调用已安装的外部客户端。关闭 WPF 窗口后，运行中的设备会保留。

## 架构

| 目录 | 职责 |
| --- | --- |
| Windows/Mirage.Desktop | WPF 主窗口、设备管理、文件浏览、触控、缩放与控制台 |
| Packages/MirageKit/Sources/MirageHost | 常驻后台服务，通过当前用户的本地命名管道传输命令和事件 |
| Packages/MirageKit/Sources/MirageKit | 固件、镜像、设备锁、启动与调试接口 |
| External/qemu-miwear 和 Scripts/Patches | 固定版本的模拟器和 Windows 专用补丁 |

QEMU 按启动实例创建共享内存。WPF 读取完整帧后更新位图，并通知服务停止该会话的 VNC 画面传输。窗口上方显示最近一秒的 QEMU 提交次数和 WPF 位图更新次数。静止画面可以为零。

## 从源码构建

先安装 Git、.NET 10 SDK、Swift 6.3 Windows 工具链、Visual Studio C++ 桌面开发工具和 Windows SDK。以下命令在仓库根目录执行。

```powershell
git submodule update --init --depth 1 External/qemu-miwear
```

在 MSYS2 UCRT64 中安装依赖并编译模拟器。首次构建需要拉取 QEMU 子项目。

```bash
pacman -S --needed make git diffutils mingw-w64-ucrt-x86_64-{gcc,glib2,pixman,python,meson,ninja,pkgconf,sbc}
sh Scripts/build-qemu-windows.sh
```

在 x64 Developer PowerShell 7 中构建桌面版。

```powershell
./Scripts/build-wpf.ps1
```

默认输出在 `.build/windows/Mirage-WPF`。脚本支持 `-SwiftBin`、`-Runtime` 和 `-Sdk` 指定本地 Swift 工具链。重复构建时可复用已有的 QEMU 目录，用 `-Destination` 指定新的输出路径。重新构建 QEMU 可向 shell 脚本传入新的绝对输出目录，并在 PowerShell 中用 `-QemuDirectory` 指向该目录。

## 自动发布

向 `main` 推送或在 Actions 手动运行 [Windows build and release](.github/workflows/release.yml) 会构建并上传 Windows x64 压缩包及 SHA-256 校验文件。手动运行不会创建 Release。

发布时在准备发布的提交上创建并推送版本标签，例如

```powershell
git tag -a v1.0.0 -m "Mirage Windows WPF v1.0.0"
git push origin v1.0.0
```

推送 `v*` 标签后，两个 Windows 构建都成功且打包检查通过，工作流才会创建 GitHub Release 并上传 `Mirage-Windows-WPF-x64.zip` 和 `SHA256SUMS.txt`。含连字符的标签如 `v1.0.0-rc.1` 发布为预发布版。校验下载文件可用 `Get-FileHash .\Mirage-Windows-WPF-x64.zip -Algorithm SHA256`。

## 许可

项目采用 [AGPL-3.0](LICENSE)。原始项目、模拟器、LittleFS 和运行库的来源见 [NOTICE.md](NOTICE.md)。
