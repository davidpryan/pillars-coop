using System; using System.Collections.Generic; using System.Threading; using System.Globalization; using System.Text;
using SharedControl.Net;
static class LoopTest {
  static int fails;
  static void Check(bool ok, string what){ Console.WriteLine((ok?"PASS  ":"FAIL  ")+what); if(!ok) fails++; }
  static List<PointerEvent> Wait(PointerServer s, int ms){ var l=new List<PointerEvent>(); Thread.Sleep(ms); s.Drain(l); return l; }
  static readonly int[] None = new int[0];
  static bool P(string text, string code, GuestPacket into, out bool ok){ var b=Encoding.ASCII.GetBytes(text); return GuestPacket.TryParse(b,b.Length,Encoding.ASCII.GetBytes(code),into,out ok); }
  static int Main(){
    Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE"); // comma decimals must not break the wire format
    // ---- parser
    var gp = new GuestPacket(); bool ok;
    var src = new GuestPacket{Code="ABC234",Seat=3,Seq=4000000000u,Visible=true,X=0.123456f,Y=1f,Buttons=2,PingMs=48}; src.SetKeys(new[]{0x20,0x9,0x20});
    Check(P(src.Format(),"ABC234",gp,out ok) && ok && gp.Seat==3 && gp.Seq==4000000000u && gp.Visible && Math.Abs(gp.X-0.12346f)<1e-5 && gp.Y==1f && gp.Buttons==2 && gp.KeyCount==2 && gp.HasKey(0x20) && gp.HasKey(9) && gp.PingMs==48, "parser round trip: "+src.Format());
    Check(P(src.Format(),"ABC235",gp,out ok) && !ok, "parser reports wrong code");
    Check(P(src.Format(),"ABC2345",gp,out ok) && !ok && P(src.Format(),"ABC23",gp,out ok) && !ok && P(src.Format(),"",gp,out ok) && !ok, "code of different length never matches");
    src.SetKeys(None); src.PingMs=-1; src.X=0f;
    Check(P(src.Format(),"ABC234",gp,out ok) && gp.KeyCount==0 && gp.PingMs==-1 && gp.X==0f, "parser: no keys, unknown ping");
    foreach (var bad in new[]{"", "SCP2", "SCP1 ABC234 2 5 1 0.5 0.5 1 - -1", "SCP2 ABC234 2 x 1 0.5 0.5 1 - -1", "SCP2 ABC234 2 5 1 NaN 0.5 1 - -1", "SCP2 ABC234 2 5 1 0,5 0.5 1 - -1",
      "SCP2 ABC234 2 5 1 1e-3 0.5 1 - -1", "SCP2 ABC234 2 5 2 0.5 0.5 1 - -1", "SCP2 ABC234 2 5 1 0.5 0.5 1 GG -1", "SCP2 ABC234 2 5 1 0.5 0.5 1 - -1 extra", "SCP2 ABC234 2 5 1 0.5 0.5 1 -", "SCP2 ABC234 99999999999 5 1 0.5 0.5 1 - -1",
      "SCP2 ABC234 2 5 1 0.5 0.5 1 20,,9 -1", "SCP2  2 5 1 0.5 0.5 1 - -1", "SCP2 ABC234 2 5 1 . 0.5 1 - -1", new string('A',600)})
      { if (P(bad,"ABC234",gp,out ok)) Check(false, "should reject: "+(bad.Length>50?"long":bad)); }
    Check(true, "parser rejects 16 malformed datagrams");
    Check(P("SCP2 ABC234 2 5 1 7.5 0.5 3 - -1","ABC234",gp,out ok) && gp.X==1f, "out-of-range position is clamped");
    // ---- invite
    var inv = new Invite{Hosts=new[]{"100.64.1.2","192.168.1.20","my-host.example.org"},Port=47584,Code="ABC234",Seat=3};
    var s1 = inv.Format(); var back = Invite.TryParse("hey join with this:  "+s1+"\r\n thanks!");
    Check(back!=null && back.Hosts.Length==3 && back.Hosts[2]=="my-host.example.org" && back.Port==47584 && back.Code=="ABC234" && back.Seat==3, "invite round trip inside chat clutter: "+s1);
    Check(Invite.TryParse("SCI1.!!!!")==null && Invite.TryParse("nothing here")==null && Invite.TryParse("SCI1.QUJDREVGR0g")==null && Invite.TryParse(null)==null, "bad invites rejected");
    // ---- server + link
    var srv = new PointerServer(47999, "ABC234", 4); srv.Start(); Check(srv.Running, "server starts: "+srv.LastError);
    srv.SetHostInfo(2560,1440,1,3,1);
    var a = new PointerLink("127.0.0.1", 47999, "ABC234", 2);
    a.Update(true, 0.25f, 0.75f, 0, None);
    var ev = Wait(srv,150); float x,y; bool vis;
    Check(srv.TryGetPointer(2,out x,out y,out vis) && vis && Math.Abs(x-0.25f)<1e-4 && Math.Abs(y-0.75f)<1e-4, "pointer position arrives (de-DE culture)");
    Check(ev.Count==0, "no events while nothing is pressed");
    double age; var r = a.GetReply(out age);
    Check(r!=null && r.Status=="OK" && r.Width==2560 && r.Height==1440 && r.ActiveSeat==1, "guest receives host reply with resolution");
    Check(a.PingMs>=0 && a.PingMs<100, "guest measures ping ("+a.PingMs+" ms)");
    a.Update(true, 0.3f, 0.6f, 1, new[]{0x20}); ev = Wait(srv,100);
    Check(ev.Count==2 && ev[0].Kind==PointerEvent.Mouse && ev[0].Down && ev[0].Code==0 && ev[0].Seat==2 && Math.Abs(ev[0].X-0.3f)<1e-4 && ev[1].Kind==PointerEvent.Key && ev[1].Code==0x20 && ev[1].Down, "left press + Space press become events");
    var st = srv.GetStats(2); Check(st.Connected && st.PingMs==a.PingMs && st.Address.StartsWith("127.0.0.1:") && st.Packets>=2, "host sees guest stats (ping "+st.PingMs+" ms, "+st.Address+")");
    a.Update(true, 0.5f, 0.5f, 1, new[]{0x20}); ev = Wait(srv,100);
    Check(ev.Count==0, "holding produces no repeat events");
    a.Update(true, 0.5f, 0.5f, 2, None); ev = Wait(srv,100);
    Check(ev.Count==3, "left up, right down, Space up ("+ev.Count+" events)");
    // throttle: idle state for 1s -> ~10 keepalives; moving -> capped ~70/s; burst after change
    Thread.Sleep(400); long before=a.PacketsSent; var until=DateTime.UtcNow.AddSeconds(1); while(DateTime.UtcNow<until){ a.Update(true,0.5f,0.5f,2,None); Thread.Sleep(2);} long idle=a.PacketsSent-before;
    Check(idle>=8 && idle<=13, "idle guest sends keepalives only ("+idle+"/s)");
    before=a.PacketsSent; until=DateTime.UtcNow.AddSeconds(1); float mv=0.1f; while(DateTime.UtcNow<until){ mv+=0.0005f; a.Update(true,mv,0.5f,2,None); Thread.Sleep(2);} long moving=a.PacketsSent-before;
    Check(moving>=40 && moving<=80, "moving pointer is rate-limited ("+moving+"/s)");
    ev = Wait(srv,50);
    // silence -> auto release
    ev = Wait(srv,1800);
    Check(ev.Count==1 && !ev[0].Down && ev[0].Code==1, "silent guest gets held button released");
    Check(!srv.TryGetPointer(2,out x,out y,out vis) && !srv.GetStats(2).Connected, "silent guest's pointer disappears");
    // wrong code, host seat, out-of-range seat
    var bad2 = new PointerLink("127.0.0.1", 47999, "WRONG1", 2); bad2.Update(true,0.1f,0.1f,1,None); ev=Wait(srv,150);
    r = bad2.GetReply(out age); Check(ev.Count==0 && r!=null && r.Status=="BADCODE" && srv.RejectedPackets>=1, "wrong code rejected");
    Thread.Sleep(1100);
    var host = new PointerLink("127.0.0.1", 47999, "ABC234", 1); host.Update(true,0.1f,0.1f,1,None); ev=Wait(srv,150);
    r = host.GetReply(out age); Check(ev.Count==0 && r!=null && r.Status=="BADSEAT", "host's own seat cannot be claimed");
    Thread.Sleep(1100);
    var four = new PointerLink("127.0.0.1", 47999, "ABC234", 4); four.Update(true,0.1f,0.1f,1,None); ev=Wait(srv,150);
    r = four.GetReply(out age); Check(ev.Count==0 && r!=null && r.Status=="BADSEAT", "seat beyond player count rejected");
    // seat taken by a second sender
    a.Update(true,0.2f,0.2f,0,None); Wait(srv,100); Thread.Sleep(1000);
    a.Update(true,0.21f,0.2f,0,None); Wait(srv,50);
    var dup = new PointerLink("127.0.0.1", 47999, "ABC234", 2); dup.Update(true,0.9f,0.9f,1,None); ev=Wait(srv,150);
    r = dup.GetReply(out age); srv.TryGetPointer(2,out x,out y,out vis);
    Check(ev.Count==0 && r!=null && r.Status=="TAKEN" && Math.Abs(x-0.21f)<1e-4, "second guest cannot hijack an occupied seat");
    // two guests, ordering
    var c = new PointerLink("127.0.0.1", 47999, "ABC234", 3);
    c.Update(true,0.7f,0.7f,1,None); Thread.Sleep(30); a.Update(true,0.2f,0.2f,1,None); ev=Wait(srv,150);
    Check(ev.Count==2 && ev[0].Seat==3 && ev[1].Seat==2 && ev[0].Order<ev[1].Order, "two guests' clicks keep arrival order");
    // invisible pointer releases buttons
    a.Update(false,0f,0f,1,None); ev=Wait(srv,100);
    Check(ev.Count==1 && ev[0].Seat==2 && !ev[0].Down, "leaving the stream window releases the button");
    // fast click: down and up 40 ms apart both arrive as events
    c.Update(true,0.7f,0.7f,0,None); Wait(srv,60); a.Update(true,0.4f,0.4f,1,None); Thread.Sleep(40); a.Update(true,0.4f,0.4f,0,None); ev=Wait(srv,120);
    int downs=0, ups=0; foreach(var e in ev){ if(e.Seat==2 && e.Kind==0){ if(e.Down) downs++; else ups++; } }
    Check(downs==1 && ups==1, "a quick 40 ms click arrives as one press and one release");
    // garbage straight at the socket
    var raw = new System.Net.Sockets.UdpClient(); raw.Connect("127.0.0.1",47999);
    foreach (var g in new[]{"", "hello", "SCP2 ABC234 2 x 1 0.5 0.5 1 - -1", "SCP2 ABC234 3 99999 1 NaN 0.5 1 - -1", new string('A',600), new string('A',5000)}) { var b=Encoding.ASCII.GetBytes(g); raw.Send(b,b.Length); }
    ev=Wait(srv,700); Check(ev.Count==0 && srv.Running && srv.LastError==null, "malformed and oversized datagrams ignored, server still up (err: "+srv.LastError+")");
    a.Update(true,0.33f,0.2f,0,None); Wait(srv,100); srv.TryGetPointer(2,out x,out y,out vis); Check(Math.Abs(x-0.33f)<1e-4, "server still handles guests after garbage");
    // mapper
    float mx,my;
    Check(VideoMapper.Map(960,540,1920,1080,2560,1440,out mx,out my) && Math.Abs(mx-0.5f)<1e-4 && Math.Abs(my-0.5f)<1e-4, "mapper: centre, same aspect");
    Check(VideoMapper.Map(240,0,1920,1080,1440,1080,out mx,out my) && Math.Abs(mx)<1e-4, "mapper: 4:3 picture in 16:9 window starts after the left bar");
    Check(!VideoMapper.Map(100,500,1920,1080,1440,1080,out mx,out my), "mapper: black bar is outside the picture");
    Check(VideoMapper.Map(0,140,1920,1200,1920,1080,out mx,out my) && Math.Abs(my-(140-60)/1080f)<1e-3, "mapper: 16:9 picture in 16:10 window, top bar");
    Check(string.Join(",", Array.ConvertAll(KeyNames.ParseList("Space, tab ,W, bogus;F5"), v=>v.ToString("X")))=="20,9,57,74", "key names parse");
    var addrs = LocalAddresses.Find(); Check(addrs!=null && !addrs.Contains("127.0.0.1"), "local address list ("+string.Join(", ",addrs.ToArray())+")");
    var sw = System.Diagnostics.Stopwatch.StartNew(); srv.Stop(); sw.Stop(); Check(!srv.Running && sw.ElapsedMilliseconds<1500, "server stops ("+sw.ElapsedMilliseconds+" ms)");
    var srv2 = new PointerServer(47999,"ABC234",4); srv2.Start(); Check(srv2.Running, "port can be reopened right after stop: "+srv2.LastError);
    var srv3 = new PointerServer(47999,"ABC234",4); srv3.Start(); if (Environment.OSVersion.Platform==PlatformID.Win32NT) Check(!srv3.Running && srv3.LastError!=null, "second listener on a busy port fails cleanly: "+srv3.LastError); else Console.WriteLine("SKIP  busy-port check (this test machine allows shared UDP ports; Windows does not)"); srv3.Stop(); srv2.Stop();
    Console.WriteLine(fails==0 ? "ALL PASSED" : fails+" FAILED"); return fails;
  }
}
