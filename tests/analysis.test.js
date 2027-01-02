// node --test tests/analysis.test.js
const test = require("node:test"), assert = require("node:assert/strict");
const { analyzeRun, parseHistory, cardValue, hpHistory } = require("../mod/RunStats/analysis.js");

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
  l.ev("DebuffAssist", { effect: "damageAdded", applierNetId: "2", amount: 6, dealer: pc("1", 90) });
  l.ev("DebuffAssist", { effect: "damageAdded", applierNetId: "1", amount: 5, dealer: pc("1", 90) });
  l.ev("DebuffAssist", { effect: "damagePrevented", applierNetId: "2", amount: 3, dealer: mob() });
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
  assert.equal(ann.blockGiven, 4, "unlinked block belongs to its receiver");
  assert.equal(bo.blockGiven, 12, "block on an ally belongs to the giver");
  assert.equal(ann.blockEfficiency, 2 / 4);
  assert.equal(bo.blockEfficiency, 6 / 12);
  assert.equal(bo.assists, 9);
  assert.equal(ann.assists, 0, "a player's own Vulnerable is not an assist");
  assert.equal(ann.selfAdded, 5);
  assert.equal(bo.kills, 1);
  assert.equal(bo.clutchDamage, 30);
  assert.ok(Math.abs(bo.clutch - (1 - 42 / 66)) < 1e-9);
  assert.equal(ann.bestTurn, 20);
  assert.equal(ann.medianTurn, 10);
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
