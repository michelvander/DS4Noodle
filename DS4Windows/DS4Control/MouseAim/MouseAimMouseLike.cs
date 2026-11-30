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
using System.Globalization;
using System.Text;

namespace DS4Windows
{
    /// <summary>
    /// Model of how the GAME turns a stick deflection into camera speed:
    /// G(s) = degrees per second for a stick magnitude s (0..1). Zero up to the game's
    /// own deadzone, then a monotone curve through the calibrated points (monotone cubic,
    /// Fritsch-Carlson), so G can be inverted exactly. Pure and IO-free (unit tested).
    /// </summary>
    public sealed class GameCurve
    {
        private readonly double[] xs;   // knots: stick magnitude, strictly increasing, xs[0] = deadzone
        private readonly double[] ys;   // deg/s, strictly increasing, ys[0] = 0
        private readonly double[] ms;   // tangents
        // First segment (deadzone -> first measured point) as a power law: games turn very
        // slowly right past their deadzone (power / S curves), and a cubic through (dz, 0)
        // overestimates that region badly. The exponent comes from the first two points.
        private readonly double firstK;

        public double Deadzone { get; }
        public double MaxOmega { get; }
        public bool IsCalibrated { get; }

        private GameCurve(double[] x, double[] y, bool calibrated)
        {
            xs = x;
            ys = y;
            Deadzone = x[0];
            MaxOmega = y[y.Length - 1];
            IsCalibrated = calibrated;
            ms = ComputeTangents(x, y);
            firstK = 1.0;
            if (x.Length >= 3 && y[1] > 0 && y[2] > y[1])
            {
                double r = (x[2] - x[0]) / (x[1] - x[0]);
                if (r > 1.0001)
                {
                    firstK = Math.Clamp(Math.Log(y[2] / y[1]) / Math.Log(r), 0.5, 4.0);
                }
            }
        }

        /// <summary>Uncalibrated fallback: linear from the deadzone to maxOmega at full stick.</summary>
        public static GameCurve Linear(double deadzone, double maxOmega)
        {
            deadzone = Math.Clamp(deadzone, 0.0, 0.9);
            maxOmega = Math.Max(1.0, maxOmega);
            return new GameCurve(new[] { deadzone, 1.0 }, new[] { 0.0, maxOmega }, false);
        }

        /// <summary>
        /// Build from measured points (stick magnitude, deg/s). Points at or below the
        /// deadzone, and points that are not faster than the previous one, are dropped.
        /// Missing full-stick point is extrapolated from the last segment.
        /// Returns null when fewer than one usable point remains.
        /// </summary>
        public static GameCurve FromPoints(double deadzone, IEnumerable<(double s, double w)> points)
        {
            deadzone = Math.Clamp(deadzone, 0.0, 0.9);
            var list = new List<(double s, double w)>();
            foreach (var p in points)
            {
                if (double.IsNaN(p.s) || double.IsNaN(p.w) || double.IsInfinity(p.w)) continue;
                double s = Math.Clamp(p.s, 0.0, 1.0);
                if (s <= deadzone + 1e-4 || p.w <= 0) continue;
                list.Add((s, p.w));
            }
            list.Sort((a, b) => a.s.CompareTo(b.s));

            var x = new List<double> { deadzone };
            var y = new List<double> { 0.0 };
            foreach (var p in list)
            {
                if (p.s <= x[x.Count - 1] + 1e-4) continue;      // duplicate stick value
                if (p.w <= y[y.Count - 1]) continue;              // non-monotone measurement
                x.Add(p.s);
                y.Add(p.w);
            }
            if (x.Count < 2) return null;

            if (x[x.Count - 1] < 0.999)
            {
                int n = x.Count;
                double slope = (y[n - 1] - y[n - 2]) / (x[n - 1] - x[n - 2]);
                x.Add(1.0);
                y.Add(y[n - 1] + slope * (1.0 - x[n - 1]));
            }
            else
            {
                x[x.Count - 1] = 1.0;
            }

            return new GameCurve(x.ToArray(), y.ToArray(), true);
        }

        /// <summary>Camera speed (deg/s, >= 0) for stick magnitude s (0..1).</summary>
        public double Eval(double s)
        {
            if (double.IsNaN(s)) return 0.0;
            s = Math.Abs(s);
            if (s <= xs[0]) return 0.0;
            if (s >= 1.0) return MaxOmega;
            if (s < xs[1])
            {
                return ys[1] * Math.Pow((s - xs[0]) / (xs[1] - xs[0]), firstK);
            }

            int i = Array.BinarySearch(xs, s);
            if (i >= 0) return ys[i];
            i = ~i - 1;                       // segment [i, i+1]
            if (i < 0) return 0.0;
            if (i >= xs.Length - 1) return MaxOmega;

            double h = xs[i + 1] - xs[i];
            double t = (s - xs[i]) / h;
            double t2 = t * t, t3 = t2 * t;
            double h00 = 2 * t3 - 3 * t2 + 1;
            double h10 = t3 - 2 * t2 + t;
            double h01 = -2 * t3 + 3 * t2;
            double h11 = t3 - t2;
            return h00 * ys[i] + h10 * h * ms[i] + h01 * ys[i + 1] + h11 * h * ms[i + 1];
        }

        /// <summary>
        /// Smallest stick magnitude whose speed is >= omega (deg/s). 0 for omega <= 0,
        /// 1 for omega >= MaxOmega. For tiny positive omega this is just past the deadzone,
        /// which is exactly the anti-deadzone the game needs.
        /// </summary>
        public double Inverse(double omega)
        {
            if (double.IsNaN(omega) || omega <= 0) return 0.0;
            if (omega >= MaxOmega) return 1.0;
            double lo = xs[0], hi = 1.0;
            for (int k = 0; k < 40; k++)
            {
                double mid = 0.5 * (lo + hi);
                if (Eval(mid) < omega) lo = mid; else hi = mid;
            }
            return hi;
        }

        // Fritsch-Carlson monotone cubic tangents.
        private static double[] ComputeTangents(double[] x, double[] y)
        {
            int n = x.Length;
            var m = new double[n];
            if (n == 2)
            {
                double d = (y[1] - y[0]) / (x[1] - x[0]);
                m[0] = m[1] = d;
                return m;
            }

            var delta = new double[n - 1];
            for (int i = 0; i < n - 1; i++) delta[i] = (y[i + 1] - y[i]) / (x[i + 1] - x[i]);

            m[0] = delta[0];
            m[n - 1] = delta[n - 2];
            for (int i = 1; i < n - 1; i++)
            {
                m[i] = (delta[i - 1] * delta[i] <= 0) ? 0.0 : 0.5 * (delta[i - 1] + delta[i]);
            }
            for (int i = 0; i < n - 1; i++)
            {
                if (delta[i] == 0) { m[i] = 0; m[i + 1] = 0; continue; }
                double a = m[i] / delta[i];
                double b = m[i + 1] / delta[i];
                double r = a * a + b * b;
                if (r > 9.0)
                {
                    double tau = 3.0 / Math.Sqrt(r);
                    m[i] = tau * a * delta[i];
                    m[i + 1] = tau * b * delta[i];
                }
            }
            return m;
        }

        // ---- persistence: "s:deg;s:deg" with invariant culture ----

        public static string FormatPoints(IEnumerable<(double s, double w)> points)
        {
            var sb = new StringBuilder();
            foreach (var p in points)
            {
                if (sb.Length > 0) sb.Append(';');
                sb.Append(p.s.ToString("0.####", CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(p.w.ToString("0.##", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static List<(double s, double w)> ParsePoints(string text)
        {
            var result = new List<(double s, double w)>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            foreach (string part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] kv = part.Split(':');
                if (kv.Length != 2) continue;
                if (double.TryParse(kv[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double s) &&
                    double.TryParse(kv[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double w))
                {
                    result.Add((s, w));
                }
            }
            return result;
        }

        /// <summary>Calibrated curve from a stored string, or the linear fallback.</summary>
        public static GameCurve FromStored(string text, double deadzone, double fallbackMaxOmega)
        {
            GameCurve c = FromPoints(deadzone, ParsePoints(text));
            return c ?? Linear(deadzone, fallbackMaxOmega);
        }
    }

    /// <summary>Per-axis state of the MouseLike controller.</summary>
    public sealed class MouseLikeAxisState
    {
        /// <summary>Degrees the mouse asked for that the game has not turned yet.</summary>
        public double Owed;
        /// <summary>Feed-forward speed (deg/s) after filtering.</summary>
        public double Ff;
        /// <summary>Signed speed (deg/s) the game is turning with the stick last sent.</summary>
        public double LastOmegaSent;
        /// <summary>Last raw (unfiltered) speed estimate, held between packets.</summary>
        public double RawOmega;
        /// <summary>Seconds since the mouse stopped (0 while moving).</summary>
        public double StoppedFor;
        /// <summary>Sign of the last confirmed mouse direction on this axis (0 = none yet).</summary>
        public int LastDir;
        /// <summary>Degrees moved against LastDir that are not yet a confirmed reversal.</summary>
        public double OppDeg;
        /// <summary>Seconds since the last unconfirmed opposite movement.</summary>
        public double OppAge;
        /// <summary>Ticks with movement against LastDir that are not yet a confirmed reversal.</summary>
        public int OppPackets;
        /// <summary>Opposite movements ignored as noise (diagnostics).</summary>
        public int NoiseReversalsIgnored;
        /// <summary>Confirmed reversals that dropped an old-direction balance (diagnostics).</summary>
        public int ReversalDrops;

        // One Euro filter state
        internal bool FiltHas;
        internal double FiltX, FiltDx;

        public void Reset()
        {
            Owed = 0; Ff = 0; LastOmegaSent = 0; RawOmega = 0; StoppedFor = 0; LastDir = 0;
            OppDeg = 0; OppAge = 0; OppPackets = 0;
            FiltHas = false; FiltX = 0; FiltDx = 0;
        }
    }

    public struct MouseLikeParams
    {
        /// <summary>Seconds over which accumulated owed degrees are paid back.</summary>
        public double OwedTau;
        /// <summary>Longest time the stick may stay saturated paying a flick (seconds).</summary>
        public double HoldMaxSec;
        /// <summary>One Euro min cutoff (Hz). 0 disables the filter.</summary>
        public double MinCutoff;
        /// <summary>One Euro beta (per deg/s).</summary>
        public double Beta;
        /// <summary>
        /// While a large old-direction balance is still being paid (more than
        /// ReversalProtectDeg), movement against the current direction must add up to this
        /// many degrees, or arrive in ReversalMinPackets ticks, before it counts as a
        /// reversal and drops that balance. Sensors often report a few stray counts when the
        /// mouse is lifted off the pad; without this, those counts cut a fast turn short.
        /// With no such balance to protect (slow drags, after a stop) the opposite movement
        /// is simply accounted for, so slow reversals are never swallowed.
        /// </summary>
        public double ReversalMinDeg;
        /// <summary>Opposite ticks that confirm a reversal regardless of size (0 = off).</summary>
        public int ReversalMinPackets;
        /// <summary>Old-direction balance (degrees) above which opposite movement is filtered as possible noise.</summary>
        public double ReversalProtectDeg;
        /// <summary>Unconfirmed opposite movement is forgotten after this long without another opposite tick.</summary>
        public double ReversalWindowSec;
        /// <summary>
        /// How far (degrees) the turn may run ahead of the mouse. Must cover at least one
        /// packet's worth of movement, or the stick stutters between packets of a slow
        /// (125 Hz) mouse; the caller widens it with speed x packet interval. The stick is never driven against the mouse's current direction:
        /// an overshoot is absorbed by easing off, not by pulling the aim back (slingshot).
        /// </summary>
        public double OverMaxDeg;

        public static MouseLikeParams Default => new MouseLikeParams
        {
            OwedTau = 0.030,
            HoldMaxSec = 0.150,
            MinCutoff = 4.0,
            Beta = 0.01,
            ReversalMinDeg = 0.3,
            ReversalMinPackets = 3,
            ReversalProtectDeg = 0.3,
            ReversalWindowSec = 0.030,
            OverMaxDeg = 2.0,
        };
    }

    /// <summary>
    /// Pure per-axis step of the MouseLike mode: "the game must turn exactly as many
    /// degrees as the mouse asked for". Each tick:
    ///   owed += requested - turnedLastInterval     (closed-loop distance accounting)
    ///   cmd   = feedForwardSpeed + owed / tau       (clamped to the game's max speed)
    ///   stick = G^-1(cmd)                           (undoes the game's curve and deadzone)
    /// A reversal drops the owed degrees; owed is capped so a saturated flick holds the
    /// stick at most HoldMaxSec; once the mouse stops, only the owed remainder is paid.
    /// </summary>
    public static class MouseLikeMath
    {
        /// <summary>
        /// How far (degrees) the turn may run ahead of the mouse right now. While packets keep
        /// arriving on time the margin covers ~1.5 packets of travel (min 2 deg), so a slow
        /// 125 Hz mouse does not make the stick stutter between packets. When the next packet
        /// is late (hand braking or stopped) the margin fades to 0 by 1.5 intervals, so the aim
        /// only finishes what was actually asked for: no overshoot, and no pull-back either.
        /// </summary>
        public static double OverMarginDeg(double speedDegPerSec, double sinceLastPacket, double packetInterval, double floorDeg = 2.0)
        {
            double iv = Math.Max(0.0005, packetInterval);
            double speed = double.IsNaN(speedDegPerSec) ? 0.0 : Math.Abs(speedDegPerSec);
            double full = Math.Max(Math.Max(0.0, floorDeg), speed * iv * 1.5);
            double x = sinceLastPacket / iv;
            if (x <= 1.05) return full;
            if (x >= 1.5) return 0.0;
            return full * (1.5 - x) / 0.45;
        }

        /// <summary>
        /// Speed to assume between mouse packets. Held for half a packet interval (normal
        /// spacing), then fades out quickly: a decelerating or stopping hand sends fewer/no packets,
        /// and holding the last speed at full value (up to the stop timeout, ~24 ms on a
        /// 125 Hz mouse) made the aim run past the target and then get pulled back.
        /// </summary>
        public static double HeldOmega(double lastRaw, double sinceLastPacket, double packetInterval)
        {
            double iv = Math.Max(0.0005, packetInterval);
            // The closed loop pays the rest of each packet; holding the speed a full interval
            // or more ran the aim past the target when the hand stopped.
            double hold = 0.5 * iv;
            if (sinceLastPacket <= hold) return lastRaw;
            return lastRaw * Math.Exp(-(sinceLastPacket - hold) / (0.5 * iv));
        }

        /// <summary>Centimetres of mouse movement for a 360° turn (NaN when unknown).</summary>
        public static double CmPer360(double degPerCount, double dpi)
        {
            if (!(degPerCount > 0) || !(dpi > 0)) return double.NaN;
            return 360.0 / degPerCount / dpi * 2.54;
        }

        /// <summary>Degrees per count that give <paramref name="cmPer360"/> at <paramref name="dpi"/>.</summary>
        public static double DegPerCountFor(double cmPer360, double dpi)
        {
            if (!(cmPer360 > 0) || !(dpi > 0)) return double.NaN;
            return 360.0 / (cmPer360 / 2.54 * dpi);
        }

        private const double MinOwedDeg = 0.02;
        // After the mouse stops, the remaining balance is paid this fast (seconds), so the
        // aim stops within ~1-3 ticks instead of an exponential tail.
        private const double StopPayTau = 0.008;

        /// <param name="st">Axis state (mutated).</param>
        /// <param name="requestedDeg">Degrees the mouse moved on this axis since the last tick.</param>
        /// <param name="rawOmega">Raw speed estimate (deg/s) for this tick when moving.</param>
        /// <param name="moving">False once the mouse has been silent past the stop timeout.</param>
        /// <param name="dt">Seconds since the previous tick (the last stick value was live this long).</param>
        /// <param name="curve">Game model.</param>
        /// <param name="p">Tuning.</param>
        /// <param name="hintDeg">
        /// Hook timing: degrees the LL hook saw this tick (signed; 0 = no hook move). The
        /// direction (and reversals) then follow the hook, which knows it ~8 ms before the
        /// throttled Raw Input packet arrives; the distance still comes from requestedDeg.
        /// NaN (default) = Raw Input decides the direction too.
        /// </param>
        /// <returns>Signed stick deflection -1..1, already quantized to the XInput step.</returns>
        public static double Step(MouseLikeAxisState st, double requestedDeg, double rawOmega,
            bool moving, double dt, GameCurve curve, in MouseLikeParams p, double hintDeg = double.NaN)
        {
            if (dt < 0) dt = 0;
            if (dt > 0.05) dt = 0.05;

            // 1. Distance accounting for the interval that just ended.
            double turned = st.LastOmegaSent * dt;
            // Reversal = the MOUSE changed direction (not the sign of the owed balance: a small
            // negative balance while still moving forward is a legitimate overshoot correction).
            // Opposite movement is only treated as possible lift-off noise while a large
            // old-direction balance is still being paid; otherwise it is accounted for at once,
            // so slow reversals (and slow starts the other way after a stop) are never lost.
            bool hinted = !double.IsNaN(hintDeg);
            int dir = Math.Sign(hinted ? hintDeg : requestedDeg);
            bool handled = false;   // Owed already updated for this tick
            if (hinted)
            {
                HintDirection(st, dir, Math.Abs(hintDeg), dt, p);
            }
            else if (dir != 0)
            {
                if (st.LastDir == 0 || dir == st.LastDir)
                {
                    if (st.OppDeg > 0) st.NoiseReversalsIgnored++;
                    st.LastDir = dir;
                    ClearOpp(st);
                }
                else
                {
                    st.OppDeg += Math.Abs(requestedDeg);
                    st.OppPackets++;
                    st.OppAge = 0;
                    double prev = st.Owed * st.LastDir;   // > 0: old-direction balance left; < 0: ahead of the mouse
                    bool strong = st.OppDeg >= Math.Max(0.0, p.ReversalMinDeg) ||
                                  (p.ReversalMinPackets > 0 && st.OppPackets >= p.ReversalMinPackets);
                    if (prev > Math.Max(0.0, p.ReversalProtectDeg))
                    {
                        if (strong)
                        {
                            // Real reversal while a big old-direction balance is pending: drop
                            // that balance (a real mouse would never keep turning the old way)
                            // but keep every degree the hand has already moved the new way.
                            st.ReversalDrops++;
                            st.Owed = dir * st.OppDeg;
                            ConfirmReversal(st, dir);
                            handled = true;
                        }
                        // else: may be lift-off noise - plain accounting below, the old
                        // direction keeps being paid (minus these counts).
                    }
                    else if (prev < 0 && !strong)
                    {
                        // The turn is already ahead of the mouse and only a few counts came back:
                        // forgive the lead instead of paying it back now (that would be a
                        // slingshot); only the opposite movement itself is turned.
                        st.Owed = dir * st.OppDeg;
                        ConfirmReversal(st, dir);
                        handled = true;
                    }
                    else
                    {
                        // Little or no old-direction balance (slow drag, or after a stop): exact
                        // accounting; the direction flips once the balance points the new way.
                        st.Owed += requestedDeg - turned;
                        handled = true;
                        if (st.Owed * dir > 0) ConfirmReversal(st, dir);
                    }
                }
            }
            else if (st.OppDeg > 0)
            {
                st.OppAge += dt;
                if (st.OppAge > Math.Max(0.005, p.ReversalWindowSec))
                {
                    // Small opposite wiggle that never grew into a real reversal: noise.
                    st.NoiseReversalsIgnored++;
                    ClearOpp(st);
                }
            }

            if (!handled)
            {
                double before = st.Owed;
                st.Owed += requestedDeg - turned;
                // After a stop the game may turn slightly past the owed amount on the last
                // tick; never let that flip into a debt in the opposite direction.
                if (!moving && requestedDeg == 0 && before != 0 && st.Owed != 0 && Math.Sign(st.Owed) != Math.Sign(before))
                {
                    st.Owed = 0;
                }
            }

            double wmax = curve.MaxOmega;
            double owedCap = wmax * Math.Max(0.02, p.HoldMaxSec);
            st.Owed = Math.Clamp(st.Owed, -owedCap, owedCap);

            // Ahead of the mouse (balance against the current direction): forgive all but a
            // small margin, so the correction can only ease off, never swing back.
            if (st.LastDir != 0 && st.Owed * st.LastDir < -Math.Max(0.0, p.OverMaxDeg))
            {
                st.Owed = -Math.Max(0.0, p.OverMaxDeg) * st.LastDir;
            }

            // 2. Feed-forward speed. NaN = speed not known yet (first packet after a pause):
            //    no feed-forward, the closed loop alone pays what was asked for.
            if (moving)
            {
                st.StoppedFor = 0;
                if (double.IsNaN(rawOmega))
                {
                    st.RawOmega = 0;
                    st.Ff = 0;
                    ResetFilter(st);
                }
                else
                {
                    st.RawOmega = rawOmega;
                    st.Ff = Filter(st, rawOmega, dt, p);
                }
            }
            else
            {
                st.StoppedFor += dt;
                st.RawOmega = 0;
                st.Ff = 0;
                ResetFilter(st);
                if (st.StoppedFor > Math.Max(0.02, p.HoldMaxSec) || Math.Abs(st.Owed) < 1e-4)
                {
                    st.Owed = 0;
                }
            }

            // 3. Command speed.
            double tau = moving ? Math.Max(0.005, p.OwedTau) : StopPayTau;
            double cmd = st.Ff + st.Owed / tau;
            if (!moving && st.Owed != 0)
            {
                // Paying the remainder after a stop: never overshoot it within the next tick,
                // and finish the tail at a floor rate instead of dropping it (dropping anything
                // under MinOwedDeg lost ~half of every single-count movement).
                double dtNext = dt > 0.0005 ? dt : 0.002;
                double maxPay = Math.Abs(st.Owed) / dtNext;
                double pay = Math.Max(Math.Abs(cmd), MinOwedDeg / StopPayTau);
                cmd = Math.Sign(st.Owed) * Math.Min(pay, maxPay);
            }
            cmd = Math.Clamp(cmd, -wmax, wmax);

            // Never drive the stick against the mouse's confirmed direction: only a real
            // reversal (which updates LastDir first) may turn the other way. This is what
            // removes the "slingshot" when the speed estimate or the game model overshoots.
            if (st.LastDir != 0 && cmd * st.LastDir < 0)
            {
                cmd = 0;
            }

            // Do not run ahead of the mouse by more than OverMaxDeg within the next tick: the
            // allowance is what is still owed plus that margin. Prevents the overshoot in the
            // first place (instead of forgiving it afterwards), so distance stays exact.
            if (st.LastDir != 0 && moving)
            {
                double allowance = st.Owed * st.LastDir + Math.Max(0.0, p.OverMaxDeg);
                double dtNext = dt > 0.0005 ? dt : 0.001;
                double capDir = Math.Max(0.0, allowance) / dtNext;
                if (cmd * st.LastDir > capDir) cmd = capDir * st.LastDir;
            }

            // 4. Invert the game's curve, quantize to the 16-bit step (round magnitude UP so
            //    a positive command never lands back inside the game's deadzone), and
            //    remember the speed actually requested from the game for the next accounting.
            double mag = curve.Inverse(Math.Abs(cmd));
            double q = mag <= 0 ? 0.0 : Math.Min(1.0, Math.Ceiling(mag * 32767.0) / 32767.0);
            double s = Math.Sign(cmd) * q;
            st.LastOmegaSent = Math.Sign(cmd) * curve.Eval(q);
            return s;
        }

        /// <summary>
        /// Direction bookkeeping from the hook (hook timing). Same lift-off noise protection as
        /// the Raw Input path: while a big old-direction balance is being paid, the opposite
        /// movement must be real (ReversalMinDeg / ReversalMinPackets) before that balance is
        /// dropped; with little balance the direction flips at once. Owed itself is updated
        /// by the caller from the Raw Input distance.
        /// </summary>
        private static void HintDirection(MouseLikeAxisState st, int dir, double absDeg, double dt, in MouseLikeParams p)
        {
            if (dir != 0)
            {
                if (st.LastDir == 0 || dir == st.LastDir)
                {
                    if (st.OppDeg > 0) st.NoiseReversalsIgnored++;
                    st.LastDir = dir;
                    ClearOpp(st);
                    return;
                }
                st.OppDeg += absDeg;
                st.OppPackets++;
                st.OppAge = 0;
                double prev = st.Owed * st.LastDir;
                bool strong = st.OppDeg >= Math.Max(0.0, p.ReversalMinDeg) ||
                              (p.ReversalMinPackets > 0 && st.OppPackets >= p.ReversalMinPackets);
                if (prev > Math.Max(0.0, p.ReversalProtectDeg))
                {
                    if (strong)
                    {
                        // Real reversal during a big old-direction balance: drop it. The new
                        // direction's distance arrives with the next Raw Input packets.
                        st.ReversalDrops++;
                        st.Owed = 0;
                        ConfirmReversal(st, dir);
                    }
                }
                else
                {
                    ConfirmReversal(st, dir);
                }
            }
            else if (st.OppDeg > 0)
            {
                st.OppAge += dt;
                if (st.OppAge > Math.Max(0.005, p.ReversalWindowSec))
                {
                    st.NoiseReversalsIgnored++;
                    ClearOpp(st);
                }
            }
        }

        private static void ClearOpp(MouseLikeAxisState st)
        {
            st.OppDeg = 0;
            st.OppAge = 0;
            st.OppPackets = 0;
        }

        private static void ConfirmReversal(MouseLikeAxisState st, int dir)
        {
            st.LastDir = dir;
            ClearOpp(st);
            ResetFilter(st);   // the old-direction speed estimate must not hold the stick back
        }

        private static void ResetFilter(MouseLikeAxisState st)
        {
            st.FiltHas = false;
            st.FiltX = 0;
            st.FiltDx = 0;
        }

        // One Euro filter (Casiez et al.) on the speed estimate.
        private static double Filter(MouseLikeAxisState st, double x, double dt, in MouseLikeParams p)
        {
            if (p.MinCutoff <= 0 || dt <= 0)
            {
                st.FiltHas = true;
                st.FiltX = x;
                st.FiltDx = 0;
                return x;
            }
            if (!st.FiltHas)
            {
                st.FiltHas = true;
                st.FiltX = x;
                st.FiltDx = 0;
                return x;
            }
            const double dCutoff = 1.0;
            double aD = Alpha(dCutoff, dt);
            double dx = (x - st.FiltX) / dt;
            st.FiltDx += aD * (dx - st.FiltDx);
            double cutoff = p.MinCutoff + Math.Max(0, p.Beta) * Math.Abs(st.FiltDx);
            double a = Alpha(cutoff, dt);
            st.FiltX += a * (x - st.FiltX);
            return st.FiltX;
        }

        private static double Alpha(double cutoffHz, double dt)
        {
            double tauF = 1.0 / (2 * Math.PI * cutoffHz);
            return 1.0 / (1.0 + tauF / dt);
        }
    }

    /// <summary>What the packet timing says for one output tick (see <see cref="MouseLikePacketTiming"/>).</summary>
    public struct MouseLikeTick
    {
        /// <summary>False once the mouse has been silent past the stop timeout.</summary>
        public bool Moving;
        /// <summary>Speed to assume now (deg/s per axis); NaN while the speed is not known yet.</summary>
        public double RawX, RawY;
        /// <summary>How far the turn may run ahead of the mouse (MouseLikeParams.OverMaxDeg).</summary>
        public double OverMaxDeg;
        /// <summary>Seconds expected until the next packet at the current speed.</summary>
        public double ExpectedInterval;
        /// <summary>Counts per second (both axes) at the last packet, 0 when unknown.</summary>
        public double CountsPerSec;
    }

    /// <summary>
    /// Packet timing for the MouseLike mode: turns timestamped mouse packets into a speed
    /// estimate, the time the next packet is expected, the stop timeout and the run-ahead margin.
    /// Two things are kept apart that a single "average gap" mixed up:
    ///  - the mouse's polling interval (a hardware constant), learned only from packets that
    ///    carry 2+ counts (a fast hand: the gap is the poll, not the hand) or from shorter gaps;
    ///  - the gap caused by a slow hand, which is simply 1 / (counts per second).
    /// Expected next packet = max(poll, 1 / countsPerSec), right away, so a slow drag right after
    /// a fast one is not mistaken for a stop between packets (stick pulsing), and a stop after a
    /// fast flick is still detected within a few ms.
    /// The first packet after a pause has no known duration, so its speed is reported as NaN
    /// (no feed-forward): assuming one poll interval made a single slow count look like a
    /// 45 deg/s flick and turned it ~2x. Pure, no IO.
    /// </summary>
    public sealed class MouseLikePacketTiming
    {
        /// <summary>Gaps longer than this start a new gesture (speed unknown).</summary>
        public const double MaxGapSec = 0.05;
        public const double MinPoll = 0.000125, MaxPoll = 0.02;

        public MouseLikePacketTiming(double initialPollSec = 0.004)
        {
            PollInterval = Math.Clamp(initialPollSec, MinPoll, MaxPoll);
        }

        /// <summary>Estimated mouse polling interval (seconds). Kept across Reset (hardware constant).</summary>
        public double PollInterval { get; private set; }
        /// <summary>Timestamp (seconds) of the newest packet, 0 = none.</summary>
        public double LastEventT { get; private set; }

        private double lastRawX, lastRawY, lastRate;
        private bool speedKnown;

        /// <summary>Forget the current gesture (keeps the learned polling interval).</summary>
        public void Reset()
        {
            LastEventT = 0;
            lastRawX = lastRawY = lastRate = 0;
            speedKnown = false;
        }

        /// <param name="tNow">Now (seconds, same clock as the packet timestamps).</param>
        /// <param name="n">Packets consumed this tick.</param>
        /// <param name="tLast">Timestamp of the newest of them (ignored when n == 0).</param>
        /// <param name="reqDegX">Degrees requested this tick (horizontal, signed).</param>
        /// <param name="reqDegY">Degrees requested this tick (vertical, signed).</param>
        /// <param name="countsAbs">Sum of |dx| + |dy| counts of those packets.</param>
        /// <param name="marginFloorDeg">Smallest run-ahead margin (about 2 counts in degrees).</param>
        public MouseLikeTick Update(double tNow, int n, double tLast, double reqDegX, double reqDegY,
            double countsAbs, double marginFloorDeg)
        {
            if (n > 0)
            {
                double gap = LastEventT > 0 ? tLast - LastEventT : double.MaxValue;
                if (gap > 0 && gap < MaxGapSec)
                {
                    double g = gap / n;
                    double perPacket = countsAbs / n;
                    // Shorter gaps always pull the estimate down; longer ones only count when
                    // the packets were full (2+ counts), i.e. limited by the poll, not the hand.
                    if (g < PollInterval) PollInterval += 0.2 * (g - PollInterval);
                    else if (perPacket >= 2) PollInterval += 0.1 * (g - PollInterval);
                    PollInterval = Math.Clamp(PollInterval, MinPoll, MaxPoll);

                    double span = Math.Max(gap, 0.0005);
                    lastRawX = reqDegX / span;
                    lastRawY = reqDegY / span;
                    lastRate = countsAbs / span;
                    speedKnown = true;
                }
                else
                {
                    // First packet(s) of a gesture: duration unknown.
                    lastRawX = lastRawY = lastRate = 0;
                    speedKnown = false;
                }
                LastEventT = tLast;
            }

            double since = LastEventT > 0 ? Math.Max(0.0, tNow - LastEventT) : double.MaxValue;
            double expected = PollInterval;
            if (speedKnown && lastRate > 0) expected = Math.Max(expected, 1.0 / lastRate);
            expected = Math.Clamp(expected, PollInterval, MaxGapSec / 2);

            var r = new MouseLikeTick
            {
                ExpectedInterval = expected,
                CountsPerSec = speedKnown ? lastRate : 0,
                Moving = n > 0 || since <= Math.Clamp(3.0 * expected, 0.004, 0.025),
            };
            if (!speedKnown)
            {
                r.RawX = r.RawY = double.NaN;
            }
            else if (n > 0)
            {
                r.RawX = lastRawX;
                r.RawY = lastRawY;
            }
            else
            {
                r.RawX = MouseLikeMath.HeldOmega(lastRawX, since, expected);
                r.RawY = MouseLikeMath.HeldOmega(lastRawY, since, expected);
            }
            double speed = speedKnown ? Math.Abs(lastRawX) + Math.Abs(lastRawY) : 0.0;
            r.OverMaxDeg = MouseLikeMath.OverMarginDeg(speed, n > 0 ? 0.0 : since, expected, marginFloorDeg);
            return r;
        }
    }

    /// <summary>What the mixed Raw Input / hook timing says for one output tick.</summary>
    public struct MouseLikeMix
    {
        public bool Moving;
        /// <summary>Speed to assume (deg/s per axis); NaN while unknown.</summary>
        public double RawX, RawY;
        public double OverMaxDeg;
        public double ExpectedInterval;
        public double CountsPerSec;
        /// <summary>Hook degrees this tick for MouseLikeMath.Step's hintDeg (NaN = Raw Input decides).</summary>
        public double HintX, HintY;
        public bool HookUsed;
        /// <summary>Polling interval of the channel that times the movement (seconds).</summary>
        public double PollInterval;
    }

    /// <summary>
    /// Combines the two input channels of the MouseLike mode. Raw Input is always the
    /// distance. With hook timing on (Windows throttles Raw Input while a game is in front),
    /// the LL hook supplies what needs to be fresh: speed (feed-forward), direction and
    /// the moment the hand stops - about 1 ms apart instead of 8 ms. Because the distance
    /// arrives up to one raw packet later than the hook says the hand moved, the run-ahead
    /// margin covers the recent hook speed over one raw packet interval, and keeps it until
    /// the hook has been quiet for that long (so the late raw packet still finds its turn).
    /// Pure, no IO.
    /// </summary>
    public sealed class MouseLikeTimingMixer
    {
        public MouseLikePacketTiming Raw { get; } = new MouseLikePacketTiming();
        public MouseLikePacketTiming Hook { get; } = new MouseLikePacketTiming(0.001);

        private double marginSpeed, lastT;

        public void Reset()
        {
            Raw.Reset();
            Hook.Reset();
            marginSpeed = 0;
            lastT = 0;
        }

        public MouseLikeMix Update(double tNow, bool hookTiming,
            int nRaw, double tLastRaw, double rawDegX, double rawDegY, double rawCountsAbs,
            int nHook, double tLastHook, double hookDegX, double hookDegY, double hookCountsAbs,
            double marginFloorDeg)
        {
            MouseLikeTick rt = Raw.Update(tNow, nRaw, tLastRaw, rawDegX, rawDegY, rawCountsAbs, marginFloorDeg);
            double dt = lastT > 0 ? Math.Max(0.0, tNow - lastT) : 0.0;
            lastT = tNow;

            var m = new MouseLikeMix
            {
                Moving = rt.Moving,
                RawX = rt.RawX,
                RawY = rt.RawY,
                OverMaxDeg = rt.OverMaxDeg,
                ExpectedInterval = rt.ExpectedInterval,
                CountsPerSec = rt.CountsPerSec,
                HintX = double.NaN,
                HintY = double.NaN,
                PollInterval = Raw.PollInterval,
            };
            if (!hookTiming)
            {
                if (Hook.LastEventT > 0) Hook.Reset();
                marginSpeed = 0;
                return m;
            }

            MouseLikeTick ht = Hook.Update(tNow, nHook, tLastHook, hookDegX, hookDegY, hookCountsAbs, marginFloorDeg);
            // How far the distance (Raw Input) lags behind what the hook already reported.
            double lag = Math.Max(Raw.PollInterval, Hook.PollInterval);
            double hs = double.IsNaN(ht.RawX) ? 0.0 : Math.Abs(ht.RawX) + Math.Abs(ht.RawY);
            marginSpeed = Math.Max(hs, marginSpeed * Math.Exp(-dt / Math.Max(0.001, lag)));
            double sinceHook = Hook.LastEventT > 0 ? Math.Max(0.0, tNow - Hook.LastEventT) : double.MaxValue;
            double hookMargin = MouseLikeMath.OverMarginDeg(marginSpeed, nHook > 0 ? 0.0 : sinceHook, lag, marginFloorDeg);

            m.OverMaxDeg = Math.Max(rt.OverMaxDeg, hookMargin);
            m.Moving = ht.Moving || nRaw > 0;
            m.RawX = ht.RawX;
            m.RawY = ht.RawY;
            m.ExpectedInterval = ht.ExpectedInterval;
            m.CountsPerSec = ht.CountsPerSec;
            m.HintX = nHook > 0 ? hookDegX : 0.0;
            m.HintY = nHook > 0 ? hookDegY : 0.0;
            m.HookUsed = true;
            m.PollInterval = Hook.PollInterval;
            return m;
        }
    }

    /// <summary>Snapshot of MouseLike diagnostics (shown in the Mouse Aim Lab).</summary>
    public struct MouseLikeStatsSnapshot
    {
        public int Gestures;
        public double LastFidelity;      // turned / requested, last gesture (NaN = none)
        public double AvgFidelity;       // average of the last gestures (NaN = none)
        public double LastRequestedDeg;
        public double LastTurnedDeg;
        public double LastMaxStick;      // 0..1
        public double MaxStick;          // 0..1, since reset
        public double MaxOwedDeg;
        public double LastStopMs;        // last packet -> stick back to centre
        public double AvgStopMs;
        public double PeakCountsPerSec;
        public double PollHz;
        public double SaturatedPct;      // share of moving ticks with the stick pinned at 100%
        public int NoiseIgnored;
        public int ReversalDrops;
    }

    /// <summary>
    /// Accumulates MouseLike diagnostics per gesture (movement start -> stick back to 0).
    /// Fidelity compares, on the horizontal axis, the degrees the mouse asked for with the
    /// degrees the game model says were turned (G(stick) x time). Pure, no IO.
    /// </summary>
    public sealed class MouseLikeStats
    {
        private const int Keep = 20;
        private const double MinGestureDeg = 5.0;
        private readonly double[] fid = new double[Keep];
        private readonly double[] stops = new double[Keep];
        private int fidCount, fidNext, stopCount, stopNext;

        private bool inGesture;
        private double gReq, gTurn, gMaxStick, sinceLastPacket;
        private bool stopped;
        private long movingTicks, saturatedTicks;
        private MouseLikeStatsSnapshot snap = Empty();

        private static MouseLikeStatsSnapshot Empty() => new MouseLikeStatsSnapshot
        {
            LastFidelity = double.NaN, AvgFidelity = double.NaN,
            LastStopMs = double.NaN, AvgStopMs = double.NaN,
        };

        public void Reset()
        {
            fidCount = fidNext = stopCount = stopNext = 0;
            inGesture = false; gReq = gTurn = gMaxStick = sinceLastPacket = 0; stopped = false;
            movingTicks = saturatedTicks = 0;
            snap = Empty();
        }

        /// <param name="reqDegX">Degrees requested this tick (horizontal).</param>
        /// <param name="turnedDegX">Degrees the game turned during the interval that just ended (horizontal, model).</param>
        /// <param name="sx">Stick sent now (horizontal, -1..1).</param>
        /// <param name="sy">Stick sent now (vertical, -1..1).</param>
        public void Tick(double reqDegX, double turnedDegX, double sx, double sy, double owedX, double owedY,
            bool moving, bool hadPacket, double dt, double countsPerSec, double pollHz,
            int noiseIgnored, int reversalDrops)
        {
            double stick = Math.Max(Math.Abs(sx), Math.Abs(sy));
            snap.MaxStick = Math.Max(snap.MaxStick, stick);
            snap.MaxOwedDeg = Math.Max(snap.MaxOwedDeg, Math.Max(Math.Abs(owedX), Math.Abs(owedY)));
            if (hadPacket) snap.PeakCountsPerSec = Math.Max(snap.PeakCountsPerSec, countsPerSec);
            if (pollHz > 0) snap.PollHz = pollHz;
            snap.NoiseIgnored = noiseIgnored;
            snap.ReversalDrops = reversalDrops;

            if (moving)
            {
                movingTicks++;
                if (stick >= 0.999) saturatedTicks++;
                snap.SaturatedPct = movingTicks > 0 ? 100.0 * saturatedTicks / movingTicks : 0;
                if (!inGesture)
                {
                    inGesture = true;
                    gReq = gTurn = gMaxStick = 0;
                }
                stopped = false;
                sinceLastPacket = 0;
            }

            if (!inGesture) return;

            gReq += reqDegX;
            gTurn += turnedDegX;
            gMaxStick = Math.Max(gMaxStick, stick);

            if (!moving)
            {
                if (!stopped)
                {
                    stopped = true;
                    sinceLastPacket = 0;
                }
                sinceLastPacket += dt;
                if (stick == 0)
                {
                    inGesture = false;
                    stops[stopNext] = sinceLastPacket * 1000.0;
                    stopNext = (stopNext + 1) % Keep;
                    stopCount = Math.Min(Keep, stopCount + 1);
                    snap.LastStopMs = sinceLastPacket * 1000.0;
                    snap.AvgStopMs = Avg(stops, stopCount);
                    snap.LastMaxStick = gMaxStick;
                    if (Math.Abs(gReq) >= MinGestureDeg)
                    {
                        double f = gTurn / gReq;
                        fid[fidNext] = f;
                        fidNext = (fidNext + 1) % Keep;
                        fidCount = Math.Min(Keep, fidCount + 1);
                        snap.Gestures++;
                        snap.LastFidelity = f;
                        snap.AvgFidelity = Avg(fid, fidCount);
                        snap.LastRequestedDeg = gReq;
                        snap.LastTurnedDeg = gTurn;
                    }
                }
            }
        }

        private static double Avg(double[] a, int n)
        {
            if (n == 0) return double.NaN;
            double sum = 0;
            for (int i = 0; i < n; i++) sum += a[i];
            return sum / n;
        }

        public MouseLikeStatsSnapshot Snapshot() => snap;
    }
}
