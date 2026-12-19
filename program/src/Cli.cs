using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Web.Script.Serialization;

namespace Ni9239
{
    public static class Cli
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 100 };
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly CancellationTokenSource Cancel = new CancellationTokenSource();
        static string command = "help";
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; Cancel.Cancel(); };
            try
            {
                if (args.Length == 0 || args[0] == "--help" || args[0] == "help") { Help(); return 0; }
                command = args[0].ToLowerInvariant();
                Dictionary<string,string> a = Parse(args);
                if (a.ContainsKey("help")) { Help(); return 0; }
                object result;
                if (command == "devices")
                {
                    Allowed(a);
                    result = new { ok = true, command = command, devices = Acquisition.ListDevices() };
                }
                else if (command == "acquire")
                {
                    Allowed(a, "device", "rate", "seconds", "format", "out", "channels", "config", "coupling");
                    CaptureOptions o = new CaptureOptions();
                    o.Mode = "short";
                    o.Device = Get(a,"device",""); o.Rate = Number(a,"rate",50000);
                    o.Seconds = Number(a,"seconds",5);
                    string selectedFormat = Get(a,"format","csv").ToLowerInvariant(), destination = Path.GetFullPath(Required(a,"out"));
                    if (selectedFormat != "csv" && selectedFormat != "bin") throw new ArgumentException("--format must be csv or bin.");
                    if (ExperimentWorkspace.IsScratchPath(destination)) throw new ArgumentException("Choose an output directory outside the application scratch workspace.");
                    AnalysisOptions processing = a.ContainsKey("config") ? Json.Deserialize<AnalysisOptions>(File.ReadAllText(a["config"])) : new AnalysisOptions { Kind="data" };
                    if (processing == null) throw new ArgumentException("Empty preprocessing config.");
                    ApplyCoupling(a,processing); o.Coupling = processing.Coupling;
                    o.EnabledChannels = Channels(a);
                    if (o.Seconds <= 0) throw new ArgumentException("acquire requires positive --seconds; use watch for repeated sampling windows.");
                    Directory.CreateDirectory(destination);
                    using (ExperimentWorkspace workspace = new ExperimentWorkspace())
                    {
                        o.Format = "bin"; o.OutputDirectory = workspace.CreateOutputRoot("capture");
                        SessionInfo measured = null; Exception captureFailure = null;
                        try { measured = Acquisition.Run(o,Cancel.Token,delegate(CaptureProgress p) { Log(new { type="progress", samples=p.Samples, rate=p.Rate, bytes=p.Bytes, seconds=p.Elapsed, queue=p.QueueDepth, state=p.State }); },null); }
                        catch (Exception error)
                        {
                            captureFailure = error;
                            foreach (string metadata in Directory.GetFiles(o.OutputDirectory,"session.json",SearchOption.AllDirectories))
                                try { SessionInfo recovered = SessionIO.Load(metadata,CancellationToken.None); if (recovered.SampleCount > 0) { measured=recovered; break; } } catch (IOException) { } catch (ArgumentException) { }
                            if (measured == null) throw;
                            Log(new { type="diagnostic", state="capture_incomplete_processing_existing_samples", samples=measured.SampleCount, error=error.Message });
                        }
                        bool cancelled = measured.State == "cancelled" || Cancel.IsCancellationRequested;
                        // Once hardware has stopped, finish the already acquired record even if
                        // Ctrl+C arrives during its disk-bounded preprocessing/export phase.
                        CancellationToken finishing = CancellationToken.None;
                        Log(new { type="progress", state="preparing_processed_data", samples=measured.SampleCount, rate=measured.Rate });
                        SessionInfo prepared = SignalProcessing.Prepare(measured,processing,workspace.CreateOutputRoot("processed"),finishing);
                        SessionInfo session = SessionIO.Export(prepared,selectedFormat,destination,finishing);
                        cancelled = cancelled || Cancel.IsCancellationRequested;
                        int exit = captureFailure != null ? CaptureFailureCode(captureFailure) : cancelled ? 130 : 0;
                        result = new { ok = exit == 0 && measured.State == "completed", command=command, session=session, cancelled=cancelled,
                            error=captureFailure==null?null:new { kind="capture_incomplete", message=captureFailure.Message }, exitCode=exit };
                        Write(result); return exit;
                    }
                }
                else if (command == "record")
                    throw new ArgumentException("record was removed. Use acquire --seconds N for a single capture, or watch --seconds N for repeated windows without saving.");
                else if (command == "analyze")
                {
                    Allowed(a,"input","kind","config","out","coupling");
                    string output = Required(a,"out");
                    AnalysisOptions o = a.ContainsKey("config") ? Json.Deserialize<AnalysisOptions>(File.ReadAllText(a["config"])) : new AnalysisOptions();
                    if (o == null) throw new ArgumentException("Empty analysis config.");
                    o.Kind = (Get(a,"kind",o.Kind) ?? "stats").Trim().ToLowerInvariant();
                    if (Array.IndexOf(new[] { "data", "stats", "filter", "fft", "lockin" }, o.Kind) < 0)
                        throw new ArgumentException("Unknown or removed analysis kind: " + o.Kind + ". Use data, stats, filter, fft, lockin.");
                    ApplyCoupling(a,o);
                    SessionInfo session = SessionIO.Load(Required(a,"input"),Cancel.Token);
                    AnalysisResult analysis = AnalysisEngine.Run(session,o,output,Cancel.Token);
                    result = new { ok=true, command=command, output=Path.GetFullPath(output), kind=analysis.Kind, summary=analysis.Summary, outputFiles=analysis.OutputFiles };
                }
                else if (command == "watch")
                {
                    Allowed(a,"device","rate","seconds","cycles","config","coupling","channels");
                    CaptureOptions options = new CaptureOptions { Mode="short", Format="bin", Device=Get(a,"device",""), Rate=Number(a,"rate",50000), Seconds=Number(a,"seconds",5), Coupling=Coupling(a,"dc"), EnabledChannels=Channels(a) };
                    if (options.Seconds <= 0) throw new ArgumentException("watch requires positive --seconds for each window.");
                    long limit = Integer(a,"cycles",0), completed = 0;
                    IList<AnalysisOptions> analyses = WatchConfigurations(a);
                    foreach (AnalysisOptions analysis in analyses) if (analysis != null) ApplyCoupling(a,analysis);
                    ContinuousFrame latest = null;
                    bool limitReached = false;
                    try
                    {
                        ContinuousCapture.Run(options,analyses,Cancel.Token,
                            delegate(CaptureProgress p) { Log(new { type="progress", samples=p.Samples, rate=p.Rate, bytes=p.Bytes, seconds=p.Elapsed, state=p.State }); },
                            delegate(ContinuousFrame frame) {
                                latest=frame; completed=frame.Cycle;
                                Log(new { type="cycle", window=WatchWindow(frame) });
                                if(limit>0 && completed>=limit) { limitReached=true; Cancel.Cancel(); }
                            });
                    }
                    catch(OperationCanceledException)
                    {
                        if(!limitReached && !Cancel.IsCancellationRequested) throw;
                    }
                    bool stopped = !limitReached;
                    Write(new { ok=!stopped, command=command, completedCycles=completed, requestedCycles=limit,
                        saveEnabled=false, cancelled=stopped, lastWindow=WatchWindow(latest), exitCode=stopped?130:0 });
                    return stopped ? 130 : 0;
                }
                else if (command == "export")
                {
                    Allowed(a,"input","format","out","start","end","config","coupling");
                    string output = Required(a,"out"), format = Get(a,"format","csv");
                    SessionInfo session = SessionIO.Load(Required(a,"input"),Cancel.Token);
                    using (ExperimentWorkspace workspace = new ExperimentWorkspace())
                    {
                        if (!session.ProcessingApplied)
                        {
                            AnalysisOptions processing = a.ContainsKey("config") ? Json.Deserialize<AnalysisOptions>(File.ReadAllText(a["config"])) : new AnalysisOptions { Kind="data" };
                            if (processing == null) throw new ArgumentException("Empty preprocessing config.");
                            ApplyCoupling(a,processing);
                            session=SignalProcessing.Prepare(session,processing,workspace.CreateOutputRoot("processed"),Cancel.Token);
                        }
                        else if (a.ContainsKey("config") || a.ContainsKey("coupling"))
                            throw new ArgumentException("This session is already processed. Export preserves its recorded processing; do not supply a second preprocessing config.");
                        SessionInfo exported = a.ContainsKey("start") || a.ContainsKey("end") ? SessionIO.ExportRange(session,format,output,Number(a,"start",0),Number(a,"end",0),Cancel.Token) : SessionIO.Export(session,format,output,Cancel.Token);
                        Write(new { ok=exported.State=="completed", command=command, session=exported, cancelled=exported.State=="cancelled" });
                        return exported.State=="cancelled" ? 130 : 0;
                    }
                }
                else throw new ArgumentException("Unknown command: "+command);
                Write(result); return 0;
            }
            catch (OperationCanceledException) { return Fail(130,"cancelled","Cancelled; completed recordings are preserved."); }
            catch (BusyException e) { return Fail(4,"device_busy",e.Message); }
            catch (DaqException e) { return Fail(3,"daq",e.Message); }
            catch (DllNotFoundException e) { return Fail(3,"driver_missing",e.Message); }
            catch (BadImageFormatException e) { return Fail(3,"driver_bitness",e.Message); }
            catch (ArgumentException e) { return Fail(2,"arguments",e.Message); }
            catch (UnauthorizedAccessException e) { return Fail(5,"access",e.Message); }
            catch (IOException e) { return Fail(5,"file",e.Message); }
            catch (Exception e) { return Fail(command=="analyze" ? 6 : 1,command=="analyze" ? "analysis" : "unexpected",e.Message); }
        }
        static Dictionary<string,string> Parse(string[] args)
        {
            Dictionary<string,string> a = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            for (int i=1;i<args.Length;i++)
            {
                string key=args[i]; if (!key.StartsWith("--")) throw new ArgumentException("Expected --option: "+key);
                key=key.Substring(2); if(a.ContainsKey(key)) throw new ArgumentException("Duplicate --"+key);
                if(key=="help") a[key]="true";
                else { if(i+1>=args.Length || args[i+1].StartsWith("--")) throw new ArgumentException("Missing value for --"+key); a[key]=args[++i]; }
            }
            return a;
        }
        static void Allowed(Dictionary<string,string>a, params string[] keys) { foreach(string k in a.Keys) if(Array.IndexOf(keys,k)<0) throw new ArgumentException("Unknown option --"+k); }
        static string Get(Dictionary<string,string>a,string key,string fallback) { string v; return a.TryGetValue(key,out v)?v:fallback; }
        static string Required(Dictionary<string,string>a,string key) { string v=Get(a,key,""); if(string.IsNullOrWhiteSpace(v)) throw new ArgumentException("Required --"+key); return v; }
        static double Number(Dictionary<string,string>a,string key,double fallback) { string v; double d; if(!a.TryGetValue(key,out v))return fallback; if(!double.TryParse(v,NumberStyles.Float,Inv,out d)||double.IsNaN(d)||double.IsInfinity(d))throw new ArgumentException("Invalid numeric --"+key); return d; }
        static string Coupling(Dictionary<string,string> a,string fallback) { string value=Get(a,"coupling",fallback??"dc").Trim().ToLowerInvariant();if(value!="dc"&&value!="ac")throw new ArgumentException("--coupling must be dc or ac.");return value; }
        static void ApplyCoupling(Dictionary<string,string> options, AnalysisOptions analysis)
        {
            analysis.Coupling = Coupling(options,analysis.Coupling);
            if (options.ContainsKey("coupling") && analysis.ChannelSettings != null)
                foreach (ChannelProcessingOptions channel in analysis.ChannelSettings)
                    if (channel != null) channel.Coupling = analysis.Coupling;
        }
        static bool[] Channels(Dictionary<string,string> options)
        {
            string value;
            if (!options.TryGetValue("channels", out value)) return new[] { true, true, true, true };
            if (String.IsNullOrWhiteSpace(value)) throw new ArgumentException("--channels requires at least one channel index (0..3).");
            bool[] selected = new bool[4];
            foreach (string item in value.Split(','))
            {
                int channel;
                if (!Int32.TryParse(item.Trim(), NumberStyles.None, Inv, out channel) || channel < 0 || channel > 3)
                    throw new ArgumentException("--channels must be a comma-separated list of indexes 0..3.");
                if (selected[channel]) throw new ArgumentException("Duplicate channel in --channels: " + channel.ToString(Inv));
                selected[channel] = true;
            }
            return SessionIO.NormalizeEnabledChannels(selected);
        }
        static long Integer(Dictionary<string,string>a,string key,long fallback) { string value; long number; if(!a.TryGetValue(key,out value))return fallback; if(!Int64.TryParse(value,NumberStyles.Integer,Inv,out number)||number<0)throw new ArgumentException("--"+key+" must be a non-negative integer.");return number; }
        static int CaptureFailureCode(Exception error)
        {
            if(error is OperationCanceledException)return 130;
            if(error is BusyException)return 4;
            if(error is DaqException||error is DllNotFoundException||error is BadImageFormatException)return 3;
            if(error is ArgumentException)return 2;
            if(error is IOException||error is UnauthorizedAccessException)return 5;
            return 1;
        }
        static IList<AnalysisOptions> WatchConfigurations(Dictionary<string,string> options)
        {
            string path;if(!options.TryGetValue("config",out path))return new List<AnalysisOptions>();
            string text=File.ReadAllText(path).Trim();
            if(text.StartsWith("[",StringComparison.Ordinal))
            {
                AnalysisOptions[] array=Json.Deserialize<AnalysisOptions[]>(text);
                if(array==null)throw new ArgumentException("Empty watch analysis config.");return array;
            }
            if(text.StartsWith("{",StringComparison.Ordinal))
            {
                AnalysisOptions item=Json.Deserialize<AnalysisOptions>(text);
                if(item==null)throw new ArgumentException("Empty watch analysis config.");return new List<AnalysisOptions>{item};
            }
            throw new ArgumentException("watch --config requires an analysis-options JSON object or array.");
        }
        static object WatchWindow(ContinuousFrame frame)
        {
            if(frame==null)return null;
            var summaries=new Dictionary<string,object>();
            if(frame.Results!=null)foreach(KeyValuePair<string,AnalysisResult> result in frame.Results)if(result.Value!=null)summaries[result.Key]=result.Value.Summary;
            return new { cycle=frame.Cycle, actualSampleRateHz=frame.Session.Rate, sampleCount=frame.Session.SampleCount,
                capturedSeconds=frame.CapturedSeconds, processingSeconds=frame.ProcessingSeconds, device=frame.Session.Device,
                enabledChannels=frame.Session.EnabledChannels, summaries=summaries };
        }
        static int Fail(int code,string kind,string message) { Write(new{ok=false,command=command,error=new{kind=kind,message=message},exitCode=code});return code; }
        static void Write(object o) { Console.Out.WriteLine(Json.Serialize(o)); }
        static void Log(object o) { Console.Error.WriteLine(Json.Serialize(o)); }
        static void Help()
        {
            Console.WriteLine("NI9239 CLI "+typeof(Cli).Assembly.GetName().Version.ToString(3)+" / Windows x64\n"+
            "devices\n"+
            "acquire --out DIR [--device NAME] [--rate 50000] [--seconds 5] [--format csv|bin] [--channels 0,1,2,3] [--config JSON] [--coupling dc|ac]\n"+
            "watch   [--device NAME] [--rate 50000] [--seconds 5] [--cycles N] [--config JSON] [--coupling dc|ac] [--channels 0,1,2,3]\n"+
            "analyze --input SESSION --out DIR --kind data|stats|filter|fft|lockin [--config JSON] [--coupling dc|ac]\n"+
            "export  --input SESSION --out DIR [--format csv|bin] [--start SECONDS] [--end SECONDS] [--config JSON] [--coupling dc|ac]\n"+
            "acquire saves one processed capture as CSV or binary; both formats support all analysis.\n"+
            "watch repeats acquire/process/clear windows; --cycles 0 or omitted runs until Ctrl+C. Saving/--out is disabled.\n"+
            "watch --config accepts one analysis-options object or an array; per-channel data analysis always runs (whole window by default).\n"+
            "data uses independent ChannelSettings: TimeEnabled, StatsEnabled, PsdEnabled, SpectrumMode (full|welch|points), TargetHz, Overlap, Enabled (filter), Coupling dc|ac, Filter, Cutoff, HighCutoff, NotchQ, FftSize, FrequencyMinimum and FrequencyMaximum.\n"+
            "VirtualChannels defines ordered f1, f2, ... expressions using acquired ai0..ai3, earlier functions, constants and + - * / parentheses. Virtual channels use indexes 4, 5, ... in analysis options.\n"+
            "--channels selects hardware inputs; omitted means all four. Disabled channels are not acquired or exported, and cannot be analyzed.\n"+
            "lockin accept MeasurementChannels with per-channel Enabled flags. All enabled analysis consumes the same common filtered input.\n"+
            "Acquisition output contains processed physical and virtual voltages only. Each channel's Coupling ac subtracts its complete capture/window mean before filtering; --coupling optionally overrides every channel. Reopening processed sessions never filters twice.\n"+
            "export preprocesses old measured sessions before saving; an already processed session is converted without applying filters again.\n"+
            "File-writing commands require explicit --out; no default experiment directory is used.\n"+
            "stdout: one final JSON object; stderr: JSON progress/cycle summaries. Ctrl+C stops safely and exits 130.\n"+
            "Exit: 0 success, 1 unexpected, 2 arguments, 3 DAQ, 4 busy, 5 file, 6 analysis, 130 cancelled.");
        }
    }
}
