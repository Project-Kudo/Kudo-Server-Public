// Our Fall Ball brain (the game has no bot for it).
//
// The level (FallGuy_FallBall_5): a flat pitch, y 93.2, x -17.8..17.8 between the sloped crash pads, z -50..50 between
// the goal lines. Behind each line a goal pit: a ball that drops in lands in a ScoreAwarder trigger and scores for that
// trigger's team (zone 1, z < -50, scores for team 0; zone 2, z > 50, for team 1: read from the level, not assumed). Two
// balls (PB_FallBall_Ball, r 3 m, ScoreValue 1 point) start at (0, 96.3, -7.5) and (0, 96.3, 7.5); more can be dropped in
// from above the middle during the round, so balls are looked up again every half second.
//
// v2 (19 Nov, after the first test: score 2-0 so the round itself works, but they all followed each other in a straight
// line to the ball, nobody stayed back to defend, nobody dived into a ball coming at them, and sometimes they didn't move
// at all):
//   - per team, a plan every 0.35 s: each ball gets at most 3 chasers (the nearest attackers, a bit of stickiness), and
//     the chasers of a ball come at it from different sides (approach slots -36/0/+36 degrees, narrowing to a quarter of
//     that at contact, so they push side by side, not in a queue); the attackers left over support: wide of the ball,
//     some up-field for the rebound, the rest covering behind it;
//   - defenders hold lanes across our half (left / middle / right, 13-18 m out) and only step out for a ball that gets
//     into our third (the nearest one per ball), clearing it up the wing; the keeper walks the line to where a rolling
//     ball will cross it and clears anything close;
//   - everyone: a ball rolling at you that you can hit forward, you face it and dive into it (a dive sends it flying);
//     a ball whose path goes through your spot, you step into its path first (defenders, supporters);
//   - teammates keep a couple of meters apart; a push that's gone nowhere for 1.6 s gets a dive or a new angle.
// Nobody walks into a goal pit: everything they aim at is kept on the pitch.
// Logged as [fallball-ai], also to UserData/FallBallAI.log (the server is started again after the show, and the round's
// own log is gone by then): roles, goals, a summary every 10 s, and any bot that hasn't moved for 3 s while it means to
// (or has nothing to do), with its state.
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;
using Il2CppFG.Common.Character.MotorSystem;

namespace KudoServer
{
    public static partial class Bots
    {
        public static bool IsFallBallRound => Show.CurrentRound == "round_fall_ball_40_pl_vault";

        private const int FbAttack = 0, FbDefend = 1, FbKeeper = 2;
        private static readonly string[] FbRoleName = { "attacker", "defender", "keeper" };

        private class FbState
        {
            public int Team = -1, Role = FbAttack;
            public float Speed = 1f, React, Skill, Side;          // Side: where in the goal mouth it aims (-1..1), which wing it supports on
            public Rigidbody Ball; public float Slot;             // the ball the plan gave it (attackers, a defender stepping out), approach angle
            public float SlotBias, SlotBiasUntil, StallSince = -1f;
            public float LaneX, Depth = 15f;                      // defenders: their lane
            public Vector3 Pos;
            public Vector3 LastDir, LastPos; public float LastMoveCheck, StuckUntil; public Vector3 StuckDir;
            public float DiveUntil, NextDive, JumpUntil, RoundSide = 1f;
            public string Doing = "";
            public Vector3 StillPos; public float StillSince = -1f, StillLogAt;
            public Rigidbody DiveBall; public float DiveV0, DiveCheckAt = -1f; public bool DiveReflex;
        }

        private class FbBall { public Rigidbody Rb; public Vector3 Pos, Vel; public float R; public int Chasers0, Chasers1; }
        private class FbGoal { public int Team; public float LineZ, Sign, X, HalfW; }    // Sign: +1 = the goal is at +z

        private static readonly Dictionary<uint, FbState> _fb = new Dictionary<uint, FbState>();
        private static readonly List<FbBall> _fbBalls = new List<FbBall>();
        private static readonly List<FbGoal> _fbGoals = new List<FbGoal>();
        private static float _fbBallsAt = -1f, _fbLogAt, _fbStartAt = -1f, _fbPitchY = 93.2f, _fbPlanAt = -1f;
        private static int _fbFrame = -1, _fbPushDives, _fbReflexDives, _fbDiveHits, _fbPushes, _fbIntercepts, _fbStills, _fbStillLogs;
        private static int _fbScore0, _fbScore1;
        private static bool _fbGoalsRead, _fbRolesSet, _fbLogHeader;
        private static int _fbRolesFor;
        private static readonly Dictionary<string, int> _fbDoingFrames = new Dictionary<string, int>();
        // The flat of the pitch, from the level's collision mesh (ENV_ground / ENV_crashPadSide): 31.4 m either side of the
        // middle out to |z| 33, then the corners round in to 18.6 m at the goal lines; past that the crash pads ramp up
        // (93.2 -> 97.8 in 2-3 m) to the side walls. 19 Nov: v1/v2 kept the bots inside |x| 16 (the crash pads were taken
        // to start at 17.8: that's where their mesh begins, under the flat), the balls rolled out to x 26-30 and every bot
        // queued along x 16 pressing towards them
        private static readonly float[] FbEdgeZ = { 0f, 33f, 34f, 36f, 38f, 40f, 42f, 44f, 46f, 48f, 50f };
        private static readonly float[] FbEdgeX = { 31.4f, 31.4f, 31.2f, 30.8f, 29.4f, 27.6f, 25.6f, 23.6f, 21.6f, 19.6f, 18.6f };
        private static float FbEdge(float z)
        {
            z = Math.Abs(z);
            for (int i = 1; i < FbEdgeZ.Length; i++)
                if (z <= FbEdgeZ[i]) return Mathf.Lerp(FbEdgeX[i - 1], FbEdgeX[i], (z - FbEdgeZ[i - 1]) / (FbEdgeZ[i] - FbEdgeZ[i - 1]));
            return FbEdgeX[FbEdgeX.Length - 1];
        }
        private const float FbHalfZ = 47.5f;          // the goal lines are at +-50: not past them (the pits)
        private const float FbWallGap = 1.2f;         // how near the edge of the flat a bot goes
        private const float FbRun = 9.0f;             // about how fast a bean runs, m/s

        private static string FbLogFile => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "FallBallAI.log");
        internal static void FbLog(string msg)
        {
            MelonLogger.Msg(msg);
            try
            {
                if (!_fbLogHeader) { _fbLogHeader = true; System.IO.File.AppendAllText(FbLogFile, $"\n==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} new round ====\n"); }
                System.IO.File.AppendAllText(FbLogFile, $"{DateTime.Now:HH:mm:ss.fff} {msg}\n");
            }
            catch { }
        }

        private static void FallBallReset()
        {
            _fb.Clear(); _fbBalls.Clear(); _fbGoals.Clear(); _fbBallsAt = -1f; _fbLogAt = 0f; _fbStartAt = -1f; _fbFrame = -1; _fbPlanAt = -1f;
            _fbPushDives = _fbReflexDives = _fbDiveHits = _fbPushes = _fbIntercepts = _fbStills = _fbStillLogs = 0;
            _fbScore0 = _fbScore1 = 0; _fbGoalsRead = false; _fbRolesSet = false; _fbRolesFor = 0; _fbLogHeader = false; _fbDoingFrames.Clear();
        }

        private static void FallBallSetup(Bot b)
        {
            var s = new FbState
            {
                Team = Round.TeamOfPlaying(b.NetId),
                Speed = 0.93f + (float)_rng.NextDouble() * 0.07f,
                React = 0.3f + (float)_rng.NextDouble() * 0.3f,     // (roles are handed out 0.25 s after GO)
                Skill = Skilled(0.4f + (float)_rng.NextDouble() * 0.6f),
                Side = (float)_rng.NextDouble() * 2f - 1f,
            };
            _fb[b.NetId] = s;
            if (b.Fgcc != null && s.Team >= 0) b.Fgcc.SetTeamID(s.Team);
            MelonLogger.Msg($"[bots] bot {b.NetId}: Fall Ball (our ball brain), team {s.Team}");
        }

        private static Vector3 FbFlat(Vector3 v) => new Vector3(v.x, 0f, v.z);
        private static float FbDist(Vector3 a, Vector3 c) { float dx = a.x - c.x, dz = a.z - c.z; return Mathf.Sqrt(dx * dx + dz * dz); }

        // ---- the level: goals once, balls every half second, ball positions every frame ----
        private static void FbGatherGoals()
        {
            if (_fbGoalsRead) return;
            _fbGoalsRead = true;
            try
            {
                foreach (var sa in UnityEngine.Object.FindObjectsOfType<ScoreAwarder>())
                {
                    if (sa == null || !sa.isActiveAndEnabled || !StartPositions.InLevel(sa)) continue;
                    var col = sa.GetComponent<Collider>();
                    if (col == null || !col.enabled) continue;
                    Bounds bb = col.bounds;
                    float sign = bb.center.z >= 0f ? 1f : -1f;
                    // the goal line: the zone's edge nearest the middle of the pitch
                    float line = sign > 0f ? bb.min.z : bb.max.z;
                    _fbGoals.Add(new FbGoal { Team = sa.TeamID, Sign = sign, LineZ = line, X = bb.center.x, HalfW = Math.Min(14f, bb.extents.x * 0.6f) });
                    FbLog($"[fallball-ai] goal for team {sa.TeamID}: '{sa.gameObject.name}' at z {bb.center.z:0.0} (goal line z {line:0.0}), x {bb.min.x:0.0}..{bb.max.x:0.0}");
                }
            }
            catch (Exception e) { FbLog("[fallball-ai] reading the goals: " + e.Message); }
            try { var (mn, _) = StartPositions.Bounds(); _fbPitchY = mn.y; } catch { }
        }

        private static void FbGatherBalls(float now)
        {
            if (_fbFrame == Time.frameCount) return;
            _fbFrame = Time.frameCount;
            if (now >= _fbBallsAt)
            {
                _fbBallsAt = now + 0.5f;
                var seen = new HashSet<IntPtr>();
                try
                {
                    foreach (var sv in UnityEngine.Object.FindObjectsOfType<ScoreValue>())
                    {
                        if (sv == null || !sv.isActiveAndEnabled) continue;
                        var rb = sv.GetComponent<Rigidbody>() ?? sv.GetComponentInParent<Rigidbody>();
                        if (rb == null || seen.Contains(rb.Pointer)) continue;
                        seen.Add(rb.Pointer);
                        if (_fbBalls.Exists(x => x.Rb != null && x.Rb.Pointer == rb.Pointer)) continue;
                        float r = 3f;
                        var sc = rb.GetComponentInChildren<SphereCollider>();
                        if (sc != null) r = sc.radius * Math.Max(sc.transform.lossyScale.x, 0.01f);
                        _fbBalls.Add(new FbBall { Rb = rb, R = r });
                        FbLog($"[fallball-ai] ball '{rb.gameObject.name}' at {rb.position}, radius {r:0.0} m, {rb.mass:0} kg");
                    }
                }
                catch (Exception e) { FbLog("[fallball-ai] looking for balls: " + e.Message); }
                _fbBalls.RemoveAll(x => x.Rb == null || !seen.Contains(x.Rb.Pointer));
            }
            foreach (var x in _fbBalls)
            {
                try { x.Pos = x.Rb.position; x.Vel = x.Rb.velocity; } catch { x.Rb = null; }
                x.Chasers0 = x.Chasers1 = 0;
            }
            _fbBalls.RemoveAll(x => x.Rb == null);
            foreach (var o in _fb.Values)
                if (o.Ball != null)
                    foreach (var x in _fbBalls) if (x.Rb.Pointer == o.Ball.Pointer) { if (o.Team == 0) x.Chasers0++; else x.Chasers1++; }
            // goals
            int s0 = ServerMode.TeamScore(0), s1 = ServerMode.TeamScore(1);
            if (s0 != _fbScore0 || s1 != _fbScore1)
            {
                string who = s0 != _fbScore0 ? "team 0" : "team 1";
                FbLog($"[fallball-ai] goal for {who} at {now - _fbStartAt:0} s: {s0}-{s1}");
                _fbScore0 = s0; _fbScore1 = s1;
            }
        }

        // in play: on the pitch, not dropping into a pit (or just teleported up above the middle)
        private static bool FbInPlay(FbBall x) => x.Pos.y > _fbPitchY - 1.5f && x.Pos.y < _fbPitchY + 12f && Math.Abs(x.Pos.z) < 52f;

        private static FbGoal FbGoalFor(int team) { foreach (var g in _fbGoals) if (g.Team == team) return g; return null; }
        // the goal a team defends: the other one
        private static FbGoal FbOwnGoal(int team) { foreach (var g in _fbGoals) if (g.Team != team) return g; return null; }
        private static FbBall FbFind(Rigidbody rb) { if (rb == null) return null; foreach (var x in _fbBalls) if (x.Rb.Pointer == rb.Pointer) return x; return null; }

        // roles, when everyone's known: per team the one starting nearest its own goal keeps, the next one or two defend
        // (2 in a team of 9 or more), in lanes left to right by where they start. 19 Nov: done at the first bot's first
        // step after GO it saw one bot with a team ("team 0: 0 keeper, 0 defender(s), 1 attacker(s)"): the bots get their
        // brains one after another at GO and their teams on their own first step. So: a quarter second after GO, with
        // every bot's team looked up here, and again if more bots turn up in the first few seconds
        private static void FbSetRoles(float now)
        {
            if (_fbGoals.Count < 2 || _fbStartAt < 0f || now < _fbStartAt + 0.25f) return;
            int known = 0;
            foreach (var kv in _fb)
            {
                if (kv.Value.Team < 0)
                {
                    int t0 = Round.TeamOfPlaying(kv.Key);
                    if (t0 >= 0)
                    {
                        kv.Value.Team = t0;
                        try { if (_bots.TryGetValue(kv.Key, out var b0) && b0.Fgcc != null) b0.Fgcc.SetTeamID(t0); } catch { }
                    }
                }
                if (kv.Value.Team >= 0) known++;
            }
            if (_fbRolesSet && (known <= _fbRolesFor || now > _fbStartAt + 6f)) return;
            _fbRolesSet = true; _fbRolesFor = known;
            for (int t = 0; t < 2; t++)
            {
                var own = FbOwnGoal(t);
                if (own == null) continue;
                var list = new List<(uint id, float d)>();
                foreach (var kv in _fb)
                {
                    if (kv.Value.Team != t || !_bots.TryGetValue(kv.Key, out var bb) || bb.Agent == null) continue;
                    kv.Value.Pos = bb.Agent.transform.position;
                    list.Add((kv.Key, Math.Abs(kv.Value.Pos.z - own.LineZ)));
                }
                list.Sort((a, c) => a.d.CompareTo(c.d));
                int n = list.Count;
                int defenders = n >= 9 ? 2 : n >= 5 ? 1 : 0;
                var defs = new List<FbState>();
                for (int i = 0; i < n; i++)
                {
                    var s = _fb[list[i].id];
                    s.Role = i == 0 && n >= 3 ? FbKeeper : i > 0 && i <= defenders ? FbDefend : FbAttack;
                    if (s.Role == FbDefend) defs.Add(s);
                }
                defs.Sort((a, c) => a.Pos.x.CompareTo(c.Pos.x));
                for (int i = 0; i < defs.Count; i++)
                {
                    defs[i].LaneX = defs.Count == 1 ? 0f : Mathf.Lerp(-11f, 11f, i / (float)(defs.Count - 1));
                    defs[i].Depth = 13f + (i % 2) * 5f + (float)_rng.NextDouble() * 1.5f;
                }
                int k = 0, d = 0, a = 0; foreach (var (id, _) in list) { int r = _fb[id].Role; if (r == FbKeeper) k++; else if (r == FbDefend) d++; else a++; }
                FbLog($"[fallball-ai] team {t}: {k} keeper, {d} defender(s), {a} attacker(s) ({known} bot(s) with a team so far); attacks the goal at z {FbGoalFor(t)?.LineZ:0}");
            }
        }

        // the team plan: who chases which ball (at most 3 a ball), from which side; a defender steps out for a ball in our third
        private static void FbPlan(float now)
        {
            if (now < _fbPlanAt) return;
            _fbPlanAt = now + 0.35f;
            foreach (var kv in _fb) if (_bots.TryGetValue(kv.Key, out var bb) && bb.Agent != null) kv.Value.Pos = bb.Agent.transform.position;
            var live = _fbBalls.FindAll(FbInPlay);
            for (int t = 0; t < 2; t++)
            {
                var own = FbOwnGoal(t); var att = FbGoalFor(t);
                if (own == null || att == null) continue;
                var team = new List<FbState>();
                foreach (var s in _fb.Values) if (s.Team == t) team.Add(s);
                var chasers = team.FindAll(s => s.Role == FbAttack);
                var given = new Dictionary<FbState, FbBall>();
                if (live.Count > 0 && chasers.Count > 0)
                {
                    int cap = Math.Min(3, chasers.Count);
                    var pairs = new List<(float c, FbState s, FbBall x)>();
                    foreach (var s in chasers)
                        foreach (var x in live)
                        {
                            float c = FbDist(s.Pos, x.Pos);
                            if ((s.Pos.z - x.Pos.z) * att.Sign > 0f) c += 6f;                   // on the wrong side of it: has to go round
                            c -= FbDanger(x, own) * 0.15f;                                         // a ball near our goal first
                            if (s.Ball != null && s.Ball.Pointer == x.Rb.Pointer) c -= 5f;         // (stick with it)
                            pairs.Add((c, s, x));
                        }
                    pairs.Sort((p1, p2) => p1.c.CompareTo(p2.c));
                    var count = new Dictionary<IntPtr, int>();
                    foreach (var (c, s, x) in pairs)
                    {
                        if (given.ContainsKey(s)) continue;
                        count.TryGetValue(x.Rb.Pointer, out int nOn);
                        if (nOn >= cap) continue;
                        given[s] = x; count[x.Rb.Pointer] = nOn + 1;
                    }
                }
                // a defender steps out (the nearest one, one a ball) for a ball in our third
                foreach (var s in team) if (s.Role == FbDefend) s.Ball = null;
                foreach (var x in live)
                {
                    float fromOwn = Math.Abs(x.Pos.z - own.LineZ);
                    if (fromOwn > 30f) continue;
                    FbState best = null; float bd = float.MaxValue;
                    foreach (var s in team)
                    {
                        if (s.Role != FbDefend || given.ContainsKey(s)) continue;
                        float dd = FbDist(s.Pos, x.Pos);
                        if (dd < bd) { bd = dd; best = s; }
                    }
                    if (best != null && bd < 22f) given[best] = x;
                }
                foreach (var s in team)
                {
                    if (s.Role == FbKeeper) { s.Ball = null; continue; }
                    if (s.Role == FbAttack || given.ContainsKey(s)) s.Ball = given.TryGetValue(s, out var gx) ? gx.Rb : null;
                }
                // approach slots per ball: the chasers spread left to right by where they are
                foreach (var x in live)
                {
                    var on = team.FindAll(s => s.Ball != null && s.Ball.Pointer == x.Rb.Pointer && s.Role == FbAttack);
                    if (on.Count == 0) continue;
                    Vector3 goalC = new Vector3(att.X, x.Pos.y, att.LineZ + att.Sign * 6f);
                    Vector3 d = FbFlat(goalC - x.Pos); if (d.sqrMagnitude < 0.01f) d = new Vector3(0f, 0f, att.Sign); d.Normalize();
                    Vector3 perp = new Vector3(-d.z, 0f, d.x);
                    on.Sort((a, c) => Vector3.Dot(FbFlat(a.Pos - x.Pos), perp).CompareTo(Vector3.Dot(FbFlat(c.Pos - x.Pos), perp)));
                    float[] slots = on.Count == 1 ? new[] { 0f } : on.Count == 2 ? new[] { -28f, 28f } : new[] { -36f, 0f, 36f };
                    for (int i = 0; i < on.Count; i++) on[i].Slot = slots[Math.Min(i, slots.Length - 1)];
                }
            }
        }

        private static Vector3 FbClamp(Vector3 v) { v.z = Mathf.Clamp(v.z, -FbHalfZ, FbHalfZ); float e = FbEdge(v.z) - FbWallGap; v.x = Mathf.Clamp(v.x, -e, e); return v; }
        private static float FbOff(Vector3 v) => FbDist(v, FbClamp(v));      // how far a spot is off the pitch

        // how much a ball threatens our goal: near it, rolling at it
        private static float FbDanger(FbBall x, FbGoal own)
        {
            float dz = Math.Abs(own.LineZ - x.Pos.z);
            float toward = x.Vel.z * own.Sign;                 // +: rolling towards our goal
            return (60f - dz) + Math.Max(0f, toward) * 3f;
        }

        private static void FbStartDive(FbState s, FbBall x, float now, bool reflex)
        {
            s.DiveUntil = now + 0.15f;
            s.NextDive = now + 2.2f + (float)_rng.NextDouble() * 1.8f;
            s.DiveBall = x.Rb; s.DiveV0 = FbFlat(x.Vel).magnitude; s.DiveCheckAt = now + 0.7f; s.DiveReflex = reflex;
            if (reflex) _fbReflexDives++; else _fbPushDives++;
        }

        // where to run to push ball x towards `to` (a point), going round it first when we're on the wrong side. slotDeg: the
        // side we come at it from (0 = straight from behind), a quarter of it left at contact
        private static Vector3 FbPushMove(FbState s, Vector3 p, FbBall x, Vector3 to, float now, float diveChance, float slotDeg, out bool pushing)
        {
            pushing = false;
            float dist = FbDist(p, x.Pos);
            // where the ball will be by the time we get there (roughly)
            Vector3 b = x.Pos + x.Vel * Mathf.Clamp(dist / (FbRun + 0.5f), 0f, 1.0f); b.y = p.y;
            Vector3 d = to - b; d.y = 0f;
            if (d.sqrMagnitude < 0.01f) d = Vector3.forward;
            d.Normalize();
            float R = x.R;
            float slotEff = slotDeg * (0.25f + 0.75f * Mathf.Clamp01((dist - R - 1.5f) / 6f));
            if (Math.Abs(slotEff) > 0.5f) d = Quaternion.Euler(0f, slotEff, 0f) * d;
            // the spot behind it is off the pitch (a ball against the side ramp, in a corner): push it the way we can get
            // behind it, along the wall, as long as that's not back the way it came
            bool onWall = false;
            {
                Vector3 bt = b - d * (R + 1.6f);
                if (FbOff(bt) > 0.3f)
                {
                    Vector3 cl = FbClamp(bt);
                    Vector3 nd = b - cl; nd.y = 0f;
                    if (nd.sqrMagnitude > 0.01f) { nd.Normalize(); if (Vector3.Dot(nd, d) > -0.2f) { d = nd; onWall = true; } }
                }
            }
            Vector3 rel = p - b; rel.y = 0f;
            float along = Vector3.Dot(rel, d);
            Vector3 perp = new Vector3(-d.z, 0f, d.x);
            float lat = Vector3.Dot(rel, perp);
            // behind it, lined up: run through it
            if (along < -R * 0.8f && Math.Abs(lat) < R * 0.5f)
            {
                pushing = true;
                Vector3 aim = b + d * 3f - perp * lat * 0.6f;       // (steer the contact point back onto the line)
                Vector3 mv = aim - p; mv.y = 0f;
                s.Doing = onWall ? "push (ball on the wall)" : "push";
                // a dive into it when we're right behind it and well lined up: a big hit
                float surf = rel.magnitude - R;
                if (now >= s.NextDive && surf < 2.4f && surf > 0.3f && Math.Abs(lat) < R * 0.4f
                    && (s.LastDir.sqrMagnitude < 0.01f || Vector3.Angle(s.LastDir, mv) < 30f))
                {
                    if (_rng.NextDouble() < diveChance) FbStartDive(s, x, now, false);
                    else s.NextDive = now + 0.8f;                   // (not this time: ask again in a bit)
                }
                return mv.normalized;
            }
            // not behind it: to the spot behind it, round the side we're on (never through it). Right in front of it the
            // side would flip every step: keep the one we picked
            Vector3 behind = b - d * (R + 1.6f);
            if (Math.Abs(lat) > 1f) s.RoundSide = lat >= 0f ? 1f : -1f;
            float side = s.RoundSide;
            Vector3 toBehind = behind - p; toBehind.y = 0f;
            // the straight way there passes through the ball: go via its side
            Vector3 c = b - p; c.y = 0f;
            float t = toBehind.sqrMagnitude > 0.01f ? Mathf.Clamp01(Vector3.Dot(c, toBehind) / toBehind.sqrMagnitude) : 0f;
            Vector3 closest = p + toBehind * t; closest.y = b.y;
            if ((closest - b).magnitude < R + 1.0f && along > -R)
            {
                // (beside it and a bit back: from there the way in behind it is clear)
                Vector3 wp = b + perp * side * (R + 2.2f) - d * (R * 0.9f);
                if (FbOff(wp) > 0.5f)
                {
                    // that side's against the wall: the other one
                    Vector3 wp2 = b - perp * side * (R + 2.2f) - d * (R * 0.9f);
                    if (FbOff(wp2) < FbOff(wp)) { wp = wp2; s.RoundSide = -side; }
                }
                s.Doing = onWall ? "round (ball on the wall)" : "round";
                Vector3 mv = wp - p; mv.y = 0f;
                return mv.normalized;
            }
            s.Doing = onWall ? "behind (ball on the wall)" : "behind";
            Vector3 bc = FbClamp(behind) - p; bc.y = 0f;
            return bc.sqrMagnitude > 0.01f ? bc.normalized : toBehind.normalized;
        }

        // a ball rolling at us that we can send forward: face it and dive into it. Returns true when it took over
        private static bool FbReflex(FbState s, Vector3 p, Vector3 fwd, float now, ref Vector3 want)
        {
            FbBall best = null; float bestTau = float.MaxValue; Vector3 bestN = Vector3.zero; float bestSurf = 0f, bestClose = 0f;
            foreach (var x in _fbBalls)
            {
                if (!FbInPlay(x)) continue;
                Vector3 rel = FbFlat(x.Pos - p); float dist = rel.magnitude;
                if (dist < 0.01f) continue;
                Vector3 n = rel / dist; float surf = dist - x.R;
                if (surf > 7f || surf < -0.5f) continue;
                if (x.Pos.y - p.y > x.R + 1.8f) continue;                 // bouncing over us
                float closing = Vector3.Dot(FbFlat(x.Vel), -n);           // +: coming at us
                if (closing < 1.5f) continue;
                if (Vector3.Dot(n, fwd) < -0.25f) continue;               // hitting it would send it at our own goal
                float tau = Math.Max(0f, surf) / closing;
                if (tau < bestTau) { bestTau = tau; best = x; bestN = n; bestSurf = surf; bestClose = closing; }
            }
            if (best == null || bestTau > 1.3f) return false;
            want = bestN;
            // where the gap will be a quarter second from now: the dive covers the rest
            float gapSoon = bestSurf - bestClose * 0.25f;
            bool facing = s.LastDir.sqrMagnitude < 0.01f || Vector3.Angle(s.LastDir, bestN) < 40f;
            if (gapSoon < 2.2f && facing && now >= s.NextDive) { FbStartDive(s, best, now, true); s.Doing = "dives at ball"; }
            else s.Doing = "meets ball";
            return true;
        }

        // a ball whose path goes through our spot: get in its way, just in front of it. null when none
        private static Vector3? FbIntercept(Vector3 p, Vector3 spot, Vector3 fwd)
        {
            Vector3? best = null; float bestT = float.MaxValue;
            foreach (var x in _fbBalls)
            {
                if (!FbInPlay(x)) continue;
                Vector3 v = FbFlat(x.Vel); float sp = v.magnitude;
                if (sp < 3f || Vector3.Dot(v, -fwd) < 1.5f) continue;     // only quick balls heading our goal's way
                float t = Mathf.Clamp(Vector3.Dot(FbFlat(spot - x.Pos), v) / (sp * sp), 0f, 2.5f);
                if (t < 0.25f) continue;
                Vector3 path = x.Pos + v * t;
                if (FbDist(path, spot) > 7f) continue;
                Vector3 meet = FbClamp(path - v / sp * (x.R + 0.8f));
                if (FbDist(meet, p) / FbRun > t + 0.6f) continue;           // can't get there in time
                if (t < bestT) { bestT = t; best = meet; }
            }
            return best;
        }

        private static Vector3 FbGoTo(Vector3 p, Vector3 spot, float stopAt = 0.8f)
        {
            Vector3 to = spot - p; to.y = 0f;
            return to.magnitude > stopAt ? to.normalized * Mathf.Clamp01(to.magnitude / 3f) : Vector3.zero;
        }

        private static void FallBallThink(Bot b, MotorTaskCollection tasks, float now)
        {
            if (!_fb.TryGetValue(b.NetId, out var s)) { FallBallSetup(b); s = _fb[b.NetId]; }
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            var grab = tasks.GetTask<MotorTaskGrab>();
            if (grab != null) grab.isRequested = false;
            Vector3 p = b.Agent.transform.position;
            bool playing = Round.Running && now >= Round.GoTime && Round.IsPlayingNetId(b.NetId);
            if (!playing)
            {
                if (mv != null) mv.isRequested = false;
                if (jump != null) jump.isRequested = false;
                if (dive != null) dive.isRequested = false;
                s.StillSince = -1f;
                return;
            }
            if (_fbStartAt < 0f) _fbStartAt = now;
            if (s.Team < 0) { s.Team = Round.TeamOfPlaying(b.NetId); if (b.Fgcc != null && s.Team >= 0) b.Fgcc.SetTeamID(s.Team); }
            FbGatherGoals();
            FbGatherBalls(now);
            FbSetRoles(now);
            FbPlan(now);
            s.Pos = p;
            var att = FbGoalFor(s.Team);
            var own = FbOwnGoal(s.Team);

            Vector3 want = Vector3.zero;
            s.Doing = att == null || own == null ? "idle (no goals)" : _fbBalls.Count == 0 ? "idle (no balls)" : "idle";
            bool contact = false;
            FbBall mine = null;
            if (att != null && own != null && now >= Round.GoTime + s.React)
            {
                Vector3 fwd = new Vector3(0f, 0f, att.Sign);           // the way we attack
                // the spot in their goal mouth this bot aims for
                Vector3 goalSpot = new Vector3(att.X + s.Side * att.HalfW * 0.7f, p.y, att.LineZ + att.Sign * 6f);
                FbBall danger = null, near = null; float dMax = float.MinValue, nd = float.MaxValue;
                foreach (var x in _fbBalls)
                {
                    if (!FbInPlay(x)) continue;
                    float dg = FbDanger(x, own); if (dg > dMax) { dMax = dg; danger = x; }
                    float dd = FbDist(p, x.Pos); if (dd < nd) { nd = dd; near = x; }
                }
                mine = FbFind(s.Ball);
                if (mine != null && !FbInPlay(mine)) mine = null;
                Vector3 spot = p; bool hasSpot = false;

                if (s.Role == FbKeeper)
                {
                    float lineZ = own.LineZ - own.Sign * 3.5f;          // a few meters out, on the pitch
                    if (danger == null) { spot = new Vector3(own.X, p.y, lineZ); want = FbGoTo(p, spot); s.Doing = "keeper"; }
                    else
                    {
                        float distB = FbDist(p, danger.Pos);
                        float fromLine = Math.Abs(danger.Pos.z - own.LineZ);
                        if (fromLine < 13f && distB < 10f)
                        {
                            // clear: up-field, out to the side the ball's on
                            Vector3 clearTo = new Vector3(Mathf.Sign(danger.Pos.x == 0f ? s.Side : danger.Pos.x) * 14f, p.y, own.LineZ - own.Sign * 25f);
                            want = FbPushMove(s, p, danger, clearTo, now, 0.8f, 0f, out contact);
                            mine = danger;
                            s.Doing = "keeper clears";
                        }
                        else
                        {
                            // to where it'll cross our line if it's rolling at us, else in front of it
                            float x = danger.Pos.x, vz = danger.Vel.z * own.Sign;
                            if (vz > 1f) { float t = (fromLine - 3.5f) / vz; if (t > 0f && t < 3f) x = danger.Pos.x + danger.Vel.x * t; }
                            spot = new Vector3(Mathf.Clamp(x, own.X - own.HalfW, own.X + own.HalfW), p.y, lineZ);
                            want = FbGoTo(p, spot); s.Doing = "keeper";
                        }
                    }
                }
                else if (mine != null)
                {
                    // ours to push (a chaser, or a defender stepping out): at their goal, or out of our third up the wing first
                    Vector3 target = goalSpot;
                    float fromOwn = Math.Abs(mine.Pos.z - own.LineZ);
                    if (fromOwn < 18f) target = new Vector3(Mathf.Sign(mine.Pos.x == 0f ? s.Side : mine.Pos.x) * 14f, p.y, mine.Pos.z + att.Sign * 22f);
                    bool nearGoal = Math.Abs(mine.Pos.z - att.LineZ) < 22f;
                    float chance = nearGoal ? 1f : s.Role == FbDefend ? 0.8f : 0.35f + 0.45f * s.Skill;
                    float slot = s.Role == FbAttack ? s.Slot : 0f;
                    if (now < s.SlotBiasUntil) slot = s.SlotBias;
                    want = FbPushMove(s, p, mine, target, now, chance, slot, out contact);
                    if (contact) _fbPushes++;
                    if (s.Role == FbDefend) s.Doing = "steps out, " + s.Doing;
                    // pushing and getting nowhere (a stalemate, pinned on the wall): a dive, or another angle
                    if (contact && FbFlat(mine.Vel).magnitude < 1f)
                    {
                        if (s.StallSince < 0f) s.StallSince = now;
                        else if (now - s.StallSince > 1.6f)
                        {
                            s.StallSince = -1f;
                            if (now >= s.NextDive) FbStartDive(s, mine, now, false);
                            else { s.SlotBias = (_rng.NextDouble() < 0.5 ? -1f : 1f) * 50f; s.SlotBiasUntil = now + 1.8f; }
                        }
                    }
                    else s.StallSince = -1f;
                }
                else if (s.Role == FbDefend)
                {
                    // hold our lane, shifted a bit towards the ball that matters
                    float bx = danger != null ? danger.Pos.x : 0f;
                    spot = new Vector3(Mathf.Clamp(s.LaneX + bx * 0.35f, -16f, 16f), p.y, own.LineZ - own.Sign * s.Depth);
                    hasSpot = true;
                    want = FbGoTo(p, spot, 1f);
                    s.Doing = "holds";
                }
                else
                {
                    // support: wide of the nearest ball, the sharper ones up-field for the rebound, the rest covering behind it
                    FbBall focus = near ?? danger;
                    if (focus != null)
                    {
                        float side = s.Side >= 0f ? 1f : -1f;
                        bool ahead = s.Skill > 0.7f;
                        spot = focus.Pos + fwd * (ahead ? 7f : -9f) + new Vector3(side * 10f, 0f, 0f);
                        spot.y = p.y; spot = FbClamp(spot); spot.z = Mathf.Clamp(spot.z, -FbHalfZ + 2f, FbHalfZ - 2f);
                        hasSpot = true;
                        want = FbGoTo(p, spot, 1.2f);
                        s.Doing = ahead ? "supports up-field" : "covers";
                    }
                    else { spot = new Vector3(s.Side * 8f, p.y, own.LineZ - own.Sign * 25f); want = FbGoTo(p, spot); s.Doing = "waits"; }
                }

                // a ball whose path goes through our spot: into its way
                if (hasSpot)
                {
                    var meet = FbIntercept(p, spot, fwd);
                    if (meet.HasValue) { want = FbGoTo(p, meet.Value, 0.4f); s.Doing = "intercepts"; _fbIntercepts++; }
                }
                // a ball rolling at us: face it, dive into it
                if (!contact) FbReflex(s, p, fwd, now, ref want);

                // teammates keep a couple of meters apart (no queues)
                Vector3 sep = Vector3.zero;
                foreach (var o in _fb.Values)
                {
                    if (o == s || o.Team != s.Team) continue;
                    Vector3 dd = FbFlat(p - o.Pos); float m = dd.magnitude;
                    if (m < 2.8f && m > 0.01f) sep += dd / m * (2.8f - m) / 2.8f;
                }
                if (sep.sqrMagnitude > 0.0001f && s.Doing != "dives at ball")
                    want += sep * (contact ? 0.35f : 0.9f);

                // never out past the pitch: no walking up the crash pads or into a pit
                if (want.sqrMagnitude > 0.0001f)
                {
                    Vector3 next = p + want.normalized * 1.5f, cl = FbClamp(next);
                    if ((cl - next).sqrMagnitude > 0.01f)
                    {
                        Vector3 d2 = cl - p; d2.y = 0f;
                        if (d2.sqrMagnitude > 0.01f) want = d2.normalized * want.magnitude;
                    }
                }
            }

            // stuck (pressing and not moving): a moment another way, with a hop
            if (now >= s.LastMoveCheck)
            {
                if (s.LastMoveCheck > 0f && want.sqrMagnitude > 0.25f && (p - s.LastPos).sqrMagnitude < 0.25f && now >= s.StuckUntil && !contact)
                {
                    s.StuckUntil = now + 0.6f;
                    s.StuckDir = Quaternion.Euler(0f, (_rng.NextDouble() < 0.5 ? -1f : 1f) * (60f + (float)_rng.NextDouble() * 60f), 0f) * want.normalized;
                    s.JumpUntil = now + 0.2f;
                }
                s.LastPos = p; s.LastMoveCheck = now + 1.2f;
            }
            if (now < s.StuckUntil) want = s.StuckDir;

            // turn like a player: fast, not instant (faster when a ball's coming)
            if (want.sqrMagnitude > 0.0004f)
            {
                float mag = Mathf.Min(want.magnitude, 1f);
                Vector3 wdir = want.normalized;
                float rate = s.Doing == "meets ball" || s.Doing == "dives at ball" ? 900f : 600f;
                if (s.LastDir.sqrMagnitude > 0.01f)
                    wdir = Vector3.RotateTowards(s.LastDir.normalized, wdir, rate * Mathf.Deg2Rad * Math.Max(Time.fixedDeltaTime, 0.005f), 0f);
                s.LastDir = wdir;
                want = wdir * mag * s.Speed;
            }
            if (mv != null) { mv.DesiredMove = want; mv.isRequested = want.sqrMagnitude > 0.0004f; }
            if (jump != null) jump.isRequested = now < s.JumpUntil;
            if (dive != null) dive.isRequested = now < s.DiveUntil;

            // ---- what happened: dive hits, bots that don't move, the summary ----
            if (s.DiveCheckAt > 0f && now >= s.DiveCheckAt)
            {
                s.DiveCheckAt = -1f;
                var x = FbFind(s.DiveBall);
                if (x != null && FbFlat(x.Vel).magnitude > s.DiveV0 + 3f) _fbDiveHits++;
            }
            string dk = $"{FbRoleName[s.Role]} {s.Doing}";
            _fbDoingFrames[dk] = _fbDoingFrames.TryGetValue(dk, out int fr) ? fr + 1 : 1;
            if (s.StillSince < 0f || FbDist(p, s.StillPos) > 1f) { s.StillPos = p; s.StillSince = now; }
            else if (now - s.StillSince > 3f && now >= s.StillLogAt)
            {
                // standing still on purpose (the keeper on its spot, a defender in its lane, a supporter in place) is fine;
                // pressing to go somewhere and not getting there, or having nothing to do, is not
                bool meant = want.sqrMagnitude < 0.09f && !s.Doing.StartsWith("idle");
                if (!meant)
                {
                    _fbStills++;
                    s.StillLogAt = now + 8f;
                    if (_fbStillLogs++ < 60)
                    {
                        bool grounded = false, stunned = false; Vector3 vel = Vector3.zero;
                        try { grounded = b.Fgcc.IsTouchingGround; stunned = b.Fgcc.IsStunned; var rb = b.Fgcc.RigidBody; if (rb != null) vel = rb.velocity; } catch { }
                        var nb = mine ?? FbFind(s.Ball);
                        FbLog($"[fallball-ai] bot {b.NetId} (team {s.Team} {FbRoleName[s.Role]}) hasn't moved for {now - s.StillSince:0.0} s at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): " +
                              $"{s.Doing}, wants {want.magnitude:0.00} towards ({want.x:0.00},{want.z:0.00}), move {(mv != null ? (mv.isRequested ? "on" : "off") : "none")}, " +
                              $"dive {(now < s.DiveUntil ? "on" : "off")}, grounded {grounded}, stunned {stunned}, speed {vel.magnitude:0.0}" +
                              (nb != null ? $", its ball at ({nb.Pos.x:0},{nb.Pos.y:0},{nb.Pos.z:0}) {FbDist(p, nb.Pos) - nb.R:0.0} m off, {FbFlat(nb.Vel).magnitude:0.0} m/s" : ", no ball"));
                    }
                }
            }
            if (now >= _fbLogAt)
            {
                _fbLogAt = now + 10f;
                var sb = new System.Text.StringBuilder($"[fallball-ai] {now - _fbStartAt:0} s: score {ServerMode.TeamScore(0)}-{ServerMode.TeamScore(1)}; balls:");
                foreach (var x in _fbBalls) sb.Append($" ({x.Pos.x:0},{x.Pos.y:0},{x.Pos.z:0}) {x.Vel.magnitude:0.0} m/s {x.Chasers0}/{x.Chasers1} after it{(FbInPlay(x) ? "" : " (out of play)")};");
                var doing = new Dictionary<string, int>();
                foreach (var o in _fb.Values) { string k = $"t{o.Team} {FbRoleName[o.Role]} {o.Doing}"; doing[k] = doing.TryGetValue(k, out int n) ? n + 1 : 1; }
                sb.Append(" now:"); foreach (var kv in doing) sb.Append($" {kv.Key} {kv.Value},");
                sb.Append($" | {_fbPushes} push steps, dives {_fbPushDives} pushing + {_fbReflexDives} at incoming balls ({_fbDiveHits} sent a ball off), {_fbIntercepts} intercept steps, {_fbStills} stood-still");
                FbLog(sb.ToString());
                if (now - _fbStartAt > 25f && _fbDoingFrames.Count > 0)
                {
                    var tot = new System.Text.StringBuilder("[fallball-ai] time spent:");
                    int all = 0; foreach (var v in _fbDoingFrames.Values) all += v;
                    var keys = new List<string>(_fbDoingFrames.Keys); keys.Sort((a, c) => _fbDoingFrames[c].CompareTo(_fbDoingFrames[a]));
                    foreach (var k in keys) tot.Append($" {k} {100f * _fbDoingFrames[k] / all:0}%,");
                    FbLog(tot.ToString());
                    _fbDoingFrames.Clear();
                }
            }
        }
    }
}
