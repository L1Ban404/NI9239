using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Ni9239
{
    public sealed class DeviceInfo
    {
        public string Name = "", Product = "", Serial = "";
        public string[] Channels = new string[0];
        public override string ToString() { return Name + " - " + Product + " (" + Serial + ")"; }
    }

    public sealed class CaptureOptions
    {
        public string Mode = "short", Device = "", Format = "csv", Coupling = "dc", OutputDirectory;
        public double Rate = 50000, Seconds = 5;
        public long SegmentBytes = 1073741824;
        public bool[] EnabledChannels = new bool[] { true, true, true, true };
    }

    // Slots 0..3 retain physical channel identity; later slots are f1, f2, ... .
    // Disabled slots are zero placeholders and are never persisted as data columns.
    public sealed class SampleBlock
    {
        public long StartIndex;
        public int Count;
        public int Stride = 4;
        public double Rate;
        public double[] Data;
        // Optional raw-input clipping flags, preserved when analysis voltages are DC-corrected.
        public bool[] Clipped;
    }

    public sealed class CaptureProgress
    {
        public long Samples, Bytes;
        public double Rate, Elapsed;
        public int QueueDepth;
        public string State;
    }

    public sealed class SegmentInfo
    {
        public string File = "";
        public long FirstSampleIndex, SampleCount, Bytes;
    }

    public sealed class SessionInfo
    {
        public int SchemaVersion = 1;
        public string RecordId;
        public string Directory = "", Mode = "short", Source = "", State = "recording";
        public string Format = "csv", Device = "", Product = "", Serial = "";
        public string StartedUtc = "", EndedUtc = "", Error = "", SourceDirectory = "";
        // Acquisition bounds are independent of later processing/export completion times.
        public string AcquisitionStartedUtc = "", AcquisitionEndedUtc = "";
        public double Rate, RateRequested;
        public long SampleCount, FirstSampleIndex, SegmentBytes = 1073741824;
        public string[] DataFiles = new string[0];
        public string[] ChannelNames = new string[] { "ai0", "ai1", "ai2", "ai3" };
        public ChannelDescriptor[] ChannelDescriptions = new ChannelDescriptor[0];
        public bool[] EnabledChannels = new bool[] { true, true, true, true };
        public VirtualChannelDefinition[] VirtualChannels = new VirtualChannelDefinition[0];
        public string[] Warnings = new string[0];
        public SegmentInfo[] Segments = new SegmentInfo[0];
        public bool Recovered;
        public bool ProcessingApplied;
        public string ProcessingConfiguration = "", DataBasis = "measured voltage";
        public long[] InputClippedSamples = new long[4];
    }

    public sealed class DaqException : Exception
    {
        public int Code;
        public DaqException(int code, string message) : base(message) { Code = code; }
        public DaqException(int code, string message, Exception inner) : base(message, inner) { Code = code; }
    }

    public sealed class BusyException : Exception
    {
        public BusyException(string message) : base(message) { }
    }

    internal static class Native
    {
        private const string Dll = "nicaiu.dll";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxGetSysDevNames(StringBuilder data, uint size);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxGetDevProductType(string device, StringBuilder data, uint size);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxGetDevSerialNum(string device, out uint serial);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxGetDevIsSimulated(string device, out uint virtualDevice);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxGetDevAIPhysicalChans(string device, StringBuilder data, uint size);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxCreateTask(string name, out IntPtr task);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxCreateAIVoltageChan(IntPtr task, string channels, string names, int terminalConfig, double minimum, double maximum, int units, string scale);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxCfgSampClkTiming(IntPtr task, string source, double rate, int activeEdge, int mode, ulong samplesPerChannel);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] internal static extern int DAQmxCfgInputBuffer(IntPtr task, uint samplesPerChannel);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] internal static extern int DAQmxTaskControl(IntPtr task, int action);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] internal static extern int DAQmxGetSampClkRate(IntPtr task, out double rate);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] internal static extern int DAQmxStartTask(IntPtr task);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] internal static extern int DAQmxReadAnalogF64(IntPtr task, int samplesPerChannel, double timeout, uint fillMode, [Out] double[] data, uint arraySizeInSamples, out int samplesRead, IntPtr reserved);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] internal static extern int DAQmxStopTask(IntPtr task);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)] internal static extern int DAQmxClearTask(IntPtr task);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxGetExtendedErrorInfo(StringBuilder data, uint size);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)] internal static extern int DAQmxGetErrorString(int code, StringBuilder data, uint size);

        internal static void Check(int status, List<string> warnings)
        {
            if (status == 0) return;
            StringBuilder text = new StringBuilder(8192);
            if (status < 0) DAQmxGetExtendedErrorInfo(text, (uint)text.Capacity);
            if (text.Length == 0) DAQmxGetErrorString(status, text, (uint)text.Capacity);
            string message = "NI-DAQmx " + status.ToString(CultureInfo.InvariantCulture) + ": " + text;
            if (status < 0) throw new DaqException(status, message);
            if (warnings != null && !warnings.Contains(message)) warnings.Add(message);
        }
    }

    public static class Acquisition
    {
        private const int BlockScans = 2048;

        public static DeviceInfo[] ListDevices()
        {
            try
            {
                StringBuilder names = new StringBuilder(65536);
                Native.Check(Native.DAQmxGetSysDevNames(names, (uint)names.Capacity), null);
                List<DeviceInfo> devices = new List<DeviceInfo>();
                foreach (string name in SplitNames(names.ToString()))
                {
                    DeviceInfo device = new DeviceInfo();
                    device.Name = name;
                    StringBuilder product = new StringBuilder(4096);
                    StringBuilder channels = new StringBuilder(65536);
                    Native.Check(Native.DAQmxGetDevProductType(name, product, (uint)product.Capacity), null);
                    device.Product = product.ToString();
                    // Chassis and unrelated DAQ devices need not expose module AI properties.
                    // Errors for an actual 9239 are retained instead of hiding connection faults.
                    if (device.Product.IndexOf("9239", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        devices.Add(device);
                        continue;
                    }
                    // Only physical modules may be acquired; virtual NI devices are excluded.
                    uint virtualDevice;
                    Native.Check(Native.DAQmxGetDevIsSimulated(name, out virtualDevice), null);
                    if (virtualDevice != 0) continue;
                    Native.Check(Native.DAQmxGetDevAIPhysicalChans(name, channels, (uint)channels.Capacity), null);
                    uint serial;
                    Native.Check(Native.DAQmxGetDevSerialNum(name, out serial), null);
                    device.Serial = serial.ToString("X8", CultureInfo.InvariantCulture);
                    device.Channels = SplitNames(channels.ToString());
                    devices.Add(device);
                }
                return devices.ToArray();
            }
            catch (DllNotFoundException ex) { throw MissingDriver(ex); }
            catch (BadImageFormatException ex) { throw new DaqException(-1, "NI-DAQmx API 架构不匹配。请安装 64 位 NI-DAQmx 驱动。", ex); }
        }

        private static DaqException MissingDriver(Exception ex)
        {
            return new DaqException(-1, "未找到 NI-DAQmx（nicaiu.dll）。请从 NI 官网安装 NI-DAQmx。", ex);
        }

        private static string[] SplitNames(string value)
        {
            List<string> names = new List<string>();
            foreach (string item in value.Split(',')) if (item.Trim().Length != 0) names.Add(item.Trim());
            return names.ToArray();
        }

        private static DeviceInfo Resolve(CaptureOptions options)
        {
            DeviceInfo[] devices = ListDevices();
            foreach (DeviceInfo device in devices)
            {
                if ((options.Device.Length == 0 || string.Equals(options.Device, device.Name, StringComparison.OrdinalIgnoreCase)) && device.Product.IndexOf("9239", StringComparison.OrdinalIgnoreCase) >= 0 && device.Channels.Length >= 4)
                    return device;
            }
            throw new DaqException(-1, options.Device.Length == 0 ? "未发现具有四个电压输入通道的 NI 9239。请检查机箱、电源及 USB 连接。" : "未发现指定的四通道 NI 9239：" + options.Device);
        }

        public static SessionInfo Run(CaptureOptions options, CancellationToken cancellation, Action<CaptureProgress> progress, Action<SampleBlock> onBlock)
        {
            Validate(options);
            cancellation.ThrowIfCancellationRequested();
            DeviceInfo device = Resolve(options);
            string identity = !string.IsNullOrEmpty(device.Serial) && device.Serial != "00000000" ? device.Serial : device.Name;
            using (DeviceLease lease = new DeviceLease(identity))
            using (CaptureWakeLock wake = new CaptureWakeLock())
            {
                IntPtr task = IntPtr.Zero;
                List<string> warnings = new List<string>();
                if (!wake.Acquired) warnings.Add("无法申请采集期间的临时系统唤醒；请检查电源策略。原有电源设置未修改。");
                SessionInfo session = new SessionInfo();
                session.Mode = options.Mode.ToLowerInvariant();
                session.Format = options.Format.ToLowerInvariant();
                session.Source = "hardware";
                session.Device = device.Name; session.Product = device.Product; session.Serial = device.Serial;
                session.ChannelNames = new string[] { device.Channels[0], device.Channels[1], device.Channels[2], device.Channels[3] };
                session.EnabledChannels = SessionIO.NormalizeEnabledChannels(options.EnabledChannels);
                int[] activeChannels = SessionIO.EnabledChannelIndices(session.EnabledChannels);
                string[] physicalChannels = new string[activeChannels.Length];
                for (int c = 0; c < activeChannels.Length; c++) physicalChannels[c] = session.ChannelNames[activeChannels[c]];
                session.SegmentBytes = options.SegmentBytes;
                session.Rate = options.Rate;
                session.RateRequested = options.Rate;
                session.StartedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                session.Directory = SessionIO.NewDirectory(options.OutputDirectory, "capture");
                SessionWriter writer = null;
                BlockingCollection<SampleBlock> queue = new BlockingCollection<SampleBlock>(256);
                Thread writerThread = null;
                Exception writerFailure = null, failure = null;
                bool captureCompleted = false;
                Stopwatch clock = Stopwatch.StartNew();
                long acquired = 0;
                try
                {
                    Native.Check(Native.DAQmxCreateTask("", out task), warnings);
                    Native.Check(Native.DAQmxCreateAIVoltageChan(task, string.Join(",", physicalChannels), "", -1, -10, 10, 10348, null), warnings);
                    // Continuous hardware timing allows exact application-side duration after rate coercion.
                    Native.Check(Native.DAQmxCfgSampClkTiming(task, "", options.Rate, 10280, 10123, (ulong)Math.Max(10000, Math.Ceiling(options.Rate * 5))), warnings);
                    Native.Check(Native.DAQmxCfgInputBuffer(task, (uint)Math.Max(10000, Math.Ceiling(options.Rate * 5))), warnings);
                    Native.Check(Native.DAQmxTaskControl(task, 3), warnings);
                    double actual;
                    Native.Check(Native.DAQmxGetSampClkRate(task, out actual), warnings);
                    if (!SessionIO.Finite(actual) || actual <= 0) throw new DaqException(-1, "NI-DAQmx 返回了无效实际采样率。");
                    session.Rate = actual;
                    session.Warnings = warnings.ToArray();
                    writer = new SessionWriter(session);
                    writerThread = new Thread(delegate()
                    {
                        try
                        {
                            foreach (SampleBlock block in queue.GetConsumingEnumerable()) writer.Write(block);
                        }
                        catch (Exception ex) { Interlocked.CompareExchange(ref writerFailure, ex, null); }
                    });
                    writerThread.IsBackground = true;
                    writerThread.Name = "NI9239 raw writer";
                    writerThread.Start();
                    long target = CheckedSampleCount(options.Seconds, session.Rate);
                    int blockSize = Math.Max(128, Math.Min(BlockScans, (int)Math.Ceiling(session.Rate * 0.05)));
                    session.AcquisitionStartedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                    Native.Check(Native.DAQmxStartTask(task), warnings);
                    clock.Restart();
                    double nextProgress = 0;
                    while (acquired < target)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        Exception diskError = Interlocked.CompareExchange(ref writerFailure, null, null);
                        if (diskError != null) throw new IOException("原始记录写入失败。", diskError);
                        int wanted = (int)Math.Min((long)blockSize, target - acquired);
                        double[] acquiredData = new double[wanted * activeChannels.Length];
                        int count;
                        int readStatus = Native.DAQmxReadAnalogF64(task, wanted, 2, 1, acquiredData, (uint)acquiredData.Length, out count, IntPtr.Zero);
                        if (count < 0 || count > wanted) throw new DaqException(-1, "NI-DAQmx 返回了无效扫描数。");
                        if (count > 0)
                        {
                            double[] data = new double[count * 4];
                            for (int scan = 0; scan < count; scan++)
                                for (int c = 0; c < activeChannels.Length; c++)
                                    data[scan * 4 + activeChannels[c]] = acquiredData[scan * activeChannels.Length + c];
                            SampleBlock block = new SampleBlock { StartIndex = acquired, Count = count, Rate = session.Rate, Data = data };
                            if (!queue.TryAdd(block, 2000, cancellation)) throw new IOException("写盘队列已满，磁盘速度不足。采集已停止，未静默丢弃数据。");
                            acquired += count;
                            if (onBlock != null && session.Mode == "short") onBlock(block);
                        }
                        if (readStatus != 0) Native.Check(readStatus, warnings);
                        if (count == 0) throw new DaqException(-1, "NI-DAQmx 没有返回样本，采集已停止。");
                        if (clock.Elapsed.TotalSeconds >= nextProgress)
                        {
                            Report(progress, new CaptureProgress { Samples = acquired, Bytes = writer.BytesWritten, Rate = session.Rate, Elapsed = clock.Elapsed.TotalSeconds, QueueDepth = queue.Count, State = "recording" });
                            nextProgress = clock.Elapsed.TotalSeconds + 0.1;
                        }
                    }
                    session.AcquisitionEndedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                    captureCompleted = true;
                }
                catch (OperationCanceledException) { session.State = "cancelled"; }
                catch (Exception ex) { failure = ex; session.State = "failed"; session.Error = ex.Message; }
                finally
                {
                    if (session.AcquisitionStartedUtc.Length > 0 && session.AcquisitionEndedUtc.Length == 0)
                        session.AcquisitionEndedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                    if (task != IntPtr.Zero)
                    {
                        try { Native.DAQmxStopTask(task); } catch { }
                        try { Native.DAQmxClearTask(task); } catch { }
                    }
                    queue.CompleteAdding();
                    if (writerThread != null)
                    {
                        Report(progress, new CaptureProgress { Samples = acquired, Bytes = writer.BytesWritten, Rate = session.Rate, Elapsed = clock.Elapsed.TotalSeconds, QueueDepth = queue.Count, State = "flushing" });
                        writerThread.Join();
                    }
                    Exception diskError = Interlocked.CompareExchange(ref writerFailure, null, null);
                    if (diskError != null && failure == null) { failure = new IOException("原始记录写入失败。", diskError); session.State = "failed"; session.Error = failure.Message + " " + diskError.Message; }
                    session.EndedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                    session.Warnings = warnings.ToArray();
                    try
                    {
                        if (writer != null) writer.Dispose();
                        if (captureCompleted && failure == null) session.State = "completed";
                        SessionIO.Save(session);
                    }
                    catch (Exception ex)
                    {
                        if (failure == null) failure = new IOException("记录文件或元数据无法完成写入。", ex);
                        session.State = "failed"; session.Error = failure.Message;
                    }
                    queue.Dispose();
                    Report(progress, new CaptureProgress { Samples = session.SampleCount, Bytes = writer == null ? 0 : writer.BytesWritten, Rate = session.Rate, Elapsed = clock.Elapsed.TotalSeconds, QueueDepth = 0, State = session.State });
                }
                if (failure != null) throw failure;
                return session;
            }
        }

        private static void Report(Action<CaptureProgress> callback, CaptureProgress value)
        {
            if (callback != null) { try { callback(value); } catch { /* Display failure must not interrupt raw recording. */ } }
        }

        private static long CheckedSampleCount(double seconds, double rate)
        {
            double count = SessionIO.ScanCeiling(seconds * rate);
            if (!SessionIO.Finite(count) || count < 1 || count >= long.MaxValue) throw new ArgumentException("采样时长对应的样本数无效。");
            return (long)count;
        }

        private static void Validate(CaptureOptions options)
        {
            if (options == null) throw new ArgumentNullException("options");
            options.Device = options.Device ?? "";
            options.Mode = (options.Mode ?? "short").ToLowerInvariant();
            options.Format = (options.Format ?? "csv").ToLowerInvariant();
            options.EnabledChannels = SessionIO.NormalizeEnabledChannels(options.EnabledChannels);
            if (options.Mode != "short") throw new ArgumentException("采样窗口 Mode 必须为 short；持续采样由连续窗口控制器执行。");
            if (options.Format != "csv" && options.Format != "bin") throw new ArgumentException("Format 必须为 csv 或 bin。");
            if (!SessionIO.Finite(options.Rate) || options.Rate <= 0 || options.Rate > 50000) throw new ArgumentException("NI 9239 采样率必须在 0–50000 S/s 范围内；硬件将校正到支持的实际速率。");
            if (!SessionIO.Finite(options.Seconds) || options.Seconds <= 0) throw new ArgumentException("采样窗口时长必须大于 0。");
            if (options.SegmentBytes < 1024 || options.SegmentBytes > 1073741824L) throw new ArgumentException("分段大小必须在 1 KiB–1 GiB 范围内。");
            CheckedSampleCount(options.Seconds, options.Rate);
        }

    }

    // Request power only on the synchronous acquisition thread, and restore that thread's
    // previous execution state on every exit path. No persistent power settings are changed.
    internal sealed class CaptureWakeLock : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint SetThreadExecutionState(uint flags);
        private uint previous;
        internal bool Acquired { get { return previous != 0; } }
        internal CaptureWakeLock() { previous = SetThreadExecutionState(0x80000001u); }
        public void Dispose()
        {
            if (previous == 0) return;
            SetThreadExecutionState(previous);
            previous = 0;
        }
    }

    internal sealed class DeviceLease : IDisposable
    {
        private Mutex mutex;
        private bool owned;
        internal DeviceLease(string identity)
        {
            string safe = "";
            foreach (char c in identity) safe += char.IsLetterOrDigit(c) ? c : '_';
            try
            {
                mutex = new Mutex(false, "Global\\NI9239.Device." + safe);
                try { owned = mutex.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
                if (!owned) throw new BusyException("设备正在被另一个 NI9239 实例使用。");
            }
            catch (UnauthorizedAccessException) { if (mutex != null) mutex.Dispose(); throw new BusyException("其他用户会话正在占用此采集设备。"); }
            catch { if (mutex != null && !owned) mutex.Dispose(); throw; }
        }
        public void Dispose() { if (mutex != null) { if (owned) mutex.ReleaseMutex(); mutex.Dispose(); mutex = null; owned = false; } }
    }

    internal sealed class SessionWriter : IDisposable
    {
        private readonly SessionInfo session;
        private readonly List<SegmentInfo> segments = new List<SegmentInfo>();
        private FileStream file;
        private StreamWriter csv;
        private SegmentInfo current;
        private long totalBytes;
        private readonly Stopwatch flushClock = Stopwatch.StartNew();
        private double lastFlush, lastDurable;
        private readonly byte[] binaryBuffer;
        private readonly int[] channels;
        private readonly int scanBytes, stride;
        private bool disposed;
        internal long BytesWritten { get { return Interlocked.Read(ref totalBytes); } }
        internal SessionWriter(SessionInfo info)
        {
            session = info; session.EnabledChannels = SessionIO.NormalizeSessionChannels(session);
            stride = SessionIO.ChannelCount(session);
            channels = SessionIO.EnabledChannelIndices(session.EnabledChannels); scanBytes = channels.Length * 8;
            binaryBuffer = new byte[2048 * scanBytes];
            SessionIO.Save(session);
        }

        private void Open(long firstIndex)
        {
            CloseSegment();
            current = new SegmentInfo { File = (session.ProcessingApplied ? "data_" : "raw_") + (segments.Count + 1).ToString("D4", CultureInfo.InvariantCulture) + "." + session.Format, FirstSampleIndex = firstIndex };
            segments.Add(current);
            file = new FileStream(Path.Combine(session.Directory, current.File), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536, FileOptions.SequentialScan);
            if (session.Format == "csv")
            {
                csv = new StreamWriter(file, new UTF8Encoding(false), 65536);
                string header = SessionIO.CsvHeader(session) + "\n";
                csv.Write(header); current.Bytes = header.Length; Interlocked.Add(ref totalBytes, header.Length);
            }
            else
            {
                BinaryWriter header = new BinaryWriter(file, Encoding.ASCII, true);
                bool dynamic = stride != 4;
                header.Write(Encoding.ASCII.GetBytes(dynamic ? "NI9239B3" : "NI9239B2")); header.Write(dynamic ? 3 : 2); header.Write(channels.Length);
                header.Write(session.Rate); header.Write(firstIndex); header.Write(DateTime.UtcNow.Ticks);
                if (dynamic) { header.Write(SessionIO.ChannelMask64(session.EnabledChannels)); header.Write(stride); header.Write(new byte[12]); }
                else { header.Write(SessionIO.ChannelMask(session.EnabledChannels)); header.Write(new byte[20]); }
                header.Flush(); current.Bytes = 64; Interlocked.Add(ref totalBytes, 64);
            }
            UpdateManifest(); SessionIO.Save(session);
        }

        internal void Write(SampleBlock block)
        {
            if (block == null || block.Count < 1 || block.Stride != stride || block.Data == null || block.Data.Length < checked(block.Count * stride)) throw new InvalidDataException("数据块的通道布局不完整或与会话不一致。");
            long expected = session.FirstSampleIndex + session.SampleCount;
            if (block.StartIndex != expected) throw new InvalidDataException("原始样本序号不连续。");
            if (session.Format == "csv") WriteCsv(block); else WriteBinary(block);
            double seconds = flushClock.Elapsed.TotalSeconds;
            if (seconds - lastFlush >= 1)
            {
                if (csv != null) csv.Flush();
                file.Flush(false); lastFlush = seconds;
            }
            if (seconds - lastDurable >= 5)
            {
                if (csv != null) csv.Flush();
                file.Flush(true); UpdateManifest(); SessionIO.Save(session); lastDurable = seconds;
            }
        }

        private void WriteCsv(SampleBlock block)
        {
            StringBuilder row = new StringBuilder(192);
            for (int i = 0; i < block.Count; i++)
            {
                long index = block.StartIndex + i;
                row.Length = 0;
                row.Append(index.ToString(CultureInfo.InvariantCulture)).Append(',').Append((index / session.Rate).ToString("G17", CultureInfo.InvariantCulture));
                foreach (int channel in channels)
                {
                    double value = block.Data[i * stride + channel];
                    if (!SessionIO.Finite(value)) throw new InvalidDataException("采集数据含非有限电压值。");
                    row.Append(',').Append(value.ToString("G17", CultureInfo.InvariantCulture));
                }
                row.Append('\n');
                if (file == null || (current.SampleCount > 0 && current.Bytes + row.Length > session.SegmentBytes)) Open(index);
                csv.Write(row.ToString()); current.SampleCount++; current.Bytes += row.Length; session.SampleCount++;
                Interlocked.Add(ref totalBytes, row.Length);
            }
        }

        private void WriteBinary(SampleBlock block)
        {
            for (int scan = 0; scan < block.Count; scan++) foreach (int channel in channels)
                if (!SessionIO.Finite(block.Data[scan * stride + channel])) throw new InvalidDataException("采集数据含非有限电压值。");
            int offset = 0;
            while (offset < block.Count)
            {
                if (file == null || current.Bytes + scanBytes > session.SegmentBytes) Open(block.StartIndex + offset);
                int take = (int)Math.Min(Math.Min(block.Count - offset, 2048), (session.SegmentBytes - current.Bytes) / scanBytes);
                if (take < 1) throw new IOException("分段大小不能容纳完整扫描。");
                if(channels.Length==stride)
                    Buffer.BlockCopy(block.Data,offset*scanBytes,binaryBuffer,0,take*scanBytes);
                else
                    for (int scan = 0; scan < take; scan++) for (int c = 0; c < channels.Length; c++)
                        Buffer.BlockCopy(block.Data, ((offset + scan) * stride + channels[c]) * 8, binaryBuffer, scan * scanBytes + c * 8, 8);
                file.Write(binaryBuffer, 0, take * scanBytes);
                current.SampleCount += take; current.Bytes += take * scanBytes; session.SampleCount += take;
                Interlocked.Add(ref totalBytes, take * scanBytes); offset += take;
            }
        }

        private void UpdateManifest()
        {
            session.Segments = segments.ToArray();
            List<string> files = new List<string>(); foreach (SegmentInfo segment in segments) files.Add(segment.File);
            session.DataFiles = files.ToArray();
        }

        private void CloseSegment()
        {
            if (file == null) return;
            try { if (csv != null) csv.Flush(); file.Flush(true); }
            finally { if (csv != null) { csv.Dispose(); csv = null; } else file.Dispose(); file = null; }
            UpdateManifest(); SessionIO.Save(session);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true; CloseSegment(); UpdateManifest();
        }
    }

    public static class SessionIO
    {
        public static void CopyProcessingMetadata(SessionInfo source, SessionInfo destination)
        {
            if (source == null || destination == null) throw new ArgumentNullException("source/destination");
            CopyAcquisitionMetadata(source, destination);
            destination.ProcessingApplied = source.ProcessingApplied;
            destination.ProcessingConfiguration = source.ProcessingConfiguration ?? "";
            destination.DataBasis = source.DataBasis ?? (source.ProcessingApplied ? "processed voltage" : "measured voltage");
            destination.InputClippedSamples = source.InputClippedSamples == null ? new long[ChannelCount(source)] : (long[])source.InputClippedSamples.Clone();
            destination.VirtualChannels = VirtualChannelProgram.CopyDefinitions(source.VirtualChannels);
            ChannelMetadata.Copy(source, destination);
        }
        public static void CopyAcquisitionMetadata(SessionInfo source, SessionInfo destination)
        {
            if (source == null || destination == null) throw new ArgumentNullException("source/destination");
            destination.AcquisitionStartedUtc = source.AcquisitionStartedUtc ?? "";
            destination.AcquisitionEndedUtc = source.AcquisitionEndedUtc ?? "";
            // Only old measured sessions may use their own bounds. An old processed
            // session's EndedUtc can be a save/export time, so never infer from it.
            if (!source.ProcessingApplied && String.Equals(source.Source, "hardware", StringComparison.OrdinalIgnoreCase))
            {
                if (destination.AcquisitionStartedUtc.Length == 0) destination.AcquisitionStartedUtc = source.StartedUtc ?? "";
                if (destination.AcquisitionEndedUtc.Length == 0) destination.AcquisitionEndedUtc = source.EndedUtc ?? "";
            }
        }
        public static bool[] NormalizeEnabledChannels(bool[] enabled)
        {
            if (enabled == null) return new bool[] { true, true, true, true };
            if (enabled.Length != 4) throw new ArgumentException("EnabledChannels 必须包含 ai0..ai3 四个开关。");
            bool any = false; foreach (bool value in enabled) any |= value;
            if (!any) throw new ArgumentException("至少需要开启一个采集通道。");
            return (bool[])enabled.Clone();
        }
        public static bool IsChannelEnabled(SessionInfo session, int channel)
        {
            if (session == null) throw new ArgumentNullException("session");
            if (channel < 0 || channel >= ChannelCount(session)) throw new ArgumentOutOfRangeException("channel");
            if (session.EnabledChannels == null) return true;
            if (session.EnabledChannels.Length != ChannelCount(session)) throw new InvalidDataException("采集通道开关元数据无效。");
            return session.EnabledChannels[channel];
        }
        public static int ChannelCount(SessionInfo session)
        {
            if (session == null) throw new ArgumentNullException("session");
            if (session.ChannelNames == null || session.ChannelNames.Length < 4 || session.ChannelNames.Length > 4 + VirtualChannelProgram.MaximumFunctions)
                throw new InvalidDataException("会话通道数量无效；需要四个物理通道槽位及最多 32 个函数通道。");
            return session.ChannelNames.Length;
        }
        public static string ChannelLabel(SessionInfo session, int channel)
        {
            if (channel < 0 || channel >= ChannelCount(session)) throw new ArgumentOutOfRangeException("channel");
            return channel < 4 ? "ai" + channel.ToString(CultureInfo.InvariantCulture) : "f" + (channel - 3).ToString(CultureInfo.InvariantCulture);
        }
        public static bool[] NormalizeSessionChannels(SessionInfo session)
        {
            int count = ChannelCount(session);
            if (session.EnabledChannels == null)
            {
                if (count != 4) throw new InvalidDataException("函数通道会话缺少通道开关元数据。");
                return new bool[] { true, true, true, true };
            }
            bool[] result = NormalizeChannelMask(session.EnabledChannels);
            if (result.Length != count) throw new InvalidDataException("会话通道名称与开关数量不一致。");
            return result;
        }
        private static bool[] NormalizeChannelMask(bool[] enabled)
        {
            if (enabled == null || enabled.Length < 4 || enabled.Length > 4 + VirtualChannelProgram.MaximumFunctions)
                throw new ArgumentException("通道开关必须包含四个物理槽位及最多 32 个函数通道。");
            bool any = false; foreach (bool value in enabled) any |= value;
            if (!any) throw new ArgumentException("至少需要开启一个通道。");
            return (bool[])enabled.Clone();
        }
        internal static int[] EnabledChannelIndices(bool[] enabled)
        {
            bool[] normalized = NormalizeChannelMask(enabled); var result = new List<int>();
            for (int c = 0; c < normalized.Length; c++) if (normalized[c]) result.Add(c);
            return result.ToArray();
        }
        internal static int ChannelMask(bool[] enabled)
        {
            int result = 0; foreach (int channel in EnabledChannelIndices(enabled)) result |= 1 << channel; return result;
        }
        internal static ulong ChannelMask64(bool[] enabled)
        {
            ulong result = 0; foreach (int channel in EnabledChannelIndices(enabled)) result |= 1UL << channel; return result;
        }
        internal static string CsvHeader(SessionInfo session)
        {
            StringBuilder result = new StringBuilder("sample_index,time_s");
            foreach (int channel in EnabledChannelIndices(NormalizeSessionChannels(session))) result.Append(',').Append(ChannelLabel(session, channel)).Append("_V");
            return result.ToString();
        }
        internal static bool Finite(double value) { return !double.IsNaN(value) && !double.IsInfinity(value); }
        // Decimal UI seconds such as 0.07 may multiply to 3500.0000000000005.
        public static double ScanCeiling(double value)
        {
            double nearest = Math.Round(value);
            return Math.Abs(value - nearest) <= Math.Max(1e-10, Math.Abs(value) * 2e-15) ? nearest : Math.Ceiling(value);
        }
        private static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 }; }
        internal static string NewDirectory(string root, string prefix)
        {
            if (string.IsNullOrWhiteSpace(root)) root = Path.Combine(Environment.CurrentDirectory, "data");
            root = Path.GetFullPath(root);
            string path = Path.Combine(root, prefix + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(path); return path;
        }

        internal static void Save(SessionInfo session)
        {
            ChannelMetadata.Normalize(session);
            string path = Path.Combine(session.Directory, "session.json");
            string temp = path + ".tmp";
            File.WriteAllText(temp, Json().Serialize(session), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }

        public static SessionInfo Load(string path)
        {
            return Load(path, CancellationToken.None);
        }

        public static SessionInfo Load(string path, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请指定会话目录或 session.json。");
            string full = Path.GetFullPath(path);
            string directory = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
            string metadata = Path.Combine(directory, "session.json");
            if (!File.Exists(metadata) && File.Exists(metadata + ".tmp")) metadata += ".tmp";
            if (!File.Exists(metadata)) throw new FileNotFoundException("没有找到会话元数据 session.json。", metadata);
            SessionInfo session = Json().Deserialize<SessionInfo>(File.ReadAllText(metadata, Encoding.UTF8));
            if (session == null || (session.SchemaVersion != 1 && session.SchemaVersion != ExperimentSave.Version) || !Finite(session.Rate) || session.Rate <= 0 || (session.Format != "csv" && session.Format != "bin") || session.SampleCount < 0 || session.FirstSampleIndex < 0) throw new InvalidDataException("会话元数据无效或版本不支持。");
            if (session.Source != "hardware") throw new InvalidDataException("仅支持真实硬件采集的会话。");
            try { session.EnabledChannels = NormalizeSessionChannels(session); }
            catch (ArgumentException error) { throw new InvalidDataException("采集通道开关元数据无效。", error); }
            session.Directory = directory;
            if (!Finite(session.RateRequested) || session.RateRequested <= 0) session.RateRequested = session.Rate;
            int channelCount = ChannelCount(session);
            try { ChannelMetadata.Normalize(session); }
            catch (ArgumentException error) { throw new InvalidDataException("通道别名或单位元数据无效。", error); }
            session.VirtualChannels = VirtualChannelProgram.CopyDefinitions(session.VirtualChannels);
            if (session.VirtualChannels.Length != channelCount - 4) throw new InvalidDataException("函数定义数量与会话通道数量不一致。");
            for (int c = 0; c < channelCount; c++)
            {
                if (String.IsNullOrWhiteSpace(session.ChannelNames[c])) throw new InvalidDataException("会话通道名称不能为空。");
                if (c >= 4 && (session.ChannelNames[c] != ChannelLabel(session, c) || session.EnabledChannels[c] != session.VirtualChannels[c - 4].Enabled))
                    throw new InvalidDataException("函数名称、定义或启用状态与会话通道元数据不一致。");
            }
            if (session.DataFiles == null) session.DataFiles = new string[0];
            if (session.Warnings == null) session.Warnings = new string[0];
            if (session.Segments == null) session.Segments = new SegmentInfo[0];
            if (session.ProcessingConfiguration == null) session.ProcessingConfiguration = "";
            if (String.IsNullOrWhiteSpace(session.DataBasis)) session.DataBasis = session.ProcessingApplied ? "processed voltage" : "measured voltage";
            if (session.InputClippedSamples == null) session.InputClippedSamples = new long[channelCount];
            if (session.InputClippedSamples.Length != channelCount) throw new InvalidDataException("输入削顶计数元数据无效。");
            foreach (long clipped in session.InputClippedSamples) if (clipped < 0) throw new InvalidDataException("输入削顶计数不能为负数。");
            if (session.State != "completed")
            {
                string[] discovered = Directory.GetFiles(directory, (session.ProcessingApplied ? "data_*." : "raw_*.") + session.Format);
                // Older processed records used the measured-stream prefix. Read that
                // layout only as a fallback, so duplicate legacy/new copies cannot mix.
                if (session.ProcessingApplied && discovered.Length == 0)
                    discovered = Directory.GetFiles(directory, "raw_*." + session.Format);
                Array.Sort(discovered, StringComparer.Ordinal);
                List<string> files = new List<string>(); foreach (string item in discovered) files.Add(Path.GetFileName(item));
                session.DataFiles = files.ToArray();
                long count = 0;
                foreach (SampleBlock block in ReadCore(session, cancellation, false)) count = checked(count + block.Count);
                session.SampleCount = count;
                session.Recovered = true;
                if (session.State == "recording") session.State = "interrupted";
            }
            return session;
        }

        public static IEnumerable<SampleBlock> Read(SessionInfo session, CancellationToken cancellation)
        {
            return ReadCore(session, cancellation, true);
        }

        public static double[] DcOffsets(SessionInfo session, string coupling, CancellationToken cancellation)
        {
            string mode = NormalizeCoupling(coupling);
            int stride = ChannelCount(session);
            double[] sums = new double[stride], compensation = new double[stride];
            if (mode == "dc") return sums;
            if (session == null) throw new ArgumentNullException("session");
            if (!String.Equals(session.Mode, "short", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("交流去直流仅适用于短时会话与持续采样窗口；长时模式保留原始数据。");
            long count = 0;
            foreach (SampleBlock block in Read(session, cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                for (int i = 0; i < block.Count; i++)
                {
                    for (int c = 0; c < stride; c++)
                    {
                        if (!IsChannelEnabled(session, c)) continue;
                        double voltage = block.Data[block.Stride * i + c];
                        if (!Finite(voltage)) throw new InvalidDataException("原始数据包含非有限值。");
                        double add = voltage - compensation[c], next = sums[c] + add;
                        compensation[c] = (next - sums[c]) - add; sums[c] = next;
                    }
                    count = checked(count + 1);
                }
            }
            if (count == 0 || count != session.SampleCount)
                throw new InvalidDataException("完整采样窗口的实际样本数与元数据不符，无法统一去除直流分量。");
            for (int c = 0; c < stride; c++) sums[c] /= count;
            return sums;
        }

        public static string NormalizeCoupling(string coupling)
        {
            string mode = (coupling ?? "dc").Trim().ToLowerInvariant();
            if (mode != "dc" && mode != "ac") throw new ArgumentException("Coupling 必须为 dc 或 ac。");
            return mode;
        }

        public static IEnumerable<SampleBlock> ReadForAnalysis(SessionInfo session, string coupling, CancellationToken cancellation)
        {
            string mode = NormalizeCoupling(coupling);
            return ReadForAnalysis(session, mode == "ac" ? DcOffsets(session, mode, cancellation) : null, cancellation);
        }

        public static IEnumerable<SampleBlock> ReadForAnalysis(SessionInfo session, double[] dcOffsets, CancellationToken cancellation)
        {
            int stride = ChannelCount(session);
            if (dcOffsets != null && dcOffsets.Length != stride) throw new ArgumentException("直流分量数量必须与会话通道数量一致。");
            if (dcOffsets != null) for (int c = 0; c < stride; c++)
                if (!Finite(dcOffsets[c])) throw new ArgumentException("直流分量必须为有限值。");
            foreach (SampleBlock block in Read(session, cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                if (dcOffsets == null) { yield return block; continue; }
                double[] corrected = new double[block.Count * stride];
                bool[] clipped = new bool[corrected.Length];
                for (int i = 0; i < corrected.Length; i++)
                {
                    if (!IsChannelEnabled(session, i % stride)) continue;
                    double raw = block.Data[i];
                    if (!Finite(raw)) throw new InvalidDataException("原始数据包含非有限值。");
                    clipped[i] = i % stride < 4 && Math.Abs(raw) >= 10;
                    corrected[i] = raw - dcOffsets[i % stride];
                }
                yield return new SampleBlock { StartIndex = block.StartIndex, Count = block.Count,
                    Rate = block.Rate, Stride = stride, Data = corrected, Clipped = clipped };
            }
        }

        internal static string SafeDataPath(SessionInfo session, string name)
        {
            if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name) throw new InvalidDataException("数据文件名必须位于会话目录内。");
            return Path.Combine(session.Directory, name);
        }

        private static IEnumerable<SampleBlock> ReadCore(SessionInfo session, CancellationToken cancellation, bool strict)
        {
            if (session == null) throw new ArgumentNullException("session");
            if (session.Source != "hardware") throw new InvalidDataException("仅支持真实硬件采集的会话。");
            long expected = session.FirstSampleIndex, total = 0;
            foreach (string name in session.DataFiles)
            {
                cancellation.ThrowIfCancellationRequested();
                IEnumerable<SampleBlock> stream = session.Format == "csv" ? ReadCsv(SafeDataPath(session, name), session, cancellation) : ReadBinary(SafeDataPath(session, name), session, cancellation);
                foreach (SampleBlock block in stream)
                {
                    if (block.StartIndex != expected) throw new InvalidDataException("记录包含样本丢失、重复或不连续：" + name);
                    expected = checked(expected + block.Count); total = checked(total + block.Count);
                    yield return block;
                }
            }
            if (strict && session.State == "completed" && total != session.SampleCount) throw new InvalidDataException("记录实际样本数与完成元数据不符。");
        }

        private static IEnumerable<SampleBlock> ReadCsv(string path, SessionInfo session, CancellationToken cancellation)
        {
            double rate = session.Rate; int stride = ChannelCount(session);
            using (FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
            {
                bool endsWithNewline = false;
                if (input.Length > 0) { input.Position = input.Length - 1; endsWithNewline = input.ReadByte() == 10; input.Position = 0; }
                using (StreamReader reader = new StreamReader(input, Encoding.UTF8, true, 65536))
                {
                    string header = reader.ReadLine();
                    if (header == null || (reader.EndOfStream && !endsWithNewline)) yield break;
                    if (header != CsvHeader(session)) throw new InvalidDataException("CSV 列布局与采集通道开关不符：" + path);
                    int[] channels = EnabledChannelIndices(NormalizeSessionChannels(session));
                    int count = 0;
                    long first = 0, expected = -1;
                    double[] data = new double[2048 * stride];
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (!endsWithNewline && reader.EndOfStream) break; // Interrupted final line is never a committed scan.
                        if ((count & 255) == 0) cancellation.ThrowIfCancellationRequested();
                        string[] cells = line.Split(',');
                        long index; double time;
                        if (cells.Length != channels.Length + 2 || !long.TryParse(cells[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out index) || index < 0 || !double.TryParse(cells[1], NumberStyles.Float, CultureInfo.InvariantCulture, out time) || !Finite(time)) throw new InvalidDataException("CSV 行损坏：" + path);
                        if (expected >= 0 && expected != index) throw new InvalidDataException("CSV 样本序号不连续。");
                        if (count == 0) first = index;
                        expected = checked(index + 1);
                        for (int c = 0; c < channels.Length; c++)
                        {
                            double voltage;
                            if (!double.TryParse(cells[c + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out voltage) || !Finite(voltage)) throw new InvalidDataException("CSV 电压无效。");
                            data[count * stride + channels[c]] = voltage;
                        }
                        count++;
                        if (count == 2048)
                        {
                            yield return new SampleBlock { StartIndex = first, Count = count, Rate = rate, Stride = stride, Data = data };
                            count = 0; data = new double[2048 * stride];
                        }
                    }
                    if (count > 0)
                    {
                        double[] trimmed = new double[count * stride]; Array.Copy(data, trimmed, trimmed.Length);
                        yield return new SampleBlock { StartIndex = first, Count = count, Rate = rate, Stride = stride, Data = trimmed };
                    }
                }
            }
        }

        private static IEnumerable<SampleBlock> ReadBinary(string path, SessionInfo session, CancellationToken cancellation)
        {
            double expectedRate = session.Rate; int stride = ChannelCount(session);
            bool[] enabled = NormalizeSessionChannels(session);
            using (FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
            using (BinaryReader reader = new BinaryReader(input, Encoding.ASCII))
            {
                if (input.Length < 64) yield break;
                string magic = Encoding.ASCII.GetString(reader.ReadBytes(8));
                int version = reader.ReadInt32(), channels = reader.ReadInt32();
                double rate = reader.ReadDouble(); long first = reader.ReadInt64();
                reader.ReadInt64();
                ulong mask; int storedStride;
                if (magic == "NI9239B3" && version == 3) { mask = reader.ReadUInt64(); storedStride = reader.ReadInt32(); reader.ReadBytes(12); }
                else { mask = reader.ReadUInt32(); reader.ReadBytes(20); storedStride = 4; }
                int[] active = EnabledChannelIndices(enabled);
                bool old = magic == "NI9239B1" && version == 1 && channels == 4 && active.Length == 4 && stride == 4;
                bool current = magic == "NI9239B2" && version == 2 && channels == active.Length && mask == ChannelMask64(enabled) && stride == 4;
                bool dynamic = magic == "NI9239B3" && version == 3 && channels == active.Length && mask == ChannelMask64(enabled) && storedStride == stride;
                if ((!old && !current && !dynamic) || !Finite(rate) || rate != expectedRate || first < 0) throw new InvalidDataException("二进制记录头或通道布局无效。");
                int scanBytes = channels * 8;
                long count = (input.Length - 64) / scanBytes;
                long offset = 0;
                while (offset < count)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int take = (int)Math.Min(2048, count - offset);
                    byte[] bytes = reader.ReadBytes(take * scanBytes);
                    if (bytes.Length != take * scanBytes) throw new EndOfStreamException("二进制记录读取失败。");
                    double[] data = new double[take * stride];
                    if(active.Length==stride)
                    {
                        Buffer.BlockCopy(bytes,0,data,0,bytes.Length);
                        for(int i=0;i<data.Length;i++)
                            if(!Finite(data[i]))throw new InvalidDataException("二进制记录含非有限电压。");
                    }
                    else for (int scan = 0; scan < take; scan++) for (int c = 0; c < active.Length; c++)
                    {
                        double voltage = BitConverter.ToDouble(bytes, scan * scanBytes + c * 8);
                        if (!Finite(voltage)) throw new InvalidDataException("二进制记录含非有限电压。");
                        data[scan * stride + active[c]] = voltage;
                    }
                    yield return new SampleBlock { StartIndex = first + offset, Count = take, Rate = rate, Stride = stride, Data = data };
                    offset += take;
                }
            }
        }

        public static SessionInfo Export(SessionInfo session, string format, string outDir, CancellationToken cancellation)
        {
            return ExportRange(session, format, outDir, 0, 0, cancellation);
        }

        public static SessionInfo ExportRange(SessionInfo session, string format, string outDir, double startSeconds, double endSeconds, CancellationToken cancellation)
        {
            if (session == null) throw new ArgumentNullException("session");
            if (session.Source != "hardware") throw new InvalidDataException("仅支持真实硬件采集的会话。");
            if (format != "csv" && format != "bin") throw new ArgumentException("导出格式必须为 csv 或 bin。");
            if (!Finite(startSeconds) || !Finite(endSeconds) || startSeconds < 0 || endSeconds < 0 || (endSeconds != 0 && endSeconds <= startSeconds)) throw new ArgumentException("导出区间必须为有效的 [开始,结束) 秒数；结束 0 表示末尾。");
            double startScan = ScanCeiling(startSeconds * session.Rate);
            double endScan = endSeconds == 0 ? session.SampleCount : Math.Min(session.SampleCount, ScanCeiling(endSeconds * session.Rate));
            bool empty = session.SampleCount == 0 && startSeconds == 0 && endSeconds == 0;
            if (!empty && (!Finite(startScan) || startScan < 0 || startScan >= session.SampleCount || endScan <= startScan || endScan > long.MaxValue)) throw new ArgumentException("导出区间没有样本。");
            long first = checked(session.FirstSampleIndex + (long)startScan), limit = checked(session.FirstSampleIndex + (long)endScan);
            cancellation.ThrowIfCancellationRequested();
            var sourceWarnings = new List<string>(session.Warnings ?? new string[0]);
            if (session.State != "completed") sourceWarnings.Add("源采集状态为 " + session.State + "；仅导出已完成的样本。源错误：" + session.Error);
            SessionInfo output = new SessionInfo
            {
                Directory = NewDirectory(outDir, "export"), Mode = session.Mode, Source = session.Source, Format = format,
                Device = session.Device, Product = session.Product, Serial = session.Serial, Rate = session.Rate, RateRequested = session.RateRequested,
                FirstSampleIndex = first, ChannelNames = (string[])session.ChannelNames.Clone(), EnabledChannels = NormalizeSessionChannels(session), SegmentBytes = session.SegmentBytes,
                SourceDirectory = session.Directory, StartedUtc = session.StartedUtc, Warnings = sourceWarnings.ToArray()
            };
            CopyProcessingMetadata(session, output);
            SessionWriter writer = null;
            Exception failure = null;
            try
            {
                writer = new SessionWriter(output);
                foreach (SampleBlock block in Read(session, cancellation))
                {
                    long blockEnd = checked(block.StartIndex + block.Count);
                    if (blockEnd <= first) continue;
                    if (block.StartIndex >= limit) break;
                    int skip = (int)Math.Max(0, first - block.StartIndex);
                    int take = (int)(Math.Min(blockEnd, limit) - (block.StartIndex + skip));
                    double[] selected = new double[take * block.Stride]; Array.Copy(block.Data, skip * block.Stride, selected, 0, selected.Length);
                    writer.Write(new SampleBlock { StartIndex = block.StartIndex + skip, Count = take, Rate = session.Rate, Stride = block.Stride, Data = selected });
                }
                if (output.SampleCount != limit - first) throw new InvalidDataException("导出未读到完整指定区间。");
                output.State = "completed";
            }
            catch (OperationCanceledException) { output.State = "cancelled"; }
            catch (Exception ex) { output.State = "failed"; output.Error = ex.Message; failure = ex; }
            finally
            {
                output.EndedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                try { if (writer != null) writer.Dispose(); Save(output); }
                catch (Exception ex) { if (failure == null) failure = ex; }
            }
            if (failure != null) throw failure;
            return output;
        }
    }
}
