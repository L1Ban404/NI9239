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
        // Missing flags in a legacy JSON file preserve its original numeric values.
        public bool AutoFft, AutoSpacing, AutoOverlap, ExplicitBand;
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
        internal const string StatisticsHeader="channel,selected_samples,cycles,frequency_Hz,cycle_mean,cycle_rms,cycle_min,cycle_max,cycle_peak_to_peak,cycle_ac_equivalent_peak,unit,alias,valid,frequency_method,reason,cycle_start_offset_samples,cycle_end_offset_samples,filter,fft_size,resolution_Hz,segments,psd_peak_Hz,psd_min_Hz,psd_max_Hz,statistics_scope,interval_valid,interval_mean,interval_rms,interval_min,interval_max,interval_peak_to_peak,interval_ac_equivalent_peak";
        private static string DataCsvText(string value) { return "\"" + (value ?? "").Replace("\"", "\"\"") + "\""; }
        private const string TargetBandFrequencyPolicy = "frequencyHz and compatible peakFrequencyHz identify the highest positive finite non-DC PSD bin within the channel's inclusive FrequencyMinimum/FrequencyMaximum target band; no interpolation or zero padding; ties select the lower bin; unavailable results are null with frequencyValid=false and frequencyReason";
        private static AnalysisSeries WriteBand(SessionInfo session, ChannelProcessingOptions channel,
            long first,long last,StreamWriter writer,Dictionary<string,object> metric,int maxPoints,
            bool includeChannel,CancellationToken cancel,double[] cached=null,string detailDirectory=null)
        {
            int c=channel.Channel;
            string alias=ChannelMetadata.Name(session,c),unit=ChannelMetadata.Unit(session,c);
            string prefix=includeChannel?SessionIO.ChannelLabel(session,c)+",":"";
            string suffix=","+DataCsvText(alias)+","+DataCsvText(unit)+","+DataCsvText(ChannelMetadata.PsdUnit(unit));
            double min=double.PositiveInfinity,max=double.NegativeInfinity;
            Action<Action<double>> scan=consume=>{
                if(cached!=null)
                {
                    for(int i=0;i<cached.Length;i++)
                    {
                        if((i&8191)==0)cancel.ThrowIfCancellationRequested();
                        double x=cached[i];
                        if(x<min)min=x;if(x>max)max=x;
                        consume(x);
                    }
                    return;
                }
                long read=0;
                foreach(SampleBlock block in Selected(session,first,last,null,cancel))
                {
                    for(int i=0;i<block.Count;i++){
                        double x=block.Data[i*block.Stride+c];
                        if(x<min)min=x;if(x>max)max=x;
                        consume(x);
                    }
                    read+=block.Count;
                }
                if(read!=last-first)throw new InvalidDataException("频谱选段不完整。");
            };
            long count=last-first;
            double rate=session.Rate,low=channel.FrequencyMinimum,high=channel.FrequencyMaximum;
            var band=channel.SpectrumMode=="full"?new BandSpectrum(rate,count,low,high):null;
            long expected=band==null?0:band.Bins;
            Spectrum welch=null;
            if(band==null)
            {
                welch=new Spectrum(rate,count,channel,1);
                welch.Describe(metric);
                expected=(long)Math.Ceiling((high-low)/(double)metric["resolutionHz"])+1;
                expected=Math.Min(welch.Size/2+1,expected);
            }
            bool interactive=detailDirectory!=null;
            double effectiveRate=band==null?(double)metric["effectiveRateHz"]:rate;
            using(var detail=interactive?new TraceBuilder(detailDirectory,null,c,0,effectiveRate,band==null?welch.Size:count):null)
            {
                // The initial envelope is only a fallback while a viewport is being read.
                long limit=Math.Max(65536,maxPoints);
                var plot=interactive?new PlotBucket(Math.Max(1,(expected+1023)/1024),true):
                    new PlotBucket(expected<=limit?1:(expected+limit/2-1)/(limit/2));
                long bins=0; double peak=0,frequency=0;
                Action<double,double> emit=(f,p)=>{
                    if((bins&4095)==0)cancel.ThrowIfCancellationRequested();
                    if(f>0){bins++;if(p>peak && Finite(p)){peak=p;frequency=f;}}
                    double db=10*Math.Log10(Math.Max(1e-30,p));
                    writer.WriteLine(prefix+Number(f)+","+Number(p)+","+Number(db)+suffix);
                    if(detail!=null)detail.AddPower(f,p);
                    plot.Add(f,db);
                    // DC may disappear on a log axis. Start the positive-frequency
                    // overview in a fresh group so its first bin is still available.
                    if(interactive && f==0)plot.Flush();
                };
                if(band!=null)
                {
                    band.Run(scan,emit,cancel);
                    metric["fftSize"]=count;metric["resolutionHz"]=metric["minimumSpacingHz"]=band.Step;
                    metric["segments"]=1;metric["effectiveSeconds"]=count/rate;metric["effectiveRateHz"]=rate;
                    metric["spectralCoveredSamples"]=count;metric["overlapFraction"]=0;
                    metric["algorithm"]="full-record zoom CZT";metric["frequencyTiles"]=band.Tiles;
                }
                else
                {
                    scan(x=>welch.Add(x,cancel));
                    var result=welch.Finish();
                    metric["fftSize"]=welch.Size;metric["segments"]=result.Segments;
                    metric["spectralCoveredSamples"]=welch.Covered(result.Segments);
                    for(int i=0;i<result.Frequency.Length;i++)
                        if(result.Frequency[i]>=low && result.Frequency[i]<=high)emit(result.Frequency[i],result.Pxx[i]);
                }
                metric["frequencyMinimumHz"]=low;metric["frequencyMaximumHz"]=high;
                metric["frequencyBinsInBand"]=bins;metric["enbwHz"]=1.5*(double)metric["resolutionHz"];
                metric["frequencyHz"]=metric["peakFrequencyHz"]=metric["frequencyPeakPsd"]=null;
                metric["frequencyValid"]=false;
                if(bins==0){metric["frequencyStatus"]="no_bin_in_band";metric["frequencyReason"]="频带内无非直流频点，请扩大频带或延长采样。";metric["spectrumError"]=metric["frequencyReason"];}
                else if(max<=min){metric["frequencyStatus"]="constant_input";metric["frequencyReason"]="输入为常量。";}
                else if(peak<=0){metric["frequencyStatus"]="no_positive_power_in_band";metric["frequencyReason"]="无有效谱峰。";}
                else{
                    metric["frequencyHz"]=metric["peakFrequencyHz"]=frequency;metric["frequencyPeakPsd"]=peak;
                    metric["frequencyValid"]=true;metric["frequencyStatus"]="valid";metric["frequencyReason"]="";
                }
                plot.Flush();
                return new AnalysisSeries{Detail=detail==null?null:detail.Finish(),Name=alias+" PSD",Domain="frequency",Channel=c,Alias=alias,Unit=unit,
                    XLabel="频率 / Hz",YLabel=ChannelMetadata.PsdLabel(unit),X=plot.X.ToArray(),Y=plot.Y.ToArray()};
            }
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
            var builders = new TraceBuilder[channelCount];
            var details = new TraceSource[channelCount];
            var spectra = new bool[channelCount];
            var spectrumErrors = new string[channelCount];
            bool[] captured = EnabledMask(session), enabled = new bool[channelCount];
            long bucketSize = Math.Max(1, (count + options.MaxPlotPoints / 2 - 1) / (options.MaxPlotPoints / 2));
            if(options.Interactive)bucketSize=Math.Max(1,(count+1023)/1024);
            for (int c = 0; c < channelCount; c++)
            {
                cancel.ThrowIfCancellationRequested();
                enabled[c] = captured[c] && settings[c].HasAnalysis;
                statistics[c] = new RunningStats();
                if (enabled[c] && settings[c].TimeEnabled) timePlots[c] = new PlotBucket(bucketSize,options.Interactive);
                if (!enabled[c] || !settings[c].PsdEnabled) continue;
                if (count < FftResolution.MinimumSize) spectrumErrors[c] = "至少需要 64 个真实样本才能计算频谱；未进行补零。";
                else spectra[c]=true;
            }

            if(!enabled.Any(x=>x))return new AnalysisResult{Kind="data",Summary=BaseSummary(session,first,count)};
            string processedFile = Path.Combine(directory, "processed.csv");
            bool readTime=options.StoreTimeSeriesCsv || settings.Any(x=>x.TimeEnabled||x.StatsEnabled);
            // Retain only statistics and requested PSD inputs when waveform/statistics already
            // read them. Bound scratch across channels; long records stream.
            var cached=new double[channelCount][];
            var needed=Enumerable.Range(0,channelCount).Where(c=>spectra[c] || (enabled[c] && settings[c].StatsEnabled)).ToArray();
            int requested=needed.Length;
            if(readTime && requested>0 && count<=Math.Min(32L<<20,BandSpectrum.Budget/16)/(8*requested))
                foreach(int c in needed)cached[c]=new double[count];
            long processed = readTime?0:count;
            try
            {
                if(options.Interactive && timePlots.Any(p=>p!=null))
                {
                    var input=new TraceInput(session);
                    for(int c=0;c<channelCount;c++)if(timePlots[c]!=null)
                        builders[c]=new TraceBuilder(directory,input,c,first,1,session.Rate);
                }
                if(readTime)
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
                                if(cached[c]!=null)cached[c][processed]=value;
                                if(settings[c].StatsEnabled) statistics[c].Add(value);
                                if (timePlots[c] != null) timePlots[c].Add(time, value);
                                if (builders[c] != null) builders[c].Add(value);
                                if (writer != null && enabled[c]) writer.Write("," + Number(value));
                            }
                            if (writer != null) writer.WriteLine(); processed++;
                        }
                    }
                }
                for(int c=0;c<channelCount;c++)if(builders[c]!=null)details[c]=builders[c].Finish();
            }
            finally{foreach(var builder in builders)if(builder!=null)builder.Dispose();}
            if (processed != count) throw new InvalidDataException("处理的样本数量与所选时段不符。");

            var cycles=MeasureCycles(session,first,last,statistics,cached,cancel);
            var result = new AnalysisResult { Kind = "data" };
            var rows = new List<object>();
            string statisticsFile = Path.Combine(directory, "statistics.csv"), spectrumFile = Path.Combine(directory, "spectrum.csv");
            using (StreamWriter statsWriter = settings.Any(x=>x.StatsEnabled && captured[x.Channel]) ? Csv(statisticsFile):null)
            using (StreamWriter spectrumWriter = spectra.Any(x=>x) ? Csv(spectrumFile):null)
            {
                if(statsWriter!=null) statsWriter.WriteLine(StatisticsHeader);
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
                    metric["requestedFftSize"] = channel.FftSize; metric["fftSize"] = null;
                    metric["resolutionHz"] = null;  metric["segments"] = 0;
                    metric["spectralCoveredSamples"] = 0L;
                    metric["frequencyHz"]=metric["peakFrequencyHz"]=metric["frequencyPeakPsd"]=null;
                    metric["frequencyValid"]=false;metric["frequencyStatus"]="insufficient_samples";metric["frequencyReason"]=spectrumErrors[c];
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
                            Detail=details[c], Domain = "time", Channel = c, XLabel = "时间 / s", YLabel = "信号 / " + ChannelMetadata.UnitText(unit),
                            X = timePlots[c].X.ToArray(), Y = timePlots[c].Y.ToArray() });
                    }
                    if(spectra[c]) result.Series.Add(WriteBand(session,channel,first,last,spectrumWriter,metric,options.MaxPlotPoints,true,cancel,cached[c],options.Interactive?directory:null));

                    metric["psdPeakValid"]=metric["frequencyValid"];
                    metric["psdPeakReason"]=metric["frequencyReason"];
                    metric["psdPeakStatus"]=metric["frequencyStatus"];
                    if(cycles[c]!=null)
                    {
                        var cycle=cycles[c];
                        cycle.Report(metric);
                        double ac=Math.Sqrt(Math.Max(0,accumulator.M2/accumulator.Count));
                        metric["statisticsScope"]=cycle.Cycles>0?"cycle":"interval";
                        metric["intervalValid"]=true;
                        metric["intervalMean"]=accumulator.Mean;
                        metric["intervalRms"]=accumulator.Rms;
                        metric["intervalAcRms"]=ac;
                        metric["intervalMin"]=accumulator.Min;
                        metric["intervalMax"]=accumulator.Max;
                        metric["intervalPeakToPeak"]=accumulator.Max-accumulator.Min;
                        metric["intervalAcEquivalentPeak"]=Math.Sqrt(2)*ac;
                    }
                    else if(enabled[c])
                    {
                        metric["frequencyHz"]=null;metric["frequencyValid"]=false;
                        metric["frequencyStatus"]="statistics_disabled";metric["frequencyReason"]="未开启统计。";
                    }
                    Dictionary<string, object> row = new Dictionary<string, object>(metric);
                    row["enabled"] = enabled[c]; row["valid"] = enabled[c] && (accumulator.Count>0 || timePlots[c]!=null || spectra[c]);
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
                    row["statisticsValid"]=row["frequencyValid"];
                    Func<string,string> field=key=>row[key]==null?"":Number(Convert.ToDouble(row[key],Inv));
                    statsWriter.WriteLine(string.Join(",",new[]{
                        SessionIO.ChannelLabel(session,c),count.ToString(Inv),cycles[c].Cycles.ToString(Inv),
                        field("frequencyHz"),field("meanV"),field("rmsV"),
                        field("minV"),field("maxV"),field("peakToPeakV"),field("acEquivalentPeak"),
                        DataCsvText(unit),DataCsvText(alias),cycles[c].Cycles>0?"1":"0",cycles[c].Method,
                        DataCsvText(cycles[c].Reason),field("cycleStartOffsetSamples"),field("cycleEndOffsetSamples"),
                        channel.Filter,field("fftSize"),field("resolutionHz"),field("segments"),field("peakFrequencyHz"),
                        Number(channel.FrequencyMinimum),Number(channel.FrequencyMaximum),
                        (string)row["statisticsScope"],"1",field("intervalMean"),field("intervalRms"),
                        field("intervalMin"),field("intervalMax"),
                        field("intervalPeakToPeak"),field("intervalAcEquivalentPeak")}));
                }
            }
            var summary = BaseSummary(session, first, count);
            summary["channels"] = rows;  summary["filter"] = "per-channel";
            summary["processingOrder"] = "shared complete-window coupling and per-channel filter once -> interval selection -> enabled time waveform/statistics/PSD";
            summary["filterPolicy"] = "reads shared processed samples; no second filtering; full-window filter state continuous across blocks; startup transient included when selected";
            summary["spectrumPolicy"] = "Full-record zoom CZT or Welch PSD after channel filtering; periodic Hann; configurable overlap; per-segment mean removed; no zero padding; incomplete final segment excluded";
            summary["plotPolicy"] = (options.Interactive?"adaptive M4 overview and full-resolution viewport samples":"bounded min/max envelopes")+
                "; exported time series, spectrum.csv use the full selection; cycle fields require complete periods; interval fields cover the selection";
            summary["frequencyPolicy"] = "frequencyHz: same-slope crossing regression with optional short sinusoid fit. peakFrequencyHz: independent in-band PSD maximum.";
            summary["statisticsPolicy"] = "statisticsScope selects cycle or interval. statisticsValid applies to cycle fields. Centered whole cycles, fractional sample weights, population deviation, RMS includes DC. AC equivalent peak = sqrt(2) * RMS after subtracting the whole-cycle mean (cycleStdDev). count and sampleCount describe the selection; offsets are relative to its start, end exclusive.";
            summary["timeSeriesCsvExported"] = options.StoreTimeSeriesCsv;
            summary["enablePolicy"] = "disabled data-analysis channels produce no plots/statistics/spectrum CSV; their shared filter is bypassed";
            result.Summary = summary; result.OutputFiles = new[]{options.StoreTimeSeriesCsv?processedFile:null,settings.Any(x=>x.StatsEnabled && captured[x.Channel])?statisticsFile:null,spectra.Any(x=>x)?spectrumFile:null}.Where(x=>x!=null).ToArray();
            return result;
        }
    }
}
