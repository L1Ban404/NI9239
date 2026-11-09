using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Windows.Forms;

namespace Ni9239
{
    public sealed class ScatterPoint
    {
        public long Id;
        public double X, Y;
        public string Label = "";
        public ScatterPoint() { }
        public ScatterPoint(long id, double x, double y, string label = "")
        { Id = id; X = x; Y = y; Label = label ?? ""; }
    }

    // Display-only snapshot. The owner keeps acquisition history and performs deletions.
    public sealed class CouplingPlot : Control
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly Color Ink = Color.FromArgb(31, 41, 55), Muted = Color.FromArgb(107, 117, 132);
        private static readonly Color Grid = Color.FromArgb(235, 239, 244), Blue = Color.FromArgb(37, 99, 235);
        private readonly List<ScatterPoint> points = new List<ScatterPoint>();
        private readonly HashSet<long> selected = new HashSet<long>();
        private readonly List<View> history = new List<View>();
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly ToolStripMenuItem deleteItem = new ToolStripMenuItem("删除选中的点"), selectAllItem = new ToolStripMenuItem("选择全部点  Ctrl+A"), clearItem = new ToolStripMenuItem("取消选择  Esc"), previousItem = new ToolStripMenuItem("上一视图  Backspace");
        private string xLabel = "横轴指标", yLabel = "纵轴指标", caption = "耦合图";
        private bool xIsTime, yIsTime;
        private bool manualView, plotReady, moved, additive, hover;
        private RectangleF lastPlot, dragPlot;
        private View manual, dragView;
        private Point start, end, pointer;
        private enum Drag { None, Selection, Pan }
        private Drag drag;

        private struct View
        {
            internal double Left, Right, Bottom, Top;
            internal bool Automatic;
        }

        public event Action<long[]> DeleteRequested;
        public event EventHandler SelectionChanged;
        public int PointCount { get { return points.Count; } }
        public int SelectedCount { get { return selected.Count; } }
        public bool IsInteracting { get { return drag != Drag.None || menu.Visible; } }
        public long[] SelectedIds { get { var ids = new List<long>(selected); ids.Sort(); return ids.ToArray(); } }
        // Time coordinates are Unix seconds in UTC; only display formatting is local.
        public bool XIsTime { get { return xIsTime; } set { if (xIsTime != value) { xIsTime = value; AxisKindChanged(); } } }
        public bool YIsTime { get { return yIsTime; } set { if (yIsTime != value) { yIsTime = value; AxisKindChanged(); } } }

        public CouplingPlot()
        {
            Dock = DockStyle.Fill; BackColor = Color.White; MinimumSize = new Size(280, 210); TabStop = true;
            AccessibleName = "耦合散点图";
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            deleteItem.Click += delegate { RequestDelete(); };
            selectAllItem.Click += delegate { SelectAllPoints(); };
            clearItem.Click += delegate { ClearSelection(); };
            previousItem.Click += delegate { PreviousView(); };
            menu.Items.Add(deleteItem); menu.Items.Add(selectAllItem); menu.Items.Add(clearItem); menu.Items.Add(new ToolStripSeparator()); menu.Items.Add(previousItem);
            menu.Items.Add("恢复全图  Home / 双击", null, delegate { ResetView(); });
        }

        public void SetPoints(IList<ScatterPoint> values, string x, string y, string title)
        { SetPoints(values, x, y, title, false); }

        public void SetPoints(IList<ScatterPoint> values, string x, string y, string title, bool preserveView, bool xTime, bool yTime)
        {
            bool changed = xIsTime != xTime || yIsTime != yTime;
            xIsTime = xTime; yIsTime = yTime;
            SetPoints(values, x, y, title, preserveView && !changed);
        }

        public void SetPoints(IList<ScatterPoint> values, string x, string y, string title, bool preserveView)
        {
            if (!preserveView) CancelDrag();
            points.Clear(); var ids = new HashSet<long>();
            if (values != null) foreach (ScatterPoint value in values)
                if (value != null && Finite(value.X) && Finite(value.Y) && (!xIsTime || IsTimeValue(value.X)) && (!yIsTime || IsTimeValue(value.Y)) && ids.Add(value.Id))
                    points.Add(new ScatterPoint(value.Id, value.X, value.Y, value.Label));
            int before = selected.Count; selected.RemoveWhere(delegate(long id) { return !ids.Contains(id); });
            xLabel = x ?? ""; yLabel = y ?? ""; caption = title ?? "耦合图";
            AccessibleDescription = caption + "；横轴 " + xLabel + (xIsTime ? "（本地时间）" : "") + "；纵轴 " + yLabel + (yIsTime ? "（本地时间）" : "") + "；" + points.Count.ToString(Inv) + " 个点。单击选择，Ctrl 多选，左拖框选；中键或右拖平移；右键删除选中；滚轮缩放，Ctrl 仅横轴，Shift 仅纵轴；双击复位。";
            if (!preserveView) { manualView = false; history.Clear(); }
            if (before != selected.Count) OnSelectionChanged();
            Invalidate();
        }

        public void ClearSelection()
        { if (selected.Count == 0) return; selected.Clear(); OnSelectionChanged(); Invalidate(); }

        public void SelectAllPoints()
        {
            selected.Clear(); foreach (ScatterPoint point in points) selected.Add(point.Id);
            OnSelectionChanged(); Invalidate();
        }

        public void ResetView()
        {
            CancelDrag(); if (manualView) PushHistory(CurrentView()); manualView = false; Invalidate();
        }

        public Dictionary<string, object> GetViewConfiguration()
        {
            View view = CurrentView();
            return new Dictionary<string, object> { { "xLabel", xLabel }, { "yLabel", yLabel }, { "caption", caption }, { "automatic", !manualView }, { "xMinimum", view.Left }, { "xMaximum", view.Right }, { "yMinimum", view.Bottom }, { "yMaximum", view.Top }, { "pointCount", points.Count }, { "selectedPointIds", SelectedIds }, { "xIsTime", xIsTime }, { "yIsTime", yIsTime }, { "timeCoordinateSystem", "unix_seconds_utc" }, { "timeZoneId", TimeZoneInfo.Local.Id } };
        }

        public void SavePng(string path)
        {
            int width = Math.Max(1000, ClientSize.Width), height = Math.Max(620, ClientSize.Height);
            using (Bitmap bitmap = new Bitmap(width, height))
            {
                bitmap.SetResolution(96, 96);
                using (Graphics graphics = Graphics.FromImage(bitmap)) Draw(graphics, width, height, true);
                bitmap.Save(path, ImageFormat.Png);
            }
        }

        protected override void Dispose(bool disposing)
        { if (disposing) menu.Dispose(); base.Dispose(disposing); }

        protected override void OnResize(EventArgs e)
        { plotReady = false; base.OnResize(e); }

        protected override void OnPaint(PaintEventArgs e)
        { base.OnPaint(e); Draw(e.Graphics, ClientSize.Width, ClientSize.Height, false); }

        private void Draw(Graphics g, int width, int height, bool exporting)
        {
            if (!exporting) plotReady = false;
            GraphicsState original = g.Save();
            try
            {
                g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float scale = Math.Max(.75f, g.DpiX / 96f), pad = 16 * scale;
                using (Font numbers = new Font("Segoe UI", Math.Max(8, Font.SizeInPoints - .5f)))
                using (Font title = new Font(Font, FontStyle.Bold))
                {
                    float line = (float)Math.Ceiling(Font.GetHeight(g)) + 2 * scale, tickLine = (float)Math.Ceiling(numbers.GetHeight(g)) + 2 * scale;
                    DrawText(g, caption, title, Ink, new RectangleF(pad, pad, Math.Max(1, width - 2 * pad), line));
                    string detail = points.Count.ToString("N0", Inv) + " 个点" + (selected.Count > 0 ? " · 已选 " + selected.Count.ToString("N0", Inv) + " 个" : "") + " · 左拖框选 / Ctrl 多选 · 右键删除";
                    DrawText(g, detail, numbers, Muted, new RectangleF(pad, pad + line + 4 * scale, Math.Max(1, width - 2 * pad), tickLine));
                    View view = CurrentView();
                    float top = pad + line + tickLine + line + 17 * scale;
                    float plotHeight = Math.Max(1, height - top - line - tickLine - 27 * scale);
                    AxisTicks yt = MakeAxisTicks(view.Bottom, view.Top, Math.Max(1, Math.Min(7, (int)(plotHeight / (tickLine + 18 * scale)))), yIsTime);
                    float yWidth = MaximumWidth(g, numbers, yt), left = pad + yWidth + 12 * scale;
                    RectangleF plot = new RectangleF(left, top, Math.Max(1, width - left - pad), plotHeight);
                    if (plot.Width < 12 || plot.Height < 12) return;
                    AxisTicks xt = FitXTicks(g, numbers, view.Left, view.Right, plot.Width, scale, xIsTime);
                    if (!exporting) { lastPlot = plot; plotReady = points.Count > 0; }
                    DrawText(g, AxisTitle(yLabel, yt), Font, Muted, new RectangleF(pad, top - line - 5 * scale, Math.Max(1, width - 2 * pad), line));
                    using (Pen grid = new Pen(Grid, Math.Max(1, scale)))
                    using (Pen frame = new Pen(Color.FromArgb(225, 231, 239), Math.Max(1, scale)))
                    {
                        for (int i = 0; i < xt.Values.Count; i++)
                        {
                            float px = MapX(xt.Values[i], view, plot); g.DrawLine(grid, px, plot.Top, px, plot.Bottom);
                            float labelWidth = g.MeasureString(xt.Labels[i], numbers).Width + 6 * scale;
                            DrawText(g, xt.Labels[i], numbers, Muted, new RectangleF(Math.Max(pad, Math.Min(width - pad - labelWidth, px - labelWidth / 2)), plot.Bottom + 6 * scale, labelWidth, tickLine), StringAlignment.Center);
                        }
                        for (int i = 0; i < yt.Values.Count; i++)
                        {
                            float py = MapY(yt.Values[i], view, plot); g.DrawLine(grid, plot.Left, py, plot.Right, py);
                            DrawText(g, yt.Labels[i], numbers, Muted, new RectangleF(pad, py - tickLine / 2, yWidth, tickLine), StringAlignment.Far);
                        }
                        g.DrawRectangle(frame, plot.X, plot.Y, plot.Width, plot.Height);
                    }
                    DrawText(g, AxisTitle(xLabel, xt), Font, Muted, new RectangleF(pad, plot.Bottom + tickLine + 15 * scale, Math.Max(1, width - 2 * pad), line), StringAlignment.Center);
                    GraphicsState clipped = g.Save();
                    try
                    {
                        g.SetClip(plot);
                        using (Brush normal = new SolidBrush(Color.FromArgb(165, Blue)))
                        using (Brush chosen = new SolidBrush(Color.FromArgb(234, 120, 35)))
                        using (Pen outline = new Pen(Color.White, Math.Max(1, scale)))
                        {
                            foreach (ScatterPoint point in points)
                            {
                                if (point.X < view.Left || point.X > view.Right || point.Y < view.Bottom || point.Y > view.Top) continue;
                                float px = MapX(point.X, view, plot), py = MapY(point.Y, view, plot), radius = (selected.Contains(point.Id) ? 5 : 3.3f) * scale;
                                g.FillEllipse(selected.Contains(point.Id) ? chosen : normal, px - radius, py - radius, radius * 2, radius * 2);
                                if (selected.Contains(point.Id)) g.DrawEllipse(outline, px - radius, py - radius, radius * 2, radius * 2);
                            }
                        }
                        if (!exporting && drag == Drag.Selection && moved)
                        {
                            RectangleF box = SelectionBox();
                            using (Brush fill = new SolidBrush(Color.FromArgb(32, Blue))) using (Pen edge = new Pen(Blue, Math.Max(1, scale)))
                            { edge.DashStyle = DashStyle.Dash; g.FillRectangle(fill, box); g.DrawRectangle(edge, box.X, box.Y, box.Width, box.Height); }
                        }
                    }
                    finally { g.Restore(clipped); }
                    if (points.Count == 0)
                    {
                        string text = "尚无耦合点\n每次单次采样或每轮持续采样完成后自动添加";
                        using (StringFormat centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        using (Brush brush = new SolidBrush(Muted)) g.DrawString(text, Font, brush, plot, centered);
                    }
                    else if (!exporting && hover && drag == Drag.None && !menu.Visible && plot.Contains(pointer)) DrawHover(g, numbers, plot, view, tickLine, scale);
                }
            }
            finally { g.Restore(original); }
        }

        private void DrawHover(Graphics g, Font font, RectangleF plot, View view, float line, float scale)
        {
            ScatterPoint nearest = Nearest(pointer, 11 * scale); if (nearest == null) return;
            int coincident = 0; foreach (ScatterPoint point in points) if (point.X == nearest.X && point.Y == nearest.Y) coincident++;
            string name = "点 " + nearest.Id.ToString(Inv) + (coincident > 1 ? " · " + coincident.ToString(Inv) + " 个点重合" : "");
            if (!String.IsNullOrWhiteSpace(nearest.Label)) name += "  " + nearest.Label;
            string[] lines = { name, "X  " + HoverValue(nearest.X, xIsTime), "Y  " + HoverValue(nearest.Y, yIsTime) };
            float width = Math.Min(plot.Width - 10 * scale, 360 * scale), height = line * 3 + 12 * scale;
            if (width < 80 * scale || height > plot.Height - 8 * scale) return;
            float left = pointer.X + 14 * scale; if (left + width > plot.Right - 4 * scale) left = pointer.X - width - 14 * scale;
            left = Math.Max(plot.Left + 4 * scale, Math.Min(plot.Right - width - 4 * scale, left));
            float top = Math.Max(plot.Top + 4 * scale, Math.Min(plot.Bottom - height - 4 * scale, pointer.Y - height - 10 * scale));
            using (Brush fill = new SolidBrush(Color.FromArgb(248, 250, 253))) using (Pen border = new Pen(Color.FromArgb(215, 224, 236), Math.Max(1, scale)))
            { g.FillRectangle(fill, left, top, width, height); g.DrawRectangle(border, left, top, width, height); }
            for (int i = 0; i < lines.Length; i++) DrawText(g, lines[i], font, Ink, new RectangleF(left + 8 * scale, top + 6 * scale + i * line, width - 16 * scale, line));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e); Focus();
            if (!plotReady || !lastPlot.Contains(e.Location) || e.Clicks > 1) return;
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right && e.Button != MouseButtons.Middle) return;
            start = end = e.Location; dragView = CurrentView(); dragPlot = lastPlot; moved = false;
            additive = (ModifierKeys & Keys.Control) != 0; drag = e.Button == MouseButtons.Left ? Drag.Selection : Drag.Pan; Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e); pointer = e.Location; hover = true;
            if (drag != Drag.None)
            {
                end = Clamp(e.Location);
                if (Math.Abs(e.X - start.X) > 3 || Math.Abs(e.Y - start.Y) > 3) moved = true;
                if (drag == Drag.Pan && moved)
                {
                    View view = dragView;
                    double dx = (e.X - start.X) * (dragView.Right - dragView.Left) / dragPlot.Width, dy = (e.Y - start.Y) * (dragView.Top - dragView.Bottom) / dragPlot.Height;
                    view.Left -= dx; view.Right -= dx; view.Bottom += dy; view.Top += dy; ApplyView(view);
                }
            }
            Cursor = drag == Drag.Pan ? Cursors.SizeAll : plotReady && lastPlot.Contains(e.Location) ? Cursors.Cross : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e); if (drag == Drag.None) return;
            Drag finished = drag; end = Clamp(e.Location); bool wasMoved = moved; drag = Drag.None; Capture = false;
            if (finished == Drag.Selection)
            {
                if (!additive) selected.Clear();
                if (wasMoved)
                {
                    RectangleF box = SelectionBox();
                    foreach (ScatterPoint point in points) if (box.Contains(MapX(point.X, dragView, dragPlot), MapY(point.Y, dragView, dragPlot))) selected.Add(point.Id);
                }
                else SelectAt(e.Location, additive);
                OnSelectionChanged();
            }
            else if (wasMoved) PushHistory(dragView);
            else if (e.Button == MouseButtons.Right)
            {
                ScatterPoint hit = Nearest(e.Location, 9 * Math.Max(.75f, DeviceDpiScale()));
                if (hit != null && !selected.Contains(hit.Id)) { selected.Clear(); AddCoincident(hit, false); OnSelectionChanged(); }
                deleteItem.Enabled = selected.Count > 0; deleteItem.Text = "删除选中的 " + selected.Count.ToString(Inv) + " 个点";
                selectAllItem.Enabled = points.Count > 0; clearItem.Enabled = selected.Count > 0; previousItem.Enabled = history.Count > 0;
                menu.Show(this, e.Location);
            }
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        { base.OnMouseCaptureChanged(e); if (!Capture && drag != Drag.None) CancelDrag(); }
        protected override void OnMouseLeave(EventArgs e)
        { base.OnMouseLeave(e); hover = false; Invalidate(); }
        protected override void OnMouseDoubleClick(MouseEventArgs e)
        { base.OnMouseDoubleClick(e); if (e.Button == MouseButtons.Left) ResetView(); }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e); if (!plotReady || IsInteracting || !lastPlot.Contains(e.Location) || e.Delta == 0) return;
            View before = CurrentView(), view = before;
            double factor = Math.Pow(1.25, Math.Max(-12, Math.Min(12, e.Delta / 120.0))), x = ValueX(e.X, before, lastPlot), y = ValueY(e.Y, before, lastPlot);
            bool xOnly = (ModifierKeys & Keys.Control) != 0, yOnly = (ModifierKeys & Keys.Shift) != 0;
            if (!yOnly) { view.Left = x - (x - before.Left) / factor; view.Right = x + (before.Right - x) / factor; }
            if (!xOnly) { view.Bottom = y - (y - before.Bottom) / factor; view.Top = y + (before.Top - y) / factor; }
            if (ApplyView(view)) PushHistory(before); Invalidate();
        }
        protected override bool IsInputKey(Keys keyData)
        { Keys key = keyData & Keys.KeyCode; return key == Keys.Home || key == Keys.Delete || key == Keys.Escape || key == Keys.Back || base.IsInputKey(keyData); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e); bool handled = true;
            if (e.Control && e.KeyCode == Keys.A) SelectAllPoints();
            else if (e.KeyCode == Keys.Delete) RequestDelete();
            else if (e.KeyCode == Keys.Home) ResetView();
            else if (e.KeyCode == Keys.Back) PreviousView();
            else if (e.KeyCode == Keys.Escape) { CancelDrag(); ClearSelection(); }
            else handled = false;
            if (handled) { e.Handled = true; e.SuppressKeyPress = true; }
        }

        private void SelectAt(Point location, bool toggle)
        { ScatterPoint point = Nearest(location, 9 * DeviceDpiScale()); if (point != null) AddCoincident(point, toggle); }
        private void AddCoincident(ScatterPoint anchor, bool toggle)
        {
            bool remove = toggle && selected.Contains(anchor.Id);
            foreach (ScatterPoint point in points) if (point.X == anchor.X && point.Y == anchor.Y)
            { if (remove) selected.Remove(point.Id); else selected.Add(point.Id); }
        }
        private ScatterPoint Nearest(Point location, float radius)
        {
            if (!plotReady) return null;
            View view = CurrentView(); ScatterPoint nearest = null; double distance = radius * radius;
            foreach (ScatterPoint point in points)
            {
                if (point.X < view.Left || point.X > view.Right || point.Y < view.Bottom || point.Y > view.Top) continue;
                double dx = MapX(point.X, view, lastPlot) - location.X, dy = MapY(point.Y, view, lastPlot) - location.Y, current = dx * dx + dy * dy;
                if (current <= distance) { distance = current; nearest = point; }
            }
            return nearest;
        }
        private void RequestDelete()
        { if (selected.Count > 0 && DeleteRequested != null) DeleteRequested(SelectedIds); }
        private void OnSelectionChanged()
        { if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty); }
        private Point Clamp(Point point)
        { return new Point((int)Math.Max(dragPlot.Left, Math.Min(dragPlot.Right, point.X)), (int)Math.Max(dragPlot.Top, Math.Min(dragPlot.Bottom, point.Y))); }
        private RectangleF SelectionBox()
        { return RectangleF.FromLTRB(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Max(start.X, end.X), Math.Max(start.Y, end.Y)); }
        private void CancelDrag()
        { drag = Drag.None; moved = false; Capture = false; Invalidate(); }
        private void AxisKindChanged()
        { CancelDrag(); manualView = false; history.Clear(); plotReady = false; Invalidate(); }
        private float DeviceDpiScale()
        { using (Graphics graphics = CreateGraphics()) return Math.Max(.75f, graphics.DpiX / 96f); }
        private void PreviousView()
        {
            CancelDrag(); if (history.Count == 0) return; View previous = history[history.Count - 1]; history.RemoveAt(history.Count - 1);
            manualView = !previous.Automatic; manual = previous; Invalidate();
        }
        private void PushHistory(View view)
        { history.Add(view); if (history.Count > 100) history.RemoveAt(0); }
        private bool ApplyView(View view)
        {
            double xSpan = view.Right - view.Left, ySpan = view.Top - view.Bottom;
            if (!Finite(view.Left) || !Finite(view.Right) || !Finite(view.Bottom) || !Finite(view.Top) || !Finite(xSpan) || !Finite(ySpan) || !(xSpan > 0) || !(ySpan > 0)) return false;
            if (xIsTime && (xSpan < .001 || !IsTimeValue(view.Left) || !IsTimeValue(view.Right))) return false;
            if (yIsTime && (ySpan < .001 || !IsTimeValue(view.Bottom) || !IsTimeValue(view.Top))) return false;
            manualView = true; view.Automatic = false; manual = view; return true;
        }
        private View CurrentView()
        {
            if (manualView) return manual;
            var view = new View { Left = Double.PositiveInfinity, Right = Double.NegativeInfinity, Bottom = Double.PositiveInfinity, Top = Double.NegativeInfinity, Automatic = true };
            foreach (ScatterPoint point in points) { view.Left = Math.Min(view.Left, point.X); view.Right = Math.Max(view.Right, point.X); view.Bottom = Math.Min(view.Bottom, point.Y); view.Top = Math.Max(view.Top, point.Y); }
            Pad(ref view.Left, ref view.Right, xIsTime); Pad(ref view.Bottom, ref view.Top, yIsTime); return view;
        }
        private static void Pad(ref double minimum, ref double maximum, bool time)
        {
            if (!Finite(minimum) || !Finite(maximum))
            { if (time) { double now = (DateTimeOffset.UtcNow - UnixEpoch).TotalSeconds; minimum = now - 30; maximum = now + 30; } else { minimum = -1; maximum = 1; } return; }
            double range = maximum - minimum;
            if (!(range > 0)) { double amount = time ? 1 : Math.Max(1e-12, Math.Abs(minimum) * .08); if (!time && minimum == 0) amount = 1; minimum -= amount; maximum += amount; }
            else { double amount = range * .08; minimum -= amount; maximum += amount; }
            if (time)
            {
                if (maximum - minimum < .002) { double center = minimum + (maximum - minimum) / 2; minimum = center - .001; maximum = center + .001; }
                minimum = Math.Max(-62135596800d, minimum); maximum = Math.Min(253402300799d, maximum);
            }
            if (!Finite(minimum) || !Finite(maximum) || !Finite(maximum - minimum)) { minimum = -1; maximum = 1; }
        }
        private static bool Finite(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value); }
        private static float MapX(double x, View view, RectangleF plot) { return plot.Left + (float)((x - view.Left) / (view.Right - view.Left) * plot.Width); }
        private static float MapY(double y, View view, RectangleF plot) { return plot.Bottom - (float)((y - view.Bottom) / (view.Top - view.Bottom) * plot.Height); }
        private static double ValueX(float x, View view, RectangleF plot) { return view.Left + (x - plot.Left) / plot.Width * (view.Right - view.Left); }
        private static double ValueY(float y, View view, RectangleF plot) { return view.Top - (y - plot.Top) / plot.Height * (view.Top - view.Bottom); }

        private sealed class AxisTicks
        {
            internal readonly List<double> Values = new List<double>();
            internal readonly List<string> Labels = new List<string>();
            internal int Exponent;
            internal double Offset;
            internal string TimeContext;
        }
        private static readonly DateTimeOffset UnixEpoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static bool TryLocalTime(double value, out DateTimeOffset local)
        {
            local = default(DateTimeOffset);
            if (!Finite(value) || value < -62135596800d || value > 253402300799d) return false;
            // A Unix-seconds double has sub-microsecond rounding at modern dates.
            // Round only its displayed timestamp to milliseconds so an exact .100
            // tick is not printed as .099 after floating-point conversion.
            try { long milliseconds = (long)Math.Round(value * 1000, MidpointRounding.AwayFromZero); local = TimeZoneInfo.ConvertTime(UnixEpoch.AddTicks(checked(milliseconds * TimeSpan.TicksPerMillisecond)), TimeZoneInfo.Local); return true; }
            catch (ArgumentException) { return false; }
            catch (OverflowException) { return false; }
        }
        private static bool IsTimeValue(double value)
        { DateTimeOffset local; return TryLocalTime(value, out local); }
        private static string HoverValue(double value, bool time)
        { DateTimeOffset local; return !time ? value.ToString("G10", Inv) : TryLocalTime(value, out local) ? local.ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'zzz", Inv) : "时间超出范围"; }
        private static AxisTicks MakeAxisTicks(double minimum, double maximum, int intervals, bool time)
        { return time ? MakeTimeTicks(minimum, maximum, intervals) : MakeTicks(minimum, maximum, intervals); }
        private static AxisTicks MakeTimeTicks(double minimum, double maximum, int intervals)
        {
            var ticks = new AxisTicks(); DateTimeOffset firstLocal, lastLocal;
            if (!TryLocalTime(minimum, out firstLocal) || !TryLocalTime(maximum, out lastLocal)) { ticks.TimeContext = "本地时间 · 超出范围"; return ticks; }
            double range = maximum - minimum, requested = range / Math.Max(1, intervals);
            double[] steps = { .001, .002, .005, .01, .02, .05, .1, .2, .5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400, 172800, 604800, 1209600, 2592000, 7776000, 15552000, 31536000, 63072000 };
            double step = steps[steps.Length - 1]; foreach (double candidate in steps) if (candidate >= requested) { step = candidate; break; }
            if (requested > step) step = NiceStep(requested);
            bool sameDay = firstLocal.Date == lastLocal.Date, sameYear = firstLocal.Year == lastLocal.Year, sameOffset = firstLocal.Offset == lastLocal.Offset;
            string dates = sameDay ? firstLocal.ToString("yyyy-MM-dd", Inv) : firstLocal.ToString("yyyy-MM-dd", Inv) + "–" + lastLocal.ToString(sameYear ? "MM-dd" : "yyyy-MM-dd", Inv);
            string zone = "UTC" + firstLocal.ToString("zzz", Inv) + (sameOffset ? "" : "→UTC" + lastLocal.ToString("zzz", Inv));
            ticks.TimeContext = "本地时间 · " + zone + " · " + dates;
            string format = step < 1 ? "HH:mm:ss.fff" : step < 60 ? "HH:mm:ss" : "HH:mm";
            if (!sameDay) format = (sameYear ? "MM-dd " : "yyyy-MM-dd ") + format;
            if (step >= 86400) format = sameYear ? "MM-dd" : "yyyy-MM-dd";
            if (!sameOffset) format += " zzz";
            // Align whole seconds/hours/days in the local timezone. Conversion of each
            // tick still follows the actual offset, including a daylight-saving change.
            double shift = firstLocal.Offset.TotalSeconds;
            double first = Math.Ceiling((minimum + shift) / step - 1e-10) * step - shift;
            for (int i = 0; i < 64; i++)
            {
                double value = first + i * step; if (value > maximum + step * 1e-7) break; if (value < minimum - step * 1e-7) continue;
                DateTimeOffset local; if (!TryLocalTime(value, out local)) continue;
                string label = local.ToString(format, Inv);
                if (ticks.Labels.Count > 0 && ticks.Labels[ticks.Labels.Count - 1] == label) continue;
                ticks.Values.Add(value); ticks.Labels.Add(label);
            }
            return ticks;
        }
        private static AxisTicks MakeTicks(double minimum, double maximum, int intervals)
        {
            var ticks = new AxisTicks(); double range = maximum - minimum, step = NiceStep(range / Math.Max(1, intervals)), magnitude = Math.Max(Math.Abs(minimum), Math.Abs(maximum));
            if (magnitude > range * 100000) { double unit = Math.Pow(10, Math.Floor(Math.Log10(range))); ticks.Offset = Math.Floor(minimum / unit) * unit; }
            double localMinimum = minimum - ticks.Offset, localMaximum = maximum - ticks.Offset;
            magnitude = Math.Max(Math.Abs(localMinimum), Math.Abs(localMaximum));
            if (magnitude > 0) { int exponent = (int)Math.Floor(Math.Log10(magnitude)); if (exponent <= -3 || exponent >= 4) ticks.Exponent = 3 * (int)Math.Floor(exponent / 3.0); }
            double multiplier = Math.Pow(10, ticks.Exponent), scaledStep = step / multiplier; int decimals = 0;
            while (decimals < 12 && Math.Abs(scaledStep - Math.Round(scaledStep, decimals)) > Math.Abs(scaledStep) * 1e-8) decimals++;
            double first = Math.Ceiling(localMinimum / step - 1e-10) * step;
            for (int i = 0; i < 32; i++)
            {
                double value = first + i * step; if (value > localMaximum + step * 1e-9) break; if (value < localMinimum - step * 1e-9) continue; if (Math.Abs(value) < step * 1e-9) value = 0;
                string label = (value / multiplier).ToString("F" + decimals, Inv); if (label.Length > 13) label = (value / multiplier).ToString("G7", Inv);
                if (ticks.Labels.Count > 0 && ticks.Labels[ticks.Labels.Count - 1] == label) continue;
                ticks.Values.Add(value + ticks.Offset); ticks.Labels.Add(label);
            }
            return ticks;
        }
        private static AxisTicks FitXTicks(Graphics g, Font font, double minimum, double maximum, float width, float scale, bool time)
        {
            int intervals = Math.Max(1, Math.Min(8, (int)(width / (85 * scale)))); AxisTicks ticks = MakeAxisTicks(minimum, maximum, intervals, time);
            while (intervals > 1) { double spacing = ticks.Values.Count > 1 ? width * (ticks.Values[1] - ticks.Values[0]) / (maximum - minimum) : width; if (spacing >= MaximumWidth(g, font, ticks) + 18 * scale) break; ticks = MakeAxisTicks(minimum, maximum, --intervals, time); }
            return ticks;
        }
        private static double NiceStep(double value)
        { if (!(value > 0) || !Finite(value)) return 1; double power = Math.Pow(10, Math.Floor(Math.Log10(value))), fraction = value / power; return (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 2.5 ? 2.5 : fraction <= 5 ? 5 : 10) * power; }
        private static string AxisTitle(string value, AxisTicks ticks)
        { if (ticks.TimeContext != null) return value + " · " + ticks.TimeContext; string title = ticks.Exponent == 0 ? value : value + "   ×10" + Superscript(ticks.Exponent); if (ticks.Offset != 0) title += (ticks.Offset < 0 ? " − " : " + ") + Math.Abs(ticks.Offset).ToString("G15", Inv); return title; }
        private static string Superscript(int value)
        { const string digits = "⁰¹²³⁴⁵⁶⁷⁸⁹"; string result = value < 0 ? "⁻" : ""; foreach (char digit in Math.Abs(value).ToString(Inv)) result += digits[digit - '0']; return result; }
        private static float MaximumWidth(Graphics g, Font font, AxisTicks ticks)
        { float width = 0; foreach (string label in ticks.Labels) width = Math.Max(width, g.MeasureString(label, font).Width); return width; }
        private static void DrawText(Graphics g, string text, Font font, Color color, RectangleF bounds, StringAlignment alignment = StringAlignment.Near)
        { if (bounds.Width <= 0 || bounds.Height <= 0) return; using (Brush brush = new SolidBrush(color)) using (StringFormat format = new StringFormat { Alignment = alignment, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) g.DrawString(text ?? "", font, brush, bounds, format); }
    }
}
