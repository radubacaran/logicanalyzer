using Avalonia.Controls;
using Avalonia.Media;
using LogicAnalyzer.Extensions;
using SharedDriver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace LogicAnalyzer.Dialogs
{
    /// <summary>
    /// Shown when a stream ends: summary, end reason, raw save and selection of the window to load into the
    /// regular viewer (the viewer keeps one byte per sample per channel, so very long streams are loaded partially).
    /// Close(true) = load the window in LoadStart/LoadCount.
    /// </summary>
    public partial class StreamResultDialog : Window
    {
        /// <summary>Default window loaded into the viewer.</summary>
        public const int DefaultLoadSamples = 2_000_000;
        /// <summary>Hard limit for the viewer window.</summary>
        public const int MaxLoadSamples = 20_000_000;

        IStreamCaptureStore? store;

        public long LoadStart { get; private set; }
        public int LoadCount { get; private set; }

        public StreamResultDialog()
        {
            InitializeComponent();
            btnClose.Click += (s, e) => Close(false);
            btnLoad.Click += BtnLoad_Click;
            btnSaveRaw.Click += async (s, e) => { if (store != null) await SaveRaw(this, store); };
            btnExportVcd.Click += async (s, e) => { if (store != null) await ExportVcd(this, store); };
            nudStart.ValueChanged += (s, e) => UpdateWindowText();
            nudCount.ValueChanged += (s, e) => UpdateWindowText();
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            this.FixStartupPosition();
        }

        (long first, long last)? activity;
        bool activityKnown;

        /// <summary>
        /// Approximate first and last sample where any channel changes, from the decimated activity summary
        /// (cheap for RLE; one pass over the data for raw). Null when the whole stream is constant.
        /// </summary>
        static (long first, long last)? FindActivity(IStreamCaptureStore store)
        {
            long total = store.SampleCount;
            if (total < 2)
                return null;

            int columns = (int)Math.Min(4096, total);
            int chans = store.ChannelCount;
            var act = new byte[chans * columns];
            store.GetActivity(0, total, columns, act);

            //A bucket is active if a channel is both low and high in it, or differs from the previous bucket
            int firstCol = -1, lastCol = -1;
            for (int col = 0; col < columns; col++)
            {
                bool active = false;
                for (int ch = 0; ch < chans && !active; ch++)
                {
                    byte v = act[ch * columns + col];
                    active = v == 3 || (col > 0 && v != 0 && act[ch * columns + col - 1] != 0 && v != act[ch * columns + col - 1]);
                }
                if (active)
                {
                    if (firstCol < 0)
                        firstCol = col;
                    lastCol = col;
                }
            }

            if (firstCol < 0)
                return null;

            return (total * firstCol / columns, Math.Min(total - 1, total * (lastCol + 1) / columns));
        }

        public void Initialize(IStreamCaptureStore Store)
        {
            store = Store;
            long total = Store.SampleCount;
            double rate = Store.SampleRate;
            double duration = total / rate;

            bool clean = Store.EndReason.IsClean() && Store.EndError == null;
            lblStatus.Text = MainWindow.DescribeEnd(Store) + (Store.EndError != null ? $" - {Store.EndError}" : "");
            brdStatus.Background = new SolidColorBrush(clean ? Color.FromRgb(0x1B, 0x80, 0x05) :
                Store.EndReason == StreamEndReason.Overflow ? Color.FromRgb(0x9A, 0x70, 0x05) : Color.FromRgb(0xA0, 0x20, 0x20));

            string rateText = Store.Rate is StreamRate r ? $"{r.Hz:n3} Hz ({r.SysClockHz:n0} / {r.CyclesPerSample})" : $"{Store.Frequency:n0} Hz";
            string source = Store.Source == StreamSource.Pins ? "" : $" ({Store.Source.ToString().ToLowerInvariant()} test source)";
            lblSummary.Text = $"Channels {Store.FirstChannel + 1} to {Store.FirstChannel + Store.ChannelCount} at {rateText}{source}\n" +
                (Store.Mode == StreamMode.Rle
                    ? $"{total:n0} samples, {duration:0.000} s, change-only: {Store.RecordCount:n0} records ({Store.ByteCount / 1048576.0:0.00} MiB)."
                    : $"{total:n0} samples, {duration:0.000} s, {Store.ByteCount / 1048576.0:0.0} MiB of packed data.");

            int maxCount = (int)Math.Max(1, Math.Min(total, MaxLoadSamples));
            int count = (int)Math.Max(1, Math.Min(total, DefaultLoadSamples));

            nudCount.Maximum = maxCount;
            nudCount.Value = count;
            nudStart.Maximum = (decimal)Math.Max(0, duration);

            //Default window: start just before the first signal change, so the loaded view is not an idle stretch
            //(at high rates the end of the stream is only a few ms and usually idle). No changes at all: the stream start.
            //Raw streams are scanned sample by sample: skip very large ones to keep the dialog responsive
            activityKnown = Store.Mode == StreamMode.Rle || Store.ByteCount <= 256L * 1024 * 1024;
            activity = activityKnown ? FindActivity(Store) : null;
            long defStart = 0;
            if (activity is (long first, long last))
                defStart = Math.Max(0, first - Math.Min(count / 20, 1000)); //small lead-in: the viewer only shows a few thousand samples at once
            defStart = Math.Clamp(defStart, 0, Math.Max(0, total - count));
            nudStart.Value = (decimal)(defStart / rate);

            btnLoad.IsEnabled = total > 0;
            btnSaveRaw.IsEnabled = total > 0;
            btnExportVcd.IsEnabled = total > 0;
            UpdateWindowText();
        }

        void UpdateWindowText()
        {
            if (store == null)
                return;

            long total = store.SampleCount;
            long start = (long)Math.Round((double)(nudStart.Value ?? 0) * store.SampleRate);
            long count = (long)(nudCount.Value ?? 0);
            start = Math.Clamp(start, 0, Math.Max(0, total - 1));
            count = Math.Clamp(count, 1, Math.Max(1, total - start));

            string text = $"Samples {start:n0} to {start + count - 1:n0} ({count / store.SampleRate:0.000###} s).";

            if (activity is (long a0, long a1))
                text += $" Signal changes between {a0 / store.SampleRate:0.000###} s and {a1 / store.SampleRate:0.000###} s.";
            else if (activityKnown)
            {
                //Say which channels sit high, so a pin tied high is not mistaken for "nothing connected"
                int v = store.SampleCount > 0 ? store.GetSample(0) : 0;
                var high = Enumerable.Range(0, store.ChannelCount).Where(k => (v >> k & 1) != 0).Select(k => (store.FirstChannel + k + 1).ToString()).ToList();
                text += " No signal changes in the whole stream: every channel is constant" +
                    (high.Count > 0 ? $" (high: channel {string.Join(", ", high)}; the rest low)." : " (all low).");
            }

            if (total > MaxLoadSamples)
                text += $" The full stream is too large for the viewer: up to {MaxLoadSamples:n0} samples can be loaded at once; use Save raw or Export VCD to keep everything.";

            if (count > 5_000_000)
                text += " Large windows use a lot of memory and make decoders slow.";

            lblWindow.Text = text;
        }

        private void BtnLoad_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (store == null)
                return;

            long total = store.SampleCount;
            long start = (long)Math.Round((double)(nudStart.Value ?? 0) * store.SampleRate);
            start = Math.Clamp(start, 0, Math.Max(0, total - 1));
            long count = Math.Clamp((long)(nudCount.Value ?? 0), 1, Math.Min(MaxLoadSamples, Math.Max(1, total - start)));

            LoadStart = start;
            LoadCount = (int)count;
            Close(true);
        }

        /// <summary>Asks for a file name and writes a change-only VCD of the whole stream (fast for RLE: written from the runs).</summary>
        public static async Task<bool> ExportVcd(Window owner, IStreamCaptureStore store)
        {
            try
            {
                var sf = new SaveFileDialog();
                sf.Filters ??= new List<FileDialogFilter>();
                sf.Filters.Add(new FileDialogFilter { Name = "Value change dump", Extensions = new List<string> { "vcd" } });
                sf.DefaultExtension = "vcd";
                sf.InitialFileName = $"stream_{store.StartTime:yyyyMMdd_HHmmss}.vcd";
                var file = await sf.ShowAsync(owner);

                if (string.IsNullOrWhiteSpace(file))
                    return false;

                await Task.Run(() => StreamExport.WriteVcd(store, file));
                await owner.ShowInfo("VCD exported", $"Exported {store.SampleCount:n0} samples to {file}");
                return true;
            }
            catch (Exception ex)
            {
                await owner.ShowError("Error exporting VCD", ex.Message);
                return false;
            }
        }

        /// <summary>Asks for a file name and writes the stream in its native format (packed words or RLE records, + .json description).</summary>
        public static async Task<bool> SaveRaw(Window owner, IStreamCaptureStore store)
        {
            try
            {
                var sf = new SaveFileDialog();
                sf.Filters ??= new List<FileDialogFilter>();
                sf.Filters.Add(new FileDialogFilter { Name = store.Mode == StreamMode.Rle ? "RLE stream (run records)" : "Raw stream (packed words)", Extensions = new List<string> { "bin" } });
                sf.DefaultExtension = "bin";
                sf.InitialFileName = $"stream_{store.StartTime:yyyyMMdd_HHmmss}.bin";
                var file = await sf.ShowAsync(owner);

                if (string.IsNullOrWhiteSpace(file))
                    return false;

                await Task.Run(() => store.SaveRaw(file));
                await owner.ShowInfo("Raw stream saved", $"Saved {store.SampleCount:n0} samples to {file}\nFormat description: {file}.json");
                return true;
            }
            catch (Exception ex)
            {
                await owner.ShowError("Error saving raw stream", ex.Message);
                return false;
            }
        }
    }
}
