using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace RunStats;

/// <summary>
/// Notes hits on an enemy that Poison or Doom was already going to kill. Poison ticks before the
/// enemy acts and Doom kills after it, so the log also says whether the enemy meant to attack.
/// The analysis page decides what such a hit was worth; the dashboard totals are not affected.
/// </summary>
public static class DyingEnemies
{
    public sealed record State(int Hp, int PoisonDue, int Doom, bool Attacks)
    {
        /// <summary>The same tests the game's health bar uses to show that an enemy is done for.</summary>
        public string? Killer => PoisonDue > 0 && PoisonDue >= Hp ? "POISON_POWER" : Doom > 0 && Doom >= Hp - PoisonDue ? "DOOM_POWER" : null;
    }

    private static readonly Dictionary<uint, State> Before = new();
    private static readonly Dictionary<uint, int> Ticks = new();

    public static void Clear()
    {
        Before.Clear();
        Ticks.Clear();
    }

    public static void OnBeforeHit(Creature target, CombatSide? side)
    {
        if (target.CombatId is not uint id) return;
        Before.Remove(id);
        if (target.IsPlayer || target.IsPet || target.Monster == null) return;
        // In the enemy's own turn Poison has already ticked; the next tick is a whole turn away.
        int poison = side == CombatSide.Player ? target.GetPower<PoisonPower>()?.CalculateTotalDamageNextTurn() ?? 0 : 0;
        int doom = target.GetPower<DoomPower>()?.Amount ?? 0;
        if (poison > 0 || doom > 0) Before[id] = new State(target.CurrentHp, poison, doom, target.Monster.IntendsToAttack);
    }

    public static void OnDamage(RunStatsSnapshot snapshot, DamageReceivedEntry entry)
    {
        if (entry.Receiver.CombatId is not uint id || !Before.Remove(id, out State? state) || state.Killer is not { } killer) return;
        ModEntry.Recorder?.RecordHook("DyingEnemyHit", () => new
        {
            target = CombatEventData.Creature(entry.Receiver), power = killer, attacks = state.Attacks,
            hpBefore = state.Hp, poisonDue = state.PoisonDue, doom = state.Doom,
            shares = SourcelessDamage.Owners(snapshot, entry.Receiver, killer).Select(o => new { playerNetId = o.netId.ToString(), o.stacks }).ToArray(),
        });
    }

    public static void OnPoisonTriggered(Creature enemy)
    {
        if (enemy.CombatId is uint id) Ticks[id] = 0;
    }

    /// <summary>Poison ticks once on its own. Every further tick is there because of Accelerant.</summary>
    public static void OnPoisonTick(Creature enemy, IReadOnlyList<(ulong netId, long amount)> paid)
    {
        if (enemy.CombatId is not uint id) return;
        int tick = Ticks[id] = Ticks.GetValueOrDefault(id) + 1;
        var holders = (enemy.CombatState?.GetOpponentsOf(enemy) ?? []).Where(c => c.IsAlive && c.Player != null)
            .Select(c => (c.Player!.NetId, c.GetPowerAmount<AccelerantPower>())).ToList();
        var extra = tick == 1 ? [] : AccelerantCredits(paid, holders);
        // An extra tick is Accelerant's doing whoever supplied the Poison.
        string power = extra.Count > 0 ? "ACCELERANT_POWER" : "CONCOCT_POWER";
        foreach (var (helper, amount) in extra.Count > 0 ? extra : GivenPoison.Credits(id, paid))
            ModEntry.Recorder?.RecordHook("DamageAssist", () => new
            {
                power, effect = "damageAdded", playerNetId = helper.ToString(), amount,
                dealer = (object?)null, target = CombatEventData.Creature(enemy),
            });
    }

    /// <summary>An extra tick is shared by Accelerant stacks; a player's part of their own Poison is not help.</summary>
    public static List<(ulong netId, int amount)> AccelerantCredits(IReadOnlyList<(ulong netId, long amount)> paid, IReadOnlyList<(ulong netId, int stacks)> holders)
    {
        var credits = new Dictionary<ulong, int>();
        foreach (var (owner, damage) in paid)
        {
            int[] parts = AssistLedger.Split((int)damage, holders.Select(h => (decimal)h.stacks).ToList());
            for (int i = 0; i < parts.Length; i++)
                if (parts[i] > 0 && holders[i].netId != owner) credits[holders[i].netId] = credits.GetValueOrDefault(holders[i].netId) + parts[i];
        }
        return credits.Select(c => (c.Key, c.Value)).ToList();
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.BeforeDamageReceived))]
public static class DyingEnemyPatch
{
    [HarmonyPrefix]
    public static void Prefix(ICombatState? combatState, Creature target) => DamageAssists.Guard(() => DyingEnemies.OnBeforeHit(target, combatState?.CurrentSide));
}

[HarmonyPatch(typeof(PoisonPower), nameof(PoisonPower.Trigger))]
public static class PoisonTriggerPatch
{
    [HarmonyPrefix]
    public static void Prefix(PoisonPower __instance) => DamageAssists.Guard(() => DyingEnemies.OnPoisonTriggered(__instance.Owner));
}

/// <summary>Block expires before start-of-turn block is gained, so the log needs the moment itself.</summary>
[HarmonyPatch(typeof(Hook), nameof(Hook.AfterBlockCleared))]
public static class BlockClearedPatch
{
    [HarmonyPrefix]
    public static void Prefix(Creature creature)
    {
        if (creature.IsPlayer) ModEntry.Recorder?.RecordHook("BlockCleared", () => new { player = CombatEventData.Creature(creature) });
    }
}
