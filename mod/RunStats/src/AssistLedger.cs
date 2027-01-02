namespace RunStats;

/// <summary>Who supplied the stacks of a power on one creature, oldest first.</summary>
public sealed class AssistLedger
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

    /// <summary>Removes stacks: those of <paramref name="first"/> before anyone else's, oldest first.</summary>
    public void Take(uint creature, string power, long stacks, ulong first = 0)
    {
        if (!_stacks.TryGetValue((creature, power), out var list)) return;
        if (first != 0) Remove(s => s.netId == first);
        Remove(_ => true);

        void Remove(Func<(ulong netId, long stacks), bool> from)
        {
            for (int i = 0; i < list.Count && stacks > 0;)
            {
                if (!from(list[i])) { i++; continue; }
                long take = Math.Min(stacks, list[i].stacks);
                stacks -= take;
                if (take == list[i].stacks) list.RemoveAt(i);
                else list[i] = (list[i].netId, list[i].stacks - take);
            }
        }
    }

    /// <summary>
    /// The owner of a duration debuff. Its strength does not depend on its stacks, so the oldest
    /// stacks are the ones in effect and later ones only extend it.
    /// </summary>
    public ulong ActiveOwner(uint creature, string power, long currentStacks)
    {
        var list = Current(creature, power, currentStacks);
        return list.Count == 0 ? 0 : list[0].netId;
    }

    /// <summary>Stacks by player, for powers such as Strength whose every stack counts.</summary>
    public Dictionary<ulong, long> Shares(uint creature, string power, long currentStacks) =>
        Current(creature, power, currentStacks).GroupBy(s => s.netId).ToDictionary(g => g.Key, g => g.Sum(s => s.stacks));

    // Stacks the game has removed without an entry are dropped on reading.
    private List<(ulong netId, long stacks)> Current(uint creature, string power, long currentStacks)
    {
        if (currentStacks <= 0 || !_stacks.TryGetValue((creature, power), out var list)) return new();
        Take(creature, power, list.Sum(s => s.stacks) - currentStacks);
        return list;
    }

    /// <summary>Damage that exists only because of the help. Overkill is not in <paramref name="dealt"/>.</summary>
    public static int Added(int dealt, decimal without) => Math.Max(0, dealt - (int)without);

    public static int Prevented(decimal actual, decimal without) => Math.Max(0, (int)without - (int)actual);

    /// <summary>
    /// Divides a whole number by weight. The parts always add up to <paramref name="total"/>, so
    /// two multipliers on one hit never claim more than they added together.
    /// </summary>
    public static int[] Split(int total, IReadOnlyList<decimal> weights)
    {
        decimal sum = weights.Sum();
        if (sum <= 0) return new int[weights.Count];
        var exact = weights.Select(w => total * w / sum).ToArray();
        var parts = exact.Select(e => (int)e).ToArray();
        foreach (int i in Enumerable.Range(0, parts.Length).OrderByDescending(i => exact[i] - parts[i]).Take(total - parts.Sum())) parts[i]++;
        return parts;
    }
}
