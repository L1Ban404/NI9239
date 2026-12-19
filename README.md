# NI9239 测量工作台

在 Windows 11 x64 上用 NI 9239 采集四路电压，查看波形、频谱和单频测量结果。

## 安装驱动

首次连接硬件前，请到 [NI 官网下载 NI-DAQmx](https://www.ni.com/en/support/downloads/drivers/download.ni-daq-mx.html)，选择适用于本机 Windows 和 CompactDAQ 机箱的版本，按安装向导完成安装。已有可用驱动或只查看已保存的数据，可跳过这一步。

## 启动程序

1. 在 [GitHub Releases](https://github.com/L1Ban404/NI9239/releases/latest) 的 **Assets** 中下载文件名以 `-win-x64.zip` 结尾的便携包。Source code 是源码，不含可执行文件。
2. 完整解压，打开 `program` 文件夹，双击 **`NI9239.exe`**。请保留同目录的 `NI9239.Core.dll`。`NI9239.Cli.exe` 是命令行工具。
3. 连接机箱和模块，点击“刷新设备”，选中 NI 9239 后点击“开始采样”。

默认采样 5 秒。要看波形，在“通道与输入”选择通道并勾选“时域”。要看频谱，在“频谱与时间区间”启用该通道。单次采样后按 **Ctrl+S** 保存，默认格式为 CSV。持续采样仅刷新显示，不保存。

---

本项目采用 [MIT 许可](LICENSE)，独立于 NI。驱动由 NI 提供并受其许可约束，便携包不含驱动。
