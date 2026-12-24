using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using LogicAnalyzer.Classes;
using SharedDriver;
using System;
using System.Globalization;

namespace LogicAnalyzer.Controls
{
    /// <summary>
    /// Rolling ("follow") view of a running stream, Saleae style: the right edge is "now", the view covers the last
    /// WindowSeconds. It never touches individual samples on the UI thread: each frame asks the store for a decimated
    /// per-pixel activity map (low / high / both) computed word-wise on the packed data.
    /// Works on any IStreamCaptureStore (raw or RLE). For RLE the device only reports changes, so the right edge follows
    /// the store's live estimate and the last level is extended up to it.
    /// Call Refresh() from a timer (~30 fps); it only redraws when new samples arrived.
    /// Mouse wheel changes the window length.
    /// </summary>
    public class StreamLiveView : Control
    {
        const double LabelWidth = 90;
        const double AxisHeight = 22;
        static readonly double[] WindowSteps = { 0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 30, 60 };

        IStreamCaptureStore? store;
        byte[] activity = Array.Empty<byte>();
        long lastRenderedCount = -1;
        double lastRenderedWidth = -1;
        int windowStep = 10; //2 s

        public string[]? ChannelNames { get; set; }

        public double WindowSeconds
        {
            get { return WindowSteps[windowStep]; }
            set
            {
                int best = 0;
                for (int i = 0; i < WindowSteps.Length; i++)
                    if (Math.Abs(WindowSteps[i] - value) < Math.Abs(WindowSteps[best] - value))
                        best = i;
                windowStep = best;
                InvalidateVisual();
            }
        }

        public IStreamCaptureStore? Store
        {
            get { return store; }
            set
            {
                store = value;
                lastRenderedCount = -1;
                InvalidateVisual();
            }
        }

        public StreamLiveView()
        {
            ClipToBounds = true;
            Focusable = true;
        }

        /// <summary>Redraws if new data arrived since the last frame.</summary>
        public void Refresh()
        {
            if (store == null)
                return;

            if (store.GetLiveSampleCount() != lastRenderedCount || Bounds.Width != lastRenderedWidth)
                InvalidateVisual();
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);

            if (e.Delta.Y > 0 && windowStep > 0)
                windowStep--;
            else if (e.Delta.Y < 0 && windowStep < WindowSteps.Length - 1)
                windowStep++;

            InvalidateVisual();
            e.Handled = true;
        }

        public override void Render(DrawingContext context)
        {
            var bounds = new Rect(Bounds.Size);
            context.FillRectangle(GraphicObjectsCache.GetBrush(Color.FromRgb(32, 32, 32)), bounds);

            var st = store;
            if (st == null)
                return;

            int columns = (int)(bounds.Width - LabelWidth);
            int c = st.ChannelCount;
            if (columns < 10 || bounds.Height < AxisHeight + 10)
                return;

            long stored = st.SampleCount;
            long total = Math.Max(stored, st.GetLiveSampleCount());
            lastRenderedCount = total;
            lastRenderedWidth = bounds.Width;
            double rate = st.SampleRate;

            long windowSamples = Math.Max(columns, (long)(WindowSeconds * rate));
            long end = Math.Max(total, windowSamples);
            long start = end - windowSamples;

            if (activity.Length < c * columns)
                activity = new byte[c * columns];

            try
            {
                st.GetActivity(start, end, columns, activity);

                //RLE: no record since the last change means the level did not change: extend it to "now"
                if (total > stored && stored > 0)
                {
                    int last = st.GetSample(stored - 1);
                    double spc = (double)(end - start) / columns;
                    int firstCol = (int)Math.Max(0, Math.Floor((stored - start) / spc));
                    int lastCol = (int)Math.Min(columns - 1, Math.Floor((total - 1 - start) / spc));
                    for (int col = firstCol; col <= lastCol; col++)
                        for (int k = 0; k < c; k++)
                            activity[k * columns + col] |= (byte)(((last >> k) & 1) != 0 ? 2 : 1);
                }
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (ArgumentOutOfRangeException)
            {
                return;
            }

            double rowHeight = (bounds.Height - AxisHeight) / c;
            double margin = Math.Min(8, rowHeight / 5);
            var textBrush = GraphicObjectsCache.GetBrush(Colors.LightGray);
            var typeface = new Typeface(FontFamily.Default);

            for (int k = 0; k < c; k++)
            {
                double top = k * rowHeight;
                context.FillRectangle(GraphicObjectsCache.GetBrush(AnalyzerColors.BgChannelColors[k % 2]), new Rect(0, top, bounds.Width, rowHeight));

                string name = ChannelNames != null && k < ChannelNames.Length && !string.IsNullOrWhiteSpace(ChannelNames[k])
                    ? ChannelNames[k]
                    : $"Channel {st.FirstChannel + k + 1}";

                if (rowHeight >= 10)
                {
                    var ft = new FormattedText(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, Math.Min(12, rowHeight * 0.7), textBrush);
                    context.DrawText(ft, new Point(5, top + (rowHeight - ft.Height) / 2));
                }

                double yHi = top + margin;
                double yLo = top + rowHeight - margin;
                var color = AnalyzerColors.GetColor(st.FirstChannel + k);
                var pen = GraphicObjectsCache.GetPen(color, 1.5);

                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    int prev = 0;
                    int offset = k * columns;
                    bool open = false;

                    for (int col = 0; col < columns; col++)
                    {
                        int f = activity[offset + col];
                        double x = LabelWidth + col;

                        if (f == 0)
                        {
                            if (open) { g.EndFigure(false); open = false; }
                            prev = 0;
                            continue;
                        }

                        if (f == 3)
                        {
                            //Activity inside the pixel: vertical bar
                            if (open) { g.EndFigure(false); open = false; }
                            g.BeginFigure(new Point(x + 0.5, yHi), false);
                            g.LineTo(new Point(x + 0.5, yLo));
                            g.EndFigure(false);
                            prev = 3;
                            continue;
                        }

                        double y = f == 2 ? yHi : yLo;

                        if (!open)
                        {
                            //Start at the opposite level after a transition so the edge is visible
                            if (prev != 0 && prev != f && prev != 3)
                            {
                                g.BeginFigure(new Point(x, f == 2 ? yLo : yHi), false);
                                g.LineTo(new Point(x, y));
                            }
                            else
                                g.BeginFigure(new Point(x, y), false);
                            open = true;
                        }
                        else if (prev != f)
                        {
                            g.LineTo(new Point(x, f == 2 ? yLo : yHi));
                            g.LineTo(new Point(x, y));
                        }

                        g.LineTo(new Point(x + 1, y));
                        prev = f;
                    }

                    if (open)
                        g.EndFigure(false);
                }

                context.DrawGeometry(null, pen, geometry);
            }

            //Time axis: absolute time since the stream start
            double axisTop = bounds.Height - AxisHeight;
            context.FillRectangle(GraphicObjectsCache.GetBrush(Color.FromRgb(24, 24, 24)), new Rect(0, axisTop, bounds.Width, AxisHeight));

            double windowTime = windowSamples / rate;
            double startTime = start / rate;
            double tick = NiceStep(windowTime / 8);
            var tickPen = GraphicObjectsCache.GetPen(Color.FromArgb(80, 200, 200, 200), 1);

            double firstTick = Math.Ceiling(startTime / tick) * tick;
            for (double t = firstTick; t <= startTime + windowTime + tick * 0.01; t += tick)
            {
                double x = LabelWidth + (t - startTime) / windowTime * columns;
                context.DrawLine(tickPen, new Point(x, 0), new Point(x, axisTop + 4));
                var ft = new FormattedText(FormatTime(t, tick), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 11, textBrush);
                context.DrawText(ft, new Point(Math.Min(x + 3, bounds.Width - ft.Width - 2), axisTop + 4));
            }

            var wft = new FormattedText($"window {FormatTime(windowTime, windowTime)}", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 11, textBrush);
            context.DrawText(wft, new Point(5, axisTop + 4));
        }

        static double NiceStep(double raw)
        {
            if (raw <= 0)
                return 1;
            double mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            double n = raw / mag;
            double step = n < 1.5 ? 1 : n < 3.5 ? 2 : n < 7.5 ? 5 : 10;
            return step * mag;
        }

        static string FormatTime(double t, double scale)
        {
            if (scale >= 1) return $"{t:0.##} s";
            if (scale >= 1e-3) return $"{t * 1e3:0.###} ms";
            if (scale >= 1e-6) return $"{t * 1e6:0.###} µs";
            return $"{t * 1e9:0.#} ns";
        }
    }
}
