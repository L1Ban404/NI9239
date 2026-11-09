using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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

        public static string Save(SessionInfo session, string format, string destinationRoot,
            IDictionary<string, AnalysisOptions> configurations, object acquisitionConfiguration,
            IDictionary<string, AnalysisResult> results, IDictionary<string, string> attachments,
            CancellationToken cancel, Action<CaptureProgress> progress)
        {
            if (session == null || session.ProcessingApplied)
                return SavePrepared(session, format, destinationRoot, configurations, acquisitionConfiguration, results, attachments, cancel, progress);
            AnalysisOptions processing;
            if (configurations == null || !configurations.TryGetValue("data", out processing) || processing == null)
                processing = new AnalysisOptions { Kind = "data" };
            using (ExperimentWorkspace workspace = new ExperimentWorkspace())
            {
                if (progress != null) progress(new CaptureProgress { State = "preparing_processed_data", Samples = 0, Rate = session.Rate });
                SessionInfo prepared = SignalProcessing.Prepare(session, processing, workspace.CreateOutputRoot("processed"), cancel);
                return SavePrepared(prepared, format, destinationRoot, configurations, acquisitionConfiguration, results, attachments, cancel, progress);
            }
        }

        private static string SavePrepared(SessionInfo session, string format, string destinationRoot,
            IDictionary<string, AnalysisOptions> configurations, object acquisitionConfiguration,
            IDictionary<string, AnalysisResult> results, IDictionary<string, string> attachments,
            CancellationToken cancel, Action<CaptureProgress> progress)
        {
            if (String.IsNullOrWhiteSpace(destinationRoot)) throw new ArgumentException("请选择保存位置。");
            string destination = Path.GetFullPath(destinationRoot);
            if (ExperimentWorkspace.IsScratchPath(destination)) throw new ArgumentException("请选择临时工作目录以外的正式保存位置。");
            format = (format ?? "csv").ToLowerInvariant();
            if (format != "csv" && format != "bin") throw new ArgumentException("处理数据保存格式必须为 csv 或 bin。");
            if (session != null && (session.Source != "hardware" || (session.Mode != "short" && session.Mode != "long")))
                throw new InvalidDataException("仅支持真实硬件的 short/long 会话。");
            if (session != null && (!Finite(session.Rate) || session.Rate <= 0 || session.SampleCount < 0 ||
                session.FirstSampleIndex < 0 || session.ChannelNames == null || session.ChannelNames.Length < 4 || session.ChannelNames.Length > 4 + VirtualChannelProgram.MaximumFunctions ||
                session.DataFiles == null || session.SegmentBytes < 128)) throw new InvalidDataException("采集会话的采样率、样本数量或文件信息无效。");
            if (session != null) SessionIO.NormalizeSessionChannels(session);
            cancel.ThrowIfCancellationRequested();
            string directory = SessionIO.NewDirectory(destination, "experiment");
            string manifestPath = Path.Combine(directory, "workspace.json");
            var manifest = new Dictionary<string, object> {
                { "schemaVersion", 1 }, { "state", "saving" }, { "createdUtc", DateTime.UtcNow.ToString("o", Inv) },
                { "mode", session == null ? "configuration" : session.Mode }, { "dataSession", null }, { "rawSession", null },
                { "sourceState", session == null ? null : session.State }, { "sourceError", session == null ? null : session.Error },
                { "sourceRecovered", session != null && session.Recovered }, { "dataFormat", session == null ? null : format },
                { "dataBasis", session == null ? null : session.DataBasis }, { "processingApplied", session != null && session.ProcessingApplied },
                { "channelDescriptions", session == null ? null : ChannelMetadata.Snapshot(session) },
                { "numericBasis", ChannelMetadata.NumericBasis }, { "legacyVoltageFieldPolicy", ChannelMetadata.LegacyVoltageFieldPolicy }
            };
            var state = new SaveProgress(progress, session == null ? 0 : session.Rate);
            try
            {
                WriteJson(manifestPath, manifest);
                SessionInfo saved = null;
                if (session != null)
                {
                    manifest["dataSession"] = "data/session.json";
                    // The legacy key is an alias for the same processed payload, never a second measured-voltage copy.
                    manifest["rawSession"] = "data/session.json";
                    saved = SaveData(session, format, Path.Combine(directory, "data"), cancel, state);
                    manifest["sampleCount"] = saved.SampleCount;
                    manifest["actualSampleRateHz"] = saved.Rate;
                }
                cancel.ThrowIfCancellationRequested();
                state.Report("saving_configuration", true);
                string configDirectory = Path.Combine(directory, "configs"); Directory.CreateDirectory(configDirectory);
                WriteJson(Path.Combine(configDirectory, "acquisition.json"), acquisitionConfiguration);
                var configFiles = new Dictionary<string, string>();
                var analysisStatus = new Dictionary<string, string>();
                if (configurations != null) foreach (KeyValuePair<string, AnalysisOptions> pair in configurations)
                {
                    cancel.ThrowIfCancellationRequested();
                    string key = SafeKey(pair.Key);
                    WriteJson(Path.Combine(configDirectory, key + ".json"), pair.Value);
                    configFiles[key] = "configs/" + key + ".json";
                    analysisStatus[key] = session != null && session.Mode == "long" ? "disabled_long" : "not_computed";
                }
                manifest["acquisitionConfiguration"] = "configs/acquisition.json";
                manifest["analysisConfigurations"] = configFiles;
                var analysisFiles = new Dictionary<string, string[]>();
                var figureFiles = new Dictionary<string, string>();
                // Long sessions save only the common processed voltage stream, without measurement analysis.
                bool hasSampling = session != null && session.Mode == "short";
                bool hasCoupling = results != null && results.ContainsKey("coupling") && results["coupling"] != null;
                if (hasSampling || hasCoupling)
                {
                    if (results != null) foreach (KeyValuePair<string, AnalysisResult> pair in results)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (pair.Value == null) continue;
                        string key = SafeKey(pair.Key);
                        if (!hasSampling && key != "coupling") continue;
                        AnalysisOptions options = null;
                        if (configurations != null) configurations.TryGetValue(pair.Key, out options);
                        analysisFiles[key] = SaveAnalysis(pair.Value, key, options, key == "coupling" ? null : saved, directory, cancel, state);
                        analysisStatus[key] = "computed";
                    }
                    if (attachments != null && attachments.Count > 0)
                    {
                        string figures = Path.Combine(directory, "figures"); Directory.CreateDirectory(figures);
                        foreach (KeyValuePair<string, string> pair in attachments)
                        {
                            cancel.ThrowIfCancellationRequested();
                            string name = SafeFileName(pair.Key);
                            if (!hasSampling && name != "coupling.png") continue;
                            if (!String.Equals(Path.GetExtension(name), ".png", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("曲线附件必须为 PNG。");
                            CopyFile(pair.Value, Path.Combine(figures, name), cancel, state);
                            figureFiles[name] = "figures/" + name;
                        }
                    }
                }
                manifest["analysisStatus"] = analysisStatus;
                manifest["analysisFiles"] = analysisFiles;
                manifest["figures"] = figureFiles;
                cancel.ThrowIfCancellationRequested();
                manifest["state"] = "completed";
                manifest["savedUtc"] = DateTime.UtcNow.ToString("o", Inv);
                WriteJson(manifestPath, manifest);
                state.Report("saved", true);
                return directory;
            }
            catch (Exception error)
            {
                manifest["state"] = error is OperationCanceledException ? "cancelled" : "failed";
                manifest["error"] = error.Message;
                manifest["endedUtc"] = DateTime.UtcNow.ToString("o", Inv);
                try { WriteJson(manifestPath, manifest); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        private static SessionInfo SaveData(SessionInfo source, string format, string directory, CancellationToken cancel, SaveProgress progress)
        {
            Directory.CreateDirectory(directory);
            var warnings = new List<string>(source.Warnings ?? new string[0]);
            if (source.State != "completed") warnings.Add("源采集状态为 " + source.State + "；本文件仅确认已有完整样本已处理并保存。源错误：" + source.Error);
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
                progress.Report("saving_processed_data", true);
                foreach (SampleBlock block in SessionIO.Read(source, cancel))
                {
                    cancel.ThrowIfCancellationRequested();
                    writer.Write(block);
                    progress.Samples = output.SampleCount; progress.Bytes = writer.BytesWritten;
                    progress.Report("saving_processed_data", false);
                }
                if (output.SampleCount != source.SampleCount) throw new InvalidDataException("保存的处理样本数量与采集会话不一致。");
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

        private static string[] SaveAnalysis(AnalysisResult result, string key, AnalysisOptions options, SessionInfo raw,
            string root, CancellationToken cancel, SaveProgress progress)
        {
            string directory = Path.Combine(Path.Combine(root, "analysis"), key); Directory.CreateDirectory(directory);
            var relative = new List<string>();
            var absolute = new List<string>();
            var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, object> envelope = null;
            if (result.OutputFiles != null) foreach (string source in result.OutputFiles)
            {
                cancel.ThrowIfCancellationRequested();
                string full = Path.GetFullPath(source);
                if (!seenSources.Add(full)) continue;
                string name = SafeFileName(Path.GetFileName(full));
                if (String.Equals(name, "analysis.json", StringComparison.OrdinalIgnoreCase))
                {
                    envelope = Json().Deserialize<Dictionary<string, object>>(File.ReadAllText(full, Encoding.UTF8));
                    continue;
                }
                string targetName = name; int number = 2;
                while (!usedNames.Add(targetName)) targetName = (number++).ToString("D2", Inv) + "_" + name;
                string target = Path.Combine(directory, targetName);
                CopyFile(full, target, cancel, progress);
                relative.Add("analysis/" + key + "/" + targetName); absolute.Add(target);
            }
            // A displayed interval may have no pre-existing analysis file. Export those exact displayed points.
            if (absolute.Count == 0 && result.Series != null)
            {
                for (int seriesIndex = 0; seriesIndex < result.Series.Count; seriesIndex++)
                {
                    AnalysisSeries series = result.Series[seriesIndex];
                    if (series == null || series.X == null || series.Y == null) continue;
                    string name = "displayed_series_" + (seriesIndex + 1).ToString(Inv) + ".csv";
                    string target = Path.Combine(directory, name);
                    using (StreamWriter writer = new StreamWriter(target, false, new UTF8Encoding(true), 65536))
                    {
                        writer.WriteLine("x,y");
                        int count = Math.Min(series.X.Length, series.Y.Length);
                        for (int index = 0; index < count; index++)
                        {
                            if ((index & 1023) == 0) cancel.ThrowIfCancellationRequested();
                            if (Finite(series.X[index])) writer.Write(series.X[index].ToString("R", Inv));
                            writer.Write(',');
                            if (Finite(series.Y[index])) writer.Write(series.Y[index].ToString("R", Inv));
                            writer.WriteLine();
                        }
                    }
                    progress.Bytes += new FileInfo(target).Length;
                    relative.Add("analysis/" + key + "/" + name); absolute.Add(target);
                }
            }
            if (envelope == null) envelope = new Dictionary<string, object> {
                { "kind", result.Kind }, { "summary", result.Summary }, { "options", options },
                { "createdUtc", DateTime.UtcNow.ToString("o", Inv) }
            };
            envelope["sourceSession"] = raw == null ? null : raw.Directory;
            envelope["outputFiles"] = absolute.ToArray();
            envelope["savedUtc"] = DateTime.UtcNow.ToString("o", Inv);
            if (result.Series != null)
            {
                var descriptions = new List<object>();
                foreach (AnalysisSeries series in result.Series) if (series != null)
                    descriptions.Add(new { name = series.Name, xLabel = series.XLabel, yLabel = series.YLabel });
                envelope["displayedSeries"] = descriptions;
            }
            WriteJson(Path.Combine(directory, "analysis.json"), envelope);
            relative.Add("analysis/" + key + "/analysis.json");
            progress.Report("saving_analysis", true);
            return relative.ToArray();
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
