using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Ni9239
{
    // An interactive consumer owns the processed view until it is replaced.
    // Acquisition input is discarded before delivery, as in noninteractive mode.
    public sealed class ContinuousFrame : IDisposable
    {
        internal ExperimentWorkspace ViewFiles;
        public void Dispose()
        {
            var owner=Interlocked.Exchange(ref ViewFiles,null);
            if(owner!=null)owner.Dispose();
        }
        public long Cycle;
        public SessionInfo Session;
        public Dictionary<string, AnalysisResult> Results = new Dictionary<string, AnalysisResult>();
        public double CapturedSeconds, ProcessingSeconds;
    }

    public static class ContinuousCapture
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static void Run(CaptureOptions template, IList<AnalysisOptions> analyses,
            CancellationToken cancel, Action<CaptureProgress> progress, Action<ContinuousFrame> frame)
        {
            IList<AnalysisOptions> frozenPlan = CreatePlan(analyses);
            Run(template, delegate { return frozenPlan; }, cancel, progress, frame);
        }

        public static void Run(CaptureOptions template, Func<IList<AnalysisOptions>> planProvider,
            CancellationToken cancel, Action<CaptureProgress> progress, Action<ContinuousFrame> frame)
        {
            if (template == null) throw new ArgumentNullException("template");
            if (planProvider == null) throw new ArgumentNullException("planProvider");
            CaptureOptions options = CopyCapture(template);
            ValidateCapture(options);
            List<AnalysisOptions> plan = CreatePlan(planProvider());
            foreach (AnalysisOptions item in plan) item.Coupling = options.Coupling;
            cancel.ThrowIfCancellationRequested();
            DeviceInfo device = Resolve(options.Device);
            options.Device = device.Name;
            string identity = !String.IsNullOrEmpty(device.Serial) && device.Serial != "00000000" ? device.Serial : device.Name;

            // The inner finite-window acquisition re-enters this mutex on the same worker.
            // Keep ownership and the wake request throughout the processing intervals too.
            using (DeviceLease lease = new DeviceLease(identity))
            using (CaptureWakeLock wake = new CaptureWakeLock())
            {
                long cycle = 0;
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    cycle = checked(cycle + 1);
                    if (cycle > 1)
                    {
                        plan = CreatePlan(planProvider());
                        foreach (AnalysisOptions item in plan) item.Coupling = options.Coupling;
                    }
                    var workspace=new ExperimentWorkspace();
                    try
                    {
                        options.OutputDirectory = workspace.CreateOutputRoot("capture");
                        long currentCycle = cycle;
                        SessionInfo session = Acquisition.Run(options, cancel, delegate(CaptureProgress p)
                        { Report(progress, currentCycle, p, "acquiring"); }, null);
                        cancel.ThrowIfCancellationRequested();
                        if (session.State != "completed")
                        {
                            if (session.State == "cancelled") throw new OperationCanceledException("当前采样窗口已停止。", cancel);
                            throw new IOException("持续采样窗口未完整结束：" + session.State);
                        }
                        if (!String.IsNullOrEmpty(device.Serial) && device.Serial != "00000000" &&
                            !String.Equals(device.Serial, session.Serial, StringComparison.OrdinalIgnoreCase))
                            throw new DaqException(-1, "持续采样期间设备身份发生变化，请重新开始采样。");

                        Stopwatch processing = Stopwatch.StartNew();
                        // Every derived page shares exactly one AC/filter pass over this window.
                        // The measured source remains owned scratch and never becomes a saved experiment payload.
                        if(NeedsPreparation(plan)) session = SignalProcessing.Prepare(session, plan[0], workspace.CreateOutputRoot("processed"), cancel);
                        var results = new Dictionary<string, AnalysisResult>();
                        long cachedBytes = 0;
                        if (session.Segments != null) foreach (SegmentInfo segment in session.Segments)
                            cachedBytes = checked(cachedBytes + segment.Bytes);
                        foreach (AnalysisOptions item in plan)
                        {
                            if(!Requested(item))continue;
                            cancel.ThrowIfCancellationRequested();
                            if (progress != null) progress(new CaptureProgress {
                                Samples = session.SampleCount, Bytes = cachedBytes, Rate = session.Rate,
                                Elapsed = session.SampleCount / session.Rate,
                                State = "cycle " + cycle.ToString(Inv) + " / processing " + item.Kind
                            });
                            AnalysisResult result;
                            try
                            {
                                result = Analyze(session, item, workspace.CreateOutputRoot("analysis"), cancel);
                                Dictionary<string, object> summary = result.Summary as Dictionary<string, object>;
                                if (summary != null) { summary["processingSucceeded"] = true; summary["continuousCycle"] = cycle; }
                            }
                            catch (ArgumentException error) { result = InvalidResult(session, item.Kind, cycle, error); }
                            catch (InvalidOperationException error) { result = InvalidResult(session, item.Kind, cycle, error); }
                            result.OutputFiles = new string[0];
                            results[item.Kind] = result;
                        }
                        processing.Stop();
                        cancel.ThrowIfCancellationRequested();
                        var completed = new ContinuousFrame {
                            Cycle = cycle, Session = Metadata(session), Results = results,
                            CapturedSeconds = session.SampleCount / session.Rate,
                            ProcessingSeconds = processing.Elapsed.TotalSeconds
                        };
                        cancel.ThrowIfCancellationRequested();
                        if(frame!=null)
                        {
                            if(plan[0].Interactive && results.ContainsKey("data"))
                            {
                                workspace.DeleteOutputRoot(options.OutputDirectory);
                                completed.ViewFiles=workspace;
                                workspace=null;
                            }
                            try{frame(completed);}
                            catch{completed.Dispose();throw;}
                        }
                    }
                    finally{if(workspace!=null)workspace.Dispose();}
                    cancel.ThrowIfCancellationRequested();
                }
            }
        }

        private static bool Requested(AnalysisOptions item)
        {
            if(item.Kind=="data")return item.ChannelSettings!=null && Array.Exists(item.ChannelSettings,c=>c!=null && c.HasAnalysis);
            return item.Kind!="lockin" || item.MeasurementChannels==null || Array.Exists(item.MeasurementChannels,m=>m!=null && m.Enabled);
        }

        private static bool NeedsPreparation(List<AnalysisOptions> plan)
        {
            AnalysisOptions data=plan[0];
            return data.Calibration!=null || plan.Exists(Requested) || data.Coupling=="ac"
                || (data.ChannelSettings!=null && Array.Exists(data.ChannelSettings,c=>c!=null && (c.Enabled || c.Coupling=="ac")))
                || (data.VirtualChannels!=null && Array.Exists(data.VirtualChannels,v=>v!=null && v.Enabled));
        }

        private static AnalysisResult Analyze(SessionInfo session, AnalysisOptions options, string directory, CancellationToken cancel)
        {
            if (options.Kind != "waveform") return AnalysisEngine.Run(session, options, directory, cancel);
            AnalysisOptions selected = CopyAnalysis(options); selected.Kind = "stats";
            if (!SessionIO.IsChannelEnabled(session, options.Channel)) throw new ArgumentException("所选波形通道未参与本次采集。");
            AnalysisResult result = AnalysisEngine.Run(session, selected, directory, cancel);
            AnalysisSeries series = result.Series.Find(delegate(AnalysisSeries item) { return item.Channel == options.Channel; });
            if (series == null) throw new InvalidDataException("所选通道没有可显示的波形。");
            result.Kind = "waveform";
            result.Series = new List<AnalysisSeries> { series };
            Dictionary<string, object> summary = result.Summary as Dictionary<string, object>;
            if (summary != null) summary["channel"] = options.Channel;
            return result;
        }

        private static AnalysisResult InvalidResult(SessionInfo session, string kind, long cycle, Exception error)
        {
            return new AnalysisResult {
                Kind = kind,
                Summary = new Dictionary<string, object> {
                    { "processingSucceeded", false }, { "valid", false }, { "error", error.Message },
                    { "continuousCycle", cycle }, { "actualSampleRateHz", session.Rate },
                    { "sampleCount", session.SampleCount }, { "startSeconds", session.FirstSampleIndex / session.Rate },
                    { "endSecondsExclusive", (session.FirstSampleIndex + session.SampleCount) / session.Rate }
                },
                OutputFiles = new string[0]
            };
        }

        private static List<AnalysisOptions> CreatePlan(IList<AnalysisOptions> analyses)
        {
            var plan = new List<AnalysisOptions> { new AnalysisOptions { Kind = "data" } };
            if (analyses != null) foreach (AnalysisOptions original in analyses)
            {
                if (original == null) continue;
                AnalysisOptions item = CopyAnalysis(original);
                item.Kind = (item.Kind ?? "data").Trim().ToLowerInvariant();
                if (Array.IndexOf(new[] { "data", "stats", "filter", "fft", "lockin", "waveform" }, item.Kind) < 0)
                    throw new ArgumentException("未知或已移除的分析类型：" + item.Kind + "。支持 data、stats、filter、fft、lockin、waveform。");
                int existing = -1;
                for (int i = 0; i < plan.Count; i++) if (plan[i].Kind == item.Kind) { existing = i; break; }
                if (existing >= 0) plan[existing] = item; else plan.Add(item);
            }
            // Default data covers the whole window. An explicit data configuration may
            // select an interval; coupling offsets still come from the complete window.
            plan[0].Kind = "data"; plan[0].MaxAnalysisSeconds = 0;
            return plan;
        }

        private static DeviceInfo Resolve(string name)
        {
            foreach (DeviceInfo device in Acquisition.ListDevices())
                if ((String.IsNullOrEmpty(name) || String.Equals(name, device.Name, StringComparison.OrdinalIgnoreCase)) &&
                    device.Product.IndexOf("9239", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    device.Channels != null && device.Channels.Length >= 4) return device;
            throw new DaqException(-1, String.IsNullOrEmpty(name) ? "未发现具有四个电压输入通道的 NI 9239。" : "未发现指定的四通道 NI 9239：" + name);
        }

        private static void Report(Action<CaptureProgress> callback, long cycle, CaptureProgress source, string phase)
        {
            if (callback == null || source == null) return;
            callback(new CaptureProgress {
                Samples = source.Samples, Bytes = source.Bytes, Rate = source.Rate, Elapsed = source.Elapsed,
                QueueDepth = source.QueueDepth, State = "cycle " + cycle.ToString(Inv) + " / " + phase
            });
        }

        private static CaptureOptions CopyCapture(CaptureOptions source)
        {
            return new CaptureOptions { Mode = "short", Device = source.Device ?? "", Format = "bin",
                Coupling = SessionIO.NormalizeCoupling(source.Coupling), EnabledChannels = SessionIO.NormalizeEnabledChannels(source.EnabledChannels),
                Rate = source.Rate, Seconds = source.Seconds, SegmentBytes = source.SegmentBytes };
        }

        private static void ValidateCapture(CaptureOptions options)
        {
            if (!Finite(options.Rate) || options.Rate <= 0 || options.Rate > 50000)
                throw new ArgumentException("持续采样率必须大于 0 且不超过 50000 S/s。");
            if (!Finite(options.Seconds) || options.Seconds <= 0 || !Finite(options.Seconds * options.Rate) ||
                options.Seconds * options.Rate >= Int64.MaxValue)
                throw new ArgumentException("持续采样的时间窗口必须为有效正数。");
            if (options.SegmentBytes < 1024 || options.SegmentBytes > 1073741824)
                throw new ArgumentException("临时分段大小必须在 1 KiB–1 GiB 范围内。");
        }

        private static AnalysisOptions CopyAnalysis(AnalysisOptions source)
        {
            return new AnalysisOptions {
                Kind = source.Kind, Coupling = source.Coupling, Channel = source.Channel, ReferenceChannel = source.ReferenceChannel,
                ReferenceMode = source.ReferenceMode, Frequency = source.Frequency,
                ReferencePhaseDegrees = source.ReferencePhaseDegrees, Tau = source.Tau,
                Filter = source.Filter, Cutoff = source.Cutoff, HighCutoff = source.HighCutoff, NotchQ = source.NotchQ,
                FftSize = source.FftSize, StartSeconds = source.StartSeconds, EndSeconds = source.EndSeconds,
                SearchFraction = source.SearchFraction, MaxPlotPoints = source.MaxPlotPoints, Interactive=source.Interactive,
                MaxAnalysisSeconds = source.MaxAnalysisSeconds, StoreTimeSeriesCsv = source.StoreTimeSeriesCsv,
                Calibration=source.Calibration, ChannelSettings = CopyChannels(source.ChannelSettings),
                MeasurementChannels = CopyMeasurements(source.MeasurementChannels),
                VirtualChannels = VirtualChannelProgram.CopyDefinitions(source.VirtualChannels)
            };
        }

        private static ChannelProcessingOptions[] CopyChannels(ChannelProcessingOptions[] source)
        {
            if (source == null) return null;
            var copy = new ChannelProcessingOptions[source.Length];
            for (int i = 0; i < source.Length; i++)
            {
                ChannelProcessingOptions item = source[i];
                if (item != null) copy[i] = new ChannelProcessingOptions {
                    AutoFft=item.AutoFft, AutoSpacing=item.AutoSpacing, AutoOverlap=item.AutoOverlap, ExplicitBand=item.ExplicitBand,
                    Channel = item.Channel, Enabled = item.Enabled, TimeEnabled = item.TimeEnabled, StatsEnabled = item.StatsEnabled, PsdEnabled = item.PsdEnabled, TargetHz = item.TargetHz, Overlap = item.Overlap, SpectrumMode = item.SpectrumMode, Alias = item.Alias, Unit = item.Unit, Coupling = item.Coupling, Filter = item.Filter,
                    Cutoff = item.Cutoff, HighCutoff = item.HighCutoff, NotchQ = item.NotchQ, FftSize = item.FftSize,
                    FrequencyMinimum = item.FrequencyMinimum, FrequencyMaximum = item.FrequencyMaximum
                };
            }
            return copy;
        }

        private static MeasurementChannelOptions[] CopyMeasurements(MeasurementChannelOptions[] source)
        {
            if (source == null) return null;
            var copy = new MeasurementChannelOptions[source.Length];
            for (int i = 0; i < source.Length; i++)
            {
                MeasurementChannelOptions item = source[i];
                if (item != null) copy[i] = new MeasurementChannelOptions {
                    Channel = item.Channel, Enabled = item.Enabled, ReferenceMode = item.ReferenceMode, DisplayMode = item.DisplayMode,
                    Method=item.Method,SearchHz=item.SearchHz,SearchPpm=item.SearchPpm,SearchUnit=item.SearchUnit,
                    SegmentSeconds=item.SegmentSeconds,TrackingSeconds=item.TrackingSeconds,Diagnose=item.Diagnose,
                    ManualTrackingSeconds=item.ManualTrackingSeconds,ManualSegmentSeconds=item.ManualSegmentSeconds,ExplicitFrequency=item.ExplicitFrequency,
                    ReferenceChannel = item.ReferenceChannel, Frequency = item.Frequency,
                    ReferencePhaseDegrees = item.ReferencePhaseDegrees, Tau = item.Tau,
                    StartSeconds = item.StartSeconds, EndSeconds = item.EndSeconds, SearchFraction = item.SearchFraction
                };
            }
            return copy;
        }

        private static SessionInfo Metadata(SessionInfo source)
        {
            SessionInfo metadata = new SessionInfo {
                SchemaVersion = source.SchemaVersion, Mode = "continuous", Source = source.Source,
                State = source.State, Format = source.Format, Device = source.Device, Product = source.Product,
                Serial = source.Serial, StartedUtc = source.StartedUtc, EndedUtc = source.EndedUtc, Error = source.Error,
                Rate = source.Rate, RateRequested = source.RateRequested, SampleCount = source.SampleCount,
                FirstSampleIndex = source.FirstSampleIndex, SegmentBytes = source.SegmentBytes,
                ChannelNames = source.ChannelNames == null ? new string[0] : (string[])source.ChannelNames.Clone(),
                EnabledChannels = SessionIO.NormalizeSessionChannels(source),
                Warnings = source.Warnings == null ? new string[0] : (string[])source.Warnings.Clone(), Recovered = source.Recovered,
                Directory = "", SourceDirectory = "", DataFiles = new string[0], Segments = new SegmentInfo[0]
            };
            SessionIO.CopyProcessingMetadata(source, metadata);
            return metadata;
        }

        private static bool Finite(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value); }
    }
}
