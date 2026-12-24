using Avalonia.Input;
using Avalonia.Media;
using LogicAnalyzer.Classes;
using System;

namespace LogicAnalyzer
{
    /// <summary>
    /// Whole-window UI zoom (View menu, Ctrl+Alt + / - / 0). Scales the window content with a layout
    /// transform and remembers the level between runs.
    /// </summary>
    public partial class MainWindow
    {
        const string UiZoomFile = "uiZoom.json";
        const double UiZoomMin = 0.5, UiZoomMax = 3.0, UiZoomStep = 0.1;
        double uiZoomLevel = 1.0;

        void InitializeUiZoom()
        {
            mnuZoomIn.Click += (o, e) => SetUiZoom(uiZoomLevel + UiZoomStep);
            mnuZoomOut.Click += (o, e) => SetUiZoom(uiZoomLevel - UiZoomStep);
            mnuZoomReset.Click += (o, e) => SetUiZoom(1.0);

            var saved = AppSettingsManager.GetSettings<UiZoomSettings>(UiZoomFile);
            SetUiZoom(saved?.Zoom ?? 1.0, persist: false);
        }

        void SetUiZoom(double zoom, bool persist = true)
        {
            if (double.IsNaN(zoom))
                zoom = 1.0;

            uiZoomLevel = Math.Round(Math.Clamp(zoom, UiZoomMin, UiZoomMax), 2);
            uiZoom.LayoutTransform = uiZoomLevel == 1.0 ? null : new ScaleTransform(uiZoomLevel, uiZoomLevel);

            if (persist)
                AppSettingsManager.PersistSettings(UiZoomFile, new UiZoomSettings { Zoom = uiZoomLevel });
        }

        /// <summary>Handles Ctrl+Alt + / - / 0 (Shift ignored, so Ctrl+Alt+Shift+= works too).</summary>
        bool HandleUiZoomKey(KeyEventArgs e)
        {
            var mods = e.KeyModifiers & ~KeyModifiers.Shift;
            if (mods != (KeyModifiers.Control | KeyModifiers.Alt))
                return false;

            switch (e.Key)
            {
                case Key.OemPlus:
                case Key.Add:
                    SetUiZoom(uiZoomLevel + UiZoomStep);
                    break;
                case Key.OemMinus:
                case Key.Subtract:
                    SetUiZoom(uiZoomLevel - UiZoomStep);
                    break;
                case Key.D0:
                case Key.NumPad0:
                    SetUiZoom(1.0);
                    break;
                default:
                    return false;
            }

            e.Handled = true;
            return true;
        }
    }
}
