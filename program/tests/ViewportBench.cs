// Compile with program/src/*.cs using /main:ViewportBench and the GUI references.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Ni9239;

class ViewportBench
{
    const int Rate=50000;
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
    static object Field(object obj,string key){return obj.GetType().GetField(key,Flags).GetValue(obj);}
    static void Wait(object lane)
    {
        var watch=Stopwatch.StartNew();
        while(Field(lane,"Running")!=null)
        {
            Application.DoEvents();
            if(watch.ElapsedMilliseconds>5000)throw new Exception("Viewport timeout");
            Thread.Yield();
        }
        if(Field(lane,"Data")==null || Field(lane,"Wanted")!=Field(lane,"Ready"))throw new Exception("Stale viewport");
    }
    static AnalysisResult Make(ExperimentWorkspace workspace,int count)
    {
        var session=new SessionInfo{Directory=workspace.CreateOutputRoot("signal"),Source="hardware",Rate=Rate,
            RateRequested=Rate,ProcessingApplied=true,Format="bin",SegmentBytes=32000064};
        using(var writer=new SessionWriter(session))
            for(int pos=0;pos<count;pos+=4096)
            {
                int n=Math.Min(count-pos,4096);
                var b=new SampleBlock{Data=new double[4*n],Count=n,Rate=Rate,StartIndex=pos};
                for(int i=0;i<n;i++)
                {
                    double v=Math.Sin(2*Math.PI*50*(pos+i)/Rate);
                    for(int c=0;c<4;c++)b.Data[i*4+c]=(1-.23*c)*v;
                }
                writer.Write(b);
            }
        var options=new AnalysisOptions{Kind="data",Interactive=true,ChannelSettings=Enumerable.Range(0,4)
            .Select(c=>new ChannelProcessingOptions{Channel=c,TimeEnabled=true}).ToArray()};
        var watch=Stopwatch.StartNew();
        var result=AnalysisEngine.Run(session,options,workspace.CreateOutputRoot("view"),CancellationToken.None);
        Console.WriteLine("Samples per channel {0}, analysis with index {1} ms",count,watch.ElapsedMilliseconds);
        return result;
    }

    [STAThread]static void Main(string[] args)
    {
        int n=args.Length>0?Int32.Parse(args[0]):3000000;
        using(var workspace=new ExperimentWorkspace())
        using(var form=new Form{StartPosition=FormStartPosition.Manual,Location=new Point(-9000,-9000),
            ClientSize=new Size(1500,480),ShowInTaskbar=false})
        using(var plot=new SignalPlot())
        using(var bitmap=new Bitmap(1500,480))
        {
            var result=Make(workspace,n);
            var curves=result.Series.Select(s=>new Curve("ai"+s.Channel,s.X,s.Y,SignalPlot.Colors[s.Channel]){Detail=s.Detail}).ToList();
            form.Controls.Add(plot);
            form.Show();
            var lane=Field(plot,"detail");
            Action paint=()=>plot.DrawToBitmap(bitmap,plot.ClientRectangle);
            foreach(int channels in new[]{1,4})
            {
                plot.SetCurves(curves.Take(channels).ToList(),"时间 / s","信号 / V","时域");
                paint();Wait(lane);paint();
                var immediate=new List<double>();var settled=new List<double>();
                foreach(double span in new[]{.02,.1,1.0,5.0,20.0,n/(double)Rate})
                {
                    var samples=new List<double>();
                    for(int i=0;i<8;i++)
                    {
                        plot.Zoom=n/(span*Rate);plot.Pan=(i-3)*.043;
                        var timer=Stopwatch.StartNew();
                        paint();
                        immediate.Add(timer.Elapsed.TotalMilliseconds);
                        Wait(lane);paint();
                        samples.Add(timer.Elapsed.TotalMilliseconds);settled.Add(timer.Elapsed.TotalMilliseconds);
                    }
                    samples.Sort();
                    Console.WriteLine("{0} ch, span {1} s, median {2:F1} ms, max {3:F1} ms",channels,span,samples[4],samples.Last());
                }
                immediate.Sort();settled.Sort();
                Console.WriteLine("First paint p95 {0:F1} ms, detail p95 {1:F1} ms, pages {2:F1} MiB",
                    immediate[45],settled[45],DetailFile.ResidentBytes/1048576.0);
            }
            // Rapid changes must leave the last view visible. Verify real values and probe.
            foreach(double z in new[]{10,25,100,300,1000,n/1000.0}){plot.Zoom=z;plot.Pan=0;paint();}
            Wait(lane);paint();
            var items=(List<Curve>)Field(lane,"Data");
            double mid=(n-1)*.5/Rate;
            if(items.Count!=4 || items.Any(c=>!c.Exact || c.X.Count(x=>Math.Abs(x-mid)<.01)!=1000))throw new Exception("Missing samples");
            if(args.Length>1)plot.SavePng(args[1]);
            var rect=(RectangleF)Field(plot,"lastPlot");
            var move=typeof(SignalPlot).GetMethod("OnMouseMove",Flags);
            move.Invoke(plot,new object[]{new MouseEventArgs(MouseButtons.None,0,(int)(rect.Left+rect.Width*.37),200,0)});
            paint();var probe=Field(plot,"probe");Wait(probe);paint();
            var point=((List<Curve>)Field(probe,"Data"))[0];
            if(Math.Abs(point.Y[0]-Math.Sin(2*Math.PI*50*point.SampleIndex/Rate))>1e-10)throw new Exception("Pointer");
            Console.WriteLine("PASS last requested view, 1000 samples/channel, accurate cursor");
            plot.Zoom=n/40.0;
            paint();Wait(lane);paint();
            if(args.Length>2)plot.SavePng(args[2]);
            if(n>=10000000)
            {
                // Move through more than 96 MiB of distinct interleaved pages.
                var source=curves[3].Detail;
                for(int sample=0;sample<n;sample+=2048)
                {
                    long i;double x,y;
                    if(!source.Nearest(sample/(double)Rate,false,false,out x,out y,out i) || i!=sample)
                        throw new Exception("Cache probe");
                }
                if(DetailFile.ResidentBytes>DetailFile.CacheBytes)throw new Exception("Unbounded page cache");
                var restored=source.Window(0,.01,1200,false,false,CancellationToken.None);
                if(restored.Y.Length<500 || restored.Y[0]!=0)throw new Exception("Eviction");
                Console.WriteLine("PASS cache eviction and reload, pages {0:F1} MiB",DetailFile.ResidentBytes/1048576.0);
            }
            form.Close();
        }
    }
}
