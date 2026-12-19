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
            if(File.ReadLines(result.OutputFiles.First(x=>x.EndsWith("lockin.csv"))).Any(line=>line.Split(',').Length!=31))
                throw new Exception("CSV column count");
            var exported=File.ReadLines(result.OutputFiles.First(x=>x.EndsWith("lockin.csv"))).Skip(1).First().Split(',');
            if(row["rmsStandardUncertainty"]==null ? exported[29]!="" || exported[30]!="" :
                exported[29]!=AnalysisEngine.Number((double)row["rmsStandardUncertainty"]) ||
                exported[30]!=AnalysisEngine.Number((double)row["rmsRelativeUncertaintyPct"]))throw new Exception("uncertainty export");
            return row;
        }
        finally{Directory.Delete(dir,true);}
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
    static void Run(string[] args)
    {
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
            channel.StatsEnabled=channel.TimeEnabled=true;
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
        var loaded=SessionIO.Load(folder);
        Check(SessionIO.Read(loaded,token).Sum(b=>(long)b.Count)==source.SampleCount,"reopen BIN");
        try{ExperimentSave.Save(source,"csv",folder,null,null,outputs,null,token,null,p=>false);throw new Exception("overwrite");}catch(OperationCanceledException){}
        Check(!File.Exists(Path.Combine(folder,"waveform.csv")),"decline overwrite");
        ExperimentSave.Save(source,"csv",folder,null,null,outputs,null,token,null,p=>true);
        Check(SessionIO.Read(SessionIO.Load(folder),token).Sum(b=>(long)b.Count)==source.SampleCount,"reopen CSV");
        Console.WriteLine(root);
    }
}
