using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Ni9239
{
    public sealed class CouplingAxis
    {
        public int Channel;
        public string Metric = "rms";
    }

    public sealed class CouplingDimension
    {
        public int Id, Channel;
        public string Metric = "rms", DefinitionKey = "", Alias = "", SignalUnit = "1";
        public string Unit { get { return CouplingMetrics.MeasurementUnit(this); } }
        public string CsvPrefix { get { return CouplingMetrics.ColumnPrefix(this); } }
        public string ChannelName { get { return CouplingMetrics.IsTime(Metric) ? "" : CouplingMetrics.ChannelName(Channel); } }
        public CouplingDimension Copy() { return (CouplingDimension)MemberwiseClone(); }
    }

    public sealed class CouplingOptions
    {
        public bool Enabled = true;
        public CouplingDimension[] Dimensions;
        public int XDimension = 1, YDimension = 2, NextDimensionId = 3;
        // Retained for old configuration migration and source compatibility only.
        // Explicit Dimensions are authoritative when present.
        public CouplingAxis X = new CouplingAxis { Channel = 0 };
        public CouplingAxis Y = new CouplingAxis { Channel = 1 };
        public static CouplingOptions Copy(CouplingOptions source)
        {
            if (source == null) return null;
            var result = new CouplingOptions { Enabled = source.Enabled, XDimension = source.XDimension,
                YDimension = source.YDimension, NextDimensionId = source.NextDimensionId };
            CouplingDimension[] dimensions = source.Dimensions;
            if (dimensions == null)
            {
                var x = source.X ?? new CouplingAxis { Channel = 0 };
                var y = source.Y ?? new CouplingAxis { Channel = 1 };
                bool sameTime = CouplingMetrics.IsTime(x.Metric) && CouplingMetrics.IsTime(y.Metric);
                dimensions = sameTime ? new[] { new CouplingDimension { Id = 1, Channel = -1, Metric = "time" } } :
                    new[] { new CouplingDimension { Id = 1, Channel = x.Channel, Metric = x.Metric },
                        new CouplingDimension { Id = 2, Channel = y.Channel, Metric = y.Metric } };
                result.XDimension = 1; result.YDimension = sameTime ? 1 : 2;
            }
            var copy = new List<CouplingDimension>(); var seen = new HashSet<int>(); int times = 0, maximum = 0;
            foreach (CouplingDimension dimension in dimensions)
            {
                if (dimension == null || dimension.Id <= 0 || !seen.Add(dimension.Id))
                    throw new ArgumentException("耦合图维度编号必须为唯一的正整数。");
                var item = dimension.Copy(); item.Metric = CouplingMetrics.Normalize(item.Metric);
                if (item.Metric == "time") { item.Channel = -1; times++; }
                else if (item.Channel < 0 || item.Channel >= 4 + VirtualChannelProgram.MaximumFunctions)
                    throw new ArgumentException("耦合图维度的通道编号无效。");
                item.Alias=item.Metric=="time"?"时间":ChannelMetadata.NormalizeAlias(item.Alias,item.Channel);
                item.SignalUnit=ChannelMetadata.NormalizeUnit(item.SignalUnit);
                item.DefinitionKey = CouplingMetrics.DefinitionKey(item);
                maximum = Math.Max(maximum, item.Id); copy.Add(item);
            }
            if (times > 1) throw new ArgumentException("当前配置最多保留一个独立时间维度。");
            result.Dimensions = copy.ToArray();
            result.NextDimensionId = Math.Max(Math.Max(1, result.NextDimensionId), checked(maximum + 1));
            CouplingDimension selectedX = CouplingMetrics.GetDimension(result, result.XDimension);
            CouplingDimension selectedY = CouplingMetrics.GetDimension(result, result.YDimension);
            if (copy.Count > 0)
            {
                if (selectedX == null) { selectedX = copy[0]; result.XDimension = selectedX.Id; }
                if (selectedY == null) { selectedY = copy.Count > 1 ? copy[1] : copy[0]; result.YDimension = selectedY.Id; }
            }
            result.X = selectedX == null ? null : new CouplingAxis { Channel = selectedX.Channel, Metric = selectedX.Metric };
            result.Y = selectedY == null ? null : new CouplingAxis { Channel = selectedY.Channel, Metric = selectedY.Metric };
            return result;
        }
    }
    public static class CouplingMetrics
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        public static string[] All { get { return new[] { "time", "rms", "frequency", "mean", "peakToPeak", "lockAmplitude", "lockPhase" }; } }
        public static string Normalize(string metric)
        {
            switch ((metric ?? "").Trim().ToLowerInvariant())
            {
                case "time": return "time";
                case "rms": return "rms";
                case "frequency": return "frequency";
                case "mean": return "mean";
                case "peaktopeak": return "peakToPeak";
                case "lockamplitude": return "lockAmplitude";
                case "lockphase": return "lockPhase";
                default: throw new ArgumentException("未知耦合图指标：" + metric);
            }
        }
        public static bool IsTime(string metric) { return Normalize(metric) == "time"; }
        public static bool IsLockIn(string metric) { string key = Normalize(metric); return key == "lockAmplitude" || key == "lockPhase"; }
        public static string Label(string metric)
        {
            switch (Normalize(metric))
            {
                case "time": return "时间";
                case "rms": return "有效值 RMS";
                case "frequency": return "目标频段峰频";
                case "mean": return "平均值";
                case "peakToPeak": return "峰峰值";
                case "lockAmplitude": return "锁相 R（等效有效值）";
                default: return "锁相相位";
            }
        }
        public static string Unit(string metric)
        {
            switch (Normalize(metric)) { case "time": return "Unix s UTC"; case "frequency": return "Hz"; case "lockPhase": return "°"; default: return "1"; }
        }
        public static string ChannelName(int channel) { return channel < 4 ? "ai" + channel.ToString(Inv) : "f" + (channel - 3).ToString(Inv); }
        public static string AxisLabel(CouplingAxis axis)
        { return axis == null ? "未选择" : IsTime(axis.Metric) ? "时间 / UTC" : ChannelName(axis.Channel) + " · " + Label(axis.Metric) + " / " + Unit(axis.Metric); }
        public static string MeasurementUnit(CouplingDimension dimension)
        { return dimension==null?"1":dimension.Metric=="time"||dimension.Metric=="frequency"||dimension.Metric=="lockPhase"?Unit(dimension.Metric):String.IsNullOrWhiteSpace(dimension.SignalUnit)?"1":dimension.SignalUnit.Trim(); }
        public static string DimensionLabel(CouplingDimension dimension)
        { return dimension == null ? "未选择" : "D" + dimension.Id.ToString(Inv) + " · " + (IsTime(dimension.Metric)?"时间":(String.IsNullOrWhiteSpace(dimension.Alias)?ChannelName(dimension.Channel):dimension.Alias)+" · "+Label(dimension.Metric)+" / "+ChannelMetadata.UnitText(dimension.Unit)); }
        public static string ColumnPrefix(CouplingDimension dimension)
        {
            using(var hash=System.Security.Cryptography.SHA256.Create())
            { string suffix=BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(DefinitionKey(dimension)))).Replace("-","").Substring(0,12).ToLowerInvariant();return "d"+dimension.Id.ToString(Inv)+"_"+(IsTime(dimension.Metric)?"time_unix_s_UTC":ChannelName(dimension.Channel)+"_"+dimension.Metric)+"_"+suffix; }
        }
        public static string DefinitionKey(CouplingDimension dimension)
        {
            if (dimension == null) throw new ArgumentNullException("dimension");
            string metric = Normalize(dimension.Metric);
            string unit=ChannelMetadata.NormalizeUnit(MeasurementUnit(dimension));
            return "d" + dimension.Id.ToString(Inv) + "|" + (metric == "time" ? "time" : dimension.Channel.ToString(Inv) + "|" + metric+"|u"+unit.Length.ToString(Inv)+":"+unit);
        }
        public static CouplingOptions NormalizeOptions(CouplingOptions options) { return CouplingOptions.Copy(options); }
        public static CouplingDimension GetDimension(CouplingOptions options, int id)
        {
            if (options == null) return null;
            if (options.Dimensions == null) return GetDimension(CouplingOptions.Copy(options), id);
            foreach (CouplingDimension dimension in options.Dimensions) if (dimension != null && dimension.Id == id) return dimension;
            return null;
        }
        public static bool SameAxes(CouplingPoint point, CouplingOptions options)
        { CouplingPoint projection; return TryProject(point, options, out projection); }
        public static bool TryProject(CouplingPoint point, CouplingOptions options, out CouplingPoint projection)
        {
            projection = null;
            if (point == null || options == null) return false;
            CouplingOptions frozen = CouplingOptions.Copy(options);
            CouplingDimension x = GetDimension(frozen, frozen.XDimension), y = GetDimension(frozen, frozen.YDimension);
            if (x == null || y == null) return false;
            CouplingDimensionValue xv = FindValue(point, DefinitionKey(x)), yv = FindValue(point, DefinitionKey(y));
            if (xv == null || yv == null || !xv.Valid || !yv.Valid || !xv.Value.HasValue || !yv.Value.HasValue ||
                !Finite(xv.Value.Value) || !Finite(yv.Value.Value)) return false;
            projection = point.Copy(); projection.ProjectionValid = true;
            projection.XDimension = x.Id; projection.YDimension = y.Id;
            projection.X = xv.Value.Value; projection.Y = yv.Value.Value;
            projection.XChannel = x.Channel; projection.YChannel = y.Channel;
            projection.XChannelName = x.Metric == "time" ? "" : ChannelName(x.Channel);
            projection.YChannelName = y.Metric == "time" ? "" : ChannelName(y.Channel);
            projection.XMetric = x.Metric; projection.YMetric = y.Metric;
            projection.XUnit = x.Unit; projection.YUnit = y.Unit;
            projection.XFirstSampleIndex = xv.FirstSampleIndex; projection.XSampleCount = xv.SampleCount;
            projection.YFirstSampleIndex = yv.FirstSampleIndex; projection.YSampleCount = yv.SampleCount;
            return true;
        }
        static CouplingDimensionValue FindValue(CouplingPoint point, string definitionKey)
        {
            if (point.Values != null) foreach (CouplingDimensionValue value in point.Values)
                if (value != null && value.DefinitionKey == definitionKey) return value;
            return null;
        }
        static bool Finite(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value); }
        public static bool TryAcquisitionTime(SessionInfo session, out string startedUtc, out string endedUtc, out string midpointUtc, out double unixSeconds, out string reason)
        {
            startedUtc = endedUtc = midpointUtc = ""; unixSeconds = 0; reason = "";
            if (session == null) { reason = "没有采样会话。"; return false; }
            string start = session.AcquisitionStartedUtc, end = session.AcquisitionEndedUtc;
            if (!session.ProcessingApplied && String.Equals(session.Source, "hardware", StringComparison.OrdinalIgnoreCase))
            {
                if (String.IsNullOrWhiteSpace(start)) start = session.StartedUtc;
                if (String.IsNullOrWhiteSpace(end)) end = session.EndedUtc;
            }
            DateTimeOffset first, last;
            if (String.IsNullOrWhiteSpace(start) || String.IsNullOrWhiteSpace(end) ||
                !DateTimeOffset.TryParse(start, Inv, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out first) ||
                !DateTimeOffset.TryParse(end, Inv, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out last))
            { reason = "缺少可确认的源采样开始/结束 UTC；不会使用处理或保存结束时间代替。"; return false; }
            long firstTicks = first.UtcDateTime.Ticks, lastTicks = last.UtcDateTime.Ticks;
            if (lastTicks < firstTicks) { reason = "源采样结束时间早于开始时间。"; return false; }
            long middleTicks = firstTicks + (lastTicks - firstTicks) / 2;
            startedUtc = first.UtcDateTime.ToString("o", Inv); endedUtc = last.UtcDateTime.ToString("o", Inv);
            midpointUtc = new DateTime(middleTicks, DateTimeKind.Utc).ToString("o", Inv);
            unixSeconds = (middleTicks - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks) / (double)TimeSpan.TicksPerSecond;
            return true;
        }        internal static Dictionary<string, object> Dictionary(object value)
        {
            if (value == null) return null;
            var result = value as Dictionary<string, object>;
            if (result != null) return result;
            var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
            return json.Deserialize<Dictionary<string, object>>(json.Serialize(value));
        }
        static bool Flag(Dictionary<string, object> values, string name, bool fallback)
        { object value; return values != null && values.TryGetValue(name, out value) && value != null ? Convert.ToBoolean(value, Inv) : fallback; }
        static bool TryNumber(Dictionary<string, object> values, string name, out double number)
        {
            number = 0; object value;
            if (values == null || !values.TryGetValue(name, out value) || value == null) return false;
            try { number = Convert.ToDouble(value, Inv); return !Double.IsNaN(number) && !Double.IsInfinity(number); }
            catch (FormatException) { return false; } catch (InvalidCastException) { return false; } catch (OverflowException) { return false; }
        }
        static bool TryInteger(Dictionary<string, object> values, string name, out long number)
        {
            number = 0; object value;
            if (values == null || !values.TryGetValue(name, out value) || value == null) return false;
            try { number = Convert.ToInt64(value, Inv); return true; }
            catch (FormatException) { return false; } catch (InvalidCastException) { return false; } catch (OverflowException) { return false; }
        }
        static Dictionary<string, object> ChannelRow(AnalysisResult result, int channel, bool coupling)
        {
            if (result == null) return null;
            Dictionary<string, object> summary = Dictionary(result.Summary); if (summary == null || summary.ContainsKey("error")) return null;
            object rows;
            if ((coupling && summary.TryGetValue("couplingMetrics", out rows)) || summary.TryGetValue("channels", out rows))
            {
                var list = rows as IEnumerable; if (list == null) return null;
                foreach (object item in list)
                {
                    Dictionary<string, object> row = Dictionary(item); double value;
                    if (TryNumber(row, "channel", out value) && value == channel) return row;
                }
                return null;
            }
            // Single-channel legacy lock-in results carry their physical identity in the series.
            if (!coupling && result.Series != null && result.Series.Count > 0 && result.Series[0].Channel == channel) return summary;
            return null;
        }
        public static bool TryValue(AnalysisResult data, AnalysisResult lockin, CouplingAxis axis, out double value, out string reason)
        {
            long first, count;
            return TryValue(data, lockin, axis, out value, out first, out count, out reason);
        }
        internal static bool TryValue(AnalysisResult data, AnalysisResult lockin, CouplingAxis axis,
            out double value, out long first, out long count, out string reason)
        {
            value = 0; first = count = 0; reason = "";
            if (axis == null || axis.Channel < 0) { reason = "请选择有效的耦合图通道。"; return false; }
            string metric;
            try { metric = Normalize(axis.Metric); } catch (ArgumentException error) { reason = error.Message; return false; }
            bool demodulated = IsLockIn(metric);
            Dictionary<string, object> row = ChannelRow(demodulated ? lockin : data, axis.Channel, !demodulated);
            if (row == null) { reason = AxisLabel(axis) + " 尚无本轮计算结果。"; return false; }
            if (!Flag(row, "captured", true) || !Flag(row, "enabled", true) || !Flag(row, "valid", true))
            { reason = AxisLabel(axis) + (demodulated ? " 锁相未开启或当前结果无效。" : " 当前结果不可用。"); return false; }
            if (demodulated)
            {
                double validRows;
                if (!TryNumber(row, "validRows", out validRows) || validRows <= 0)
                { reason = AxisLabel(axis) + " 没有已稳定的有效锁相输出。"; return false; }
            }
            string field = metric == "rms" ? "rmsV" : metric == "mean" ? "meanV" : metric == "peakToPeak" ? "peakToPeakV" :
                metric == "frequency" ? "peakFrequencyHz" : metric == "lockAmplitude" ? "RMeanVrms" : "meanVectorPhaseDegrees";
            if (metric == "frequency" && !Flag(row, "frequencyValid", true))
            { object frequencyReason; reason = AxisLabel(axis) + " · " + (row.TryGetValue("frequencyReason", out frequencyReason) && frequencyReason != null ? Convert.ToString(frequencyReason, Inv) : "目标频段内没有可用的非直流 PSD 峰频率。"); return false; }
            if (!TryNumber(row, field, out value)) { reason = AxisLabel(axis) + " 结果为空或不是有限数值。"; return false; }
            TryInteger(row, "firstSampleIndex", out first);
            if (!TryInteger(row, "sampleCount", out count)) TryInteger(row, "count", out count);
            return true;
        }
        internal static void SetFrequencyMetadata(CouplingDimensionValue value,AnalysisResult data,int channel)
        {
            Dictionary<string,object> row=ChannelRow(data,channel,true);double number;
            if(TryNumber(row,"frequencyMinimumHz",out number))value.FrequencyMinimumHz=number;
            if(TryNumber(row,"frequencyMaximumHz",out number))value.FrequencyMaximumHz=number;
            if(TryNumber(row,"resolutionHz",out number))value.FrequencyResolutionHz=number;
            if(TryNumber(row,"fftSize",out number))value.FftSize=(int)number;
        }
    }

    public sealed class CouplingDimensionValue
    {
        public int DimensionId;
        public string DefinitionKey = "", Reason = "", Alias = "", Unit = "1";
        public double? Value;
        public bool Valid;
        public double? FrequencyMinimumHz,FrequencyMaximumHz,FrequencyResolutionHz;
        public int? FftSize;
        public long FirstSampleIndex, SampleCount;
        public CouplingDimensionValue Copy() { return (CouplingDimensionValue)MemberwiseClone(); }
    }

    public sealed class CouplingPoint
    {
        public long Id, Cycle, SampleCount, FirstSampleIndex;
        public string AcquisitionKey = "", CapturedUtc = "", Mode = "";
        public string AcquisitionStartedUtc = "", AcquisitionEndedUtc = "", MidpointUtc = "", TimeReason = "";
        public bool TimeValid;
        public double SampleRateHz;
        public CouplingDimensionValue[] Values = new CouplingDimensionValue[0];
        // A projected view for existing scatter rendering; Values are the source of truth.
        public int XDimension, YDimension, XChannel, YChannel;
        public bool ProjectionValid;
        public double X, Y;
        public string XChannelName = "", YChannelName = "", XMetric = "", YMetric = "", XUnit = "", YUnit = "";
        public long XFirstSampleIndex, XSampleCount, YFirstSampleIndex, YSampleCount;
        internal CouplingPoint Copy()
        {
            var copy = (CouplingPoint)MemberwiseClone();
            if (Values == null) copy.Values = new CouplingDimensionValue[0];
            else { copy.Values = new CouplingDimensionValue[Values.Length]; for (int i = 0; i < Values.Length; i++) copy.Values[i] = Values[i] == null ? null : Values[i].Copy(); }
            return copy;
        }
    }

    public sealed class CouplingHistorySnapshot
    {
        readonly CouplingPoint[] points;
        readonly CouplingDimension[] definitions;
        internal CouplingHistorySnapshot(IEnumerable<CouplingPoint> source, IEnumerable<CouplingDimension> dimensions)
        {
            var copy = new List<CouplingPoint>(); foreach (CouplingPoint point in source) copy.Add(point.Copy()); points = copy.ToArray();
            var dimCopy = new List<CouplingDimension>(); foreach (CouplingDimension dimension in dimensions) dimCopy.Add(dimension.Copy());
            dimCopy.Sort(delegate(CouplingDimension a, CouplingDimension b) { int id = a.Id.CompareTo(b.Id); return id == 0 ? StringComparer.Ordinal.Compare(a.DefinitionKey, b.DefinitionKey) : id; }); definitions = dimCopy.ToArray();
        }
        public int Count { get { return points.Length; } }
        public IList<CouplingPoint> Points
        { get { var copy = new List<CouplingPoint>(); foreach (CouplingPoint point in points) copy.Add(point.Copy()); return copy.AsReadOnly(); } }
        public IList<CouplingDimension> Definitions
        { get { var copy = new List<CouplingDimension>(); foreach (CouplingDimension dimension in definitions) copy.Add(dimension.Copy()); return copy.AsReadOnly(); } }
        public IList<CouplingPoint> Project(CouplingOptions options)
        {
            var projected = new List<CouplingPoint>(); foreach (CouplingPoint point in points) { CouplingPoint value; if (CouplingMetrics.TryProject(point, options, out value)) projected.Add(value); } return projected.AsReadOnly();
        }
        static string Csv(string value) { return "\"" + (value ?? "").Replace("\"", "\"\"") + "\""; }
        static string Number(double value) { return value.ToString("G17", CultureInfo.InvariantCulture); }
        static string Integer(long value) { return value.ToString(CultureInfo.InvariantCulture); }
        static string Prefix(CouplingDimension dimension)
        { return dimension.CsvPrefix; }
        public void ExportCsv(string path)
        {
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                var header = new List<string> { "record_id", "acquisition_key", "mode", "cycle", "sample_count", "sample_rate_Hz", "first_sample_index", "acquisition_started_utc", "acquisition_ended_utc", "midpoint_utc", "time_valid", "time_reason" };
                foreach (CouplingDimension dimension in definitions)
                {
                    string prefix = Prefix(dimension);
                    header.Add(prefix + "_value"); header.Add(prefix + "_valid"); header.Add(prefix + "_reason");
                    header.Add(prefix + "_first_sample_index"); header.Add(prefix + "_sample_count");
                    header.Add(prefix + "_alias"); header.Add(prefix + "_unit");
                    if(dimension.Metric=="frequency"){header.Add(prefix+"_band_min_Hz");header.Add(prefix+"_band_max_Hz");header.Add(prefix+"_resolution_Hz");header.Add(prefix+"_fft_size");}
                }
                writer.WriteLine(String.Join(",", header.ToArray()));
                foreach (CouplingPoint point in points)
                {
                    var row = new List<string> { Integer(point.Id), Csv(point.AcquisitionKey), Csv(point.Mode), Integer(point.Cycle), Integer(point.SampleCount), Number(point.SampleRateHz), Integer(point.FirstSampleIndex), Csv(point.AcquisitionStartedUtc), Csv(point.AcquisitionEndedUtc), Csv(point.MidpointUtc), point.TimeValid ? "1" : "0", Csv(point.TimeReason) };
                    var recorded = new Dictionary<string, CouplingDimensionValue>(StringComparer.Ordinal);
                    foreach (CouplingDimensionValue value in point.Values) if (value != null) recorded[value.DefinitionKey] = value;
                    foreach (CouplingDimension dimension in definitions)
                    {
                        CouplingDimensionValue found; recorded.TryGetValue(dimension.DefinitionKey, out found);
                        row.Add(found != null && found.Valid && found.Value.HasValue ? Number(found.Value.Value) : "");
                        row.Add(found != null && found.Valid ? "1" : "0");
                        row.Add(Csv(found == null ? "not_recorded_for_this_capture" : found.Reason));
                        row.Add(found == null ? "" : Integer(found.FirstSampleIndex)); row.Add(found == null ? "" : Integer(found.SampleCount));
                        row.Add(Csv(found==null?dimension.Metric=="time"?"时间":dimension.Alias:found.Alias));row.Add(Csv(found==null?dimension.Unit:found.Unit));
                        if(dimension.Metric=="frequency") { row.Add(found!=null&&found.FrequencyMinimumHz.HasValue?Number(found.FrequencyMinimumHz.Value):"");row.Add(found!=null&&found.FrequencyMaximumHz.HasValue?Number(found.FrequencyMaximumHz.Value):"");row.Add(found!=null&&found.FrequencyResolutionHz.HasValue?Number(found.FrequencyResolutionHz.Value):"");row.Add(found!=null&&found.FftSize.HasValue?Integer(found.FftSize.Value):""); }
                    }
                    writer.WriteLine(String.Join(",", row.ToArray()));
                }
            }
        }
        public void ExportJson(string path, CouplingOptions currentConfiguration = null)
        {
            CouplingOptions options = CouplingOptions.Copy(currentConfiguration);
            object configuration = options == null ? null : new { options.Enabled, options.Dimensions, options.XDimension, options.YDimension, options.NextDimensionId };
            var records = new List<object>();
            foreach (CouplingPoint point in points) records.Add(new { point.Id, point.AcquisitionKey, point.Mode, point.Cycle, point.SampleCount, point.SampleRateHz, point.FirstSampleIndex,
                point.AcquisitionStartedUtc, point.AcquisitionEndedUtc, point.MidpointUtc, point.TimeValid, point.TimeReason, point.Values });
            var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
            File.WriteAllText(path, json.Serialize(new { schemaVersion = 2, kind = "coupling", createdUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), configuration = configuration,
                timePolicy = "UTC midpoint of source acquisition start/end; numeric time dimensions use Unix seconds UTC; processing/save completion times are excluded",
                frequencyPolicy = "highest positive finite non-DC Welch PSD bin within each channel's inclusive FrequencyMinimum/FrequencyMaximum target band; identical to channel statistics; no interpolation or zero padding; invalid values retain their reason", recordCount = points.Length, pointCount = points.Length, definitions = definitions, records = records }), new UTF8Encoding(false));
        }
    }

    public sealed class CouplingHistory
    {
        readonly object sync = new object();
        readonly List<CouplingPoint> points = new List<CouplingPoint>();
        readonly HashSet<string> consumed = new HashSet<string>(StringComparer.Ordinal);
        readonly Dictionary<string, CouplingDimension> definitions = new Dictionary<string, CouplingDimension>(StringComparer.Ordinal);
        long nextId; int nextDimensionId = 1;
        public int Count { get { lock (sync) return points.Count; } }
        public int NextDimensionId { get { lock (sync) return nextDimensionId; } }
        public IList<CouplingPoint> Points { get { return Snapshot().Points; } }
        public void RegisterDimensions(CouplingOptions options)
        {
            CouplingOptions frozen = CouplingOptions.Copy(options); if (frozen == null) return;
            lock (sync) Register(frozen);
        }
        void Register(CouplingOptions options)
        {
            nextDimensionId = Math.Max(nextDimensionId, options.NextDimensionId);
            foreach (CouplingDimension dimension in options.Dimensions) definitions[dimension.DefinitionKey] = dimension.Copy();
        }
        public CouplingHistorySnapshot Snapshot(CouplingOptions options = null)
        {
            CouplingOptions frozen = CouplingOptions.Copy(options);
            lock (sync)
            {
                var all = new Dictionary<string, CouplingDimension>(definitions, StringComparer.Ordinal);
                if (frozen != null) foreach (CouplingDimension dimension in frozen.Dimensions) all[dimension.DefinitionKey] = dimension.Copy();
                return new CouplingHistorySnapshot(points, all.Values);
            }
        }
        public bool TryAdd(string acquisitionKey, SessionInfo session, AnalysisResult data, AnalysisResult lockin, CouplingOptions options, out CouplingPoint point, out string reason)
        { return TryAdd(acquisitionKey, session, data, lockin, options, 0, out point, out reason); }
        public bool TryAdd(string acquisitionKey, SessionInfo session, AnalysisResult data, AnalysisResult lockin, CouplingOptions options, long cycle, out CouplingPoint point, out string reason)
        {
            point = null; reason = "";
            if (options == null || !options.Enabled) { reason = "耦合记录未启用。"; return false; }
            if (String.IsNullOrWhiteSpace(acquisitionKey)) { reason = "本次采样缺少唯一标识。"; return false; }
            if (session == null || !String.Equals(session.State, "completed", StringComparison.OrdinalIgnoreCase) || session.SampleCount <= 0 ||
                Double.IsNaN(session.Rate) || Double.IsInfinity(session.Rate) || session.Rate <= 0)
            { reason = "本次采样未完整完成，不产生耦合记录。"; return false; }
            CouplingOptions frozen = CouplingOptions.Copy(options);
            if (frozen.Dimensions.Length == 0) { reason = "至少添加一个记录维度。"; return false; }
            lock (sync)
            {
                if (consumed.Contains(acquisitionKey)) { reason = "本次采样已记录。"; return false; }
                string started, ended, midpoint, timeReason; double unix;
                bool timeValid = CouplingMetrics.TryAcquisitionTime(session, out started, out ended, out midpoint, out unix, out timeReason);
                var values = new List<CouplingDimensionValue>(); int invalid = 0, channelCount = SessionIO.ChannelCount(session);
                foreach (CouplingDimension dimension in frozen.Dimensions)
                {
                    var value = new CouplingDimensionValue { DimensionId = dimension.Id, DefinitionKey = dimension.DefinitionKey, Alias=dimension.Alias,Unit=dimension.Unit, FirstSampleIndex = session.FirstSampleIndex, SampleCount = session.SampleCount };
                    if (dimension.Metric == "time")
                    {
                        value.Valid = timeValid; value.Reason = timeReason; if (timeValid) value.Value = unix;
                    }
                    else if (dimension.Channel >= channelCount || !SessionIO.IsChannelEnabled(session, dimension.Channel))
                        value.Reason = "channel_not_acquired";
                    else
                    {
                        double metric; long first, count; string error;
                        value.Valid = CouplingMetrics.TryValue(data, lockin, new CouplingAxis { Channel = dimension.Channel, Metric = dimension.Metric }, out metric, out first, out count, out error);
                        value.Reason = error; value.FirstSampleIndex = first; value.SampleCount = count;
                        if (value.Valid) value.Value = metric;
                        if(dimension.Metric=="frequency")CouplingMetrics.SetFrequencyMetadata(value,data,dimension.Channel);
                    }
                    if (!value.Valid) invalid++; values.Add(value);
                }
                var added = new CouplingPoint { Id = checked(++nextId), AcquisitionKey = acquisitionKey, Cycle = cycle,
                    CapturedUtc = midpoint, AcquisitionStartedUtc = started, AcquisitionEndedUtc = ended, MidpointUtc = midpoint, TimeValid = timeValid, TimeReason = timeReason,
                    Mode = cycle > 0 ? "continuous" : "single", SampleCount = session.SampleCount, FirstSampleIndex = session.FirstSampleIndex,
                    SampleRateHz = session.Rate, Values = values.ToArray(), XDimension = frozen.XDimension, YDimension = frozen.YDimension };
                CouplingPoint projected;
                if (CouplingMetrics.TryProject(added, frozen, out projected)) added = projected;
                Register(frozen); points.Add(added); consumed.Add(acquisitionKey); point = added.Copy();
                if (invalid > 0) reason = "已记录；" + invalid.ToString(CultureInfo.InvariantCulture) + " 个维度本轮无效，导出保留原因。";
                return true;
            }
        }
        public int Delete(IEnumerable<long> ids)
        {
            if (ids == null) return 0;
            var selected = new HashSet<long>(ids);
            lock (sync) return points.RemoveAll(delegate(CouplingPoint point) { return selected.Contains(point.Id); });
        }
        public void Clear() { lock (sync) { points.Clear(); definitions.Clear(); } }
        public void ExportCsv(string path) { Snapshot().ExportCsv(path); }
        public void ExportJson(string path, CouplingOptions currentConfiguration = null) { Snapshot(currentConfiguration).ExportJson(path, currentConfiguration); }
    }
}
