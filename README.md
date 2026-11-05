# NI9239 测量工作台

用于 NI 9239 的 Windows x64 便携采集与分析工具。提供中文 WinForms 界面和 CLI，支持四路同步电压采样、逐通道预处理、函数虚拟通道、Welch 频谱、锁相测量及 IQ 解调。

应用解压即可运行；连接硬件需要另外安装 NI 官方 NI-DAQmx 驱动。项目不包含驱动安装包、实验记录、模拟信号或第三方绘图库。

## 下载与运行

1. 在 [Releases](https://github.com/L1Ban404/NI9239/releases/latest) 下载 `NI9239-v1.0.0-win-x64.zip`，完整解压到可写目录。
2. 按 [驱动安装教程](driver/最小安装教程.md) 安装 NI-DAQmx Runtime，连接兼容机箱和 NI 9239。
3. 进入解压目录的 `program`，保持 `NI9239.exe`、`NI9239.Cli.exe`、`NI9239.Core.dll` 在同一目录，双击 `NI9239.exe`。
4. 点击“刷新设备”，确认能选到 NI 9239。若未识别，先执行 [设备检查与排错](driver/最小安装教程.md)。

运行环境：Windows 11 x64、.NET Framework 4.8 或更高的 4.x 运行时。应用通过 NI-DAQmx C API 访问硬件，无需 Python、LabVIEW、Visual Studio 或 NuGet。当前实机验证组合为 NI 9239 + cDAQ-9171；其他机箱须由所安装的 NI-DAQmx 支持。

便携包保留仓库的文档目录：根目录为 README、许可与版本记录；`program` 放运行文件和示例；`driver` 放驱动说明与脚本；`docs` 放功能及技术手册。驱动安装包需从 NI 官方另外取得。请保留这个目录结构，以便文档相对链接正常跳转。

## 第一次采样

默认是 **5 秒持续采样**：每轮采样与处理完成后刷新所有启用结果，再开始下一轮，**不保存实验，也不能保存最后一轮**。

需要保留数据时：

1. 在顶部切换为“单次采样”，设置 `50000 S/s`、`5 秒`，保留需要的 `ai0～ai3` 通道。
2. 选择保存格式 `bin` 或 `csv`。BIN 较紧凑，两种格式均支持全部分析。
3. 在“数据分析”选择通道，确认其“启用”开关，首次可保持“直流 DC / 不滤波”。各通道分别配置。
4. 点击“开始采样”，等待采样和自动分析完成。
5. 点击“保存全部数据与配置”或按 `Ctrl+S`，选择目录。程序创建独立实验目录，保存处理后电压、分析结果、配置和当前图像。

**正式数据采用处理后的电压。** 函数先由测量输入求值，再分别执行各通道的 DC/AC 与滤波；统计、频谱、锁相、IQ 和保存共用这份处理结果。程序不会同时归档未经处理的副本。完整记录临时存放磁盘；切换、替换或退出会清理所属缓存，不询问是否保存。

## 功能

| 页面 / 功能 | 内容 |
|---|---|
| 顶部采样设置 | 单次 / 持续、时长、请求采样率、物理通道开关、保存格式、函数编辑 |
| 数据预处理 | 每路独立 DC / 完整窗口去均值 AC；低通、高通、带通、陷波 |
| 数据分析 | 同时显示时域和频域，均值、RMS、样本标准差、极值、峰峰值 |
| 频域设置 | FFT 点数与可实现分辨率同步；默认显示 1～100 Hz，范围可调整 |
| 锁相测量 | 每路内部或外部正弦参考，输出 X、Y、R、相位及有效标记 |
| IQ 解调 | 每路载波、带宽、输出率、相位和区间设置；输出 I、Q、包络及相位 |
| 函数通道 | `f1、f2…` 独立弹窗，四则、常数和嵌套括号；最多 32 个 |
| 图形交互 | 滚轮缩放、框选、平移、游标、视图历史；幅相双 Y 轴 |

三个分析页先选择通道，再配置其右侧“启用”和参数；有数据时自动计算。锁相与 IQ 图显示当前配置通道的一对曲线，其他启用通道仍计算并保存。关闭的物理输入不采集、不导出，也不可配置分析。

函数表达式示例：

```text
f1 = ai0 - ai1
f2 = (f1 + ai2) / 2
```

函数只能引用已开启的物理输入和前面已定义、已开启的函数。每个函数作为独立通道参与后续处理；引用使用各路预处理前的表达式结果。

## CLI

在解压目录的 `program` 中打开 PowerShell：

```powershell
.\NI9239.Cli.exe devices
.\NI9239.Cli.exe acquire --rate 50000 --seconds 5 --format bin --out .\captures
.\NI9239.Cli.exe watch --seconds 5 --cycles 3 --config .\configs\functions.json
.\NI9239.Cli.exe --help
```

`acquire` 保存一次处理后的采样；`watch` 循环刷新并清理，不写实验目录。`analyze` 和 `export` 分别分析和转换已保存会话。stdout 返回最终 JSON，进度写 stderr，支持退出码和 Ctrl+C。详见 [CLI 手册](program/CLI.md)。

## 源码构建

在 Windows x64 的仓库根目录执行：

```powershell
powershell -NoProfile -File .\program\build.ps1
```

关闭正在运行的程序后构建。脚本调用系统 .NET Framework 的 C# 编译器，生成 GUI、CLI 和共享内核三个文件；编译不需要连接采集卡。实际采样需要 NI 官方驱动与真实硬件。

构建时可以指定其他输出目录，避免覆盖正在运行的文件：

```powershell
.\program\build.ps1 -OutputDirectory .\artifacts\build
.\program\package-release.ps1
```

第二条命令在 `artifacts` 中生成带版本号的便携 ZIP、`release-manifest.json` 和 `SHA256SUMS.txt`，校验程序文件后打包；不会包含实验记录或 NI 安装包。发布维护说明见 [发布流程](docs/发布流程.md)。

## 文档与目录

| 位置 | 用途 |
|---|---|
| [driver](driver/README.md) | 官方驱动下载来源、最小安装、离线缓存与诊断脚本 |
| [program/README.md](program/README.md) | GUI 操作、处理顺序、保存与常见问题 |
| [program/CLI.md](program/CLI.md) | 命令、JSON 配置、输出与退出码 |
| [program/configs](program/configs) | 可直接使用的配置示例 |
| [docs/功能图解.md](docs/功能图解.md) | 六组功能流程图 |
| [docs/技术说明.md](docs/技术说明.md) | 算法、调度和 CSV / BIN 文件格式 |
| [docs/验证范围.md](docs/验证范围.md) | 已验证行为与限制 |
| [CHANGELOG.md](CHANGELOG.md) | 版本记录 |

持续模式的窗口之间存在计算及任务重建间隔，不保证无间断采样。硬件幅相精度、弱信号检测能力需接入已知信号源单独验证；当前版本未完成数小时实机连续验收。详见 [验证范围](docs/验证范围.md)。

项目源码许可见 [LICENSE](LICENSE)。NI 驱动、硬件和商标归各自权利人所有，遵循其单独许可；本项目不是 NI 官方产品。
