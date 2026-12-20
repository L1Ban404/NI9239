using System;
using System.Linq;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using Ni9239;

class Regression
{
    static void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
    static void Main(string[] args){try{Run(args);}catch(Exception e){Console.WriteLine(e.Message+" "+e.StackTrace);Environment.ExitCode=1;}}
    static Dictionary<string,object> Tone(string mode,double f,double offset,double span,double angle,
        int seconds,int rate,double noise=0,double amplitude=.01,int seed=42,bool dropout=false,bool neighbor=false,bool randomPhase=false,bool lost=false,double width=.02,bool ppm=false,bool transient=false,bool colored=false,double segment=2,bool stable=false,double start=0,double end=0,double channelStart=0,double channelEnd=0)
    {
        string dir=Path.Combine(Path.GetTempPath(),"ni-tone-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var s=new SessionInfo{Directory=dir,Source="hardware",Device="synthetic-test-fixture",Rate=rate,RateRequested=rate,Format="bin",ProcessingApplied=true,
            EnabledChannels=new[]{true,mode=="external",false,false}};
        try
        {
            Random random=new Random(seed);
            using(var writer=new SessionWriter(s))
            {
                int length=rate*seconds; double filtered=0;
                for(int n=0;n<length;n+=2048)
                {
                    int size=Math.Min(2048,length-n);
                    var data=new double[size*4];
                    for(int i=0;i<size;i++)
                    {
                        double t=(n+i)/(double)rate,phi=2*Math.PI*t*(f+offset+span*.5*(t/seconds-1));
                        if(randomPhase)phi+=new Random(100+(int)(t/2)).NextDouble()*Math.PI*2;
                        else if(mode=="power" && !stable)phi+=Math.PI*((int)(t/2)%2);
                        double e=noise*(random.NextDouble()-.5);
                        filtered=.92*filtered+e;
                        data[4*i]=.23+(transient && t>=seconds*.5?0:amplitude)*Math.Cos(phi+angle)+(colored?filtered:e);
                        if(neighbor)data[4*i]+=.009*Math.Cos(2*Math.PI*(f+.016)*t);
                        data[4*i+1]=lost||dropout && t>=10 && t<20?0:Math.Cos(phi);
                    }
                    writer.Write(new SampleBlock{Data=data,Stride=4,Count=size,Rate=rate,StartIndex=n});
                }
            }
            var options=new MeasurementChannelOptions{Enabled=true,StartSeconds=channelStart,EndSeconds=channelEnd,Frequency=f,Method=mode,ReferenceMode=mode=="external"?"external":"internal",
                SearchHz=width,SearchPpm=width,SearchUnit=ppm?"ppm":"Hz",SegmentSeconds=mode=="power"?segment:0,Diagnose=true};
            var result=AnalysisEngine.Run(s,new AnalysisOptions{Kind="lockin",StartSeconds=start,EndSeconds=end,MeasurementChannels=new[]{options}},
                Path.Combine(dir,"out"),CancellationToken.None);
            var row=(Dictionary<string,object>)((List<object>)((Dictionary<string,object>)result.Summary)["channels"])[0];
            if(row.ContainsKey("error"))throw new Exception(row["error"].ToString());
            if(result.Series.Count!=4)throw new Exception("series");
            if(!File.ReadLines(result.OutputFiles.First(x=>x.EndsWith("lockin.csv"))).Skip(1).First().StartsWith("summary,"))throw new Exception("summary row");
            if(File.ReadLines(result.OutputFiles.First(x=>x.EndsWith("lockin.csv"))).Any(line=>line.Split(',').Length!=33))
                throw new Exception("CSV column count");
            var exported=File.ReadLines(result.OutputFiles.First(x=>x.EndsWith("lockin.csv"))).Skip(1).First().Split(',');
            if(row["rmsStandardUncertainty"]==null ? exported[29]!="" || exported[30]!="" :
                exported[29]!=AnalysisEngine.Number((double)row["rmsStandardUncertainty"]) ||
                exported[30]!=AnalysisEngine.Number((double)row["rmsRelativeUncertaintyPct"]))throw new Exception("uncertainty export");
            if(row["peak"]!=null && (exported[31]!=AnalysisEngine.Number((double)row["peak"]) ||
                Math.Abs(result.Series[0].Y.Last()-(double)row["peak"])>1e-9))
                throw new Exception("Peak plot or CSV scale");
            return row;
        }
        finally{Directory.Delete(dir,true);}
    }
    static AnalysisEngine.CycleStatistics Cycle(double[] x,double rate)
    {
        var stats=new AnalysisEngine.CycleStatistics(x.Length,x.Min(),x.Max());
        for(int i=0;i<x.Length;i++)stats.Observe(i,x[i]);
        stats.SelectWindow(rate,CancellationToken.None);
        if(stats.Cycles>0)for(int i=0;i<x.Length;i++)stats.Accumulate(i,x[i]);
        return stats;
    }

    static void TestCycleExport()
    {
        string root=Path.Combine(Path.GetTempPath(),"ni-cycles-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var session=new SessionInfo{Directory=root,Source="hardware",Device="synthetic-test-fixture",
                Rate=50000,RateRequested=50000,Format="bin",ProcessingApplied=true,
                EnabledChannels=new[]{true,true,false,false}};
            // 50 ms record inside a longer file, with a constant second channel.
            using(var writer=new SessionWriter(session))
            {
                for(int start=0;start<3000;start+=1000)
                {
                    double[] data=new double[4000];
                    for(int i=0;i<1000;i++)
                    {
                        int k=start+i;
                        data[4*i]=k<250 || k>=2750 ? 1000 : 1.25+2*Math.Sin(2*Math.PI*53.27*k/session.Rate);
                        data[4*i+1]=0.5;
                    }
                    writer.Write(new SampleBlock{Stride=4,Data=data,StartIndex=start,Count=1000,Rate=session.Rate});
                }
            }
            var channel=new ChannelProcessingOptions{Channel=0,StatsEnabled=true};
            var options=new AnalysisOptions{Kind="data",StartSeconds=.005,EndSeconds=.055,
                ChannelSettings=new[]{channel,new ChannelProcessingOptions{Channel=1,StatsEnabled=true}}};
            foreach(bool psd in new[]{false,true})
            {
                channel.PsdEnabled=psd;
                string folder=Path.Combine(root,psd?"both":"stats");
                var result=AnalysisEngine.Run(session,options,folder,CancellationToken.None);
                var rows=(List<object>)((Dictionary<string,object>)result.Summary)["channels"];
                var row=(Dictionary<string,object>)rows[0];
                var dc=(Dictionary<string,object>)rows[1];
                string[] lines=File.ReadAllLines(Path.Combine(folder,"statistics.csv"));
                var header=lines[0].Split(',');
                var values=lines[1].Split(',');
                string[] constant=lines[2].Split(',');
                Check((string)dc["statisticsScope"]=="interval" && (string)row["statisticsScope"]=="cycle" &&
                    (double)dc["intervalMean"]==.5 && (double)dc["intervalRms"]==.5 && (double)dc["intervalAcRms"]==0 &&
                    constant[Array.IndexOf(header,"statistics_scope")]=="interval" &&
                    constant[Array.IndexOf(header,"interval_rms")]==AnalysisEngine.Number(.5) &&
                    constant[Array.IndexOf(header,"interval_ac_equivalent_peak")]==AnalysisEngine.Number(0) &&
                    constant.Length==header.Length,"cycle and interval columns remain independent "+psd);
                Check((long)row["cycleCount"]==2 && Math.Abs((double)row["frequencyHz"]-53.27)<1e-4 &&
                    Math.Abs((double)row["meanV"]-1.25)<1e-5 &&
                    (psd ? Math.Abs((double)row["peakFrequencyHz"]-60)<1e-5 : row["peakFrequencyHz"]==null) &&
                    values[Array.IndexOf(header,"frequency_Hz")]==AnalysisEngine.Number((double)row["frequencyHz"]) &&
                    values[Array.IndexOf(header,"cycle_rms")]==AnalysisEngine.Number((double)row["rmsV"]) &&
                    Math.Abs((double)row["acEquivalentPeak"]-2.0)<1e-5 &&
                    values[Array.IndexOf(header,"cycle_ac_equivalent_peak")]==AnalysisEngine.Number((double)row["acEquivalentPeak"]) &&
                    dc["acEquivalentPeak"]==null && lines[2].Split(',')[Array.IndexOf(header,"cycle_ac_equivalent_peak")]=="" &&
                    dc["frequencyHz"]==null && dc["rmsV"]==null && lines[2].Split(',')[Array.IndexOf(header,"cycle_rms")]=="" &&
                    File.Exists(Path.Combine(folder,"spectrum.csv"))==psd,"range, CSV, DC, PSD independence "+psd);
            }
        }
        finally{Directory.Delete(root,true);}
    }

    static void TestCycles()
    {
        const int fs=50000,n=2500;
        const double hz=53.27;
        double worst=0;
        foreach(int length in new[]{4095,4096,4097,8191,8192,8193,12287,12288,12289})
            for(int phase=0;phase<8;phase++)
            {
                var test=Cycle(Enumerable.Range(0,length).Select(i=>Math.Sin(2*Math.PI*hz*i/fs+.25+phase*Math.PI/4)
                    +.05*Math.Sin(2*Math.PI*(fs/3.0-50)*i/fs)).ToArray(),fs);
                worst=Math.Max(worst,Math.Abs(test.Frequency-hz));
            }
        Check(worst<.01,"interference sweep, 72 trials, worst Hz error "+worst);
        foreach(int index in new[]{500,1350,2000})
        {
            double[] signal=Enumerable.Range(0,n).Select(i=>Math.Sin(2*Math.PI*hz*i/fs+.25)).ToArray();
            signal[index]=3;
            var spike=Cycle(signal,fs);
            Check(Math.Abs(spike.Frequency-hz)<.001 && spike.Max==3,"isolated transient retained, sample "+index);
        }
        Check(Cycle(Enumerable.Range(0,5000).Select(i=>i*.0001).ToArray(),fs).Cycles==0,"no frequency for ramp");
        var setting=new ChannelProcessingOptions{SpectrumMode="points",FftSize=256,Overlap=.2,FrequencyMaximum=200};
        var manual=new Spectrum(2048,8192,setting,1);
        setting.AutoFft=setting.AutoOverlap=true;
        var auto=new Spectrum(2048,8192,setting,1);
        var details=new Dictionary<string,object>();auto.Describe(details);
        Check(manual.Size==256 && auto.Size>256 && auto.Size<=8192 && (double)details["overlapFraction"]==.5 &&
            setting.FftSize==256 && setting.Overlap==.2,"automatic FFT preserves manual and legacy settings");
        setting.SpectrumMode="welch";setting.AutoSpacing=true;
        setting.FrequencyMinimum=49.95;setting.FrequencyMaximum=50.05;
        var narrow=new Spectrum(2048,20480,setting,1);
        details.Clear();narrow.Describe(details);
        Check((double)details["resolutionHz"]<=.101,"narrow band spacing respects target band");
        setting.FrequencyMinimum=1;setting.FrequencyMaximum=200;
        foreach(int samples in new[]{64,512,8192})
        {
            var welch=new Spectrum(2048,samples,setting,1);
            for(int i=0;i<samples;i++)welch.Add(Math.Sin(2*Math.PI*48*i/2048),CancellationToken.None);
            var result=welch.Finish();
            int peak=Array.IndexOf(result.Pxx,result.Pxx.Max());
            Check(welch.Size<=samples && result.Segments>0 && Math.Abs(result.Frequency[peak]-48)<=2048.0/welch.Size,"auto Welch "+samples);
        }
        double df=0,dm=0,dr=0,da=0,noisy=0;
        for(int k=0;k<32;k++)
        {
            double phase=k*Math.PI/16;
            double[] x=Enumerable.Range(0,n).Select(i=>1.25+2*Math.Sin(2*Math.PI*hz*i/fs+phase)).ToArray();
            var stats=Cycle(x,fs);
            if(stats.Cycles!=2 || stats.Method!="sine_fit")throw new Exception("phase "+k+" "+stats.Reason+" "+stats.Cycles+" "+stats.Frequency+" "+stats.Method);
            df=Math.Max(df,Math.Abs(stats.Frequency-hz));
            dm=Math.Max(dm,Math.Abs(stats.Mean-1.25));
            dr=Math.Max(dr,Math.Abs(stats.Rms-Math.Sqrt(1.25*1.25+2)));
            da=Math.Max(da,Math.Abs(stats.AcEquivalentPeak-2.0));
            var random=new Random(k);
            var trial=Cycle(x.Select(v=>v+0.04*(random.NextDouble()-0.5)).ToArray(),fs);
            if(trial.Cycles!=2)throw new Exception("noisy "+trial.Reason);
            noisy=Math.Max(noisy,Math.Abs(trial.Frequency-hz));
        }
        Check(df<1e-4 && dm<1e-5 && dr<1e-5 && da<2e-5,
            "50 ms / 53.27 Hz, 32 phases, max errors Hz="+df+" mean="+dm+" RMS="+dr+" AC equivalent peak="+da);
        Check(noisy<0.02,"uniform noise +/-0.02 max Hz error "+noisy);
        var pair=new Spectrum(2048,16384,setting,1);
        for(int i=0;i<16384;i++)pair.Add(Math.Sin(2*Math.PI*48*i/2048)+.5*Math.Sin(2*Math.PI*56*i/2048),CancellationToken.None);
        var peaks=pair.Finish();
        int i48=Array.IndexOf(peaks.Frequency,48.0),i56=Array.IndexOf(peaks.Frequency,56.0);
        Check(peaks.Segments>=6 && i48>0 && i56>0 && Math.Abs(peaks.Pxx[i48]/peaks.Pxx[i56]-4)<.001,
            "automatic Welch resolves 48 and 56 Hz in 8 seconds");
        var square=Cycle(Enumerable.Range(0,365).Select(i=>i%100<25?4.0:0.0).ToArray(),1000);
        Check(square.Cycles==3 && Math.Abs(square.Frequency-10)<1e-10 && Math.Abs(square.Mean-1)<1e-10 &&
            Math.Abs(square.Rms-2)<1e-10 && Math.Abs(square.AcEquivalentPeak-Math.Sqrt(6))<1e-10 && Math.Abs(square.Deviation-Math.Sqrt(3))<1e-10,"25% duty square, complete periods only");
        var triangle=Cycle(Enumerable.Range(0,10500).Select(i=>Math.Abs((i%100)/50.0-1)).ToArray(),1000);
        Check(triangle.Cycles==105 && Math.Abs(triangle.Frequency-10)<1e-9,"long triangle, regression");
        var one=Cycle(Enumerable.Range(0,1000).Select(i=>Math.Cos(2*Math.PI*i/1000+0.2)).ToArray(),1000);
        Check(one.Cycles==1 && Math.Abs(one.Frequency-1)<1e-6,"one complete sine period without repeated edges");
        var partial=Cycle(Enumerable.Range(0,950).Select(i=>Math.Cos(2*Math.PI*i/1000+0.2)).ToArray(),1000);
        Check(partial.Cycles==0 && Cycle(new double[512],fs).Cycles==0,"no cycle for partial sine or DC");
        var noise=new Random(9);
        Check(Cycle(Enumerable.Range(0,n).Select(i=>noise.NextDouble()).ToArray(),fs).Cycles==0,"reject aperiodic noise");
    }

    static void Tones()
    {
        foreach(double f in new double[]{1,10,50,100,13.123456789})
        {
            var r=Tone("fixed",f,0,0,1.2,30,1024);
            Check(Math.Abs((double)r["rms"]*Math.Sqrt(2)-.01)<1e-11,"fixed "+f);
        }
        foreach(double angle in new[]{0,Math.PI/2,Math.PI})
        {
            var r=Tone("external",10,.003,.006,angle,30,1024);
            Check(Math.Abs((double)r["peak"]-.01)<1e-7 && Math.Abs(Math.Cos((double)r["phaseDegrees"]*Math.PI/180-angle)-1)<1e-6,"reference "+angle);
        }
        var fast=Tone("external",1000,0,0,.1,1,50000);
        Check(Math.Abs((double)fast["peak"]-.01)<1e-7 && (double)fast["trackingSeconds"]<=.1,"automatic reference window at 1 kHz");
        var window=Tone("fixed",10,0,0,0,12,512,start:2,end:7,channelStart:3,channelEnd:9);
        Check(Convert.ToInt64(window["sampleCount"])==4*512,"tone uses common and channel interval intersection");
        var tail=Tone("fixed",10,0,0,0,12,512,start:8);
        Check(Convert.ToInt64(tail["sampleCount"])==4*512,"zero end selects remaining samples");
        var lost=Tone("external",10,0,0,0,30,1024,lost:true);
        Check(lost["rms"]==null && (double)lost["effectiveSeconds"]==0,"reference lost");
        var multi=Tone("search",50,0,0,0,300,512,neighbor:true);
        Check(multi["warning"].ToString().Contains("多个候选峰"),"neighbor warning");
        var varying=Tone("power",10,0,0,0,30,512,randomPhase:true);
        Check(Math.Abs((double)varying["peak"]-.01)<1e-8,"random phase per segment");
        var gap=Tone("external",10,0,0,0,30,1024,dropout:true);
        Check((int)gap["lostWindows"]>0 && (double)gap["effectiveSeconds"]<21,"reference gap");
        var power=Tone("power",10,0,0,0,30,1024);
        Check(Math.Abs((double)power["peak"]-.01)<1e-8 && power["phaseDegrees"]==null,"phase reversals");
        // Nonuniform last centre, as in a partially filled reference group.
        double[] centers=Enumerable.Range(0,1025).Select(i=>(i-512.0)/50000).ToArray();
        centers[1024]-=.3/50000;
        var fit=ReferenceEstimator.Fit(centers,centers.Select(t=>.7+.03*Math.Cos(2*Math.PI*97.123*t+.43)).ToArray(),97.123);
        Check(Math.Abs(fit.Peak-.03)<1e-11 && fit.Residual<1e-20,"nonuniform reference tail");
        var defaults=new MeasurementChannelOptions();
        Check(!defaults.Enabled && defaults.Method=="search" && defaults.SearchHz==.01,"default search, disabled");
        var json=new System.Web.Script.Serialization.JavaScriptSerializer();
        var legacy=json.Deserialize<MeasurementChannelOptions>(@"{""Method"":""linear"",""DriftHz"":0.02,""SearchHz"":0.04}");
        Check(legacy.Method=="search" && legacy.SearchHz==.04 && !json.Serialize(legacy).Contains("DriftHz"),"retired mode migration");
        Check(json.Deserialize<MeasurementChannelOptions>(@"{""Method"":""fixed""}").Method=="fixed","explicit fixed preserved");
        var found=Tone("search",10,.003417,0,.4,300,512);
        Check(Math.Abs((double)found["peak"]-.01)<1e-6 && Math.Abs((double)found["fitHz"]-10.003417)<1e-5,"offset search");
        var relative=Tone("search",10,.003417,0,.4,300,512,width:2000,ppm:true);
        Check((double)relative["fitHz"]==(double)found["fitHz"] && (double)relative["halfWidthHz"]==.02 &&
            (double)relative["phaseCoherence"]>.999 && (string)relative["crossValidation"]=="通过","ppm and Hz identical");
        var scaled=Tone("search",50,.003417,0,.4,30,512,width:100,ppm:true);
        Check((double)scaled["halfWidthHz"]==.005 && Math.Abs((double)scaled["offsetPpm"]-68.34)<2,"ppm follows target");
        var burst=Tone("search",10,.002,0,1,60,512,transient:true);
        Check((string)burst["crossValidation"]!="通过" && !(burst["quality"].ToString().StartsWith("检出")),"first half transient veto");
        var shortRecord=Tone("search",1,0,0,0,3,512);
        Check(shortRecord["phaseCoherence"]==null && (string)shortRecord["quality"]=="证据不足","short record");
        Check(lost["rmsStandardUncertainty"]==null && shortRecord["rmsStandardUncertainty"]==null,"unavailable uncertainty");
        var noisy=Tone("fixed",10,0,0,.1,60,512,.1);
        double u=(double)noisy["rmsStandardUncertainty"];
        Check(u>0 && u>=(double)noisy["errorRms"] && Math.Abs((double)noisy["rmsRelativeUncertaintyPct"]-100*u/(double)noisy["rms"])<1e-9,"relative standard uncertainty");
        Check((double)burst["rmsStandardUncertainty"]>0.0003,"between-segment fluctuation");
        Check((double)Tone("fixed",10,0,0,.1,300,512,.1)["rmsStandardUncertainty"]<u,"longer integration lowers white noise uncertainty");
        var jump=Tone("power",10,.061,0,.5,64,512,randomPhase:true,width:.2,segment:0);
        Check(Math.Abs((double)jump["fitHz"]-10.061)<.001 && (double)jump["segmentSeconds"]==2 &&
            (string)jump["crossValidation"]=="通过" && Math.Abs((double)jump["peak"]-.01)<.00001,"adaptive phase jumps");
        var ppmPower=Tone("power",10,.061,0,.5,64,512,randomPhase:true,width:20000,ppm:true,segment:0);
        Check(jump["fitHz"].Equals(ppmPower["fitHz"]) && jump["peak"].Equals(ppmPower["peak"]),"power ppm and Hz");
        var steady=Tone("power",10,.061,0,.5,64,512,.03,width:.2,segment:0,stable:true);
        Check((double)steady["segmentSeconds"]>2 && Math.Abs((double)steady["fitHz"]-10.061)<.005,"stable prefers long segments "+steady["segmentSeconds"]+" "+steady["fitHz"]);
        var drift=Tone("power",10,0,.15,.1,128,512,width:.25,segment:0,stable:true);
        Check((double)drift["segmentSeconds"]<16 && (double)drift["peak"]>.009,"adaptive drift");
        var partial=Tone("power",10,.04,0,.3,64,512,.05,width:.2,segment:0,transient:true);
        Check((string)partial["crossValidation"]!="通过" && !(partial["quality"].ToString().StartsWith("检出")),"power transient veto");
        var tiny=Tone("power",1,0,0,0,3,512,segment:0);
        Check((string)tiny["quality"]=="证据不足" && tiny["trainingHz"]==null,"power insufficient segments");
        int falsePeaks=0,weakHits=0,review=0;
        double psd=0;
        int runs=Environment.GetEnvironmentVariable("NI_LONG_TEST")=="1"?100:10;
        for(int seed=0;seed<runs;seed++)
        {
            var wide=Tone("search",10,0,0,0,30,512,.1,0,seed,width:1);
            var colored=Tone("search",10,0,0,0,30,512,.1,0,seed,width:1,colored:true);
            var weak=Tone("search",10,.012,0,.3,30,512,.1,.003,seed,width:1);
            if(wide["quality"].ToString().StartsWith("检出"))falsePeaks++;
            if(colored["quality"].ToString().StartsWith("检出"))falsePeaks++;
            if(weak["quality"].ToString().StartsWith("检出"))weakHits++;
            else
            {
                if(weak["quality"].ToString()=="需复核")review++;
                if(weak["rms"]==null || weak["fitHz"]==null)throw new Exception("candidate discarded");
            }
            psd+=(double)wide["localNoisePsd"]/runs;
        }
        Check(falsePeaks<=runs/50 && weakHits>=runs*.65 && psd>1.8e-6 && psd<5e-6,
            "wide search blank detections "+falsePeaks+"/"+(2*runs)+" weak hits "+weakHits+"/"+runs+" review "+review+" mean local PSD "+psd);
        int alarms=0,hits=0,estimates=0;
        double meanPeak=0,floor=0;
        for(int seed=0;seed<runs;seed++)
        {
            foreach(bool color in new[]{false,true})
            {
                var empty=Tone("power",10,0,0,0,64,512,.1,0,seed,width:1,colored:color,segment:0);
                if(empty["quality"].ToString().StartsWith("检出")){alarms++;Console.WriteLine("Alarm "+seed+" colored="+color+" segment="+empty["segmentSeconds"]);}
                if(!color)floor+=(double)empty["localNoisePsd"]/runs;
            }
            var signal=Tone("power",10,.061,0,.3,64,512,.1,.005,seed,width:.2,randomPhase:true,segment:0);
            if(signal["quality"].ToString().StartsWith("检出"))hits++;
            if(signal["peak"]!=null){meanPeak+=(double)signal["peak"];estimates++;}
        }
        Check(alarms<=runs*.02 && hits>=runs*.7 && estimates>=runs*.9 && Math.Abs(meanPeak/estimates-.005)<.0005 &&
            Math.Abs(floor-.01/6/512)<.000001,"adaptive power false "+alarms+"/"+(2*runs)+" hits "+hits+"/"+runs+
            " mean peak "+meanPeak/estimates+" estimates "+estimates+" PSD "+floor);
        foreach(string mode in new[]{"fixed","search","power"})
        {
            int fp=0,det=0,negative=0;double avg=0;
            for(int j=0;j<24;j++)
            {
                var blank=Tone(mode,10,0,0,0,30,512,.1,0,j);
                if(blank["quality"].ToString().StartsWith("检出"))fp++;
                if((double)blank["netPower"]<0){negative++;if(mode=="power" && blank["rms"]!=null)throw new Exception("negative net");}
                var weak=Tone(mode,10,0,0,1,30,512,.1,.01,j);
                if(weak["quality"].ToString().StartsWith("检出"))det++;
                avg+=Convert.ToDouble(weak["peak"])/24;
            }
            Check(fp<=2 && det>=18 && Math.Abs(avg-.01)<.001 && (mode!="power"||negative>0),
                mode+" weak: detected "+det+"/24, false "+fp+"/24, mean peak "+avg);
        }
        if(Environment.GetEnvironmentVariable("NI_LONG_TEST")=="1")
        {
            var longPower=Tone("power",10,.003417,0,.4,1800,50000,segment:0,stable:true);
            Check(Math.Abs((double)longPower["peak"]-.01)<1e-6 && Math.Abs((double)longPower["fitHz"]-10.003417)<1e-5,"90M adaptive power");
            var timer=System.Diagnostics.Stopwatch.StartNew();
            var r=Tone("search",10,.003417,0,.4,1800,50000);
            Check(Math.Abs((double)r["peak"]-.01)<1e-6,"90M samples "+timer.Elapsed+" peak working set "+System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64);
        }
    }
    static void TestIndependentWindows()
    {
        var rng=new Random(9239);
        foreach(double hz in new[]{.5,49.73,1000,17000})
        {
            int pass=0;
            var plan=CalibrationRun.Plan("sim",3,hz,1.5);
            var run=new CalibrationRun();
            Func<CaptureOptions,CancellationToken,SessionInfo> acquire=(options,token)=>{
                pass++;
                var sample=new SessionInfo{Directory=options.OutputDirectory,Source="hardware",Device="sim",
                    Rate=options.Rate,RateRequested=options.Rate,State="completed",Format="bin",
                    EnabledChannels=options.EnabledChannels};
                int n=(int)Math.Ceiling(options.Seconds*options.Rate);
                var block=new SampleBlock{Count=n,Stride=4,Data=new double[4*n],Rate=options.Rate};
                double phase=rng.NextDouble()*2*Math.PI;
                for(int i=0;i<n;i++)
                    block.Data[4*i+3]=.35+1.47*Math.Sin(phase+2*Math.PI*hz*1.00005*i/options.Rate)+.0008*(rng.NextDouble()-.5);
                using(var writer=new SessionWriter(sample))writer.Write(block);
                return sample;
            };
            var fit=run.Run(plan,3,hz,1.5,CancellationToken.None,acquire,(i,m,l)=>{});
            Check(pass>=4 && Math.Abs(fit.RateFactor*1.00005-1)<.00001 &&
                Math.Abs(fit.Gain*1.47/1.5-1)<.0001 && !Directory.Exists(plan.OutputDirectory),
                "ai3 independent noisy windows with DC bias, "+hz+" Hz, "+pass+" batches");
        }
    }

    static void TestSineCalibration()
    {
        string dir=Path.Combine(Path.GetTempPath(),"ni-reference-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var token=CancellationToken.None;
            var raw=new SessionInfo{Directory=dir,Source="hardware",Device="fixture",Serial="A10000FE",Format="bin",Rate=5000,RateRequested=5000};
            var x=new double[50000];
            for(int i=0;i<x.Length/4;i++)
            {
                x[i*4]=.1+.98*Math.Cos(2*Math.PI*100.02*i/5000+.12);
                x[i*4+1]=.25;
                x[i*4+2]=10;
                x[i*4+3]=i%100<50?1:-1;
            }
            using(var writer=new SessionWriter(raw))
                writer.Write(new SampleBlock{Stride=4,Data=x,Count=x.Length/4,Rate=5000});
            var r=AnalysisEngine.CalibrateSine(raw,0,.03,2.23,100,1,raw.Rate,token);
            Check(Math.Abs(r.MeasuredHz-100.02)<1e-6 && Math.Abs(r.MeasuredPeakV-.98)<1e-8,
                "sine calibration ignores bias, measured "+r.MeasuredHz+" Hz, "+r.MeasuredPeakV+" V");
            var cal=new CalibrationProfile().With(0,r);
            Check(cal.With(0,null)==null && cal.With(1,r).Inputs[0]==r,"clear and independent channel gain");
            foreach(int c in new[]{0,1,2,3})
            {
                try{AnalysisEngine.CalibrateSine(raw,c,0,0,50,1,5000,token);throw new Exception("invalid reference accepted");}
                catch(ArgumentException){}
            }
            Check(true,"reject wrong frequency, DC, clipping and square wave");
            var plan=CalibrationRun.Plan("fixture",0,100,1);
            Check(plan.EnabledChannels.SequenceEqual(new[]{true,false,false,false}) &&
                CalibrationRun.Plan("fixture",3,.1,1).Seconds==80,"dedicated acquisition mask and low frequency duration");
            raw.State="completed";
            int captures=0,losses=0;
            var run=new CalibrationRun();
            var verified=run.Run(plan,0,100,1,token,(o,t)=>{captures++;return raw;},(i,state,series)=>{
                if(series==null)return;
                if(series.Length<10 || series.First()<=series.Last() || series.Last()>1e-8)throw new Exception("bad loss");
                losses++;
            });
            Check(captures==4 && losses==4 && Math.Abs(verified.Gain-1/.98)<1e-8,"three separate estimates and validation, actual loss");
            var bad=new SineReference{KnownHz=100,MeasuredHz=100.02,KnownPeakV=1,MeasuredPeakV=1,FitFraction=.99999,Samples=1000};
            run=new CalibrationRun();
            for(int i=0;i<3;i++)run.Accept(r,5000);
            Check(run.Verifying && run.Accept(bad,5000)==null && run.Count==0,"fresh validation rejects a shifted amplitude");
            for(int i=0;i<12;i++)run.Accept(i%2==0?r:bad,5000);
            Check(!run.Verifying,"alternating gain never stable");
            using(var cancel=new CancellationTokenSource())
            {
                try{run.Run(plan,0,100,1,cancel.Token,(o,t)=>{cancel.Cancel();return raw;},(i,m,l)=>{});throw new Exception("cancel");}
                catch(OperationCanceledException){}
                Check(!Directory.Exists(plan.OutputDirectory),"cancel cleans isolated workspace");
            }
            raw.State="cancelled";
            try{run.Run(plan,0,100,1,token,(o,t)=>raw,(i,m,l)=>{});throw new Exception("partial");}
            catch(InvalidDataException){}
            raw.State="completed";
            raw.Device="other";raw.Serial="different";
            var options=new AnalysisOptions{Kind="data",Calibration=cal,
                VirtualChannels=new[]{new VirtualChannelDefinition{Name="f1",Enabled=true,Expression="ai0 + ai1"}},
                ChannelSettings=new[]{new ChannelProcessingOptions{Channel=0,StatsEnabled=true}}};
            string template=Path.Combine(dir,"template");
            ExperimentSave.Save(null,"csv",template,new Dictionary<string,AnalysisOptions>{{"data",options},{"lockin",options}},null,null,null,token,null);
            Check(!File.ReadAllText(Path.Combine(template,"config.json")).Contains("KnownPeakV") && options.Calibration==cal,
                "standalone settings omit calibration without clearing active coefficients");
            var processed=SignalProcessing.Prepare(raw,options,Path.Combine(dir,"prepared"),token);
            var block=SessionIO.Read(processed,token).First();
            Check(Math.Abs(processed.Rate-5000/1.0002)<.00001 && Math.Abs(block.Data[0]-x[0]/.98)<1e-8 &&
                block.Data[1]==.25 && Math.Abs(block.Data[4]-block.Data[0]-.25)<1e-12 &&
                ChannelMetadata.Unit(processed,4)=="V" && ChannelMetadata.Unit(processed,0)=="V" &&
                ChannelMetadata.NormalizeUnit("1")=="1","common rate, isolated gain, virtual inputs and V defaults");
            var data=AnalysisEngine.Run(processed,options,Path.Combine(dir,"data"),token);
            var row=(Dictionary<string,object>)((List<object>)((Dictionary<string,object>)data.Summary)["channels"])[0];
            Check(Math.Abs((double)row["frequencyHz"]-100)<.0001 && Math.Abs((double)row["acEquivalentPeak"]-1)<.00002,
                "corrected "+row["frequencyHz"]+" Hz and "+row["acEquivalentPeak"]+" V");
            foreach(string format in new[]{"csv","bin"})
            {
                string folder=Path.Combine(dir,format);
                ExperimentSave.Save(raw,format,folder,new Dictionary<string,AnalysisOptions>{{"data",options}},null,null,null,token,null);
                Check(File.Exists(Path.Combine(folder,"waveform."+format)) &&
                    File.ReadAllText(Path.Combine(folder,"config.json")).Contains("KnownPeakV") &&
                    !File.Exists(Path.Combine(folder,"calibration.json")),"calibration stored alongside waveform "+format);
                var record=ExperimentSave.Open(folder,token);
                var saved=record.Raw;
                Check(!saved.ProcessingApplied && saved.Rate==raw.Rate && saved.ChannelNames.Length==4 &&
                    Math.Abs(SessionIO.Read(saved,token).First().Data[0]-x[0])<1e-13,"raw physical voltage retained "+format);
                var profile=record.Data.Calibration;
                profile.Validate();
                var reopened=SignalProcessing.Prepare(saved,record.Data,folder,token);
                Check(Math.Abs(profile.RateFactor-cal.RateFactor)<1e-12 && Math.Abs(reopened.Rate-processed.Rate)<1e-8 &&
                    Math.Abs(SessionIO.Read(reopened,token).First().Data[0]-block.Data[0])<1e-10,"calibration saved and applied once "+format);
            }
            File.Copy(Path.Combine(dir,"bin","config.json"),Path.Combine(dir,"csv","config.json"),true);
            try{ExperimentSave.Open(Path.Combine(dir,"csv"),token);throw new Exception("mixed records accepted");}
            catch(InvalidDataException){}
            SessionIO.Save(raw);
            try{ExperimentSave.Open(dir,token);throw new Exception("legacy accepted");}
            catch(InvalidDataException){}
            Check(true,"reject legacy and mismatched records");
        }
        finally{Directory.Delete(dir,true);}
    }
    static void TestDetail()
    {
        using(var workspace=new ExperimentWorkspace())
        {
            const int rate=50000,n=3000000;
            const long start=3000000000L;
            var token=CancellationToken.None;
            var session=new SessionInfo{Directory=workspace.CreateOutputRoot("signal"),Source="hardware",
                FirstSampleIndex=start,Rate=rate,RateRequested=rate,ProcessingApplied=true,Format="bin",
                SegmentBytes=4000064,EnabledChannels=new[]{true,false,false,true}};
            Func<int,double> sample=i=>i==1548921?9:i==1548922?-8:Math.Sin(2*Math.PI*50*i/rate);
            using(var writer=new SessionWriter(session))
                for(int pos=0;pos<n;pos+=4096)
                {
                    int take=Math.Min(4096,n-pos);
                    var b=new SampleBlock{Data=new double[4*take],Count=take,Rate=rate,StartIndex=start+pos};
                    for(int i=0;i<take;i++){b.Data[i*4]=.1;b.Data[i*4+3]=sample(i+pos);}
                    writer.Write(b);
                }
            var option=new AnalysisOptions{Interactive=true,Kind="data",ChannelSettings=new[]{
                new ChannelProcessingOptions{Channel=3,TimeEnabled=true}}};
            var result=AnalysisEngine.Run(session,option,workspace.CreateOutputRoot("detail"),token);
            var preview=result.Series.Single();
            var src=preview.Detail;
            double t=(start+1500000)/(double)rate;
            Check(preview.X.Length<=4096 && preview.X[0]==start/(double)rate && preview.X.Last()==(start+n-1)/(double)rate,
                "overview preserves first and last with 64-bit sample indices");
            foreach(int width in new[]{200,1100,1920,4096})
            {
                var view=src.Window(t-30,t+30,width,false,false,token);
                Check(view.X.Length<width*9 && view.Y.Max()==9 && view.Y.Min()==-8 &&
                    view.X.Zip(view.X.Skip(1),(a,b)=>a<b).All(v=>v) &&
                    view.Y.Select((v,i)=>v==sample((int)(Math.Round(view.X[i]*rate)-start))).All(v=>v),
                    "ordered M4 extrema including adjacent opposite spikes at "+width+" px");
            }
            var fine=src.Window(t-.01,t+.01,1500,false,false,token);
            Check(fine.Exact && fine.X.Count(x=>x>=t-.01 && x<t+.01)==1000 &&
                fine.X.Select((x,i)=>Math.Round(x*rate)==Math.Round(fine.X[0]*rate)+i &&
                    fine.Y[i]==sample((int)(Math.Round(x*rate)-start))).All(v=>v),
                "20 ms restores all 1000 samples across a segment boundary");
            double x0,y0;long index;
            Check(src.Nearest(t+17.1/rate,false,false,out x0,out y0,out index) &&
                index==start+1500017 && y0==sample(1500017),"pointer reads actual ai3 sample, not overview");
            option.StartSeconds=29.999;option.EndSeconds=30.002;
            var limited=AnalysisEngine.Run(session,option,workspace.CreateOutputRoot("selection"),token).Series.Single().Detail;
            var cut=limited.Window(t-1,t+1,1000,false,false,token);
            Check(cut.X.First()>=t-.001-1e-9 && cut.X.Last()<t+.002 &&
                !limited.Nearest(t+.01,false,false,out x0,out y0,out index),"detail clipped to analysis interval");
            try{src.Window(t,t+1,2000,false,false,new CancellationToken(true));throw new Exception("cancelled viewport accepted");}
            catch(OperationCanceledException){}
            TraceSource spectrum;
            using(var builder=new TraceBuilder(workspace.CreateOutputRoot("freq"),null,0,0,50000,5000000))
            {
                for(int k=0;k<=200000;k++)builder.AddPower(k*.01,k==132456?17:k*.002);
                spectrum=builder.Finish();
            }
            var bins=spectrum.Window(1324,1325,1400,false,true,token);
            Check(bins.Exact && bins.X.Count(v=>v>=1324 && v<1325)==100 && bins.Y[Array.IndexOf(bins.X,1324.56)]==17,
                "linear spectrum restores original bins and power");
            var log=spectrum.Window(-3,Math.Log10(2000),750,true,false,token);
            Check(log.X.First()==-2 && log.X.Last()==Math.Log10(2000) && log.X.Length<10000 &&
                log.X.Zip(log.X.Skip(1),(a,b)=>a<b).All(v=>v) &&
                spectrum.Nearest(Math.Log10(1324.561),true,false,out x0,out y0,out index) &&
                index==132456 && y0==10*Math.Log10(17),"log spectrum skips DC and probes original bins");
        }
    }
    static void Run(string[] args)
    {
        TestDetail();
        TestSineCalibration();
        TestIndependentWindows();
        TestCycles();
        TestCycleExport();
        Tones();
        var token=CancellationToken.None;
        var opt=new ChannelProcessingOptions{FrequencyMinimum=0,FrequencyMaximum=100};
        Check(!opt.HasAnalysis && !new MeasurementChannelOptions().Enabled,"default off");
        var psd=new BandSpectrum(50000,50000000,0,100);
        double df=psd.Step;
        Console.WriteLine("df="+df);
        Check(df>=.001 && df<.001001,"1000 s spacing");
        double w=2*Math.PI/50000;
        double[] pattern=Enumerable.Range(0,50000).Select(i=>Math.Sin(13*w*i)+.5*Math.Cos(17*w*i)+Math.Sin(6250*w*i+41*w*i)).ToArray();
        double peak=0,peakHz=0,total=0,alias=0;
        psd.Run(push=>{for(int n=0;n<1000;n++)foreach(double x in pattern)push(x);},
            (f,p)=>{if(p>peak){peak=p;peakHz=f;}total+=p*df;if(f==41)alias=p;},token);
        Check(peakHz==13,"dominant tone");
        Check(Math.Abs(total-.625)<.0005,"integrated power and alias rejection");
        Check(alias<peak*1e-9,"folding band");
        var day=new BandSpectrum(50000,4320000000L,1,100,512L<<20);
        Check(day.Tiles>1 && Math.Abs(day.Step-1.0/86400)<1e-16,"24 h planning beyond Int32");
        Check(new BandSpectrum(50000,4320000000L,999.99,1000.01,512L<<20).Bins==1729,"24 h zoom bins");
        foreach(int len in new[]{1001,4096,32767})
        {
            double[] input=Enumerable.Range(0,len).Select(i=>2.0+Math.Cos(2*Math.PI*319.23*i/len)+.3*Math.Sin(.99*i)+.1*Math.Cos(Math.PI*i)).ToArray();
            double avg=input.Average();
            foreach(int start in new[]{0,300,len/2-10})
            {
                int stop=start==0?Math.Min(len/2,270):Math.Min(len/2,start+40);
                var zoom=new BandSpectrum(len,len,start,stop,128*4096);
                int index=start;
                zoom.Run(push=>{foreach(double x in input)push(x);},(f,p)=>{
                    if(f!=index++)throw new Exception("missing bin "+f);
                    double a=0,b=0;
                    for(int i=0;i<len;i++){
                        double v=(input[i]-avg)*(.5-.5*Math.Cos(2*Math.PI*i/len)),phase=2*Math.PI*i*f/len;
                        a+=v*Math.Cos(phase);b-=v*Math.Sin(phase);
                    }
                    double expected=(a*a+b*b)*(f==0||f*2==len?1:2)/(.375*len*len);
                    if(Math.Abs(p-expected)>1e-7)throw new Exception("zoom "+len+" "+f+" "+p+" expected "+expected);
                },token);
                if(index!=stop+1)throw new Exception("missing tail");
            }
        }
        Check(true,"zoom vs direct DFT incl. DC, Nyquist, tile seams and odd sizes");
        // Two close tones on a high carrier, 10 million samples, 41 output bins.
        var narrow=new BandSpectrum(10000,10000000,3999.98,4000.02,512*1024);
        int hits=0;
        double[] carrier=Enumerable.Range(0,10000).Select(i=>Math.Cos(.8*Math.PI*i)).ToArray();
        narrow.Run(push=>{
            for(int i=0;i<10000000;i++)push(carrier[i%10000]+.5*Math.Sin(2*Math.PI*4000.005*i/10000));
        },(f,p)=>{
            if(f==4000 || f==4000.005){
                double reference=f==4000?1000.0/3:1000.0/12;
                if(Math.Abs(p/reference-1)>1e-5)throw new Exception("carrier PSD "+p);
                hits++;
            }
        },token);
        Check(hits==2 && narrow.Bins==41,"4000 Hz doublet, 0.005 Hz separation, 0.001 Hz grid");
        var rand=new Random(42);var noise=Enumerable.Range(0,1001).Select(i=>rand.NextDouble()-.5).ToArray();
        var welch=new StreamingWelch(1000,301,.5);
        foreach(double x in noise)welch.Add(x,token);
        var spectrum=welch.Finish();
        Check(spectrum.Segments==5,"Welch overlap");
        double[] win=Enumerable.Range(0,301).Select(i=>.5-.5*Math.Cos(2*Math.PI*i/301)).ToArray();
        for(int k=0;k<=150;k++)
        {
            double expected=0;
            for(int j=0;j<5;j++)
            {
                double mean=noise.Skip(j*150).Take(301).Average(),re=0,im=0;
                for(int i=0;i<301;i++){
                    double t=2*Math.PI*i*k/301,v=win[i]*(noise[j*150+i]-mean);
                    re+=v*Math.Cos(t);im-=v*Math.Sin(t);
                }
                expected+=(re*re+im*im)*(k==0?1:2)/(5000*win.Sum(v=>v*v));
            }
            if(Math.Abs(expected-spectrum.Pxx[k])>1e-11)throw new Exception("DFT "+k);
        }
        Check(true,"white noise vs independent DFT");
        if(args.Length==0)return;
        var source=SessionIO.Load(args[0]);
        string root=Path.Combine(Path.GetTempPath(),"ni-check-"+Guid.NewGuid().ToString("N"));
        foreach(string spectrumMode in new[]{"full","welch"})
        {
            var channel=new ChannelProcessingOptions{Channel=0,PsdEnabled=true,SpectrumMode=spectrumMode,TargetHz=2};
            var mixed=new AnalysisOptions{Kind="data",StartSeconds=.003,EndSeconds=1.913,ChannelSettings=new[]{channel}};
            var a=AnalysisEngine.Run(source,mixed,Path.Combine(root,spectrumMode+"-stream"),token);
            mixed.Interactive=true;channel.StatsEnabled=channel.TimeEnabled=true;
            var b=AnalysisEngine.Run(source,mixed,Path.Combine(root,spectrumMode+"-cache"),token);
            Check(File.ReadAllBytes(a.OutputFiles.First(f=>f.EndsWith("spectrum.csv"))).SequenceEqual(
                  File.ReadAllBytes(b.OutputFiles.First(f=>f.EndsWith("spectrum.csv")))),"cached spectrum vs streaming "+spectrumMode);
        }
        var settings=new AnalysisOptions{Kind="data",ChannelSettings=new[]{new ChannelProcessingOptions{Channel=0,StatsEnabled=true}}};
        var data=AnalysisEngine.Run(source,settings,Path.Combine(root,"stats"),token);
        Check(!data.OutputFiles.Any(f=>f.EndsWith("spectrum.csv"))&&data.Series.Count==0,"statistics only");
        settings.ChannelSettings[0].PsdEnabled=true;
        data=AnalysisEngine.Run(source,settings,Path.Combine(root,"analysis"),token);
        var lockin=AnalysisEngine.Run(source,new AnalysisOptions{Kind="lockin",MeasurementChannels=new[]{new MeasurementChannelOptions{Channel=0,Enabled=true},new MeasurementChannelOptions{Channel=1,Enabled=true,Method="search",Frequency=50},new MeasurementChannelOptions{Channel=2,Enabled=true,Frequency=0}}},Path.Combine(root,"lock"),token);
        var outputs=new Dictionary<string,AnalysisResult>{{"data",data},{"lockin",lockin}};
        string folder=Path.Combine(root,"save");
        ExperimentSave.Save(source,"bin",folder,null,null,outputs,null,token,null);
        Check(Directory.GetDirectories(folder).Length==0&&File.Exists(Path.Combine(folder,"lockin.csv")),"flat save");
        var rows=File.ReadAllLines(Path.Combine(folder,"lockin.csv"));
        Check(rows.Count(line=>line.Contains(",summary,"))==3 && rows.Any(line=>line.Contains("测量无效")) && rows.Any(line=>line.Contains(",segment,")),"combined channel and invalid export");
        var combined=File.ReadAllLines(Path.Combine(folder,"statistics.csv"));
        Check(combined.Length==4 && combined[0].Contains("tone_frequency_Hz,tone_phase_deg,tone_equivalent_peak") &&
            !combined[0].Contains("interval_ac_rms") && !combined[0].Contains("cycle_stddev") &&
            combined.All(line=>line.Split(',').Length==combined[0].Split(',').Length),"statistics and tone-only export");
        var loaded=SessionIO.Load(folder);
        Check(SessionIO.Read(loaded,token).Sum(b=>(long)b.Count)==source.SampleCount,"reopen BIN");
        try{ExperimentSave.Save(source,"csv",folder,null,null,outputs,null,token,null,p=>false);throw new Exception("overwrite");}catch(OperationCanceledException){}
        Check(!File.Exists(Path.Combine(folder,"waveform.csv")),"decline overwrite");
        ExperimentSave.Save(source,"csv",folder,null,null,outputs,null,token,null,p=>true);
        Check(SessionIO.Read(SessionIO.Load(folder),token).Sum(b=>(long)b.Count)==source.SampleCount,"reopen CSV");
        Console.WriteLine(root);
    }
}
