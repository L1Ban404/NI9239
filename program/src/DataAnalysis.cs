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
            var filters = new FilterChain[channelCount];
            var statistics = new RunningStats[channelCount];
            var timePlots = new PlotBucket[channelCount];
            var spectra = new StreamingWelch[channelCount];
            var errors = new string[channelCount];
            var spectrumErrors = new string[channelCount];
            var sizes = new int[channelCount];
            bool[] captured = EnabledMask(session), enabled = new bool[channelCount];
            for (int c = 0; c < channelCount; c++) enabled[c] = captured[c] && settings[c].Enabled;
            long bucketSize = Math.Max(1, (count + options.MaxPlotPoints / 2 - 1) / (options.MaxPlotPoints / 2));
            for (int c = 0; c < channelCount; c++)
            {
                cancel.ThrowIfCancellationRequested();
                ChannelProcessingOptions channel = settings[c];
                statistics[c] = new RunningStats(); timePlots[c] = new PlotBucket(bucketSize);
                sizes[c] = FftResolution.FromSize(channel.FftSize, count);
                if (!enabled[c]) continue;
                try { filters[c] = new FilterChain(new AnalysisOptions(), session.Rate); }
                catch (ArgumentException error) { errors[c] = error.Message; }
                if (count < FftResolution.MinimumSize) spectrumErrors[c] = "至少需要 64 个真实样本才能计算频谱；未进行补零。";
                else if (errors[c] == null) spectra[c] = new StreamingWelch(session.Rate, sizes[c]);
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
                            if (!enabled[c]) continue;
                            if (writer != null) writer.Write(",");
                            if (errors[c] != null) continue;
                            double value = filters[c].Push(block.Data[n * block.Stride + c]);
                            if (!Finite(value)) throw new InvalidDataException(SessionIO.ChannelLabel(session, c) + " 滤波结果出现非有限值。");
                            statistics[c].Add(value); timePlots[c].Add(time, value);
                            if (spectra[c] != null) spectra[c].Add(value, cancel);
                            if (writer != null) writer.Write(Number(value));
                        }
                        if (writer != null) writer.WriteLine(); processed++;
                    }
                }
            }
            if (processed != count) throw new InvalidDataException("处理的样本数量与所选时段不符。");

            var result = new AnalysisResult { Kind = "data" };
            var rows = new List<object>();
            string statisticsFile = Path.Combine(directory, "statistics.csv"), spectrumFile = Path.Combine(directory, "spectrum.csv");
            using (StreamWriter statsWriter = Csv(statisticsFile))
            using (StreamWriter spectrumWriter = Csv(spectrumFile))
            {
                statsWriter.WriteLine("channel,count,mean_V,rms_V,sample_stddev_V,min_V,max_V,peak_to_peak_V,filter,fft_size,resolution_Hz,segments,enabled,valid");
                spectrumWriter.WriteLine("channel,frequency_Hz,psd_V2_Hz,psd_dBV2_Hz");
                for (int c = 0; c < channelCount; c++)
                {
                    cancel.ThrowIfCancellationRequested();
                    ChannelProcessingOptions channel = settings[c]; RunningStats accumulator = statistics[c];
                    Dictionary<string, object> row = accumulator.Summary();
                    row["channel"] = c; row["channelName"] = SessionIO.ChannelLabel(session, c); row["filter"] = channel.Filter;
                    row["coupling"] = channel.Coupling;
                    row["frequencyMinimumHz"] = channel.FrequencyMinimum; row["frequencyMaximumHz"] = channel.FrequencyMaximum;
                    row["captured"] = captured[c]; row["enabled"] = enabled[c]; row["valid"] = enabled[c] && errors[c] == null;
                    if (!enabled[c])
                    {
                        foreach (string key in new[] { "meanV", "rmsV", "sampleStdDevV", "minV", "maxV", "peakToPeakV" }) row[key] = null;
                        row["status"] = captured[c] ? "analysis_disabled" : "disabled_not_acquired";
                        row["fftSize"] = row["resolutionHz"] = null; row["segments"] = 0;
                        rows.Add(row); continue;
                    }
                    row["requestedFftSize"] = channel.FftSize; row["fftSize"] = sizes[c];
                    row["resolutionHz"] = session.Rate / sizes[c]; row["cutoffHz"] = channel.Cutoff;
                    row["highCutoffHz"] = channel.HighCutoff; row["notchQ"] = channel.NotchQ;
                    row["segments"] = 0; row["spectralCoveredSamples"] = 0L;
                    if (errors[c] != null) row["error"] = errors[c];
                    if (spectrumErrors[c] != null) row["spectrumError"] = spectrumErrors[c];
                    timePlots[c].Flush();
                    if (errors[c] == null)
                        result.Series.Add(new AnalysisSeries { Name = SessionIO.ChannelLabel(session, c) + " · " + channel.Filter,
                            Domain = "time", Channel = c, XLabel = "时间 / s", YLabel = "电压 / V",
                            X = timePlots[c].X.ToArray(), Y = timePlots[c].Y.ToArray() });
                    if (spectra[c] != null)
                    {
                        WelchResult spectrum = spectra[c].Finish(); row["segments"] = spectrum.Segments;
                        row["spectralCoveredSamples"] = spectrum.Segments > 0 ? sizes[c] + (long)(spectrum.Segments - 1) * (sizes[c] / 2) : 0;
                        var frequencyPlot = new PlotBucket(Math.Max(1, (spectrum.Frequency.Length + options.MaxPlotPoints / 2 - 1) / (options.MaxPlotPoints / 2)));
                        int peak = spectrum.Pxx.Length > 1 ? 1 : 0;
                        for (int k = 0; k < spectrum.Frequency.Length; k++)
                        {
                            double db = 10 * Math.Log10(Math.Max(1e-30, spectrum.Pxx[k]));
                            spectrumWriter.WriteLine(SessionIO.ChannelLabel(session, c) + "," + Number(spectrum.Frequency[k]) + "," + Number(spectrum.Pxx[k]) + "," + Number(db));
                            frequencyPlot.Add(spectrum.Frequency[k], db);
                            if (k > 0 && spectrum.Pxx[k] > spectrum.Pxx[peak]) peak = k;
                        }
                        frequencyPlot.Flush(); row["peakFrequencyHz"] = spectrum.Frequency[peak];
                        result.Series.Add(new AnalysisSeries { Name = SessionIO.ChannelLabel(session, c) + " Welch PSD", Domain = "frequency", Channel = c,
                            XLabel = "频率 / Hz", YLabel = "PSD / dBV²/Hz", X = frequencyPlot.X.ToArray(), Y = frequencyPlot.Y.ToArray() });
                    }
                    rows.Add(row);
                    statsWriter.Write(SessionIO.ChannelLabel(session, c) + "," + accumulator.Count.ToString(Inv));
                    if (errors[c] == null) statsWriter.Write("," + Number(accumulator.Mean) + "," + Number(accumulator.Rms) + "," + Number(accumulator.StdDev) + "," + Number(accumulator.Min) + "," + Number(accumulator.Max) + "," + Number(accumulator.Max - accumulator.Min));
                    else statsWriter.Write(",,,,,,");
                    statsWriter.WriteLine("," + channel.Filter + "," + sizes[c].ToString(Inv) + "," + Number(session.Rate / sizes[c]) + "," + Convert.ToString(row["segments"], Inv) + "," + (channel.Enabled ? "1" : "0") + "," + (errors[c] == null ? "1" : "0"));
                }
            }
            var summary = BaseSummary(session, first, count);
            summary["channels"] = rows; summary["filter"] = "per-channel";
            summary["processingOrder"] = "shared complete-window coupling and per-channel filter once -> interval selection -> enabled time waveform/statistics/PSD";
            summary["filterPolicy"] = "reads shared processed samples; no second filtering; full-window filter state continuous across blocks; startup transient included when selected";
            summary["spectrumPolicy"] = "Welch PSD after channel filtering; periodic Hann; 50% overlap; per-segment mean removed; no zero padding; incomplete final segment excluded";
            summary["plotPolicy"] = "bounded min/max envelopes; exported time series, spectrum.csv and statistics use all selected samples/bins";
            summary["timeSeriesCsvExported"] = options.StoreTimeSeriesCsv;
            summary["enablePolicy"] = "disabled data-analysis channels produce no plots/statistics/spectrum; their shared filter is bypassed; captured pass-through samples remain in the common saved session";
            result.Summary = summary; result.OutputFiles = options.StoreTimeSeriesCsv ? new[] { processedFile, statisticsFile, spectrumFile } : new[] { statisticsFile, spectrumFile };
            return result;
        }
    }
}
