using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LogicAnalyzer;
using LogicAnalyzer.Controls;
using static UITests.TestSupport;

namespace UITests
{
    /// <summary>
    /// Debug aid: set LA_RLE_FILE to an RLE .bin saved by CLCapture (stream --rle -o) or "Save raw" (with its .json next
    /// to it, 2 MHz / 16 channels assumed otherwise) and LA_UITEST_SCREENSHOTS to a directory to replay it through the
    /// stream view: whole stream, first edge, analyzed range.
    /// </summary>
    public class ReplayRleFileTest
    {
        [AvaloniaFact]
        public async Task Replay()
        {
            var f = Environment.GetEnvironmentVariable("LA_RLE_FILE");
            if (string.IsNullOrEmpty(f)) return;

            int channels = 16;
            uint sys = 200_000_000, cps = 100;
            if (File.Exists(f + ".json"))
            {
                var info = System.Text.Json.JsonSerializer.Deserialize<SharedDriver.StreamRawFileInfo>(File.ReadAllText(f + ".json"))!;
                channels = info.ChannelCount;
                sys = info.SysClockHz ?? sys;
                cps = info.CyclesPerSample ?? cps;
            }
            var store = StoreFromRuns(ReadRleRuns(f, channels), channels, sys, cps);

            var window = new MainWindow { Width = 1600, Height = 1000 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.ShowFinishedStream(store);
            await Pump(window, 0.3);
            SaveScreenshot(window, "replay_fit");

            var view = window.FindControl<StreamView>("streamView")!;
            if (view.GoToEdge(true, true))
            {
                await Pump(window, 0.2);
                SaveScreenshot(window, "replay_first_edge");
            }
            Console.WriteLine($"REPLAY {store.SampleCount} samples, first edge {view.NavigationPosition}");

            await window.AnalyzeVisibleRange(true);
            await Pump(window, 0.3);
            SaveScreenshot(window, "replay_analyzed");
            window.Close();
        }
    }
}
