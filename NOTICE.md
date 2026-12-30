# 来源与许可

Mirage Windows WPF 是基于 AstralSight Studios 的 Mirage 开发的独立 Windows 版本，由 SXM081115 维护。

- [Mirage](https://github.com/AstralSightStudios/Mirage/tree/d192f4afb289ddb0e24e63c1570e082805e03317) 提供设备管理核心、设备模板、图标和构建脚本。Copyright © 2026 AstralSight Studios。项目及本仓库的修改按 AGPL-3.0 发布，见 LICENSE。
- [qemu-miwear](https://github.com/AstralSightStudios/qemu-miwear/tree/0d8b784cbeb521c83111a19d5b2906bc22b23f02) 由 External/qemu-miwear 固定源码提交。QEMU 许可见该项目的 COPYING 与各文件声明。Windows 版的修改在 Scripts/Patches 目录，构建脚本会依次应用这些补丁。
- [LittleFS](https://github.com/littlefs-project/littlefs) 的 BSD-3-Clause 许可见 Packages/MirageKit/Sources/CLittleFS/LICENSE.md。
- 包中包含 Swift Windows 运行库和 MSYS2 UCRT64 运行依赖，包括 GLib、pixman、libiconv、gettext、PCRE2、SBC、zlib 和 MinGW 运行库。各组件归原作者所有，适用各自的许可。

[项目源码、构建脚本与各版本标签](https://github.com/SXM081115/Mirage-Windows-WPF)。获取对应版本时，请检出与发布页相同的标签，并初始化 QEMU 子模块。软件包不包含设备固件或个人设备数据。
