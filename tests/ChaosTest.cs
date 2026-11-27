using System; using System.Collections.Generic; using System.Net; using System.Net.Sockets; using System.Threading; using SharedControl.Net;
// A bad link on purpose (method from the co-op playbook's network-chaos-testing page):
// a UDP relay between guest and host that drops, duplicates, delays and reorders datagrams.
sealed class Relay {
  readonly UdpClient front; readonly UdpClient back = new UdpClient(); readonly Random rng; readonly double loss, dup; readonly int minDelay, maxDelay;
  IPEndPoint guest; volatile bool run = true; public int Seen, Dropped, Duplicated;
  readonly List<KeyValuePair<DateTime, Action>> queue = new List<KeyValuePair<DateTime, Action>>();
  public Relay(int listen, int target, double loss, double dup, int minDelay, int maxDelay, int seed){
    front = new UdpClient(new IPEndPoint(IPAddress.Loopback, listen)); back.Connect("127.0.0.1", target); rng = new Random(seed);
    this.loss=loss; this.dup=dup; this.minDelay=minDelay; this.maxDelay=maxDelay;
    front.Client.ReceiveTimeout = 100; back.Client.ReceiveTimeout = 100;
    new Thread(() => Pump(front, true)){IsBackground=true}.Start(); new Thread(() => Pump(back, false)){IsBackground=true}.Start(); new Thread(Deliver){IsBackground=true}.Start(); }
  void Pump(UdpClient from, bool up){ while(run){ try { IPEndPoint ep = new IPEndPoint(IPAddress.Any,0); byte[] d = from.Receive(ref ep); if(up) guest = ep;
        lock(queue){ Seen++; if(rng.NextDouble() < loss){ Dropped++; continue; } int copies = rng.NextDouble() < dup ? 2 : 1; if(copies==2) Duplicated++;
          for(int i=0;i<copies;i++){ byte[] c = d; DateTime at = DateTime.UtcNow.AddMilliseconds(rng.Next(minDelay, maxDelay+1));
            queue.Add(new KeyValuePair<DateTime, Action>(at, () => { try { if(up) back.Send(c, c.Length); else if(guest!=null) front.Send(c, c.Length, guest); } catch(Exception){} })); } } } catch(SocketException){} catch(ObjectDisposedException){ break; } } }
  void Deliver(){ while(run){ List<Action> due = new List<Action>(); lock(queue){ DateTime now = DateTime.UtcNow; for(int i=queue.Count-1;i>=0;i--) if(queue[i].Key <= now){ due.Add(queue[i].Value); queue.RemoveAt(i); } } foreach(var a in due) a(); Thread.Sleep(1); } }
  public void Stop(){ run=false; front.Close(); back.Close(); }
}
static class ChaosTest {
  static int fails; static void Check(bool ok, string what){ Console.WriteLine((ok?"PASS  ":"FAIL  ")+what); if(!ok) fails++; }
  static void Profile(string name, double loss, double dup, int minDelay, int maxDelay, int clicks, double minDelivered, int port){
    var srv = new PointerServer(port, "CHAOS234", 4); srv.Start(); srv.SetHostInfo(1920,1080,0,2,1);
    var relay = new Relay(port+1, port, loss, dup, minDelay, maxDelay, 1234);
    var link = new PointerLink("127.0.0.1", port+1, "CHAOS234", 2);
    var ev = new List<PointerEvent>(); int downs=0, ups=0, held=0, doublePress=0, strayUp=0; float lastX=-1; int wrongPos=0;
    Action drain = () => { ev.Clear(); srv.Drain(ev); foreach(var e in ev){ if(e.Kind!=PointerEvent.Mouse || e.Code!=0) continue;
        if(e.Down){ if(held==1) doublePress++; held=1; downs++; lastX=e.X; if(Math.Abs(e.X - e.Y) > 0.02f) wrongPos++; } else { if(held==0) strayUp++; held=0; ups++; } } };
    var rnd = new Random(99);
    Action<double,bool,float> run = (seconds, pressed, p) => { var until = DateTime.UtcNow.AddSeconds(seconds); while(DateTime.UtcNow < until){ link.Update(true, p, p, pressed?1:0, null); drain(); Thread.Sleep(3);} };
    run(0.5, false, 0.1f);
    for(int i=0;i<clicks;i++){ float p = 0.1f + 0.8f*(float)rnd.NextDouble(); run(0.08, false, p); run(0.06 + 0.06*rnd.NextDouble(), true, p); run(0.12, false, p); }
    run(0.6, false, 0.5f);
    float fx,fy; bool vis; srv.TryGetPointer(2, out fx, out fy, out vis);
    Console.WriteLine("  ["+name+"] datagrams "+relay.Seen+", dropped "+relay.Dropped+", duplicated "+relay.Duplicated+"; clicks sent "+clicks+", presses seen "+downs+", releases seen "+ups);
    Check(doublePress==0 && strayUp==0, name+": never a press without release before it, never a stray release");
    Check(held==0 && downs==ups, name+": nothing left held at the end");
    Check(downs <= clicks, name+": no click applied twice (duplicates and reordering ignored)");
    Check(downs >= clicks*minDelivered, name+": at least "+(int)(minDelivered*100)+"% of clicks arrive ("+downs+"/"+clicks+")");
    Check(wrongPos==0, name+": every click lands where it was made");
    Check(vis && Math.Abs(fx-0.5f)<0.01f, name+": after the chaos the host holds the guest's latest position (no stale win)");
    link.Dispose(); relay.Stop(); srv.Stop();
  }
  static int Main(){
    Profile("clean",      0.00, 0.00,  0,   0, 60, 1.00, 48100);
    Profile("typical wifi (2% loss, 20-40 ms)", 0.02, 0.01, 20,  40, 60, 0.98, 48110);
    Profile("bad wifi (10% loss, 30-120 ms, reordering)", 0.10, 0.05, 30, 120, 60, 0.95, 48120);
    Profile("hell (30% loss, 50-300 ms)", 0.30, 0.10, 50, 300, 60, 0.80, 48130);
    Console.WriteLine(fails==0 ? "ALL PASSED" : fails+" FAILED"); return fails; }
}
