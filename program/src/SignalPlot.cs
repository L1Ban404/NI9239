using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Windows.Forms;

namespace Ni9239
{
    public sealed class Curve
    {
        public string Name;
        public double[] X, Y;
        public Color Color;
        public bool RightAxis;
        internal TraceSource Detail;
        internal bool LinearPower,Exact;
        internal long SampleIndex;
        public Curve(string name, double[] x, double[] y, Color color, bool rightAxis = false)
        { Name = name; X = x; Y = y; Color = color; RightAxis = rightAxis; }
    }

    public sealed partial class SignalPlot : Control
    {
        public static readonly Color[] Colors = {
            Color.FromArgb(37, 99, 235), Color.FromArgb(225, 123, 53),
            Color.FromArgb(13, 148, 136), Color.FromArgb(139, 92, 196)
        };
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly Color Ink = Color.FromArgb(31, 41, 55);
        private static readonly Color Muted = Color.FromArgb(107, 117, 132);
        private static readonly Color Grid = Color.FromArgb(224, 230, 238);
        public List<Curve> Curves = new List<Curve>();
        public bool LogFrequency;
        public string XLabel = "时间 / s", YLabel = "电压 / V", Caption = "等待采集";
        public string RightYLabel { get; set; }
        public double Zoom = 1, Pan = 0;
        private Bitmap layer;
        private bool stale=true;
        internal bool HasDetails {get{return interactive;}}
        private double paintedZoom,paintedPan;
        private readonly Timer promoteTimer=new Timer{Interval=SystemInformation.DoubleClickTime};
        internal event Action Promote;
        internal bool Thumbnail;
        internal Control HeaderKey;
        internal string AxisSummary="";
        private void SetAxisSummary(string value)
        {
            if(AxisSummary==value)return;
            AxisSummary=value;
            if(HeaderKey!=null)HeaderKey.Invalidate();
        }
        private bool pressed;
        private Point press;
        private void Changed(){stale=true;Invalidate();}
        protected override void OnFontChanged(EventArgs e){base.OnFontChanged(e);Changed();}
        internal void ClearPointer(){hasCursor=pressed=false;promoteTimer.Stop();Invalidate();}
        private Point cursor;
        private bool hasCursor;
        private RectangleF lastPlot, dragPlot;
        private Viewport lastView, manualRange, dragRange, fullRange;
        private bool plotReady, manualView;
        private bool hasRightAxis, configuredX;
        private double configuredXMinimum, configuredXMaximum;
        private double appliedZoom = 1, appliedPan;
        private readonly List<Viewport> history = new List<Viewport>();
        private readonly ContextMenuStrip navigationMenu = new ContextMenuStrip { ShowItemToolTips=false };
        internal ContextMenuStrip NavigationMenu { get { return navigationMenu; } }
        private readonly ToolStripMenuItem previousItem = new ToolStripMenuItem("上一视图  Backspace");
        private enum DragKind { None, Rectangle, Pan }
        private DragKind drag;
        private Point dragStart, dragEnd;
        private bool dragMoved;

        private struct Viewport
        {
            internal double Left, Right, Bottom, Top, RightBottom, RightTop;
            internal bool Automatic;
        }

        public SignalPlot()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Color.White;
            Dock = DockStyle.Fill;
            MinimumSize = Size.Empty;
            promoteTimer.Tick+=delegate{
                promoteTimer.Stop();
                if(Thumbnail && Visible && !IsInteracting && Promote!=null)Promote();
            };
            AccessibleName = "信号图";
            TabStop = true;
            SetStyle(ControlStyles.Selectable, true);
            previousItem.Click += delegate { PreviousView(); };
            navigationMenu.Items.Add(previousItem);
            navigationMenu.Items.Add("恢复全图  Home / 双击", null, delegate { ResetView(); });
        }

        public void SetCurves(List<Curve> curves, string x, string y, string caption)
        { SetCurves(curves, x, y, caption, false); }

        public void SetCurves(List<Curve> curves, string x, string y, string caption, bool preserveView)
        {
            if (!preserveView) CancelDrag();
            Curves = curves ?? new List<Curve>();
            ResetDetail();
            if(HeaderKey!=null)HeaderKey.Invalidate();
            XLabel = x ?? ""; YLabel = y ?? ""; Caption = caption ?? "";
            AccessibleDescription = Caption + "；横轴 " + XLabel + "；纵轴 " + YLabel +
                "；滚轮缩放，Ctrl 仅横轴，Shift 仅纵轴；左键框选，右键或中键平移；双击或 Home 复位";
            if (!preserveView)
            {
                manualView = false; Zoom = appliedZoom = 1; Pan = appliedPan = 0;
                history.Clear(); plotReady = false;
            }
            Changed();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if(Math.Abs(e.X-press.X)>3 || Math.Abs(e.Y-press.Y)>3)pressed=false;
            base.OnMouseMove(e); cursor = e.Location; hasCursor = true;
            if (drag != DragKind.None && plotReady)
            {
                dragEnd = ClampToPlot(e.Location);
                if (Math.Abs(e.X - dragStart.X) > 3 || Math.Abs(e.Y - dragStart.Y) > 3) dragMoved = true;
                if (drag == DragKind.Pan && dragMoved)
                {
                    double dx = (e.X - dragStart.X) * (dragRange.Right - dragRange.Left) / dragPlot.Width;
                    double dy = (e.Y - dragStart.Y) * (dragRange.Top - dragRange.Bottom) / dragPlot.Height;
                    Viewport moved = dragRange;
                    moved.Left -= dx; moved.Right -= dx; moved.Bottom += dy; moved.Top += dy;
                    double rightDy = (e.Y - dragStart.Y) * (dragRange.RightTop - dragRange.RightBottom) / dragPlot.Height;
                    moved.RightBottom += rightDy; moved.RightTop += rightDy;
                    ApplyView(moved);
                }
            }
            Cursor = drag == DragKind.Pan ? Cursors.SizeAll : plotReady && lastPlot.Contains(e.Location) ? Cursors.Cross : Cursors.Default;
            Invalidate();
        }
        protected override void OnMouseLeave(EventArgs e)
        { base.OnMouseLeave(e); hasCursor = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e); Focus();
            promoteTimer.Stop();
            pressed=Thumbnail && e.Clicks==1 && e.Button==MouseButtons.Left;
            press=e.Location;
            if (!plotReady || !lastPlot.Contains(e.Location) || e.Clicks > 1) return;
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right && e.Button != MouseButtons.Middle) return;
            dragStart = dragEnd = e.Location; dragRange = CurrentView(); dragPlot = lastPlot;
            dragMoved = false; drag = e.Button == MouseButtons.Left ? DragKind.Rectangle : DragKind.Pan;
            Capture = true;
            Cursor = drag == DragKind.Pan ? Cursors.SizeAll : Cursors.Cross;
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if(pressed && e.Button==MouseButtons.Left && ClientRectangle.Contains(e.Location) &&
                Math.Abs(e.X-press.X)<=3 && Math.Abs(e.Y-press.Y)<=3)promoteTimer.Start();
            pressed=false;
            if (drag == DragKind.None) return;
            DragKind finished = drag; dragEnd = ClampToPlot(e.Location);
            Viewport before = dragRange;
            bool moved = dragMoved;
            drag = DragKind.None; Capture = false;
            if (finished == DragKind.Rectangle && moved)
            {
                RectangleF selection = SelectionRectangle();
                if (selection.Width >= 8 && selection.Height >= 8)
                {
                    Viewport selected = dragRange;
                    selected.Left = ValueX(selection.Left, dragRange); selected.Right = ValueX(selection.Right, dragRange);
                    selected.Bottom = ValueY(selection.Bottom, dragRange); selected.Top = ValueY(selection.Top, dragRange);
                    selected.RightBottom = ValueRightY(selection.Bottom, dragRange); selected.RightTop = ValueRightY(selection.Top, dragRange);
                    if (ApplyView(selected)) PushHistory(before);
                }
            }
            else if (finished == DragKind.Pan && moved) PushHistory(before);
            else if (e.Button == MouseButtons.Right)
            {
                previousItem.Enabled = history.Count > 0;
                navigationMenu.Show(this, e.Location);
            }
            Invalidate();
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        { base.OnMouseCaptureChanged(e); if (!Capture && drag != DragKind.None) CancelDrag(); }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!plotReady || drag != DragKind.None || !lastPlot.Contains(e.Location) || e.Delta == 0) return;
            Viewport before = CurrentView(), changed = before;
            double factor = Math.Pow(1.25, Math.Max(-12, Math.Min(12, e.Delta / 120.0)));
            double x = ValueX(e.X, before), y = ValueY(e.Y, before), rightY = ValueRightY(e.Y, before);
            bool xOnly = (ModifierKeys & Keys.Control) != 0, yOnly = (ModifierKeys & Keys.Shift) != 0;
            if (!yOnly || xOnly)
            { changed.Left = x - (x - before.Left) / factor; changed.Right = x + (before.Right - x) / factor; }
            if (!xOnly || yOnly)
            {
                changed.Bottom = y - (y - before.Bottom) / factor; changed.Top = y + (before.Top - y) / factor;
                changed.RightBottom = rightY - (rightY - before.RightBottom) / factor;
                changed.RightTop = rightY + (before.RightTop - rightY) / factor;
            }
            if (ApplyView(changed)) PushHistory(before);
        }
        protected override void OnDoubleClick(EventArgs e)
        { base.OnDoubleClick(e); ClearPointer(); ResetView(); }
        protected override bool IsInputKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            return key == Keys.Home || key == Keys.Back || key == Keys.Escape || base.IsInputKey(keyData);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) { CancelDrag(); e.Handled = e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Home) { ResetView(); e.Handled = e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Back) { PreviousView(); e.Handled = e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Apps || (e.KeyCode == Keys.F10 && e.Shift))
            { previousItem.Enabled = history.Count > 0; navigationMenu.Show(this, new Point(20, 20)); e.Handled = e.SuppressKeyPress = true; }
        }
        protected override void OnResize(EventArgs e)
        { base.OnResize(e); plotReady = false; stale=true;hasCursor=false; }
        protected override void Dispose(bool disposing)
        { if (disposing) {detail.Clear();probe.Clear();navigationMenu.Dispose();promoteTimer.Dispose();if(layer!=null)layer.Dispose();} base.Dispose(disposing); }

        public void ResetView()
        {
            CancelDrag();
            if (plotReady && (manualView || Zoom != 1 || Pan != 0)) PushHistory(CurrentView());
            manualView = false; Zoom = appliedZoom = 1; Pan = appliedPan = 0;
            lastView = fullRange;
            Changed();
        }
        public void PreviousView()
        {
            CancelDrag();
            if (history.Count == 0) return;
            Viewport previous = history[history.Count - 1]; history.RemoveAt(history.Count - 1);
            manualView = !previous.Automatic; manualRange = previous;
            if (manualView) SynchronizeLegacy(); else { Zoom = appliedZoom = 1; Pan = appliedPan = 0; lastView = fullRange; }
            Changed();
        }

        public bool IsAutomaticView { get { return !manualView && Zoom == 1 && Pan == 0; } }
        public bool IsInteracting { get { return drag != DragKind.None; } }

        public void SetXRange(double minimum, double maximum)
        {
            if (!Finite(minimum) || !Finite(maximum) || maximum <= minimum)
                throw new ArgumentException("横轴上限必须大于下限，且范围必须为有限数值。");
            if (configuredX && minimum == configuredXMinimum && maximum == configuredXMaximum) return;
            CancelDrag(); configuredX = true; configuredXMinimum = minimum; configuredXMaximum = maximum;
            manualView = false; Zoom = appliedZoom = 1; Pan = appliedPan = 0;
            history.Clear(); Changed();
        }

        public Dictionary<string, object> GetViewConfiguration()
        {
            double xmin, xmax, ymin, ymax;
            bool available = GetDataBounds(out xmin, out xmax, out ymin, out ymax);
            var settings = new Dictionary<string, object> {
                { "hasData", available }, { "automatic", IsAutomaticView },
                { "xLabel", XLabel }, { "yLabel", YLabel }, { "rightYLabel", RightYLabel ?? "" }, { "caption", Caption },
                { "rightAxis", hasRightAxis }
            };
            if (available)
            {
                settings["xMinimum"] = xmin; settings["xMaximum"] = xmax;
                settings["yMinimum"] = ymin; settings["yMaximum"] = ymax;
                if (hasRightAxis) { settings["rightYMinimum"] = lastView.RightBottom; settings["rightYMaximum"] = lastView.RightTop; }
            }
            return settings;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if(Width<=0 || Height<=0)return;
            if(layer==null || layer.Size!=ClientSize || Math.Abs(layer.HorizontalResolution-e.Graphics.DpiX)>.1f)
            {
                if(layer!=null)layer.Dispose();
                layer=new Bitmap(Width,Height);
                layer.SetResolution(e.Graphics.DpiX,e.Graphics.DpiY);
                stale=true;
            }
            if(stale || paintedZoom!=Zoom || paintedPan!=Pan)
            {
                using(var surface=Graphics.FromImage(layer))PaintLayer(surface,Width,Height,false);
                paintedZoom=Zoom;paintedPan=Pan;stale=false;
            }
            e.Graphics.DrawImageUnscaled(layer,0,0);
            if(plotReady)PaintPointer(e.Graphics);
        }

        private void PaintLayer(Graphics g,int Width,int Height,bool exporting)
        {
            plotReady = false;
            GraphicsState original = g.Save();
            try
            {
                g.Clear(BackColor);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float scale = Math.Max(.75f, g.DpiX / 96f);
                float pad = 5 * scale;
                using (Font numberFont = new Font("Segoe UI", Math.Max(8, Font.SizeInPoints - .5f)))
                using (Font titleFont = new Font(Font, FontStyle.Bold))
                {
                    float line = (float)Math.Ceiling(Font.GetHeight(g)) + 2 * scale;
                    float tickLine = (float)Math.Ceiling(numberFont.GetHeight(g)) + 2 * scale;
                    float available = Math.Max(1, Width - 2 * pad);
                    bool externalHeader=!exporting && HeaderKey!=null;
                    bool anyCurves = Curves != null && Curves.Count > 0;
                    float headerBottom=externalHeader?0:pad;
                    if(!externalHeader)
                    {
                        float titleWidth=Math.Min(available*.48f,Measure(g,Caption,titleFont).Width+10*scale);
                        DrawText(g,Caption,titleFont,Ink,new RectangleF(pad,pad,titleWidth,line));
                        float legend=DrawLegend(g,pad+titleWidth,pad,available-titleWidth,line,scale,false);
                        headerBottom+=Math.Max(legend,line+3*scale);
                    }
                    double xmin, xmax, ymin, ymax;
                    bool hasData = GetDataBounds(out xmin, out xmax, out ymin, out ymax);
                    if (!hasData)
                    {
                        if(externalHeader)SetAxisSummary("");
                        DrawEmpty(g, new RectangleF(pad, headerBottom + 4 * scale, available,
                            Math.Max(1, Height - headerBottom - pad - 4 * scale)), line, scale, anyCurves);
                        return;
                    }

                    float top = headerBottom + tickLine/2 + 3*scale;
                    float bottomSpace=tickLine+8*scale;
                    if(!externalHeader)top+=line;
                    float plotHeight = Math.Max(1, Height - top - bottomSpace);
                    int yIntervals = Math.Max(1, Math.Min(6, (int)(plotHeight / (tickLine + 17 * scale))));
                    AxisTicks yt = FitYTicks(ymin, ymax, yIntervals, plotHeight, tickLine, scale);
                    double rightMin = lastView.RightBottom, rightMax = lastView.RightTop;
                    AxisTicks rightTicks = hasRightAxis ? FitYTicks(rightMin, rightMax, yIntervals, plotHeight, tickLine, scale) : null;
                    float yWidth = MaximumLabelWidth(g, numberFont, yt);
                    float rightWidth = hasRightAxis ? MaximumLabelWidth(g, numberFont, rightTicks) : 0;
                    float left = pad + yWidth + 12 * scale;
                    float right = Width - pad - (hasRightAxis ? rightWidth + 12 * scale : 0);
                    RectangleF plot = new RectangleF(left, top, Math.Max(12 * scale, right - left), plotHeight);
                    lastPlot = plot;
                    lastView = new Viewport { Left = xmin, Right = xmax, Bottom = ymin, Top = ymax,
                        RightBottom = rightMin, RightTop = rightMax,
                        Automatic = !manualView && Zoom == 1 && Pan == 0 };
                    plotReady = plot.Width > 1 && plot.Height > 1;
                    AxisTicks xt = FitXTicks(g, numberFont, xmin, xmax, plot.Width, scale);
                    if(LogFrequency){xt.Offset=0;xt.Exponent=0;for(int j=0;j<xt.Values.Count;j++)xt.Labels[j]=Math.Pow(10,xt.Values[j]).ToString("G12",Inv);}

                    if(externalHeader)
                    {
                        string y=YLabel.StartsWith("功率谱密度 / ")?YLabel.Substring("功率谱密度 / ".Length):
                            YLabel.StartsWith("信号 / ")?YLabel.Substring("信号 / ".Length):
                            YLabel.StartsWith("交流等效峰值 / ")?"等效峰值 "+YLabel.Substring("交流等效峰值 / ".Length):
                            YLabel=="相对目标频偏 / Hz"?"频偏 Hz":YLabel;
                        if(y=="U（各通道见图例）")y="各通道单位";
                        string x=LogFrequency?"Hz（对数）":XLabel=="频率 / Hz"?"Hz":XLabel=="时间 / s"?"s":XLabel;
                        SetAxisSummary(AxisTitle(y,yt)+"  |  "+AxisTitle(x,xt));
                    }
                    else
                    {
                        float axisWidth = hasRightAxis ? (available - 12 * scale) / 2 : available*.66f;
                        if(!hasRightAxis)DrawText(g, AxisTitle(XLabel,xt), Font, Muted,
                            new RectangleF(pad+axisWidth,headerBottom+2*scale,available-axisWidth,line),StringAlignment.Far);
                        DrawText(g, AxisTitle(YLabel, yt), Font, Muted,
                            new RectangleF(pad, headerBottom + 2 * scale, axisWidth, line));
                        if (hasRightAxis) DrawText(g, AxisTitle(RightYLabel ?? "右轴", rightTicks), Font, Muted,
                            new RectangleF(Width - pad - axisWidth, headerBottom + 2 * scale, axisWidth, line), StringAlignment.Far);
                    }
                    using (Pen gridPen = new Pen(Grid, Math.Max(1, scale)))
                    using (Pen framePen = new Pen(Color.FromArgb(225, 231, 239), Math.Max(1, scale)))
                    {
                        for (int j = 0; j < xt.Values.Count; j++)
                        {
                            float x = MapX(xt.Values[j], xmin, xmax, plot);
                            g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
                            float width = Measure(g, xt.Labels[j], numberFont).Width + 4 * scale;
                            float labelLeft = Math.Max(pad, Math.Min(Width - pad - width, x - width / 2));
                            DrawText(g, xt.Labels[j], numberFont, Muted,
                                new RectangleF(labelLeft, plot.Bottom + 7 * scale, width, tickLine), StringAlignment.Center);
                        }
                        for (int j = 0; j < yt.Values.Count; j++)
                        {
                            float y = MapY(yt.Values[j], ymin, ymax, plot);
                            g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                            DrawText(g, yt.Labels[j], numberFont, Muted,
                                new RectangleF(pad, y - tickLine / 2, yWidth, tickLine), StringAlignment.Far);
                        }
                        if (hasRightAxis) for (int j = 0; j < rightTicks.Values.Count; j++)
                        {
                            float y = MapY(rightTicks.Values[j], rightMin, rightMax, plot);
                            g.DrawLine(framePen, plot.Right, y, plot.Right + 4 * scale, y);
                            DrawText(g, rightTicks.Labels[j], numberFont, Muted,
                                new RectangleF(plot.Right + 12 * scale, y - tickLine / 2, rightWidth, tickLine));
                        }
                        g.DrawRectangle(framePen, plot.X, plot.Y, plot.Width, plot.Height);
                    }


                    GraphicsState clipped = g.Save();
                    try
                    {
                        g.SetClip(plot);
                        DrawCurves(g, plot, xmin, xmax, ymin, ymax, rightMin, rightMax, scale, exporting);
                        if(!exporting && detail.Failed)
                            DrawText(g,"细节读取失败，当前显示概览",numberFont,Ink,
                                new RectangleF(plot.Left+5,plot.Top+4,plot.Width-10,line));
                    }
                    finally { g.Restore(clipped); }
                }
            }
            finally { g.Restore(original); }
        }

        private void PaintPointer(Graphics g)
        {
            RectangleF plot=lastPlot;
            if(!hasCursor && drag!=DragKind.Rectangle)return;
            float scale=Math.Max(.75f,g.DpiX/96f);
            GraphicsState clipped=g.Save();
            try
            {
                g.SetClip(plot);
                if (drag == DragKind.Rectangle && dragMoved)
                {
                    RectangleF selection = SelectionRectangle();
                    using (Brush fill = new SolidBrush(Color.FromArgb(30, 37, 99, 235))) g.FillRectangle(fill, selection);
                    using (Pen outline = new Pen(Color.FromArgb(37, 99, 235), Math.Max(1, scale)))
                    { outline.DashStyle = DashStyle.Dash; g.DrawRectangle(outline, selection.X, selection.Y, selection.Width, selection.Height); }
                }
                else if (hasCursor && drag == DragKind.None && plot.Contains(cursor))
                {
                    using (Pen crosshair = new Pen(Color.FromArgb(115, 130, 150), Math.Max(1, scale)))
                    {
                        crosshair.DashStyle = DashStyle.Dot;
                        g.DrawLine(crosshair, cursor.X, plot.Top, cursor.X, plot.Bottom);
                        g.DrawLine(crosshair, plot.Left, cursor.Y, plot.Right, cursor.Y);
                    }
                }
            }
            finally { g.Restore(clipped); }
            if(hasCursor && drag==DragKind.None && plot.Contains(cursor))
            {
                using(var numberFont=new Font("Segoe UI",Math.Max(8,Font.SizeInPoints-.5f)))
                    DrawCursor(g,numberFont,plot,lastView.Left,lastView.Right,lastView.Bottom,lastView.Top,
                        lastView.RightBottom,lastView.RightTop,numberFont.GetHeight(g)+2*scale,scale);
            }
        }

        private bool GetDataBounds(out double xmin, out double xmax, out double ymin, out double ymax)
        {
            xmin = ymin = Double.PositiveInfinity;
            xmax = ymax = Double.NegativeInfinity;
            double rightMin = Double.PositiveInfinity, rightMax = Double.NegativeInfinity;
            double visibleMin = Double.PositiveInfinity, visibleMax = Double.NegativeInfinity;
            double visibleRightMin = Double.PositiveInfinity, visibleRightMax = Double.NegativeInfinity;
            hasRightAxis = false;
            if (Curves == null) return false;
            foreach (Curve c in Curves)
            {
                if (c == null || c.X == null || c.Y == null) continue;
                int count = Math.Min(c.X.Length, c.Y.Length);
                for (int i = 0; i < count; i++)
                {
                    if (!Finite(c.X[i])) continue;
                    xmin = Math.Min(xmin, c.X[i]); xmax = Math.Max(xmax, c.X[i]);
                    if (Finite(c.Y[i]))
                    {
                        if (c.RightAxis) { rightMin = Math.Min(rightMin, c.Y[i]); rightMax = Math.Max(rightMax, c.Y[i]); hasRightAxis = true; }
                        else { ymin = Math.Min(ymin, c.Y[i]); ymax = Math.Max(ymax, c.Y[i]); }
                        if (configuredX && c.X[i] >= configuredXMinimum && c.X[i] <= configuredXMaximum)
                        {
                            if (c.RightAxis) { visibleRightMin = Math.Min(visibleRightMin, c.Y[i]); visibleRightMax = Math.Max(visibleRightMax, c.Y[i]); }
                            else { visibleMin = Math.Min(visibleMin, c.Y[i]); visibleMax = Math.Max(visibleMax, c.Y[i]); }
                        }
                    }
                }
            }
            if (!Finite(xmin) || !Finite(xmax)) return false;
            if (xmax <= xmin) { double delta = Math.Max(1e-9, Math.Abs(xmin) * 1e-6); xmin -= delta; xmax += delta; }
            double full = xmax - xmin;
            if (!Finite(full) || full <= 0) return false;
            if (!Finite(ymin) || !Finite(ymax))
            { if (!hasRightAxis) return false; ymin = -1; ymax = 1; }
            if (!PadAxis(ref ymin, ref ymax)) return false;
            if (hasRightAxis) { if (!PadAxis(ref rightMin, ref rightMax)) return false; }
            else { rightMin = ymin; rightMax = ymax; }
            fullRange = new Viewport { Left = xmin, Right = xmax, Bottom = ymin, Top = ymax,
                RightBottom = rightMin, RightTop = rightMax, Automatic = true };
            // Preserve writable legacy X-view fields while all interactive gestures use an explicit XY viewport.
            if (manualView && (Zoom != appliedZoom || Pan != appliedPan)) manualView = false;
            if (manualView)
            {
                xmin = manualRange.Left; xmax = manualRange.Right; ymin = manualRange.Bottom; ymax = manualRange.Top;
                rightMin = manualRange.RightBottom; rightMax = manualRange.RightTop;
            }
            else
            {
                if (configuredX)
                {
                    xmin = configuredXMinimum; xmax = configuredXMaximum; full = xmax - xmin;
                    // Keep full-data bounds for navigation limits, but fit the initial
                    // vertical axes to the configured visible frequency range.
                    if (Finite(visibleMin) && Finite(visibleMax) && PadAxis(ref visibleMin, ref visibleMax))
                    { ymin = visibleMin; ymax = visibleMax; }
                    if (hasRightAxis && Finite(visibleRightMin) && Finite(visibleRightMax) &&
                        PadAxis(ref visibleRightMin, ref visibleRightMax))
                    { rightMin = visibleRightMin; rightMax = visibleRightMax; }
                }
                double zoom = Finite(Zoom) ? Math.Max(.0625, Math.Min(1e10, Zoom)) : 1;
                double pan = Finite(Pan) ? Math.Max(-4, Math.Min(4, Pan)) : 0;
                double center = xmin + full / 2 + pan * full;
                xmin = center - full / zoom / 2; xmax = center + full / zoom / 2;
            }
            lastView.RightBottom = rightMin; lastView.RightTop = rightMax;
            return Finite(xmin) && Finite(xmax) && Finite(ymin) && Finite(ymax) && xmax > xmin && ymax > ymin;
        }

        private static bool PadAxis(ref double minimum, ref double maximum)
        {
            double range = maximum - minimum;
            if (!Finite(range)) return false;
            // Do not magnify floating-point roundoff into apparent signal drift.
            double padding = range > Math.Abs(minimum)*1e-10 ? range * .08 : Math.Max(1e-12, Math.Abs(minimum) * .05);
            if (minimum == 0 && maximum == 0) padding = 1e-6;
            minimum -= padding; maximum += padding;
            return Finite(minimum) && Finite(maximum) && maximum > minimum;
        }

        private Viewport CurrentView()
        {
            Viewport current = manualView ? manualRange : lastView;
            current.Automatic = !manualView && Zoom == 1 && Pan == 0;
            return current;
        }
        private void PushHistory(Viewport previous)
        { if (history.Count >= 64) history.RemoveAt(0); history.Add(previous); }
        private bool ApplyView(Viewport requested)
        {
            if (!LimitAxis(ref requested.Left, ref requested.Right, fullRange.Left, fullRange.Right) ||
                !LimitAxis(ref requested.Bottom, ref requested.Top, fullRange.Bottom, fullRange.Top) ||
                !LimitAxis(ref requested.RightBottom, ref requested.RightTop, fullRange.RightBottom, fullRange.RightTop)) return false;
            requested.Automatic = false; manualRange = requested; manualView = true;
            SynchronizeLegacy(); Changed(); return true;
        }
        private static bool LimitAxis(ref double min, ref double max, double dataMin, double dataMax)
        {
            double span = max - min, dataSpan = dataMax - dataMin;
            if (!Finite(min) || !Finite(max) || !Finite(span) || span <= 0 || !Finite(dataSpan) || dataSpan <= 0) return false;
            double center = min + span / 2;
            double maximumSpan = dataSpan * 16;
            if (!Finite(maximumSpan)) maximumSpan = dataSpan;
            double precision = Math.Max(Math.Abs(center), Math.Max(Math.Abs(dataMin), Math.Abs(dataMax))) * 3.552713678800501e-15;
            double minimumSpan = Math.Min(maximumSpan, Math.Max(dataSpan * 1e-10, Math.Max(precision, 1e-300)));
            span = Math.Max(minimumSpan, Math.Min(maximumSpan, span));
            double lower = dataMin - 4 * dataSpan, upper = dataMax + 4 * dataSpan;
            if (Finite(lower) && Finite(upper)) center = Math.Max(lower, Math.Min(upper, center));
            min = center - span / 2; max = center + span / 2;
            return Finite(min) && Finite(max) && max > min;
        }
        private void SynchronizeLegacy()
        {
            double full = fullRange.Right - fullRange.Left;
            Zoom = appliedZoom = full / (manualRange.Right - manualRange.Left);
            Pan = appliedPan = ((manualRange.Left + (manualRange.Right - manualRange.Left) / 2) -
                (fullRange.Left + full / 2)) / full;
        }
        private Point ClampToPlot(Point p)
        { return new Point((int)Math.Max(lastPlot.Left, Math.Min(lastPlot.Right, p.X)), (int)Math.Max(lastPlot.Top, Math.Min(lastPlot.Bottom, p.Y))); }
        private RectangleF SelectionRectangle()
        {
            return RectangleF.FromLTRB(Math.Min(dragStart.X, dragEnd.X), Math.Min(dragStart.Y, dragEnd.Y),
                Math.Max(dragStart.X, dragEnd.X), Math.Max(dragStart.Y, dragEnd.Y));
        }
        private double ValueX(double pixel, Viewport view)
        { return view.Left + (pixel - lastPlot.Left) * (view.Right - view.Left) / lastPlot.Width; }
        private double ValueY(double pixel, Viewport view)
        { return view.Top - (pixel - lastPlot.Top) * (view.Top - view.Bottom) / lastPlot.Height; }
        private double ValueRightY(double pixel, Viewport view)
        { return view.RightTop - (pixel - lastPlot.Top) * (view.RightTop - view.RightBottom) / lastPlot.Height; }
        private void CancelDrag()
        {
            if (drag == DragKind.None) return;
            DragKind cancelled = drag; drag = DragKind.None;
            if (cancelled == DragKind.Pan)
            {
                manualRange = dragRange; manualView = !dragRange.Automatic;
                if (manualView) SynchronizeLegacy(); else { Zoom = appliedZoom = 1; Pan = appliedPan = 0; lastView = fullRange; }
            }
            Capture = false; Cursor = Cursors.Default; Changed();
        }

        internal void PaintKey(Graphics g,bool time)
        {
            if(Curves.Count==0 || AxisSummary=="")return;
            int w=HeaderKey.Width,h=HeaderKey.Height;
            float scale=Math.Max(.75f,g.DpiX/96f);
            float axisWidth=Math.Min(w,Measure(g,AxisSummary,Font).Width+6*scale);
            DrawText(g,AxisSummary,Font,Muted,new RectangleF(w-axisWidth,0,axisWidth,h),StringAlignment.Far);
            if(!time && Curves.Count==1)return;
            float space=w-axisWidth-4*scale;
            if(space<32*scale)return;
            DrawLegend(g,0,0,space,h,scale,true);
        }

        private string LegendName(Curve curve,bool compact)
        {
            string name=curve.Name??"";
            if(compact && YLabel.StartsWith("信号 / "))
            {
                string suffix=YLabel.Substring(2);
                if(name.EndsWith(suffix,StringComparison.Ordinal))return name.Substring(0,name.Length-suffix.Length);
            }
            return name;
        }

        private float DrawLegend(Graphics g, float left, float top, float width, float line, float scale, bool compact)
        {
            if (Curves == null || Curves.Count == 0) return 0;
            int count = Curves.Count;
            float largest = 0;
            foreach (Curve c in Curves)
                if (c != null) largest = Math.Max(largest, Measure(g, LegendName(c,compact), Font).Width + 35 * scale);
            int columns = Math.Max(1, Math.Min(count, (int)(width / Math.Max(48 * scale, largest))));
            int rows = (count + columns - 1) / columns;
            int maxRows = compact ? 1 : 2;
            if (rows > maxRows) { columns = (count + maxRows - 1) / maxRows; rows = (count + columns - 1) / columns; }
            float cell = compact ? Math.Min(largest,width/columns) : width/columns;
            for (int i = 0; i < count; i++)
            {
                Curve c = Curves[i]; if (c == null) continue;
                float x = left + i % columns * cell;
                float y = top + i / columns * (line + 3 * scale);
                using (Pen swatch = new Pen(c.Color, 2.3f * scale))
                {
                    swatch.StartCap = swatch.EndCap = LineCap.Round;
                    g.DrawLine(swatch, x + scale, y + line / 2, x + Math.Min(14 * scale,cell*.65f), y + line / 2);
                }
                if(cell<38*scale)continue;
                DrawText(g, LegendName(c,compact), Font, Muted,
                    new RectangleF(x + 21 * scale, y, Math.Max(1, cell - 29 * scale), line));
            }
            return rows * (line + 2 * scale);
        }

        private void DrawEmpty(Graphics g, RectangleF area, float line, float scale, bool hasCurves)
        {
            if (area.Width < 1 || area.Height < 1) return;
            using (Pen border = new Pen(Grid, Math.Max(1, scale)))
                g.DrawRectangle(border, area.X, area.Y, area.Width, area.Height);
            float center = area.Top + area.Height / 2;
            string main = hasCurves ? "当前区间暂无有效数据" : "暂无波形";
            DrawText(g, main, Font, Muted,
                new RectangleF(area.Left + 10 * scale, center - line, Math.Max(1, area.Width - 20 * scale), line),
                StringAlignment.Center);
            if (area.Height > line * 3)
                DrawText(g, hasCurves ? "请检查分析时段与有效性标记" : "开始采集，或打开记录后查看",
                    Font, Color.FromArgb(150, 159, 171),
                    new RectangleF(area.Left + 10 * scale, center + 5 * scale, Math.Max(1, area.Width - 20 * scale), line),
                    StringAlignment.Center);
        }

        static int LowerBound(double[] x,int count,double value)
        {
            int lo=0,hi=count;
            while(lo<hi){int mid=lo+(hi-lo)/2;if(x[mid]<value)lo=mid+1;else hi=mid;}
            return lo;
        }

        private void DrawCurves(Graphics g, RectangleF plot, double xmin, double xmax, double ymin, double ymax,
            double rightMin, double rightMax, float scale, bool export)
        {
            foreach (Curve c in VisibleCurves(xmin,xmax,(int)Math.Ceiling(plot.Width),export))
            {
                if (c == null || c.X == null || c.Y == null) continue;
                using (Pen pen = new Pen(c.Color, 1.55f * scale))
                {
                    // One min/max envelope per pixel retains narrow spikes without drawing millions of lines.
                    double previousX = -1;
                    float low = 0, high = 0, lastY = 0;
                    bool active = false;
                    int count = Math.Min(c.X.Length, c.Y.Length);
                    // Analysis series are ordered by X. Keep the neighbours
                    // on each side for clipping across a narrow zoom window.
                    int begin=Math.Max(0,LowerBound(c.X,count,xmin)-1);
                    int end=Math.Min(count,LowerBound(c.X,count,xmax)+2);
                    if(end-begin==1 && Finite(c.X[begin]) && Finite(c.Y[begin]))
                    {
                        float px=MapX(c.X[begin],xmin,xmax,plot);
                        float py=MapY(c.Y[begin],c.RightAxis?rightMin:ymin,c.RightAxis?rightMax:ymax,plot);
                        if(plot.Contains(px,py))g.DrawEllipse(pen,px-2*scale,py-2*scale,4*scale,4*scale);
                    }
                    bool dense=end-begin>plot.Width*5;
                    bool markers=c.Exact && end-begin>1 && end-begin<=plot.Width/(7*scale)+3;
                    if(c.Detail!=null && !markers && end-begin>=2 &&
                       DrawTrace(g,pen,c,begin,end,xmin,xmax,ymin,ymax,plot))continue;
                    for (int i = begin; i < end; i++)
                    {
                        if (!Finite(c.X[i]) || !Finite(c.Y[i]))
                        {
                            if (active && low!=high) DrawClippedLine(g, pen, previousX, low, previousX, high, plot);
                            active = false; previousX = -1; continue;
                        }
                        double x = MapX(c.X[i], xmin, xmax, plot);
                        if(dense)x=Math.Round(x);
                        float y = MapY(c.Y[i], c.RightAxis ? rightMin : ymin, c.RightAxis ? rightMax : ymax, plot);
                        if(markers && plot.Contains((float)x,y) &&
                           (i==begin || x-previousX>=7*scale) &&
                           (i+1==end || MapX(c.X[i+1],xmin,xmax,plot)-x>=7*scale))
                            g.DrawEllipse(pen,(float)x-2*scale,y-2*scale,4*scale,4*scale);
                        if (active && x == previousX)
                        { low = Math.Min(low, y); high = Math.Max(high, y); lastY = y; }
                        else
                        {
                            if (active)
                            {
                                if(low!=high)DrawClippedLine(g, pen, previousX, low, previousX, high, plot);
                                DrawClippedLine(g, pen, previousX, lastY, x, y, plot);
                            }
                            previousX = x; low = high = lastY = y; active = true;
                        }
                    }
                    if (active && low!=high) DrawClippedLine(g, pen, previousX, low, previousX, high, plot);
                }
            }
        }

        // Batch finite trace vertices into one native call. A dense envelope
        // can cover the same pixels hundreds of times with an antialiased pen.
        // Retain smooth strokes for resolved shapes and switch to a one-pixel
        // stroke only for high vertical overdraw. Very deep zooms still use
        // the clipped path below to avoid GDI+ coordinate overflow.
        static bool DrawTrace(Graphics g,Pen pen,Curve curve,int begin,int end,
            double xmin,double xmax,double ymin,double ymax,RectangleF area)
        {
            var points=new PointF[end-begin];
            double travel=0;
            float previous=0;
            for(int i=begin;i<end;i++)
            {
                float x=MapX(curve.X[i],xmin,xmax,area);
                float y=MapY(curve.Y[i],ymin,ymax,area);
                if(!(Math.Abs(x)<30000 && Math.Abs(y)<30000))return false;
                points[i-begin]=new PointF(x,y);
                float visible=Math.Min(area.Bottom,Math.Max(area.Top,y));
                if(i>begin)travel+=Math.Abs(visible-previous);
                previous=visible;
            }
            var mode=g.SmoothingMode;
            if(travel>area.Width*12 && points.Length>area.Width/3)
            {
                g.SmoothingMode=SmoothingMode.None;
                pen.Width=1;
            }
            pen.LineJoin=LineJoin.Round;
            g.DrawLines(pen,points);
            g.SmoothingMode=mode;
            return true;
        }

        private static void DrawClippedLine(Graphics g, Pen pen, double x0, double y0, double x1, double y1, RectangleF plot)
        {
            // Clip before GDI receives coordinates: a deep Y zoom can put off-screen data far beyond its numeric range.
            double dx = x1 - x0, dy = y1 - y0, first = 0, last = 1;
            if (!ClipBoundary(-dx, x0 - plot.Left, ref first, ref last) ||
                !ClipBoundary(dx, plot.Right - x0, ref first, ref last) ||
                !ClipBoundary(-dy, y0 - plot.Top, ref first, ref last) ||
                !ClipBoundary(dy, plot.Bottom - y0, ref first, ref last)) return;
            g.DrawLine(pen, (float)(x0 + first * dx), (float)(y0 + first * dy),
                (float)(x0 + last * dx), (float)(y0 + last * dy));
        }
        private static bool ClipBoundary(double direction, double distance, ref double first, ref double last)
        {
            if (direction == 0) return distance >= 0;
            double ratio = distance / direction;
            if (direction < 0) { if (ratio > last) return false; if (ratio > first) first = ratio; }
            else { if (ratio < first) return false; if (ratio < last) last = ratio; }
            return true;
        }

        private void DrawCursor(Graphics g, Font font, RectangleF plot, double xmin, double xmax,
            double ymin, double ymax, double rightMin, double rightMax, float line, float scale)
        {
            double targetX = xmin + (cursor.X - plot.Left) * (xmax - xmin) / plot.Width;
            string x = "x  " + (LogFrequency?Math.Pow(10,targetX):targetX).ToString("G14", Inv);
            string y = "y  " + (ymax - (cursor.Y - plot.Top) * (ymax - ymin) / plot.Height).ToString("G8", Inv);
            Curve nearest = null; int nearestIndex = -1; double nearestDistance = Double.PositiveInfinity;
            var candidates=CursorCurves(targetX);
            if(candidates==null)return;
            foreach (Curve curve in candidates)
            {
                if (curve == null || curve.X == null || curve.Y == null) continue;
                int count = Math.Min(curve.X.Length, curve.Y.Length), lower = 0, upper = count;
                while (lower < upper) { int middle = lower + (upper - lower) / 2; if (curve.X[middle] < targetX) lower = middle + 1; else upper = middle; }
                for (int index = Math.Max(0, lower - 1); index <= Math.Min(count - 1, lower); index++)
                {
                    if (!Finite(curve.X[index]) || !Finite(curve.Y[index]) || curve.X[index] < xmin || curve.X[index] > xmax) continue;
                    double dx = MapX(curve.X[index], xmin, xmax, plot) - cursor.X;
                    double dy = MapY(curve.Y[index], curve.RightAxis ? rightMin : ymin, curve.RightAxis ? rightMax : ymax, plot) - cursor.Y;
                    double distance = dx * dx + dy * dy;
                    if (distance < nearestDistance) { nearestDistance = distance; nearest = curve; nearestIndex = index; }
                }
            }
            if (nearest != null)
            {
                x = "x  " + (LogFrequency?Math.Pow(10,nearest.X[nearestIndex]):nearest.X[nearestIndex]).ToString("G10", Inv);
                if(nearest.Detail!=null)
                {
                    bool time=nearest.Detail.IsTime;
                    x=(time?"t  ":"f  ")+(LogFrequency?Math.Pow(10,nearest.X[nearestIndex]):nearest.X[nearestIndex]).ToString("G12",Inv)
                        +(time?" s   #"+nearest.SampleIndex.ToString(Inv):" Hz");
                    float sx=MapX(nearest.X[nearestIndex],xmin,xmax,plot);
                    float sy=MapY(nearest.Y[nearestIndex],ymin,ymax,plot);
                    if(plot.Contains(sx,sy))using(var dot=new SolidBrush(nearest.Color))g.FillEllipse(dot,sx-3*scale,sy-3*scale,6*scale,6*scale);
                }
                y = (nearest.Name ?? "y") + (nearest.RightAxis ? " · 右轴  " : "  ") + nearest.Y[nearestIndex].ToString("G8", Inv);
            }
            else if(interactive)return;
            float width = Math.Min(plot.Width - 8 * scale, Math.Max(Measure(g, x, font).Width, Measure(g, y, font).Width) + 20 * scale);
            float height = 2 * line + 12 * scale;
            if (width < 30 * scale) return;
            if (plot.Height < height + 8 * scale)
            {
                string text=x+"   "+y;
                float smallWidth=Math.Min(plot.Width,Measure(g,text,font).Width+8*scale);
                float leftEdge=cursor.X>plot.Left+plot.Width/2?plot.Left:plot.Right-smallWidth;
                var bounds=new RectangleF(leftEdge,plot.Top,smallWidth,line);
                using(var white=new SolidBrush(Color.FromArgb(230,255,255,255)))g.FillRectangle(white,bounds);
                DrawText(g,text,font,Ink,bounds);
                return;
            }
            float left = cursor.X + 14 * scale;
            if (left + width > plot.Right - 4 * scale) left = cursor.X - width - 14 * scale;
            left = Math.Max(plot.Left + 4 * scale, Math.Min(plot.Right - width - 4 * scale, left));
            float top = Math.Max(plot.Top + 4 * scale,
                Math.Min(plot.Bottom - height - 4 * scale, cursor.Y - height - 10 * scale));
            RectangleF box = new RectangleF(left, top, width, height);
            using (Brush background = new SolidBrush(Color.FromArgb(248, 250, 253)))
            using (Pen border = new Pen(Color.FromArgb(215, 224, 236), Math.Max(1, scale)))
            { g.FillRectangle(background, box); g.DrawRectangle(border, box.X, box.Y, box.Width, box.Height); }
            DrawText(g, x, font, Ink, new RectangleF(left + 10 * scale, top + 6 * scale, width - 20 * scale, line));
            DrawText(g, y, font, Ink, new RectangleF(left + 10 * scale, top + 6 * scale + line, width - 20 * scale, line));
        }

        private static AxisTicks FitYTicks(double min, double max, int intervals, float height, float line, float scale)
        {
            AxisTicks ticks = MakeTicks(min, max, intervals);
            if (ticks.Values.Count >= 2 || height < 2 * line) return ticks;

            // A coarse nice step can leave only zero visible on a small plot. Retain two or
            // three well-separated nice ticks so the displayed voltage scale remains readable.
            AxisTicks candidates = MakeTicks(min, max, 8);
            if (candidates.Values.Count < 2) return ticks;
            int last = candidates.Values.Count - 1;
            double spacing = height * (candidates.Values[last] - candidates.Values[0]) / (max - min);
            double minimum = line + 2 * scale;
            if (spacing < minimum) return ticks;
            var selected = new AxisTicks { Exponent = candidates.Exponent, Offset = candidates.Offset };
            selected.Values.Add(candidates.Values[0]); selected.Labels.Add(candidates.Labels[0]);
            int middle = last / 2;
            double lowerGap = height * (candidates.Values[middle] - candidates.Values[0]) / (max - min);
            double upperGap = height * (candidates.Values[last] - candidates.Values[middle]) / (max - min);
            if (middle > 0 && lowerGap >= minimum && upperGap >= minimum)
            {
                selected.Values.Add(candidates.Values[middle]); selected.Labels.Add(candidates.Labels[middle]);
            }
            selected.Values.Add(candidates.Values[last]); selected.Labels.Add(candidates.Labels[last]);
            return selected;
        }

        private static AxisTicks FitXTicks(Graphics g, Font font, double min, double max, float width, float scale)
        {
            int intervals = Math.Max(1, Math.Min(8, (int)(width / (85 * scale))));
            AxisTicks ticks = MakeTicks(min, max, intervals);
            while (intervals > 1)
            {
                float label = MaximumLabelWidth(g, font, ticks);
                double separation = ticks.Values.Count > 1 ? width * (ticks.Values[1] - ticks.Values[0]) / (max - min) : width;
                if (separation >= label + 18 * scale) break;
                ticks = MakeTicks(min, max, --intervals);
            }
            return ticks;
        }

        private sealed class AxisTicks
        {
            internal readonly List<double> Values = new List<double>();
            internal readonly List<string> Labels = new List<string>();
            internal int Exponent;
            internal double Offset;
        }

        private static AxisTicks MakeTicks(double min, double max, int intervals)
        {
            var result = new AxisTicks();
            double range = max - min;
            double step = NiceStep(range / Math.Max(1, intervals));
            double magnitude = Math.Max(Math.Abs(min), Math.Abs(max));
            if (magnitude > range * 100000)
            {
                double unit = Math.Pow(10, Math.Floor(Math.Log10(range)));
                result.Offset = Math.Floor(min / unit) * unit;
            }
            double localMin = min - result.Offset, localMax = max - result.Offset;
            magnitude = Math.Max(Math.Abs(localMin), Math.Abs(localMax));
            if (magnitude > 0)
            {
                int power = (int)Math.Floor(Math.Log10(magnitude));
                if (power <= -3 || power >= 4) result.Exponent = 3 * (int)Math.Floor(power / 3.0);
            }
            double multiplier = Math.Pow(10, result.Exponent);
            double scaledStep = step / multiplier;
            int decimals = 0;
            while (decimals < 12 && Math.Abs(scaledStep - Math.Round(scaledStep, decimals)) > Math.Abs(scaledStep) * 1e-8)
                decimals++;
            double first = Math.Ceiling(localMin / step - 1e-10) * step;
            for (int j = 0; j < 32; j++)
            {
                double value = first + j * step;
                if (value > localMax + step * 1e-9) break;
                if (value < localMin - step * 1e-9) continue;
                if (Math.Abs(value) < step * 1e-9) value = 0;
                string label = (value / multiplier).ToString("F" + decimals, Inv);
                if (label.Length > 13) label = (value / multiplier).ToString("G7", Inv);
                if (result.Labels.Count > 0 && result.Labels[result.Labels.Count - 1] == label) continue;
                result.Values.Add(value + result.Offset); result.Labels.Add(label);
            }
            return result;
        }

        private static double NiceStep(double value)
        {
            if (!(value > 0) || !Finite(value)) return 1;
            double power = Math.Pow(10, Math.Floor(Math.Log10(value)));
            double fraction = value / power;
            double nice = fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 2.5 ? 2.5 : fraction <= 5 ? 5 : 10;
            return nice * power;
        }

        private static string AxisTitle(string title, AxisTicks ticks)
        {
            string result = ticks.Exponent == 0 ? title : title + "   ×10" + Superscript(ticks.Exponent);
            if (ticks.Offset != 0) result += (ticks.Offset < 0 ? " − " : " + ") + Math.Abs(ticks.Offset).ToString("G15", Inv);
            return result;
        }
        private static string Superscript(int value)
        {
            const string digits = "⁰¹²³⁴⁵⁶⁷⁸⁹";
            string number = Math.Abs(value).ToString(Inv), result = value < 0 ? "⁻" : "";
            foreach (char c in number) result += digits[c - '0'];
            return result;
        }
        private static float MaximumLabelWidth(Graphics g, Font font, AxisTicks ticks)
        { float width = 0; foreach (string label in ticks.Labels) width = Math.Max(width, Measure(g, label, font).Width); return width; }
        private static SizeF Measure(Graphics g, string text, Font font)
        { return g.MeasureString(text ?? "", font); }
        private static void DrawText(Graphics g, string text, Font font, Color color, RectangleF bounds)
        { DrawText(g, text, font, color, bounds, StringAlignment.Near); }
        private static void DrawText(Graphics g, string text, Font font, Color color, RectangleF bounds, StringAlignment alignment)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0 || String.IsNullOrEmpty(text)) return;
            using (Brush brush = new SolidBrush(color))
            using (StringFormat format = new StringFormat())
            {
                format.FormatFlags = StringFormatFlags.NoWrap;
                format.Alignment = alignment; format.LineAlignment = StringAlignment.Center;
                format.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(text, font, brush, bounds, format);
            }
        }
        private static float MapX(double value, double min, double max, RectangleF plot)
        { return plot.Left + (float)((value - min) / (max - min) * plot.Width); }
        private static float MapY(double value, double min, double max, RectangleF plot)
        { return plot.Bottom - (float)((value - min) / (max - min) * plot.Height); }
        private static bool Finite(double value)
        { return !Double.IsNaN(value) && !Double.IsInfinity(value); }

        public void SavePng(string path)
        {
            RectangleF screenPlot=lastPlot;
            bool ready=plotReady;
            Viewport screenView=lastView;
            try
            {
                using(Bitmap bitmap=new Bitmap(Math.Max(1280,Width),Math.Max(620,Height)))
                {
                    using(Graphics g=Graphics.FromImage(bitmap))PaintLayer(g,bitmap.Width,bitmap.Height,true);
                    bitmap.Save(path,System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            finally {lastPlot=screenPlot;plotReady=ready;lastView=screenView;}
        }
    }
}
