// Remote pointers: every guest gets a coloured pointer of their own on the host's
// screen. Deadfire only understands one mouse, so a guest's click is replayed by
// briefly moving the real cursor to the guest's pointer, pressing the button
// there, and then handing the cursor back to the host. Clicks therefore take
// turns; pointers move freely at all times.
//
// Windows only (uses user32 to move the cursor and press buttons).

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Configuration;
using Game;
using Game.UI;
using SharedControl.Net;
using UnityEngine;

namespace SharedControl
{
    internal static class RemotePointers
    {
        // ---- config -------------------------------------------------------
        internal static ConfigEntry<bool> Listen;
        internal static ConfigEntry<int> Port;
        internal static ConfigEntry<string> SessionCode;
        internal static ConfigEntry<string> PublicAddress;
        internal static ConfigEntry<int> HostSeat;
        internal static ConfigEntry<string> AllowedKeys;
        internal static ConfigEntry<bool> RestoreHostCursor;
        internal static ConfigEntry<bool> LockHostMouseDuringGuestClick;
        internal static ConfigEntry<bool> RestrictTurnBasedClicks;
        internal static ConfigEntry<bool> FirstInterfaceClickOnlyTakesControl;
        internal static ConfigEntry<float> MaxHoldSeconds;
        internal static ConfigEntry<bool> ShowClickMarkers;

        // ---- native -------------------------------------------------------
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int max);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out RECT rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref POINT point);
        [DllImport("user32.dll")] private static extern bool GetClipCursor(out RECT rect);
        [DllImport("user32.dll")] private static extern bool ClipCursor(ref RECT rect);
        [DllImport("user32.dll", EntryPoint = "ClipCursor")] private static extern bool ClipCursorNone(IntPtr none);
        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);
        [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extraInfo);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();

        private const uint MouseLeftDown = 0x0002, MouseLeftUp = 0x0004, MouseRightDown = 0x0008, MouseRightUp = 0x0010;
        private const uint KeyUp = 0x0002;

        // ---- state --------------------------------------------------------
        private enum Phase { Idle, Settle, Replay, Release }

        private struct Marker
        {
            public float X, Y, Time;
            public int Seat;
            public string Text;
        }

        private const int Seats = SharedControlPlugin.MaxSeats + 1;

        private static PointerServer s_server;
        private static string s_serverCode;
        private static int s_serverPort;
        private static bool s_nativeBroken;

        private static readonly List<PointerEvent> s_incoming = new List<PointerEvent>();
        private static readonly Queue<PointerEvent>[] s_queues = NewQueues();
        private static readonly List<int>[] s_keysDown = NewKeyLists();
        private static int[] s_allowedKeys = new int[0];
        private static string s_allowedKeysSource;

        private static Phase s_phase = Phase.Idle;
        private static int s_owner;            // seat whose click is being replayed
        private static int s_frames;
        private static bool s_switchedSeat;
        private static bool s_swallow;
        private static int s_swallowMask;
        private static bool s_warpedForEvent;
        private static int s_buttonsDown;      // buttons we are currently holding for the owner
        private static float s_holdStarted;
        private static float s_replayStarted;
        private static POINT s_savedCursor;
        private static bool s_haveSavedCursor;
        private static RECT s_savedClip;
        private static bool s_haveSavedClip;
        private static bool s_clipped;
        private static float s_lastReplayEnd = -10f;
        private static IntPtr s_gameWindow = IntPtr.Zero;
        private static IntPtr s_rejectedWindow = IntPtr.Zero;
        private static readonly StringBuilder s_className = new StringBuilder(64);

        // diagnostics
        private static readonly string[] s_outcome = new string[Seats];
        private static readonly float[] s_outcomeAt = new float[Seats];
        private static readonly long[] s_packetsAtSample = new long[Seats];
        private static readonly int[] s_rate = new int[Seats];
        private static readonly bool[] s_wasConnected = new bool[Seats];
        private static float s_nextSample;
        private static readonly List<Marker> s_markers = new List<Marker>();
        private static List<string> s_addresses;
        private static int s_copiedSeat;
        private static float s_copiedAt = -100f;

        private static Texture2D s_pointerTexture;
        private static Texture2D s_ringTexture;
        private static GUIStyle s_nameStyle;

        private static Queue<PointerEvent>[] NewQueues()
        {
            Queue<PointerEvent>[] q = new Queue<PointerEvent>[Seats];
            for (int i = 0; i < q.Length; i++)
            {
                q[i] = new Queue<PointerEvent>();
            }
            return q;
        }

        private static List<int>[] NewKeyLists()
        {
            List<int>[] l = new List<int>[Seats];
            for (int i = 0; i < l.Length; i++)
            {
                l[i] = new List<int>();
            }
            return l;
        }

        internal static bool Active
        {
            get { return s_server != null && s_server.Running; }
        }

        internal static bool Busy
        {
            get
            {
                if (s_phase != Phase.Idle)
                {
                    return true;
                }
                for (int i = 0; i < s_queues.Length; i++)
                {
                    if (s_queues[i].Count > 0)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        internal static bool TryGetPointer(int seat, out float x, out float y, out bool visible)
        {
            x = 0f;
            y = 0f;
            visible = false;
            return s_server != null && s_server.TryGetPointer(seat, out x, out y, out visible);
        }

        internal static string LastOutcome(int seat)
        {
            return seat > 0 && seat < Seats && s_outcome[seat] != null ? s_outcome[seat] : "nothing recorded";
        }

        /// <summary>A guest seat nobody is connected to, or 0.</summary>
        internal static int FreeGuestSeat()
        {
            if (s_server == null)
            {
                return 0;
            }
            for (int seat = SharedControlPlugin.SeatCount.Value; seat >= 1; seat--)
            {
                if (seat != HostSeat.Value && !s_server.GetStats(seat).Connected)
                {
                    return seat;
                }
            }
            return 0;
        }

        internal static void Bind(ConfigFile config)
        {
            Listen = config.Bind("Remote", "Listen", false,
                "Accept remote pointers from the companion app. Off until you switch it on (also possible from the F7 panel).");
            Port = config.Bind("Remote", "Port", Wire.DefaultPort,
                new ConfigDescription("UDP port guests connect to.", new AcceptableValueRange<int>(1024, 65535)));
            SessionCode = config.Bind("Remote", "SessionCode", "",
                "Guests must know this code (it is part of the invite). Generated on first run; change it to shut old invites out.");
            PublicAddress = config.Bind("Remote", "PublicAddress", "",
                "Only if guests reach you through a forwarded port: your public IP address or host name. It is added to invites.");
            HostSeat = config.Bind("Remote", "HostSeat", 1,
                new ConfigDescription("Which player the person at this PC is.", new AcceptableValueRange<int>(1, SharedControlPlugin.MaxSeats)));
            AllowedKeys = config.Bind("Remote", "AllowedKeys", "Space, Tab",
                "Keys guests may press on this PC, comma separated (Space, Tab, Escape, Enter, A-Z, 0-9, F1-F12, Left, Right, Up, Down, Shift, Ctrl, Alt).");
            RestoreHostCursor = config.Bind("Remote", "RestoreHostCursor", true,
                "Put the host's cursor back where it was after a guest's click.");
            LockHostMouseDuringGuestClick = config.Bind("Remote", "LockHostMouseDuringGuestClick", true,
                "Hold the real cursor still for the fraction of a second a guest's click takes, so the host's hand cannot nudge it off target.");
            RestrictTurnBasedClicks = config.Bind("Remote", "RestrictTurnBasedClicks", true,
                "Turn-based mode: ignore guest clicks during another player's character's turn.");
            FirstInterfaceClickOnlyTakesControl = config.Bind("Remote", "FirstInterfaceClickOnlyTakesControl", true,
                "When control passes to a guest, their first click on the interface only brings up their own action bar instead of pressing whatever was under the pointer.");
            MaxHoldSeconds = config.Bind("Remote", "MaxHoldSeconds", 6f,
                "A guest's held button is released after this long so the host is never locked out of the mouse.");
            ShowClickMarkers = config.Bind("Display", "ShowClickMarkers", true,
                "Show a ring in the player's colour where a guest's click landed, with a note when it was not carried out.");

            string code = SessionCode.Value == null ? "" : SessionCode.Value.Trim();
            if (!ValidCode(code))
            {
                SessionCode.Value = NewCode();
            }
        }

        private static bool ValidCode(string code)
        {
            if (string.IsNullOrEmpty(code) || code.Length < 4 || code.Length > 32)
            {
                return false;
            }
            for (int i = 0; i < code.Length; i++)
            {
                if (!(code[i] < 128 && char.IsLetterOrDigit(code[i])))
                {
                    return false; // spaces or symbols would break the invite and the wire format
                }
            }
            return true;
        }

        private static string NewCode()
        {
            const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            byte[] bytes = new byte[8];
            new System.Security.Cryptography.RNGCryptoServiceProvider().GetBytes(bytes);
            char[] code = new char[bytes.Length];
            for (int i = 0; i < bytes.Length; i++)
            {
                code[i] = alphabet[bytes[i] % alphabet.Length];
            }
            return new string(code);
        }

        internal static void Shutdown()
        {
            ReleaseEverything();
            if (s_server != null)
            {
                s_server.Stop();
                s_server = null;
            }
        }

        private static void Outcome(int seat, string text)
        {
            if (seat > 0 && seat < Seats)
            {
                s_outcome[seat] = text;
                s_outcomeAt[seat] = Time.unscaledTime;
            }
        }

        private static void AddMarker(int seat, float x, float y, string text)
        {
            if (!ShowClickMarkers.Value)
            {
                return;
            }
            if (s_markers.Count >= 12)
            {
                s_markers.RemoveAt(0);
            }
            Marker m = new Marker();
            m.Seat = seat;
            m.X = x;
            m.Y = y;
            m.Text = text;
            m.Time = Time.unscaledTime;
            s_markers.Add(m);
        }

        // ==================================================================
        //  Per-frame work (game thread)
        // ==================================================================

        internal static void Tick(bool inGame)
        {
            bool wanted = SharedControlPlugin.Enabled.Value && Listen.Value && !s_nativeBroken;
            if (!wanted)
            {
                if (s_server != null)
                {
                    Shutdown();
                }
                return;
            }

            string code = SessionCode.Value == null ? "" : SessionCode.Value.Trim();
            if (!ValidCode(code))
            {
                SessionCode.Value = NewCode(); // someone edited the config into something unusable
                code = SessionCode.Value;
            }
            if (s_server == null || s_serverPort != Port.Value || s_serverCode != code)
            {
                Shutdown();
                s_serverPort = Port.Value;
                s_serverCode = code;
                s_server = new PointerServer(Port.Value, code, SharedControlPlugin.MaxSeats);
                s_server.Start();
                if (s_server.Running)
                {
                    SharedControlPlugin.Log.LogInfo("Remote pointers: listening on UDP port " + Port.Value + ".");
                }
                else
                {
                    SharedControlPlugin.Log.LogError("Remote pointers: could not open UDP port " + Port.Value + ": " + s_server.LastError);
                }
            }
            if (!s_server.Running)
            {
                return;
            }

            if (s_allowedKeysSource != AllowedKeys.Value)
            {
                s_allowedKeysSource = AllowedKeys.Value;
                s_allowedKeys = KeyNames.ParseList(s_allowedKeysSource);
            }

            s_server.SetHostInfo(Screen.width, Screen.height, SharedControlPlugin.ActiveSeat,
                SharedControlPlugin.SeatCount.Value, HostSeat.Value);

            Sample();

            s_incoming.Clear();
            s_server.Drain(s_incoming);

            try
            {
                bool focused = UpdateGameWindow();
                bool canAct = inGame && focused;

                for (int i = 0; i < s_incoming.Count; i++)
                {
                    PointerEvent e = s_incoming[i];
                    if (e.Kind == PointerEvent.Key)
                    {
                        HandleKey(e, canAct);
                    }
                    else if (canAct || s_phase != Phase.Idle)
                    {
                        s_queues[e.Seat].Enqueue(e);
                    }
                    else if (e.Down)
                    {
                        string why = !inGame ? "no save loaded" : "game window not in front";
                        Outcome(e.Seat, "ignored (" + why + ")");
                        AddMarker(e.Seat, e.X, e.Y, why);
                    }
                }

                if (!canAct && s_phase != Phase.Idle)
                {
                    AbortReplay();
                }
                else if (canAct)
                {
                    if (s_phase != Phase.Idle && Time.unscaledTime - s_replayStarted > MaxHoldSeconds.Value + 4f)
                    {
                        Outcome(s_owner, "cancelled (took too long)");
                        AbortReplay(); // nothing may keep the host's mouse for long
                    }
                    StepReplay();
                    DetectHostClick();
                }
            }
            catch (EntryPointNotFoundException e)
            {
                Disable(e);
            }
            catch (DllNotFoundException e)
            {
                Disable(e);
            }
        }

        /// <summary>Once a second: update rates, log guests coming and going.</summary>
        private static void Sample()
        {
            if (Time.unscaledTime < s_nextSample)
            {
                return;
            }
            s_nextSample = Time.unscaledTime + 1f;
            for (int seat = 1; seat < Seats; seat++)
            {
                SeatStats stats = s_server.GetStats(seat);
                s_rate[seat] = (int)Math.Max(0, stats.Packets - s_packetsAtSample[seat]);
                s_packetsAtSample[seat] = stats.Packets;
                if (stats.Connected != s_wasConnected[seat])
                {
                    s_wasConnected[seat] = stats.Connected;
                    SharedControlPlugin.Log.LogInfo("Remote pointers: " + SharedControlPlugin.SeatLabel(seat) +
                        (stats.Connected ? " connected from " + stats.Address : " disconnected") + ".");
                }
            }
        }

        private static void Disable(Exception e)
        {
            s_nativeBroken = true;
            SharedControlPlugin.Log.LogError("Remote pointers need Windows (user32). Switched off: " + e.Message);
        }

        /// <summary>True when the game window is the one the host is looking at.</summary>
        private static bool UpdateGameWindow()
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
            {
                return false;
            }
            if (foreground == s_gameWindow)
            {
                return true;
            }
            if (foreground == s_rejectedWindow)
            {
                return false;
            }
            uint pid;
            GetWindowThreadProcessId(foreground, out pid);
            if (pid != GetCurrentProcessId())
            {
                return false;
            }
            // The BepInEx console (if enabled) also belongs to this process, and clicks
            // must never be replayed into it.
            s_className.Length = 0;
            int length = GetClassName(foreground, s_className, 64);
            string className = length > 0 ? s_className.ToString() : "";
            if (className.IndexOf("Console", StringComparison.OrdinalIgnoreCase) >= 0 ||
                className.StartsWith("CASCADIA", StringComparison.OrdinalIgnoreCase))
            {
                s_rejectedWindow = foreground;
                return false;
            }
            s_gameWindow = foreground;
            return true;
        }

        private static bool Warp(float x, float y)
        {
            RECT client;
            if (s_gameWindow == IntPtr.Zero || !GetClientRect(s_gameWindow, out client))
            {
                return false;
            }
            int width = client.Right - client.Left;
            int height = client.Bottom - client.Top;
            if (width <= 0 || height <= 0)
            {
                return false;
            }
            // Keep a pixel away from the edges: the very edge makes the camera scroll.
            POINT point;
            point.X = Mathf.Clamp(Mathf.RoundToInt(x * width), 2, Math.Max(2, width - 3));
            point.Y = Mathf.Clamp(Mathf.RoundToInt(y * height), 2, Math.Max(2, height - 3));
            ClientToScreen(s_gameWindow, ref point);
            if (LockHostMouseDuringGuestClick.Value)
            {
                RECT pin;
                pin.Left = point.X;
                pin.Top = point.Y;
                pin.Right = point.X + 1;
                pin.Bottom = point.Y + 1;
                if (ClipCursor(ref pin))
                {
                    s_clipped = true;
                }
            }
            return SetCursorPos(point.X, point.Y);
        }

        private static void Unclip()
        {
            if (!s_clipped)
            {
                return;
            }
            s_clipped = false;
            try
            {
                if (!s_haveSavedClip || !ClipCursor(ref s_savedClip))
                {
                    ClipCursorNone(IntPtr.Zero);
                }
            }
            catch (Exception)
            {
            }
        }

        private static void PressButton(int button, bool down)
        {
            uint flag = button == 0 ? (down ? MouseLeftDown : MouseLeftUp) : (down ? MouseRightDown : MouseRightUp);
            mouse_event(flag, 0, 0, 0, UIntPtr.Zero);
            if (down)
            {
                if (s_buttonsDown == 0)
                {
                    s_holdStarted = Time.unscaledTime;
                }
                s_buttonsDown |= 1 << button;
            }
            else
            {
                s_buttonsDown &= ~(1 << button);
            }
        }

        private static void ReleaseButtons()
        {
            for (int b = 0; b < 2; b++)
            {
                if ((s_buttonsDown & (1 << b)) != 0)
                {
                    PressButton(b, false);
                }
            }
        }

        private static void HandleKey(PointerEvent e, bool canAct)
        {
            List<int> held = s_keysDown[e.Seat];
            if (e.Down)
            {
                if (held.Contains(e.Code))
                {
                    return;
                }
                if (Array.IndexOf(s_allowedKeys, e.Code) < 0)
                {
                    Outcome(e.Seat, "key not in AllowedKeys");
                    return;
                }
                if (!canAct)
                {
                    return;
                }
                held.Add(e.Code);
                keybd_event((byte)e.Code, (byte)MapVirtualKey((uint)e.Code, 0), 0, UIntPtr.Zero);
                Outcome(e.Seat, "pressed a key");
            }
            else if (held.Remove(e.Code))
            {
                keybd_event((byte)e.Code, (byte)MapVirtualKey((uint)e.Code, 0), KeyUp, UIntPtr.Zero);
            }
        }

        private static void ReleaseEverything()
        {
            try
            {
                ReleaseButtons();
                for (int seat = 0; seat < s_keysDown.Length; seat++)
                {
                    for (int i = 0; i < s_keysDown[seat].Count; i++)
                    {
                        int vk = s_keysDown[seat][i];
                        keybd_event((byte)vk, (byte)MapVirtualKey((uint)vk, 0), KeyUp, UIntPtr.Zero);
                    }
                    s_keysDown[seat].Clear();
                }
            }
            catch (Exception)
            {
            }
            Unclip();
            s_buttonsDown = 0;
            for (int i = 0; i < s_queues.Length; i++)
            {
                s_queues[i].Clear();
            }
            s_phase = Phase.Idle;
        }

        private static void AbortReplay()
        {
            ReleaseButtons();
            Unclip();
            for (int i = 0; i < s_queues.Length; i++)
            {
                s_queues[i].Clear();
            }
            s_phase = Phase.Idle;
            s_lastReplayEnd = Time.unscaledTime;
        }

        /// <summary>Turn-based combat: only the owner of the acting character may click.</summary>
        private static bool BlockedByTurnOrder(int seat)
        {
            if (!RestrictTurnBasedClicks.Value)
            {
                return false;
            }
            if (!TacticalModeManager.IsTacticalModeEnabled || !TacticalModeManager.IsInTacticalCombat())
            {
                return false;
            }
            int owner = SharedControlPlugin.CurrentTurnOwnerSeat();
            return owner != 0 && owner != seat;
        }

        private static void StepReplay()
        {
            switch (s_phase)
            {
                case Phase.Idle:
                {
                    // Oldest pending press across all guests goes first.
                    int next = 0;
                    long best = long.MaxValue;
                    for (int seat = 1; seat < s_queues.Length; seat++)
                    {
                        Queue<PointerEvent> queue = s_queues[seat];
                        while (queue.Count > 0)
                        {
                            PointerEvent head = queue.Peek();
                            if (!head.Down)
                            {
                                queue.Dequeue(); // a release with no press before it
                                continue;
                            }
                            if (BlockedByTurnOrder(seat))
                            {
                                queue.Dequeue();
                                Outcome(seat, "ignored (not this player's turn)");
                                AddMarker(seat, head.X, head.Y, "not your turn");
                                continue;
                            }
                            break;
                        }
                        if (queue.Count > 0 && queue.Peek().Order < best)
                        {
                            best = queue.Peek().Order;
                            next = seat;
                        }
                    }
                    if (next == 0)
                    {
                        return;
                    }

                    s_owner = next;
                    s_replayStarted = Time.unscaledTime;
                    s_haveSavedCursor = GetCursorPos(out s_savedCursor);
                    s_haveSavedClip = GetClipCursor(out s_savedClip);
                    s_switchedSeat = false;
                    if (SharedControlPlugin.ActiveSeat != 0 && SharedControlPlugin.ActiveSeat != next)
                    {
                        s_switchedSeat = true;
                        SharedControlPlugin.SetSeat(next, false);
                    }
                    PointerEvent first = s_queues[next].Peek();
                    Warp(first.X, first.Y);
                    s_swallow = false;
                    s_swallowMask = 0;
                    s_warpedForEvent = true;
                    s_frames = 3; // let the game notice the new cursor position and selection
                    s_phase = Phase.Settle;
                    break;
                }

                case Phase.Settle:
                {
                    Queue<PointerEvent> queue = s_queues[s_owner];
                    if (queue.Count == 0)
                    {
                        s_phase = Phase.Release;
                        s_frames = 1;
                        break;
                    }
                    PointerEvent first = queue.Peek();
                    Warp(first.X, first.Y);
                    if (--s_frames > 0)
                    {
                        break;
                    }
                    if (s_switchedSeat && FirstInterfaceClickOnlyTakesControl.Value && InGameUIManager.MouseOverUI)
                    {
                        s_swallow = true;
                        Outcome(s_owner, "took control (interface click not pressed)");
                        AddMarker(s_owner, first.X, first.Y, "your turn - click again");
                    }
                    s_phase = Phase.Replay;
                    break;
                }

                case Phase.Replay:
                {
                    Queue<PointerEvent> queue = s_queues[s_owner];

                    if (s_swallow)
                    {
                        while (queue.Count > 0)
                        {
                            PointerEvent skipped = queue.Dequeue();
                            if (skipped.Down)
                            {
                                s_swallowMask |= 1 << skipped.Code;
                            }
                            else
                            {
                                s_swallowMask &= ~(1 << skipped.Code);
                            }
                        }
                        if (s_swallowMask == 0)
                        {
                            s_phase = Phase.Release;
                            s_frames = 1;
                        }
                        break;
                    }

                    if (queue.Count == 0)
                    {
                        if (s_buttonsDown == 0)
                        {
                            s_phase = Phase.Release;
                            s_frames = 2;
                            break;
                        }
                        // Button held: the real cursor follows the guest (drag-select, sliders).
                        float x, y;
                        bool visible;
                        if (s_server.TryGetPointer(s_owner, out x, out y, out visible) && visible)
                        {
                            Warp(x, y);
                        }
                        if (Time.unscaledTime - s_holdStarted > MaxHoldSeconds.Value)
                        {
                            ReleaseButtons();
                            Outcome(s_owner, "button released after " + MaxHoldSeconds.Value.ToString("0") + " s (MaxHoldSeconds)");
                        }
                        break;
                    }

                    PointerEvent e = queue.Peek();
                    if (!s_warpedForEvent)
                    {
                        Warp(e.X, e.Y);          // move this frame ...
                        s_warpedForEvent = true;
                        break;
                    }
                    queue.Dequeue();             // ... press or release on the next
                    s_warpedForEvent = false;
                    bool held = (s_buttonsDown & (1 << e.Code)) != 0;
                    if (e.Down != held)
                    {
                        Warp(e.X, e.Y);          // again, in case anything moved it meanwhile
                        PressButton(e.Code, e.Down);
                        if (e.Down)
                        {
                            Outcome(s_owner, e.Code == 0 ? "left click" : "right click");
                            AddMarker(s_owner, e.X, e.Y, null);
                        }
                    }
                    break;
                }

                case Phase.Release:
                {
                    if (--s_frames > 0)
                    {
                        break;
                    }
                    Unclip();
                    if (RestoreHostCursor.Value && s_haveSavedCursor)
                    {
                        SetCursorPos(s_savedCursor.X, s_savedCursor.Y);
                    }
                    s_phase = Phase.Idle;
                    s_lastReplayEnd = Time.unscaledTime;
                    break;
                }
            }
        }

        /// <summary>A real click at this PC gives control back to the host's seat.</summary>
        private static void DetectHostClick()
        {
            if (s_phase != Phase.Idle || Time.unscaledTime - s_lastReplayEnd < 0.2f)
            {
                return;
            }
            int active = SharedControlPlugin.ActiveSeat;
            if (active == 0 || active == HostSeat.Value || HostSeat.Value > SharedControlPlugin.SeatCount.Value)
            {
                return;
            }
            if (Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1))
            {
                SharedControlPlugin.SetSeat(HostSeat.Value, false);
            }
        }

        // ==================================================================
        //  Drawing
        // ==================================================================

        private static readonly Vector2[] ArrowShape =
        {
            new Vector2(1, 1), new Vector2(1, 23), new Vector2(7, 18), new Vector2(11, 27),
            new Vector2(15, 25), new Vector2(11, 17), new Vector2(18, 17),
        };

        private static bool InsideArrow(float x, float y)
        {
            bool inside = false;
            for (int i = 0, j = ArrowShape.Length - 1; i < ArrowShape.Length; j = i++)
            {
                Vector2 a = ArrowShape[i];
                Vector2 b = ArrowShape[j];
                if ((a.y > y) != (b.y > y) && x < (b.x - a.x) * (y - a.y) / (b.y - a.y) + a.x)
                {
                    inside = !inside;
                }
            }
            return inside;
        }

        private static void EnsureGraphics()
        {
            if (s_pointerTexture != null && s_ringTexture != null && s_nameStyle != null)
            {
                return;
            }
            const int w = 20, h = 29;
            s_pointerTexture = new Texture2D(w, h, TextureFormat.ARGB32, false);
            s_pointerTexture.hideFlags = HideFlags.HideAndDontSave;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    bool inside = InsideArrow(x + 0.5f, y + 0.5f);
                    bool edge = inside && !(InsideArrow(x - 1f, y + 0.5f) && InsideArrow(x + 2f, y + 0.5f) &&
                                            InsideArrow(x + 0.5f, y - 1f) && InsideArrow(x + 0.5f, y + 2f));
                    Color c = !inside ? new Color(0, 0, 0, 0) : (edge ? Color.black : Color.white);
                    s_pointerTexture.SetPixel(x, h - 1 - y, c); // textures are stored bottom-up
                }
            }
            s_pointerTexture.Apply();

            const int r = 64;
            s_ringTexture = new Texture2D(r, r, TextureFormat.ARGB32, false);
            s_ringTexture.hideFlags = HideFlags.HideAndDontSave;
            for (int y = 0; y < r; y++)
            {
                for (int x = 0; x < r; x++)
                {
                    float d = Mathf.Sqrt((x - 31.5f) * (x - 31.5f) + (y - 31.5f) * (y - 31.5f));
                    float a = Mathf.Clamp01(1f - Mathf.Abs(d - 27f) / 3f);
                    s_ringTexture.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            s_ringTexture.Apply();

            s_nameStyle = new GUIStyle(GUI.skin.label);
            s_nameStyle.fontSize = 13;
            s_nameStyle.fontStyle = FontStyle.Bold;
        }

        private static void ShadowLabel(Rect rect, string text, Color color)
        {
            GUI.color = new Color(0f, 0f, 0f, color.a);
            GUI.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), text, s_nameStyle);
            GUI.color = color;
            GUI.Label(rect, text, s_nameStyle);
        }

        /// <summary>Draws click markers and every connected guest's pointer. Call with GUI.matrix at identity.</summary>
        internal static void Draw(Color[] seatColors)
        {
            if (!Active)
            {
                return;
            }
            EnsureGraphics();
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            Color oldColor = GUI.color;
            s_nameStyle.fontSize = Mathf.RoundToInt(13 * scale);

            for (int i = s_markers.Count - 1; i >= 0; i--)
            {
                Marker m = s_markers[i];
                float age = Time.unscaledTime - m.Time;
                float life = m.Text == null ? 0.7f : 1.8f;
                if (age > life)
                {
                    s_markers.RemoveAt(i);
                    continue;
                }
                float t = age / life;
                Color c = seatColors[Mathf.Clamp(m.Seat, 0, seatColors.Length - 1)];
                c.a = 1f - t;
                float size = (m.Text == null ? Mathf.Lerp(14f, 46f, t) : 30f) * scale;
                float mx = m.X * Screen.width;
                float my = m.Y * Screen.height;
                GUI.color = c;
                GUI.DrawTexture(new Rect(mx - size / 2f, my - size / 2f, size, size), s_ringTexture);
                if (m.Text != null)
                {
                    ShadowLabel(new Rect(mx + 20f * scale, my - 26f * scale, 320f * scale, 22f * scale), m.Text, c);
                }
            }

            for (int seat = 1; seat <= SharedControlPlugin.SeatCount.Value; seat++)
            {
                float x, y;
                bool visible;
                if (!s_server.TryGetPointer(seat, out x, out y, out visible) || !visible)
                {
                    continue;
                }
                float px = x * Screen.width;
                float py = y * Screen.height;
                GUI.color = seatColors[seat];
                GUI.DrawTexture(new Rect(px, py, s_pointerTexture.width * scale, s_pointerTexture.height * scale), s_pointerTexture);
                ShadowLabel(new Rect(px + 20f * scale, py + 14f * scale, 220f * scale, 22f * scale),
                    SharedControlPlugin.SeatLabel(seat), seatColors[seat]);
            }
            GUI.color = oldColor;
        }

        // ==================================================================
        //  Panel: invites and diagnostics
        // ==================================================================

        private static string BuildInvite(int seat)
        {
            if (s_addresses == null)
            {
                s_addresses = LocalAddresses.Find();
            }
            List<string> hosts = new List<string>();
            string publicAddress = PublicAddress.Value == null ? "" : PublicAddress.Value.Trim();
            if (publicAddress.Length > 0 && publicAddress.IndexOf(' ') < 0 && publicAddress.IndexOf(',') < 0 && publicAddress.IndexOf('|') < 0)
            {
                hosts.Add(publicAddress);
            }
            for (int i = 0; i < s_addresses.Count && hosts.Count < 6; i++)
            {
                if (!hosts.Contains(s_addresses[i]))
                {
                    hosts.Add(s_addresses[i]);
                }
            }
            Invite invite = new Invite();
            invite.Hosts = hosts.ToArray();
            invite.Port = Port.Value;
            invite.Code = SessionCode.Value.Trim();
            invite.Seat = seat;
            return hosts.Count == 0 ? null : invite.Format();
        }

        /// <summary>The "Remote pointers" block of the F7 panel.</summary>
        internal static void DrawPanelSection()
        {
            GUILayout.Space(6f);
            GUILayout.Label("Remote pointers");
            if (s_nativeBroken)
            {
                GUILayout.Label("Not available on this system (Windows only).");
                return;
            }
            Listen.Value = GUILayout.Toggle(Listen.Value, " Accept guests (UDP port " + Port.Value + ")");
            if (!Listen.Value)
            {
                return;
            }
            if (s_server == null)
            {
                GUILayout.Label("Starting ...");
                return;
            }
            if (!s_server.Running)
            {
                GUILayout.Label("Could not open the port: " + s_server.LastError);
                GUILayout.Label("Another program may be using it. Change Port in the config file.");
                return;
            }

            if (s_addresses == null)
            {
                s_addresses = LocalAddresses.Find();
            }
            GUILayout.BeginHorizontal();
            string publicAddress = PublicAddress.Value == null ? "" : PublicAddress.Value.Trim();
            GUILayout.Label("Invites contain: " + (publicAddress.Length > 0 ? publicAddress + ", " : "") +
                            (s_addresses.Count > 0 ? string.Join(", ", s_addresses.ToArray()) : "(no network address found)"));
            if (GUILayout.Button("Refresh", GUILayout.Width(70f)))
            {
                s_addresses = LocalAddresses.Find();
            }
            GUILayout.EndHorizontal();
            if (publicAddress.Length == 0)
            {
                GUILayout.Label("Guests outside your network or virtual network also need PublicAddress set in the config.");
            }

            bool turnBased = TacticalModeManager.IsTacticalModeEnabled;
            for (int seat = 1; seat <= SharedControlPlugin.SeatCount.Value; seat++)
            {
                if (seat == HostSeat.Value)
                {
                    continue;
                }
                SeatStats stats = s_server.GetStats(seat);
                GUILayout.BeginHorizontal();
                string line = SharedControlPlugin.SeatLabel(seat) + ": ";
                if (stats.Connected)
                {
                    line += "connected, " + (stats.PingMs >= 0 ? "ping " + stats.PingMs + " ms" : "ping ?") + ", " +
                            s_rate[seat] + " updates/s, pointer " + (stats.Visible ? "on" : "off (not over their stream)");
                }
                else
                {
                    line += "waiting";
                }
                GUILayout.Label(line);
                bool justCopied = s_copiedSeat == seat && Time.unscaledTime - s_copiedAt < 3f;
                if (GUILayout.Button(justCopied ? "Copied - paste it to them" : "Copy invite", GUILayout.Width(190f)))
                {
                    string invite = BuildInvite(seat);
                    if (invite != null)
                    {
                        GUIUtility.systemCopyBuffer = invite;
                        s_copiedSeat = seat;
                        s_copiedAt = Time.unscaledTime;
                    }
                }
                GUILayout.EndHorizontal();

                if (stats.Connected)
                {
                    string detail = "    from " + stats.Address;
                    if (s_outcome[seat] != null)
                    {
                        detail += "   last: " + s_outcome[seat] + ", " + Mathf.RoundToInt(Time.unscaledTime - s_outcomeAt[seat]) + " s ago";
                    }
                    GUILayout.Label(detail);
                    if (stats.PingMs > 150)
                    {
                        GUILayout.Label("    High ping: their clicks will feel late.");
                    }
                }
                if (!turnBased && !SharedControlPlugin.SeatHasAssignment(seat))
                {
                    GUILayout.Label("    No characters assigned yet: this player can currently select anyone.");
                }
            }

            if (s_server.RejectedPackets > 0)
            {
                GUILayout.Label("Rejected updates: " + s_server.RejectedPackets + " (wrong code, wrong player number, or a seat already in use)");
            }
            if (s_server.LastError != null)
            {
                GUILayout.Label("Network warning: " + s_server.LastError);
            }
            GUILayout.Label("The invite is a password for this session. Send it privately.");
        }
    }
}
