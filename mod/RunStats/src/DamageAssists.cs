using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace RunStats;

/// <summary>
/// Records how much of each hit on an enemy came from the attacker's teammates, and how much of
/// each enemy attack players' debuffs stopped. The game's damage pipeline is re-run without that
/// help; the difference is shared out by how much each part raised (or lowered) the hit, and
/// written to the event log when the hit lands. The dashboard totals are not affected.
/// </summary>
public static class DamageAssists
{
    private sealed record Part(ulong Player, string Power, decimal Weight);
    private sealed record Pending(bool Added, ulong Attacker, decimal Actual, decimal Without, List<Part> Parts, List<Part> Replay, int Extra);

    internal static readonly AssistLedger Ledger = new();
    private static readonly Dictionary<(uint dealer, uint target), Pending> Hits = new();
    private static readonly Dictionary<CardModel, List<Part>> Replays = new();
    private static readonly List<(uint creature, string power, long amount, ulong giver)> Expiring = new();

    public static void Clear()
    {
        Ledger.Clear();
        Hits.Clear();
        Replays.Clear();
        Expiring.Clear();
    }

    private static ulong PlayerOf(Creature? c) => (c?.Player ?? c?.PetOwner)?.NetId ?? 0;

    public static void OnPowerChanged(PowerReceivedEntry entry)
    {
        PowerModel power = entry.Power;
        if (power.Owner.CombatId is not uint id) return;
        string name = power.Id.Entry;
        long amount = (long)entry.Amount;
        if (amount > 0) Ledger.Add(id, name, PlayerOf(entry.Applier), amount);
        else if (power is StrengthPower or VigorPower or DexterityPower)
        {
            // The game books the end of temporary Strength or Dexterity to its holder, not to its giver.
            int i = Expiring.FindIndex(e => e.power == name && e.creature == id && e.amount == -amount);
            Ledger.Take(id, name, -amount, i < 0 ? PlayerOf(entry.Applier) : Expiring[i].giver);
            if (i >= 0) Expiring.RemoveAt(i);
        }
    }

    public static void OnTemporaryPowerEnding(PowerModel temporary, string power)
    {
        if (!temporary.Owner.IsMonster && temporary.Owner.CombatId is uint id && temporary.Amount > 0) Expiring.Add((id, power, temporary.Amount, PlayerOf(temporary.Applier)));
    }

    /// <summary>Tag Team makes a teammate's attack play again. Those plays are its doing.</summary>
    public static void OnPlayCount(CardModel card, IEnumerable<AbstractModel> modifiers)
    {
        Replays.Remove(card);
        var extra = modifiers.OfType<TagTeamPower>().Where(p => PlayerOf(p.Applier) != 0)
            .Select(p => new Part(PlayerOf(p.Applier), p.Id.Entry, p.Amount)).ToList();
        if (extra.Count > 0) Replays[card] = extra;
    }

    public static void OnDamageComputed(IRunState runState, ICombatState? combatState, Creature target, Creature dealer,
        decimal baseDamage, ValueProp props, CardModel? cardSource, CardPlay? cardPlay, decimal actual)
    {
        if (dealer.CombatId is not uint dealerId || target.CombatId is not uint targetId) return;
        Hits.Remove((dealerId, targetId));
        bool added = target.IsMonster;
        ulong attacker = added ? PlayerOf(dealer) : 0;
        if (added && attacker == 0) return;

        decimal full = baseDamage;
        if (cardSource?.Enchantment is { } enchantment)
        {
            full += enchantment.EnchantDamageAdditive(full, props);
            full *= enchantment.EnchantDamageMultiplicative(full, props);
        }
        decimal without = full, unmoved = full;
        var flat = new List<Part>();
        var parts = new List<Part>();
        var models = runState.IterateHookListeners(combatState).ToList();

        foreach (AbstractModel m in models)
        {
            decimal amount = m.ModifyDamageAdditive(target, full, props, dealer, cardSource, cardPlay), own = amount;
            if (added && amount > 0)
                foreach (var (helper, share) in Helpers(m))
                {
                    own -= amount * share;
                    flat.Add(new Part(helper, m.Id.Entry, amount * share));
                }
            full += amount;
            without += own;
            unmoved += amount;
        }
        foreach (Part p in flat) parts.Add(p with { Weight = p.Weight / Math.Max(1m, without) });

        foreach (AbstractModel m in models) Multiply(m, m.ModifyDamageMultiplicative(target, full, props, dealer, cardSource, cardPlay));
        foreach (AbstractModel m in models) Multiply(m, m.ModifyDamageMultiplicativeLate(target, full, props, dealer, cardSource, cardPlay));
        foreach (AbstractModel m in models)
        {
            decimal cap = m.ModifyDamageCap(target, props, dealer, cardSource, cardPlay);
            if (!added && cap < full && m is IntangiblePower && Helpers(m).ToList() is [var (helper, _)] && helper != PlayerOf(target))
                parts.Add(new Part(helper, m.Id.Entry, 1m - cap / full));
            else without = Math.Min(without, cap);
            full = Math.Min(full, cap);
            unmoved = Math.Min(unmoved, cap);
        }

        // The replica must reproduce the game's own result before its counterfactual is trusted.
        if ((int)Math.Max(0m, full) != (int)actual) return;
        List<Part> replay = new();
        if (added && cardPlay != null && Replays.TryGetValue(cardPlay.Card, out var extra)
            && cardPlay.PlayIndex >= cardPlay.PlayCount - extra.Sum(p => p.Weight)) replay = extra;
        int takenOn = Math.Max(0, (int)actual - (int)Math.Max(0m, unmoved));
        if (parts.Count > 0 || replay.Count > 0 || takenOn > 0) Hits[(dealerId, targetId)] = new Pending(added, attacker, actual, Math.Max(0m, without), parts, replay, takenOn);

        void Multiply(AbstractModel m, decimal factor)
        {
            decimal own = factor;
            if (m is VulnerablePower or WeakPower && factor != 1m && ((PowerModel)m).Owner.IsMonster)
            {
                // Debilitate has no factor of its own: it doubles the effect of Vulnerable and Weak
                // from inside them. Relics and Cruelty that do the same belong to the player hitting
                // or being hit.
                var power = (PowerModel)m;
                uint id = power.Owner.CombatId ?? 0;
                DebilitatePower? debilitate = power.Owner.GetPower<DebilitatePower>();
                decimal single = debilitate == null ? factor : (factor + 1m) / 2m;
                decimal plain = power.DynamicVars[m is VulnerablePower ? "DamageIncrease" : "DamageDecrease"].BaseValue;
                ulong owner = Ledger.ActiveOwner(id, power.Id.Entry, power.Amount);
                ulong doubler = debilitate == null ? 0 : Ledger.ActiveOwner(id, debilitate.Id.Entry, debilitate.Amount);
                if (doubler != 0 && doubler != attacker) own = single;
                if (owner != 0 && owner != attacker)
                {
                    own = 1m;
                    parts.Add(new Part(owner, power.Id.Entry, Math.Abs(plain - 1m)));
                    if (single != plain) parts.Add(new Part(added ? attacker : PlayerOf(target), power.Id.Entry, Math.Abs(single - plain)));
                }
                if (own != factor && debilitate != null) parts.Add(new Part(doubler, debilitate.Id.Entry, Math.Abs(factor - single)));
            }
            else if (added ? factor > 1m : factor < 1m && m is PowerModel p && (p.Owner == dealer || p is CoveredPower or GuardedPower))
            {
                foreach (var (helper, share) in Helpers(m))
                {
                    own -= (factor - 1m) * share;
                    parts.Add(new Part(helper, m.Id.Entry, Math.Abs(factor - 1m) * share));
                }
            }
            full *= factor;
            without *= own;
            // Tank and Intercept take on more damage in exchange for what teammates are spared.
            if (!(m is TankPower or InterceptPower && factor > 1m)) unmoved *= factor;
        }

        // The players other than the attacker behind a modifier, and how much of it is theirs. Most
        // modifiers only work for the player holding them, so what counts is who gave them.
        IEnumerable<(ulong player, decimal share)> Helpers(AbstractModel m)
        {
            if (m is RelicModel relic) return Only(relic.Owner?.NetId ?? 0);
            if (m is not PowerModel p) return [];
            ulong holder = PlayerOf(p.Owner);
            if (added && holder != 0 && holder != attacker) return Only(holder);
            if (p.InstanceType != PowerInstanceType.None || p.Owner.CombatId is not uint id) return Only(PlayerOf(p.Applier));
            if (p.Amount <= 0) return Only(PlayerOf(p.Applier)); // lasts forever, so it has no stacks
            // Several players' stacks merge into one power. Here stacks only make it last longer, so the
            // oldest are the ones at work; in every other power each player's stacks add their part.
            if (p is VulnerablePower or WeakPower or ShrinkPower or ConquerorPower or DoubleDamagePower or GigantificationPower)
                return Only(Ledger.ActiveOwner(id, p.Id.Entry, p.Amount));
            return Ledger.Shares(id, p.Id.Entry, p.Amount).Where(s => s.Key != 0 && s.Key != attacker)
                .Select(s => (s.Key, Math.Min(1m, (decimal)s.Value / p.Amount))).ToList();
        }
        IEnumerable<(ulong, decimal)> Only(ulong player) => player == 0 || player == attacker ? [] : [(player, 1m)];
    }

    public static void OnDamage(DamageReceivedEntry entry)
    {
        TeamProtection.OnDamage(entry);
        if (!entry.Result.Props.IsPoweredAttack()) return;
        if (entry.Dealer?.CombatId is not uint dealerId || entry.Receiver.CombatId is not uint targetId) return;
        if (!Hits.Remove((dealerId, targetId), out Pending? hit)) return;

        if (hit.Extra > 0)
            ModEntry.Recorder?.RecordHook("DamageTakenOn", () => new { target = CombatEventData.Creature(entry.Receiver), amount = hit.Extra });
        foreach (var (player, power, amount) in Credits(hit, entry.Result.TotalDamage))
            ModEntry.Recorder?.RecordHook("DamageAssist", () => new
            {
                power, effect = hit.Added ? "damageAdded" : "damagePrevented", playerNetId = player.ToString(), amount,
                dealer = CombatEventData.Creature(entry.Dealer), target = CombatEventData.Creature(entry.Receiver),
            });
    }

    private static List<(ulong player, string power, int amount)> Credits(Pending hit, int dealt)
    {
        var credits = new List<(ulong, string, int)>();
        int total = hit.Parts.Count == 0 ? 0 : hit.Added ? AssistLedger.Added(dealt, hit.Without) : AssistLedger.Prevented(hit.Actual, hit.Without);
        Share(hit.Parts, total);
        // What is left of a Tag Team play after the other helpers would not have been dealt at all.
        if (hit.Added) Share(hit.Replay, dealt - total);
        return credits;

        void Share(List<Part> parts, int sum)
        {
            int[] amounts = AssistLedger.Split(sum, parts.Select(p => p.Weight).ToList());
            for (int i = 0; i < parts.Count; i++)
                if (amounts[i] > 0 && parts[i].Player != 0 && parts[i].Player != hit.Attacker) credits.Add((parts[i].Player, parts[i].Power, amounts[i]));
        }
    }

    internal static void Guard(Action action)
    {
        try { action(); }
        catch (Exception e) { Godot.GD.PushWarning("[RunStats] damage assist hook failed: " + e); }
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.ModifyDamage))]
public static class DamageAssistPatch
{
    [HarmonyPostfix]
    public static void Postfix(IRunState runState, ICombatState? combatState, Creature? target, Creature? dealer, decimal damage, ValueProp props,
        CardModel? cardSource, CardPlay? cardPlay, ModifyDamageHookType modifyDamageHookType, CardPreviewMode previewMode, decimal __result)
    {
        if (previewMode != CardPreviewMode.None || modifyDamageHookType != ModifyDamageHookType.All) return;
        if (target == null || dealer == null || target.IsMonster == dealer.IsMonster || !props.IsPoweredAttack()) return;
        DamageAssists.Guard(() => DamageAssists.OnDamageComputed(runState, combatState, target, dealer, damage, props, cardSource, cardPlay, __result));
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.ModifyCardPlayCount))]
public static class CardPlayCountPatch
{
    [HarmonyPostfix]
    public static void Postfix(CardModel card, List<AbstractModel> modifyingModels) => DamageAssists.Guard(() => DamageAssists.OnPlayCount(card, modifyingModels));
}

[HarmonyPatch(typeof(TemporaryStrengthPower), nameof(TemporaryStrengthPower.AfterSideTurnEnd))]
public static class GivenStrengthEndPatch
{
    [HarmonyPrefix]
    public static void Prefix(TemporaryStrengthPower __instance, IEnumerable<Creature> participants)
    {
        if (participants.Contains(__instance.Owner)) DamageAssists.Guard(() => DamageAssists.OnTemporaryPowerEnding(__instance, "STRENGTH_POWER"));
    }
}
