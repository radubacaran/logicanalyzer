using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LogicAnalyzer;
using LogicAnalyzer.Controls;
using LogicAnalyzer.Dialogs;
using SharedDriver;

[assembly: AvaloniaTestApplication(typeof(UITests.TestAppBuilder))]

namespace UITests
{
    public class TestAppBuilder
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    /// <summary>
    /// Headless run of the real main window against the streaming emulator: connect, stream, live view rendering,
    /// stop, load a window into the regular viewer.
    /// </summary>
    public class StreamingUITests
    {
        static async Task PumpUntil(Window window, Func<bool> condition, double timeoutSeconds, bool render = true)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.Elapsed.TotalSeconds > timeoutSeconds)
                    throw new TimeoutException("Condition not reached");
                Dispatcher.UIThread.RunJobs();
                if (render)
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    window.CaptureRenderedFrame();
                }
                await Task.Delay(15);
            }
        }

        static async Task Pump(Window window, double seconds)
        {
            var sw = Stopwatch.StartNew();
            await PumpUntil(window, () => sw.Elapsed.TotalSeconds >= seconds, seconds + 5);
        }

        /// <summary>Saves a frame when LA_UITEST_SCREENSHOTS points to a directory.</summary>
        static void SaveScreenshot(Window window, string name)
        {
            var dir = Environment.GetEnvironmentVariable("LA_UITEST_SCREENSHOTS");
            if (string.IsNullOrEmpty(dir))
                return;
            Directory.CreateDirectory(dir);
            window.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
        }

        static T Control<T>(Window w, string name) where T : Control => w.FindControl<T>(name) ?? throw new Exception($"{name} not found");

        [AvaloniaFact]
        public async Task MainWindow_StreamsFromEmulator_AndLoadsResult()
        {
            Environment.SetEnvironmentVariable("LOGICANALYZER_EMULATOR", "1");

            var window = new MainWindow { Width = 1280, Height = 800 };
            window.Show();
            window.ShowStreamResultDialog = false;
            Dispatcher.UIThread.RunJobs();

            //Select the emulator port and connect, like a user would
            var ddPorts = Control<ComboBox>(window, "ddPorts");
            var items = ((System.Collections.IEnumerable)ddPorts.ItemsSource!).Cast<object>().ToList();
            var emu = items.First(i => (string?)i.GetType().GetProperty("Port")!.GetValue(i) == MainWindow.StreamEmulatorPortName);
            ddPorts.SelectedItem = emu;

            var btnOpenClose = Control<Button>(window, "btnOpenClose");
            var btnStream = Control<Button>(window, "btnStream");
            btnOpenClose.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => btnStream.IsEnabled, 10);

            var result = await window.StartStreaming(new StreamSession { FirstChannel = 0, ChannelCount = 8, Frequency = 1_000_000, TestPattern = false });
            Assert.Equal(StreamError.None, result);

            var pnlStream = Control<Grid>(window, "pnlStream");
            var grdContent = Control<Grid>(window, "grdContent");
            var streamView = Control<StreamLiveView>(window, "streamView");
            Assert.True(pnlStream.IsVisible);
            Assert.False(grdContent.IsVisible);
            Assert.Equal("Stop stream", btnStream.Content);

            //Run ~2.5 s with rendering, then check live stats were updated
            var renderSw = Stopwatch.StartNew();
            int frames = 0;
            await PumpUntil(window, () => { frames++; return renderSw.Elapsed.TotalSeconds > 2.5; }, 10);
            var store = window.CurrentStreamStore!;
            Assert.True(store.SampleCount > 1_500_000, $"samples {store.SampleCount}");
            Assert.Contains("samples", Control<TextBlock>(window, "lblStreamSamples").Text);
            Assert.EndsWith("MS/s", Control<TextBlock>(window, "lblStreamRate").Text);
            Assert.True(streamView.Bounds.Width > 100);
            SaveScreenshot(window, "streaming");

            //Different time windows render fine too
            foreach (var w in new[] { 0.001, 0.1, 10.0 })
            {
                streamView.WindowSeconds = w;
                await Pump(window, 0.1);
            }

            bool finished = false;
            window.StreamFinished += (s, e) => finished = true;

            //Stop with the same button
            btnStream.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => finished, 10);

            Assert.True(store.IsCompleted);
            Assert.Equal(StreamEndReason.HostStop, store.EndReason);
            Assert.Equal("Stream", btnStream.Content);
            Assert.True(grdContent.IsVisible);

            //Load a window into the regular viewer
            await window.LoadStreamWindow(store, 1000, 200_000);
            await Pump(window, 0.3);

            var session = (CaptureSession)typeof(MainWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Assert.Equal(200_000, session.TotalSamples);
            Assert.Equal(8, session.CaptureChannels.Length);
            Assert.Equal(1_000_000, session.Frequency);
            for (int i = 0; i < 1000; i++)
            {
                uint v = StreamEmulatorDriver.PatternValue(1000 + i, 8, false);
                for (int k = 0; k < 8; k++)
                    Assert.Equal((byte)((v >> k) & 1), session.CaptureChannels[k].Samples![i]);
            }

            var sampleViewer = Control<SampleViewer>(window, "sampleViewer");
            Assert.True(sampleViewer.VisibleSamples > 0);
            SaveScreenshot(window, "loaded");

            //A second stream (with simulated overflow) shows the banner and still yields valid data
            var emuDriver = (StreamEmulatorDriver)typeof(MainWindow).GetField("driver", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            emuDriver.OverflowAfterSeconds = 0.5;
            finished = false;
            Assert.Equal(StreamError.None, await window.StartStreaming(new StreamSession { FirstChannel = 4, ChannelCount = 4, Frequency = 500_000, TestPattern = true }));
            await PumpUntil(window, () => finished, 10);
            var store2 = window.CurrentStreamStore!;
            Assert.Equal(StreamEndReason.Overflow, store2.EndReason);
            var banner = Control<Border>(window, "brdStreamBanner");
            Assert.True(banner.IsVisible);
            Assert.Contains("overflow", Control<TextBlock>(window, "lblStreamBanner").Text!, StringComparison.OrdinalIgnoreCase);
            await Pump(window, 0.2);
            SaveScreenshot(window, "overflow");
            Assert.True(store.FilePath != store2.FilePath && !File.Exists(store.FilePath)); //previous stream released

            //Change-only (RLE) stream of the sparse test pattern at a non integer divider (3 MHz → 200 MHz / 67)
            emuDriver.OverflowAfterSeconds = null;
            finished = false;
            Assert.Equal(StreamError.None, await window.StartStreaming(new StreamSession { ChannelCount = 1, Frequency = 3_000_000, Source = StreamSource.Sparse, Mode = StreamMode.Rle }));
            var rleSw = Stopwatch.StartNew();
            await PumpUntil(window, () => rleSw.Elapsed.TotalSeconds > 1.5, 10);
            var store3 = window.CurrentStreamStore!;
            Assert.Equal(StreamMode.Rle, store3.Mode);
            Assert.Equal(new StreamRate(200_000_000, 67), store3.Rate);
            Assert.Contains("change-only", Control<TextBlock>(window, "lblStreamSettings").Text);
            Assert.Contains("2,985,075 Hz", Control<TextBlock>(window, "lblStreamSettings").Text);
            Assert.Contains("records/s", Control<TextBlock>(window, "lblStreamRate").Text);
            Assert.Contains("records", Control<TextBlock>(window, "lblStreamSamples").Text);
            Assert.True(store3.GetLiveSampleCount() >= store3.SampleCount);
            streamView.WindowSeconds = 0.0001; //zoomed in: individual runs
            await Pump(window, 0.1);
            SaveScreenshot(window, "rle_streaming");
            streamView.WindowSeconds = 2;
            await Pump(window, 0.1);

            btnStream.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => finished, 10);
            Assert.Equal(StreamEndReason.HostStop, store3.EndReason);
            Assert.Null(store3.EndError);
            Assert.True(store3.SampleCount > 2_000_000, $"samples {store3.SampleCount}");

            //Every run of the stored stream follows the pattern
            var checker = new SparsePatternChecker();
            long pos = 0;
            store3.ForEachRun(0, store3.SampleCount, (v, st, l) => { checker.CheckRuns(new[] { new StreamRun(v, l) }, pos); pos += l; });
            checker.Finish();
            Assert.Equal(0, checker.ErrorCount);

            //Load a window of the RLE stream into the regular viewer
            await window.LoadStreamWindow(store3, 500, 100_000);
            await Pump(window, 0.3);
            session = (CaptureSession)typeof(MainWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Assert.Equal(100_000, session.TotalSamples);
            Assert.Single(session.CaptureChannels);
            Assert.Equal(2_985_075, session.Frequency);
            var expected = store3.GetChannelSamples(0, 500, 100_000);
            Assert.Equal(expected, session.CaptureChannels[0].Samples);
            SaveScreenshot(window, "rle_loaded");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(File.Exists(store2.FilePath));
            Assert.False(File.Exists(store3.FilePath));
        }

        [AvaloniaFact]
        public void StreamDialog_LimitsFrequencyByBandwidth()
        {
            using var drv = new StreamEmulatorDriver { EmulatedMaxBytesPerSecond = 1_000_000, EmulatedMaxFrequency = 5_000_000 };
            var dlg = new StreamDialog();
            dlg.Initialize(drv, drv.GetStreamInfo());
            dlg.Show();
            Dispatcher.UIThread.RunJobs();

            var nud = dlg.FindControl<NumericUpDown>("nudFrequency")!;
            var cnt = dlg.FindControl<ComboBox>("ddChannelCount")!;
            var accept = dlg.FindControl<Button>("btnAccept")!;
            var bw = dlg.FindControl<TextBlock>("lblBandwidth")!;

            dlg.FindControl<ComboBox>("ddMode")!.SelectedIndex = 0; //raw (RLE is the default)
            Dispatcher.UIThread.RunJobs();
            cnt.SelectedItem = 16;
            nud.Value = 500_000;
            Dispatcher.UIThread.RunJobs();
            Assert.True(accept.IsEnabled);
            Assert.Contains("1.000 MB/s of 1.000 MB/s", bw.Text);

            nud.Value = 500_001;
            Dispatcher.UIThread.RunJobs();
            Assert.False(accept.IsEnabled);

            cnt.SelectedItem = 1;
            nud.Value = 5_000_000;
            Dispatcher.UIThread.RunJobs();
            Assert.True(accept.IsEnabled);

            //Channel block must fit: from channel 20 only 1, 2, 4 channels fit (24 channels)
            dlg.FindControl<ComboBox>("ddFirstChannel")!.SelectedIndex = 19;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new[] { 1, 2, 4 }, ((IEnumerable<int>)cnt.ItemsSource!).ToArray());
            dlg.Close();
        }

        [AvaloniaFact]
        public void StreamDialog_Rle_DefaultAndLimits()
        {
            using var drv = new StreamEmulatorDriver { EmulatedMaxBytesPerSecond = 1_000_000, EmulatedMaxFrequency = 5_000_000, EmulatedRleMaxFrequency = 16_000_000 };
            var dlg = new StreamDialog();
            dlg.Initialize(drv, drv.GetStreamInfo());
            dlg.Show();
            Dispatcher.UIThread.RunJobs();

            var mode = dlg.FindControl<ComboBox>("ddMode")!;
            var src = dlg.FindControl<ComboBox>("ddSource")!;
            var nud = dlg.FindControl<NumericUpDown>("nudFrequency")!;
            var cnt = dlg.FindControl<ComboBox>("ddChannelCount")!;
            var accept = dlg.FindControl<Button>("btnAccept")!;
            var bw = dlg.FindControl<TextBlock>("lblBandwidth")!;

            //RLE by default when supported; the limit is STREAMRLEMAXFREQ for any channel count
            Assert.Equal(StreamMode.Rle, dlg.Mode);
            cnt.SelectedItem = 16;
            nud.Value = 16_000_000;
            Dispatcher.UIThread.RunJobs();
            Assert.True(accept.IsEnabled);
            Assert.Contains("250,000 edges/s", bw.Text);
            Assert.Contains("overflow", bw.Text);
            nud.Value = 16_000_001;
            Dispatcher.UIThread.RunJobs();
            Assert.False(accept.IsEnabled);

            //Counter is not offered in RLE; sparse forces one channel
            var sources = ((IEnumerable<string>)src.ItemsSource!).ToArray();
            Assert.DoesNotContain(sources, x => x.Contains("counter"));
            src.SelectedItem = sources.First(x => x.Contains("sparse"));
            nud.Value = 1_000_000;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new[] { 1 }, ((IEnumerable<int>)cnt.ItemsSource!).ToArray());
            Assert.Equal(StreamSource.Sparse, dlg.Source);
            Assert.True(accept.IsEnabled);

            //Raw mode offers the counter again
            mode.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(((IEnumerable<string>)src.ItemsSource!), x => x.Contains("counter"));
            Assert.Equal(StreamSource.Sparse, dlg.Source);
            dlg.Close();

            //No RLE support: raw only
            using var old = new StreamEmulatorDriver { EmulatedRleMaxFrequency = 0 };
            var dlg2 = new StreamDialog();
            dlg2.Initialize(old, old.GetStreamInfo());
            dlg2.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(StreamMode.Raw, dlg2.Mode);
            Assert.False(dlg2.FindControl<ComboBox>("ddMode")!.IsEnabled);
            dlg2.Close();
        }

        [AvaloniaFact]
        public async Task ResultDialog_LoadButton_ShowsSignalsInViewer()
        {
            Environment.SetEnvironmentVariable("LOGICANALYZER_EMULATOR", "1");

            var window = new MainWindow { Width = 1280, Height = 800 };
            window.Show();
            window.ShowStreamResultDialog = true;
            Dispatcher.UIThread.RunJobs();

            var ddPorts = Control<ComboBox>(window, "ddPorts");
            var items = ((System.Collections.IEnumerable)ddPorts.ItemsSource!).Cast<object>().ToList();
            ddPorts.SelectedItem = items.First(i => (string?)i.GetType().GetProperty("Port")!.GetValue(i) == MainWindow.StreamEmulatorPortName);
            var btnStream = Control<Button>(window, "btnStream");
            Control<Button>(window, "btnOpenClose").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => btnStream.IsEnabled, 10);

            Assert.Equal(StreamError.None, await window.StartStreaming(new StreamSession { ChannelCount = 1, Frequency = 3_000_000, Source = StreamSource.Sparse, Mode = StreamMode.Rle }));
            await Pump(window, 1.0);

            //Stop like the user: the result dialog opens, then press "Load"
            btnStream.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            StreamResultDialog? dlg = null;
            await PumpUntil(window, () => (dlg = window.OwnedWindows.OfType<StreamResultDialog>().FirstOrDefault()) != null, 10);
            SaveScreenshot(dlg!, "result_dialog");
            Control<Button>(dlg!, "btnLoad").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => !window.OwnedWindows.Any(), 10);
            await Pump(window, 0.5);
            SaveScreenshot(window, "dialog_loaded");

            var session = (CaptureSession)typeof(MainWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Assert.True(session.TotalSamples > 100_000, $"loaded {session.TotalSamples}");
            var ch = session.CaptureChannels[0].Samples!;
            Assert.Contains((byte)1, ch);
            Assert.Contains((byte)0, ch);

            //The viewer shows the start of the loaded window with samples visible
            var viewer = Control<SampleViewer>(window, "sampleViewer");
            Assert.True(viewer.VisibleSamples > 0, $"visible {viewer.VisibleSamples}");
            Assert.True(Control<Grid>(window, "grdContent").IsVisible);
        }

        /// <summary>Opt-in hardware test: set LA_REAL_PORT=/dev/ttyACMx (a real device with streaming firmware).</summary>
        [AvaloniaFact]
        public async Task RealDevice_ResultDialog_LoadButton()
        {
            var port = Environment.GetEnvironmentVariable("LA_REAL_PORT");
            if (string.IsNullOrEmpty(port))
                return;
            var srcName = Environment.GetEnvironmentVariable("LA_REAL_SOURCE") ?? "Sparse";
            var src = Enum.Parse<StreamSource>(srcName);

            var window = new MainWindow { Width = 1280, Height = 800 };
            window.Show();
            window.ShowStreamResultDialog = true;
            Dispatcher.UIThread.RunJobs();

            var ddPorts = Control<ComboBox>(window, "ddPorts");
            var items = ((System.Collections.IEnumerable)ddPorts.ItemsSource!).Cast<object>().ToList();
            ddPorts.SelectedItem = items.First(i => (string?)i.GetType().GetProperty("Port")!.GetValue(i) == port);
            var btnStream = Control<Button>(window, "btnStream");
            Control<Button>(window, "btnOpenClose").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => btnStream.IsEnabled, 15);

            var sess = src == StreamSource.Pins
                ? new StreamSession { FirstChannel = 0, ChannelCount = 8, Frequency = 1_000_000, Source = src, Mode = StreamMode.Rle }
                : new StreamSession { ChannelCount = 1, Frequency = 5_000_000, Source = src, Mode = StreamMode.Rle };
            Assert.Equal(StreamError.None, await window.StartStreaming(sess));
            await Pump(window, 2.0);
            SaveScreenshot(window, "real_streaming");

            btnStream.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            StreamResultDialog? dlg = null;
            await PumpUntil(window, () => (dlg = window.OwnedWindows.OfType<StreamResultDialog>().FirstOrDefault()) != null, 15);
            SaveScreenshot(dlg!, "real_result_dialog");
            Control<Button>(dlg!, "btnLoad").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => !window.OwnedWindows.Any(), 15);
            await Pump(window, 0.5);
            SaveScreenshot(window, "real_loaded");

            var session = (CaptureSession)typeof(MainWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Console.WriteLine($"REAL: loaded {session.TotalSamples} samples, {session.CaptureChannels.Length} channels, freq {session.Frequency}");
            foreach (var c in session.CaptureChannels)
                Console.WriteLine($"REAL: ch{c.ChannelNumber} ones={c.Samples!.Count(x => x != 0)}");
            Control<Button>(window, "btnOpenClose").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        [AvaloniaFact]
        public void ResultDialog_DefaultWindow_StartsAtActivity()
        {
            //100M samples at 20 MHz: idle, a burst of edges around sample 30M, then idle until the end
            var store = new RleCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 20_000_000, Mode = StreamMode.Rle });
            store.OnRate(new StreamRate(200_000_000, 10));
            var runs = new List<StreamRun> { new StreamRun(0, 30_000_000) };
            for (int i = 0; i < 1000; i++)
                runs.Add(new StreamRun((i & 1) == 0 ? 5u : 0u, 100));
            runs.Add(new StreamRun(0, 100_000_000 - 30_000_000 - 100_000 + 1));
            runs[0] = new StreamRun(0, 30_000_001); //first run carries the virtual sample
            store.OnRuns(runs.ToArray(), 0);
            store.OnCompleted(StreamEndReason.HostStop, store.SampleCount, null);

            var dlg = new StreamResultDialog();
            dlg.Initialize(store);
            var start = (double)dlg.FindControl<NumericUpDown>("nudStart")!.Value!;
            Assert.InRange(start * 20_000_000, 29_000_000, 30_000_000);
            Assert.Contains("Signal changes between", dlg.FindControl<TextBlock>("lblWindow")!.Text);

            //Constant stream: start at 0 and say so
            var flat = new RleCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 1_000_000, Mode = StreamMode.Rle });
            flat.OnRate(new StreamRate(200_000_000, 200));
            flat.OnRuns(new[] { new StreamRun(0, 5_000_001) }, 0);
            flat.OnCompleted(StreamEndReason.HostStop, flat.SampleCount, null);
            var dlg2 = new StreamResultDialog();
            dlg2.Initialize(flat);
            Assert.Equal(0m, dlg2.FindControl<NumericUpDown>("nudStart")!.Value);
            Assert.Contains("(all low)", dlg2.FindControl<TextBlock>("lblWindow")!.Text);
            store.Dispose(); flat.Dispose();
        }

        [AvaloniaFact]
        public async Task LoadedWindow_ViewOpensAtFirstEdge()
        {
            //Idle for 5M samples, then one edge on channel 3: the viewer (max 10k samples on screen) must show the edge
            var store = new RleCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 2_000_000, Mode = StreamMode.Rle });
            store.OnRate(new StreamRate(200_000_000, 100));
            store.OnRuns(new[] { new StreamRun(0, 5_000_001), new StreamRun(4, 3_000_000) }, 0);
            store.OnCompleted(StreamEndReason.HostStop, store.SampleCount, null);

            var window = new MainWindow { Width = 1280, Height = 800 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            await window.LoadStreamWindow(store, 4_000_000, 2_000_000); //edge is 1M samples into the window
            await Pump(window, 0.3);

            var viewer = Control<SampleViewer>(window, "sampleViewer");
            Assert.InRange(1_000_000, viewer.FirstSample, viewer.FirstSample + viewer.VisibleSamples - 1);
            store.Dispose();
        }
    }
}
