using System;
using System.Collections.Generic;
using System.Globalization;

namespace Ni9239
{
    public sealed class ChannelDescriptor
    {
        public int Channel;
        public string Alias = "", Unit = "V";
    }

    // Labels describe the existing numbers; this layer never changes sample values.
    public static class ChannelMetadata
    {
        public const string NumericBasis = "unit labels are descriptive only. Software calibration, when present, is applied in the shared preprocessing step";
        public const string LegacyVoltageFieldPolicy = "existing V/Vrms/Vpeak field and CSV names are compatibility identifiers; interpret their numeric values in each channel's unit, with the stated RMS or peak convention; unit 1 is dimensionless";

        public static string Identity(int channel)
        { if (channel < 0 || channel >= 4 + VirtualChannelProgram.MaximumFunctions) throw new ArgumentOutOfRangeException("channel"); return channel < 4 ? "ai" + channel.ToString(CultureInfo.InvariantCulture) : "f" + (channel - 3).ToString(CultureInfo.InvariantCulture); }
        public static string NormalizeAlias(string alias, int channel)
        { return ValidateText(String.IsNullOrWhiteSpace(alias) ? Identity(channel) : alias.Trim(), 128, "通道别名"); }
        public static string NormalizeUnit(string unit)
        {
            string value = String.IsNullOrWhiteSpace(unit) ? "V" : unit.Trim();
            if (value == "无量纲" || value == "无单位" || String.Equals(value, "dimensionless", StringComparison.OrdinalIgnoreCase)) value = "1";
            return ValidateText(value, 64, "通道单位");
        }
        private static string ValidateText(string value, int maximum, string name)
        {
            if (value.Length > maximum) throw new ArgumentException(name + "最多 " + maximum.ToString(CultureInfo.InvariantCulture) + " 个字符。");
            foreach (char character in value) if (Char.IsControl(character)) throw new ArgumentException(name + "不能包含换行或控制字符。");
            return value;
        }
        private static ChannelProcessingOptions Find(ChannelProcessingOptions[] settings, int channel)
        { if (settings != null) foreach (ChannelProcessingOptions item in settings) if (item != null && item.Channel == channel) return item; return null; }
        public static string Name(ChannelProcessingOptions[] settings, int channel)
        { ChannelProcessingOptions item = Find(settings, channel); return NormalizeAlias(item == null ? null : item.Alias, channel); }
        public static string Unit(ChannelProcessingOptions[] settings, int channel)
        { ChannelProcessingOptions item = Find(settings, channel); return NormalizeUnit(item == null ? null : item.Unit); }
        public static string Name(SessionInfo session, int channel)
        { return Descriptor(session, channel).Alias; }
        public static string Unit(SessionInfo session, int channel)
        { return Descriptor(session, channel).Unit; }
        public static string UnitText(string unit)
        { string value = NormalizeUnit(unit); return value == "1" ? "无量纲" : value; }
        public static string PsdUnit(string unit)
        { string value = NormalizeUnit(unit); if (value == "1") return "1/Hz"; if (value.IndexOfAny(new[] { '/', '*', ' ', '^', '·', '²', '³' }) >= 0) value = "(" + value + ")"; return value + "²/Hz"; }
        public static string PsdLabel(string unit)
        { return "PSD / dB(" + PsdUnit(unit) + ")"; }
        public static string CsvText(string value)
        { return "\"" + (value ?? "").Replace("\"", "\"\"") + "\""; }

        private static ChannelDescriptor Descriptor(SessionInfo session, int channel)
        {
            int count = SessionIO.ChannelCount(session); if (channel < 0 || channel >= count) throw new ArgumentOutOfRangeException("channel");
            ChannelDescriptor[] descriptions = Normalize(session); return descriptions[channel];
        }
        public static ChannelDescriptor[] Normalize(SessionInfo session)
        {
            int count = SessionIO.ChannelCount(session); var result = new ChannelDescriptor[count];
            for (int c = 0; c < count; c++) result[c] = new ChannelDescriptor { Channel = c, Alias = Identity(c), Unit = "V" };
            var seen = new bool[count];
            if (session.ChannelDescriptions != null) foreach (ChannelDescriptor item in session.ChannelDescriptions)
            {
                if (item == null) continue;
                if (item.Channel < 0 || item.Channel >= count || seen[item.Channel]) throw new ArgumentException("通道描述必须使用当前会话内不重复的通道编号。");
                seen[item.Channel] = true;
                result[item.Channel] = new ChannelDescriptor { Channel = item.Channel, Alias = NormalizeAlias(item.Alias, item.Channel), Unit = NormalizeUnit(item.Unit) };
            }
            session.ChannelDescriptions = result; return result;
        }
        public static ChannelDescriptor[] Snapshot(SessionInfo session)
        { ChannelDescriptor[] source = Normalize(session); var copy = new ChannelDescriptor[source.Length]; for (int c = 0; c < source.Length; c++) copy[c] = new ChannelDescriptor { Channel = c, Alias = source[c].Alias, Unit = source[c].Unit }; return copy; }
        public static void Apply(SessionInfo session, ChannelProcessingOptions[] settings)
        {
            ChannelDescriptor[] current = Normalize(session); var result = new ChannelDescriptor[current.Length];
            for (int c = 0; c < current.Length; c++) result[c] = new ChannelDescriptor { Channel = c, Alias = current[c].Alias, Unit = current[c].Unit };
            var seen = new bool[result.Length];
            if (settings != null) foreach (ChannelProcessingOptions item in settings)
            {
                if (item == null) continue;
                if (item.Channel < 0 || item.Channel >= result.Length || seen[item.Channel]) throw new ArgumentException("通道描述配置必须使用当前会话内不重复的通道编号。");
                seen[item.Channel] = true;
                if (item.Alias != null) result[item.Channel].Alias = NormalizeAlias(item.Alias, item.Channel);
                if (item.Unit != null) result[item.Channel].Unit = NormalizeUnit(item.Unit);
            }
            session.ChannelDescriptions = result;
        }
        public static void Copy(SessionInfo source, SessionInfo destination)
        {
            if (source == null || destination == null) throw new ArgumentNullException("source/destination");
            ChannelDescriptor[] originals = Snapshot(source); int count = SessionIO.ChannelCount(destination); var result = new ChannelDescriptor[count];
            for (int c = 0; c < count; c++) result[c] = c < originals.Length ? new ChannelDescriptor { Channel = c, Alias = originals[c].Alias, Unit = originals[c].Unit } : new ChannelDescriptor { Channel = c, Alias = Identity(c), Unit = "V" };
            destination.ChannelDescriptions = result;
        }
        public static void Tag(IDictionary<string, object> values, SessionInfo session, int channel)
        {
            if (values == null) throw new ArgumentNullException("values");
            ChannelDescriptor description = Descriptor(session, channel);
            values["channelIdentity"] = Identity(channel); values["alias"] = description.Alias;
            values["unit"] = description.Unit; values["unitLabel"] = UnitText(description.Unit);
            values["numericBasis"] = NumericBasis; values["legacyVoltageFieldPolicy"] = LegacyVoltageFieldPolicy;
            values["amplitudeUnit"] = description.Unit; values["frequencyUnit"] = "Hz"; values["phaseUnit"] = "deg";
            values["powerSpectralDensityUnit"] = PsdUnit(description.Unit);
        }
        public static void TagSeries(AnalysisSeries series, SessionInfo session, int channel)
        {
            if (series == null) throw new ArgumentNullException("series"); series.Alias = Name(session, channel); series.Unit = Unit(session, channel);
            string identity = Identity(channel);
            if (series.Name != null && series.Name.StartsWith(identity + " ", StringComparison.Ordinal)) series.Name = series.Alias + series.Name.Substring(identity.Length);
        }
    }
}
