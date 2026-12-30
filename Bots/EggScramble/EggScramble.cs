// Our own Egg Scramble brain (the game's EggGrabBotAI was written for a bot the game controls locally; ours run on
// the server, where carrying works differently, and its tuning prefab is missing).
//
// Teams have a nest each; eggs start in the middle. A bot runs to an egg, picks it up, carries it home and drops it
// in its nest, then goes again. Like players: some go raiding other nests (more when their team is behind), a few
// hang around their own nest and grab thieves, everyone tackles a carrier who runs past them now and then.
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;
using Il2CppFG.Common.Character.MotorSystem;
using Il2CppFG.Common.AI;

namespace KudoServer
{
    public static partial class Bots
    {
        // a nest is a pit: the way out (up the step block, over the rim) is in the level as waypoint groups, in order
        private class Nest { public int Team; public Bounds Box; public Vector3 Center; public List<List<(Vector3 pos, bool jump)>> Route = new List<List<(Vector3, bool)>>(); }
        private class Egg { public CarryObject Co; public MPGNetObject Net; public int Points = 1; public Vector3 Pos, Home; public int InNest = -1, NearNest = -1; public bool Carried, Fallen; }
        private static int _esFallLogs;

        private enum EsMode { Seek, Fetch, Carry, Leave, Guard }
        private class EsState
        {
            public EsMode Mode = EsMode.Seek;
            public int Team = -1;
            public Egg Target;
            public float NextPick, CarryAskSince = -1f, LeaveUntil, NextHop, LastDist = float.MaxValue, LastProgressAt, UnstickUntil, UnstickSide;
            public float WeavePhase, WeaveFreq, NextTackle, TackleUntil;
            public bool Raider, Guard;
            public Vector3 DropSpot;
            public GameObject TackleGo; public Vector3 TackleAt;
            public int LeaveNest = -99, LeaveStep; public int[] LeavePick;      // following a nest's way out
            public int ExitNest = -99, ExitWay; public float ExitSwitchAt = -10f, NextCrowdCheck;
            public int ExitAt = -1; public float ExitAtSince, TackleStart, NextSpamJump, ShoveUntil, ShoveSide;
            public float TackleCooldown, WaitSince = -1f; public float NextClimbBoost;
            public float HelpUntil = -1f, NoHelpBefore;   // a non-defender helping out at home: until when, and when it may again
            public float NextExitLog; public Vector3 ExitRef;
            // getting out of a nest on its map (EggNav.cs): the step we're jumping up, and how the jump's going
            public int NavNest = -99, NavPhase, NavLo = -1, NavHi = -1, NavFails, NavNoJump;
            public Vector3 NavFace, NavDir, NavBadAt;
            public float NavBase, NavH, NavRoom, NavPlanAt, NavPhaseAt, NavStartD, NavJumpD, NavJumpV, NavWinLo, NavWinHi, NavTop, NavLastAlong, NavBlockVy, NavStartY, NavBadUntil, NavLandDist;
            public bool NavBlocked; public float NavStillAt;
            public int HazardSeen = -1, HazardIgnore = -1; public float HazardIgnoreUntil, HazardSide;   // the hammers (EggHazards.cs)
            public float JmT0 = -1f, JmY0, JmTop, JmPrevVy, JmGroundY, JmGroundT = -99f; public bool JmCarry;   // measuring this bot's jump
            public float InNestSince = -1f;                                        // how long it's been trying to get out of a nest
            public Vector3 IdleRef, WanderGoal; public float IdleSince, WanderUntil;
            public Vector3 StillRef; public float StillSince; public bool StillLogged;
            public readonly Dictionary<IntPtr, float> Avoid = new Dictionary<IntPtr, float>();   // eggs we just failed to pick up
            public bool TackleForEgg;   // the tackle started on a carrier (let go once the egg's out) vs an empty-handed intruder (hold and shove them out)
            public EsRole Role = EsRole.Fetch; public bool GoldHunter;
            public float NextAvoid, AvoidUntil, AvoidSide = 1f; public Vector3 AvoidDir; public bool AvoidJump;
            public float LeaveStepAt, LeaveBest = float.MaxValue, RunUpUntil, NextClimbJump; public int ClimbTries;
            public Vector3 Detour; public float DetourUntil; public float DetourSide = 1f;
        }

        private static readonly List<Nest> _esNests = new List<Nest>();
        private static readonly List<Egg> _esEggs = new List<Egg>();
        private static readonly Dictionary<uint, EsState> _es = new Dictionary<uint, EsState>();
        private static float _esNextScan, _esNextLog, _esNextRouteLog;
        private static bool _esBuilt;

        // an egg that fell off the map: back where it first lay (the middle), still, and the server's physics owns it again
        private static void RespawnEgg(Egg e)
        {
            try
            {
                Vector3 to = e.Home + Vector3.up * 1.0f;
                if (e.Net != null) Players.ReleaseClientOwned(e.Net.netID_.m_NetworkID);
                var rb = e.Co.GetComponent<Rigidbody>() ?? e.Co.GetComponentInParent<Rigidbody>();
                if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; rb.position = to; }
                e.Co.transform.position = to;
                e.Pos = to;
                if (_esFallLogs++ < 10) MelonLogger.Msg($"[bots] Egg Scramble: '{e.Co.name}' fell off the map: put back at ({to.x:0.0},{to.y:0.0},{to.z:0.0})");
            }
            catch (Exception ex) { MelonLogger.Warning("[bots] egg respawn: " + ex.Message); }
        }

        private static void EggScrambleReset() { _esFallLogs = 0; _tackleClaims.Clear(); _climbers.Clear(); _esNests.Clear(); _esEggs.Clear(); _es.Clear(); _esBuilt = false; _esNextScan = 0f; _esCollect = true; NavReset(); HazardReset(); }

        // nests (where the level awards points per team) and every egg, refreshed each half second
        private static void EggScrambleScan(float now)
        {
            if (now < _esNextScan) return;
            _esNextScan = now + 0.5f;
            try
            {
                if (!_esBuilt)
                {
                    foreach (var sa in UnityEngine.Object.FindObjectsOfType<ScoreAwarder>())
                    {
                        if (!StartPositions.InLevel(sa)) continue;
                        Bounds box = new Bounds(sa.transform.position, Vector3.one * 2f); bool any = false;
                        foreach (var c in sa.GetComponentsInChildren<Collider>(true))
                        { if (!any) { box = c.bounds; any = true; } else box.Encapsulate(c.bounds); }
                        var nest = new Nest { Team = sa.TeamID, Box = box, Center = box.center };
                        // its way out: the waypoint set under the nest (or the closest one to it)
                        BotAIWaypoints wps = sa.GetComponentInChildren<BotAIWaypoints>(true) ?? sa.GetComponentInParent<BotAIWaypoints>();
                        if (wps == null)
                        {
                            float bd = 20f * 20f;
                            foreach (var w in UnityEngine.Object.FindObjectsOfType<BotAIWaypoints>())
                            {
                                if (!StartPositions.InLevel(w)) continue;
                                float d = (w.transform.position - box.center).sqrMagnitude;
                                if (d < bd) { bd = d; wps = w; }
                            }
                        }
                        try
                        {
                            if (wps != null && wps.OrderedWaypoints != null)
                                foreach (var g in wps.OrderedWaypoints)
                                {
                                    var grp = new List<(Vector3, bool)>();
                                    if (g?.Waypoints != null) foreach (var w in g.Waypoints) if (w?.Transform != null) grp.Add((w.Transform.position, w.Jump));
                                    if (grp.Count > 0) nest.Route.Add(grp);
                                }
                        }
                        catch (Exception e) { MelonLogger.Warning("[bots] nest waypoints: " + e.Message); }
                        // The waypoint sets may be stored the way IN (rim first, deep corner last): bots then
                        // "left" by walking to the far corner of the pit and hopping there. The way out goes from
                        // low to high (or, on flat ground, from the middle outwards): put them in that order.
                        if (nest.Route.Count > 1)
                        {
                            Vector3 Avg(List<(Vector3 pos, bool jump)> g) { Vector3 a = Vector3.zero; foreach (var w in g) a += w.pos; return a / g.Count; }
                            Vector3 first = Avg(nest.Route[0]), last = Avg(nest.Route[nest.Route.Count - 1]);
                            float fd = new Vector2(first.x - nest.Center.x, first.z - nest.Center.z).magnitude;
                            float ld = new Vector2(last.x - nest.Center.x, last.z - nest.Center.z).magnitude;
                            bool reverse = Math.Abs(first.y - last.y) > 0.3f ? first.y > last.y : fd > ld;
                            if (reverse) nest.Route.Reverse();
                            var rs = new System.Text.StringBuilder($"[bots] Egg Scramble: nest {nest.Team} way out{(reverse ? " (reversed)" : "")}:");
                            foreach (var g in nest.Route)
                            {
                                Vector3 a = Avg(g);
                                rs.Append($" ({a.x - nest.Center.x:0.0},{a.y - nest.Center.y:0.0},{a.z - nest.Center.z:0.0})");
                            }
                            MelonLogger.Msg(rs.ToString() + $" relative to its centre; pit floor y={box.min.y:0.0}");
                        }
                        _esNests.Add(nest);
                    }
                    if (_esNests.Count == 0) return;
                    _esBuilt = true;
                    var sb = new System.Text.StringBuilder($"[bots] Egg Scramble: {_esNests.Count} nest(s):");
                    foreach (var n in _esNests)
                    {
                        sb.Append($" team {n.Team} at ({n.Center.x:0},{n.Center.z:0}) {n.Box.size.x:0}x{n.Box.size.z:0} m, way out:");
                        foreach (var g in n.Route) { sb.Append($" [{g.Count}"); if (g.Exists(w => w.jump)) sb.Append(" jump"); sb.Append("]"); }
                        if (n.Route.Count == 0) sb.Append(" none");
                        sb.Append(';');
                    }
                    MelonLogger.Msg(sb.ToString());
                }
                // keep egg objects between scans, refresh their state
                var seen = new HashSet<IntPtr>();
                foreach (var co in UnityEngine.Object.FindObjectsOfType<CarryObject>())
                {
                    // the eggs are spawned by our server as network objects, not part of the level scene: no level check
                    if (co == null || !co.gameObject.activeInHierarchy) continue;
                    seen.Add(co.Pointer);
                    var e = _esEggs.Find(x => x.Co != null && x.Co.Pointer == co.Pointer);
                    if (e == null)
                    {
                        e = new Egg { Co = co, Net = co.GetComponentInParent<MPGNetObject>() ?? co.GetComponentInChildren<MPGNetObject>(), Home = co.transform.position };
                        try { var sv = co.GetComponentInParent<ScoreValue>() ?? co.GetComponentInChildren<ScoreValue>(); if (sv != null) e.Points = Math.Max(1, sv.PointsAmount); } catch { }
                        _esEggs.Add(e);
                    }
                }
                _esEggs.RemoveAll(e => e.Co == null || !seen.Contains(e.Co.Pointer) || e.Net == null);
                // Eggs that went over the edge (thrown, knocked, or dropped by a bean falling off) fell for ever here: the
                // log had them at y -180 000 by the end, still counted as "lying around". So the round never left its
                // collecting half (more than 3 lying around), two or three bots each kept running after every one of them,
                // off towards where they fell, which was Red's side: into Red's pit, where "already down in an enemy nest:
                // take one from here" emptied it (28 Oct). Now an egg below the pits' floor is gone (nobody goes for it), and
                // put back where it first lay, like the real game does.
                float fallY = float.MaxValue; foreach (var n in _esNests) fallY = Math.Min(fallY, n.Box.min.y);
                fallY = fallY == float.MaxValue ? -30f : fallY - 4f;
                foreach (var e in _esEggs)
                {
                    e.Pos = e.Co.transform.position;
                    e.Fallen = false;
                    if (e.Pos.y < fallY)
                    {
                        bool carried = false; try { carried = e.Co.IsBeingCarried; } catch { }
                        if (!carried && e.Pos.y < fallY - 15f) RespawnEgg(e);
                        else { e.Fallen = true; e.Carried = true; e.InNest = -1; e.NearNest = -1; continue; }       // (on its way down: nobody's to go for it)
                    }
                    try { e.Carried = e.Co.IsBeingCarried; } catch { e.Carried = false; }
                    e.InNest = -1; e.NearNest = -1;
                    foreach (var n in _esNests) if (InBoxXZ(n.Box, e.Pos, 0f)) { e.InNest = n.Team; break; }
                    // not in a nest but right by one (knocked out onto the rim or the stairs): not "the middle"
                    if (e.InNest < 0) foreach (var n in _esNests) if (InBoxXZ(n.Box, e.Pos, 5f)) { e.NearNest = n.Team; break; }
                }
                if (now >= _esNextLog)
                {
                    _esNextLog = now + 10f;
                    int free = 0, carried = 0; var per = new Dictionary<int, int>();
                    foreach (var e in _esEggs) { if (e.Carried) carried++; else if (e.InNest < 0) free++; else per[e.InNest] = (per.TryGetValue(e.InNest, out int k) ? k : 0) + 1; }
                    var sb = new System.Text.StringBuilder($"[bots] Egg Scramble: {_esEggs.Count} egg(s), {free} loose, {carried} carried;");
                    foreach (var kv in per) sb.Append($" nest {kv.Key}: {kv.Value};");
                    MelonLogger.Msg(sb.ToString());
                    // where the loose ones are and who's going for them (to see why eggs lie around untouched)
                    var lb = new System.Text.StringBuilder("[bots] loose eggs:");
                    int shown = 0;
                    foreach (var e in _esEggs)
                    {
                        if (e.Carried || e.InNest >= 0 || shown++ >= 12) continue;
                        int ch = 0; foreach (var o in _es.Values) if (o.Target == e && o.Mode == EsMode.Fetch) ch++;
                        lb.Append($" ({e.Pos.x:0},{e.Pos.y:0.0},{e.Pos.z:0}){(e.NearNest >= 0 ? " by nest " + e.NearNest : "")} {ch} going;");
                    }
                    if (shown > 0) MelonLogger.Msg(lb.ToString());
                    var mb = new System.Text.StringBuilder("[bots] modes:");
                    foreach (int t in new[] { 0, 1, 2 })
                    {
                        int nG = 0, nF = 0, nC = 0, nO = 0, nIn = 0, nJ = 0;
                        foreach (var o in _es.Values)
                        {
                            if (o.Team != t) continue;
                            switch (o.Mode) { case EsMode.Guard: nG++; break; case EsMode.Fetch: nF++; break; case EsMode.Carry: nC++; break; default: nO++; break; }
                            if (o.InNestSince >= 0f) nIn++;
                            if (o.NavPhase != NavNone) nJ++;
                        }
                        mb.Append($" team {t}: {nG} guarding, {nF} going for an egg, {nC} carrying, {nO} other, {nIn} getting out of a nest ({nJ} at a step);");
                    }
                    MelonLogger.Msg(mb.ToString());
                }
            }
            catch (Exception e) { MelonLogger.Warning("[bots] Egg Scramble scan: " + e.Message); _esNextScan = now + 3f; }
        }

        private static bool InBoxXZ(Bounds b, Vector3 p, float margin) =>
            p.x > b.min.x - margin && p.x < b.max.x + margin && p.z > b.min.z - margin && p.z < b.max.z + margin;

        private static Nest NestOf(int team) { foreach (var n in _esNests) if (n.Team == team) return n; return null; }

        private static void EggScrambleThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var carry = tasks.GetTask<MotorTaskCarry>();
            Vector3 p = b.Agent.transform.position;
            EggScrambleScan(now);
            if (!_esBuilt) return;
            LoadExits();
            RecordExits(now);
            NavBuild();                                                      // the nests' maps (EggNav.cs), a slice per physics step
            HazardTick(now);                                                 // the hammers (EggHazards.cs)
            PlanTeams(now);
            if (!_es.TryGetValue(b.NetId, out var s))
            {
                _es[b.NetId] = s = new EsState
                {
                    Raider = _rng.NextDouble() < 0.25, GoldHunter = _rng.NextDouble() < Tune("-fges_gold", 0.25f), WeavePhase = (float)_rng.NextDouble() * 6.28f, WeaveFreq = 1f + (float)_rng.NextDouble() * 1.5f,
                    NextHop = now + 1f + (float)_rng.NextDouble() * 4f, NextTackle = now + (float)_rng.NextDouble() * 2f, LastProgressAt = now
                };
            }
            if (s.Team < 0)
            {
                s.Team = Round.TeamOfPlaying(b.NetId);
            }
            // the job the team captain gave us (see EggTactics.cs)
            var role = RoleOf(s, b.NetId);
            if (role != s.Role) { s.Role = role; if (s.Mode == EsMode.Fetch || s.Mode == EsMode.Seek) s.Target = null; }
            s.Guard = role == EsRole.Defend;
            var home = NestOf(s.Team);
            bool carrying = false;
            try { carrying = b.Fgcc != null && b.Fgcc.IsCarrying; } catch { }
            NavMeasureJump(b, s, p, carrying);

            Vector3 move = Vector3.zero, goal = p;
            bool wantCarry = false;

            // got knocked loose / grabbed while carrying: go find another one
            if (s.Mode == EsMode.Carry && !carrying) { s.Mode = EsMode.Seek; s.Target = null; }
            if (carrying && s.Mode != EsMode.Carry) s.Mode = EsMode.Carry;
            // Nobody stands guard (real players don't): defenders play like everyone else, and drop everything to defend
            // when someone's actually at their nest (from most of the map; teammates only if they're right there).
            // Defenders (the captain's Defend job, one or two per team) answer a threat from most of the map. Everyone else
            // only helps when it's right on top of them (a carrier with our egg within 6 m, or someone in our nest while
            // we're in it too), and only for a few seconds, then goes back to work and won't be pulled in again for a
            // while. Before, any bot within 12 m of home joined in and stayed for as long as anyone was in the nest
            // (nearly always): every fetcher that brought an egg home turned into a guard, the nests filled with
            // "defenders", nobody went out and the loose eggs just lay there.
            bool defend = false;
            if (home != null && !carrying && NestThreat(s.Team, p, out var thr))
            {
                Vector3 toHome = home.Center - p; toHome.y = 0f;
                if (s.Guard) defend = toHome.magnitude < 35f;
                else
                {
                    Vector3 toThr = thr.Pos - p; toThr.y = 0f;
                    bool close = (thr.Carrying && toThr.magnitude < 6f) || (InBoxXZ(home.Box, p, 0f) && toThr.magnitude < 4f);
                    if (NestCrowd(home) >= 6) close = false;                     // a scrum already: one more body only makes it worse
                    if (now < s.HelpUntil) defend = true;
                    else if (s.HelpUntil > 0f) { s.HelpUntil = -1f; s.NoHelpBefore = now + 8f; }   // done helping
                    else if (close && now >= s.NoHelpBefore) { s.HelpUntil = now + 3.5f; defend = true; }
                }
            }
            else if (s.HelpUntil > 0f) { s.HelpUntil = -1f; s.NoHelpBefore = now + 4f; }
            if (defend && (s.Mode == EsMode.Seek || s.Mode == EsMode.Fetch)) { s.Mode = EsMode.Guard; s.Target = null; }
            if (!defend && s.Mode == EsMode.Guard) s.Mode = EsMode.Seek;

            switch (s.Mode)
            {
                case EsMode.Guard:
                {
                    if (home == null) { s.Mode = EsMode.Seek; break; }
                    goal = home.Center;
                    // someone stealing from us or prowling in our nest: go get them
                    if (NestThreat(s.Team, p, out var th))
                    {
                        goal = th.Pos;
                        Vector3 dt = th.Pos - p; dt.y = 0f;
                        // right on them but can't tackle yet (someone else has them, or catching breath): keep pressing in and
                        // bumping, like a player would, instead of standing next to them
                        if (dt.magnitude < 2.4f && (now < s.TackleCooldown || now < s.TackleUntil + 0.3f))
                            goal = th.Pos + Vector3.Cross(Vector3.up, dt.sqrMagnitude > 0.01f ? dt.normalized : Vector3.forward) * (Mathf.Sin(now * 3f + s.WeavePhase) * 1.2f);
                        // after shoving an empty-handed intruder, a breath before going at them again
                        if (dt.magnitude < 2.4f && now >= s.TackleUntil + (th.Carrying ? 0.3f : 0.8f + (float)_rng.NextDouble() * 0.7f))
                            StartTackle(s, th.Go, th.Pos, now, th.Carrying);
                    }
                    break;
                }
                case EsMode.Seek:
                case EsMode.Fetch:
                {
                    // (also re-pick if our egg dropped out of the egg list: its entry isn't kept up to date any more)
                    if (s.Target == null || now >= s.NextPick || s.Target.Co == null || s.Target.Carried || s.Target.InNest == s.Team || !_esEggs.Contains(s.Target))
                    {
                        s.Target = PickEgg(b, s, p);
                        s.NextPick = now + 1.5f + (float)_rng.NextDouble();
                        s.CarryAskSince = -1f;
                    }
                    if (s.Target == null) { goal = home != null ? home.Center : p; break; }   // nothing to take: hang around home
                    s.Mode = EsMode.Fetch;
                    // where the egg really is right now (the egg list's copy is up to half a second old, and a stale one
                    // sent bots to stand on the spot they were already on, their egg 30+ m away)
                    goal = s.Target.Pos; try { goal = s.Target.Co.transform.position; } catch { }
                    // Stealing from a nest that's already packed: don't jump in and add to the pile (nobody gets out
                    // then), wait on the rim for a gap, like a player would, and look for a better target meanwhile.
                    if (s.Target.InNest >= 0 && s.Target.InNest != s.Team)
                    {
                        var tn = NestOf(s.Target.InNest);
                        // only once we're actually near that nest: a bot across the map just keeps coming (it used to 'wait' right where it
                        // stood, in the middle of the arena, frozen)
                        bool packed = tn != null && !InBoxXZ(tn.Box, p, 0.5f) && InBoxXZ(tn.Box, p, 10f) && NestCrowd(tn) >= NestCap;
                        if (!packed) s.WaitSince = -1f;
                        else if (s.WaitSince < 0f) s.WaitSince = now;
                        if (packed && now - s.WaitSince < 2.5f + s.WeaveFreq)
                        {
                            goal = RimWaitSpot(tn, p, s);
                            if (s.NextPick > now + 0.8f) s.NextPick = now + 0.8f;
                        }
                        else if (packed)
                        {
                            // Waited and it's still a scrum: go do something else (another nest, a loose egg) instead of
                            // piling in. Jumping in anyway is how a dozen beans ended up in one pit where nobody could
                            // move, let alone climb out. Only if there's truly nothing else do we go in.
                            foreach (var e2 in _esEggs) if (e2.InNest == tn.Team && e2.Co != null) s.Avoid[e2.Co.Pointer] = now + 8f;
                            var alt = PickEgg(b, s, p);
                            s.WaitSince = -1f;
                            if (alt != null && alt.InNest != tn.Team)
                            {
                                s.Target = alt; s.NextPick = now + 2f; s.CarryAskSince = -1f;
                                goal = alt.Pos; try { goal = alt.Co.transform.position; } catch { }
                            }
                        }
                    }
                    // THE FIX: close enough to the EGG itself (where it really is), not to wherever we're walking. While
                    // waiting on a packed nest's rim the goal is the waiting spot, and "at the goal" counted as "at the
                    // egg": the game then picked up the egg down in the nest from the rim (or from anywhere, when the bot
                    // waited where it stood) and it flew across the map into the bot's hands.
                    Vector3 eggAt = p; try { eggAt = s.Target.Co.transform.position; } catch { }
                    Vector3 d = eggAt - p; float dUp = Mathf.Abs(d.y); d.y = 0f;
                    if (d.magnitude < 1.4f && dUp < 2f)
                    {
                        // close enough to pick it up. A server-run bean doesn't look for what to pick up by itself:
                        // tell the carry task which egg (like a player's client does).
                        wantCarry = true;
                        try
                        {
                            if (carry != null)
                            {
                                if (carry.carryTarget == null) carry.carryTarget = new CarryTarget();
                                carry.carryTarget._carryObjectMPGNetID = s.Target.Net.netID_;
                                Players.ReleaseClientOwned(s.Target.Net.netID_.m_NetworkID);
                            }
                        }
                        catch { }
                        if (s.CarryAskSince < 0f) s.CarryAskSince = now;
                        else if (now - s.CarryAskSince > 0.8f)
                        {
                            // didn't work: leave that egg alone a while, or we'd pick the same nearest egg again and stand on it
                            try { if (s.Target?.Co != null) s.Avoid[s.Target.Co.Pointer] = now + 6f; } catch { }
                            s.Target = null; s.CarryAskSince = -1f;
                        }
                    }
                    else s.CarryAskSince = -1f;
                    break;
                }
                case EsMode.Carry:
                {
                    wantCarry = true;
                    if (home == null) break;
                    // Drop it just inside, on the side we come in from: going right across or down into the pit only
                    // means climbing back out afterwards (the pits are round, so: a circle a little inside the nest's edge).
                    float inner = Math.Min(home.Box.extents.x, home.Box.extents.z);
                    Vector3 fromC = p - home.Center; fromC.y = 0f;
                    if (fromC.sqrMagnitude < 0.01f) fromC = MiddleDir(home);
                    s.DropSpot = home.Center + fromC.normalized * Math.Max(1f, inner - 2.2f); s.DropSpot.y = p.y;
                    goal = s.DropSpot;
                    // in the nest: let go, then head back out
                    if (fromC.magnitude < inner - 1.3f)
                    {
                        wantCarry = false;
                        s.Mode = EsMode.Leave; s.LeaveUntil = now + 0.6f; s.Target = null; s.DropSpot = Vector3.zero;
                    }
                    break;
                }
                case EsMode.Leave:
                {
                    // out of the nest: aim past the end of its way out, so the route is taken (aiming "towards the
                    // middle" pointed straight at the pit wall, and they walked into the corner forever)
                    if (home != null && home.Route.Count > 0) { var last = home.Route[home.Route.Count - 1]; goal = last[0].pos + MiddleDir(home) * 3f; }
                    else goal = home != null ? home.Center + MiddleDir(home) * (home.Box.extents.magnitude + 3f) : p;
                    if (now >= s.LeaveUntil) s.Mode = s.Guard ? EsMode.Guard : EsMode.Seek;
                    break;
                }
            }

            // Watchdog: a bot that hasn't moved a metre in 2.5 s (and isn't holding a tackle) is stuck on something: drop what
            // it was doing, wander off a couple of metres and choose again. Logged as [idle], to see what keeps doing it.
            {
                Vector3 im = p - s.IdleRef; im.y = 0f;
                if (im.magnitude > 1f || s.NavPhase != NavNone) { s.IdleRef = p; s.IdleSince = now; }
                else if (now - s.IdleSince > 2.5f)
                {
                    s.IdleRef = p; s.IdleSince = now;
                    if (now >= s.TackleUntil)
                    {
                        if (_idleLogs++ < 30)
                        {
                            Vector3 tg = s.Target?.Co != null ? s.Target.Co.transform.position - p : Vector3.zero, gl = goal - p;
                            MelonLogger.Msg($"[idle] bot {b.NetId} stood still 2.5 s: mode {s.Mode}, job {RoleOf(s, b.NetId)}, team {s.Team}, carrying {carrying}, in nest {(s.NavNest == -99 ? "none" : s.NavNest.ToString())}, " +
                                            $"target {(s.Target?.Co != null ? s.Target.Co.name : "none")} {tg.magnitude:0.0} m away, goal {gl.magnitude:0.0} m away, at {p}");
                        }
                        if (s.Target?.Co != null) s.Avoid[s.Target.Co.Pointer] = now + 6f;
                        s.Target = null; s.NextPick = 0f; s.DropSpot = Vector3.zero; s.CarryAskSince = -1f;
                        if (!carrying && s.Mode != EsMode.Guard) s.Mode = EsMode.Seek;
                        float wa = (float)_rng.NextDouble() * 6.28f;
                        s.WanderGoal = p + new Vector3(Mathf.Cos(wa), 0f, Mathf.Sin(wa)) * 4f;
                        s.WanderUntil = now + 1.5f;
                        if (now >= b.JumpUntil + 0.3f) b.JumpUntil = now + 0.2f;
                    }
                }
                if (now < s.WanderUntil) goal = s.WanderGoal;
            }

            // Inside a nest (ours after a drop, or someone else's on a raid) and heading somewhere outside it: take the
            // nest's way out. Walking straight at the goal just faceplanted the pit wall.
            Nest inNest = null;
            foreach (var n in _esNests) if (InBoxXZ(n.Box, p, 0.5f)) { inNest = n; break; }
            // The nest's own map (EggNav.cs): the way out, or the way up to something above us inside it (an egg on a
            // step). The recorded climbs and the level's waypoints below are only for when there's no map (yet).
            bool navved = false;
            if (inNest != null)
            {
                bool goingOut = !InBoxXZ(inNest.Box, goal, -0.5f);
                if (goingOut || NavTargetAbove(inNest, p, goal))
                    navved = NestNav(b, s, inNest, p, now, carrying, goal, goingOut, ref goal);
                if (!navved) NavClear(s);
                NavStuckDiag(b, s, inNest, p, now, carrying, goingOut, navved);
            }
            else { if (s.NavNest != -99) { NavClear(s); s.NavNest = -99; } s.InNestSince = -1f; }
            if (navved) { s.LeaveNest = -99; }
            else if (inNest != null && !InBoxXZ(inNest.Box, goal, -0.5f) && FollowRecordedExit(b, s, inNest, p, now, ref goal)) { s.LeaveNest = -99; }
            else if (inNest != null && inNest.Route.Count > 0 && !InBoxXZ(inNest.Box, goal, -0.5f))
            {
                if (s.LeaveNest != inNest.Team)
                {
                    s.LeaveNest = inNest.Team; s.LeaveStep = 0;
                    s.LeavePick = new int[inNest.Route.Count];
                    // one waypoint per group, chained: each the closest to the previous one (the groups hold
                    // alternatives in different places, and a random pick sent bots from the block straight at a
                    // point out on the arena floor, over a 2.6 m wall)
                    s.LeavePick[0] = _rng.Next(inNest.Route[0].Count);
                    for (int g = 1; g < s.LeavePick.Length; g++)
                    {
                        Vector3 prev = inNest.Route[g - 1][s.LeavePick[g - 1]].pos; float bd2 = float.MaxValue;
                        for (int k = 0; k < inNest.Route[g].Count; k++)
                        {
                            Vector3 dd = inNest.Route[g][k].pos - prev; dd.y = 0f;
                            if (dd.sqrMagnitude < bd2) { bd2 = dd.sqrMagnitude; s.LeavePick[g] = k; }
                        }
                    }
                    // start at the bottom, skipping the steps we're already standing above (half way up)
                    s.LeaveStep = 0;
                    while (s.LeaveStep < inNest.Route.Count - 1 && inNest.Route[s.LeaveStep][s.LeavePick[s.LeaveStep]].pos.y - 0.8f < p.y - 0.3f) s.LeaveStep++;
                    s.LeaveStepAt = now; s.LeaveBest = float.MaxValue; s.ClimbTries = 0; s.RunUpUntil = 0f;
                }
                if (s.LeaveStep < inNest.Route.Count)
                {
                    var wp = inNest.Route[s.LeaveStep][s.LeavePick[s.LeaveStep]];
                    Vector3 d = wp.pos - p; d.y = 0f;
                    if (now >= _esNextRouteLog)
                    {
                        _esNextRouteLog = now + 2f;
                        Vector3 c = inNest.Center;
                        MelonLogger.Msg($"[bots] bot {b.NetId} leaving nest {inNest.Team}: step {s.LeaveStep + 1}/{inNest.Route.Count}, at ({p.x - c.x:0.0},{p.y - c.y:0.0},{p.z - c.z:0.0}), " +
                                        $"heading for ({wp.pos.x - c.x:0.0},{wp.pos.y - c.y:0.0},{wp.pos.z - c.z:0.0}), {d.magnitude:0.0} m, mode {s.Mode}");
                    }
                    // reached it (or got above it by jumping): next one
                    // The waypoints float ~0.8 m above the surface they mark (block top, second step, rim), and the pit
                    // floor runs under some of them: being right UNDER a waypoint isn't being there. The log had bots
                    // "reach" the second step from the floor below it, then try to jump from the block straight to
                    // the rim, 2.6 m up. Count a waypoint only once we stand on its level.
                    float hd = d.magnitude, up = (wp.pos.y - 0.8f) - p.y;
                    if (hd < 1.6f && up < 0.5f || (up < 0.3f && hd < 2.5f)) { s.LeaveStep++; s.LeaveStepAt = now; s.LeaveBest = float.MaxValue; s.RunUpUntil = 0f; }
                    else
                    {
                        // The log showed it: the step block's top is ~2 m above the pit floor. Jumping while standing
                        // against its face never gets a bean up; a RUNNING jump does (the game's own bot had jump
                        // zones for exactly that). So: run at it and jump ~2.8 m out; if we end up stuck against the
                        // face, back off a couple of metres for a run-up and go again.
                        Vector3 toWp = d / hd;
                        if (now < s.RunUpUntil) goal = p - toWp * 3f;
                        else
                        {
                            goal = wp.pos;
                            // The steps run round the pit along its wall. A straight line between two of them cuts
                            // across the pit and walks us off the edge back to the floor. While both we and the
                            // waypoint are inside the pit, go round the wall instead: aim ~25 degrees further round
                            // the circle, at the waypoint's distance from the centre.
                            Vector3 rc = p - inNest.Center, rw = wp.pos - inNest.Center; rc.y = 0f; rw.y = 0f;
                            float pitR = Math.Min(inNest.Box.extents.x, inNest.Box.extents.z) + 1f;
                            if (rc.magnitude < pitR && rw.magnitude < pitR && rc.magnitude > 1f && rw.magnitude > 1f)
                            {
                                float a0 = Mathf.Atan2(rc.z, rc.x), a1 = Mathf.Atan2(rw.z, rw.x);
                                float da = Mathf.DeltaAngle(a0 * Mathf.Rad2Deg, a1 * Mathf.Rad2Deg);
                                if (Math.Abs(da) > 20f)
                                {
                                    float a = (a0 * Mathf.Rad2Deg + Mathf.Clamp(da, -25f, 25f)) * Mathf.Deg2Rad;
                                    float r = Mathf.Lerp(rc.magnitude, rw.magnitude, 0.5f);
                                    goal = inNest.Center + new Vector3(Mathf.Cos(a) * r, 0f, Mathf.Sin(a) * r);
                                }
                            }
                            if (up > 0.4f && hd < 3.2f && hd > 1.2f && now >= b.JumpUntil + 0.6f && now >= s.NextClimbJump)
                            { b.JumpUntil = now + 0.3f; s.NextClimbJump = now + 1.2f; }
                            else if (wp.jump && hd < 2.2f && now >= b.JumpUntil + 0.4f) b.JumpUntil = now + 0.25f;
                        }
                        if (hd < s.LeaveBest - 0.3f) { s.LeaveBest = hd; s.LeaveStepAt = now; }
                        bool stuck = now - s.LeaveStepAt > 0.8f;
                        if (stuck && now >= s.RunUpUntil + 0.8f)
                        {
                            if (up > 0.4f && hd < 3.5f) { s.RunUpUntil = now + 0.55f; s.LeaveBest = float.MaxValue; s.LeaveStepAt = now; s.ClimbTries++; }
                            else if (now >= b.JumpUntil + 0.4f) b.JumpUntil = now + 0.25f;
                        }
                        // really can't make it: start the whole way out over (maybe from another waypoint)
                        if (s.ClimbTries > 5 || now - s.LeaveStepAt > 6f) { s.LeaveNest = -99; s.ClimbTries = 0; }
                    }
                }
            }
            else if (inNest == null) s.LeaveNest = -99;
            if (inNest == null)
            {
                // just made it out on a learned way: that way works
                if (s.ExitNest != -99 && _exits.TryGetValue(s.ExitNest, out var wonWays) && s.ExitWay >= 0 && s.ExitWay < wonWays.Count) wonWays[s.ExitWay].Wins++;
                s.ExitNest = -99;                                     // next climb: choose a way again
            }

            // a hammer's sweep in the way: go round it (EggHazards.cs)
            if (!navved) HazardSteer(b, s, p, now, carrying, ref goal);

            // stuck on something out in the arena (the rollers, a post): detour round it for a moment, until the
            // straight way to the goal is clear again
            if (navved) s.DetourUntil = 0f;
            if (now < s.DetourUntil)
            {
                Vector3 tg = goal - p; tg.y = 0f;
                float clearNeed = Mathf.Min(tg.magnitude, 6f);
                if (now > s.DetourUntil - 1.2f && tg.sqrMagnitude > 0.01f && FreeDist(p, tg.normalized, clearNeed) >= clearNeed - 0.05f) s.DetourUntil = 0f;
                else goal = s.Detour;
            }

            // steer
            Vector3 to = goal - p; to.y = 0f;
            float dist = to.magnitude;
            if (dist > 0.3f) move = to / dist;
            if (dist > 5f && !navved) move += Vector3.Cross(Vector3.up, move) * Mathf.Sin(now * s.WeaveFreq + s.WeavePhase) * 0.35f;   // nobody runs a laser line (except at a step)
            if (s.Mode == EsMode.Guard && dist < 1f) move *= 0.3f;

            // Look where we're going BEFORE running into it (the bumpers between the middle and the nests). Something
            // low in the way (knee-high ray blocked, chest-high clear): jump it as we get there. Something tall: steer
            // round it now, picking the nearest open heading either side. Not in a pit: the recorded way out does that.
            if (inNest == null && dist > 1.2f && move.sqrMagnitude > 0.01f)
            {
                if (now >= s.NextAvoid)
                {
                    s.NextAvoid = now + 0.15f;
                    Vector3 fwd = move.normalized;
                    float look = Math.Min(dist, 3f);
                    float knee = FreeDistAt(p, fwd, look, 0.35f), chest = FreeDistAt(p, fwd, look, 1.0f);
                    s.AvoidJump = false;
                    if (knee < look - 0.05f)
                    {
                        if (chest >= look - 0.05f) s.AvoidJump = knee < 1.4f;       // low: hop it when close
                        else
                        {
                            // tall: nearest open heading, trying our usual side first
                            float baseAng = Mathf.Atan2(fwd.z, fwd.x);
                            bool found = false;
                            foreach (float step in new[] { 25f, 50f, 75f, 100f, 130f })
                            {
                                foreach (float sgn in new[] { s.AvoidSide, -s.AvoidSide })
                                {
                                    float a = baseAng + sgn * step * Mathf.Deg2Rad;
                                    Vector3 dv = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
                                    float need = Math.Min(look, 2.2f);
                                    if (FreeDistAt(p, dv, need, 0.35f) >= need - 0.05f && FreeDistAt(p, dv, need, 1.0f) >= need - 0.05f)
                                    { s.AvoidDir = dv; s.AvoidUntil = now + 0.45f; s.AvoidSide = sgn; found = true; break; }
                                }
                                if (found) break;
                            }
                        }
                    }
                }
                if (now < s.AvoidUntil) move = s.AvoidDir;
                if (s.AvoidJump && now >= b.JumpUntil + 0.5f) { b.JumpUntil = now + 0.3f; s.AvoidJump = false; }
            }

            // not getting closer for a while (nest rim, a crowd): hop and step aside (not in a nest on its map: that does its own)
            if (dist < s.LastDist - 0.4f || dist < 1.2f || navved) { s.LastDist = dist; s.LastProgressAt = now; }
            else if (now - s.LastProgressAt > 1.0f && now >= s.UnstickUntil && now >= s.DetourUntil)
            {
                // first try: hop (a step, a ledge). Still stuck after that: go round, a different side each time.
                s.UnstickUntil = now + 0.5f; s.UnstickSide = s.DetourSide; s.LastProgressAt = now; s.LastDist = dist;
                if (now >= b.JumpUntil + 0.4f) b.JumpUntil = now + 0.2f;
                if (dist > 1.5f && to.sqrMagnitude > 0.01f)
                {
                    // Look all round (16 directions) and take the open one closest to where we want to go. Inside
                    // a curved bumper, left and right are walled in too: the open way can be backwards, and that's
                    // fine, we come round it from outside. (Only looking 45 degrees left/right kept them in the cup.)
                    Vector3 dir = to.normalized;
                    float goalAng = Mathf.Atan2(dir.z, dir.x);
                    Vector3 bestDir = -dir; float bestFree = 0f, bestScore = float.MaxValue;
                    for (int k = 0; k < 16; k++)
                    {
                        float a = goalAng + k * Mathf.PI / 8f;
                        Vector3 dv = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
                        float off = Math.Abs(Mathf.DeltaAngle(0f, k * 22.5f));
                        if (off < 30f) continue;                                   // straight ahead is what's blocked
                        float free = FreeDist(p, dv, 6f);
                        float sideSign = Mathf.Sign(Mathf.DeltaAngle(0f, k * 22.5f));
                        float score = free >= 3f ? off + (sideSign == s.DetourSide ? 0f : 10f) : 1000f - free * 10f;
                        if (score < bestScore) { bestScore = score; bestDir = dv; bestFree = free; s.DetourSide = sideSign; }
                    }
                    s.Detour = p + bestDir * Mathf.Clamp(bestFree - 0.8f, 1.5f, 4.5f);
                    s.DetourUntil = now + 1.8f;
                }
            }
            if (now < s.UnstickUntil && !navved) move += Vector3.Cross(Vector3.up, move.sqrMagnitude > 0.01f ? move.normalized : Vector3.forward) * s.UnstickSide * 0.8f;
            if (Math.Abs(s.LastDist - dist) > 3f) s.LastDist = dist;   // new goal

            // inside any nest and not carrying: the rim needs jumping over
            if (!carrying && !navved) foreach (var n in _esNests)
                if (InBoxXZ(n.Box, p, 0f) && now >= b.JumpUntil + 0.5f && _rng.NextDouble() < 0.08) { b.JumpUntil = now + 0.2f; break; }

            // tackle a carrier from another team running past (guards always look, others now and then)
            if (now >= s.NextTackle)
            {
                s.NextTackle = now + 1f;
                // an enemy carrying an egg close by: guards always go for it, the rest only sometimes (more often next to
                // our own nest, that's probably our egg). Everyone jumping every carrier is what turned the nests
                // into a grab pile nobody could get out of.
                if (!carrying && s.NavPhase < NavRun && EnemyCarrierNearAny(s.Team, p, s.Guard ? 3f : 2.5f, out var cw))
                {
                    var hn = NestOf(s.Team);
                    bool ours = hn != null && InBoxXZ(hn.Box, cw.Pos, 10f);
                    if (s.Guard || _rng.NextDouble() < (ours ? 0.6 : 0.25))
                        StartTackle(s, cw.Go, cw.Pos, now, true);
                }
            }
            // a tackle that's over: let the target breathe (nobody grabs them for a moment, so they can actually get
            // out), and this bot doesn't go straight for the next one either
            if (s.TackleGo != null && now >= s.TackleUntil)
            {
                _tackleClaims[s.TackleGo.Pointer] = (0u, now + (s.TackleForEgg ? 3f : 1.5f));
                s.TackleCooldown = now + 2.5f + (float)_rng.NextDouble() * 1.5f;
                s.TackleGo = null;
            }
            // A tackle isn't a tap: grab and HOLD, keep pushing into them, until the grab ends with the shove that
            // pops the egg out of their arms. Follow them while holding (their position is refreshed every few
            // frames), and let go early only if they've already lost the egg or got away.
            if (now < s.TackleUntil && s.TackleGo != null)
            {
                foreach (var bn in _beans) if (bn.Go != null && bn.Go.Pointer == s.TackleGo.Pointer) { s.TackleAt = bn.Pos; if (s.TackleForEgg && !bn.Carrying && now > s.TackleStart + 0.6f) s.TackleUntil = now; break; }
                Vector3 t = s.TackleAt - p; t.y = 0f;
                if (t.magnitude > 4f) s.TackleUntil = now;                       // got away
                else
                {
                    if (t.sqrMagnitude > 0.01f) move = t.normalized;            // keep driving into them
                    b.GrabGo = s.TackleGo; b.GrabAt = s.TackleAt + Vector3.up * 0.9f; b.GrabUntil = now + 0.1f;
                    // what the grab actually does, for the first few tackles (is it held, or stuck reaching?)
                    if (_grabDiag > 0 && now >= _nextGrabDiag)
                    {
                        _nextGrabDiag = now + 0.4f; _grabDiag--;
                        try
                        {
                            string snap = new NetMotorAgentStateSnapshot(Time.time, b.Agent, false).ToString();
                            MelonLogger.Msg($"[bots] tackle diag: bot {b.NetId} on '{s.TackleGo.name}' {t.magnitude:0.0} m, {now - s.TackleStart:0.0} s in: {snap}");
                        }
                        catch (Exception ex) { MelonLogger.Msg("[bots] tackle diag: " + ex.Message); _grabDiag = 0; }
                    }
                }
            }

            // Keep off the lines where someone is taking a run-up at a step in a nest (EggNav.cs): walking across one is
            // what ruins their jump, and a few bodies standing at the foot of a step jammed whole nests before.
            if (s.NavPhase == NavNone) NavKeepOffLanes(b, p, ref move);

            // a little elbow room (not while running at a step: that line has to stay straight)
            for (int c = 0; c < _crowdPos.Count && s.NavPhase < NavRun; c++)
            {
                if (_crowdId[c] == b.NetId) continue;
                Vector3 d = p - _crowdPos[c]; d.y = 0f;
                float dd = d.magnitude;
                if (dd > 0.01f && dd < 0.9f) move += d / dd * (0.9f - dd) * 0.3f;
            }
            if (move.sqrMagnitude > 1f) move.Normalize();

            // hops (now and then, like players do; not while finding the way out of a nest, a random hop there spoils a climb)
            if (now >= s.NextHop && !navved)
            {
                s.NextHop = now + 2f + (float)_rng.NextDouble() * 4f;
                if (_rng.NextDouble() < 0.3 && now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.15f;
            }

            if (carry != null)
            {
                if (!wantCarry && carry.isRequested) { try { carry.carryTarget?.Clear(); } catch { } }
                carry.isRequested = wantCarry;
            }
            // the random "tap a nearby bean" grab: not in or around the nests, that's where everyone's trying to get out
            bool nearNest = false;
            foreach (var n in _esNests) if (InBoxXZ(n.Box, p, 3f)) { nearNest = true; break; }
            TickGrab(b, tasks, p, now, ref move, !carrying && !nearNest);
            StillDiag(b, s, p, now, move, carrying, goal);
            if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
            // No jumping while grabbing someone: a jump (a random hop, a stuck-hop, a climb jump) broke the hold and the
            // bot let go of whoever it had.
            bool grabbing = now < s.TackleUntil || b.GrabPressed;
            if (jump != null) jump.isRequested = now < b.JumpUntil && !grabbing;
            if (grabbing && b.JumpUntil > now) b.JumpUntil = now;
        }

        // how far we can walk in a direction before hitting something solid at body height (beans and eggs don't count)
        private static float FreeDistAt(Vector3 p, Vector3 dir, float max, float height)
        {
            float best = max;
            foreach (var h in Physics.RaycastAll(p + Vector3.up * height, dir, max, -1, QueryTriggerInteraction.Ignore))
            {
                if (h.collider == null || h.distance >= best || h.normal.y > 0.7f) continue;
                if (Players.IsBean(h.collider) || h.collider.GetComponentInParent<CarryObject>() != null) continue;
                best = h.distance;
            }
            return best;
        }

        private static float FreeDist(Vector3 p, Vector3 dir, float max)
        {
            // knee height and chest height: a low bumper slips under a single chest-high ray
            float best = max;
            foreach (float hgt in new[] { 0.35f, 0.9f })
                foreach (var h in Physics.RaycastAll(p + Vector3.up * hgt, dir, max, -1, QueryTriggerInteraction.Ignore))
                {
                    if (h.collider == null || h.distance >= best) continue;
                    if (h.normal.y > 0.7f) continue;                                // a slope we can walk up, not a wall
                    if (Players.IsBean(h.collider) || h.collider.GetComponentInParent<CarryObject>() != null) continue;
                    best = h.distance;
                }
            return best;
        }

        private static int _idleLogs, _stillLogs;
        // Diagnostic: ANY bot that's stood (moved under half a metre) for 3 s, whatever the reason, and what it's doing:
        // its mode, the input we give it, what its body is doing, tackles and grabs. Once per standstill.
        private static void StillDiag(Bot b, EsState s, Vector3 p, float now, Vector3 move, bool carrying, Vector3 goal)
        {
            Vector3 d = p - s.StillRef; d.y = 0f;
            if (d.magnitude > 0.5f) { s.StillRef = p; s.StillSince = now; s.StillLogged = false; return; }
            if (s.StillLogged || now - s.StillSince < 3f || _stillLogs >= 40) return;
            s.StillLogged = true; _stillLogs++;
            string body = "?";
            try { var rb = b.Agent.GetComponentInParent<Rigidbody>() ?? b.Agent.GetComponentInChildren<Rigidbody>(); if (rb != null) body = $"vel {rb.velocity.magnitude:0.0} kin {rb.isKinematic}"; } catch { }
            string state = "?";
            try { state = new NetMotorAgentStateSnapshot(Time.time, b.Agent, false).ToString(); } catch { }
            Vector3 gl = goal - p; gl.y = 0f;
            MelonLogger.Msg($"[still] bot {b.NetId} has stood 3 s at {p}: mode {s.Mode}, carrying {carrying}, input {move.magnitude:0.00}, goal {gl.magnitude:0.0} m, " +
                            $"tackling {(now < s.TackleUntil ? (s.TackleGo != null ? s.TackleGo.name : "?") : "no")}, grab button {b.GrabPressed}, body {body} | {state}");
        }
        private static bool Avoided(EsState s, Egg e)
        {
            try { return e.Co != null && s.Avoid.TryGetValue(e.Co.Pointer, out float until) && Time.realtimeSinceStartup < until; }
            catch { return false; }
        }

        private static int _grabDiag = 12; private static float _nextGrabDiag;
        // who's on whom: one tackler per target at a time, and a short grace after a tackle (by = 0) when nobody may
        private static readonly Dictionary<IntPtr, (uint by, float until)> _tackleClaims = new Dictionary<IntPtr, (uint, float)>();

        private static void StartTackle(EsState s, GameObject go, Vector3 at, float now, bool forEgg)
        {
            if (now < s.TackleUntil || now < s.TackleCooldown || go == null) return;   // already on someone / catching breath
            if (_tackleClaims.TryGetValue(go.Pointer, out var cl) && now < cl.until) return;   // someone's on them, or they just got done
            if (_tackleClaims.Count > 200) _tackleClaims.Clear();
            _tackleClaims[go.Pointer] = (1u, now + 2.5f);
            s.TackleGo = go; s.TackleAt = at; s.TackleStart = now; s.TackleForEgg = forEgg;
            s.TackleUntil = now + 1.3f + (float)_rng.NextDouble() * 0.9f;      // hold for the full grab, about 1.3-2.2 s
        }

        // from a nest towards the middle of the arena (where the nests' centres average out)
        private static Vector3 MiddleDir(Nest from)
        {
            Vector3 c = Vector3.zero; foreach (var n in _esNests) c += n.Center; c /= _esNests.Count;
            Vector3 d = c - from.Center; d.y = 0f;
            return d.sqrMagnitude > 0.01f ? d.normalized : Vector3.forward;
        }

        // Which egg to go for: close ones, golden ones, ones nobody else is after. Taking from another team's nest
        // costs more unless we're behind (or this bot is a raider).
        // Which egg to go for, by job: fetchers take loose eggs from the middle (raid only once it's empty), raiders go
        // for the nest the captain picked (golden eggs first), and nobody piles onto an egg someone else is after.
        // A spot on a nest's rim to wait for a gap: the nearest one round the rim (each bot a bit off to its own side,
        // so they don't stack up) that's well clear of the ways out, so the waiters never stand where the carriers
        // come up the stairs and over the top.
        private static Vector3 RimWaitSpot(Nest tn, Vector3 p, EsState s)
        {
            Vector3 away = p - tn.Center; away.y = 0f;
            if (away.sqrMagnitude < 0.01f) away = Vector3.forward;
            // own little offset (about ±20°), drifting slowly back and forth along the rim so a waiter paces, not stands
            float baseA = Mathf.Atan2(away.z, away.x) + (s.WeavePhase - 3.14f) * 0.12f + Mathf.Sin(Time.realtimeSinceStartup * 0.9f + s.WeavePhase) * 0.5f;
            Vector3 ext = tn.Box.extents;
            float r = Mathf.Max(ext.x, ext.z) + 1.2f;
            _exits.TryGetValue(tn.Team, out var ways);
            Vector3 fallback = tn.Center + away.normalized * (r + 2f);            // no good spot: just outside the rim, our side (never 'where we stand')
            for (int i = 0; i < 15; i++)
            {
                // 0, +24°, -24°, +48°, -48°, ... all the way round
                float a = baseA + ((i + 1) / 2) * 0.42f * (i % 2 == 0 ? 1f : -1f);
                Vector3 spot = tn.Center + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * r;
                // only somewhere you can actually stand on the arena side: not round the back by the net, not off the
                // edge, roughly at the height we're at now
                Vector3 sd = spot - tn.Center; sd.y = 0f;
                if (Vector3.Dot(sd.normalized, MiddleDir(tn)) < -0.1f) continue;
                if (!Physics.Raycast(new Vector3(spot.x, p.y + 3f, spot.z), Vector3.down, out var fh, 6f, -1, QueryTriggerInteraction.Ignore)
                    || fh.normal.y < 0.7f || Mathf.Abs(fh.point.y - p.y) > 1.2f) continue;
                spot.y = fh.point.y;
                if (ways == null) return spot;
                bool clear = true;
                foreach (var w in ways)
                {
                    for (int k = w.Pts.Count / 3; k < w.Pts.Count && clear; k++)
                    {
                        Vector3 dd = w.Pts[k] - spot; dd.y = 0f;
                        if (dd.magnitude < (k == w.Pts.Count - 1 ? 4f : 3f)) clear = false;   // the top of the stairs: give it room
                    }
                    if (!clear) break;
                }
                if (clear) return spot;
            }
            return fallback;
        }

        // is anyone (any team) carrying an egg in or right by this nest?
        private static bool CarrierAt(Nest n)
        {
            foreach (var bn in _beans) if (bn.Carrying && InBoxXZ(n.Box, bn.Pos, 1f)) return true;
            return false;
        }

        // how many beans (any team) are down in a nest's pit right now, and how many make it "packed" (-fges_nestcap)
        private static float NestCap => Tune("-fges_nestcap", 4f);
        private static int NestCrowd(Nest n)
        {
            int c = 0;
            foreach (var bn in _beans) if (InBoxXZ(n.Box, bn.Pos, -0.3f)) c++;
            return c;
        }

        private static Egg PickEgg(Bot b, EsState s, Vector3 p)
        {
            int target = RaidTargetOf(s.Team);
            // Already down in an enemy nest: we got in, so take an egg from HERE. (Re-picking used to count this bot
            // in the crowd, decide the nest was "packed" and climb back out to raid another one, empty-handed. A job
            // change to fetching mid-raid did the same.)
            Nest here = null;
            foreach (var n in _esNests) if (n.Team != s.Team && InBoxXZ(n.Box, p, 0.5f)) { here = n; break; }
            if (here != null)
            {
                Egg pickHere = null; float hereScore = float.MaxValue;
                foreach (var e in _esEggs)
                {
                    if (e.Carried || e.InNest != here.Team || Avoided(s, e)) continue;
                    Vector3 d = e.Pos - p; d.y = 0f;
                    float score = d.magnitude + (float)_rng.NextDouble() * 1.5f;
                    if (e.Points > 1) score += s.GoldHunter ? -6f : 4f;              // gold hunters want the golden one, the rest a plain one
                    foreach (var o in _es.Values) if (o != s && o.Target == e) score += 3f;
                    if (score < hereScore) { hereScore = score; pickHere = e; }
                }
                if (pickHere != null) return pickHere;
            }
            // the last-placed team (if it's below us): robbing it gains nothing, it's only a last resort
            int lastTeam = LastPlacedBelow(s.Team);
            // the captain's target is packed: this bot steals from another enemy nest instead (if there's one with eggs)
            var tnest = target >= 0 ? NestOf(target) : null;
            if (tnest != null && s.Role == EsRole.Raid && NestCrowd(tnest) >= NestCap)
            {
                int alt = -1, altCrowd = int.MaxValue;
                foreach (var n in _esNests)
                {
                    if (n.Team == s.Team || n.Team == target || n.Team == lastTeam) continue;   // not onto the team going out
                    bool hasEggs = false; foreach (var e in _esEggs) if (!e.Carried && e.InNest == n.Team) { hasEggs = true; break; }
                    int c = NestCrowd(n);
                    if (hasEggs && c < altCrowd) { altCrowd = c; alt = n.Team; }
                }
                if (alt >= 0 && altCrowd < NestCap) target = alt;
            }
            // target nest a real scrum and no better nest: loose eggs first (there are always a few lying around then)
            bool scrum = tnest != null && s.Role == EsRole.Raid && target == tnest.Team && NestCrowd(tnest) >= NestCap + 2;
            Egg Best(Func<Egg, bool> ok, float goldBonus, int maxChasers = 2)
            {
                Egg pick = null; float pickScore = float.MaxValue;
                foreach (var e in _esEggs)
                {
                    if (e.Carried || e.InNest == s.Team || !ok(e) || Avoided(s, e)) continue;
                    // a loose egg two others are already running for: leave it to them (ten bots on three stray eggs
                    // made a mob, and the mob looked like an attack on whatever nest they lay next to)
                    if (e.InNest < 0) { int chasers = 0; foreach (var o in _es.Values) if (o != s && o.Target == e) chasers++; if (chasers >= maxChasers) continue; }
                    Vector3 d = e.Pos - p; d.y = 0f;
                    float score = d.magnitude - (e.Points > 1 ? goldBonus : 0f) + (float)_rng.NextDouble() * 3f;
                    // eggs down a crowded pit cost more (it's slow to get in and out of a scrum)
                    if (e.InNest >= 0 && e.InNest != s.Team) { var en = NestOf(e.InNest); if (en != null) score += NestCrowd(en) * 1.5f; }
                    foreach (var o in _es.Values) if (o != s && o.Target == e) score += 4f;
                    if (score < pickScore) { pickScore = score; pick = e; }
                }
                return pick;
            }
            // 25% of raiders are gold hunters: they go after a golden egg in any enemy nest (the captain's target first)
            if (s.Role == EsRole.Raid && s.GoldHunter)
            {
                var gold = Best(e => e.InNest == target && e.Points > 1, 0f) ?? Best(e => e.InNest >= 0 && e.InNest != lastTeam && e.Points > 1, 0f);
                if (gold != null) return gold;
            }
            // the other raiders leave the golden ones alone: plain eggs, brought home (a golden one only if that's all there is)
            if (s.Role == EsRole.Raid && scrum)
            {
                var looseOne = Best(e => e.InNest < 0, 4f);
                if (looseOne != null) return looseOne;
            }
            if (s.Role == EsRole.Raid)
                return Best(e => e.InNest == target && e.Points <= 1, 0f) ?? Best(e => e.InNest >= 0 && e.InNest != lastTeam && e.Points <= 1, 0f)
                    ?? Best(e => e.InNest >= 0 && e.InNest != lastTeam, 0f) ?? Best(e => e.InNest < 0, 4f) ?? Best(e => e.InNest >= 0, 0f);
            // Collecting: an egg lying around, the nearest nobody else has; all taken, still one lying around (a third
            // runner is fine, it may get knocked out of someone's hands). Only with nothing lying around at all: a nest.
            return Best(e => e.InNest < 0, 4f) ?? (_esCollect ? Best(e => e.InNest < 0, 4f, 3) : null)
                ?? Best(e => e.InNest == target, 6f) ?? Best(e => e.InNest >= 0 && e.InNest != lastTeam, 6f)
                ?? Best(e => e.InNest >= 0, 6f);
        }

        // an enemy bot carrying an egg within reach
        private static bool EnemyCarrierNear(Bot b, int team, Vector3 p, float r, out GameObject go, out Vector3 at)
        {
            go = null; at = Vector3.zero; float bestD = r * r;
            foreach (var o in _bots.Values)
            {
                if (o == b || o.Agent == null || o.Fgcc == null) continue;
                if (!_es.TryGetValue(o.NetId, out var os) || os.Team == team || os.Team < 0) continue;
                bool c; try { c = o.Fgcc.IsCarrying; } catch { c = false; }
                if (!c) continue;
                Vector3 q = o.Agent.transform.position, d = q - p; d.y = 0f;
                if (d.sqrMagnitude < bestD) { bestD = d.sqrMagnitude; go = o.Fgcc.gameObject; at = q; }
            }
            return go != null;
        }
    }
}
