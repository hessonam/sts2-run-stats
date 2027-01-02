using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.RestSite;

namespace RunStats;

/// <summary>
/// Player healing is not in the combat history. This read-only prefix reports the HP a player is
/// about to regain, capped at the HP actually missing.
/// </summary>
[HarmonyPatch(typeof(CreatureCmd), nameof(CreatureCmd.Heal))]
public static class PlayerHealPatch
{
    public static event Action<Creature, int, ulong>? PlayerHealed;

    [HarmonyPrefix]
    public static void Prefix(Creature creature, decimal amount)
    {
        try
        {
            if (!creature.IsPlayer) return;
            int actual = (int)Math.Min(amount, creature.MaxHp - creature.CurrentHp);
            if (actual > 0) PlayerHealed?.Invoke(creature, actual, MendPatch.Healer.Value);
        }
        catch (Exception e)
        {
            Godot.GD.PushWarning("[RunStats] player heal hook failed: " + e);
        }
    }
}

/// <summary>Remembers who is mending a teammate at a rest site while the heal resolves.</summary>
[HarmonyPatch(typeof(MendRestSiteOption), nameof(MendRestSiteOption.OnSelect))]
public static class MendPatch
{
    // Follows the choice through its awaits: players pick and mend at the same time.
    public static readonly AsyncLocal<ulong> Healer = new();

    [HarmonyPrefix]
    public static void Before(MendRestSiteOption __instance) => DamageAssists.Guard(() => Healer.Value = OwnerOf(__instance));

    [HarmonyPostfix]
    public static void After() => Healer.Value = 0;

    public static ulong OwnerOf(RestSiteOption option) => Traverse.Create(option).Property("Owner").GetValue<MegaCrit.Sts2.Core.Entities.Players.Player>().NetId;
}
