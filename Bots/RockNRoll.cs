// Rock'n'Roll (round_rocknroll, FallGuy_RocknRoll): our ball-pushing brain (22 Nov).
//
// The level (read off the level file): three walled lanes side by side (x -28, 1, 31; ~28 m wide, walls 20 m tall
// between them), from the start at z -160 to z ~18, each with the same obstacles: a slalom of 7 bumper posts (z -124 to
// -73), a bouncy triangle wedge in the middle (z -42), three posts (z -27 to -8), another wedge (z 3). At the end of the
// lanes a ~7 m drop into one shared funnel that runs downhill (~17 degrees) to a single goal (z 137-152, x -15..19).
// Each team pushes its own ball (PB_RocknRoll_Ball_Team-N: r 3.3 m, 240 kg; TeamId 0 left, 1 middle, 2 right). A ball in
// the goal qualifies its team; the last team out. Anyone who falls is teleported to the top of the funnel (they can't get
// back up into the lanes). The obstacles' shapes aren't in the files we have, so the floor is measured when the round
// loads: a ray down every 1.5 m over the whole course (blocked = more than 0.9 m above that row's floor).
//
// Per team, every bot pushes its own ball:
//   - the ball's route: the shortest way on the measured floor from the ball to the goal keeping it clear of the posts and
//     walls by its own radius (less where the course is too tight), worked out again when the ball's knocked off it;
//   - the push: towards a point ~6 m along the route ahead of the ball (less the ball's own drift), from behind it, the
//     pushers spread round its back up to 60 degrees either side (a crowd, not a queue: the sideways pushes cancel out);
//   - getting to it: straight there, or round the walls on the measured floor;
//   - the first stage (the start through the floor bumpers): straight on down the lane from behind, a tight crowd, no
//     steering round the bumpers (they knock it about);
//   - not on the spot: each bot looks again at which way the ball should go every ~0.6-1 s; when the ball's knocked off
//     its way (a bumper, a wall) a bot carries on where it expected it for a human reaction time (0.35-0.8 s) before it
//     goes after it; and one bot in three is a bit dumb: now and then (not in the first stage) it pushes the wrong way
//     for 2-3 s;
//   - pushing is the game's own (MotorFunctionBrace: 8.5 m/s2 a bean, whatever the ball weighs, from 1.5-5 m behind it),
//     the same for bots and players, but on one ball they don't simply add up (six beans were six times the push): the
//     first counts in full, each one after it less, a team of six ~2.35 people's worth (see RnrBraceProbe); bots push like people, not machines: every 3-7 s each one loses it for 0.4-1.2 s
//     (lets off, hops, drifts to the side) and runs back in;
//   - a ball that's stopped while being pushed (on a post, a wedge): pushed off at an angle for a couple of seconds;
//   - fell off (teleported down into the funnel while the ball's still up in the lane): wait below the end of our lane
//     to push it on once it drops.
// Logged as [rnr-ai], also to UserData/RockNRollAI.log: the floor and each ball's route (a map), every 10 s each ball's
// progress, speed and pushers, balls stopped, bots that don't move.
using System;
using System.Collections.Generic;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;
using Il2CppFG.Common.Character.MotorSystem;

namespace KudoServer
{
    // 22 Nov, measuring (it has to be 1:1 with the real game): the game pushes things with MotorFunctionBrace
    // (the bean braces against it and ApplyBracePushForce pushes it with the character data's bracePushForce). 240 kg and
    // 720 kg went the same speed under the bots: is the game's push even what's moving the ball, or are the bodies just
    // shoving it? Counted here, logged in the Rock'n'Roll summary.
    public static class RnrBraceProbe
    {
        private static bool _tried;
        public static int Starts, StartsBot, Pushes, PushesBot, Logged;
        public static readonly HashSet<IntPtr> BotChars = new HashSet<IntPtr>();
        private static bool IsBot(MotorFunction f) { try { var c = f.MotorAgent?.Character; return c != null && BotChars.Contains(c.Pointer); } catch { return false; } }
        // One bean's push a ball each physics step (22 Nov: everybody's acceleration was added up into one big one). The
        // game's push is an acceleration (8.5 m/s2, whatever the ball weighs) and every
        // bean braced against a ball adds its own: six on a ball pushed it with 51 m/s2 and it flew, where one alone took it
        // to ~4 m/s. Now the first brace on a Rock'n'Roll ball in a physics step pushes it in full and each one after it
        // that step adds less (with nothing added it was the same as one person pushing): the 2nd
        // counts 45% of the time, the 3rd 35%, the 4th 25%, any more 15% (over a second it
        // evens out to that share of a push). A full team of six pushes like ~2.35 people; they also shove it by running
        // into it.
        // 23 Nov: counted by bean, not by call (the first bean on a ball in a step is never thinned, however often the game
        // asks it to push), and each ball remembers who braced it lately and which way, for Bots.RnGovern.
        public static readonly HashSet<IntPtr> Balls = new HashSet<IntPtr>();
        private class OnBall { public float Step = -1f; public readonly List<(IntPtr who, Vector3 dir)> ThisStep = new List<(IntPtr, Vector3)>(); public readonly Dictionary<IntPtr, (float at, Vector3 dir)> Last = new Dictionary<IntPtr, (float, Vector3)>(); }
        private static readonly Dictionary<IntPtr, OnBall> _on = new Dictionary<IntPtr, OnBall>();
        private static readonly System.Random _rng = new System.Random();
        public static int Dropped;
        private static float ExtraShare(int i) => Math.Max(0.15f, 0.45f - 0.1f * (i - 1));   // i: 1 = the 2nd bean that step
        public static void Clear() { _on.Clear(); Balls.Clear(); }
        /// <summary>How many beans (bots and players) braced against this ball in the last <paramref name="window"/> s, and
        /// the way they pushed it (their summed move directions, flat).</summary>
        public static int Count(IntPtr ball, float now, float window, out Vector3 dir)
        {
            dir = Vector3.zero; int n = 0;
            if (!_on.TryGetValue(ball, out var o)) return 0;
            foreach (var kv in o.Last) if (now - kv.Value.at <= window) { n++; dir += kv.Value.dir; }
            return n;
        }
        public static bool PushPrefix(MotorFunctionBrace __instance, RaycastHit hitInfo, Vector3 desiredMoveDirection)
        {
            try
            {
                if (!Bots.IsRnrRound) return true;
                var hb = hitInfo.collider != null ? hitInfo.collider.attachedRigidbody : null;
                if (hb != null && Balls.Contains(hb.Pointer))
                {
                    if (!_on.TryGetValue(hb.Pointer, out var o)) _on[hb.Pointer] = o = new OnBall();
                    float step = Time.fixedTime;
                    if (o.Step != step) { o.Step = step; o.ThisStep.Clear(); }
                    IntPtr me = __instance.Pointer;
                    Vector3 dd = desiredMoveDirection; dd.y = 0f; dd = dd.sqrMagnitude > 1e-4f ? dd.normalized : Vector3.zero;
                    // its place among the beans pushing it the same way this step (23 Nov: a bot stopping another team's ball
                    // pushes against theirs, and isn't thinned with them)
                    int rank = 0; bool seen = false;
                    foreach (var (who, dir) in o.ThisStep) { if (who == me) { seen = true; break; } if (Vector3.Dot(dir, dd) > 0.3f) rank++; }
                    if (!seen) o.ThisStep.Add((me, dd));
                    o.Last[me] = (Time.time, dd);
                    if (rank > 0 && _rng.NextDouble() >= ExtraShare(rank)) { Dropped++; return false; }
                }
                bool bot = IsBot(__instance);
                Pushes++; if (bot) PushesBot++;
                if (Logged++ < 12)
                {
                    var col = hitInfo.collider; var rb = col != null ? col.attachedRigidbody : null;
                    Bots.RnLog($"[rnr-ai] probe: the game's push (bracing) by a {(bot ? "bot" : "player's copy")} on '{(col != null ? col.name : "?")}'" +
                               (rb != null ? $" ({rb.name}, {rb.mass:0} kg)" : " (no body)") + $", {hitInfo.distance:0.00} m off, pushing {desiredMoveDirection.magnitude:0.00}");
                }
            }
            catch { }
            return true;
        }
        public static void BeginPostfix(MotorFunctionState __instance)
        {
            try { if (!Bots.IsRnrRound) return; Starts++; var f = __instance._motorFunction; if (f != null && IsBot(f)) StartsBot++; } catch { }
        }
        public static void Apply()
        {
            if (_tried) return;
            _tried = true;
            int n = 0;
            try
            {
                var h = new HarmonyLib.Harmony("kudo.rnr.probe");
                var m = AccessTools.Method(typeof(MotorFunctionBrace), "ApplyBracePushForce");
                if (m != null) { h.Patch(m, prefix: new HarmonyMethod(typeof(RnrBraceProbe).GetMethod(nameof(PushPrefix)))); n++; }
                var b = AccessTools.Method(typeof(MotorFunctionBraceStateActive), "Begin");
                if (b != null) { h.Patch(b, postfix: new HarmonyMethod(typeof(RnrBraceProbe).GetMethod(nameof(BeginPostfix)))); n++; }
            }
            catch (Exception e) { Bots.RnLog("[rnr-ai] probe: couldn't hook the game's push: " + e.Message); }
            Bots.RnLog($"[rnr-ai] probe: listening to the game's push ({n} of 2 hooks)");
        }
    }

    public static partial class Bots
    {
        public static bool IsRnrRound => Show.CurrentRound == "round_rocknroll";
        // once a round: the game's own numbers for pushing, and what the bodies are
        private static bool _rnDataLogged;
        private static void RnLogData(Bot b)
        {
            if (_rnDataLogged || b.Fgcc == null || _rnBalls.Count == 0) return;
            _rnDataLogged = true;
            try
            {
                var d = b.Fgcc.Data;
                if (d != null)
                {
                    var names = new List<string>();
                    for (int l = 0; l < 32; l++) if ((d.braceCheckLayers.value & (1 << l)) != 0) names.Add(LayerMask.LayerToName(l));
                    string curve = "none";
                    try { var c = d.bracePushDistanceScale; if (c != null) curve = $"{c.Evaluate(0f):0.00} / {c.Evaluate(0.5f):0.00} / {c.Evaluate(1f):0.00} at 0 / 0.5 / 1 ({c.length} keys)"; } catch { }
                    RnLog($"[rnr-ai] probe: the game's push: bracePushForce {d.bracePushForce:0.###} ({d.bracePushForceMode}), checks {d.braceMinCheckDistance:0.00}-{d.braceMaxCheckDistance:0.00} m on layers [{string.Join(", ", names)}], distance scale {curve}; normalMaxSpeed {d.normalMaxSpeed:0.0}");
                }
                var rb = b.Fgcc.RigidBody;
                if (rb != null) RnLog($"[rnr-ai] probe: a bot's body: {rb.mass:0.##} kg, kinematic {rb.isKinematic}, drag {rb.drag:0.##}, interpolation {rb.interpolation}, layer {LayerMask.LayerToName(rb.gameObject.layer)}");
                var x = _rnBalls[0];
                string mat = "";
                try { foreach (var sc in x.Rb.GetComponentsInChildren<SphereCollider>()) if (sc != null && !sc.isTrigger) { var pm = sc.sharedMaterial; mat = pm == null ? ", no physics material" : $", material '{pm.name}' friction {pm.dynamicFriction:0.00}/{pm.staticFriction:0.00} bounce {pm.bounciness:0.00} ({pm.frictionCombine})"; break; } } catch { }
                RnLog($"[rnr-ai] probe: a ball's body: {x.Rb.mass:0} kg, drag {x.Rb.drag:0.00}, angular drag {x.Rb.angularDrag:0.00}, max spin {x.Rb.maxAngularVelocity:0.0}, layer {LayerMask.LayerToName(x.Rb.gameObject.layer)}{mat}");
            }
            catch (Exception e) { RnLog("[rnr-ai] probe: " + e.Message); }
        }
        // our bots push Rock'n'Roll balls (the ball's weight then counts them as pushers: Balls.OnRoundStart)
        public static bool BotsPushBalls(string round) => OfficialBotsOn && !_manual && round == "round_rocknroll";

        private const float RnCell = 1.5f, RnRun = 9.0f;
        private class RnBall
        {
            public Rigidbody Rb; public COMMON_TeamQualificationObject Q; public int Team; public Vector3 Pos, Vel; public float R = 3.3f;
            public List<Vector3> Path; public float PathAt = -10f, PathClear; public int PathI;
            public Vector3 Dir = Vector3.forward, Aim;
            public float StopSince = -1f, BiasUntil, Bias, LastProgress, MaxProgress;
            public Vector3 FreeDir, StopAt; public float StopTime = -100f; public int SameStops;   // unsticking (23 Nov)
            public int Pushers, Stops, Tries; public float StartX = float.NaN, StartZ = float.NaN, Stage1Z = float.NaN; public List<Vector3> Partial;
            // the first stage (from the start through the floor bumpers): straight on, from behind
            public float Fwd => _rnGoal.z >= StartZ ? 1f : -1f;
            public bool InStage1 => !float.IsNaN(Stage1Z) && (Pos.z - Stage1Z) * Fwd < 0f && Pos.y - R > _rnLaneY - 2f;
        }
        private class RnState
        {
            public int Team = -1; public float Speed = 1f, React, Skill;
            public Vector3 Pos, LastDir, LastPos, StuckDir; public float Slot, RoundSide = 1f;
            // the way it thinks the ball should go, looked at again every ~0.6-1 s (not on the spot), and the dumb ones
            // (one in three) now and then push it the wrong way for 2-3 s
            public Vector3 SeenDir; public float DirAt, ReactDir = 0.7f; public bool Dumb; public float DumbUntil, DumbAngle, NextDumb;
            // where it thinks the ball is: kept up with while the ball goes the way it was going; when it's knocked off that
            // (a bumper, a wall, a post) the bot carries on where it expected it for a human reaction time, then catches up
            public Vector3 SeenBallPos, SeenBallVel; public float SeenBallAt = -1f, SurpriseAt = -1f, Reaction = 0.45f;
            public float PushSince = -1f, PushFor, LapseStart, LapseUntil, LapseSide = 1f; public int LapseKind;
            public float UnderOff = float.NaN, NextHop;   // fell off: where under the ball it stands, when it jumps next
            public int Def, DefOn = -1; public float DefSide = 1f;   // the one who goes down to stop the others: 1 on its way, 2 down there, 3 done
            public string Doing = ""; public bool Near;
            public float LastMoveCheck, StuckUntil, JumpUntil, DiveUntil;
            public List<Vector3> Route; public float RouteAt = -10f; public Vector3 RouteTo; public int RouteI;
            public Vector3 StillPos; public float StillSince = -1f, StillLogAt;
        }
        private static readonly Dictionary<uint, RnState> _rn = new Dictionary<uint, RnState>();
        private static readonly List<RnBall> _rnBalls = new List<RnBall>();
        private static readonly Dictionary<string, int> _rnDoingFrames = new Dictionary<string, int>();
        private static Vector3 _rnGoal; private static bool _rnGoalFound;
        private static float _rnBallsAt = -1f, _rnPlanAt = -1f, _rnLogAt, _rnStartAt = -1f, _rnLaneY = float.NaN;
        private static int _rnFrame = -1, _rnStills, _rnStillLogs, _rnReplans, _rnRoutes, _rnStopLogs, _rnRoofs, _rnDumbs, _rnReacts, _rnLapses;
        private static bool _rnDumbSet;
        private static bool _rnLogHeader;
        // the floor. Kind: 0 not measured, 1 floor, 3 blocked, 4 nothing
        private static float _rnX0, _rnZ0; private static int _rnNx, _rnNz, _rnGridAt = -1; private static bool _rnGridDone, _rnGridStarted;
        private static float[] _rnTop, _rnClear; private static byte[] _rnKind;

        private static string RnLogFile => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "RockNRollAI.log");
        internal static void RnLog(string msg)
        {
            MelonLogger.Msg(msg);
            try
            {
                if (!_rnLogHeader) { _rnLogHeader = true; AiLogs.Header("RockNRollAI"); }
                AiLogs.Line("RockNRollAI", msg);
            }
            catch { }
        }

        private static void RnrReset()
        {
            _rn.Clear(); _rnBalls.Clear(); _rnDoingFrames.Clear(); RnrBraceProbe.Clear(); _rnGovAt = -1f; _rnGovSteps = 0; _rnGovCut = 0f; _rnGovMax = 0;
            _rnGoalFound = false; _rnBallsAt = _rnPlanAt = -1f; _rnLogAt = 0f; _rnStartAt = -1f; _rnLaneY = float.NaN;
            _rnFrame = -1; _rnStills = _rnStillLogs = _rnReplans = _rnRoutes = _rnStopLogs = _rnRoofs = 0; _rnLogHeader = false;
            _rnGridAt = -1; _rnGridDone = _rnGridStarted = false; _rnTop = _rnClear = null; _rnKind = null; _rnSolid = _rnSolidErrs = 0; _rnSolidErr = null; _rnSolidWhat.Clear(); _rnLipJumps = 0; _rnDefTeams.Clear(); _rnDefLogs = 0;
            _rnMapped = false; _rnLaneEnd = float.NaN; _rnMapAnyway = 0; _rnStage1Done = false; _rnDumbSet = false; _rnDumbs = 0; _rnReacts = 0; _rnDataLogged = false; RnrBraceProbe.Logged = 0; _rnLapses = 0;
        }

        private static void RnrSetup(Bot b)
        {
            var s = new RnState
            {
                Team = Round.TeamOfPlaying(b.NetId),
                Speed = 0.94f + (float)_rng.NextDouble() * 0.06f,
                React = 0.15f + (float)_rng.NextDouble() * 0.35f,
                Skill = Skilled(0.4f + (float)_rng.NextDouble() * 0.6f),
            };
            s.ReactDir = 0.6f + (1f - s.Skill) * 0.6f;
            s.Reaction = 0.35f + (float)_rng.NextDouble() * 0.3f + (1f - s.Skill) * 0.15f;
            _rn[b.NetId] = s;
            if (b.Fgcc != null && s.Team >= 0) b.Fgcc.SetTeamID(s.Team);
            MelonLogger.Msg($"[bots] bot {b.NetId}: Rock'n'Roll (our ball-pushing brain), team {s.Team}");
        }

        private static float RnDist(Vector3 a, Vector3 c) { float dx = a.x - c.x, dz = a.z - c.z; return Mathf.Sqrt(dx * dx + dz * dz); }
        private static Vector3 RnFlat(Vector3 v) => new Vector3(v.x, 0f, v.z);

        // ---- the balls and the goal ----
        private static void RnGatherBalls(float now)
        {
            if (now < _rnBallsAt) return;
            _rnBallsAt = now + 1f;
            try
            {
                var seen = new HashSet<IntPtr>();
                foreach (var q in UnityEngine.Object.FindObjectsOfType<COMMON_TeamQualificationObject>())
                {
                    if (q == null || !StartPositions.InLevel(q)) continue;
                    var rb = q.GetComponent<Rigidbody>() ?? q.GetComponentInParent<Rigidbody>();
                    if (rb == null) continue;
                    seen.Add(rb.Pointer);
                    var x = _rnBalls.Find(o => o.Rb != null && o.Rb.Pointer == rb.Pointer);
                    if (x != null) continue;
                    x = new RnBall { Rb = rb, Q = q, Team = q.TeamId };
                    RnrBraceProbe.Balls.Add(rb.Pointer);
                    try { x.StartX = rb.position.x; x.StartZ = rb.position.z; } catch { }
                    foreach (var sc in rb.GetComponentsInChildren<SphereCollider>())
                        if (sc != null && !sc.isTrigger) { x.R = sc.radius * Math.Max(sc.transform.lossyScale.x, 0.01f); break; }
                    try { x.Pos = rb.position; } catch { }
                    _rnBalls.Add(x);
                    if (float.IsNaN(_rnLaneY) || x.Pos.y - x.R > _rnLaneY) _rnLaneY = x.Pos.y - x.R;
                    RnLog($"[rnr-ai] team {x.Team}'s ball at ({x.Pos.x:0.0}, {x.Pos.y:0.0}, {x.Pos.z:0.0}), radius {x.R:0.0} m, {rb.mass:0} kg");
                }
                _rnBalls.RemoveAll(o => o.Rb == null || !seen.Contains(o.Rb.Pointer));
                if (_rnGoalFound && !_rnStage1Done && _rnBalls.Count > 0) RnStage1();
                if (!_rnGoalFound)
                {
                    foreach (var tr in UnityEngine.Object.FindObjectsOfType<COMMON_TeamQualificationObjectTrigger>())
                    {
                        if (tr == null || !StartPositions.InLevel(tr)) continue;
                        var col = tr.GetComponent<Collider>() ?? tr.GetComponentInChildren<Collider>();
                        if (col == null) continue;
                        var bb = col.bounds;
                        _rnGoal = new Vector3(bb.center.x, bb.min.y, bb.center.z); _rnGoalFound = true; _rnGoalBox = bb;
                        RnLog($"[rnr-ai] the goal: x {bb.min.x:0.0}..{bb.max.x:0.0}, z {bb.min.z:0.0}..{bb.max.z:0.0}, floor y {bb.min.y:0.0}");
                        break;
                    }
                }
            }
            catch (Exception e) { RnLog("[rnr-ai] looking for the balls: " + e.Message); }
        }

        // where the first stage ends for each lane: just past its last floor bumper (COMMON_Bumper: the pegs, 7 a lane)
        private static bool _rnStage1Done;
        private static void RnStage1()
        {
            _rnStage1Done = true;
            var bumpers = new List<Vector3>();
            try { foreach (var bp in UnityEngine.Object.FindObjectsOfType<COMMON_Bumper>()) if (bp != null && StartPositions.InLevel(bp)) bumpers.Add(bp.transform.position); } catch { }
            foreach (var x in _rnBalls)
            {
                // the pegs come in rows ~10 m apart; the wedges further on (also bumpers) are 30 m past the last row:
                // the first stage is the first bunch (1st try took the wedges too and ran it to the end of the lane)
                var alongs = new List<float>();
                foreach (var q in bumpers)
                {
                    if (Math.Abs(q.x - x.StartX) > 15f || Math.Abs(q.y - (x.Pos.y - x.R)) > 3f) continue;
                    float along = (q.z - x.StartZ) * x.Fwd;
                    if (along > 0f) alongs.Add(along);
                }
                alongs.Sort();
                float last = float.NaN;
                for (int i = 0; i < alongs.Count; i++) { if (i > 0 && alongs[i] - alongs[i - 1] > 15f) break; last = alongs[i]; }
                float len = float.IsNaN(last) ? 80f : last + x.R + 4f;
                x.Stage1Z = x.StartZ + x.Fwd * len;
                RnLog($"[rnr-ai] team {x.Team}'s lane: the first stage (the floor bumpers{(float.IsNaN(last) ? ": none found, a guess" : "")}) runs to z {x.Stage1Z:0}: everyone stays behind the ball there");
            }
        }

        // ---- the floor: a ray down every 1.5 m (a few hundred a frame, during the intro) ----
        private static int RnCellOf(Vector3 p)
        {
            if (_rnKind == null) return -1;
            int i = Mathf.FloorToInt((p.x - _rnX0) / RnCell), k = Mathf.FloorToInt((p.z - _rnZ0) / RnCell);
            if (i < 0 || k < 0 || i >= _rnNx || k >= _rnNz) return -1;
            return k * _rnNx + i;
        }
        private static Vector3 RnCellPos(int c) => new Vector3(_rnX0 + (c % _rnNx + 0.5f) * RnCell, _rnTop[c], _rnZ0 + (c / _rnNx + 0.5f) * RnCell);
        private static bool RnFree(int c, float clear) => c >= 0 && _rnKind[c] == 1 && _rnClear[c] >= clear;

        private static void RnGridStep(int budget)
        {
            if (_rnGridDone || _rnBalls.Count == 0 || !_rnGoalFound || float.IsNaN(_rnLaneY)) return;
            if (!_rnGridStarted)
            {
                _rnGridStarted = true;
                float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue;
                foreach (var x in _rnBalls) { x0 = Math.Min(x0, x.Pos.x); x1 = Math.Max(x1, x.Pos.x); z0 = Math.Min(z0, x.Pos.z); }
                x0 = Math.Min(x0, _rnGoal.x) - 21f; x1 = Math.Max(x1, _rnGoal.x) + 21f;
                float zA = Math.Min(z0, _rnGoal.z) - 24f, zB = Math.Max(z0, _rnGoal.z) + 14f;
                _rnX0 = x0; _rnZ0 = zA;
                _rnNx = Mathf.CeilToInt((x1 - x0) / RnCell); _rnNz = Mathf.CeilToInt((zB - zA) / RnCell);
                _rnTop = new float[_rnNx * _rnNz]; _rnKind = new byte[_rnNx * _rnNz]; _rnClear = new float[_rnNx * _rnNz];
                _rnGridAt = 0;
            }
            int n = _rnNx * _rnNz, end = Math.Min(n, _rnGridAt + budget);
            float top = _rnLaneY + 30f, cap = _rnLaneY + 22f;
            for (int c = _rnGridAt; c < end; c++)
            {
                float x = _rnX0 + (c % _rnNx + 0.5f) * RnCell, z = _rnZ0 + (c / _rnNx + 0.5f) * RnCell;
                float best = float.NaN, below = float.NaN;
                try
                {
                    // the highest fixed thing here (beans and balls have rigidbodies and are skipped; so are the camera-only
                    // colliders, and anything high up in the sky), and the next thing under it
                    var ys = new List<float>(4);
                    foreach (var h in Physics.RaycastAll(new Vector3(x, top, z), Vector3.down, top - (_rnGoal.y - 30f), -1, QueryTriggerInteraction.Ignore))
                    {
                        if (h.collider == null || h.collider.attachedRigidbody != null) continue;
                        float y = h.point.y;
                        if (y > cap) continue;
                        string nm = h.collider.name;
                        if (nm != null && nm.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        ys.Add(y);
                    }
                    foreach (float y in ys) if (float.IsNaN(best) || y > best) best = y;
                    foreach (float y in ys) if (y < best - 2.5f && (float.IsNaN(below) || y > below)) below = y;
                    // A roof with room under it (the goal's crossbar, 1st test 22 Nov: the goal read as a 28 m wall and no ball
                    // had a route): look up from what's under it. From inside a wall a ray finds nothing: still a wall
                    if (!float.IsNaN(below) && Physics.Raycast(new Vector3(x, below + 0.3f, z), Vector3.up, out var up, best - below, -1, QueryTriggerInteraction.Ignore)
                        && up.collider != null && up.collider.attachedRigidbody == null && up.point.y - below >= 2.5f)
                    { best = below; _rnRoofs++; }
                }
                catch { }
                // Something standing on that floor the ray down missed (23 Nov): the lane dividers are a 3 m hump with a 0.8 m
                // wall 28 m tall up its middle. The ray down skipped the wall's top as sky, and a ray only reports a collider once,
                // so the cell read as lane floor; the 1.5 m cells also fell either side of the wall. Every route ran along the
                // dividers and the balls got pinned on them (team 0's and team 2's at the end of their lanes for 20-30 s).
                // A box over the whole cell, knee to head high, finds it.
                if (!float.IsNaN(best) && RnSolidOver(x, best, z)) { best += 6f; _rnSolid++; }
                _rnTop[c] = best;
            }
            _rnGridAt = end;
            if (_rnGridAt < n) return;
            _rnGridDone = true;
            RnGridFinish();
        }

        // (1st try, 23 Nov: found nothing at all, 0 cells: Physics.GetIgnoreLayerCollision isn't in this game and threw every
        // time. Camera-only walls are told apart by name now, theirs or their layer's.)
        private static int _rnSolid, _rnSolidErrs; private static string _rnSolidErr; private static readonly HashSet<string> _rnSolidWhat = new HashSet<string>();
        private static bool RnSolidOver(float x, float y, float z)
        {
            try
            {
                foreach (var col in Physics.OverlapBox(new Vector3(x, y + 1.5f, z), new Vector3(0.7f, 0.9f, 0.7f), Quaternion.identity, -1, QueryTriggerInteraction.Ignore))
                {
                    if (col == null || col.attachedRigidbody != null) continue;
                    string nm = col.name ?? "", ln = LayerMask.LayerToName(col.gameObject.layer) ?? "";
                    if (nm.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0 || ln.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (_rnSolidWhat.Count < 12) _rnSolidWhat.Add($"{nm} ({ln})");
                    return true;
                }
            }
            catch (Exception e) { _rnSolidErrs++; if (_rnSolidErr == null) _rnSolidErr = e.GetType().Name + ": " + e.Message; }
            return false;
        }

        private static void RnGridFinish()
        {
            int n = _rnNx * _rnNz;
            int[] count = new int[5];
            // a slot a cell or two wide that's far lower than the floor both sides of it is a seam between two floor pieces,
            // not a hole (2nd test: the row where the lanes end read 15 m down and walled every route in): floor it over
            int seams = 0;
            for (int pass = 0; pass < 2; pass++)
                for (int k = 0; k < _rnNz; k++)
                    for (int i = 0; i < _rnNx; i++)
                    {
                        int c = k * _rnNx + i; float t = _rnTop[c];
                        foreach (var (a, b) in new[] { (k > 0 ? c - _rnNx : -1, k < _rnNz - 1 ? c + _rnNx : -1), (k > 1 ? c - 2 * _rnNx : -1, k < _rnNz - 1 ? c + _rnNx : -1), (i > 0 ? c - 1 : -1, i < _rnNx - 1 ? c + 1 : -1) })
                        {
                            if (a < 0 || b < 0) continue;
                            float ta = _rnTop[a], tb = _rnTop[b];
                            if (float.IsNaN(ta) || float.IsNaN(tb)) continue;
                            float lo = Math.Min(ta, tb);
                            if (float.IsNaN(t) || t < lo - 1.5f) { _rnTop[c] = lo; seams++; break; }
                        }
                    }
            // each row's floor: the most common height in it (0.5 m buckets). The course runs along z: a row is level
            for (int k = 0; k < _rnNz; k++)
            {
                var buckets = new Dictionary<int, int>();
                for (int i = 0; i < _rnNx; i++) { float t = _rnTop[k * _rnNx + i]; if (float.IsNaN(t)) continue; int bk = Mathf.FloorToInt(t * 2f); buckets.TryGetValue(bk, out int m); buckets[bk] = m + 1; }
                float floor = float.NaN; int bestN = 0;
                foreach (var kv in buckets) if (kv.Value > bestN || (kv.Value == bestN && kv.Key < Mathf.FloorToInt(floor * 2f))) { bestN = kv.Value; floor = kv.Key * 0.5f + 0.25f; }
                for (int i = 0; i < _rnNx; i++)
                {
                    int c = k * _rnNx + i; float t = _rnTop[c];
                    byte kd = float.IsNaN(t) || float.IsNaN(floor) || t < floor - 2.5f ? (byte)4 : t > floor + 0.9f ? (byte)3 : (byte)1;
                    _rnKind[c] = kd; count[kd]++;
                }
            }
            // how far each floor cell is from anything blocked or missing (metres): two passes
            const float big = 999f, d1 = RnCell, d2 = RnCell * 1.41421f;
            for (int c = 0; c < n; c++) _rnClear[c] = _rnKind[c] == 1 ? big : 0f;
            for (int k = 0; k < _rnNz; k++)
                for (int i = 0; i < _rnNx; i++)
                {
                    int c = k * _rnNx + i; float v = _rnClear[c];
                    if (v == 0f) continue;
                    if (i > 0) v = Math.Min(v, _rnClear[c - 1] + d1);
                    if (k > 0) { v = Math.Min(v, _rnClear[c - _rnNx] + d1); if (i > 0) v = Math.Min(v, _rnClear[c - _rnNx - 1] + d2); if (i < _rnNx - 1) v = Math.Min(v, _rnClear[c - _rnNx + 1] + d2); }
                    if (i == 0 || k == 0 || i == _rnNx - 1 || k == _rnNz - 1) v = Math.Min(v, d1);
                    _rnClear[c] = v;
                }
            for (int k = _rnNz - 1; k >= 0; k--)
                for (int i = _rnNx - 1; i >= 0; i--)
                {
                    int c = k * _rnNx + i; float v = _rnClear[c];
                    if (v == 0f) continue;
                    if (i < _rnNx - 1) v = Math.Min(v, _rnClear[c + 1] + d1);
                    if (k < _rnNz - 1) { v = Math.Min(v, _rnClear[c + _rnNx] + d1); if (i < _rnNx - 1) v = Math.Min(v, _rnClear[c + _rnNx + 1] + d2); if (i > 0) v = Math.Min(v, _rnClear[c + _rnNx - 1] + d2); }
                    _rnClear[c] = v;
                }
            RnLog($"[rnr-ai] floor measured ({_rnNx}x{_rnNz} cells of {RnCell} m): {count[1]} floor, {count[3]} blocked, {count[4]} nothing ({_rnRoofs} under a roof, {seams} seam cell(s) floored over, {_rnSolid} with a wall standing on them{(_rnSolidWhat.Count > 0 ? ": " + string.Join(", ", _rnSolidWhat) : "")}{(_rnSolidErrs > 0 ? $"; that check failed {_rnSolidErrs}x: {_rnSolidErr}" : "")}); lanes at y {_rnLaneY:0.0}, the goal's floor y {_rnGoal.y:0.0}");
        }

        // ---- routes on the measured floor: A*, 8 ways, never up a step of more than 1 m (the drop out of the lanes is one way) ----
        private static readonly List<Vector3> _rnPartial = new List<Vector3>();
        private static readonly int[] _rnDi = { 1, -1, 0, 0, 1, 1, -1, -1 }, _rnDk = { 0, 0, 1, -1, 1, -1, 1, -1 };
        private static string _rnWhy = ""; private static int _rnReached = -1;
        private static List<Vector3> RnRoute(Vector3 from, Vector3 to, float clear, int maxNodes = 40000, float stepUp = 1.0f)
        {
            _rnWhy = ""; _rnReached = -1;
            if (!_rnGridDone) { _rnWhy = "floor not measured yet"; return null; }
            int s = RnNearestFree(from, clear), g = RnNearestFree(to, clear);
            if (s < 0 || g < 0) { _rnWhy = s < 0 ? "no free floor at the start" : "no free floor at the goal"; return null; }
            int n = _rnNx * _rnNz;
            var gs = new float[n]; var came = new int[n];
            for (int c = 0; c < n; c++) { gs[c] = float.MaxValue; came[c] = -1; }
            var pq = new PriorityQueue<int, float>();
            gs[s] = 0f; pq.Enqueue(s, 0f);
            Vector3 gp = RnCellPos(g);
            int visited = 0; float bestH = float.MaxValue;
            while (pq.Count > 0 && visited < maxNodes)
            {
                int c = pq.Dequeue(); visited++;
                if (c == g) break;
                float hh = RnDist(RnCellPos(c), gp); if (hh < bestH) { bestH = hh; _rnReached = c; }
                int ci = c % _rnNx, ck = c / _rnNx;
                for (int d = 0; d < 8; d++)
                {
                    int ni = ci + _rnDi[d], nk = ck + _rnDk[d];
                    if (ni < 0 || nk < 0 || ni >= _rnNx || nk >= _rnNz) continue;
                    int nc = nk * _rnNx + ni;
                    if (!RnFree(nc, clear) || _rnTop[nc] - _rnTop[c] > stepUp) continue;
                    // (keep away from things a bit more than we have to: a ball down the middle)
                    float step = (d < 4 ? 1f : 1.41421f) * RnCell * (1f + 1.5f / Math.Max(_rnClear[nc] - clear + 1f, 0.6f));
                    float ng = gs[c] + step;
                    if (ng >= gs[nc]) continue;
                    gs[nc] = ng; came[nc] = c;
                    pq.Enqueue(nc, ng + RnDist(RnCellPos(nc), gp));
                }
            }
            if (came[g] < 0 && g != s)
            {
                _rnWhy = visited >= maxNodes ? $"gave up after {visited} cells" : $"ran out of floor after {visited} cells";
                if (_rnReached >= 0) { _rnPartial.Clear(); for (int c = _rnReached; c >= 0; c = came[c]) { _rnPartial.Add(RnCellPos(c)); if (c == s) break; } }
                return null;
            }
            var path = new List<Vector3>();
            for (int c = g; c >= 0; c = came[c]) { path.Add(RnCellPos(c)); if (c == s) break; }
            path.Reverse();
            return path;
        }
        private static int RnNearestFree(Vector3 p, float clear)
        {
            int c0 = RnCellOf(p);
            if (c0 < 0) return -1;
            if (RnFree(c0, clear) && Math.Abs(_rnTop[c0] - p.y) < 4f) return c0;
            int ci = c0 % _rnNx, ck = c0 / _rnNx, best = -1; float bd = float.MaxValue;
            for (int r = 1; r <= 6; r++)
            {
                for (int a = -r; a <= r; a++)
                    for (int e = -r; e <= r; e++)
                    {
                        if (Math.Abs(a) != r && Math.Abs(e) != r) continue;
                        int ni = ci + a, nk = ck + e;
                        if (ni < 0 || nk < 0 || ni >= _rnNx || nk >= _rnNz) continue;
                        int nc = nk * _rnNx + ni;
                        if (!RnFree(nc, clear) || Math.Abs(_rnTop[nc] - p.y) > 4f) continue;
                        float d = a * a + e * e; if (d < bd) { bd = d; best = nc; }
                    }
                if (best >= 0) return best;
            }
            return -1;
        }
        // can a bean run straight from a to c? (floor all the way, no step up of more than 1 m)
        private static bool RnClearLine(Vector3 a, Vector3 c)
        {
            if (!_rnGridDone) return true;
            float len = RnDist(a, c); int steps = Math.Max(1, Mathf.CeilToInt(len / 0.75f));
            int prev = RnCellOf(a);
            for (int i = 1; i <= steps; i++)
            {
                int cc = RnCellOf(Vector3.Lerp(a, c, i / (float)steps));
                if (cc < 0 || _rnKind[cc] != 1) return false;
                if (prev >= 0 && _rnKind[prev] == 1 && _rnTop[cc] - _rnTop[prev] > 1.0f) return false;
                prev = cc;
            }
            return true;
        }

        // each ball's route to the goal, again when it's been knocked off it (at most once a second)
        private static void RnBallRoute(RnBall x, float now, bool force)
        {
            if (!_rnGridDone || !_rnGoalFound) return;
            if (now < x.PathAt + (x.Path == null && x.Tries > 0 ? 3f : force ? 0f : 1f)) return;
            x.PathAt = now; x.Tries++;
            Vector3 goal = _rnGoal; goal.y = _rnGoal.y + 0.5f;
            string why = ""; Vector3 got = Vector3.zero; bool gotAny = false;
            // (a ball goes up a little step a bean couldn't climb when it's pushed: 1.6 m)
            foreach (float clear in new[] { x.R + 0.2f, x.R - 0.6f, x.R - 1.4f, 1.2f })
            {
                var path = RnRoute(new Vector3(x.Pos.x, x.Pos.y - x.R, x.Pos.z), goal, clear, 40000, 1.6f);
                if (path == null)
                {
                    why += $" {clear:0.0} m: {_rnWhy}" + (_rnReached >= 0 ? $" (got to ({RnCellPos(_rnReached).x:0}, {RnCellPos(_rnReached).y:0.0}, {RnCellPos(_rnReached).z:0}))" : "") + ";";
                    if (_rnReached >= 0 && (!gotAny || RnCellPos(_rnReached).z > got.z)) { got = RnCellPos(_rnReached); gotAny = true; x.Partial = new List<Vector3>(_rnPartial); }
                    continue;
                }
                bool first = x.Path == null;
                x.Path = path; x.PathClear = clear; x.PathI = 0; _rnRoutes++;
                if (first) { RnLog($"[rnr-ai] team {x.Team}'s ball: a route of {path.Count * RnCell:0} m to the goal, {clear:0.0} m clear of things either side{why}"); RnMap(); }
                else if (_rnReplans++ < 30) RnLog($"[rnr-ai] {now - _rnStartAt:0.0} s: team {x.Team}'s ball knocked off its route at ({x.Pos.x:0}, {x.Pos.z:0}): a new one, {path.Count * RnCell:0} m, {clear:0.0} m clear");
                return;
            }
            if (x.Path == null && x.Tries <= 2)
            {
                RnLog($"[rnr-ai] team {x.Team}'s ball: no route to the goal on the measured floor from ({x.Pos.x:0}, {x.Pos.y:0.0}, {x.Pos.z:0}):{why} following the lane instead");
                if (x.Tries == 1) { _rnMapAnyway++; RnMap(); }
                if (gotAny && x.Tries == 1) RnProbe(got);
            }
        }
        // what the floor looks like just past where a route stopped (for the log)
        private static void RnProbe(Vector3 at)
        {
            var sb = new System.Text.StringBuilder($"[rnr-ai]   floor round ({at.x:0}, {at.z:0}), 1.5 m cells, x across, z up (height above that spot / # blocked / . nothing):");
            int c0 = RnCellOf(at); if (c0 < 0) return;
            int ci = c0 % _rnNx, ck = c0 / _rnNx;
            for (int e = 6; e >= -3; e--)
            {
                sb.Append($"\n      z {_rnZ0 + (ck + e + 0.5f) * RnCell,6:0}: ");
                for (int a = -8; a <= 8; a++)
                {
                    int ni = ci + a, nk = ck + e;
                    if (ni < 0 || nk < 0 || ni >= _rnNx || nk >= _rnNz) { sb.Append("   ?  "); continue; }
                    int nc = nk * _rnNx + ni;
                    sb.Append(_rnKind[nc] == 4 ? "    . " : _rnKind[nc] == 3 ? $"#{_rnTop[nc] - at.y,4:+0.0;-0.0} " : $"{_rnTop[nc] - at.y,5:+0.0;-0.0} ");
                }
            }
            RnLog(sb.ToString());
        }

        // the map (3 m a character, the course going up the page): '.' floor, '#' blocked, ' ' nothing, team digits the routes
        private static bool _rnMapped; private static int _rnMapAnyway;
        private static void RnMap()
        {
            if (_rnMapped) return;
            bool all = true; foreach (var x in _rnBalls) if (x.Path == null) all = false;
            if (!all && _rnMapAnyway == 0) return;
            _rnMapped = true;
            try
            {
                var marks = new Dictionary<int, char>();
                foreach (var x in _rnBalls)
                {
                    var route = x.Path ?? x.Partial; if (route == null) continue;
                    char m0 = x.Path != null ? (char)('0' + x.Team) : (char)('a' + x.Team);
                    foreach (var q in route) { int c = RnCellOf(q); if (c >= 0) marks[(c / _rnNx / 2) * 10000 + (c % _rnNx) / 2] = m0; }
                }
                var sb = new System.Text.StringBuilder("[rnr-ai] the course (3 m a character, the start at the bottom, the goal at the top; team digits: routes, letters a/b/c: as far as a route got):");
                for (int k = _rnNz - 1; k >= 0; k -= 2)
                {
                    sb.Append($"\n    {_rnZ0 + (k + 0.5f) * RnCell,6:0} ");
                    for (int i = 0; i < _rnNx; i += 2)
                    {
                        int c = k * _rnNx + i;
                        char ch = _rnKind[c] == 1 ? '.' : _rnKind[c] == 3 ? '#' : ' ';
                        if (marks.TryGetValue((k / 2) * 10000 + i / 2, out char m)) ch = m;
                        sb.Append(ch);
                    }
                }
                RnLog(sb.ToString());
            }
            catch { }
        }

        // ---- per team, every 0.3 s: where each ball's going, who's near enough to push and from which side ----
        private static void RnPlan(float now)
        {
            if (now < _rnPlanAt) return;
            _rnPlanAt = now + 0.3f;
            foreach (var kv in _rn) if (_bots.TryGetValue(kv.Key, out var bb) && bb.Agent != null) kv.Value.Pos = bb.Agent.transform.position;
            // one bot in three on each team is a bit dumb: it pushes the ball the wrong way for 2-3 seconds
            if (!_rnDumbSet && _rnStartAt > 0f && now > _rnStartAt + 0.5f)
            {
                _rnDumbSet = true;
                var byTeam = new Dictionary<int, List<uint>>();
                foreach (var kv in _rn) { if (kv.Value.Team < 0) continue; if (!byTeam.TryGetValue(kv.Value.Team, out var l)) byTeam[kv.Value.Team] = l = new List<uint>(); l.Add(kv.Key); }
                foreach (var kv in byTeam)
                {
                    kv.Value.Sort(); int n = 0;
                    for (int i = 0; i < kv.Value.Count; i++) if (i % 3 == 1) { _rn[kv.Value[i]].Dumb = true; n++; }
                    RnLog($"[rnr-ai] team {kv.Key}: {kv.Value.Count} bot(s), {n} of them a bit dumb");
                }
            }
            foreach (var x in _rnBalls)
            {
                if (x.Path == null) RnBallRoute(x, now, true);
                if (x.Path != null)
                {
                    // where it is on its route; knocked more than 4 m off it: a new route
                    int best = x.PathI; float bd = float.MaxValue;
                    for (int i = Math.Max(0, x.PathI - 10); i < Math.Min(x.Path.Count, x.PathI + 40); i++) { float d = RnDist(x.Path[i], x.Pos); if (d < bd) { bd = d; best = i; } }
                    x.PathI = best;
                    if (bd > 4f && !x.InStage1) { RnBallRoute(x, now, false); best = x.PathI; }
                    int ahead = Math.Min(x.Path.Count - 1, best + Mathf.CeilToInt(6f / RnCell));
                    // (not straight across a corner: the ball got pushed into posts aiming at a point round the far side)
                    float need = Math.Min(x.PathClear, x.R) - 0.5f;
                    int aimI = Math.Min(x.Path.Count - 1, best + 1);
                    for (int i = ahead; i > best + 1; i--) if (RnBallLine(x.Pos, x.Path[i], need)) { aimI = i; break; }
                    x.Aim = x.Path[aimI];
                }
                else x.Aim = RnLaneAim(x);
                Vector3 d0 = RnFlat(x.Aim - x.Pos) - RnFlat(x.Vel) * 0.4f;
                x.Dir = d0.sqrMagnitude > 0.01f ? d0.normalized : RnFlat(_rnGoal - x.Pos).normalized;
                // the first stage (the floor bumpers): straight on down the lane, from behind; the bumpers knock it about,
                // nobody runs round to steer it, they just stay behind the ball
                if (x.InStage1) x.Dir = new Vector3(0f, 0f, x.Fwd);
                // stopped while being pushed (on a post, a wedge): rolled off round the side away from what holds it, for 3 s
                // or until it's 3.5 m on (23 Nov: team 2's ball sat on a post for 26 s while a +-50 degree nudge each way
                // for 2 s kept putting it back on it), then a new route from where it is
                if (now < x.BiasUntil)
                {
                    if (RnDist(x.Pos, x.StopAt) > 3.5f) { x.BiasUntil = now; x.PathAt = -10f; RnBallRoute(x, now, true); }
                    else x.Dir = x.FreeDir;
                }
                bool pushed = x.Pushers > 0;
                if (pushed && RnFlat(x.Vel).magnitude < 0.6f && x.Pos.y > _rnGoal.y + 2f)
                {
                    if (x.StopSince < 0f) x.StopSince = now;
                    else if (now - x.StopSince > 2f && now >= x.BiasUntil)
                    {
                        x.Stops++; x.StopSince = -1f;
                        x.SameStops = RnDist(x.Pos, x.StopAt) < 2.5f && now - x.StopTime < 15f ? x.SameStops + 1 : 0;
                        x.StopAt = x.Pos; x.StopTime = now;
                        string how = RnUnstick(x, now);
                        if (_rnStopLogs++ < 30) RnLog($"[rnr-ai] {now - _rnStartAt:0.0} s: team {x.Team}'s ball stuck at ({x.Pos.x:0}, {x.Pos.z:0}) with {x.Pushers} pushing{(x.SameStops > 0 ? $" ({x.SameStops + 1}x here)" : "")}: {how}");
                    }
                }
                else x.StopSince = -1f;

                // On the last stretch of its lane (the second triangle bumpers to the lip), one of the team goes on ahead by
                // itself, drops down and waits for another team's ball to stop it rolling down
                if (!_rnDefTeams.Contains(x.Team) && RnLastStretch(x) && RnEnemyLeft(x.Team))
                {
                    _rnDefTeams.Add(x.Team);
                    RnState pick = null; uint pickId = 0; float most = float.MinValue; int mates = 0;
                    foreach (var kv in _rn)
                    {
                        var o = kv.Value; if (o.Team != x.Team) continue; mates++;
                        if (o.Dumb || o.Pos.y < _rnLaneY - 2f) continue;
                        float fw = o.Pos.z * x.Fwd;                                 // the one furthest on (nearest the lip)
                        if (fw > most) { most = fw; pick = o; pickId = kv.Key; }
                    }
                    if (pick != null && mates >= 3)
                    {
                        pick.Def = 1; pick.Slot = 0f; pick.Near = false;
                        float laneC = float.IsNaN(x.StartX) ? x.Pos.x : x.StartX;
                        pick.DefSide = x.Pos.x <= laneC ? 1f : -1f;                // round the side of the ball with more room
                        RnLog($"[rnr-ai] {now - _rnStartAt:0.0} s: team {x.Team}'s ball is on the last stretch at ({x.Pos.x:0}, {x.Pos.z:0}): bot {pickId} goes on ahead and down to stop the others' balls");
                    }
                    else RnLog($"[rnr-ai] {now - _rnStartAt:0.0} s: team {x.Team}'s ball is on the last stretch: nobody to spare to go down ({mates} bot(s))");
                }

                // the team's bots near enough (and on its level) push, spread round the back of it from left to right
                var near = new List<RnState>();
                foreach (var s in _rn.Values)
                {
                    if (s.Team != x.Team) continue;
                    if (s.Def == 1 || s.Def == 2) { s.Near = false; continue; }
                    s.Near = RnDist(s.Pos, x.Pos) < x.R + 12f && Math.Abs(s.Pos.y - (x.Pos.y - x.R)) < 3f;
                    if (s.Near) near.Add(s);
                }
                x.Pushers = 0;
                Vector3 perp = new Vector3(-x.Dir.z, 0f, x.Dir.x);
                near.Sort((a, c) => Vector3.Dot(RnFlat(a.Pos - x.Pos), perp).CompareTo(Vector3.Dot(RnFlat(c.Pos - x.Pos), perp)));
                float span = x.InStage1 ? Math.Min(22f, 7f * (near.Count - 1)) : Math.Min(60f, 14f * (near.Count - 1));
                for (int i = 0; i < near.Count; i++)
                {
                    near[i].Slot = near.Count == 1 ? 0f : Mathf.Lerp(-span, span, i / (float)(near.Count - 1));
                    if (RnDist(near[i].Pos, x.Pos) < x.R + 2.5f) x.Pushers++;
                }
            }
        }

        // the ball itself (not just a bean) fits along the straight line from a to c: floor all the way with this much room
        private static bool RnBallLine(Vector3 a, Vector3 c, float need)
        {
            if (!_rnGridDone) return true;
            float len = RnDist(a, c); int steps = Math.Max(1, Mathf.CeilToInt(len / 0.75f));
            for (int i = 1; i <= steps; i++)
            {
                int cc = RnCellOf(Vector3.Lerp(a, c, i / (float)steps));
                if (cc < 0 || _rnKind[cc] != 1 || _rnClear[cc] < need) return false;
            }
            return true;
        }

        // a ball that's stopped: what's holding it (blocked cells round it on the map) and the way off it, mostly sideways
        // round it on the side nearer where it's going, a little back from it; stuck there again: the other side, and more
        // back off it. Nothing on the map: 70 degrees off the route, each way in turn.
        private static string RnUnstick(RnBall x, float now)
        {
            Vector3 fwd = x.Dir, o = Vector3.zero; int cnt = 0;
            float reach = x.R + 2.5f;
            int c0 = RnCellOf(x.Pos);
            if (_rnGridDone && c0 >= 0)
            {
                int r = Mathf.CeilToInt(reach / RnCell), ci = c0 % _rnNx, ck = c0 / _rnNx;
                for (int dk = -r; dk <= r; dk++)
                    for (int di = -r; di <= r; di++)
                    {
                        int i = ci + di, k = ck + dk;
                        if (i < 0 || k < 0 || i >= _rnNx || k >= _rnNz) continue;
                        int c = k * _rnNx + i;
                        if (_rnKind[c] != 3) continue;
                        Vector3 q = RnFlat(RnCellPos(c) - x.Pos); float d = q.magnitude;
                        if (d < 0.1f || d > reach) continue;
                        o += q / (d * d); cnt++;
                    }
            }
            string how;
            if (cnt > 0 && o.sqrMagnitude > 1e-6f)
            {
                o = o.normalized;
                Vector3 side = new Vector3(-o.z, 0f, o.x);
                if (Vector3.Dot(side, fwd) < 0f) side = -side;
                if (x.SameStops % 2 == 1) side = -side;
                float back = x.SameStops >= 2 ? 0.8f : 0.35f;
                x.FreeDir = (side - o * back).normalized;
                float ang = Vector3.SignedAngle(fwd, o, Vector3.up);
                how = $"held by something {(Math.Abs(ang) < 45f ? "in front" : Math.Abs(ang) > 135f ? "behind" : ang > 0f ? "on its right" : "on its left")} ({cnt} blocked cell(s) round it): " +
                      $"rolled off to the {(Vector3.SignedAngle(fwd, x.FreeDir, Vector3.up) > 0f ? "right" : "left")} for 3 s";
            }
            else
            {
                float a = (x.Stops % 2 == 1 ? 1f : -1f) * 70f;
                x.FreeDir = Quaternion.Euler(0f, a, 0f) * fwd;
                how = $"nothing on the map round it: off at {a:+0;-0} degrees for 3 s";
            }
            x.BiasUntil = now + 3f;
            x.Dir = x.FreeDir;
            return how;
        }

        // A team on a ball (23 Nov: better but still quite fast; a full team of bots took it at 5.5-8.4 m/s
        // through the bumpers where a player alone averages 3-4.7). Thinning their braces (RnrBraceProbe) did little, as
        // most of it is their bodies running into it, all lined up behind it at full speed, which real players never are.
        // So with two or more beans on a ball (bots or players: anyone who braced it in the last 0.3 s), the speed they add
        // the way they push it fades back over ~0.4 s above 4.6 m/s for two, a quarter more for each more, 5.6 for six or
        // more. Alone it's the game's own push, untouched; downhill (falling over 1 m/s) and sideways knocks too.
        private static float _rnGovAt = -1f, _rnGovCut; private static int _rnGovSteps, _rnGovMax;
        private static float RnTeamCap(int n) => 4.6f + 0.25f * (Math.Min(n, 6) - 2);
        private static void RnGovern()
        {
            float t = Time.time;
            float dt = _rnGovAt < 0f ? 0f : Mathf.Clamp(t - _rnGovAt, 0f, 0.1f);
            _rnGovAt = t;
            if (dt <= 0f) return;
            float keep = Mathf.Exp(-dt / 0.4f);
            foreach (var x in _rnBalls)
            {
                try
                {
                    if (x.Rb == null) continue;
                    int n = RnrBraceProbe.Count(x.Rb.Pointer, t, 0.3f, out Vector3 pd);
                    if (n > _rnGovMax) _rnGovMax = n;
                    if (n < 2 || pd.sqrMagnitude < 0.04f) continue;
                    pd.Normalize();
                    Vector3 v = x.Rb.velocity;
                    if (v.y < -1f) continue;
                    float along = v.x * pd.x + v.z * pd.z, cap = RnTeamCap(n);
                    if (along <= cap) continue;
                    float cut = (along - cap) * (1f - keep);
                    Vector3 dv = -pd * cut;
                    x.Rb.velocity = v + dv;
                    // it rolls: take the spin that goes with that speed off too, or the floor turns it straight back into speed
                    x.Rb.angularVelocity += Vector3.Cross(Vector3.up, dv) / x.R;
                    _rnGovSteps++; _rnGovCut += cut;
                }
                catch { }
            }
        }

        // no route: up the lane (straight on, drawn back to the lane's middle: where the ball started), and once it's
        // down out of the lanes, at the goal
        private static Vector3 RnLaneAim(RnBall x)
        {
            float floorY = x.Pos.y - x.R;
            if (float.IsNaN(x.StartX) || floorY < _rnLaneY - 3f || float.IsNaN(_rnLaneY)) return _rnGoal;
            float sign = _rnGoal.z >= x.Pos.z ? 1f : -1f;
            return new Vector3(x.Pos.x + Mathf.Clamp((x.StartX - x.Pos.x) * 0.8f, -4f, 4f), x.Pos.y, x.Pos.z + sign * 8f);
        }

        // where to run to push ball x along x.Dir from our slot (degrees round its back), going round it first when we're
        // in front of it (Fall Ball's push)
        private static Vector3 RnPushMove(RnState s, Vector3 p, RnBall x, Vector3 d, Vector3 xPos, Vector3 xVel, out bool pushing)
        {
            pushing = false;
            float R = x.R, dist = RnDist(p, xPos);
            Vector3 b = xPos + RnFlat(xVel) * Mathf.Clamp(dist / (RnRun + 0.5f), 0f, 0.6f); b.y = p.y;
            Vector3 e = Quaternion.Euler(0f, s.Slot * (0.5f + 0.5f * Mathf.Clamp01((dist - R - 1.2f) / 5f)), 0f) * d;   // our side of its back
            Vector3 rel = p - b; rel.y = 0f;
            float along = Vector3.Dot(rel, e);
            Vector3 perp = new Vector3(-e.z, 0f, e.x);
            float lat = Vector3.Dot(rel, perp);
            if (along < -R * 0.7f && Math.Abs(lat) < R * 0.6f)
            {
                pushing = true;
                Vector3 aim = b + d * 3f - perp * lat * 0.5f;
                s.Doing = "pushes";
                return RnFlat(aim - p).normalized;
            }
            Vector3 behind = b - e * (R + 1.2f);
            if (Math.Abs(lat) > 1f) s.RoundSide = lat >= 0f ? 1f : -1f;
            Vector3 toBehind = RnFlat(behind - p);
            Vector3 cc = RnFlat(b - p);
            float tt = toBehind.sqrMagnitude > 0.01f ? Mathf.Clamp01(Vector3.Dot(cc, toBehind) / toBehind.sqrMagnitude) : 0f;
            if (RnDist(p + toBehind * tt, b) < R + 1.0f && along > -R)
            {
                // in front of it or beside it: round its side and in behind it
                Vector3 wp = b + perp * s.RoundSide * (R + 2.0f) - e * (R * 0.9f);
                s.Doing = "goes round";
                return RnFlat(wp - p).normalized;
            }
            s.Doing = "gets behind";
            return toBehind.sqrMagnitude > 0.01f ? toBehind.normalized : Vector3.zero;
        }

        // run to a spot: straight when the floor allows, else along a route round the walls (worked out again every 0.75 s
        // or when the spot moves)
        private static Vector3 RnGo(RnState s, Vector3 p, Vector3 spot, float now, float stopAt = 0.8f)
        {
            Vector3 to = RnFlat(spot - p);
            if (to.magnitude <= stopAt) return Vector3.zero;
            if (RnClearLine(p, spot)) { s.Route = null; return to.normalized * Mathf.Clamp01(to.magnitude / 3f); }
            if (s.Route == null || now > s.RouteAt + 0.75f || RnDist(s.RouteTo, spot) > 5f)
            {
                s.RouteAt = now; s.RouteTo = spot; s.Route = RnRoute(p, spot, 0.75f, 15000); s.RouteI = 0;
            }
            if (s.Route == null || s.Route.Count == 0) return to.normalized;
            // the furthest point along the route we can run straight at (a few ahead)
            int bi = s.RouteI;
            for (int i = s.RouteI; i < Math.Min(s.Route.Count, s.RouteI + 12); i++) if (RnClearLine(p, s.Route[i])) bi = i;
            s.RouteI = bi;
            Vector3 w = RnFlat(s.Route[bi] - p);
            return w.sqrMagnitude > 0.01f ? w.normalized : to.normalized;
        }

        private static void RnrThink(Bot b, MotorTaskCollection tasks, float now)
        {
            if (!_rn.TryGetValue(b.NetId, out var s)) { RnrSetup(b); s = _rn[b.NetId]; }
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            var grab = tasks.GetTask<MotorTaskGrab>(); if (grab != null) grab.isRequested = false;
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
            if (_rnStartAt < 0f) _rnStartAt = now;
            if (s.Team < 0) { s.Team = Round.TeamOfPlaying(b.NetId); if (b.Fgcc != null && s.Team >= 0) b.Fgcc.SetTeamID(s.Team); }
            if (_rnFrame != Time.frameCount)
            {
                _rnFrame = Time.frameCount;
                RnrBraceProbe.Apply();
                RnrBraceProbe.BotChars.Clear();
                foreach (var o in _bots.Values) if (o.Fgcc != null) RnrBraceProbe.BotChars.Add(o.Fgcc.Pointer);
                RnLogData(b);
                RnSoloSample();
                RnGatherBalls(now);
                RnGridStep(800);
                foreach (var x in _rnBalls) { try { x.Pos = x.Rb.position; x.Vel = x.Rb.velocity; } catch { } }
                RnGovern();
                RnPlan(now);
            }
            s.Pos = p;
            RnBall ball = _rnBalls.Find(o => o.Team == s.Team);

            Vector3 want = Vector3.zero; bool contact = false;
            s.Doing = ball == null ? "idle (no ball)" : "idle";
            if (ball != null && now >= Round.GoTime + s.React)
            {
                // where we think the ball is (see Reaction)
                Vector3 bPos = ball.Pos, bVel = ball.Vel;
                {
                    Vector3 expect = s.SeenBallPos + s.SeenBallVel * (now - s.SeenBallAt);
                    bool asExpected = s.SeenBallAt >= 0f && RnDist(expect, ball.Pos) < 0.7f && RnFlat(ball.Vel - s.SeenBallVel).magnitude < 1.5f;
                    if (s.SeenBallAt < 0f || asExpected) { s.SeenBallPos = ball.Pos; s.SeenBallVel = ball.Vel; s.SeenBallAt = now; s.SurpriseAt = -1f; }
                    else
                    {
                        if (s.SurpriseAt < 0f) s.SurpriseAt = now;
                        if (now - s.SurpriseAt >= s.Reaction) { s.SeenBallPos = ball.Pos; s.SeenBallVel = ball.Vel; s.SeenBallAt = now; s.SurpriseAt = -1f; _rnReacts++; }
                        else { bPos = expect; bPos.y = ball.Pos.y; bVel = s.SeenBallVel; }
                    }
                }
                float ballFloor = ball.Pos.y - ball.R;
                if (s.Def == 1 || s.Def == 2)
                {
                    s.Slot = 0f;
                    want = RnDefendMove(b, s, p, ball, now, out contact);
                }
                else if (s.Near)
                {
                    // Not on the spot (22 Nov: as soon as the ball went off track they were all there instantly): each bot
                    // looks again at which way the ball should go every ~0.6-1 s. In the first stage it's straight on anyway
                    bool st1 = ball.InStage1;
                    if (st1 || s.SeenDir.sqrMagnitude < 0.5f) { s.SeenDir = ball.Dir; s.DirAt = now + s.ReactDir; }
                    else if (now >= s.DirAt) { s.SeenDir = ball.Dir; s.DirAt = now + s.ReactDir * (0.8f + 0.4f * (float)_rng.NextDouble()); }
                    Vector3 dir = s.SeenDir;
                    // a dumb one: now and then (every 8-16 s, not in the first stage) the wrong way for 2-3 s
                    if (s.Dumb && !st1)
                    {
                        if (s.NextDumb <= 0f) s.NextDumb = now + 3f + (float)_rng.NextDouble() * 8f;
                        if (now >= s.NextDumb && now >= s.DumbUntil)
                        {
                            s.DumbUntil = now + 2f + (float)_rng.NextDouble();
                            s.DumbAngle = (_rng.NextDouble() < 0.5 ? -1f : 1f) * (70f + (float)_rng.NextDouble() * 60f);
                            s.NextDumb = s.DumbUntil + 8f + (float)_rng.NextDouble() * 8f; _rnDumbs++;
                        }
                        if (now < s.DumbUntil) dir = Quaternion.Euler(0f, s.DumbAngle, 0f) * dir;
                    }
                    want = RnPushMove(s, p, ball, dir, bPos, bVel, out contact);
                    // Push like a person, not a machine (the pace limiter that was here made them crawl behind the ball,
                    // 22 Nov; the game's push is the same for everyone and
                    // weight doesn't slow it, measured): every 3-7 s of pushing a bot loses it for 0.4-1.2 s: lets off,
                    // hops, or drifts off to the side, and runs back in.
                    if (s.LapseUntil > now)
                    {
                        if (s.LapseKind == 0) want = Vector3.zero;
                        else if (s.LapseKind == 1) { if (now - s.LapseStart < 0.1f) s.JumpUntil = now + 0.15f; }
                        else want = new Vector3(-dir.z, 0f, dir.x) * s.LapseSide * 0.8f + dir * 0.3f;
                        s.Doing = s.LapseKind == 0 ? "lets off" : s.LapseKind == 1 ? "hops" : "drifts off";
                        contact = false;
                    }
                    else if (contact)
                    {
                        if (s.PushSince < 0f) { s.PushSince = now; s.PushFor = 3f + (float)_rng.NextDouble() * 4f; }
                        else if (now - s.PushSince > s.PushFor)
                        {
                            s.PushSince = -1f; s.LapseStart = now; s.LapseUntil = now + 0.4f + (float)_rng.NextDouble() * 0.8f; _rnLapses++;
                            double r = _rng.NextDouble(); s.LapseKind = r < 0.5 ? 0 : r < 0.75 ? 1 : 2; s.LapseSide = _rng.NextDouble() < 0.5 ? -1f : 1f;
                        }
                    }
                    else s.PushSince = -1f;
                    // The lip at the end of the lane (a 1.1 m kicker the ball has to go up and over): everyone behind it spams
                    // jump into it while pushing, like players do there
                    if (RnAtLip(ball) && RnDist(p, ball.Pos) < ball.R + 2.5f && (p.z - ball.Pos.z) * ball.Fwd < 0.5f && now >= s.LapseUntil)
                    {
                        if (now >= s.NextHop) { s.JumpUntil = now + 0.15f; s.NextHop = now + 0.28f + (float)_rng.NextDouble() * 0.25f; _rnLipJumps++; }
                        s.Doing = "spam jumps at the lip";
                    }
                    if (s.Dumb && now < s.DumbUntil) s.Doing = "dumb: " + s.Doing;
                }
                else if (p.y < ballFloor - 4f && ballFloor > _rnLaneY - 3f)
                {
                    // Fell off (teleported down into the funnel) while the ball's still up in our lane: under it, at the foot of
                    // the lane's end wall, jumping now and then like people do down there. The lane's
                    // ~8 m up: they can't reach it.
                    if (float.IsNaN(s.UnderOff)) s.UnderOff = (float)(_rng.NextDouble() * 5.0 - 2.5);
                    Vector3 spot = new Vector3(ball.Pos.x + s.UnderOff, p.y, _rnLaneEndZ() + ball.Fwd * 1.8f);
                    if (RnDist(p, spot) > 1.3f)
                    {
                        want = RnGo(s, p, spot, now, 0.6f);
                        s.Doing = "goes under our ball";
                    }
                    else
                    {
                        want = new Vector3(0f, 0f, -ball.Fwd) * 0.25f;          // facing the wall, leaning on it
                        if (now >= s.NextHop) { s.JumpUntil = now + 0.15f; s.NextHop = now + 0.45f + (float)_rng.NextDouble() * 0.8f; }
                        s.Doing = "jumps under our ball";
                    }
                }
                else
                {
                    // to the back of it
                    Vector3 spot = bPos - ball.Dir * (ball.R + 2f); spot.y = p.y;
                    want = RnGo(s, p, spot, now, 0.5f);
                    if (want.sqrMagnitude < 0.01f) want = RnFlat(bPos - p).normalized;
                    s.Doing = "runs to the ball";
                }
                // teammates a little apart (the crowd round the ball: not on top of each other)
                Vector3 sep = Vector3.zero;
                foreach (var o in _rn.Values)
                {
                    if (o == s || o.Team != s.Team) continue;
                    Vector3 dd = RnFlat(p - o.Pos); float m = dd.magnitude;
                    if (m < 1.8f && m > 0.01f) sep += dd / m * (1.8f - m) / 1.8f;
                }
                if (sep.sqrMagnitude > 0.0001f) want += sep * (contact ? 0.3f : 0.7f);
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

            if (want.sqrMagnitude > 0.0004f)
            {
                float mag = Mathf.Min(want.magnitude, 1f);
                Vector3 wdir = want.normalized;
                if (s.LastDir.sqrMagnitude > 0.01f)
                    wdir = Vector3.RotateTowards(s.LastDir.normalized, wdir, 600f * Mathf.Deg2Rad * Math.Max(Time.fixedDeltaTime, 0.005f), 0f);
                s.LastDir = wdir;
                want = wdir * mag * s.Speed;
            }
            if (mv != null) { mv.DesiredMove = want; mv.isRequested = want.sqrMagnitude > 0.0004f; }
            if (jump != null) jump.isRequested = now < s.JumpUntil;
            if (dive != null) dive.isRequested = now < s.DiveUntil;

            // ---- what happened ----
            _rnDoingFrames[s.Doing] = _rnDoingFrames.TryGetValue(s.Doing, out int fr) ? fr + 1 : 1;
            if (s.StillSince < 0f || RnDist(p, s.StillPos) > 1f) { s.StillPos = p; s.StillSince = now; }
            else if (now - s.StillSince > 3f && now >= s.StillLogAt && !contact)
            {
                bool meant = want.sqrMagnitude < 0.09f && !s.Doing.StartsWith("idle");
                if (!meant)
                {
                    _rnStills++; s.StillLogAt = now + 8f;
                    if (_rnStillLogs++ < 40)
                    {
                        int c = RnCellOf(p);
                        RnLog($"[rnr-ai] bot {b.NetId} (team {s.Team}) hasn't moved for {now - s.StillSince:0.0} s at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): {s.Doing}, wants {want.magnitude:0.00}, floor here {(c < 0 ? "off the map" : _rnKind[c] == 1 ? "floor" : _rnKind[c] == 3 ? "blocked" : "nothing")}" +
                              (ball != null ? $", its ball at ({ball.Pos.x:0},{ball.Pos.y:0},{ball.Pos.z:0}) {RnDist(p, ball.Pos) - ball.R:0.0} m off" : ""));
                    }
                }
            }
            if (now >= _rnLogAt)
            {
                _rnLogAt = now + 10f;
                var sb = new System.Text.StringBuilder($"[rnr-ai] {now - _rnStartAt:0} s:");
                foreach (var x in _rnBalls)
                {
                    float pr = 0f; try { pr = x.Q.GetProgressPercentage(); } catch { }
                    int team = 0, near = 0; foreach (var o in _rn.Values) if (o.Team == x.Team) { team++; if (o.Near) near++; }
                    sb.Append($" team {x.Team}: ball at ({x.Pos.x:0},{x.Pos.y:0},{x.Pos.z:0}) {pr:0}% of the way, {RnFlat(x.Vel).magnitude:0.0} m/s, {x.Pushers} pushing + {near - x.Pushers} near of {team} bot(s), stuck {x.Stops}x;");
                }
                sb.Append($" | {_rnStills} stood-still, {_rnRoutes} ball routes, {_rnDumbs} dumb pushes, {_rnReacts} late reactions to the ball being knocked about, {_rnLapses} lapses");
                sb.Append($" | probe: the game's push started {RnrBraceProbe.Starts} time(s) ({RnrBraceProbe.StartsBot} by bots), pushed {RnrBraceProbe.Pushes} step(s) ({RnrBraceProbe.PushesBot} by bots), {RnrBraceProbe.Dropped} more on the same ball in the same step left out");
                sb.Append($" | team pace held back {_rnGovSteps} frame(s), {_rnGovCut:0.0} m/s taken off in all, most beans on one ball {_rnGovMax}; {_rnLipJumps} jump(s) at the lip");
                _rnGovSteps = 0; _rnGovCut = 0f; _rnGovMax = 0;
                if (_rnSoloN > 0) sb.Append($"; a player alone on a ball: {_rnSoloSum / _rnSoloN:0.0} m/s on average, {_rnSoloMax:0.0} at most ({_rnSoloN} steps)");
                RnrBraceProbe.Starts = RnrBraceProbe.StartsBot = RnrBraceProbe.Pushes = RnrBraceProbe.PushesBot = RnrBraceProbe.Dropped = 0; _rnSoloSum = _rnSoloMax = 0f; _rnSoloN = 0;
                RnLog(sb.ToString());
                if (now - _rnStartAt > 25f && _rnDoingFrames.Count > 0)
                {
                    var tot = new System.Text.StringBuilder("[rnr-ai] time spent:");
                    int all = 0; foreach (var v in _rnDoingFrames.Values) all += v;
                    var keys = new List<string>(_rnDoingFrames.Keys); keys.Sort((a, c) => _rnDoingFrames[c].CompareTo(_rnDoingFrames[a]));
                    foreach (var k in keys) tot.Append($" {k} {100f * _rnDoingFrames[k] / all:0}%,");
                    RnLog(tot.ToString());
                    _rnDoingFrames.Clear();
                }
            }
        }

        // a real player pushing a ball with no bot near it: how fast it goes (the game's own push, as you feel it)
        private static readonly List<(uint, Vector3, GameObject, bool)> _rnReal = new List<(uint, Vector3, GameObject, bool)>();
        private static float _rnSoloSum, _rnSoloMax; private static int _rnSoloN;
        private static void RnSoloSample()
        {
            try { Players.RealPlayersEx(_rnReal); } catch { return; }
            foreach (var x in _rnBalls)
            {
                if (x.Pos.y - x.R < _rnLaneY - 2f) continue;                 // (the lanes only: downhill it rolls on its own)
                bool real = false; foreach (var (_, q, _, _) in _rnReal) if (RnDist(q, x.Pos) < x.R + 2f) real = true;
                if (!real) continue;
                bool bot = false; foreach (var o in _rn.Values) if (RnDist(o.Pos, x.Pos) < x.R + 3f) bot = true;
                if (bot) continue;
                float v = RnFlat(x.Vel).magnitude; _rnSoloSum += v; _rnSoloN++; if (v > _rnSoloMax) _rnSoloMax = v;
            }
        }

        // ---- the one who goes down to stop the others' balls ----
        private static readonly HashSet<int> _rnDefTeams = new HashSet<int>();
        private static Bounds _rnGoalBox; private static int _rnDefLogs;
        // from the second triangle bumpers on to the lip, still up in the lane
        private static bool RnLastStretch(RnBall x) =>
            !float.IsNaN(_rnLaneY) && x.Pos.y - x.R > _rnLaneY - 1.5f && (x.Pos.z - _rnLaneEndZ()) * x.Fwd > -22f;
        private static bool RnInGoal(RnBall e) =>
            e.Pos.x > _rnGoalBox.min.x - 1f && e.Pos.x < _rnGoalBox.max.x + 1f && e.Pos.z > _rnGoalBox.min.z - 1f && e.Pos.z < _rnGoalBox.max.z + 1f
            && e.Pos.y - e.R < _rnGoalBox.max.y + 2f;
        private static bool RnEnemyLeft(int team) { foreach (var e in _rnBalls) if (e.Team != team && !RnInGoal(e)) return true; return false; }

        private static Vector3 RnDefendMove(Bot b, RnState s, Vector3 p, RnBall own, float now, out bool contact)
        {
            contact = false;
            float fwd = own.Fwd;
            // The other teams' balls already down off their lanes and not in yet, that it can still get in front of (one
            // that's gone past it fast is gone): the one nearest the goal. (1st test, 23 Nov: they dropped just as another
            // ball came off its lane and spent the time chasing it from behind. A bit lower down they have time to get
            // behind it)
            RnBall tgt = null; float best = float.MinValue; bool left = false;
            foreach (var e in _rnBalls)
            {
                if (e.Team == s.Team || RnInGoal(e)) continue;
                left = true;
                if (e.Pos.y - e.R > _rnLaneY - 3f) continue;
                bool gone = (p.z - e.Pos.z) * fwd < -2f && RnFlat(e.Vel).magnitude > 4f;
                if (gone) continue;
                float pr = e.Pos.z * e.Fwd;
                if (pr > best) { best = pr; tgt = e; }
            }
            if (!left)
            {
                s.Def = 3;
                if (_rnDefLogs++ < 20) RnLog($"[rnr-ai] {now - _rnStartAt:0.0} s: bot {b.NetId} (team {s.Team}): no other team's ball left to stop, back with its team");
                return Vector3.zero;
            }
            if (s.Def == 1)
            {
                if (p.y < _rnLaneY - 4f)
                {
                    s.Def = 2;
                    if (_rnDefLogs++ < 20) RnLog($"[rnr-ai] {now - _rnStartAt:0.0} s: bot {b.NetId} (team {s.Team}) dropped down at ({p.x:0}, {p.z:0}) to wait for the others' balls");
                }
                else
                {
                    // past its own ball on the side with room, to the lip, and off the end
                    float end = _rnLaneEndZ();
                    float laneC = float.IsNaN(own.StartX) ? own.Pos.x : own.StartX;
                    Vector3 lip = new Vector3(Mathf.Clamp(own.Pos.x + s.DefSide * (own.R + 3.5f), laneC - 11f, laneC + 11f), p.y, end - fwd * 0.5f);
                    if ((p.z - end) * fwd < -1.5f) { s.Doing = "goes on ahead to drop down"; return RnGo(s, p, lip, now, 0.8f); }
                    s.Doing = "drops down";
                    return new Vector3(0f, 0f, fwd);
                }
            }
            if (tgt == null)
            {
                // nothing to stop yet: wait at the top of the slope down to the goal, in the middle (well below where the
                // balls come off their lanes, so there's time to get in front of one)
                Vector3 wait = new Vector3(_rnGoal.x, p.y, _rnLaneEndZ() + fwd * 55f);
                s.Doing = "waits for the others' ball";
                return RnGo(s, p, wait, now, 1.5f);
            }
            if (s.DefOn != tgt.Team)
            {
                s.DefOn = tgt.Team;
                if (_rnDefLogs++ < 20) RnLog($"[rnr-ai] {now - _rnStartAt:0.0} s: bot {b.NetId} (team {s.Team}) goes to stop team {tgt.Team}'s ball at ({tgt.Pos.x:0}, {tgt.Pos.z:0}), {RnFlat(tgt.Vel).magnitude:0.0} m/s");
            }
            // against the way it's rolling (or straight back up from the goal when it's barely moving), from its downhill side
            Vector3 v = RnFlat(tgt.Vel); float spd = v.magnitude;
            Vector3 down = spd > 1.5f ? v / spd : RnFlat(_rnGoal - tgt.Pos).normalized;   // the way it's going
            float dist = RnDist(p, tgt.Pos);
            float below = (p.z - tgt.Pos.z) * fwd;                     // > 0: we're further down than it, it's coming at us
            if (dist < tgt.R + 6f && below > -1f)
            {
                // on it, from its downhill side: push it back the way it came
                var w = RnPushMove(s, p, tgt, -down, tgt.Pos, tgt.Vel, out contact);
                s.Doing = contact ? "stops their ball" : "stopping their ball: " + s.Doing;
                return w;
            }
            if (below < 8f && spd > 2f)
            {
                // not far enough in front of it to turn round and meet it: on down ahead of it first, ~14 m
                Vector3 ahead = tgt.Pos + down * 14f; ahead.y = p.y;
                s.Doing = "gets ahead of their ball";
                return RnGo(s, p, ahead, now, 1f);
            }
            if (below > 2f)
            {
                // well in front of it: into its way, where it'll cross our line
                float px = tgt.Pos.x;
                if (Math.Abs(tgt.Vel.z) > 0.5f) { float t = (p.z - tgt.Pos.z) / tgt.Vel.z; if (t > 0f && t < 5f) px = tgt.Pos.x + tgt.Vel.x * t; }
                s.Doing = "gets in their ball's way";
                return RnGo(s, p, new Vector3(px, p.y, p.z), now, 0.6f);
            }
            // a slow one that's got past: round it to its downhill side
            var w2 = RnPushMove(s, p, tgt, -down, tgt.Pos, tgt.Vel, out contact);
            s.Doing = "stopping their ball: " + s.Doing;
            return w2;
        }

        // the ball's at the end of its lane, at the lip it has to go over (still up at the lanes' height)
        private static int _rnLipJumps;
        private static bool RnAtLip(RnBall x)
        {
            if (float.IsNaN(_rnLaneY) || x.Pos.y - x.R < _rnLaneY - 1.5f) return false;
            float end = _rnLaneEndZ(), along = (x.Pos.z - end) * x.Fwd;
            return along > -(x.R + 3.5f) && along < 1f;
        }

        // where the lanes end (the last row of lane floor, at the lanes' height)
        private static float _rnLaneEnd = float.NaN;
        private static float _rnLaneEndZ()
        {
            if (!float.IsNaN(_rnLaneEnd)) return _rnLaneEnd;
            if (!_rnGridDone) return 18f;
            float z = float.MinValue;
            for (int c = 0; c < _rnNx * _rnNz; c++) if (_rnKind[c] == 1 && Math.Abs(_rnTop[c] - _rnLaneY) < 1f) z = Math.Max(z, RnCellPos(c).z);
            _rnLaneEnd = z == float.MinValue ? 18f : z;
            return _rnLaneEnd;
        }

        // before GO (the intro): the balls, the goal, the floor and the routes, so nobody stands about at GO
        public static void RnrPreGo(float now)
        {
            RnGatherBalls(now);
            RnGridStep(800);
            if (_rnGridDone) foreach (var x in _rnBalls) { if (x.Path == null && x.Tries == 0) { try { x.Pos = x.Rb.position; } catch { } RnBallRoute(x, now, true); } }
        }
    }
}
