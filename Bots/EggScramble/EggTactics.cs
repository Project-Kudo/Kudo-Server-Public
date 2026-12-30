// Egg Scramble team tactics: each team has a "captain" that looks at the scores, the eggs left and who's prowling
// round its nest every couple of seconds, and gives every bot a job:
//   - Defend: stay near the nest, chase and tackle anyone stealing from it or carrying one of its eggs away.
//   - Raid:   go take eggs from one particular enemy nest.
//   - Fetch:  bring in loose eggs from the middle.
// Who to raid follows what actually matters (the lowest team goes out):
//   - we're last: hit the team just above us (each egg we take from them closes the gap by two)
//   - we're not last: hit the last team (keeps them under us)
// The mix follows the game: while eggs are lying around in the middle, EVERYBODY collects them (no thieves, no guards);
// once only a very few are left, everyone steals except one leftover collector per team and a guard or two (more
// thieves than guards, always); last 25 seconds and we're last = everyone raids.
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;

namespace KudoServer
{
    public static partial class Bots
    {
        private enum EsRole { Fetch, Raid, Defend }

        private class TeamPlan
        {
            public int Team, RaidTarget = -1, Threats;
            public float NextPlan;
            public readonly Dictionary<uint, EsRole> Roles = new Dictionary<uint, EsRole>();
        }
        private static readonly Dictionary<int, TeamPlan> _plans = new Dictionary<int, TeamPlan>();

        // everybody on the pitch: bots and real players, their team, and whether they're carrying an egg
        private struct Bean { public uint Id; public int Team; public Vector3 Pos; public GameObject Go; public bool Carrying; }
        private static readonly List<Bean> _beans = new List<Bean>();
        private static readonly List<(uint, Vector3, GameObject, bool)> _realTmp = new List<(uint, Vector3, GameObject, bool)>();
        private static float _beansAt = -1f, _nextPlanLog;
        private static bool _esCollect = true;                 // first half of the round: everyone brings eggs in from the middle

        private static void RefreshBeans(float now)
        {
            if (now - _beansAt < 0.2f) return;
            _beansAt = now;
            _beans.Clear();
            foreach (var o in _bots.Values)
            {
                if (o.Agent == null || o.Fgcc == null || !_es.TryGetValue(o.NetId, out var os) || os.Team < 0) continue;
                bool c; try { c = o.Fgcc.IsCarrying; } catch { c = false; }
                _beans.Add(new Bean { Id = o.NetId, Team = os.Team, Pos = o.Agent.transform.position, Go = o.Fgcc.gameObject, Carrying = c });
            }
            Players.RealPlayersEx(_realTmp);
            foreach (var (id, pos, go, carrying) in _realTmp)
            {
                int t = Round.TeamOfPlaying(id);
                if (t >= 0) _beans.Add(new Bean { Id = id, Team = t, Pos = pos, Go = go, Carrying = carrying });
            }
        }

        private static EsRole RoleOf(EsState s, uint id)
        {
            if (s.Team < 0 || !_plans.TryGetValue(s.Team, out var plan) || !plan.Roles.TryGetValue(id, out var r)) return EsRole.Fetch;
            return r;
        }

        // the team in last place, if it's below us (strictly): that's the team going out, nothing to gain by robbing
        // it. -1 if we're last ourselves (or tied for it): then everyone above is fair game.
        private static int LastPlacedBelow(int team)
        {
            int my = ServerMode.TeamScore(team), last = -1, lastScore = int.MaxValue;
            foreach (var n in _esNests)
            {
                if (n.Team == team) continue;
                int sc = ServerMode.TeamScore(n.Team);
                if (sc < lastScore) { lastScore = sc; last = n.Team; }
            }
            return last >= 0 && lastScore < my ? last : -1;
        }

        private static int RaidTargetOf(int team) => _plans.TryGetValue(team, out var plan) ? plan.RaidTarget : -1;

        private static void PlanTeams(float now)
        {
            RefreshBeans(now);
            // scores, ranks, eggs
            var teams = new List<int>(); foreach (var n in _esNests) teams.Add(n.Team);
            if (teams.Count == 0) return;
            int loose = 0; var eggsIn = new Dictionary<int, int>();
            foreach (var e in _esEggs)
            {
                if (e.Carried) continue;
                if (e.InNest >= 0) eggsIn[e.InNest] = (eggsIn.TryGetValue(e.InNest, out int k) ? k : 0) + e.Points;
                else loose++;                                                      // lying around (the middle, a rim, the stairs)
            }
            // The round has two halves. First everybody brings the eggs in from the middle: nobody steals, nobody stands
            // guard. Once only a very few are left lying around (-fges_few, 3 by default), the stealing starts, and one
            // bot per team keeps picking up the leftovers.
            bool collect = loose > (int)Tune("-fges_few", 3f);
            if (collect != _esCollect) MelonLogger.Msg(collect ? $"[bots] Egg Scramble: {loose} eggs lying around, everybody's collecting" : $"[bots] Egg Scramble: only {loose} egg(s) left lying around, the stealing starts (one bot per team keeps collecting)");
            _esCollect = collect;
            float timeLeft = Round.EndTime - Time.realtimeSinceStartup;

            foreach (int t in teams)
            {
                if (!_plans.TryGetValue(t, out var plan)) _plans[t] = plan = new TeamPlan { Team = t };
                if (now < plan.NextPlan) continue;
                plan.NextPlan = now + 2f;
                var nest = NestOf(t);
                if (nest == null) continue;

                // who to raid
                int my = ServerMode.TeamScore(t);
                int last = -1, lastScore = int.MaxValue, above = -1, aboveScore = int.MaxValue;
                foreach (int o in teams)
                {
                    if (o == t) continue;
                    int sc = ServerMode.TeamScore(o);
                    if (sc < lastScore) { lastScore = sc; last = o; }
                    if (sc >= my && sc < aboveScore) { aboveScore = sc; above = o; }
                }
                bool weAreLast = my <= lastScore;
                bool weLead = true; foreach (int o in teams) if (o != t && ServerMode.TeamScore(o) >= my) weLead = false;
                // Raid the leader (the team with the most points that isn't us): that's who everyone goes after.
                // Only exception: we're last near the end and the team just above is within reach.
                int leader = -1, leaderScore = int.MinValue;
                foreach (int o in teams) { if (o == t) continue; int sc = ServerMode.TeamScore(o); if (sc > leaderScore) { leaderScore = sc; leader = o; } }
                int target = leader;
                if (weAreLast && timeLeft < 30f && above >= 0 && aboveScore - my <= 3) target = above;
                // nothing to take there: the best-placed other team that has eggs (never the last-placed one unless
                // nobody else has any: robbing the team that's going out anyway gets us nothing)
                if (target >= 0 && (!eggsIn.TryGetValue(target, out int te) || te == 0))
                {
                    int bestO = -1, bestSc = int.MinValue, lastO = LastPlacedBelow(t);
                    foreach (int o in teams)
                    {
                        if (o == t || !eggsIn.TryGetValue(o, out int oe) || oe == 0) continue;
                        int sc = ServerMode.TeamScore(o) - (o == lastO ? 1000 : 0);
                        if (sc > bestSc) { bestSc = sc; bestO = o; }
                    }
                    if (bestO >= 0) target = bestO;
                }
                // Everyone raiding the leader put a dozen beans in one pit where nobody could move. If the target's nest is
                // already a scrum and another enemy nest with eggs is much quieter, go there.
                if (target >= 0 && NestOf(target) != null && NestCrowd(NestOf(target)) >= NestCap + 2)
                {
                    int quiet = -1, quietCrowd = int.MaxValue, tc = NestCrowd(NestOf(target));
                    foreach (int o in teams)
                    {
                        if (o == t || o == target || !eggsIn.TryGetValue(o, out int oe) || oe == 0) continue;
                        int c = NestCrowd(NestOf(o));
                        if (c < quietCrowd) { quietCrowd = c; quiet = o; }
                    }
                    if (quiet >= 0 && quietCrowd <= tc - 3) target = quiet;
                }
                plan.RaidTarget = target;

                // threats at our nest: enemies in or right around it, and enemy carriers anywhere near it
                int intruders = 0, thieves = 0;
                foreach (var bn in _beans)
                {
                    if (bn.Team == t) continue;
                    if (InBoxXZ(nest.Box, bn.Pos, 2f)) intruders++;
                    else if (bn.Carrying && InBoxXZ(nest.Box, bn.Pos, 9f)) thieves++;
                }
                plan.Threats = intruders + thieves;

                // our bots
                var mine = new List<uint>();
                foreach (var kv in _es) if (kv.Value.Team == t && _bots.ContainsKey(kv.Key)) mine.Add(kv.Key);
                int n = mine.Count;
                if (n == 0) continue;
                bool endgame = timeLeft < 25f;
                int myEggs = eggsIn.TryGetValue(t, out int me) ? me : 0;
                // Fewer defenders, more thieves: one when there's something to protect (two when leading), plus about one
                // per bot actually at our nest, never more than a quarter of the team.
                int defenders = n >= 4 ? 1 : 0;
                if (weLead) defenders = Math.Max(defenders, Math.Min(2, n / 4));
                if (plan.Threats > 0) defenders = Math.Max(defenders, (plan.Threats + 1) / 2);
                if (endgame && !weAreLast && my - lastScore <= 3) defenders++;     // protect a thin lead
                if (myEggs == 0 && plan.Threats == 0) defenders = 0;              // nothing to protect
                if (endgame && weAreLast) defenders = 0;                           // all in
                defenders = Mathf.Clamp(defenders, 0, Math.Min(2, Math.Max(1, n / 4)));   // two at most: more just makes a scrum in our own pit
                // Last place: guarding a nest that's being emptied won't save us, only stealing will. A token guard
                // or two (a quarter of the team at most), everyone else goes out to take eggs.
                if (weAreLast && !weLead) defenders = Math.Min(defenders, Math.Max(1, n / 4));
                int fetchers, raiders;
                if (collect)
                {
                    // everybody collects (a bot right next to someone stealing from us still reacts, see 'defend' in EggScramble.cs)
                    defenders = 0; raiders = 0; fetchers = n;
                }
                else
                {
                    fetchers = loose > 0 ? 1 : 0;                                   // one keeps picking up the leftovers
                    defenders = Math.Min(defenders, Math.Max(0, (n - fetchers - 1) / 2));   // always more thieves than guards
                    raiders = target >= 0 ? n - defenders - fetchers : 0;
                    if (target < 0) fetchers = n - defenders;                       // nobody has anything to steal
                }

                // hand out the jobs; whoever already has a job keeps it if it still fits (no flip-flopping)
                var old = new Dictionary<uint, EsRole>(plan.Roles);
                plan.Roles.Clear();
                Vector3 raidAt = target >= 0 && NestOf(target) != null ? NestOf(target).Center : nest.Center;
                float D(uint id, Vector3 at) { var bt = _bots[id]; return bt.Agent == null ? 999f : Vector3.Distance(bt.Agent.transform.position, at); }
                bool Busy(uint id) => _es[id].Mode == EsMode.Carry;
                var pool = new List<uint>(mine);
                // guards: the ones nearest home
                pool.Sort((a, c) => (D(a, nest.Center) - (old.TryGetValue(a, out var ra) && ra == EsRole.Defend ? 8f : 0f) + (Busy(a) ? 50f : 0f))
                              .CompareTo(D(c, nest.Center) - (old.TryGetValue(c, out var rc) && rc == EsRole.Defend ? 8f : 0f) + (Busy(c) ? 50f : 0f)));
                for (int i = 0; i < pool.Count && i < defenders; i++) plan.Roles[pool[i]] = EsRole.Defend;
                pool.RemoveAll(id => plan.Roles.ContainsKey(id));
                if (!collect && fetchers > 0 && raiders > 0)
                {
                    // the leftover collector: whoever's nearest an egg that's lying around (or already doing it)
                    float NearLoose(uint id)
                    {
                        var bt = _bots[id]; if (bt.Agent == null) return 999f;
                        Vector3 q = bt.Agent.transform.position; float bd = 999f;
                        foreach (var e in _esEggs) if (!e.Carried && e.InNest < 0) bd = Math.Min(bd, Vector3.Distance(q, e.Pos));
                        return bd - (old.TryGetValue(id, out var r0) && r0 == EsRole.Fetch ? 6f : 0f) + (Busy(id) ? 50f : 0f);
                    }
                    pool.Sort((a, c) => NearLoose(a).CompareTo(NearLoose(c)));
                    for (int i = 0; i < pool.Count && i < fetchers; i++) plan.Roles[pool[i]] = EsRole.Fetch;
                    pool.RemoveAll(id => plan.Roles.ContainsKey(id));
                    foreach (var id in pool) plan.Roles[id] = EsRole.Raid;
                }
                else
                {
                    pool.Sort((a, c) => (D(a, raidAt) - (old.TryGetValue(a, out var ra) && ra == EsRole.Raid ? 8f : 0f) - (_es[a].Raider ? 6f : 0f))
                                  .CompareTo(D(c, raidAt) - (old.TryGetValue(c, out var rc) && rc == EsRole.Raid ? 8f : 0f) - (_es[c].Raider ? 6f : 0f)));
                    for (int i = 0; i < pool.Count; i++) plan.Roles[pool[i]] = i < raiders ? EsRole.Raid : EsRole.Fetch;
                }
            }

            if (now >= _nextPlanLog)
            {
                _nextPlanLog = now + 10f;
                var sb = new System.Text.StringBuilder($"[bots] Egg Scramble plans ({(collect ? "collecting" : "stealing")}, {loose} egg(s) lying around, {Math.Max(0f, timeLeft):0} s left):");
                foreach (var plan in _plans.Values)
                {
                    int d = 0, r = 0, f = 0;
                    foreach (var role in plan.Roles.Values) { if (role == EsRole.Defend) d++; else if (role == EsRole.Raid) r++; else f++; }
                    sb.Append($" team {plan.Team} ({ServerMode.TeamScore(plan.Team)} pts): {d} defend, {r} raid team {plan.RaidTarget}, {f} fetch, {plan.Threats} threat(s);");
                }
                MelonLogger.Msg(sb.ToString());
            }
        }

        // the most pressing enemy for a defender: a carrier near our nest first (probably our egg), then anyone in it
        private static bool NestThreat(int team, Vector3 from, out Bean threat)
        {
            threat = default; var nest = NestOf(team); if (nest == null) return false;
            float best = float.MaxValue; bool found = false;
            foreach (var bn in _beans)
            {
                if (bn.Team == team) continue;
                bool inNest = InBoxXZ(nest.Box, bn.Pos, 2f), thief = bn.Carrying && InBoxXZ(nest.Box, bn.Pos, 10f);
                if (!inNest && !thief) continue;
                float score = Vector3.Distance(from, bn.Pos) - (thief ? 6f : 0f);
                if (score < best) { best = score; threat = bn; found = true; }
            }
            return found;
        }

        // an enemy carrying an egg within reach (bots and real players)
        private static bool EnemyCarrierNearAny(int team, Vector3 p, float r, out Bean who)
        {
            who = default; float best = r * r; bool found = false;
            foreach (var bn in _beans)
            {
                if (bn.Team == team || !bn.Carrying) continue;
                Vector3 d = bn.Pos - p; d.y = 0f;
                if (d.sqrMagnitude < best) { best = d.sqrMagnitude; who = bn; found = true; }
            }
            return found;
        }
    }
}
