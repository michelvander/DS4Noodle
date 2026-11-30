using DS4Windows;

namespace DS4WindowsTests
{
    [TestClass]
    public class MouseAimLabTests
    {
        private static MouseAimOptions Opts(double decay = 0.06, double pxFull = 24.0,
            double deadzone = 0.10)
        {
            return new MouseAimOptions
            {
                Mode = MouseAimMode.Raw,
                DecaySeconds = decay,
                PxsPerFullStick = pxFull,
                StickDeadzone = deadzone,
            };
        }

        /// <summary>
        /// Build a synthetic session: the mouse moves for moveSamples ticks and then stops,
        /// while the stick decays exponentially toward center (mirrors the Raw branch).
        /// </summary>
        private static List<LabSample> Synthetic(double decaySec, int moveSamples = 20,
            int stillSamples = 80, double dt = 0.008, double step = 6.0)
        {
            var list = new List<LabSample>();
            double t = 0;
            double defl = 0;
            double pxFull = 24.0;
            for (int i = 0; i < moveSamples; i++)
            {
                t += dt;
                defl = Math.Clamp(defl * Math.Exp(-dt / decaySec) + step / pxFull, -1, 1);
                list.Add(new LabSample { T = t, Dx = step, Dy = 0, DeflX = defl, DeflY = 0 });
            }
            for (int i = 0; i < stillSamples; i++)
            {
                t += dt;
                defl *= Math.Exp(-dt / decaySec);
                list.Add(new LabSample { T = t, Dx = 0, Dy = 0, DeflX = defl, DeflY = 0 });
            }
            return list;
        }

        // ------------------------------------------------------------------
        // Trace shapes
        // ------------------------------------------------------------------

        [TestMethod]
        public void BuildTrace_ReturnsRequestedSampleCount()
        {
            foreach (LabTraceKind kind in Enum.GetValues<LabTraceKind>())
            {
                var pts = MouseAimLab.BuildTrace(kind, 100);
                Assert.AreEqual(100, pts.Count, $"{kind} should honour the sample count");
            }
        }

        [TestMethod]
        public void BuildTrace_ClampsTooSmallCounts()
        {
            var pts = MouseAimLab.BuildTrace(LabTraceKind.Line, 1);
            Assert.AreEqual(2, pts.Count);
        }

        [TestMethod]
        public void BuildTrace_StaysInsideUnitBox()
        {
            foreach (LabTraceKind kind in Enum.GetValues<LabTraceKind>())
            {
                foreach (LabPoint p in MouseAimLab.BuildTrace(kind, 64))
                {
                    Assert.IsTrue(Math.Abs(p.X) <= 1.0001, $"{kind} X out of range: {p.X}");
                    Assert.IsTrue(Math.Abs(p.Y) <= 1.0001, $"{kind} Y out of range: {p.Y}");
                }
            }
        }

        [TestMethod]
        public void BuildTrace_LineRunsLeftToRight()
        {
            var pts = MouseAimLab.BuildTrace(LabTraceKind.Line, 10);
            Assert.AreEqual(-1.0, pts[0].X, 1e-9);
            Assert.AreEqual(1.0, pts[pts.Count - 1].X, 1e-9);
            for (int i = 1; i < pts.Count; i++)
            {
                Assert.IsTrue(pts[i].X > pts[i - 1].X, "Line X must increase monotonically");
            }
        }

        [TestMethod]
        public void BuildTrace_HalfMoonIsUpperHalf()
        {
            var pts = MouseAimLab.BuildTrace(LabTraceKind.HalfMoon, 32);
            foreach (LabPoint p in pts)
            {
                Assert.IsTrue(p.Y >= -1e-9, "Half moon must stay on or above the equator");
            }
            // Endpoints sit on the equator; the midpoint of a half circle is the top.
            Assert.AreEqual(0.0, pts[0].Y, 1e-9);
            Assert.AreEqual(0.0, pts[pts.Count - 1].Y, 1e-9);
            Assert.AreEqual(1.0, pts[pts.Count / 2].Y, 0.02);
        }

        [TestMethod]
        public void BuildTrace_CircleClosesOnItself()
        {
            var pts = MouseAimLab.BuildTrace(LabTraceKind.Circle, 120);
            Assert.AreEqual(pts[0].X, pts[pts.Count - 1].X, 1e-9);
            Assert.AreEqual(pts[0].Y, pts[pts.Count - 1].Y, 1e-9);
        }

        [TestMethod]
        public void TraceLength_GrowsWithShapeComplexity()
        {
            double line = MouseAimLab.TraceLength(MouseAimLab.BuildTrace(LabTraceKind.Line, 200));
            double circle = MouseAimLab.TraceLength(MouseAimLab.BuildTrace(LabTraceKind.Circle, 200));

            Assert.IsTrue(line > 0);
            Assert.IsTrue(circle > line, "A circle with radius 1 is longer than a diameter-long line");
        }

        // ------------------------------------------------------------------
        // Metrics
        // ------------------------------------------------------------------

        [TestMethod]
        public void Compute_EmptyOrShortSessionIsEmpty()
        {
            Assert.IsTrue(MouseAimLab.Compute(null, Opts()).IsEmpty);
            Assert.IsTrue(MouseAimLab.Compute(new List<LabSample>(), Opts()).IsEmpty);
            Assert.IsTrue(MouseAimLab.Compute(new List<LabSample> { new LabSample() }, Opts()).IsEmpty);
        }

        [TestMethod]
        public void Compute_UsesAllSamplesAsCount()
        {
            var samples = Synthetic(0.06);
            LabMetrics m = MouseAimLab.Compute(samples, Opts());
            Assert.AreEqual(samples.Count, m.SampleCount);
            Assert.IsFalse(m.IsEmpty);
        }

        [TestMethod]
        public void Compute_TailMatchesDecayTimeConstant()
        {
            // With tau = 60 ms the 1.0 deflection needs roughly 2 tau (~120 ms) to reach 0.1.
            var fast = Synthetic(0.06);
            var slow = Synthetic(0.15);

            double tailFast = MouseAimLab.Compute(fast, Opts(decay: 0.06)).TailMs;
            double tailSlow = MouseAimLab.Compute(slow, Opts(decay: 0.15)).TailMs;

            Assert.IsTrue(tailFast > 0, $"tail should be measurable, got {tailFast}");
            Assert.IsTrue(tailFast < 250, $"60 ms decay should settle under 250 ms, got {tailFast}");
            Assert.IsTrue(tailSlow > tailFast,
                $"slower decay must have a longer tail ({tailSlow} vs {tailFast})");
        }

        [TestMethod]
        public void Compute_MonotonicRampHasNoReversals()
        {
            var samples = new List<LabSample>();
            double t = 0, defl = 0;
            for (int i = 0; i < 40; i++)
            {
                t += 0.008;
                defl = Math.Min(1.0, defl + 0.05);
                samples.Add(new LabSample { T = t, Dx = 5, Dy = 0, DeflX = defl });
            }

            Assert.AreEqual(0, MouseAimLab.Compute(samples, Opts()).Reversals);
        }

        [TestMethod]
        public void Compute_AlternatingStickCountsReversals()
        {
            // Mouse keeps moving right while the stick flips sign: the old hook bug.
            var samples = new List<LabSample>();
            double t = 0;
            for (int i = 0; i < 40; i++)
            {
                t += 0.008;
                double defl = (i % 2 == 0) ? 0.8 : -0.8;
                samples.Add(new LabSample { T = t, Dx = 5, Dy = 0, DeflX = defl });
            }

            Assert.IsTrue(MouseAimLab.Compute(samples, Opts()).Reversals > 0,
                "sign flips against the mouse direction must be counted");
        }

        [TestMethod]
        public void Compute_RestJitterIsNearZeroForCleanStop()
        {
            var samples = Synthetic(0.06, stillSamples: 120);
            LabMetrics m = MouseAimLab.Compute(samples, Opts());
            Assert.IsTrue(m.RestJitter < 0.02, $"expected a calm tail, got {m.RestJitter}");
        }

        [TestMethod]
        public void Compute_CoverageStaysWithinBounds()
        {
            var guide = MouseAimLab.BuildTrace(LabTraceKind.SCurve, 120);
            var samples = Synthetic(0.06);
            LabMetrics m = MouseAimLab.Compute(samples, Opts(), guide);

            Assert.IsTrue(m.CoveragePct >= 0 && m.CoveragePct <= 100,
                $"coverage must be a percentage, got {m.CoveragePct}");
        }

        [TestMethod]
        public void Compute_LagIsNotNegative()
        {
            var samples = Synthetic(0.06);
            Assert.IsTrue(MouseAimLab.Compute(samples, Opts()).LagMs >= 0);
        }

        // ------------------------------------------------------------------
        // Suggestions
        // ------------------------------------------------------------------

        [TestMethod]
        public void Suggest_EmptyMetricsProduceNothing()
        {
            var list = MouseAimLab.Suggest(new LabMetrics(), Opts());
            Assert.AreEqual(0, list.Count);
        }

        [TestMethod]
        public void Suggest_NullOptionsProduceNothing()
        {
            var metrics = new LabMetrics { SampleCount = 100, TailMs = 900 };
            Assert.AreEqual(0, MouseAimLab.Suggest(metrics, null).Count);
        }

        [TestMethod]
        public void Suggest_LongTailLowersDecay()
        {
            var m = new LabMetrics { SampleCount = 100, TailMs = MouseAimLab.TailTooLongMs + 150 };
            var list = MouseAimLab.Suggest(m, Opts(decay: 0.20));

            LabSuggestion s = list.Find(x => x.Field == "DecaySeconds");
            Assert.IsNotNull(s, "a long tail must suggest a decay change");
            Assert.IsTrue(s.To < s.From, "the suggestion must lower the decay");
        }

        [TestMethod]
        public void Suggest_HealthySessionSuggestsNothing()
        {
            var m = new LabMetrics
            {
                SampleCount = 500,
                TailMs = 100,
                LagMs = 20,
                RestJitter = 0.001,
                UndershootPct = 0,
                OvershootPct = 0,
            };

            Assert.AreEqual(0, MouseAimLab.Suggest(m, Opts()).Count,
                "a healthy session must not produce noise");
        }

        [TestMethod]
        public void Suggest_StepIsCappedPerSession()
        {
            // Ask for an absurd amount of jitter; the change must still be gradual.
            var m = new LabMetrics { SampleCount = 200, RestJitter = 1.0 };
            var opts = Opts(deadzone: 0.10);
            var list = MouseAimLab.Suggest(m, opts);

            LabSuggestion s = list.Find(x => x.Field == "StickDeadzone");
            Assert.IsNotNull(s);
            Assert.IsTrue(s.To - s.From <= opts.StickDeadzone * MouseAimLab.MaxRelativeStep + 1e-9,
                $"step {s.To - s.From} exceeded the cap");
        }

        [TestMethod]
        public void Suggest_UndershootLowersPixelsPerFullStick()
        {
            var m = new LabMetrics { SampleCount = 200, UndershootPct = MouseAimLab.UndershootTooHighPct + 20 };
            var list = MouseAimLab.Suggest(m, Opts(pxFull: 40));

            LabSuggestion s = list.Find(x => x.Field == "PxsPerFullStick");
            Assert.IsNotNull(s);
            Assert.IsTrue(s.To < s.From);
        }

        [TestMethod]
        public void Suggest_RespectsOptionBounds()
        {
            var m = new LabMetrics { SampleCount = 200, UndershootPct = 90 };
            var list = MouseAimLab.Suggest(m, Opts(pxFull: 5.0));

            // Already at the UI minimum: must not suggest below it.
            LabSuggestion s = list.Find(x => x.Field == "PxsPerFullStick");
            Assert.IsTrue(s.Field == null || s.To >= 5.0);
        }

        // ------------------------------------------------------------------
        // Session buffer
        // ------------------------------------------------------------------

        [TestMethod]
        public void Session_OnlyRecordsWhileRunning()
        {
            var session = new MouseAimLabSession();
            session.Add(new LabSample { T = 1, Dx = 10 });
            Assert.AreEqual(0, session.Count, "samples before Start must be ignored");

            session.Start(LabTraceKind.Line, MouseAimLab.BuildTrace(LabTraceKind.Line, 10));
            session.Add(new LabSample { T = 2, Dx = 10 });
            Assert.AreEqual(1, session.Count);

            session.Stop();
            session.Add(new LabSample { T = 3, Dx = 10 });
            Assert.AreEqual(1, session.Count, "samples after Stop must be ignored");
        }

        [TestMethod]
        public void Session_StartClearsPreviousRun()
        {
            var session = new MouseAimLabSession();
            session.Start(LabTraceKind.Line, null);
            session.Add(new LabSample { T = 1, Dx = 1 });
            session.Add(new LabSample { T = 2, Dx = 1 });
            Assert.AreEqual(2, session.Count);

            session.Start(LabTraceKind.Circle, null);
            Assert.AreEqual(0, session.Count);
            Assert.AreEqual(LabTraceKind.Circle, session.TraceKind);
        }

        [TestMethod]
        public void Session_ResetStopsAndClears()
        {
            var session = new MouseAimLabSession();
            session.Start(LabTraceKind.SCurve, null);
            session.Add(new LabSample { T = 1, Dx = 1 });
            session.Reset();

            Assert.IsFalse(session.IsRecording);
            Assert.AreEqual(0, session.Count);
        }

        [TestMethod]
        public void Session_PeekLastReportsNewestSample()
        {
            var session = new MouseAimLabSession();
            Assert.IsFalse(session.TryPeekLast(out _), "an empty session has nothing to peek");

            session.Start(LabTraceKind.Line, null);
            session.Add(new LabSample { T = 1, Dx = 3 });
            session.Add(new LabSample { T = 2, Dx = 7 });

            Assert.IsTrue(session.TryPeekLast(out LabSample last));
            Assert.AreEqual(7, last.Dx);
        }

        [TestMethod]
        public void Session_KeepsDistinctTimestampsForDistinctTicks()
        {
            // Regression guard: with a coarse clock (TickCount64, ~15.6 ms) several ticks
            // collapse onto one timestamp and time-based metrics get quantized.
            var session = new MouseAimLabSession();
            session.Start(LabTraceKind.Line, null);
            for (int i = 0; i < 200; i++)
            {
                session.Add(new LabSample { T = i * 0.008, Dx = 1 });
            }

            List<LabSample> snapshot = session.Snapshot();
            var distinct = new HashSet<double>();
            foreach (LabSample s in snapshot) distinct.Add(Math.Round(s.T, 6));

            Assert.AreEqual(snapshot.Count, distinct.Count,
                "every recorded tick must keep its own timestamp");
        }

        [TestMethod]
        public void Session_StopsAcceptingAtCapacity()
        {
            var session = new MouseAimLabSession();
            session.Start(LabTraceKind.Line, null);
            for (int i = 0; i < 9000; i++)
            {
                session.Add(new LabSample { T = i * 0.008, Dx = 1 });
            }

            Assert.IsTrue(session.Count <= 8192, $"buffer must stay bounded, got {session.Count}");
            Assert.IsTrue(session.Count > 0);
        }

        // ------------------------------------------------------------------
        // Saturated-flick overflow (Raw mode)
        // ------------------------------------------------------------------

        [TestMethod]
        public void Accumulate_StoresOverflowPastFullDeflection()
        {
            double pos = 0.9, carry = 0;
            MouseAimMath.AccumulateWithCarry(ref pos, ref carry, 0.5, 3.0);

            Assert.AreEqual(1.0, pos, 1e-9, "position must clamp to full deflection");
            Assert.AreEqual(0.4, carry, 1e-9, "the excess must be stored, not discarded");
        }

        [TestMethod]
        public void Accumulate_CapsTheStoredOverflow()
        {
            double pos = 1.0, carry = 0;
            for (int i = 0; i < 100; i++)
            {
                MouseAimMath.AccumulateWithCarry(ref pos, ref carry, 1.0, 3.0);
            }

            Assert.AreEqual(3.0, carry, 1e-9, "carry must stay bounded");
        }

        [TestMethod]
        public void Accumulate_ReversalDiscardsStoredOverflow()
        {
            double pos = 1.0, carry = 0.8;
            MouseAimMath.AccumulateWithCarry(ref pos, ref carry, -0.1, 3.0);

            Assert.AreEqual(0.0, carry, 1e-9, "turning around must not fight leftover momentum");
            Assert.IsTrue(pos < 1.0, "position must move toward the new direction");
        }

        [TestMethod]
        public void Accumulate_KeepsOverflowWhileStillPinned()
        {
            // While the stick is still pinned, extra movement must keep accumulating so a
            // long fast drag is not silently truncated.
            double pos = 1.0, carry = 0.3;
            MouseAimMath.AccumulateWithCarry(ref pos, ref carry, 0.2, 3.0);

            Assert.AreEqual(0.5, carry, 1e-9, "overflow must keep growing while pinned");
            Assert.AreEqual(1.0, pos, 1e-9);
        }

        [TestMethod]
        public void Accumulate_NegativeDirectionStoresNegativeCarry()
        {
            double pos = -0.9, carry = 0;
            MouseAimMath.AccumulateWithCarry(ref pos, ref carry, -0.5, 3.0);

            Assert.AreEqual(-1.0, pos, 1e-9);
            Assert.AreEqual(-0.4, carry, 1e-9);
        }

        [TestMethod]
        public void Pay_NothingHappensWithoutCarryOrWindow()
        {
            double pos = 1.0, carry = 0, rate = 0;
            MouseAimMath.PayCarry(ref pos, ref carry, ref rate, 0.008);
            Assert.AreEqual(1.0, pos, 1e-9);

            double pos2 = 1.0, carry2 = 1.0, rate2 = 0;
            MouseAimMath.PayCarry(ref pos2, ref carry2, ref rate2, 0.008);
            Assert.AreEqual(1.0, pos2, 1e-9, "a zero rate must not move the stick");
            Assert.AreEqual(1.0, carry2, 1e-9);
        }

        [TestMethod]
        public void Pay_DrainsTheCarryWithinTheWindow()
        {
            // Simulate a paused mouse after a flick. The decay runs first every tick (as in
            // the real pipeline) and frees space; without it the stick stays pinned and
            // nothing could ever be delivered.
            double pos = 1.0, carry = 2.0, rate = 0;
            const double dt = 0.008;   // 125 Hz
            const double window = 0.130;
            MouseAimMath.SetCarryRate(carry, window, ref rate);

            int ticks = 0;
            while (carry != 0 && ticks < 500)
            {
                pos *= Math.Exp(-dt / 0.06);   // same decay as the pipeline
                MouseAimMath.PayCarry(ref pos, ref carry, ref rate, dt);
                ticks++;
            }

            double elapsedMs = ticks * dt * 1000.0;
            Assert.AreEqual(0.0, carry, 1e-9, "carry must be fully paid");
            Assert.IsTrue(elapsedMs <= 400,
                $"the hold must end in a bounded time, took {elapsedMs:F0} ms");
        }

        [TestMethod]
        public void Pay_DoesNotExceedFullDeflection()
        {
            double pos = 1.0, carry = 2.0, rate = 0;
            MouseAimMath.SetCarryRate(carry, 0.13, ref rate);
            MouseAimMath.PayCarry(ref pos, ref carry, ref rate, 0.008);
            Assert.IsTrue(pos <= 1.0 + 1e-9, "payout must never overshoot the stick range");
        }

        [TestMethod]
        public void Pay_ShrinksCarryMonotonically()
        {
            double pos = 1.0, carry = 1.5, rate = 0;
            MouseAimMath.SetCarryRate(carry, 0.13, ref rate);

            double previous = carry;
            for (int i = 0; i < 20; i++)
            {
                MouseAimMath.PayCarry(ref pos, ref carry, ref rate, 0.008);
                Assert.IsTrue(carry <= previous, "carry must only decrease");
                previous = carry;
            }
        }

        [TestMethod]
        public void SetCarryRate_IsZeroWithoutCarryOrWindow()
        {
            double rate = 5;
            MouseAimMath.SetCarryRate(0, 0.13, ref rate);
            Assert.AreEqual(0.0, rate, 1e-9);

            double rate2 = 5;
            MouseAimMath.SetCarryRate(1.0, 0, ref rate2);
            Assert.AreEqual(0.0, rate2, 1e-9);
        }

        [TestMethod]
        public void FlickHold_TurnsMoreThanNoHold()
        {            // The whole point: a short saturated flick must accumulate more
            // "stick-seconds" with the hold enabled than without it.
            double Sum(double flickCarryMs)
            {
                double pos = 0, carry = 0, rate = 0;
                double window = flickCarryMs / 1000.0;
                double total = 0;
                // 3 ticks of a hard flick (saturating), then 40 idle ticks.
                for (int i = 0; i < 3; i++)
                {
                    MouseAimMath.AccumulateWithCarry(ref pos, ref carry, 2.0, 3.0);
                    if (flickCarryMs > 0) MouseAimMath.SetCarryRate(carry, window, ref rate);
                }
                for (int i = 0; i < 40; i++)
                {
                    pos *= Math.Exp(-0.008 / 0.06); // same decay as the pipeline
                    MouseAimMath.PayCarry(ref pos, ref carry, ref rate, 0.008);
                    total += pos * 0.008;
                }
                return total;
            }

            double withHold = Sum(130);
            double withoutHold = Sum(0);

            Assert.IsTrue(withHold > withoutHold,
                $"hold must add rotation ({withHold:F3} vs {withoutHold:F3})");
        }

        // ------------------------------------------------------------------
        // PayCarry: only the delivered amount may be deducted (bug fix)
        // ------------------------------------------------------------------

        [TestMethod]
        public void PayCarry_DeductsOnlyWhatWasDelivered()
        {
            // The stick is already at the edge, so nothing can be added: the carry must stay
            // untouched. Before the fix the requested amount was deducted anyway, throwing
            // away about a third of the overflow every tick.
            double pos = 1.0, carry = 2.0, rate = 0;
            MouseAimMath.SetCarryRate(carry, 0.13, ref rate);

            MouseAimMath.PayCarry(ref pos, ref carry, ref rate, 0.008);

            Assert.AreEqual(1.0, pos, 1e-9);
            Assert.AreEqual(2.0, carry, 1e-9,
                "nothing was delivered, so nothing may be deducted");
        }

        [TestMethod]
        public void PayCarry_DeductsExactlyTheDeliveredDelta()
        {
            double pos = 0.5, carry = 1.0, rate = 0;
            MouseAimMath.SetCarryRate(carry, 0.13, ref rate);

            double before = pos;
            MouseAimMath.PayCarry(ref pos, ref carry, ref rate, 0.008);
            double delivered = pos - before;

            Assert.IsTrue(delivered > 0, "the payout must move the stick");
            Assert.AreEqual(1.0 - delivered, carry, 1e-9,
                "carry must shrink by exactly what the stick received");
        }

        [TestMethod]
        public void PayCarry_TotalDeliveredMatchesTheStoredOverflow()
        {
            // Over a whole hold, the amount added to the stick must equal the carry that was
            // stored (minus the negligible remainder), not roughly two thirds of it.
            double pos = 1.0, carry = 1.5, rate = 0;
            MouseAimMath.SetCarryRate(carry, 0.13, ref rate);

            double delivered = 0;
            for (int i = 0; i < 200 && carry != 0; i++)
            {
                // Decay frees space every tick, like the real pipeline.
                pos *= Math.Exp(-0.008 / 0.06);
                double before = pos;
                MouseAimMath.PayCarry(ref pos, ref carry, ref rate, 0.008);
                delivered += pos - before;
            }

            Assert.AreEqual(1.5, delivered, 0.02,
                $"the whole overflow must reach the stick, got {delivered:F3}");
        }

        // ------------------------------------------------------------------
        // Shape: deadzone, rescale, anti-deadzone, curve
        // ------------------------------------------------------------------

        [TestMethod]
        public void Shape_DefaultsArePassThrough()
        {
            // deadzone 0, anti 0, curve 1 must reproduce the old linear behaviour exactly.
            foreach (double v in new[] { 0.0, 0.25, 0.5, 1.0, -0.25, -1.0 })
            {
                Assert.AreEqual(v, MouseAimMath.Shape(v, 0.0, 0.0, 1.0), 1e-9,
                    $"pass-through broken at {v}");
            }
        }

        [TestMethod]
        public void Shape_BelowDeadzoneIsZero()
        {
            Assert.AreEqual(0.0, MouseAimMath.Shape(0.08, 0.10, 0.0, 1.0), 1e-9);
            Assert.AreEqual(0.0, MouseAimMath.Shape(-0.08, 0.10, 0.0, 1.0), 1e-9);
            Assert.AreEqual(0.0, MouseAimMath.Shape(0.10, 0.10, 0.0, 1.0), 1e-9,
                "the threshold itself is still inside the deadzone");
        }

        [TestMethod]
        public void Shape_JustAboveDeadzoneStartsNearZero()
        {
            // Rescale: the jump from 0 to the threshold value is gone.
            double v = MouseAimMath.Shape(0.11, 0.10, 0.0, 1.0);
            Assert.IsTrue(v > 0 && v < 0.05,
                $"motion must start smoothly past the deadzone, got {v:F4}");
        }

        [TestMethod]
        public void Shape_FullDeflectionStaysFull()
        {
            Assert.AreEqual(1.0, MouseAimMath.Shape(1.0, 0.10, 0.0, 1.0), 1e-9);
            Assert.AreEqual(-1.0, MouseAimMath.Shape(-1.0, 0.10, 0.0, 1.0), 1e-9);
        }

        [TestMethod]
        public void Shape_AntiDeadzoneLiftsSmallOutput()
        {
            double v = MouseAimMath.Shape(0.11, 0.10, 0.15, 1.0);
            Assert.IsTrue(v >= 0.14,
                $"anti-deadzone must lift the output past the game deadzone, got {v:F4}");
        }

        [TestMethod]
        public void Shape_AntiDeadzoneOfZeroLiftsNothing()
        {
            double plain = MouseAimMath.Shape(0.5, 0.10, 0.0, 1.0);
            double lifted = MouseAimMath.Shape(0.5, 0.10, 0.10, 1.0);
            Assert.IsTrue(lifted > plain, "anti-deadzone must raise the mid-range output");
        }

        [TestMethod]
        public void Shape_CurveAboveOneReducesTheMiddle()
        {
            double linear = MouseAimMath.Shape(0.5, 0.0, 0.0, 1.0);
            double curved = MouseAimMath.Shape(0.5, 0.0, 0.0, 2.0);
            Assert.IsTrue(curved < linear,
                $"an exponent above 1 must slow the centre ({curved:F3} vs {linear:F3})");
            Assert.AreEqual(1.0, MouseAimMath.Shape(1.0, 0.0, 0.0, 2.0), 1e-9,
                "the edge must still reach full deflection");
        }

        [TestMethod]
        public void Shape_PreservesSignForEveryCurve()
        {
            foreach (double curve in new[] { 0.5, 1.0, 1.5, 2.5 })
            {
                Assert.IsTrue(MouseAimMath.Shape(0.6, 0.05, 0.05, curve) > 0);
                Assert.IsTrue(MouseAimMath.Shape(-0.6, 0.05, 0.05, curve) < 0);
            }
        }

        [TestMethod]
        public void Shape_IsMonotonic()
        {
            double previous = 0;
            for (double n = 0.0; n <= 1.0; n += 0.02)
            {
                double v = MouseAimMath.Shape(n, 0.10, 0.05, 1.3);
                Assert.IsTrue(v >= previous - 1e-9,
                    $"shape must never decrease (n={n:F2}, {v:F4} < {previous:F4})");
                previous = v;
            }
        }

        [TestMethod]
        public void Shape_ClampsOutOfRangeInput()
        {
            Assert.AreEqual(1.0, MouseAimMath.Shape(5.0, 0.10, 0.10, 1.0), 1e-9);
            Assert.AreEqual(-1.0, MouseAimMath.Shape(-5.0, 0.10, 0.10, 1.0), 1e-9);
        }

        [TestMethod]
        public void Shape_HandlesInvalidNumbers()
        {
            Assert.AreEqual(0.0, MouseAimMath.Shape(double.NaN, 0.1, 0.1, 1.0), 1e-9);
            Assert.AreEqual(0.0, MouseAimMath.Shape(double.PositiveInfinity, 0.1, 0.1, 1.0), 1e-9);
        }

        [TestMethod]
        public void Shape_AntiDeadzoneEqualToDeadzoneIsIdentity()
        {
            // Useful property to know when tuning: with anti == deadzone the rescale and the
            // lift cancel out exactly, so the output matches the unrescaled value.
            foreach (double v in new[] { 0.2, 0.5, 0.9, 1.0 })
            {
                Assert.AreEqual(v, MouseAimMath.Shape(v, 0.10, 0.10, 1.0), 1e-9,
                    $"anti == deadzone must be a pass-through at {v}");
            }
        }

        [TestMethod]
        public void Shape_RescaleAloneLowersMidRange()
        {
            // Enabling the deadzone rescale without an anti-deadzone makes the middle of the
            // range slightly less sensitive. Worth knowing before changing defaults.
            double plain = MouseAimMath.Shape(0.5, 0.0, 0.0, 1.0);
            double rescaled = MouseAimMath.Shape(0.5, 0.10, 0.0, 1.0);
            Assert.IsTrue(rescaled < plain,
                $"rescale alone reduces mid-range output ({rescaled:F3} vs {plain:F3})");
        }

        [TestMethod]
        public void PositionToAxis_WithOptionsAppliesShaping()
        {
            // anti above the deadzone is what actually lifts the output.
            var opts = new MouseAimOptions { StickDeadzone = 0.10, StickAntiDeadzone = 0.20 };
            short plain = MouseAimMath.PositionToAxis(0.5, 0.10);
            short shaped = MouseAimMath.PositionToAxis(0.5, opts);

            Assert.IsTrue(shaped > plain,
                $"the options overload must apply the anti-deadzone ({shaped} vs {plain})");
        }

        [TestMethod]
        public void VelocityToAxis_WithOptionsAppliesShaping()
        {
            var opts = new MouseAimOptions
            {
                StickDeadzone = 0.0,
                StickAntiDeadzone = 0.0,
                StickResponseCurve = 2.0,
            };

            short linear = MouseAimMath.VelocityToAxis(500, 1.0, 1000, 0.0);
            short curved = MouseAimMath.VelocityToAxis(500, 1.0, 1000, opts);

            Assert.IsTrue(curved < linear,
                $"curve 2.0 must reduce mid-range speed ({curved} vs {linear})");
        }
    }
}
