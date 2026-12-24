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
            var streamView = Control<StreamView>(window, "streamView");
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

            //Follow mode: the right edge is "now"; different zoom levels render fine and keep following
            Assert.True(streamView.Follow);
            Assert.InRange(streamView.VisibleSamples / store.SampleRate, 1.9, 2.1); //default 2 s window
            foreach (var f in new[] { 0.0005, 100.0, 0.05 })
            {
                streamView.ZoomAt(StreamView.LabelWidth + 100, f);
                await Pump(window, 0.1);
                Assert.True(streamView.Follow);
                Assert.InRange(streamView.ViewEnd, store.SampleCount - store.SampleRate * 0.3, store.SampleCount + store.SampleRate * 0.3);
            }

            bool finished = false;
            window.StreamFinished += (s, e) => finished = true;

            //Stop with the same button
            btnStream.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => finished, 10);

            Assert.True(store.IsCompleted);
            Assert.Equal(StreamEndReason.HostStop, store.EndReason);
            Assert.Equal("Stream", btnStream.Content);

            //Saleae-like: the stream view stays, in navigation mode, zoomed to fit the whole stream
            await Pump(window, 0.2);
            Assert.True(pnlStream.IsVisible);
            Assert.False(grdContent.IsVisible);
            Assert.False(streamView.Follow);
            Assert.Equal(0, streamView.ViewStart);
            Assert.InRange(streamView.VisibleSamples, store.SampleCount * 0.999, store.SampleCount * 1.001);
            Assert.Contains("Stopped", Control<TextBlock>(window, "lblStreamState").Text);
            Assert.Contains($"{store.SampleCount:n0} samples", Control<TextBlock>(window, "lblStreamSamples").Text);
            Assert.Contains("1,000,000.000 Hz", Control<TextBlock>(window, "lblStreamRate").Text);
            Assert.True(Control<Button>(window, "btnStreamAnalyze").IsEnabled);
            SaveScreenshot(window, "stopped_fit");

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
            Assert.True(grdContent.IsVisible);
            Assert.False(pnlStream.IsVisible);
            SaveScreenshot(window, "loaded");

            //Back to the stream view
            var btnBack = Control<Button>(window, "btnBackToStream");
            Assert.True(btnBack.IsVisible);
            btnBack.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Pump(window, 0.1);
            Assert.True(pnlStream.IsVisible);
            Assert.False(grdContent.IsVisible);
            Assert.Same(store, streamView.Store);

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
            streamView.ZoomAt(StreamView.LabelWidth, 1e-9); //zoomed in to the limit: individual runs, still following
            await Pump(window, 0.1);
            Assert.True(streamView.LastFrameExact);
            Assert.True(streamView.Follow);
            SaveScreenshot(window, "rle_streaming");
            streamView.ZoomAt(StreamView.LabelWidth, 1e9);
            await Pump(window, 0.1);
            Assert.False(streamView.LastFrameExact);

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
        public async Task Stop_KeepsStreamView_AnalyzeVisibleRange_ShowsSignalsInViewer()
        {
            Environment.SetEnvironmentVariable("LOGICANALYZER_EMULATOR", "1");

            var window = new MainWindow { Width = 1280, Height = 800 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var ddPorts = Control<ComboBox>(window, "ddPorts");
            var items = ((System.Collections.IEnumerable)ddPorts.ItemsSource!).Cast<object>().ToList();
            ddPorts.SelectedItem = items.First(i => (string?)i.GetType().GetProperty("Port")!.GetValue(i) == MainWindow.StreamEmulatorPortName);
            var btnStream = Control<Button>(window, "btnStream");
            Control<Button>(window, "btnOpenClose").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => btnStream.IsEnabled, 10);

            Assert.Equal(StreamError.None, await window.StartStreaming(new StreamSession { ChannelCount = 1, Frequency = 3_000_000, Source = StreamSource.Sparse, Mode = StreamMode.Rle }));
            Assert.False(Control<Button>(window, "btnStreamAnalyze").IsEnabled); //only after the stop
            await Pump(window, 1.0);

            //Stop like the user: no dialog, the panel stays in navigation mode
            bool finished = false;
            window.StreamFinished += (s, e) => finished = true;
            btnStream.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => finished, 10);
            await Pump(window, 0.2);
            Assert.Empty(window.OwnedWindows);
            var view = Control<StreamView>(window, "streamView");
            var store = window.CurrentStreamStore!;
            Assert.True(Control<Grid>(window, "pnlStream").IsVisible);
            Assert.InRange(view.VisibleSamples, store.SampleCount * 0.999, store.SampleCount * 1.001);
            Assert.Contains("Signal changes from", Control<TextBlock>(window, "lblStreamSettings").Text);

            //Zoom to 200k samples, analyze them
            view.ShowRange(1000, 201_000);
            await Pump(window, 0.1);
            Control<Button>(window, "btnStreamAnalyze").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => Control<Grid>(window, "grdContent").IsVisible, 10);
            await Pump(window, 0.3);
            SaveScreenshot(window, "analyzed");

            var session = (CaptureSession)typeof(MainWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            var (first, count) = view.GetVisibleRange();
            Assert.InRange(first, 999, 1001);
            Assert.Equal(count, session.TotalSamples);
            Assert.Equal(store.GetChannelSamples(0, first, (int)count), session.CaptureChannels[0].Samples);

            var viewer = Control<SampleViewer>(window, "sampleViewer");
            Assert.True(viewer.VisibleSamples > 0, $"visible {viewer.VisibleSamples}");
            Assert.False(Control<Grid>(window, "pnlStream").IsVisible);

            //File > Last stream returns to the stream view, at the same place
            var mnu = Control<MenuItem>(window, "mnuStreamResult");
            Assert.True(mnu.IsEnabled);
            mnu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Pump(window, 0.1);
            Assert.True(Control<Grid>(window, "pnlStream").IsVisible);
            Assert.InRange(view.ViewStart, 999, 1001);
            window.Close();
        }

        /// <summary>Opt-in hardware test: set LA_REAL_PORT=/dev/ttyACMx (a real device with streaming firmware).</summary>
        [AvaloniaFact]
        public async Task RealDevice_StreamView_AnalyzeVisibleRange()
        {
            var port = Environment.GetEnvironmentVariable("LA_REAL_PORT");
            if (string.IsNullOrEmpty(port))
                return;
            var srcName = Environment.GetEnvironmentVariable("LA_REAL_SOURCE") ?? "Sparse";
            var src = Enum.Parse<StreamSource>(srcName);
            var seconds = double.TryParse(Environment.GetEnvironmentVariable("LA_REAL_SECONDS"), out var sec) ? sec : 2.0;

            var window = new MainWindow { Width = 1280, Height = 800 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var ddPorts = Control<ComboBox>(window, "ddPorts");
            var items = ((System.Collections.IEnumerable)ddPorts.ItemsSource!).Cast<object>().ToList();
            ddPorts.SelectedItem = items.First(i => (string?)i.GetType().GetProperty("Port")!.GetValue(i) == port);
            var btnStream = Control<Button>(window, "btnStream");
            Control<Button>(window, "btnOpenClose").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => btnStream.IsEnabled, 15);

            var sess = src == StreamSource.Pins
                ? new StreamSession { FirstChannel = 0, ChannelCount = 16, Frequency = 2_000_000, Source = src, Mode = StreamMode.Rle }
                : new StreamSession { ChannelCount = 1, Frequency = 5_000_000, Source = src, Mode = StreamMode.Rle };
            Assert.Equal(StreamError.None, await window.StartStreaming(sess));
            await Pump(window, seconds);
            SaveScreenshot(window, "real_streaming");

            bool finished = false;
            window.StreamFinished += (s, e) => finished = true;
            btnStream.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUntil(window, () => finished, 15);
            await Pump(window, 0.5);
            SaveScreenshot(window, "real_stopped_fit");

            var view = Control<StreamView>(window, "streamView");
            var store = window.CurrentStreamStore!;
            Console.WriteLine($"REAL: {store.SampleCount} samples, {store.RecordCount} records; {Control<TextBlock>(window, "lblStreamSettings").Text}");
            if (view.GoToEdge(true, true))
            {
                await Pump(window, 0.3);
                SaveScreenshot(window, "real_first_edge");
                Console.WriteLine($"REAL: first edge at {view.NavigationPosition}");
            }

            Assert.True(await window.AnalyzeVisibleRange(true));
            await Pump(window, 0.5);
            SaveScreenshot(window, "real_analyzed");
            var session = (CaptureSession)typeof(MainWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Console.WriteLine($"REAL: loaded {session.TotalSamples} samples, {session.CaptureChannels.Length} channels, freq {session.Frequency}");
            Control<Button>(window, "btnOpenClose").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        [AvaloniaFact]
        public async Task Summary_ReportsActivitySpan_OrConstantChannels()
        {
            //100M samples at 20 MHz: idle, a burst of edges at sample 30M, then idle until the end
            var store = new RleCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 20_000_000, Mode = StreamMode.Rle });
            store.OnRate(new StreamRate(200_000_000, 10));
            var runs = new List<StreamRun> { new StreamRun(0, 30_000_000) };
            for (int i = 0; i < 1000; i++)
                runs.Add(new StreamRun((i & 1) == 0 ? 5u : 0u, 100));
            runs.Add(new StreamRun(0, 100_000_000 - 30_000_000 - 100_000));
            store.OnRuns(runs.ToArray(), 0);
            store.OnCompleted(StreamEndReason.HostStop, store.SampleCount, null);

            var window = new MainWindow { Width = 1280, Height = 800 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.ShowFinishedStream(store);
            var settings = Control<TextBlock>(window, "lblStreamSettings");
            await PumpUntil(window, () => !string.IsNullOrEmpty(settings.Text), 5);
            Assert.Equal("Signal changes from 1.500 s to 1.504995 s", settings.Text);
            Assert.Contains("100,000,000 samples", Control<TextBlock>(window, "lblStreamSamples").Text);
            Assert.Equal("5.000 s", Control<TextBlock>(window, "lblStreamElapsed").Text);

            //Constant stream: say which channels sit high, so a pin tied high is not mistaken for "nothing connected"
            var flat = new RleCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 1_000_000, Mode = StreamMode.Rle });
            flat.OnRate(new StreamRate(200_000_000, 200));
            flat.OnRuns(new[] { new StreamRun(2, 5_000_000) }, 0);
            flat.OnCompleted(StreamEndReason.HostStop, flat.SampleCount, null);
            window.ShowFinishedStream(flat);
            await PumpUntil(window, () => settings.Text?.Contains("constant") == true, 5);
            Assert.Contains("(high: channel 2; the rest low)", settings.Text);
            Assert.False(File.Exists(store.FilePath)); //replaced stream released
            window.Close();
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
