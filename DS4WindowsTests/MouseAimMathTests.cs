using DS4Windows;

namespace DS4WindowsTests
{
    [TestClass]
    public class MouseAimMathTests
    {
        private const double FullSpeed = 2500.0;
        private const double Sensitivity = 1.0;

        [TestMethod]
        public void VelocityToAxis_ZeroVelocityReturnsCenter()
        {
            Assert.AreEqual(0, MouseAimMath.VelocityToAxis(0, Sensitivity, FullSpeed));
        }

        [TestMethod]
        public void VelocityToAxis_FullSpeedSaturates()
        {
            Assert.AreEqual(MouseAimMath.MaxAxis, MouseAimMath.VelocityToAxis(FullSpeed, Sensitivity, FullSpeed));
            Assert.AreEqual(MouseAimMath.MinAxis, MouseAimMath.VelocityToAxis(-FullSpeed, Sensitivity, FullSpeed));
        }

        [TestMethod]
        public void VelocityToAxis_ClampsAboveFullSpeed()
        {
            Assert.AreEqual(MouseAimMath.MaxAxis, MouseAimMath.VelocityToAxis(FullSpeed * 10, Sensitivity, FullSpeed));
            Assert.AreEqual(MouseAimMath.MinAxis, MouseAimMath.VelocityToAxis(-FullSpeed * 10, Sensitivity, FullSpeed));
        }

        [TestMethod]
        public void VelocityToAxis_HalfSpeedMapsToHalfDeflection()
        {
            short value = MouseAimMath.VelocityToAxis(FullSpeed / 2, Sensitivity, FullSpeed);
            Assert.IsTrue(value >= 16383 && value <= 16384, $"Expected ~half deflection, got {value}");
        }

        [TestMethod]
        public void VelocityToAxis_SensitivityScalesSpeed()
        {
            // Double sensitivity doubles the effective speed (still clamped)
            Assert.AreEqual(
                MouseAimMath.VelocityToAxis(FullSpeed / 2, 2.0, FullSpeed),
                MouseAimMath.VelocityToAxis(FullSpeed, 1.0, FullSpeed));

            // Zero sensitivity always centers
            Assert.AreEqual(0, MouseAimMath.VelocityToAxis(FullSpeed, 0.0, FullSpeed));
        }

        [TestMethod]
        public void VelocityToAxis_BadInputReturnsCenter()
        {
            Assert.AreEqual(0, MouseAimMath.VelocityToAxis(double.NaN, Sensitivity, FullSpeed));
            Assert.AreEqual(0, MouseAimMath.VelocityToAxis(double.PositiveInfinity, Sensitivity, FullSpeed));
        }

        [TestMethod]
        public void AxisShortToByte_MapsRange()
        {
            Assert.AreEqual((byte)128, MouseAimMath.AxisShortToByte(0));
            Assert.AreEqual((byte)255, MouseAimMath.AxisShortToByte(MouseAimMath.MaxAxis));
            Assert.AreEqual((byte)0, MouseAimMath.AxisShortToByte(MouseAimMath.MinAxis));
            Assert.AreEqual((byte)191, MouseAimMath.AxisShortToByte(16383));
            Assert.AreEqual((byte)64, MouseAimMath.AxisShortToByte(-16384));
        }

        [TestMethod]
        public void PositionToAxis_CenterIsNeutral()
        {
            Assert.AreEqual(0, MouseAimMath.PositionToAxis(0));
        }

        [TestMethod]
        public void PositionToAxis_EdgeSaturates()
        {
            // Cursor at the screen edge (100% of half-screen offset) = full deflection
            Assert.AreEqual(MouseAimMath.MaxAxis, MouseAimMath.PositionToAxis(1.0));
            Assert.AreEqual(MouseAimMath.MinAxis, MouseAimMath.PositionToAxis(-1.0));
        }

        [TestMethod]
        public void PositionToAxis_ClampsBeyondEdge()
        {
            Assert.AreEqual(MouseAimMath.MaxAxis, MouseAimMath.PositionToAxis(3.5));
            Assert.AreEqual(MouseAimMath.MinAxis, MouseAimMath.PositionToAxis(-3.5));
        }

        [TestMethod]
        public void PositionToAxis_HalfOffsetMapsToHalfDeflection()
        {
            short positive = MouseAimMath.PositionToAxis(0.5);
            short negative = MouseAimMath.PositionToAxis(-0.5);
            Assert.IsTrue(positive >= 16383 && positive <= 16384, $"Expected ~half, got {positive}");
            Assert.IsTrue(negative >= -16384 && negative <= -16383, $"Expected ~half, got {negative}");
        }

        [TestMethod]
        public void PositionToAxis_BadInputReturnsCenter()
        {
            Assert.AreEqual(0, MouseAimMath.PositionToAxis(double.NaN));
            Assert.AreEqual(0, MouseAimMath.PositionToAxis(double.NegativeInfinity));
        }

        [TestMethod]
        public void AxisSmoother_ZeroDtReturnsCurrentValue()
        {
            AxisSmoother smoother = new AxisSmoother();
            smoother.Smooth(100, 0.008);
            double after = smoother.Smooth(0, 0);
            Assert.AreEqual(smoother.Value, after);
        }

        [TestMethod]
        public void AxisSmoother_NoSmoothingFollowsInstantly()
        {
            AxisSmoother smoother = new AxisSmoother();
            Assert.AreEqual(100.0, smoother.Smooth(100.0, 0.008, 0.0));
            Assert.AreEqual(-50.0, smoother.Smooth(-50.0, 0.008, 0.0));
        }

        [TestMethod]
        public void AxisSmoother_DampsAbruptChanges()
        {
            AxisSmoother light = new AxisSmoother();
            AxisSmoother heavy = new AxisSmoother();
            double lightStep = light.Smooth(1000, 0.008, 0.1);
            double heavyStep = heavy.Smooth(1000, 0.008, 0.9);

            Assert.IsTrue(lightStep > heavyStep, $"Light ({lightStep}) should move more than heavy ({heavyStep})");
        }

        [TestMethod]
        public void AxisSmoother_ConvergesToTargetAndDecaysBack()
        {
            AxisSmoother smoother = new AxisSmoother();
            for (int i = 0; i < 100; i++) smoother.Smooth(500, 0.008);
            Assert.AreEqual(500.0, smoother.Value, 5.0);

            // No more movement (mouse stopped) -> decays back toward center
            for (int i = 0; i < 300; i++) smoother.Smooth(0, 0.008);
            Assert.IsTrue(Math.Abs(smoother.Value) < 1, $"Expected decay to ~0, got {smoother.Value}");
        }

        [TestMethod]
        public void AxisSmoother_ResetClearsState()
        {
            AxisSmoother smoother = new AxisSmoother();
            smoother.Smooth(500, 0.008);
            smoother.Reset();
            Assert.AreEqual(0.0, smoother.Value);
        }

        [TestMethod]
        public void ApplyDeadzone_SnapsInsideDeadzoneToZero()
        {
            Assert.AreEqual(0.0, MouseAimMath.ApplyDeadzone(0.0, 0.10));
            Assert.AreEqual(0.0, MouseAimMath.ApplyDeadzone(0.099, 0.10));
            Assert.AreEqual(0.0, MouseAimMath.ApplyDeadzone(-0.10, 0.10));
            Assert.AreEqual(0.0, MouseAimMath.ApplyDeadzone(-0.05, 0.10));
        }

        [TestMethod]
        public void ApplyDeadzone_PassesThroughAboveDeadzone()
        {
            Assert.AreEqual(0.5, MouseAimMath.ApplyDeadzone(0.5, 0.10));
            Assert.AreEqual(-1.0, MouseAimMath.ApplyDeadzone(-1.0, 0.10));
            // Zero deadzone changes nothing; negative treated as zero
            Assert.AreEqual(0.001, MouseAimMath.ApplyDeadzone(0.001, 0.0));
            Assert.AreEqual(0.001, MouseAimMath.ApplyDeadzone(0.001, -5.0));
        }

        [TestMethod]
        public void VelocityToAxis_DeadzoneZerosSmallVelocities()
        {
            // 5% of full speed with a 10% deadzone -> center
            Assert.AreEqual(0, MouseAimMath.VelocityToAxis(FullSpeed * 0.05, Sensitivity, FullSpeed, 0.10));
            Assert.AreEqual(0, MouseAimMath.VelocityToAxis(-FullSpeed * 0.10, Sensitivity, FullSpeed, 0.10));
            // Above the deadzone -> normal scaling (unclipped passthrough)
            Assert.AreEqual(
                MouseAimMath.VelocityToAxis(FullSpeed / 2, Sensitivity, FullSpeed),
                MouseAimMath.VelocityToAxis(FullSpeed / 2, Sensitivity, FullSpeed, 0.10));
            // Full speed still saturates despite the deadzone
            Assert.AreEqual(MouseAimMath.MaxAxis, MouseAimMath.VelocityToAxis(FullSpeed, Sensitivity, FullSpeed, 0.10));
        }

        [TestMethod]
        public void PositionToAxis_DeadzoneZerosSmallOffsets()
        {
            Assert.AreEqual(0, MouseAimMath.PositionToAxis(0.08, 0.10));
            Assert.AreEqual(0, MouseAimMath.PositionToAxis(-0.10, 0.10));
            Assert.AreEqual(
                MouseAimMath.PositionToAxis(0.5),
                MouseAimMath.PositionToAxis(0.5, 0.10));
            Assert.AreEqual(MouseAimMath.MaxAxis, MouseAimMath.PositionToAxis(1.0, 0.10));
        }
    }
}
