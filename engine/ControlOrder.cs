// Sequence numbers belong to one sender, including all its network paths.
// Keep the first byte compatible with the original single-byte protocol.
internal sealed class ControlOrder
{
    private long last;
    public byte[] Next(byte signal)
    {
        lock (this)
        {
            last = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            var packet = new byte[9];
            packet[0] = signal;
            BitConverter.TryWriteBytes(packet.AsSpan(1), last);
            return packet;
        }
    }

    public bool Accept(byte[] packet)
    {
        lock (this)
        {
            if (packet.Length == 1) return last == 0;
            if (packet.Length != 9) return false;
            long number = BitConverter.ToInt64(packet, 1);
            if (number <= last) return false;
            last = number;
            return true;
        }
    }
}
