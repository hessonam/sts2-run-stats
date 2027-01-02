using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;

namespace RunStats;

/// <summary>
/// Protection that is not plain block: HP loss stopped by a Buffer or Intangible a teammate gave,
/// and the part of a card's block that comes from Dexterity a teammate gave.
/// </summary>
public static class TeamProtection
{
    private static readonly Dictionary<uint, (ulong giver, string power, int amount)> Stopped = new();
    private static readonly Dictionary<uint, (int block, List<(ulong giver, int amount)> parts)> Blocks = new();

    public static void Clear()
    {
        Stopped.Clear();
        Blocks.Clear();
    }

    public static void OnHpLossComputed(Creature target, decimal before, decimal after, IEnumerable<AbstractModel> modifiers)
    {
        if (!target.IsPlayer || target.CombatId is not uint id) return;
        Stopped.Remove(id);
        int stopped = (int)before - (int)after;
        if (stopped <= 0 || modifiers.OfType<PowerModel>().FirstOrDefault(p => p is BufferPower or IntangiblePower && p.Owner == target) is not { } power) return;
        // Read now: a Buffer is spent before the hit reaches the history.
        ulong giver = DamageAssists.Ledger.ActiveOwner(id, power.Id.Entry, power.Amount);
        if (giver != 0 && giver != target.Player!.NetId) Stopped[id] = (giver, power.Id.Entry, stopped);
    }

    public static void OnDamage(DamageReceivedEntry entry)
    {
        if (entry.Receiver.CombatId is not uint id || !Stopped.Remove(id, out var s)) return;
        ModEntry.Recorder?.RecordHook("DamageAssist", () => new
        {
            s.power, effect = "damagePrevented", playerNetId = s.giver.ToString(), s.amount,
            dealer = CombatEventData.Creature(entry.Dealer), target = CombatEventData.Creature(entry.Receiver),
        });
    }

    public static void OnBlockComputed(IEnumerable<AbstractModel> listeners, Creature target, decimal block, ValueProp props, CardPlay play, decimal actual)
    {
        if (target.CombatId is not uint id) return;
        Blocks.Remove(id);
        var models = listeners.ToList();
        decimal full = block;
        if (play.Card.Enchantment is { } enchantment)
        {
            full += enchantment.EnchantBlockAdditive(full);
            full *= enchantment.EnchantBlockMultiplicative(full);
        }
        decimal without = full;
        var given = new List<(ulong giver, decimal weight)>();
        foreach (AbstractModel m in models)
        {
            decimal amount = m.ModifyBlockAdditive(target, full, props, play.Card, play), own = amount;
            if (amount > 0 && m is DexterityPower p && p.Owner.CombatId is uint holder)
                foreach (var (giver, stacks) in DamageAssists.Ledger.Shares(holder, p.Id.Entry, p.Amount))
                {
                    if (giver == 0 || giver == p.Owner.Player?.NetId) continue;
                    decimal part = amount * Math.Min(1m, (decimal)stacks / p.Amount);
                    own -= part;
                    given.Add((giver, part));
                }
            full += amount;
            without += own;
        }
        if (given.Count == 0) return;
        foreach (AbstractModel m in models)
        {
            decimal factor = m.ModifyBlockMultiplicative(target, full, props, play.Card, play);
            full *= factor;
            without *= factor;
        }
        if ((int)Math.Max(0m, full) != (int)actual) return;
        int[] parts = AssistLedger.Split(Math.Max(0, (int)actual - (int)Math.Max(0m, without)), given.Select(g => g.weight).ToList());
        Blocks[id] = ((int)actual, given.Select((g, i) => (g.giver, parts[i])).Where(g => g.Item2 > 0).ToList());
    }

    public static IReadOnlyList<(ulong giver, int amount)> TakeBlockParts(uint receiver, int amount) =>
        Blocks.Remove(receiver, out var b) && b.block == amount ? b.parts : [];

    public static void OnBlockGained(BlockGainedEntry entry)
    {
        if (entry.CardPlay == null || entry.Receiver.CombatId is not uint id) return;
        foreach (var (giver, amount) in TakeBlockParts(id, entry.Amount))
            ModEntry.Recorder?.RecordHook("BlockAssist", () => new
            {
                power = "DEXTERITY_POWER", playerNetId = giver.ToString(), amount, receiver = CombatEventData.Creature(entry.Receiver),
            });
    }
}

/// <summary>Poison a player's attacks apply because of a teammate's Concoct.</summary>
public static class GivenPoison
{
    private sealed class Supply { public long Total; public readonly Dictionary<ulong, decimal> Given = new(); }

    private static readonly Dictionary<(uint enemy, ulong owner), Supply> Supplies = new();
    private static (uint enemy, ulong owner, Dictionary<ulong, decimal> shares)? _next;

    public static void Clear()
    {
        Supplies.Clear();
        _next = null;
    }

    public static void OnConcoct(ConcoctPower power, Creature? dealer, int unblocked, ValueProp props, Creature target)
    {
        if (dealer != power.Owner || !props.IsPoweredAttack() || unblocked <= 0) return;
        if (power.Owner.Player is not { } owner || power.Owner.CombatId is not uint holder || target.CombatId is not uint enemy || power.Amount <= 0) return;
        _next = (enemy, owner.NetId, DamageAssists.Ledger.Shares(holder, power.Id.Entry, power.Amount)
            .Where(s => s.Key != 0 && s.Key != owner.NetId).ToDictionary(s => s.Key, s => Math.Min(1m, (decimal)s.Value / power.Amount)));
    }

    public static void OnPowerChanged(PowerReceivedEntry entry)
    {
        if (entry.Power is not PoisonPower || entry.Amount <= 0 || entry.Power.Owner.CombatId is not uint enemy || entry.Applier?.Player is not { } owner) return;
        var key = (enemy, owner.NetId);
        if (!Supplies.TryGetValue(key, out Supply? supply)) Supplies[key] = supply = new();
        supply.Total += (long)entry.Amount;
        if (_next is not { } next || next.enemy != enemy || next.owner != owner.NetId) return;
        _next = null;
        foreach (var (giver, share) in next.shares) supply.Given[giver] = supply.Given.GetValueOrDefault(giver) + entry.Amount * share;
    }

    /// <summary>What teammates get of a tick: their part of all the Poison its owner put on this enemy.</summary>
    public static List<(ulong netId, int amount)> Credits(uint enemy, IReadOnlyList<(ulong netId, long amount)> paid)
    {
        var credits = new List<(ulong, int)>();
        foreach (var (owner, damage) in paid)
        {
            if (!Supplies.TryGetValue((enemy, owner), out Supply? supply) || supply.Given.Count == 0) continue;
            var givers = supply.Given.ToList();
            int[] parts = AssistLedger.Split((int)damage, [.. givers.Select(g => g.Value), Math.Max(0m, supply.Total - givers.Sum(g => g.Value))]);
            for (int i = 0; i < givers.Count; i++) if (parts[i] > 0) credits.Add((givers[i].Key, parts[i]));
        }
        return credits;
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.ModifyHpLost))]
public static class HpLossPatch
{
    [HarmonyPostfix]
    public static void Postfix(Creature target, decimal amount, DamagePreviewTiming timing, HpLossHookPhase phases, IEnumerable<AbstractModel> modifiers, decimal __result)
    {
        if (timing == DamagePreviewTiming.None && phases.HasFlag(HpLossHookPhase.AfterOsty))
            DamageAssists.Guard(() => TeamProtection.OnHpLossComputed(target, amount, __result, modifiers));
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.ModifyBlock))]
public static class BlockPatch
{
    [HarmonyPostfix]
    public static void Postfix(ICombatState combatState, Creature target, decimal block, ValueProp props, CardPlay? cardPlay, decimal __result)
    {
        if (cardPlay != null) DamageAssists.Guard(() => TeamProtection.OnBlockComputed(combatState.IterateHookListeners(), target, block, props, cardPlay, __result));
    }
}

[HarmonyPatch(typeof(ConcoctPower), nameof(ConcoctPower.AfterDamageGiven))]
public static class ConcoctPatch
{
    [HarmonyPrefix]
    public static void Prefix(ConcoctPower __instance, Creature? dealer, DamageResult result, ValueProp props, Creature target) =>
        DamageAssists.Guard(() => GivenPoison.OnConcoct(__instance, dealer, result.UnblockedDamage, props, target));
}

[HarmonyPatch(typeof(TemporaryDexterityPower), nameof(TemporaryDexterityPower.AfterSideTurnEnd))]
public static class GivenDexterityEndPatch
{
    [HarmonyPrefix]
    public static void Prefix(TemporaryDexterityPower __instance, IEnumerable<Creature> participants)
    {
        if (participants.Contains(__instance.Owner)) DamageAssists.Guard(() => DamageAssists.OnTemporaryPowerEnding(__instance, "DEXTERITY_POWER"));
    }
}

/// <summary>Logged for later: energy is not scored yet.</summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.PlayerCmd), nameof(MegaCrit.Sts2.Core.Commands.PlayerCmd.GainEnergy))]
public static class EnergyGainPatch
{
    [HarmonyPrefix]
    public static void Prefix(decimal amount, Player player)
    {
        if (amount > 0 && CombatManager.Instance.IsInProgress) ModEntry.Recorder?.RecordHook("EnergyGained", () => new { playerNetId = player.NetId.ToString(), amount });
    }
}
