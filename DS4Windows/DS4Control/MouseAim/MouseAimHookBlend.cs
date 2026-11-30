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
    /// <summary>
    /// Decides when the WH_MOUSE_LL hook may act as the CLOCK of the MouseLike mode.
    ///
    /// Windows throttles Raw Input delivered to background windows (DS4Windows while a game
    /// is in front) to about 125 Hz: eight 1 ms reports arrive summed in one packet every
    /// 8 ms. The LL hook still sees every report (~1 kHz). Its pixel amounts are NOT trusted
    /// in a game (the game recentres the cursor, and fast moves were measured 10-15% off),
    /// so the hook only provides timing, speed and direction; the distance always comes
    /// from Raw Input.
    ///
    /// The hook takes over when it clearly runs faster than Raw Input, only while the mouse
    /// is quiet (so the speed source never changes mid-gesture), and only with Windows
    /// pointer speed 10 / no "Enhance pointer precision". If it stops delivering (Raw Input
    /// keeps bringing movement but the last hook move is older than StallSec) Raw Input
    /// times the movement again at once. The test is on time, not on message order: when
    /// the input thread is held up for a few ms, the queued hook moves are handled first and
    /// two raw packets may follow back to back although the hook is fine.
    /// Pure, no IO, not thread-safe (the caller locks).
    /// </summary>
    public sealed class MouseHookBlend
    {
        private readonly long windowTicks;
        private readonly long settleTicks;
        private readonly long stallTicks;

        // Rate window (both channels, while moving).
        private long winStart;
        private int winRaw, winHook;
        private bool desiredHook;

        private long lastActivity;   // 0 = quiet
        private long lastHookTs;     // last hook move of any size (0 = none yet)

        /// <summary>True while hook moves time the movement (distance still from Raw Input).</summary>
        public bool HookTiming { get; private set; }

        /// <summary>
        /// False when hook pixels cannot follow raw counts (Windows pointer speed not 10 or
        /// "Enhance pointer precision" on): Raw Input only.
        /// </summary>
        public bool Allowed { get; set; } = true;

        /// <summary>Times the hook stopped delivering and Raw Input took the timing back (diagnostics).</summary>
        public int Fallbacks { get; private set; }

        public const double WindowSec = 0.100;
        public const double SettleSec = 0.030;
        /// <summary>Hook moves per window needed before the hook may take over (~300/s).</summary>
        public const int MinHookPerWindow = 30;
        public const double OnRatio = 2.5, OffRatio = 1.5;
        /// <summary>Raw Input movement with no hook move for this long = the hook stopped delivering.</summary>
        public const double StallSec = 0.020;

        public MouseHookBlend(long stopwatchFrequency)
        {
            long freq = Math.Max(1, stopwatchFrequency);
            windowTicks = (long)(WindowSec * freq);
            settleTicks = (long)(SettleSec * freq);
            stallTicks = (long)(StallSec * freq);
        }

        /// <summary>Back to Raw Input timing (capture restart).</summary>
        public void Reset()
        {
            HookTiming = false;
            desiredHook = false;
            winStart = 0;
            winRaw = winHook = 0;
            lastActivity = 0;
            lastHookTs = 0;
        }

        /// <summary>
        /// Any WM_MOUSEMOVE seen by the LL hook (even one with a zero delta: it still proves
        /// the hook is alive). Returns true when the move must go to the hook timing stream.
        /// </summary>
        public bool OnHookMove(long ts, int dx, int dy)
        {
            winHook++;
            lastHookTs = ts;
            Evaluate(ts);
            if (dx == 0 && dy == 0) return false;
            lastActivity = ts;
            return HookTiming;
        }

        /// <summary>A relative Raw Input packet with movement (always the distance).</summary>
        public void OnRawMove(long ts, int dx, int dy)
        {
            winRaw++;
            Evaluate(ts);
            if (dx == 0 && dy == 0) return;
            lastActivity = ts;
            if (!HookTiming) return;

            if (lastHookTs == 0 || ts - lastHookTs > stallTicks)
            {
                // The hook stopped delivering (removed by Windows, another hook in the way...).
                HookTiming = false;
                desiredHook = false;
                winStart = 0;
                winRaw = winHook = 0;
                Fallbacks++;
            }
        }

        /// <summary>Called every output tick: applies a pending clock change once the mouse is quiet.</summary>
        public void Tick(long now)
        {
            if (lastActivity != 0 && now - lastActivity < settleTicks) return;
            lastActivity = 0;
            bool want = desiredHook && Allowed;
            if (want != HookTiming)
            {
                HookTiming = want;
            }
        }

        private void Evaluate(long ts)
        {
            if (winStart == 0)
            {
                winStart = ts;
                return;
            }
            if (ts - winStart < windowTicks) return;

            // Too few hook moves (slow hand, or no hook at all): no decision this window.
            if (winHook >= MinHookPerWindow)
            {
                if (winHook >= OnRatio * winRaw) desiredHook = true;
                else if (winHook < OffRatio * winRaw) desiredHook = false;
            }
            if (!Allowed) desiredHook = false;
            winStart = ts;
            winRaw = winHook = 0;
        }
    }
}
