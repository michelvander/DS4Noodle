using DS4Windows;

namespace DS4WindowsTests
{
    /// <summary>
    /// Hook timing: the LL hook is the clock (speed, direction, stop) while Windows throttles
    /// Raw Input; Raw Input is always the distance. Simulated channels and game, no Win32.
    /// </summary>
    [TestClass]
    public class MouseAimHookBlendTests
    {
        // ------------------------------------------------------------------
        // MouseHookBlend: when may the hook time the movement?
        // ------------------------------------------------------------------

        private const long Freq = 1_000_000;   // timestamps in microseconds

        /// <summary>
        /// Feed one axis to a blend. countsPerMs = sensor counts per 1 ms slot. Hook sees each
        /// report 0.1 ms later (hookAlive can stop it); Raw Input delivers each report
        /// (desktop) or every 8 reports summed 0.3 ms after the 8th slot (game).
        /// Returns how many hook moves went to the timing stream and whether timing ever used the hook.
        /// </summary>
        private static (int timingMoves, bool everHook) Feed(MouseHookBlend b, int[] countsPerMs, bool throttled,
            Func<int, bool> hookAlive = null, Func<int, int, int> hookDelta = null)
        {
            var ev = new List<(long ts, int kind, int d)>();
            int pend = 0;
            for (int ms = 0; ms < countsPerMs.Length; ms++)
            {
                int c = countsPerMs[ms];
                long t = ms * 1000L;
                if (c != 0 && (hookAlive == null || hookAlive(ms))) ev.Add((t + 100, 0, hookDelta == null ? c : hookDelta(ms, c)));
                if (!throttled) { if (c != 0) ev.Add((t + 200, 1, c)); }
                else
                {
                    pend += c;
                    if (ms % 8 == 7 && pend != 0) { ev.Add((t + 1300, 1, pend)); pend = 0; }
                }
            }
            ev.Sort((x, y) => x.ts.CompareTo(y.ts));
            int k = 0, timing = 0;
            bool ever = false;
            for (int ms = 0; ms < countsPerMs.Length + 200; ms++)
            {
                long tick = ms * 1000L + 999;
                while (k < ev.Count && ev[k].ts <= tick)
                {
                    var e = ev[k++];
                    if (e.kind == 0) { if (b.OnHookMove(e.ts, e.d, 0)) timing++; }
                    else b.OnRawMove(e.ts, e.d, 0);
                }
                b.Tick(tick);
                ever |= b.HookTiming;
            }
            return (timing, ever);
        }

        private static int[] Gestures(int gestures, int ms, int c, int pauseMs = 100)
        {
            var list = new List<int>();
            for (int g = 0; g < gestures; g++)
            {
                for (int i = 0; i < ms; i++) list.Add(c);
                for (int i = 0; i < pauseMs; i++) list.Add(0);
            }
            return list.ToArray();
        }

        [TestMethod]
        public void Blend_Desktop_RawAtFullRate_HookNeverTimes()
        {
            var b = new MouseHookBlend(Freq);
            var (timing, ever) = Feed(b, Gestures(3, 200, 5), throttled: false);
            Assert.IsFalse(ever, "hook took over although Raw Input runs at 1 kHz");
            Assert.AreEqual(0, timing);
        }

        [TestMethod]
        public void Blend_Game_ThrottledRaw_HookTimesFromSecondGesture()
        {
            var b = new MouseHookBlend(Freq);
            var (timing, _) = Feed(b, Gestures(3, 200, 5), throttled: true);
            Assert.IsTrue(b.HookTiming, "hook did not take over while Raw Input was throttled");
            Assert.IsTrue(timing >= 380, $"only {timing} hook moves timed (expected ~400 for gestures 2 and 3)");
            Assert.AreEqual(0, b.Fallbacks, "false stall detection");
        }

        [TestMethod]
        public void Blend_Game_HookDies_RawTimesAgainWithinTwoPackets()
        {
            var b = new MouseHookBlend(Freq);
            Feed(b, Gestures(2, 200, 5), throttled: true);
            Assert.IsTrue(b.HookTiming);
            Feed(b, Gestures(1, 200, 5), throttled: true, hookAlive: ms => ms < 50);
            Assert.AreEqual(1, b.Fallbacks);
            Assert.IsFalse(b.HookTiming);
        }

        [TestMethod]
        public void Blend_InputThreadHeldUp_TwoRawPacketsInARow_IsNotAStall()
        {
            // The input thread was busy for ~16 ms: on resume it handles the queued hook
            // moves first (sent messages), then two raw packets back to back. The hook is
            // fine and must keep timing the movement.
            var b = new MouseHookBlend(Freq);
            Feed(b, Gestures(2, 200, 5), throttled: true);
            Assert.IsTrue(b.HookTiming);
            long t = 10_000_000;
            for (int i = 0; i < 16; i++) b.OnHookMove(t + i * 10, 5, 0);
            b.OnRawMove(t + 200, 40, 0);
            b.OnRawMove(t + 250, 40, 0);
            Assert.AreEqual(0, b.Fallbacks, "a held-up input thread was taken for a dead hook");
            Assert.IsTrue(b.HookTiming);
            // ...but raw movement with no hook move for longer than StallSec is a dead hook.
            b.OnRawMove(t + 30_000, 40, 0);
            Assert.AreEqual(1, b.Fallbacks);
            Assert.IsFalse(b.HookTiming);
        }

        [TestMethod]
        public void Blend_ZeroDeltaHookMoves_StillProveTheHookIsAlive()
        {
            // Hook alive but reporting 0 px (cursor pinned by the game) for a while.
            var b = new MouseHookBlend(Freq);
            Feed(b, Gestures(2, 200, 5), throttled: true);
            Feed(b, Gestures(1, 200, 5), throttled: true, hookDelta: (ms, c) => ms >= 50 && ms < 100 ? 0 : c);
            Assert.AreEqual(0, b.Fallbacks);
        }

        [TestMethod]
        public void Blend_PointerSpeedNotOneToOne_StaysOnRawInput()
        {
            var b = new MouseHookBlend(Freq) { Allowed = false };
            var (_, ever) = Feed(b, Gestures(3, 200, 5), throttled: true);
            Assert.IsFalse(ever);
        }

        [TestMethod]
        public void Blend_SlowHand_NoDecision_KeepsRawInput()
        {
            var c = new int[1000];
            for (int i = 0; i < c.Length; i += 20) c[i] = 1;
            var (_, ever) = Feed(new MouseHookBlend(Freq), c, throttled: true);
            Assert.IsFalse(ever);
        }

        // ------------------------------------------------------------------
        // Whole MouseLike pipeline in a game: 1 kHz mouse, Raw Input throttled to 8 ms
        // packets, hook at 1 kHz reporting 15% too many pixels on fast moves.
        // ------------------------------------------------------------------

        private const double TrueDz = 0.08, TrueMax = 420.0, DegPerCount = 0.045;

        private static double TrueG(double s)
        {
            s = Math.Abs(s);
            if (s <= TrueDz) return 0;
            return TrueMax * Math.Pow((s - TrueDz) / (1 - TrueDz), 2.0);
        }

        private static GameCurve ExactCurve()
        {
            var pts = new List<(double, double)>();
            for (double s = 0.09; s <= 1.0001; s += 0.01) pts.Add((s, TrueG(s)));
            return GameCurve.FromPoints(TrueDz, pts);
        }

        private sealed class Sim
        {
            public double Requested, Turned, Peak, MinStick;
            public double FirstTurnMs = double.NaN;      // camera turned 0.5 deg
            public double FirstNegativeStickMs = double.NaN;
            public double BackAfterPeak => Peak - Turned;
        }

        private static Sim RunGame(Func<double, double> countsPerSec, double inputSec, bool hookTiming,
            double hookOver = 1.15, double negAfterMs = double.NaN)
        {
            GameCurve model = ExactCurve();
            var p = MouseLikeParams.Default;
            p.MinCutoff = 12; p.Beta = 0.05;
            var st = new MouseLikeAxisState();
            var mix = new MouseLikeTimingMixer();
            const double tick = 0.001;
            double floor = 2 * DegPerCount;

            // Pre-generate reports (1 ms slots) and both channels.
            int slots = (int)Math.Round(inputSec / tick);
            var hook = new List<(double ts, int d)>();
            var raw = new List<(double ts, int d)>();
            double carry = 0, hookCarry = 0;
            int pend = 0;
            for (int i = 0; i < slots; i++)
            {
                double t = i * tick;
                double v = countsPerSec(t);
                carry += v * tick;
                int c = (int)Math.Truncate(carry);
                carry -= c;
                if (c != 0)
                {
                    // The hook over-reports fast moves (as measured in game).
                    double hv = Math.Abs(v) > 3000 ? c * hookOver : c;
                    hookCarry += hv;
                    int hc = (int)Math.Truncate(hookCarry);
                    hookCarry -= hc;
                    hook.Add((t + 0.0001, hc));
                }
                pend += c;
                if (i % 8 == 7 && pend != 0) { raw.Add((t + 0.0013, pend)); pend = 0; }
            }
            if (pend != 0) raw.Add((slots * tick + 0.0013, pend));

            var r = new Sim();
            double s = 0, tNow = 0;
            int kh = 0, kr = 0;
            int total = slots + 400;
            for (int i = 0; i < total; i++)
            {
                r.Turned += Math.Sign(s) * TrueG(s) * tick;
                r.Peak = Math.Max(r.Peak, r.Turned);
                if (double.IsNaN(r.FirstTurnMs) && Math.Abs(r.Turned) >= 0.5) r.FirstTurnMs = tNow * 1000;
                tNow += tick;

                int nr = 0, nh = 0, sr = 0, sh = 0;
                double tLastR = 0, tLastH = 0;
                while (kr < raw.Count && raw[kr].ts <= tNow) { sr += raw[kr].d; tLastR = raw[kr].ts; nr++; kr++; }
                while (kh < hook.Count && hook[kh].ts <= tNow) { sh += hook[kh].d; tLastH = hook[kh].ts; nh++; kh++; }
                if (!hookTiming) { nh = 0; sh = 0; }

                double req = sr * DegPerCount;
                r.Requested += req;
                MouseLikeMix m = mix.Update(tNow, hookTiming, nr, tLastR, req, 0, Math.Abs(sr),
                    nh, tLastH, sh * DegPerCount, 0, Math.Abs(sh), floor);
                var pp = p;
                pp.OverMaxDeg = m.OverMaxDeg;
                s = MouseLikeMath.Step(st, req, m.RawX, m.Moving, tick, model, pp, m.HintX);
                r.MinStick = Math.Min(r.MinStick, s);
                if (!double.IsNaN(negAfterMs) && tNow * 1000 > negAfterMs && s < 0 && double.IsNaN(r.FirstNegativeStickMs))
                {
                    r.FirstNegativeStickMs = tNow * 1000 - negAfterMs;
                }
            }
            return r;
        }

        // Accelerate, cruise (fast: hook over-reports here), decelerate, stop.
        private static double Drag(double t) => t < 0.05 ? 6000 * t / 0.05 : t < 0.20 ? 6000 : t < 0.25 ? 6000 * (0.25 - t) / 0.05 : 0;

        [TestMethod]
        public void Game_HookTiming_DistanceExact_NoPullBackDespiteHookOverReporting()
        {
            Sim r = RunGame(Drag, 0.3, hookTiming: true);
            Assert.AreEqual(1.0, r.Turned / r.Requested, 0.03, $"turned {r.Turned:F2} of {r.Requested:F2} deg");
            Assert.IsTrue(r.MinStick >= 0, $"stick pushed backwards ({r.MinStick:F3}) during a one-way drag");
            Assert.IsTrue(r.BackAfterPeak < 0.1, $"camera swung back {r.BackAfterPeak:F2} deg after the drag");
        }

        [TestMethod]
        public void Game_HookTiming_StartsTurningSoonerThanThrottledRaw()
        {
            Sim hook = RunGame(Drag, 0.3, hookTiming: true);
            Sim raw = RunGame(Drag, 0.3, hookTiming: false);
            Assert.IsTrue(hook.FirstTurnMs + 3 <= raw.FirstTurnMs,
                $"hook timing turned 0.5 deg at {hook.FirstTurnMs:F0} ms, Raw Input only at {raw.FirstTurnMs:F0} ms");
            Assert.AreEqual(1.0, raw.Turned / raw.Requested, 0.03, "raw-only reference not exact");
        }

        [TestMethod]
        public void Game_HookTiming_ReversalFollowsTheHandAtOnce()
        {
            // Right 150 ms, then straight back left 150 ms.
            double v(double t) => t < 0.15 ? 3000 : t < 0.30 ? -3000 : 0;
            Sim hook = RunGame(v, 0.35, hookTiming: true, negAfterMs: 150);
            Sim raw = RunGame(v, 0.35, hookTiming: false, negAfterMs: 150);
            Assert.IsTrue(hook.FirstNegativeStickMs < raw.FirstNegativeStickMs,
                $"hook timing reversed after {hook.FirstNegativeStickMs:F0} ms, Raw Input after {raw.FirstNegativeStickMs:F0} ms");
            Assert.IsTrue(hook.FirstNegativeStickMs <= 4, $"reversal took {hook.FirstNegativeStickMs:F0} ms with hook timing");
            Assert.AreEqual(hook.Requested, hook.Turned, 0.3, $"net turn {hook.Turned:F2} vs requested {hook.Requested:F2}");
        }

        [TestMethod]
        public void Game_HookTiming_SaturatedFlick_NoSnapBack()
        {
            // 540 deg/s for 80 ms (game max 420): saturates, hook over-reports.
            double v(double t) => t < 0.08 ? 12000 : 0;
            Sim r = RunGame(v, 0.1, hookTiming: true);
            Assert.IsTrue(r.Turned / r.Requested > 0.95, $"flick only turned {r.Turned / r.Requested:P0}");
            Assert.IsTrue(r.BackAfterPeak < 0.1, $"camera snapped back {r.BackAfterPeak:F2} deg after the flick");
        }
    }
}
