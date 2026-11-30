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
    /// <summary>One recorded pipeline tick: mouse input and the stick it produced.</summary>
    public struct LabSample
    {
        /// <summary>Monotonic seconds (Environment.TickCount64 based).</summary>
        public double T;

        /// <summary>Pixels accepted by the jitter gate on this tick.</summary>
        public double Dx;
        public double Dy;

        /// <summary>Stick deflection in "full stick" units (-1..1).</summary>
        public double DeflX;
        public double DeflY;

        /// <summary>Axis actually handed to the virtual pad (-32768..32767).</summary>
        public short Ax;
        public short Ay;
    }

    /// <summary>Guided shapes the lab asks the user to trace with the mouse.</summary>
    public enum LabTraceKind
    {
        Line = 0,
        SCurve = 1,
        HalfMoon = 2,
        Circle = 3,
    }

    /// <summary>A normalized 2D point (-1..1 on both axes, y up).</summary>
    public struct LabPoint
    {
        public double X;
        public double Y;

        public LabPoint(double x, double y)
        {
            X = x;
            Y = y;
        }
    }

    public struct LabMetrics
    {
        /// <summary>Delay between the peak mouse speed and the peak stick deflection, ms.</summary>
        public double LagMs;

        /// <summary>Time from the end of mouse motion until the stick falls inside the deadzone, ms.</summary>
        public double TailMs;

        /// <summary>Peak distance the stick travelled past the target, percent of target span.</summary>
        public double OvershootPct;

        /// <summary>How much of the target span the stick failed to cover, percent.</summary>
        public double UndershootPct;

        /// <summary>Standard deviation of deflection while the mouse was still (full-stick units).</summary>
        public double RestJitter;

        /// <summary>Sign changes of the stick while the mouse moved in a single direction.</summary>
        public int Reversals;

        /// <summary>How much of the target path the stick covered, percent.</summary>
        public double CoveragePct;

        /// <summary>Number of samples the metrics were computed from.</summary>
        public int SampleCount;

        public bool IsEmpty => SampleCount < 4;
    }

    public struct LabSuggestion
    {
        public string Field;
        public double From;
        public double To;
        public string Reason;
        /// <summary>Translatable reason (Reason is its English text).</summary>
        public LocText ReasonText;
    }

    /// <summary>
    /// Pure, IO-free helpers behind the Mouse Aim Lab: guided trace shapes, metrics over a
    /// recorded session, and profile suggestions derived from those metrics. Kept free of
    /// WPF/Win32 so everything here is unit testable, like MouseAimMath.
    /// </summary>
    public static class MouseAimLab
    {
        // ------------------------------------------------------------------
        // Trace shapes
        // ------------------------------------------------------------------

        /// <summary>
        /// Build a normalized guide path for the requested shape. Points run -1..1 on both
        /// axes so the window can scale them to any canvas size.
        /// </summary>
        public static List<LabPoint> BuildTrace(LabTraceKind kind, int samples)
        {
            if (samples < 2) samples = 2;
            var pts = new List<LabPoint>(samples);
            for (int i = 0; i < samples; i++)
            {
                double u = i / (double)(samples - 1); // 0..1
                pts.Add(TracePoint(kind, u));
            }
            return pts;
        }

        private static LabPoint TracePoint(LabTraceKind kind, double u)
        {
            switch (kind)
            {
                case LabTraceKind.Line:
                    // Horizontal sweep left to right at mid height.
                    return new LabPoint(-1.0 + 2.0 * u, 0.0);

                case LabTraceKind.SCurve:
                {
                    // Two mirrored lobes: a smooth "S" without a vertical detour.
                    double x = -1.0 + 2.0 * u;
                    double y = Math.Sin(u * Math.PI * 2.0) * 0.7;
                    return new LabPoint(x, y);
                }

                case LabTraceKind.HalfMoon:
                {
                    // Upper half circle, left to right (theta from PI to 0).
                    double theta = Math.PI * (1.0 - u);
                    return new LabPoint(Math.Cos(theta), Math.Sin(theta));
                }

                default:
                {
                    // Full circle, starting at the right and going counter-clockwise.
                    double theta = u * Math.PI * 2.0;
                    return new LabPoint(Math.Cos(theta), Math.Sin(theta));
                }
            }
        }

        // ------------------------------------------------------------------
        // Metrics
        // ------------------------------------------------------------------

        /// <summary>
        /// Compute metrics for one recorded session. <paramref name="trace"/> is the guided
        /// shape the session was recorded against (empty when unknown).
        /// </summary>
        public static LabMetrics Compute(IReadOnlyList<LabSample> samples, MouseAimOptions opts,
            IReadOnlyList<LabPoint> trace = null)
        {
            var m = new LabMetrics();
            if (samples == null || samples.Count < 4) return m;
            m.SampleCount = samples.Count;
            m.LagMs = ComputeLagMs(samples);

            double deadzone = opts?.StickDeadzone ?? 0.10;
            m.TailMs = ComputeTailMs(samples, deadzone);
            m.RestJitter = ComputeRestJitter(samples);

            double peakDefl = 0;
            double travel = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                double mag = Math.Abs(samples[i].DeflX) + Math.Abs(samples[i].DeflY);
                peakDefl = Math.Max(peakDefl, mag);
                if (i > 0)
                {
                    double dx = samples[i].DeflX - samples[i - 1].DeflX;
                    double dy = samples[i].DeflY - samples[i - 1].DeflY;
                    travel += Math.Sqrt(dx * dx + dy * dy);
                }
            }

            // Target span: how much deflection a perfectly-tracked trace should reach. A
            // single-axis trace spans 1.0 full stick; shapes that move on both axes can
            // reach more, so derive it from the guide instead of assuming.
            double targetSpan = TargetSpan(trace);
            if (targetSpan <= 0) targetSpan = 1.0;

            m.OvershootPct = Math.Max(0, (peakDefl - targetSpan) / targetSpan * 100.0);
            m.UndershootPct = peakDefl >= targetSpan
                ? 0
                : (targetSpan - peakDefl) / targetSpan * 100.0;

            m.Reversals = ComputeReversals(samples);

            // Coverage: stick travel relative to the guide path length, both in the same
            // normalized units. Clamped because a jittery stick can exceed the guide.
            double pathLength = TraceLength(trace);
            if (pathLength > 0 && peakDefl > 0)
            {
                // The stick travel is measured in raw deflection, where a gesture that walks
                // out to full stick and back covers roughly 2x the guide length.
                m.CoveragePct = Math.Clamp(travel / pathLength * 50.0, 0, 100);
            }

            return m;
        }

        /// <summary>Path length of the guide in normalized units (0 when no trace supplied).</summary>
        public static double TraceLength(IReadOnlyList<LabPoint> trace)
        {
            if (trace == null || trace.Count < 2) return 0;
            double len = 0;
            for (int i = 1; i < trace.Count; i++)
            {
                double dx = trace[i].X - trace[i - 1].X;
                double dy = trace[i].Y - trace[i - 1].Y;
                len += Math.Sqrt(dx * dx + dy * dy);
            }
            return len;
        }

        /// <summary>Largest deflection the guide asks for, expressed like |deflX|+|deflY|.</summary>
        public static double TargetSpan(IReadOnlyList<LabPoint> trace)
        {
            if (trace == null || trace.Count == 0) return 0;
            double span = 0;
            for (int i = 0; i < trace.Count; i++)
            {
                double mag = Math.Abs(trace[i].X) + Math.Abs(trace[i].Y);
                span = Math.Max(span, mag);
            }
            return span;
        }

        /// <summary>
        /// Cross-correlation between mouse speed and stick magnitude over a +/-200 ms window.
        /// Positive result means the stick lags the mouse.
        /// </summary>
        private static double ComputeLagMs(IReadOnlyList<LabSample> samples)
        {
            const double window = 0.200;
            int n = samples.Count;
            if (n < 6) return 0;

            double t0 = samples[0].T;
            double dt = MedianStep(samples);
            if (dt <= 0) return 0;

            // Build uniformly re-sampled speed and stick series so the correlation is not
            // biased by uneven tick spacing.
            int count = (int)Math.Min(800, Math.Max(8, (samples[n - 1].T - t0) / dt + 1));
            var mouseSpd = new double[count];
            var stickMag = new double[count];

            for (int i = 0; i < n; i++)
            {
                int k = (int)Math.Round((samples[i].T - t0) / dt);
                if (k < 0 || k >= count) continue;
                mouseSpd[k] += Math.Abs(samples[i].Dx) + Math.Abs(samples[i].Dy);
                stickMag[k] = Math.Abs(samples[i].DeflX) + Math.Abs(samples[i].DeflY);
            }

            RemoveMean(mouseSpd);
            RemoveMean(stickMag);

            int maxShift = (int)Math.Round(window / dt);
            if (maxShift < 1) maxShift = 1;

            int bestShift = 0;
            double best = double.NegativeInfinity;
            for (int shift = 0; shift <= maxShift; shift++)
            {
                double sum = 0;
                for (int i = 0; i + shift < count; i++)
                {
                    sum += mouseSpd[i] * stickMag[i + shift];
                }
                if (sum > best)
                {
                    best = sum;
                    bestShift = shift;
                }
            }

            return bestShift * dt * 1000.0;
        }

        private static double MedianStep(IReadOnlyList<LabSample> samples)
        {
            var steps = new List<double>(samples.Count);
            for (int i = 1; i < samples.Count; i++)
            {
                double d = samples[i].T - samples[i - 1].T;
                if (d > 0) steps.Add(d);
            }
            if (steps.Count == 0) return 0;
            steps.Sort();
            return steps[steps.Count / 2];
        }

        private static void RemoveMean(double[] values)
        {
            if (values.Length == 0) return;
            double sum = 0;
            for (int i = 0; i < values.Length; i++) sum += values[i];
            double mean = sum / values.Length;
            for (int i = 0; i < values.Length; i++) values[i] -= mean;
        }

        /// <summary>Milliseconds from the last moving sample until the stick is inside the deadzone.</summary>
        private static double ComputeTailMs(IReadOnlyList<LabSample> samples, double deadzone)
        {
            int lastMove = -1;
            for (int i = 0; i < samples.Count; i++)
            {
                if (Math.Abs(samples[i].Dx) + Math.Abs(samples[i].Dy) > 0) lastMove = i;
            }
            if (lastMove < 0 || lastMove >= samples.Count - 1) return 0;

            for (int i = lastMove + 1; i < samples.Count; i++)
            {
                double mag = Math.Abs(samples[i].DeflX) + Math.Abs(samples[i].DeflY);
                if (mag <= deadzone)
                {
                    return Math.Max(0, (samples[i].T - samples[lastMove].T) * 1000.0);
                }
            }
            // Never settled: report the remaining span.
            return Math.Max(0, (samples[samples.Count - 1].T - samples[lastMove].T) * 1000.0);
        }

        /// <summary>Std-dev of deflection during trailing samples where the mouse was still.</summary>
        private static double ComputeRestJitter(IReadOnlyList<LabSample> samples)
        {
            double sumX = 0, sumY = 0;
            int count = 0;
            // Only the tail of the session: the user is expected to stop at the end.
            int start = Math.Max(0, samples.Count - Math.Max(8, samples.Count / 5));
            for (int i = start; i < samples.Count; i++)
            {
                if (Math.Abs(samples[i].Dx) + Math.Abs(samples[i].Dy) > 0) continue;
                sumX += samples[i].DeflX;
                sumY += samples[i].DeflY;
                count++;
            }
            if (count < 2) return 0;

            double meanX = sumX / count;
            double meanY = sumY / count;
            double acc = 0;
            for (int i = start; i < samples.Count; i++)
            {
                if (Math.Abs(samples[i].Dx) + Math.Abs(samples[i].Dy) > 0) continue;
                double dx = samples[i].DeflX - meanX;
                double dy = samples[i].DeflY - meanY;
                acc += dx * dx + dy * dy;
            }
            return Math.Sqrt(acc / count);
        }

        /// <summary>
        /// Count stick sign changes that happen while the mouse keeps a single direction.
        /// A healthy pipeline reverses only when the user reverses; the old hook-side bug
        /// produced multiple sign flips inside one gesture.
        /// </summary>
        private static int ComputeReversals(IReadOnlyList<LabSample> samples)
        {
            int reversals = 0;
            int mouseDirX = 0, mouseDirY = 0;
            int stickDirX = 0, stickDirY = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                if (Math.Abs(samples[i].Dx) > 0)
                {
                    mouseDirX = Math.Sign(samples[i].Dx);
                }
                if (Math.Abs(samples[i].Dy) > 0)
                {
                    mouseDirY = Math.Sign(samples[i].Dy);
                }

                int sx = Math.Sign(Math.Round(samples[i].DeflX, 3));
                int sy = Math.Sign(Math.Round(samples[i].DeflY, 3));
                if (sx != 0 && mouseDirX != 0 && sx != mouseDirX)
                {
                    // Count only transitions, so a stuck wrong sign counts once.
                    if (stickDirX != sx) reversals++;
                    stickDirX = sx;
                }
                else if (sx != 0)
                {
                    stickDirX = sx;
                }

                if (sy != 0 && mouseDirY != 0 && sy != mouseDirY)
                {
                    if (stickDirY != sy) reversals++;
                    stickDirY = sy;
                }
                else if (sy != 0)
                {
                    stickDirY = sy;
                }
            }
            return reversals;
        }

        // ------------------------------------------------------------------
        // Suggestions
        // ------------------------------------------------------------------

        // Thresholds kept here so the tests can reference them instead of magic numbers.
        public const double TailTooLongMs = 250.0;
        public const double LagTooHighMs = 80.0;
        public const double RestJitterTooHigh = 0.02;
        public const double UndershootTooHighPct = 25.0;
        public const double OvershootTooHighPct = 40.0;

        /// <summary>Maximum relative change applied per session, so tuning never jumps.</summary>
        public const double MaxRelativeStep = 0.30;

        /// <summary>
        /// Turn metrics into profile changes. Empty list means the session looks healthy.
        /// Each change is capped at MaxRelativeStep to keep tuning gradual.
        /// </summary>
        public static List<LabSuggestion> Suggest(LabMetrics m, MouseAimOptions opts)
        {
            var list = new List<LabSuggestion>();
            if (opts == null || m.IsEmpty) return list;

            if (m.TailMs > TailTooLongMs)
            {
                double target = ClampStep(opts.DecaySeconds, opts.DecaySeconds * 0.75, 0.03, 2.0);
                Add(list, "DecaySeconds", opts.DecaySeconds, target,
                    new LocText("MouseAimLab.Why.Tail", "stick tail {0:F0} ms (limit {1:F0} ms): the stick keeps moving after the mouse stops", m.TailMs, TailTooLongMs));
            }
            else if (m.LagMs > LagTooHighMs)
            {
                double target = ClampStep(opts.DecaySeconds, opts.DecaySeconds * 0.80, 0.03, 2.0);
                Add(list, "DecaySeconds", opts.DecaySeconds, target,
                    new LocText("MouseAimLab.Why.Lag", "lag {0:F0} ms (limit {1:F0} ms): the stick is slow to respond", m.LagMs, LagTooHighMs));
            }

            if (m.RestJitter > RestJitterTooHigh && opts.StickDeadzone < 0.25)
            {
                double target = ClampStep(opts.StickDeadzone, opts.StickDeadzone + 0.02, 0.0, 0.30);
                Add(list, "StickDeadzone", opts.StickDeadzone, target,
                    new LocText("MouseAimLab.Why.Jitter", "rest jitter {0:F3}: a higher output deadzone filters the residue", m.RestJitter));
            }

            if (m.UndershootPct > UndershootTooHighPct && opts.PxsPerFullStick > 5.0)
            {
                double target = ClampStep(opts.PxsPerFullStick, opts.PxsPerFullStick * 0.80, 5.0, 1000.0);
                Add(list, "PxsPerFullStick", opts.PxsPerFullStick, target,
                    new LocText("MouseAimLab.Why.Undershoot", "{0:F0}% short of the target: fewer pixels to full stick increases the reach", m.UndershootPct));
            }
            else if (m.OvershootPct > OvershootTooHighPct && opts.PxsPerFullStick < 1000.0)
            {
                double target = ClampStep(opts.PxsPerFullStick, opts.PxsPerFullStick * 1.20, 5.0, 1000.0);
                Add(list, "PxsPerFullStick", opts.PxsPerFullStick, target,
                    new LocText("MouseAimLab.Why.Overshoot", "{0:F0}% past the target: more pixels to full stick softens the excess", m.OvershootPct));
            }

            return list;
        }

        private static void Add(List<LabSuggestion> list, string field, double from, double to, LocText reason)
        {
            if (Math.Abs(to - from) < 1e-6) return;
            list.Add(new LabSuggestion { Field = field, From = from, To = to, Reason = reason.ToString(), ReasonText = reason });
        }

        /// <summary>Move <paramref name="from"/> toward <paramref name="desired"/>, capped by MaxRelativeStep.</summary>
        private static double ClampStep(double from, double desired, double min, double max)
        {
            double maxDelta = Math.Abs(from) * MaxRelativeStep;
            if (maxDelta < 1e-6) maxDelta = 0.01;
            double delta = Math.Clamp(desired - from, -maxDelta, maxDelta);
            return Math.Clamp(from + delta, min, max);
        }
    }
}
