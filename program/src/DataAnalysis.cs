using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace Ni9239
{
    public sealed class ChannelProcessingOptions
    {
        public int Channel;
        // null means omitted by an older configuration; empty explicitly restores default.
        public string Alias, Unit;
        public bool Enabled = true;
        public string Coupling = "";
        public string Filter = "none";
        public double Cutoff = 1000, HighCutoff = 5000, NotchQ = 30;
        public int FftSize = 4096;
        public double FrequencyMinimum = 1, FrequencyMaximum = 100;
    }

    public static class FftResolution
    {
        public const int MinimumSize = 64, MaximumSize = 1048576;

        private static int Limit(long availableSamples)
        {
            if (availableSamples <= 0) return MaximumSize;
            int limit = MinimumSize;
            while (limit < MaximumSize && (long)limit * 2 <= availableSamples) limit *= 2;
            return limit;
        }

        public static int FromSize(int requested, long availableSamples)
        {
            int limit = Limit(availableSamples), lower = MinimumSize;
            while (lower < limit && lower * 2 <= requested) lower *= 2;
            int upper = Math.Min(limit, lower * 2);
            return Math.Abs((long)requested - lower) <= Math.Abs((long)requested - upper) ? lower : upper;
        }

        public static int FromResolution(double rate, double requestedHz, long availableSamples)
        {
            if (!AnalysisEngine.Finite(rate) || rate <= 0 || !AnalysisEngine.Finite(requestedHz) || requestedHz <= 0)
                throw new ArgumentException("采样率和目标频率分辨率必须为正数。");
            int limit = Limit(availableSamples), chosen = MinimumSize;
            double distance = Double.PositiveInfinity;
            for (int size = MinimumSize; size <= limit; size *= 2)
            {
                double current = Math.Abs(rate / size - requestedHz);
                if (current < distance) { chosen = size; distance = current; }
                if (size == MaximumSize) break;
            }
            return chosen;
        }

        public static double ActualHz(double rate, int size)
        {
            if (!AnalysisEngine.Finite(rate) || rate <= 0 || size < MinimumSize || size > MaximumSize || (size & (size - 1)) != 0)
                throw new ArgumentException("实际采样率或 FFT 点数无效。");
            return rate / size;
        }
    }

    public static partial class AnalysisEngine
    {
        private static ChannelProcessingOptions[] DataChannels(AnalysisOptions options, int channelCount)
        {
            return SignalProcessing.Channels(options, channelCount);
        }
        private static string DataCsvText(string value) { return "\"" + (value ?? "").Replace("\"", "\"\"") + "\""; }
        private const string TargetBandFrequencyPolicy = "frequencyHz and compatible peakFrequencyHz identify the highest positive finite non-DC Welch PSD bin within the channel's inclusive FrequencyMinimum/FrequencyMaximum target band; no interpolation or zero padding; ties select the lower bin; unavailable results are null with frequencyValid=false and frequencyReason";
        private static void SetTargetBandFrequency(IDictionary<string, object> result, WelchResult spectrum, long sampleCount,
            double signalMinimum, double signalMaximum, double bandMinimum, double bandMaximum)
        {
            result["frequencyHz"] = result["peakFrequencyHz"] = result["frequencyPeakPsd"] = null;
            result["frequencyValid"] = false; result["frequencyMinimumHz"] = bandMinimum; result["frequencyMaximumHz"] = bandMaximum;
            result["frequencyBinsInBand"] = 0;
            string status = "valid", reason = ""; int peak = -1, bins = 0;
            if (!Finite(bandMinimum) || !Finite(bandMaximum) || bandMinimum < 0 || bandMaximum <= bandMinimum)
            { status = "invalid_frequency_band"; reason = "目标频段无效：下限须非负，上限须大于下限。"; }
            else if (sampleCount < FftResolution.MinimumSize)
            { status = "insufficient_samples"; reason = "真实样本不足 64 个，不能得到目标频段谱峰。"; }
            else if (spectrum == null || spectrum.Segments < 1)
            { status = "no_complete_welch_segment"; reason = "没有完整的 Welch FFT 数据段。"; }
            else
            {
                for (int k = 1; k < spectrum.Frequency.Length; k++)
                    if (spectrum.Frequency[k] >= bandMinimum && spectrum.Frequency[k] <= bandMaximum)
                    {
                        bins++;
                        if (Finite(spectrum.Pxx[k]) && spectrum.Pxx[k] > 0 && (peak < 0 || spectrum.Pxx[k] > spectrum.Pxx[peak])) peak = k;
                    }
                result["frequencyBinsInBand"] = bins;
                if (bins == 0)
                { status = "no_bin_in_band"; reason = "目标频段内没有真实非直流 FFT 频点；请扩大频段或提高频率分辨率。"; }
                else if (signalMaximum <= signalMinimum)
                { status = "constant_input"; reason = "输入为常量，目标频段内没有可用交流谱峰。"; }
                else if (peak < 0)
                { status = "no_positive_power_in_band"; reason = "目标频段内没有有限正功率谱峰。"; }
                else
                {
                    result["frequencyHz"] = result["peakFrequencyHz"] = spectrum.Frequency[peak];
                    result["frequencyPeakPsd"] = spectrum.Pxx[peak]; result["frequencyValid"] = true;
                }
            }
            result["frequencyStatus"] = status; result["frequencyReason"] = reason;
        }

        private static AnalysisResult RunDataAnalysis(SessionInfo session, AnalysisOptions options, string directory,
            long first, long last, double[] dcOffsets, CancellationToken cancel)
        {
            long count = last - first;
            int channelCount = SessionIO.ChannelCount(session);
            ChannelProcessingOptions[] settings = DataChannels(options, channelCount);
            ChannelProcessingOptions[] applied = SignalProcessing.Channels(SignalProcessing.AppliedOptions(session), channelCount);
            var required = new bool[channelCount];
            if (options.MetricChannels != null) foreach (int c in options.MetricChannels)
            {
                if (c < 0 || c >= channelCount) throw new ArgumentException("耦合图请求了不存在的通道。");
                required[c] = true;
            }
            for (int c = 0; c < channelCount; c++)
            {
                settings[c].Filter = applied[c].Enabled ? applied[c].Filter : "none";
                settings[c].Coupling = applied[c].Coupling;
                settings[c].Cutoff = applied[c].Cutoff; settings[c].HighCutoff = applied[c].HighCutoff;
                settings[c].NotchQ = applied[c].NotchQ;
            }
            var statistics = new RunningStats[channelCount];
            var timePlots = new PlotBucket[channelCount];
            var spectra = new StreamingWelch[channelCount];
            var spectrumErrors = new string[channelCount];
            var sizes = new int[channelCount];
            bool[] captured = EnabledMask(session), enabled = new bool[channelCount], compute = new bool[channelCount];
            long bucketSize = Math.Max(1, (count + options.MaxPlotPoints / 2 - 1) / (options.MaxPlotPoints / 2));
            for (int c = 0; c < channelCount; c++)
            {
                cancel.ThrowIfCancellationRequested();
                enabled[c] = captured[c] && settings[c].Enabled;
                compute[c] = captured[c] && (enabled[c] || required[c]);
                statistics[c] = new RunningStats();
                if (enabled[c]) timePlots[c] = new PlotBucket(bucketSize);
                sizes[c] = FftResolution.FromSize(settings[c].FftSize, count);
                if (!compute[c]) continue;
                if (count < FftResolution.MinimumSize) spectrumErrors[c] = "至少需要 64 个真实样本才能计算频谱；未进行补零。";
                else spectra[c] = new StreamingWelch(session.Rate, sizes[c]);
            }

            string processedFile = Path.Combine(directory, "processed.csv");
            long processed = 0;
            using (StreamWriter writer = options.StoreTimeSeriesCsv ? Csv(processedFile) : null)
            {
                if (writer != null) { writer.Write("sample_index,time_s"); for (int c = 0; c < channelCount; c++) if (enabled[c]) writer.Write("," + SessionIO.ChannelLabel(session, c) + "_processed_V"); writer.WriteLine(); }
                foreach (SampleBlock block in Selected(session, first, last, dcOffsets, cancel))
                {
                    cancel.ThrowIfCancellationRequested();
                    for (int n = 0; n < block.Count; n++)
                    {
                        long index = block.StartIndex + n; double time = index / session.Rate;
                        if (writer != null) writer.Write(index.ToString(Inv) + "," + Number(time));
                        for (int c = 0; c < channelCount; c++)
                        {
                            if (!compute[c]) continue;
                            // Shared preprocessing has already applied coupling/filter exactly once.
                            double value = block.Data[n * block.Stride + c];
                            if (!Finite(value)) throw new InvalidDataException(SessionIO.ChannelLabel(session, c) + " 处理后数据出现非有限值。");
                            statistics[c].Add(value);
                            if (timePlots[c] != null) timePlots[c].Add(time, value);
                            if (spectra[c] != null) spectra[c].Add(value, cancel);
                            if (writer != null && enabled[c]) writer.Write("," + Number(value));
                        }
                        if (writer != null) writer.WriteLine(); processed++;
                    }
                }
            }
            if (processed != count) throw new InvalidDataException("处理的样本数量与所选时段不符。");

            var result = new AnalysisResult { Kind = "data" };
            var rows = new List<object>(); var metricRows = new List<object>();
            string statisticsFile = Path.Combine(directory, "statistics.csv"), spectrumFile = Path.Combine(directory, "spectrum.csv");
            using (StreamWriter statsWriter = Csv(statisticsFile))
            using (StreamWriter spectrumWriter = Csv(spectrumFile))
            {
                statsWriter.WriteLine("channel,count,mean_V,rms_V,sample_stddev_V,min_V,max_V,peak_to_peak_V,filter,fft_size,resolution_Hz,segments,enabled,valid,frequency_Hz,frequency_valid,frequency_reason,frequency_status,frequency_min_Hz,frequency_max_Hz,alias,unit");
                spectrumWriter.WriteLine("channel,frequency_Hz,psd_V2_Hz,psd_dBV2_Hz,alias,unit,psd_unit");
                for (int c = 0; c < channelCount; c++)
                {
                    cancel.ThrowIfCancellationRequested();
                    ChannelProcessingOptions channel = settings[c]; RunningStats accumulator = statistics[c];
                    string alias = ChannelMetadata.Name(session, c), unit = ChannelMetadata.Unit(session, c);
                    Dictionary<string, object> metric = accumulator.Summary();
                    metric["channel"] = c; metric["channelName"] = SessionIO.ChannelLabel(session, c);
                    ChannelMetadata.Tag(metric, session, c);
                    metric["filter"] = channel.Filter; metric["coupling"] = channel.Coupling;
                    metric["captured"] = captured[c]; metric["enabled"] = compute[c]; metric["valid"] = compute[c] && accumulator.Count > 0;
                    metric["requestedFftSize"] = channel.FftSize; metric["fftSize"] = sizes[c];
                    metric["resolutionHz"] = session.Rate / sizes[c]; metric["segments"] = 0;
                    metric["spectralCoveredSamples"] = 0L;
                    SetTargetBandFrequency(metric, null, count, accumulator.Min, accumulator.Max, channel.FrequencyMinimum, channel.FrequencyMaximum);
                    if (!compute[c])
                    {
                        metric["frequencyStatus"] = captured[c] ? "analysis_disabled" : "channel_not_acquired";
                        metric["frequencyReason"] = captured[c] ? "本通道未启用统计或耦合指标。" : "通道未参与采样。";
                    }
                    metric["firstSampleIndex"] = first; metric["sampleCount"] = count;
                    if (spectrumErrors[c] != null) metric["spectrumError"] = spectrumErrors[c];
                    if (timePlots[c] != null)
                    {
                        timePlots[c].Flush();
                        result.Series.Add(new AnalysisSeries { Name = alias + " · " + channel.Filter,
                            Alias = alias, Unit = unit,
                            Domain = "time", Channel = c, XLabel = "时间 / s", YLabel = "信号 / " + ChannelMetadata.UnitText(unit),
                            X = timePlots[c].X.ToArray(), Y = timePlots[c].Y.ToArray() });
                    }
                    if (spectra[c] != null)
                    {
                        WelchResult spectrum = spectra[c].Finish(); metric["segments"] = spectrum.Segments;
                        metric["spectralCoveredSamples"] = spectrum.Segments > 0 ? sizes[c] + (long)(spectrum.Segments - 1) * (sizes[c] / 2) : 0;
                        PlotBucket frequencyPlot = enabled[c] ? new PlotBucket(Math.Max(1, (spectrum.Frequency.Length + options.MaxPlotPoints / 2 - 1) / (options.MaxPlotPoints / 2))) : null;
                        for (int k = 0; k < spectrum.Frequency.Length; k++)
                        {
                            if (!enabled[c]) continue;
                            double db = 10 * Math.Log10(Math.Max(1e-30, spectrum.Pxx[k]));
                            spectrumWriter.WriteLine(SessionIO.ChannelLabel(session, c) + "," + Number(spectrum.Frequency[k]) + "," + Number(spectrum.Pxx[k]) + "," + Number(db) + "," + DataCsvText(alias) + "," + DataCsvText(unit) + "," + DataCsvText(ChannelMetadata.PsdUnit(unit)));
                            frequencyPlot.Add(spectrum.Frequency[k], db);
                        }
                        SetTargetBandFrequency(metric, spectrum, count, accumulator.Min, accumulator.Max, channel.FrequencyMinimum, channel.FrequencyMaximum);
                        if (frequencyPlot != null)
                        {
                            frequencyPlot.Flush();
                            result.Series.Add(new AnalysisSeries { Name = alias + " Welch PSD", Domain = "frequency", Channel = c,
                                Alias = alias, Unit = unit,
                                XLabel = "频率 / Hz", YLabel = ChannelMetadata.PsdLabel(unit), X = frequencyPlot.X.ToArray(), Y = frequencyPlot.Y.ToArray() });
                        }
                    }
                    if (compute[c]) metricRows.Add(metric);
                    Dictionary<string, object> row = new Dictionary<string, object>(metric);
                    row["enabled"] = enabled[c]; row["valid"] = enabled[c] && accumulator.Count > 0;
                    row["frequencyMinimumHz"] = channel.FrequencyMinimum; row["frequencyMaximumHz"] = channel.FrequencyMaximum;
                    row["cutoffHz"] = channel.Cutoff; row["highCutoffHz"] = channel.HighCutoff; row["notchQ"] = channel.NotchQ;
                    if (!enabled[c])
                    {
                        foreach (string key in new[] { "meanV", "rmsV", "sampleStdDevV", "minV", "maxV", "peakToPeakV", "frequencyHz", "peakFrequencyHz", "frequencyPeakPsd" }) row[key] = null;
                        row["count"] = 0L; row["status"] = captured[c] ? "analysis_disabled" : "disabled_not_acquired";
                        row["fftSize"] = row["resolutionHz"] = null; row["segments"] = 0; row["frequencyValid"] = false;
                        row["frequencyStatus"] = captured[c] ? "analysis_disabled" : "channel_not_acquired";
                        row["frequencyReason"] = captured[c] ? "本通道未启用数据分析；耦合指标另见 couplingMetrics。" : "通道未参与采样。";
                        rows.Add(row); continue;
                    }
                    rows.Add(row);
                    statsWriter.Write(SessionIO.ChannelLabel(session, c) + "," + accumulator.Count.ToString(Inv));
                    statsWriter.Write("," + Number(accumulator.Mean) + "," + Number(accumulator.Rms) + "," + Number(accumulator.StdDev) + "," + Number(accumulator.Min) + "," + Number(accumulator.Max) + "," + Number(accumulator.Max - accumulator.Min));
                    statsWriter.Write("," + channel.Filter + "," + sizes[c].ToString(Inv) + "," + Number(session.Rate / sizes[c]) + "," + Convert.ToString(row["segments"], Inv) + ",1,1");
                    statsWriter.WriteLine("," + (row["frequencyHz"] == null ? "" : Number(Convert.ToDouble(row["frequencyHz"], Inv))) + "," + (Convert.ToBoolean(row["frequencyValid"], Inv) ? "1" : "0") +
                        "," + DataCsvText(Convert.ToString(row["frequencyReason"], Inv)) + "," + Convert.ToString(row["frequencyStatus"], Inv) + "," + Number(channel.FrequencyMinimum) + "," + Number(channel.FrequencyMaximum) + "," + DataCsvText(alias) + "," + DataCsvText(unit));
                }
            }
            var summary = BaseSummary(session, first, count);
            summary["channels"] = rows; summary["couplingMetrics"] = metricRows; summary["filter"] = "per-channel";
            summary["processingOrder"] = "shared complete-window coupling and per-channel filter once -> interval selection -> enabled time waveform/statistics/PSD and requested coupling scalar metrics";
            summary["filterPolicy"] = "reads shared processed samples; no second filtering; full-window filter state continuous across blocks; startup transient included when selected";
            summary["spectrumPolicy"] = "Welch PSD after channel filtering; periodic Hann; 50% overlap; per-segment mean removed; no zero padding; incomplete final segment excluded";
            summary["plotPolicy"] = "bounded min/max envelopes; exported time series, spectrum.csv and statistics use all selected samples/bins";
            summary["frequencyPolicy"] = TargetBandFrequencyPolicy;
            summary["couplingMetricPolicy"] = "requested metric channels are computed in the same scan independently of data-page enable flags; hidden channels produce no data-page plots/CSV; frequency uses the same channel target-band Welch peak and validity/reason as channel statistics";
            summary["timeSeriesCsvExported"] = options.StoreTimeSeriesCsv;
            summary["enablePolicy"] = "disabled data-analysis channels produce no plots/statistics/spectrum CSV; their shared filter is bypassed; requested coupling scalar summaries remain available";
            result.Summary = summary; result.OutputFiles = options.StoreTimeSeriesCsv ? new[] { processedFile, statisticsFile, spectrumFile } : new[] { statisticsFile, spectrumFile };
            return result;
        }
    }
}
