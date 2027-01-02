namespace RunStats;

/// <summary>
/// Who owns the turns of a duration debuff. Its strength does not depend on its stacks, so the
/// oldest stacks are the ones in effect and later ones only extend it: the credit goes to the
/// owner of the oldest stack left. Stacks the game has ticked off are dropped on reading.
/// </summary>
public sealed class DebuffLedger
{
    private readonly Dictionary<(uint creature, string power), List<(ulong netId, long stacks)>> _stacks = new();

    public void Clear() => _stacks.Clear();

    /// <summary>Net ID 0 stands for stacks no player applied.</summary>
    public void Add(uint creature, string power, ulong netId, long stacks)
    {
        if (stacks <= 0) return;
        if (!_stacks.TryGetValue((creature, power), out var list)) _stacks[(creature, power)] = list = new();
        list.Add((netId, stacks));
    }

    public ulong ActiveOwner(uint creature, string power, long currentStacks)
    {
        if (currentStacks <= 0 || !_stacks.TryGetValue((creature, power), out var list)) return 0;
        long excess = list.Sum(s => s.stacks) - currentStacks;
        while (excess > 0)
        {
            long take = Math.Min(excess, list[0].stacks);
            excess -= take;
            if (take == list[0].stacks) list.RemoveAt(0);
            else list[0] = (list[0].netId, list[0].stacks - take);
        }
        return list.Count == 0 ? 0 : list[0].netId;
    }

    /// <summary>Damage that exists only because of Vulnerable. Overkill is not in <paramref name="dealt"/>.</summary>
    public static int Added(int dealt, decimal without) => Math.Max(0, dealt - (int)without);

    public static int Prevented(decimal actual, decimal without) => Math.Max(0, (int)without - (int)actual);
}
