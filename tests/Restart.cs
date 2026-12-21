static partial class BridgeChecks
{
    static async Task Restart()
    {
        using var a = Loopback();
        using var b = Loopback();
        using var clientRoutes = Routes(b, a);
        var original = new ClientAgent(b, clientRoutes, "test", (_, _, _) => true);
        SimulateRunning(original);
        using (var oldRoutes = Routes(a, b))
        using (var oldHost = new HostAgent(a, oldRoutes))
        {
            SimulateRunning(oldHost);
            clientRoutes.SendControlToAll(PacketType.Takeover);
            await Until(() => oldHost.IsActiveBridge && original.IsActiveBridge, "cold start handshake");
            // Simulate a crash with no clean release.
            SimulateRunning(oldHost, false);
        }
        using var hostRoutes = Routes(a, b);
        using var host = new HostAgent(a, hostRoutes);
        SimulateRunning(host);
        clientRoutes.Enabled = true;
        await Until(() => !original.IsActiveBridge && !host.IsActiveBridge, "host restart clears stale selection");
        clientRoutes.SendControlToAll(PacketType.Takeover);
        await Until(() => original.IsActiveBridge && host.IsActiveBridge, "switch after host restart");
        clientRoutes.Enabled = false;
        SimulateRunning(original, false);
        original.Dispose();
        using var newRoutes = Routes(b, a);
        using var receiver = new ClientAgent(b, newRoutes, "test", (_, _, _) => true);
        SimulateRunning(receiver);
        receiver.ResetReceiver();
        await Until(() => !host.IsActiveBridge && !receiver.IsActiveBridge, "receiver restart clears old routing");
        newRoutes.SendControlToAll(PacketType.Takeover);
        await Until(() => receiver.IsActiveBridge && host.IsActiveBridge, "switch after receiver restart");
    }
}
