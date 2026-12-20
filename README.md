# NI9239 测量工作台

在 Windows 11 x64 上用 NI 9239 采集四路电压，查看波形、频谱和单频测量结果。

## 安装驱动

首次连接硬件前，请到 [NI 官网下载 NI-DAQmx](https://www.ni.com/en/support/downloads/drivers/download.ni-daq-mx.html)，选择适用于本机 Windows 和 CompactDAQ 机箱的版本，按安装向导完成安装。已有可用驱动或只查看已保存的数据，可跳过这一步。

## 启动程序

1. 在 [最新发布页](https://github.com/L1Ban404/NI9239/releases/latest) 的 **Assets** 中下载 [NI9239.exe](https://github.com/L1Ban404/NI9239/releases/latest/download/NI9239.exe)。
2. 双击 **NI9239.exe** 即可启动，无需解压或另配程序 DLL。运行环境为 Windows 11 x64 和 .NET Framework 4.8 或更高的 4.x 版本。
3. 连接机箱和模块，点击“刷新”，选中 NI 9239 后点击“开始采样”。

在“通道与输入”勾选时域或统计，在“频谱”和“精密单频测量”中分别启用分析。点击小图切换主图。滚轮缩放，左键框选，双击复位。“收起设置”可以扩大图窗。鼠标悬停 0.5 秒，底部显示参数说明或完整读数。

在底部“更多”中可获取采样建议、加载配置或重置分析。采样建议确认后才生效。频谱分段参数和单频跟踪窗默认自动计算，取消“自动”即可手动设置。分析起点和终点在“通道与输入”中，终点填 0 表示记录末尾。修改后自动重算。

勾选“统计”可独立测频。程序优先取完整周期，无法确认周期时标记“区间”，按所选区间统计，频率留空。CSV 用 `statistics_scope` 区分 `cycle` 和 `interval`，原有整周期列含义不变。测直流偏置请选择 DC 耦合。交流等效峰值为去掉均值后的有效值乘 √2。

单次采样后按 **Ctrl+S** 保存，默认格式为 CSV。持续采样仅刷新显示，不保存。

---

本项目采用 [MIT 许可](https://github.com/L1Ban404/NI9239/blob/main/LICENSE)，独立于 NI。驱动由 NI 提供并受其许可约束，程序不含驱动。
