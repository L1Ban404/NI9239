using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Ni9239
{
    public sealed partial class SignalPlot
    {
        // Bounds and history always use Curves (the full overview). Only the
        // drawing layer and the pointer consume these replaceable detail views.
        sealed class Request
        {
            internal double Left,Right;
            internal int Width;
            internal bool Log,Probe;
            internal List<Curve> Input;
            internal bool Covers(double left,double right,int width)
            {
                double span=Right-Left;
                return width==Width && Math.Abs(left-Left)<=span*.15 &&
                    Math.Abs((right-left)-span)<=span*1e-7;
            }
            internal List<Curve> Read(CancellationToken token)
            {
                var result=new List<Curve>(Input.Count);
                foreach(var curve in Input)
                {
                    token.ThrowIfCancellationRequested();
                    var source=curve.Detail;
                    if(source==null){result.Add(curve);continue;}
                    if(Probe)
                    {
                        double x,y;long index;
                        if(source.Nearest(Left,Log,curve.LinearPower,out x,out y,out index))
                            result.Add(new Curve(curve.Name,new[]{x},new[]{y},curve.Color,curve.RightAxis)
                                {Detail=source,SampleIndex=index});
                    }
                    else
                    {
                        var slice=source.Window(Left,Right,Width,Log,curve.LinearPower,token);
                        result.Add(new Curve(curve.Name,slice.X,slice.Y,curve.Color,curve.RightAxis)
                            {Detail=source,Exact=slice.Exact});
                    }
                }
                return result;
            }
        }

        // At most one active and one pending request per lane. A slow disk
        // read can never overwrite a newer view, cursor position or dataset.
        sealed class Lane
        {
            internal Request Wanted,Ready;
            internal List<Curve> Data;
            internal CancellationTokenSource Running;
            internal bool Failed;
            internal void Clear()
            {
                Wanted=Ready=null;Data=null;Failed=false;
                if(Running!=null)Running.Cancel();
            }
        }
        readonly Lane detail=new Lane(),probe=new Lane();
        bool interactive;
        void ResetDetail()
        {
            detail.Clear();probe.Clear();
            interactive=Curves.Exists(c=>c!=null && c.Detail!=null);
        }
        async void QueueRead(Lane lane,Request request)
        {
            lane.Wanted=request;lane.Failed=false;
            if(lane.Running!=null){lane.Running.Cancel();return;}
            while(lane.Wanted!=null)
            {
                request=lane.Wanted;
                using(var owner=new CancellationTokenSource())
                {
                    lane.Running=owner;
                    try
                    {
                        var curves=await Task.Run(()=>request.Read(owner.Token),owner.Token);
                        if(IsDisposed || Disposing)return;
                        if(lane.Wanted==request && !owner.IsCancellationRequested)
                        {
                            lane.Data=curves;lane.Ready=request;
                            if(request.Probe)Invalidate();else Changed();
                        }
                    }
                    catch(OperationCanceledException){}
                    catch(IOException e){ReadFailed(lane,request,e);}
                    catch(UnauthorizedAccessException e){ReadFailed(lane,request,e);}
                    finally{lane.Running=null;}
                }
                if(request==lane.Wanted)return;
            }
        }

        void ReadFailed(Lane lane,Request request,Exception error)
        {
            if(IsDisposed || Disposing || request!=lane.Wanted)return;
            System.Diagnostics.Trace.TraceWarning(error.Message);
            lane.Failed=true;lane.Ready=null;lane.Data=null;
            Changed();
        }
        List<Curve> VisibleCurves(double left,double right,int width,bool export)
        {
            if(!interactive)return Curves;
            if(!export && detail.Wanted!=null && detail.Wanted.Covers(left,right,width))
                return Preview(left,right);
            var request=new Request{Input=Curves,Left=left,Right=right,Width=width,Log=LogFrequency};
            // Export uses its own pixel width and must never save a pending preview.
            if(export)return request.Read(CancellationToken.None);
            QueueRead(detail,request);
            return Preview(left,right);
        }
        List<Curve> Preview(double left,double right)
        {
            if(detail.Ready==null)return Curves;
            double span=detail.Ready.Right-detail.Ready.Left;
            return left>=detail.Ready.Left-.2*span && right<=detail.Ready.Right+.2*span?detail.Data:Curves;
        }
        List<Curve> CursorCurves(double x)
        {
            if(!interactive)return Curves;
            if(probe.Wanted==null || probe.Wanted.Left!=x)
                QueueRead(probe,new Request{Input=Curves,Left=x,Log=LogFrequency,Probe=true});
            return probe.Ready==probe.Wanted?probe.Data:null;
        }
    }
}
