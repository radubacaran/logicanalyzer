using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using LogicAnalyzer;
using System;
using System.IO;
using Xunit;

namespace UITests
{
    public class UiZoomTests
    {
        static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "LogicAnalyzer", "uiZoom.json");

        static double Scale(LayoutTransformControl c) => (c.LayoutTransform as ScaleTransform)?.ScaleX ?? 1.0;

        [AvaloniaFact]
        public void CtrlAltPlusMinusZero_ScalesWholeWindow()
        {
            //The zoom persists in the user's settings folder: keep whatever was there
            string? saved = File.Exists(SettingsPath) ? File.ReadAllText(SettingsPath) : null;
            try
            {
                if (saved != null) File.Delete(SettingsPath);

                var window = new MainWindow { Width = 1280, Height = 800 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var zoom = window.FindControl<LayoutTransformControl>("uiZoom")!;
                Assert.Equal(1.0, Scale(zoom));

                var ctrlAlt = RawInputModifiers.Control | RawInputModifiers.Alt;
                window.KeyPress(Key.OemPlus, ctrlAlt, PhysicalKey.Equal, null);
                window.KeyPress(Key.OemPlus, ctrlAlt, PhysicalKey.Equal, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1.2, Scale(zoom), 3);
                Save(window, "zoom_120");

                //Persisted and restored by a new window
                var second = new MainWindow { Width = 1280, Height = 800 };
                second.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1.2, Scale(second.FindControl<LayoutTransformControl>("uiZoom")!), 3);
                second.Close();

                window.KeyPress(Key.OemMinus, ctrlAlt, PhysicalKey.Minus, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1.1, Scale(zoom), 3);

                window.KeyPress(Key.D0, ctrlAlt, PhysicalKey.Digit0, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1.0, Scale(zoom));

                //Plain +/- without Ctrl+Alt does not touch the UI zoom
                window.KeyPress(Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1.0, Scale(zoom));
                window.Close();
            }
            finally
            {
                if (saved != null) File.WriteAllText(SettingsPath, saved);
                else if (File.Exists(SettingsPath)) File.Delete(SettingsPath);
            }
        }

        static void Save(Window window, string name)
        {
            var dir = Environment.GetEnvironmentVariable("LA_UITEST_SCREENSHOTS");
            if (string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
        }
    }
}
