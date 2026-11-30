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
using System.Collections.Generic;

namespace DS4Windows
{
    /// <summary>
    /// Game calibration for the MouseLike mode (state machine, no IO/WPF; unit tested).
    /// Uses only the virtual stick output plus the user's key presses ("mark"), the same
    /// method GIMX/XboxKeyboardMouse use: nothing is read from the game.
    ///   1. Deadzone, coarse: the stick ramps up slowly; mark when the aim starts moving.
    ///   2. Deadzone, fine: slower ramp from just below the coarse value; mark again.
    ///   3. Speed points: for each stick value the user aims at a landmark, marks, the
    ///      stick is held, and the user marks again after the requested turn
    ///      (90 deg / 360 deg / 3 x 360 deg depending on speed). Gives deg/s per stick value.
    /// All times come from the caller (seconds, monotonic).
    /// </summary>
    public sealed class MouseAimCalibration
    {
        /// <summary>Audible cues so the user can follow the run while the game is in front.</summary>
        public enum Cue
        {
            /// <summary>A mark key press was accepted.</summary>
            Mark,
            /// <summary>The stick is starting to move by itself (deadzone ramp).</summary>
            RampStart,
            /// <summary>Ready for the next speed point: aim at a landmark, then mark.</summary>
            NextPoint,
            /// <summary>Measurement too short: same point again, longer.</summary>
            Retry,
            Done,
            Failed,
        }

        /// <summary>
        /// Raised under the caller's lock with the turn (degrees) requested for the current
        /// point; handlers must be quick (queue the sound).
        /// </summary>
        public event Action<Cue, double> CueRaised;

        public enum Phase
        {
            Idle,
            /// <summary>Started but waiting for the first mark (stick centred), so alt-tabbing into the game is safe.</summary>
            Armed,
            DeadzoneCoarse,
            DeadzoneFine,
            PointWaitStart,
            PointRunning,
            Done,
            Failed,
            Cancelled,
        }

        // Ramp speeds (stick units per second) and assumed human reaction time.
        public const double CoarseRate = 0.025;
        public const double FineRate = 0.008;
        public const double ReactionSec = 0.20;
        public const double PauseBetweenSec = 1.0;
        public const double CoarseLimit = 0.50;
        // Each speed measurement should last at least this long, so the end-of-turn
        // reaction time (~0.1-0.25 s) stays a small fraction of it.
        public const double MinRunSec = 4.0;
        // Part of the reaction time removed from each run (people partly anticipate the
        // landmark coming back into the crosshair).
        public const double EndReactionSec = 0.15;
        // Kept short so the turn can be announced by a few beeps (see MouseAim cue sounds).
        private static readonly double[] TurnChoices = { 90, 180, 360, 720, 1080, 1440, 1800 };

        /// <summary>Turn (degrees) requested for the current point.</summary>
        public double CurrentTurnDegrees { get; private set; } = 90;

        public Phase Current { get; private set; } = Phase.Idle;
        public bool IsAds { get; private set; }
        public double StickX { get; private set; }
        public double Deadzone { get; private set; } = -1;
        public int PointIndex { get; private set; }
        public IReadOnlyList<double> PointStick => points;
        public IReadOnlyList<(double s, double w)> Results => results;
        /// <summary>What the user should do now, as a translatable text (key + English fallback).</summary>
        public LocText InstructionText { get; private set; } = new LocText(null, "");

        /// <summary>English instruction (tests/logs). The UI shows Loc.Text(InstructionText).</summary>
        public string Instruction => InstructionText.ToString();

        public bool IsActive => Current == Phase.Armed || Current == Phase.DeadzoneCoarse || Current == Phase.DeadzoneFine ||
                                Current == Phase.PointWaitStart || Current == Phase.PointRunning;

        private readonly List<double> points = new List<double>();
        private readonly List<(double s, double w)> results = new List<(double s, double w)>();
        private double phaseStart;
        private double rampFrom;
        private double coarse;
        private bool rampCueSent;
        private bool skipDeadzone;

        /// <summary>
        /// Start a run. <paramref name="knownDeadzone"/> &gt;= 0 skips the deadzone phases
        /// (used for the ADS pass, the deadzone does not change with ADS).
        /// </summary>
        public void Start(double now, bool ads, double knownDeadzone)
        {
            IsAds = ads;
            results.Clear();
            points.Clear();
            PointIndex = 0;
            StickX = 0;
            skipDeadzone = knownDeadzone >= 0;
            Deadzone = skipDeadzone ? knownDeadzone : -1;
            // Nothing moves until the first mark: the user switches to the game first.
            Current = Phase.Armed;
            phaseStart = now;
            InstructionText = skipDeadzone
                ? new LocText("MouseAimCal.I.ArmedAds", "ARMED - the stick stays centred. Switch to the game, stand still, then press SCROLL LOCK to begin. (ADS pass: hold the ADS button during each turn.)")
                : new LocText("MouseAimCal.I.Armed", "ARMED - the stick stays centred. Switch to the game, stand still, then press SCROLL LOCK to begin.");
        }

        private void Raise(Cue cue)
        {
            try { CueRaised?.Invoke(cue, CurrentTurnDegrees); } catch { }
        }

        private void EnterDeadzoneCoarse(double now)
        {
            Current = Phase.DeadzoneCoarse;
            phaseStart = now;
            rampFrom = 0;
            rampCueSent = false;
            StickX = 0;
            InstructionText = new LocText("MouseAimCal.I.DeadzoneCoarse", "Deadzone (1/2): hands off. After the double beep the aim starts turning RIGHT by itself - press SCROLL LOCK the moment it starts moving.");
        }

        public void Cancel()
        {
            StickX = 0;
            if (IsActive)
            {
                Current = Phase.Cancelled;
                InstructionText = new LocText("MouseAimCal.I.Cancelled", "Calibration cancelled.");
            }
        }

        /// <summary>Advance ramps; call every output tick.</summary>
        public void Update(double now)
        {
            switch (Current)
            {
                case Phase.DeadzoneCoarse:
                case Phase.DeadzoneFine:
                {
                    double t = now - phaseStart - PauseBetweenSec;
                    if (t < 0)
                    {
                        StickX = 0;
                        break;
                    }
                    if (!rampCueSent)
                    {
                        rampCueSent = true;
                        Raise(Cue.RampStart);
                    }
                    double rate = Current == Phase.DeadzoneCoarse ? CoarseRate : FineRate;
                    StickX = rampFrom + t * rate;
                    if (StickX > CoarseLimit)
                    {
                        StickX = 0;
                        Current = Phase.Failed;
                        InstructionText = new LocText("MouseAimCal.I.Failed", "No mark received before 50% deflection. Is the game focused and is mouse aim active? Start again.");
                        Raise(Cue.Failed);
                    }
                    break;
                }
                case Phase.PointWaitStart:
                    StickX = 0;
                    break;
                case Phase.PointRunning:
                    StickX = points[PointIndex];
                    break;
                default:
                    StickX = 0;
                    break;
            }
        }

        /// <summary>The user pressed the mark key.</summary>
        public void Mark(double now)
        {
            switch (Current)
            {
                case Phase.Armed:
                    Raise(Cue.Mark);
                    if (skipDeadzone)
                    {
                        BuildPoints();
                        EnterPointWait(now);
                    }
                    else
                    {
                        EnterDeadzoneCoarse(now);
                    }
                    break;
                case Phase.DeadzoneCoarse:
                {
                    if (now - phaseStart < PauseBetweenSec) return; // ramp had not started
                    double s = StickX - CoarseRate * ReactionSec;
                    coarse = Math.Max(0.0, s);
                    Current = Phase.DeadzoneFine;
                    phaseStart = now;
                    rampFrom = Math.Max(0.0, coarse - 0.04);
                    rampCueSent = false;
                    StickX = 0;
                    Raise(Cue.Mark);
                    InstructionText = new LocText("MouseAimCal.I.DeadzoneFine", "Deadzone (2/2): same again, slower. After the double beep, press SCROLL LOCK the moment the aim starts moving.");
                    break;
                }
                case Phase.DeadzoneFine:
                {
                    if (now - phaseStart < PauseBetweenSec) return;
                    double s = StickX - FineRate * ReactionSec;
                    Deadzone = Math.Clamp(s, 0.0, 0.5);
                    Raise(Cue.Mark);
                    BuildPoints();
                    EnterPointWait(now);
                    break;
                }
                case Phase.PointWaitStart:
                    Raise(Cue.Mark);
                    Current = Phase.PointRunning;
                    phaseStart = now;
                    StickX = points[PointIndex];
                    InstructionText = new LocText("MouseAimCal.I.PointRunning",
                        "Point {0}/{1}: turning at {2:F0}% stick. Press SCROLL LOCK when you are back on the landmark after {3}.",
                        PointIndex + 1, points.Count, points[PointIndex] * 100, TurnLabel(CurrentTurnDegrees));
                    break;
                case Phase.PointRunning:
                {
                    double elapsed = now - phaseStart - EndReactionSec;
                    if (elapsed < 0.3) return; // accidental double press
                    double deg = CurrentTurnDegrees;
                    double w = deg / elapsed;
                    if (elapsed < 0.6 * MinRunSec)
                    {
                        // Too quick to be accurate (reaction time is a large share of it):
                        // measure the same point again with a turn sized from this speed.
                        double better = TurnFor(w);
                        if (better > deg)
                        {
                            CurrentTurnDegrees = better;
                            Current = Phase.PointWaitStart;
                            phaseStart = now;
                            StickX = 0;
                            Raise(Cue.Retry);
                            InstructionText = new LocText("MouseAimCal.I.Retry",
                                "Point {0}/{1}: that was too quick to measure well - SAME point again, longer. Crosshair on the landmark, press SCROLL LOCK, mark again after {2}.",
                                PointIndex + 1, points.Count, TurnLabel(CurrentTurnDegrees));
                            break;
                        }
                    }
                    results.Add((points[PointIndex], w));
                    PointIndex++;
                    StickX = 0;
                    if (PointIndex >= points.Count)
                    {
                        Current = Phase.Done;
                        InstructionText = new LocText("MouseAimCal.I.Done", "Done. Review the measured speeds and press Save.");
                        Raise(Cue.Done);
                    }
                    else
                    {
                        EnterPointWait(now);
                    }
                    break;
                }
            }
        }

        public static LocText TurnLabel(double deg)
        {
            if (deg < 135) return new LocText("MouseAimCal.Turn.Quarter", "a QUARTER turn (90 deg)");
            if (deg < 270) return new LocText("MouseAimCal.Turn.Half", "a HALF turn (180 deg)");
            int turns = (int)Math.Round(deg / 360.0);
            return turns == 1
                ? new LocText("MouseAimCal.Turn.One", "ONE full turn (360 deg)")
                : new LocText("MouseAimCal.Turn.Many", "{0} FULL turns ({0} x 360 deg)", turns);
        }

        /// <summary>
        /// Pick the turn for the current point so the run lasts at least MinRunSec, using the
        /// speed predicted from the points measured so far (linear from the deadzone with one
        /// point - an underestimate for power curves, so the turn errs on the long side - and
        /// a power law through the last two points afterwards).
        /// </summary>
        private double ChooseTurn()
        {
            double s = points[PointIndex];
            double dz = Math.Max(0.0, Deadzone);
            double predicted;
            int n = results.Count;
            if (n == 0)
            {
                return 90.0;
            }
            else if (n == 1)
            {
                predicted = results[0].w * (s - dz) / Math.Max(1e-3, results[0].s - dz);
            }
            else
            {
                var a = results[n - 2];
                var b = results[n - 1];
                double ra = Math.Max(1e-3, a.s - dz), rb = Math.Max(1e-3, b.s - dz);
                double k = (b.w > a.w && rb > ra) ? Math.Clamp(Math.Log(b.w / a.w) / Math.Log(rb / ra), 0.5, 4.0) : 1.0;
                predicted = b.w * Math.Pow((s - dz) / rb, k);
            }
            return TurnFor(predicted);
        }

        private static double TurnFor(double degPerSec)
        {
            foreach (double deg in TurnChoices)
            {
                if (deg / Math.Max(1e-3, degPerSec) >= MinRunSec) return deg;
            }
            return TurnChoices[TurnChoices.Length - 1];
        }

        /// <summary>Calibrated curve, or null if the run is not complete.</summary>
        public GameCurve BuildCurve()
        {
            if (Current != Phase.Done || Deadzone < 0) return null;
            return GameCurve.FromPoints(Deadzone, results);
        }

        private void BuildPoints()
        {
            points.Clear();
            double dz = Math.Max(0.0, Deadzone);
            // First point well past the deadzone: right at the edge most games turn so slowly
            // (power / S curves) that even a quarter turn would take minutes.
            double[] candidates = { dz + 0.10, dz + 0.20, 0.40, 0.55, 0.70, 0.85, 1.00 };
            foreach (double c in candidates)
            {
                double v = Math.Clamp(c, 0.0, 1.0);
                if (v <= dz + 0.02) continue;
                if (points.Count > 0 && v - points[points.Count - 1] < 0.04) continue;
                points.Add(v);
            }
        }

        private void EnterPointWait(double now)
        {
            Current = Phase.PointWaitStart;
            phaseStart = now;
            StickX = 0;
            double s = points[PointIndex];
            CurrentTurnDegrees = ChooseTurn();
            Raise(Cue.NextPoint);
            InstructionText = new LocText("MouseAimCal.I.PointWait",
                "Point {0}/{1} ({2:F0}% stick): put the crosshair on a landmark, then press SCROLL LOCK to start. Mark again after {3}.",
                PointIndex + 1, points.Count, s * 100, TurnLabel(CurrentTurnDegrees));
        }
    }
}
