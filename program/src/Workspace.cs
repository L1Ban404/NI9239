using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Ni9239
{
    public sealed class ExperimentWorkspace : IDisposable
    {
        private const string MarkerName = ".ni9239-workspace";
        private readonly string token = Guid.NewGuid().ToString("N");
        private readonly string parent;
        private readonly HashSet<string> outputRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool disposed;
        public string RootDirectory { get; private set; }

        public ExperimentWorkspace()
        {
            parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NI9239"));
            if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("临时工作目录不能是链接或重解析点。");
            Directory.CreateDirectory(parent);
            RootDirectory = Path.Combine(parent, "Workspace_" + token);
            Directory.CreateDirectory(RootDirectory);
            using (FileStream stream = new FileStream(Path.Combine(RootDirectory, MarkerName), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(token);
        }

        public string CreateOutputRoot(string purpose)
        {
            CheckOwned();
            string name = ExperimentSave.SafeKey(purpose);
            string path = Path.Combine(RootDirectory, name + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            outputRoots.Add(path);
            return path;
        }

        public bool DeleteOutputRoot(string path)
        {
            CheckOwned();
            if (String.IsNullOrWhiteSpace(path)) return false;
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!full.StartsWith(RootDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !outputRoots.Contains(full)) return false;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(full); }
            catch (FileNotFoundException) { outputRoots.Remove(full); return true; }
            catch (DirectoryNotFoundException) { outputRoots.Remove(full); return true; }
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                throw new IOException("临时输出目录不是所属的普通目录，已停止清理。");
            DeleteTree(full, false);
            outputRoots.Remove(full);
            return true;
        }

        public void DeleteOwnedContents()
        {
            CheckOwned();
            DeleteTree(RootDirectory, true);
            outputRoots.Clear();
        }

        private void DeleteTree(string root, bool keepWorkspaceMarker)
        {
            var files = new List<string>();
            var directories = new List<string>();
            var pending = new Stack<string>(); pending.Push(root);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                foreach (string entry in Directory.GetFileSystemEntries(current))
                {
                    string full = Path.GetFullPath(entry);
                    if (!full.StartsWith(RootDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("临时清理路径超出了所属工作目录。");
                    FileAttributes attributes = File.GetAttributes(full);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("临时清理拒绝跟随链接或重解析点：" + full);
                    if ((attributes & FileAttributes.Directory) != 0) { directories.Add(full); pending.Push(full); }
                    else if (!keepWorkspaceMarker || !String.Equals(full, Path.Combine(RootDirectory, MarkerName), StringComparison.OrdinalIgnoreCase)) files.Add(full);
                }
            }
            foreach (string file in files) File.Delete(file);
            directories.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
            foreach (string directory in directories) Directory.Delete(directory, false);
            if (!keepWorkspaceMarker) Directory.Delete(root, false);
        }

        private void CheckOwned()
        {
            if (disposed) throw new ObjectDisposedException("ExperimentWorkspace");
            string expected = Path.Combine(parent, "Workspace_" + token);
            string marker = Path.Combine(RootDirectory, MarkerName);
            if (!String.Equals(Path.GetFullPath(RootDirectory), expected, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(RootDirectory) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(marker) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                File.ReadAllText(marker, Encoding.UTF8) != token)
                throw new IOException("无法确认临时工作目录的归属，已停止清理。");
        }

        public void Dispose()
        {
            if (disposed) return;
            DeleteOwnedContents();
            File.Delete(Path.Combine(RootDirectory, MarkerName));
            Directory.Delete(RootDirectory, false);
            disposed = true;
        }

        public static bool IsScratchPath(string path)
        {
            DirectoryInfo current = new DirectoryInfo(Path.GetFullPath(path));
            while (current != null)
            {
                if (File.Exists(Path.Combine(current.FullName, MarkerName))) return true;
                current = current.Parent;
            }
            return false;
        }
    }

    public static class ExperimentSave
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue, RecursionLimit = 128 }; }
        internal static string SafeKey(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Length > 64) throw new ArgumentException("保存项目名称无效。");
            foreach (char c in value) if (!Char.IsLetterOrDigit(c) && c != '_' && c != '-') throw new ArgumentException("保存项目名称只能包含字母、数字、下划线和连字符。");
            return value;
        }

        internal const int Version = 3;

        internal sealed class Record
        {
            public SessionInfo Raw;
            public AnalysisOptions Data, Tone;
        }

        // Only the GUI record format pairs raw data with the exact analysis snapshot.
        // The acquisition engine also reads unpaired temporary hardware sessions.
        internal static Record Open(string path, CancellationToken token)
        {
            string dir = Directory.Exists(path) ? path : Path.GetDirectoryName(Path.GetFullPath(path));
            var json = Json();
            var header = json.Deserialize<SessionInfo>(File.ReadAllText(Path.Combine(dir,"session.json")));
            if (header == null || header.SchemaVersion != Version || header.ProcessingApplied)
                throw new InvalidDataException("不支持旧版记录，请选择含原始电压的新版记录。");
            Guid id;
            if (!Guid.TryParseExact(header.RecordId,"N",out id) || !File.Exists(Path.Combine(dir,"config.json")))
                throw new InvalidDataException("记录不完整，请将配套的 config.json 和波形放在同一目录。");
            var config = json.Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(dir,"config.json")));
            object version, key, analyses;
            if (config == null || !config.TryGetValue("schemaVersion",out version) || Convert.ToInt32(version)!=Version ||
                !config.TryGetValue("recordId",out key) || (string)key != header.RecordId ||
                !config.TryGetValue("analyses",out analyses))
                throw new InvalidDataException("记录与分析配置不匹配。");
            var options = json.Deserialize<Dictionary<string,AnalysisOptions>>(json.Serialize(analyses));
            AnalysisOptions data, tone;
            if (options == null || !options.TryGetValue("data",out data) || data == null ||
                !options.TryGetValue("lockin",out tone) || tone == null)
                throw new InvalidDataException("记录缺少分析设置。");
            if (data.Calibration != null) data.Calibration.Validate();
            tone.Calibration = data.Calibration;
            var raw = SessionIO.Load(dir,token);
            if (raw.RecordId != header.RecordId || raw.ProcessingApplied || SessionIO.ChannelCount(raw)!=4)
                throw new InvalidDataException("记录的原始采样信息无效。");
            var definitions = VirtualChannelProgram.CopyDefinitions(data.VirtualChannels);
            VirtualChannelProgram.Validate(definitions,raw.EnabledChannels);
            int count = 4 + definitions.Length;
            var seen = new HashSet<int>();
            foreach (var c in data.ChannelSettings ?? new ChannelProcessingOptions[0])
            {
                if (c==null || c.Channel<0 || c.Channel>=count || !seen.Add(c.Channel))
                    throw new InvalidDataException("记录中的通道配置无效。");
                ChannelMetadata.NormalizeAlias(c.Alias,c.Channel);
                ChannelMetadata.NormalizeUnit(c.Unit);
            }
            seen.Clear();
            foreach (var c in tone.MeasurementChannels ?? new MeasurementChannelOptions[0])
                if (c==null || c.Channel<0 || c.Channel>=count || !seen.Add(c.Channel))
                    throw new InvalidDataException("记录中的单频测量配置无效。");
            return new Record {Raw=raw,Data=data,Tone=tone};
        }

        // Merge only at save time. The time-domain result can be reused after
        // a single-frequency edit, so its cached CSV must remain unchanged.
        private static void AppendToneStatistics(string path,Dictionary<string,object> summaries,AnalysisOptions data)
        {
            object value;
            if(!summaries.TryGetValue("lockin",out value))return;
            var summary=value as Dictionary<string,object>;
            if(summary==null || !summary.TryGetValue("channels",out value))return;
            var extra=new Dictionary<string,string>();
            var rows=new Dictionary<string,string>();
            string header=AnalysisEngine.StatisticsHeader;
            if(File.Exists(path))
            {
                foreach(string line in File.ReadLines(path).Skip(1))
                    rows.Add(line.Substring(0,line.IndexOf(',')),line);
            }
            var names=header.Split(',');
            foreach(Dictionary<string,object> row in (System.Collections.IEnumerable)value)
            {
                if(!Convert.ToBoolean(row["enabled"],Inv))continue;
                int c=Convert.ToInt32(row["channel"],Inv);
                string channel=ChannelMetadata.Identity(c);
                Func<string,string> number=key=>row.ContainsKey(key) && row[key]!=null?
                    AnalysisEngine.Number(Convert.ToDouble(row[key],Inv)):"";
                string method=row.ContainsKey("method")?Convert.ToString(row["method"],Inv):"";
                string status=row.ContainsKey("quality")?Convert.ToString(row["quality"],Inv):"测量无效";
                extra[channel]=String.Join(",",new[]{number(method=="fixed"?"nominalFrequencyHz":"fitHz"),
                    number("phaseDegrees"),number("peak"),ChannelMetadata.CsvText(method),ChannelMetadata.CsvText(status)});
                if(rows.ContainsKey(channel))continue;
                var cells=new string[names.Length];cells[0]=channel;
                cells[Array.IndexOf(names,"unit")]=ChannelMetadata.CsvText(ChannelMetadata.Unit(data.ChannelSettings,c));
                cells[Array.IndexOf(names,"alias")]=ChannelMetadata.CsvText(ChannelMetadata.Name(data.ChannelSettings,c));
                rows.Add(channel,String.Join(",",cells));
            }
            if(extra.Count==0)return;
            using(var output=new StreamWriter(path,false,new UTF8Encoding(true)))
            {
                output.WriteLine(header+",tone_frequency_Hz,tone_phase_deg,tone_equivalent_peak,tone_method,tone_quality");
                for(int c=0;c<4+(data.VirtualChannels==null?0:data.VirtualChannels.Length);c++)
                {
                    string name=ChannelMetadata.Identity(c);
                    if(rows.ContainsKey(name))output.WriteLine(rows[name]+","+(extra.ContainsKey(name)?extra[name]:",,,,"));
                }
            }
        }

        public static string Save(SessionInfo session, string format, string destinationRoot,
            IDictionary<string, AnalysisOptions> configurations, object acquisitionConfiguration,
            IDictionary<string, AnalysisResult> results, IDictionary<string, string> attachments,
            CancellationToken cancel, Action<CaptureProgress> progress, Func<string[],bool> confirm = null)
        {
            if (String.IsNullOrWhiteSpace(destinationRoot)) throw new ArgumentException("请选择保存位置。");
            string destination = Path.GetFullPath(destinationRoot);
            if (ExperimentWorkspace.IsScratchPath(destination)) throw new ArgumentException("请选择临时工作目录以外的正式保存位置。");
            format = (format ?? "csv").ToLowerInvariant();
            if (format != "csv" && format != "bin") throw new ArgumentException("原始数据保存格式必须为 csv 或 bin。");
            if (session != null && (session.Source != "hardware" || (session.Mode != "short" && session.Mode != "long")))
                throw new InvalidDataException("仅支持真实硬件的 short/long 会话。");
            if (session != null && (!Finite(session.Rate) || session.Rate <= 0 || session.SampleCount < 0 ||
                session.FirstSampleIndex < 0 || session.ChannelNames == null || session.ChannelNames.Length < 4 || session.ChannelNames.Length > 4 + VirtualChannelProgram.MaximumFunctions ||
                session.DataFiles == null || session.SegmentBytes < 128)) throw new InvalidDataException("采集会话的采样率、样本数量或文件信息无效。");
            if (session != null)
            {
                if(session.ProcessingApplied || SessionIO.ChannelCount(session)!=4)
                    throw new InvalidDataException("保存记录需要原始物理通道电压。");
                SessionIO.NormalizeSessionChannels(session);
            }
            if(session==null && File.Exists(Path.Combine(destination,"session.json")))
                throw new IOException("该目录已有测量记录，请选择其他目录保存独立配置。");
            var configs = new Dictionary<string,AnalysisOptions>(configurations ?? new Dictionary<string,AnalysisOptions>());
            if(!configs.ContainsKey("data")) configs["data"]=new AnalysisOptions{Kind="data"};
            if(!configs.ContainsKey("lockin")) configs["lockin"]=new AnalysisOptions{Kind="lockin",MeasurementChannels=new MeasurementChannelOptions[0]};
            // A settings-only export is a reusable analysis template, not a measurement.
            if(session==null)
            {
                var json=Json();
                configs=json.Deserialize<Dictionary<string,AnalysisOptions>>(json.Serialize(configs));
                foreach(var settings in configs.Values)if(settings!=null)settings.Calibration=null;
            }
            else if(configs["data"].Calibration!=null)configs["data"].Calibration.Validate();
            cancel.ThrowIfCancellationRequested();

            Directory.CreateDirectory(destination);
            string stage=Path.Combine(destination,".ni9239-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            var state=new SaveProgress(progress,session==null?0:session.Rate);
            var previous=new Dictionary<string,string>();
            var installed=new List<string>();
            bool keep=false;
            try
            {
                SessionInfo saved=session==null?null:SaveData(session,format,stage,cancel,state);
                if(saved!=null)
                {
                    for(int i=0;i<saved.DataFiles.Length;i++)
                    {
                        string name="waveform"+(saved.DataFiles.Length==1?"":"_"+(i+1).ToString("D4"))+"."+format;
                        File.Move(Path.Combine(stage,saved.DataFiles[i]),Path.Combine(stage,name));
                        saved.DataFiles[i]=name; saved.Segments[i].File=name;
                    }
                    saved.Directory=destination;
                    saved.SchemaVersion=Version;
                    saved.RecordId=Guid.NewGuid().ToString("N");
                    WriteJson(Path.Combine(stage,"session.json"),saved);
                }
                var summaries=new Dictionary<string,object>();
                if(saved!=null && results!=null)foreach(var pair in results)
                {
                    if(pair.Value==null)continue;
                    summaries[pair.Key]=pair.Value.Summary;
                    foreach(string file in pair.Value.OutputFiles)
                    {
                        string name=Path.GetFileName(file);
                        if(name=="statistics.csv"||name=="spectrum.csv")
                            CopyFile(file,Path.Combine(stage,name),cancel,state);
                        else if(name.EndsWith("_lockin.csv",StringComparison.Ordinal))
                        {
                            string target=Path.Combine(stage,"lockin.csv");
                            bool append=File.Exists(target);
                            using(var input=new StreamReader(file))
                            using(var output=new StreamWriter(target,append,new UTF8Encoding(false)))
                            {
                                string header=input.ReadLine();
                                if(!append)output.WriteLine("channel,"+header);
                                string line;
                                while((line=input.ReadLine())!=null)
                                {
                                    cancel.ThrowIfCancellationRequested();
                                    output.WriteLine(name.Split('_')[0]+","+line);
                                }
                            }
                        }
                    }
                }
                if(saved!=null)AppendToneStatistics(Path.Combine(stage,"statistics.csv"),summaries,configs["data"]);
                if(saved!=null && attachments!=null)foreach(var image in attachments)
                    CopyFile(image.Value,Path.Combine(stage,SafeFileName(image.Key)),cancel,state);
                WriteJson(Path.Combine(stage,"config.json"),new {schemaVersion=Version,recordId=saved==null?null:saved.RecordId,acquisition=acquisitionConfiguration,analyses=configs,summaries=summaries});
                var paths=Directory.GetFiles(stage).OrderBy(p=>Path.GetFileName(p)=="session.json").ToArray();
                var conflicts=paths.Select(p=>Path.Combine(destination,Path.GetFileName(p))).Where(File.Exists).ToArray();
                if(conflicts.Length>0 && (confirm==null||!confirm(conflicts)))throw new OperationCanceledException("已取消覆盖。");
                try
                {
                    foreach(string path in paths)
                    {
                        cancel.ThrowIfCancellationRequested();
                        string target=Path.Combine(destination,Path.GetFileName(path));
                        if(conflicts.Contains(target))
                        {
                            string backup=path+".old";
                            File.Move(target,backup);previous.Add(target,backup);
                        }
                        File.Move(path,target);installed.Add(target);
                    }
                }
                catch
                {
                    keep=true;
                    foreach(string path in installed)File.Delete(path);
                    foreach(var pair in previous)File.Move(pair.Value,pair.Key);
                    keep=false;throw;
                }
                return destination;
            }
            finally
            {
                if(!keep)
                {
                    foreach(string path in Directory.GetFiles(stage))File.Delete(path);
                    Directory.Delete(stage);
                }
            }
        }

        private static SessionInfo SaveData(SessionInfo source, string format, string directory, CancellationToken cancel, SaveProgress progress)
        {
            Directory.CreateDirectory(directory);
            var warnings = new List<string>(source.Warnings ?? new string[0]);
            if (source.State != "completed") warnings.Add("源采集状态为 " + source.State + "；本文件仅确认已有完整样本已保存。源错误：" + source.Error);
            var output = new SessionInfo {
                Directory = directory, Mode = source.Mode, Source = source.Source, Format = format,
                Device = source.Device, Product = source.Product, Serial = source.Serial,
                StartedUtc = source.StartedUtc, Rate = source.Rate, RateRequested = source.RateRequested,
                FirstSampleIndex = source.FirstSampleIndex, SegmentBytes = source.SegmentBytes,
                ChannelNames = (string[])source.ChannelNames.Clone(), EnabledChannels = SessionIO.NormalizeSessionChannels(source), Warnings = warnings.ToArray(), Recovered = source.Recovered
            };
            SessionIO.CopyProcessingMetadata(source, output);
            SessionWriter writer = null;
            try
            {
                writer = new SessionWriter(output);
                progress.Report("saving_raw_data", true);
                foreach (SampleBlock block in SessionIO.Read(source, cancel))
                {
                    cancel.ThrowIfCancellationRequested();
                    writer.Write(block);
                    progress.Samples = output.SampleCount; progress.Bytes = writer.BytesWritten;
                    progress.Report("saving_raw_data", false);
                }
                if (output.SampleCount != source.SampleCount) throw new InvalidDataException("保存的原始样本数量与采集会话不一致。");
                cancel.ThrowIfCancellationRequested();
                output.State = "completed";
            }
            catch (Exception error)
            {
                output.State = error is OperationCanceledException ? "cancelled" : "failed";
                output.Error = error.Message;
                throw;
            }
            finally
            {
                output.EndedUtc = DateTime.UtcNow.ToString("o", Inv);
                if (writer != null) writer.Dispose();
                SessionIO.Save(output);
            }
            return output;
        }

        private static string SafeFileName(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name == "." || name == ".." || name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("保存文件名无效。");
            return name;
        }
        private static bool Finite(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value); }

        private static void CopyFile(string source, string destination, CancellationToken cancel, SaveProgress progress)
        {
            if (String.IsNullOrWhiteSpace(source)) throw new FileNotFoundException("保存文件的来源为空。");
            string full = Path.GetFullPath(source);
            FileAttributes attributes = File.GetAttributes(full);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("保存文件不能是目录、链接或重解析点：" + full);
            using (FileStream input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 131072, FileOptions.SequentialScan))
            using (FileStream output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 131072, FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[131072]; int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read); progress.Bytes += read;
                    progress.Report("saving_analysis", false);
                }
                output.Flush(true);
            }
        }

        private static void WriteJson(string path, object value)
        {
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, Json().Serialize(value), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }

        private sealed class SaveProgress
        {
            private readonly Action<CaptureProgress> callback;
            private readonly double rate;
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private double last;
            internal long Samples, Bytes;
            internal SaveProgress(Action<CaptureProgress> callback, double rate) { this.callback = callback; this.rate = rate; }
            internal void Report(string state, bool force)
            {
                double seconds = clock.Elapsed.TotalSeconds;
                if (!force && seconds - last < .1) return;
                last = seconds;
                if (callback != null) callback(new CaptureProgress { Samples = Samples, Bytes = Bytes, Rate = rate, Elapsed = seconds, State = state });
            }
        }
    }
}
