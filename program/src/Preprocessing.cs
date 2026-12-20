using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

namespace Ni9239
{
    // One disk-backed full-window transformation shared by every analysis and export.
    public static class SignalProcessing
    {
        private static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue }; }

        public static ChannelProcessingOptions[] Channels(AnalysisOptions options)
        {
            int count = 4 + (options == null || options.VirtualChannels == null ? 0 : options.VirtualChannels.Length);
            if (options != null && options.ChannelSettings != null) foreach (ChannelProcessingOptions item in options.ChannelSettings)
                if (item != null) count = Math.Max(count, item.Channel + 1);
            return Channels(options, count);
        }

        public static ChannelProcessingOptions[] Channels(AnalysisOptions options, int channelCount)
        {
            if (channelCount < 4 || channelCount > 4 + VirtualChannelProgram.MaximumFunctions) throw new ArgumentException("通道处理配置的数量无效。");
            string fallback = SessionIO.NormalizeCoupling(options == null ? "dc" : options.Coupling);
            var settings = new ChannelProcessingOptions[channelCount];
            for (int c = 0; c < channelCount; c++) settings[c] = new ChannelProcessingOptions { Channel = c, Coupling = fallback, Alias = ChannelMetadata.Identity(c), Unit = "V" };
            if (options == null) return settings;
            if (options.ChannelSettings == null)
            {
                if ((options.Kind == "filter" || options.Kind == "fft") && (options.Filter ?? "none") != "none")
                    for (int c = 0; c < channelCount; c++) if (options.Kind == "filter" || c == options.Channel)
                    {
                        settings[c].Enabled = true; settings[c].Filter = options.Filter; settings[c].Cutoff = options.Cutoff;
                        settings[c].HighCutoff = options.HighCutoff; settings[c].NotchQ = options.NotchQ;
                    }
                return settings;
            }
            var seen = new bool[channelCount];
            foreach (ChannelProcessingOptions source in options.ChannelSettings)
            {
                if (source == null) continue;
                if (source.Channel < 0 || source.Channel >= channelCount || seen[source.Channel])
                    throw new ArgumentException("通道处理配置必须使用有效且不重复的通道编号。");
                seen[source.Channel] = true;
                settings[source.Channel] = new ChannelProcessingOptions {
                    Channel = source.Channel, Enabled = source.Enabled, TimeEnabled = source.TimeEnabled, StatsEnabled = source.StatsEnabled, PsdEnabled = source.PsdEnabled, AutoFft=source.AutoFft, AutoOverlap=source.AutoOverlap, AutoSpacing=source.AutoSpacing, ExplicitBand=source.ExplicitBand,
                    TargetHz = source.TargetHz, Overlap = source.Overlap, SpectrumMode = source.SpectrumMode, Alias = ChannelMetadata.NormalizeAlias(source.Alias, source.Channel), Unit = ChannelMetadata.NormalizeUnit(source.Unit),
                    Coupling = SessionIO.NormalizeCoupling(String.IsNullOrWhiteSpace(source.Coupling) ? fallback : source.Coupling),
                    Filter = (source.Filter ?? "none").Trim().ToLowerInvariant(),
                    Cutoff = source.Cutoff, HighCutoff = source.HighCutoff, NotchQ = source.NotchQ, FftSize = source.FftSize,
                    FrequencyMinimum = source.FrequencyMinimum, FrequencyMaximum = source.FrequencyMaximum
                };
            }
            return settings;
        }

        public static AnalysisOptions AppliedOptions(SessionInfo session)
        {
            if (session == null || !session.ProcessingApplied || String.IsNullOrWhiteSpace(session.ProcessingConfiguration)) return null;
            try { return Json().Deserialize<AnalysisOptions>(session.ProcessingConfiguration); }
            catch (ArgumentException) { throw new InvalidDataException("已处理记录的处理配置元数据无法读取。"); }
        }

        public static SessionInfo Prepare(SessionInfo source, AnalysisOptions options, string outputRoot, CancellationToken cancel)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (options == null) throw new ArgumentNullException("options");
            if (source.ProcessingApplied) { ChannelMetadata.Apply(source, options.ChannelSettings); return source; }
            if (SessionIO.ChannelCount(source) != 4) throw new InvalidDataException("未处理采集输入必须保留四个物理通道槽位。");
            if (!(source.Rate > 0) || !AnalysisEngine.Finite(source.Rate) || source.SampleCount < 0)
                throw new InvalidDataException("采集记录的实际采样率或样本数无效。");
            bool[] physical = SessionIO.NormalizeEnabledChannels(source.EnabledChannels);
            VirtualChannelDefinition[] definitions = VirtualChannelProgram.CopyDefinitions(options.VirtualChannels);
            VirtualChannelProgram program = VirtualChannelProgram.Compile(definitions, physical);
            int stride = program.ChannelCount;
            var active = new bool[stride]; var names = new string[stride];
            Array.Copy(physical, active, 4); Array.Copy(source.ChannelNames, names, 4);
            for (int i = 0; i < definitions.Length; i++) { names[4 + i] = definitions[i].Name; active[4 + i] = definitions[i].Enabled; }
            ChannelProcessingOptions[] settings = Channels(options, stride);
            var profile=options.Calibration;
            double rate=source.Rate;
            double[] gains=null;
            if(profile!=null)
            {
                profile.Validate();
                if(!profile.Matches(source))throw new ArgumentException("校准配置与当前设备不匹配，请重新校准。");
                rate*=profile.RateFactor;
                gains=new double[4];
                for(int c=0;c<4;c++)gains[c]=profile.Inputs[c]==null?1:profile.Inputs[c].Gain;
            }
            var filters = new FilterChain[stride]; bool needsMeans = false;
            for (int c = 0; c < stride; c++) if (active[c])
            {
                ChannelProcessingOptions setting = settings[c]; needsMeans |= setting.Coupling == "ac";
                filters[c] = new FilterChain(new AnalysisOptions {
                    Filter = setting.Enabled ? setting.Filter : "none", Cutoff = setting.Cutoff,
                    HighCutoff = setting.HighCutoff, NotchQ = setting.NotchQ
                }, rate);
            }
            cancel.ThrowIfCancellationRequested();
            double[] offsets = needsMeans ? CompleteMeans(source, program, active, settings, gains, cancel) : new double[stride];
            var processed = new SessionInfo {
                Mode = source.Mode, Source = source.Source, Format = "bin", Device = source.Device,
                Product = source.Product, Serial = source.Serial, StartedUtc = source.StartedUtc,
                Rate = rate, RateRequested = source.RateRequested, FirstSampleIndex = source.FirstSampleIndex,
                SegmentBytes = source.SegmentBytes, ChannelNames = names, VirtualChannels = definitions,
                EnabledChannels = active, Recovered = source.Recovered, Warnings = (string[])(source.Warnings ?? new string[0]).Clone(),
                Directory = SessionIO.NewDirectory(outputRoot, "processed"), SourceDirectory = "",
                State = "processing", ProcessingApplied = true, DataBasis = "processed voltage",
                InputClippedSamples = new long[stride],
                ProcessingConfiguration = Json().Serialize(new {
                    SchemaVersion = 2, Coupling = SessionIO.NormalizeCoupling(options.Coupling), VirtualChannels = definitions,
                    ChannelSettings = settings, DcOffsetsV = offsets, Calibration=profile, DeviceRateHz=source.Rate,
                    Policy = "optional software gain and common rate correction, then arithmetic functions use corrected physical and earlier function samples; then independent full-window channel mean removal and one causal filter; disabled analysis filters bypassed; every consumer and saved sample uses this processed stream",
                    StatePolicy = "filter state continuous across blocks and segments; reset only at full window start; interval selection after preprocessing",
                    SavedDataPolicy = "processed samples only; measured input is temporary disk staging, never a separate formal export"
                })
            };
            SessionIO.CopyAcquisitionMetadata(source, processed);
            ChannelMetadata.Copy(source, processed); ChannelMetadata.Apply(processed, options.ChannelSettings);
            for (int c = 0; c < settings.Length; c++) { settings[c].Alias = ChannelMetadata.Name(processed, c); settings[c].Unit = ChannelMetadata.Unit(processed, c); }
            var description = Json().Deserialize<Dictionary<string, object>>(processed.ProcessingConfiguration);
            description["ChannelSettings"] = settings; description["ChannelDescriptions"] = ChannelMetadata.Snapshot(processed);
            description["NumericBasis"] = ChannelMetadata.NumericBasis; description["LegacyVoltageFieldPolicy"] = ChannelMetadata.LegacyVoltageFieldPolicy;
            processed.ProcessingConfiguration = Json().Serialize(description);
            long expected = source.FirstSampleIndex;
            SessionWriter writer = null;
            try
            {
                writer = new SessionWriter(processed);
                var frame = new double[stride]; var clipped = new bool[stride];
                foreach (SampleBlock block in SessionIO.Read(source, cancel))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (block.StartIndex != expected) throw new InvalidDataException("共用处理输入出现样本缺口或重叠。");
                    double[] values = new double[checked(block.Count * stride)];
                    for (int i = 0; i < block.Count; i++)
                    {
                        if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                        EvaluateFrame(block, i, program, frame, gains);
                        for (int c = 0; c < 4; c++) clipped[c] = physical[c] && Math.Abs(block.Data[i*block.Stride+c]) >= 10;
                        program.PropagateClipping(clipped);
                        for (int c = 0; c < stride; c++) if (active[c])
                        {
                            if (clipped[c]) processed.InputClippedSamples[c] = checked(processed.InputClippedSamples[c] + 1);
                            double value = filters[c].Push(frame[c] - offsets[c]);
                            if (!AnalysisEngine.Finite(value)) throw new InvalidDataException(SessionIO.ChannelLabel(processed, c) + " 共用滤波结果非有限，已停止处理。");
                            values[stride * i + c] = value;
                        }
                    }
                    writer.Write(new SampleBlock { StartIndex = block.StartIndex, Count = block.Count, Stride = stride, Rate = rate, Data = values });
                    expected = checked(expected + block.Count);
                }
                if (processed.SampleCount != source.SampleCount) throw new InvalidDataException("处理后样本数与采集记录不一致。");
                cancel.ThrowIfCancellationRequested();
                processed.State = source.State == "completed" ? "completed" : source.State;
                processed.Error = source.Error;
                return processed;
            }
            catch (Exception error)
            {
                processed.State = error is OperationCanceledException ? "cancelled" : "failed";
                processed.Error = error.Message; throw;
            }
            finally
            {
                processed.EndedUtc = source.EndedUtc;
                if (writer != null) writer.Dispose();
                SessionIO.Save(processed);
            }
        }

        private static void EvaluateFrame(SampleBlock block, int scan, VirtualChannelProgram program, double[] values, double[] gains)
        {
            Array.Copy(block.Data, scan * block.Stride, values, 0, 4);
            for (int c = 0; c < 4; c++) if (!AnalysisEngine.Finite(values[c])) throw new InvalidDataException("采集数据包含非有限电压。");
            if(gains!=null)for(int c=0;c<4;c++)values[c]*=gains[c];
            try { program.Evaluate(values); }
            catch (InvalidDataException error) { throw new InvalidDataException("样本 " + (block.StartIndex + scan).ToString(CultureInfo.InvariantCulture) + "：" + error.Message, error); }
        }

        private static double[] CompleteMeans(SessionInfo source, VirtualChannelProgram program, bool[] active, ChannelProcessingOptions[] settings, double[] gains, CancellationToken cancel)
        {
            int stride = program.ChannelCount;
            var sums = new double[stride]; var compensation = new double[stride]; var frame = new double[stride];
            long count = 0;
            foreach (SampleBlock block in SessionIO.Read(source, cancel))
            {
                cancel.ThrowIfCancellationRequested();
                for (int i = 0; i < block.Count; i++)
                {
                    if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                    EvaluateFrame(block, i, program, frame, gains);
                    for (int c = 0; c < stride; c++) if (active[c] && settings[c].Coupling == "ac")
                    {
                        double add = frame[c] - compensation[c], total = sums[c] + add;
                        if (!AnalysisEngine.Finite(total)) throw new InvalidDataException("通道均值累计溢出，已停止处理。");
                        compensation[c] = (total - sums[c]) - add; sums[c] = total;
                    }
                    count = checked(count + 1);
                }
            }
            if (count != source.SampleCount) throw new InvalidDataException("完整记录的实际样本数不符，无法统一去直流。");
            if (count > 0) for (int c = 0; c < stride; c++) sums[c] /= count;
            return sums;
        }
    }
}
