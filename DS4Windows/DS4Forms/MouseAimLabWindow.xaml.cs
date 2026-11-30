/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using DS4Windows;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DS4WinWPF.DS4Forms
{
    /// <summary>
    /// Guided calibration lab for Mouse Aim: shows a path to trace with the mouse, records
    /// what the pipeline actually produced, prints objective metrics and proposes profile
    /// tweaks the user can apply. Desktop only - see PLANO-MOUSEAIM-SMOOTH.md section 3 for
    /// why no in-game overlay exists.
    /// </summary>
    public partial class MouseAimLabWindow : Window
    {
        private const int TraceSamples = 240;
        private const double CanvasMarginPx = 40;

        private readonly MouseAimLabSession session = new MouseAimLabSession();
        private readonly DispatcherTimer redrawTimer;
        private List<LabPoint> guide = new List<LabPoint>();
        private List<LabSuggestion> suggestions = new List<LabSuggestion>();
        private int deviceNum;
        private bool running;

        // Cached canvas geometry (recomputed on resize).
        private double areaW = 1, areaH = 1, areaLeft, areaTop;

        public MouseAimLabWindow()
        {
            InitializeComponent();
            deviceNum = Global.ActiveMouseAimDevice;

            redrawTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(50),
            };
            redrawTimer.Tick += (s, e) =>
            {
                Redraw();
                UpdateCalibrationView();
            };
            redrawTimer.Start();

            traceCombo.SelectedIndex = 1; // S curve is the default: it exercises both axes
            Loaded += (s, e) =>
            {
                UpdateGeometry();
                RebuildGuide();
            };
            // The canvas may only get a real size after the first layout pass; draw again
            // when that happens so the guide is never left blank.
            labCanvas.SizeChanged += (s, e) =>
            {
                UpdateGeometry();
                DrawGuide();
            };
            Closed += (s, e) => Detach();

            // Mouse-like diagnostics tab: refresh a few times per second while it is visible.
            diagTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(250),
            };
            diagTimer.Tick += (s, e) =>
            {
                if (labTabs.SelectedIndex == 2) UpdateDiagnostics();
            };
            diagTimer.Start();
            Closed += (s, e) => diagTimer.Stop();
        }

        private MouseAimOptions Options => Global.GetMouseAimOptions(deviceNum);

        // ------------------------------------------------------------------
        // Trace selection
        // ------------------------------------------------------------------

        private LabTraceKind SelectedKind => traceCombo.SelectedIndex switch
        {
            0 => LabTraceKind.Line,
            1 => LabTraceKind.SCurve,
            2 => LabTraceKind.HalfMoon,
            _ => LabTraceKind.Circle,
        };

        private void TraceCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            RebuildGuide();
        }

        private void RebuildGuide()
        {
            guide = MouseAimLab.BuildTrace(SelectedKind, TraceSamples);
            UpdateGeometry();
            DrawGuide();
        }

        // ------------------------------------------------------------------
        // Layout
        // ------------------------------------------------------------------

        private void UpdateGeometry()
        {
            areaW = Math.Max(1, labCanvas.ActualWidth);
            areaH = Math.Max(1, labCanvas.ActualHeight);
            areaLeft = CanvasMarginPx;
            areaTop = CanvasMarginPx;
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            UpdateGeometry();
            DrawGuide();
            Redraw();
        }

        private Point ToCanvas(double nx, double ny)
        {
            double w = Math.Max(1, areaW - 2 * CanvasMarginPx);
            double h = Math.Max(1, areaH - 2 * CanvasMarginPx);
            // Guide coordinates are -1..1 with y up; canvas y grows downward.
            return new Point(areaLeft + (nx + 1.0) * 0.5 * w,
                             areaTop + (1.0 - ny) * 0.5 * h);
        }

        private void DrawGuide()
        {
            if (guide.Count < 2) return;
            var fig = new PathFigure { StartPoint = ToCanvas(guide[0].X, guide[0].Y) };
            var seg = new PolyLineSegment();
            for (int i = 1; i < guide.Count; i++)
            {
                seg.Points.Add(ToCanvas(guide[i].X, guide[i].Y));
            }
            fig.Segments.Add(seg);
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            guidePath.Data = geo;
        }

        // ------------------------------------------------------------------
        // Recording
        // ------------------------------------------------------------------

        private void StartBtn_Click(object sender, RoutedEventArgs e) => StartRun();
        private void StopBtn_Click(object sender, RoutedEventArgs e) => StopRun();

        private void StartRun()
        {
            if (running) return;
            MouseAimOptions opts = Options;
            if (opts == null || !opts.Enabled)
            {
                statusTb.Text = Loc.Get("MouseAimLab.Status.EnableFirst", "Enable mouse aim in the profile first.");
                return;
            }
            if (opts.Mode != MouseAimMode.Raw)
            {
                statusTb.Text = Loc.Get("MouseAimLab.Status.NeedRaw", "The lab measures Raw mode; switch the profile to Raw 1:1.");
                return;
            }
            if (!MouseAim.Instance.IsEnabled)
            {
                statusTb.Text = Loc.Get("MouseAimLab.Status.CaptureOff", "Mouse aim capture is off. Toggle it with the Pause key first.");
                return;
            }

            session.Start(SelectedKind, guide);
            mousePoly.Points.Clear();
            metricsList.ItemsSource = null;
            suggestionList.ItemsSource = null;
            suggestions.Clear();
            applyBtn.IsEnabled = false;

            // Tap the pipeline; detached again in StopRun/Detach.
            MouseAim.Instance.SampleCallback = sample => session.Add(sample);
            running = true;
            startBtn.IsEnabled = false;
            stopBtn.IsEnabled = true;
            statusTb.Text = Loc.Get("MouseAimLab.Status.Recording", "Recording - trace the shape, then press Space or Esc.");
        }

        private void StopRun()
        {
            if (!running) return;
            running = false;
            MouseAim.Instance.SampleCallback = null;
            session.Stop();

            startBtn.IsEnabled = true;
            stopBtn.IsEnabled = false;
            statusTb.Text = Loc.Format("MouseAimLab.Status.Stopped", "Stopped with {0} samples.", session.Count);

            Analyse();
            Redraw();
        }

        private void Analyse()
        {
            List<LabSample> samples = session.Snapshot();
            MouseAimOptions opts = Options;
            LabMetrics metrics = MouseAimLab.Compute(samples, opts, guide);
            if (metrics.IsEmpty)
            {
                statusTb.Text = Loc.Get("MouseAimLab.Status.NotEnough", "Not enough samples. Move the mouse across the shape.");
                return;
            }

            metricsList.ItemsSource = new List<MetricRow>
            {
                new MetricRow(Loc.Get("MouseAimLab.Metric.Samples", "Samples"), metrics.SampleCount.ToString()),
                new MetricRow(Loc.Get("MouseAimLab.Metric.Lag", "Lag"), $"{metrics.LagMs:F0} ms"),
                new MetricRow(Loc.Get("MouseAimLab.Metric.Tail", "Tail after stop"), $"{metrics.TailMs:F0} ms"),
                new MetricRow(Loc.Get("MouseAimLab.Metric.Undershoot", "Undershoot"), $"{metrics.UndershootPct:F0} %"),
                new MetricRow(Loc.Get("MouseAimLab.Metric.Overshoot", "Overshoot"), $"{metrics.OvershootPct:F0} %"),
                new MetricRow(Loc.Get("MouseAimLab.Metric.RestJitter", "Rest jitter"), metrics.RestJitter.ToString("F3")),
                new MetricRow(Loc.Get("MouseAimLab.Metric.Reversals", "Reversals"), metrics.Reversals.ToString()),
                new MetricRow(Loc.Get("MouseAimLab.Metric.Coverage", "Coverage"), $"{metrics.CoveragePct:F0} %"),
            };

            suggestions = MouseAimLab.Suggest(metrics, opts);
            suggestionList.ItemsSource = suggestions.ConvertAll(s => new SuggestionRow(s));
            applyBtn.IsEnabled = suggestions.Count > 0;
            if (suggestions.Count == 0)
            {
                statusTb.Text = Loc.Get("MouseAimLab.Status.NoChanges", "No changes suggested: metrics are within range.");
            }
        }

        // ------------------------------------------------------------------
        // Apply suggestions
        // ------------------------------------------------------------------

        private void ApplyBtn_Click(object sender, RoutedEventArgs e)
        {
            if (suggestions.Count == 0) return;
            MouseAimOptions opts = Options;
            if (opts == null) return;

            foreach (LabSuggestion s in suggestions)
            {
                switch (s.Field)
                {
                    case "DecaySeconds": opts.DecaySeconds = s.To; break;
                    case "PxsPerFullStick": opts.PxsPerFullStick = s.To; break;
                    case "StickDeadzone": opts.StickDeadzone = s.To; break;
                    case "StickAntiDeadzone": opts.StickAntiDeadzone = s.To; break;
                    case "StickResponseCurve": opts.StickResponseCurve = s.To; break;
                    case "JitterPx": opts.JitterPx = s.To; break;
                    case "FlickCarryMs": opts.FlickCarryMs = s.To; break;
                }
            }

            // Persist to the active profile and let the live pipeline re-sync.
            string profileName = Global.ProfilePath[deviceNum];
            if (!string.IsNullOrEmpty(profileName))
            {
                Global.SaveProfile(deviceNum, profileName);
            }
            MouseAim.Instance.ReloadOptions();

            statusTb.Text = Loc.Format("MouseAimLab.Status.Applied", "Applied to profile '{0}'.", profileName);
            suggestions.Clear();
            suggestionList.ItemsSource = null;
            applyBtn.IsEnabled = false;
        }

        // ------------------------------------------------------------------
        // Drawing the live state
        // ------------------------------------------------------------------

        private void Redraw()
        {
            if (!IsLoaded) return;
            if (!session.TryPeekLast(out LabSample last)) return;

            MouseAimOptions opts = Options;
            double pxFull = Math.Max(1.0, opts?.PxsPerFullStick ?? 24.0);
            List<LabSample> samples = session.Snapshot();

            // Stick marker: what the virtual pad is doing right now.
            Point stickPos = ToCanvas(Math.Clamp(last.DeflX, -1, 1), Math.Clamp(-last.DeflY, -1, 1));
            Canvas.SetLeft(stickDot, stickPos.X - stickDot.Width / 2);
            Canvas.SetTop(stickDot, stickPos.Y - stickDot.Height / 2);

            // Stick widget: Canvas.Top grows downward and deflY is positive when the mouse
            // moves down (verified against exported CSVs: dy>0 -> deflY>0). So the sign is
            // used as-is here; negating it flipped the vertical axis on screen.
            double half = stickCanvas.Width / 2;
            Canvas.SetLeft(stickValRec, half + Math.Clamp(last.DeflX, -1, 1) * half - stickValRec.Width / 2);
            Canvas.SetTop(stickValRec, half + Math.Clamp(last.DeflY, -1, 1) * half - stickValRec.Height / 2);

            // Mouse path: accumulated mouse distance expressed in the same "full stick"
            // units the pipeline uses, so the blue line and the yellow dot are comparable.
            mousePoly.Points.Clear();
            double accX = 0, accY = 0;
            int startIdx = Math.Max(0, samples.Count - 600);
            for (int i = startIdx; i < samples.Count; i++)
            {
                accX += samples[i].Dx / pxFull;
                accY += samples[i].Dy / pxFull;
                mousePoly.Points.Add(ToCanvas(Math.Clamp(accX, -1, 1), Math.Clamp(-accY, -1, 1)));
            }

            if (mousePoly.Points.Count > 0)
            {
                Point head = mousePoly.Points[mousePoly.Points.Count - 1];
                Canvas.SetLeft(cursorDot, head.X - cursorDot.Width / 2);
                Canvas.SetTop(cursorDot, head.Y - cursorDot.Height / 2);
            }
        }

        // ------------------------------------------------------------------
        // Misc
        // ------------------------------------------------------------------

        private void ExportBtn_Click(object sender, RoutedEventArgs e)
        {
            string file = session.ExportCsv();
            statusTb.Text = file != null
                ? Loc.Format("MouseAimLab.Status.Exported", "Saved {0}", file)
                : Loc.Get("MouseAimLab.Status.NothingToExport", "Nothing to export yet.");
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (labTabs.SelectedIndex == 2)
            {
                return; // diagnostics tab: no trace/calibration keys
            }
            if (labTabs.SelectedIndex == 1)
            {
                // Calibration tab: keyboard too, because exclusive capture swallows clicks.
                if (e.Key == Key.F5) { StartCalibration(); e.Handled = true; }
                else if (e.Key == Key.Escape) { CancelCalibration(); e.Handled = true; }
                else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { SaveCalibration(); e.Handled = true; }
                return;
            }
            if (e.Key == Key.Space) { StartRun(); e.Handled = true; }
            else if (e.Key == Key.Escape) { StopRun(); e.Handled = true; }
        }

        // ------------------------------------------------------------------
        // Game calibration (Mouse-like mode)
        // ------------------------------------------------------------------

        private MouseAimCalibration calibration;
        private bool calibrationAttached;

        private void CalStartBtn_Click(object sender, RoutedEventArgs e) => StartCalibration();
        private void CalCancelBtn_Click(object sender, RoutedEventArgs e) => CancelCalibration();
        private void CalSaveBtn_Click(object sender, RoutedEventArgs e) => SaveCalibration();

        private void StartCalibration()
        {
            MouseAimOptions opts = Options;
            if (opts == null || !opts.Enabled)
            {
                calStatusTb.Text = Loc.Get("MouseAimLab.Status.EnableFirst", "Enable mouse aim in the profile first.");
                return;
            }
            if (!MouseAim.Instance.IsEnabled)
            {
                calStatusTb.Text = Loc.Get("MouseAimLab.Status.CaptureOff", "Mouse aim capture is off. Toggle it with the Pause key first.");
                return;
            }
            if (running) StopRun();

            bool ads = calAdsCheck.IsChecked == true;
            double knownDz = -1;
            if (ads)
            {
                // ADS pass reuses the hip deadzone (the stick deadzone does not change with ADS).
                if (GameCurve.FromPoints(opts.GameDeadzone, GameCurve.ParsePoints(opts.GameCurve)) == null)
                {
                    calStatusTb.Text = Loc.Get("MouseAimCal.Status.NeedHipFirst", "Run the normal (hip) calibration first, then the ADS pass.");
                    return;
                }
                knownDz = opts.GameDeadzone;
            }

            calibration = new MouseAimCalibration();
            MouseAim.Instance.BeginCalibration(calibration, ads, knownDz);
            calibrationAttached = true;
            calResultsList.ItemsSource = null;
            calStartBtn.IsEnabled = false;
            calCancelBtn.IsEnabled = true;
            calSaveBtn.IsEnabled = false;
            calStatusTb.Text = Loc.Get("MouseAimCal.Status.Armed", "ARMED: nothing moves yet. Alt-Tab to the game and press SCROLL LOCK to begin. Follow the beeps (see the legend above). Keys here: F5 start, Esc cancel, Ctrl+S save.");
            UpdateCalibrationView();
        }

        private void CancelCalibration()
        {
            if (!calibrationAttached) return;
            MouseAim.Instance.EndCalibration();
            calibrationAttached = false;
            calStartBtn.IsEnabled = true;
            calCancelBtn.IsEnabled = false;
            calSaveBtn.IsEnabled = false;
            calInstructionTb.Text = Loc.Get("MouseAimCal.I.Cancelled", "Calibration cancelled.");
        }

        private void SaveCalibration()
        {
            if (calibration == null || calibration.Current != MouseAimCalibration.Phase.Done) return;
            GameCurve curve = calibration.BuildCurve();
            MouseAimOptions opts = Options;
            if (curve == null || opts == null)
            {
                calStatusTb.Text = Loc.Get("MouseAimCal.Status.BadCurve", "The measurements could not form a curve (speeds must grow with the stick). Run it again.");
                return;
            }

            string stored = GameCurve.FormatPoints(calibration.Results);
            if (calibration.IsAds)
            {
                opts.GameCurveAds = stored;
            }
            else
            {
                opts.GameDeadzone = Math.Round(calibration.Deadzone, 4);
                opts.GameCurve = stored;
            }

            string profileName = Global.ProfilePath[deviceNum];
            if (!string.IsNullOrEmpty(profileName))
            {
                Global.SaveProfile(deviceNum, profileName);
            }
            MouseAim.Instance.ReloadOptions();
            calSaveBtn.IsEnabled = false;
            calStatusTb.Text = Loc.Format("MouseAimCal.Status.Saved",
                "Saved to profile '{0}': deadzone {1:F1}%, max {2:F0} deg/s. Switch the profile to Mouse-like mode to use it.",
                profileName, opts.GameDeadzone * 100, curve.MaxOmega);
        }

        private void UpdateCalibrationView()
        {
            if (calibration == null) return;
            calInstructionTb.Text = Loc.Text(calibration.InstructionText);
            calStickTb.Text = calibration.IsActive ? Loc.Format("MouseAimCal.StickNow", "stick {0:F1}%", calibration.StickX * 100) : "";

            int count = calibration.Results.Count;
            if (calResultsList.Items.Count != count + (calibration.Deadzone >= 0 ? 1 : 0))
            {
                var rows = new List<CalRow>();
                if (calibration.Deadzone >= 0)
                {
                    rows.Add(new CalRow(Loc.Get("MouseAimCal.RowDeadzone", "deadzone"), $"{calibration.Deadzone * 100:F1}%"));
                }
                foreach (var r in calibration.Results)
                {
                    rows.Add(new CalRow($"{r.s * 100:F0}%", Loc.Format("MouseAimCal.SpeedValue", "{0:F1} deg/s", r.w)));
                }
                calResultsList.ItemsSource = rows;
            }

            if (calibrationAttached && !calibration.IsActive)
            {
                // Finished, failed or cancelled: give the stick back to the mouse.
                MouseAim.Instance.EndCalibration();
                calibrationAttached = false;
                calStartBtn.IsEnabled = true;
                calCancelBtn.IsEnabled = false;
                calSaveBtn.IsEnabled = calibration.Current == MouseAimCalibration.Phase.Done;
            }
        }

        private sealed class CalRow
        {
            public CalRow(string stick, string speed)
            {
                Stick = stick;
                Speed = speed;
            }

            public string Stick { get; }
            public string Speed { get; }
        }

        private void Detach()
        {
            running = false;
            redrawTimer.Stop();
            MouseAim.Instance.SampleCallback = null;
            session.Reset();
            if (calibrationAttached)
            {
                MouseAim.Instance.EndCalibration();
                calibrationAttached = false;
            }
        }

        // ------------------------------------------------------------------
        // Mouse-like diagnostics
        // ------------------------------------------------------------------

        private readonly DispatcherTimer diagTimer;

        private void DiagResetBtn_Click(object sender, RoutedEventArgs e)
        {
            MouseAim.Instance.ResetMouseLikeStats();
            UpdateDiagnostics();
        }

        private void UpdateDiagnostics()
        {
            MouseAimOptions opts = Options;
            diagNoticeTb.Visibility = opts != null && opts.Mode != MouseAimMode.MouseLike
                ? Visibility.Visible : Visibility.Collapsed;

            MouseLikeStatsSnapshot st = MouseAim.Instance.GetMouseLikeStats();
            string none = Loc.Get("MouseAimLab.Diag.None", "—");
            string Pct(double v) => double.IsNaN(v) ? none : $"{v * 100:F0} %";
            string Ms(double v) => double.IsNaN(v) ? none : $"{v:F0} ms";

            double dpi = opts?.MouseDpi ?? 0;
            string speed = st.PeakCountsPerSec <= 0 ? none
                : dpi > 0
                    ? Loc.Format("MouseAimLab.Diag.CmPerSec", "{0:F0} counts/s (≈ {1:F0} cm/s)", st.PeakCountsPerSec, st.PeakCountsPerSec / dpi * 2.54)
                    : Loc.Format("MouseAimLab.Diag.CountsPerSec", "{0:F0} counts/s", st.PeakCountsPerSec);

            diagList.ItemsSource = new List<MetricRow>
            {
                new MetricRow(Loc.Get("MouseAimLab.Diag.Gestures", "Gestures measured (5° or more)"), st.Gestures.ToString()),
                new MetricRow(Loc.Get("MouseAimLab.Diag.LastFidelity", "Distance fidelity, last gesture"), Pct(st.LastFidelity)),
                new MetricRow(Loc.Get("MouseAimLab.Diag.AvgFidelity", "Distance fidelity, average (last 20)"), Pct(st.AvgFidelity)),
                new MetricRow(Loc.Get("MouseAimLab.Diag.LastTurn", "Last gesture: asked / turned"),
                    st.Gestures == 0 ? none : Loc.Format("MouseAimLab.Diag.Deg", "{0:F1}° / {1:F1}°", st.LastRequestedDeg, st.LastTurnedDeg)),
                new MetricRow(Loc.Get("MouseAimLab.Diag.LastMaxStick", "Highest stick, last gesture"), $"{st.LastMaxStick * 100:F0} %"),
                new MetricRow(Loc.Get("MouseAimLab.Diag.MaxStick", "Highest stick since reset"), $"{st.MaxStick * 100:F0} %"),
                new MetricRow(Loc.Get("MouseAimLab.Diag.Saturated", "Time with stick at 100% while moving"), $"{st.SaturatedPct:F1} %"),
                new MetricRow(Loc.Get("MouseAimLab.Diag.MaxOwed", "Largest owed balance (flick)"), $"{st.MaxOwedDeg:F1}°"),
                new MetricRow(Loc.Get("MouseAimLab.Diag.LastStop", "Aim stop time, last gesture"), Ms(st.LastStopMs)),
                new MetricRow(Loc.Get("MouseAimLab.Diag.AvgStop", "Aim stop time, average"), Ms(st.AvgStopMs)),
                new MetricRow(Loc.Get("MouseAimLab.Diag.PeakSpeed", "Peak mouse speed"), speed),
                new MetricRow(Loc.Get("MouseAimLab.Diag.PollRate", "Mouse polling rate (measured)"), st.PollHz > 0 ? $"{st.PollHz:F0} Hz" : none),
                new MetricRow(Loc.Get("MouseAimLab.Diag.Noise", "Lift-off noise ignored / reversals"), $"{st.NoiseIgnored} / {st.ReversalDrops}"),
            };
        }

        private sealed class MetricRow
        {
            public MetricRow(string name, string value)
            {
                Name = name;
                Value = value;
            }

            public string Name { get; }
            public string Value { get; }
        }

        private sealed class SuggestionRow
        {
            public SuggestionRow(in LabSuggestion s)
            {
                Field = s.Field;
                FromText = s.From.ToString("F2");
                ToText = s.To.ToString("F2");
                Reason = s.ReasonText.IsEmpty ? s.Reason : Loc.Text(s.ReasonText);
            }

            public string Field { get; }
            public string Reason { get; }
            public string FromText { get; }
            public string ToText { get; }
        }
    }
}
