namespace AutoRetainer.Modules;

internal static class MarketRule
{
    internal static int Target(int current, long lowest, int maxDrop)
    {
        if(lowest <= 1 || lowest > current || maxDrop is < 1 or > 100) return 0;
        var candidate = (int)lowest - 1;
        return (current - candidate) * 100L <= current * (long)maxDrop ? candidate : 0;
    }
}
