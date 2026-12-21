static partial class BridgeChecks
{
    // No desktop hooks, real input injection or traffic to configured PCs.
    static async Task Network()
    {
        using var a = Loopback();
        using var b = Loopback();
        using var stranger = Loopback();
        using var hostRoutes = Routes(a, b);
        using var clientRoutes = Routes(b, a);
        using var host = new HostAgent(a, hostRoutes);
        bool allow = false;
        using var receiver = new ClientAgent(b, clientRoutes, "test", (_, _, _) => allow);
        SimulateRunning(host);
        SimulateRunning(receiver);
        stranger.Send(new byte[] { PacketType.Takeover }, Endpoint(a));
        await Task.Delay(100);
        Check(!host.IsActiveBridge, "reject unconfigured endpoint");
        SimulateRunning(receiver, false);
        clientRoutes.SendControlToAll(PacketType.Takeover);
        await Task.Delay(130);
        Check(!host.IsActiveBridge && !hostRoutes.IsAnyAlive, "one-way request cannot take input");
        clientRoutes.SendControlToAll(PacketType.Release);
        await Task.Delay(100);
        b.Send(new byte[] { PacketType.Pong }, Endpoint(a));
        await Until(() => hostRoutes.IsAnyAlive, "late response proves connectivity");
        Check(!host.IsActiveBridge, "late response cannot restore cancelled takeover");
        SimulateRunning(receiver);
        clientRoutes.SendControlToAll(PacketType.Takeover);
        await Until(() => host.IsActiveBridge && receiver.IsActiveBridge, "switch without key");
        byte[] dummy = [PacketType.KeyEvent, 0, 0, 0, 0, 0, 0, 0, 0];
        a.Send(dummy, Endpoint(b));
        await Until(() => host.InputBlocked, "Windows input failure feedback");
        allow = true;
        a.Send(dummy, Endpoint(b));
        await Until(() => !host.InputBlocked, "input recovered");
        host.ForceLocal();
        await Until(() => !host.IsActiveBridge && !receiver.IsActiveBridge, "local reclaim");
        clientRoutes.SendControlToAll(PacketType.Takeover);
        await Until(() => receiver.IsActiveBridge, "second switch");
        clientRoutes.SendControlToAll(PacketType.Release);
        await Until(() => !host.IsActiveBridge && !receiver.IsActiveBridge, "disconnect");
        clientRoutes.SendControlToAll(PacketType.Takeover);
        await Until(() => receiver.IsActiveBridge, "rejoin");
        SimulateRunning(receiver, false);
        await Task.Delay(6200);
        host.CheckConnection();
        Check(!host.IsActiveBridge && !hostRoutes.IsAnyAlive, "peer vanished, return local");
        SimulateRunning(receiver);
        clientRoutes.SendControlToAll(PacketType.Takeover);
        await Until(() => host.IsActiveBridge && receiver.IsActiveBridge, "recovery");
        hostRoutes.Enabled = clientRoutes.Enabled = true;
        await Task.Delay(1300);
        Check(receiver.IsActiveBridge && host.IsActiveBridge, "heartbeat across active peers");
        host.ForceLocal();
        await Until(() => !receiver.IsActiveBridge, "reclaimed despite active link");
        await Task.Delay(550);
        await Bluetooth(host, receiver);
    }
}
