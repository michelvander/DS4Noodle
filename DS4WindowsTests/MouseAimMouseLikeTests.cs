using DS4Windows;

namespace DS4WindowsTests
{
    /// <summary>
    /// MouseLike mode: game curve model, closed-loop distance matching and the calibration
    /// state machine, all against a simulated game (no Win32, no ViGEm).
    /// </summary>
    [TestClass]
    public class MouseAimMouseLikeTests
    {
        private const double TrueDz = 0.08;
        private const double TrueMax = 420.0;

        // CoD "Standard"-like: power curve after the deadzone.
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

        [TestMethod]
        public void GameCurve_InverseRoundTrips()
        {
            GameCurve c = ExactCurve();
            for (double w = 0.5; w < c.MaxOmega; w += 5)
            {
                double s = c.Inverse(w);
                Assert.AreEqual(w, c.Eval(s), 0.05, $"w={w}");
            }
            Assert.AreEqual(0.0, c.Inverse(0));
            Assert.AreEqual(1.0, c.Inverse(c.MaxOmega * 2));
        }

        [TestMethod]
        public void GameCurve_IsMonotoneAndZeroInsideDeadzone()
        {
            GameCurve c = ExactCurve();
            Assert.AreEqual(0.0, c.Eval(TrueDz * 0.5));
            double prev = -1;
            for (double s = 0; s <= 1.0; s += 0.001)
            {
                double v = c.Eval(s);
                Assert.IsTrue(v >= prev - 1e-9, $"not monotone at {s}");
                prev = v;
            }
        }

        [TestMethod]
        public void GameCurve_FirstSegmentFollowsPowerLaw()
        {
            // Only two measured points well past the deadzone: the region below the first
            // point must still follow the quadratic, not a straight line.
            var c = GameCurve.FromPoints(TrueDz, new[] { (0.18, TrueG(0.18)), (0.28, TrueG(0.28)), (1.0, TrueG(1.0)) });
            Assert.AreEqual(TrueG(0.12), c.Eval(0.12), TrueG(0.12) * 0.02);
        }

        [TestMethod]
        public void GameCurve_PersistenceRoundTrip()
        {
            var pts = new[] { (0.2, 10.5), (0.5, 120.25), (1.0, 400.0) };
            string text = GameCurve.FormatPoints(pts);
            GameCurve a = GameCurve.FromPoints(0.05, pts);
            GameCurve b = GameCurve.FromStored(text, 0.05, 999);
            Assert.IsTrue(b.IsCalibrated);
            Assert.AreEqual(a.Eval(0.37), b.Eval(0.37), 1e-6);
            Assert.IsFalse(GameCurve.FromStored("", 0.05, 300).IsCalibrated);
        }

        private sealed class SimResult
        {
            public double Requested, Turned, Peak, MinStick, MaxStick, LastOnT;
            public readonly List<double> Window = new List<double>();
        }

        /// <summary>
        /// Simulated mouse (a packet every <paramref name="pktInt"/> s, only when it carries
        /// counts, like a real sensor) -> production MouseLikePacketTiming -> MouseLikeMath.Step
        /// -> simulated game (TrueG x <paramref name="gameScale"/>). Sticks between
        /// <paramref name="windowFrom"/> and <paramref name="windowTo"/> are collected.
        /// </summary>
        private static SimResult Sim(Func<double, double> countsPerSec, double inputSeconds, double simSeconds,
            double pktInt, double tick, double degPerCount, MouseLikeParams p, double gameScale = 1.0,
            double windowFrom = -1, double windowTo = -1, double? initialPoll = null)
        {
            GameCurve model = ExactCurve();
            var st = new MouseLikeAxisState();
            var timing = new MouseLikePacketTiming(initialPoll ?? pktInt);
            var r = new SimResult();
            double floor = Math.Clamp(2 * degPerCount, 0.02, 2.0);
            double t = 0, nextPkt = 0, carry = 0, s = 0;
            while (t < simSeconds - 1e-12)
            {
                int counts = 0, n = 0;
                double countsAbs = 0, tLast = 0;
                while (nextPkt <= t + tick + 1e-12)
                {
                    if (nextPkt < inputSeconds)
                    {
                        carry += countsPerSec(nextPkt) * pktInt;
                        int c = (int)Math.Truncate(carry);
                        carry -= c;
                        if (c != 0) { counts += c; countsAbs += Math.Abs(c); n++; tLast = nextPkt; }
                    }
                    nextPkt += pktInt;
                }
                r.Turned += Math.Sign(s) * gameScale * TrueG(s) * tick;
                r.Peak = Math.Max(r.Peak, r.Turned);
                t += tick;

                double req = counts * degPerCount;
                r.Requested += req;
                MouseLikeTick tk = timing.Update(t, n, tLast, req, 0, countsAbs, floor);
                var pp = p;
                pp.OverMaxDeg = tk.OverMaxDeg;
                s = MouseLikeMath.Step(st, req, tk.RawX, tk.Moving, tick, model, pp);
                r.MinStick = Math.Min(r.MinStick, s);
                r.MaxStick = Math.Max(r.MaxStick, s);
                if (s != 0) r.LastOnT = t;
                if (t > windowFrom && t < windowTo) r.Window.Add(s);
            }
            return r;
        }

        /// <summary>Simulate a constant-speed gesture; returns (requested, turned, ms stick stays on after the last packet).</summary>
        private static (double requested, double turned, double stopMs) Gesture(GameCurve model, double countsPerSec, double seconds, int mouseHz = 1000)
        {
            SimResult r = Sim(_ => countsPerSec, seconds, seconds + 0.4, 1.0 / mouseHz, 0.002, 0.022, MouseLikeParams.Default);
            return (r.Requested, r.Turned, (r.LastOnT - seconds) * 1000.0);
        }

        [TestMethod]
        public void MouseLike_DistanceMatchesAcrossSpeeds()
        {
            GameCurve c = ExactCurve();
            foreach (double cps in new[] { 60.0, 400.0, 3000.0 })
            {
                var (req, turned, stopMs) = Gesture(c, cps, 1.0);
                Assert.AreEqual(1.0, turned / req, 0.02, $"cps={cps}");
                Assert.IsTrue(stopMs < 30, $"cps={cps}: stick stayed on {stopMs:F0} ms after the mouse stopped");
            }
        }

        [TestMethod]
        public void MouseLike_SaturatedFlickHoldsAtMostHoldMax()
        {
            GameCurve c = ExactCurve();
            var (req, turned, stopMs) = Gesture(c, 40000, 0.06);
            Assert.IsTrue(turned / req > 0.9, $"flick only turned {turned / req:P0}");
            Assert.IsTrue(stopMs <= MouseLikeParams.Default.HoldMaxSec * 1000 + 15, $"held {stopMs:F0} ms");
        }

        [TestMethod]
        public void MouseLike_ReversalDropsOldDirectionBalance()
        {
            GameCurve c = ExactCurve();
            var st = new MouseLikeAxisState();
            var p = MouseLikeParams.Default;
            // Big request to the right while saturated builds a positive balance...
            MouseLikeMath.Step(st, 30.0, 3000, true, 0.002, c, p);
            Assert.IsTrue(st.Owed > 0);
            // ...a real move to the left (past the noise threshold) must not keep turning right.
            double s = MouseLikeMath.Step(st, -0.5, -250, true, 0.002, c, p);
            Assert.IsTrue(s < 0, $"stick still pointing the old way: {s}");
        }

        [TestMethod]
        public void MouseLike_LiftOffNoiseDoesNotCutTheTurn()
        {
            // Fast flick to the right that saturates the game, then the mouse is lifted: the
            // sensor reports two stray counts the other way and then nothing. The balance must
            // survive the noise and the game must still turn (almost) the full distance.
            GameCurve c = ExactCurve();
            var p = MouseLikeParams.Default;
            double requested = 0, turned = 0, sPrev = 0;
            var st = new MouseLikeAxisState();
            const double tick = 0.002;
            for (int i = 0; i < 30; i++)                     // 60 ms at 750 deg/s (game max 420)
            {
                turned += Math.Sign(sPrev) * TrueG(sPrev) * tick;
                requested += 1.5;
                sPrev = MouseLikeMath.Step(st, 1.5, 750, true, tick, c, p);
            }
            foreach (double noise in new[] { -0.022, -0.022 }) // lift-off: 2 stray counts back
            {
                turned += Math.Sign(sPrev) * TrueG(sPrev) * tick;
                requested += noise;
                sPrev = MouseLikeMath.Step(st, noise, -10, true, tick, c, p);
            }
            for (int i = 0; i < 200; i++)                    // mouse in the air: no packets
            {
                turned += Math.Sign(sPrev) * TrueG(sPrev) * tick;
                sPrev = MouseLikeMath.Step(st, 0, 0, false, tick, c, p);
            }
            Assert.AreEqual(0, st.ReversalDrops, "noise was treated as a reversal");
            Assert.IsTrue(turned / requested > 0.97, $"turn cut short: {turned:F1} of {requested:F1} deg");

            // Same flick with the noise threshold off (old behaviour) loses most of the balance.
            var old = MouseLikeParams.Default;
            old.ReversalMinDeg = 0;
            var st2 = new MouseLikeAxisState();
            double t2 = 0, s2 = 0;
            for (int i = 0; i < 30; i++) { t2 += Math.Sign(s2) * TrueG(s2) * tick; s2 = MouseLikeMath.Step(st2, 1.5, 750, true, tick, c, old); }
            t2 += Math.Sign(s2) * TrueG(s2) * tick; s2 = MouseLikeMath.Step(st2, -0.022, -10, true, tick, c, old);
            for (int i = 0; i < 200; i++) { t2 += Math.Sign(s2) * TrueG(s2) * tick; s2 = MouseLikeMath.Step(st2, 0, 0, false, tick, c, old); }
            Assert.IsTrue(t2 / requested < 0.8, $"old behaviour unexpectedly kept the turn: {t2:F1}");
        }

        /// <summary>
        /// Drive one axis with a signed mouse speed profile (counts/s) from a 1000 Hz (default)
        /// mouse, output loop at 1000 Hz. Returns requested and turned degrees, the stick
        /// extremes and the furthest point the camera reached.
        /// </summary>
        private static (double requested, double turned, double minStick, double maxStick, double peak) Drive(
            Func<double, double> countsPerSec, double seconds, double pktInt = 0.001, double gameScale = 1.0)
        {
            var p = MouseLikeParams.Default;
            p.MinCutoff = 12; p.Beta = 0.05;
            SimResult r = Sim(countsPerSec, seconds, seconds, pktInt, 0.001, 0.045, p, gameScale);
            return (r.Requested, r.Turned, r.MinStick, r.MaxStick, r.Peak);
        }

        [TestMethod]
        public void MouseLike_IsolatedCountIsNotTurnedTwice()
        {
            // One count every 100 ms (very slow fine adjustment). The first packet after a pause
            // used to be read as "1 count in 1 ms" = 45 deg/s, and the 2 deg run-ahead margin let
            // the game turn about twice the movement.
            double v(double t) => (t % 0.1) < 0.001 ? 1000 : 0;
            var (req, turned, _, _, _) = Drive(v, 1.0);
            Assert.IsTrue(req > 0.4, $"test setup: only {req:F3} deg requested");
            Assert.AreEqual(1.0, turned / req, 0.05, $"turned {turned:F3} of {req:F3} deg");
        }

        [TestMethod]
        public void MouseLike_SlowTrackingAfterFlickDoesNotPulse()
        {
            // Fast move (180 deg/s) then slow tracking at ~6.7 deg/s (a count every ~6.7 ms) on a
            // 1000 Hz mouse. The old averaged interval stayed at ~1 ms for a while, so the stop
            // timeout (4 ms) fired between slow packets and the stick pulsed at the packet rate.
            var p = MouseLikeParams.Default;
            p.MinCutoff = 12; p.Beta = 0.05;
            double v(double t) => t < 0.2 ? 4000 : 150;
            SimResult r = Sim(v, 0.8, 0.8, 0.001, 0.001, 0.045, p, 1.0, 0.25, 0.75);
            // Measured: ~2% variation with the speed-aware interval, ~9% with the old average.
            double mean = r.Window.Average();
            double cv = Math.Sqrt(r.Window.Select(x => (x - mean) * (x - mean)).Average()) / mean;
            Assert.IsTrue(cv < 0.04, $"stick pulses while tracking slowly (variation {cv:P1})");
            Assert.AreEqual(1.0, r.Turned / r.Requested, 0.03, $"turned {r.Turned:F2} of {r.Requested:F2}");
        }

        [TestMethod]
        public void PacketTiming_LearnsPollRateButNotSlowHandGaps()
        {
            // 125 Hz mouse moving fast: the poll interval is learned from full packets.
            var a = new MouseLikePacketTiming();
            double t = 1.0;
            for (int i = 0; i < 60; i++) { t += 0.008; a.Update(t, 1, t, 0.2, 0, 5, 0.09); }
            Assert.AreEqual(0.008, a.PollInterval, 0.0005, "125 Hz poll not learned");

            // 1000 Hz mouse: fast first, then slow single counts every 6 ms. The poll estimate
            // must stay at 1 ms while the expected next packet follows the slow hand.
            var b = new MouseLikePacketTiming();
            t = 1.0;
            for (int i = 0; i < 100; i++) { t += 0.001; b.Update(t, 1, t, 0.2, 0, 4, 0.09); }
            MouseLikeTick tk = default;
            for (int i = 0; i < 50; i++) { t += 0.006; tk = b.Update(t, 1, t, 0.045, 0, 1, 0.09); }
            Assert.AreEqual(0.001, b.PollInterval, 0.0002, "slow-hand gaps leaked into the poll estimate");
            Assert.AreEqual(0.006, tk.ExpectedInterval, 0.0005, "expected interval does not follow the hand");
            Assert.IsTrue(b.Update(t + 0.005, 0, 0, 0, 0, 0, 0.09).Moving, "slow tracking taken for a stop between packets");
            Assert.IsFalse(b.Update(t + 0.04, 0, 0, 0, 0, 0, 0.09).Moving, "stop not detected");

            // First packet after a pause: speed unknown, not "counts / one poll interval".
            MouseLikeTick first = b.Update(t + 0.5, 1, t + 0.5, 0.045, 0, 1, 0.09);
            Assert.IsTrue(double.IsNaN(first.RawX), $"first packet after a pause got a speed ({first.RawX:F1} deg/s)");
        }

        [TestMethod]
        public void MouseLike_SlowReversalAfterStopIsNotSwallowed()
        {
            // 90 deg/s to the right for 200 ms, hand still for 300 ms, then a slow fine
            // adjustment to the LEFT at 3 deg/s (one count every ~15 ms) for 1 s. The old
            // reversal filter (0.3 deg within 30 ms) never let this through: the stick stayed
            // centred and the 3 deg were lost.
            double v(double t) => t < 0.2 ? 2000 : t < 0.5 ? 0 : t < 1.5 ? -66.7 : 0;
            var (req, turned, minStick, _, _) = Drive(v, 1.8);
            Assert.IsTrue(minStick < 0, "the stick never moved left");
            Assert.AreEqual(req, turned, 0.15, $"turned {turned:F2} of {req:F2} deg");
        }

        [TestMethod]
        public void MouseLike_SlowReversalMidDragIsNotSwallowed()
        {
            // Slow tracking right at 5 deg/s, then straight back left at 5 deg/s, no pause.
            double v(double t) => t < 0.6 ? 111 : t < 1.2 ? -111 : 0;
            var (req, turned, minStick, maxStick, _) = Drive(v, 1.5);
            Assert.IsTrue(maxStick > 0 && minStick < 0, "one of the two directions never reached the stick");
            Assert.AreEqual(req, turned, 0.15, $"net turn {turned:F2} vs requested {req:F2} deg");
        }

        [TestMethod]
        public void MouseLike_SingleCountsAfterAStopAreTurnedInFull()
        {
            // Isolated single counts (0.045 deg each) at a true slow speed, paid after the stop:
            // the stop tail used to drop anything under 0.02 deg, i.e. almost half of each count.
            GameCurve c = ExactCurve();
            var p = MouseLikeParams.Default;
            var st = new MouseLikeAxisState();
            const double tick = 0.001;
            double req = 0, turned = 0, s = 0;
            for (int k = 0; k < 10; k++)
            {
                turned += Math.Sign(s) * TrueG(s) * tick;
                req += 0.045;
                s = MouseLikeMath.Step(st, 0.045, 0.45, true, tick, c, p);
                for (int i = 0; i < 99; i++)
                {
                    turned += Math.Sign(s) * TrueG(s) * tick;
                    s = MouseLikeMath.Step(st, 0, 0, false, tick, c, p);
                }
            }
            Assert.AreEqual(1.0, turned / req, 0.03, $"turned {turned:F3} of {req:F3} deg");
        }

        [TestMethod]
        public void MouseLike_ReversalKeepsEveryOppositeDegree()
        {
            // Saturated flick right builds a big balance, then a real move left of 0.6 deg in
            // three packets: the old balance is dropped, but all 0.6 deg must be turned left
            // (the old code kept only the last packet).
            GameCurve c = ExactCurve();
            var p = MouseLikeParams.Default;
            var st = new MouseLikeAxisState();
            const double tick = 0.002;
            double s = 0;
            for (int i = 0; i < 20; i++) s = MouseLikeMath.Step(st, 2.0, 1000, true, tick, c, p);
            Assert.IsTrue(st.Owed > 5, "test setup: no balance built");
            double left = 0;
            foreach (double d in new[] { -0.2, -0.2, -0.2 })
            {
                left += Math.Sign(s) < 0 ? TrueG(s) * tick : 0;
                s = MouseLikeMath.Step(st, d, -100, true, tick, c, p);
            }
            Assert.AreEqual(1, st.ReversalDrops);
            for (int i = 0; i < 200; i++)
            {
                left += Math.Sign(s) < 0 ? TrueG(s) * tick : 0;
                s = MouseLikeMath.Step(st, 0, 0, false, tick, c, p);
            }
            Assert.AreEqual(0.6, left, 0.05, $"turned {left:F2} deg left");
        }

        [TestMethod]
        public void MouseLike_LiftOffWhileAheadDoesNotSlingBack()
        {
            // Game 30% faster than calibrated (aim runs ahead), drag right, then two stray
            // counts back as the mouse is lifted. The camera may only move back by those two
            // counts (0.09 deg), not by the whole lead.
            double v(double t) => t < 0.3 ? 4000 : (t >= 0.32 && t < 0.322) ? -1000 : 0;
            var (_, turned, _, _, peak) = Drive(v, 0.6, 0.001, 1.3);
            double back = peak - turned;
            Assert.IsTrue(back < 0.09 + 0.03, $"camera swung back {back:F3} deg (noise was only 0.09 deg)");
        }

        /// <summary>
        /// One rightward drag (accelerate, cruise, decelerate, stop) from a 125 Hz mouse, with
        /// the output loop at 1000 Hz and the real game turning <paramref name="gameScale"/> x
        /// faster than the calibrated model. Returns the most negative stick value sent and
        /// how far (degrees) the camera moved back after its furthest point.
        /// </summary>
        private static (double minStick, double slingBackDeg, double turned, double requested) SlowingDrag(double gameScale)
            => SlowingDrag(gameScale, out _);

        private static (double minStick, double slingBackDeg, double turned, double requested) SlowingDrag(double gameScale, out double cruiseStickCv)
        {
            var p = MouseLikeParams.Default;
            p.MinCutoff = 12; p.Beta = 0.05;
            // speed profile (counts/s): ramp up 0-100 ms, cruise to 250 ms, ramp down to 350 ms, stop
            double v(double t) => t < 0.1 ? 8000 * t / 0.1 : t < 0.25 ? 8000 : t < 0.35 ? 8000 * (0.35 - t) / 0.1 : 0;
            SimResult r = Sim(v, 0.6, 0.6, 0.008, 0.001, 0.045, p, gameScale, 0.15, 0.25);
            double mean = r.Window.Average();
            cruiseStickCv = Math.Sqrt(r.Window.Select(x => (x - mean) * (x - mean)).Average()) / mean;
            return (r.MinStick, r.Peak - r.Turned, r.Turned, r.Requested);
        }

        [TestMethod]
        public void MouseLike_NoSlingshotWhenGameIsFasterThanCalibrated()
        {
            var (minStick, back, turned, requested) = SlowingDrag(1.3);
            Assert.IsTrue(minStick >= 0, $"stick pushed backwards ({minStick:F3}) during a one-way drag");
            Assert.IsTrue(back < 0.05, $"camera swung back {back:F2} deg after the drag");
        }

        [TestMethod]
        public void MouseLike_SlowingDragStaysAccurateWithCorrectCalibration()
        {
            var (minStick, back, turned, requested) = SlowingDrag(1.0, out double cv);
            Assert.IsTrue(minStick >= 0, $"stick pushed backwards ({minStick:F3})");
            // Steady drag from a 125 Hz mouse: the stick must not stutter between packets.
            Assert.IsTrue(cv < 0.06, $"stick stutters during a steady drag (variation {cv:P0})");
            Assert.AreEqual(1.0, turned / requested, 0.04, $"turned {turned:F1} of {requested:F1}");
        }

        [TestMethod]
        public void CmPer360_MatchesDpiMath()
        {
            // 0.022 deg/count at 800 DPI: 360/0.022 = 16364 counts = 20.45 in = 51.9 cm
            Assert.AreEqual(51.95, MouseLikeMath.CmPer360(0.022, 800), 0.01);
            Assert.AreEqual(0.022, MouseLikeMath.DegPerCountFor(MouseLikeMath.CmPer360(0.022, 800), 800), 1e-9);
            Assert.IsTrue(double.IsNaN(MouseLikeMath.CmPer360(0.022, 0)));
        }

        [TestMethod]
        public void MouseLikeStats_RecordsFidelityAndStop()
        {
            var stats = new MouseLikeStats();
            // 50 ticks moving: asked 1 deg/tick, game turned 0.9 deg/tick, stick 0.6
            for (int i = 0; i < 50; i++)
                stats.Tick(1.0, 0.9, 0.6, 0, 1, 0, true, true, 0.002, 5000, 1000, 0, 0);
            // stop: 3 ticks paying, then centred
            stats.Tick(0, 0.9, 0.3, 0, 0.5, 0, false, false, 0.002, 0, 1000, 0, 0);
            stats.Tick(0, 0.4, 0.1, 0, 0.1, 0, false, false, 0.002, 0, 1000, 0, 0);
            stats.Tick(0, 0.1, 0.0, 0, 0, 0, false, false, 0.002, 0, 1000, 0, 0);
            MouseLikeStatsSnapshot snap = stats.Snapshot();
            Assert.AreEqual(1, snap.Gestures);
            Assert.AreEqual((50 * 0.9 + 1.4) / 50.0, snap.LastFidelity, 1e-9);
            Assert.AreEqual(6.0, snap.LastStopMs, 1e-6);
            Assert.AreEqual(0.6, snap.MaxStick, 1e-9);
            Assert.AreEqual(5000, snap.PeakCountsPerSec, 1e-9);
        }

        [TestMethod]
        public void Calibration_RecoversDeadzoneAndCurve()
        {
            var cal = new MouseAimCalibration();
            double t = 0, dt = 0.002, angle = 0;
            double? pending = null;
            bool counting = false;
            cal.Start(t, false, -1);
            int guard = 0;
            while (cal.IsActive && guard++ < 1_000_000)
            {
                cal.Update(t);
                double w = TrueG(cal.StickX);
                switch (cal.Current)
                {
                    case MouseAimCalibration.Phase.Armed:
                        Assert.AreEqual(0.0, cal.StickX, 0.0, "stick must stay centred while armed");
                        if (t > 3.0 && pending == null) pending = t;   // alt-tab into the game first
                        break;
                    case MouseAimCalibration.Phase.DeadzoneCoarse:
                    case MouseAimCalibration.Phase.DeadzoneFine:
                        if (w > 0 && pending == null) pending = t + 0.2;
                        break;
                    case MouseAimCalibration.Phase.PointWaitStart:
                        counting = false;
                        if (pending == null) pending = t + 0.5;
                        break;
                    case MouseAimCalibration.Phase.PointRunning:
                        if (!counting) { counting = true; angle = 0; }
                        angle += w * dt;
                        if (angle >= cal.CurrentTurnDegrees && pending == null) pending = t + 0.2;
                        break;
                }
                if (pending != null && t >= pending) { pending = null; cal.Mark(t); }
                t += dt;
            }

            Assert.AreEqual(MouseAimCalibration.Phase.Done, cal.Current);
            Assert.AreEqual(TrueDz, cal.Deadzone, 0.005);
            GameCurve c = cal.BuildCurve();
            Assert.IsNotNull(c);
            for (double s = 0.15; s <= 1.0; s += 0.05)
            {
                Assert.AreEqual(TrueG(s), c.Eval(s), Math.Max(1.0, TrueG(s) * 0.05), $"s={s}");
            }
        }
    }
}
