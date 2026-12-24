using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LogicAnalyzer;
using LogicAnalyzer.Controls;
using SharedDriver;
using static UITests.TestSupport;

namespace UITests
{
    /// <summary>The whole-stream view after a stop, on the user's real recording (16 channels, 2 MHz, 40 s, edges from 13 s).</summary>
    public class StreamViewTests
    {
        const double Rate = 2_000_000;

        static (MainWindow window, StreamView view) Open(RleCaptureStore store)
        {
            var window = new MainWindow { Width = 1600, Height = 1000 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.ShowFinishedStream(store);
            var view = window.FindControl<StreamView>("streamView")!;
            Frame(window);
            Frame(window);
            return (window, view);
        }

        static Point ToWindow(Window window, StreamView view, Point p) => view.TranslatePoint(p, window)!.Value;

        static void Click(Window window, StreamView view, Point p, MouseButton button = MouseButton.Left)
        {
            var wp = ToWindow(window, view, p);
            window.MouseMove(wp);
            window.MouseDown(wp, button);
            window.MouseUp(wp, button);
            Frame(window);
        }

        static void Key(Window window, Key key, RawInputModifiers mods = RawInputModifiers.None)
        {
            window.KeyPress(key, mods, PhysicalKey.None, null);
            window.KeyRelease(key, mods, PhysicalKey.None, null);
            Frame(window);
        }

        static CaptureSession Session(MainWindow w) =>
            (CaptureSession)typeof(MainWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;

        [AvaloniaFact]
        public async Task ZoomToFit_ShowsActivityInTheRightTimeSpans()
        {
            var store = LoadUserNoise(out var runs);
            var edges = Edges(runs);
            var (window, view) = Open(store);
            await Pump(window, 0.2);
            SaveScreenshot(window, "fixture_fit");

            Assert.Equal(0, view.ViewStart);
            Assert.InRange(view.VisibleSamples, store.SampleCount * 0.999, store.SampleCount * 1.001);
            Assert.False(view.LastFrameExact);

            int stride = view.LastColumns;
            double spp = view.LastActivitySpp;
            var act = view.LastActivity;
            int columns = view.Columns;
            double firstToggle = double.MaxValue, lastToggle = 0;

            for (int k = 0; k < 16; k++)
            {
                var chEdges = edges.Where(e => ((e.changed >> k) & 1) != 0).Select(e => e.sample).ToArray();
                for (int col = 0; col < columns; col++)
                {
                    double s0 = view.LastActivityStart + col * spp, s1 = s0 + spp;
                    if (s0 >= store.SampleCount)
                        break;
                    byte f = act[k * stride + col];
                    bool inside = chEdges.Any(e => e > s0 + 1 && e < s1 - 1);
                    bool near = chEdges.Any(e => e >= s0 - spp / 2 - 2 && e <= s1 + spp / 2 + 2);
                    if (inside)
                        Assert.True(f == 3, $"CH{k + 1} col {col}: edge inside but flag {f}");
                    if (f == 3)
                    {
                        Assert.True(near, $"CH{k + 1} col {col}: toggling without an edge nearby");
                        firstToggle = Math.Min(firstToggle, s0 / Rate);
                        lastToggle = Math.Max(lastToggle, s1 / Rate);
                    }
                    if (k == 1)
                        Assert.Equal(2, f); //CH2 held high for the whole recording
                }
            }

            //Activity only between 13 s and 39.8 s, and it reaches both ends
            Assert.InRange(firstToggle, 13.017875 - 2 * spp / Rate, 13.017875);
            Assert.InRange(lastToggle, 39.7914685, 39.7914685 + 2 * spp / Rate);

            //Pixels: a toggling column of CH3 is a vertical bar, an idle column (t = 5 s) a flat line
            var frame = Frame(window)!;
            var row = view.ChannelRowBounds(2);
            int y0 = (int)ToWindow(window, view, row.TopLeft).Y, y1 = (int)ToWindow(window, view, row.BottomLeft).Y;
            int busyCol = Enumerable.Range(0, columns).First(c => act[2 * stride + c] == 3);
            int idleCol = (int)(5 * Rate / spp);
            int xBusy = (int)ToWindow(window, view, new Point(StreamView.LabelWidth + busyCol + 0.5, 0)).X;
            int xIdle = (int)ToWindow(window, view, new Point(StreamView.LabelWidth + idleCol + 0.5, 0)).X;
            Assert.True(LitPixels(frame, xBusy, y0, y1) > (y1 - y0) / 2, $"busy column lit {LitPixels(frame, xBusy, y0, y1)} of {y1 - y0}");
            Assert.InRange(LitPixels(frame, xIdle, y0, y1), 1, 3);
            window.Close();
        }

        [AvaloniaFact]
        public async Task ZoomIn_At13s_ShowsExactEdges()
        {
            var store = LoadUserNoise(out var runs);
            var edges = Edges(runs);
            long e0 = edges[0].sample;
            Assert.Equal(26_035_750, e0);
            var (window, view) = Open(store);

            //Wheel zoom around 13.0179 s from the whole stream down to a few hundred samples
            var p = new Point(view.XOfSample(e0), view.ChannelRowBounds(5).Center.Y);
            var wp = ToWindow(window, view, p);
            window.MouseMove(wp);
            for (int i = 0; i < 80 && view.VisibleSamples > 1000; i++)
            {
                window.MouseWheel(ToWindow(window, view, new Point(view.XOfSample(e0), p.Y)), new Vector(0, 1));
                Frame(window);
            }
            Assert.True(view.VisibleSamples <= 1000, $"visible {view.VisibleSamples}");
            Assert.InRange(e0, view.ViewStart, view.ViewEnd); //the zoom kept the edge under the pointer
            await Pump(window, 0.1);
            Assert.True(view.LastFrameExact);
            SaveScreenshot(window, "fixture_zoom_13s");

            //Exactly the recorded edges in the visible range, at their sample positions
            var expected = new List<(long, int)>();
            foreach (var e in edges.Where(e => e.sample > view.ViewStart && e.sample < view.ViewEnd))
                for (int k = 0; k < 16; k++)
                    if (((e.changed >> k) & 1) != 0)
                        expected.Add((e.sample, k));
            Assert.NotEmpty(expected);
            Assert.Equal(expected.OrderBy(x => x).ToList(), view.LastExactEdges.Where(e => e.sample > view.ViewStart && e.sample < view.ViewEnd).OrderBy(x => x).ToList());

            //The first edge is a vertical line in its channel's row
            int ch = Enumerable.Range(0, 16).First(k => ((edges[0].changed >> k) & 1) != 0);
            var row = view.ChannelRowBounds(ch);
            var frame = Frame(window)!;
            int x = (int)ToWindow(window, view, new Point(view.XOfSample(e0), 0)).X;
            int y0 = (int)ToWindow(window, view, row.TopLeft).Y, y1 = (int)ToWindow(window, view, row.BottomLeft).Y;
            Assert.True(Math.Max(LitPixels(frame, x, y0, y1), LitPixels(frame, x - 1, y0, y1)) > (y1 - y0) / 2);

            //Deepest zoom: ~20 samples across
            view.ZoomAt(view.XOfSample(e0), 1e-6);
            await Pump(window, 0.1);
            Assert.InRange(view.VisibleSamples, 19, 21);
            SaveScreenshot(window, "fixture_zoom_max");

            //A burst at an intermediate zoom (decimated)
            view.ShowRange(e0 - 20_000, e0 + 180_000);
            await Pump(window, 0.1);
            Assert.False(view.LastFrameExact);
            SaveScreenshot(window, "fixture_burst_100ms");
            window.Close();
        }

        [AvaloniaFact]
        public async Task EdgeNavigation_FromStart_LandsAtFirstEdge()
        {
            var store = LoadUserNoise(out var runs);
            var edges = Edges(runs);
            var (window, view) = Open(store);
            Assert.Equal(0, view.NavigationPosition);

            //"Any ▶" from the start of the stream
            window.FindControl<Button>("btnStreamNextAny")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Pump(window, 0.1);
            Assert.Equal(edges[0].sample, view.NavigationPosition);
            Assert.InRange(edges[0].sample, view.ViewStart, view.ViewEnd);
            Assert.True(view.LastFrameExact);
            Assert.Contains(view.LastExactEdges, e => e.sample == edges[0].sample);
            SaveScreenshot(window, "fixture_first_edge");

            //Select CH3 by clicking its label, then Right/Left walk its edges
            Click(window, view, new Point(40, view.ChannelRowBounds(2).Center.Y));
            Assert.Equal(2, view.SelectedChannel);
            var ch3 = edges.Where(e => ((e.changed >> 2) & 1) != 0).Select(e => e.sample).ToList();
            long expectedNext = ch3.First(s => s > edges[0].sample);
            Key(window, Avalonia.Input.Key.Right);
            Assert.Equal(expectedNext, view.NavigationPosition);
            Key(window, Avalonia.Input.Key.Right);
            Assert.Equal(ch3.First(s => s > expectedNext), view.NavigationPosition);
            Key(window, Avalonia.Input.Key.Left);
            Assert.Equal(expectedNext, view.NavigationPosition);

            //Shift+Right: next edge on any channel
            Key(window, Avalonia.Input.Key.Right, RawInputModifiers.Shift);
            Assert.Equal(edges.First(e => e.sample > expectedNext).sample, view.NavigationPosition);

            //Last edge of the stream, then nothing further
            view.NavigationPosition = store.SampleCount - 1;
            view.CenterOn(store.SampleCount - 1);
            Assert.True(view.GoToEdge(false, true));
            Assert.Equal(edges[^1].sample, view.NavigationPosition);
            Assert.False(view.GoToEdge(true, true));
            await Pump(window, 0.1);
            window.Close();
        }

        [AvaloniaFact]
        public async Task Markers_SnapToEdges_AndShowDeltaT()
        {
            var store = LoadUserNoise(out var runs);
            var edges = Edges(runs);
            var (window, view) = Open(store);

            //Two consecutive CH3 edges
            var ch3 = edges.Where(e => ((e.changed >> 2) & 1) != 0).Select(e => e.sample).ToList();
            long e1 = ch3[0], e2 = ch3[1];
            long gap = e2 - e1;
            view.ShowRange(e1 - gap / 2, e2 + gap / 2);
            await Pump(window, 0.1);

            double y = view.ChannelRowBounds(2).Center.Y;
            Click(window, view, new Point(view.XOfSample(e1) + 3, y)); //a few pixels off: snaps to the edge
            Assert.Equal(e1, view.MarkerA);
            Assert.Null(view.MarkerB);
            Click(window, view, new Point(view.XOfSample(e2) - 3, y));
            Assert.Equal(e2, view.MarkerB);
            Assert.Equal(gap / Rate, view.MarkerDeltaSeconds!.Value, 12);
            window.MouseMove(ToWindow(window, view, new Point(view.XOfSample((e1 + e2) / 2.0), y)));
            await Pump(window, 0.1);
            SaveScreenshot(window, "fixture_markers");

            //Away from any edge: no snapping, the sample under the pointer
            double xFree = view.XOfSample(e1 + gap / 3.0);
            Click(window, view, new Point(xFree, y));
            Assert.Null(view.MarkerB);
            Assert.InRange(view.MarkerA!.Value, (long)view.SampleAtX(xFree) - 1, (long)view.SampleAtX(xFree) + 1);

            //Right click clears
            Click(window, view, new Point(xFree, y), MouseButton.Right);
            Assert.Null(view.MarkerA);

            //Drag pans
            double start = view.ViewStart;
            var a = ToWindow(window, view, new Point(600, y));
            var b = ToWindow(window, view, new Point(400, y));
            window.MouseDown(a, MouseButton.Left);
            window.MouseMove(b);
            window.MouseUp(b, MouseButton.Left);
            Frame(window);
            Assert.Equal(start + 200 * view.SamplesPerPixel, view.ViewStart, 3);
            Assert.Null(view.MarkerA); //a drag places no marker
            window.Close();
        }

        [AvaloniaFact]
        public async Task AnalyzeVisibleRange_LoadsThatRangeWithItsEdges()
        {
            var store = LoadUserNoise(out var runs);
            var edges = Edges(runs);
            var (window, view) = Open(store);
            long e0 = edges[0].sample;

            view.ShowRange(e0 - 1000, e0 + 400_000);
            await Pump(window, 0.1);
            var (first, count) = view.GetVisibleRange();
            Assert.True(await window.AnalyzeVisibleRange());
            await Pump(window, 0.3);
            SaveScreenshot(window, "fixture_analyzed");

            var session = Session(window);
            Assert.Equal(count, session.TotalSamples);
            Assert.Equal(16, session.CaptureChannels.Length);
            Assert.Equal(2_000_000, session.Frequency);
            var expected = store.GetSamples(first, (int)count);
            for (int k = 0; k < 16; k++)
                Assert.Equal(expected[k], session.CaptureChannels[k].Samples);
            int transitions = 0;
            foreach (var ch in session.CaptureChannels)
                for (int i = 1; i < ch.Samples!.Length; i++)
                    if (ch.Samples[i] != ch.Samples[i - 1]) transitions++;
            int expectedTransitions = edges.Where(e => e.sample > first && e.sample < first + count).Sum(e => System.Numerics.BitOperations.PopCount(e.changed));
            Assert.True(expectedTransitions > 0);
            Assert.Equal(expectedTransitions, transitions);
            Assert.True(window.FindControl<Grid>("grdContent")!.IsVisible);

            //Back to the stream; a range above the limit loads only its first part
            window.FindControl<Button>("btnBackToStream")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Pump(window, 0.1);
            Assert.True(window.FindControl<Grid>("pnlStream")!.IsVisible);
            window.MaxStreamLoadSamples = 1_000_000;
            view.ZoomToFit();
            Assert.False(await window.AnalyzeVisibleRange(false));
            Assert.True(window.FindControl<Grid>("pnlStream")!.IsVisible);
            view.ShowRange(e0, e0 + 5_000_000);
            Assert.True(await window.AnalyzeVisibleRange(true));
            session = Session(window);
            Assert.Equal(1_000_000, session.TotalSamples);
            Assert.Equal(store.GetChannelSamples(9, (long)view.ViewStart, 1_000_000), session.CaptureChannels[9].Samples);
            window.Close();
        }
    }
}
