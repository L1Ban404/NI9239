using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Ni9239
{
    public sealed class AnalysisOptions
    {
        public string Kind = "stats";
        public string Coupling = "dc";
        public VirtualChannelDefinition[] VirtualChannels = new VirtualChannelDefinition[0];
        public ChannelProcessingOptions[] ChannelSettings;
        public MeasurementChannelOptions[] MeasurementChannels;
        // Scalar/PSD summaries required by the coupling page, independent of data-page display.
        public int[] MetricChannels = new int[0];
        public CouplingOptions CouplingGraph;
        public int Channel = 0;
        public int ReferenceChannel = 1;
        public string ReferenceMode = "internal";
        public double Frequency = 1000;
        public double ReferencePhaseDegrees = 0;
        public double Tau = 0;
        public double IqBandwidthHz = 100;
        public double IqOutputRateHz = 1000;
        public string Filter = "none";
        public double Cutoff = 1000;
        public double HighCutoff = 5000;
        public double NotchQ = 30;
        public int FftSize = 4096;
        public double StartSeconds = 0;
        public double EndSeconds = 0;
        public double SearchFraction = 0.1;
        public int MaxPlotPoints = 4000;
        public double MaxAnalysisSeconds = 0;
        public bool StoreTimeSeriesCsv = true;
    }

    public sealed class AnalysisSeries
    {
        public string Name;
        public string Domain = "";
        public int Channel = -1;
        public string Quantity = "";
        public string Alias = "", Unit = "1";
        public string XLabel;
        public string YLabel;
        public double[] X;
        public double[] Y;
    }

    public sealed class AnalysisResult
    {
        public string Kind;
        public object Summary;
        public List<AnalysisSeries> Series = new List<AnalysisSeries>();
        public string[] OutputFiles = new string[0];
    }

    public static partial class AnalysisEngine
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static AnalysisResult Run(SessionInfo session, AnalysisOptions options, string outDir, CancellationToken cancel)
        {
            if (session == null || options == null) throw new ArgumentNullException("session/options");
            if (session.ProcessingApplied) ChannelMetadata.Apply(session, options.ChannelSettings); else ChannelMetadata.Normalize(session);
            if (!String.Equals(session.Mode, "short", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("分析仅适用于 short 短时会话；long 模式只记录和保存采样数据。");
            if (!(session.Rate > 0) || !Finite(session.Rate)) throw new ArgumentException("会话实际采样率无效。");
            options.Kind = (options.Kind ?? "stats").ToLowerInvariant();
            options.ReferenceMode = (options.ReferenceMode ?? "internal").ToLowerInvariant();
            options.Coupling = SessionIO.NormalizeCoupling(options.Coupling);
            int channelCount = SessionIO.ChannelCount(session);
            if (!session.ProcessingApplied && options.VirtualChannels != null) channelCount = Math.Max(channelCount, 4 + options.VirtualChannels.Length);
            Validate(options, session.Rate, channelCount);
            string kind = (options.Kind ?? "stats").ToLowerInvariant();
            if (kind == "coherence") throw new ArgumentException("相干度分析已移除；请使用 data 数据分析或 fft 频谱分析。");
            if (new[] { "data", "stats", "filter", "fft", "lockin", "iq" }.Contains(kind) == false)
                throw new ArgumentException("未知分析类型: " + kind);
            if (!session.ProcessingApplied)
            {
                using (ExperimentWorkspace processing = new ExperimentWorkspace())
                {
                    SessionInfo prepared = SignalProcessing.Prepare(session, options, processing.CreateOutputRoot("input"), cancel);
                    AnalysisResult transformed = Run(prepared, options, outDir, cancel);
                    string transformedSummary = Path.Combine(outDir, "analysis.json");
                    var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
                    var document = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(transformedSummary));
                    document["sourceSession"] = session.Directory;
                    document["inputPreparation"] = "shared processing applied once; transient processed source already cleaned after analysis";
                    File.WriteAllText(transformedSummary, json.Serialize(document), new UTF8Encoding(false));
                    return transformed;
                }
            }
            bool multiple = (kind == "lockin" || kind == "iq") && options.MeasurementChannels != null;
            if (!multiple && (kind == "filter" || kind == "fft" || kind == "lockin" || kind == "iq"))
                ValidateInputChannels(session, options);
            long first = multiple ? session.FirstSampleIndex : checked(session.FirstSampleIndex + (long)SessionIO.ScanCeiling(options.StartSeconds * session.Rate));
            long sessionEnd = checked(session.FirstSampleIndex + session.SampleCount);
            long last = !multiple && options.EndSeconds > 0 ? checked(session.FirstSampleIndex + (long)SessionIO.ScanCeiling(options.EndSeconds * session.Rate)) : sessionEnd;
            last = Math.Min(last, sessionEnd);
            if (last <= first) throw new ArgumentException("选择时段内没有样本。");
            if (!multiple && options.MaxAnalysisSeconds > 0 && (last - first) / session.Rate > options.MaxAnalysisSeconds)
                throw new ArgumentException("选段超过 MaxAnalysisSeconds；请显式选择较短时段或设为 0。");
            double[] dcOffsets = null; // The shared disk source already contains coupling and channel filtering.
            Directory.CreateDirectory(outDir);
            AnalysisResult result;
            if (multiple) result = RunMultiMeasurement(session, options, outDir, first, last, dcOffsets, cancel);
            else if (kind == "data") result = RunDataAnalysis(session, options, outDir, first, last, dcOffsets, cancel);
            else if (kind == "fft") result = RunSpectrum(session, options, outDir, first, last, dcOffsets, cancel);
            else if (kind == "lockin") result = RunLockIn(session, options, outDir, first, last, dcOffsets, cancel);
            else if (kind == "iq") result = RunIq(session, options, outDir, first, last, dcOffsets, cancel);
            else result = RunStatistics(session, options, outDir, first, last, dcOffsets, cancel);
            if (!multiple && (kind == "lockin" || kind == "iq")) TagMeasurementSeries(result, kind, session, options.Channel);
            foreach (AnalysisSeries series in result.Series) if (series.Channel >= 0 && series.Channel < SessionIO.ChannelCount(session))
            {
                ChannelMetadata.TagSeries(series, session, series.Channel);
                if (series.Domain == "frequency") series.YLabel = ChannelMetadata.PsdLabel(series.Unit);
                else if (series.Quantity == "phase") series.YLabel = "相位 / °";
                else if (kind == "lockin") series.YLabel = "有效值 / " + ChannelMetadata.UnitText(series.Unit);
                else if (kind == "iq") series.YLabel = "峰值 / " + ChannelMetadata.UnitText(series.Unit);
                else series.YLabel = "信号 / " + ChannelMetadata.UnitText(series.Unit);
            }
            cancel.ThrowIfCancellationRequested();
            Dictionary<string, object> resultSummary = result.Summary as Dictionary<string, object>;
            if (resultSummary != null)
            {
                AnalysisOptions applied = SignalProcessing.AppliedOptions(session);
                resultSummary["coupling"] = applied == null ? options.Coupling : applied.Coupling;
                var processing = String.IsNullOrWhiteSpace(session.ProcessingConfiguration) ? new Dictionary<string, object>() :
                    new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue }.Deserialize<Dictionary<string, object>>(session.ProcessingConfiguration);
                object appliedOffsets;
                resultSummary["dcOffsetsV"] = processing != null && processing.TryGetValue("DcOffsetsV", out appliedOffsets) ? appliedOffsets : new double[SessionIO.ChannelCount(session)];
                resultSummary["dcRemovalPolicy"] = "shared complete-window preprocessing already applied once; no second mean removal";
                resultSummary["inputBasis"] = session.DataBasis;
                resultSummary["processingApplied"] = session.ProcessingApplied;
                resultSummary["processingConfiguration"] = session.ProcessingConfiguration;
                resultSummary["channelDescriptions"] = ChannelMetadata.Snapshot(session);
                resultSummary["numericBasis"] = ChannelMetadata.NumericBasis;
                resultSummary["legacyVoltageFieldPolicy"] = ChannelMetadata.LegacyVoltageFieldPolicy;
                resultSummary["inputClippedSamples"] = session.InputClippedSamples;
                resultSummary["enabledChannels"] = EnabledMask(session);
                if (!multiple && (kind == "lockin" || kind == "iq"))
                    resultSummary["timeFilterPolicy"] = "shared complete-window coupling and per-channel filter already applied once; independent demodulation/low-pass follows with no second input filtering";
                if (!multiple && kind == "iq") resultSummary["validityPolicy"] = "startup/recovery outputs invalid; original input clipping conservatively invalidates the affected channel/window; formally saved samples are shared processed voltages";
            }
            string summaryFile = Path.Combine(outDir, "analysis.json");
            var envelope = new Dictionary<string, object> {
                { "kind", result.Kind }, { "summary", result.Summary }, { "options", options },
                { "sourceSession", session.Directory }, { "outputFiles", result.OutputFiles },
                { "createdUtc", DateTime.UtcNow.ToString("o", Inv) }
            };
            var serializer = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
            File.WriteAllText(summaryFile, serializer.Serialize(envelope), new UTF8Encoding(false));
            result.OutputFiles = result.OutputFiles.Concat(new[] { summaryFile }).ToArray();
            return result;
        }

        private static void Validate(AnalysisOptions o, double rate, int channelCount)
        {
            if (o.Channel < 0 || o.Channel >= channelCount || o.ReferenceChannel < 0 || o.ReferenceChannel >= channelCount)
                throw new ArgumentException("通道编号必须在当前会话的有效通道范围内。");
            bool multiple = (o.Kind == "lockin" || o.Kind == "iq") && o.MeasurementChannels != null;
            if (!multiple && (!Finite(o.StartSeconds) || !Finite(o.EndSeconds) || o.StartSeconds < 0 || o.EndSeconds < 0 ||
                (o.EndSeconds > 0 && o.EndSeconds <= o.StartSeconds))) throw new ArgumentException("分析时段无效。");
            if (o.MaxPlotPoints < 100 || o.MaxPlotPoints > 100000) throw new ArgumentException("MaxPlotPoints 必须为 100..100000。");
            if (!Finite(o.ReferencePhaseDegrees) || !Finite(o.MaxAnalysisSeconds) || o.MaxAnalysisSeconds < 0)
                throw new ArgumentException("相位偏移/最长分析时间无效。");
            if (o.Kind == "iq" && o.MeasurementChannels == null) ValidateIq(o, rate);
            if (o.Kind == "lockin" && o.MeasurementChannels == null)
            {
                if (!Finite(o.Frequency) || o.Frequency < 1 || o.Frequency > 10000 || o.Frequency >= rate * .45)
                    throw new ArgumentException("目标频率必须为 1..10000 Hz 且小于实际采样率的 0.45 倍。");
                if (!Finite(o.Tau) || o.Tau < 0 || o.Tau > 1000000) throw new ArgumentException("时间常数必须为 0..1000000 秒，0 表示自动。");
                if (!Finite(o.SearchFraction) || o.SearchFraction <= 0 || o.SearchFraction > .5)
                    throw new ArgumentException("外参搜索半宽比例必须大于 0 且不超过 0.5。");
                if (o.ReferenceMode != "internal" && o.ReferenceMode != "external") throw new ArgumentException("参考模式为 internal 或 external。");
                if (o.ReferenceMode == "external" && o.Channel == o.ReferenceChannel) throw new ArgumentException("待测通道与外参通道必须不同。");
            }
        }

        private static bool[] EnabledMask(SessionInfo session)
        {
            var enabled = new bool[SessionIO.ChannelCount(session)];
            for (int c = 0; c < enabled.Length; c++) enabled[c] = SessionIO.IsChannelEnabled(session, c);
            return enabled;
        }

        private static void ValidateInputChannels(SessionInfo session, AnalysisOptions options)
        {
            if (!SessionIO.IsChannelEnabled(session, options.Channel))
                throw new ArgumentException(SessionIO.ChannelLabel(session, options.Channel) + " 未采集，不能参与分析。");
            if ((options.Kind == "lockin" || options.Kind == "iq") && session.InputClippedSamples != null &&
                options.Channel < session.InputClippedSamples.Length && session.InputClippedSamples[options.Channel] > 0)
                throw new ArgumentException(SessionIO.ChannelLabel(session, options.Channel) + " 的采集输入曾削顶，滤波不能恢复失真的电压，本窗口解调保守标为无效。");
            if (options.Kind == "lockin" && options.ReferenceMode == "external" &&
                !SessionIO.IsChannelEnabled(session, options.ReferenceChannel))
                throw new ArgumentException("外部参考 " + SessionIO.ChannelLabel(session, options.ReferenceChannel) + " 未采集，请开启该通道或更换参考。");
            if (options.Kind == "lockin" && options.ReferenceMode == "external" && session.InputClippedSamples != null &&
                options.ReferenceChannel < session.InputClippedSamples.Length && session.InputClippedSamples[options.ReferenceChannel] > 0)
                throw new ArgumentException("外部参考输入曾削顶，本窗口锁相测量无效。");
        }

        internal static bool Finite(double x) { return !Double.IsNaN(x) && !Double.IsInfinity(x); }
        internal static string Number(double x) { return x.ToString("R", Inv); }
        private static StreamWriter Csv(string path) { return new StreamWriter(path, false, new UTF8Encoding(true), 65536); }
        private static Dictionary<string, object> BaseSummary(SessionInfo s, long first, long count)
        {
            return new Dictionary<string, object> {
                { "actualSampleRateHz", s.Rate }, { "firstSampleIndex", first }, { "sampleCount", count },
                { "startSeconds", first / s.Rate }, { "endSecondsExclusive", (first + count) / s.Rate },
                { "channelNames", Enumerable.Range(0, SessionIO.ChannelCount(s)).Select(c => SessionIO.ChannelLabel(s, c)).ToArray() },
                { "channelDescriptions", ChannelMetadata.Snapshot(s) },
                { "numericBasis", ChannelMetadata.NumericBasis }, { "legacyVoltageFieldPolicy", ChannelMetadata.LegacyVoltageFieldPolicy },
                { "timeBasis", "sample_index / actual_sample_rate" }
            };
        }

        private static IEnumerable<SampleBlock> Selected(SessionInfo s, long first, long last, double[] dcOffsets, CancellationToken cancel)
        {
            long expected = first;
            foreach (SampleBlock b in SessionIO.ReadForAnalysis(s, dcOffsets, cancel))
            {
                cancel.ThrowIfCancellationRequested();
                if (b.StartIndex + b.Count <= first) continue;
                if (b.StartIndex >= last) yield break;
                int a = (int)Math.Max(0, first - b.StartIndex);
                int z = (int)Math.Min(b.Count, last - b.StartIndex);
                if (z <= a) continue;
                if (b.StartIndex + a != expected) throw new InvalidDataException("分析选段出现样本索引缺口或重叠。");
                double[] data = new double[(z - a) * b.Stride];
                Array.Copy(b.Data, a * b.Stride, data, 0, data.Length);
                bool[] clipped = null;
                if (b.Clipped != null) { clipped = new bool[data.Length]; Array.Copy(b.Clipped, a * b.Stride, clipped, 0, clipped.Length); }
                else if (s.ProcessingApplied) clipped = new bool[data.Length];
                for (int i = 0; i < data.Length; i++) if (!Finite(data[i])) throw new InvalidDataException("输入数据包含非有限值。");
                expected += z - a;
                yield return new SampleBlock { StartIndex = b.StartIndex + a, Count = z - a, Rate = s.Rate, Stride = b.Stride, Data = data, Clipped = clipped };
            }
        }

        private static AnalysisResult RunStatistics(SessionInfo s, AnalysisOptions o, string dir, long first, long last, double[] dcOffsets, CancellationToken cancel)
        {
            int channelCount = SessionIO.ChannelCount(s);
            var acc = new RunningStats[channelCount];
            bool filtering = o.Kind == "filter";
            AnalysisOptions appliedFilter = filtering && !s.ProcessingApplied ? o : new AnalysisOptions();
            var filters = new FilterChain[channelCount];
            var plots = new PlotBucket[channelCount];
            long plotBucketSize = Math.Max(1, (last - first + o.MaxPlotPoints / 2 - 1) / (o.MaxPlotPoints / 2));
            for (int c = 0; c < channelCount; c++) { acc[c] = new RunningStats(); filters[c] = new FilterChain(appliedFilter, s.Rate); plots[c] = new PlotBucket(plotBucketSize); }
            var originalPlot = new PlotBucket(plotBucketSize);
            var files = new List<string>();
            string filtered = Path.Combine(dir, "filtered.csv");
            StreamWriter writer = (o.Kind == "filter") ? Csv(filtered) : null;
            long count = 0;
            try
            {
                if (writer != null) { writer.Write("sample_index,time_s"); for (int c = 0; c < channelCount; c++) if (SessionIO.IsChannelEnabled(s, c)) writer.Write("," + SessionIO.ChannelLabel(s, c) + "_V"); writer.WriteLine(); }
                foreach (SampleBlock b in Selected(s, first, last, dcOffsets, cancel))
                    for (int n = 0; n < b.Count; n++)
                    {
                        long index = b.StartIndex + n;
                        if (writer != null) writer.Write(index.ToString(Inv) + "," + Number(index / s.Rate));
                        for (int c = 0; c < channelCount; c++)
                        {
                            if (!SessionIO.IsChannelEnabled(s, c)) continue;
                            if (filtering && c == o.Channel) originalPlot.Add(index / s.Rate, b.Data[n * b.Stride + c]);
                            double y = filters[c].Push(b.Data[n * b.Stride + c]);
                            acc[c].Add(y); plots[c].Add(index / s.Rate, y);
                            if (writer != null) writer.Write("," + Number(y));
                        }
                        if (writer != null) writer.WriteLine();
                        count++;
                    }
            }
            finally { if (writer != null) writer.Dispose(); }
            if (count == 0) throw new InvalidDataException("未读取到样本。");
            if (writer != null) files.Add(filtered);
            var rows = new List<object>();
            var result = new AnalysisResult { Kind = o.Kind };
            string statsFile = Path.Combine(dir, "statistics.csv");
            using (StreamWriter w = Csv(statsFile))
            {
                w.WriteLine("channel,count,mean_V,min_V,max_V,peak_to_peak_V,rms_V,sample_stddev_V,alias,unit");
                for (int c = 0; c < channelCount; c++)
                {
                    var row = acc[c].Summary(); row["channel"] = c; row["channelName"] = SessionIO.ChannelLabel(s, c); row["enabled"] = SessionIO.IsChannelEnabled(s, c); ChannelMetadata.Tag(row, s, c); rows.Add(row);
                    if (!SessionIO.IsChannelEnabled(s, c)) { foreach (string key in new[] { "meanV", "minV", "maxV", "peakToPeakV", "rmsV", "sampleStdDevV" }) row[key] = null; continue; }
                    w.WriteLine(SessionIO.ChannelLabel(s, c) + "," + acc[c].Count + "," + Number(acc[c].Mean) + "," + Number(acc[c].Min) + "," + Number(acc[c].Max) + "," +
                        Number(acc[c].Max - acc[c].Min) + "," + Number(acc[c].Rms) + "," + Number(acc[c].StdDev) + "," + ChannelMetadata.CsvText(ChannelMetadata.Name(s, c)) + "," + ChannelMetadata.CsvText(ChannelMetadata.Unit(s, c)));
                    plots[c].Flush();
                    if (!filtering) result.Series.Add(new AnalysisSeries { Name = SessionIO.ChannelLabel(s, c) + " 已处理", Channel = c, Domain = "time", XLabel = "时间 (s)", YLabel = "电压 (V)", X = plots[c].X.ToArray(), Y = plots[c].Y.ToArray() });
                    else if (c == o.Channel)
                    {
                        originalPlot.Flush();
                        result.Series.Add(new AnalysisSeries { Name = SessionIO.ChannelLabel(s, c) + " 共用处理输入", Channel = c, Domain = "time", XLabel = "时间 (s)", YLabel = "电压 (V)", X = originalPlot.X.ToArray(), Y = originalPlot.Y.ToArray() });
                        result.Series.Add(new AnalysisSeries { Name = SessionIO.ChannelLabel(s, c) + " 滤波", Channel = c, Domain = "time", XLabel = "时间 (s)", YLabel = "电压 (V)", X = plots[c].X.ToArray(), Y = plots[c].Y.ToArray() });
                    }
                }
            }
            files.Add(statsFile);
            var summary = BaseSummary(s, first, count);
            summary["channels"] = rows; summary["filter"] = filtering ? o.Filter : "none";
            summary["filterPolicy"] = "causal streaming; zero initial state; startup transient included in statistics";
            summary["plotPolicy"] = "min/max envelope only; statistics and filtered.csv use every selected sample";
            result.Summary = summary; result.OutputFiles = files.ToArray();
            return result;
        }

        private static AnalysisResult RunSpectrum(SessionInfo s, AnalysisOptions o, string dir, long first, long last, double[] dcOffsets, CancellationToken cancel)
        {
            ChannelProcessingOptions channelSettings = SignalProcessing.Channels(o, SessionIO.ChannelCount(s))[o.Channel];
            int requestedSize = o.FftSize;
            if (o.ChannelSettings != null) foreach (ChannelProcessingOptions channel in o.ChannelSettings)
                if (channel != null && channel.Channel == o.Channel) { requestedSize = channelSettings.FftSize; break; }
            int size = FftResolution.FromSize(requestedSize, last - first);
            if (last - first < 64) throw new ArgumentException("频谱分析至少需要 64 个真实样本；请延长采样窗口或分析时段。");
            var accumulator = new StreamingWelch(s.Rate, size);
            long count = 0; double signalMinimum = Double.PositiveInfinity, signalMaximum = Double.NegativeInfinity;
            var fx = new FilterChain(s.ProcessingApplied ? new AnalysisOptions() : o, s.Rate);
            foreach (SampleBlock b in Selected(s, first, last, dcOffsets, cancel))
                for (int n = 0; n < b.Count; n++)
                {
                    double value = fx.Push(b.Data[b.Stride * n + o.Channel]);
                    accumulator.Add(value, cancel); signalMinimum = Math.Min(signalMinimum, value); signalMaximum = Math.Max(signalMaximum, value);
                    count++;
                }
            WelchResult spectrum = accumulator.Finish();
            if (spectrum.Segments < 1) throw new ArgumentException("当前时段无法形成完整 FFT 段。");
            string path = Path.Combine(dir, "spectrum.csv");
            string alias = ChannelMetadata.Name(s, o.Channel), unit = ChannelMetadata.Unit(s, o.Channel);
            using (StreamWriter w = Csv(path))
            {
                w.WriteLine("frequency_Hz,psd_V2_Hz,psd_dBV2_Hz,alias,unit,psd_unit");
                for (int k = 0; k < spectrum.Frequency.Length; k++)
                    w.WriteLine(Number(spectrum.Frequency[k]) + "," + Number(spectrum.Pxx[k]) + "," + Number(10 * Math.Log10(Math.Max(1e-30, spectrum.Pxx[k]))) + "," + DataCsvText(alias) + "," + DataCsvText(unit) + "," + DataCsvText(ChannelMetadata.PsdUnit(unit)));
            }
            var summary = BaseSummary(s, first, count);
            summary["channel"] = o.Channel; summary["channelName"] = SessionIO.ChannelLabel(s, o.Channel); summary["requestedFftSize"] = requestedSize;
            ChannelMetadata.Tag(summary, s, o.Channel);
            summary["fftSize"] = size; summary["segments"] = spectrum.Segments; summary["window"] = "periodic Hann";
            summary["overlapFraction"] = .5; summary["resolutionHz"] = s.Rate / size;
            summary["detrend"] = "subtract each segment mean"; summary["psdUnits"] = ChannelMetadata.PsdUnit(ChannelMetadata.Unit(s, o.Channel)) + ", one-sided";
            summary["spectrumQuantity"] = "power spectral density; dB values are 10*log10(PSD/(1 configured-unit squared/Hz)); no numeric unit conversion";
            summary["filter"] = o.Filter; summary["sampleSelection"] = "entire explicitly selected time interval; no silent truncation";
            summary["accumulationPolicy"] = "streaming Welch; bounded memory independent of selected duration; incomplete final FFT segment excluded";
            summary["spectralCoveredSamples"] = spectrum.Segments > 0 ? size + (long)(spectrum.Segments - 1) * (size / 2) : 0;
            SetTargetBandFrequency(summary, spectrum, count, signalMinimum, signalMaximum, channelSettings.FrequencyMinimum, channelSettings.FrequencyMaximum);
            summary["frequencyPolicy"] = TargetBandFrequencyPolicy;
            var result = new AnalysisResult { Kind = o.Kind, Summary = summary, OutputFiles = new[] { path } };
            result.Series.Add(new AnalysisSeries { Name = alias + " Welch 功率谱密度", Alias = alias, Unit = unit, Domain = "frequency", Channel = o.Channel, XLabel = "频率 (Hz)", YLabel = ChannelMetadata.PsdLabel(unit), X = spectrum.Frequency, Y = spectrum.Pxx.Select(v => 10 * Math.Log10(Math.Max(1e-30, v))).ToArray() });
            return result;
        }

        private static AnalysisResult RunLockIn(SessionInfo s, AnalysisOptions o, string dir, long first, long last, double[] dcOffsets, CancellationToken cancel)
        {
            double tau = o.Tau > 0 ? o.Tau : Math.Max(.1, 1 / o.Frequency);
            bool external = o.ReferenceMode == "external";
            int window = Math.Max(16, (int)Math.Ceiling(Math.Max(4 / o.Frequency, .02) * s.Rate));
            int hop = Math.Max(window / 4, (int)Math.Ceiling(.02 * s.Rate));
            var ring = new SignalRing(window + hop + 16);
            var lpx = new FourPole(s.Rate, tau); var lpy = new FourPole(s.Rate, tau);
            var rStats = new RunningStats(); var xStats = new RunningStats(); var yStats = new RunningStats();
            var plot = new DecimatedPlot(o.MaxPlotPoints);
            var plotX = new DecimatedPlot(o.MaxPlotPoints);
            var plotY = new DecimatedPlot(o.MaxPlotPoints);
            var plotPhase = new DecimatedPlot(o.MaxPlotPoints);
            long nextFit = first + window; long total = 0; long previousBoundary = first;
            ReferenceEstimate previous = null;
            double warmupStart = Double.NaN;
            long validRows = 0, invalidRows = 0, lockedWindows = 0, rejectedWindows = 0;
            long nextOutput = first;
            long outputStep = Math.Max(1, (long)Math.Round(s.Rate / 10));
            string file = Path.Combine(dir, "lockin.csv");
            string metadataSuffix = "," + ChannelMetadata.CsvText(ChannelMetadata.Name(s, o.Channel)) + "," + ChannelMetadata.CsvText(ChannelMetadata.Unit(s, o.Channel)) + ",\"rms_scaled_components_and_equivalent_R\"";
            using (StreamWriter w = Csv(file))
            {
                w.WriteLine("sample_index,time_s,X_Vrms,Y_Vrms,R_Vrms,phase_deg,reference_frequency_Hz,valid,reason,alias,unit,amplitude_convention");
                foreach (SampleBlock b in Selected(s, first, last, dcOffsets, cancel))
                {
                    for (int i = 0; i < b.Count; i++)
                    {
                        long index = b.StartIndex + i;
                        int signalIndex = b.Stride * i + o.Channel, referenceIndex = b.Stride * i + o.ReferenceChannel;
                        ring.Add(index, b.Data[signalIndex], b.Data[referenceIndex],
                            b.Clipped == null ? (o.Channel < 4 && Math.Abs(b.Data[signalIndex]) >= 10) : b.Clipped[signalIndex],
                            b.Clipped == null ? (o.ReferenceChannel < 4 && Math.Abs(b.Data[referenceIndex]) >= 10) : b.Clipped[referenceIndex]); total++;
                        if (index + 1 < nextFit) continue;
                        cancel.ThrowIfCancellationRequested();
                        ReferenceEstimate current = ReferenceEstimator.Estimate(ring, index + 1 - window, window, s.Rate, o, previous);
                        current.Center = index + 1 - window / 2.0;
                        if (external) current.Phase += o.ReferencePhaseDegrees * Math.PI / 180;
                        if (!external)
                        {
                            current.Valid = true; current.Frequency = o.Frequency;
                            current.Phase = 2 * Math.PI * o.Frequency * (current.Center - first) / s.Rate + o.ReferencePhaseDegrees * Math.PI / 180;
                            current.Reason = "";
                        }
                        if (!current.SignalValid) { current.Valid = false; current.Reason = "signal_clipped"; }
                        if (previous != null && previous.Valid && current.Valid && external)
                        {
                            double predicted = previous.Phase + 2 * Math.PI * (previous.Frequency + current.Frequency) * .5 * (current.Center - previous.Center) / s.Rate;
                            current.Phase += 2 * Math.PI * Math.Round((predicted - current.Phase) / (2 * Math.PI));
                            if (Math.Abs(current.Phase - predicted) > Math.PI / 4) { current.Valid = false; current.Reason = "reference_phase_inconsistent"; }
                        }
                        if (current.Valid) lockedWindows++; else rejectedWindows++;
                        long boundary = (long)Math.Ceiling(current.Center);
                        if (previous == null)
                        {
                            AddLockInGap(first / s.Rate, plot, plotX, plotY, plotPhase);
                            WriteInvalid(w, first, boundary, s.Rate, outputStep, ref nextOutput, "reference_acquiring", ref invalidRows, metadataSuffix);
                        }
                        else
                        {
                            bool referenceValid = previous.Valid && current.Valid;
                            if (!referenceValid)
                            {
                                AddLockInGap(previousBoundary / s.Rate, plot, plotX, plotY, plotPhase);
                                WriteInvalid(w, previousBoundary, boundary, s.Rate, outputStep, ref nextOutput,
                                    current.Valid ? "reference_reacquiring" : current.Reason, ref invalidRows, metadataSuffix);
                                lpx.Reset(); lpy.Reset(); warmupStart = Double.NaN;
                            }
                            else
                            {
                                if (Double.IsNaN(warmupStart)) warmupStart = previousBoundary / s.Rate;
                                for (long n = previousBoundary; n < boundary; n++)
                                {
                                    double u = (n - previous.Center) / (current.Center - previous.Center);
                                    double phase = previous.Phase + u * (current.Phase - previous.Phase);
                                    double dc = previous.SignalDc + u * (current.SignalDc - previous.SignalDc);
                                    double signal = ring.Signal(n) - dc;
                                    double xv = lpx.Push(Math.Sqrt(2) * signal * Math.Cos(phase));
                                    double yv = lpy.Push(-Math.Sqrt(2) * signal * Math.Sin(phase));
                                    if (n < nextOutput) continue;
                                    double rv = Math.Sqrt(xv * xv + yv * yv);
                                    double pv = Math.Atan2(yv, xv) * 180 / Math.PI;
                                    bool phaseDefined = rv > 1e-12;
                                    double fv = previous.Frequency + u * (current.Frequency - previous.Frequency);
                                    bool settled = n / s.Rate - warmupStart >= 10 * tau;
                                    w.WriteLine(n.ToString(Inv) + "," + Number(n / s.Rate) + "," + Number(xv) + "," + Number(yv) + "," + Number(rv) + "," + (phaseDefined ? Number(pv) : "") + "," + Number(fv) + "," + (settled ? "1," : "0,filter_settling") + metadataSuffix);
                                    if (settled)
                                    {
                                        validRows++; rStats.Add(rv); xStats.Add(xv); yStats.Add(yv);
                                        double time = n / s.Rate;
                                        plot.Add(time, rv); plotX.Add(time, xv); plotY.Add(time, yv); plotPhase.Add(time, phaseDefined ? pv : Double.NaN);
                                    }
                                    else invalidRows++;
                                    nextOutput += outputStep;
                                }
                            }
                        }
                        previousBoundary = boundary; previous = current; nextFit += hop;
                    }
                }
                WriteInvalid(w, previousBoundary, first + total, s.Rate, outputStep, ref nextOutput, "reference_tail_without_future_window", ref invalidRows, metadataSuffix);
                AddLockInGap(previousBoundary / s.Rate, plot, plotX, plotY, plotPhase);
            }
            var summary = BaseSummary(s, first, total);
            summary["channel"] = o.Channel; summary["channelName"] = SessionIO.ChannelLabel(s, o.Channel); summary["referenceChannel"] = external ? (object)o.ReferenceChannel : null;
            ChannelMetadata.Tag(summary, s, o.Channel);
            summary["referenceChannelName"] = external ? SessionIO.ChannelLabel(s, o.ReferenceChannel) : null;
            summary["referenceAlias"] = external ? ChannelMetadata.Name(s, o.ReferenceChannel) : null;
            summary["referenceUnit"] = external ? ChannelMetadata.Unit(s, o.ReferenceChannel) : null;
            summary["referenceMode"] = o.ReferenceMode; summary["nominalFrequencyHz"] = o.Frequency;
            summary["searchLowHz"] = external ? (object)(o.Frequency * (1 - o.SearchFraction)) : null;
            summary["searchHighHz"] = external ? (object)Math.Min(s.Rate * .45, o.Frequency * (1 + o.SearchFraction)) : null;
            summary["tauPerPoleSeconds"] = tau; summary["lowPassOrder"] = 4;
            summary["total3dBBandwidthHz"] = Math.Sqrt(Math.Pow(2, .25) - 1) / (2 * Math.PI * tau);
            summary["settling99PercentSeconds"] = 10 * tau;
            summary["referenceWindowSeconds"] = window / s.Rate;
            summary["maximumReferenceLatencySeconds"] = (window * .5 + hop) / s.Rate;
            summary["outputRateHz"] = s.Rate / outputStep;
            summary["validRows"] = validRows; summary["invalidRows"] = invalidRows;
            summary["acceptedReferenceWindows"] = lockedWindows; summary["rejectedReferenceWindows"] = rejectedWindows;
            summary["amplitudeConvention"] = "X/Y are signed RMS-scaled components; R=sqrt(X^2+Y^2) is target-carrier-equivalent RMS in amplitudeUnit (A/sqrt(2) for a settled A*cos tone), not broadband waveform RMS; positive phase means signal leads cosine reference";
            summary["averagingConvention"] = "RMeanVrms is the arithmetic mean of R over valid outputs, not sqrt(mean(X)^2+mean(Y)^2); meanVectorPhaseDegrees is atan2(mean(Y),mean(X))";
            summary["referenceMethod"] = external ? "bounded sine/DC least-squares fit, phase interpolation; >=10 dB fit SNR, local envelope survival and <=45 degree phase innovation" : "internal numerical cos/sin; phase starts at selected interval";
            summary["referenceQualityPolicy"] = "whole-window and local-envelope tests; rapid chirp/AM may be rejected; valid is not a calibrated phase-uncertainty bound";
            summary["phasePolicy"] = "undefined below 1e-12 in configured amplitudeUnit numerical zero: CSV blank, summary null, phase plot gap; R remains a valid measurement";
            summary["dcPolicy"] = "joint constant/cos/sin fit per signal window; interpolate constant before mixing";
            summary["timeFilterPolicy"] = (o.Coupling == "ac" ? "complete-window channel mean removed before lock-in; " : "original channel voltage; ") +
                "separate time-domain Filter option is not applied; clipping checked on raw input";
            summary["RMeanVrms"] = rStats.Count > 0 ? (object)rStats.Mean : null;
            summary["RStdDevVrms"] = rStats.Count > 1 ? (object)rStats.StdDev : null;
            summary["XMeanVrms"] = xStats.Count > 0 ? (object)xStats.Mean : null;
            summary["YMeanVrms"] = yStats.Count > 0 ? (object)yStats.Mean : null;
            summary["meanVectorPhaseDegrees"] = xStats.Count > 0 && Math.Sqrt(xStats.Mean * xStats.Mean + yStats.Mean * yStats.Mean) > 1e-12 ? (object)(Math.Atan2(yStats.Mean, xStats.Mean) * 180 / Math.PI) : null;
            summary["warning"] = tau < 1 / o.Frequency ? "时间常数短于一个载波周期，低频/DC/2f 残余纹波可能明显。" : "锁相 R 是等效 RMS 标度的有噪声模长，弱信号接近零时存在正偏差；valid=0 不用于统计。";
            var result = new AnalysisResult { Kind = "lockin", Summary = summary, OutputFiles = new[] { file } };
            result.Series.Add(new AnalysisSeries { Name = "锁相 R（等效有效值）", XLabel = "时间 (s)", YLabel = "R / Vrms", X = plot.X.ToArray(), Y = plot.Y.ToArray() });
            result.Series.Add(new AnalysisSeries { Name = "锁相同相 X", XLabel = "时间 (s)", YLabel = "X (Vrms)", X = plotX.X.ToArray(), Y = plotX.Y.ToArray() });
            result.Series.Add(new AnalysisSeries { Name = "锁相正交 Y", XLabel = "时间 (s)", YLabel = "Y (Vrms)", X = plotY.X.ToArray(), Y = plotY.Y.ToArray() });
            result.Series.Add(new AnalysisSeries { Name = "锁相相位", XLabel = "时间 (s)", YLabel = "相位 (°)", X = plotPhase.X.ToArray(), Y = plotPhase.Y.ToArray() });
            return result;
        }

        private static void AddLockInGap(double time, params DecimatedPlot[] plots)
        {
            foreach (DecimatedPlot p in plots) p.Add(time, Double.NaN);
        }

        private static void WriteInvalid(StreamWriter writer, long start, long end, double rate, long step, ref long next, string reason, ref long count, string metadataSuffix)
        {
            if (next < start) next = start;
            for (; next < end; next += step) { writer.WriteLine(next.ToString(Inv) + "," + Number(next / rate) + ",,,,,,0," + reason + metadataSuffix); count++; }
        }
    }

    internal sealed class RunningStats
    {
        internal long Count;
        internal double Mean, M2, Min = Double.PositiveInfinity, Max = Double.NegativeInfinity;
        internal void Add(double x)
        {
            Count++; double d = x - Mean; Mean += d / Count; M2 += d * (x - Mean);
            Min = Math.Min(Min, x); Max = Math.Max(Max, x);
        }
        internal double StdDev { get { return Count > 1 ? Math.Sqrt(Math.Max(0, M2 / (Count - 1))) : 0; } }
        internal double Rms { get { return Count > 0 ? Math.Sqrt(Math.Max(0, M2 / Count + Mean * Mean)) : 0; } }
        internal Dictionary<string, object> Summary()
        {
            return new Dictionary<string, object> { { "count", Count }, { "meanV", Mean }, { "minV", Count > 0 ? (object)Min : null }, { "maxV", Count > 0 ? (object)Max : null }, { "peakToPeakV", Count > 0 ? (object)(Max - Min) : null }, { "rmsV", Rms }, { "sampleStdDevV", StdDev } };
        }
    }

    internal sealed class PlotBucket
    {
        private readonly long size; private long count; private double min, max, minX, maxX;
        internal readonly List<double> X = new List<double>(); internal readonly List<double> Y = new List<double>();
        internal PlotBucket(long size) { this.size = size; }
        internal void Add(double x, double y)
        {
            if (count == 0) { min = max = y; minX = maxX = x; }
            if (y < min) { min = y; minX = x; } if (y > max) { max = y; maxX = x; }
            count++; if (count == size) Flush();
        }
        internal void Flush()
        {
            if (count == 0) return;
            if (minX <= maxX) { X.Add(minX); Y.Add(min); if (maxX != minX) { X.Add(maxX); Y.Add(max); } }
            else { X.Add(maxX); Y.Add(max); X.Add(minX); Y.Add(min); } count = 0;
        }
    }

    internal sealed class DecimatedPlot
    {
        internal readonly List<double> X = new List<double>(); internal readonly List<double> Y = new List<double>();
        private readonly int limit; private long seen, stride = 1;
        internal DecimatedPlot(int limit) { this.limit = limit; }
        internal void Add(double x, double y)
        {
            long index = seen++;
            if (Double.IsNaN(y) && Y.Count > 0 && Double.IsNaN(Y[Y.Count - 1])) return;
            if (index % stride != 0 && !Double.IsNaN(y)) return;
            X.Add(x); Y.Add(y);
            if (X.Count <= limit) return;
            for (int i = 0, j = 0; i < X.Count; i += 2, j++)
            {
                int chosen = i + 1 < X.Count && Double.IsNaN(Y[i + 1]) ? i + 1 : i;
                X[j] = X[chosen]; Y[j] = Y[chosen];
            }
            int keep = (X.Count + 1) / 2; X.RemoveRange(keep, X.Count - keep); Y.RemoveRange(keep, Y.Count - keep); stride *= 2;
        }
    }

    internal sealed class Biquad
    {
        private double b0, b1, b2, a1, a2, z1, z2;
        internal Biquad(string kind, double cutoff, double rate, double q)
        {
            if (!AnalysisEngine.Finite(cutoff) || cutoff <= 0 || cutoff >= rate * .5) throw new ArgumentException("滤波截止频率必须位于 0 与 Nyquist 频率之间。");
            if (!AnalysisEngine.Finite(q) || q <= 0) throw new ArgumentException("滤波 Q 必须大于 0。");
            double w = 2 * Math.PI * cutoff / rate, c = Math.Cos(w), alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
            if (kind == "lowpass") { b0 = (1 - c) / 2; b1 = 1 - c; b2 = b0; }
            else if (kind == "highpass") { b0 = (1 + c) / 2; b1 = -(1 + c); b2 = b0; }
            else { b0 = 1; b1 = -2 * c; b2 = 1; }
            a1 = -2 * c / a0; a2 = (1 - alpha) / a0; b0 /= a0; b1 /= a0; b2 /= a0;
        }
        internal double Push(double x) { double y = b0 * x + z1; z1 = b1 * x - a1 * y + z2; z2 = b2 * x - a2 * y; return y; }
    }

    internal sealed class FilterChain
    {
        private readonly List<Biquad> stages = new List<Biquad>();
        internal FilterChain(AnalysisOptions o, double rate)
        {
            string kind = (o.Filter ?? "none").ToLowerInvariant();
            if (kind == "none") return;
            if (kind == "bandpass")
            {
                if (o.Cutoff >= o.HighCutoff) throw new ArgumentException("带通下限必须小于上限。");
                stages.Add(new Biquad("highpass", o.Cutoff, rate, Math.Sqrt(.5))); stages.Add(new Biquad("lowpass", o.HighCutoff, rate, Math.Sqrt(.5)));
            }
            else if (kind == "lowpass" || kind == "highpass" || kind == "notch") stages.Add(new Biquad(kind, o.Cutoff, rate, kind == "notch" ? o.NotchQ : Math.Sqrt(.5)));
            else throw new ArgumentException("未知滤波器: " + kind);
        }
        internal double Push(double x) { foreach (Biquad stage in stages) x = stage.Push(x); return x; }
    }

    internal sealed class FourPole
    {
        private readonly double alpha; private readonly double[] state = new double[4];
        internal FourPole(double rate, double tau) { alpha = 1 - Math.Exp(-1 / (rate * tau)); }
        internal double Push(double x) { for (int i = 0; i < 4; i++) { state[i] += alpha * (x - state[i]); x = state[i]; } return x; }
        internal void Reset() { Array.Clear(state, 0, state.Length); }
    }

    internal sealed class WelchResult
    {
        internal double[] Frequency, Pxx; internal int Segments;
    }

    internal sealed class StreamingWelch
    {
        private readonly double rate;
        private readonly int size;
        private readonly double[] x, window, re, im, power;
        private readonly double energy;
        private int used, segments;
        internal StreamingWelch(double rate, int size)
        {
            this.rate = rate; this.size = size; x = new double[size]; window = new double[size];
            re = new double[size]; im = new double[size]; power = new double[size / 2 + 1];
            for (int i = 0; i < size; i++)
            {
                window[i] = .5 - .5 * Math.Cos(2 * Math.PI * i / size);
                energy += window[i] * window[i];
            }
        }
        internal void Add(double value, CancellationToken cancel)
        {
            x[used++] = value;
            if (used != size) return;
            cancel.ThrowIfCancellationRequested();
            double mean = 0;
            for (int i = 0; i < size; i++) mean += x[i];
            mean /= size;
            for (int i = 0; i < size; i++) { re[i] = (x[i] - mean) * window[i]; im[i] = 0; }
            Welch.Fft(re, im);
            for (int k = 0; k < power.Length; k++)
                power[k] += (re[k] * re[k] + im[k] * im[k]) * ((k == 0 || k == size / 2 ? 1 : 2) / (rate * energy));
            segments++;
            Array.Copy(x, size / 2, x, 0, size / 2); used = size / 2;
        }
        internal WelchResult Finish()
        {
            var result = new WelchResult { Frequency = new double[power.Length], Pxx = new double[power.Length], Segments = segments };
            for (int k = 0; k < power.Length; k++)
            {
                result.Frequency[k] = rate * k / size;
                result.Pxx[k] = segments > 0 ? power[k] / segments : 0;
            }
            return result;
        }
    }

    internal static class Welch
    {
        internal static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit;
                if (i < j) { double t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double wr = Math.Cos(-2 * Math.PI / len), wi = Math.Sin(-2 * Math.PI / len);
                for (int start = 0; start < n; start += len)
                {
                    double ar = 1, ai = 0;
                    for (int j = 0; j < len / 2; j++)
                    {
                        int a = start + j, b = a + len / 2;
                        double br = re[b] * ar - im[b] * ai, bi = re[b] * ai + im[b] * ar;
                        re[b] = re[a] - br; im[b] = im[a] - bi; re[a] += br; im[a] += bi;
                        double next = ar * wr - ai * wi; ai = ar * wi + ai * wr; ar = next;
                    }
                }
            }
        }
    }

    internal sealed class SignalRing
    {
        private readonly double[] signal, reference; private long first = -1, last = -1;
        private readonly bool[] signalClipped, referenceClipped;
        internal SignalRing(int capacity) { signal = new double[capacity]; reference = new double[capacity]; signalClipped = new bool[capacity]; referenceClipped = new bool[capacity]; }
        internal void Add(long index, double x, double r, bool xClipped, bool rClipped)
        {
            if (last >= 0 && index != last + 1) throw new InvalidDataException("锁相输入不连续。");
            int p = (int)(index % signal.Length); signal[p] = x; reference[p] = r; last = index;
            signalClipped[p] = xClipped; referenceClipped[p] = rClipped;
            if (first < 0) first = index; first = Math.Max(first, last - signal.Length + 1);
        }
        internal double Signal(long index) { Check(index); return signal[(int)(index % signal.Length)]; }
        internal double Reference(long index) { Check(index); return reference[(int)(index % signal.Length)]; }
        internal bool SignalClipped(long index) { Check(index); return signalClipped[(int)(index % signal.Length)]; }
        internal bool ReferenceClipped(long index) { Check(index); return referenceClipped[(int)(index % signal.Length)]; }
        private void Check(long n) { if (n < first || n > last) throw new InvalidOperationException("锁相环形缓冲区范围错误。"); }
    }

    internal sealed class SineFit
    {
        internal double Frequency, Dc, Cos, Sin, Residual;
        internal double Phase { get { return Math.Atan2(-Sin, Cos); } }
        internal double Peak { get { return Math.Sqrt(Cos * Cos + Sin * Sin); } }
    }

    internal sealed class ReferenceEstimate
    {
        internal double Center, Frequency, Phase, SignalDc;
        internal bool Valid;
        internal bool SignalValid = true;
        internal string Reason = "reference_weak_or_non_sinusoidal";
    }

    internal static class ReferenceEstimator
    {
        internal static ReferenceEstimate Estimate(SignalRing ring, long start, int length, double rate, AnalysisOptions o, ReferenceEstimate previous)
        {
            double low = o.Frequency * (1 - o.SearchFraction), high = Math.Min(rate * .45, o.Frequency * (1 + o.SearchFraction));
            int decimate = Math.Max(1, (int)Math.Floor(rate / (64 * high)));
            int count = (length + decimate - 1) / decimate;
            var t = new double[count]; var signal = new double[count]; var reference = new double[count];
            bool clipped = false, signalClipped = false; double center = start + length / 2.0;
            for (int i = 0; i < count; i++)
            {
                int a = i * decimate, z = Math.Min(length, a + decimate);
                double sx = 0, sr = 0;
                for (int j = a; j < z; j++)
                {
                    double raw = ring.Reference(start + j), input = ring.Signal(start + j);
                    sx += input; sr += raw;
                    if (ring.ReferenceClipped(start + j)) clipped = true;
                    if (ring.SignalClipped(start + j)) signalClipped = true;
                }
                signal[i] = sx / (z - a); reference[i] = sr / (z - a);
                t[i] = (start + (a + z - 1) * .5 - center) / rate;
            }
            if (o.ReferenceMode == "internal") return new ReferenceEstimate { SignalDc = Fit(t, signal, o.Frequency).Dc, Valid = true, Frequency = o.Frequency, SignalValid = !signalClipped };
            if (previous != null && previous.Valid)
            {
                double half = Math.Max(.01 * previous.Frequency, rate / length);
                low = Math.Max(low, previous.Frequency - half); high = Math.Min(high, previous.Frequency + half);
            }
            SineFit best = Search(t, reference, low, high, length / rate);
            double signalPower = best.Peak * best.Peak / 2;
            double noisePower = Math.Max(1e-24, best.Residual / Math.Max(1, count - 4));
            double snr = 10 * Math.Log10(Math.Max(1e-30, signalPower / noisePower));
            bool boundary = Math.Abs(best.Frequency - low) < 1e-6 * Math.Max(1, best.Frequency) || Math.Abs(best.Frequency - high) < 1e-6 * Math.Max(1, best.Frequency);
            bool dropout = HasLocalDropout(t, reference, best);
            return new ReferenceEstimate {
                Frequency = best.Frequency, Phase = best.Phase, SignalDc = Fit(t, signal, best.Frequency).Dc,
                Valid = !clipped && !boundary && !dropout && best.Peak > 1e-9 && snr >= 10, SignalValid = !signalClipped,
                Reason = clipped ? "reference_clipped" : boundary ? "reference_at_search_boundary" : dropout ? "reference_local_dropout" : "reference_weak_or_non_sinusoidal"
            };
        }

        private static bool HasLocalDropout(double[] time, double[] data, SineFit fit)
        {
            if (time.Length < 8 || fit.Peak <= 1e-9) return true;
            double spacing = (time[time.Length - 1] - time[0]) / (time.Length - 1);
            int bin = Math.Max(3, (int)Math.Floor(1 / (16 * fit.Frequency * spacing)));
            // Overlap local windows to catch a short outage spanning adjacent bins.
            for (int start = 0; start + bin <= time.Length; start += Math.Max(1, bin / 2))
            {
                double actual = 0, predicted = 0;
                for (int i = start; i < start + bin; i++)
                {
                    double p = fit.Cos * Math.Cos(2 * Math.PI * fit.Frequency * time[i]) + fit.Sin * Math.Sin(2 * Math.PI * fit.Frequency * time[i]);
                    double observed = data[i] - fit.Dc;
                    actual += observed * observed; predicted += p * p;
                }
                if (predicted > bin * fit.Peak * fit.Peak * .001 && actual < predicted * .01) return true;
            }
            return false;
        }

        internal static SineFit Search(double[] t, double[] y, double low, double high, double seconds)
        {
            int steps = Math.Max(2, (int)Math.Ceiling((high - low) * 8 * seconds));
            double step = (high - low) / steps, bestFrequency = low, bestError = Double.PositiveInfinity;
            for (int i = 0; i <= steps; i++)
            {
                double f = low + i * step; SineFit fit = Fit(t, y, f);
                if (fit.Residual < bestError) { bestError = fit.Residual; bestFrequency = f; }
            }
            double a = Math.Max(low, bestFrequency - step), b = Math.Min(high, bestFrequency + step);
            double ratio = (Math.Sqrt(5) - 1) / 2;
            double c = b - ratio * (b - a), d = a + ratio * (b - a);
            double ec = Fit(t, y, c).Residual, ed = Fit(t, y, d).Residual;
            for (int i = 0; i < 45; i++)
            {
                if (ec < ed) { b = d; d = c; ed = ec; c = b - ratio * (b - a); ec = Fit(t, y, c).Residual; }
                else { a = c; c = d; ec = ed; d = a + ratio * (b - a); ed = Fit(t, y, d).Residual; }
            }
            return Fit(t, y, (a + b) / 2);
        }

        internal static SineFit Fit(double[] t, double[] y, double frequency)
        {
            double n = t.Length, cs = 0, ss = 0, cc = 0, sn = 0, sc = 0, sy = 0, cy = 0, siny = 0;
            for (int i = 0; i < t.Length; i++)
            {
                double angle = 2 * Math.PI * frequency * t[i], c = Math.Cos(angle), s = Math.Sin(angle), v = y[i];
                cs += c; ss += s; cc += c * c; sn += s * s; sc += s * c; sy += v; cy += c * v; siny += s * v;
            }
            double[,] matrix = { { n, cs, ss, sy }, { cs, cc, sc, cy }, { ss, sc, sn, siny } };
            for (int p = 0; p < 3; p++)
            {
                int pivot = p; for (int j = p + 1; j < 3; j++) if (Math.Abs(matrix[j, p]) > Math.Abs(matrix[pivot, p])) pivot = j;
                if (Math.Abs(matrix[pivot, p]) < 1e-12) throw new InvalidOperationException("正弦拟合矩阵病态，参考窗口/频率不足。");
                for (int k = p; k < 4; k++) { double temp = matrix[p, k]; matrix[p, k] = matrix[pivot, k]; matrix[pivot, k] = temp; }
                double divisor = matrix[p, p]; for (int k = p; k < 4; k++) matrix[p, k] /= divisor;
                for (int j = 0; j < 3; j++) if (j != p) { double multiplier = matrix[j, p]; for (int k = p; k < 4; k++) matrix[j, k] -= multiplier * matrix[p, k]; }
            }
            double dc = matrix[0, 3], a = matrix[1, 3], b = matrix[2, 3];
            // Explicit residual sum avoids catastrophic cancellation with large DC offsets and weak tones.
            double residual = 0;
            for (int i = 0; i < t.Length; i++) { double angle = 2 * Math.PI * frequency * t[i]; double e = y[i] - dc - a * Math.Cos(angle) - b * Math.Sin(angle); residual += e * e; }
            return new SineFit { Frequency = frequency, Dc = dc, Cos = a, Sin = b, Residual = residual };
        }
    }
}
