namespace YMM4FastVideoEncoder.Core.Rendering;

internal sealed class PluginLaneDispatcher
{
    private readonly int[] _normal;
    private readonly int[] _lane;
    private int _nextNormal = -1;
    private int _nextLane = -1;

    public PluginLaneDispatcher(IReadOnlyList<bool> laneFlags)
    {
        var normal = new List<int>(laneFlags.Count);
        var lane = new List<int>();
        for (var i = 0; i < laneFlags.Count; i++)
        {
            if (laneFlags[i])
                lane.Add(i);
            else
                normal.Add(i);
        }

        _normal = [.. normal];
        _lane = [.. lane];
    }

    public Lock SourceLock { get; } = new();

    public int LaneCount => _lane.Length;

    public bool TryTake(bool isLaneWorker, out int index)
    {
        if (isLaneWorker)
        {
            var laneIndex = Interlocked.Increment(ref _nextLane);
            if (laneIndex < _lane.Length)
            {
                index = _lane[laneIndex];
                return true;
            }
        }

        var normalIndex = Interlocked.Increment(ref _nextNormal);
        if (normalIndex < _normal.Length)
        {
            index = _normal[normalIndex];
            return true;
        }

        index = -1;
        return false;
    }

    public IDisposable Own(IDisposable source) => new LockedRelease(source, SourceLock);

    private sealed class LockedRelease(IDisposable source, Lock gate) : IDisposable
    {
        public void Dispose()
        {
            lock (gate)
                source.Dispose();
        }
    }
}
