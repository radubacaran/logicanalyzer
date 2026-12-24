using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LogicAnalyzer.Dialogs;
using LogicAnalyzer.Controls;
using LogicAnalyzer.Extensions;
using SharedDriver;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LogicAnalyzer
{
    /// <summary>
    /// Continuous streaming ("Saleae-like") support for the main window: Stream button, the whole-stream view (follow
    /// mode while streaming, navigation mode after the stop), status/overflow banner, raw save / VCD export, and
    /// loading of the visible range into the regular viewer.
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

        void InitializeStreaming()
        {
            btnStream.Click += btnStream_Click;
            mnuStreamResult.Click += MnuStreamResult_Click;
            btnBackToStream.Click += (s, e) => ShowStreamView();
            btnStreamFit.Click += (s, e) => { streamView.ZoomToFit(); streamView.Focus(); };
            btnStreamZoomIn.Click += (s, e) => { streamView.ZoomIn(); streamView.Focus(); };
            btnStreamZoomOut.Click += (s, e) => { streamView.ZoomOut(); streamView.Focus(); };
            btnStreamFollow.Click += (s, e) => { streamView.Follow = true; streamView.Focus(); };
            btnStreamPrevEdge.Click += (s, e) => { streamView.GoToEdge(false, false); streamView.Focus(); };
            btnStreamNextEdge.Click += (s, e) => { streamView.GoToEdge(true, false); streamView.Focus(); };
            btnStreamPrevAny.Click += (s, e) => { streamView.GoToEdge(false, true); streamView.Focus(); };
            btnStreamNextAny.Click += (s, e) => { streamView.GoToEdge(true, true); streamView.Focus(); };
            btnStreamAnalyze.Click += async (s, e) => await AnalyzeVisibleRange();
            btnStreamSaveRaw.Click += async (s, e) => { if (lastStreamStore != null && !IsStreamRunning) await SaveStreamRaw(lastStreamStore); };
            btnStreamExportVcd.Click += async (s, e) => { if (lastStreamStore != null && !IsStreamRunning) await ExportStreamVcd(lastStreamStore); };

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

            if (streamStore != null)
                SetStreamViewChannels(streamStore);
            streamView.Store = streamStore;
            btnBackToStream.IsVisible = false;
            UpdateStreamButtons();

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
            UpdateStreamStats(store, streamWatch.Elapsed.TotalSeconds);
            streamWatch.Stop();

            streamStore = null;
            lastStreamStore = store;
            streamStopping = false;

            bool clean = store.EndReason.IsClean() && store.EndError == null;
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

            //Saleae-like: the stream view stays, in navigation mode, showing the whole recording
            if (pnlStream.IsVisible)
            {
                streamView.EnterNavigation();
                streamView.Focus();
            }
            UpdateStreamButtons();
            await ShowStreamSummary(store);

            StreamFinished?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>End reason text; an RLE overflow means too many edges, not a too high rate.</summary>
        public static string DescribeEnd(IStreamCaptureStore store)
        {
            if (store.EndReason == StreamEndReason.Overflow && store.Mode == StreamMode.Rle)
                return "Device buffer overflow (too many edges for the USB link in change-only mode), stream stopped";
            return store.EndReason.Describe();
        }

        /// <summary>Status line of a finished stream: end reason, duration, samples, records, exact rate, activity span.</summary>
        async Task ShowStreamSummary(IStreamCaptureStore store)
        {
            bool clean = store.EndReason.IsClean() && store.EndError == null;
            long total = store.SampleCount;
            double rate = store.SampleRate;

            //Short reason here, the banner has the details
            string reason = store.EndReason switch
            {
                StreamEndReason.HostStop => store.EndError == null ? "Stopped by user" : "Stopped with an error",
                StreamEndReason.Overflow => "Device overflow",
                StreamEndReason.DeviceError => "Device error",
                StreamEndReason.ProtocolError => "Protocol error",
                StreamEndReason.SequenceError => "Data lost (sequence gap)",
                StreamEndReason.Disconnected => "Disconnected",
                StreamEndReason.Timeout => "Stop timeout",
                StreamEndReason.HostError => "Host error",
                _ => store.EndReason.ToString()
            };
            lblStreamState.Text = "■ " + reason;
            lblStreamState.Foreground = clean ? Avalonia.Media.Brushes.LightGray : Avalonia.Media.Brushes.OrangeRed;
            lblStreamElapsed.Text = $"{total / rate:0.000###} s";
            lblStreamSamples.Text = store.Mode == StreamMode.Rle
                ? $"{total:n0} samples, {store.RecordCount:n0} records ({store.ByteCount / 1048576.0:0.00} MiB)"
                : $"{total:n0} samples, {store.RecordCount:n0} words ({store.ByteCount / 1048576.0:0.0} MiB)";
            lblStreamRate.Text = store.Rate is StreamRate r ? $"{r.Hz:n3} Hz ({r.SysClockHz / 1e6:0.###} MHz / {r.CyclesPerSample})" : $"{store.Frequency:n0} Hz (requested)";
            lblStreamSettings.Text = "";

            if (total < 2)
                return;

            //Where the signal changes (indexed edge search: cheap even for long idle streams)
            string text;
            try
            {
                text = await Task.Run(() =>
                {
                    uint all = store.ChannelCount >= 32 ? uint.MaxValue : (1u << store.ChannelCount) - 1;
                    long first = store.FindNextEdge(0, all);
                    if (first < 0)
                    {
                        int v = store.GetSample(0);
                        var high = Enumerable.Range(0, store.ChannelCount).Where(k => (v >> k & 1) != 0).Select(k => (store.FirstChannel + k + 1).ToString()).ToList();
                        return "No signal changes: every channel is constant" + (high.Count > 0 ? $" (high: channel {string.Join(", ", high)}; the rest low)" : " (all low)");
                    }
                    long last = store.FindPreviousEdge(total, all);
                    return $"Signal changes from {first / rate:0.000###} s to {last / rate:0.000###} s";
                });
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (lastStreamStore == store)
                lblStreamSettings.Text = text;
        }

        /// <summary>Hides the stream panel and shows the regular viewer.</summary>
        void LeaveStreamingUI()
        {
            pnlStream.IsVisible = false;
            grdContent.IsVisible = true;
            grdMarker.IsVisible = true;
            scrSamplePos.IsVisible = true;
            btnBackToStream.IsVisible = lastStreamStore != null && !IsStreamRunning;
        }

        /// <summary>Shows the whole-stream view of the last finished stream (File > Last stream, "Back to stream").</summary>
        public void ShowStreamView()
        {
            var store = lastStreamStore;
            if (store == null || IsStreamRunning)
                return;

            grdContent.IsVisible = false;
            grdMarker.IsVisible = false;
            scrSamplePos.IsVisible = false;
            samplePreviewer.IsVisible = false;
            pnlStream.IsVisible = true;
            btnBackToStream.IsVisible = false;

            if (streamView.Store != store)
            {
                SetStreamViewChannels(store);
                streamView.Store = store;
                streamView.EnterNavigation();
                _ = ShowStreamSummary(store);
            }
            UpdateStreamButtons();
            streamView.Focus();
        }

        /// <summary>Channel names and colours of the stream's channels, from the current capture settings when they match.</summary>
        void SetStreamViewChannels(IStreamCaptureStore store)
        {
            var names = new string[store.ChannelCount];
            var colors = new Avalonia.Media.Color?[store.ChannelCount];
            var channels = session?.CaptureChannels;
            for (int k = 0; k < store.ChannelCount; k++)
            {
                var ch = channels?.FirstOrDefault(c => c.ChannelNumber == store.FirstChannel + k);
                names[k] = string.IsNullOrWhiteSpace(ch?.ChannelName) ? "" : ch!.ChannelName;
                colors[k] = ch?.ChannelColor is uint col ? Avalonia.Media.Color.FromUInt32(col) : null;
            }
            streamView.ChannelNames = names;
            streamView.ChannelColors = colors;
        }

        void UpdateStreamButtons()
        {
            bool running = IsStreamRunning;
            bool finished = !running && lastStreamStore != null && lastStreamStore.SampleCount > 0;
            btnStreamFollow.IsEnabled = running;
            btnStreamAnalyze.IsEnabled = finished;
            btnStreamSaveRaw.IsEnabled = finished;
            btnStreamExportVcd.IsEnabled = finished;
        }

        /// <summary>Default maximum of samples loaded into the regular viewer (one byte per sample and channel).</summary>
        public const int DefaultMaxStreamLoadSamples = 20_000_000;

        /// <summary>Maximum samples "Analyze visible range" loads into the regular viewer.</summary>
        public int MaxStreamLoadSamples { get; set; } = DefaultMaxStreamLoadSamples;

        /// <summary>
        /// Adopts a finished stream (e.g. replayed from a file) as the last stream and shows it in the stream view.
        /// The window owns it from now on (disposed when replaced).
        /// </summary>
        public void ShowFinishedStream(IStreamCaptureStore store)
        {
            if (IsStreamRunning)
                return;
            if (lastStreamStore != store)
            {
                lastStreamStore?.Dispose();
                lastStreamStore = store;
            }
            mnuStreamResult.IsEnabled = store.SampleCount > 0;
            ShowStreamView();
        }

        /// <summary>
        /// Loads the range visible in the stream view into the regular viewer. Ranges over MaxStreamLoadSamples ask
        /// (or use loadFirstIfTooLarge when given, for automation) whether to load the first MaxStreamLoadSamples.
        /// </summary>
        public async Task<bool> AnalyzeVisibleRange(bool? loadFirstIfTooLarge = null)
        {
            var store = lastStreamStore;
            if (store == null || IsStreamRunning)
                return false;

            var (first, count) = streamView.GetVisibleRange();
            if (count <= 0)
                return false;

            if (count > MaxStreamLoadSamples)
            {
                double rate = store.SampleRate;
                bool ok = loadFirstIfTooLarge ?? await this.ShowConfirm("Visible range too large",
                    $"The visible range holds {count:n0} samples ({count / rate:0.###} s), the viewer can load at most {MaxStreamLoadSamples:n0} " +
                    $"({MaxStreamLoadSamples / rate:0.###} s).\n\nLoad the first {MaxStreamLoadSamples:n0} samples of the visible range " +
                    $"(from {first / rate:0.000###} s)? You can also zoom in and analyze a smaller range.");
                if (!ok)
                    return false;
                count = MaxStreamLoadSamples;
            }

            return await LoadStreamWindow(store, first, (int)count);
        }

        /// <summary>Converts a window of a finished stream into a regular capture and shows it in the viewer.</summary>
        public async Task<bool> LoadStreamWindow(IStreamCaptureStore store, long start, int count)
        {
            CaptureSession newSession;
            var names = streamView.Store == store ? streamView.ChannelNames : null;

            try
            {
                newSession = await Task.Run(() => store.ToCaptureSession(start, count, names));
            }
            catch (OutOfMemoryException)
            {
                await this.ShowError("Not enough memory", "The selected window is too large, select fewer samples.");
                return false;
            }
            catch (Exception ex)
            {
                await this.ShowError("Error loading stream", ex.Message);
                return false;
            }

            if (streamView.Store == store && streamView.ChannelColors is { } colors)
            {
                for (int k = 0; k < newSession.CaptureChannels.Length && k < colors.Length; k++)
                    if (colors[k] is Avalonia.Media.Color col)
                        newSession.CaptureChannels[k].ChannelColor = col.ToUInt32();
            }

            LeaveStreamingUI();

            if (newSession.TotalSamples == 0)
                return false;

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
            return true;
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

        private void MnuStreamResult_Click(object? sender, RoutedEventArgs e)
        {
            ShowStreamView();
        }

        /// <summary>Asks for a file name and writes a change-only VCD of the whole stream (fast for RLE: written from the runs).</summary>
        async Task<bool> ExportStreamVcd(IStreamCaptureStore store)
        {
            try
            {
                var sf = new SaveFileDialog();
                sf.Filters ??= new List<FileDialogFilter>();
                sf.Filters.Add(new FileDialogFilter { Name = "Value change dump", Extensions = new List<string> { "vcd" } });
                sf.DefaultExtension = "vcd";
                sf.InitialFileName = $"stream_{store.StartTime:yyyyMMdd_HHmmss}.vcd";
                var file = await sf.ShowAsync(this);

                if (string.IsNullOrWhiteSpace(file))
                    return false;

                await Task.Run(() => StreamExport.WriteVcd(store, file));
                await this.ShowInfo("VCD exported", $"Exported {store.SampleCount:n0} samples to {file}");
                return true;
            }
            catch (Exception ex)
            {
                await this.ShowError("Error exporting VCD", ex.Message);
                return false;
            }
        }

        /// <summary>Asks for a file name and writes the stream in its native format (packed words or RLE records, + .json description).</summary>
        async Task<bool> SaveStreamRaw(IStreamCaptureStore store)
        {
            try
            {
                var sf = new SaveFileDialog();
                sf.Filters ??= new List<FileDialogFilter>();
                sf.Filters.Add(new FileDialogFilter { Name = store.Mode == StreamMode.Rle ? "RLE stream (run records)" : "Raw stream (packed words)", Extensions = new List<string> { "bin" } });
                sf.DefaultExtension = "bin";
                sf.InitialFileName = $"stream_{store.StartTime:yyyyMMdd_HHmmss}.bin";
                var file = await sf.ShowAsync(this);

                if (string.IsNullOrWhiteSpace(file))
                    return false;

                await Task.Run(() => store.SaveRaw(file));
                await this.ShowInfo("Raw stream saved", $"Saved {store.SampleCount:n0} samples to {file}\nFormat description: {file}.json");
                return true;
            }
            catch (Exception ex)
            {
                await this.ShowError("Error saving raw stream", ex.Message);
                return false;
            }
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
