using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using SharedDriver;

namespace UITests
{
    /// <summary>Recorded streams used by the UI tests, and frame helpers.</summary>
    public static class TestSupport
    {
        public static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

        /// <summary>Reads an RLE file (CLCapture / Save raw format: 32-bit records, first-run correction already applied).</summary>
        public static List<StreamRun> ReadRleRuns(string file, int channelCount)
        {
            var d = File.ReadAllBytes(file);
            uint mask = (1u << channelCount) - 1;
            var runs = new List<StreamRun>(d.Length / 4);
            for (int i = 0; i + 4 <= d.Length; i += 4)
            {
                uint w = BitConverter.ToUInt32(d, i);
                runs.Add(new StreamRun(w & mask, (w >> channelCount) + 1));
            }
            return runs;
        }

        public static RleCaptureStore StoreFromRuns(IList<StreamRun> runs, int channelCount, uint sysClock, uint cyclesPerSample)
        {
            var store = new RleCaptureStore(new StreamSession { ChannelCount = channelCount, Frequency = (int)(sysClock / cyclesPerSample), Mode = StreamMode.Rle });
            store.OnRate(new StreamRate(sysClock, cyclesPerSample));
            store.OnRuns(runs.ToArray(), 0);
            store.OnCompleted(StreamEndReason.HostStop, store.SampleCount, null);
            return store;
        }

        /// <summary>
        /// The user's recording: 16 channels at 2 MHz, 80,110,602 samples, ~800 edges on CH3-CH10/CH16 between 13 s and
        /// 39.8 s, CH2 held high. The file's run lengths sum to TotalSamples (no virtual first sample left).
        /// </summary>
        public static RleCaptureStore LoadUserNoise(out List<StreamRun> runs)
        {
            runs = ReadRleRuns(FixturePath("user_noise_16ch_2MHz.rle.bin"), 16);
            var store = StoreFromRuns(runs, 16, 200_000_000, 100);
            Assert.Equal(80_110_602, store.SampleCount);
            return store;
        }

        /// <summary>Every change in the runs: sample index and changed channel bits.</summary>
        public static List<(long sample, uint changed)> Edges(IList<StreamRun> runs)
        {
            var edges = new List<(long, uint)>();
            long pos = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                if (i > 0 && runs[i].Value != runs[i - 1].Value)
                    edges.Add((pos, runs[i].Value ^ runs[i - 1].Value));
                pos += runs[i].Length;
            }
            return edges;
        }

        public static async Task PumpUntil(Window window, Func<bool> condition, double timeoutSeconds)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.Elapsed.TotalSeconds > timeoutSeconds)
                    throw new TimeoutException("Condition not reached");
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                window.CaptureRenderedFrame();
                await Task.Delay(15);
            }
        }

        public static async Task Pump(Window window, double seconds)
        {
            var sw = Stopwatch.StartNew();
            await PumpUntil(window, () => sw.Elapsed.TotalSeconds >= seconds, seconds + 5);
        }

        /// <summary>Runs the jobs and renders one frame.</summary>
        public static Avalonia.Media.Imaging.WriteableBitmap? Frame(Window window)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            return window.CaptureRenderedFrame();
        }

        /// <summary>Saves a frame when LA_UITEST_SCREENSHOTS points to a directory.</summary>
        public static void SaveScreenshot(Window window, string name)
        {
            var dir = Environment.GetEnvironmentVariable("LA_UITEST_SCREENSHOTS");
            if (string.IsNullOrEmpty(dir))
                return;
            Directory.CreateDirectory(dir);
            Frame(window)?.Save(Path.Combine(dir, name + ".png"));
        }

        /// <summary>Number of bright pixels (max RGB component above 110) in column x between y0 and y1 of a frame.</summary>
        public static int LitPixels(Avalonia.Media.Imaging.WriteableBitmap bmp, int x, int y0, int y1)
        {
            using var fb = bmp.Lock();
            int n = 0;
            for (int y = Math.Max(0, y0); y < Math.Min(fb.Size.Height, y1); y++)
            {
                int px = Marshal.ReadInt32(fb.Address + y * fb.RowBytes + x * 4);
                int r = (px >> 16) & 0xFF, g = (px >> 8) & 0xFF, b = px & 0xFF;
                if (Math.Max(r, Math.Max(g, b)) > 110)
                    n++;
            }
            return n;
        }
    }
}
