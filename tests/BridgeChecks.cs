using System.Net;
using System.Net.Sockets;
using System.Reflection;

static partial class BridgeChecks
{
    static void Check(bool ok, string test)
    {
        if (!ok) throw new Exception(test);
        Console.WriteLine($"PASS {test}");
    }

    static async Task Until(Func<bool> condition, string test)
    {
        for (int i = 0; i < 150 && !condition(); i++) await Task.Delay(10);
        Check(condition(), test);
    }

    static void SimulateRunning(IBridgeAgent agent, bool value = true) =>
        agent.GetType().GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(agent, value);

    static IPEndPoint Endpoint(UdpClient socket) => (IPEndPoint)socket.Client.LocalEndPoint!;
    static UdpClient Loopback() => new(new IPEndPoint(IPAddress.Loopback, 0));
    static MultiPeerManager Routes(UdpClient from, UdpClient to) =>
        new(from, [new ResolvedTarget("test", [Endpoint(to)], "M1300Q")]);

    static async Task Main()
    {
        var m = new MotionWindow(60);
        Check(!m.Moved(1, 0, 0) && !m.Moved(2, 1400, 900) &&
            !m.Moved(600, 10, 10), "isolated VM cursor warp and stale samples");
        Check(!m.Moved(601, 40, 10) && m.Moved(602, 70, 10), "physical return");
        var c = new ClientSwitch();
        Check(c.Request(1) && !c.Active(1) && c.Pending(1), "pending until confirmed");
        Check(!c.Request(100) && c.Request(901), "lost confirmation retry");
        c.Confirm(902);
        Check(c.Active(903) && !c.Active(6902), "confirmation expires");
        c.Clear(8000);
        Check(!c.Request(8050) && c.Request(8600), "ignore residual motion");
        var send = new ControlOrder();
        var receive = new ControlOrder();
        var old = send.Next(PacketType.Takeover);
        var newer = send.Next(PacketType.Release);
        Check(receive.Accept(newer) && !receive.Accept(old) && !receive.Accept(newer),
            "dual route reordering and duplicates");
        var modifiers = new Modifiers();
        modifiers.Observe(0x41, 0, 0);
        modifiers.Observe(0xA5, 56, 1);
        Check(modifiers.Down(0xA4, 0xA5), "remote Alt state");
        int releases = 0;
        modifiers.Release((vk, scan, f) =>
        {
            if (vk != 0xA5 || scan != 56 || f != 0x81) throw new Exception("incorrect release");
            releases++;
        });
        modifiers.Release((_, _, _) => releases++);
        Check(releases == 1 && !modifiers.Down(0xA4, 0xA5), "release only held Alt once");
        var lan = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 49150);
        var vpn = new IPEndPoint(IPAddress.Parse("192.0.2.2"), 49150);
        var route = new TargetRoute("B", [lan, vpn]);
        route.MarkAlive(lan.Address, 100);
        route.MarkAlive(vpn.Address, 3000);
        route.SelectBestPeer(6200);
        Check(route.ActivePeer == vpn, "LAN timeout selects VPN");
        route.MarkAlive(lan.Address, 6400);
        Check(route.ActivePeer == lan, "LAN preferred after recovery");
        await Network();
        await Restart();
    }
}
