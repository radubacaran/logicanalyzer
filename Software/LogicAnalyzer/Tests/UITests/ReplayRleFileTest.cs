using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LogicAnalyzer;
using LogicAnalyzer.Dialogs;
using SharedDriver;

namespace UITests
{
    /// <summary>Debug aid: set LA_RLE_FILE to a 16-channel 2 MHz RLE .bin (CLCapture stream --rle -o) to replay it through the result dialog and viewer.</summary>
    public class ReplayRleFileTest
    {
        [AvaloniaFact]
        public async Task Replay()
        {
            var f = Environment.GetEnvironmentVariable("LA_RLE_FILE");
            if (string.IsNullOrEmpty(f)) return;
            var outDir = Environment.GetEnvironmentVariable("LA_UITEST_SCREENSHOTS")!;
            var d = File.ReadAllBytes(f);
            var store = new RleCaptureStore(new StreamSession { ChannelCount = 16, Frequency = 2_000_000, Mode = StreamMode.Rle });
            store.OnRate(new StreamRate(200_000_000, 100));
            var runs = new List<StreamRun>();
            for (int i = 0; i < d.Length; i += 4) { uint w = BitConverter.ToUInt32(d, i); runs.Add(new StreamRun(w & 0xFFFF, (w >> 16) + 1)); }
            runs[0] = new StreamRun(runs[0].Value, runs[0].Length + 1);
            store.OnRuns(runs.ToArray(), 0);
            store.OnCompleted(StreamEndReason.HostStop, store.SampleCount, null);

            var window = new MainWindow { Width = 1600, Height = 1000 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var dlg = new StreamResultDialog();
            dlg.Initialize(store);
            var t = dlg.ShowDialog<bool>(window);
            for (int i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            dlg.CaptureRenderedFrame()?.Save(Path.Combine(outDir, "replay_dialog.png"));
            dlg.FindControl<Button>("btnLoad")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (await t) await window.LoadStreamWindow(store, dlg.LoadStart, dlg.LoadCount);
            for (int i = 0; i < 30; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            window.CaptureRenderedFrame()?.Save(Path.Combine(outDir, "replay_loaded.png"));
            var session = (CaptureSession)typeof(MainWindow).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            foreach (var c in session.CaptureChannels) { int tr = 0; var s = c.Samples!; for (int i = 1; i < s.Length; i++) if (s[i] != s[i - 1]) tr++; Console.WriteLine($"REPLAY ch{c.ChannelNumber + 1} transitions={tr} first={s[0]}"); }
            Console.WriteLine($"REPLAY start={dlg.LoadStart} count={dlg.LoadCount}");
        }
    }
}
