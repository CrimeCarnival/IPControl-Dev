namespace IPControl.Agent;

internal sealed class InputDiagnostics
{
    private readonly object _sync = new();
    private long _lastPacketTicks;
    private long _lastFlushTicks;
    private int _gen0;
    private int _gen1;
    private int _gen2;
    private int _packets;
    private int _flushes;
    private int _maxPacketGapMs;
    private int _maxFlushGapMs;
    private int _moveDeltaAbs;
    private string _summary = "Diagnostics: waiting for input";

    public string Summary
    {
        get
        {
            lock (_sync)
            {
                return _summary;
            }
        }
    }

    public void PacketReceived()
    {
        long now = Environment.TickCount64;
        lock (_sync)
        {
            if (_lastPacketTicks != 0)
            {
                _maxPacketGapMs = Math.Max(_maxPacketGapMs, (int)Math.Min(int.MaxValue, now - _lastPacketTicks));
            }
            _lastPacketTicks = now;
            _packets++;
        }
    }

    public void MoveQueued(int deltaX, int deltaY)
    {
        lock (_sync)
        {
            _moveDeltaAbs += Math.Abs(deltaX) + Math.Abs(deltaY);
        }
    }

    public void MouseFlushed()
    {
        long now = Environment.TickCount64;
        lock (_sync)
        {
            if (_lastFlushTicks != 0)
            {
                _maxFlushGapMs = Math.Max(_maxFlushGapMs, (int)Math.Min(int.MaxValue, now - _lastFlushTicks));
            }
            _lastFlushTicks = now;
            _flushes++;
        }
    }

    public void Start()
    {
        _gen0 = GC.CollectionCount(0);
        _gen1 = GC.CollectionCount(1);
        _gen2 = GC.CollectionCount(2);

        Thread thread = new(Loop)
        {
            IsBackground = true,
            Name = "IPControl diagnostics"
        };
        thread.Start();
    }

    private void Loop()
    {
        while (true)
        {
            Thread.Sleep(1000);

            int gen0 = GC.CollectionCount(0);
            int gen1 = GC.CollectionCount(1);
            int gen2 = GC.CollectionCount(2);

            lock (_sync)
            {
                _summary =
                    $"Diagnostics: packets/s={_packets}, flushes/s={_flushes}, maxPacketGap={_maxPacketGapMs}ms, maxFlushGap={_maxFlushGapMs}ms, moveAbs/s={_moveDeltaAbs}, GCΔ={gen0 - _gen0}/{gen1 - _gen1}/{gen2 - _gen2}";

                _packets = 0;
                _flushes = 0;
                _maxPacketGapMs = 0;
                _maxFlushGapMs = 0;
                _moveDeltaAbs = 0;
                _gen0 = gen0;
                _gen1 = gen1;
                _gen2 = gen2;
            }
        }
    }
}
