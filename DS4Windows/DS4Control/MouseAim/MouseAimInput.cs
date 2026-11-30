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
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace DS4Windows
{
    /// <summary>
    /// Captures the physical mouse through the Win32 Raw Input API. A hidden
    /// message-only window on a dedicated thread receives relative mouse deltas
    /// (RIDEV_NOLEGACY) for every mouse device (RIDEV_INPUTSINK), without hooks
    /// and without stealing focus from the game.
    /// </summary>
    sealed class MouseAimInput : IDisposable
    {
        private const uint WM_INPUT = 0x00FF;
        private const uint WM_APP = 0x8000;
        private const uint WM_QUIT = 0x0012;
        // Global hotkey to toggle capture live (Pause/Break): no restart, profile untouched.
        // Games reading the keyboard via Raw Input still see the key, so it must be one
        // the game does not bind (F10 mutes CoD).
        private const uint WM_HOTKEY = 0x0312;
        private const uint HOTKEY_MOD_NOREPEAT = 0x4000; // MOD_NOREPEAT
        private const uint HOTKEY_VK_PAUSE = 0x13;
        private const int HOTKEY_ID = 0xC0DE;
        // Calibration "mark" key (Scroll Lock): registered only while a game calibration
        // runs in the Mouse Aim Lab, so it never steals the key otherwise.
        private const uint HOTKEY_VK_SCROLL = 0x91;
        private const int HOTKEY_MARK_ID = 0xC0DF;
        private bool markHotkeyRegistered;
        private const uint RIM_TYPEMOUSE = 0;
        private const uint RID_INPUT = 0x10000003; // GetRawInputData uiCommand: full RAWINPUT block
        private static readonly IntPtr HwndMessage = new IntPtr(-3);

        private const ushort RI_MOUSE_LEFT_BUTTON_DOWN = 0x0001;
        private const ushort RI_MOUSE_LEFT_BUTTON_UP = 0x0002;
        private const ushort RI_MOUSE_RIGHT_BUTTON_DOWN = 0x0004;
        private const ushort RI_MOUSE_RIGHT_BUTTON_UP = 0x0008;
        private const ushort RI_MOUSE_MIDDLE_BUTTON_DOWN = 0x0010;
        private const ushort RI_MOUSE_MIDDLE_BUTTON_UP = 0x0020;
        private const ushort RI_MOUSE_WHEEL = 0x0400;
        private const ushort RI_MOUSE_HWHEEL = 0x0800;
        // RAWMOUSE.usFlags: 0 = relative (MOUSE_MOVE_RELATIVE). Bit 0x0001 = MOUSE_MOVE_ABSOLUTE.
        // The old RI_MOVE_FLAG=0x0001 treated ABSOLUTE as "has movement", so relative packets
        // (usFlags==0) never incremented rawEventCount - a diagnostics false negative.
        private const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;

        public const byte ButtonLeft = 0x1;
        public const byte ButtonRight = 0x2;
        public const byte ButtonMiddle = 0x4;

        private static Native.WndProcDelegate WndProcHandler = HandleWindowMessage;
        // Keep a strong reference so the delegate is not GC'd while native code calls into it.
        private static readonly System.Runtime.InteropServices.GCHandle WndProcHandle =
            System.Runtime.InteropServices.GCHandle.Alloc(WndProcHandler);
        private static MouseAimInput wndInstanceRef;

        private readonly object startLock = new object();
        private readonly ManualResetEventSlim readySignal = new ManualResetEventSlim(false);
        private readonly ConcurrentQueue<Action> pendingActions = new ConcurrentQueue<Action>();
        private Thread thread;
        private IntPtr hwnd;
        private volatile bool running;
        private bool capturing;

        private int pendingDx;
        private int pendingDy;
        private int pendingWheel;
        private int rawEventCount;
        private int llMoveCount; // R9p: movement packets consumed by the LL hook channel only
        private int wmInputCount;   // any WM_INPUT that reached our WndProc
        private int rawMouseCount;  // WM_INPUT with RIM_TYPEMOUSE (any flags)
        private int rawRelCount;    // mouse packets with relative deltas (usFlags bit0 clear)
        private int rawAbsCount;    // mouse packets with MOUSE_MOVE_ABSOLUTE
        private int rawBootLogLeft = 20; // first N mouse packets get a BOOT RAW line
        // Diagnostics only (HookDiagnostics on): every WM_MOUSEMOVE the LL hook sees, the
        // pixels they add up to, and the raw counts delivered meanwhile. Compares the rate
        // each channel receives while a game is in the foreground (Windows throttles Raw
        // Input to background windows). Never feeds the aim.
        private int llAllMoveCount;
        private long llAllPixels;
        private long rawCountSum;

        /// <summary>Count LL hook moves / raw counts for the debug log (set from DebugLogging).</summary>
        public volatile bool HookDiagnostics;

        /// <summary>Consume (hook moves, hook pixels |dx|+|dy|, raw counts |dx|+|dy|) since last take - diagnostics only.</summary>
        public (int moves, long pixels, long rawCounts) TakeHookDiagnostics() =>
            (Interlocked.Exchange(ref llAllMoveCount, 0), Interlocked.Exchange(ref llAllPixels, 0),
             Interlocked.Exchange(ref rawCountSum, 0));
        private byte buttons;

        /// <summary>R9p: consume and return movement packets that arrived via the LL hook channel (diagnostics: which channel is actually delivering).</summary>
        public int TakeLlEvents() => Interlocked.Exchange(ref llMoveCount, 0);

        /// <summary>Consume WM_INPUT count (any device type) since last take — diagnostics only.</summary>
        public int TakeWmInputEvents() => Interlocked.Exchange(ref wmInputCount, 0);

        /// <summary>Consume RIM_TYPEMOUSE packet count since last take — diagnostics only.</summary>
        public int TakeRawMouseEvents() => Interlocked.Exchange(ref rawMouseCount, 0);

        /// <summary>Consume relative / absolute mouse raw packet counts since last take.</summary>
        public (int rel, int abs) TakeRawRelAbs() =>
            (Interlocked.Exchange(ref rawRelCount, 0), Interlocked.Exchange(ref rawAbsCount, 0));

        // ---- timestamped movement events (MouseLike mode) ----
        // Single producer (this input thread: WM_INPUT and the LL hook run on it), single
        // consumer (MouseAim.ApplyToState, serialized by its applyLock). Each relative
        // packet is stored with a Stopwatch timestamp so the consumer can compute real
        // velocity instead of "whatever piled up since the last tick".
        public struct MouseEvt
        {
            public long Ts;   // Stopwatch.GetTimestamp()
            public int Dx;
            public int Dy;
        }

        private const int RingSize = 4096;       // power of two
        private readonly MouseEvt[] ring = new MouseEvt[RingSize];
        private long ringWrite;                   // written by producer (Volatile)
        private long ringRead;                    // consumer only
        private readonly AutoResetEvent packetSignal = new AutoResetEvent(false);

        /// <summary>Signalled on every relative movement packet (wakes the output loop).</summary>
        public WaitHandle PacketSignal => packetSignal;

        private void PushEvent(int dx, int dy)
        {
            long w = ringWrite;
            ring[w & (RingSize - 1)] = new MouseEvt { Ts = Stopwatch.GetTimestamp(), Dx = dx, Dy = dy };
            Volatile.Write(ref ringWrite, w + 1);
            try { packetSignal.Set(); } catch (ObjectDisposedException) { }
        }

        /// <summary>
        /// Copy movement events received since the last call into <paramref name="dest"/>.
        /// Returns the count. If the consumer fell more than RingSize behind, the oldest
        /// events are dropped.
        /// </summary>
        public int TakeEvents(MouseEvt[] dest)
        {
            long w = Volatile.Read(ref ringWrite);
            long r = ringRead;
            if (w - r > RingSize) r = w - RingSize;
            int n = 0;
            while (r < w && n < dest.Length)
            {
                dest[n++] = ring[r & (RingSize - 1)];
                r++;
            }
            ringRead = r;
            return n;
        }

        /// <summary>Drop every pending movement event (modes that only use TakeMovement).</summary>
        public void DiscardEvents()
        {
            ringRead = Volatile.Read(ref ringWrite);
            hookRingRead = Volatile.Read(ref hookRingWrite);
        }

        // ---- hook timing (MouseLike): the LL hook is the CLOCK while Windows throttles Raw
        // Input (game in front); Raw Input stays the only DISTANCE. See MouseHookBlend.
        // Hook moves go to their own ring, used for speed/direction/stop only.
        private readonly MouseEvt[] hookRing = new MouseEvt[RingSize];
        private long hookRingWrite;               // producer (Volatile)
        private long hookRingRead;                // consumer only
        private readonly MouseHookBlend blend = new MouseHookBlend(Stopwatch.Frequency);
        private readonly object blendLock = new object();

        private void PushHookEvent(int dx, int dy)
        {
            long w = hookRingWrite;
            hookRing[w & (RingSize - 1)] = new MouseEvt { Ts = Stopwatch.GetTimestamp(), Dx = dx, Dy = dy };
            Volatile.Write(ref hookRingWrite, w + 1);
            try { packetSignal.Set(); } catch (ObjectDisposedException) { }
        }

        /// <summary>Hook moves (timing stream) received since the last call. Same contract as TakeEvents.</summary>
        public int TakeHookEvents(MouseEvt[] dest)
        {
            long w = Volatile.Read(ref hookRingWrite);
            long r = hookRingRead;
            if (w - r > RingSize) r = w - RingSize;
            int n = 0;
            while (r < w && n < dest.Length)
            {
                dest[n++] = hookRing[r & (RingSize - 1)];
                r++;
            }
            hookRingRead = r;
            return n;
        }

        /// <summary>True while the LL hook times the movement (Raw Input throttled by Windows).</summary>
        public bool HookTiming { get { lock (blendLock) return blend.HookTiming; } }

        /// <summary>Times Raw Input had to take the timing back from a stalled hook (diagnostics).</summary>
        public int HookFallbacks { get { lock (blendLock) return blend.Fallbacks; } }

        /// <summary>Apply a pending hook/raw clock change once the mouse is quiet. Call every MouseLike tick.</summary>
        public void TickHookTiming()
        {
            lock (blendLock) blend.Tick(Stopwatch.GetTimestamp());
        }

        /// <summary>Raised on the input thread when the calibration mark key (Scroll Lock) is pressed.</summary>
        public event Action MarkPressed;

        /// <summary>Register/unregister the Scroll Lock calibration mark hotkey.</summary>
        public void SetMarkHotkey(bool enable)
        {
            PostAction(() =>
            {
                if (hwnd == IntPtr.Zero) return;
                if (enable && !markHotkeyRegistered)
                {
                    markHotkeyRegistered = Native.RegisterHotKey(hwnd, HOTKEY_MARK_ID, HOTKEY_MOD_NOREPEAT, HOTKEY_VK_SCROLL);
                    LogBoot($"RegisterHotKey ScrollLock(mark) {(markHotkeyRegistered ? "ok" : "FAILED err=" + Marshal.GetLastWin32Error())}");
                }
                else if (!enable && markHotkeyRegistered)
                {
                    Native.UnregisterHotKey(hwnd, HOTKEY_MARK_ID);
                    markHotkeyRegistered = false;
                    LogBoot("UnregisterHotKey ScrollLock(mark)");
                }
            });
        }

        /// <summary>Windows "Enhance pointer precision" state read at capture start (-1 = unknown).</summary>
        public int WindowsAccel { get; private set; } = -1;

        /// <summary>Windows pointer speed slider (1..20, 10 = 1:1) read at capture start (-1 = unknown).</summary>
        public int WindowsPointerSpeed { get; private set; } = -1;

        private void ReadSystemMouseSettings()
        {
            try
            {
                int[] mouseParams = new int[3];
                if (Native.SystemParametersInfoW(0x0003 /*SPI_GETMOUSE*/, 0, mouseParams, 0))
                {
                    WindowsAccel = mouseParams[2] != 0 ? 1 : 0;
                }
                if (Native.SystemParametersInfoW(0x0070 /*SPI_GETMOUSESPEED*/, 0, out int speed, 0))
                {
                    WindowsPointerSpeed = speed;
                }
                LogBoot($"WINMOUSE accel={WindowsAccel} speed={WindowsPointerSpeed} (hook deltas include these; Raw Input does not)");
                bool allowed = WindowsAccel == 0 && WindowsPointerSpeed == 10;
                lock (blendLock)
                {
                    blend.Reset();
                    blend.Allowed = allowed;
                }
                LogBoot($"HOOKTIMING {(allowed ? "allowed (hook pixels = raw counts)" : "OFF (pointer speed must be 10 and Enhance pointer precision off)")}");
            }
            catch
            {
                // diagnostics only
            }
        }

        // ---- dual-channel arbitration (R9p, revised) ----
        // Hook deltas are post-ballistics (Windows pointer speed + "Enhance pointer
        // precision"), Raw Input deltas are raw sensor counts. Mixing both changes the
        // sensitivity whenever the active channel flips. The hook now only feeds the
        // accumulators while Raw Input is silent: every Raw Input mouse packet resets
        // llMovesSinceRaw, so while Raw Input is alive the counter never reaches the
        // threshold. Both channels run on this input thread, so no locking is needed.
        private int llMovesSinceRaw;
        private const int LlFeedThreshold = 8;
        // TickCount64 of the last WM_INPUT (Raw Input) delivery of movement. The LL hook
        // reads this to decide whether to accumulate its own deltas or only re-anchor:
        // if Raw Input delivered within RawDeliveryWindowMs, the same physical movement is
        // already in the shared accumulators and double-counting must be avoided.
        private long lastRawDeliveryMs;
        private const long RawDeliveryWindowMs = 25;

        // ---- diagnostics (Q1): why are no WM_INPUT messages arriving? ----
        private volatile int registerStatus;  // 0 = not registered yet, 1 = ok, -1 = failed
        private volatile int registerErr;     // Win32 error code from last failed RegisterRawInputDevices
        private volatile int activeMode;      // 1 = INPUTSINK|NOLEGACY (exclusive), 2 = INPUTSINK only (cursor stays free)
        private long lastRegisterTickMs;      // Environment.TickCount64 at registration (accessed via Interlocked)

        /// <summary>Last SetCapture(true) outcome: 0 = not yet, 1 = registered OK, -1 = RegisterRawInputDevices returned FALSE.</summary>
        public int RegisterStatus => Volatile.Read(ref registerStatus);

        /// <summary>Win32 error code (GetLastError) if RegisterStatus == -1.</summary>
        public int RegisterErr => Volatile.Read(ref registerErr);

        /// <summary>Which registration flag combination is active: 1 = exclusive (cursor frozen), 2 = non-exclusive (cursor free), 0 = none.</summary>
        public int ActiveMode => Volatile.Read(ref activeMode);

        /// <summary>Win32 timestamp of the last successful capture registration (0 = none).</summary>
        public long LastRegisterTick => Interlocked.Read(ref lastRegisterTickMs);

        /// <summary>True while the window's message thread is alive.</summary>
        public bool ThreadAlive => thread?.IsAlive == true;

        /// <summary>
        /// Global hotkey live toggle (Pause/Break): flips SetCapture without restarting
        /// the app and without touching the saved profile. Returns true when capture
        /// is now active. Only works while the message thread is running.
        /// </summary>
        public bool HotkeyToggle()
        {
            bool now = !capturing;
            LogBoot($"HOTKEY Pause -> capture {(now ? "ON" : "OFF")}");
            MouseAimSounds.Play(now);
            // If called on the message thread (WM_HOTKEY) this must not re-enter the pump:
            // queue the registration/removal as a normal posted action.
            PostAction(() => { if (capturing != now) SetCapture(now); });
            return now;
        }

        /// <summary>True while raw mouse capture is on (Pause/Break or profile).</summary>
        public bool IsCapturing => Volatile.Read(ref capturing);

        /// <summary>True if the hidden message-only window handle is still valid.</summary>
        public bool WindowValid => hwnd != IntPtr.Zero;

        public MouseAimInput()
        {
            if (wndInstanceRef != null) throw new InvalidOperationException("Only one MouseAimInput instance is allowed");
        }

        /// <summary>Currently pressed physical mouse buttons (ButtonLeft/ButtonRight/ButtonMiddle)</summary>
        public byte Buttons => buttons;

        /// <summary>Number of raw WM_MOUSEMOVE handlers received since the last TakeRawEvents().</summary>
        public int PendingRawEvents => Volatile.Read(ref rawEventCount);

        /// <summary>Consume (read and reset) the accumulated raw-move event count. Diagnostic only.</summary>
        public int TakeRawEvents() => Interlocked.Exchange(ref rawEventCount, 0);

        public void Start()
        {
            lock (startLock)
            {
                if (thread?.IsAlive == true) return;

                readySignal.Reset();
                running = true;
                thread = new Thread(ThreadMain)
                {
                    IsBackground = true,
                    Name = "DS4W MouseAim",
                    Priority = ThreadPriority.AboveNormal
                };
                thread.Start();

                readySignal.Wait(TimeSpan.FromSeconds(2));
            }
        }

        public void Stop()
        {
            lock (startLock)
            {
                if (thread == null) return;
                running = false;
            }

            // Wake the message loop so it sees running == false and exits. This used to
            // PostThreadMessageW(thread.ManagedThreadId, WM_QUIT): a MANAGED thread id is
            // not the native id Win32 expects, so the message never arrived, the Join below
            // waited (up to 1500 s) and the app shutdown watchdog killed the process after
            // 15 s - before the settings were saved (language, skipped version...).
            // Posting to our own message-only window is what PostAction already does.
            IntPtr targetHwnd = hwnd;
            if (targetHwnd != IntPtr.Zero)
            {
                Native.PostMessageW(targetHwnd, WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
            }

            Thread tempThread = thread;
            if (tempThread != null && !tempThread.Join(TimeSpan.FromSeconds(2)))
            {
                LogBoot("Stop: input thread did not exit within 2 s (background thread, process exit continues)");
            }
            thread = null;
            hwnd = IntPtr.Zero;
        }

        /// <summary>
        /// Start/stop receiving raw mouse input. Must be called after Start().
        /// While capturing, the mouse uses exclusive legacy mode so only this
        /// process sees its movement - the intended state while gaming.
        /// </summary>
        public void SetCapture(bool enable)
        {
            if (capturing == enable) return;
            capturing = enable;
            LogBoot($"SETCAPTURE {(enable ? "ON" : "OFF")}");
            if (!enable)
            {
                Volatile.Write(ref registerStatus, 0);
                Volatile.Write(ref activeMode, 0);
                Interlocked.Exchange(ref lastRegisterTickMs, 0);
            }
            PostAction(() =>
            {
                // Re-read capturing now: SetCapture(false) may have run on the calling thread
                // between the PostAction enqueue and this action executing (e.g. Stop() while a
                // queued enable registration is still pending). Never (re-)register in that case.
                if (enable && capturing)
                {
                    Interlocked.Exchange(ref rawBootLogLeft, 20);
                    llMovesSinceRaw = 0;
                    ReadSystemMouseSettings();
                    // Runtime capability ladder: every machine gets the best mode its Windows
                    // accepts. Exclusive (cursor frozen) is preferred; non-exclusive keeps the
                    // desktop cursor working and raw deltas still arrive (in-game, the game
                    // captures the mouse anyway).
                    bool ok = TryRegisterMouse((uint)(Native.RIDEV_INPUTSINK | Native.RIDEV_NOLEGACY), 1, out int errExclusive);
                    if (!ok)
                    {
                        LogBoot($"RegisterRawInput(attach EXCLUSIVE) FAILED err={errExclusive} hwnd={(hwnd != IntPtr.Zero ? "ok" : "NULL")} - falling back to INPUTSINK only");
                        ok = TryRegisterMouse(Native.RIDEV_INPUTSINK, 2, out int errFallback);
                        if (!ok) errExclusive = errFallback; // report the last error in diagnostics
                    }

                    if (ok)
                    {
                        Volatile.Write(ref registerErr, 0);
                        Interlocked.Exchange(ref lastRegisterTickMs, Environment.TickCount64);
                        Volatile.Write(ref registerStatus, 1);
                        LogBoot($"RegisterRawInput(attach) ok mode={(Volatile.Read(ref activeMode) == 1 ? "exclusive" : "nonexclusive")}");
                    }
                    else
                    {
                        Volatile.Write(ref registerErr, errExclusive);
                        Volatile.Write(ref registerStatus, -1);
                        LogBoot($"RegisterRawInput(attach) FAILED all modes err={errExclusive} hwnd={(hwnd != IntPtr.Zero ? "ok" : "NULL")}");
                        Volatile.Write(ref activeMode, 3); // hook will be the only delivery channel below
                    }

                    // R9p dual channel: the LL hook is ALWAYS installed alongside Raw Input, not
                    // just as a fallback. In this machine's setup (and some games, e.g. MW4) the
                    // Raw Input registration succeeds but WM_INPUT never arrives while the game
                    // owns the mouse; the hook still delivers. Producer-side arbitration
                    // (HandleLlMouseMessage vs OnRawInput) guarantees the same physical movement
                    // is never counted twice: whoever delivered most recently "owns" the tick,
                    // the other channel only re-anchors its position baseline while quiet.
                    bool hooked = InstallLlMouseHook();
                    LogBoot($"SetCapture DUAL LL_MOUSE_HOOK {(hooked ? "installed" : "FAILED err=" + Marshal.GetLastWin32Error())}");
                    if (hooked && Volatile.Read(ref registerStatus) < 0)
                    {
                        Interlocked.Exchange(ref lastRegisterTickMs, Environment.TickCount64);
                        Volatile.Write(ref registerStatus, 1); // hook alone is a working capture path
                    }
                }
                else if (!capturing)
                {
                    // Removal restores legacy mouse messages regardless of which attach mode won.
                    UnregisterMouse();
                    RemoveLlMouseHook();
                }
            });
        }

        private bool TryRegisterMouse(uint flags, int mode, out int win32Err)
        {
            bool ok = ProbeRegister(0x01, 0x02, flags, hwnd, out win32Err);
            if (ok) Volatile.Write(ref activeMode, mode);
            return ok;
        }

        private void UnregisterMouse()
        {
            // Matches the known-good pattern (x360ce RawInputHub): RIDEV_REMOVE alone, target NULL.
            bool ok = ProbeRegister(0x01, 0x02, Native.RIDEV_REMOVE, IntPtr.Zero, out int err);
            LogBoot($"RegisterRawInput(detach) {(ok ? "ok" : $"FAILED err={err}")}");
        }

        /// <summary>Low-level RegisterRawInputDevices helper (struct owned by this frame).</summary>
        private static bool ProbeRegister(uint usagePage, uint usage, uint flags, IntPtr target, out int win32Err)
        {
            var device = new Native.RAWINPUTDEVICE
            {
                usUsagePage = (ushort)usagePage,
                usUsage = (ushort)usage,
                dwFlags = flags,
                hwndTarget = target
            };
            bool ok = Native.RegisterRawInputDevices(new[] { device }, 1, Marshal.SizeOf<Native.RAWINPUTDEVICE>());
            win32Err = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        private volatile int probeDone;

        // ---- Plan B capture: WH_MOUSE_LL low-level hook (used only when RegisterRawInputDevices refuses) ----
        private const int WH_MOUSE_LL = 14;
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_MBUTTONDOWN = 0x0207;
        private const int WM_MBUTTONUP = 0x0208;
        private const int WM_MOUSEWHEEL = 0x020A;

        private Native.LLMouseProcDelegate llHookHandler;   // strong ref: must outlive the native hook
        private Native.GCHandleHolder llHookRef;           // GC root for the delegate
        private IntPtr llHookId = IntPtr.Zero;
        private int llLastX, llLastY;                      // last absolute cursor pos (LL hook reports absolutes)
        private bool llHasLastPos;

        /// <summary>Install the WH_MOUSE_LL hook (on this message thread) and keep it until RemoveLlMouseHook.</summary>
        private bool InstallLlMouseHook()
        {
            if (llHookId != IntPtr.Zero) return true;
            try
            {
                llHookHandler = HandleLlMouseMessage;
                llHookRef = new Native.GCHandleHolder(llHookHandler);
                IntPtr id = Native.SetWindowsHookExW(WH_MOUSE_LL, llHookHandler, Native.GetModuleHandleW(null), 0);
                if (id == IntPtr.Zero) return false;
                llHookId = id;
                // Prime the last-position anchor so the first WM_MOUSEMOVE does not compute a
                // bogus delta from (0,0).
                Native.POINT p0;
                llHasLastPos = Native.GetCursorPos(out p0);
                llLastX = p0.x;
                llLastY = p0.y;
                LogBoot($"LlMouseHook installed (WM_MOUSELL via PostMessageW)");
                ProbeFile("PLANO-B LL_MOUSE_HOOK installed");
                return true;
            }
            catch (Exception ex)
            {
                LogBoot($"LlMouseHook install exception: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>Remove the WH_MOUSE_LL hook and release the delegate's GC root.</summary>
        private void RemoveLlMouseHook()
        {
            if (llHookId == IntPtr.Zero) return;
            bool ok = Native.UnhookWindowsHookEx(llHookId);
            llHookId = IntPtr.Zero;
            if (llHookRef != null)
            {
                llHookRef.Release();
                llHookRef = null;
            }
            llHookHandler = null;
            LogBoot($"LlMouseHook {(ok ? "removed" : "remove FAILED")}");
        }

        /// <summary>Low-level mouse hook callback (runs on OUR thread for WH_MOUSE_LL). Feeds the same deltas/buttons accumulators.</summary>
        private IntPtr HandleLlMouseMessage(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && lParam != IntPtr.Zero)
            {
                var mi = Marshal.PtrToStructure<Native.POINT>(lParam); // MLLHOOKSTRUCT starts with POINT pt (screen pos)
                try
                {
                    int msg = wParam.ToInt32();
                    switch (msg)
                    {
                        case WM_MOUSEMOVE:
                        {
                            // pt is where the cursor is about to go; the cursor itself has not
                            // moved yet, so pt - current pos is the real motion even when the
                            // foreground app recenters the cursor between events (SetCursorPos
                            // is invisible to this hook). pt is physical pixels, hence the
                            // physical variant of the cursor query.
                            int hdx = 0, hdy = 0;
                            bool have = false;
                            if (Native.GetPhysicalCursorPos(out Native.POINT cur))
                            {
                                hdx = mi.x - cur.x; hdy = mi.y - cur.y; have = true;
                            }
                            else if (llHasLastPos)
                            {
                                hdx = mi.x - llLastX; hdy = mi.y - llLastY; have = true;
                            }
                            if (HookDiagnostics)
                            {
                                Interlocked.Increment(ref llAllMoveCount);
                                if (have) Interlocked.Add(ref llAllPixels, Math.Abs((long)hdx) + Math.Abs((long)hdy));
                            }

                            // Hook timing: while Windows throttles Raw Input (game in front), hook
                            // moves time the movement (speed, direction, stop). Distance: Raw Input.
                            bool hookTiming;
                            bool push;
                            lock (blendLock)
                            {
                                push = blend.OnHookMove(Stopwatch.GetTimestamp(), have ? hdx : 0, have ? hdy : 0);
                                hookTiming = blend.HookTiming;
                            }
                            if (push)
                            {
                                PushHookEvent(hdx, hdy);
                                Interlocked.Increment(ref llMoveCount);
                            }

                            // Fallback (Raw Input mode only): feed only while Raw Input is silent
                            // (see llMovesSinceRaw), otherwise just re-anchor below.
                            if (llMovesSinceRaw < int.MaxValue) llMovesSinceRaw++;
                            if (!hookTiming && llMovesSinceRaw > LlFeedThreshold)
                            {
                                if (have && (hdx != 0 || hdy != 0))
                                {
                                    Interlocked.Add(ref pendingDx, hdx);
                                    Interlocked.Add(ref pendingDy, hdy);
                                    PushEvent(hdx, hdy);
                                }
                                Interlocked.Increment(ref llMoveCount);
                            }
                            llLastX = mi.x;
                            llLastY = mi.y;
                            llHasLastPos = true;
                            break;
                        }
                        case WM_LBUTTONDOWN: lock (this) buttons |= ButtonLeft; break;
                        case WM_LBUTTONUP: lock (this) buttons &= unchecked((byte)~ButtonLeft); break;
                        case WM_RBUTTONDOWN: lock (this) buttons |= ButtonRight; break;
                        case WM_RBUTTONUP: lock (this) buttons &= unchecked((byte)~ButtonRight); break;
                        case WM_MBUTTONDOWN: lock (this) buttons |= ButtonMiddle; break;
                        case WM_MBUTTONUP: lock (this) buttons &= unchecked((byte)~ButtonMiddle); break;
                    }
                    if (msg == WM_MOUSEWHEEL || msg == 0x020B /*WM_MOUSEHWHEEL*/)
                    {
                        // MLLHOOKSTRUCT: { POINT pt; DWORD mouseData; ... } - wheel delta is the HIWORD of
                        // mouseData at offset 8 (pt occupies offsets 0..7 only).
                        int data = Marshal.ReadInt32(lParam, 8);
                        Interlocked.Add(ref pendingWheel, (short)((data >> 16) & 0xFFFF));
                    }
                }
                catch { /* callback must be fast and safe */ }
            }
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        /// <summary>Plain-text side file: probe results are also appended here directly, bypassing NLog entirely.</summary>
        private static readonly string ProbeFilePath =
            System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs", "probe_reg_results.txt");

        /// <summary>Append a line straight to the probe file (no logging framework involved).</summary>
        private static void ProbeFile(string line)
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(ProbeFilePath);
                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(ProbeFilePath, DateTime.Now.ToString("HH:mm:ss.fff") + "| " + line + Environment.NewLine);
            }
            catch
            {
                // Diagnostics must never break capture startup
            }
        }

        /// <summary>
        /// One-shot registration diagnostics (probe results to Logs\probe_reg_results.txt and
        /// [MA] BOOT PROBE lines): exercises Win32 RegisterRawInputDevices with known-good and
        /// edge combinations so the next run pinpoints whether ERROR 1004 comes from struct
        /// marshaling, the window handle / window style, flag constraints, the P/Invoke entry
        /// point, or a third-party detour of the API inside our process. Each successful TRY
        /// is followed by a REMOVE to restore state.
        /// </summary>
        private void RunRegProbe()
        {
            if (Volatile.Read(ref probeDone) == 1) return;
            Volatile.Write(ref probeDone, 1);

            string head = $"PROBE cbSize={Marshal.SizeOf<Native.RAWINPUTDEVICE>()} hwnd={(hwnd != IntPtr.Zero ? hwnd.ToInt64().ToString("X") : "NULL")} hwndValid={(Native.IsWindow(hwnd) ? 1 : 0)} gwlpParent={Native.GetWindowLongPtrW(hwnd, -8).ToInt64()}";
            LogBoot(head);
            ProbeFile(head);

            // Baseline control: the known-good MSDN call (keyboard, INPUTSINK, NULL target).
            // If THIS returns err=1004 too, the detour/hook is global to the process.
            bool p0 = ProbeRegister(0x01, 0x06, Native.RIDEV_INPUTSINK, IntPtr.Zero, out int e);
            LogBoot($"PROBE P0 kb+INPUTSINK@NULL(baseline) -> {(p0 ? "OK" : "err=" + e)}");
            ProbeFile($"PROBE P0 kb+INPUTSINK@NULL(baseline) -> {(p0 ? "OK" : "err=" + e)}");
            if (p0) ProbeRegister(0x01, 0x06, Native.RIDEV_REMOVE, IntPtr.Zero, out _);

            // Per-usage validation probes: if page/usage 0/0 flips the error from 1004 to 87,
            // the API validates usages per-usage and a HID-specific filter is rejecting us.
            bool p9 = ProbeRegister((uint)0, (uint)0, Native.RIDEV_INPUTSINK, IntPtr.Zero, out e);
            ProbeFile($"PROBE P9 page0+usage0+INPUTSINK -> {(p9 ? "OK" : "err=" + e)}");
            if (p9) ProbeRegister((uint)0, (uint)0, Native.RIDEV_REMOVE, IntPtr.Zero, out _);

            bool p10 = ProbeRegister(0xFF, 0x01, Native.RIDEV_INPUTSINK, IntPtr.Zero, out e);
            ProbeFile($"PROBE P10 vendorpage0xFF+INPUTSINK -> {(p10 ? "OK" : "err=" + e)}");
            if (p10) ProbeRegister(0xFF, 0x01, Native.RIDEV_REMOVE, IntPtr.Zero, out _);

            // Desktop-handle sanity: compare GWLP_HWNDPARENT of our message-only window against
            // the actual desktop window's parent (expected to be 0). Our value (0xFFFE) is odd.
            IntPtr desktop = Native.GetDesktopWindow();
            long desktopParent = desktop != IntPtr.Zero ? Native.GetWindowLongPtrW(desktop, -8).ToInt64() : -1;
            ProbeFile($"PROBE desktop={desktop.ToInt64():X} desktopGWLP_HWNDPARENT={desktopParent} ours={Native.GetWindowLongPtrW(hwnd, -8).ToInt64()}");

            // Snapshot: every process with its user32 base + input-driver-looking modules.
            // A detour means our user32 is hooked in-our-process, but other processes' bases
            // reveal which injection layer is active system-wide.
            try
            {
                IntPtr selfBase = Native.GetModuleHandleW("user32.dll");
                string selfLine = $"self(user32)=0x{(selfBase != IntPtr.Zero ? selfBase.ToString("X") : "0")}";
                var lines = new System.Collections.Generic.List<string> { "PROBE " + selfLine };
                foreach (string l in SnapshotOtherProcesses()) lines.Add("PROBE " + l);
                ProbeFile(string.Join(Environment.NewLine, lines));
            }
            catch (Exception ex) { ProbeFile("PROBE snapshot failed: " + ex.GetType().Name); }

            string done = $"PROBE finished p0={p0} p9={p9} p10={p10}";
            LogBoot(done);
            ProbeFile(done);
        }

        private static System.Collections.Generic.List<string> SnapshotOtherProcesses()
        {
            var result = new System.Collections.Generic.List<string>();

            // ---- 1) Our own loaded modules (most likely source of an in-process detour).
            // Managed-only enumeration: no P/Invokes at all, so nothing in this path can
            // throw marshalling/entry-point exceptions that would kill the whole snapshot.
            string selfPath = System.AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                int scanned = 0, kept = 0;
                foreach (System.Reflection.Assembly asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (scanned++ > 500) break;
                    string name = null;
                    string lp = null;
                    try { name = asm.GetName().Name; } catch { }
                    try { lp = asm.Location; } catch { }
                    bool inOurTree = !string.IsNullOrEmpty(lp)
                        && (!string.IsNullOrEmpty(selfPath) && lp.StartsWith(selfPath, System.StringComparison.OrdinalIgnoreCase));
                    if (inOurTree || (name != null && name.IndexOf("ViGEm", System.StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        result.Add($"selfmod {name} loc={lp}");
                        kept++;
                    }
                }
                result.Add($"selfscan done scanned={scanned} kept={kept} appdir={selfPath}");
            }
            catch (Exception ex) { result.Add("selfsnapshot exception: " + ex.GetType().Name + " msg=" + ex.Message); }

            // ---- 2) Process list (pure managed — no P/Invoke structs involved). ----
            try
            {
                int i = 0;
                foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcesses())
                {
                    if (i++ >= 150) break;
                    string name = null;
                    try { name = p.ProcessName; } catch { }
                    if (!string.IsNullOrEmpty(name))
                        result.Add($"proc {name} pid={p.Id}");
                    p.Dispose();
                }
            }
            catch (Exception ex) { result.Add("procsnapshot exception: " + ex.GetType().Name + " msg=" + ex.Message); }

            return result;
        }

        /// <summary>Consume accumulated relative movement since the last call.</summary>
        public (int dx, int dy) TakeMovement()
        {
            int dx = Interlocked.Exchange(ref pendingDx, 0);
            int dy = Interlocked.Exchange(ref pendingDy, 0);
            return (dx, dy);
        }

        public int TakeWheel() => Interlocked.Exchange(ref pendingWheel, 0);

        /// <summary>Current physical cursor position in primary screen pixels (top-left origin, y down).</summary>
        public (int x, int y) CursorPos()
        {
            Native.POINT point;
            return Native.GetCursorPos(out point) ? (point.x, point.y) : (0, 0);
        }

        /// <summary>Primary screen size in pixels.</summary>
        public (int width, int height) ScreenSize()
        {
            int w = Native.GetSystemMetrics(0); // SM_CXSCREEN
            int h = Native.GetSystemMetrics(1); // SM_CYSCREEN
            return (w <= 0 ? 1 : w, h <= 0 ? 1 : h);
        }

        public void Dispose()
        {
            Stop();
        }

        private void PostAction(Action action)
        {
            if (thread == null || !running) return;
            pendingActions.Enqueue(action);
            // After the window exists, send a message *to the window*: DispatchMessageW
            // routes by hwnd, so thread-addressed (hwnd=NULL) messages would never reach
            // our wndproc. Before the window exists the pump has not started yet, so a
            // thread-addressed message is the only option.
            IntPtr targetHwnd = hwnd;
            if (targetHwnd != IntPtr.Zero)
            {
                Native.PostMessageW(targetHwnd, WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
            }
            else
            {
                Native.PostThreadMessageW(thread.ManagedThreadId, WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private void DrainPendingActions()
        {
            while (pendingActions.TryDequeue(out Action action))
            {
                try { action(); } catch { /* best effort */ }
            }
        }

        /// <summary>Diagnostic line into the dedicated mouse-aim log (best effort).</summary>
        private static void LogBoot(string msg)
        {
            try
            {
                NLog.LogManager.GetLogger("MouseAimDebug").Info("[MA] BOOT {0}", msg);
            }
            catch
            {
                // Logging failures must never affect capture startup
            }
        }

        private void ThreadMain()
        {
            try
            {
                IntPtr classNamePtr = Marshal.StringToHGlobalUni("DS4WMouseAimWndClass");
                try
                {
                    Native.WNDCLASSEX windowClass = new Native.WNDCLASSEX
                    {
                        cbSize = Marshal.SizeOf<Native.WNDCLASSEX>(),
                        lpfnWndProc = WndProcHandler,
                        hInstance = Native.GetModuleHandleW(null),
                        lpszClassName = classNamePtr
                    };

                    // Class may already exist if this thread is being recreated while a
                    // previous instance's class registration still lives (harmless either way).
                    ushort classAtom = Native.RegisterClassExW(ref windowClass);
                    LogBoot($"RegisterClassEx atom={classAtom} err={Marshal.GetLastWin32Error()} size={Marshal.SizeOf<Native.WNDCLASSEX>()}");

                    hwnd = Native.CreateWindowExW(0, "DS4WMouseAimWndClass", "DS4WMouseAim",
                        0x960000, // WS_OVERLAPPEDWINDOW (invisible message-only window anyway)
                        0, 0, 0, 0, HwndMessage, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

                    LogBoot($"CreateWindowEx hwnd={(hwnd != IntPtr.Zero ? "ok" : "NULL")} err={Marshal.GetLastWin32Error()}");
                }
                finally
                {
                    Marshal.FreeHGlobal(classNamePtr);
                }

                // One-shot registration diagnostics right after the window exists, so the
                // probe runs on this message thread with a valid hwnd (see RunRegProbe).
                RunRegProbe();

                // Global hotkey: Pause/Break toggles mouse-aim capture live (works even in games).
                bool hk = Native.RegisterHotKey(hwnd, HOTKEY_ID, HOTKEY_MOD_NOREPEAT, HOTKEY_VK_PAUSE);
                LogBoot($"RegisterHotKey Pause {(hk ? "ok" : "FAILED err=" + Marshal.GetLastWin32Error())}");

                wndInstanceRef = this;
            }
            catch (Exception ex)
            {
                // Window creation must not kill the whole app; log so the CAP/wnd fields
                // explain the failure later.
                LogBoot($"ThreadMain startup exception: {ex.GetType().Name}: {ex.Message}");
            }

            DrainPendingActions();
            readySignal.Set();

            Native.MSG message;
            while (running && Native.GetMessageW(out message, IntPtr.Zero, 0, 0) > 0)
            {
                Native.TranslateMessage(ref message);
                Native.DispatchMessageW(ref message);
            }

            DrainPendingActions();

            // Safety: if the message loop exits while capture was still on, make sure the
            // LL hook is released so it never outlives its pump.
            RemoveLlMouseHook();

            if (hwnd != IntPtr.Zero)
            {
                Native.UnregisterHotKey(hwnd, HOTKEY_ID);
                if (markHotkeyRegistered)
                {
                    Native.UnregisterHotKey(hwnd, HOTKEY_MARK_ID);
                    markHotkeyRegistered = false;
                }
                Native.DestroyWindow(hwnd);
                hwnd = IntPtr.Zero;
            }

            wndInstanceRef = null;
        }

        private static IntPtr HandleWindowMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_INPUT && wndInstanceRef != null)
            {
                Interlocked.Increment(ref wndInstanceRef.wmInputCount);
                wndInstanceRef.OnRawInput(lParam);
            }
            else if (msg == WM_APP + 1 && wndInstanceRef != null)
            {
                wndInstanceRef.DrainPendingActions();
            }
            else if (msg == WM_HOTKEY && wndInstanceRef != null && wParam.ToInt32() == HOTKEY_ID)
            {
                try { wndInstanceRef.HotkeyToggle(); } catch { /* toggle must never crash the pump */ }
            }
            else if (msg == WM_HOTKEY && wndInstanceRef != null && wParam.ToInt32() == HOTKEY_MARK_ID)
            {
                try { wndInstanceRef.MarkPressed?.Invoke(); } catch { /* must never crash the pump */ }
            }

            return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void OnRawInput(IntPtr rawInputHandle)
        {
            uint size = 0;
            uint headerSize = (uint)Marshal.SizeOf<Native.RAWINPUTHEADER>();
            // Must pass RID_INPUT (0x10000003). uiCommand=0 is invalid → size stays 0 and we
            // silently drop every WM_INPUT (seen as wmIn>>0 with rawMouse=0 forever).
            uint got = Native.GetRawInputData(rawInputHandle, RID_INPUT, IntPtr.Zero, ref size, headerSize);
            if (got == unchecked((uint)-1) || size == 0)
            {
                return;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                got = Native.GetRawInputData(rawInputHandle, RID_INPUT, buffer, ref size, headerSize);
                if (got == unchecked((uint)-1) || got != size)
                {
                    return;
                }

                Native.RAWINPUT rawInput = Marshal.PtrToStructure<Native.RAWINPUT>(buffer);
                if (rawInput.header.dwType != RIM_TYPEMOUSE) return;

                Native.RAWMOUSE mouse = rawInput.data.mouse;
                Interlocked.Increment(ref rawMouseCount);

                bool isAbs = (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0;
                if (isAbs) Interlocked.Increment(ref rawAbsCount);
                else Interlocked.Increment(ref rawRelCount);

                // First packets: dump flags/deltas so we can tell "nothing arrives" from
                // "arrives but wrong shape" without flooding the log forever.
                int left = Interlocked.Decrement(ref rawBootLogLeft);
                if (left >= 0)
                {
                    LogBoot($"RAW pkt#{20 - left} dwType={rawInput.header.dwType} usFlags=0x{mouse.usFlags:X4} dx={mouse.lLastX} dy={mouse.lLastY} btnF=0x{mouse.usButtonFlags:X4}{(isAbs ? " ABS" : " REL")}");
                }

                // R9p: stamp the delivery time so the LL hook knows Raw Input is live and
                // keeps re-anchoring instead of double-counting (any mouse report - movement,
                // buttons, wheel - proves the game/desktop still forwards to this window).
                Interlocked.Exchange(ref lastRawDeliveryMs, Environment.TickCount64);
                llMovesSinceRaw = 0;
                if (HookDiagnostics && !isAbs)
                {
                    Interlocked.Add(ref rawCountSum, Math.Abs((long)mouse.lLastX) + Math.Abs((long)mouse.lLastY));
                }

                // Relative movement packets (usFlags bit0 clear). Absolute tablets/pen use a
                // different coordinate space and must not feed pendingDx/Dy as deltas.
                if (!isAbs && (mouse.lLastX != 0 || mouse.lLastY != 0))
                {
                    Interlocked.Increment(ref rawEventCount);
                    Interlocked.Add(ref pendingDx, mouse.lLastX);
                    Interlocked.Add(ref pendingDy, mouse.lLastY);
                    PushEvent(mouse.lLastX, mouse.lLastY);   // the distance, always
                    lock (blendLock) blend.OnRawMove(Stopwatch.GetTimestamp(), mouse.lLastX, mouse.lLastY);
                }

                lock (this)
                {
                    if ((mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_DOWN) != 0) buttons |= ButtonLeft;
                    else if ((mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_UP) != 0) buttons &= unchecked((byte)~ButtonLeft);

                    if ((mouse.usButtonFlags & RI_MOUSE_RIGHT_BUTTON_DOWN) != 0) buttons |= ButtonRight;
                    else if ((mouse.usButtonFlags & RI_MOUSE_RIGHT_BUTTON_UP) != 0) buttons &= unchecked((byte)~ButtonRight);

                    if ((mouse.usButtonFlags & RI_MOUSE_MIDDLE_BUTTON_DOWN) != 0) buttons |= ButtonMiddle;
                    else if ((mouse.usButtonFlags & RI_MOUSE_MIDDLE_BUTTON_UP) != 0) buttons &= unchecked((byte)~ButtonMiddle);
                }

                if ((mouse.usButtonFlags & (RI_MOUSE_WHEEL | RI_MOUSE_HWHEEL)) != 0)
                {
                    Interlocked.Add(ref pendingWheel, unchecked((short)mouse.usButtonData));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static class Native
        {
            // MSDN: RIDEV_REMOVE=0x1, RIDEV_NOLEGACY=0x30, RIDEV_INPUTSINK=0x100.
            // RIDEV_NOLEGACY was wrongly 0x1 (same as REMOVE) → exclusive mode always failed err=87.
            public const uint RIDEV_REMOVE = 0x00000001;
            public const uint RIDEV_NOLEGACY = 0x00000030;
            public const uint RIDEV_INPUTSINK = 0x00000100;

            public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

            [StructLayout(LayoutKind.Sequential)]
            public struct WNDCLASSEX
            {
                public int cbSize;
                public uint style;
                public WndProcDelegate lpfnWndProc;
                public int cbClsExtra;
                public int cbWndExtra;
                public IntPtr hInstance;
                public IntPtr hIcon;
                public IntPtr hCursor;
                public IntPtr hbrBackground;
                // NUL-terminated Unicode pointer fields. Declaring these as string inside a
                // Sequential struct makes .NET marshal them as inline arrays (wrong native
                // layout) — must be IntPtr and filled via Marshal.StringToHGlobalUni.
                public IntPtr lpszMenuName;
                public IntPtr lpszClassName;
                public IntPtr hIconSm;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct MSG
            {
                public IntPtr hwnd;
                public uint message;
                public IntPtr wParam;
                public IntPtr lParam;
                public uint time;
                public int ptX;
                public int ptY;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct RAWINPUTHEADER
            {
                public uint dwType;
                public uint dwSize;
                public IntPtr hDevice;
                public IntPtr wParam;
            }

            // Native layout (winuser.h): USHORT usFlags; pad; union { ULONG ulButtons;
            // struct { USHORT usButtonFlags; USHORT usButtonData; } }; then ulRawButtons/X/Y/extra.
            // Sequential packing puts usButtonFlags at offset 2; the real union starts at 4.
            [StructLayout(LayoutKind.Explicit, Size = 24)]
            public struct RAWMOUSE
            {
                [FieldOffset(0)] public ushort usFlags;
                [FieldOffset(4)] public uint ulButtons;
                [FieldOffset(4)] public ushort usButtonFlags;
                [FieldOffset(6)] public ushort usButtonData;
                [FieldOffset(8)] public uint ulRawButtons;
                [FieldOffset(12)] public int lLastX;
                [FieldOffset(16)] public int lLastY;
                [FieldOffset(20)] public uint ulExtraInformation;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct RAWKEYBOARD
            {
                public ushort usFlags;
                public ushort usReserved;
                public byte VirtualKey;
                public byte ScanCode;
                public uint dwKeyFlags;
                public uint RepeatCount;
                public uint ulExtraInformation;
            }

            [StructLayout(LayoutKind.Explicit)]
            public struct RAWINPUTDATA
            {
                [FieldOffset(0)] public RAWMOUSE mouse;
                [FieldOffset(0)] public RAWKEYBOARD keyboard;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct RAWINPUT
            {
                public RAWINPUTHEADER header;
                public RAWINPUTDATA data;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct RAWINPUTDEVICE
            {
                public ushort usUsagePage;
                public ushort usUsage;
                public uint dwFlags;
                public IntPtr hwndTarget;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct POINT
            {
                public int x;
                public int y;
            }

            [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern ushort RegisterClassExW([In] ref WNDCLASSEX lpwcx);

            [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
                uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
                IntPtr hInstance, IntPtr lpParam);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool DestroyWindow(IntPtr hWnd);

            [DllImport("user32.dll")]
            public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

            [DllImport("user32.dll")]
            public static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool TranslateMessage([In] ref MSG lpMsg);

            [DllImport("user32.dll")]
            public static extern IntPtr DispatchMessageW([In] ref MSG lpMsg);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool PostThreadMessageW(int idThread, uint Msg, IntPtr wParam, IntPtr lParam);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr GetModuleHandleW(string lpModuleName);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, int cbSize);

            [DllImport("user32.dll")]
            public static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand,
                IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetCursorPos(out POINT lpPoint);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetPhysicalCursorPos(out POINT lpPoint);

            [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

            [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out int pvParam, uint fWinIni);

            [DllImport("user32.dll")]
            public static extern int GetSystemMetrics(int nIndex);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool IsWindow(IntPtr hWnd);

            [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
            public static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

            // ---- manual entry-point acquisition (P7 probe): lets us call RegisterRawInputDevices
            //      through a function pointer obtained directly from user32.dll, independent of
            //      the .NET P/Invoke resolution ----
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr LoadLibraryW(string lpLibFileName);

            [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
            public static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

            public delegate bool RawInputRegisterFunc(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, int cbSize);

            // ---- Plan B: low-level mouse hook ----
            public delegate IntPtr LLMouseProcDelegate(int nCode, IntPtr wParam, IntPtr lParam);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern IntPtr SetWindowsHookExW(int idHook, LLMouseProcDelegate lpfn, IntPtr hMod, uint dwThreadId);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool UnhookWindowsHookEx(IntPtr hhk);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

            /// <summary>Keeps a native-callback delegate alive against GC.</summary>
            public sealed class GCHandleHolder
            {
                private readonly GCHandle h;
                public GCHandleHolder(object target) { h = GCHandle.Alloc(target); }
                public void Release() { if (!h.IsAllocated) return; h.Free(); }
            }

            [DllImport("user32.dll")]
            public static extern IntPtr GetDesktopWindow();

            // ---- Toolhelp32 snapshot (probe: list processes + suspicious modules) ----
            [StructLayout(LayoutKind.Sequential)]
            public struct PROCESSENTRY32W
            {
                public uint dwSize;
                public uint cntUsage;
                public uint th32ProcessID;
                public IntPtr th32DefaultHeapID;
                public uint th32ModuleID;
                public uint cntThreads;
                public uint th32ParentProcessID;
                public int pcPriClassBase;
                public uint dwFlags;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
                public byte[] szExeFile;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct MODULEENTRY32W
            {
                public uint dwSize;
                public uint th32ModuleID;
                public uint th32ProcessID;
                public uint GlblcntUsage;
                public uint ProccntUsage;
                public IntPtr modBaseAddr;
                public uint modBaseSize;
                public IntPtr hModule;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
                public byte[] szModule;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
                public byte[] szExePath;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool Module32FirstW(IntPtr hSnapshot, uint th32ProcessID, ref MODULEENTRY32W lpme);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

            [DllImport("kernel32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CloseHandle(IntPtr hObject);
        }
    }
}
