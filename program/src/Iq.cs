using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Ni9239
{
    public static partial class AnalysisEngine
    {
        private static void ValidateIq(AnalysisOptions o, double rate)
        {
            if (!Finite(o.Frequency) || o.Frequency <= 0 || o.Frequency >= rate / 2)
                throw new ArgumentException("IQ 载波频率必须大于 0 且小于实际采样率的一半。");
            double minimumBandwidth = rate * 1e-8;
            if (!Finite(o.IqBandwidthHz) || o.IqBandwidthHz < minimumBandwidth ||
                o.IqBandwidthHz > .5 * Math.Min(o.Frequency, rate / 2 - o.Frequency))
                throw new ArgumentException("IQ 低通带宽须不小于 " + Number(minimumBandwidth) +
                    " Hz，且不超过 min(载波频率, Nyquist-载波频率) 的一半。");
            if (!Finite(o.IqOutputRateHz) || o.IqOutputRateHz < 0)
                throw new ArgumentException("IQ 输出采样率必须为非负有限数，0 表示自动。");
            double target = o.IqOutputRateHz == 0 ? 10 * o.IqBandwidthHz : o.IqOutputRateHz;
            if (target < 10 * o.IqBandwidthHz * (1 - 1e-12) || target > rate)
                throw new ArgumentException("IQ 输出采样率须不低于低通带宽的 10 倍，且不超过原始实际采样率。");
            double factor = Math.Floor(rate / target);
            if (!Finite(factor) || factor < 1 || factor > Int32.MaxValue)
                throw new ArgumentException("IQ 整数抽取倍数超出支持范围，请提高输出采样率。");
        }

        private static AnalysisResult RunIq(SessionInfo s, AnalysisOptions o, string dir, long first, long last, double[] dcOffsets, CancellationToken cancel)
        {
            double target = o.IqOutputRateHz == 0 ? 10 * o.IqBandwidthHz : o.IqOutputRateHz;
            long factor = (long)Math.Floor(s.Rate / target);
            long remainder = first % factor;
            long distance = remainder == 0 ? 0 : factor - remainder;
            if (distance >= last - first)
                throw new ArgumentException("选择时段内没有与 IQ 抽取网格对齐的样本，请扩大时段或提高输出采样率。");
            long firstOutput = checked(first + distance);
            var lowI = new IqLowPass(s.Rate, o.IqBandwidthHz);
            var lowQ = new IqLowPass(s.Rate, o.IqBandwidthHz);
            long settlingSamples = lowI.SettlingSamples;
            long sinceReset = 0, total = 0, rows = 0, validRows = 0, clipped = 0;
            bool recovery = false;
            var plotI = new DecimatedPlot(o.MaxPlotPoints);
            var plotQ = new DecimatedPlot(o.MaxPlotPoints);
            var plotEnvelope = new DecimatedPlot(o.MaxPlotPoints);
            var plotPhase = new DecimatedPlot(o.MaxPlotPoints);
            var statsI = new RunningStats();
            var statsQ = new RunningStats();
            var statsEnvelope = new RunningStats();
            double phaseOffset = (o.ReferencePhaseDegrees % 360) * Math.PI / 180;
            double cyclesPerSample = o.Frequency / s.Rate;
            double phase = IqPhaseAtIndex(first, o.Frequency, s.Rate, phaseOffset);
            double step = 2 * Math.PI * cyclesPerSample;
            string file = Path.Combine(dir, "iq.csv");
            string metadataSuffix = "," + ChannelMetadata.CsvText(ChannelMetadata.Name(s, o.Channel)) + "," + ChannelMetadata.CsvText(ChannelMetadata.Unit(s, o.Channel)) + ",\"I_Q_envelope_peak_scaled_amplitude_Vrms_equivalent_RMS\"";
            using (StreamWriter writer = Csv(file))
            {
                writer.WriteLine("output_index,sample_index,time_s,I_V,Q_V,envelope_Vpeak,amplitude_Vrms,phase_deg,valid,reason,alias,unit,amplitude_convention");
                foreach (SampleBlock b in Selected(s, first, last, dcOffsets, cancel))
                {
                    cancel.ThrowIfCancellationRequested();
                    for (int i = 0; i < b.Count; i++)
                    {
                        long index = checked(b.StartIndex + i);
                        double signal = b.Data[i * b.Stride + o.Channel];
                        bool isClipped = b.Clipped == null ? (o.Channel < 4 && Math.Abs(signal) >= 10) : b.Clipped[i * b.Stride + o.Channel];
                        double iv = 0, qv = 0;
                        if (isClipped)
                        {
                            clipped++; recovery = true; sinceReset = 0;
                            lowI.Reset(); lowQ.Reset();
                        }
                        else
                        {
                            iv = lowI.Push(2 * signal * Math.Cos(phase));
                            qv = lowQ.Push(-2 * signal * Math.Sin(phase));
                            if (!Finite(iv) || !Finite(qv))
                                throw new InvalidDataException("IQ 低通计算出现非有限值，请检查参数和原始数据。");
                            if (sinceReset < settlingSamples) sinceReset++;
                        }
                        total++;
                        if (index % factor == 0)
                        {
                            rows++;
                            bool valid = !isClipped && sinceReset >= settlingSamples;
                            string reason = isClipped ? "signal_clipped" : valid ? "" :
                                recovery ? "filter_settling_after_clipping" : "filter_settling";
                            double magnitude = Math.Sqrt(iv * iv + qv * qv);
                            bool phaseDefined = !isClipped && magnitude > 1e-12;
                            double angle = Math.Atan2(qv, iv) * 180 / Math.PI;
                            double time = index / s.Rate;
                            writer.Write((index / factor).ToString(Inv)); writer.Write(',');
                            writer.Write(index.ToString(Inv)); writer.Write(',');
                            writer.Write(Number(time)); writer.Write(',');
                            if (isClipped) writer.Write(",,,,,");
                            else
                            {
                                writer.Write(Number(iv)); writer.Write(',');
                                writer.Write(Number(qv)); writer.Write(',');
                                writer.Write(Number(magnitude)); writer.Write(',');
                                writer.Write(Number(magnitude / Math.Sqrt(2))); writer.Write(',');
                                if (phaseDefined) writer.Write(Number(angle));
                                writer.Write(',');
                            }
                            writer.Write(valid ? "1," : "0,"); writer.WriteLine(reason + metadataSuffix);
                            if (valid)
                            {
                                validRows++;
                                statsI.Add(iv); statsQ.Add(qv); statsEnvelope.Add(magnitude);
                            }
                            plotI.Add(time, valid ? iv : Double.NaN);
                            plotQ.Add(time, valid ? qv : Double.NaN);
                            plotEnvelope.Add(time, valid ? magnitude : Double.NaN);
                            plotPhase.Add(time, valid && phaseDefined ? angle : Double.NaN);
                        }
                        phase += step;
                        if (phase >= 2 * Math.PI) phase -= 2 * Math.PI;
                    }
                }
            }
            if (total != last - first) throw new InvalidDataException("IQ 分析选段末尾缺少原始样本。");
            var summary = BaseSummary(s, first, total);
            summary["channel"] = o.Channel;
            summary["channelName"] = SessionIO.ChannelLabel(s, o.Channel);
            ChannelMetadata.Tag(summary, s, o.Channel);
            summary["referenceMode"] = "internal";
            summary["carrierFrequencyHz"] = o.Frequency;
            summary["referencePhaseDegrees"] = o.ReferencePhaseDegrees % 360;
            summary["bandwidth3dBHz"] = o.IqBandwidthHz;
            summary["lowPassOrder"] = 8;
            summary["lowPassType"] = "causal eighth-order Butterworth; four TPT second-order sections";
            summary["requestedOutputRateHz"] = o.IqOutputRateHz;
            summary["outputRateHz"] = s.Rate / factor;
            summary["decimationFactor"] = factor;
            summary["firstOutputSampleIndex"] = firstOutput;
            summary["outputGrid"] = "sample_index % decimationFactor == 0; output_index = sample_index / decimationFactor";
            summary["settlingSamples"] = settlingSamples;
            summary["settlingSeconds"] = settlingSamples / s.Rate;
            summary["settlingPolicy"] = "dominant digital pole decay <= 1e-8; conservative estimate, not an error bound for arbitrary modulation";
            summary["validRows"] = validRows;
            summary["invalidRows"] = rows - validRows;
            summary["outputRows"] = rows;
            summary["clippedInputSamples"] = clipped;
            summary["meanI_V"] = statsI.Count > 0 ? (object)statsI.Mean : null;
            summary["meanQ_V"] = statsQ.Count > 0 ? (object)statsQ.Mean : null;
            summary["meanEnvelopeVpeak"] = statsEnvelope.Count > 0 ? (object)statsEnvelope.Mean : null;
            summary["meanAmplitudeVrms"] = statsEnvelope.Count > 0 ? (object)(statsEnvelope.Mean / Math.Sqrt(2)) : null;
            summary["mixingConvention"] = "I=LPF(2*x*cos(theta)); Q=LPF(-2*x*sin(theta)); z=I+jQ; theta=2*pi*carrier*sample_index/Fs+reference_phase";
            summary["amplitudeConvention"] = "I/Q are signed peak-scaled components; envelope=sqrt(I^2+Q^2) is in amplitudeUnit (A for a settled A*cos tone); amplitude_Vrms=envelope/sqrt(2) is target-carrier-equivalent RMS in the same unit, not broadband waveform RMS";
            summary["averagingConvention"] = "meanEnvelopeVpeak is the arithmetic mean of valid per-output envelope; meanAmplitudeVrms=meanEnvelopeVpeak/sqrt(2), not sqrt(mean(envelope^2)/2) or sqrt(mean(I)^2+mean(Q)^2)/sqrt(2)";
            summary["phaseConvention"] = "atan2(Q,I), degrees in [-180,180]; positive means signal leads cosine carrier; undefined at envelope<=1e-12 in configured amplitudeUnit";
            summary["timeFilterPolicy"] = (o.Coupling == "ac" ? "complete-window channel mean removed before IQ; " : "original channel voltage; ") +
                "no additional time-domain Filter; phase/filter states continuous across blocks; zero filter state at selected start; clipping checked on raw input";
            summary["delayPolicy"] = "causal IIR frequency-dependent delay; timestamps are processing sample times, no delay compensation or tail extension";
            summary["antiAliasPolicy"] = "lowpass before integer decimation; output Fs >= 10*bandwidth; finite stopband rejection, not brick-wall suppression";
            summary["referencePolicy"] = "fixed internal numerical carrier only; ReferenceMode/ReferenceChannel/Tau/SearchFraction do not control IQ";
            summary["validityPolicy"] = "valid=0 during startup/recovery or clipping; clipping resets filters even between exported samples; raw data preserved";
            summary["warning"] = validRows == 0 ? "选段没有稳定且未削顶的 IQ 输出；请延长时段或检查输入和带宽。" :
                "IIR 低通会改变基带幅相；IQ 保留相对载波频偏，未自动做载波/符号同步或通信协议解码。";
            var result = new AnalysisResult { Kind = "iq", Summary = summary, OutputFiles = new[] { file } };
            result.Series.Add(new AnalysisSeries { Name = "IQ 同相 I（峰值标度）", XLabel = "时间 (s)", YLabel = "I/Q（峰值标度）/ V", X = plotI.X.ToArray(), Y = plotI.Y.ToArray() });
            result.Series.Add(new AnalysisSeries { Name = "IQ 正交 Q（峰值标度）", XLabel = "时间 (s)", YLabel = "I/Q（峰值标度）/ V", X = plotQ.X.ToArray(), Y = plotQ.Y.ToArray() });
            result.Series.Add(new AnalysisSeries { Name = "IQ 包络（峰值标度）", XLabel = "时间 (s)", YLabel = "包络 / Vpeak", X = plotEnvelope.X.ToArray(), Y = plotEnvelope.Y.ToArray() });
            result.Series.Add(new AnalysisSeries { Name = "IQ 相位", XLabel = "时间 (s)", YLabel = "相位 (°)", X = plotPhase.X.ToArray(), Y = plotPhase.Y.ToArray() });
            return result;
        }

        private static double IqPhaseAtIndex(long index, double frequency, double rate, double offset)
        {
            // Modular binary multiplication avoids losing the fractional phase in a large n*f/Fs product.
            double remainder = 0, addend = frequency;
            long remaining = index;
            while (remaining > 0)
            {
                if ((remaining & 1) != 0) { remainder += addend; if (remainder >= rate) remainder -= rate; }
                addend *= 2; if (addend >= rate) addend -= rate; remaining >>= 1;
            }
            double phase = (2 * Math.PI * (remainder / rate) + offset) % (2 * Math.PI);
            return phase < 0 ? phase + 2 * Math.PI : phase;
        }
    }

    internal sealed class IqLowPass
    {
        private readonly IqLowPassSection[] sections = new IqLowPassSection[4];
        internal readonly long SettlingSamples;
        internal IqLowPass(double rate, double cutoff)
        {
            double slowestRadius = 0;
            for (int k = 0; k < sections.Length; k++)
            {
                double q = 1 / (2 * Math.Cos((2 * k + 1) * Math.PI / 16));
                sections[k] = new IqLowPassSection(rate, cutoff, q);
                double alpha = Math.Sin(2 * Math.PI * cutoff / rate) / (2 * q);
                slowestRadius = Math.Max(slowestRadius, Math.Sqrt((1 - alpha) / (1 + alpha)));
            }
            if (!(slowestRadius > 0 && slowestRadius < 1))
                throw new ArgumentException("IQ 带宽低于数值精度可支持的范围，请提高带宽。");
            double settling = Math.Ceiling(Math.Log(1e-8) / Math.Log(slowestRadius));
            if (!AnalysisEngine.Finite(settling) || settling < 1 || settling >= Int64.MaxValue)
                throw new ArgumentException("IQ 滤波稳定时间超出支持范围。");
            SettlingSamples = (long)settling;
        }
        internal double Push(double value)
        {
            for (int k = 0; k < sections.Length; k++) value = sections[k].Push(value);
            return value;
        }
        internal void Reset() { foreach (IqLowPassSection section in sections) section.Reset(); }
    }

    internal sealed class IqLowPassSection
    {
        private readonly double a1, a2, a3;
        private double state1, state2;
        internal IqLowPassSection(double rate, double cutoff, double q)
        {
            // Topology-preserving-transform lowpass avoids 1-cos(w) and denominator cancellation at narrow bandwidths.
            double g = Math.Tan(Math.PI * cutoff / rate);
            a1 = 1 / (1 + g * (g + 1 / q)); a2 = g * a1; a3 = g * a2;
        }
        internal double Push(double value)
        {
            double v3 = value - state2;
            double v1 = a1 * state1 + a2 * v3;
            double v2 = state2 + a2 * state1 + a3 * v3;
            state1 = 2 * v1 - state1; state2 = 2 * v2 - state2;
            return v2;
        }
        internal void Reset() { state1 = state2 = 0; }
    }
}
