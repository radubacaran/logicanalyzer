using Avalonia.Controls;
using Avalonia.Media;
using LogicAnalyzer.Extensions;
using SharedDriver;
using System;
using System.Collections.Generic;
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

        StreamCaptureStore? store;

        public long LoadStart { get; private set; }
        public int LoadCount { get; private set; }

        public StreamResultDialog()
        {
            InitializeComponent();
            btnClose.Click += (s, e) => Close(false);
            btnLoad.Click += BtnLoad_Click;
            btnSaveRaw.Click += async (s, e) => { if (store != null) await SaveRaw(this, store); };
            nudStart.ValueChanged += (s, e) => UpdateWindowText();
            nudCount.ValueChanged += (s, e) => UpdateWindowText();
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            this.FixStartupPosition();
        }

        public void Initialize(StreamCaptureStore Store)
        {
            store = Store;
            long total = Store.SampleCount;
            double duration = (double)total / Store.Frequency;

            bool clean = Store.EndReason.IsClean() && Store.EndError == null;
            lblStatus.Text = Store.EndReason.Describe() + (Store.EndError != null ? $" - {Store.EndError}" : "");
            brdStatus.Background = new SolidColorBrush(clean ? Color.FromRgb(0x1B, 0x80, 0x05) :
                Store.EndReason == StreamEndReason.Overflow ? Color.FromRgb(0x9A, 0x70, 0x05) : Color.FromRgb(0xA0, 0x20, 0x20));

            lblSummary.Text = $"Channels {Store.FirstChannel + 1} to {Store.FirstChannel + Store.ChannelCount} at {Store.Frequency:n0} Hz{(Store.TestPattern ? " (test pattern)" : "")}\n" +
                $"{total:n0} samples, {duration:0.000} s, {Store.ByteCount / 1048576.0:0.0} MiB of packed data.";

            int maxCount = (int)Math.Max(1, Math.Min(total, MaxLoadSamples));
            int count = (int)Math.Max(1, Math.Min(total, DefaultLoadSamples));

            nudCount.Maximum = maxCount;
            nudCount.Value = count;
            nudStart.Maximum = (decimal)Math.Max(0, duration);
            //Default: the end of the stream, continuing what the live view showed
            nudStart.Value = (decimal)((double)(total - count) / Store.Frequency);

            btnLoad.IsEnabled = total > 0;
            btnSaveRaw.IsEnabled = total > 0;
            UpdateWindowText();
        }

        void UpdateWindowText()
        {
            if (store == null)
                return;

            long total = store.SampleCount;
            long start = (long)Math.Round((double)(nudStart.Value ?? 0) * store.Frequency);
            long count = (long)(nudCount.Value ?? 0);
            start = Math.Clamp(start, 0, Math.Max(0, total - 1));
            count = Math.Clamp(count, 1, Math.Max(1, total - start));

            string text = $"Samples {start:n0} to {start + count - 1:n0} ({count / (double)store.Frequency:0.000###} s).";

            if (total > MaxLoadSamples)
                text += $" The full stream is too large for the viewer: up to {MaxLoadSamples:n0} samples can be loaded at once; use Save raw to keep everything.";

            if (count > 5_000_000)
                text += " Large windows use a lot of memory and make decoders slow.";

            lblWindow.Text = text;
        }

        private void BtnLoad_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (store == null)
                return;

            long total = store.SampleCount;
            long start = (long)Math.Round((double)(nudStart.Value ?? 0) * store.Frequency);
            start = Math.Clamp(start, 0, Math.Max(0, total - 1));
            long count = Math.Clamp((long)(nudCount.Value ?? 0), 1, Math.Min(MaxLoadSamples, Math.Max(1, total - start)));

            LoadStart = start;
            LoadCount = (int)count;
            Close(true);
        }

        /// <summary>Asks for a file name and writes the raw packed stream (+ .json description).</summary>
        public static async Task<bool> SaveRaw(Window owner, StreamCaptureStore store)
        {
            try
            {
                var sf = new SaveFileDialog();
                sf.Filters ??= new List<FileDialogFilter>();
                sf.Filters.Add(new FileDialogFilter { Name = "Raw stream (packed words)", Extensions = new List<string> { "bin" } });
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
