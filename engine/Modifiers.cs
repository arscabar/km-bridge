// Track only remote modifiers, never typed text. A lost key-up must not
// leave Alt or Ctrl held after switching back or losing connectivity.
internal sealed class Modifiers
{
    private readonly Dictionary<ushort, (ushort scan, uint flags)> held = new();

    public void Observe(ushort vk, ushort scan, uint flags)
    {
        if (vk is not (>= 0xA0 and <= 0xA5 or 0x5B or 0x5C)) return;
        lock (held)
        {
            if ((flags & 0x80) != 0) held.Remove(vk);
            else held[vk] = (scan, flags);
        }
    }

    public bool Down(ushort left, ushort right)
    {
        lock (held) return held.ContainsKey(left) || held.ContainsKey(right);
    }

    public void Release(Action<ushort, ushort, uint> send)
    {
        lock (held)
        {
            foreach (var (vk, key) in held) send(vk, key.scan, key.flags | 0x80);
            held.Clear();
        }
    }
}
