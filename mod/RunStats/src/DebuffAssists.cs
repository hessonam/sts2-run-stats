using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace RunStats;

/// <summary>
/// Records what a player's Vulnerable added to hits on an enemy and what their Weak took off its
/// attacks. Each hit's damage pipeline is re-run without that one debuff; the difference is
/// written to the event log when the hit lands. The dashboard totals are not affected.
/// </summary>
public static class DebuffAssists
{
    private sealed record Pending(string Debuff, ulong Applier, decimal Actual, decimal Without);

    private static readonly DebuffLedger Ledger = new();
    private static readonly Dictionary<(uint dealer, uint target), Pending> Hits = new();

    public static void Clear()
    {
        Ledger.Clear();
        Hits.Clear();
    }

    public static void OnPowerChanged(PowerReceivedEntry entry)
    {
        if (entry.Power is not (VulnerablePower or WeakPower) || entry.Amount <= 0) return;
        if (!entry.Power.Owner.IsMonster || entry.Power.Owner.CombatId is not uint id) return;
        var applier = entry.Applier?.Player ?? entry.Applier?.PetOwner;
        Ledger.Add(id, entry.Power.Id.Entry, applier?.NetId ?? 0, (long)entry.Amount);
    }

    public static void OnDamageComputed(IRunState runState, ICombatState? combatState, Creature target, Creature dealer,
        decimal baseDamage, ValueProp props, CardModel? cardSource, CardPlay? cardPlay, decimal actual)
    {
        if (dealer.CombatId is not uint dealerId || target.CombatId is not uint targetId) return;
        Hits.Remove((dealerId, targetId));
        PowerModel? power = target.IsMonster ? target.GetPower<VulnerablePower>()
            : dealer.IsMonster ? dealer.GetPower<WeakPower>() : null;
        if (power == null) return;
        ulong applier = Ledger.ActiveOwner(power.Owner.CombatId ?? 0, power.Id.Entry, power.Amount);
        if (applier == 0) return;
        // The replica must reproduce the game's own result before its counterfactual is trusted.
        if ((int)Pipeline(null) != (int)actual) return;
        Hits[(dealerId, targetId)] = new Pending(power.Id.Entry, applier, actual, Pipeline(power));

        decimal Pipeline(AbstractModel? skip)
        {
            decimal num = baseDamage;
            if (cardSource?.Enchantment is { } enchantment)
            {
                num += enchantment.EnchantDamageAdditive(num, props);
                num *= enchantment.EnchantDamageMultiplicative(num, props);
            }
            var models = runState.IterateHookListeners(combatState).Where(m => !ReferenceEquals(m, skip)).ToList();
            foreach (AbstractModel m in models) num += m.ModifyDamageAdditive(target, num, props, dealer, cardSource, cardPlay);
            foreach (AbstractModel m in models) num *= m.ModifyDamageMultiplicative(target, num, props, dealer, cardSource, cardPlay);
            foreach (AbstractModel m in models) num *= m.ModifyDamageMultiplicativeLate(target, num, props, dealer, cardSource, cardPlay);
            foreach (AbstractModel m in models) num = Math.Min(num, m.ModifyDamageCap(target, props, dealer, cardSource, cardPlay));
            return Math.Max(0m, num);
        }
    }

    public static void OnDamage(DamageReceivedEntry entry)
    {
        if (!entry.Result.Props.IsPoweredAttack()) return;
        if (entry.Dealer?.CombatId is not uint dealerId || entry.Receiver.CombatId is not uint targetId) return;
        if (!Hits.Remove((dealerId, targetId), out Pending? hit)) return;
        bool added = entry.Receiver.IsMonster;
        int amount = added ? DebuffLedger.Added(entry.Result.TotalDamage, hit.Without) : DebuffLedger.Prevented(hit.Actual, hit.Without);
        if (amount == 0) return;
        ModEntry.Recorder?.RecordHook("DebuffAssist", () => new
        {
            debuff = hit.Debuff, effect = added ? "damageAdded" : "damagePrevented", applierNetId = hit.Applier.ToString(), amount,
            dealer = CombatEventData.Creature(entry.Dealer), target = CombatEventData.Creature(entry.Receiver),
        });
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.ModifyDamage))]
public static class DebuffAssistPatch
{
    [HarmonyPostfix]
    public static void Postfix(IRunState runState, ICombatState? combatState, Creature? target, Creature? dealer, decimal damage, ValueProp props,
        CardModel? cardSource, CardPlay? cardPlay, ModifyDamageHookType modifyDamageHookType, CardPreviewMode previewMode, decimal __result)
    {
        try
        {
            if (previewMode != CardPreviewMode.None || modifyDamageHookType != ModifyDamageHookType.All) return;
            if (target == null || dealer == null || target.IsMonster == dealer.IsMonster || !props.IsPoweredAttack()) return;
            DebuffAssists.OnDamageComputed(runState, combatState, target, dealer, damage, props, cardSource, cardPlay, __result);
        }
        catch (Exception e)
        {
            Godot.GD.PushWarning("[RunStats] debuff assist hook failed: " + e);
        }
    }
}
