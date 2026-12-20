using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Ni9239
{
    public sealed class MeasurementChannelOptions
    {
        public int Channel;
        public bool Enabled;
        public string ReferenceMode = "internal", DisplayMode = "convergence";
        public int ReferenceChannel = 1;
        private string method = "search";
        public string Method
        {
            get { return method; }
            // v2.2.0 files may still request the retired linear model.
            set { method = value == "linear" ? "search" : value; }
        }
        public string SearchUnit="Hz";
        public double SearchPpm=100;
        internal double HalfWidthHz()
        {
            if(String.Equals(SearchUnit,"ppm",StringComparison.OrdinalIgnoreCase))return Frequency*SearchPpm/1e6;
            if(String.Equals(SearchUnit,"Hz",StringComparison.OrdinalIgnoreCase))return SearchHz;
            throw new ArgumentException("搜索半宽单位必须是 Hz 或 ppm。");
        }
        public double SearchHz = .01, SegmentSeconds, TrackingSeconds;
        public double ManualSegmentSeconds,ManualTrackingSeconds;
        public bool ExplicitFrequency;
        public bool Diagnose;
        public double Frequency = 10, ReferencePhaseDegrees = 0, Tau = 0;
        public double StartSeconds = 0, EndSeconds = 0, SearchFraction = .1;
    }

    public static partial class AnalysisEngine
    {
        private static MeasurementChannelOptions[] MeasurementSettings(AnalysisOptions options, int channelCount)
        {
            var settings = new MeasurementChannelOptions[channelCount];
            for (int c = 0; c < channelCount; c++) settings[c] = new MeasurementChannelOptions { Channel = c, ReferenceChannel = c == 1 ? 0 : 1 };
            var seen = new bool[channelCount];
            foreach (MeasurementChannelOptions source in options.MeasurementChannels)
            {
                if (source == null) continue;
                if (source.Channel < 0 || source.Channel >= channelCount || seen[source.Channel])
                    throw new ArgumentException("解调通道配置必须使用当前会话内不重复的通道编号。");
                seen[source.Channel] = true; settings[source.Channel] = source;
            }
            return settings;
        }

        private static AnalysisOptions SingleMeasurement(AnalysisOptions parent, MeasurementChannelOptions source)
        {
            return new AnalysisOptions {
                Kind = parent.Kind, Coupling = parent.Coupling, Channel = source.Channel,
                VirtualChannels = parent.VirtualChannels,
                ReferenceMode = source.Method=="external"?"external":(source.ReferenceMode ?? "internal").Trim().ToLowerInvariant(),
                ReferenceChannel = source.ReferenceChannel, Frequency = source.Frequency,
                ReferencePhaseDegrees = source.ReferencePhaseDegrees, Tau = source.Tau,
                StartSeconds = source.StartSeconds, EndSeconds = source.EndSeconds,
                SearchFraction = source.SearchFraction, MaxPlotPoints = parent.MaxPlotPoints,
                MaxAnalysisSeconds = parent.MaxAnalysisSeconds
            };
        }

        private static void TagMeasurementSeries(AnalysisResult result, string kind, SessionInfo session, int channel)
        {
            string[] quantities = new[] { "R", "X", "Y", "phase" };
            for (int i = 0; i < result.Series.Count; i++)
            {
                AnalysisSeries series = result.Series[i];
                series.Channel = channel; series.Domain = "time";
                if (String.IsNullOrEmpty(series.Quantity)) series.Quantity = i < quantities.Length ? quantities[i] : "";
                ChannelMetadata.TagSeries(series, session, channel);
                series.Name = ChannelMetadata.Name(session, channel) + " · " + series.Name;
            }
        }

        private static AnalysisResult RunMultiMeasurement(SessionInfo session, AnalysisOptions options, string directory,
            long first, long last, double[] dcOffsets, CancellationToken cancel)
        {
            int channelCount = SessionIO.ChannelCount(session);
            MeasurementChannelOptions[] settings = MeasurementSettings(options, channelCount);
            var result = new AnalysisResult { Kind = options.Kind };
            var rows = new List<object>(); var files = new List<string>();
            int enabledCount = 0, processedCount = 0, validCount = 0;
            for (int c = 0; c < channelCount; c++)
            {
                cancel.ThrowIfCancellationRequested();
                MeasurementChannelOptions setting = settings[c];
                var row = new Dictionary<string, object> {
                    { "channel", c }, { "channelName", SessionIO.ChannelLabel(session, c) }, { "enabled", SessionIO.IsChannelEnabled(session, c) && setting.Enabled },
                    { "captured", SessionIO.IsChannelEnabled(session, c) }, { "valid", false }, { "processingSucceeded", false },
                    { "count", 0L }, { "sampleCount", 0L }, { "validRows", 0L }, { "invalidRows", 0L }
                };
                ChannelMetadata.Tag(row, session, c);
                if (!SessionIO.IsChannelEnabled(session, c))
                {
                    row["status"] = "disabled_not_acquired"; rows.Add(row); continue;
                }
                if (!setting.Enabled) { row["status"] = "analysis_disabled"; rows.Add(row); continue; }
                enabledCount++;
                string temporary = null;
                try
                {
                    AnalysisOptions single = SingleMeasurement(options, setting);
                    Validate(single, session.Rate, channelCount); ValidateInputChannels(session, single);
                    long selectedFirst = checked(session.FirstSampleIndex + (long)SessionIO.ScanCeiling(single.StartSeconds * session.Rate));
                    long selectedLast = single.EndSeconds > 0 ? checked(session.FirstSampleIndex + (long)SessionIO.ScanCeiling(single.EndSeconds * session.Rate)) : checked(session.FirstSampleIndex + session.SampleCount);
                    selectedFirst = Math.Max(selectedFirst, first);
                    selectedLast = Math.Min(selectedLast, last);
                    if (selectedLast <= selectedFirst) throw new ArgumentException("所选时段内没有该通道样本。");
                    if (single.MaxAnalysisSeconds > 0 && (selectedLast - selectedFirst) / session.Rate > single.MaxAnalysisSeconds)
                        throw new ArgumentException("所选时段超过 MaxAnalysisSeconds。");
                    temporary = Path.Combine(directory, ".channel_" + c.ToString(Inv) + "_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(temporary);
                    AnalysisResult channel = MeasureTone(session, setting, single, temporary, selectedFirst, selectedLast, cancel);
                    TagMeasurementSeries(channel, single.Kind, session, c); result.Series.AddRange(channel.Series);
                    foreach (string source in channel.OutputFiles)
                    {
                        string destination = Path.Combine(directory, SessionIO.ChannelLabel(session, c) + "_" + Path.GetFileName(source));
                        if (File.Exists(destination)) File.Delete(destination);
                        File.Move(source, destination); files.Add(destination);
                    }
                    var details = channel.Summary as Dictionary<string, object>;
                    if (details != null) foreach (KeyValuePair<string, object> detail in details) row[detail.Key] = detail.Value;
                    row["enabled"] = true; row["processingSucceeded"] = true;
                    row["inputBasis"] = session.DataBasis;
                    row["timeFilterPolicy"] = "shared coupling/channel filtering already applied once; streaming tone fit";
                    row["count"] = selectedLast - selectedFirst;
                    bool valid = details != null && details.ContainsKey("validRows") && Convert.ToInt64(details["validRows"], CultureInfo.InvariantCulture) > 0;
                    row["valid"] = valid; row["status"] = row["quality"];
                    row["frequencyHz"] = single.Frequency; row["referencePhaseDegrees"] = single.ReferencePhaseDegrees;
                    row["referenceChannel"] = single.ReferenceChannel; row["searchFraction"] = single.SearchFraction;
                    processedCount++; if (valid) validCount++;
                }
                catch (ArgumentException error) { row["error"] = error.Message; row["status"] = "invalid_configuration"; }
                catch (InvalidOperationException error) { row["error"] = error.Message; row["status"] = "invalid_result"; }
                finally
                {
                    if (temporary != null && Directory.Exists(temporary))
                    {
                        foreach (string file in Directory.GetFiles(temporary)) File.Delete(file);
                        Directory.Delete(temporary);
                    }
                }
                if (row.ContainsKey("error"))
                {
                    string path=Path.Combine(directory,SessionIO.ChannelLabel(session,c)+"_lockin.csv");
                    var cells=new string[ToneHeader.Split(',').Length];
                    cells[0]="summary";cells[1]=ChannelMetadata.CsvText(setting.Method??"");
                    cells[5]=Cell(setting.Frequency);cells[15]="测量无效";
                    cells[16]=ChannelMetadata.CsvText(Convert.ToString(row["error"],Inv));
                    cells[18]=ChannelMetadata.CsvText(ChannelMetadata.Unit(session,c));
                    cells[19]=ChannelMetadata.CsvText(ChannelMetadata.Name(session,c));
                    using(var writer=Csv(path)){writer.WriteLine(ToneHeader);writer.WriteLine(String.Join(",",cells));}
                    files.Add(path);
                }
                rows.Add(row);
            }
            var summary = BaseSummary(session, first, last - first);
            summary["channels"] = rows; summary["enabledChannelCount"] = enabledCount;
            summary["processedChannelCount"] = processedCount; summary["validChannelCount"] = validCount;
            summary["channelPolicy"] = "independent settings and filter/reference states for every acquired channel; disabled channels are not computed or exported";
            summary["enablePolicy"] = "only acquired channels with this measurement enabled are computed, plotted or exported";
            summary["selectionPolicy"] = "each channel selects its own interval; AC offsets are computed over the complete common source session/window";
            result.Summary = summary; result.OutputFiles = files.ToArray();
            return result;
        }
    }
}
