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
    /// Streaming settings: contiguous channel block (first channel + count) and sample rate,
    /// limited by the device's STREAMMAXBYTES / STREAMMAXFREQ.
    /// </summary>
    public partial class StreamDialog : Window
    {
        AnalyzerDriverBase? driver;
        StreamInfo info = StreamInfo.Unsupported;
        bool updating;

        public StreamSession? SelectedSettings { get; private set; }

        public StreamDialog()
        {
            InitializeComponent();
            btnAccept.Click += BtnAccept_Click;
            btnCancel.Click += (s, e) => Close(false);
            btnMax.Click += (s, e) => { nudFrequency.Value = CurrentMaxFrequency(); UpdateInfo(); };
            ddFirstChannel.SelectionChanged += (s, e) => { if (!updating) UpdateChannelCounts(); };
            ddChannelCount.SelectionChanged += (s, e) => { if (!updating) UpdateInfo(); };
            nudFrequency.ValueChanged += (s, e) => { if (!updating) UpdateInfo(); };
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            this.FixStartupPosition();
        }

        static string SettingsFile(AnalyzerDriverBase driver) => $"streamSettings{driver.DriverType}.json";

        public void Initialize(AnalyzerDriverBase Driver, StreamInfo Info)
        {
            driver = Driver;
            info = Info;

            updating = true;
            ddFirstChannel.ItemsSource = Enumerable.Range(0, Driver.ChannelCount).Select(c => $"Channel {c + 1}").ToArray();
            ddFirstChannel.SelectedIndex = 0;
            updating = false;

            var saved = AppSettingsManager.GetSettings<StreamSession>(SettingsFile(Driver));

            if (saved != null && saved.FirstChannel >= 0 && saved.FirstChannel < Driver.ChannelCount)
            {
                updating = true;
                ddFirstChannel.SelectedIndex = saved.FirstChannel;
                updating = false;
                UpdateChannelCounts(saved.ChannelCount);
                nudFrequency.Value = saved.Frequency;
                ckTestPattern.IsChecked = saved.TestPattern;
            }
            else
            {
                UpdateChannelCounts(8);
                nudFrequency.Value = Math.Min(1000000, CurrentMaxFrequency());
            }

            UpdateInfo();
        }

        int FirstChannel => Math.Max(0, ddFirstChannel.SelectedIndex);
        int ChannelCountSel => ddChannelCount.SelectedItem is int c ? c : 0;
        int CurrentMaxFrequency() => ChannelCountSel > 0 ? info.GetMaxFrequency(ChannelCountSel) : 0;

        void UpdateChannelCounts(int? preferred = null)
        {
            if (driver == null)
                return;

            int previous = preferred ?? ChannelCountSel;
            var counts = info.ChannelCounts.Where(c => FirstChannel + c <= driver.ChannelCount).OrderBy(c => c).ToArray();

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

            lblChannels.Text = $"Streaming channels {FirstChannel + 1} to {FirstChannel + count}, max {maxFreq:n0} Hz for {count} channel(s).";

            double bw = StreamInfo.GetBandwidth(freq, count);
            double pct = info.MaxBytesPerSecond > 0 ? bw * 100.0 / info.MaxBytesPerSecond : 0;
            bool ok = freq > 0 && freq <= maxFreq;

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
                await this.ShowError("Invalid settings", "The selected frequency exceeds the streaming bandwidth of the device.");
                return;
            }

            SelectedSettings = new StreamSession
            {
                FirstChannel = FirstChannel,
                ChannelCount = count,
                Frequency = freq,
                TestPattern = ckTestPattern.IsChecked == true
            };

            AppSettingsManager.PersistSettings(SettingsFile(driver), SelectedSettings);
            Close(true);
        }
    }
}
