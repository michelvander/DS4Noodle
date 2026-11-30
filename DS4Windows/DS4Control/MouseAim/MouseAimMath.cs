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

namespace DS4Windows
{
    // Pure (stateless) math used to translate raw mouse velocity into virtual
    // stick values. Kept free of Win32/IO so it can be unit tested.
    public static class MouseAimMath
    {
        public const short MinAxis = -32768;
        public const short MaxAxis = 32767;

        /// <summary>
        /// Map a mouse velocity (unscaled pixels/second) onto a stick axis in the
        /// XInput range (-32768..32767). Mapping is linear and clamped at +/-1 of
        /// fullSpeedPxPerSec so fast flicks saturate the stick (strong aim assist)
        /// while fine adjustments stay precise (weak aim assist), the same way a
        /// physical stick behaves.
        /// </summary>
        public static short VelocityToAxis(double velocityPxPerSec, double sensitivity, double fullSpeedPxPerSec)
        {
            if (double.IsNaN(velocityPxPerSec) || double.IsInfinity(velocityPxPerSec))
            {
                return 0;
            }

            if (fullSpeedPxPerSec <= 0) fullSpeedPxPerSec = 1;
            if (sensitivity < 0) sensitivity = 0;

            double normalized = Math.Clamp(velocityPxPerSec * sensitivity / fullSpeedPxPerSec, -1.0, 1.0);
            return AxisFromNormalized(ApplyDeadzone(normalized, 0.0));
        }

        /// <summary>
        /// Same as the overload without a deadzone, but values inside the deadzone
        /// (fraction of full deflection) are snapped to center before scaling.
        /// </summary>
        public static short VelocityToAxis(double velocityPxPerSec, double sensitivity, double fullSpeedPxPerSec, double deadzoneFraction)
        {
            if (double.IsNaN(velocityPxPerSec) || double.IsInfinity(velocityPxPerSec))
            {
                return 0;
            }

            if (fullSpeedPxPerSec <= 0) fullSpeedPxPerSec = 1;
            if (sensitivity < 0) sensitivity = 0;

            double normalized = Math.Clamp(velocityPxPerSec * sensitivity / fullSpeedPxPerSec, -1.0, 1.0);
            return AxisFromNormalized(ApplyDeadzone(normalized, deadzoneFraction));
        }

        /// <summary>
        /// Map an absolute position offset (fraction of the half-screen distance,
        /// -1..1) onto a stick axis in the XInput range (-32768..32767). Same
        /// asymmetric scaling as the velocity mapping.
        /// </summary>
        public static short PositionToAxis(double offsetFraction)
        {
            if (double.IsNaN(offsetFraction) || double.IsInfinity(offsetFraction))
            {
                return 0;
            }

            double normalized = Math.Clamp(offsetFraction, -1.0, 1.0);
            return AxisFromNormalized(normalized);
        }

        /// <summary>Position overload with an output deadzone (fraction of full deflection).</summary>
        public static short PositionToAxis(double offsetFraction, double deadzoneFraction)
        {
            if (double.IsNaN(offsetFraction) || double.IsInfinity(offsetFraction))
            {
                return 0;
            }

            double normalized = Math.Clamp(offsetFraction, -1.0, 1.0);
            return AxisFromNormalized(ApplyDeadzone(normalized, deadzoneFraction));
        }

        /// <summary>
        /// Position overload applying the full output shaping (deadzone, rescale,
        /// anti-deadzone and response curve). Used by the Raw and Position modes.
        /// </summary>
        public static short PositionToAxis(double offsetFraction, MouseAimOptions opts)
        {
            if (double.IsNaN(offsetFraction) || double.IsInfinity(offsetFraction))
            {
                return 0;
            }

            double normalized = Math.Clamp(offsetFraction, -1.0, 1.0);
            if (opts == null) return AxisFromNormalized(normalized);
            return AxisFromNormalized(Shape(normalized, opts.StickDeadzone,
                opts.StickAntiDeadzone, opts.StickResponseCurve));
        }

        /// <summary>Velocity overload applying the full output shaping.</summary>
        public static short VelocityToAxis(double velocityPxPerSec, double sensitivity,
            double fullSpeedPxPerSec, MouseAimOptions opts)
        {
            if (double.IsNaN(velocityPxPerSec) || double.IsInfinity(velocityPxPerSec))
            {
                return 0;
            }

            if (fullSpeedPxPerSec <= 0) fullSpeedPxPerSec = 1;
            if (sensitivity < 0) sensitivity = 0;

            double normalized = Math.Clamp(velocityPxPerSec * sensitivity / fullSpeedPxPerSec,
                -1.0, 1.0);
            if (opts == null) return AxisFromNormalized(normalized);
            return AxisFromNormalized(Shape(normalized, opts.StickDeadzone,
                opts.StickAntiDeadzone, opts.StickResponseCurve));
        }

        /// <summary>
        /// Snap any deflection inside the deadzone to center; above it the value
        /// is passed through unchanged (reWASD-style "Deflection Low" behavior: the
        /// game-side camera also ignores roughly this much, so there is no visible
        /// step when the stick crosses out). Negative fraction is treated as 0.
        /// </summary>
        public static double ApplyDeadzone(double normalized, double deadzoneFraction)
        {
            if (deadzoneFraction < 0) deadzoneFraction = 0;
            return Math.Abs(normalized) <= deadzoneFraction ? 0.0 : normalized;
        }

        /// <summary>
        /// Full output shaping, in the same order the established mouse-to-stick tools use
        /// (MatrixX, Keymasq, reWASD, Cronus):
        ///   1. deadzone      - ignore anything below the threshold;
        ///   2. rescale       - map [deadzone..1] back onto [0..1] so motion starts smoothly
        ///                      instead of jumping straight to the threshold value;
        ///   3. anti-deadzone - lift the output to a minimum, so small input still clears the
        ///                      GAME's own stick deadzone instead of being swallowed;
        ///   4. response curve - exponent on the magnitude: 1.0 linear, above 1 finer near
        ///                      the centre and faster at the edge.
        /// With deadzone 0, anti-deadzone 0 and curve 1.0 this is a pass-through, so the
        /// previous behaviour is preserved when the new options are left at their defaults.
        /// </summary>
        public static double Shape(double normalized, double deadzone, double antiDeadzone,
            double curve)
        {
            if (double.IsNaN(normalized) || double.IsInfinity(normalized)) return 0.0;

            double sign = Math.Sign(normalized);
            double mag = Math.Abs(normalized);
            if (mag > 1.0) mag = 1.0;

            if (deadzone < 0) deadzone = 0;
            if (deadzone > 0.99) deadzone = 0.99;
            if (antiDeadzone < 0) antiDeadzone = 0;
            if (antiDeadzone > 0.99) antiDeadzone = 0.99;
            if (curve <= 0) curve = 1.0;

            if (mag <= deadzone) return 0.0;

            // Rescale: the value just past the deadzone starts at 0, not at the threshold.
            double m = (mag - deadzone) / (1.0 - deadzone);

            // Anti-deadzone: the output starts at `antiDeadzone` so the game registers it.
            m = antiDeadzone + m * (1.0 - antiDeadzone);

            if (Math.Abs(curve - 1.0) > 1e-9)
            {
                m = Math.Pow(m, curve);
            }

            return sign * Math.Min(1.0, m);
        }

        // ---- Saturated-flick overflow (Raw mode) -------------------------------
        // A quick flick covers far more pixels than the stick can represent in the few
        // ticks it lasts: the old ±1 clamp threw the excess away, so a short flick
        // rotated much less than a slow drag of the same distance. The excess is kept
        // and paid back over a short window so rotation tracks distance.

        /// <summary>
        /// Add <paramref name="input"/> to <paramref name="pos"/>, storing anything past
        /// ±1 in <paramref name="carry"/> (capped at ±<paramref name="maxCarry"/>).
        /// Input against the stored overflow discards it, so a quick reversal is never
        /// slowed down by leftover momentum.
        /// </summary>
        public static void AccumulateWithCarry(ref double pos, ref double carry, double input,
            double maxCarry)
        {
            if (input != 0 && carry != 0 && Math.Sign(input) != Math.Sign(carry))
            {
                carry = 0;
            }

            pos += input;
            if (pos > 1.0)
            {
                carry += pos - 1.0;
                pos = 1.0;
            }
            else if (pos < -1.0)
            {
                carry += pos + 1.0;
                pos = -1.0;
            }

            carry = Math.Clamp(carry, -maxCarry, maxCarry);
        }

        /// <summary>
        /// Pay a slice of the stored overflow onto the stick. The payout rate is fixed when
        /// the overflow is created, so the hold lasts exactly about
        /// <paramref name="carryWindowSec"/> and no longer. The payout only extends time at
        /// the current deflection - it never invents a direction - so the visible effect is
        /// a slightly longer hold at full stick, not a slow creep.
        /// </summary>
        public static void PayCarry(ref double pos, ref double carry, ref double carryRate,
            double seconds)
        {
            if (carry == 0 || seconds <= 0) return;

            // Linear payout with a rate captured at creation. A proportional step
            // (carry * seconds / window) decays geometrically, so a large carry kept
            // paying for far longer than the window (a 2.0 carry needed ~870 ms).
            double step = Math.Min(Math.Abs(carry), Math.Abs(carryRate) * seconds);
            if (step <= 0) return;

            double signed = Math.Sign(carry) * step;
            double before = pos;
            pos = Math.Clamp(pos + signed, -1.0, 1.0);

            // Deduct only what actually landed. Clamping discards whatever did not fit in
            // the space freed by the decay, so subtracting the requested amount threw that
            // overflow away every tick (about a third of it per tick with DecaySeconds 0.06).
            carry -= pos - before;
            if (Math.Abs(carry) < 0.002)
            {
                carry = 0;
                carryRate = 0;
            }
        }

        /// <summary>
        /// Set (or refresh) the payout rate for the overflow currently stored. Call after
        /// <see cref="AccumulateWithCarry"/> so the hold is spread over
        /// <paramref name="carryWindowSec"/> from this moment.
        /// </summary>
        public static void SetCarryRate(double carry, double carryWindowSec, ref double carryRate)
        {
            if (carry == 0 || carryWindowSec <= 0)
            {
                carryRate = 0;
                return;
            }
            carryRate = Math.Sign(carry) * Math.Abs(carry) / carryWindowSec;
        }

        private static short AxisFromNormalized(double normalized)        {
            // Asymmetric like AxisScale: negative full range is 32768 wide.
            double max = normalized >= 0 ? MaxAxis : -(double)MinAxis;
            return (short)Math.Round(normalized * max);
        }

        /// <summary>
        /// Inverse of Xbox360OutDevice.AxisScale: convert an XInput-style axis value
        /// (-32768..32767) into the DS4-style byte stored on DS4State (0..255, center 128).
        /// </summary>
        public static byte AxisShortToByte(short value)        {
            const double recipPos = 127.0 / 32767.0;
            const double recipNeg = 128.0 / 32768.0;
            double recip = value >= 0 ? recipPos : recipNeg;

            int result = 128 + (int)Math.Round(value * recip);
            return (byte)Math.Clamp(result, 0, 255);
        }
    }

    /// <summary>
    /// Exponential moving average smoother that is independent of the tick rate,
    /// so the smoothing amount feels the same whether the output loop runs at
    /// 60 Hz or 1000 Hz.
    /// </summary>
    public sealed class AxisSmoother
    {
        // Reference frame time used to interpret the smoothing parameter
        private const double ReferenceSeconds = 0.008; // 125 Hz

        private double _value;

        public double Value => _value;

        public void Reset() => _value = 0;

        public double Smooth(double target, double dtSeconds)
        {
            return Smooth(target, dtSeconds, 0.5);
        }

        /// <summary>
        /// Move the smoothed value towards target. Smoothing is 0..0.95 where 0 means
        /// fully responsive (output follows target instantly) and values near 0.95
        /// strongly damp abrupt changes.
        /// </summary>
        public double Smooth(double target, double dtSeconds, double smoothing)
        {
            if (dtSeconds <= 0) return _value;

            if (smoothing < 0) smoothing = 0;
            else if (smoothing > 0.95) smoothing = 0.95;

            double responsiveness = 1.0 - smoothing; // fraction of the new value applied per reference frame
            double alpha = 1.0 - Math.Pow(1.0 - responsiveness, dtSeconds / ReferenceSeconds);
            _value += alpha * (target - _value);
            return _value;
        }
    }
}
