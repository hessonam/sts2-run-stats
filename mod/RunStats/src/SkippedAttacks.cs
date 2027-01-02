using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace RunStats;

/// <summary>
/// The attack an enemy misses because a player stunned it with Whistle. Its damage is worked out
/// when the stunned turn comes, with the powers in play by then, as the attack itself would be.
/// Enemies stunned by their own mechanics are not any player's doing.
/// </summary>
public static class SkippedAttacks
{
    private static readonly Dictionary<Creature, (ulong player, List<AttackIntent> attacks)> Stunned = new();

    public static void Clear() => Stunned.Clear();

    public static void OnWhistle(ulong player, Creature target, IEnumerable<AbstractIntent> planned)
    {
        var attacks = planned.OfType<AttackIntent>().ToList();
        // A second Whistle finds no attack left to stop, and the first keeps the credit.
        if (attacks.Count > 0) Stunned[target] = (player, attacks);
    }

    public static (ulong player, List<AttackIntent> attacks)? Take(Creature enemy, bool stunned) =>
        Stunned.Remove(enemy, out var s) && stunned ? s : null;

    public static int Damage(IRunState run, ICombatState? combat, Creature enemy, Creature target, IEnumerable<AttackIntent> attacks) =>
        attacks.Sum(a => Math.Max(0, (int)Hook.ModifyDamage(run, combat, target, enemy, a.DamageCalc!(), ValueProp.Move, null, null,
            ModifyDamageHookType.All, CardPreviewMode.None, out _)) * a.Repeats);

    public static void OnMove(Creature enemy, bool stunned)
    {
        if (Take(enemy, stunned) is not var (player, attacks) || enemy.CombatState is not { } combat) return;
        foreach (Creature target in combat.PlayerCreatures.Where(c => c.IsAlive))
        {
            int amount = Damage(target.Player!.RunState, combat, enemy, target, attacks);
            if (amount > 0) ModEntry.Recorder?.RecordHook("AttackSkipped", () => new
            {
                playerNetId = player.ToString(), amount, dealer = CombatEventData.Creature(enemy), target = CombatEventData.Creature(target),
                ostyHp = target.Player!.IsOstyAlive ? target.Player.Osty!.CurrentHp : 0,
            });
        }
    }
}

[HarmonyPatch(typeof(Whistle), "OnPlay")]
public static class WhistlePatch
{
    [HarmonyPrefix]
    public static void Before(Whistle __instance, CardPlay cardPlay) => DamageAssists.Guard(() =>
    {
        if (cardPlay.Target is { Monster: { } monster } target) SkippedAttacks.OnWhistle(__instance.Owner.NetId, target, monster.NextMove.Intents);
    });
}

[HarmonyPatch(typeof(MonsterModel), nameof(MonsterModel.PerformMove))]
public static class SkippedMovePatch
{
    [HarmonyPrefix]
    public static void Before(MonsterModel __instance) => DamageAssists.Guard(() => SkippedAttacks.OnMove(__instance.Creature, __instance.Creature.IsStunned));
}
