// Ignore isolated cursor warps (VM capture, monitor changes) and small jitter.
internal sealed class MotionWindow(int threshold)
{
    private long start;
    private int x, y, distance, samples;

    public void Reset() => samples = 0;

    public bool Moved(long now, int nextX, int nextY)
    {
        if (samples == 0 || now - start > 300)
        {
            start = now;
            distance = samples = 0;
        }
        else
        {
            int step = Math.Abs(nextX - x) + Math.Abs(nextY - y);
            if (step == 0) return false;
            distance += Math.Min(step, threshold / 2);
        }
        x = nextX;
        y = nextY;
        samples++;
        return distance >= threshold;
    }
}

// Acknowledgements renew a short lease. Never re-request on a timer alone:
// after a local reclaim only fresh mouse activity may request control again.
internal sealed class ClientSwitch
{
    private long quietUntil, renewAt, expiresAt, pendingUntil;
    public bool Active(long now) => now < Interlocked.Read(ref expiresAt);
    public bool Pending(long now) => !Active(now) && now < Interlocked.Read(ref pendingUntil);

    public bool Request(long now, bool connected = false)
    {
        lock (this)
        {
            if (now < quietUntil || (!connected && now < renewAt)) return false;
            renewAt = now + 900;
            pendingUntil = now + 2500;
            return true;
        }
    }

    public void Confirm(long now)
    {
        lock (this)
        {
            pendingUntil = quietUntil = 0;
            renewAt = now + 3500;
            expiresAt = now + 6000;
        }
    }

    public void Clear(long now, bool reclaimed = true)
    {
        lock (this)
        {
            if (!reclaimed && expiresAt == 0) return;
            expiresAt = renewAt = pendingUntil = 0;
            if (reclaimed) quietUntil = now + 500;
        }
    }
}
