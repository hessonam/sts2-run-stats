// node --test tests/analysis.test.js
const test = require("node:test"), assert = require("node:assert/strict");
const { analyzeRun, digitRolls, score: scoreAt, parseHistory, cardValue, hpHistory } = require("../mod/RunStats/analysis.js");

const score = (p, players = 2) => scoreAt(p, 1.25 * players);
const pc = (id, hp, block = 0) => ({ playerNetId: id, hp, maxHp: 100, block, modelId: "X" });
const mob = (hp = 50) => ({ modelId: "MOB", hp, maxHp: 50, block: 0 });
const state = (...cs) => ({ players: [{ netId: "1" }, { netId: "2" }], creatures: cs.map(creature => ({ creature, powers: [] })) });

function log() {
  const out = []; let attempt, round = 1;
  const ev = (type, data, actionId) => out.push({ type, data, actionId, combatAttemptId: attempt, context: { floor: 1, act: 1, encounter: "E", round } });
  return {
    out, ev, attempt: a => attempt = a, round: r => round = r,
    card: (id, who, card, cost, paid = true) => ev("CardPlayed", { card: { id: card, upgradeLevel: 0 }, playerNetId: who, resourceCostPaid: paid, resources: { energySpent: cost } }, id),
    hit: (from, n, action, killed = false) => ev("DamageReceivedEntry", { payload: { dealer: pc(from, 90), result: { receiver: mob(), totalDamage: n, blockedDamage: 0, unblockedDamage: n, wasTargetKilled: killed } } }, action),
    hurt: (to, hpAfter, blocked, lost) => ev("DamageReceivedEntry", { payload: { dealer: mob(), result: { receiver: pc(to, hpAfter), totalDamage: blocked + lost, blockedDamage: blocked, unblockedDamage: lost } } }),
    block: (to, amount, action) => ev("BlockGainedEntry", { payload: { receiver: pc(to, 90), amount } }, action),
  };
}

test("a won fight, with an abandoned attempt before it", () => {
  const l = log();
  l.ev("RunStarted", { seed: "S", ascensionLevel: 3, players: [{ netId: "1", name: "Ann", character: "SILENT" }, { netId: "2", name: "Bo", character: "DEFECT" }] });
  l.attempt("first"); l.ev("TurnStarted", state(pc("1", 90), pc("2", 90))); l.hit("1", 999);
  l.attempt("second");
  l.ev("TurnStarted", state(pc("1", 90), pc("2", 90)));
  l.card("a", "1", "STRIKE", 1); l.hit("1", 10, "a");
  l.card("b", "1", "STRIKE", 1, false); l.hit("1", 10, "b");
  l.card("c", "2", "SHIELD_ALLY", 2); l.block("1", 12, "c");
  l.ev("PowerReceivedEntry", { payload: { receiver: mob(), power: "VULNERABLE_POWER", amount: 2 } }, "c");
  l.block("1", 4);
  l.hurt("1", 90, 8, 0);
  l.ev("DamageAssist", { power: "VULNERABLE_POWER", effect: "damageAdded", playerNetId: "2", amount: 6, dealer: pc("1", 90) });
  l.ev("DamageAssist", { power: "KNOCKDOWN_POWER", effect: "damageAdded", playerNetId: "2", amount: 4, dealer: pc("1", 90) });
  l.ev("DamageAssist", { power: "WEAK_POWER", effect: "damagePrevented", playerNetId: "2", amount: 3, dealer: mob(), target: pc("1", 90) });
  l.round(2);
  l.ev("TurnStarted", state(pc("1", 90, 0), pc("2", 90)));
  l.hurt("1", 25, 0, 65);
  l.hit("2", 30, undefined, true);
  l.ev("CombatWon", {});
  const r = analyzeRun(l.out), [ann, bo] = ["1", "2"].map(id => r.players.find(p => p.id === id));
  assert.equal(r.fights.length, 1);
  assert.equal(ann.name, "Ann");
  assert.equal(ann.damage, 20, "the abandoned attempt does not count");
  assert.equal(ann.energy, 1, "a repeated play is paid for once");
  assert.equal(ann.hpLost, 65);
  assert.equal(ann.prevented, 0, "protecting herself is not scored");
  assert.equal(bo.helpGiven, 15, "block on an ally belongs to the giver");
  assert.equal(bo.prevented, 7, "an 11 damage hit, 4 of it on her own block");
  assert.equal(bo.assists, 10);
  assert.equal(score(bo), 30 + 10 + 2.5 * 7);
  assert.equal(r.hpWorth, 2.5, "1.25 for each of the two players");
  assert.equal(score(ann), 20 - 10, "what Bo added is not hers");
  assert.deepEqual(bo.assistBy, { VULNERABLE_POWER: 6, KNOCKDOWN_POWER: 4 });
  assert.equal(bo.kills, 1);
  assert.deepEqual(r.cards.find(c => c.card === "STRIKE"), { playerNetId: "1", card: "STRIKE", plays: 2, energy: 1, damage: 20, block: 0, debuffs: 0 });
  assert.deepEqual(ann.best, { damage: 20, floor: 1, round: 1, cards: { STRIKE: 20 } });
  assert.equal(r.cards.find(c => c.card === "SHIELD_ALLY").debuffs, 2);
  assert.equal(r.fights[0].expected, null);
  const past = { ...runs(1, 0)[0], seed: "P" };
  past.map_point_history[0][0].rooms[0].model_id = "ENCOUNTER.E";
  assert.ok(analyzeRun(l.out, [past]).fights[0].expected > 0);
  assert.equal(analyzeRun(l.out, [{ ...past, seed: "S" }]).fights[0].expected, null, "a run is not its own yardstick");
  assert.equal(r.result, "in progress");
});

function runs(n, effect) {
  let s = 5; const rnd = () => (s = s * 16807 % 2147483647) / 2147483647;
  return Array.from({ length: n }, () => {
    const picks = Array.from({ length: 20 }, () => rnd() < 0.5), win = rnd() < 0.5 + (picks[0] ? effect : -effect);
    return { win, ascension: 0, players: [{ id: 1 }, { id: 2 }], map_point_history: [[{ rooms: [{ room_type: "monster", model_id: "ENCOUNTER.A" }], player_stats: [
      { player_id: 1, damage_taken: 10 + Math.floor(rnd() * 3), card_choices: picks.map((p, i) => ({ card: { id: "CARD.C" + i }, was_picked: p })) },
      { player_id: 2, damage_taken: 4 + Math.floor(rnd() * 3) }] }]] };
  });
}

// One enemy turn against Ann (1), with help from Bo (2) and Cy (3). Returns everyone's figures.
function turn(steps) {
  const l = log();
  l.attempt("a"); l.ev("TurnStarted", state(pc("1", 90), pc("2", 90)));
  l.card("bo", "2", "RALLY", 2); l.card("cy", "3", "RALLY", 2);
  steps(l); l.ev("CombatWon", {});
  const r = analyzeRun(l.out);
  return id => r.players.find(p => p.id === id);
}
const weak = (l, who, amount) => l.ev("DamageAssist", { power: "WEAK_POWER", effect: "damagePrevented", playerNetId: who, amount, dealer: mob(), target: pc("1", 90) });

test("block and debuffs count only for the HP they saved", () => {
  let p = turn(l => { l.block("1", 30); l.block("1", 12, "bo"); l.hurt("1", 90, 25, 0); });
  assert.equal(p("2").prevented, 0, "she had it covered");
  for (const first of [true, false]) {
    p = turn(l => { if (first) l.block("1", 12, "bo"); l.block("1", 20); if (!first) l.block("1", 12, "bo"); l.hurt("1", 90, 25, 0); });
    assert.equal(p("2").prevented, 5, "whoever blocked first");
  }
  p = turn(l => { l.block("1", 12, "bo"); l.hurt("1", 77, 12, 13); });
  assert.deepEqual([p("2").prevented, p("1").hpLost], [12, 13]);
  p = turn(l => { l.block("1", 30); l.hurt("1", 90, 15, 0); weak(l, "2", 5); });
  assert.equal(p("2").prevented, 0, "Weak on a hit she fully blocked anyway");
  p = turn(l => { l.block("1", 20); l.hurt("1", 90, 15, 0); weak(l, "2", 5); l.hurt("1", 80, 5, 10); });
  assert.equal(p("2").prevented, 5, "Weak on the first hit kept block for the second");
  p = turn(l => { l.block("1", 12, "bo"); l.block("1", 12, "cy"); l.hurt("1", 90, 10, 0); });
  assert.deepEqual([p("2").prevented, p("3").prevented], [5, 5], "either alone was enough");
  p = turn(l => { l.hurt("1", 85, 0, 5); weak(l, "1", 2); });
  assert.deepEqual([p("1").prevented, p("1").helpGiven], [0, 0], "her own Weak on a hit on her");
});

test("damage taken on for a teammate is moved, not prevented", () => {
  const take = (l, blocked, lost, amount) => { l.hurt("2", 90, blocked, lost); l.ev("DamageTakenOn", { target: pc("2", 90), amount }); };
  const cover = l => l.ev("DamageAssist", { power: "COVERED_POWER", effect: "damagePrevented", playerNetId: "2", amount: 20, dealer: mob(), target: pc("1", 90) });
  let p = turn(l => { l.hurt("1", 90, 0, 0); cover(l); take(l, 0, 40, 20); });
  assert.equal(p("2").prevented, 0);
  p = turn(l => { l.block("2", 30); l.hurt("1", 90, 0, 0); cover(l); take(l, 30, 10, 20); });
  assert.equal(p("2").prevented, 10, "Bo lost 10 and would have lost none");
  p = turn(l => { l.block("2", 40); l.hurt("1", 90, 0, 0); cover(l); take(l, 40, 0, 20); });
  assert.equal(p("2").prevented, 20, "Bo's block took it all");
});

test("block from a teammate's Dexterity is theirs", () => {
  const p = turn(l => {
    l.block("1", 8); l.ev("BlockAssist", { receiver: pc("1", 90), playerNetId: "2", amount: 3, power: "DEXTERITY_POWER" });
    l.hurt("1", 88, 8, 2);
  });
  assert.deepEqual([p("2").prevented, p("2").helpGiven], [3, 3]);
});

test("Osty's own HP goes before HP a teammate gave it", () => {
  const osty = hp => ({ petOwnerNetId: "1", hp, maxHp: 20, block: 0, modelId: "OSTY" });
  const hurt = (l, left, n) => l.ev("DamageReceivedEntry", { payload: { dealer: mob(), result: { receiver: osty(left), totalDamage: n, blockedDamage: 0, unblockedDamage: n } } });
  const p = turn(l => { l.ev("SummonedEntry", { payload: { player: pc("1", 90), amount: 6 } }, "bo"); hurt(l, 7, 3); hurt(l, 2, 5); });
  assert.deepEqual([p("2").prevented, p("2").helpGiven], [4, 6], "10 HP, 6 of it Bo's: 8 lost is 4 of its own and 4 of Bo's");
});

test("given energy earns its share of the turn it was spent in", () => {
  const play = (l, id, cost, left) => l.ev("CardPlayed", { card: { id: "STRIKE", upgradeLevel: 0 }, playerNetId: "1", resourceCostPaid: true, energyLeft: left, resources: { energySpent: cost } }, id);
  const give = (l, n, who = "2") => l.ev("EnergyGained", { playerNetId: "1", giverNetId: who, amount: n });
  const figures = (p, ...ids) => ids.map(id => score(p(id)));
  let p = turn(l => { give(l, 2); play(l, "a", 5, 0); l.hit("1", 50, "a"); });
  assert.deepEqual(figures(p, "1", "2"), [30, 20]);
  assert.equal(p("1").damage, 50, "the Damage column does not change");
  p = turn(l => { give(l, 2); play(l, "a", 3, 2); l.hit("1", 50, "a"); });
  assert.deepEqual(figures(p, "1", "2"), [50, 0], "her own energy goes first, so the gift went unspent");
  p = turn(l => { give(l, 2); play(l, "a", 4, 1); l.hit("1", 40, "a"); l.round(2); l.ev("EnergyReset", { playerNetId: "1" }); play(l, "b", 3, 0); l.hit("1", 30, "b"); });
  assert.deepEqual(figures(p, "1", "2"), [60, 10], "one of two spent, the other lost at the end of the turn");
  p = turn(l => { give(l, 2); play(l, "a", 3, 2); l.hit("1", 30, "a"); l.round(2); play(l, "b", 5, 0); l.hit("1", 50, "b"); });
  assert.deepEqual(figures(p, "1", "2"), [60, 20], "energy kept over turns counts when it is spent");
  p = turn(l => { give(l, 1); give(l, 3, "3"); play(l, "a", 4, 0); l.hit("1", 40, "a"); });
  assert.deepEqual(figures(p, "1", "2", "3"), [0, 10, 30]);
  p = turn(l => { give(l, 2, "1"); l.ev("EnergyGained", { playerNetId: "1", amount: 1 }); play(l, "a", 3, 0); l.hit("1", 30, "a"); });
  assert.deepEqual(figures(p, "1", "2"), [30, 0], "her own sources are hers");
  p = turn(l => { give(l, 2); play(l, "a", 4, 0); l.hit("1", 40, "a"); l.ev("DamageAssist", { power: "VULNERABLE_POWER", effect: "damageAdded", playerNetId: "2", amount: 10, dealer: pc("1", 90) }); });
  assert.deepEqual(figures(p, "1", "2"), [15, 25], "what Vulnerable added is already Bo's, so only 30 is shared");
});

test("saved HP is worth 1.25 damage for each player in the run", () => {
  for (const [players, worth] of [[2, 2.5], [3, 3.75], [4, 5]]) {
    const l = log();
    l.ev("RunStarted", { seed: "S", players: Array.from({ length: players }, (_, i) => ({ netId: String(i + 1), name: "P", character: "SILENT" })) });
    l.attempt("a"); l.ev("TurnStarted", state(pc("1", 90), pc("2", 90)));
    l.card("b", "2", "SHIELD_ALLY", 1); l.block("1", 12, "b"); l.hurt("1", 90, 8, 0);
    l.ev("CombatWon", {});
    const r = analyzeRun(l.out), bo = r.players.find(p => p.id === "2");
    assert.deepEqual([r.hpWorth, bo.prevented, scoreAt(bo, r.hpWorth)], [worth, 8, 8 * worth]);
  }
  // Ann saves Bo 8 HP (worth 20) in a turn where half her energy came from him.
  const p = turn(l => {
    l.ev("EnergyGained", { playerNetId: "1", giverNetId: "2", amount: 2 });
    l.ev("CardPlayed", { card: { id: "SHIELD_ALLY", upgradeLevel: 0 }, playerNetId: "1", resourceCostPaid: true, energyLeft: 0, resources: { energySpent: 4 } }, "a");
    l.block("2", 8, "a"); l.hurt("2", 90, 8, 0);
  });
  assert.deepEqual([score(p("1")), score(p("2"))], [10, 10]);
});

test("block that expired protects from nothing", () => {
  const p = turn(l => {
    l.block("1", 12, "bo"); l.ev("BlockCleared", { player: pc("1", 90, 0) });
    l.block("1", 6); l.round(2); l.ev("TurnStarted", state(pc("1", 90, 6), pc("2", 90)));
    l.hurt("1", 86, 6, 4);
  });
  assert.equal(p("2").prevented, 0);
});

test("unblockable damage goes through block", () => {
  const p = turn(l => { l.block("1", 12, "bo"); l.hurt("1", 80, 0, 10); l.out.at(-1).data.payload.result.props = "Unblockable, Unpowered"; });
  assert.equal(p("2").prevented, 0);
});

test("hits on an enemy Poison or Doom has already killed", () => {
  const enemy = { ...mob(), combatId: 9 };
  const hit = (l, from, n) => { l.hit(from, n); l.out.at(-1).data.payload.result.receiver = enemy; };
  const dying = (l, power, attacks) => l.ev("DyingEnemyHit", { target: enemy, power, attacks, shares: [{ playerNetId: "2", stacks: 30 }, { playerNetId: "3", stacks: 10 }] });
  const help = (l, who, amount, power = "VULNERABLE_POWER") => l.ev("DamageAssist", { power, effect: "damageAdded", playerNetId: who, amount, target: enemy });
  const doomKill = (l, hp) => { l.ev("DoomKill", { victim: enemy, hpAtDeath: hp }); l.ev("DamageCredited", { playerNetId: "2", amount: hp, target: enemy }); };
  const damage = p => ["1", "2", "3"].map(id => p(id).damage);

  let p = turn(l => { hit(l, "1", 8); hit(l, "1", 20); help(l, "3", 5); dying(l, "POISON_POWER", true); });
  assert.deepEqual(damage(p), [8, 15, 5], "the HP goes to the Poison, by stacks");
  assert.equal(p("1").wastedDamage, 20);
  assert.equal(p("3").assists, 0, "help on a hit that changed nothing");

  p = turn(l => { hit(l, "1", 20); dying(l, "DOOM_POWER", false); doomKill(l, 3); });
  assert.deepEqual(damage(p), [0, 18, 5]);
  p = turn(l => { hit(l, "1", 20); dying(l, "DOOM_POWER", true); doomKill(l, 3); });
  assert.deepEqual(damage(p), [0, 18, 5], "the enemy attacked and Doom killed it anyway");
  p = turn(l => { hit(l, "1", 20); help(l, "3", 5); dying(l, "DOOM_POWER", true); });
  assert.deepEqual([...damage(p), p("3").assists], [20, 0, 0, 5], "killed before it could attack");
});

test("Poison belongs to its owners, and Accelerant's extra tick is an assist", () => {
  const p = turn(l => {
    const tick = n => { l.ev("DamageReceivedEntry", { payload: { dealer: null, result: { receiver: { ...mob(), combatId: 9 }, totalDamage: n, blockedDamage: 0, unblockedDamage: n } } }); l.ev("DamageCredited", { playerNetId: "2", amount: n, target: { combatId: 9 } }); };
    tick(7); tick(6);
    l.ev("DamageAssist", { power: "ACCELERANT_POWER", effect: "damageAdded", playerNetId: "3", amount: 6, target: { combatId: 9 } });
  });
  assert.deepEqual([p("2").damage, p("3").assists], [13, 6]);
  assert.deepEqual([score(p("2")), score(p("3"))], [7, 6], "13 damage scores 13 in all");
});

test("a doubled hit scores half for the attacker and half for the Knockdown", () => {
  const enemy = { ...mob(), combatId: 9 };
  const p = turn(l => {
    l.hit("1", 20); l.out.at(-1).data.payload.result.receiver = enemy;
    l.ev("DamageAssist", { power: "KNOCKDOWN_POWER", effect: "damageAdded", playerNetId: "2", amount: 10, target: enemy });
  });
  assert.deepEqual([p("1").damage, score(p("1")), score(p("2"))], [20, 10, 10]);
});

test("mending a teammate counts once, as the rest site ended", () => {
  const run = (...steps) => {
    const l = log();
    l.attempt("a"); l.ev("TurnStarted", state(pc("1", 90), pc("2", 90))); l.ev("CombatWon", {}); l.attempt(undefined);
    const at = (session, type, data) => { l.ev(type, data); Object.assign(l.out.at(-1), { sessionId: session, context: { floor: 7, act: 1 } }); };
    for (const s of steps) at(...s);
    const r = analyzeRun(l.out);
    return ["1", "2"].map(id => r.players.find(p => p.id === id)).map(p => [p.prevented, score(p), p.helpGiven - p.prevented]);
  };
  const heal = (session, to, amount, by) => [session, "PlayerHeal", { player: pc(to, 50), amount, healerNetId: by }];
  const left = (session, one, two) => [session, "FloorRecord", { player_stats: [{ player_id: 1, rest_site_choices: one }, { player_id: 2, rest_site_choices: two }] }];
  assert.deepEqual(run(heal("s", "1", 24, "2")), [[0, 0, 0], [24, 60, 0]]);
  assert.deepEqual(run(heal("s", "1", 24, null)), [[0, 0, 0], [0, 0, 0]], "resting is not mending");
  assert.deepEqual(run(heal("s", "1", 24, "2"), heal("s", "2", 8, "1"), left("s", ["MEND"], ["MEND"])), [[8, 20, 0], [24, 60, 0]]);
  assert.deepEqual(run(heal("s", "1", 24, "2"), heal("t", "1", 24, "2"), left("t", ["SMITH"], ["MEND"])), [[0, 0, 0], [24, 60, 0]], "played again after a reload");
  assert.deepEqual(run(heal("s", "1", 24, "2"), left("t", ["SMITH"], ["SMITH"])), [[0, 0, 0], [0, 0, 0]], "chose something else after a reload");
});

test("a score rolls digit by digit to its new value", () => {
  assert.deepEqual(digitRolls("1,234", "1,236"), [null, null, null, null, [4, 5, 6]]);
  assert.deepEqual(digitRolls("1,236", "1,234"), [null, null, null, null, [6, 5, 4]]);
  assert.deepEqual(digitRolls("18", "21"), [[1, 2], [8, 9, 0, 1]]);
  assert.deepEqual(digitRolls("105", "115"), [null, [0, 1], [5, 6, 7, 8, 9, 0, 1, 2, 3, 4, 5]], "the last digit goes all the way round");
  assert.deepEqual(digitRolls("998", "1,001"), [[0, 1], null, [9, 0], [9, 0], [8, 9, 0, 1]], "a new leading digit comes up from 0");
  assert.deepEqual(digitRolls("7", "7"), [null]);
});

test("an attack stopped by Whistle saves what it would have cost", () => {
  const skip = (l, amount, ostyHp = 0, by = "2") => l.ev("AttackSkipped", { playerNetId: by, amount, ostyHp, dealer: mob(), target: pc("1", 90) });
  let p = turn(l => skip(l, 30));
  assert.deepEqual([p("2").prevented, score(p("2"))], [30, 75]);
  p = turn(l => { l.block("1", 20); skip(l, 30); });
  assert.deepEqual([p("2").prevented, p("2").helpGiven], [10, 30], "she had 20 of it blocked");
  p = turn(l => { l.block("1", 20); skip(l, 15); l.hurt("1", 90, 20, 0); });
  assert.equal(p("2").prevented, 15, "her block was free for the next enemy");
  p = turn(l => skip(l, 30, 12));
  assert.equal(p("2").prevented, 18, "Osty would have taken 12");
  p = turn(l => skip(l, 30, 0, "1"));
  assert.equal(p("1").prevented, 0, "saving herself is not scored");
  p = turn(l => { l.block("1", 20, "cy"); skip(l, 20); });
  assert.deepEqual([p("2").prevented, p("3").prevented], [10, 10], "either would have been enough");
});

test("no card ranking when cards make no difference, one when a card does", () => {
  const strong = cardValue(runs(300, 0.35));
  assert.equal(strong.rows[0].card, "C0");
  assert.ok(strong.rows[0].low > 0);
  assert.equal(cardValue(runs(3, 0)).rows.length, 0);
});

test("the player who loses less HP than expected comes first", () => {
  const h = hpHistory(runs(40, 0));
  assert.deepEqual(h.players.map(p => p.key), ["2", "1"]);
  assert.ok(h.players[0].high < 0 && h.players[1].low > 0);
});

test("Steam IDs survive reading the history", () => {
  const [run] = parseHistory('[{"start_time": 1775780461, "players": [{"id": 76561198432189644}], "s": [{"player_id":76561198432189644}]}]');
  assert.equal(run.players[0].id, "76561198432189644");
  assert.equal(run.s[0].player_id, "76561198432189644");
  assert.equal(run.start_time, 1775780461);
});
