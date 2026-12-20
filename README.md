# NI9239 测量工作台

在 Windows 11 x64 上用 NI 9239 采集四路电压，查看波形、频谱和单频测量结果。

## 安装驱动

首次连接硬件前，请到 [NI 官网下载 NI-DAQmx](https://www.ni.com/en/support/downloads/drivers/download.ni-daq-mx.html)，选择适用于本机 Windows 和 CompactDAQ 机箱的版本，按安装向导完成安装。已有可用驱动或只查看已保存的数据，可跳过这一步。

## 启动程序

1. 在 [最新发布页](https://github.com/L1Ban404/NI9239/releases/latest) 的 **Assets** 中下载 [NI9239.exe](https://github.com/L1Ban404/NI9239/releases/latest/download/NI9239.exe)。
2. 双击 **NI9239.exe** 即可启动，无需解压或另配程序 DLL。运行环境为 Windows 11 x64 和 .NET Framework 4.8 或更高的 4.x 版本。
3. 连接机箱和模块，点击“刷新设备”，选中 NI 9239 后点击“开始采样”。

默认采样 5 秒。要看波形，在“通道与输入”选择通道并勾选“时域”。要看频谱，在“频谱”启用该通道。修改“通道与输入”中的分析起点或终点后，已启用的分析会自动重算。终点填 0 表示到记录末尾。单频测量取公共区间和通道区间的交集。

勾选“统计”即可独立测频。程序在分析区间内取尽可能多的完整周期计算均值、有效值（含直流）、总体标准差和极值。半峰峰值等于峰峰值的一半。无法确定周期时显示“—”，悬停可查看原因。多频或强噪声信号建议查看频谱或使用精密单频测量。

单次采样后按 **Ctrl+S** 保存，默认格式为 CSV。持续采样仅刷新显示，不保存。

---

本项目采用 [MIT 许可](https://github.com/L1Ban404/NI9239/blob/main/LICENSE)，独立于 NI。驱动由 NI 提供并受其许可约束，程序不含驱动。
