# NI9239 测量工作台 2.5

Windows x64 单页采集与分析工具。支持四路同步采样、函数通道、时域波形、低频功率谱密度、数学统计与四种精密单频测量模式。

应用解压即可运行；连接硬件需要另外安装 NI 官方 NI-DAQmx 驱动。项目不包含驱动安装包、实验记录、模拟信号或第三方绘图库。

## 下载与运行

1. 在 [v2.5.0 发布页](https://github.com/L1Ban404/NI9239/releases/tag/v2.5.0) 的 Assets 中下载 [NI9239-v2.5.0-win-x64.zip](https://github.com/L1Ban404/NI9239/releases/download/v2.5.0/NI9239-v2.5.0-win-x64.zip)，核对同页 `SHA256SUMS.txt` 后完整解压到可写目录。Source code 归档不含可执行文件。
2. 按 [驱动安装教程](driver/最小安装教程.md) 安装 NI-DAQmx Runtime，连接兼容机箱和 NI 9239。
3. 进入解压目录的 `program`，保持 `NI9239.exe`、`NI9239.Cli.exe`、`NI9239.Core.dll` 在同一目录，双击 `NI9239.exe`。
4. 点击“刷新设备”，确认能选到 NI 9239。若未识别，先执行 [设备检查与排错](driver/最小安装教程.md)。

运行环境：Windows 11 x64、.NET Framework 4.8 或更高的 4.x 运行时。应用通过 NI-DAQmx C API 访问硬件，无需 Python、LabVIEW、Visual Studio 或 NuGet。当前实机验证组合为 NI 9239 + cDAQ-9171；其他机箱须由所安装的 NI-DAQmx 支持。

便携包保留仓库的文档目录：根目录为 README、许可与版本记录；`program` 放运行文件和示例；`driver` 放驱动说明与脚本；`docs` 放功能及技术手册。驱动安装包需从 NI 官方另外取得。请保留这个目录结构，以便文档相对链接正常跳转。

## 从 v1.2.0 升级

请先保留原实验目录。新版可重开旧会话，IQ 和耦合图的历史结果仍需用 [v1.2.0](https://github.com/L1Ban404/NI9239/releases/tag/v1.2.0) 查看。单次保存会直接写入所选目录，建议每次新建文件夹。旧版配置、单频 CSV 和保存方式的变化见[发布说明](docs/releases/v2.5.0.md)。

## 第一次采样

默认单次采集 5 秒、50 kS/s，分析全部关闭。点击“开始采样”，然后在“通道与输入”选择通道并勾选时域或统计。频谱开关位于“频谱与时间区间”顶部，按通道独立启用。低频长记录请用单次采样，选择全记录模式。按 Ctrl+S 选定实验文件夹，默认保存 CSV，可改选 BIN。替换记录或退出前请先保存。

检测 1–100 Hz 微弱信号时，展开“精密单频测量”，选择通道与频率并启用。默认自动寻频，搜索半宽默认 0.01 Hz，也可以按 ppm 设置。程序自动检查前后半段、相位相干性与局部噪声底。段间相位变化时可用分段非相干平均，程序自动选择段长、联合寻频并验证功率。有同步参考时可选外部参考。详见[单频测量操作说明](program/README.md#精密单频测量)。

## 手册与构建

[操作手册](program/README.md) · [CLI](program/CLI.md) · [界面图解](docs/功能图解.md) · [算法与格式](docs/技术说明.md) · [验证范围](docs/验证范围.md) · [版本记录](CHANGELOG.md)

从源码构建时，在仓库根目录使用 PowerShell 7 运行以下命令。第一条生成程序，第二条生成包含说明和配置的便携包。

~~~powershell
.\program\build.ps1
.\program\package-release.ps1
~~~

源代码许可见 [LICENSE](LICENSE)，驱动和第三方说明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
