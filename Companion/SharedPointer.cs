// Shared Pointer - the guest side of the Shared Control mod for Deadfire.
//
// Run this on the guest's PC next to any stream of the host's game (Parsec,
// Steam Remote Play Together, Discord screen share ...). It sends where your
// mouse is over the stream, your left/right clicks and a few allowed keys to the
// host, where the mod shows your own pointer and replays your clicks.
//
// It only reads the mouse and the listed keys while the stream window is in
// front, and only talks to the host addresses in the invite you paste.
//
// Build it yourself (any Windows PC, no install needed):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /out:SharedPointer.exe SharedPointer.cs ..\Shared\Protocol.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using SharedControl.Net;

namespace SharedControl.Companion
{
    internal static class Program
    {
        private const string Version = "0.3.0";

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

        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out RECT rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref POINT point);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
        [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
        [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);
        [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
        [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr handle, uint mode);

        private const int VkLeftButton = 0x01, VkRightButton = 0x02, VkShift = 0x10, VkControl = 0x11;
        private const int VkF8 = 0x77, VkF9 = 0x78, VkF10 = 0x79, VkF11 = 0x7A;
        private const int SmSwapButton = 23;
        private const uint CfUnicodeText = 13;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static bool Held(int vk)
        {
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        // Stream viewers this app recognises by process name, so it can lock on by itself.
        private static readonly string[][] KnownStreams =
        {
            new[] { "parsecd", "Parsec" },
            new[] { "streaming_client", "Steam Remote Play" },
            new[] { "moonlight", "Moonlight" },
            new[] { "discord", "Discord" },
            new[] { "discordptb", "Discord" },
            new[] { "discordcanary", "Discord" },
        };

        // ---- settings -----------------------------------------------------
        private static string[] s_hosts = new string[0];
        private static int s_port = Wire.DefaultPort;
        private static string s_code = "";
        private static int s_seat = 2;
        private static string s_keys = "Space, Tab";
        // where the game picture sits inside the stream window, as fractions of the window (0..1)
        private static bool s_havePicture;
        private static double s_picLeft, s_picTop, s_picRight, s_picBottom;

        private static string SettingsPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SharedPointer.ini"); }
        }

        private static void LoadSettings()
        {
            if (!File.Exists(SettingsPath))
            {
                return;
            }
            foreach (string raw in File.ReadAllLines(SettingsPath))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.StartsWith("#") || eq <= 0)
                {
                    continue;
                }
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string value = line.Substring(eq + 1).Trim();
                int number;
                switch (key)
                {
                    case "host":
                        List<string> hosts = new List<string>();
                        foreach (string h in value.Split(','))
                        {
                            if (h.Trim().Length > 0)
                            {
                                hosts.Add(h.Trim());
                            }
                        }
                        s_hosts = hosts.ToArray();
                        break;
                    case "code": s_code = value; break;
                    case "keys": s_keys = value; break;
                    case "port": if (int.TryParse(value, NumberStyles.None, Inv, out number)) s_port = number; break;
                    case "seat": if (int.TryParse(value, NumberStyles.None, Inv, out number)) s_seat = number; break;
                    case "picture":
                        string[] p = value.Split(',');
                        double l, t, r, b;
                        if (p.Length == 4 && double.TryParse(p[0], NumberStyles.Float, Inv, out l) && double.TryParse(p[1], NumberStyles.Float, Inv, out t) &&
                            double.TryParse(p[2], NumberStyles.Float, Inv, out r) && double.TryParse(p[3], NumberStyles.Float, Inv, out b) && r > l && b > t)
                        {
                            s_picLeft = l; s_picTop = t; s_picRight = r; s_picBottom = b;
                            s_havePicture = true;
                        }
                        break;
                }
            }
        }

        private static void SaveSettings()
        {
            try
            {
                List<string> lines = new List<string>();
                lines.Add("# Shared Pointer settings. Delete this file to start over.");
                lines.Add("# The code is a password for the host's session: do not share this file.");
                lines.Add("host=" + string.Join(",", s_hosts));
                lines.Add("port=" + s_port.ToString(Inv));
                lines.Add("code=" + s_code);
                lines.Add("seat=" + s_seat.ToString(Inv));
                lines.Add("# Keys sent to the host while the stream window is in front (the host must allow them too).");
                lines.Add("keys=" + s_keys);
                if (s_havePicture)
                {
                    lines.Add("# Where the game picture sits inside the stream window (set with Ctrl+Shift+F9 / F10).");
                    lines.Add("picture=" + s_picLeft.ToString("0.#####", Inv) + "," + s_picTop.ToString("0.#####", Inv) + "," +
                              s_picRight.ToString("0.#####", Inv) + "," + s_picBottom.ToString("0.#####", Inv));
                }
                File.WriteAllLines(SettingsPath, lines.ToArray());
            }
            catch (Exception e)
            {
                Console.WriteLine("Could not save settings (" + e.Message + "). Everything still works for this run.");
            }
        }

        private static string Ask(string question, string current)
        {
            Console.Write(question + (string.IsNullOrEmpty(current) ? ": " : " [" + current + "]: "));
            string answer = Console.ReadLine();
            return answer == null || answer.Trim().Length == 0 ? current : answer.Trim();
        }

        private static string ReadClipboard()
        {
            try
            {
                if (!IsClipboardFormatAvailable(CfUnicodeText) || !OpenClipboard(IntPtr.Zero))
                {
                    return null;
                }
                try
                {
                    IntPtr handle = GetClipboardData(CfUnicodeText);
                    if (handle == IntPtr.Zero)
                    {
                        return null;
                    }
                    IntPtr pointer = GlobalLock(handle);
                    if (pointer == IntPtr.Zero)
                    {
                        return null;
                    }
                    try
                    {
                        return Marshal.PtrToStringUni(pointer);
                    }
                    finally
                    {
                        GlobalUnlock(handle);
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void Apply(Invite invite)
        {
            s_hosts = invite.Hosts;
            s_port = invite.Port;
            s_code = invite.Code;
            s_seat = invite.Seat;
        }

        private static bool SameAsSaved(Invite invite)
        {
            return invite.Port == s_port && invite.Code == s_code && invite.Seat == s_seat &&
                   string.Join(",", invite.Hosts) == string.Join(",", s_hosts);
        }

        /// <summary>Invite from the command line, the clipboard or the keyboard; manual entry as a last resort.</summary>
        private static void Setup(string[] args)
        {
            bool haveSaved = s_hosts.Length > 0 && s_code.Length > 0;

            foreach (string arg in args)
            {
                Invite fromArg = Invite.TryParse(arg);
                if (fromArg != null)
                {
                    Apply(fromArg);
                    SaveSettings();
                    Console.WriteLine("Using the invite from the command line (player " + s_seat + ").");
                    return;
                }
            }

            Invite fromClipboard = Invite.TryParse(ReadClipboard());
            if (fromClipboard != null && !(haveSaved && SameAsSaved(fromClipboard)))
            {
                Console.Write("Found an invite on your clipboard (player " + fromClipboard.Seat + "). Use it? [Y/n] ");
                string answer = Console.ReadLine();
                if (answer == null || answer.Trim().Length == 0 || answer.Trim().ToLowerInvariant().StartsWith("y"))
                {
                    Apply(fromClipboard);
                    SaveSettings();
                    return;
                }
            }

            if (haveSaved && Array.IndexOf(args, "--setup") < 0)
            {
                Console.WriteLine("Using your saved connection as player " + s_seat + ".");
                Console.WriteLine("(New invite? Copy it and start this app again, or delete SharedPointer.ini.)");
                return;
            }

            while (true)
            {
                Console.WriteLine("Paste the invite the host sent you and press Enter.");
                Console.Write("(Or just press Enter to type the address by hand.)  > ");
                string text = Console.ReadLine();
                if (text == null || text.Trim().Length == 0)
                {
                    break;
                }
                Invite typed = Invite.TryParse(text);
                if (typed != null)
                {
                    Apply(typed);
                    SaveSettings();
                    return;
                }
                Console.WriteLine("That is not an invite. It starts with " + Invite.Prefix + " - copy the whole thing.");
                Console.WriteLine();
            }

            string host = Ask("Host address", s_hosts.Length > 0 ? s_hosts[0] : "");
            s_hosts = string.IsNullOrEmpty(host) ? new string[0] : new[] { host };
            int number;
            if (int.TryParse(Ask("Port", s_port.ToString(Inv)), NumberStyles.None, Inv, out number))
            {
                s_port = number;
            }
            s_code = Ask("Session code", s_code).ToUpperInvariant();
            if (int.TryParse(Ask("Your player number (2, 3 or 4)", s_seat.ToString(Inv)), NumberStyles.None, Inv, out number))
            {
                s_seat = number;
            }
            SaveSettings();
        }

        private static void DisableQuickEdit()
        {
            // With QuickEdit on, one stray click in this window freezes the whole app
            // (and with it the pointer) until a key is pressed.
            try
            {
                IntPtr input = GetStdHandle(-10);
                uint mode;
                if (GetConsoleMode(input, out mode))
                {
                    SetConsoleMode(input, (mode & ~0x0040u) | 0x0080u);
                }
            }
            catch (Exception)
            {
            }
        }

        private static string ProcessNameOf(IntPtr window)
        {
            try
            {
                uint pid;
                GetWindowThreadProcessId(window, out pid);
                if (pid == 0)
                {
                    return "";
                }
                using (Process process = Process.GetProcessById((int)pid))
                {
                    return process.ProcessName.ToLowerInvariant();
                }
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static string KnownStreamName(string processName)
        {
            for (int i = 0; i < KnownStreams.Length; i++)
            {
                if (KnownStreams[i][0] == processName)
                {
                    return KnownStreams[i][1];
                }
            }
            return null;
        }

        private static List<PointerLink> OpenLinks()
        {
            List<PointerLink> links = new List<PointerLink>();
            foreach (string host in s_hosts)
            {
                try
                {
                    links.Add(new PointerLink(host, s_port, s_code, s_seat));
                }
                catch (Exception e)
                {
                    Console.WriteLine("Cannot use address '" + host + "': " + e.Message);
                }
            }
            return links;
        }

        private static void Say(ref string last, string status)
        {
            if (status != last)
            {
                last = status;
                Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + status);
            }
        }

        // ---- main loop ----------------------------------------------------
        private static int Main(string[] args)
        {
            try
            {
                SetProcessDPIAware();
            }
            catch (Exception)
            {
            }
            DisableQuickEdit();

            Console.Title = "Shared Pointer";
            Console.WriteLine("Shared Pointer " + Version + " - guest companion for the Deadfire Shared Control mod");
            Console.WriteLine();

            LoadSettings();
            Setup(args);

            List<PointerLink> links = OpenLinks();
            if (links.Count == 0)
            {
                Console.WriteLine("No usable host address. Ask the host for a new invite.");
                Console.WriteLine("Press Enter to close.");
                Console.ReadLine();
                return 1;
            }

            int[] keys = KeyNames.ParseList(s_keys);

            Console.WriteLine();
            Console.WriteLine("Open the stream of the host's game and click on it.");
            Console.WriteLine("Parsec, Steam Remote Play, Moonlight and Discord are recognised automatically;");
            Console.WriteLine("for anything else press Ctrl+Shift+F8 while the stream window is in front.");
            Console.WriteLine();
            Console.WriteLine("Pointer in the game offset from your real one? Mark the game picture once:");
            Console.WriteLine("   Ctrl+Shift+F9  with the mouse on its TOP-LEFT corner");
            Console.WriteLine("   Ctrl+Shift+F10 with the mouse on its BOTTOM-RIGHT corner");
            Console.WriteLine("   Ctrl+Shift+F11 forgets the corners");
            Console.WriteLine("Close this window to stop.");
            Console.WriteLine();

            PointerLink chosen = null;
            Stopwatch clock = Stopwatch.StartNew();
            double chosenAt = 0;
            IntPtr target = IntPtr.Zero;
            bool targetAuto = false;
            IntPtr console = GetConsoleWindow();
            IntPtr lastForeground = IntPtr.Zero;
            bool haveTopLeft = false, haveBottomRight = false;
            double cornerLeft = 0, cornerTop = 0, cornerRight = 0, cornerBottom = 0;
            bool f8Was = false, f9Was = false, f10Was = false, f11Was = false;
            double nextStatus = 0;
            string lastStatus = "";
            List<int> held = new List<int>();
            long clicks = 0;
            int lastButtons = 0;

            while (true)
            {
                bool combo = Held(VkControl) && Held(VkShift);
                bool f8 = combo && Held(VkF8), f9 = combo && Held(VkF9), f10 = combo && Held(VkF10), f11 = combo && Held(VkF11);
                IntPtr foreground = GetForegroundWindow();
                POINT cursor;
                GetCursorPos(out cursor);

                if (target != IntPtr.Zero && !IsWindow(target))
                {
                    target = IntPtr.Zero;
                    Say(ref lastStatus, "The stream window was closed. Open it again and click on it.");
                }

                // lock on: by hotkey, or by itself when a known stream viewer comes to the front
                if (f8 && !f8Was && foreground != IntPtr.Zero && foreground != console)
                {
                    target = foreground;
                    targetAuto = false;
                    nextStatus = 0;
                }
                else if (foreground != lastForeground && foreground != IntPtr.Zero && foreground != console && (target == IntPtr.Zero || targetAuto))
                {
                    string stream = KnownStreamName(ProcessNameOf(foreground));
                    if (stream != null && foreground != target)
                    {
                        target = foreground;
                        targetAuto = true;
                        nextStatus = 0;
                        Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  Locked onto " + stream + " by itself. Wrong window? Press Ctrl+Shift+F8 on the right one.");
                        if (stream == "Discord" && !s_havePicture)
                        {
                            Console.WriteLine("          Discord shows the stream inside its own window: make the stream full screen,");
                            Console.WriteLine("          or mark the picture corners (Ctrl+Shift+F9 / F10).");
                        }
                    }
                }
                lastForeground = foreground;

                // geometry of the stream window
                bool haveWindow = false;
                double winX = 0, winY = 0, winW = 0, winH = 0;
                if (target != IntPtr.Zero)
                {
                    RECT client;
                    POINT origin = new POINT();
                    if (GetClientRect(target, out client) && ClientToScreen(target, ref origin))
                    {
                        winX = origin.X;
                        winY = origin.Y;
                        winW = client.Right - client.Left;
                        winH = client.Bottom - client.Top;
                        haveWindow = winW > 1 && winH > 1;
                    }
                }

                // corner marking, stored relative to the window so it survives moving and resizing
                if (haveWindow && foreground == target)
                {
                    if (f9 && !f9Was)
                    {
                        cornerLeft = (cursor.X - winX) / winW;
                        cornerTop = (cursor.Y - winY) / winH;
                        haveTopLeft = true;
                        Console.WriteLine("          Top-left corner marked. Now the bottom-right one (Ctrl+Shift+F10).");
                    }
                    if (f10 && !f10Was)
                    {
                        cornerRight = (cursor.X - winX) / winW;
                        cornerBottom = (cursor.Y - winY) / winH;
                        haveBottomRight = true;
                    }
                    if (haveTopLeft && haveBottomRight)
                    {
                        haveTopLeft = haveBottomRight = false;
                        if (cornerRight - cornerLeft > 0.05 && cornerBottom - cornerTop > 0.05)
                        {
                            s_picLeft = cornerLeft; s_picTop = cornerTop; s_picRight = cornerRight; s_picBottom = cornerBottom;
                            s_havePicture = true;
                            SaveSettings();
                            Console.WriteLine("          Picture corners saved.");
                        }
                        else
                        {
                            Console.WriteLine("          Those corners do not make a picture (bottom-right must be below and right of top-left). Try again.");
                        }
                    }
                }
                if (f11 && !f11Was && s_havePicture)
                {
                    s_havePicture = false;
                    SaveSettings();
                    Console.WriteLine("          Picture corners forgotten.");
                }
                f8Was = f8; f9Was = f9; f10Was = f10; f11Was = f11;

                // which host address answered?
                double now = clock.Elapsed.TotalSeconds;
                HostReply reply = null;
                double replyAge = 1000;
                if (chosen == null)
                {
                    foreach (PointerLink link in links)
                    {
                        double age;
                        HostReply r = link.GetReply(out age);
                        if (r != null && age < 2.5 && (reply == null || r.Status == Wire.StatusOk))
                        {
                            reply = r;
                            replyAge = age;
                            if (r.Status == Wire.StatusOk)
                            {
                                chosen = link;
                                chosenAt = now;
                            }
                        }
                    }
                    if (chosen != null)
                    {
                        foreach (PointerLink link in links)
                        {
                            if (link != chosen)
                            {
                                link.Dispose();
                            }
                        }
                        links.Clear();
                        links.Add(chosen);
                    }
                }
                else
                {
                    reply = chosen.GetReply(out replyAge);
                    if (replyAge > 8 && now - chosenAt > 8)
                    {
                        // The host went quiet (restart, new address). Try every address again.
                        chosen.Dispose();
                        chosen = null;
                        links = OpenLinks();
                        nextStatus = 0;
                    }
                }
                bool connected = chosen != null && reply != null && replyAge < 2.5 && reply.Status == Wire.StatusOk;

                // pointer position inside the game picture
                bool visible = false;
                float x = 0f, y = 0f;
                if (haveWindow && foreground == target)
                {
                    if (s_havePicture)
                    {
                        double left = winX + s_picLeft * winW, top = winY + s_picTop * winH;
                        visible = VideoMapper.Map(cursor.X - left, cursor.Y - top,
                            (s_picRight - s_picLeft) * winW, (s_picBottom - s_picTop) * winH, 0, 0, out x, out y);
                    }
                    else
                    {
                        visible = VideoMapper.Map(cursor.X - winX, cursor.Y - winY, winW, winH,
                            connected ? reply.Width : 0, connected ? reply.Height : 0, out x, out y);
                    }
                }

                int buttons = 0;
                held.Clear();
                if (visible && !combo)
                {
                    bool swapped = GetSystemMetrics(SmSwapButton) != 0;
                    if (Held(swapped ? VkRightButton : VkLeftButton)) buttons |= 1;
                    if (Held(swapped ? VkLeftButton : VkRightButton)) buttons |= 2;
                    for (int i = 0; i < keys.Length; i++)
                    {
                        if (Held(keys[i]))
                        {
                            held.Add(keys[i]);
                        }
                    }
                }
                if ((buttons & ~lastButtons) != 0 && connected)
                {
                    clicks++;
                }
                lastButtons = buttons;

                foreach (PointerLink link in links)
                {
                    link.Update(visible, x, y, buttons, held);
                }

                if (now >= nextStatus)
                {
                    nextStatus = now + 0.5;
                    string status;
                    string problem = reply != null && replyAge < 2.5 ? reply.Status : null;
                    if (problem == Wire.StatusBadCode)
                    {
                        status = "The host rejected the session code. Ask for a fresh invite.";
                    }
                    else if (problem == Wire.StatusBadSeat)
                    {
                        status = "Player number " + s_seat + " is not available on the host (too few players set there, or it is the host's own number).";
                    }
                    else if (problem == Wire.StatusSeatTaken)
                    {
                        status = "Another guest is already connected as player " + s_seat + ".";
                    }
                    else if (problem == Wire.StatusVersion)
                    {
                        status = "The host runs a different version of the mod. Use the SharedPointer.exe that came with the host's SharedControl.dll.";
                    }
                    else if (!connected)
                    {
                        status = "Waiting for the host (" + string.Join(", ", s_hosts) + ", port " + s_port + ") ... " +
                                 (now > 8 ? "Is \"Accept guests\" ticked in the host's F7 panel? Was the host's firewall prompt allowed?" : "");
                    }
                    else if (target == IntPtr.Zero)
                    {
                        status = "Connected via " + chosen.Host + ". Now click on the stream window (or press Ctrl+Shift+F8 on it).";
                    }
                    else
                    {
                        StringBuilder title = new StringBuilder(48);
                        GetWindowText(target, title, 48);
                        int ping = chosen.PingMs;
                        status = "Connected via " + chosen.Host + ", game " + reply.Width + "x" + reply.Height + ". Window: " + title +
                                 (s_havePicture ? " [corners set]" : "") + (visible ? " - pointer ON" : " - pointer off (mouse not over the stream)");
                        if (ping >= 0 && now - chosenAt > 2)
                        {
                            // bucketed so the line is not reprinted for every millisecond of jitter
                            status += ping < 40 ? ", ping good" : (ping < 100 ? ", ping ok (~" + (ping / 20 * 20) + " ms)" : ", ping HIGH (~" + (ping / 50 * 50) + " ms): clicks will feel late");
                        }
                    }
                    Say(ref lastStatus, status);
                    Console.Title = "Shared Pointer - " + (connected ? "connected, " + clicks + " clicks sent" + (chosen.PingMs >= 0 ? ", " + chosen.PingMs + " ms" : "") : "not connected");
                }

                Thread.Sleep(4);
            }
        }
    }
}
