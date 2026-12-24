using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LogicAnalyzer.Dialogs;
using LogicAnalyzer.Extensions;
using SharedDriver;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LogicAnalyzer
{
    /// <summary>
    /// Continuous streaming ("Saleae-like") support for the main window: Stream button, live rolling view,
    /// status/overflow banner, and loading of the result (or a window of it) into the regular viewer.
    /// </summary>
    public partial class MainWindow
    {
        public const string StreamEmulatorPortName = "Stream emulator";

        /// <summary>Set LOGICANALYZER_EMULATOR=1 (or pass --stream-emulator) to list the software streaming device.</summary>
        static bool StreamEmulatorEnabled =>
            Environment.GetEnvironmentVariable("LOGICANALYZER_EMULATOR") == "1" ||
            Environment.GetCommandLineArgs().Contains("--stream-emulator");

        StreamInfo? streamInfo;
        StreamCaptureStore? streamStore;      //running stream
        StreamCaptureStore? lastStreamStore;  //finished stream kept for loading/saving
        DispatcherTimer? streamTimer;
        readonly Stopwatch streamWatch = new Stopwatch();
        long streamLastSamples;
        double streamLastTime;
        double streamLastStatsTime = -1;
        bool streamStopping;

        /// <summary>Raised on the UI thread after a stream finished and the UI was restored (used by tests).</summary>
        public event EventHandler? StreamFinished;

        bool IsStreamRunning => streamStore != null;

        /// <summary>The running or last finished stream (used by tests).</summary>
        public StreamCaptureStore? CurrentStreamStore => streamStore ?? lastStreamStore;

        /// <summary>If false, the result dialog is not shown when a stream ends (automation/tests).</summary>
        public bool ShowStreamResultDialog { get; set; } = true;

        void InitializeStreaming()
        {
            btnStream.Click += btnStream_Click;
            mnuStreamResult.Click += MnuStreamResult_Click;

            //~30 fps: redraw the live view only, cheap stats update a few times per second
            //(the callback constructor would start the timer right away)
            streamTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(33) };
            streamTimer.Tick += StreamTimer_Tick;
        }

        async Task UpdateStreamAvailability()
        {
            streamInfo = null;
            btnStream.IsEnabled = false;

            var drv = driver;
            if (drv == null)
                return;

            try
            {
                streamInfo = await Task.Run(() => drv.GetStreamInfo());
            }
            catch
            {
                streamInfo = StreamInfo.Unsupported;
            }

            bool supported = streamInfo?.Supported == true && driver == drv;
            btnStream.IsEnabled = supported;
            ToolTip.SetTip(btnStream, supported
                ? $"Continuous streaming: up to {streamInfo!.MaxBytesPerSecond / 1e6:0.00} MB/s, {streamInfo.MaxFrequency:n0} Hz"
                : "This device/firmware does not support streaming (USB connection and streaming firmware required)");
        }

        private async void btnStream_Click(object? sender, RoutedEventArgs e)
        {
            if (IsStreamRunning)
            {
                StopStreaming();
                return;
            }

            if (driver == null)
                return;

            var info = streamInfo ?? driver.GetStreamInfo();
            if (!info.Supported)
            {
                await this.ShowError("Streaming not supported", "The connected device does not support continuous streaming.");
                return;
            }

            var dlg = new StreamDialog();
            dlg.Initialize(driver, info);

            if (!await dlg.ShowDialog<bool>(this) || dlg.SelectedSettings == null)
                return;

            await StartStreaming(dlg.SelectedSettings);
        }

        /// <summary>Starts a stream with the given settings (public for automation/tests).</summary>
        public async Task<StreamError> StartStreaming(StreamSession settings)
        {
            if (driver == null)
                return StreamError.HardwareError;

            if (IsStreamRunning)
                return StreamError.Busy;

            StreamCaptureStore store;

            try
            {
                store = new StreamCaptureStore(settings);
            }
            catch (Exception ex)
            {
                await this.ShowError("Error", $"Cannot create the temporary stream file: {ex.Message}");
                return StreamError.HardwareError;
            }

            store.Completed += StreamStore_Completed;
            tmrPower.Change(Timeout.Infinite, Timeout.Infinite);

            var drv = driver;
            var error = await Task.Run(() => drv.StartStream(settings, store));

            if (error != StreamError.None)
            {
                store.Completed -= StreamStore_Completed;
                store.Dispose();
                tmrPower.Change(30000, Timeout.Infinite);
                await ShowStreamError(error);
                return error;
            }

            //A new stream replaces the previous one
            lastStreamStore?.Dispose();
            lastStreamStore = null;
            mnuStreamResult.IsEnabled = false;

            streamStore = store;
            streamStopping = false;
            EnterStreamingUI(settings);
            return StreamError.None;
        }

        /// <summary>Requests the running stream to stop; the UI updates when the device confirms (END).</summary>
        public void StopStreaming()
        {
            if (!IsStreamRunning || streamStopping)
                return;

            streamStopping = true;
            lblStreamState.Text = "Stopping...";
            lblStreamState.Foreground = Avalonia.Media.Brushes.Orange;
            btnStream.IsEnabled = false;
            btnAbort.IsEnabled = false;

            var drv = driver;
            Task.Run(() => drv?.StopStream());
        }

        void EnterStreamingUI(StreamSession settings)
        {
            grdContent.IsVisible = false;
            grdMarker.IsVisible = false;
            scrSamplePos.IsVisible = false;
            samplePreviewer.IsVisible = false;
            pnlStream.IsVisible = true;
            brdStreamBanner.IsVisible = false;

            lblStreamState.Text = "● Streaming";
            lblStreamState.Foreground = Avalonia.Media.Brushes.LimeGreen;
            lblStreamSettings.Text = $"Channels {settings.FirstChannel + 1}-{settings.FirstChannel + settings.ChannelCount} @ {settings.Frequency:n0} Hz" +
                $" ({StreamInfo.GetBandwidth(settings.Frequency, settings.ChannelCount) / 1e6:0.000} MB/s){(settings.TestPattern ? ", test pattern" : "")}";
            lblStreamElapsed.Text = "0.0 s";
            lblStreamSamples.Text = "0 samples";
            lblStreamRate.Text = "";

            streamView.ChannelNames = null;
            streamView.Store = streamStore;

            btnStream.Content = "Stop stream";
            btnStream.IsEnabled = true;
            btnCapture.IsEnabled = false;
            btnRepeat.IsEnabled = false;
            btnOpenClose.IsEnabled = false;
            btnAbort.IsEnabled = true;
            mnuSettings.IsEnabled = false;
            mnuOpen.IsEnabled = false;
            mnuNew.IsEnabled = false;

            streamWatch.Restart();
            streamLastSamples = 0;
            streamLastTime = 0;
            streamLastStatsTime = -1;
            streamTimer?.Start();
        }

        void StreamTimer_Tick(object? sender, EventArgs e)
        {
            var store = streamStore;
            if (store == null)
                return;

            streamView.Refresh();

            double t = streamWatch.Elapsed.TotalSeconds;
            if (t - streamLastStatsTime < 0.25)
                return;
            streamLastStatsTime = t;
            UpdateStreamStats(store, t);
        }

        void UpdateStreamStats(StreamCaptureStore store, double t)
        {
            long n = store.SampleCount;
            lblStreamElapsed.Text = FormatDuration(t);
            lblStreamSamples.Text = $"{n:n0} samples ({FormatDuration((double)n / store.Frequency)} of signal, {store.ByteCount / 1048576.0:0.0} MiB)";

            if (t - streamLastTime >= 1.0)
            {
                double rate = (n - streamLastSamples) / (t - streamLastTime);
                streamLastSamples = n;
                streamLastTime = t;
                lblStreamRate.Text = $"{rate / 1e6:0.000} MS/s";

                //The device sends data continuously: if we fall clearly behind the requested rate, warn early
                if (t > 3 && rate < store.Frequency * 0.9 && !streamStopping)
                    ShowStreamBanner($"Receiving {rate / 1e6:0.000} MS/s, below the requested {store.Frequency / 1e6:0.000} MS/s: the device may overflow.", false);
            }
        }

        static string FormatDuration(double seconds)
        {
            var ts = TimeSpan.FromSeconds(seconds);
            return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" :
                ts.TotalMinutes >= 1 ? $"{ts.Minutes}:{ts.Seconds:00}.{ts.Milliseconds / 100}" :
                $"{seconds:0.0} s";
        }

        void ShowStreamBanner(string text, bool error)
        {
            lblStreamBanner.Text = text;
            brdStreamBanner.Background = error ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(0xA0, 0x20, 0x20))
                                               : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(0x9A, 0x70, 0x05));
            brdStreamBanner.IsVisible = true;
        }

        //Driver thread
        private void StreamStore_Completed(object? sender, EventArgs e)
        {
            var store = sender as StreamCaptureStore;
            if (store == null)
                return;

            Dispatcher.UIThread.Post(() => OnStreamCompleted(store));
        }

        async void OnStreamCompleted(StreamCaptureStore store)
        {
            if (store != streamStore)
                return;

            streamTimer?.Stop();
            streamView.Refresh();
            UpdateStreamStats(store, streamWatch.Elapsed.TotalSeconds);
            streamWatch.Stop();

            streamStore = null;
            lastStreamStore = store;
            streamStopping = false;

            bool clean = store.EndReason.IsClean() && store.EndError == null;
            lblStreamState.Text = clean ? "Stopped" : "Stream ended";
            lblStreamState.Foreground = clean ? Avalonia.Media.Brushes.LightGray : Avalonia.Media.Brushes.OrangeRed;

            if (!clean)
                ShowStreamBanner($"{store.EndReason.Describe()}{(store.EndError != null ? " - " + store.EndError : "")}. " +
                    $"The {store.SampleCount:n0} samples received before are valid and contiguous.", store.EndReason != StreamEndReason.Overflow);

            btnStream.Content = "Stream";
            btnStream.IsEnabled = driver != null && streamInfo?.Supported == true;
            btnCapture.IsEnabled = driver != null;
            btnRepeat.IsEnabled = driver != null;
            btnOpenClose.IsEnabled = true;
            btnAbort.IsEnabled = false;
            mnuOpen.IsEnabled = true;
            mnuNew.IsEnabled = true;
            mnuSettings.IsEnabled = driver?.DriverType == AnalyzerDriverType.Serial && (driver.DeviceVersion?.Contains("WIFI") ?? false);
            mnuStreamResult.IsEnabled = store.SampleCount > 0;
            tmrPower.Change(30000, Timeout.Infinite);

            if (ShowStreamResultDialog && store.SampleCount > 0)
                await ShowStreamResult(store);
            else
                LeaveStreamingUI();

            StreamFinished?.Invoke(this, EventArgs.Empty);
        }

        async Task ShowStreamResult(StreamCaptureStore store)
        {
            var dlg = new StreamResultDialog();
            dlg.Initialize(store);

            if (await dlg.ShowDialog<bool>(this))
                await LoadStreamWindow(store, dlg.LoadStart, dlg.LoadCount);
            else
                LeaveStreamingUI();
        }

        void LeaveStreamingUI()
        {
            pnlStream.IsVisible = false;
            grdContent.IsVisible = true;
            grdMarker.IsVisible = true;
            scrSamplePos.IsVisible = true;
        }

        /// <summary>Converts a window of a finished stream into a regular capture and shows it in the viewer.</summary>
        public async Task LoadStreamWindow(StreamCaptureStore store, long start, int count)
        {
            CaptureSession newSession;

            try
            {
                newSession = await Task.Run(() => store.ToCaptureSession(start, count));
            }
            catch (OutOfMemoryException)
            {
                await this.ShowError("Not enough memory", "The selected window is too large, select fewer samples.");
                return;
            }
            catch (Exception ex)
            {
                await this.ShowError("Error loading stream", ex.Message);
                return;
            }

            LeaveStreamingUI();

            if (newSession.TotalSamples == 0)
                return;

            session = newSession;

            clearRegions();
            updateChannels();

            sampleViewer.Bursts = null;
            sampleMarker.Bursts = null;

            mnuSave.IsEnabled = true;
            mnuExport.IsEnabled = true;
            //"Repeat" would replay these settings as a regular capture, which they are not
            btnRepeat.IsEnabled = false;

            scrSamplePos.Maximum = session.TotalSamples - 1;
            updateSamplesInDisplay(0, Math.Min((int)tkInScreen.Maximum, Math.Max(10, session.TotalSamples / 10)));

            LoadInfo();
            lblTrigger.Text = $"Stream, from {start / (double)store.Frequency:0.000###} s";
            lblValue.Text = "-";
        }

        private async void MnuStreamResult_Click(object? sender, RoutedEventArgs e)
        {
            if (lastStreamStore == null || IsStreamRunning)
                return;

            await ShowStreamResult(lastStreamStore);
        }

        async Task ShowStreamError(StreamError error)
        {
            string text = error switch
            {
                StreamError.NotSupported => "The device does not support streaming.",
                StreamError.Busy => "The device is busy, stop the current capture or stream first.",
                StreamError.BadParams => "The device rejected the channel block (check first channel and channel count).",
                StreamError.BadFrequency => "The device rejected the frequency (too high for the streaming bandwidth).",
                StreamError.WiFi => "Streaming only works over USB.",
                _ => "The device did not start the stream. Restart the device and try again."
            };

            await this.ShowError("Cannot start stream", text);
        }

        void StopStreamingForDisconnect()
        {
            if (!IsStreamRunning)
                return;

            streamTimer?.Stop();
            var store = streamStore;
            streamStore = null;

            if (store != null)
                store.Completed -= StreamStore_Completed;

            //Driver Dispose stops the stream and waits for the reader thread
            lastStreamStore?.Dispose();
            lastStreamStore = store;
            mnuStreamResult.IsEnabled = store != null;
            LeaveStreamingUI();
            btnStream.Content = "Stream";
        }

        void ShutdownStreaming()
        {
            try
            {
                streamTimer?.Stop();
                if (driver?.IsStreaming == true)
                {
                    driver.StopStream();
                    driver.Dispose();
                }
            }
            catch { }

            streamStore?.Dispose();
            lastStreamStore?.Dispose();
            streamStore = null;
            lastStreamStore = null;
        }
    }
}
