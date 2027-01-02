using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;

namespace RunStats;

/// <summary>
/// Logs the energy players gain in a fight and who gave it. The giver is known only while the
/// card, potion or power that gives it resolves: a kill by one player can set off another's Compost.
/// </summary>
public static class GivenEnergy
{
    // Follows the giving effect through its awaits, and nothing else.
    public static readonly AsyncLocal<ulong> Giver = new();

    public static ulong GiverOf(AbstractModel source) => source switch
    {
        CardModel card => card.Owner.NetId,
        PotionModel potion => potion.Owner.NetId,
        RadiancePower power when power.Owner.CombatId is uint id => DamageAssists.Ledger.ActiveOwner(id, power.Id.Entry, power.Amount),
        PowerModel power => power.Owner.Player?.NetId ?? 0,
        _ => 0,
    };
}

[HarmonyPatch]
public static class EnergyGiverPatch
{
    public static IEnumerable<MethodBase> TargetMethods() =>
    [
        AccessTools.DeclaredMethod(typeof(BelieveInYou), "OnPlay"),
        AccessTools.DeclaredMethod(typeof(EnergySurge), "OnPlay"),
        AccessTools.DeclaredMethod(typeof(Constellation), "OnPlay"),
        AccessTools.DeclaredMethod(typeof(EnergyPotion), "OnUse"),
        AccessTools.DeclaredMethod(typeof(CureAll), "OnUse"),
        AccessTools.DeclaredMethod(typeof(RadiantTincture), "OnUse"),
        AccessTools.DeclaredMethod(typeof(CompostPower), nameof(CompostPower.AfterDeath)),
        AccessTools.DeclaredMethod(typeof(RadiancePower), nameof(RadiancePower.AfterEnergyReset)),
    ];

    [HarmonyPrefix]
    public static void Before(AbstractModel __instance, out ulong __state)
    {
        __state = GivenEnergy.Giver.Value;
        DamageAssists.Guard(() => GivenEnergy.Giver.Value = GivenEnergy.GiverOf(__instance));
    }

    [HarmonyPostfix]
    public static void After(ulong __state) => GivenEnergy.Giver.Value = __state;
}

[HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.GainEnergy))]
public static class EnergyGainPatch
{
    [HarmonyPostfix]
    public static void After(Player ____player, decimal amount)
    {
        if (amount <= 0 || !CombatManager.Instance.IsInProgress) return;
        ulong giver = GivenEnergy.Giver.Value;
        ModEntry.Recorder?.RecordHook("EnergyGained", () => new { playerNetId = ____player.NetId.ToString(), giverNetId = giver == 0 ? null : giver.ToString(), amount });
    }
}

[HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.ResetEnergy))]
public static class EnergyResetPatch
{
    [HarmonyPrefix]
    public static void Before(Player ____player) =>
        ModEntry.Recorder?.RecordHook("EnergyReset", () => new { playerNetId = ____player.NetId.ToString() });
}
