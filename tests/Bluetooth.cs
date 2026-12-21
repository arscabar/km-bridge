using System.Reflection;

static partial class BridgeChecks
{
    static async Task Bluetooth(HostAgent host, ClientAgent client)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ClientAgent);
        var names = (Dictionary<string,string>)type.GetField("_idToName", flags)!.GetValue(client)!;
        names["mouse"] = "SM-M1300Q";
        void Change(bool? connected) =>
            type.GetMethod("UpdateConnection", flags)!.Invoke(client, ["mouse", connected]);

        // First request lost while the sender is unavailable.
        SimulateRunning(host, false);
        Change(true);
        await Task.Delay(90);
        Check(!client.IsActiveBridge && client.Pending, "lost takeover stays pending");
        SimulateRunning(host);
        await Until(() => client.IsActiveBridge && host.IsActiveBridge, "retry without Enter or Alt+Tab");
        Change(false);
        await Task.Delay(20);
        Change(true);
        await Task.Delay(500);
        Check(host.IsActiveBridge && client.IsActiveBridge, "20ms Bluetooth flap");
        Change(null);
        await Until(() => !host.IsActiveBridge && !client.IsActiveBridge, "watcher removal");
    }
}
