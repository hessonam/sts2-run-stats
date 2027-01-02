using MegaCrit.Sts2.Core.MonsterMoves.Intents;
// Runs the assist calculation over the game's own power classes, without the game.
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;
using RunStats;

const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
int failures = 0;
uint ids = 0;

void Set(object o, string field, object? value)
{
    for (Type? t = o.GetType(); t != null; t = t.BaseType)
        if ((t.GetField(field, Any | BindingFlags.DeclaredOnly) ?? t.GetField($"<{field}>k__BackingField", Any | BindingFlags.DeclaredOnly)) is { } f) { f.SetValue(o, value); return; }
    throw new MissingFieldException(o.GetType().Name, field);
}
T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
Creature NewCreature(ulong player)
{
    var c = Blank<Creature>();
    Set(c, "_powers", new List<PowerModel>());
    Set(c, "CombatId", ++ids);
    if (player == 0) { Set(c, "Monster", Blank<BygoneEffigy>()); return c; }
    var p = Blank<Player>();
    Set(p, "NetId", player); Set(p, "_relics", new List<RelicModel>()); Set(p, "Creature", c);
    Set(c, "Player", p);
    return c;
}
var ledger = (AssistLedger)typeof(DamageAssists).GetField("Ledger", Any)!.GetValue(null)!;
T Give<T>(Creature owner, int amount, Creature? applier) where T : PowerModel, new()
{
    var power = owner.GetPower<T>();
    if (power == null || power.InstanceType == MegaCrit.Sts2.Core.Entities.Powers.PowerInstanceType.Instanced)
    {
        power = Blank<T>();
        Set(power, "Id", ModelDb.GetId<T>()); Set(power, "IsMutable", true); Set(power, "_owner", owner); Set(power, "_applier", applier);
        if (power is VigorPower) Set(power, "_internalData", typeof(VigorPower).GetMethod("InitInternalData", Any)!.Invoke(power, null));
        ((List<PowerModel>)owner.Powers).Add(power);
    }
    Set(power, "_amount", power.Amount + amount);
    ledger.Add(owner.CombatId!.Value, power.Id.Entry, applier?.Player?.NetId ?? 0, amount);
    return power;
}

Creature ann = null!, bo = null!, cy = null!, mob = null!;
void Hit(string name, string expected, int expectedDamage, Action setUp, Creature? by = null, Creature? on = null, int damage = 10, CardPlay? play = null, CardModel? card = null)
{
    DamageAssists.Clear();
    ann = NewCreature(1); bo = NewCreature(2); cy = NewCreature(3); mob = NewCreature(0);
    setUp();
    Creature dealer = by == null ? ann : mob, target = by == null ? mob : ann;
    var models = new[] { ann, bo, cy, mob }.SelectMany(c => c.Powers).Cast<AbstractModel>().ToList();
    var run = DispatchProxy.Create<IRunState, FakeRun>();
    ((FakeRun)(object)run).Models = models;
    decimal dealt = damage;
    foreach (var m in models) dealt += m.ModifyDamageAdditive(target, dealt, ValueProp.Move, dealer, card, play);
    foreach (var m in models) dealt *= m.ModifyDamageMultiplicative(target, dealt, ValueProp.Move, dealer, card, play);
    foreach (var m in models) dealt = Math.Min(dealt, m.ModifyDamageCap(target, ValueProp.Move, dealer, card, null));
    DamageAssists.OnDamageComputed(run, null, target, dealer, damage, ValueProp.Move, card, play, dealt);
    var hits = (IDictionary)typeof(DamageAssists).GetField("Hits", Any)!.GetValue(null)!;
    string got = "";
    foreach (object hit in hits.Values)
        got = string.Join(", ", ((IEnumerable<(ulong player, string power, int amount)>)typeof(DamageAssists).GetMethod("Credits", Any)!.Invoke(null, [hit, (int)dealt])!)
            .Select(c => $"{new[] { "", "Ann", "Bo", "Cy" }[c.player]} {c.power.Replace("_POWER", "")} {c.amount}"));
    bool ok = got == expected && (int)dealt == expectedDamage;
    if (!ok) failures++;
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}{(ok ? "" : $": expected {expectedDamage} [{expected}], got {(int)dealt} [{got}]")}");
}

// Ann hits for 10 unless the case says otherwise.
Hit("no help", "", 10, () => { });
Hit("Bo's Vulnerable", "Bo VULNERABLE 5", 15, () => Give<VulnerablePower>(mob, 2, bo));
Hit("her own Vulnerable is not help", "", 15, () => Give<VulnerablePower>(mob, 2, ann));
Hit("Cy's Debilitate doubles Bo's Vulnerable", "Bo VULNERABLE 5, Cy DEBILITATE 5", 20, () => { Give<VulnerablePower>(mob, 2, bo); Give<DebilitatePower>(mob, 2, cy); });
Hit("Cy's Debilitate doubles her own Vulnerable", "Cy DEBILITATE 5", 20, () => { Give<VulnerablePower>(mob, 2, ann); Give<DebilitatePower>(mob, 2, cy); });
Hit("her Debilitate doubles Bo's Vulnerable", "Bo VULNERABLE 5", 20, () => { Give<VulnerablePower>(mob, 2, bo); Give<DebilitatePower>(mob, 2, ann); });
Hit("her Cruelty on Bo's Vulnerable is her own", "Bo VULNERABLE 5", 17, () => { Give<VulnerablePower>(mob, 2, bo); Give<CrueltyPower>(ann, 25, ann); });
Hit("Bo's Cruelty does nothing for her", "Bo VULNERABLE 5", 15, () => { Give<VulnerablePower>(mob, 2, bo); Give<CrueltyPower>(bo, 25, bo); });
Hit("Bo's Cruelty does nothing for her own Vulnerable", "", 15, () => { Give<VulnerablePower>(mob, 2, ann); Give<CrueltyPower>(bo, 25, bo); });
Hit("her Cruelty on her own Vulnerable", "", 17, () => { Give<VulnerablePower>(mob, 2, ann); Give<CrueltyPower>(ann, 25, ann); });
Hit("Cy's Debilitate doubles her Cruelty too", "Bo VULNERABLE 5, Cy DEBILITATE 7", 25, () => { Give<VulnerablePower>(mob, 2, bo); Give<CrueltyPower>(ann, 25, ann); Give<DebilitatePower>(mob, 2, cy); });
Hit("Bo's Strength is his own", "", 10, () => Give<StrengthPower>(bo, 5, bo));
CardPlay Cost(int energy) { var c = Blank<Shiv>(); Set(c, "IsMutable", true); return new CardPlay { Card = c, Player = ann.Player!, Target = null, ResultPile = default, Resources = new ResourceInfo { EnergySpent = energy, EnergyValue = energy, StarsSpent = 0, StarValue = 0 }, IsAutoPlay = false, PlayIndex = 0, PlayCount = 1 }; }
void Free(string name, string expected, int damage, int energy, Action setUp)
{
    CardPlay play = Cost(energy);
    Hit(name, expected, damage, () => { Set(play.Card, "_owner", ann.Player); setUp(); }, play: play, card: play.Card);
}
Free("Bo's One For All on her free attack", "Bo ONE_FOR_ALL 3", 13, 0, () => Give<OneForAllPower>(ann, 3, bo));
Free("Bo's One For All on an attack she paid for", "", 10, 1, () => Give<OneForAllPower>(ann, 3, bo));
Free("her own One For All", "", 13, 0, () => Give<OneForAllPower>(ann, 3, ann));
Free("One For Alls from her, Bo and Cy", "Bo ONE_FOR_ALL 3, Cy ONE_FOR_ALL 4", 20, 0, () => { Give<OneForAllPower>(ann, 3, ann); Give<OneForAllPower>(ann, 3, bo); Give<OneForAllPower>(ann, 4, cy); });
Free("Bo's own copy of One For All does nothing for her", "", 10, 0, () => Give<OneForAllPower>(bo, 3, bo));
Free("Bo's One For All under Cy's Vulnerable", "Bo ONE_FOR_ALL 3, Cy VULNERABLE 6", 19, 0, () => { Give<OneForAllPower>(ann, 3, bo); Give<VulnerablePower>(mob, 2, cy); });
Hit("Bo's Leadership", "Bo LEADERSHIP 3", 13, () => Give<LeadershipPower>(bo, 3, bo));
Hit("her own Leadership", "", 10, () => Give<LeadershipPower>(ann, 3, ann));
Hit("Hang stacked by her and Bo", "Bo HANG 15", 40, () => { Give<HangPower>(mob, 2, bo); Give<HangPower>(mob, 2, ann); }, card: Blank<Hang>());
Hit("Hang stacked by her first", "Bo HANG 15", 40, () => { Give<HangPower>(mob, 2, ann); Give<HangPower>(mob, 2, bo); }, card: Blank<Hang>());
Hit("Bo's Conqueror, extended by Cy", "Bo CONQUEROR 10", 20, () => { Give<ConquerorPower>(mob, 1, bo); Give<ConquerorPower>(mob, 1, cy); }, card: Blank<SovereignBlade>());
Hit("Debilitate alone does nothing", "", 10, () => Give<DebilitatePower>(mob, 2, cy));
Hit("Bo's Knockdown", "Bo KNOCKDOWN 10", 20, () => Give<KnockdownPower>(mob, 2, bo));
Hit("her own Knockdown", "", 10, () => Give<KnockdownPower>(mob, 2, ann));
Hit("Bo's Flanking", "Bo FLANKING 10", 20, () => Give<FlankingPower>(mob, 2, bo));
Hit("Knockdowns from Bo and an upgraded one from Cy", "Bo KNOCKDOWN 17, Cy KNOCKDOWN 33", 60, () => { Give<KnockdownPower>(mob, 2, bo); Give<KnockdownPower>(mob, 3, cy); });
Hit("Strength from Bo, some her own", "Bo STRENGTH 4", 16, () => { Give<StrengthPower>(ann, 2, ann); Give<StrengthPower>(ann, 4, bo); });
Hit("Vigor from Bo", "Bo VIGOR 6", 16, () => Give<VigorPower>(ann, 6, bo));
Hit("Strength from Bo under Cy's Knockdown", "Bo STRENGTH 15, Cy KNOCKDOWN 15", 40, () => { Give<StrengthPower>(ann, 10, bo); Give<KnockdownPower>(mob, 2, cy); }, damage: 10);

var strike = Blank<StrikeIronclad>();
CardPlay Play(int index, int count) => new() { Card = strike, Player = null!, Target = null, ResultPile = default, Resources = default, IsAutoPlay = false, PlayIndex = index, PlayCount = count };
void TagTeam() => DamageAssists.OnPlayCount(strike, [Give<TagTeamPower>(mob, 1, bo)]);
Hit("the play she made anyway", "", 10, TagTeam, play: Play(0, 2));
Hit("the play Bo's Tag Team added", "Bo TAG_TEAM 10", 10, TagTeam, play: Play(1, 2));
Hit("a Tag Team play with Cy's Vulnerable", "Cy VULNERABLE 5, Bo TAG_TEAM 10", 15, () => { TagTeam(); Give<VulnerablePower>(mob, 1, cy); }, play: Play(1, 2));

// The enemy hits Ann for 20.
Creature enemy = NewCreature(0);
Hit("Bo's Weak", "Bo WEAK 5", 15, () => Give<WeakPower>(mob, 1, bo), enemy, damage: 20);
Hit("Cy's Debilitate doubles Bo's Weak", "Bo WEAK 5, Cy DEBILITATE 5", 10, () => { Give<WeakPower>(mob, 1, bo); Give<DebilitatePower>(mob, 1, cy); }, enemy, damage: 20);
Hit("Weak of no player", "", 15, () => Give<WeakPower>(mob, 1, null), enemy, damage: 20);

T Vars<T>(T power) where T : PowerModel
{
    if (power is InterceptPower) Set(power, "_internalData", typeof(InterceptPower).GetMethod("InitInternalData", Any)!.Invoke(power, null));
    return power;
}
Hit("Bo's Intercept covers her", "Bo COVERED 20", 0, () => Give<CoveredPower>(ann, 1, bo), enemy, damage: 20);
Hit("Bo's Tank guards her", "Bo GUARDED 10", 10, () => Give<GuardedPower>(ann, 1, bo), enemy, damage: 20);
Hit("Bo's Tank under Cy's Weak", "Bo GUARDED 9, Cy WEAK 4", 7, () => { Give<GuardedPower>(ann, 1, bo); Give<WeakPower>(mob, 1, cy); }, enemy, damage: 20);
Hit("Intangible from Bo", "Bo INTANGIBLE 19", 1, () => Give<IntangiblePower>(ann, 1, bo), enemy, damage: 20);
Hit("her own Intangible", "", 1, () => Give<IntangiblePower>(ann, 1, ann), enemy, damage: 20);
int Extra() { var hits = (IDictionary)typeof(DamageAssists).GetField("Hits", Any)!.GetValue(null)!; return hits.Values.Cast<object>().Select(h => (int)h.GetType().GetProperty("Extra")!.GetValue(h)!).FirstOrDefault(); }
Hit("her own Tank takes more", "", 30, () => Give<TankPower>(ann, 1, ann), enemy, damage: 20);
Check("her own Tank takes 10 on", "10", Extra().ToString());
Hit("she covers two", "", 60, () => { var cover = Vars(Give<InterceptPower>(ann, 1, bo)); var covered = (List<Creature>)cover.GetType().GetNestedType("Data", Any)!.GetField("coveredCreatures", Any)!.GetValue(typeof(PowerModel).GetField("_internalData", Any)!.GetValue(cover))!; covered.Add(bo); covered.Add(cy); }, enemy, damage: 20);
Check("covering two takes 40 on", "40", Extra().ToString());

ann = NewCreature(1); bo = NewCreature(2); mob = NewCreature(0);
DamageAssists.Clear(); TeamProtection.Clear(); GivenPoison.Clear();
var stopped = typeof(TeamProtection).GetField("Stopped", Any)!;
string Stopped() => string.Join(",", ((Dictionary<uint, (ulong giver, string power, int amount)>)stopped.GetValue(null)!).Values.Select(s => $"{s.giver}:{s.amount}"));
var buffer = Give<BufferPower>(ann, 1, bo);
TeamProtection.OnHpLossComputed(ann, 14m, 0m, [buffer]);
Check("Bo's Buffer stops what block let through", "2:14", Stopped());
DamageAssists.Clear(); TeamProtection.Clear();
ann = NewCreature(1);
TeamProtection.OnHpLossComputed(ann, 14m, 0m, [Give<BufferPower>(ann, 1, ann)]);
Check("her own Buffer", "", Stopped());

string Dexterity(params (Creature by, int amount)[] gifts)
{
    DamageAssists.Clear();
    var caster = Blank<DefendIronclad>();
    ann = NewCreature(1);
    Set(caster, "_owner", ann.Player);
    Set(caster, "IsMutable", true);
    DexterityPower? dex = null;
    foreach (var (by, n) in gifts) dex = Give<DexterityPower>(ann, n, by == bo ? bo : ann);
    int total = 5 + gifts.Sum(g => g.amount);
    var play = new CardPlay { Card = caster, Player = null!, Target = null, ResultPile = default, Resources = default, IsAutoPlay = false, PlayIndex = 0, PlayCount = 1 };
    TeamProtection.OnBlockComputed([dex!], ann, 5m, ValueProp.Move, play, total);
    return string.Join(",", TeamProtection.TakeBlockParts(ann.CombatId!.Value, total).Select(p => $"{p.giver}:{p.amount}"));
}
Check("block from Bo's Dexterity", "2:3", Dexterity((bo, 3)));
Check("block from Bo's and her own Dexterity", "2:3", Dexterity((ann, 2), (bo, 3)));
Check("block from her own Dexterity", "", Dexterity((ann, 2)));

DamageAssists.Clear(); GivenPoison.Clear();
ann = NewCreature(1);
void Poison(int n)
{
    var poison = Blank<PoisonPower>();
    Set(poison, "Id", ModelDb.GetId<PoisonPower>()); Set(poison, "IsMutable", true); Set(poison, "_owner", mob);
    var e = Blank<MegaCrit.Sts2.Core.Combat.History.Entries.PowerReceivedEntry>();
    Set(e, "Power", poison); Set(e, "Amount", (decimal)n); Set(e, "Applier", ann); Set(e, "Actor", mob);
    GivenPoison.OnPowerChanged(e);
}
string Tick(int n) => string.Join(",", GivenPoison.Credits(mob.CombatId!.Value, [(1ul, n)]).Select(c => $"{c.netId}:{c.amount}"));
Poison(4);
Check("her own Poison", "", Tick(4));
GivenPoison.OnConcoct(Give<ConcoctPower>(ann, 4, bo), ann, 6, ValueProp.Move, mob); Poison(4);
Check("half of it from Bo's Concoct", "2:4", Tick(8));
GivenPoison.OnConcoct(ann.GetPower<ConcoctPower>()!, ann, 0, ValueProp.Move, mob); Poison(8);
Check("a blocked hit applies none of Concoct's", "2:2", Tick(8));

int Skipped(Action setUp, params AttackIntent[] attacks)
{
    DamageAssists.Clear(); SkippedAttacks.Clear();
    ann = NewCreature(1); bo = NewCreature(2); mob = NewCreature(0);
    setUp();
    var run = DispatchProxy.Create<IRunState, FakeRun>();
    ((FakeRun)(object)run).Models = new[] { ann, bo, mob }.SelectMany(c => c.Powers).Cast<AbstractModel>().ToList();
    SkippedAttacks.OnWhistle(2, mob, attacks);
    SkippedAttacks.OnWhistle(1, mob, [new StunIntent()]);
    return SkippedAttacks.Take(mob, true) is var (who, planned) && who == 2 ? SkippedAttacks.Damage(run, null, mob, ann, planned) : -1;
}
Check("the attack Whistle stopped", "20", Skipped(() => { }, new SingleAttackIntent(20)).ToString());
Check("each hit of it", "24", Skipped(() => { }, new MultiAttackIntent(8, 3)).ToString());
Check("the attack would have been Weak", "15", Skipped(() => Give<WeakPower>(mob, 1, bo), new SingleAttackIntent(20)).ToString());
Check("the attack would have hit her Vulnerable", "30", Skipped(() => Give<VulnerablePower>(ann, 1, null), new SingleAttackIntent(20)).ToString());
Check("nothing to stop", "-1", Skipped(() => { }).ToString());
SkippedAttacks.OnWhistle(2, mob, [new SingleAttackIntent(20)]);
Check("an enemy that could not be stunned attacks anyway", "False", SkippedAttacks.Take(mob, false).HasValue.ToString());
Check("and is not kept for later", "False", SkippedAttacks.Take(mob, true).HasValue.ToString());

DamageAssists.Clear();
ann = NewCreature(1); bo = NewCreature(2);
var card = Blank<MegaCrit.Sts2.Core.Models.Cards.BelieveInYou>();
Set(card, "_owner", bo.Player); Set(card, "IsMutable", true);
Check("energy from Bo's card", "2", GivenEnergy.GiverOf(card).ToString());
Check("energy from Bo's Compost", "2", GivenEnergy.GiverOf(Give<CompostPower>(bo, 1, bo)).ToString());
Check("energy from the Radiance Bo gave her", "2", GivenEnergy.GiverOf(Give<RadiancePower>(ann, 3, bo)).ToString());
DamageAssists.Clear();
Check("energy from her own Radiance", "1", GivenEnergy.GiverOf(Give<RadiancePower>(NewCreature(1), 3, ann)).ToString());
Check("every energy giver is still in the game", "8", EnergyGiverPatch.TargetMethods().Count(m => m != null).ToString());
var mend = Blank<MegaCrit.Sts2.Core.Entities.RestSite.MendRestSiteOption>();
Set(mend, "Owner", bo.Player);
Check("Bo's Mend is Bo's", "2", MendPatch.OwnerOf(mend).ToString());
async Task<string> Effect()
{
    string seen = $"{GivenEnergy.Giver.Value}";
    await Task.Delay(1);
    return $"{seen},{GivenEnergy.Giver.Value}";
}
EnergyGiverPatch.Before(card, out ulong before);
Task<string> effect = Effect();
EnergyGiverPatch.After(before);
Check("the giver is forgotten outside the effect", "0", GivenEnergy.Giver.Value.ToString());
Check("the giver follows the effect through a wait", "2,2", effect.Result);

void Check(string name, string expected, string got)
{
    if (expected != got) failures++;
    Console.WriteLine($"{(expected == got ? "ok  " : "FAIL")} {name}{(expected == got ? "" : $": expected {expected}, got {got}")}");
}

// Powers on players must reach the ledger through the tracker, as they do in the game.
DamageAssists.Clear();
ann = NewCreature(1); bo = NewCreature(2);
var given = Blank<StrengthPower>();
Set(given, "Id", ModelDb.GetId<StrengthPower>()); Set(given, "IsMutable", true); Set(given, "_owner", ann);
var received = Blank<MegaCrit.Sts2.Core.Combat.History.Entries.PowerReceivedEntry>();
Set(received, "Power", given); Set(received, "Amount", 4m); Set(received, "Applier", bo); Set(received, "Actor", ann);
typeof(RunStatsTracker).GetMethod("Record", Any)!.Invoke(null, [new RunStatsSnapshot(), received]);
Check("the tracker notes Strength given to a teammate", "2:4", string.Join(",", ledger.Shares(ann.CombatId!.Value, given.Id.Entry, 4).Select(s => $"{s.Key}:{s.Value}")));

string Killer(int hp, int poison, int doom) => new DyingEnemies.State(hp, poison, doom, true).Killer ?? "none";
Check("Poison due for all its HP", "POISON_POWER", Killer(20, 20, 0));
Check("Poison one short", "none", Killer(21, 20, 0));
Check("Doom at its HP", "DOOM_POWER", Killer(20, 0, 20));
Check("Doom after this turn's Poison", "DOOM_POWER", Killer(20, 5, 15));
Check("neither", "none", Killer(20, 4, 15));
string Accelerant((ulong, long)[] paid, (ulong, int)[] holders) => string.Join(",", DyingEnemies.AccelerantCredits(paid, holders).Select(c => $"{c.netId}:{c.amount}"));
Check("Bo's Accelerant on Ann's Poison", "2:6", Accelerant([(1, 6)], [(2, 1)]));
Check("her own Accelerant", "", Accelerant([(1, 6)], [(1, 1)]));
Check("Accelerants from both on Ann's Poison", "2:2", Accelerant([(1, 6)], [(1, 2), (2, 1)]));

Console.WriteLine(failures == 0 ? "All passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;

public class FakeRun : DispatchProxy
{
    public IEnumerable<AbstractModel> Models = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name == "IterateHookListeners" ? Models : throw new NotSupportedException(method.Name);
}
