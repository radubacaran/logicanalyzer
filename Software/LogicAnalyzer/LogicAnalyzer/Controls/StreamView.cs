using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LogicAnalyzer.Classes;
using SharedDriver;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace LogicAnalyzer.Controls
{
    /// <summary>
    /// Saleae-like view of a whole stream (raw or RLE), used while streaming (follow mode: the right edge is "now") and
    /// after the stream stopped (navigation mode: zoom from the whole recording down to ~20 samples, pan, markers, edge
    /// navigation).
    ///
    /// Rendering never expands the stream: when a pixel covers many samples each channel is drawn from the store's
    /// decimated activity (low / high / toggling per pixel, cost bounded by the columns and the index blocks), and
    /// only when fewer than ~2 samples fall on a pixel are the exact runs read (at most ~2 x width samples).
    /// In navigation mode the per-pixel summary is cached per zoom level on a fixed bucket grid, so panning only
    /// computes the newly exposed columns.
    ///
    /// Mouse: wheel = zoom around the pointer, Ctrl/Shift+wheel or drag = pan, double click = zoom in, click = place
    /// marker A then B (snaps to a nearby edge of the channel under the pointer), right click = clear markers,
    /// click a channel label = select it for edge navigation, click/drag the overview strip = jump there.
    /// Keys: Left/Right = previous/next edge (selected channel, or any channel if none is selected),
    /// Shift+Left/Right = any channel, +/- = zoom, F = zoom to fit, Home/End = start/end (End resumes follow while
    /// streaming), PageUp/PageDown = pan one screen, A/B = marker at the pointer, Esc = clear markers.
    /// </summary>
    public class StreamView : UserControl
    {
        public const double LabelWidth = 130;
        public const double RightPad = 10;
        public const double OverviewHeight = 38;
        public const double RulerHeight = 34;
        public const double InfoHeight = 22;
        /// <summary>Rows do not grow beyond this (few channels: rows at the top, empty space below).</summary>
        public const double MaxRowHeight = 90;
        /// <summary>Narrowest zoom: this many samples across the plot.</summary>
        public const double MinVisibleSamples = 20;
        /// <summary>Default window of the follow mode.</summary>
        public const double DefaultLiveSeconds = 2;

        static readonly Color BgColor = Color.FromRgb(32, 32, 32);
        static readonly Color PanelBackground = Color.FromRgb(24, 24, 24);
        static readonly Color TextColor = Colors.LightGray;
        static readonly Color DimText = Color.FromRgb(140, 140, 140);
        static readonly Color GridColor = Color.FromArgb(28, 255, 255, 255);
        static readonly Color MarkerAColor = Color.FromRgb(255, 200, 40);
        static readonly Color MarkerBColor = Color.FromRgb(60, 200, 255);
        static readonly Color SelectedColor = Color.FromRgb(70, 110, 170);

        readonly StreamCanvas canvas;
        readonly ScrollBar scroll;
        bool updatingScroll;

        IStreamCaptureStore? store;
        double viewStart;          //sample at the left of the plot
        double spp = 1;            //samples per pixel
        bool follow;
        bool viewInitialized;

        /// <summary>Channel names (index = channel in the stream), null or empty entries = "CH n".</summary>
        public string[]? ChannelNames { get; set; }
        /// <summary>Channel colours (index = channel in the stream), null = the app's default palette.</summary>
        public Color?[]? ChannelColors { get; set; }

        /// <summary>Raised after the visible range changed (zoom, pan, follow).</summary>
        public event EventHandler? ViewChanged;
        /// <summary>Raised when a marker or the selected channel changed.</summary>
        public event EventHandler? MarkersChanged;

        public StreamView()
        {
            canvas = new StreamCanvas(this);
            scroll = new ScrollBar
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                AllowAutoHide = false,
                Minimum = 0,
                Margin = new Thickness(LabelWidth, 0, RightPad, 0)
            };
            scroll.Scroll += Scroll_Scroll;

            var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
            Grid.SetRow(canvas, 0);
            Grid.SetRow(scroll, 1);
            grid.Children.Add(canvas);
            grid.Children.Add(scroll);
            Content = grid;
            Background = new SolidColorBrush(BgColor);
            Focusable = true;
        }

        #region Public state

        public IStreamCaptureStore? Store
        {
            get { return store; }
            set
            {
                store = value;
                MarkerA = MarkerB = null;
                SelectedChannel = -1;
                NavigationPosition = 0;
                LastEdge = null;
                viewInitialized = false;
                follow = value != null && !value.IsCompleted;
                ResetCaches();
                OnViewChanged();
            }
        }

        /// <summary>Follow mode: the right edge tracks the newest sample (only while the stream runs).</summary>
        public bool Follow
        {
            get { return follow; }
            set
            {
                follow = value && store != null && !store.IsCompleted;
                OnViewChanged();
            }
        }

        /// <summary>Sample index at the left edge of the plot.</summary>
        public double ViewStart => viewStart;
        /// <summary>Samples per pixel.</summary>
        public double SamplesPerPixel => spp;
        /// <summary>Plot width in pixels (= decimation columns).</summary>
        public int Columns => Math.Max(10, (int)(canvas.Bounds.Width - LabelWidth - RightPad));
        /// <summary>Samples across the plot.</summary>
        public double VisibleSamples => spp * Columns;
        /// <summary>Last sample index + 1 shown (may exceed the stored samples while following).</summary>
        public double ViewEnd => viewStart + VisibleSamples;

        /// <summary>Selected channel for edge navigation (index in the stream, -1 = none).</summary>
        public int SelectedChannel { get; set; } = -1;
        public long? MarkerA { get; private set; }
        public long? MarkerB { get; private set; }
        /// <summary>Position edge navigation starts from (last edge reached, last click, 0 after a stop).</summary>
        public long NavigationPosition { get; set; }
        /// <summary>Edge reached by the last navigation, highlighted in the ruler.</summary>
        public long? LastEdge { get; private set; }

        //Diagnostics of the last frame (tests, performance)
        /// <summary>True if the last frame drew exact runs, false if it drew the decimated summary.</summary>
        public bool LastFrameExact { get; private set; }
        /// <summary>Decimated summary of the last frame (dest[channel * LastColumns + column]), valid if !LastFrameExact.</summary>
        public byte[] LastActivity { get; private set; } = Array.Empty<byte>();
        public int LastColumns { get; private set; }
        /// <summary>Sample index of the left edge of column 0 of LastActivity, and samples per column.</summary>
        public double LastActivityStart { get; private set; }
        public double LastActivitySpp { get; private set; }
        /// <summary>Edges (sample index, channel) drawn by the last exact frame.</summary>
        public List<(long sample, int channel)> LastExactEdges { get; } = new List<(long, int)>();
        /// <summary>Time spent in the last Render (store queries + geometry), ms.</summary>
        public double LastRenderMilliseconds { get; private set; }

        #endregion

        #region Coordinates

        long TotalSamples()
        {
            var st = store;
            if (st == null)
                return 0;
            return st.IsCompleted ? st.SampleCount : Math.Max(st.SampleCount, st.GetLiveSampleCount());
        }

        double MinSpp => MinVisibleSamples / Columns;

        double MaxSpp
        {
            get
            {
                long total = TotalSamples();
                double fit = Math.Max(1, total) / (double)Columns;
                if (store != null && !store.IsCompleted)
                    fit = Math.Max(fit, 3600 * store.SampleRate / Columns); //follow: up to one hour wide
                return Math.Max(MinSpp, fit);
            }
        }

        /// <summary>Plot area of a channel row, in this control's coordinates.</summary>
        public Rect ChannelRowBounds(int channel)
        {
            double h = RowHeight();
            return new Rect(LabelWidth, OverviewHeight + RulerHeight + channel * h, Columns, h);
        }

        public double XOfSample(double sample) => LabelWidth + (sample - viewStart) / spp;
        public double SampleAtX(double x) => viewStart + (x - LabelWidth) * spp;

        #endregion

        #region View changes

        void ClampView()
        {
            if (store == null)
                return;

            spp = Math.Clamp(spp, MinSpp, MaxSpp);
            long total = TotalSamples();
            double window = spp * Columns;

            if (follow)
                viewStart = Math.Max(0, total - window);
            else
                viewStart = Math.Clamp(viewStart, 0, Math.Max(0, total - window));
        }

        void OnViewChanged()
        {
            ClampView();
            UpdateScrollBar();
            canvas.InvalidateVisual();
            ViewChanged?.Invoke(this, EventArgs.Empty);
        }

        void UpdateScrollBar()
        {
            updatingScroll = true;
            try
            {
                long total = TotalSamples();
                double window = spp * Columns;
                double max = Math.Max(0, total - window);
                scroll.Maximum = max;
                scroll.ViewportSize = Math.Max(1, window);
                scroll.LargeChange = Math.Max(1, window * 0.9);
                scroll.SmallChange = Math.Max(1, window / 10);
                scroll.Value = Math.Clamp(viewStart, 0, max);
                scroll.IsEnabled = max > 0;
            }
            finally
            {
                updatingScroll = false;
            }
        }

        private void Scroll_Scroll(object? sender, ScrollEventArgs e)
        {
            if (updatingScroll)
                return;
            follow = false;
            viewStart = scroll.Value;
            OnViewChanged();
        }

        /// <summary>Sets the view: first sample at the left and samples per pixel (clamped).</summary>
        public void SetView(double startSample, double samplesPerPixel)
        {
            follow = false;
            spp = samplesPerPixel;
            viewStart = startSample;
            viewInitialized = true;
            OnViewChanged();
        }

        /// <summary>Shows [firstSample, lastSample) across the plot.</summary>
        public void ShowRange(double firstSample, double endSample)
        {
            SetView(firstSample, Math.Max(1e-9, endSample - firstSample) / Columns);
        }

        /// <summary>Whole stream across the plot.</summary>
        public void ZoomToFit()
        {
            follow = false;
            viewInitialized = true;
            spp = MaxSpp;
            if (store != null && !store.IsCompleted)
                spp = Math.Max(MinSpp, Math.Max(1, TotalSamples()) / (double)Columns);
            viewStart = 0;
            OnViewChanged();
        }

        /// <summary>Zooms by a factor (&lt;1 = in) keeping the sample under plot x fixed.</summary>
        public void ZoomAt(double x, double factor)
        {
            if (store == null)
                return;

            if (follow)
            {
                //Follow: the right edge stays "now"
                spp = Math.Clamp(spp * factor, MinSpp, MaxSpp);
                OnViewChanged();
                return;
            }

            double anchor = SampleAtX(x);
            spp = Math.Clamp(spp * factor, MinSpp, MaxSpp);
            viewStart = anchor - (x - LabelWidth) * spp;
            viewInitialized = true;
            OnViewChanged();
        }

        public void ZoomIn() => ZoomAt(LabelWidth + Columns / 2.0, 0.5);
        public void ZoomOut() => ZoomAt(LabelWidth + Columns / 2.0, 2);

        /// <summary>Pans by a number of pixels (positive = later in time).</summary>
        public void PanPixels(double pixels)
        {
            follow = false;
            viewStart += pixels * spp;
            OnViewChanged();
        }

        /// <summary>Centers the view on a sample, keeping the zoom.</summary>
        public void CenterOn(double sample)
        {
            follow = false;
            viewStart = sample - VisibleSamples / 2;
            OnViewChanged();
        }

        /// <summary>Visible part of the stored samples: first index and count (clamped to the stream).</summary>
        public (long first, long count) GetVisibleRange()
        {
            long total = store?.SampleCount ?? 0;
            long first = Math.Clamp((long)Math.Floor(viewStart), 0, total);
            long end = Math.Clamp((long)Math.Ceiling(ViewEnd), first, total);
            return (first, end - first);
        }

        /// <summary>Called by the owner's ~30 fps timer while streaming: redraws (follow) and keeps the scroll bar in sync.</summary>
        public void Refresh()
        {
            if (store == null)
                return;
            if (!viewInitialized)
            {
                spp = DefaultLiveSeconds * store.SampleRate / Columns;
                viewInitialized = true;
            }
            ClampView();
            UpdateScrollBar();
            canvas.InvalidateVisual();
        }

        /// <summary>Switches to navigation mode after the stream ended: whole stream across the plot.</summary>
        public void EnterNavigation()
        {
            follow = false;
            ResetCaches();
            NavigationPosition = 0;
            //Not laid out yet (panel just made visible): fit once the width is known
            fitPending = canvas.Bounds.Width < LabelWidth + RightPad + 20;
            ZoomToFit();
        }

        bool fitPending;

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            if (store == null)
                return;

            if (fitPending && canvas.Bounds.Width >= LabelWidth + RightPad + 20)
            {
                fitPending = false;
                ResetCaches();
                ZoomToFit();
                return;
            }

            //Keep the visible range when the width changes
            if (e.PreviousSize.Width > LabelWidth + RightPad + 10)
            {
                double oldColumns = Math.Max(10, (int)(e.PreviousSize.Width - LabelWidth - RightPad));
                spp = spp * oldColumns / Columns;
            }
            ResetCaches();
            OnViewChanged();
        }

        #endregion

        #region Markers and edges

        void RaiseMarkers()
        {
            canvas.InvalidateVisual();
            MarkersChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetMarkerA(long? sample) { MarkerA = sample; RaiseMarkers(); }
        public void SetMarkerB(long? sample) { MarkerB = sample; RaiseMarkers(); }
        public void ClearMarkers() { MarkerA = MarkerB = null; RaiseMarkers(); }

        /// <summary>Δt between the markers in seconds (null unless both are set).</summary>
        public double? MarkerDeltaSeconds => MarkerA is long a && MarkerB is long b && store != null ? Math.Abs(b - a) / store.SampleRate : null;

        uint AllChannelsMask => store == null ? 0 : (store.ChannelCount >= 32 ? uint.MaxValue : (1u << store.ChannelCount) - 1);

        /// <summary>
        /// Jumps to the next/previous edge on the selected channel (any channel if none is selected or anyChannel),
        /// starting at NavigationPosition (or the view center if that is not visible). Returns false if there is none.
        /// </summary>
        public bool GoToEdge(bool forward, bool anyChannel)
        {
            var st = store;
            if (st == null)
                return false;

            uint mask = anyChannel || SelectedChannel < 0 || SelectedChannel >= st.ChannelCount ? AllChannelsMask : 1u << SelectedChannel;
            long from = NavigationPosition;
            if (from < viewStart - 1 || from > ViewEnd + 1)
                from = (long)(viewStart + VisibleSamples / 2);

            long edge;
            try
            {
                edge = forward ? st.FindNextEdge(from, mask) : st.FindPreviousEdge(from, mask);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            if (edge < 0)
                return false;

            NavigationPosition = edge;
            LastEdge = edge;
            follow = false;

            //Coming from a wide view, zoom to about one sample per pixel so the edge is shown exactly
            if (VisibleSamples > Math.Max(st.SampleCount / 10.0, Columns * 4.0))
                spp = 1;
            viewStart = edge - VisibleSamples / 2;
            viewInitialized = true;
            OnViewChanged();
            RaiseMarkers();
            return true;
        }

        /// <summary>Snaps a sample to the nearest edge of a channel within maxDistance samples, or returns it unchanged.</summary>
        long SnapToEdge(long sample, int channel, double maxDistance)
        {
            var st = store;
            if (st == null || channel < 0 || channel >= st.ChannelCount || maxDistance < 0.5)
                return sample;

            uint mask = 1u << channel;
            long best = sample;
            double bestD = double.MaxValue;
            try
            {
                long n = st.FindNextEdge(sample - 1, mask);
                if (n >= 0 && n - sample <= maxDistance) { best = n; bestD = n - sample; }
                long p = st.FindPreviousEdge(sample, mask);
                if (p >= 0 && sample - p <= maxDistance && sample - p < bestD) best = p;
            }
            catch (ObjectDisposedException) { }
            return best;
        }

        #endregion

        #region Input

        Point? pointer;              //last pointer position in canvas coordinates
        Point pressPoint;
        double pressViewStart;
        bool pressed, dragging, overviewDrag, pressInPlot;
        (long? a, long? b, long nav) markersBeforeClick;

        const double DragThreshold = 4;
        const double SnapPixels = 6;

        enum Area { None, Overview, Ruler, Labels, Plot, Info }

        Area HitTest(Point p)
        {
            var b = canvas.Bounds;
            if (p.Y < OverviewHeight)
                return p.X >= LabelWidth && p.X <= b.Width - RightPad ? Area.Overview : Area.None;
            if (p.Y < OverviewHeight + RulerHeight)
                return Area.Ruler;
            if (p.Y >= b.Height - InfoHeight)
                return Area.Info;
            return p.X < LabelWidth ? Area.Labels : Area.Plot;
        }

        int ChannelAtY(double y)
        {
            if (store == null)
                return -1;
            double top = OverviewHeight + RulerHeight;
            double rowH = RowHeight();
            int k = (int)Math.Floor((y - top) / rowH);
            return k >= 0 && k < store.ChannelCount ? k : -1;
        }

        double RowHeight()
        {
            int c = Math.Max(1, store?.ChannelCount ?? 1);
            return Math.Clamp((canvas.Bounds.Height - OverviewHeight - RulerHeight - InfoHeight) / c, 4, MaxRowHeight);
        }

        void OverviewJump(double x)
        {
            long total = TotalSamples();
            if (total <= 0)
                return;
            double frac = Math.Clamp((x - LabelWidth) / Columns, 0, 1);
            CenterOn(frac * total);
        }

        internal void CanvasPointerPressed(PointerPressedEventArgs e)
        {
            Focus();
            if (store == null)
                return;

            var p = e.GetPosition(canvas);
            var props = e.GetCurrentPoint(canvas).Properties;
            var area = HitTest(p);

            if (props.IsRightButtonPressed)
            {
                if (area == Area.Plot || area == Area.Ruler)
                    ClearMarkers();
                e.Handled = true;
                return;
            }

            if (!props.IsLeftButtonPressed)
                return;

            switch (area)
            {
                case Area.Overview:
                    overviewDrag = true;
                    pressed = true;
                    OverviewJump(p.X);
                    e.Pointer.Capture(canvas);
                    break;

                case Area.Labels:
                    {
                        int k = ChannelAtY(p.Y);
                        if (k >= 0)
                        {
                            SelectedChannel = SelectedChannel == k ? -1 : k;
                            RaiseMarkers();
                        }
                    }
                    break;

                case Area.Plot:
                case Area.Ruler:
                    if (e.ClickCount >= 2)
                    {
                        //Double click: undo the marker placed by the first click, zoom in
                        MarkerA = markersBeforeClick.a;
                        MarkerB = markersBeforeClick.b;
                        NavigationPosition = markersBeforeClick.nav;
                        pressed = false;
                        ZoomAt(p.X, 0.5);
                        RaiseMarkers();
                        break;
                    }
                    pressed = true;
                    dragging = false;
                    pressInPlot = true;
                    pressPoint = p;
                    pressViewStart = viewStart;
                    e.Pointer.Capture(canvas);
                    break;
            }
            e.Handled = true;
        }

        internal void CanvasPointerMoved(PointerEventArgs e)
        {
            var p = e.GetPosition(canvas);
            pointer = p;

            if (pressed && overviewDrag)
                OverviewJump(p.X);
            else if (pressed && pressInPlot)
            {
                if (!dragging && Math.Abs(p.X - pressPoint.X) > DragThreshold)
                    dragging = true;
                if (dragging)
                {
                    follow = false;
                    viewStart = pressViewStart - (p.X - pressPoint.X) * spp;
                    OnViewChanged();
                }
            }

            canvas.InvalidateVisual();
        }

        internal void CanvasPointerReleased(PointerReleasedEventArgs e)
        {
            var p = e.GetPosition(canvas);
            if (pressed && pressInPlot && !dragging && store != null)
                PlaceMarkerAt(p);

            pressed = dragging = overviewDrag = pressInPlot = false;
            e.Pointer.Capture(null);
        }

        internal void CanvasPointerExited()
        {
            pointer = null;
            canvas.InvalidateVisual();
        }

        /// <summary>Click in the plot: marker A, then B, then A again (B cleared). Snaps to an edge of the channel under the pointer.</summary>
        void PlaceMarkerAt(Point p)
        {
            markersBeforeClick = (MarkerA, MarkerB, NavigationPosition);
            long sample = SampleUnderPointer(p);
            if (MarkerA == null || MarkerB != null)
            {
                MarkerA = sample;
                MarkerB = null;
            }
            else
                MarkerB = sample;
            NavigationPosition = sample;
            RaiseMarkers();
        }

        long SampleUnderPointer(Point p)
        {
            long total = store?.SampleCount ?? 0;
            long sample = (long)Math.Round(SampleAtX(p.X));
            sample = Math.Clamp(sample, 0, Math.Max(0, total - 1));
            return SnapToEdge(sample, ChannelAtY(p.Y), SnapPixels * spp);
        }

        internal void CanvasWheel(PointerWheelEventArgs e)
        {
            if (store == null)
                return;

            var p = e.GetPosition(canvas);
            double dy = e.Delta.Y, dx = e.Delta.X;

            if (dx != 0 && dy == 0)
                PanPixels(-dx * Columns / 10);
            else if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0)
                PanPixels(-dy * Columns / 10);
            else if (dy != 0)
            {
                double x = Math.Clamp(p.X, LabelWidth, LabelWidth + Columns);
                ZoomAt(x, Math.Pow(0.8, dy));
            }
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (store == null || e.Handled)
                return;

            //Ctrl+Alt combinations belong to the window (UI zoom)
            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == (KeyModifiers.Control | KeyModifiers.Alt))
                return;

            bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
            switch (e.Key)
            {
                case Key.Right: GoToEdge(true, shift); break;
                case Key.Left: GoToEdge(false, shift); break;
                case Key.Add:
                case Key.OemPlus: ZoomIn(); break;
                case Key.Subtract:
                case Key.OemMinus: ZoomOut(); break;
                case Key.F: ZoomToFit(); break;
                case Key.Home: SetView(0, spp); break;
                case Key.End:
                    if (store.IsCompleted) SetView(store.SampleCount, spp);
                    else Follow = true;
                    break;
                case Key.PageDown: PanPixels(Columns * 0.9); break;
                case Key.PageUp: PanPixels(-Columns * 0.9); break;
                case Key.Escape: ClearMarkers(); break;
                case Key.A:
                    if (pointer is Point pa && HitTest(pa) == Area.Plot) SetMarkerA(SampleUnderPointer(pa));
                    break;
                case Key.B:
                    if (pointer is Point pb && HitTest(pb) == Area.Plot) SetMarkerB(SampleUnderPointer(pb));
                    break;
                default:
                    return;
            }
            e.Handled = true;
        }

        #endregion

        #region Summary caches

        //Navigation mode: summary on a fixed bucket grid for the current zoom (bucket j = samples [j*spp, (j+1)*spp))
        double cacheSpp = -1;
        long cacheFirstBucket;
        int cacheBuckets;
        byte[] cacheData = Array.Empty<byte>();
        int cacheChannels;
        long cacheTotal = -1;

        //Overview strip
        WriteableBitmap? overviewBitmap;
        long overviewTotal = -1;
        int overviewColumns = -1;
        readonly Stopwatch overviewClock = Stopwatch.StartNew();
        double overviewTime = -10;

        /// <summary>Redraws with the cached summaries.</summary>
        public void Redraw() => canvas.InvalidateVisual();

        /// <summary>Drops the cached summaries (the next frame recomputes everything).</summary>
        public void InvalidateCaches()
        {
            ResetCaches();
            canvas.InvalidateVisual();
        }

        void ResetCaches()
        {
            cacheSpp = -1;
            cacheBuckets = 0;
            overviewTotal = -1;
        }

        /// <summary>
        /// Summary for buckets [firstBucket, firstBucket+count) at the current zoom, reusing the overlap with the cached
        /// buckets (panning computes only the new columns). Live streams are recomputed every frame.
        /// </summary>
        byte[] GetBuckets(IStreamCaptureStore st, long firstBucket, int count, long total, out int stride)
        {
            int c = st.ChannelCount;
            bool live = !st.IsCompleted;

            if (live || cacheSpp != spp || cacheChannels != c || cacheTotal != total)
            {
                cacheSpp = spp;
                cacheChannels = c;
                cacheTotal = total;
                cacheBuckets = 0;
            }

            //Reuse the overlap with the cached range
            var data = new byte[c * count];
            long oldFirst = cacheFirstBucket, oldEnd = cacheFirstBucket + cacheBuckets;
            long ovFirst = Math.Max(firstBucket, oldFirst), ovEnd = Math.Min(firstBucket + count, oldEnd);

            if (ovEnd > ovFirst)
            {
                for (int k = 0; k < c; k++)
                    Array.Copy(cacheData, k * cacheBuckets + (ovFirst - oldFirst), data, k * count + (ovFirst - firstBucket), ovEnd - ovFirst);
                if (ovFirst > firstBucket)
                    Compute(st, firstBucket, (int)(ovFirst - firstBucket), data, count, 0);
                if (ovEnd < firstBucket + count)
                    Compute(st, ovEnd, (int)(firstBucket + count - ovEnd), data, count, (int)(ovEnd - firstBucket));
            }
            else
                Compute(st, firstBucket, count, data, count, 0);

            cacheFirstBucket = firstBucket;
            cacheBuckets = count;
            cacheData = data;
            stride = count;
            return data;
        }

        byte[] tmpActivity = Array.Empty<byte>();

        void Compute(IStreamCaptureStore st, long firstBucket, int count, byte[] dest, int stride, int destOffset)
        {
            int c = st.ChannelCount;
            long s0 = (long)Math.Round(firstBucket * spp);
            long s1 = (long)Math.Round((firstBucket + count) * spp);
            if (tmpActivity.Length < c * count)
                tmpActivity = new byte[c * count];
            st.GetActivity(s0, Math.Max(s1, s0 + 1), count, tmpActivity);
            for (int k = 0; k < c; k++)
                Array.Copy(tmpActivity, k * count, dest, k * stride + destOffset, count);
        }

        #endregion

        #region Rendering

        Color ChannelColor(int k)
        {
            var cc = ChannelColors;
            if (cc != null && k < cc.Length && cc[k] is Color col)
                return col;
            return AnalyzerColors.GetColor((store?.FirstChannel ?? 0) + k);
        }

        string ChannelName(int k)
        {
            var names = ChannelNames;
            if (names != null && k < names.Length && !string.IsNullOrWhiteSpace(names[k]))
                return names[k];
            return $"CH {(store?.FirstChannel ?? 0) + k + 1}";
        }

        static readonly Typeface Face = new Typeface(FontFamily.Default);
        static readonly Typeface BoldFace = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);

        static FormattedText Text(string s, double size, Color color, bool bold = false) =>
            new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, bold ? BoldFace : Face, size, GraphicObjectsCache.GetBrush(color));

        internal void RenderCanvas(DrawingContext ctx)
        {
            var sw = Stopwatch.StartNew();
            var bounds = canvas.Bounds;
            var size = new Rect(bounds.Size);
            ctx.FillRectangle(GraphicObjectsCache.GetBrush(BgColor), size);

            var st = store;
            if (st == null)
            {
                ctx.DrawText(Text("No stream", 14, DimText), new Point(LabelWidth + 10, OverviewHeight + RulerHeight + 10));
                return;
            }

            int columns = Columns;
            double plotTop = OverviewHeight + RulerHeight;
            double plotBottom = Math.Min(bounds.Height - InfoHeight, plotTop + RowHeight() * st.ChannelCount);
            if (plotBottom - plotTop < 4 || bounds.Width < LabelWidth + RightPad + 20)
                return;

            if (!viewInitialized && !st.IsCompleted)
            {
                spp = DefaultLiveSeconds * st.SampleRate / columns;
                viewInitialized = true;
            }

            long total;
            long stored;
            try
            {
                stored = st.SampleCount;
                total = TotalSamples();
                ClampView();

                RenderOverview(ctx, st, total, columns);
                RenderRuler(ctx, st, columns, plotTop, plotBottom);
                RenderChannels(ctx, st, stored, total, columns, plotTop, plotBottom);
                RenderMarkers(ctx, st, plotTop, plotBottom);
                RenderInfo(ctx, st, total, bounds);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            LastRenderMilliseconds = sw.Elapsed.TotalMilliseconds;
        }

        void RenderOverview(DrawingContext ctx, IStreamCaptureStore st, long total, int columns)
        {
            ctx.FillRectangle(GraphicObjectsCache.GetBrush(PanelBackground), new Rect(0, 0, canvas.Bounds.Width, OverviewHeight));
            ctx.DrawText(Text("Overview", 11, DimText), new Point(8, 4));
            ctx.DrawText(Text(FormatSeconds(total / st.SampleRate), 11, DimText), new Point(8, 19));

            int h = (int)OverviewHeight - 6;
            int c = st.ChannelCount;

            //Live: refresh a few times per second; stored: when the size changes
            bool stale = overviewBitmap == null || overviewColumns != columns || overviewTotal != total;
            if (stale && !st.IsCompleted && overviewBitmap != null && overviewColumns == columns && overviewClock.Elapsed.TotalSeconds - overviewTime < 0.25)
                stale = false;

            if (stale && total > 0)
            {
                overviewTime = overviewClock.Elapsed.TotalSeconds;
                overviewTotal = total;
                overviewColumns = columns;
                var act = new byte[c * columns];
                st.GetActivity(0, total, columns, act);

                var pixels = new int[columns * h];
                int bg = unchecked((int)0xFF1C1C1C);
                Array.Fill(pixels, bg);
                double rowH = (double)h / c;
                for (int k = 0; k < c; k++)
                {
                    var col = ChannelColor(k);
                    int bright = unchecked((int)(0xFF000000u | ((uint)col.R << 16) | ((uint)col.G << 8) | col.B));
                    int dim = unchecked((int)(0xFF000000u | ((uint)(col.R * 0.30 + 28 * 0.7) << 16) | ((uint)(col.G * 0.30 + 28 * 0.7) << 8) | (uint)(col.B * 0.30 + 28 * 0.7)));
                    int y0 = (int)Math.Round(k * rowH), y1 = Math.Max(y0 + 1, (int)Math.Round((k + 1) * rowH));
                    if (rowH >= 3) y1 = Math.Max(y0 + 1, y1 - 1); //1 px gap between channels
                    for (int x = 0; x < columns; x++)
                    {
                        byte f = act[k * columns + x];
                        //Toggling: full colour; high: dim; low: background
                        int v = f == 3 ? bright : f == 2 ? dim : bg;
                        if (v == bg)
                            continue;
                        for (int y = y0; y < y1 && y < h; y++)
                            pixels[y * columns + x] = v;
                    }
                }

                overviewBitmap?.Dispose();
                overviewBitmap = new WriteableBitmap(new PixelSize(columns, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                using (var fb = overviewBitmap.Lock())
                {
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(pixels, y * columns, fb.Address + y * fb.RowBytes, columns);
                }
            }

            var area = new Rect(LabelWidth, 3, columns, h);
            if (overviewBitmap != null)
                ctx.DrawImage(overviewBitmap, new Rect(0, 0, overviewBitmap.PixelSize.Width, overviewBitmap.PixelSize.Height), area);

            //Visible region
            if (total > 0)
            {
                double x0 = LabelWidth + viewStart / total * columns;
                double x1 = LabelWidth + Math.Min(total, ViewEnd) / total * columns;
                if (x1 - x0 < 3) { double m = (x0 + x1) / 2; x0 = m - 1.5; x1 = m + 1.5; }
                var r = new Rect(x0, 1, x1 - x0, OverviewHeight - 2);
                ctx.FillRectangle(GraphicObjectsCache.GetBrush(Color.FromArgb(40, 255, 255, 255)), r);
                ctx.DrawRectangle(GraphicObjectsCache.GetPen(Color.FromArgb(200, 230, 230, 230), 1), r);
            }

            //Markers on the overview
            if (total > 0)
            {
                if (MarkerA is long a) ctx.DrawLine(GraphicObjectsCache.GetPen(MarkerAColor, 1), new Point(LabelWidth + (double)a / total * columns, 1), new Point(LabelWidth + (double)a / total * columns, OverviewHeight - 1));
                if (MarkerB is long b) ctx.DrawLine(GraphicObjectsCache.GetPen(MarkerBColor, 1), new Point(LabelWidth + (double)b / total * columns, 1), new Point(LabelWidth + (double)b / total * columns, OverviewHeight - 1));
            }
        }

        void RenderRuler(DrawingContext ctx, IStreamCaptureStore st, int columns, double plotTop, double plotBottom)
        {
            double top = OverviewHeight;
            var b = canvas.Bounds;
            ctx.FillRectangle(GraphicObjectsCache.GetBrush(Color.FromRgb(40, 40, 40)), new Rect(0, top, b.Width, RulerHeight));
            ctx.DrawLine(GraphicObjectsCache.GetPen(Color.FromRgb(60, 60, 60), 1), new Point(0, top + RulerHeight - 0.5), new Point(b.Width, top + RulerHeight - 0.5));

            double rate = st.SampleRate;
            double t0 = viewStart / rate;
            double window = VisibleSamples / rate;
            double tick = NiceStep(window / Math.Max(1, columns / 120.0));
            double tEnd = t0 + window;

            ctx.DrawText(Text($"{FormatSeconds(tick)}/div", 11, DimText), new Point(8, top + 5));

            var tickPen = GraphicObjectsCache.GetPen(Color.FromRgb(120, 120, 120), 1);
            var gridPen = GraphicObjectsCache.GetPen(GridColor, 1);
            double first = Math.Ceiling(t0 / tick) * tick;
            int n = 0;
            for (double t = first; t <= tEnd + tick * 1e-6 && n < 200; t = first + (++n) * tick)
            {
                double x = Math.Round(LabelWidth + (t - t0) / window * columns) + 0.5;
                if (x > LabelWidth + columns + 0.5)
                    break;
                ctx.DrawLine(tickPen, new Point(x, top + RulerHeight - 7), new Point(x, top + RulerHeight));
                ctx.DrawLine(gridPen, new Point(x, plotTop), new Point(x, plotBottom));
                var ft = Text(FormatTick(t, tick, tEnd), 11, TextColor);
                double tx = x - ft.Width / 2;
                if (tx < LabelWidth) tx = LabelWidth + 1;
                if (tx + ft.Width > b.Width - 2) tx = b.Width - ft.Width - 2;
                ctx.DrawText(ft, new Point(tx, top + 3));

                //Minor ticks
                for (int m = 1; m < 5; m++)
                {
                    double xm = Math.Round(LabelWidth + (t + tick * m / 5 - t0) / window * columns) + 0.5;
                    if (xm <= LabelWidth + columns)
                        ctx.DrawLine(tickPen, new Point(xm, top + RulerHeight - 3), new Point(xm, top + RulerHeight));
                }
            }

            //Individual samples once they are wide enough
            if (1 / spp >= 6)
            {
                var samplePen = GraphicObjectsCache.GetPen(Color.FromArgb(18, 255, 255, 255), 1);
                for (long s = (long)Math.Ceiling(viewStart); s <= ViewEnd; s++)
                {
                    double x = Math.Round(XOfSample(s)) + 0.5;
                    ctx.DrawLine(samplePen, new Point(x, plotTop), new Point(x, plotBottom));
                }
            }

            //Last navigated edge
            if (LastEdge is long e)
            {
                double x = XOfSample(e);
                if (x >= LabelWidth && x <= LabelWidth + columns)
                {
                    var g = new StreamGeometry();
                    using (var gc = g.Open())
                    {
                        gc.BeginFigure(new Point(x - 5, top + RulerHeight - 8), true);
                        gc.LineTo(new Point(x + 5, top + RulerHeight - 8));
                        gc.LineTo(new Point(x, top + RulerHeight - 1));
                        gc.EndFigure(true);
                    }
                    ctx.DrawGeometry(GraphicObjectsCache.GetBrush(Colors.White), null, g);
                }
            }
        }

        void RenderChannels(DrawingContext ctx, IStreamCaptureStore st, long stored, long total, int columns, double plotTop, double plotBottom)
        {
            int c = st.ChannelCount;
            double rowH = RowHeight();
            double margin = Math.Max(2, Math.Min(10, rowH / 5));
            var b = canvas.Bounds;

            //Values under the pointer
            int? cursorValue = null;
            if (pointer is Point pp && HitTest(pp) == Area.Plot)
            {
                long s = (long)Math.Floor(SampleAtX(pp.X));
                if (s >= 0 && s < stored)
                    cursorValue = st.GetSample(s);
                else if (s >= stored && s < total && stored > 0)
                    cursorValue = st.GetSample(stored - 1); //RLE live: level unchanged since the last record
            }

            for (int k = 0; k < c; k++)
            {
                double top = plotTop + k * rowH;
                var bg = AnalyzerColors.BgChannelColors[k % 2];
                ctx.FillRectangle(GraphicObjectsCache.GetBrush(bg), new Rect(0, top, b.Width, rowH));

                bool selected = k == SelectedChannel;
                if (selected)
                    ctx.FillRectangle(GraphicObjectsCache.GetBrush(Color.FromArgb(90, SelectedColor.R, SelectedColor.G, SelectedColor.B)), new Rect(0, top, LabelWidth, rowH));

                var color = ChannelColor(k);
                if (rowH >= 9)
                {
                    double fs = Math.Min(12, rowH * 0.7);
                    ctx.FillRectangle(GraphicObjectsCache.GetBrush(color), new Rect(4, top + rowH / 2 - Math.Min(5, rowH / 3), 4, Math.Min(10, rowH / 1.5)));
                    var ft = Text(ChannelName(k), fs, selected ? Colors.White : TextColor, selected);
                    ctx.DrawText(ft, new Point(13, top + (rowH - ft.Height) / 2));
                    if (cursorValue is int cv)
                    {
                        var vt = Text(((cv >> k) & 1).ToString(), fs, ((cv >> k) & 1) != 0 ? color : DimText, true);
                        ctx.DrawText(vt, new Point(LabelWidth - vt.Width - 8, top + (rowH - vt.Height) / 2));
                    }
                }
            }

            ctx.DrawLine(GraphicObjectsCache.GetPen(Color.FromRgb(60, 60, 60), 1), new Point(LabelWidth - 0.5, plotTop), new Point(LabelWidth - 0.5, plotBottom));

            //Beyond the end of the data
            double xEnd = XOfSample(total);
            if (xEnd < LabelWidth + columns)
                ctx.FillRectangle(GraphicObjectsCache.GetBrush(Color.FromArgb(120, 0, 0, 0)), new Rect(Math.Max(LabelWidth, xEnd), plotTop, LabelWidth + columns - Math.Max(LabelWidth, xEnd), plotBottom - plotTop));

            using (ctx.PushClip(new Rect(LabelWidth, plotTop, columns + 1, plotBottom - plotTop)))
            {
                if (VisibleSamples < columns * 2.0)
                    RenderExact(ctx, st, stored, total, rowH, margin, plotTop);
                else
                    RenderDecimated(ctx, st, stored, total, columns, rowH, margin, plotTop);
            }
        }

        void RenderExact(DrawingContext ctx, IStreamCaptureStore st, long stored, long total, double rowH, double margin, double plotTop)
        {
            LastFrameExact = true;
            LastExactEdges.Clear();
            int c = st.ChannelCount;

            long first = Math.Max(0, (long)Math.Floor(viewStart) - 1);
            long end = Math.Min(stored, (long)Math.Ceiling(ViewEnd) + 1);
            var runs = new List<(uint v, long s, long l)>();
            if (end > first)
                st.ForEachRun(first, end - first, (v, s, l) => runs.Add((v, s, l)));
            //RLE live: the last level lasts until "now"
            if (total > stored && stored > 0 && end >= stored)
            {
                uint lastV = runs.Count > 0 ? runs[^1].v : (uint)st.GetSample(stored - 1);
                runs.Add((lastV, stored, total - stored));
            }
            if (runs.Count == 0)
                return;

            for (int k = 0; k < c; k++)
            {
                double top = plotTop + k * rowH;
                double yHi = top + margin, yLo = top + rowH - margin;
                var pen = GraphicObjectsCache.GetPen(ChannelColor(k), 1.5);
                var g = new StreamGeometry();
                using (var gc = g.Open())
                {
                    int level = (int)((runs[0].v >> k) & 1);
                    double x = XOfSample(runs[0].s);
                    gc.BeginFigure(new Point(x, level != 0 ? yHi : yLo), false);
                    for (int i = 1; i < runs.Count; i++)
                    {
                        int l = (int)((runs[i].v >> k) & 1);
                        if (l == level)
                            continue;
                        x = XOfSample(runs[i].s);
                        gc.LineTo(new Point(x, level != 0 ? yHi : yLo));
                        gc.LineTo(new Point(x, l != 0 ? yHi : yLo));
                        level = l;
                        LastExactEdges.Add((runs[i].s, k));
                    }
                    var last = runs[^1];
                    gc.LineTo(new Point(XOfSample(last.s + last.l), level != 0 ? yHi : yLo));
                    gc.EndFigure(false);
                }
                ctx.DrawGeometry(null, pen, g);
            }
        }

        void RenderDecimated(DrawingContext ctx, IStreamCaptureStore st, long stored, long total, int columns, double rowH, double margin, double plotTop)
        {
            LastFrameExact = false;
            int c = st.ChannelCount;

            //Fixed bucket grid: bucket j = [j*spp, (j+1)*spp); column 0 shows bucket floor(viewStart/spp)
            long firstBucket = (long)Math.Floor(viewStart / spp);
            double frac = viewStart / spp - firstBucket;
            int count = columns + 1;
            var act = GetBuckets(st, firstBucket, count, total, out int stride);

            //RLE live: no record since the last change means the level did not change: extend it to "now"
            if (total > stored && stored > 0)
            {
                act = (byte[])act.Clone();
                int last = st.GetSample(stored - 1);
                int b0 = (int)Math.Max(0, Math.Floor(stored / spp) - firstBucket);
                int b1 = (int)Math.Min(count - 1, Math.Floor((total - 1) / spp) - firstBucket);
                for (int j = b0; j <= b1; j++)
                    for (int k = 0; k < c; k++)
                        act[k * stride + j] |= (byte)(((last >> k) & 1) != 0 ? 2 : 1);
            }

            LastActivity = act;
            LastColumns = stride;
            LastActivityStart = firstBucket * spp;
            LastActivitySpp = spp;

            for (int k = 0; k < c; k++)
            {
                double top = plotTop + k * rowH;
                double yHi = top + margin, yLo = top + rowH - margin;
                var color = ChannelColor(k);
                var pen = GraphicObjectsCache.GetPen(color, 1.5);
                var barPen = GraphicObjectsCache.GetPen(Color.FromArgb(230, color.R, color.G, color.B), 1);

                var lines = new StreamGeometry();
                var bars = new StreamGeometry();
                using (var g = lines.Open())
                using (var gb = bars.Open())
                {
                    int prev = 0;
                    bool open = false;
                    int offset = k * stride;
                    for (int col = 0; col < count; col++)
                    {
                        int f = act[offset + col];
                        double x = LabelWidth + col - frac;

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
                            gb.BeginFigure(new Point(x + 0.5, yHi), false);
                            gb.LineTo(new Point(x + 0.5, yLo));
                            gb.EndFigure(false);
                            prev = 3;
                            continue;
                        }

                        double y = f == 2 ? yHi : yLo;
                        if (!open)
                        {
                            if (prev != 0 && prev != 3 && prev != f)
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
                ctx.DrawGeometry(null, barPen, bars);
                ctx.DrawGeometry(null, pen, lines);
            }
        }

        void RenderMarkers(DrawingContext ctx, IStreamCaptureStore st, double plotTop, double plotBottom)
        {
            double left = LabelWidth, right = LabelWidth + Columns;

            if (MarkerA is long a && MarkerB is long b)
            {
                double xa = Math.Clamp(XOfSample(Math.Min(a, b)), left, right), xb = Math.Clamp(XOfSample(Math.Max(a, b)), left, right);
                if (xb > xa)
                    ctx.FillRectangle(GraphicObjectsCache.GetBrush(Color.FromArgb(26, 120, 200, 255)), new Rect(xa, plotTop, xb - xa, plotBottom - plotTop));
            }

            void Marker(long? m, string name, Color color)
            {
                if (m is not long s)
                    return;
                double x = Math.Round(XOfSample(s)) + 0.5;
                if (x < left || x > right + 1)
                    return;
                ctx.DrawLine(GraphicObjectsCache.GetPen(color, 1), new Point(x, OverviewHeight), new Point(x, plotBottom));
                var ft = Text(name, 11, Colors.Black, true);
                var r = new Rect(x - ft.Width / 2 - 3, OverviewHeight + RulerHeight - 15, ft.Width + 6, 14);
                ctx.FillRectangle(GraphicObjectsCache.GetBrush(color), r, 2);
                ctx.DrawText(ft, new Point(r.X + 3, r.Y));
            }

            Marker(MarkerA, "A", MarkerAColor);
            Marker(MarkerB, "B", MarkerBColor);

            //Pointer cursor
            if (pointer is Point p && HitTest(p) == Area.Plot)
            {
                var dash = new DashStyle(new double[] { 3, 3 }, 0);
                ctx.DrawLine(GraphicObjectsCache.GetPen(Color.FromArgb(150, 255, 255, 255), 1, dash), new Point(Math.Round(p.X) + 0.5, plotTop), new Point(Math.Round(p.X) + 0.5, plotBottom));
            }
        }

        void RenderInfo(DrawingContext ctx, IStreamCaptureStore st, long total, Rect b)
        {
            double top = b.Height - InfoHeight;
            ctx.FillRectangle(GraphicObjectsCache.GetBrush(PanelBackground), new Rect(0, top, b.Width, InfoHeight));
            double rate = st.SampleRate;
            double x = 8;

            void Item(string s, Color color)
            {
                var ft = Text(s, 12, color);
                ctx.DrawText(ft, new Point(x, top + (InfoHeight - ft.Height) / 2));
                x += ft.Width + 18;
            }

            double res = Math.Max(1, VisibleSamples / 1000) / rate;
            Item(follow ? "● Following" : $"View {FormatSeconds(viewStart / rate, res)} – {FormatSeconds(Math.Min(total, ViewEnd) / rate, res)}  ({FormatDuration(VisibleSamples / rate)})", follow ? Color.FromRgb(80, 220, 80) : TextColor);

            if (pointer is Point p && HitTest(p) == Area.Plot)
            {
                double s = SampleAtX(p.X);
                Item($"Cursor {FormatSeconds(s / rate, Math.Max(1, spp) / rate)}  (#{Math.Max(0, (long)Math.Floor(s)):n0})", Colors.White);
            }

            if (MarkerA is long a)
                Item($"A {FormatSeconds(a / rate, 1 / rate)}", MarkerAColor);
            if (MarkerB is long mb)
                Item($"B {FormatSeconds(mb / rate, 1 / rate)}", MarkerBColor);
            if (MarkerA is long a2 && MarkerB is long b2)
            {
                long ds = Math.Abs(b2 - a2);
                double dt = ds / rate;
                Item($"Δt = {FormatDuration(dt)}  ({ds:n0} samples)" + (ds > 0 ? $"   1/Δt = {FormatFrequency(1 / dt)}" : ""), Colors.White);
            }

            if (SelectedChannel >= 0 && SelectedChannel < st.ChannelCount)
                Item($"Edges: {ChannelName(SelectedChannel)}", Color.FromRgb(150, 180, 230));
        }

        #endregion

        #region Formatting

        public static double NiceStep(double raw)
        {
            if (raw <= 0 || double.IsNaN(raw) || double.IsInfinity(raw))
                return 1;
            double mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            double n = raw / mag;
            double step = n < 1.5 ? 1 : n < 3.5 ? 2 : n < 7.5 ? 5 : 10;
            return step * mag;
        }

        static int Decimals(double resolution)
        {
            if (resolution <= 0)
                return 0;
            return Math.Clamp((int)Math.Ceiling(-Math.Log10(resolution) - 1e-9), 0, 12);
        }

        /// <summary>Ruler label for time t (s) with ticks of `tick` s; seconds once the view reaches 1 s.</summary>
        public static string FormatTick(double t, double tick, double viewEnd)
        {
            if (Math.Abs(t) < tick * 1e-6)
                t = 0;
            if (viewEnd >= 1)
                return t.ToString("F" + Math.Min(9, Decimals(tick)), CultureInfo.InvariantCulture) + " s";
            double unit = viewEnd >= 1e-3 ? 1e-3 : viewEnd >= 1e-6 ? 1e-6 : 1e-9;
            string name = unit == 1e-3 ? "ms" : unit == 1e-6 ? "µs" : "ns";
            return (t / unit).ToString("F" + Decimals(tick / unit), CultureInfo.InvariantCulture) + " " + name;
        }

        /// <summary>Time (s) with a resolution: seconds with enough decimals, or ms/µs/ns below 1 s.</summary>
        public static string FormatSeconds(double t, double resolution = 0)
        {
            if (resolution <= 0)
                resolution = Math.Max(Math.Abs(t) / 1000, 1e-9);
            if (Math.Abs(t) >= 1)
                return t.ToString("F" + Math.Min(9, Decimals(resolution)), CultureInfo.InvariantCulture) + " s";
            if (t == 0)
                return "0 s";
            double a = Math.Abs(t);
            double unit = a >= 1e-3 ? 1e-3 : a >= 1e-6 ? 1e-6 : 1e-9;
            string name = unit == 1e-3 ? "ms" : unit == 1e-6 ? "µs" : "ns";
            return (t / unit).ToString("F" + Math.Min(6, Decimals(resolution / unit)), CultureInfo.InvariantCulture) + " " + name;
        }

        /// <summary>Duration with 6 significant digits in a readable unit.</summary>
        public static string FormatDuration(double dt)
        {
            double a = Math.Abs(dt);
            if (a == 0) return "0 s";
            (double unit, string name) = a >= 1 ? (1.0, "s") : a >= 1e-3 ? (1e-3, "ms") : a >= 1e-6 ? (1e-6, "µs") : (1e-9, "ns");
            double v = dt / unit;
            int dec = Math.Clamp(5 - (int)Math.Floor(Math.Log10(Math.Abs(v))), 0, 6);
            return v.ToString("F" + dec, CultureInfo.InvariantCulture) + " " + name;
        }

        public static string FormatFrequency(double f)
        {
            (double unit, string name) = f >= 1e6 ? (1e6, "MHz") : f >= 1e3 ? (1e3, "kHz") : (1.0, "Hz");
            double v = f / unit;
            int dec = Math.Clamp(4 - (int)Math.Floor(Math.Log10(Math.Max(1e-12, Math.Abs(v)))), 0, 6);
            return v.ToString("F" + dec, CultureInfo.InvariantCulture) + " " + name;
        }

        #endregion

        /// <summary>The drawing surface; all state and logic live in the StreamView.</summary>
        sealed class StreamCanvas : Control
        {
            readonly StreamView owner;

            public StreamCanvas(StreamView owner)
            {
                this.owner = owner;
                ClipToBounds = true;
                Cursor = new Cursor(StandardCursorType.Cross);
            }

            public override void Render(DrawingContext context) => owner.RenderCanvas(context);
            protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); owner.CanvasPointerPressed(e); }
            protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); owner.CanvasPointerMoved(e); }
            protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); owner.CanvasPointerReleased(e); }
            protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); owner.CanvasPointerExited(); }
            protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); owner.CanvasWheel(e); }
        }
    }
}
