using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LogicAnalyzer.Controls;
using SharedDriver;
using Xunit.Abstractions;
using static UITests.TestSupport;

namespace UITests
{
    /// <summary>
    /// Frame cost of the stream view on long streams: the work per frame must not depend on the stream length.
    /// Times are the view's Render (store queries + geometry); "wall" also includes the headless raster of the window.
    /// </summary>
    public class StreamViewPerformanceTests
    {
        const double LimitMs = 100;
        readonly ITestOutputHelper output;

        public StreamViewPerformanceTests(ITestOutputHelper output) { this.output = output; }

        static (Window window, StreamView view) Host(IStreamCaptureStore store)
        {
            var view = new StreamView();
            var window = new Window { Width = 1600, Height = 900, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            view.Store = store;
            view.EnterNavigation();
            Frame(window);
            return (window, view);
        }

        /// <summary>Renders one frame, returns (render ms, wall ms).</summary>
        static (double render, double wall) Measure(Window window, StreamView view)
        {
            var sw = Stopwatch.StartNew();
            Frame(window);
            return (view.LastRenderMilliseconds, sw.Elapsed.TotalMilliseconds);
        }

        List<(string name, double render, double wall)> RunScenario(Window window, StreamView view, long burstAt, long total, double rate)
        {
            var results = new List<(string, double, double)>();
            void M(string name)
            {
                var (r, w) = Measure(window, view);
                results.Add((name, r, w));
                output.WriteLine($"{name,-40} render {r,7:0.0} ms   wall {w,7:0.0} ms   {(view.LastFrameExact ? "exact" : "decimated")}");
            }

            view.ZoomToFit();
            M("fit (first frame)");
            view.InvalidateCaches();
            M("fit (no cache)");
            view.Redraw();
            M("fit (cached)");

            foreach (var window_s in new[] { 60.0, 1.0, 0.01, 0.0005 })
            {
                view.ShowRange(burstAt - window_s * rate / 4, burstAt + window_s * rate * 3 / 4);
                M($"window {StreamView.FormatDuration(window_s)} at a burst");
            }

            view.ShowRange(burstAt - 20, burstAt + 20);
            M("deep zoom (40 samples)");

            //Pan at 1 s per screen: only the new columns are computed
            view.ShowRange(burstAt, burstAt + rate);
            M("pan start (1 s window)");
            for (int i = 0; i < 10; i++)
            {
                view.PanPixels(37);
                M($"pan +37 px #{i}");
            }

            //Wheel zoom from the whole stream to the deepest level around the burst: every step recomputes
            view.ZoomToFit();
            Frame(window);
            int steps = 0;
            while (view.VisibleSamples > StreamView.MinVisibleSamples * 1.01 && steps < 200)
            {
                view.ZoomAt(view.XOfSample(burstAt), 0.8);
                M($"wheel zoom step {steps++}");
            }
            return results;
        }

        [AvaloniaFact]
        public void OneHourRle_20MSps_Bursts_FramesAreFast()
        {
            //1 h at 20 MS/s, 8 channels: a burst of 1000 short runs every 0.25 s on channels 0-3, idle in between
            const double rate = 20_000_000;
            long total = (long)(3600 * rate);
            long period = (long)(0.25 * rate);
            var store = new RleCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 20_000_000, Mode = StreamMode.Rle });
            store.OnRate(new StreamRate(200_000_000, 10));
            var build = Stopwatch.StartNew();
            var rnd = new Random(1);
            var chunk = new List<StreamRun>(200_000);
            long pos = 0, fed = 0;
            uint v = 0;
            while (pos < total)
            {
                long burstLen = 0;
                for (int i = 0; i < 1000; i++)
                {
                    v = (v + 1 + (uint)rnd.Next(3)) & 0x0F;
                    int len = rnd.Next(1, 40);
                    chunk.Add(new StreamRun(v, len));
                    burstLen += len;
                }
                long idle = Math.Min(period - burstLen, total - pos - burstLen);
                v = 0;
                chunk.Add(new StreamRun(0, Math.Max(1, idle)));
                pos += burstLen + Math.Max(1, idle);
                if (chunk.Count > 190_000)
                {
                    store.OnRuns(chunk.ToArray(), fed);
                    fed = pos;
                    chunk.Clear();
                }
            }
            store.OnRuns(chunk.ToArray(), fed);
            store.OnCompleted(StreamEndReason.HostStop, store.SampleCount, null);
            output.WriteLine($"RLE store: {store.SampleCount:n0} samples ({store.Duration:0} s), {store.RecordCount:n0} records ({store.ByteCount / 1048576.0:0} MiB), built in {build.Elapsed.TotalSeconds:0.0} s");

            var (window, view) = Host(store);
            long burstAt = 7200 * period + 100; //30 min
            var results = RunScenario(window, view, burstAt, store.SampleCount, rate);
            window.Close();
            store.Dispose();

            var slow = results.Where(r => r.render > LimitMs).ToList();
            Assert.True(slow.Count == 0, "slow frames: " + string.Join(", ", slow.Select(s => $"{s.name} {s.render:0} ms")));
        }

        [AvaloniaFact]
        public void Raw300MB_FramesAreFast()
        {
            //300 MB raw, 8 channels at 20 MS/s (15 s): every 1M samples a 4000 sample burst, constant in between
            const double rate = 20_000_000;
            const int chunkSamples = 4 << 20;
            long total = 300L << 20;
            var store = new StreamCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 20_000_000, Mode = StreamMode.Raw });
            store.OnRate(new StreamRate(200_000_000, 10));
            var build = Stopwatch.StartNew();
            var payload = new byte[chunkSamples]; //one byte per sample at 8 channels
            for (long s0 = 0; s0 < total; s0 += chunkSamples)
            {
                for (int i = 0; i < chunkSamples; i++)
                {
                    long s = s0 + i;
                    long inBurst = s % 1_000_000;
                    payload[i] = inBurst < 4000 ? (byte)((s >> 2) & 0x0F) : (byte)0x80;
                }
                store.OnSamples(payload, s0, chunkSamples);
            }
            store.OnCompleted(StreamEndReason.HostStop, total, null);
            output.WriteLine($"Raw store: {store.SampleCount:n0} samples ({store.Duration:0.0} s), {store.ByteCount / 1048576.0:0} MiB, built in {build.Elapsed.TotalSeconds:0.0} s");

            var (window, view) = Host(store);
            var results = RunScenario(window, view, 150_000_000 + 1000, total, rate);
            window.Close();
            store.Dispose();

            var slow = results.Where(r => r.render > LimitMs).ToList();
            Assert.True(slow.Count == 0, "slow frames: " + string.Join(", ", slow.Select(s => $"{s.name} {s.render:0} ms")));
        }
    }
}
