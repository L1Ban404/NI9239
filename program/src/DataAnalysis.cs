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
        public bool Enabled, TimeEnabled, StatsEnabled, PsdEnabled;
        public double TargetHz, Overlap=.5;
        public string SpectrumMode="full";
        public bool HasAnalysis { get { return TimeEnabled || StatsEnabled || PsdEnabled; } }
        public string Coupling = "";
        public string Filter = "none";
        public double Cutoff = 1000, HighCutoff = 5000, NotchQ = 30;
        public int FftSize = 4096;
        public double FrequencyMinimum = 1, FrequencyMaximum = 100;
    }

    public static class FftResolution
    {
        public const int MinimumSize=64;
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
            for (int c = 0; c < channelCount; c++)
            {
                settings[c].Filter = applied[c].Enabled ? applied[c].Filter : "none";
                settings[c].Coupling = applied[c].Coupling;
                settings[c].Cutoff = applied[c].Cutoff; settings[c].HighCutoff = applied[c].HighCutoff;
                settings[c].NotchQ = applied[c].NotchQ;
            }
            var statistics = new RunningStats[channelCount];
            var timePlots = new PlotBucket[channelCount];
            var spectra = new Spectrum[channelCount];
            var spectrumErrors = new string[channelCount];
            var sizes = new int[channelCount];
            bool[] captured = EnabledMask(session), enabled = new bool[channelCount];
            long bucketSize = Math.Max(1, (count + options.MaxPlotPoints / 2 - 1) / (options.MaxPlotPoints / 2));
            for (int c = 0; c < channelCount; c++)
            {
                cancel.ThrowIfCancellationRequested();
                enabled[c] = captured[c] && settings[c].HasAnalysis;
                statistics[c] = new RunningStats();
                if (enabled[c] && settings[c].TimeEnabled) timePlots[c] = new PlotBucket(bucketSize);
                if (!enabled[c] || !settings[c].PsdEnabled) continue;
                if (count < FftResolution.MinimumSize) spectrumErrors[c] = "至少需要 64 个真实样本才能计算频谱；未进行补零。";
                else { spectra[c] = new Spectrum(session.Rate,count,settings[c],settings.Count(x=>x.PsdEnabled)); sizes[c]=spectra[c].Size; }
            }

            if(!enabled.Any(x=>x))return new AnalysisResult{Kind="data",Summary=BaseSummary(session,first,count)};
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
                            if (!enabled[c]) continue;
                            // Shared preprocessing has already applied coupling/filter exactly once.
                            double value = block.Data[n * block.Stride + c];
                            if (!Finite(value)) throw new InvalidDataException(SessionIO.ChannelLabel(session, c) + " 处理后数据出现非有限值。");
                            if(settings[c].StatsEnabled) statistics[c].Add(value);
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
            var rows = new List<object>();
            string statisticsFile = Path.Combine(directory, "statistics.csv"), spectrumFile = Path.Combine(directory, "spectrum.csv");
            using (StreamWriter statsWriter = settings.Any(x=>x.StatsEnabled && captured[x.Channel]) ? Csv(statisticsFile):null)
            using (StreamWriter spectrumWriter = spectra.Any(x=>x!=null) ? Csv(spectrumFile):null)
            {
                if(statsWriter!=null) statsWriter.WriteLine("channel,count,mean_V,rms_V,sample_stddev_V,min_V,max_V,peak_to_peak_V,filter,fft_size,resolution_Hz,segments,enabled,valid,frequency_Hz,frequency_valid,frequency_reason,frequency_status,frequency_min_Hz,frequency_max_Hz,alias,unit");
                if(spectrumWriter!=null) spectrumWriter.WriteLine("channel,frequency_Hz,psd_V2_Hz,psd_dBV2_Hz,alias,unit,psd_unit");
                for (int c = 0; c < channelCount; c++)
                {
                    cancel.ThrowIfCancellationRequested();
                    ChannelProcessingOptions channel = settings[c]; RunningStats accumulator = statistics[c];
                    string alias = ChannelMetadata.Name(session, c), unit = ChannelMetadata.Unit(session, c);
                    Dictionary<string, object> metric = accumulator.Summary();
                    metric["channel"] = c; metric["channelName"] = SessionIO.ChannelLabel(session, c);
                    ChannelMetadata.Tag(metric, session, c);
                    metric["filter"] = channel.Filter; metric["coupling"] = channel.Coupling;
                    metric["captured"] = captured[c]; metric["enabled"] = enabled[c]; metric["valid"] = enabled[c] && accumulator.Count > 0;
                    metric["requestedFftSize"] = channel.FftSize; metric["fftSize"] = sizes[c];
                    metric["resolutionHz"] = null; if(spectra[c]!=null) spectra[c].Describe(metric); metric["segments"] = 0;
                    metric["spectralCoveredSamples"] = 0L;
                    SetTargetBandFrequency(metric, null, count, 0, 1, channel.FrequencyMinimum, channel.FrequencyMaximum);
                    if (!settings[c].StatsEnabled) foreach(string key in new[]{"meanV","rmsV","sampleStdDevV","minV","maxV","peakToPeakV"})metric[key]=null;
                    if(!channel.PsdEnabled){metric["frequencyStatus"]="psd_disabled";metric["frequencyReason"]="频谱未开启。";}
                    if (!enabled[c])
                    {
                        metric["frequencyStatus"] = captured[c] ? "analysis_disabled" : "channel_not_acquired";
                        metric["frequencyReason"] = captured[c] ? "本通道未启用分析。" : "通道未参与采样。";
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
                        metric["spectralCoveredSamples"] = spectrum.Segments > 0 ? spectra[c].Covered(spectrum.Segments) : 0;
                        var frequencyPlot = new PlotBucket(1);
                        for (int k = 0; k < spectrum.Frequency.Length; k++)
                        {
                            if ((k & 4095)==0) cancel.ThrowIfCancellationRequested(); if (spectrum.Frequency[k]>channel.FrequencyMaximum || spectrum.Frequency[k]<channel.FrequencyMinimum) continue;
                            double db = 10 * Math.Log10(Math.Max(1e-30, spectrum.Pxx[k]));
                            spectrumWriter.WriteLine(SessionIO.ChannelLabel(session, c) + "," + Number(spectrum.Frequency[k]) + "," + Number(spectrum.Pxx[k]) + "," + Number(db) + "," + DataCsvText(alias) + "," + DataCsvText(unit) + "," + DataCsvText(ChannelMetadata.PsdUnit(unit)));
                            frequencyPlot.Add(spectrum.Frequency[k], db);
                        }
                        SetTargetBandFrequency(metric, spectrum, count, spectra[c].Minimum, spectra[c].Maximum, channel.FrequencyMinimum, channel.FrequencyMaximum);
                        {
                            frequencyPlot.Flush();
                            result.Series.Add(new AnalysisSeries { Name = alias + " Welch PSD", Domain = "frequency", Channel = c,
                                Alias = alias, Unit = unit,
                                XLabel = "频率 / Hz", YLabel = ChannelMetadata.PsdLabel(unit), X = frequencyPlot.X.ToArray(), Y = frequencyPlot.Y.ToArray() });
                        }
                    }

                    Dictionary<string, object> row = new Dictionary<string, object>(metric);
                    row["enabled"] = enabled[c]; row["valid"] = enabled[c] && (accumulator.Count>0 || timePlots[c]!=null || spectra[c]!=null);
                    row["frequencyMinimumHz"] = channel.FrequencyMinimum; row["frequencyMaximumHz"] = channel.FrequencyMaximum;
                    row["cutoffHz"] = channel.Cutoff; row["highCutoffHz"] = channel.HighCutoff; row["notchQ"] = channel.NotchQ;
                    if (!enabled[c])
                    {
                        foreach (string key in new[] { "meanV", "rmsV", "sampleStdDevV", "minV", "maxV", "peakToPeakV", "frequencyHz", "peakFrequencyHz", "frequencyPeakPsd" }) row[key] = null;
                        row["count"] = 0L; row["status"] = captured[c] ? "analysis_disabled" : "disabled_not_acquired";
                        row["fftSize"] = row["resolutionHz"] = null; row["segments"] = 0; row["frequencyValid"] = false;
                        row["frequencyStatus"] = captured[c] ? "analysis_disabled" : "channel_not_acquired";
                        row["frequencyReason"] = captured[c] ? "本通道未启用数据分析。" : "通道未参与采样。";
                        rows.Add(row); continue;
                    }
                    rows.Add(row);
                    if(!channel.StatsEnabled) continue;
                    statsWriter.Write(SessionIO.ChannelLabel(session, c) + "," + accumulator.Count.ToString(Inv));
                    statsWriter.Write("," + Number(accumulator.Mean) + "," + Number(accumulator.Rms) + "," + Number(accumulator.StdDev) + "," + Number(accumulator.Min) + "," + Number(accumulator.Max) + "," + Number(accumulator.Max - accumulator.Min));
                    statsWriter.Write("," + channel.Filter + "," + sizes[c].ToString(Inv) + "," + Convert.ToString(metric["resolutionHz"],Inv) + "," + Convert.ToString(row["segments"], Inv) + ",1,1");
                    statsWriter.WriteLine("," + (row["frequencyHz"] == null ? "" : Number(Convert.ToDouble(row["frequencyHz"], Inv))) + "," + (Convert.ToBoolean(row["frequencyValid"], Inv) ? "1" : "0") +
                        "," + DataCsvText(Convert.ToString(row["frequencyReason"], Inv)) + "," + Convert.ToString(row["frequencyStatus"], Inv) + "," + Number(channel.FrequencyMinimum) + "," + Number(channel.FrequencyMaximum) + "," + DataCsvText(alias) + "," + DataCsvText(unit));
                }
            }
            var summary = BaseSummary(session, first, count);
            summary["channels"] = rows;  summary["filter"] = "per-channel";
            summary["processingOrder"] = "shared complete-window coupling and per-channel filter once -> interval selection -> enabled time waveform/statistics/PSD";
            summary["filterPolicy"] = "reads shared processed samples; no second filtering; full-window filter state continuous across blocks; startup transient included when selected";
            summary["spectrumPolicy"] = "Welch PSD after channel filtering; periodic Hann; configurable overlap; per-segment mean removed; no zero padding; incomplete final segment excluded";
            summary["plotPolicy"] = "bounded min/max envelopes; exported time series, spectrum.csv and statistics use all selected samples/bins";
            summary["frequencyPolicy"] = TargetBandFrequencyPolicy;
            summary["timeSeriesCsvExported"] = options.StoreTimeSeriesCsv;
            summary["enablePolicy"] = "disabled data-analysis channels produce no plots/statistics/spectrum CSV; their shared filter is bypassed";
            result.Summary = summary; result.OutputFiles = new[]{options.StoreTimeSeriesCsv?processedFile:null,settings.Any(x=>x.StatsEnabled && captured[x.Channel])?statisticsFile:null,spectra.Any(x=>x!=null)?spectrumFile:null}.Where(x=>x!=null).ToArray();
            return result;
        }
    }
}
