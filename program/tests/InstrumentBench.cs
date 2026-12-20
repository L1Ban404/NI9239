// Compile with program/src/*.cs, /main:InstrumentBench, the GUI references and /optimize+.
// Use the same harness, input sizes and machine on both revisions.
using System;
using System.Threading;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Reflection;
using System.Collections.Generic;
using System.Linq;
using Ni9239;

class InstrumentBench
{
    static string root;
    static SessionInfo Write(int n,double fs,Func<int,int,double> sample)
    {
        string dir=Path.Combine(root,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var s=new SessionInfo{Directory=dir,Rate=fs,RateRequested=fs,Source="hardware",Device="synthetic",ProcessingApplied=true,Format="bin"};
        using(var writer=new SessionWriter(s))
            for(int start=0;start<n;start+=8192)
            {
                int length=Math.Min(n-start,8192);
                var data=new double[4*length];
                for(int i=0;i<length;i++)for(int c=0;c<4;c++)data[4*i+c]=sample(i+start,c);
                writer.Write(new SampleBlock{Stride=4,Data=data,Count=length,StartIndex=start,Rate=fs});
            }
        return s;
    }
    static Dictionary<string,object> Run(SessionInfo s, AnalysisOptions options)
    {
        var r=AnalysisEngine.Run(s,options,Path.Combine(root,"output"),CancellationToken.None);
        return (Dictionary<string,object>)((List<object>)((Dictionary<string,object>)r.Summary)["channels"])[0];
    }
    static void Cycles()
    {
        foreach(int n in new[]{8192,8193,12288,12289,2500})
        {
            var c=new AnalysisEngine.CycleStatistics(n,-1.05,n==2500?3:1.05);
            for(int i=0;i<n;i++)
                c.Observe(i,n==2500 && i==1350?3:Math.Sin(2*Math.PI*53.27*i/50000+.25)
                    +(n==2500?0:.05*Math.Sin(2*Math.PI*(50000.0/3-50)*i/50000)));
            c.SelectWindow(50000,CancellationToken.None);
            Console.WriteLine("samples={0} Hz={1:F8} {2} {3}",n,c.Frequency,c.Method,c.Reason);
        }
    }
    static void Tone()
    {
        var opt=new MeasurementChannelOptions{Enabled=true,ReferenceMode="external",Method="external",Frequency=1000,ReferenceChannel=1};
        var options=new AnalysisOptions{Kind="lockin",MeasurementChannels=new[]{opt}};
        var r=Run(Write(20000,50000,(i,c)=>Math.Sin(2*Math.PI*i/50+.1*c)),options);
        Console.WriteLine("external 1000 Hz: "+(r.ContainsKey("error")?r["error"]:r["quality"]+" RMS="+r["rms"]));
        opt.ReferenceMode="internal";opt.Method="fixed";opt.Frequency=50;
        for(int group=0;group<3;group++)
        {
            int hits=0;double err=0;
            for(int seed=0;seed<100;seed++)
            {
                var rng=new Random(seed);
                var s=Write(4096,2048,delegate(int i,int ch){
                    if(ch>0)return 0;
                    double t=2*Math.PI*i/2048;
                    return (rng.NextDouble()-.5)*.36+(group>0?.02*Math.Sin(50*t+.3*seed):0)+(group==2?.08*Math.Sin(52.15*t):0);
                });
                var row=Run(s,options);
                if(row.ContainsKey("error"))throw new Exception(row["error"].ToString());
                if((string)row["quality"]=="检出（估计）")hits++;
                err+=Math.Abs(Convert.ToDouble(row["rms"])-(group==0?0:.02/Math.Sqrt(2)));
            }
            Console.WriteLine("group={0} detected={1}/100 MAE={2:G7}",group,hits,err/100);
        }
    }
    static void Speed()
    {
        foreach(int count in new[]{1,4})
        {
            foreach(int n in new[]{250000,4400000/count})
            {
                var s=Write(n,50000,(i,c)=>Math.Sin(i*2*Math.PI/1000+c));
                var o=new AnalysisOptions{Kind="data",ChannelSettings=Enumerable.Range(0,count)
                    .Select(c=>new ChannelProcessingOptions{Channel=c,StatsEnabled=true,TimeEnabled=true}).ToArray()};
                var samples=new List<double>();
                for(int rep=0;rep<6;rep++)
                {
                    var watch=Stopwatch.StartNew();var r=Run(s,o);watch.Stop();
                    if(Math.Abs(Convert.ToDouble(r["frequencyHz"])-50)>.001)throw new Exception("sine");
                    if(rep>0)samples.Add(watch.Elapsed.TotalMilliseconds);
                }
                Console.WriteLine("channels={0} N={1} median={2:F2} ms peakProcess={3:F1} MiB",count,n,
                    samples.OrderBy(x=>x).ElementAt(2),Process.GetCurrentProcess().PeakWorkingSet64/1048576.0);
            }
            using(var p=new SignalPlot{Size=new Size(1000,420)})
            using(var bitmap=new Bitmap(1000,420))
            {
                var move=typeof(SignalPlot).GetMethod("OnMouseMove",BindingFlags.NonPublic|BindingFlags.Instance);
                var x=Enumerable.Range(0,65536).Select(i=>(double)i).ToArray();
                p.SetCurves(Enumerable.Range(0,count).Select(c=>new Curve("ai"+c,x,x.Select(t=>Math.Sin(t*.01+c)).ToArray(),SignalPlot.Colors[c])).ToList(),"s","V","test");
                var times=new List<double>();
                for(int rep=0;rep<110;rep++)
                {
                    var sw=Stopwatch.StartNew();
                    move.Invoke(p,new object[]{new MouseEventArgs(MouseButtons.None,0,200+rep*4,180,0)});
                    p.DrawToBitmap(bitmap,p.ClientRectangle);sw.Stop();
                    if(rep>=10)times.Add(sw.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                Console.WriteLine("cursor channels={0} median={1:F3} p95={2:F3} ms",count,times[49],times[94]);
            }
        }
    }
    [STAThread]static void Main()
    {
        root=Path.Combine(Path.GetTempPath(),"ni-instrument-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{Cycles();Tone();Speed();}finally{Directory.Delete(root,true);}
    }
}
