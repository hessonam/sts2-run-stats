"use strict";
// Turns a run's event log and the game's run history into the figures on the analysis page.
(function (root) {
  const short = id => typeof id === "string" && id.includes(".") ? id.slice(id.indexOf(".") + 1) : id;
  const sum = xs => xs.reduce((a, b) => a + b, 0);
  const median = xs => { if (!xs.length) return 0; const s = [...xs].sort((a, b) => a - b), m = s.length >> 1; return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2; };
  const CLUTCH = 0.3;

  // A retried fight appears once per attempt. The won attempt counts, or the latest if none was won.
  function countedAttempts(events) {
    const attempts = new Map();
    for (const e of events) {
      if (!e.combatAttemptId) continue;
      let a = attempts.get(e.combatAttemptId);
      if (!a) attempts.set(e.combatAttemptId, a = { id: e.combatAttemptId, key: e.context.floor + "|" + e.context.encounter, context: e.context, events: [], won: false, order: attempts.size });
      a.events.push(e);
      if (e.type === "CombatWon") a.won = true;
    }
    const best = new Map();
    for (const a of attempts.values()) {
      const b = best.get(a.key);
      if (!b || a.won >= b.won) best.set(a.key, a);
    }
    return [...best.values()].sort((a, b) => a.order - b.order);
  }

  const blank = () => ({ damage: 0, blockGiven: 0, blockUsed: 0, assistDamage: 0, assistPrevented: 0, selfAdded: 0, strengthPrevented: 0, hpLost: 0, energy: 0, plays: 0, kills: 0, clutchDamage: 0, clutchBlock: 0, turns: {}, turnCards: {} });

  function analyzeFight(attempt) {
    const players = {}, cards = {}, actions = {}, pool = {}, hp = {};
    let clutchTurns = 0, totalTurns = 0, lastClutchRound = null, lastRound = null;
    const P = id => players[id] ||= blank();
    const C = (id, card) => cards[id + "|" + card] ||= { playerNetId: id, card, plays: 0, energy: 0, damage: 0, block: 0, debuffs: 0 };
    const inClutch = () => Object.values(hp).some(h => h.hp > 0 && h.hp / h.max <= CLUTCH);
    const seen = c => { if (c?.playerNetId && c.maxHp > 0) hp[c.playerNetId] = { hp: c.hp, max: c.maxHp }; };
    const dealerOf = c => c?.playerNetId ?? c?.petOwnerNetId;

    for (const e of attempt.events) {
      const d = e.data, p = d?.payload ?? d, round = e.context.round ?? 0;
      const action = actions[e.actionId];
      switch (e.type) {
        case "CombatSetUp": case "CombatBegan": case "TurnStarted": case "TurnEnded": case "CreaturesChanged": case "CombatEnded":
          for (const q of d.players ?? []) P(q.netId);
          for (const { creature: c } of d.creatures ?? []) {
            seen(c);
            if (!c.playerNetId) continue;
            // Block that expired since the last look is no longer there to absorb anything.
            const held = pool[c.playerNetId], total = held ? sum(Object.values(held)) : 0;
            if (total > c.block) for (const g in held) held[g] *= c.block / total;
          }
          if (e.type === "TurnStarted" && round !== lastRound) { lastRound = round; totalTurns++; }
          if (inClutch() && round !== lastClutchRound) { lastClutchRound = round; clutchTurns++; }
          break;
        case "CardPlayed": {
          const card = d.card.id + (d.card.upgradeLevel ? "+" : "");
          actions[e.actionId] = { player: d.playerNetId, card };
          const c = C(d.playerNetId, card), paid = d.resourceCostPaid ? d.resources.energySpent : 0;
          P(d.playerNetId).plays++; P(d.playerNetId).energy += paid;
          c.plays++; c.energy += paid;
          break;
        }
        case "PotionUsed":
          actions[e.actionId] = { player: d.playerNetId };
          break;
        case "BlockGainedEntry": {
          const to = p.receiver?.playerNetId;
          if (!to) break;
          const giver = action?.player ?? to;
          P(giver).blockGiven += p.amount;
          if (inClutch()) P(giver).clutchBlock += p.amount;
          if (action?.card) C(action.player, action.card).block += p.amount;
          (pool[to] ||= {})[giver] = (pool[to][giver] ?? 0) + p.amount;
          break;
        }
        case "DamageReceivedEntry": {
          const r = p.result, to = r.receiver;
          if (to.playerNetId) {
            seen(to);
            P(to.playerNetId).hpLost += r.unblockedDamage;
            const held = pool[to.playerNetId] ?? {}, total = sum(Object.values(held));
            if (total > 0) for (const g in held) {
              const used = Math.min(held[g], r.blockedDamage * held[g] / total);
              P(g).blockUsed += used; held[g] -= used;
            }
          } else if (!to.petOwnerNetId) {
            const from = dealerOf(p.dealer) ?? p.card?.ownerNetId;
            if (!from) break;
            const s = P(from);
            s.damage += r.totalDamage;
            s.turns[round] = (s.turns[round] ?? 0) + r.totalDamage;
            if (r.wasTargetKilled) s.kills++;
            if (inClutch()) s.clutchDamage += r.totalDamage;
            if (action?.card && action.player === from) {
              C(from, action.card).damage += r.totalDamage;
              const played = s.turnCards[round] ||= {};
              played[action.card] = (played[action.card] ?? 0) + r.totalDamage;
            }
          }
          break;
        }
        case "PowerReceivedEntry":
          if (/^(VULNERABLE|WEAK)/.test(p.power) && p.amount > 0 && action?.card && !p.receiver?.playerNetId) C(action.player, action.card).debuffs += p.amount;
          break;
        case "DebuffAssist": {
          const s = P(d.applierNetId);
          if (d.effect === "damagePrevented") s.assistPrevented += d.amount;
          else if (dealerOf(d.dealer) === d.applierNetId) s.selfAdded += d.amount;
          else s.assistDamage += d.amount;
          break;
        }
        case "StrengthMitigationCredited":
          for (const q of d.shares) P(q.playerNetId).strengthPrevented += q.prevented;
          break;
        case "PlayerHeal": seen(d.player); break;
      }
    }
    return { floor: attempt.context.floor, act: attempt.context.act, encounter: attempt.context.encounter, won: attempt.won, turns: totalTurns, clutchTurns, players, cards: Object.values(cards) };
  }

  const kindOf = encounter => /_BOSS$/.test(encounter) ? "boss" : /_ELITE$/.test(encounter) ? "elite" : "monster";

  // history is optional: with it each fight also gets the HP this party would usually lose there.
  function analyzeRun(events, history = []) {
    const start = events.find(e => e.type === "RunStarted")?.data ?? { players: [] };
    const fights = countedAttempts(events).map(analyzeFight);
    const others = historyFights(history.filter(r => r.seed !== start.seed)), expect = others.length ? hpModel(others) : null;
    for (const f of fights) {
      const ids = Object.keys(f.players);
      const e = expect?.({ encounter: f.encounter, act: f.act, type: kindOf(f.encounter), size: Math.min(4, ids.length), high: start.ascensionLevel >= 8 });
      f.type = kindOf(f.encounter);
      f.hpLost = sum(ids.map(id => f.players[id].hpLost));
      f.damage = sum(ids.map(id => f.players[id].damage));
      f.expected = e ? e.hp * ids.length : null;
    }
    const total = {}, cards = {};
    for (const f of fights) {
      for (const [id, s] of Object.entries(f.players)) {
        const t = total[id] ||= { ...blank(), turnDamage: [], best: null };
        for (const k in s) if (typeof s[k] === "number") t[k] += s[k];
        for (let r = 1; r <= Math.max(f.turns, 1); r++) {
          const damage = s.turns[r] ?? 0;
          t.turnDamage.push(damage);
          if (damage > (t.best?.damage ?? 0)) t.best = { damage, floor: f.floor, round: r, cards: s.turnCards[r] ?? {} };
        }
      }
      for (const c of f.cards) {
        const t = cards[c.playerNetId + "|" + c.card] ||= { playerNetId: c.playerNetId, card: c.card, plays: 0, energy: 0, damage: 0, block: 0, debuffs: 0 };
        for (const k of ["plays", "energy", "damage", "block", "debuffs"]) t[k] += c[k];
      }
    }
    const team = k => sum(Object.values(total).map(t => t[k]));
    const all = { damage: team("damage"), block: team("blockGiven"), clutch: team("clutchDamage") + team("clutchBlock") };
    const players = Object.entries(total).map(([id, t]) => {
      const who = start.players.find(p => p.netId === id) ?? {};
      return {
        id, name: who.name ?? id, character: who.character, ...t,
        assists: t.assistDamage + t.assistPrevented + t.strengthPrevented,
        blockEfficiency: t.blockGiven ? t.blockUsed / t.blockGiven : null,
        perEnergy: t.energy ? (t.damage + t.blockGiven) / t.energy : null,
        // Share of the team's output while someone is in danger, less the usual share.
        clutch: all.clutch ? (t.clutchDamage + t.clutchBlock) / all.clutch - (t.damage + t.blockGiven) / (all.damage + all.block) : null,
        bestTurn: Math.max(0, ...t.turnDamage), medianTurn: median(t.turnDamage),
      };
    });
    const end = [...events].reverse().find(e => e.type === "RunEnded")?.data;
    return { seed: start.seed, clutchTurns: sum(fights.map(f => f.clutchTurns)), turns: sum(fights.map(f => f.turns)), ascension: start.ascensionLevel, result: end ? (end.victory ? "won" : end.abandoned ? "abandoned" : "lost") : "in progress", players, fights, cards: Object.values(cards) };
  }

  // Steam IDs are longer than a JavaScript number can hold, so they are read as text.
  const parseHistory = text => JSON.parse(text.replace(/("(?:player_)?id"\s*:\s*)(\d{16,})/g, '$1"$2"'));

  const FIGHTS = new Set(["monster", "elite", "boss"]);

  function historyFights(runs) {
    const out = [];
    runs.forEach((run, i) => {
      run.map_point_history.forEach((points, act) => points.forEach(f => {
        const room = [...f.rooms].reverse().find(r => FIGHTS.has(r.room_type));
        if (!room) return;
        for (const s of f.player_stats) out.push({ run: i, act: act + 1, type: room.room_type, encounter: short(room.model_id), size: Math.min(4, run.players.length), high: run.ascension >= 8, player: String(s.player_id), lost: s.damage_taken });
      }));
    });
    return out;
  }

  // Expected HP lost = encounter average, pulled toward its act and type when seldom seen, times
  // the usual effect of party size and high ascension.
  function hpModel(fights) {
    const avg = (rows, v) => rows.length ? sum(rows.map(v)) / rows.length : 0;
    const group = (rows, key) => { const m = new Map(); for (const r of rows) { const k = key(r); (m.get(k) ?? m.set(k, []).get(k)).push(r); } return m; };
    const kindKey = r => r.act + r.type, ctxKey = r => r.size + "|" + r.high;
    const PRIOR = 8;
    let ctx = new Map(), enc = new Map(), kind = new Map();
    const c = r => ctx.get(ctxKey(r)) ?? 1;
    for (let i = 0; i < 6; i++) {
      kind = new Map([...group(fights, kindKey)].map(([k, rows]) => [k, sum(rows.map(r => r.lost)) / Math.max(1e-9, sum(rows.map(c)))]));
      enc = new Map([...group(fights, r => r.encounter)].map(([k, rows]) => [k, { n: rows.length, mean: (sum(rows.map(r => r.lost)) + PRIOR * avg(rows, r => kind.get(kindKey(r)))) / (sum(rows.map(c)) + PRIOR) }]));
      ctx = new Map([...group(fights, ctxKey)].map(([k, rows]) => [k, (sum(rows.map(r => r.lost)) + 1) / (sum(rows.map(r => enc.get(r.encounter).mean)) + 1)]));
    }
    return f => {
      const e = enc.get(f.encounter), base = e?.mean ?? kind.get(kindKey(f));
      return base == null ? null : { hp: base * (ctx.get(ctxKey(f)) ?? 1), seen: e?.n ?? 0 };
    };
  }

  // Win rate when a card was taken minus when it was offered and skipped, compared only within
  // the same act and solo or co-op, then pulled toward zero by how noisy it is.
  function cardValue(runs, minimum = 8) {
    const seen = new Map();
    runs.forEach((run, i) => {
      if (run.was_abandoned) return;
      run.map_point_history.forEach((points, act) => points.forEach(f => f.player_stats.forEach(s => (s.card_choices ?? []).forEach(c => {
        const card = short(c.card?.id ?? c.id);
        if (!card) return;
        const key = i + "|" + s.player_id + "|" + card, o = seen.get(key);
        if (o) o.taken ||= !!c.was_picked;
        else seen.set(key, { card, run: i, taken: !!c.was_picked, win: !!run.win, stratum: (run.players.length > 1 ? "coop" : "solo") + act });
      }))));
    });
    const byCard = new Map();
    for (const o of seen.values()) (byCard.get(o.card) ?? byCard.set(o.card, []).get(o.card)).push(o);
    const rows = [];
    for (const [card, obs] of byCard) {
      const taken = obs.filter(o => o.taken).length, skipped = obs.length - taken;
      if (taken < minimum || skipped < minimum) continue;
      let w = 0, diff = 0, v = 0;
      for (const st of new Set(obs.map(o => o.stratum))) {
        const t = obs.filter(o => o.stratum === st && o.taken), s = obs.filter(o => o.stratum === st && !o.taken);
        if (!t.length || !s.length) continue;
        const pt = t.filter(o => o.win).length / t.length, ps = s.filter(o => o.win).length / s.length;
        const k = t.length * s.length / (t.length + s.length), pool = (pt * t.length + ps * s.length + 0.5) / (t.length + s.length + 1);
        w += k; diff += k * (pt - ps); v += k * k * pool * (1 - pool) * (1 / t.length + 1 / s.length);
      }
      if (w) rows.push({ card, taken, skipped, raw: diff / w, se: Math.sqrt(v) / w });
    }
    const wts = rows.map(r => 1 / r.se ** 2), W = sum(wts), mean = sum(rows.map((r, i) => r.raw * wts[i])) / W;
    const Q = sum(rows.map((r, i) => wts[i] * (r.raw - mean) ** 2));
    const spread = Math.max(0, (Q - (rows.length - 1)) / (W - sum(wts.map(x => x * x)) / W));
    // With no spread beyond chance, a ranking would only be noise.
    if (spread === 0) return { rows: [], compared: rows.length };
    for (const r of rows) {
      const keep = spread / (spread + r.se ** 2);
      r.value = mean + keep * (r.raw - mean);
      const sd = Math.sqrt(keep * r.se ** 2 + (1 - keep) ** 2 / W);
      r.low = r.value - 1.645 * sd; r.high = r.value + 1.645 * sd;
    }
    return { rows: rows.sort((a, b) => b.value - a.value), compared: rows.length };
  }

  // HP lost against expectation in every recorded fight. Each fight's expectation comes from the
  // other runs, so a run cannot set the bar it is measured against.
  function hpHistory(runs) {
    const fights = historyFights(runs), FOLDS = Math.min(10, Math.max(2, runs.length));
    for (let k = 0; k < FOLDS; k++) {
      const model = hpModel(fights.filter(f => f.run % FOLDS !== k));
      for (const f of fights) if (f.run % FOLDS === k) f.expected = model(f)?.hp ?? null;
    }
    const scored = fights.filter(f => f.expected != null);
    const table = (rows, key) => {
      const by = new Map();
      for (const f of rows) (by.get(key(f)) ?? by.set(key(f), []).get(key(f))).push(f);
      return [...by].map(([k, fs]) => {
        // Fights in one run share a deck, so runs are the independent unit for the range.
        const perRun = new Map();
        for (const f of fs) { const r = perRun.get(f.run) ?? perRun.set(f.run, { d: 0, n: 0 }).get(f.run); r.d += f.lost - f.expected; r.n++; }
        const diff = sum(fs.map(f => f.lost - f.expected)) / fs.length, n = perRun.size;
        const se = n > 1 ? Math.sqrt(sum([...perRun.values()].map(r => (r.d - diff * r.n) ** 2)) * n / (n - 1)) / fs.length : Infinity;
        return { key: k, fights: fs.length, runs: n, type: fs[0].type, lost: sum(fs.map(f => f.lost)) / fs.length, diff, low: diff - 1.645 * se, high: diff + 1.645 * se };
      });
    };
    return {
      players: table(scored.filter(f => f.size > 1), f => f.player).sort((a, b) => a.diff - b.diff),
      encounters: table(fights.map(f => ({ ...f, expected: 0 })), f => f.encounter).sort((a, b) => b.lost - a.lost),
    };
  }

  const api = { analyzeRun, parseHistory, historyFights, hpModel, hpHistory, cardValue, short };
  if (typeof module !== "undefined") module.exports = api; else root.RunAnalysis = api;
})(this);
