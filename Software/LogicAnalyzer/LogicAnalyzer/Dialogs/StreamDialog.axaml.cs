using Avalonia.Controls;
using Avalonia.Media;
using LogicAnalyzer.Classes;
using LogicAnalyzer.Extensions;
using SharedDriver;
using System;
using System.Linq;

namespace LogicAnalyzer.Dialogs
{
    /// <summary>
    /// Streaming settings: mode (raw / change-only RLE), source, contiguous channel block (first channel + count)
    /// and sample rate. Raw is limited by STREAMMAXBYTES / STREAMMAXFREQ, RLE by STREAMRLEMAXFREQ (any channel count)
    /// and by the edge rate (STREAMMAXBYTES / 4 records per second).
    /// </summary>
    public partial class StreamDialog : Window
    {
        AnalyzerDriverBase? driver;
        StreamInfo info = StreamInfo.Unsupported;
        bool updating;

        public StreamSession? SelectedSettings { get; private set; }

        static readonly string[] ModeNames = { "Raw (every sample)", "Change-only (RLE)" };
        static readonly string[] SourceNames = { "Input pins", "Test: counter (raw only)", "Test: sparse pattern (GPIO0, 1 channel)", "Test: dense pattern (GPIO0, 1 channel)" };

        public StreamDialog()
        {
            InitializeComponent();
            btnAccept.Click += BtnAccept_Click;
            btnCancel.Click += (s, e) => Close(false);
            btnMax.Click += (s, e) => { nudFrequency.Value = CurrentMaxFrequency(); UpdateInfo(); };
            ddFirstChannel.SelectionChanged += (s, e) => { if (!updating) UpdateChannelCounts(); };
            ddChannelCount.SelectionChanged += (s, e) => { if (!updating) UpdateInfo(); };
            ddMode.SelectionChanged += (s, e) => { if (!updating) UpdateSources(); };
            ddSource.SelectionChanged += (s, e) => { if (!updating) UpdateChannelCounts(); };
            nudFrequency.ValueChanged += (s, e) => { if (!updating) UpdateInfo(); };
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            this.FixStartupPosition();
        }

        //v2 file: v1 settings (no mode) must not force raw mode on RLE capable devices
        static string SettingsFile(AnalyzerDriverBase driver) => $"streamSettings2{driver.DriverType}.json";

        public void Initialize(AnalyzerDriverBase Driver, StreamInfo Info)
        {
            driver = Driver;
            info = Info;

            updating = true;
            ddFirstChannel.ItemsSource = Enumerable.Range(0, Driver.ChannelCount).Select(c => $"Channel {c + 1}").ToArray();
            ddFirstChannel.SelectedIndex = 0;
            ddMode.ItemsSource = Info.RleSupported ? ModeNames : ModeNames.Take(1).ToArray();
            ddMode.SelectedIndex = Info.RleSupported ? 1 : 0; //default: RLE when supported
            ddMode.IsEnabled = Info.RleSupported;
            updating = false;

            var saved = AppSettingsManager.GetSettings<StreamSession>(SettingsFile(Driver));

            if (saved != null && saved.FirstChannel >= 0 && saved.FirstChannel < Driver.ChannelCount)
            {
                updating = true;
                ddMode.SelectedIndex = saved.Mode == StreamMode.Rle && Info.RleSupported ? 1 : 0;
                ddFirstChannel.SelectedIndex = saved.FirstChannel;
                updating = false;
                UpdateSources(saved.Source, saved.ChannelCount);
                nudFrequency.Value = Math.Max(1, saved.Frequency);
            }
            else
            {
                UpdateSources(StreamSource.Pins, 8);
                nudFrequency.Value = Math.Min(1000000, CurrentMaxFrequency());
            }

            UpdateInfo();
        }

        int FirstChannel => Math.Max(0, ddFirstChannel.SelectedIndex);
        int ChannelCountSel => ddChannelCount.SelectedItem is int c ? c : 0;
        public StreamMode Mode => ddMode.SelectedIndex == 1 ? StreamMode.Rle : StreamMode.Raw;
        public StreamSource Source => ddSource.SelectedItem is string name ? (StreamSource)Array.IndexOf(SourceNames, name) : StreamSource.Pins;
        bool IsPatternSource => Source == StreamSource.Sparse || Source == StreamSource.Dense;
        int CurrentMaxFrequency() => ChannelCountSel > 0 ? info.GetMaxFrequency(ChannelCountSel, Mode) : 0;

        /// <summary>Sources valid for the mode (counter is raw only).</summary>
        void UpdateSources(StreamSource? preferred = null, int? preferredCount = null)
        {
            var previous = preferred ?? Source;
            var sources = Enumerable.Range(0, SourceNames.Length).Select(i => (StreamSource)i)
                .Where(src => !(src == StreamSource.Counter && Mode == StreamMode.Rle)).ToArray();

            updating = true;
            ddSource.ItemsSource = sources.Select(src => SourceNames[(int)src]).ToArray();
            int idx = Array.IndexOf(sources, previous);
            ddSource.SelectedIndex = Math.Max(0, idx);
            updating = false;

            UpdateChannelCounts(preferredCount);
        }

        void UpdateChannelCounts(int? preferred = null)
        {
            if (driver == null)
                return;

            //Sparse/dense patterns: one channel on GPIO0, the channel block does not apply
            ddFirstChannel.IsEnabled = !IsPatternSource;
            int previous = preferred ?? ChannelCountSel;
            var counts = IsPatternSource
                ? new[] { 1 }
                : info.ChannelCounts.Where(c => FirstChannel + c <= driver.ChannelCount).OrderBy(c => c).ToArray();

            updating = true;
            ddChannelCount.ItemsSource = counts;
            if (counts.Length > 0)
            {
                //Keep the previous count, or the largest one that still fits
                int idx = Array.FindLastIndex(counts, c => c <= previous);
                ddChannelCount.SelectedIndex = Math.Max(0, idx);
            }
            updating = false;

            UpdateInfo();
        }

        void UpdateInfo()
        {
            int count = ChannelCountSel;
            int maxFreq = CurrentMaxFrequency();
            int freq = (int)(nudFrequency.Value ?? 0);

            if (count == 0)
            {
                lblChannels.Text = "No channel block fits from this channel.";
                lblBandwidth.Text = "";
                btnAccept.IsEnabled = false;
                return;
            }

            bool ok = freq > 0 && freq <= maxFreq;

            if (Mode == StreamMode.Rle)
            {
                lblChannels.Text = IsPatternSource
                    ? $"Device test pattern on GPIO0 (1 channel), max {maxFreq:n0} Hz in change-only mode."
                    : $"Streaming channels {FirstChannel + 1} to {FirstChannel + count}, max {maxFreq:n0} Hz in change-only mode (any channel count).";

                double avgRun = Source == StreamSource.Sparse ? 32.5 : Source == StreamSource.Dense ? 1 : 0;
                double records = avgRun > 0 ? freq / avgRun : 0;
                string load = avgRun > 0 ? $" This pattern needs {records:n0} records/s ({records * 100.0 / Math.Max(1, info.MaxRecordsPerSecond):0}%)." : "";
                bool tooDense = avgRun > 0 && records > info.MaxRecordsPerSecond;

                lblBandwidth.Text = $"Only changes are sent: max sustained ≈ {info.MaxRecordsPerSecond:n0} edges/s; dense signals will overflow (the stream stops, data before is kept)." +
                    load + (ok ? "" : " - frequency too high");
                brdBandwidth.Background = new SolidColorBrush(!ok ? Color.FromRgb(0xA0, 0x20, 0x20) : tooDense ? Color.FromRgb(0x9A, 0x70, 0x05) : Color.FromRgb(0x1B, 0x80, 0x05));
                btnAccept.IsEnabled = ok;
                return;
            }

            lblChannels.Text = IsPatternSource
                ? $"Device test pattern on GPIO0 (1 channel), max {maxFreq:n0} Hz."
                : $"Streaming channels {FirstChannel + 1} to {FirstChannel + count}, max {maxFreq:n0} Hz for {count} channel(s).";

            double bw = StreamInfo.GetBandwidth(freq, count);
            double pct = info.MaxBytesPerSecond > 0 ? bw * 100.0 / info.MaxBytesPerSecond : 0;

            lblBandwidth.Text = $"Bandwidth: {bw / 1e6:0.000} MB/s of {info.MaxBytesPerSecond / 1e6:0.000} MB/s ({pct:0}%)" +
                (ok ? $" · {bw * 3600 / 1e9:0.00} GB/hour" : " - too high, reduce the frequency or the channel count");
            brdBandwidth.Background = new SolidColorBrush(!ok ? Color.FromRgb(0xA0, 0x20, 0x20) : pct > 85 ? Color.FromRgb(0x9A, 0x70, 0x05) : Color.FromRgb(0x1B, 0x80, 0x05));
            btnAccept.IsEnabled = ok;
        }

        private async void BtnAccept_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (driver == null)
                return;

            int freq = (int)(nudFrequency.Value ?? 0);
            int count = ChannelCountSel;

            if (count == 0 || freq <= 0 || freq > CurrentMaxFrequency())
            {
                await this.ShowError("Invalid settings", Mode == StreamMode.Rle
                    ? "The selected frequency exceeds the device's maximum rate in change-only mode."
                    : "The selected frequency exceeds the streaming bandwidth of the device.");
                return;
            }

            SelectedSettings = new StreamSession
            {
                FirstChannel = IsPatternSource ? 0 : FirstChannel,
                ChannelCount = count,
                Frequency = freq,
                Source = Source,
                Mode = Mode
            };

            AppSettingsManager.PersistSettings(SettingsFile(driver), SelectedSettings);
            Close(true);
        }
    }
}
