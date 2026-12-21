namespace LLATIA.Agent.State;

public static class AdaptiveHistoryPageSizer
{
    public static int NextSmaller(int currentLimit)
    {
        if (currentLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentLimit));
        }

        return currentLimit == 1 ? 1 : Math.Max(1, currentLimit / 2);
    }
}
