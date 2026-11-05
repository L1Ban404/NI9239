# NI 9239 驱动与安装入口

本目录提供下载、最小安装和诊断脚本，适用于 Windows 11 x64、USB CompactDAQ 机箱中的 NI 9239。项目程序本身可解压运行；访问硬件仍需要正式安装 NI-DAQmx 系统驱动。

第一次使用请阅读 [完整安装教程](最小安装教程.md)。已经装好兼容驱动的电脑无需重复安装，先运行设备枚举即可。

## 快速开始

从仓库根目录打开 **64 位 Windows PowerShell**：

```powershell
# 1. 联网下载并逐文件校验，尚不安装
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\driver\Prepare-Driver.ps1

# 2. 安装最小驱动；需要管理员权限，并会接受 NI 的许可协议
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\driver\Install-Driver.ps1

# 3. 若安装请求重启，保存工作后自行重启，再检查
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\driver\Verify-Driver.ps1

# 4. 在已解压的程序目录中枚举实际设备
.\program\NI9239.Cli.exe devices
```

`ExecutionPolicy Bypass` 只作用于本次 PowerShell 进程。先阅读脚本和 NI 的许可协议；不希望脚本自动接受协议时，使用教程中的手动安装路线。

## 固定版本

| 组件 | 本版本使用的版本 | 用途 |
| --- | --- | --- |
| NI Package Manager | 26.8.1 | 安装与维护 NI 软件 |
| NI-DAQmx Runtime | 2026 Q4 / 26.8.0 | 驱动、C API 与必需依赖 |
| NI Certificates | 随上述官方 feed 的版本 | NI 软件签名证书 |

下载脚本以 `ni-daqmx-runtime-core`、`ni-certificates` 为入口，递归收集官方索引中的必需依赖和 EULA 包，不选择推荐组件。它不是仅下载一个 DLL，也不是仅保留 NI 9239 内核文件的非官方裁剪驱动。依赖中仍会包含多个 NI 公用组件。

## 文件与生成内容

| 文件 | 作用 |
| --- | --- |
| [最小安装教程.md](最小安装教程.md) | 新电脑安装、离线复用、连接、首次采集和排错 |
| [Prepare-Driver.ps1](Prepare-Driver.ps1) | 从 NI 下载固定版本、解析必需依赖并校验 SHA256 |
| [Install-Driver.ps1](Install-Driver.ps1) | 复核缓存、请求管理员权限并调用 NI 安装器 |
| [Verify-Driver.ps1](Verify-Driver.ps1) | 检查 USB 设备、驱动文件和 DAQmx 设备枚举 |

运行后才生成 `installers/`、`packages/`、`logs/`、`manifest.json` 和 `Packages.official.txt`。这些内容不随开源仓库或应用 Release 分发。`manifest.json` 是这次本地缓存的文件清单与校验结果；`verified=true` 只表示缓存校验完成，不表示硬件已就绪。

NI 安装器、NI-DAQmx、NI-PAL 及其依赖属于各自权利人，按 NI 随附许可使用，不属于本项目的开源许可证范围。本项目不重新分发 NI 驱动二进制。官方入口：[NI-DAQmx](https://www.ni.com/en/support/downloads/drivers/download.ni-daq-mx.html)、[NI Package Manager](https://www.ni.com/en/support/downloads/software-products/download.package-manager.html)。
