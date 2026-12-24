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
        IStreamCaptureStore? streamStore;      //running stream
        IStreamCaptureStore? lastStreamStore;  //finished stream kept for loading/saving
        DispatcherTimer? streamTimer;
        readonly Stopwatch streamWatch = new Stopwatch();
        long streamLastSamples;
        double streamLastTime;
        double streamLastStatsTime = -1;
        long streamLastRecords;
        bool streamStopping;
        bool streamRateShown;

        /// <summary>Raised on the UI thread after a stream finished and the UI was restored (used by tests).</summary>
        public event EventHandler? StreamFinished;

        bool IsStreamRunning => streamStore != null;

        /// <summary>The running or last finished stream (used by tests).</summary>
        public IStreamCaptureStore? CurrentStreamStore => streamStore ?? lastStreamStore;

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
                ? $"Continuous streaming: up to {streamInfo!.MaxBytesPerSecond / 1e6:0.00} MB/s, {streamInfo.MaxFrequency:n0} Hz" +
                  (streamInfo.RleSupported ? $"; change-only (RLE) up to {streamInfo.RleMaxFrequency:n0} Hz, ≈{streamInfo.MaxRecordsPerSecond:n0} edges/s" : "")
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

            IStreamCaptureStore store;

            try
            {
                store = StreamStoreFactory.Create(settings);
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
            streamSettings = settings;
            grdContent.IsVisible = false;
            grdMarker.IsVisible = false;
            scrSamplePos.IsVisible = false;
            samplePreviewer.IsVisible = false;
            pnlStream.IsVisible = true;
            brdStreamBanner.IsVisible = false;

            lblStreamState.Text = "● Streaming";
            lblStreamState.Foreground = Avalonia.Media.Brushes.LimeGreen;
            lblStreamSettings.Text = StreamSettingsText(settings, null);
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
            streamRateShown = false;
            streamLastRecords = 0;
            streamLastSamples = 0;
            streamLastTime = 0;
            streamLastStatsTime = -1;
            streamTimer?.Start();
        }

        static string StreamSettingsText(StreamSession settings, StreamRate? rate)
        {
            string channels = settings.Source == StreamSource.Sparse || settings.Source == StreamSource.Dense
                ? $"{settings.Source.ToString().ToLowerInvariant()} test pattern (GPIO0)"
                : $"Channels {settings.FirstChannel + 1}-{settings.FirstChannel + settings.ChannelCount}" + (settings.Source == StreamSource.Counter ? ", counter test" : "");
            string freq = rate is StreamRate r
                ? $"{r.Hz:n0} Hz ({r.SysClockHz / 1e6:0.###} MHz / {r.CyclesPerSample})"
                : $"{settings.Frequency:n0} Hz requested";
            string mode = settings.Mode == StreamMode.Rle
                ? "change-only (RLE)"
                : $"raw {StreamInfo.GetBandwidth(rate?.Hz is double hz ? (int)Math.Round(hz) : settings.Frequency, settings.ChannelCount) / 1e6:0.000} MB/s";
            return $"{channels} @ {freq}, {mode}";
        }

        StreamSession? streamSettings;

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

        void UpdateStreamStats(IStreamCaptureStore store, double t)
        {
            //The exact rate arrives with the first packet
            if (!streamRateShown && store.Rate != null && streamSettings != null)
            {
                streamRateShown = true;
                lblStreamSettings.Text = StreamSettingsText(streamSettings, store.Rate);
            }

            bool rle = store.Mode == StreamMode.Rle;
            long n = rle ? store.GetLiveSampleCount() : store.SampleCount;
            lblStreamElapsed.Text = FormatDuration(t);
            lblStreamSamples.Text = rle
                ? $"{n:n0} samples ({FormatDuration(n / store.SampleRate)} of signal), {store.RecordCount:n0} records, {store.ByteCount / 1048576.0:0.00} MiB"
                : $"{n:n0} samples ({FormatDuration(n / store.SampleRate)} of signal, {store.ByteCount / 1048576.0:0.0} MiB)";

            if (t - streamLastTime >= 1.0)
            {
                double dt = t - streamLastTime;
                double rate = (n - streamLastSamples) / dt;
                long recs = store.RecordCount;
                double recRate = (recs - streamLastRecords) / dt;
                streamLastSamples = n;
                streamLastRecords = recs;
                streamLastTime = t;

                if (rle)
                {
                    double raw = n * (double)store.ChannelCount / 8;
                    double ratio = raw / Math.Max(4, store.ByteCount);
                    lblStreamRate.Text = $"{recRate:n0} records/s, {(ratio >= 100 ? ratio.ToString("n0") : ratio.ToString("0.0"))}:1";

                    //Sustained edge rate close to the link limit: warn before the device overflows
                    int maxRec = streamInfo?.MaxRecordsPerSecond ?? 0;
                    if (maxRec > 0 && recRate > maxRec * 0.9 && !streamStopping)
                        ShowStreamBanner($"{recRate:n0} edges/s, close to the sustainable ≈{maxRec:n0}/s: the device may overflow.", false);
                }
                else
                {
                    lblStreamRate.Text = $"{rate / 1e6:0.000} MS/s";

                    //The device sends data continuously: if we fall clearly behind the requested rate, warn early
                    if (t > 3 && rate < store.SampleRate * 0.9 && !streamStopping)
                        ShowStreamBanner($"Receiving {rate / 1e6:0.000} MS/s, below the requested {store.SampleRate / 1e6:0.000} MS/s: the device may overflow.", false);
                }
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
            var store = sender as IStreamCaptureStore;
            if (store == null)
                return;

            Dispatcher.UIThread.Post(() => OnStreamCompleted(store));
        }

        async void OnStreamCompleted(IStreamCaptureStore store)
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
                ShowStreamBanner($"{DescribeEnd(store)}{(store.EndError != null ? " - " + store.EndError : "")}. " +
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

        /// <summary>End reason text; an RLE overflow means too many edges, not a too high rate.</summary>
        public static string DescribeEnd(IStreamCaptureStore store)
        {
            if (store.EndReason == StreamEndReason.Overflow && store.Mode == StreamMode.Rle)
                return "Device buffer overflow (too many edges for the USB link in change-only mode), stream stopped";
            return store.EndReason.Describe();
        }

        async Task ShowStreamResult(IStreamCaptureStore store)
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
        public async Task LoadStreamWindow(IStreamCaptureStore store, long start, int count)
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

            //The viewer shows at most tkInScreen.Maximum samples (a few ms at streaming rates), far less than the
            //window, so open it at the first edge instead of the window start (which is usually idle).
            int visible = Math.Min((int)tkInScreen.Maximum, Math.Max(10, session.TotalSamples / 10));
            int firstEdge = FindFirstEdge(session);
            int viewStart = firstEdge < 0 ? 0 : Math.Clamp(firstEdge - visible / 10, 0, Math.Max(0, session.TotalSamples - visible));
            updateSamplesInDisplay(viewStart, visible);

            LoadInfo();
            lblTrigger.Text = $"Stream, from {start / store.SampleRate:0.000###} s";
            lblValue.Text = "-";
        }

        /// <summary>First sample index where any channel changes, -1 if the capture is constant.</summary>
        static int FindFirstEdge(CaptureSession capture)
        {
            int best = -1;
            foreach (var ch in capture.CaptureChannels)
            {
                var s = ch.Samples;
                if (s == null)
                    continue;
                int limit = best < 0 ? s.Length : Math.Min(best + 1, s.Length);
                for (int i = 1; i < limit; i++)
                {
                    if (s[i] != s[i - 1])
                    {
                        best = i;
                        break;
                    }
                }
            }
            return best;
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
                StreamError.BadMode => "The device does not support change-only (RLE) mode for these settings.",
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
