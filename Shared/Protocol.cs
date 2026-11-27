// Shared between the game plugin (host) and the companion app (guests).
// Nothing in this file touches Unity or Windows, so it can be tested anywhere.
//
// Wire format: one small ASCII datagram per update, fields separated by single spaces.
//   guest -> host   SCP2 <code> <seat> <seq> <visible 0|1> <x> <y> <buttons> <keys> <ping ms | -1>
//   host  -> guest  SCH2 <status> <width> <height> <activeSeat> <echoed seq>
// x and y run 0..1 across the game picture, origin top-left.
// buttons: bit 0 = left, bit 1 = right. keys: held virtual-key codes as hex, comma separated, or "-".
//
// The guest sends its whole state every time (not "button went down"), so a lost
// datagram is repaired by the next one.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace SharedControl.Net
{
    public static class Wire
    {
        public const string GuestMagic = "SCP2";
        public const string HostMagic = "SCH2";
        public const int DefaultPort = 47584;
        public const int MaxKeys = 8;
        public const int MaxDatagram = 200;

        public const string StatusOk = "OK";
        public const string StatusBadCode = "BADCODE";
        public const string StatusBadSeat = "BADSEAT";
        public const string StatusSeatTaken = "TAKEN";
        public const string StatusVersion = "VERSION"; // guest app and host plugin are from different releases

        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Windows reports "connection reset" on a UDP socket when an earlier datagram
        // hit a closed port; this switch turns that behaviour off where supported.
        public static void IgnoreUdpResets(Socket socket)
        {
            try
            {
                const int SioUdpConnReset = -1744830452;
                socket.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch (Exception)
            {
                // not Windows, or not supported: the receive loops cope with the error instead
            }
        }

        public static bool IsHarmless(SocketException e)
        {
            // timed out / would block (our own receive timeout), connection reset (see above),
            // message too long (someone sent a datagram bigger than our buffer)
            return e.ErrorCode == 10060 || e.ErrorCode == 10035 || e.ErrorCode == 10054 || e.ErrorCode == 10040 ||
                   e.SocketErrorCode == SocketError.TimedOut || e.SocketErrorCode == SocketError.WouldBlock ||
                   e.SocketErrorCode == SocketError.MessageSize;
        }
    }

    public sealed class GuestPacket
    {
        public string Code = "";
        public int Seat;
        public uint Seq;
        public bool Visible;
        public float X;
        public float Y;
        public int Buttons;
        public readonly int[] Keys = new int[Wire.MaxKeys];
        public int KeyCount;
        public int PingMs = -1;

        public bool HasKey(int vk)
        {
            for (int i = 0; i < KeyCount; i++)
            {
                if (Keys[i] == vk)
                {
                    return true;
                }
            }
            return false;
        }

        public void SetKeys(IList<int> keys)
        {
            KeyCount = 0;
            for (int i = 0; keys != null && i < keys.Count && KeyCount < Wire.MaxKeys; i++)
            {
                if (!HasKey(keys[i]))
                {
                    Keys[KeyCount++] = keys[i];
                }
            }
        }

        public string Format()
        {
            StringBuilder sb = new StringBuilder(96);
            sb.Append(Wire.GuestMagic).Append(' ').Append(Code).Append(' ').Append(Seat).Append(' ').Append(Seq).Append(' ');
            sb.Append(Visible ? '1' : '0').Append(' ');
            sb.Append(X.ToString("0.#####", Wire.Inv)).Append(' ').Append(Y.ToString("0.#####", Wire.Inv)).Append(' ');
            sb.Append(Buttons & 3).Append(' ');
            if (KeyCount == 0)
            {
                sb.Append('-');
            }
            else
            {
                for (int i = 0; i < KeyCount; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }
                    sb.Append(Keys[i].ToString("X", Wire.Inv));
                }
            }
            sb.Append(' ').Append(PingMs.ToString(Wire.Inv));
            return sb.ToString();
        }

        // ---- parsing straight from the receive buffer --------------------
        // The host runs inside a game whose garbage collector causes visible hitches,
        // so the per-datagram path below creates no strings or arrays.

        private static bool Token(byte[] b, int length, ref int pos, out int start, out int count)
        {
            start = pos;
            while (pos < length && b[pos] != (byte)' ')
            {
                pos++;
            }
            count = pos - start;
            if (pos < length)
            {
                pos++; // skip the separator
            }
            return count > 0;
        }

        private static bool Number(byte[] b, int start, int count, out uint value)
        {
            value = 0;
            if (count < 1 || count > 10)
            {
                return false;
            }
            ulong v = 0;
            for (int i = 0; i < count; i++)
            {
                int d = b[start + i] - '0';
                if (d < 0 || d > 9)
                {
                    return false;
                }
                v = v * 10 + (ulong)d;
            }
            if (v > uint.MaxValue)
            {
                return false;
            }
            value = (uint)v;
            return true;
        }

        private static bool Fraction(byte[] b, int start, int count, out float value)
        {
            // plain decimals only: "0", "1", "0.48211"
            value = 0f;
            if (count < 1 || count > 12)
            {
                return false;
            }
            double whole = 0, frac = 0, scale = 1;
            bool seenDot = false, seenDigit = false;
            for (int i = 0; i < count; i++)
            {
                byte c = b[start + i];
                if (c == (byte)'.')
                {
                    if (seenDot)
                    {
                        return false;
                    }
                    seenDot = true;
                    continue;
                }
                int d = c - '0';
                if (d < 0 || d > 9)
                {
                    return false;
                }
                seenDigit = true;
                if (seenDot)
                {
                    scale *= 10;
                    frac += d / scale;
                }
                else
                {
                    whole = whole * 10 + d;
                }
            }
            if (!seenDigit)
            {
                return false;
            }
            double v = whole + frac;
            value = (float)(v < 0 ? 0 : (v > 1 ? 1 : v));
            return true;
        }

        /// <summary>
        /// Parses a datagram into <paramref name="into"/> (reused by the caller). The code
        /// is not copied; instead it is compared against <paramref name="expectedCode"/>
        /// and the result returned in <paramref name="codeMatches"/>.
        /// </summary>
        public static bool TryParse(byte[] b, int length, byte[] expectedCode, GuestPacket into, out bool codeMatches)
        {
            codeMatches = false;
            if (b == null || length < 16 || length > Wire.MaxDatagram)
            {
                return false;
            }
            int pos = 0, s, n;
            if (!Token(b, length, ref pos, out s, out n) || n != 4 ||
                b[s] != (byte)'S' || b[s + 1] != (byte)'C' || b[s + 2] != (byte)'P' || b[s + 3] != (byte)'2')
            {
                return false;
            }

            if (!Token(b, length, ref pos, out s, out n))
            {
                return false;
            }
            int diff = n ^ expectedCode.Length;
            for (int i = 0; i < n && i < expectedCode.Length; i++)
            {
                diff |= b[s + i] ^ expectedCode[i];
            }
            codeMatches = diff == 0 && expectedCode.Length > 0;

            uint seat, seq, buttons;
            if (!Token(b, length, ref pos, out s, out n) || !Number(b, s, n, out seat) || seat > 64)
            {
                return false;
            }
            if (!Token(b, length, ref pos, out s, out n) || !Number(b, s, n, out seq))
            {
                return false;
            }
            if (!Token(b, length, ref pos, out s, out n) || n != 1 || (b[s] != (byte)'0' && b[s] != (byte)'1'))
            {
                return false;
            }
            bool visible = b[s] == (byte)'1';
            float x, y;
            if (!Token(b, length, ref pos, out s, out n) || !Fraction(b, s, n, out x))
            {
                return false;
            }
            if (!Token(b, length, ref pos, out s, out n) || !Fraction(b, s, n, out y))
            {
                return false;
            }
            if (!Token(b, length, ref pos, out s, out n) || !Number(b, s, n, out buttons))
            {
                return false;
            }

            // keys
            if (!Token(b, length, ref pos, out s, out n))
            {
                return false;
            }
            into.KeyCount = 0;
            if (!(n == 1 && b[s] == (byte)'-'))
            {
                int vk = 0, digits = 0;
                for (int i = 0; i <= n; i++)
                {
                    byte c = i < n ? b[s + i] : (byte)',';
                    if (c == (byte)',')
                    {
                        if (digits == 0 || digits > 2)
                        {
                            return false;
                        }
                        if (vk > 0 && vk < 256 && into.KeyCount < Wire.MaxKeys && !into.HasKey(vk))
                        {
                            into.Keys[into.KeyCount++] = vk;
                        }
                        vk = 0;
                        digits = 0;
                        continue;
                    }
                    int h = c >= '0' && c <= '9' ? c - '0' : (c >= 'A' && c <= 'F' ? c - 'A' + 10 : (c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1));
                    if (h < 0)
                    {
                        return false;
                    }
                    vk = vk * 16 + h;
                    digits++;
                }
            }

            // ping (may be -1)
            if (!Token(b, length, ref pos, out s, out n))
            {
                return false;
            }
            int ping = -1;
            if (!(n == 2 && b[s] == (byte)'-' && b[s + 1] == (byte)'1'))
            {
                uint p;
                if (!Number(b, s, n, out p))
                {
                    return false;
                }
                ping = (int)Math.Min(p, 9999u);
            }
            if (pos < length)
            {
                return false; // trailing junk
            }

            into.Seat = (int)seat;
            into.Seq = seq;
            into.Visible = visible;
            into.X = x;
            into.Y = y;
            into.Buttons = (int)(buttons & 3);
            into.PingMs = ping;
            return true;
        }
    }

    public sealed class HostReply
    {
        public string Status = Wire.StatusOk;
        public int Width;
        public int Height;
        public int ActiveSeat;
        public uint EchoSeq;

        public string Format()
        {
            return Wire.HostMagic + " " + Status + " " + Width.ToString(Wire.Inv) + " " + Height.ToString(Wire.Inv) + " " +
                   ActiveSeat.ToString(Wire.Inv) + " " + EchoSeq.ToString(Wire.Inv);
        }

        public static HostReply Parse(string text)
        {
            if (text == null || text.Length > 128)
            {
                return null;
            }
            string[] f = text.Split(' ');
            if (f.Length != 6 || f[0] != Wire.HostMagic)
            {
                return null;
            }
            HostReply r = new HostReply();
            r.Status = f[1];
            if (!int.TryParse(f[2], NumberStyles.None, Wire.Inv, out r.Width) ||
                !int.TryParse(f[3], NumberStyles.None, Wire.Inv, out r.Height) ||
                !int.TryParse(f[4], NumberStyles.None, Wire.Inv, out r.ActiveSeat) ||
                !uint.TryParse(f[5], NumberStyles.None, Wire.Inv, out r.EchoSeq))
            {
                return null;
            }
            return r;
        }
    }

    /// <summary>
    /// Everything a guest needs, as one string to paste:  SCI1.&lt;base64 of "addr,addr|port|code|seat"&gt;
    /// Several addresses may be listed; the guest tries them all and keeps the one that answers.
    /// </summary>
    public sealed class Invite
    {
        public const string Prefix = "SCI1.";

        public string[] Hosts = new string[0];
        public int Port = Wire.DefaultPort;
        public string Code = "";
        public int Seat = 2;

        public string Format()
        {
            string raw = string.Join(",", Hosts) + "|" + Port.ToString(Wire.Inv) + "|" + Code + "|" + Seat.ToString(Wire.Inv);
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
            return Prefix + b64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>Finds an invite anywhere inside <paramref name="text"/> (chat apps add clutter).</summary>
        public static Invite TryParse(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            int at = text.IndexOf(Prefix, StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }
            int start = at + Prefix.Length;
            int end = start;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '-' || text[end] == '_') && text[end] < 128)
            {
                end++;
            }
            if (end - start < 8 || end - start > 400)
            {
                return null;
            }
            try
            {
                string b64 = text.Substring(start, end - start).Replace('-', '+').Replace('_', '/');
                while (b64.Length % 4 != 0)
                {
                    b64 += "=";
                }
                string raw = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                string[] f = raw.Split('|');
                if (f.Length != 4)
                {
                    return null;
                }
                Invite invite = new Invite();
                List<string> hosts = new List<string>();
                foreach (string h in f[0].Split(','))
                {
                    string host = h.Trim();
                    if (host.Length > 0 && host.Length <= 100 && host.IndexOf(' ') < 0 && !hosts.Contains(host) && hosts.Count < 6)
                    {
                        hosts.Add(host);
                    }
                }
                invite.Hosts = hosts.ToArray();
                if (invite.Hosts.Length == 0 ||
                    !int.TryParse(f[1], NumberStyles.None, Wire.Inv, out invite.Port) || invite.Port < 1 || invite.Port > 65535 ||
                    !int.TryParse(f[3], NumberStyles.None, Wire.Inv, out invite.Seat) || invite.Seat < 1 || invite.Seat > 16)
                {
                    return null;
                }
                invite.Code = f[2].Trim();
                if (invite.Code.Length == 0 || invite.Code.Length > 32 || invite.Code.IndexOf(' ') >= 0)
                {
                    return null;
                }
                return invite;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>Key names used in the config files, mapped to Windows virtual-key codes.</summary>
    public static class KeyNames
    {
        private static readonly Dictionary<string, int> Named = Build();

        private static Dictionary<string, int> Build()
        {
            Dictionary<string, int> d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            d["Space"] = 0x20;
            d["Tab"] = 0x09;
            d["Enter"] = 0x0D;
            d["Escape"] = 0x1B;
            d["Backspace"] = 0x08;
            d["Left"] = 0x25;
            d["Up"] = 0x26;
            d["Right"] = 0x27;
            d["Down"] = 0x28;
            d["Shift"] = 0x10;
            d["Ctrl"] = 0x11;
            d["Alt"] = 0x12;
            for (int i = 0; i < 26; i++)
            {
                d[((char)('A' + i)).ToString()] = 0x41 + i;
            }
            for (int i = 0; i < 10; i++)
            {
                d[i.ToString(Wire.Inv)] = 0x30 + i;
            }
            for (int i = 1; i <= 12; i++)
            {
                d["F" + i.ToString(Wire.Inv)] = 0x70 + i - 1;
            }
            return d;
        }

        /// <summary>Parses "Space, Tab, W" into virtual-key codes; unknown names are ignored.</summary>
        public static int[] ParseList(string list)
        {
            List<int> result = new List<int>();
            if (string.IsNullOrEmpty(list))
            {
                return result.ToArray();
            }
            string[] parts = list.Split(',', ';');
            for (int i = 0; i < parts.Length; i++)
            {
                int vk;
                if (Named.TryGetValue(parts[i].Trim(), out vk) && !result.Contains(vk))
                {
                    result.Add(vk);
                }
            }
            return result.ToArray();
        }
    }

    /// <summary>
    /// Works out where the game picture sits inside a stream window (which may add
    /// black bars) and converts a point in the window to 0..1 picture coordinates.
    /// </summary>
    public static class VideoMapper
    {
        public static bool Map(double px, double py, double areaWidth, double areaHeight, double hostWidth, double hostHeight, out float x, out float y)
        {
            x = 0f;
            y = 0f;
            if (areaWidth <= 1 || areaHeight <= 1)
            {
                return false;
            }
            double videoW = areaWidth;
            double videoH = areaHeight;
            if (hostWidth > 0 && hostHeight > 0)
            {
                double aspect = hostWidth / hostHeight;
                if (areaWidth / areaHeight > aspect)
                {
                    videoW = areaHeight * aspect; // bars left and right
                }
                else
                {
                    videoH = areaWidth / aspect;  // bars top and bottom
                }
            }
            double nx = (px - (areaWidth - videoW) / 2.0) / videoW;
            double ny = (py - (areaHeight - videoH) / 2.0) / videoH;
            if (nx < 0 || nx > 1 || ny < 0 || ny > 1)
            {
                return false;
            }
            x = (float)nx;
            y = (float)ny;
            return true;
        }
    }

    public struct PointerEvent
    {
        public const int Mouse = 0;
        public const int Key = 1;

        public long Order;  // arrival order across all seats
        public int Seat;
        public int Kind;    // Mouse or Key
        public int Code;    // mouse: 0 left, 1 right; key: virtual-key code
        public bool Down;
        public float X;
        public float Y;
    }

    public struct SeatStats
    {
        public bool Connected;
        public string Address;
        public double SecondsSinceLastPacket;
        public int PingMs;        // as measured by the guest; -1 = unknown
        public long Packets;      // total accepted, for rate calculations
        public float X, Y;
        public bool Visible;
    }

    /// <summary>
    /// Host side. Listens for guest pointer updates on a background thread and turns
    /// them into button/key transitions that the game thread drains once per frame.
    /// </summary>
    public sealed class PointerServer : IDisposable
    {
        public const double PointerTimeoutSeconds = 1.5;

        private sealed class SeatState
        {
            public EndPoint EndPoint;
            public string Address = "";
            public uint Seq;
            public bool Seen;
            public bool Visible;
            public float X;
            public float Y;
            public int Buttons;
            public readonly int[] Keys = new int[Wire.MaxKeys];
            public int KeyCount;
            public int PingMs = -1;
            public long Packets;
            public double LastSeen = -1000;
            public double LastReply = -1000;
        }

        private readonly object m_lock = new object();
        private readonly SeatState[] m_seats;
        private readonly List<PointerEvent> m_events = new List<PointerEvent>();
        private readonly Stopwatch m_clock = Stopwatch.StartNew();
        private readonly int m_port;
        private readonly byte[] m_code;
        private readonly byte[] m_buffer = new byte[512];
        private readonly GuestPacket m_packet = new GuestPacket();
        private Socket m_socket;
        private Thread m_thread;
        private volatile bool m_running;
        private long m_order;
        private double m_lastRejectReply = -1000;

        private int m_hostWidth, m_hostHeight, m_activeSeat, m_seatCount, m_hostSeat;

        public string LastError;
        public long RejectedPackets;
        public int Port { get { return m_port; } }
        public bool Running { get { return m_running; } }

        public PointerServer(int port, string code, int maxSeats)
        {
            m_port = port;
            m_code = Encoding.ASCII.GetBytes(code ?? "");
            m_seats = new SeatState[maxSeats + 1];
            for (int i = 0; i < m_seats.Length; i++)
            {
                m_seats[i] = new SeatState();
            }
            m_seatCount = maxSeats;
            m_hostSeat = 1;
        }

        public void Start()
        {
            if (m_running)
            {
                return;
            }
            try
            {
                m_socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    m_socket.ExclusiveAddressUse = true; // no other program may share or steal the port
                }
                catch (Exception)
                {
                }
                m_socket.Bind(new IPEndPoint(IPAddress.Any, m_port));
                m_socket.ReceiveTimeout = 500; // lets the loop notice Stop() on every runtime
                Wire.IgnoreUdpResets(m_socket);
                m_running = true;
                m_thread = new Thread(ReceiveLoop);
                m_thread.IsBackground = true;
                m_thread.Name = "SharedControl pointer listener";
                m_thread.Start();
                LastError = null;
            }
            catch (Exception e)
            {
                m_running = false;
                LastError = e.Message;
                try
                {
                    if (m_socket != null)
                    {
                        m_socket.Close();
                    }
                }
                catch (Exception)
                {
                }
                m_socket = null;
            }
        }

        public void Stop()
        {
            m_running = false;
            Socket socket = m_socket;
            m_socket = null;
            try
            {
                if (socket != null)
                {
                    socket.Close();
                }
            }
            catch (Exception)
            {
            }
            Thread thread = m_thread;
            m_thread = null;
            if (thread != null && thread != Thread.CurrentThread)
            {
                thread.Join(800); // so the port is really free before anyone reopens it
            }
        }

        public void Dispose()
        {
            Stop();
        }

        /// <summary>Called by the game thread so replies can tell guests the picture size.</summary>
        public void SetHostInfo(int width, int height, int activeSeat, int seatCount, int hostSeat)
        {
            lock (m_lock)
            {
                m_hostWidth = width;
                m_hostHeight = height;
                m_activeSeat = activeSeat;
                m_seatCount = Math.Min(seatCount, m_seats.Length - 1);
                m_hostSeat = hostSeat;
            }
        }

        private void ReceiveLoop()
        {
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (m_running)
            {
                Socket socket = m_socket;
                if (socket == null)
                {
                    break;
                }
                try
                {
                    EndPoint from = any;
                    int length = socket.ReceiveFrom(m_buffer, ref from);
                    bool codeOk;
                    string reply;
                    if (!GuestPacket.TryParse(m_buffer, length, m_code, m_packet, out codeOk))
                    {
                        // A companion app from another release: tell it, instead of leaving it "waiting".
                        bool otherVersion = length >= 5 && m_buffer[0] == (byte)'S' && m_buffer[1] == (byte)'C' &&
                                            m_buffer[2] == (byte)'P' && m_buffer[3] != (byte)'2' && m_buffer[4] == (byte)' ';
                        if (!otherVersion)
                        {
                            continue;
                        }
                        lock (m_lock)
                        {
                            reply = Reject(Wire.StatusVersion, m_clock.Elapsed.TotalSeconds, 0);
                        }
                    }
                    else
                    {
                        reply = Handle(m_packet, codeOk, from);
                    }
                    if (reply != null)
                    {
                        byte[] bytes = Encoding.ASCII.GetBytes(reply);
                        socket.SendTo(bytes, from);
                    }
                }
                catch (SocketException e)
                {
                    if (!m_running)
                    {
                        break;
                    }
                    if (!Wire.IsHarmless(e))
                    {
                        LastError = e.Message;
                        Thread.Sleep(50);
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception e)
                {
                    if (!m_running)
                    {
                        break;
                    }
                    LastError = e.Message;
                    Thread.Sleep(50);
                }
            }
        }

        private string Reject(string status, double now, uint seq)
        {
            RejectedPackets++;
            if (now - m_lastRejectReply < 1.0)
            {
                return null; // do not let strangers use the port as an echo service
            }
            m_lastRejectReply = now;
            HostReply reply = new HostReply();
            reply.Status = status;
            reply.EchoSeq = seq;
            return reply.Format();
        }

        private string Handle(GuestPacket packet, bool codeOk, EndPoint from)
        {
            lock (m_lock)
            {
                double now = m_clock.Elapsed.TotalSeconds;
                if (!codeOk)
                {
                    return Reject(Wire.StatusBadCode, now, packet.Seq);
                }
                if (packet.Seat < 1 || packet.Seat > m_seatCount || packet.Seat == m_hostSeat)
                {
                    return Reject(Wire.StatusBadSeat, now, packet.Seq);
                }

                SeatState seat = m_seats[packet.Seat];
                bool sameSender = seat.EndPoint != null && seat.EndPoint.Equals(from);
                if (!sameSender)
                {
                    if (seat.Seen && now - seat.LastSeen < 3.0)
                    {
                        return Reject(Wire.StatusSeatTaken, now, packet.Seq);
                    }
                    seat.EndPoint = from;
                    seat.Address = from.ToString();
                    seat.Seq = 0;
                    seat.LastReply = -1000;
                    seat.PingMs = -1;
                }
                else if (packet.Seq <= seat.Seq && seat.Seq - packet.Seq < 100000)
                {
                    return null; // late or duplicated datagram
                }

                seat.Seq = packet.Seq;
                seat.Seen = true;
                seat.LastSeen = now;
                seat.Packets++;
                seat.Visible = packet.Visible;
                seat.X = packet.X;
                seat.Y = packet.Y;
                if (packet.PingMs >= 0)
                {
                    seat.PingMs = packet.PingMs;
                }
                Transition(packet.Seat, seat, packet.Visible ? packet.Buttons : 0, packet.Visible ? packet : null);

                if (now - seat.LastReply >= 0.5)
                {
                    seat.LastReply = now;
                    HostReply reply = new HostReply();
                    reply.Width = m_hostWidth;
                    reply.Height = m_hostHeight;
                    reply.ActiveSeat = m_activeSeat;
                    reply.EchoSeq = packet.Seq;
                    return reply.Format();
                }
                return null;
            }
        }

        // Caller holds m_lock. keys == null means "no keys held".
        private void Transition(int seatIndex, SeatState seat, int buttons, GuestPacket keys)
        {
            int changed = seat.Buttons ^ buttons;
            for (int b = 0; b < 2; b++)
            {
                if ((changed & (1 << b)) != 0)
                {
                    PointerEvent e = new PointerEvent();
                    e.Order = ++m_order;
                    e.Seat = seatIndex;
                    e.Kind = PointerEvent.Mouse;
                    e.Code = b;
                    e.Down = (buttons & (1 << b)) != 0;
                    e.X = seat.X;
                    e.Y = seat.Y;
                    m_events.Add(e);
                }
            }
            seat.Buttons = buttons;

            int newCount = keys == null ? 0 : keys.KeyCount;
            if (newCount == 0 && seat.KeyCount == 0)
            {
                return;
            }
            for (int i = 0; i < seat.KeyCount; i++)
            {
                if (keys == null || !keys.HasKey(seat.Keys[i]))
                {
                    AddKey(seatIndex, seat.Keys[i], false);
                }
            }
            for (int i = 0; i < newCount; i++)
            {
                bool had = false;
                for (int j = 0; j < seat.KeyCount; j++)
                {
                    if (seat.Keys[j] == keys.Keys[i])
                    {
                        had = true;
                        break;
                    }
                }
                if (!had)
                {
                    AddKey(seatIndex, keys.Keys[i], true);
                }
            }
            for (int i = 0; i < newCount; i++)
            {
                seat.Keys[i] = keys.Keys[i];
            }
            seat.KeyCount = newCount;
        }

        private void AddKey(int seatIndex, int vk, bool down)
        {
            PointerEvent e = new PointerEvent();
            e.Order = ++m_order;
            e.Seat = seatIndex;
            e.Kind = PointerEvent.Key;
            e.Code = vk;
            e.Down = down;
            m_events.Add(e);
        }

        /// <summary>
        /// Moves pending events into <paramref name="into"/>. Guests that went silent
        /// get their held buttons and keys released so nothing stays stuck.
        /// </summary>
        public void Drain(List<PointerEvent> into)
        {
            lock (m_lock)
            {
                double now = m_clock.Elapsed.TotalSeconds;
                for (int i = 1; i < m_seats.Length; i++)
                {
                    SeatState seat = m_seats[i];
                    if (seat.Seen && now - seat.LastSeen > PointerTimeoutSeconds && (seat.Buttons != 0 || seat.KeyCount != 0))
                    {
                        Transition(i, seat, 0, null);
                    }
                }
                if (m_events.Count > 0)
                {
                    into.AddRange(m_events);
                    m_events.Clear();
                }
            }
        }

        /// <summary>Latest pointer of a seat; false when the guest is not connected.</summary>
        public bool TryGetPointer(int seatIndex, out float x, out float y, out bool visible)
        {
            x = 0f;
            y = 0f;
            visible = false;
            if (seatIndex < 1 || seatIndex >= m_seats.Length)
            {
                return false;
            }
            lock (m_lock)
            {
                SeatState seat = m_seats[seatIndex];
                if (!seat.Seen || m_clock.Elapsed.TotalSeconds - seat.LastSeen > PointerTimeoutSeconds)
                {
                    return false;
                }
                x = seat.X;
                y = seat.Y;
                visible = seat.Visible;
                return true;
            }
        }

        public SeatStats GetStats(int seatIndex)
        {
            SeatStats stats = new SeatStats();
            stats.PingMs = -1;
            stats.Address = "";
            if (seatIndex < 1 || seatIndex >= m_seats.Length)
            {
                return stats;
            }
            lock (m_lock)
            {
                SeatState seat = m_seats[seatIndex];
                stats.SecondsSinceLastPacket = m_clock.Elapsed.TotalSeconds - seat.LastSeen;
                stats.Connected = seat.Seen && stats.SecondsSinceLastPacket <= PointerTimeoutSeconds;
                stats.Address = seat.Address;
                stats.PingMs = seat.PingMs;
                stats.Packets = seat.Packets;
                stats.X = seat.X;
                stats.Y = seat.Y;
                stats.Visible = seat.Visible;
            }
            return stats;
        }
    }

    /// <summary>
    /// Guest side: sends pointer updates and listens for the host's replies.
    /// Sends immediately on any change (at most ~70 times a second), in a short burst
    /// after a click so a lost datagram cannot swallow it, and otherwise ten times a
    /// second to stay connected.
    /// </summary>
    public sealed class PointerLink : IDisposable
    {
        private readonly UdpClient m_socket;
        private readonly Stopwatch m_clock = Stopwatch.StartNew();
        private readonly object m_lock = new object();
        private readonly GuestPacket m_packet = new GuestPacket();
        private readonly double[] m_sentAt = new double[256];
        private readonly uint[] m_sentSeq = new uint[256];
        private Thread m_thread;
        private volatile bool m_running;
        private uint m_seq;
        private HostReply m_lastReply;
        private double m_lastReplyAt = -1000;
        private int m_pingMs = -1;
        private double m_lastSend = -1000;
        private double m_burstUntil = -1000;
        private bool m_haveSent;
        private bool m_lastVisible;
        private float m_lastX, m_lastY;
        private int m_lastButtons;
        private int m_lastKeyHash;

        public readonly string Host;
        public long PacketsSent;

        public PointerLink(string host, int port, string code, int seat)
        {
            Host = host;
            m_packet.Code = code;
            m_packet.Seat = seat;
            m_socket = new UdpClient(AddressFamily.InterNetwork);
            Wire.IgnoreUdpResets(m_socket.Client);
            m_socket.Client.ReceiveTimeout = 500;
            m_socket.Connect(host, port);
            m_running = true;
            m_thread = new Thread(ReceiveLoop);
            m_thread.IsBackground = true;
            m_thread.Start();
        }

        /// <summary>Latest round trip to the host in milliseconds, or -1.</summary>
        public int PingMs
        {
            get { lock (m_lock) { return m_pingMs; } }
        }

        /// <summary>Call every tick with the current state; returns true if a datagram went out.</summary>
        public bool Update(bool visible, float x, float y, int buttons, IList<int> keys)
        {
            double now = m_clock.Elapsed.TotalSeconds;
            int keyHash = 17;
            for (int i = 0; keys != null && i < keys.Count; i++)
            {
                keyHash = keyHash * 31 + keys[i];
            }
            bool pressChanged = !m_haveSent || buttons != m_lastButtons || keyHash != m_lastKeyHash || visible != m_lastVisible;
            bool moved = visible && (Math.Abs(x - m_lastX) > 0.0002f || Math.Abs(y - m_lastY) > 0.0002f);
            if (pressChanged)
            {
                m_burstUntil = now + 0.3;
            }
            double since = now - m_lastSend;
            bool send = pressChanged || since >= 0.1 || ((moved || now < m_burstUntil) && since >= 0.013);
            if (!send)
            {
                return false;
            }

            m_haveSent = true;
            m_lastSend = now;
            m_lastVisible = visible;
            m_lastX = x;
            m_lastY = y;
            m_lastButtons = buttons;
            m_lastKeyHash = keyHash;

            m_packet.Seq = ++m_seq;
            m_packet.Visible = visible;
            m_packet.X = x;
            m_packet.Y = y;
            m_packet.Buttons = buttons;
            m_packet.SetKeys(keys);
            lock (m_lock)
            {
                m_packet.PingMs = m_pingMs;
                m_sentAt[m_seq & 255] = now;
                m_sentSeq[m_seq & 255] = m_seq;
            }
            byte[] bytes = Encoding.ASCII.GetBytes(m_packet.Format());
            try
            {
                m_socket.Send(bytes, bytes.Length);
                PacketsSent++;
            }
            catch (SocketException)
            {
                // host not reachable right now; keep trying on the next tick
            }
            catch (ObjectDisposedException)
            {
            }
            return true;
        }

        /// <summary>The most recent reply and how many seconds ago it arrived.</summary>
        public HostReply GetReply(out double ageSeconds)
        {
            lock (m_lock)
            {
                ageSeconds = m_clock.Elapsed.TotalSeconds - m_lastReplyAt;
                return m_lastReply;
            }
        }

        private void ReceiveLoop()
        {
            while (m_running)
            {
                try
                {
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = m_socket.Receive(ref from);
                    HostReply reply = HostReply.Parse(Encoding.ASCII.GetString(data));
                    if (reply != null)
                    {
                        lock (m_lock)
                        {
                            double now = m_clock.Elapsed.TotalSeconds;
                            m_lastReply = reply;
                            m_lastReplyAt = now;
                            uint slot = reply.EchoSeq & 255;
                            if (reply.EchoSeq != 0 && m_sentSeq[slot] == reply.EchoSeq)
                            {
                                int ms = (int)Math.Round((now - m_sentAt[slot]) * 1000.0);
                                m_pingMs = Math.Max(0, Math.Min(9999, ms));
                            }
                        }
                    }
                }
                catch (SocketException e)
                {
                    if (!m_running)
                    {
                        break;
                    }
                    if (!Wire.IsHarmless(e))
                    {
                        Thread.Sleep(200); // host closed or unreachable; retry
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception)
                {
                    if (!m_running)
                    {
                        break;
                    }
                    Thread.Sleep(200);
                }
            }
        }

        public void Dispose()
        {
            m_running = false;
            try
            {
                m_socket.Close();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>Lists this PC's IPv4 addresses for the invite (LAN and virtual-network adapters).</summary>
    public static class LocalAddresses
    {
        public static List<string> Find()
        {
            List<string> result = new List<string>();
            // Each source sits in its own method: on a cut-down runtime that lacks one of
            // these APIs the failure then happens at the call below, where it can be caught.
            try
            {
                FromInterfaces(result);
            }
            catch (Exception)
            {
            }
            if (result.Count == 0)
            {
                try
                {
                    FromHostName(result);
                }
                catch (Exception)
                {
                }
            }
            return result;
        }

        private static void FromInterfaces(List<string> result)
        {
            foreach (System.Net.NetworkInformation.NetworkInterface nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                    nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                foreach (System.Net.NetworkInformation.UnicastIPAddressInformation info in nic.GetIPProperties().UnicastAddresses)
                {
                    Add(result, info.Address);
                }
            }
        }

        private static void FromHostName(List<string> result)
        {
            foreach (IPAddress address in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                Add(result, address);
            }
        }

        private static void Add(List<string> result, IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
            {
                return;
            }
            string text = address.ToString();
            if (text.StartsWith("169.254.") || result.Contains(text) || result.Count >= 5)
            {
                return; // self-assigned addresses are useless to a guest
            }
            result.Add(text);
        }
    }
}
