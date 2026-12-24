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

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(File.Exists(store2.FilePath));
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
    }
}
