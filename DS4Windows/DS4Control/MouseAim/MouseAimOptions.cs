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

using System;
using System.IO;
using System.Text.Json;
using System.Xml.Serialization;

namespace DS4Windows
{
    public enum MouseAimStickTarget
    {
        Right = 0,
        Left = 1
    }

    /// <summary>How mouse movement becomes a virtual stick deflection.</summary>
    public enum MouseAimMode
    {
        /// <summary>Stick follows mouse speed (px/s); still mouse eases back to center.</summary>
        Velocity = 0,
        /// <summary>Stick follows absolute cursor position relative to screen center.</summary>
        Position = 1,
        /// <summary>Direct pixels-to-stick (like mouse emulators): full 1:1 feel, exponential decay to center.</summary>
        Raw = 2,
        /// <summary>
        /// Calibrated mouse feel: mouse distance -> exact camera degrees, using a measured
        /// model of the game's stick curve (see MouseAimMouseLike.cs / MouseAimCalibration.cs).
        /// </summary>
        MouseLike = 3
    }

    /// <summary>Smoothing applied between raw samples and the stick output.</summary>
    public enum MouseAimSmoothing
    {
        /// <summary>Exponential moving average (fast, low latency).</summary>
        Ema = 0,
        /// <summary>One Euro filter (stronger jitter removal, adds slight lag).</summary>
        OneEuro = 1
    }

    // Phase 1 settings for real-mouse capture mapped to a virtual Xbox stick
    public class MouseAimOptions
    {
        // Master switch for mouse-aim capture
        public bool Enabled { get; set; } = false;

        // Multiplier applied to mouse velocity before it is mapped to the stick (1.0 = default)
        public double Sensitivity { get; set; } = 1.0;

        // Mouse speed in raw (unscaled) pixels/second that maps to full stick deflection
        public double FullSpeedPxPerSec { get; set; } = 1200.0;

        // Exponential smoothing amount, 0 (raw/noisy) .. 0.95 (heavily smoothed).
        // Keep at 0.0..0.2 in Velocity mode: the pipeline already applies its own
        // velocity low-pass + decay, and extra EMA makes the stick feel elastic.
        public double Smoothing { get; set; } = 0.0;

        public bool InvertX { get; set; } = false;
        public bool InvertY { get; set; } = false;

        // Which virtual stick receives the mouse movement
        public MouseAimStickTarget TargetStick { get; set; } = MouseAimStickTarget.Right;

        // Mapping mode: Velocity (speed based, phase 1) or Position (cursor location)
        public MouseAimMode Mode { get; set; } = MouseAimMode.Velocity;

        // Raw mode only: mouse pixels (unscaled) that move the stick to full deflection.
        // Lower = more sensitive. This is the "1:1" feel - 1 px in = fixed % of stick out.
        // Default 48 pairs with a higher in-game sensitivity: slow drags feel the same but a
        // saturated flick now spins at twice the ceiling (see FlickCarryMs).
        public double PxsPerFullStick { get; set; } = 48.0;

        // Raw mode only: seconds for a stopped stick to ease back ~95% to center.
        // The game's aim assist then takes over from there (like a real DS4).
        // Default 0.06 (validated 16/11): short tail, so no "sliding" after the mouse stops.
        public double DecaySeconds { get; set; } = 0.06;

        // Raw mode only: minimum sustained mouse speed (raw pixels/second) for movement to be
        // counted as deliberate. The sensor keeps emitting ~1-2 px jitter even while the mouse
        // is still on the pad; because the delivery path bundles ~75 ms of events together
        // (the Windows low-level mouse hook does not forward each 1 kHz sample), a size-based
        // threshold cannot tell them apart - but a speed-based one can: deliberate motion runs
        // thousands of px/s, residual jitter runs a few tens of px/s at most. Set 0 to disable.
        public double JitterPx { get; set; } = 60.0;

        // Raw mode only: how long a saturated flick may keep the stick pinned after the
        // mouse stops, in milliseconds (0 = off, old behaviour: overshoot is discarded).
        // A fast flick covers far more pixels than the stick can represent in the few
        // ticks it lasts, so without this a short flick barely turns while a slow drag
        // turns a lot. Paying the overflow back as a short hold makes rotation
        // proportional to distance. Keep it short so the aim never "slides" after stop.
        public double FlickCarryMs { get; set; } = 130.0;

        // ---- Output loop (all modes) ----

        // How often the virtual pad report is refreshed while mouse aim is on (Hz). A new
        // mouse packet also triggers an immediate refresh (at most one per millisecond).
        public int OutputRateHz { get; set; } = 500;

        // ---- MouseLike mode ----

        // Camera degrees per raw mouse count (horizontal). 0.022 at 1600 DPI ~ 26 cm/360.
        public double DegPerCount { get; set; } = 0.022;

        // Mouse DPI, only used to show the sensitivity as "cm per 360°" in the editor.
        public int MouseDpi { get; set; } = 800;

        // Vertical sensitivity relative to horizontal (1 = same degrees per count).
        public double YRatio { get; set; } = 1.0;

        // Longest time (ms) a saturated flick may keep the stick pinned to pay back the
        // distance the game could not turn yet. Also bounds any "slide" after stopping.
        public double FlickHoldMaxMs { get; set; } = 150.0;

        // One Euro filter on the speed estimate (MouseLike only). MinCutoff 0 = no filter.
        public double MouseLikeMinCutoff { get; set; } = 4.0;
        public double MouseLikeBeta { get; set; } = 0.01;

        // Game model. Deadzone = stick fraction where the game starts turning.
        // Curves are "stick:deg_per_sec;..." measured by the Mouse Aim Lab calibration.
        // Empty curve = linear fallback up to FallbackMaxTurnDegPerSec.
        public double GameDeadzone { get; set; } = 0.0;
        public string GameCurve { get; set; } = "";
        public string GameCurveAds { get; set; } = "";
        public double FallbackMaxTurnDegPerSec { get; set; } = 400.0;

        // Mouse button that is held for aim-down-sight (selects GameCurveAds when calibrated):
        // "" (none), "Left", "Right" or "Middle".
        public string AdsMouseButton { get; set; } = "Right";

        [XmlIgnore]
        public string[] AdsMouseButtonChoices { get; } = { "", "Left", "Right", "Middle" };

        // Mouse sensitivity while the ADS button is held, as a multiplier of DegPerCount
        // (1 = same degrees per count as hip fire). The game turns much slower in ADS, so at 1
        // a normal hand movement asks for more than the game can turn and the stick sits at
        // 100%. The calibration summary suggests the game's own ADS/hip speed ratio.
        public double AdsSensitivity { get; set; } = 1.0;

        /// <summary>Degrees per count used by the MouseLike mode (ADS multiplier applied when held).</summary>
        public double MouseLikeDegPerCount(bool adsHeld)
        {
            double d = Math.Max(0.0, DegPerCount);
            return adsHeld ? d * Math.Clamp(AdsSensitivity, 0.01, 5.0) : d;
        }

        /// <summary>Game ADS max speed / hip max speed from the calibration (NaN if either is missing).</summary>
        public static double GameAdsRatio(double deadzone, string hipCurve, string adsCurve)
        {
            var hip = DS4Windows.GameCurve.FromPoints(deadzone, DS4Windows.GameCurve.ParsePoints(hipCurve));
            var ads = DS4Windows.GameCurve.FromPoints(deadzone, DS4Windows.GameCurve.ParsePoints(adsCurve));
            if (hip == null || ads == null || !(hip.MaxOmega > 0)) return double.NaN;
            return ads.MaxOmega / hip.MaxOmega;
        }

        /// <summary>Human readable calibration state for the profile editor.</summary>
        [XmlIgnore]
        [System.Text.Json.Serialization.JsonIgnore]
        public string GameCalibrationSummary
        {
            get
            {
                var hip = DS4Windows.GameCurve.FromPoints(GameDeadzone, DS4Windows.GameCurve.ParsePoints(GameCurve));
                var ads = DS4Windows.GameCurve.FromPoints(GameDeadzone, DS4Windows.GameCurve.ParsePoints(GameCurveAds));
                LocText h = hip != null
                    ? new LocText("MouseAim.Summary.HipCalibrated", "hip calibrated (max {0:F0} deg/s)", hip.MaxOmega)
                    : new LocText("MouseAim.Summary.HipNotCalibrated", "hip NOT calibrated (linear, {0:F0} deg/s)", FallbackMaxTurnDegPerSec);
                LocText a = ads != null
                    ? new LocText("MouseAim.Summary.AdsCalibrated", ", ADS calibrated (max {0:F0} deg/s)", ads.MaxOmega)
                    : new LocText("MouseAim.Summary.AdsUsesHip", ", ADS uses hip curve");
                string text = Loc.Format("MouseAim.Summary", "Game deadzone {0:F1}%, {1}{2}. Calibrate in Mouse Aim Lab.",
                    GameDeadzone * 100, h, a);
                double ratio = GameAdsRatio(GameDeadzone, GameCurve, GameCurveAds);
                if (!double.IsNaN(ratio))
                {
                    text += " " + Loc.Format("MouseAim.Summary.AdsRatio",
                        "In this game ADS turns at {0:F2}x the hip speed: an ADS sensitivity of {0:F2} keeps the same feel as a controller.", ratio);
                }
                return text;
            }
        }

        // Smoothing algorithm used for the stick output
        public MouseAimSmoothing SmoothingType { get; set; } = MouseAimSmoothing.Ema;

        // Output deadzone applied to BOTH mapped stick axes, as a fraction of full
        // deflection: |value| below this is sent to the game as center (0). This is
        // the game-side counterpart of what remappers like reWASD call "Deflection
        // Low": keep it close to the in-game stick deadzone (~5-10%) so any residual
        // micro-deflection from sensor jitter or decay never leaks to the camera.
        // Applies in all modes; 0 disables it.
        public double StickDeadzone { get; set; } = 0.10;

        // Minimum output magnitude sent as soon as the stick leaves the deadzone. Games
        // apply their OWN stick deadzone on top of ours, so a small deflection is simply
        // ignored by the camera; this lifts the output past it (PowerAim recommends 0.10,
        // MatrixX uses a GameDeadzone offset). 0 disables it.
        public double StickAntiDeadzone { get; set; } = 0.0;

        // Exponent applied to the output magnitude after the deadzone stages:
        //   1.0 = linear (default, no change)
        //   >1  = finer near the centre, faster at the edge
        //   <1  = faster near the centre
        public double StickResponseCurve { get; set; } = 1.0;

        // One Euro filter parameters (used when SmoothingType is OneEuro, always in Position mode)
        public double OneEuroMinCutoff { get; set; } = 1.5;
        public double OneEuroBeta { get; set; } = 0.0;

        // Map physical mouse buttons onto Xbox buttons (empty string = unbound).
        // Shorthand names accepted: A B X Y LT RT LB RB LS RS Start Back Up Down Left Right
        public bool BindButtons { get; set; } = true;
        public string LmbButton { get; set; } = "RT";
        public string RmbButton { get; set; } = "RB";
        public string MmbButton { get; set; } = "LB";

        // Diagnostic log for the mouse aim pipeline (dedicated file Logs/mouseaim_debug.txt).
        // Off by default; when off, no string is formatted on the ~120 Hz hot path.
        public bool DebugLogging { get; set; } = false;

        // Read-only choice lists for WPF ComboBox ItemsSource bindings.
        // Read-only properties are invisible to XmlSerializer, so these never
        // end up in profile XML or the legacy JSON.
        [XmlIgnore]
        public string[] ModeChoices { get; } = { "Velocity (speed based)", "Position (cursor based)" };

        [XmlIgnore]
        public string[] StickTargetChoices { get; } = { "Right stick", "Left stick" };

        [XmlIgnore]
        public string[] SmoothingTypeChoices { get; } = { "EMA (exponential moving average)", "One Euro filter" };

        [XmlIgnore]
        public string[] ButtonChoices { get; } =
        {
            "", "A", "B", "X", "Y", "LT", "RT", "LB", "RB", "LS", "RS",
            "Start", "Back", "Up", "Down", "Left", "Right"
        };

        // Empty stored value = unbound (shown as a blank combo entry)
        public const string UnboundButton = "";

        public MouseAimOptions Clone()
        {
            return (MouseAimOptions)MemberwiseClone();
        }

        public void CopyFrom(MouseAimOptions other)
        {
            if (other == null) return;
            Enabled = other.Enabled;
            Sensitivity = other.Sensitivity;
            FullSpeedPxPerSec = other.FullSpeedPxPerSec;
            Smoothing = other.Smoothing;
            PxsPerFullStick = other.PxsPerFullStick;
            DecaySeconds = other.DecaySeconds;
            JitterPx = other.JitterPx;
            FlickCarryMs = other.FlickCarryMs;
            InvertX = other.InvertX;
            InvertY = other.InvertY;
            TargetStick = other.TargetStick;
            Mode = other.Mode;
            SmoothingType = other.SmoothingType;
            StickDeadzone = other.StickDeadzone;
            StickAntiDeadzone = other.StickAntiDeadzone;
            StickResponseCurve = other.StickResponseCurve;
            OneEuroMinCutoff = other.OneEuroMinCutoff;
            OneEuroBeta = other.OneEuroBeta;
            BindButtons = other.BindButtons;
            LmbButton = other.LmbButton;
            RmbButton = other.RmbButton;
            MmbButton = other.MmbButton;
            DebugLogging = other.DebugLogging;
            OutputRateHz = other.OutputRateHz;
            DegPerCount = other.DegPerCount;
            MouseDpi = other.MouseDpi;
            YRatio = other.YRatio;
            FlickHoldMaxMs = other.FlickHoldMaxMs;
            MouseLikeMinCutoff = other.MouseLikeMinCutoff;
            MouseLikeBeta = other.MouseLikeBeta;
            GameDeadzone = other.GameDeadzone;
            GameCurve = other.GameCurve;
            GameCurveAds = other.GameCurveAds;
            FallbackMaxTurnDegPerSec = other.FallbackMaxTurnDegPerSec;
            AdsMouseButton = other.AdsMouseButton;
            AdsSensitivity = other.AdsSensitivity;
        }

        private const string FileName = "mouseaim.json";

        private static readonly JsonSerializerOptions SerOpts = new JsonSerializerOptions { WriteIndented = true };

        public static string ConfigPath => Path.Combine(Global.localAppDataPpath, FileName);

        public static MouseAimOptions Load()
        {
            try
            {
                if (!string.IsNullOrEmpty(Global.localAppDataPpath) && File.Exists(ConfigPath))
                {
                    var options = JsonSerializer.Deserialize<MouseAimOptions>(File.ReadAllText(ConfigPath));
                    if (options != null) return options;
                }
            }
            catch
            {
                // Fall through to defaults on any read failure
            }

            return new MouseAimOptions();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Global.localAppDataPpath);
                File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, SerOpts));
            }
            catch
            {
                // Config file is best-effort only
            }
        }
    }
}
