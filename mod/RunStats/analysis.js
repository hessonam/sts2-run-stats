"use strict";
// Turns a run's event log and the game's run history into the figures on the analysis page.
(function (root) {
  const short = id => typeof id === "string" && id.includes(".") ? id.slice(id.indexOf(".") + 1) : id;
  const sum = xs => xs.reduce((a, b) => a + b, 0);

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

  const blank = () => ({ damage: 0, assisted: 0, assists: 0, prevented: 0, energyAssists: 0, energyAssisted: 0, matesEnergy: 0, mended: 0, wastedDamage: 0, helpGiven: 0, hpLost: 0, energy: 0, plays: 0, kills: 0, turns: {}, turnCards: {}, assistBy: {} });

  // Damage a teammate's help added scores for the teammate alone, so no hit counts twice. The
  // game's own cards price a point of block at about 1.25 damage, and enemy HP, unlike a player's,
  // grows with the party.
  const WEIGHTS = { damage: 1, assisted: -1, assists: 1, energyAssists: 1, energyAssisted: -1 };
  const HP_WORTH = 1.25;
  const score = (s, hpWorth) => sum(Object.keys(WEIGHTS).map(k => WEIGHTS[k] * s[k])) + hpWorth * s.prevented;

  // HP a player would have lost to these hits with only some of the block and debuffs in play.
  function lossWith(log, block, debuff, moved = true) {
    let pool = 0, lost = 0;
    for (const e of log) {
      if (e.giver) { if (block(e.giver)) pool += e.amount; continue; }
      const damage = e.blocked + e.unblocked + sum(e.cuts.map(c => debuff(c.player) ? 0 : c.amount)) - (moved ? 0 : e.extra);
      const absorbed = e.unblockable ? 0 : Math.min(pool, Math.max(0, damage));
      pool -= absorbed; lost += Math.max(0, damage - absorbed - (e.osty ?? 0));
    }
    return lost;
  }

  // How much HP each teammate saved this player between two block resets, on top of the player's
  // own block and debuffs. Helpers who overlap get the average of what each would have added over
  // every order they could have come in.
  function savings(me, log) {
    const mates = [...new Set(log.flatMap(e => e.giver ?? e.cuts.map(c => c.player)))].filter(p => p !== me), n = mates.length;
    const fact = k => k < 2 ? 1 : k * fact(k - 1), lost = [];
    for (let set = 0; set < 1 << n; set++) { const on = p => p === me || !!(set >> mates.indexOf(p) & 1); lost[set] = lossWith(log, on, on); }
    const helped = {};
    mates.forEach((p, i) => {
      helped[p] = 0;
      for (let set = 0; set < 1 << n; set++) {
        if (set >> i & 1) continue;
        const size = set.toString(2).replace(/0/g, "").length;
        helped[p] += fact(size) * fact(n - size - 1) / fact(n) * (lost[set] - lost[set | 1 << i]);
      }
    });
    return helped;
  }

  function analyzeFight(attempt, hpWorth) {
    const players = {}, cards = {}, actions = {}, guard = {}, ostyGifts = {}, energyGifts = {}, turns = {}, hits = [], last = {}, lastOn = {};
    let totalTurns = 0, lastRound = null;
    const P = id => players[id] ||= blank();
    const C = (id, card) => cards[id + "|" + card] ||= { playerNetId: id, card, plays: 0, energy: 0, damage: 0, block: 0, debuffs: 0 };
    // What a player scored, and the energy they spent, in one round. Energy transfers come on top.
    const T = (id, round) => (turns[id] ??= {})[round] ??= { score: 0, spent: 0, used: {} };
    const earn = (id, key, n, round) => { P(id)[key] += n; T(id, round).score += (key === "prevented" ? hpWorth : WEIGHTS[key]) * n; };
    const G = id => guard[id] ||= { own: 0, mates: {}, log: [] };
    const held = g => g.own + sum(Object.values(g.mates));
    const dealerOf = c => c?.playerNetId ?? c?.petOwnerNetId;
    const hit = (target, h) => { h = { round: 0, unblocked: 0, blocked: 0, shares: [], assists: [], ...h }; hits.push(h); return last[target?.combatId] = h; };

    // Ends a stretch of hits. Block still standing afterwards carries over with its owners.
    function settle(id, standing) {
      const g = guard[id];
      if (!g) return;
      if (g.log.some(e => !e.giver)) {
        // Block that lasts can cover several rounds: each gets its part by the damage it brought.
        const size = {}, helped = savings(id, g.log);
        for (const e of g.log) if (!e.giver) size[e.round] = (size[e.round] ?? 0) + e.blocked + e.unblocked + sum(e.cuts.map(c => c.amount));
        const all = sum(Object.values(size)), rounds = Object.keys(size);
        const save = (p, n) => { for (const r of rounds) earn(p, "prevented", n * (all ? size[r] / all : 1 / rounds.length), r); };
        for (const p in helped) save(p, helped[p]);
        // Damage taken on for teammates is moved, not prevented, as far as it cost HP here.
        const on = () => true, cost = lossWith(g.log, on, on) - lossWith(g.log, on, on, false);
        save(id, -cost); P(id).helpGiven -= cost;
      }
      const keep = held(g) ? Math.min(1, standing / held(g)) : 0;
      g.own *= keep;
      for (const p in g.mates) if (!(g.mates[p] *= keep)) delete g.mates[p];
      g.log = [...(g.own ? [{ giver: id, amount: g.own }] : []), ...Object.entries(g.mates).map(([giver, amount]) => ({ giver, amount }))];
    }

    for (const e of attempt.events) {
      const d = e.data, p = d?.payload ?? d, round = e.context.round ?? 0;
      const action = actions[e.actionId];
      switch (e.type) {
        case "CombatSetUp": case "CombatBegan": case "TurnStarted": case "TurnEnded": case "CreaturesChanged": case "CombatEnded":
          for (const q of d.players ?? []) P(q.netId);
          for (const { creature: c } of d.creatures ?? []) if (c.playerNetId && guard[c.playerNetId] && held(G(c.playerNetId)) > c.block + 0.5) settle(c.playerNetId, c.block);
          if (e.type === "TurnStarted" && round !== lastRound) { lastRound = round; totalTurns++; }
          break;
        case "BlockCleared":
          settle(d.player.playerNetId, d.player.block);
          break;
        case "CardPlayed": {
          const card = d.card.id + (d.card.upgradeLevel ? "+" : "");
          actions[e.actionId] = { player: d.playerNetId, card };
          const c = C(d.playerNetId, card), paid = d.resourceCostPaid ? d.resources.energySpent : 0;
          P(d.playerNetId).plays++; P(d.playerNetId).energy += paid;
          c.plays++; c.energy += paid;
          T(d.playerNetId, round).spent += paid;
          if (paid && d.energyLeft != null) spend(d.playerNetId, paid, d.energyLeft, round);
          break;
        }
        case "EnergyReset":
          delete energyGifts[d.playerNetId];
          break;
        case "EnergyGained":
          if (d.giverNetId && d.giverNetId !== d.playerNetId) {
            const gifts = energyGifts[d.playerNetId] ||= {};
            gifts[d.giverNetId] = (gifts[d.giverNetId] ?? 0) + d.amount;
          }
          break;
        case "PotionUsed":
          actions[e.actionId] = { player: d.playerNetId };
          break;
        case "BlockGainedEntry": {
          const to = p.receiver?.playerNetId;
          if (!to) break;
          const giver = action?.player ?? p.giverNetId ?? to;
          gain(to, giver, p.amount);
          if (giver !== to && action?.card) C(action.player, action.card).block += p.amount;
          break;
        }
        case "BlockAssist": {
          const to = d.receiver.playerNetId, from = guard[to]?.log.findLast(x => x.giver);
          if (!from || from.giver === d.playerNetId) break;
          gain(to, from.giver, -d.amount, from);
          gain(to, d.playerNetId, d.amount);
          break;
        }
        case "SummonedEntry": {
          const to = p.player?.playerNetId, giver = action?.player;
          if (!to || !giver || giver === to) break;
          const gifts = ostyGifts[to] ||= {};
          gifts[giver] = (gifts[giver] ?? 0) + p.amount; P(giver).helpGiven += p.amount;
          break;
        }
        case "AttackSkipped": {
          // An attack a stun stopped: it did nothing, and would have hit for the full amount.
          const to = d.target.playerNetId;
          G(to).log.push({ round, blocked: 0, unblocked: 0, extra: 0, osty: d.ostyHp, cuts: [{ player: d.playerNetId, amount: d.amount }] });
          if (to !== d.playerNetId) P(d.playerNetId).helpGiven += d.amount;
          break;
        }
        case "DamageTakenOn": {
          const h = lastOn[dealerOf(d.target)];
          if (h) h.extra = d.amount;
          break;
        }
        case "DamageReceivedEntry": {
          const r = p.result, to = r.receiver;
          if (to.playerNetId) {
            const g = G(to.playerNetId), h = { blocked: r.blockedDamage, unblocked: r.unblockedDamage, round, unblockable: /Unblockable/.test(r.props), cuts: [], extra: 0 };
            P(to.playerNetId).hpLost += r.unblockedDamage;
            g.log.push(h); lastOn[to.playerNetId] = h;
            const own = Math.min(g.own, r.blockedDamage), mates = sum(Object.values(g.mates));
            g.own -= own;
            if (mates) for (const q in g.mates) g.mates[q] *= Math.max(0, 1 - (r.blockedDamage - own) / mates);
          } else if (to.petOwnerNetId) {
            // Osty stands in for its owner. HP teammates gave it is used after its own.
            const gifts = ostyGifts[to.petOwnerNetId] ?? {}, given = sum(Object.values(gifts));
            const used = Math.min(given, Math.max(0, r.unblockedDamage - Math.max(0, to.hp + r.unblockedDamage - given)));
            if (given) for (const q in gifts) { const n = used * gifts[q] / given; earn(q, "prevented", n, round); gifts[q] -= n; }
            if (to.hp <= 0) delete ostyGifts[to.petOwnerNetId];
          } else {
            const from = dealerOf(p.dealer) ?? p.card?.ownerNetId;
            hit(to, { round, blocked: r.blockedDamage, unblocked: r.unblockedDamage, killed: r.wasTargetKilled, card: action?.card && action.player === from ? action.card : null, shares: from ? [[from, r.totalDamage]] : [], guessed: !dealerOf(p.dealer) });
          }
          break;
        }
        case "DoomKill":
          // Doom finished the enemy, so hits it took after it was doomed changed nothing.
          for (const h of hits) if (h.dying?.power === "DOOM_POWER" && h.dying.target.combatId === d.victim.combatId) h.wasted = true;
          hit(d.victim, { round, unblocked: d.hpAtDeath, killed: true });
          break;
        case "DamageCredited": {
          const h = last[d.target?.combatId];
          if (!h) break;
          if (h.guessed) { h.shares = []; h.guessed = false; h.card = null; }
          h.shares.push([d.playerNetId, d.amount]);
          break;
        }
        case "DyingEnemyHit": {
          const h = last[d.target?.combatId];
          if (!h) break;
          h.dying = d;
          // Poison kills before the enemy acts. Doom kills after, so a hit on a doomed attacker
          // still counts if the enemy never lives to be killed by Doom.
          if (d.power === "POISON_POWER" || !d.attacks) h.wasted = true;
          break;
        }
        case "PowerReceivedEntry":
          if (/^(VULNERABLE|WEAK)/.test(p.power) && p.amount > 0 && action?.card && !p.receiver?.playerNetId) C(action.player, action.card).debuffs += p.amount;
          break;
        case "DamageAssist":
          if (d.effect === "damagePrevented") cut(d.target, d.playerNetId, d.amount);
          else last[d.target?.combatId]?.assists.push(d);
          break;
        case "StrengthMitigationCredited":
          for (const q of d.shares) cut(d.target, q.playerNetId, q.prevented);
          break;
      }
    }
    // A player's own energy goes first. What is left afterwards shows how much of the gifts went.
    function spend(id, paid, left, round) {
      const gifts = energyGifts[id] ?? {}, held = sum(Object.values(gifts)), gone = held - left;
      if (gone <= 0) return;
      const used = T(id, round).used;
      for (const q in gifts) { used[q] = (used[q] ?? 0) + Math.min(gone, paid) * gifts[q] / held; gifts[q] *= left / held; }
    }
    function gain(to, giver, amount, entry) {
      const g = G(to);
      if (giver === to) g.own += amount;
      else { P(giver).helpGiven += amount; g.mates[giver] = (g.mates[giver] ?? 0) + amount; }
      if (entry) entry.amount += amount; else g.log.push({ giver, amount });
    }
    function cut(target, player, amount) {
      lastOn[dealerOf(target)]?.cuts.push({ player, amount });
      if (player !== dealerOf(target)) P(player).helpGiven += amount;
    }
    for (const id in guard) settle(id, 0);

    for (const h of hits) {
      const add = (id, n) => { const s = P(id); earn(id, "damage", n, h.round); s.turns[h.round] = (s.turns[h.round] ?? 0) + n; };
      if (h.killed && h.shares.length) P(h.shares[0][0]).kills++;
      if (h.wasted) {
        // The HP goes to whoever had already sealed it, by stacks.
        const owners = h.dying.shares, stacks = sum(owners.map(o => o.stacks)), back = {};
        if (stacks) for (const o of owners) add(o.playerNetId, back[o.playerNetId] = h.unblocked * o.stacks / stacks);
        for (const [id, n] of h.shares) P(id).wastedDamage += Math.max(0, n - (back[id] ?? 0));
        continue;
      }
      for (const [id, n] of h.shares) {
        add(id, n);
        if (!h.card) continue;
        C(id, h.card).damage += n;
        const played = P(id).turnCards[h.round] ||= {};
        played[h.card] = (played[h.card] ?? 0) + n;
      }
      for (const a of h.assists) {
        const s = P(a.playerNetId);
        const helped = h.shares.filter(([id]) => id !== a.playerNetId), dealt = sum(helped.map(([, n]) => n));
        if (dealt) for (const [id, n] of helped) earn(id, "assisted", a.amount * n / dealt, h.round);
        earn(a.playerNetId, "assists", a.amount, h.round); s.assistBy[a.power] = (s.assistBy[a.power] ?? 0) + a.amount;
      }
    }
    // Given energy earns its share of the turn it was spent in, taken from the player who spent it.
    for (const id in turns) for (const t of Object.values(turns[id])) for (const q in t.used) {
      const n = Math.max(0, t.score) * t.used[q] / t.spent;
      P(id).matesEnergy += t.used[q]; P(id).energyAssisted += n; P(q).energyAssists += n;
    }
    return { floor: attempt.context.floor, act: attempt.context.act, encounter: attempt.context.encounter, won: attempt.won, turns: totalTurns, players, cards: Object.values(cards) };
  }

  // HP given to teammates with Mend. A rest site played again after a reload counts once, as it
  // ended: by the last session's log, and by the game's own record of the floor once it is left.
  function mends(events) {
    const floors = new Map();
    for (const e of events) {
      const f = floors.get(e.context.floor) ?? floors.set(e.context.floor, { heals: [], record: null }).get(e.context.floor);
      if (e.type === "FloorRecord") f.record = e.data;
      if (e.type === "PlayerHeal" && e.data.healerNetId && e.data.healerNetId !== e.data.player.playerNetId) f.heals.push({ id: e.data.healerNetId, amount: e.data.amount, session: e.sessionId });
    }
    return [...floors.values()].flatMap(({ heals, record }) => {
      // Steam IDs in the record are numbers, rounded when read, so both sides are compared that way.
      const chose = id => !record || record.player_stats.some(s => Number(s.player_id) === Number(id) && s.rest_site_choices?.includes("MEND"));
      return heals.filter(h => h.session === heals.at(-1).session && chose(h.id));
    });
  }

  const kindOf = encounter => /_BOSS$/.test(encounter) ? "boss" : /_ELITE$/.test(encounter) ? "elite" : "monster";

  // history is optional: with it each fight also gets the HP this party would usually lose there.
  function analyzeRun(events, history = []) {
    const start = events.find(e => e.type === "RunStarted")?.data ?? { players: [] };
    const size = start.players.length || Math.max(1, ...events.map(e => e.data?.players?.length ?? 0));
    const hpWorth = HP_WORTH * size;
    const fights = countedAttempts(events).map(a => analyzeFight(a, hpWorth));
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
        for (const k in s.assistBy) t.assistBy[k] = (t.assistBy[k] ?? 0) + s.assistBy[k];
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
    for (const { id, amount } of mends(events)) {
      const t = total[id];
      if (t) for (const k of ["mended", "prevented", "helpGiven"]) t[k] += amount;
    }
    const players = Object.entries(total).map(([id, t]) => {
      const who = start.players.find(p => p.netId === id) ?? {};
      return {
        id, name: who.name ?? id, character: who.character, ...t,
      };
    });
    const end = [...events].reverse().find(e => e.type === "RunEnded")?.data;
    return { seed: start.seed, ascension: start.ascensionLevel, result: end ? (end.victory ? "won" : end.abandoned ? "abandoned" : "lost") : "in progress", hpWorth, players, fights, cards: Object.values(cards) };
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

  // The digits each character of a figure passes on its way to a new value: every digit from the
  // first changed one on rolls up on a rise and down on a fall, all the way round if it ends where
  // it began. Null for a character that stays put.
  function digitRolls(prev, next) {
    const value = s => +s.replace(/,/g, "").replace("−", "-"), up = value(next) > value(prev), from = prev.padStart(next.length).slice(-next.length);
    let started = false;
    return [...next].map((c, i) => {
      started ||= c !== from[i];
      if (!started || !/\d/.test(c)) return null;
      const a = +from[i] || 0, n = ((up ? c - a : a - c) + 10) % 10 || 10;
      return Array.from({ length: n + 1 }, (_, k) => (a + (up ? k : -k) + 20) % 10);
    });
  }

  const api = { analyzeRun, digitRolls, score, parseHistory, historyFights, hpModel, hpHistory, cardValue, short };
  if (typeof module !== "undefined") module.exports = api; else root.RunAnalysis = api;
})(this);
