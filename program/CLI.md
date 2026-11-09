# CLI 接口

在程序目录从 PowerShell 调用，无需打开 GUI：

~~~powershell
.\NI9239.Cli.exe --help
.\NI9239.Cli.exe devices
.\NI9239.Cli.exe acquire --channels 0,1,2,3 --rate 50000 --seconds 5 --format bin --config .\configs\data.json --out .\data
.\NI9239.Cli.exe watch --seconds 5 --cycles 3 --config .\configs\data.json
~~~

程序只区分单次 acquire 和持续窗口 watch。旧 record 命令已移除，调用返回参数错误并提示替代命令。单次 CSV 和 BIN 均支持全部后续处理，不存在 BIN 只能保存、不能分析的限制。

便携包入口位于 program 子目录。采集需要先完成 [NI 官方驱动安装](../driver/最小安装教程.md)；读取已有会话并离线分析或转换无需连接硬件。

## 采集与输出约定

--device 指定设备名，省略时动态选择真实 NI 9239。--channels 为实际硬件输入编号，例如 0,2 只采集 ai0、ai2；默认四路全开，至少一路，不允许重复或超出 0～3。函数通过配置定义，不加入硬件输入列表。

acquire 默认 50,000 S/s/通道、5 秒、CSV；--seconds 必须为正。先向所属磁盘临时区采集，再执行函数及各路预处理，将处理后物理/虚拟电压写入 --out。Ctrl+C 后刷盘并处理已取得数据，标记中止并返回 130。原始测量副本不会写入正式输出。

acquire、analyze、export 必须显式 --out，不使用默认实验目录。stdout 输出一个最终 JSON；进度和持续窗口摘要逐行写入 stderr。--help 输出命令说明。

输出目录会新增独立会话子目录，不能假定数据直接位于 --out 根目录。可读取最终 JSON 的 session.Directory 接着分析：

~~~powershell
$record = & .\NI9239.Cli.exe acquire --seconds 5 --format bin --out .\captures 2> .\capture-progress.log | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw ($record | ConvertTo-Json -Depth 8) }
$session = Join-Path $record.session.Directory 'session.json'
& .\NI9239.Cli.exe analyze --input $session --kind data --config .\configs\data.json --out .\results\data
~~~

参数路径包含空格时使用引号，数值采用小数点，例如 --seconds 2.5。正常使用读取 JSON 的 ok 和退出码，不从本地化进度文本解析状态；需要日志时分别重定向 stdout 与 stderr。

| 退出码 | 含义 |
|---|---|
| 0 | 成功 |
| 1 | 未分类错误 |
| 2 | 参数或配置错误 |
| 3 | DAQ、驱动缺失或位数问题 |
| 4 | 设备被占用 |
| 5 | 文件、磁盘或权限问题 |
| 6 | 分析失败 |
| 130 | 用户取消 |

## 函数和每通道预处理配置

ChannelSettings 按 Channel 索引设置每路处理。物理 ai0～ai3 索引为 0～3，f1、f2……索引为 4、5……。VirtualChannels 按定义顺序保存 Name、Expression、Enabled；只能引用有效物理输入及更早的有效函数，不允许循环或向前引用。

每路还可配置 Alias、Unit，分别用于别名和单位。默认别名为 ai0、f1 等稳定编号，Unit=1 表示无量纲；显式空字符串恢复默认，旧配置省略这两个字段时，已处理会话保留其已有元数据。别名允许重复，函数引用和 CSV 标识仍用稳定编号。单位仅作为数值描述，不进行缩放、校准或函数量纲推导；下例显式填写 V 是标注现有数值，并不执行单位换算。

~~~json
{
  "Kind": "data",
  "VirtualChannels": [
    {"Name": "f1", "Expression": "ai0 - ai1", "Enabled": true},
    {"Name": "f2", "Expression": "(f1 + ai2) / 2", "Enabled": true}
  ],
  "ChannelSettings": [
    {"Channel": 0, "Alias": "输入 A", "Unit": "V", "Enabled": true, "Coupling": "dc", "Filter": "none", "FftSize": 4096, "FrequencyMinimum": 1, "FrequencyMaximum": 100},
    {"Channel": 1, "Alias": "输入 B", "Unit": "V", "Enabled": true, "Coupling": "ac", "Filter": "lowpass", "Cutoff": 1000, "FftSize": 4096, "FrequencyMinimum": 1, "FrequencyMaximum": 100},
    {"Channel": 4, "Alias": "差分", "Unit": "V", "Enabled": true, "Coupling": "ac", "Filter": "notch", "Cutoff": 50, "NotchQ": 30, "FftSize": 8192, "FrequencyMinimum": 1, "FrequencyMaximum": 100},
    {"Channel": 5, "Enabled": true, "Coupling": "dc", "Filter": "none", "FftSize": 4096, "FrequencyMinimum": 1, "FrequencyMaximum": 100}
  ]
}
~~~

处理顺序为：测量物理电压→依次求函数→每路 DC/AC→每路已启用滤波→所有分析与正式保存。函数表达式采用预处理前的物理输入和此前表达式结果，函数自身再独立耦合和滤波。

每路 Coupling=ac 对完整记录/当前窗口减均值后滤波，dc 保留偏置。可选 --coupling dc|ac 统一覆盖各路 Coupling；未传入时保留配置中各路选择。Enabled=false 旁路该路滤波并停止数据分析曲线、PSD、统计和派生 CSV；只要输入仍有效，该路按其耦合处理后的电压仍可保存和作为其他测量输入。

滤波状态从完整输入起点初始化，跨块和分段连续；分析选段在预处理后执行。正式会话的 ProcessingApplied、ProcessingConfiguration 和 DataBasis 记录处理基准，重开分析或格式转换不会重复去均值和滤波。

## 持续窗口采样

watch 循环执行采样、共同预处理、已启用分析、清除本轮磁盘文件及报告结果，不保存实验：

~~~powershell
.\NI9239.Cli.exe watch --seconds 5 --cycles 3 --config .\configs\functions.json
.\NI9239.Cli.exe watch --channels 0,2 --seconds 5 --config .\configs\iq.json
~~~

--seconds 默认 5 秒，为每轮正数时长；--cycles 默认 0 或省略表示直到 Ctrl+C，正数完成后退出 0。Ctrl+C 清理当前工作区并返回 130。watch 不接受 --out 或 --format；采集掩码在整次运行中固定。

--config 可接受一个 AnalysisOptions 对象或对象数组。Kind=data 提供函数、共用处理与数据分析，可附加 lockin、iq；它们均读取同一份处理后输入。

~~~powershell
$plan = @(
    (Get-Content .\configs\data.json -Raw | ConvertFrom-Json),
    (Get-Content .\configs\lockin-internal.json -Raw | ConvertFrom-Json),
    (Get-Content .\configs\iq.json -Raw | ConvertFrom-Json)
)
$plan | ConvertTo-Json -Depth 10 | Set-Content .\auto-plan.json -Encoding UTF8
.\NI9239.Cli.exe watch --seconds 5 --cycles 3 --config .\auto-plan.json
~~~

逐窗深复制配置，采样与处理不重叠，窗口间存在任务重建和计算间隔。单路无效只影响该路测量，共用处理失败不回退原始输入。stdout 最终 JSON 含完成周期和末窗摘要；stderr 每轮报告结果。文件完成后及时清理，不累计完整历史样本。

## 分析现有会话

--input 接受会话目录或 session.json，GUI 正式数据位于 data/session.json；workspace.json 由 GUI 打开。单次 CSV/BIN 均可读取。

~~~powershell
.\NI9239.Cli.exe analyze --input .\data\实际会话目录 --kind data --config .\configs\data.json --out .\results\data
.\NI9239.Cli.exe analyze --input .\data\实际会话目录 --kind lockin --config .\configs\lockin-internal.json --out .\results\lockin
.\NI9239.Cli.exe analyze --input .\data\实际会话目录 --kind iq --config .\configs\iq.json --out .\results\iq
~~~

--kind 优先于配置 Kind。输入已处理会话时沿用已有电压，不重复预处理，也不能通过新配置恢复被滤除的信息。旧测量会话可先按配置生成处理后输入，源文件不改写。

acquire 默认已生成处理后的正式会话。需要添加函数、去直流或滤波时，应在 acquire 的 --config 中设置；已处理输入的分析配置只调整分析和选段，不能重新定义其函数或重新滤波。CLI 读取 session.json/会话目录，不直接读取 GUI 的 workspace.json 或单个 data_0001.bin；BIN 必须与 session.json 和其余分段一起保留。

| 字段 | 含义 |
|---|---|
| Kind | data / stats / filter / fft / lockin / iq |
| VirtualChannels | f1 起按序定义 Name、Expression、Enabled |
| ChannelSettings | 每路 Alias、Unit、Enabled、Coupling、Filter、Cutoff、HighCutoff、NotchQ、FftSize、FrequencyMinimum、FrequencyMaximum |
| Alias, Unit | 默认稳定编号及 1（无量纲）；只标注数值，不换算单位 |
| MeasurementChannels | 锁相/IQ 每路独立启用和参数 |
| Filter | none / lowpass / highpass / bandpass / notch |
| Cutoff, HighCutoff, NotchQ | 默认 1000 Hz、5000 Hz、30 |
| FftSize | 默认 4096，2 次幂，受选段样本数约束 |
| FrequencyMinimum, FrequencyMaximum | 默认 1、100 Hz；主峰频率搜索目标频段及 GUI 频谱初始横轴，PSD 仍完整导出 |
| StartSeconds, EndSeconds | 处理后输入的选段，EndSeconds=0 至末尾 |
| MaxPlotPoints | 默认 4000，限制图形点数 |
| MaxAnalysisSeconds | 0 不额外限制分析时长 |
| StoreTimeSeriesCsv | 默认 true；false 省略重复完整时域 CSV，仍计算统计、时域包络和 PSD |

GUI 保存的 configs/data.json、lockin.json、iq.json 可直接共用；acquisition.json 记录采样和视图，不作为 analyze 算法配置传入。若使用函数，acquire/watch 的共用 data 配置必须包含其 VirtualChannels。

## 每通道锁相与 IQ

MeasurementChannels 非空时按每路独立配置计算；未提供时兼容顶层单路 Channel 参数。每项可设置 Channel、Enabled、ReferenceMode、ReferenceChannel、Frequency、ReferencePhaseDegrees、Tau、IqBandwidthHz、IqOutputRateHz、StartSeconds、EndSeconds、SearchFraction。Channel 和 ReferenceChannel 均可引用有效虚拟索引。

关闭采集、函数无效或 Enabled=false 的通道不生成对应测量 CSV。summary.channels 报告各路状态，结果以 aiN_lockin.csv、fN_lockin.csv 或对应 _iq.csv 命名，analysis.json 索引全部输出。

锁相内部参考不占额外输入；外部参考为另一有效通道，采用该通道预处理后的信号。X/Y 是有符号有效值标度分量，R=sqrt(X²+Y²) 是目标频率分量等效有效值，phase 为度。IQ 的 I/Q 是峰值标度分量，envelope=sqrt(I²+Q²) 采用峰值标度，amplitude_Vrms=envelope/√2 为目标载波等效有效值；这些量均沿用待测通道单位，它们不表示任意调制信号的全带宽 RMS。IQ 自身的低通由 IqBandwidthHz 控制，各路可有不同输出率；下游应按 valid/reason 筛选有效结果。

RMeanVrms 与 meanEnvelopeVpeak 分别是有效输出 R 与包络的算术平均；meanAmplitudeVrms=meanEnvelopeVpeak/√2，不是模长平方均值开方，也不是正交分量先平均再取模。对匹配的稳定纯正弦，峰值 A、峰峰值 2A、RMS A/√2；归一化及所有既有 CSV/JSON 数值字段保持兼容。

各通道摘要新增 alias、unit、unitLabel、numericBasis、legacyVoltageFieldPolicy。meanV、RMeanVrms、meanEnvelopeVpeak、amplitude_Vrms 及 _V 等名称是兼容键，实际单位以元数据为准，不再能由字段名推断为伏特。SessionInfo.ChannelDescriptions 保存 Channel、Alias、Unit，GUI workspace.json 也保存 channelDescriptions；默认无量纲也不会把硬件电压数值归一化。

data/stats 统计 CSV 末尾追加 alias、unit；数据分析及独立 FFT 的谱 CSV 末尾追加 alias、unit、psd_unit。锁相/IQ CSV 末尾追加 alias、unit、amplitude_convention；锁相标度值为 rms_scaled_components_and_equivalent_R，IQ 标度值为 I_Q_envelope_peak_scaled_amplitude_Vrms_equivalent_RMS。既有数值列位置及数值不变，含逗号或引号的文本按 CSV 规则转义。

GUI 锁相图显示当前配置通道的 X/Y 或“锁相 R（等效有效值）/相位”，IQ 图显示 I/Q 或“IQ 包络（峰值标度）/相位”；相位在右轴。图形选择不会影响其他已启用通道的计算与 CSV。

## 分辨率与导出

频谱导出为功率谱密度 PSD。若通道单位为 U，线性 PSD 单位为 U²/Hz，复合单位加括号，例如 (m/s)²/Hz；图中 dB 相对 1 U²/Hz，默认无量纲时为 1/Hz。只有通道单位设为 V 时才标为 V²/Hz；PSD 不是峰值/有效值频谱，也不等于未给定阻抗的 W/Hz，单个谱峰高度不能直接视为信号峰值或有效值。

PSD 分辨率 Δf=实际 Fs/N。GUI 目标分辨率失焦后量化并同步 FFT 点数；CLI 直接配置 FftSize，摘要报告实际 fftSize、resolutionHz 和 segments。可用 N 为 64～1,048,576 中不超过选段样本数的 2 次幂，不补零伪造更高观测分辨率。频域横轴范围不裁剪 PSD 导出。

数据分析统计及 GUI 耦合图频率维共用目标频段内 PSD 主峰：FrequencyMinimum/Maximum 含边界，但始终排除 DC；返回最高 PSD 的真实 FFT bin，不插值。summary.channels 和 summary.couplingMetrics 提供 frequencyHz（peakFrequencyHz 为同值兼容键）、frequencyValid、frequencyReason、frequencyStatus、frequencyMinimumHz、frequencyMaximumHz。statistics.csv 对应新增 frequency_Hz、frequency_valid、frequency_reason、frequency_status、frequency_min_Hz、frequency_max_Hz。无实际频点、记录不足、无完整 Welch 段、常量或没有正有限 PSD 能量时，频率为 null/空值并给出无效原因，其他时域统计仍可有效；不能将无效频率当成 0 Hz。

~~~powershell
.\NI9239.Cli.exe export --input .\data\实际会话目录 --format csv --out .\exports
.\NI9239.Cli.exe export --input .\data\实际会话目录 --format bin --start 1 --end 5 --out .\exports
.\NI9239.Cli.exe export --input .\旧测量会话 --format csv --config .\configs\data.json --out .\exports
~~~

export 对尚未处理的输入先共用处理，再转换或选段。已处理输入不接受第二份 --config/--coupling，转换保留全部已有物理/虚拟列及处理元数据。源文件不改写，样本编号和实际采样率保留。完整二进制格式详见 [技术说明](../docs/技术说明.md)。

GUI 导出的 MeasurementChannels 中 DisplayMode 为 quadrature（同相/正交）或 polar（锁相 R/相位或 IQ 包络/相位），按通道保存。它只控制图形显示，CLI 始终输出完整 I/Q 或 X/Y、各自峰值/有效值标度的包络或 R 及相位数据。
