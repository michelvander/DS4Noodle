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
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Sensorit.Base;

namespace DS4Windows
{
    /// <summary>
    /// Mouse-aim feature (phases 1-3): captures the physical mouse and injects
    /// it as virtual Xbox 360 input, so XInput games that apply aim assist to
    /// controller input (e.g. Call of Duty) treat the mouse like a controller.
    /// Two mapping modes:
    ///   Velocity - stick deflection proportional to mouse speed (px/s); a still
    ///              mouse eases back to center, fast flicks saturate the stick.
    ///   Position - stick deflection follows absolute cursor position relative to
    ///              screen center (One Euro filtered).
    /// Physical mouse buttons can be bound to Xbox buttons (default: LMB=RT fire,
    /// RMB=RB aim down sight, MMB=LB).
    /// A fallback timer re-sends the X360 report at ~120 Hz so the game always
    /// sees fresh mouse data between controller reports.
    /// Options come from the active profile (via OptionsProvider); when no
    /// provider is attached they fall back to the legacy standalone JSON.
    /// </summary>
    public sealed class MouseAim : IDisposable
    {
        public static MouseAim Instance { get; } = new MouseAim();

        private const double MinTickSeconds = 0.001;
        // Clamp very long gaps (suspend, stalls) so accumulated deltas cannot
        // produce absurd velocity spikes
        private const double MaxTickSeconds = 0.033;
        // Nominal rate used when no real dt is available (first tick after enable)
        private const double NominalRateHz = 125.0;
        // Minimum spacing between packet-triggered refreshes of the output loop (ms).
        private const double MinPacketGapMs = 1.0;
        // How often the options signature (string) is rebuilt to detect UI edits.
        private const double SignatureCheckSec = 0.10;

        private readonly MouseAimInput input = new MouseAimInput();
        private readonly AxisSmoother smoothX = new AxisSmoother();
        private readonly AxisSmoother smoothY = new AxisSmoother();
        private OneEuroFilter euroX;
        private OneEuroFilter euroY;
        private DateTime lastTickUtc = DateTime.MinValue;   // logging only
        private double lastTickT;                            // monotonic seconds of the last ApplyToState (0 = none)
        private double lastSigCheckT;
        private MouseAimOptions lastSigOpts;

        // ---- single output loop (replaces the 8 ms System.Timers.Timer) ----
        private Thread outputThread;
        private volatile bool outputRun;
        private int outputGen;

        /// <summary>
        /// True while the dedicated output loop drives the virtual pad. ControlService then
        /// leaves report submission to the loop (one sender, no dt race).
        /// </summary>
        public bool OutputLoopActive => outputRun;

        // ---- last axis values handed to the pad (16-bit path) ----
        private short lastAx, lastAy;
        private bool lastAxisLeft;

        /// <summary>
        /// Full-resolution stick values produced by the last ApplyToState (XInput range,
        /// y positive = down as in DS4State). Used by ControlService to bypass the 8-bit
        /// DS4State byte path.
        /// </summary>
        public (short x, short y, bool left) LastAxis
        {
            get { lock (applyLock) return (lastAx, lastAy, lastAxisLeft); }
        }

        // ---- MouseLike mode state (guarded by applyLock) ----
        private readonly MouseAimInput.MouseEvt[] evtBuf = new MouseAimInput.MouseEvt[4096];
        private readonly MouseLikeAxisState mlX = new MouseLikeAxisState();
        private readonly MouseLikeAxisState mlY = new MouseLikeAxisState();
        // Packet timing (poll interval, expected next packet, stop timeout, run-ahead margin).
        // Raw Input = distance; while Windows throttles Raw Input (game in front) the LL hook
        // supplies speed, direction and stop timing (see MouseHookBlend / MouseLikeTimingMixer).
        private readonly MouseLikeTimingMixer mlMix = new MouseLikeTimingMixer();
        private readonly MouseAimInput.MouseEvt[] hookBuf = new MouseAimInput.MouseEvt[4096];
        private double mlExpectedIv = 0.004;    // last expected packet interval (debug log only)
        private GameCurve curveHip, curveAds;
        private string curveHipSrc, curveAdsSrc;
        private double curveDzSrc = double.NaN, curveFallbackSrc = double.NaN;
        private double dbgOwedX, dbgOwedY, dbgFfX, dbgFfY;
        private readonly MouseLikeStats mlStats = new MouseLikeStats();

        /// <summary>MouseLike diagnostics for the Mouse Aim Lab (thread-safe copy).</summary>
        public MouseLikeStatsSnapshot GetMouseLikeStats()
        {
            lock (applyLock) return mlStats.Snapshot();
        }

        public void ResetMouseLikeStats()
        {
            lock (applyLock)
            {
                mlStats.Reset();
                mlX.NoiseReversalsIgnored = mlY.NoiseReversalsIgnored = 0;
                mlX.ReversalDrops = mlY.ReversalDrops = 0;
            }
        }

        // ---- game calibration (Mouse Aim Lab) ----
        private MouseAimCalibration activeCalibration;

        /// <summary>Raised (input thread) after a calibration mark key press was applied.</summary>
        public event Action CalibrationMarked;
        private bool started;
        private bool captureActive;
        private string lastSignature;

        // ---- Mouse aim debug log (see PLANO-MOUSEAIM-DEBUGLOG.md) ----
        // Dedicated NLog logger writing to Logs/mouseaim_debug.txt. Guarded by
        // Options.DebugLogging; when false nothing below formats any string.
        private static readonly NLog.Logger _dbg = NLog.LogManager.GetLogger("MouseAimDebug");
        private const double DbgLineIntervalSec = 0.5;   // throttle for continuous lines
        private const double DbgAnomalyWindowSec = 5.0;  // ANOM detection window
        private long dbgTick;
        private DateTime lastCapLogUtc = DateTime.MinValue;   // CAP (Q1)
        private DateTime lastDs4LogUtc = DateTime.MinValue;  // DS4 (Q2)
        private DateTime lastConvLogUtc = DateTime.MinValue; // CONV (Q3)
        private DateTime lastX360LogUtc = DateTime.MinValue; // X360 sent (Q4)
        private DateTime lastAnomCheckUtc = DateTime.MinValue;
        private DateTime lastRawActivityUtc = DateTime.MinValue;
        private byte lastLoggedButtons;
        private bool hasLastLoggedButtons;
        // Scratch values captured per tick for the throttled CONV line
        private double dbgVx, dbgVy, dbgSmx, dbgSmy;
        private int dbgJitX, dbgJitY;            // raw (pre-gate) delta, for Raw-mode log comparison
        private int dbgCx, dbgCy, dbgSw, dbgSh;
        private double dbgFx, dbgFy;

        // Velocity time base: MONOTONIC seconds (Environment.TickCount64) of the last
        // tick that carried mouse movement. Wall-clock can go backwards after a Windows
        // time sync, which would feed negative/zero times into exp(-t/tau) and make the
        // "stopped" velocity jump back to full magnitude - the "pulled back" wobble seen
        // after every gesture. Velocity is computed between movement ticks (immune to the
        // dual-call-site dt race), low-passed, and exponentially decayed to zero.
        private double lastMoveT = 0.0;            // 0 = none yet (monotonic seconds)
        private double velX, velY;
        private bool hasVelBase;

        /// <summary>
        /// Monotonic high-resolution seconds (Stopwatch/QPC). Never goes backwards. This used
        /// to be Environment.TickCount64 (~15.6 ms granularity): at a 4-8 ms tick rate the
        /// measured interval came out as either 0 or ~15.6 ms, which stepped the Raw-mode
        /// decay and made the jitter gate's speed estimate up to 4x wrong.
        /// </summary>
        private static double MonotonicNowSec() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        // High-resolution clock for lab sampling only. MonotonicNowSec has ~15.6 ms
        // granularity, so several pipeline ticks share a timestamp and time-based metrics
        // (lag, decay) get quantized. Not used for any control decision.
        private readonly System.Diagnostics.Stopwatch labClock =
            System.Diagnostics.Stopwatch.StartNew();

        private double LabNowSec() => labClock.Elapsed.TotalSeconds;

        // ApplyToState serialization lock (controller-report path + fallback timer).
        private readonly object applyLock = new object();

        // ---- Raw 1:1 mode state (position-style accumulation with exponential decay) ----
        // Guarded by applyLock (ApplyToState holds it).
        private double rawX, rawY;                 // current deflection in "full stick" units (-1..1)
        private double lastRawTickT = 0.0;         // monotonic seconds of last Raw-mode tick (0 = none)
        private double rawJitX, rawJitY;           // residual-jitter bucket (decaying) for the speed gate
        private double rawCarryX, rawCarryY;       // saturated flick overflow, in full-stick units
        private double rawCarryRateX, rawCarryRateY; // payout rate (full-stick units per second)

        // Overflow left over after a flick used to be discarded by the ±1 clamp, so a short
        // fast flick (a few ticks at full stick) rotated far less than a slow drag of the
        // same distance. The overflow is now held and paid back over FlickCarryMs.
        // Reversing direction drops it immediately so a turn is never fought.

        /// <summary>Standalone-mode options from the legacy JSON file.</summary>
        private readonly MouseAimOptions localOptions = MouseAimOptions.Load();

        private MouseAim()
        {
            input.MarkPressed += OnCalibrationMark;
        }

        /// <summary>
        /// Supplies the options currently owned by the active profile. ControlService
        /// wires this up at startup; until then (or for tests) the legacy JSON is used.
        /// The returned object is live: profile loads replace the instance, and UI
        /// edits mutate it in place.
        /// </summary>
        public Func<MouseAimOptions> OptionsProvider { get; set; }

        public MouseAimOptions Options => OptionsProvider?.Invoke() ?? localOptions;

        /// <summary>
        /// Cheap flag used on the hot path to short-circuit any debug string building.
        /// Reads a plain bool off the current options; no allocation.
        /// </summary>
        public bool DbgEnabled => Options?.DebugLogging == true;

        public bool IsEnabled => captureActive;

        /// <summary>Captura ao vivo do mouse (inclui o toggle do Pause/Break). Usado pelo indicador da UI.</summary>
        public bool CaptureLive => input.IsCapturing;

        /// <summary>
        /// Raised whenever capture turns on/off or the whole subsystem stops.
        /// May fire on the fallback-timer thread; marshal to the UI if needed.
        /// </summary>
        public event Action StateChanged;

        /// <summary>
        /// Invoked by the fallback timer (~120 Hz) while enabled. ControlService
        /// hooks it to re-apply mouse state and resend the X360 report on ticks
        /// where the physical controller produced nothing new.
        /// </summary>
        public Action TickCallback { get; set; }

        /// <summary>Currently pressed physical mouse buttons (see MouseAimInput.ButtonLeft...)</summary>
        public byte MouseButtons => input.Buttons;

        /// <summary>
        /// Optional per-tick tap for the Mouse Aim Lab. Called under applyLock with the
        /// accepted mouse delta, the resulting deflection and the axis actually sent.
        /// Null unless the lab is open, so the hot path costs one null check.
        /// </summary>
        public Action<LabSample> SampleCallback { get; set; }

        private void EmitSample(double t, double dx, double dy, double deflX, double deflY, short ax, short ay)
        {
            Action<LabSample> cb = SampleCallback;
            if (cb == null) return;
            try
            {
                cb(new LabSample { T = t, Dx = dx, Dy = dy, DeflX = deflX, DeflY = deflY, Ax = ax, Ay = ay });
            }
            catch
            {
                // A lab callback must never break the aim pipeline.
            }
        }

        /// <summary>Consume accumulated physical wheel ticks.</summary>
        public int TakeWheelTicks() => input.TakeWheel();

        public void Start()
        {
            lock (this)
            {
                if (started)
                {
                    SyncWithOptions();
                    return;
                }
                started = true;
                input.Start();
                DbgLogEvent("started", Options);
                SyncWithOptions(true);
            }
        }

        public void Stop()
        {
            lock (this)
            {
                if (!started) return;
                started = false;
                DbgLogEvent("stopped", Options);
                StopOutputLoop();
                input.SetCapture(false);
                input.Stop();
                ResetTickState();
                RaiseStateChanged();
            }
        }

        /// <summary>
        /// Master switch. Writes into the options object that owns it
        /// (profile-backed when OptionsProvider is set, otherwise the legacy JSON).
        /// </summary>
        public void SetEnabled(bool enabled)
        {
            var opts = Options ?? new MouseAimOptions();
            opts.Enabled = enabled;
            if (OptionsProvider == null)
            {
                opts.Save();
            }
            lock (this)
            {
                if (started)
                {
                    SyncWithOptions();
                }
                else
                {
                    captureActive = enabled;
                }
                RaiseStateChanged();
            }
        }

        /// <summary>Re-read the options source and reset all filter state.</summary>
        public void ReloadOptions()
        {
            lock (this)
            {
                if (OptionsProvider == null)
                {
                    localOptions.CopyFrom(MouseAimOptions.Load());
                }
                if (started)
                {
                    SyncWithOptions(true);
                }
            }
        }

        /// <summary>Call with the lock held.</summary>
        private void SyncWithOptions(bool force = false)
        {
            var opts = Options;
            if (opts == null) return;
            input.HookDiagnostics = opts.DebugLogging;   // hook/raw rate counters for the CAP log only

            // Rebuilding the signature string allocates; the output loop calls this every
            // tick, so only check for in-place UI edits every SignatureCheckSec (a profile
            // swap - new options instance - is still detected immediately).
            double tSig = MonotonicNowSec();
            if (force || !ReferenceEquals(opts, lastSigOpts) || tSig - lastSigCheckT >= SignatureCheckSec)
            {
                lastSigCheckT = tSig;
                lastSigOpts = opts;
                string sig = Signature(opts);
                if (force || sig != lastSignature)
                {
                    lastSignature = sig;
                    ResetTickState();
                    DbgResetButtonLog();
                    DbgLogEvent("sig", opts);
                }
            }

            if (opts.Enabled == captureActive) return;
            bool turningOn = !captureActive && opts.Enabled;
            captureActive = opts.Enabled;
            input.SetCapture(captureActive);
            // Registration actually happens on the window thread via PostAction, so poll
            // briefly for the outcome; if it failed, report it immediately (Q1 diagnostics).
            if (turningOn)
            {
                for (int i = 0; i < 50 && input.RegisterStatus == 0; i++)
                {
                    Thread.Sleep(20);
                }
                if (input.RegisterStatus == -1)
                {
                    DbgLogEvent($"captureRegisterFailed err={input.RegisterErr} wnd={(input.WindowValid ? 1 : 0)} thr={(input.ThreadAlive ? 1 : 0)}", opts);
                }
            }
            if (turningOn) DbgResetButtonLog();
            if (captureActive)
            {
                StartOutputLoop();
                DbgLogEvent("enabled=true", opts);
                DbgLogEvent($"winmouse accel={input.WindowsAccel} speed={input.WindowsPointerSpeed}", opts);
            }
            else
            {
                StopOutputLoop();
                DbgLogEvent("enabled=false", opts);
            }
            RaiseStateChanged();
        }

        // Reference identity + every field that affects output: catches both
        // profile swaps (new instance) and in-place UI edits (same instance).
        private static string Signature(MouseAimOptions o)
        {
            return $"{o.GetHashCode()}|{(int)o.Mode}|{(int)o.TargetStick}|{(int)o.SmoothingType}" +
                   $"|{o.Sensitivity:R}|{o.FullSpeedPxPerSec:R}|{o.Smoothing:R}" +
                   $"|{o.PxsPerFullStick:R}|{o.DecaySeconds:R}|{o.JitterPx:R}" +
                   $"|{o.FlickCarryMs:R}|{o.OutputRateHz}|{o.DegPerCount:R}|{o.YRatio:R}|{o.FlickHoldMaxMs:R}" +
                   $"|{o.MouseLikeMinCutoff:R}|{o.MouseLikeBeta:R}|{o.GameDeadzone:R}|{o.GameCurve}|{o.GameCurveAds}" +
                   $"|{o.FallbackMaxTurnDegPerSec:R}|{o.AdsMouseButton}|{o.AdsSensitivity:R}" +
                   $"|{o.StickDeadzone:R}" +
                   $"|{o.StickAntiDeadzone:R}|{o.StickResponseCurve:R}" +
                   $"|{o.OneEuroMinCutoff:R}|{o.OneEuroBeta:R}" +
                   $"|{o.InvertX}|{o.InvertY}|{o.BindButtons}" +
                   $"|{o.LmbButton}|{o.RmbButton}|{o.MmbButton}";
        }

        private void RaiseStateChanged()
        {
            try
            {
                StateChanged?.Invoke();
            }
            catch
            {
                // UI subscriber problems must never take down the aim loop
            }
        }

        // -------------------------------------------------------------------
        // Mouse aim debug logging (see PLANO-MOUSEAIM-DEBUGLOG.md). All methods
        // short-circuit before formatting any string when DbgEnabled == false.
        // Continuous lines are throttled to at most 1 per 500 ms per category;
        // EVT/ANOM/BTN lines are immediate (BTN only when it changes).
        // -------------------------------------------------------------------

        /// <summary>Q1 — throttle CAP line every 500 ms while enabled.</summary>
        private void DbgLogCapture(int rawEvents, int dx, int dy, int llEv)
        {
            if (!DbgEnabled || !captureActive) return;
            DateTime now = DateTime.UtcNow;
            if ((now - lastCapLogUtc).TotalSeconds < DbgLineIntervalSec) return;
            lastCapLogUtc = now;
            long tick = Interlocked.Increment(ref dbgTick);
            double dtMs = lastTickUtc != DateTime.MinValue ? (now - lastTickUtc).TotalMilliseconds : 0.0;
            byte btns = input.Buttons;
            int reg = input.RegisterStatus;
            long regAgeMs = Environment.TickCount64 - input.LastRegisterTick;
            var (rawRel, rawAbs) = input.TakeRawRelAbs();
            int wmIn = input.TakeWmInputEvents();
            int rawMouse = input.TakeRawMouseEvents();
            var (hookMv, hookPx, rawCnt) = input.TakeHookDiagnostics();
            int hookFallbacks = input.HookFallbacks;
            string src = input.HookTiming ? "hook" : "raw";
            _dbg.Info("[MA] CAP enabled=1 tick={0} dt={1:F1}ms rawEv={2} llEv={3} dxa={4} dya={5} buttons=0x{6:X} reg={7} err={8} mode={9} wnd={10} thr={11} regAge={12}ms vel={13:F0}/{14:F0} wmIn={15} rawMouse={16} rawRel={17} rawAbs={18} hookMv={19} hookPx={20} rawCnt={21} src={22} hookFallbacks={23}",
                tick, dtMs, rawEvents, llEv, dx, dy, btns, reg, input.RegisterErr, input.ActiveMode,
                (input.WindowValid ? 1 : 0), (input.ThreadAlive ? 1 : 0), regAgeMs, dbgVx, dbgVy,
                wmIn, rawMouse, rawRel, rawAbs, hookMv, hookPx, rawCnt, src, hookFallbacks);
        }

        /// <summary>Q2 — throttle DS4 line every 500 ms (called from ControlService).</summary>
        public void DbgLogDs4Report(int slot, byte rx, byte ry, byte lx, byte ly)
        {
            if (!DbgEnabled || !captureActive) return;
            DateTime now = DateTime.UtcNow;
            if ((now - lastDs4LogUtc).TotalSeconds < DbgLineIntervalSec) return;
            lastDs4LogUtc = now;
            _dbg.Info("[MA] DS4 slot={0} rx={1} ry={2} lx={3} ly={4}", slot, rx, ry, lx, ly);
        }

        /// <summary>Q4 — throttle X360 sent line every 500 ms (called from ControlService).</summary>
        public void DbgLogX360Sent(int slot, string src, byte rx, byte ry)
        {
            if (!DbgEnabled || !captureActive) return;
            DateTime now = DateTime.UtcNow;
            if ((now - lastX360LogUtc).TotalSeconds < DbgLineIntervalSec) return;
            lastX360LogUtc = now;
            _dbg.Info("[MA] X360 sent slot={0} src={1} rx={2} ry={3}", slot, src, rx, ry);
        }

        /// <summary>Q3 — throttle CONV line every 500 ms with final ax/ay (or scratch for Velocity).</summary>
        private void DbgLogConversion(int mode, int stickTarget, int ax, int ay, byte bx, byte by, bool hasBytes)
        {
            if (!DbgEnabled || !captureActive) return;
            DateTime now = DateTime.UtcNow;
            if ((now - lastConvLogUtc).TotalSeconds < DbgLineIntervalSec) return;
            lastConvLogUtc = now;

            var opts = Options;
            if (opts == null) return;
            string stickName = stickTarget == (int)MouseAimStickTarget.Right ? "R" : "L";

            if (mode == (int)MouseAimMode.Position)
            {
                _dbg.Info(
                    "[MA] CONV mode=Pos stick={0} cur=({1},{2}) scr=({3},{4}) f={5:F2}/{6:F2} ax={7} ay={8}{9}",
                    stickName, dbgCx, dbgCy, dbgSw, dbgSh,
                    dbgFx, dbgFy,
                    ax, ay,
                    hasBytes ? $" bytes=RX{bx}/RY{by}" : "");
            }
            else if (mode == (int)MouseAimMode.MouseLike)
            {
                _dbg.Info(
                    "[MA] CONV mode=ML stick={0} cnt={1}/{2} s={3:F4}/{4:F4} owed={5:F2}/{6:F2}deg ff={7:F0}/{8:F0}deg/s pktInt={9:F2}ms ax={10} ay={11}{12}",
                    stickName, dbgVx, dbgVy, dbgSmx, dbgSmy, dbgOwedX, dbgOwedY, dbgFfX, dbgFfY,
                    mlExpectedIv * 1000.0, ax, ay,
                    hasBytes ? $" bytes=RX{bx}/RY{by}" : "");
            }
            else if (mode == (int)MouseAimMode.Raw)
            {
                _dbg.Info(
                    "[MA] CONV mode=Raw stick={0} dxa={1}(raw{2}) dya={3}(raw{4}) defl={5:F3}/{6:F3} ax={7} ay={8}{9}",
                    stickName, dbgVx, dbgJitX, dbgVy, dbgJitY, dbgSmx, dbgSmy,
                    ax, ay,
                    hasBytes ? $" bytes=RX{bx}/RY{by}" : "");
            }
            else
            {
                _dbg.Info(
                    "[MA] CONV mode=Vel stick={0} v={1:F1}/{2:F1} px/s sm={3:F1}/{4:F1} ax={5} ay={6}{7}",
                    stickName, dbgVx, dbgVy, dbgSmx, dbgSmy,
                    ax, ay,
                    hasBytes ? $" bytes=RX{bx}/RY{by}" : "");
            }
        }

        /// <summary>BTN — immediate line when the physical button mask changes.</summary>
        private void DbgLogButtonsIfChanged(byte b, MouseAimOptions opts, DS4State state)
        {
            if (!DbgEnabled || !captureActive) return;
            if (hasLastLoggedButtons && b == lastLoggedButtons) return;
            lastLoggedButtons = b;
            hasLastLoggedButtons = true;
            int lmb = (b & MouseAimInput.ButtonLeft)   != 0 ? 1 : 0;
            int rmb = (b & MouseAimInput.ButtonRight)  != 0 ? 1 : 0;
            int mmb = (b & MouseAimInput.ButtonMiddle) != 0 ? 1 : 0;
            int rt = state.R2 > 0 ? 1 : 0;
            int rb = state.R1 ? 1 : 0;
            int lb = state.L1 ? 1 : 0;
            _dbg.Info("[MA] BTN lmb={0} rmb={1} mmb={2} -> RT={3} RB={4} LB={5}",
                lmb, rmb, mmb, rt, rb, lb);
        }

        /// <summary>EVT — one-line summary on enable/disable or signature change.</summary>
        private void DbgLogEvent(string kind, MouseAimOptions opts)
        {
            if (!DbgEnabled || opts == null) return;
            string bind = opts.BindButtons ? "Yes" : "No";
            _dbg.Info("[MA] EVT {0} opts(mode={1} sens={2:R} full={3:R} smooth={4:R} euro={5} bind={6})",
                kind,
                opts.Mode, opts.Sensitivity, opts.FullSpeedPxPerSec, opts.Smoothing,
                opts.SmoothingType == MouseAimSmoothing.OneEuro ? "Yes" : "No",
                bind);
        }

        /// <summary>ANOM — called once per 5 s check; warns if no raw movement in window while enabled.</summary>
        private void DbgCheckAnomaly(DateTime nowUtc, bool hadRawThisTick)
        {
            if (!DbgEnabled || !captureActive) return;
            if (hadRawThisTick) lastRawActivityUtc = nowUtc;
            if (lastRawActivityUtc == DateTime.MinValue) lastRawActivityUtc = nowUtc;
            if ((nowUtc - lastAnomCheckUtc).TotalSeconds >= DbgAnomalyWindowSec)
            {
                lastAnomCheckUtc = nowUtc;
                if (nowUtc - lastRawActivityUtc >= TimeSpan.FromSeconds(DbgAnomalyWindowSec))
                {
                    _dbg.Info("[MA] ANOM 0 raw events in 5s (cursor frozen? capture lost?)");
                    lastRawActivityUtc = nowUtc; // avoid re-firing every 5s without activity
                }
            }
        }

        private void DbgResetButtonLog()
        {
            hasLastLoggedButtons = false;
            lastLoggedButtons = 0;
            lastRawActivityUtc = DateTime.MinValue;
            lastAnomCheckUtc = DateTime.MinValue;
            lastCapLogUtc = DateTime.MinValue;
            lastConvLogUtc = DateTime.MinValue;
            lastDs4LogUtc = DateTime.MinValue;
            lastX360LogUtc = DateTime.MinValue;
            // Drain any raw-move packets that piled up while the feature was off,
            // so the first CAP line after re-enabling reflects live activity only.
            input.TakeRawEvents();
            input.TakeLlEvents();
        }

        private void StartOutputLoop()
        {
            if (outputRun) return;
            outputRun = true;
            int gen = Interlocked.Increment(ref outputGen);
            var t = new Thread(() => OutputLoop(gen))
            {
                IsBackground = true,
                Name = "DS4W MouseAim Output",
                Priority = ThreadPriority.AboveNormal,
            };
            outputThread = t;
            t.Start();
        }

        private void StopOutputLoop()
        {
            // Never join here: callers hold lock(this), which the loop also takes. The
            // generation bump makes the old thread exit on its next wake (<= one period).
            outputRun = false;
            Interlocked.Increment(ref outputGen);
            outputThread = null;
        }

        /// <summary>
        /// Single sender for the virtual pad while mouse aim is on. Wakes on a high-resolution
        /// waitable timer (OutputRateHz) and immediately when a mouse packet arrives (at most
        /// one refresh per MinPacketGapMs), then runs TickCallback (ApplyToState + submit).
        /// kernel32 only (no winmm timeBeginPeriod).
        /// </summary>
        private void OutputLoop(int gen)
        {
            IntPtr timer = IntPtr.Zero;
            TimerWaitHandle timerHandle = null;
            try
            {
                timer = NativeTimer.CreateWaitableTimerExW(IntPtr.Zero, null,
                    NativeTimer.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, NativeTimer.TIMER_ALL_ACCESS);
                if (timer != IntPtr.Zero)
                {
                    timerHandle = new TimerWaitHandle(timer);
                }
            }
            catch
            {
                timerHandle = null;
            }
            DbgLogEvent(timerHandle != null ? "outputLoop start (high-res timer)" : "outputLoop start (FALLBACK coarse waits)", Options);

            WaitHandle packet = input.PacketSignal;
            WaitHandle[] both = timerHandle != null ? new WaitHandle[] { timerHandle, packet } : null;
            double ticksPerMs = Stopwatch.Frequency / 1000.0;
            long lastSend = 0;

            try
            {
                while (outputRun && gen == Volatile.Read(ref outputGen))
                {
                    try
                    {
                        MouseAimOptions o = Options;
                        int hz = Math.Clamp(o?.OutputRateHz ?? 500, 60, 1000);
                        double periodMs = 1000.0 / hz;

                        if (timerHandle != null)
                        {
                            Arm(timer, periodMs);
                            int idx = WaitHandle.WaitAny(both, 100);
                            if (idx == 1)
                            {
                                double since = (Stopwatch.GetTimestamp() - lastSend) / ticksPerMs;
                                if (since < MinPacketGapMs)
                                {
                                    Arm(timer, MinPacketGapMs - since);
                                    timerHandle.WaitOne(10);
                                }
                            }
                        }
                        else
                        {
                            packet.WaitOne(Math.Max(1, (int)Math.Round(periodMs)));
                        }

                        if (!outputRun || gen != Volatile.Read(ref outputGen)) break;

                        lock (this)
                        {
                            if (started)
                            {
                                SyncWithOptions();
                            }
                        }
                        TickCallback?.Invoke();
                        lastSend = Stopwatch.GetTimestamp();
                    }
                    catch
                    {
                        // Never let a transient failure kill the output loop
                        Thread.Sleep(1);
                    }
                }
            }
            finally
            {
                try { timerHandle?.Dispose(); } catch { }
            }
        }

        private static void Arm(IntPtr timer, double ms)
        {
            long due = -(long)Math.Max(1000.0, ms * 10000.0); // relative, 100 ns units (>= 0.1 ms)
            NativeTimer.SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
        }

        private sealed class TimerWaitHandle : WaitHandle
        {
            public TimerWaitHandle(IntPtr handle)
            {
                SafeWaitHandle = new SafeWaitHandle(handle, true);
            }
        }

        private static class NativeTimer
        {
            public const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
            public const uint TIMER_ALL_ACCESS = 0x001F0003;

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, string lpTimerName,
                uint dwFlags, uint dwDesiredAccess);

            [DllImport("kernel32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool Beep(uint dwFreq, uint dwDuration);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool SetWaitableTimer(IntPtr hTimer, ref long lpDueTime, int lPeriod,
                IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, [MarshalAs(UnmanagedType.Bool)] bool fResume);
        }

        // -------------------------------------------------------------------
        // Game calibration (Mouse Aim Lab, MouseLike mode)
        // -------------------------------------------------------------------

        /// <summary>
        /// Start driving the stick from a calibration run instead of the mouse. Registers
        /// the Scroll Lock mark hotkey. Mouse buttons stay bound (hold ADS for the ADS pass).
        /// </summary>
        public void BeginCalibration(MouseAimCalibration cal, bool ads, double knownDeadzone)
        {
            if (cal == null) return;
            lock (applyLock)
            {
                cal.CueRaised -= PlayCalibrationCue;
                cal.CueRaised += PlayCalibrationCue;
                cal.Start(MonotonicNowSec(), ads, knownDeadzone);
                activeCalibration = cal;
            }
            input.SetMarkHotkey(true);
        }

        /// <summary>Stop the calibration override (stick returns to mouse control).</summary>
        public void EndCalibration()
        {
            lock (applyLock)
            {
                activeCalibration?.Cancel();
                activeCalibration = null;
                mlX.Reset();
                mlY.Reset();
            }
            input.SetMarkHotkey(false);
        }

        private void OnCalibrationMark()
        {
            lock (applyLock)
            {
                activeCalibration?.Mark(MonotonicNowSec());
            }
            try { CalibrationMarked?.Invoke(); } catch { }
        }

        /// <summary>
        /// Audible calibration cues (kernel32 Beep on a pool thread - Beep blocks for its
        /// duration and the cue is raised under applyLock):
        ///   mark accepted = short high tick; stick about to move = two beeps;
        ///   next point ready = one low beep; retry = two low beeps;
        ///   done = rising three notes; failed = long low tone.
        /// </summary>
        private static void PlayCalibrationCue(MouseAimCalibration.Cue cue, double turnDeg)
        {
            var notes = new System.Collections.Generic.List<(int freq, int ms)>();
            switch (cue)
            {
                case MouseAimCalibration.Cue.Mark:
                    notes.Add((1200, 60));
                    break;
                case MouseAimCalibration.Cue.RampStart:
                    notes.AddRange(new[] { (880, 90), (0, 70), (880, 90) });
                    break;
                case MouseAimCalibration.Cue.NextPoint:
                    notes.Add((520, 180));
                    AddTurnCode(notes, turnDeg);
                    break;
                case MouseAimCalibration.Cue.Retry:
                    notes.AddRange(new[] { (400, 150), (0, 80), (400, 150) });
                    AddTurnCode(notes, turnDeg);
                    break;
                case MouseAimCalibration.Cue.Done:
                    notes.AddRange(new[] { (600, 120), (900, 120), (1300, 200) });
                    break;
                case MouseAimCalibration.Cue.Failed:
                    notes.Add((300, 600));
                    break;
            }
            if (notes.Count == 0) return;
            cueQueue.Add(notes.ToArray());
            EnsureCueThread();
        }

        /// <summary>
        /// Announce the turn to make: after a short pause, HIGH beeps for a fraction of a turn
        /// (1 = quarter, 2 = half) or MID beeps for full turns (one per turn).
        /// </summary>
        private static void AddTurnCode(System.Collections.Generic.List<(int freq, int ms)> notes, double deg)
        {
            notes.Add((0, 350));
            int count;
            int freq;
            if (deg < 135) { count = 1; freq = 1400; }
            else if (deg < 270) { count = 2; freq = 1400; }
            else { count = Math.Max(1, (int)Math.Round(deg / 360.0)); freq = 750; }
            for (int i = 0; i < count; i++)
            {
                if (i > 0) notes.Add((0, 160));
                notes.Add((freq, 110));
            }
        }

        // Cues play strictly one after another on a single background thread, so a "mark
        // accepted" tick and the "next point" beep raised by the same key press never overlap.
        private static readonly System.Collections.Concurrent.BlockingCollection<(int freq, int ms)[]> cueQueue =
            new System.Collections.Concurrent.BlockingCollection<(int freq, int ms)[]>();
        private static Thread cueThread;
        private static readonly object cueThreadLock = new object();

        private static void EnsureCueThread()
        {
            lock (cueThreadLock)
            {
                if (cueThread != null) return;
                cueThread = new Thread(() =>
                {
                    foreach (var notes in cueQueue.GetConsumingEnumerable())
                    {
                        try
                        {
                            foreach (var (freq, ms) in notes)
                            {
                                if (freq <= 0) Thread.Sleep(ms);
                                else NativeTimer.Beep((uint)freq, (uint)ms);
                            }
                            Thread.Sleep(60);
                        }
                        catch
                        {
                            // sound is best effort
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "DS4W MouseAim Cues",
                };
                cueThread.Start();
            }
        }

        private GameCurve SelectCurve(MouseAimOptions opts)
        {
            // Rebuild the cached curves only when their stored source changes.
            if (!string.Equals(curveHipSrc, opts.GameCurve) || !string.Equals(curveAdsSrc, opts.GameCurveAds) ||
                curveDzSrc != opts.GameDeadzone || curveFallbackSrc != opts.FallbackMaxTurnDegPerSec || curveHip == null)
            {
                curveHipSrc = opts.GameCurve;
                curveAdsSrc = opts.GameCurveAds;
                curveDzSrc = opts.GameDeadzone;
                curveFallbackSrc = opts.FallbackMaxTurnDegPerSec;
                curveHip = GameCurve.FromStored(opts.GameCurve, opts.GameDeadzone, opts.FallbackMaxTurnDegPerSec);
                curveAds = GameCurve.FromPoints(opts.GameDeadzone, GameCurve.ParsePoints(opts.GameCurveAds));
            }

            if (curveAds != null && AdsHeld(opts)) return curveAds;
            return curveHip;
        }

        private bool AdsHeld(MouseAimOptions opts)
        {
            byte b = input.Buttons;
            switch ((opts.AdsMouseButton ?? "").Trim().ToUpperInvariant())
            {
                case "LEFT": return (b & MouseAimInput.ButtonLeft) != 0;
                case "RIGHT": return (b & MouseAimInput.ButtonRight) != 0;
                case "MIDDLE": return (b & MouseAimInput.ButtonMiddle) != 0;
                default: return false;
            }
        }

        private void ResetTickState()
        {
            lastTickUtc = DateTime.MinValue;
            lastTickT = 0.0;
            smoothX.Reset();
            smoothY.Reset();
            euroX = null;
            euroY = null;
            lastMoveT = 0.0;
            velX = 0; velY = 0; hasVelBase = false;
            lock (applyLock)
            {
                rawX = 0; rawY = 0; lastRawTickT = 0.0; rawJitX = 0; rawJitY = 0; rawCarryX = 0; rawCarryY = 0; rawCarryRateX = 0; rawCarryRateY = 0;
                mlX.Reset(); mlY.Reset(); mlMix.Reset();
                curveHip = null; curveAds = null;
                lastAx = 0; lastAy = 0;
            }
            input.TakeMovement();
            input.DiscardEvents();
            input.TakeWheel();
        }

        /// <summary>
        /// Apply mouse aim state to the given virtual controller state before it
        /// is submitted to ViGEmBus. Called on every gamepad output tick for X360
        /// output while enabled, plus by the fallback timer between those ticks.
        /// The target stick is overwritten every call (override mode) and bound
        /// mouse buttons force their Xbox button state.
        /// </summary>
        public void ApplyToState(DS4State state)
        {
            var opts = Options;
            if (!captureActive || opts == null || state == null) return;

            // Two output paths (controller report + fallback timer) can call this
            // concurrently; without the lock the mouse delta would be consumed twice
            // and only one of the two reports would carry it.
            lock (applyLock)
            {
            DateTime now = DateTime.UtcNow;   // logging only
            double tNow = MonotonicNowSec();
            double dt = lastTickT <= 0 ? 0 : tNow - lastTickT;
            double dtRaw = dt;                // unclamped, for MouseLike accounting (clamped there to 50 ms)
            lastTickT = tNow;
            lastTickUtc = now;
            if (dt > MaxTickSeconds) dt = MaxTickSeconds;
            if (dt < 0) dt = 0;
            double rateHz = dt > 0 ? 1.0 / dt : NominalRateHz;

            // Diagnostic bookkeeping + velocity time base. TakeRawEvents costs one
            // Interlocked.Exchange per tick (~125 Hz) - negligible vs. the rest here,
            // and it is also what makes the event-rate baseline (see evRateEma) work.
            bool dbgOn = DbgEnabled;
            int rawEv = input.TakeRawEvents();
            int llEv = dbgOn ? input.TakeLlEvents() : 0; // R9p: how much of this came from the hook channel
            bool rawThisTick = rawEv > 0 || llEv > 0;

            // Update smoothed events-per-tick estimate (only meaningful while mouse moves).
            // (Event count is still logged for diagnostics; the velocity time base is
            // now "time since last movement tick", see lastMoveUtc.)

            short ax;
            short ay;
            // Accepted mouse delta for the lab tap (same numbers the Raw branch applies).
            double sampleDx = 0, sampleDy = 0;
            MouseAimCalibration cal = activeCalibration;
            if (cal != null && cal.IsActive)
            {
                // Calibration owns the stick: drop mouse movement, keep buttons bound.
                cal.Update(tNow);
                input.TakeMovement();
                input.DiscardEvents();
                ax = (short)Math.Round(Math.Clamp(cal.StickX, -1.0, 1.0) * MouseAimMath.MaxAxis);
                ay = 0;
                mlX.Reset();
                mlY.Reset();
                if (dbgOn) DbgLogCapture(rawEv, 0, 0, llEv);
            }
            else if (opts.Mode == MouseAimMode.MouseLike)
            {
                ApplyMouseLike(opts, tNow, dtRaw, out ax, out ay);
                if (dbgOn) DbgLogCapture(rawEv, (int)dbgVx, (int)dbgVy, llEv);
            }
            else if (opts.Mode == MouseAimMode.Position)
            {
                input.DiscardEvents();
                // Absolute cursor position relative to screen center, normalized
                // to -1..1 at the screen edge, then scaled by sensitivity
                (int cx, int cy) = input.CursorPos();
                (int sw, int sh) = input.ScreenSize();
                double fx = 2.0 * (cx - sw / 2) / sw;
                double fy = 2.0 * (cy - sh / 2) / sh;
                if (opts.InvertX) fx = -fx;
                if (opts.InvertY) fy = -fy;
                fx *= opts.Sensitivity;
                fy *= opts.Sensitivity;

                OneEuroFilter ex = EnsureEuro(opts, out euroX);
                OneEuroFilter ey = EnsureEuro(opts, out euroY);
                ax = MouseAimMath.PositionToAxis(ex.Filter(fx, rateHz), opts);
                ay = MouseAimMath.PositionToAxis(ey.Filter(fy, rateHz), opts);

                if (dbgOn)
                {
                    dbgCx = cx; dbgCy = cy; dbgSw = sw; dbgSh = sh; dbgFx = fx; dbgFy = fy;
                    int dx = 0, dy = 0; // Position mode has no accumulated deltas
                    DbgLogCapture(rawEv, dx, dy, llEv);
                }
            }
            else if (opts.Mode == MouseAimMode.Raw)
            {
                // Direct 1:1 feel: each pixel of mouse movement moves the stick by a
                // fixed fraction of full deflection (PxsPerFullStick), independent of
                // event timing. When the mouse stops, the deflection decays
                // exponentially back toward center with time constant DecaySeconds,
                // exactly like a real DS4 stick - so games' aim assist can catch it.
                (int dxr, int dyr) = input.TakeMovement();
                input.DiscardEvents();
                double pxFull = Math.Max(1.0, opts.PxsPerFullStick);
                double decaySec = Math.Max(0.02, opts.DecaySeconds);
                int adx = 0, ady = 0; // pixels accepted by the speed gate (computed below)
                {
                    // Speed-based jitter gate: the sensor keeps emitting 1-2 px jitter even
                    // while the mouse is still on the pad, and the Windows low-level mouse
                    // hook bundles ~75 ms of events together - so a tick can show either a
                    // 3-px jitter packet or a 40-px gesture packet, indistinguishable by
                    // size. Speed IS distinguishable: deliberate motion runs thousands of
                    // px/s, residual jitter runs a few tens of px/s at most. Movement at or
                    // above JitterPx (px/s) goes straight to the stick; slower movement goes
                    // to a decaying "jitter bucket" whose average speed is checked each tick -
                    // a burst of deliberate slow motion quickly pushes it over the threshold,
                    // while true jitter stays a few tens of px/s forever.
                    double mnow0 = MonotonicNowSec();
                    double idle0 = lastRawTickT <= 0 ? 0 : Math.Max(0, mnow0 - lastRawTickT);
                    lastRawTickT = mnow0;

                    double speed = (Math.Abs(dxr) + Math.Abs(dyr)) / Math.Max(idle0, 0.004);
                    if (speed >= opts.JitterPx)
                    {
                        adx += dxr; ady += dyr;
                        rawJitX *= 0.5;
                        rawJitY *= 0.5;
                    }
                    else
                    {
                        rawJitX += dxr;
                        rawJitY += dyr;
                    }
                    rawJitX *= Math.Exp(-idle0 / 0.25);   // bucket decays with ~173 ms half-life
                    rawJitY *= Math.Exp(-idle0 / 0.25);
                    // Magnitude (L1, same metric as `speed`), not "both axes": requiring both
                    // axes over 0.5 px meant a slow purely horizontal (or vertical) track never
                    // flushed and the fine adjustment was lost.
                    if (Math.Abs(rawJitX) + Math.Abs(rawJitY) > 0.5)
                    {
                        double jitSpeed = (Math.Abs(rawJitX) + Math.Abs(rawJitY)) / 0.25;
                        if (jitSpeed >= opts.JitterPx)   // sustained deliberate motion -> flush
                        {
                            adx += (int)Math.Round(rawJitX);
                            ady += (int)Math.Round(rawJitY);
                            rawJitX %= 1.0;
                            rawJitY %= 1.0;
                        }
                    }
                    else
                    {
                        if (Math.Abs(rawJitX) < 0.001) rawJitX = 0;
                        if (Math.Abs(rawJitY) < 0.001) rawJitY = 0;
                    }

                    // Decay since the last tick regardless of whether movement arrived.
                    // Monotonic clock: the output dt can be ~0 on the second of the two
                    // concurrent ApplyToState calls (controller report + fallback timer),
                    // which left the residual deflection undecayed for an extra tick and
                    // made the stick wander back toward center after each gesture.
                    double decay = Math.Exp(-idle0 / decaySec);
                    rawX *= decay;
                    rawY *= decay;
                    if (Math.Abs(rawX) < 0.0005) rawX = 0;
                    if (Math.Abs(rawY) < 0.0005) rawY = 0;

                    // A reversal discards the stored overflow before it can be paid, so a
                    // quick left-right turn is never slowed down by leftover momentum.
                    bool reversingX = adx != 0 && rawCarryX != 0 && Math.Sign(adx) != Math.Sign(rawCarryX);
                    bool reversingY = ady != 0 && rawCarryY != 0 && Math.Sign(ady) != Math.Sign(rawCarryY);
                    if (reversingX) rawCarryX = 0;
                    if (reversingY) rawCarryY = 0;

                    // Pay back the overflow from a previous saturated flick at a fixed rate,
                    // so the hold lasts about FlickCarryMs and then stops.
                    MouseAimMath.PayCarry(ref rawX, ref rawCarryX, ref rawCarryRateX, idle0);
                    MouseAimMath.PayCarry(ref rawY, ref rawCarryY, ref rawCarryRateY, idle0);

                    // Add this tick's accepted pixels as a fraction of full stick, keeping
                    // whatever exceeds full deflection for the next ticks.
                    const double maxCarry = 3.0;
                    double carryBeforeX = Math.Abs(rawCarryX);
                    double carryBeforeY = Math.Abs(rawCarryY);
                    MouseAimMath.AccumulateWithCarry(ref rawX, ref rawCarryX,
                        opts.InvertX ? -adx / pxFull : adx / pxFull, maxCarry);
                    MouseAimMath.AccumulateWithCarry(ref rawY, ref rawCarryY,
                        opts.InvertY ? -ady / pxFull : ady / pxFull, maxCarry);

                    // Refresh the payout rate only when new overflow was created. Recomputing
                    // it every tick from the remaining carry would decay geometrically and
                    // stretch a short hold into ~0.9 s.
                    double carryWindowSec = Math.Max(0.0, opts.FlickCarryMs) / 1000.0;
                    if (Math.Abs(rawCarryX) > carryBeforeX)
                    {
                        MouseAimMath.SetCarryRate(rawCarryX, carryWindowSec, ref rawCarryRateX);
                    }
                    if (Math.Abs(rawCarryY) > carryBeforeY)
                    {
                        MouseAimMath.SetCarryRate(rawCarryY, carryWindowSec, ref rawCarryRateY);
                    }

                    rawX = Math.Clamp(rawX, -1.0, 1.0);
                    rawY = Math.Clamp(rawY, -1.0, 1.0);
                }
                dbgVx = adx; dbgVy = ady; dbgSmx = rawX; dbgSmy = rawY; dbgJitX = dxr; dbgJitY = dyr; // accepted delta after jitter gate + raw delta for log comparison
                ax = MouseAimMath.PositionToAxis(rawX, opts);
                ay = MouseAimMath.PositionToAxis(rawY, opts);
                sampleDx = adx; sampleDy = ady;

                if (dbgOn) DbgLogCapture(rawEv, dxr, dyr, llEv);
            }
            else
            {
                (int dx, int dy) = input.TakeMovement();
                input.DiscardEvents();
                bool moved = dx != 0 || dy != 0;
                double mnow = MonotonicNowSec();
                double vx, vy;
                const double velTau = 0.030;   // s: velocity response/decay time constant
                if (moved)
                {
                    // Time base = monotonic time since the PREVIOUS movement tick, not the
                    // output timer cadence: the two ApplyToState call sites disturb
                    // lastTickUtc, which made dt collapse to ~1 ms on alternating ticks and
                    // velocity spike 10x ("saltos"). Measuring between movements averages
                    // bursts naturally and is immune to that race. Monotonic clock so a
                    // wall-clock step can never produce a bogus interval.
                    double refPrev = lastMoveT <= 0 ? mnow - 1.0 / NominalRateHz : lastMoveT;
                    double actDt = mnow - refPrev;
                    if (actDt < 0.004) actDt = 0.004;      // never trust sub-4 ms spans
                    if (actDt > 0.100) actDt = 0.100;      // long idle gap: soft start
                    lastMoveT = mnow;

                    double tvx = dx / actDt;
                    double tvy = dy / actDt;
                    // Low-pass between bursts so a 5-px event tick does not translate
                    // into a 1250 px/s step on the very next output.
                    double alpha = 1.0 - Math.Exp(-actDt / velTau);
                    if (!hasVelBase) { vx = tvx; vy = tvy; hasVelBase = true; }
                    else { vx = velX + alpha * (tvx - velX); vy = velY + alpha * (tvy - velY); }
                    velX = vx; velY = vy;
                }
                else
                {
                    // Mouse stopped: let the velocity bleed off exponentially instead of
                    // snapping to zero. A hard zero each quiet tick is half of the
                    // stop-jump-stop chattering (the other half was the spikes above).
                    double idle = lastMoveT <= 0 ? 0 : Math.Max(0, mnow - lastMoveT);
                    double decay = Math.Exp(-idle / velTau);
                    vx = velX * decay;
                    vy = velY * decay;
                    velX = vx; velY = vy;
                    if (Math.Abs(vx) < 2) { vx = 0; velX = 0; }
                    if (Math.Abs(vy) < 2) { vy = 0; velY = 0; }
                }
                if (opts.InvertX) vx = -vx;
                if (opts.InvertY) vy = -vy;
                dbgVx = vx; dbgVy = vy; // current-tick velocity for the throttled CONV/CAP lines
                if (opts.SmoothingType == MouseAimSmoothing.OneEuro)
                {
                    OneEuroFilter ex = EnsureEuro(opts, out euroX);
                    OneEuroFilter ey = EnsureEuro(opts, out euroY);
                    dbgVx = vx; dbgVy = vy;
                    dbgSmx = ex.Filter(vx, rateHz); dbgSmy = ey.Filter(vy, rateHz);
                    ax = MouseAimMath.VelocityToAxis(dbgSmx, opts.Sensitivity, opts.FullSpeedPxPerSec, opts);
                    ay = MouseAimMath.VelocityToAxis(dbgSmy, opts.Sensitivity, opts.FullSpeedPxPerSec, opts);
                }
                else
                {
                    double sx = smoothX.Smooth(vx, dt <= 0 ? 0.008 : dt, opts.Smoothing);
                    double sy = smoothY.Smooth(vy, dt <= 0 ? 0.008 : dt, opts.Smoothing);
                    dbgVx = vx; dbgVy = vy; dbgSmx = sx; dbgSmy = sy;
                    ax = MouseAimMath.VelocityToAxis(sx, opts.Sensitivity, opts.FullSpeedPxPerSec, opts);
                    ay = MouseAimMath.VelocityToAxis(sy, opts.Sensitivity, opts.FullSpeedPxPerSec, opts);
                }

                if (dbgOn)
                {
                    DbgLogCapture(rawEv, dx, dy, llEv);
                }
            }

            lastAx = ax;
            lastAy = ay;
            lastAxisLeft = opts.TargetStick == MouseAimStickTarget.Left;

            switch (opts.TargetStick)
            {
                case MouseAimStickTarget.Left:
                    state.LX = MouseAimMath.AxisShortToByte(ax);
                    state.LY = MouseAimMath.AxisShortToByte(ay);
                    break;
                default:
                    state.RX = MouseAimMath.AxisShortToByte(ax);
                    state.RY = MouseAimMath.AxisShortToByte(ay);
                    break;
            }

            if (dbgOn)
            {
                byte bx = opts.TargetStick == MouseAimStickTarget.Left ? state.LX : state.RX;
                byte by = opts.TargetStick == MouseAimStickTarget.Left ? state.LY : state.RY;
                DbgLogConversion((int)opts.Mode, (int)opts.TargetStick, (int)ax, (int)ay, bx, by, true);
                DbgCheckAnomaly(now, rawThisTick);
            }

            // Mouse Aim Lab tap: same numbers the game receives, no extra work when null.
            if (SampleCallback != null && opts.Mode == MouseAimMode.Raw)
            {
                EmitSample(LabNowSec(), sampleDx, sampleDy, rawX, rawY, ax, ay);
            }

            ApplyBoundButtons(state, opts);

            if (dbgOn)
            {
                DbgLogButtonsIfChanged(input.Buttons, opts, state);
            }
            } // end lock(applyLock)
        }

        /// <summary>
        /// MouseLike mode (call under applyLock): timestamped packets -> requested degrees and
        /// speed -> closed-loop distance matching against the calibrated game curve.
        /// </summary>
        private void ApplyMouseLike(MouseAimOptions opts, double tNow, double dt, out short ax, out short ay)
        {
            input.TakeMovement(); // keep the summed accumulator drained; the event ring is the source here
            input.TickHookTiming();
            bool hookTiming = input.HookTiming;
            int n = input.TakeEvents(evtBuf);          // Raw Input: the distance
            int nh = input.TakeHookEvents(hookBuf);    // LL hook: timing only (empty unless hookTiming)

            // ADS held: the mouse asks for fewer degrees per count (AdsSensitivity), like a real
            // mouse's ADS multiplier - otherwise the slow ADS turn saturates the stick.
            double dpc = opts.MouseLikeDegPerCount(AdsHeld(opts));
            double degX = dpc * (opts.InvertX ? -1.0 : 1.0);
            double degY = dpc * Math.Max(0.01, opts.YRatio) * (opts.InvertY ? -1.0 : 1.0);

            long sumX = 0, sumY = 0, countsAbs = 0;
            for (int i = 0; i < n; i++)
            {
                sumX += evtBuf[i].Dx;
                sumY += evtBuf[i].Dy;
                countsAbs += Math.Abs((long)evtBuf[i].Dx) + Math.Abs((long)evtBuf[i].Dy);
            }
            long hookX = 0, hookY = 0, hookAbs = 0;
            for (int i = 0; i < nh; i++)
            {
                hookX += hookBuf[i].Dx;
                hookY += hookBuf[i].Dy;
                hookAbs += Math.Abs((long)hookBuf[i].Dx) + Math.Abs((long)hookBuf[i].Dy);
            }

            double tLast = n > 0 ? evtBuf[n - 1].Ts / (double)Stopwatch.Frequency : 0.0;
            double tLastHook = nh > 0 ? hookBuf[nh - 1].Ts / (double)Stopwatch.Frequency : 0.0;
            // Smallest run-ahead margin: about two counts, so a single count is never turned twice.
            double marginFloor = Math.Clamp(2.0 * Math.Max(Math.Abs(degX), Math.Abs(degY)), 0.02, 2.0);
            MouseLikeMix tk = mlMix.Update(tNow, hookTiming,
                n, tLast, sumX * degX, sumY * degY, countsAbs,
                nh, tLastHook, hookX * degX, hookY * degY, hookAbs, marginFloor);
            bool moving = tk.Moving;
            mlExpectedIv = tk.ExpectedInterval;
            double rawWx = tk.RawX, rawWy = tk.RawY;

            GameCurve curve = SelectCurve(opts);
            var p = new MouseLikeParams
            {
                OwedTau = 0.030,
                HoldMaxSec = Math.Max(0.0, opts.FlickHoldMaxMs) / 1000.0,
                MinCutoff = Math.Max(0.0, opts.MouseLikeMinCutoff),
                Beta = Math.Max(0.0, opts.MouseLikeBeta),
                ReversalMinDeg = 0.3,
                ReversalMinPackets = 3,
                ReversalProtectDeg = 0.3,
                ReversalWindowSec = 0.030,
                OverMaxDeg = tk.OverMaxDeg,
            };

            double dtAcc = Math.Clamp(dt, 0.0, 0.05);
            double turnedX = mlX.LastOmegaSent * dtAcc;   // what the game turned with the previous stick
            double sx = MouseLikeMath.Step(mlX, sumX * degX, rawWx, moving, dt, curve, p, tk.HintX);
            double sy = MouseLikeMath.Step(mlY, sumY * degY, rawWy, moving, dt, curve, p, tk.HintY);

            mlStats.Tick(sumX * degX, turnedX, sx, sy, mlX.Owed, mlY.Owed, moving, n > 0, dtAcc,
                tk.CountsPerSec, 1.0 / Math.Max(1e-6, tk.PollInterval),
                mlX.NoiseReversalsIgnored + mlY.NoiseReversalsIgnored, mlX.ReversalDrops + mlY.ReversalDrops);

            ax = (short)Math.Round(Math.Clamp(sx, -1.0, 1.0) * MouseAimMath.MaxAxis);
            ay = (short)Math.Round(Math.Clamp(sy, -1.0, 1.0) * MouseAimMath.MaxAxis);

            dbgVx = sumX; dbgVy = sumY; dbgSmx = sx; dbgSmy = sy;
            dbgOwedX = mlX.Owed; dbgOwedY = mlY.Owed; dbgFfX = mlX.Ff; dbgFfY = mlY.Ff;
        }

        private OneEuroFilter EnsureEuro(MouseAimOptions opts, out OneEuroFilter filterRef)
        {
            if (euroX == null)
            {
                euroX = new OneEuroFilter(Math.Max(0.05, opts.OneEuroMinCutoff), Math.Max(0, opts.OneEuroBeta));
                euroY = new OneEuroFilter(Math.Max(0.05, opts.OneEuroMinCutoff), Math.Max(0, opts.OneEuroBeta));
            }

            filterRef = euroX;
            return euroX;
        }

        private void ApplyBoundButtons(DS4State state, MouseAimOptions opts)
        {
            if (!opts.BindButtons) return;

            byte b = input.Buttons;
            SetBoundButton(state, opts.LmbButton, (b & MouseAimInput.ButtonLeft) != 0);
            SetBoundButton(state, opts.RmbButton, (b & MouseAimInput.ButtonRight) != 0);
            SetBoundButton(state, opts.MmbButton, (b & MouseAimInput.ButtonMiddle) != 0);
        }

        private static void SetBoundButton(DS4State state, string xboxButton, bool pressed)
        {
            if (string.IsNullOrWhiteSpace(xboxButton)) return;

            switch (xboxButton.Trim().ToUpperInvariant())
            {
                case "A":
                case "CROSS":
                    state.Cross = pressed; break;
                case "B":
                case "CIRCLE":
                    state.Circle = pressed; break;
                case "X":
                case "SQUARE":
                    state.Square = pressed; break;
                case "Y":
                case "TRIANGLE":
                    state.Triangle = pressed; break;
                case "LT":
                case "LTRIGGER":
                case "L2":
                    state.L2 = (byte)(pressed ? 255 : 0); break;
                case "RT":
                case "RTRIGGER":
                case "R2":
                    state.R2 = (byte)(pressed ? 255 : 0); break;
                case "LB":
                case "LBUMPER":
                case "L1":
                    state.L1 = pressed; break;
                case "RB":
                case "RBUMPER":
                case "R1":
                    state.R1 = pressed; break;
                case "LS":
                case "LSTICK":
                case "L3":
                    state.L3 = pressed; break;
                case "RS":
                case "RSTICK":
                case "R3":
                    state.R3 = pressed; break;
                case "START":
                    state.Options = pressed; break;
                case "BACK":
                case "SELECT":
                case "SHARE":
                    state.Share = pressed; break;
                case "UP":
                case "DPADUP":
                    state.DpadUp = pressed; break;
                case "DOWN":
                case "DPADDOWN":
                    state.DpadDown = pressed; break;
                case "LEFT":
                case "DPADLEFT":
                    state.DpadLeft = pressed; break;
                case "RIGHT":
                case "DPADRIGHT":
                    state.DpadRight = pressed; break;
                default:
                    break; // unknown name: leave the button untouched
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
