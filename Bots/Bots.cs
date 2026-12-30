// Stage 1: bots press buttons.
//
// A real player's game sends its motor tasks (move direction, jump, dive, grab...) and the character's motor agent acts
// on them. A simulated dummy (Players: Sim) has the same motor agent on the server, so a bot "presses buttons" by
// filling in that agent's task collection: MotorTaskMove (direction, world space, length 0..1), MotorTaskJump and
// MotorTaskDive (requested = button held). No AI yet, just orders from the admin panel to check the controls work.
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
        public enum Order { Idle, Follow, Flee, Walk, Wander }

        private class Bot
        {
            public uint NetId;
            public MotorAgent Agent;
            public Vector3 WalkDir;
            public float JumpUntil, DiveUntil, NextWander, NextHop;
            public MonoBehaviour Brain;          // the game's own bot script, when this map has one
            public bool BrainTried;
            public FallGuysCharacterController Fgcc;
            public int Refills;
            public float JumpHeld, DiveHeld;
            public bool OwnBlockParty;                  // our wall-reading Block Party brain
            public bool OwnDoorDash;                    // our door-trying Door Dash brain
            public bool OwnEggScramble;                 // our egg-carrying Egg Scramble brain
            public bool OwnPerfectMatch;                // our fruit-memorising Perfect Match brain
            public bool OwnRace;                        // our course-mapping race brain (Race.cs)
            public bool OwnJumpClub;                    // our beam-jumping Jump Club / Jump Showdown brain (JumpClub.cs)
            public bool OwnTail;                        // our tail chasing / keeping brain (TailTag.cs)
            public bool OwnTipToe;                      // our tile-stepping Tip Toe brain (TipToe.cs)
            public bool OwnRollOut;                     // our ring-reading Roll Out brain (RollOut.cs)
            public bool OwnHoops;                       // our hoop-jumping Hoopsie Daisy brain (HoopsBot.cs)
            public bool OwnFallBall;                    // our ball-pushing Fall Ball brain (FallBall.cs)
            public bool OwnHex;                         // our tile-saving Hex-A-Gone brain (HexAGone.cs)
            public bool OwnHoarders;                    // our ball-hoarding Hoarders brain (Hoarders.cs)
            public bool OwnRnr;                         // our ball-pushing Rock'n'Roll brain (RockNRoll.cs)
            public float NextLook, TargetX = float.NaN, React, AimOffset, HomeZ, HomeX, NextIdle;
            public Vector3 IdleSpot, Fidget;
            public readonly string[] Trail = new string[8]; public int TrailAt; public float NextTrail, FloorY = -999f;
            public float NextFidget, NextHopIdle, BaseZ, HoleX = float.NaN, HoleW;
            public bool JumpGap;
            public float HomeOff, NextHomeRoll, SlotJx, SlotJz, NextRunHop, DiveFor = float.NaN, DiveAt = -1f, TargetClear;
            public bool DiveArmed; public Vector3 RunSpot; public float NextRunSpot;
            public float NextGrabRoll = -1f, GrabUntil;
            public bool Pinned; public float PinHoleX = float.NaN;
            public GameObject GrabGo; public Vector3 GrabAt; public bool GrabLogged; public bool GrabPressed; public float NextGrabPress;
            public float Wall = float.MaxValue, BarDist = 99f, NearWall = float.MaxValue;
        }

        private static readonly Dictionary<uint, Bot> _bots = new Dictionary<uint, Bot>();
        private static readonly System.Random _rng = new System.Random();
        private static Order _order = Order.Idle;
        private static uint _leader;                 // the real player the bots follow / flee from
        private static bool _hop;                    // jump every couple of seconds
        private static bool _loggedTasks;
        private static bool _manual;                 // an order from the panel overrides the game's own bots
        private static float _nextBrainLog;

        // ---- the game's own bots (Mediatonic's test AI, still in this build) ----
        // Only where the level kept the navigation data they need (see the -fgsurvey [survey-ai] lines).
        /// rounds our bots can play (they have a brain for it)
        public static IEnumerable<string> RoundsWithBots => Brains.Keys;
        private static readonly Dictionary<string, string> Brains = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "knockout_blockparty", "BlockPartyOwn" },     // the game's Block Party AI follows waypoints that don't match the walls built here
            { "knockout_door_dash", "DoorDashOwn" },        // the game's Door Rush AI needs a navmesh agent + tuning this build lacks
            { "round_egg_grab", "EggScrambleOwn" },         // the game's Egg Grab AI expects a locally controlled bean
            { "knockout_perfectmatch", "PerfectMatchOwn" }, // the game has no bot for this one (PerfectMatch.cs)
            { "knockout_gauntlet_01", "RaceOwn" },          // Hit Parade: no navigation data in this build, we map the course (Race.cs)
            { "knockout_gatecrash", "RaceOwn" },            // Gate Crash: same race brain (doors that open and close = Race.cs gates)
            { "knockout_slimbclimb", "RaceOwn" },           // Slime Climb: same race brain (sliding blocks + spinning hammers on a timetable)
            { "knockout_fallmountain_final", "RaceOwn" },   // Fall Mountain: the race brain, with a crown to jump for at the top instead of a line
            { "knockout_whirlygig_opener", "RaceOwn" },     // The Whirlygig: the race brain, spinning bars and fans followed as what they are
            { "knockout_fruitchute", "RaceOwn" },           // Fruit Chute: the race brain up the conveyor, fruit dodged like Fall Mountain's boulders
            { "knockout_dizzyheights_opener", "RaceOwn" },  // Dizzy Heights: the race brain; turntables are floor that turns, balls dodged (RaceSpin.cs)
            { "knockout_tail_tag", "TailOwn" },             // Tail Tag: chase tails / run with one (TailTag.cs)
            { "knockout_royal_fumble", "TailOwn" },         // Royal Fumble: the same, one tail, a final
            { "round_conveyor_arena", "TailOwn" },          // Team Tail Tag: the same, by teams (no stealing from your own)
            { "knockout_jump_club", "JumpClubOwn" },          // Jump Club: jump the low beam, stay down for the high one (JumpClub.cs)
            { "knockout_jump_showdown", "JumpClubOwn" },      // Jump Showdown: the same, plus moving off the falling pieces
            { "round_jinxed", "TailOwn" },                  // Jinxed: the same brain with the roles swapped (the jinxed chase, the rest run)
            { "knockout_roll_out", "RollOutOwn" },          // Roll Out: stay on top of the turning rings, dodge or jump what comes round (RollOut.cs)
            { "knockout_tip_toe", "TipToeOwn" },            // Tip Toe: they know the fakes, rush the first rows, wait longer further on (TipToe.cs)
            { "round_hoops", "HoopsOwn" },                  // Hoopsie Daisy: pick a hoop, line up, jump through it (HoopsBot.cs; same arena map as Tail Tag)
            { "round_fall_ball_40_pl_vault", "FallBallOwn" }, // Fall Ball: get behind a ball, push it at their goal; a keeper and defenders hang back (FallBall.cs)
            { "knockout_seesaw_opener", "RaceOwn" },        // See Saw: the race brain with the planks as floor, kept near their hinge line (Race.cs, SeeSaw.cs)
            { "round_rocknroll", "RnrOwn" },          // Rock'n'Roll: everyone pushes their team's ball along a route on the measured floor (RockNRoll.cs)
            { "round_ballhogs_40_pl_vault", "HoardersOwn" }, // Hoarders: a fifth of each team piles our balls in our corner and guards them, the rest steal (Hoarders.cs)
            { "knockout_hex-a-gone_large", "HexOwn" },      // Hex-A-Gone: room on the tiles, cut the others off, save by hopping, jump-dive or drop (HexAGone.cs)
        };
        public static bool OfficialBotsOn => Mod.ArgValue("-fgofficialbots") != "0";

        // ---- the offline game's bot settings (the Unity project's Play menu and phones; 0 here on a server: as before)

        /// <summary>The Play menu's bot difficulty, 1 (sloppy) to 5 (sharp); 3 and 0 (a server) are each game's own mix.
        /// It moves the share of pros and noobs and scales the mistakes each game's bots make (aim, misjudged jumps, a fake
        /// tile, not noticing things, slow reactions).</summary>
        public static int Difficulty;

        /// <summary>Offline on a phone: the bots' own brains think every ThinkStride-th physics step (race brains every
        /// ThinkStride+1-th, they were made for it in big lobbies), each on its own step, and hold their buttons in between.
        /// 0: every step. (A phone's CPU is a third of a PC's or less; 25 race bots were ~1.4 ms a step on a PC.)</summary>
        public static int ThinkStride;

        /// <summary>Before the round, the level in and no bots yet (the offline game: its bots come in at the countdown, the
        /// intro's ~10 s are the only time it has): the race course's map, as the server does it during the intro</summary>
        public static void PreRound()
        {
            if (_manual || Round.Running || !IsRaceRound || !StartPositions.HasPoints) return;
            try { RaceBuildStep(); RaceHazTick(); } catch (Exception e) { MelonLogger.Warning("[race] " + e.Message); }
        }

        private static readonly (float pro, float noob)[] TierMixes = { (0f, 0.45f), (0.12f, 0.2f), (0f, 0f), (0.6f, 0f), (0.9f, 0f) };

        private static readonly float[] MistakeMul = { 2f, 1.4f, 1f, 0.6f, 0.3f };

        /// <summary>The share of pros and noobs for this difficulty (the game's own mix at 3).</summary>
        internal static (float pro, float noob) TierMix(float pro, float noob)
            => Difficulty < 1 || Difficulty > 5 || Difficulty == 3 ? (pro, noob) : TierMixes[Difficulty - 1];

        /// <summary>A mistake (a chance, an error, a delay) scaled for this difficulty: x2 at 1, x0.3 at 5.</summary>
        internal static float Mistakes(float m) => Difficulty < 1 || Difficulty > 5 ? m : m * MistakeMul[Difficulty - 1];

        /// <summary>A 0..1 skill moved for this difficulty: -0.3 at 1, +0.3 at 5.</summary>
        internal static float Skilled(float s) => Difficulty < 1 || Difficulty > 5 ? s : Mathf.Clamp(s + (Difficulty - 3) * 0.15f, 0.05f, 1f);

        private static bool OwnBrain(Bot b) => b.OwnBlockParty || b.OwnDoorDash || b.OwnEggScramble || b.OwnPerfectMatch || b.OwnTail || b.OwnJumpClub
            || b.OwnTipToe || b.OwnRollOut || b.OwnHoops || b.OwnFallBall || b.OwnHex || b.OwnHoarders || b.OwnRnr;

        /// <summary>The simulated dummies' motor agents (refreshed when dummies come and go).</summary>
        private static void Refresh()
        {
            var seen = new HashSet<uint>();
            foreach (var (id, go) in Players.SimDummies())
            {
                seen.Add(id);
                if (_bots.TryGetValue(id, out var b) && b.Agent != null) continue;
                var agent = go.GetComponent<MotorAgent>() ?? go.GetComponentInChildren<MotorAgent>();
                if (agent == null) continue;
                _bots[id] = new Bot { NetId = id, Agent = agent, WalkDir = RandomDir() };
            }
            foreach (var id in new List<uint>(_bots.Keys)) if (!seen.Contains(id)) _bots.Remove(id);
        }

        private static Vector3 RandomDir()
        {
            float a = (float)(_rng.NextDouble() * Math.PI * 2);
            return new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
        }

        // ---- orders (admin panel "bot ..." commands) ----
        public static string Command(uint fromNetId, string[] a)
        {
            Refresh();
            string what = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            float now = Time.realtimeSinceStartup;
            if (what == "auto")
            {
                _manual = false; _order = Order.Idle; _hop = false;
                SetBrainsEnabled(true);
                return $"{_bots.Count} bot(s): back to the game's own AI (where this map has one)";
            }
            if (what != "" ) { _manual = true; SetBrainsEnabled(false); }
            switch (what)
            {
                case "follow": _order = Order.Follow; _leader = fromNetId; break;
                case "flee": _order = Order.Flee; _leader = fromNetId; break;
                case "walk":
                    _order = Order.Walk;
                    foreach (var b in _bots.Values) b.WalkDir = Facing(b);
                    break;
                case "wander": _order = Order.Wander; break;
                case "stop": _order = Order.Idle; _hop = false; break;
                case "jump": foreach (var b in _bots.Values) b.JumpUntil = now + 0.2f; return $"{_bots.Count} bot(s) jump";
                case "dive": foreach (var b in _bots.Values) b.DiveUntil = now + 0.2f; return $"{_bots.Count} bot(s) dive";
                case "hop": _hop = !_hop; return $"bots hopping: {(_hop ? "on" : "off")}";
                default: return "bot follow | flee | walk | wander | stop | jump | dive | hop | auto";
            }
            return $"{_bots.Count} bot(s): {_order}";
        }

        private static Vector3 Facing(Bot b)
        {
            var f = b.Agent.transform.forward; f.y = 0f;
            return f.sqrMagnitude < 0.01f ? Vector3.forward : f.normalized;
        }

        // ---- every physics step: turn orders into button presses ----
        public static void FixedUpdate()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= _nextRefresh) { _nextRefresh = now + 1f; Refresh(); }
            if (_bots.Count == 0) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Lap(13);
            _botStep++;
            // Big lobbies only (more than 65 beans: a normal round stays as it was): a race bot thinks every
            // 2nd physics step (every 3rd past 130 beans), half (a third) of them each step, and holds its buttons in
            // between. At 200 beans the race brains were ~14 ms of a ~33 ms step: this is most of that back. (A bot
            // reacting 1/30 s later than it did is nothing a player sees.)
            int beansNow = 0; try { beansNow = Round.PlayerCount; } catch { }
            _attachedThisStep = 0;
            _botStride = ServerPerf.Big ? (beansNow > 130 ? 3 : 2) : 1;
            if (ThinkStride > 0) _botStride = Math.Max(_botStride, ThinkStride + 1);
            int otherStride = Math.Max(1, ThinkStride);
            GatherCrowd();
            Vector3 leaderPos = Vector3.zero;
            bool hasLeader = (_order == Order.Follow || _order == Order.Flee) && Players.TryGetPosition(_leader, out leaderPos);

            bool playing = Round.Running && now >= Round.GoTime;
            try { Players.KickAtGo(); } catch (Exception e) { MelonLogger.Warning("[sim] GO kick: " + e.Message); }
            // map the course as soon as the level's in and everyone's spawned (during the intro cameras), not only from the
            // countdown: on Fall Mountain it wasn't ready until a second after GO
            bool preRound = !Round.Running && IsRaceRound && StartPositions.HasPoints && _bots.Count > 0;
            if ((Round.Running || preRound) && IsRaceRound && !_manual) { try { RaceBuildStep(); RaceHazTick(); if (Round.Running) RacePreGo(now); } catch (Exception e) { MelonLogger.Warning("[race] " + e.Message); } }
            // (the course's summary logs, ~0.15 s of work: in the countdown, not at GO. Done by the first bot to think, at GO,
            // the server stood still for that long right as everyone set off)
            if (Round.Running && now < Round.GoTime - 0.8f && IsRaceRound && !_manual) { try { RaceRouteLogEarly(now); } catch (Exception e) { MelonLogger.Warning("[race] early log: " + e.Message); } }
            if (Round.Running && !_manual && Show.CurrentRound == "knockout_tip_toe") { try { ToePreGo(now); } catch (Exception e) { MelonLogger.Warning("[tiptoe] " + e.Message); } }
            if (Round.Running && !_manual && Hex.IsRound && !Hex.Ready) { try { Hex.Gather(); } catch (Exception e) { MelonLogger.Warning("[hex] " + e.Message); } }   // (the tiles and the hooks before GO)
            if (Round.Running && !_manual && IsHoardersRound) { try { HoardersPreGo(); } catch (Exception e) { MelonLogger.Warning("[hoarders-ai] " + e.Message); } }   // (the zones and the floor before GO)
            if (Round.Running && !_manual && IsRnrRound) { try { RnrPreGo(now); } catch (Exception e) { MelonLogger.Warning("[rnr-ai] " + e.Message); } }   // (the floor and the balls' routes before GO)
            if (IsRollOutRound && !_manual && StartPositions.HasPoints) { try { RoStep(now); } catch (Exception e) { if (_roErrLogs++ < 5) MelonLogger.Warning("[rollout] " + e); } }   // the rings: found, mapped (during the intro), followed
            if ((IsTailRound || IsHoopsRound) && !_manual) { try { TailNavStep(); } catch (Exception e) { MelonLogger.Warning("[tail] " + e.Message); } }   // the arena map, during the intro
            if (playing && !_wallsSynced) SyncScrollingWalls();
            if (playing) WatchWallStart();
            Lap(14);
            foreach (var b in _bots.Values)
            {
                try
                {
                    if (_botStride > 1 && b.OwnRace && !_manual && (_botStep + b.NetId) % (uint)_botStride != 0) continue;
                    if (otherStride > 1 && !_manual && OwnBrain(b) && (_botStep + b.NetId) % (uint)otherStride != 0) continue;
                    if (b.Agent == null) continue;
                    var tasks = b.Agent.MotorTasks;
                    if (tasks == null) continue;
                    // (race bots: their brains go on a second before GO, not at it: putting 57 on in the GO frame took 0.16 s,
                    // and the server's GO frame took 0.21 s in all, right as everyone set off)
                    // (big lobbies: from 3 s before GO, at most 10 a step, so they don't all come on in the same few frames:
                    // 100 bots' first thinks in the GO frames were part of a 7 s server frame, 24 Nov)
                    bool earlyBrain = Round.Running && IsRaceRound && now >= Round.GoTime - (_botStride > 1 ? 3f : 1f);
                    if ((playing || earlyBrain) && !b.BrainTried && OfficialBotsOn && (_botStride == 1 || _attachedThisStep++ < 10)) AttachBrain(b);
                    if (b.OwnBlockParty && !_manual) { BlockPartyThink(b, tasks, now); continue; }
                    if (b.OwnDoorDash && !_manual) { DoorDashThink(b, tasks, now); continue; }
                    if (b.OwnEggScramble && !_manual) { EggScrambleThink(b, tasks, now); continue; }
                    if (b.OwnPerfectMatch && !_manual) { PerfectMatchThink(b, tasks, now); continue; }
                    if (b.OwnRace && !_manual) { Lap(0); try { RaceThink(b, tasks, now); } finally { Lap(14); } continue; }
                    if (b.OwnTail && !_manual) { TailThink(b, tasks, now); continue; }
                    if (b.OwnJumpClub && !_manual) { JumpClubThink(b, tasks, now); continue; }
                    if (b.OwnTipToe && !_manual) { TipToeThink(b, tasks, now); continue; }
                    if (b.OwnRollOut && !_manual) { RollOutThink(b, tasks, now); continue; }
                    if (b.OwnHoops && !_manual) { HoopsThink(b, tasks, now); continue; }
                    if (b.OwnFallBall && !_manual) { FallBallThink(b, tasks, now); continue; }
                    if (b.OwnHex && !_manual) { HexThink(b, tasks, now); continue; }
                    if (b.OwnHoarders && !_manual) { HoardersThink(b, tasks, now); continue; }
                    if (b.OwnRnr && !_manual) { RnrThink(b, tasks, now); continue; }
                    if (b.Brain != null && !_manual)
                    {
                        var bc = b.Brain.TryCast<BotController>();
                        if (bc != null && bc._characterController == null && b.Fgcc != null)
                        {
                            bc._characterController = b.Fgcc;
                            if (b.Refills++ < 3) MelonLogger.Msg($"[bots] bot {b.NetId}: controller was empty again, refilled (read back {(bc._characterController == null ? "NULL" : "ok")})");
                        }
                        // the game's bot drives; it only ever presses buttons (TryJump etc. set "requested") and on a
                        // real server the client's next task message would release them: release them here instead
                        ReleaseHeld(tasks.GetTask<MotorTaskJump>(), ref b.JumpHeld, now, 0.2f);
                        ReleaseHeld(tasks.GetTask<MotorTaskDive>(), ref b.DiveHeld, now, 0.2f);
                        var bm = tasks.GetTask<MotorTaskMove>();       // TryMove only sets the direction
                        if (bm != null) bm.isRequested = bm.DesiredMove.sqrMagnitude > 0.0001f;
                        continue;
                    }
                    if (ToePreGoActive) continue;                 // Tip Toe: holding forward for GO (TipToe.cs)
                    Vector3 pos = b.Agent.transform.position;
                    Vector3 move = Vector3.zero;
                    switch (_order)
                    {
                        case Order.Follow:
                            if (hasLeader)
                            {
                                Vector3 d = leaderPos - pos; d.y = 0f;
                                if (d.magnitude > 2.5f) move = d.normalized;
                                else if (d.magnitude > 1.5f) move = d.normalized * 0.4f;     // slow down next to you
                            }
                            break;
                        case Order.Flee:
                            if (hasLeader)
                            {
                                Vector3 d = pos - leaderPos; d.y = 0f;
                                if (d.magnitude < 15f) move = d.sqrMagnitude < 0.01f ? RandomDir() : d.normalized;
                            }
                            break;
                        case Order.Walk: move = b.WalkDir; break;
                        case Order.Wander:
                            if (now >= b.NextWander) { b.NextWander = now + 1.5f + (float)_rng.NextDouble() * 3f; b.WalkDir = _rng.Next(4) == 0 ? Vector3.zero : RandomDir(); }
                            move = b.WalkDir;
                            break;
                    }
                    if (_hop && now >= b.NextHop) { b.NextHop = now + 1.5f + (float)_rng.NextDouble() * 1.5f; b.JumpUntil = now + 0.2f; }

                    var mv = tasks.GetTask<MotorTaskMove>();
                    if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
                    var jump = tasks.GetTask<MotorTaskJump>();
                    if (jump != null) jump.isRequested = now < b.JumpUntil;
                    var dive = tasks.GetTask<MotorTaskDive>();
                    if (dive != null) dive.isRequested = now < b.DiveUntil;

                    if (!_loggedTasks && (move.sqrMagnitude > 0f || now < b.JumpUntil || now < b.DiveUntil))
                    {
                        _loggedTasks = true;
                        MelonLogger.Msg($"[bots] first button press: bot {b.NetId} move={move} (task move={(mv != null)} jump={(jump != null)} dive={(dive != null)}) shouldMove={(mv != null && mv.ShouldMove)}");
                    }
                }
                catch (Exception e) { MelonLogger.Warning($"[bots] bot {b.NetId}: {e.Message}"); }
            }
            Lap(13);
            BrainDiagnostics();
            LapStop();
            PerfLog(sw.Elapsed.TotalMilliseconds);
        }

        private static float _nextRefresh;

        private static void ReleaseHeld(MotorTask t, ref float since, float now, float max)
        {
            if (t == null) return;
            if (!t.isRequested) { since = 0f; return; }
            if (since == 0f) since = now;
            else if (now - since > max) { t.isRequested = false; since = 0f; }
        }

        // ---- our Block Party brain: read the incoming wall with raycasts, stand in a hole ----
        // Walls come from +z and slide towards the players. Every few tenths of a second each bot sweeps rays forward
        // across the platform at body height: where the nearest wall's distance jumps (the ray goes through and hits
        // something further away, or nothing) there's a hole. Holes that are blocked at the feet but open higher up
        // need a jump. It walks to the nearest hole, jumps when a jump-hole arrives, and goes back to its spot after.
        private static void BlockPartyThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            Vector3 p = b.Agent.transform.position;
            // already off the platform and falling: nothing to decide, and every lane read from down there is a fresh
            // map nobody shares (dozens of falling bots at the end of the corridor ate the whole frame)
            if (p.y < b.FloorY - 1.5f) { if (mv != null) mv.isRequested = false; return; }
            if (now >= b.NextLook)
            {
                // walls close: keep eyes on them. Fastest when it's OUR lane that's about to be hit.
                b.NextLook = now + (b.Wall < 8f ? 0.08f : b.NearWall < 8f ? 0.13f : b.React);
                // what's ahead of every lane, shared by all bots standing about level with us (59 bots each casting
                // hundreds of rays several times a second brought the server to its knees)
                var lm = SenseLanes(p, b);
                float x0 = lm.X0, x1 = lm.X1; int n = lm.N;
                // the map was read at its row's z; we may stand up to 2 m in front of or behind that: shift distances
                float shift = p.z - lm.Z;
                if (_bufClear.Length < n) { _bufClear = new float[n * 2]; _bufFeet = new float[n * 2]; _bufLane = new float[n * 2]; _bufSc = new float[n * 2]; _bufSf = new float[n * 2]; _bufCrowd = new int[n * 2]; }
                var clear = _bufClear; var feetClear = _bufFeet;
                for (int i = 0; i < n; i++)
                {
                    float c = lm.Clear[i], f = lm.Feet[i];
                    clear[i] = c < 0f ? -1f : c >= 80f ? 80f : Math.Max(0f, c - shift);
                    feetClear[i] = f < 0f ? -1f : f >= 80f ? 80f : Math.Max(0f, f - shift);
                }
                // how many others are heading for each lane (once per think, not once per lane x per bot)
                var crowdAt = _bufCrowd;
                for (int i = 0; i < n; i++) crowdAt[i] = 0;
                for (int c = 0; c < _crowdX.Count; c++)
                {
                    if (_crowdId[c] == b.NetId) continue;
                    int lo = Mathf.CeilToInt((_crowdX[c] - 1.2f - x0) / 0.5f), hi = Mathf.FloorToInt((_crowdX[c] + 1.2f - x0) / 0.5f);
                    for (int i = Math.Max(lo, 0); i <= Math.Min(hi, n - 1); i++) crowdAt[i]++;
                }
                // a bean is ~1 m wide: a lane is only as clear as its neighbours
                var lane = _bufLane;
                for (int i = 0; i < n; i++)
                {
                    float c = clear[i];
                    if (i > 0) c = Math.Min(c, clear[i - 1]);
                    if (i < n - 1) c = Math.Min(c, clear[i + 1]);
                    lane[i] = c;
                }
                int here = Mathf.Clamp(Mathf.RoundToInt((p.x - x0) / 0.5f), 0, n - 1);
                // how good the best reachable lane is: lanes within a few metres of it count as "safe enough" to spread over
                _safeLine = float.MinValue;
                for (int i = 0; i < n; i++)
                    if (lane[i] >= 0f) _safeLine = Math.Max(_safeLine, Math.Min(lane[i], 40f) - Math.Abs(x0 + i * 0.5f - p.x) * 0.6f);
                // "about as safe as the best": 6 m of slack when the best lane is wide open, much less at the end of
                // the corridor where 9 m vs 15 m to the next wall is the difference between living and dying
                _safeLine -= Mathf.Clamp(_safeLine * 0.25f, 1.5f, 6f);
                // the nearest incoming wall anywhere, and whether a lane is one of ITS holes
                float nearest = float.MaxValue;
                for (int i = 0; i < n; i++) if (clear[i] >= 0f) nearest = Math.Min(nearest, clear[i]);
                float bestScore = float.MinValue; int best = -1;
                var sc = _bufSc; var sf = _bufSf;
                float bestSafeScore = float.MinValue; int bestSafe = -1;
                for (int i = 0; i < n; i++)
                {
                    sc[i] = float.MinValue; sf[i] = float.MinValue;
                    if (lane[i] < 0f) continue;
                    float lx = x0 + i * 0.5f;
                    float dx = Math.Abs(lx - p.x);
                    // can we actually get there now? every lane on the way must not have a wall right on it
                    // (the far hole of a long wall is useless while the previous wall is still sliding past us)
                    bool blocked = false;
                    for (int k = Math.Min(i, here) + 1; k < Math.Max(i, here); k++)
                        if (clear[k] >= 0f && clear[k] < 1.8f) { blocked = true; break; }
                    if (blocked) continue;
                    // how far this lane is from the edge of its safe stretch (stand in the middle, not on the corner)
                    float margin = 0f;
                    for (int k = 1; k <= 6; k++)
                    {
                        bool edge = (i - k < 0 || lane[i - k] < 0f || lane[i - k] < lane[i] - 8f) ||
                                    (i + k >= n || lane[i + k] < 0f || lane[i + k] < lane[i] - 8f);
                        if (edge) break;
                        margin = k * 0.5f;
                    }
                    // others already going there: spread out along the safe stretch like real players
                    int crowd = crowdAt[i];
                    // Safety first, spreading second: crowding may only choose BETWEEN safe spots, never push a bot
                    // onto a worse one (with 59 bots the crowd penalty outweighed the wall and they lined up in
                    // front of it, either side of a hole nobody dared to share).
                    float safety = Math.Min(lane[i], 40f) - dx * 0.6f;
                    float score = safety + Math.Min(margin * 2.5f, 5f) - Math.Min(crowd, 6) * 1.5f * (safety > _safeLine ? 1f : 0f);
                    // End of the corridor: 2-3 walls nearly back to back. Then EVERY lane is only a few metres clear
                    // (the hole of wall 1 runs straight into wall 2), the differences are tiny, the sideways-distance
                    // penalty wins and the bots stood still. What matters is getting through the NEXT wall first:
                    // a lane that's a hole in the nearest wall gets a big bonus, as long as we can still reach it.
                    if (nearest < 12f && lane[i] >= nearest + 0.8f && dx < nearest * 1.5f + 1.5f)
                        score += 8f;
                    sc[i] = score; sf[i] = safety;
                    if (safety > _safeLine && score > bestSafeScore) { bestSafeScore = score; bestSafe = i; }
                    if (score > bestScore + 0.01f || (Math.Abs(score - bestScore) <= 0.01f && best >= 0 && dx < Math.Abs(x0 + best * 0.5f - p.x)))
                    { bestScore = score; best = i; }
                }
                // stickiness: don't flip-flop between two lanes that are about as good
                if (!float.IsNaN(b.TargetX))
                {
                    int cur = Mathf.Clamp(Mathf.RoundToInt((b.TargetX - x0) / 0.5f), 0, n - 1);
                    if (sc[cur] > bestScore - 2f && sf[cur] > _safeLine) best = cur;
                }
                // Never trade a safe lane for an unsafe one. At the end of the corridor 59 bots share one or two
                // holes: the crowd penalty on the good hole plus stickiness kept bots in a lane whose next wall was
                // 9 m away instead of walking 8 m to the hole that was clear for 23 m, until the wall trapped them.
                if (best >= 0 && sf[best] <= _safeLine && bestSafe >= 0) best = bestSafe;
                b.TargetX = best >= 0 ? x0 + best * 0.5f + (lane[best] > 15f ? b.AimOffset * 0.5f : 0f) : float.NaN;
                // The hole itself: the stretch of lanes around the chosen one that are about as safe. Its centre is
                // the same for every bot going through it (TargetX isn't: aim offsets and spreading shift it), so
                // that's what the column is built on.
                b.HoleX = float.NaN; b.HoleW = 0f;
                if (best >= 0)
                {
                    float need = Math.Min(lane[best], 40f) - 8f;
                    int lo = best, hi = best;
                    while (lo > 0 && clear[lo - 1] >= 0f && Math.Min(clear[lo - 1], 40f) >= need) lo--;
                    while (hi < n - 1 && clear[hi + 1] >= 0f && Math.Min(clear[hi + 1], 40f) >= need) hi++;
                    b.HoleX = x0 + (lo + hi) * 0.25f;            // centre (lanes are 0.5 m)
                    b.HoleW = (hi - lo) * 0.5f + 0.5f;
                }
                b.Wall = lane[here] < 0f ? 0f : clear[here];
                b.TargetClear = best >= 0 ? lane[best] : 0f;
                // Pinned: a wall is already on us and shoving us back. Every lane the wall covers then reads "no floor"
                // (its top is above us) or "0 m clear", so the normal pick found nothing and the bot gave up and rode
                // the wall off the edge. Look INTO the wall instead: right in front of us, wherever the floor is still
                // visible from above there's no wall overhead, i.e. a hole. Slide straight along the wall to it.
                b.Pinned = clear[here] < 0f || clear[here] < 0.8f;
                if (b.Pinned)
                {
                    float hx = PinnedHole(p, x0, n, b.PinHoleX);
                    if (!float.IsNaN(hx)) b.PinHoleX = hx;
                    else if (float.IsNaN(b.PinHoleX) && !float.IsNaN(b.HoleX)) b.PinHoleX = b.HoleX;
                }
                else b.PinHoleX = float.NaN;
                // a new hole to go for: 15% of the time it gets a jump-dive at the end of the run
                if (!float.IsNaN(b.HoleX) && (float.IsNaN(b.DiveFor) || Math.Abs(b.HoleX - b.DiveFor) > 1f))
                { b.DiveFor = b.HoleX; b.DiveArmed = _rng.NextDouble() < (InCorridor ? Tune("-fgbp_dive_corridor", 0f) : Tune("-fgbp_dive", 0.15f)); }
                if (InCorridor && Tune("-fgbp_dive_corridor", 0f) <= 0f) b.DiveArmed = false;
                // b.Wall is the clearance in OUR lane: standing in a hole that's huge even with the wall 2 m away.
                // Queuing and idling must look at the wall itself: the nearest one across the whole platform.
                b.NearWall = float.MaxValue;
                for (int i = 0; i < n; i++) if (clear[i] >= 0f) b.NearWall = Math.Min(b.NearWall, clear[i]);
                b.BarDist = feetClear[here] < 0f ? 99f : feetClear[here];
                // can't dodge sideways in time but the thing in front is low: hop it
                b.JumpGap = clear[here] >= 0f && feetClear[here] < 2.5f && feetClear[here] + 1f < clear[here];   // a bar at our feet, nothing at body height right behind it
                // far away: rising walls aren't visible to the rays yet, let the zone scan plan ahead
                if (!float.IsNaN(lm.ScanX)) { b.TargetX = lm.ScanX + b.AimOffset * 0.5f; b.HoleX = lm.ScanX; b.HoleW = 0f; }
                // black box: the last few decisions, printed if this bot gets eliminated
                if (nearest < float.MaxValue && now >= b.NextTrail)
                {
                    b.NextTrail = now + 0.25f;
                    b.Trail[b.TrailAt++ % b.Trail.Length] =
                    $"t={now:0.00} at ({p.x:0.0},{p.z:0.0}) wall here {b.Wall:0.0} nearest {nearest:0.0} -> x={b.TargetX:0.0} (lane {(best >= 0 ? lane[best] : -1f):0.0}, best safe {(bestSafe >= 0 ? lane[bestSafe] : -1f):0.0}) hole {b.HoleX:0.0}/{b.HoleW:0.0}m";
                }
                if (now >= _nextBpLog && b.NetId == FirstBot())
                {
                    _nextBpLog = now + 1f;
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < n; i += 4) sb.Append(clear[i] < 0 ? " ." : clear[i] >= 80f ? " -" : $" {clear[i]:0}");
                    MelonLogger.Msg($"[bots] Block Party bot {b.NetId} at x={p.x:0.0}: clear here {b.Wall:0.0} m, going to x={b.TargetX:0.0}" +
                                    $"{(b.JumpGap ? " (jump)" : "")} | lanes every 2 m from x={x0:0}:{sb}");
                }
            }

            Vector3 move = Vector3.zero;
            // Waiting about: real players don't stand still while a wall is still far off. Shuffle around the spot
            // (more the further the wall), now and then hop for no reason. Snaps back to the exact spot when it's close.
            float roam = b.NearWall > 25f ? 2.5f : b.NearWall > 10f ? 1.2f : b.NearWall > 6f ? 0.5f : 0f;
            if (now >= b.NextFidget)
            {
                b.NextFidget = now + 0.8f + (float)_rng.NextDouble() * 2.2f;
                b.Fidget = _rng.Next(3) == 0 ? Vector3.zero
                                             : new Vector3(((float)_rng.NextDouble() - 0.5f) * 2f, 0f, ((float)_rng.NextDouble() - 0.5f) * 2f);
            }
            if (!float.IsNaN(b.TargetX))
            {
                float dx = b.TargetX + b.Fidget.x * roam - p.x;
                if (Math.Abs(dx) > 0.2f) move.x = Math.Abs(dx) > 1f ? Math.Sign(dx) : dx;
                if (roam > 0f && Math.Abs(b.TargetX - p.x) < roam + 0.5f) move.x *= 0.5f;   // amble, don't sprint
            }
            // back up to its own line when the lane ahead is clear for a while; never walk into something close.
            // Everyone has their own line, spread over the platform's depth (they all stood on one line before),
            // and now and then picks a new one. Kept off the front and back edges.
            if (now >= b.NextHomeRoll)
            {
                b.NextHomeRoll = now + 8f + (float)_rng.NextDouble() * 12f;
                float hr = (float)(_rng.NextDouble() + _rng.NextDouble()) - 1f;            // -1..1, more often near 0
                b.HomeOff = hr * Tune("-fgbp_spread", 4f);
            }
            var (fLo, fHi) = HoleDepth(p.x, p.y, b.BaseZ);
            float homeZ = Mathf.Clamp(b.BaseZ + b.HomeOff, Math.Min(fLo + 2.5f, b.BaseZ), Math.Max(fHi - 2.5f, b.BaseZ));
            b.HomeZ = homeZ;
            if (b.Wall > 4f)
            {
                float dz = b.HomeZ + b.Fidget.z * roam * 0.8f - p.z;
                if (Math.Abs(dz) > 0.5f) move.z = Mathf.Clamp(dz * 0.6f, -1f, 1f);
                if (dz > 3f) move.z = 1f;
            }
            // a wall about to hit: slide aside, don't back off (backing up only makes it shove us longer); only with
            // nowhere to go does stepping back buy a moment
            else if (b.Wall < 1.5f) move.z = float.IsNaN(b.TargetX) ? -0.6f : 0f;
            if (b.JumpGap && b.Wall > 3f) move.z = Math.Max(move.z, 0.6f);   // hop forward over the bar when the way behind it is clear
            // nothing to dodge yet: amble around its own spot instead of standing like a statue
            if (b.NearWall > 25f && (float.IsNaN(b.TargetX) || Math.Abs(b.TargetX - p.x) < 1f))
            {
                if (now >= b.NextIdle)
                {
                    b.NextIdle = now + 1.5f + (float)_rng.NextDouble() * 3f;
                    b.IdleSpot = _rng.Next(4) == 0 ? new Vector3(p.x, 0f, p.z)
                                                   : new Vector3(b.HomeX + ((float)_rng.NextDouble() - 0.5f) * 6f, 0f,
                                                                 b.HomeZ + ((float)_rng.NextDouble() - 0.5f) * 3f);
                }
                if (float.IsNaN(b.TargetX))
                {
                    Vector3 d = new Vector3(b.IdleSpot.x - p.x, 0f, b.IdleSpot.z - p.z);
                    move = d.magnitude > 0.4f ? d.normalized * 0.55f : Vector3.zero;
                }
            }
            // The first seconds of the round: no walls yet, so run around like players do while waiting
            bool rush = b.NearWall > 15f && (_wallsMovingAt < 0f || now < _wallsMovingAt + Tune("-fgbp_rush", 2f));
            if (rush)
            {
                if (now >= b.NextRunSpot || new Vector2(b.RunSpot.x - p.x, b.RunSpot.z - p.z).magnitude < 0.8f)
                {
                    var (bmin, bmax) = StartPositions.Bounds();
                    b.NextRunSpot = now + 0.8f + (float)_rng.NextDouble() * 1.2f;
                    b.RunSpot = new Vector3(Mathf.Clamp(p.x + ((float)_rng.NextDouble() - 0.5f) * 12f, bmin.x, bmax.x), 0f,
                                            Mathf.Clamp(b.BaseZ + ((float)_rng.NextDouble() - 0.5f) * 7f, Math.Min(fLo + 2.5f, b.BaseZ), Math.Max(fHi - 2.5f, b.BaseZ)));
                    if (_rng.Next(5) < 2 && now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.15f;
                }
                Vector3 d = new Vector3(b.RunSpot.x - p.x, 0f, b.RunSpot.z - p.z);
                move = d.magnitude > 0.3f ? d.normalized : Vector3.zero;
            }
            // Personal space. Far from a wall: drift apart in any direction. Once a wall is coming and we're lined up
            // in its hole, only make room FORWARD/BACKWARD: a hole is narrow but the wall passes the whole column, so
            // queue up in a line along the wall's path instead of bulging sideways into a blob the wall clips.
            // queue up as soon as a hole is picked for a wall that's coming, not once already in the crowd:
            // walk straight to your own place in the column, so the column forms on the way instead of a clump
            // only narrow holes need a column; a wide gap is fine with ordinary spreading
            bool queuing = b.NearWall < 30f && !float.IsNaN(b.HoleX) && b.HoleW < 6f;
            for (int c = 0; c < _crowdPos.Count; c++)
            {
                if (_crowdId[c] == b.NetId) continue;
                Vector3 d = p - _crowdPos[c]; d.y = 0f;
                float dist = d.magnitude;
                if (dist < 0.01f || dist > 1.3f) continue;
                if (queuing)
                {
                    // push along z only; if exactly side by side, the lower netId steps forward, the other back
                    float dz = Math.Abs(d.z) > 0.05f ? Math.Sign(d.z) : (b.NetId < _crowdId[c] ? 1f : -1f);
                    move.z += dz * (1.3f - dist) * 1.2f;
                }
                else if (b.Wall > 2.5f) move += d / dist * (1.3f - dist) * 0.8f;
            }
            if (queuing)
            {
                // Everyone heading for this hole (same hole centre), ordered by id, gets a numbered place: as many
                // files side by side as fit in the hole (1.2 m each), then rows alternating in front of and behind
                // the middle, 1.1 m apart. Every bot computes the same order, so they walk straight to their slot.
                int rank = 0, total = 1;
                for (int c = 0; c < _crowdHole.Count; c++)
                {
                    if (_crowdId[c] == b.NetId || float.IsNaN(_crowdHole[c]) || Math.Abs(_crowdHole[c] - b.HoleX) > 0.75f) continue;
                    total++;
                    if (_crowdId[c] < b.NetId) rank++;
                }
                int files = Mathf.Clamp(Mathf.FloorToInt((b.HoleW - 0.3f) / 1.2f), 1, 4);
                int file = rank % files, row = rank / files;
                float fileOff = (file - (files - 1) * 0.5f) * 1.2f;
                // not a ruler-straight line: everyone stands a bit off their slot (sideways only as far as the hole allows)
                float roomX = Mathf.Clamp((b.HoleW - 1f) * 0.5f - Math.Abs(fileOff), 0f, 0.45f);
                float slotX = b.HoleX + fileOff + b.SlotJx * roomX;
                move.x = Mathf.Clamp((slotX - p.x) * 1.5f, -1f, 1f);
                if (total > 1)
                {
                    // The column has to stay ON the floor: the platform is only so deep (and much shallower in the
                    // corridor), and a long queue of fixed 1.1 m rows marched the front and back of it into the goo.
                    // Find the standing room along the hole's line and squeeze the rows into it.
                    var (zLo, zHi) = HoleDepth(b.HoleX, p.y, b.BaseZ);
                    zLo += 1.2f; zHi -= 1.2f;
                    if (zHi < zLo) zLo = zHi = (zLo + zHi) * 0.5f;
                    int rows = (total + files - 1) / files;
                    float depth = zHi - zLo;
                    float gap = rows > 1 ? Mathf.Clamp(depth / (rows - 1), 0.7f, 1.1f) : 1.1f;
                    float mid = Mathf.Clamp(b.BaseZ, zLo + (rows - 1) * gap * 0.5f, zHi - (rows - 1) * gap * 0.5f);
                    if (zHi - zLo < (rows - 1) * gap) mid = (zLo + zHi) * 0.5f;
                    float off = ((row + 1) / 2) * gap * (row % 2 == 1 ? 1f : -1f);
                    float slotZ = Mathf.Clamp(mid + off + b.SlotJz * gap * 0.35f, zLo, zHi);
                    float dz = slotZ - p.z;
                    // still get out of the way of a wall about to hit us, the slot comes second
                    if (b.Wall >= 1.5f) move.z = Math.Abs(dz) > 0.3f ? Mathf.Clamp(dz, -1f, 1f) : 0f;
                }
            }
            // being shoved by a wall: run flat out SIDEWAYS along it to the hole, nothing else matters
            if (b.Pinned && !float.IsNaN(b.PinHoleX))
            {
                float dx = b.PinHoleX - p.x;
                move = Math.Abs(dx) > 0.15f ? new Vector3(Math.Sign(dx), 0f, 0f) : new Vector3(0f, 0f, 0.3f);   // in the hole: lean into it
            }
            if (move.sqrMagnitude > 1f) move.Normalize();
            if (b.JumpGap && b.BarDist < 1.6f && jump != null && now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.2f;
            // bored hop while waiting for a far wall
            if (b.NearWall > 12f && now >= b.NextHopIdle)
            {
                b.NextHopIdle = now + 2f + (float)_rng.NextDouble() * 4f;
                if (_rng.Next(2) == 0 && now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.15f;
            }
            // hop while running somewhere, like players spamming jump
            if (Math.Abs(move.x) > 0.8f && b.NearWall > 5f && now >= b.NextRunHop)
            {
                b.NextRunHop = now + 1.5f + (float)_rng.NextDouble() * 3f;
                if (_rng.Next(10) < 3 && now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.15f;
            }
            // the jump-dive into the gap: launched 2-3 m out while running at it, only if there's time to get up after
            if (b.DiveArmed && !float.IsNaN(b.TargetX) && b.DiveAt < 0f)
            {
                float toGap = b.TargetX - p.x;
                if (Math.Abs(toGap) > 1.8f && Math.Abs(toGap) < 3.2f && Math.Sign(move.x) == Math.Sign(toGap) && Math.Abs(move.x) > 0.6f
                    && b.TargetClear > 5f && b.Wall > 3f && now >= b.JumpUntil + 0.5f)
                {
                    b.DiveArmed = false;
                    b.JumpUntil = now + 0.15f;
                    b.DiveAt = now + 0.2f;
                }
            }
            if (b.DiveAt > 0f && now >= b.DiveAt) { b.DiveUntil = now + 0.15f; b.DiveAt = -1f; }
            TickGrab(b, tasks, p, now, ref move, _wallsMovingAt >= 0f && b.Wall > 4f);
            if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
            if (jump != null) jump.isRequested = now < b.JumpUntil;
            var diveTask = tasks.GetTask<MotorTaskDive>();
            if (diveTask != null) diveTask.isRequested = now < b.DiveUntil;
        }

        private static float _nextBpLog;

        // Block Party's walls start moving after a delay, and the level has TWO delays: one for the server, one for
        // clients. The server's is longer, so on the server the walls run behind what you see: bots dodged walls
        // that, on your screen, had already passed them (the bar "passed" and they hopped a second later). Our bots
        // live on the server, so give the server the clients' timing.
        private static bool _wallsSynced;
        // where each bot is (See Saw's log: who's on which plank)
        public static void BotFeet(List<Vector3> into)
        {
            into.Clear();
            foreach (var b in _bots.Values) { try { if (b.Agent != null && Round.IsPlayingNetId(b.NetId)) into.Add(b.Agent.transform.position); } catch { } }
        }

        public static void OnNewRound() { SeeSaw.Reset(); HexReset(); HoardersReset(); RnrReset(); TailReset(); HoopsReset(); FallBallReset(); RaceReset(); DoorDashReset(); EggScrambleReset(); _wallsSynced = false; _wallsMovingLogged = false; _wallsMovingAt = -1f; _corridorVotes = 0; _inCorridor = false; }
        private static int _corridorVotes; private static bool _inCorridor;
        private static bool InCorridor => _inCorridor;
        private static float _wallsMovingAt = -1f;
        private static bool _wallsMovingLogged;
        private static void WatchWallStart()
        {
            if (_wallsMovingLogged) return;
            try
            {
                foreach (var r in UnityEngine.Object.FindObjectsOfType<COMMON_ScrollingSceneRandomiser>())
                    if (StartPositions.InLevel(r) && r.delayRemaining <= 0f)
                    {
                        _wallsMovingLogged = true; _wallsMovingAt = Time.realtimeSinceStartup;
                        MelonLogger.Msg("[bots] WALLS START MOVING (server) — compare with the client log's line");
                    }
            }
            catch { _wallsMovingLogged = true; }
        }

        private static void SyncScrollingWalls()
        {
            _wallsSynced = true;
            if (Mod.ArgValue("-fgbp_sync") == "0") return;
            try
            {
                foreach (var r in UnityEngine.Object.FindObjectsOfType<COMMON_ScrollingSceneRandomiser>())
                {
                    if (!StartPositions.InLevel(r)) continue;
                    float diff = r._startDelayServer - r._startDelayClient;
                    float before = r.delayRemaining;
                    if (before > 0f) r.delayRemaining = Math.Max(0f, before - diff);
                    MelonLogger.Msg($"[bots] walls: start delay server {r._startDelayServer:0.00} s, client {r._startDelayClient:0.00} s, " +
                                    $"remaining {before:0.00} -> {r.delayRemaining:0.00} s (walls now run on the clients' clock)");
                }
            }
            catch (Exception e) { MelonLogger.Warning("[bots] wall sync: " + e.Message); }
        }
        private static float _safeLine;
        private static float[] _bufClear = new float[0], _bufFeet = new float[0], _bufLane = new float[0], _bufSc = new float[0], _bufSf = new float[0];
        private static int[] _bufCrowd = new int[0];

        private class LaneMap { public float T, Z, X0, X1, ScanX = float.NaN; public int N; public float[] Clear, Feet; }
        private static readonly Dictionary<int, LaneMap> _laneMaps = new Dictionary<int, LaneMap>();
        private static LaneMap SenseLanes(Vector3 p, Bot b)
        {
            float now = Time.realtimeSinceStartup;
            int key = Mathf.FloorToInt(p.z / 2f) * 1000 + Mathf.RoundToInt(p.y);      // 2 m rows, shifted to each bot's z by the caller
            if (_laneMaps.TryGetValue(key, out var lm) && now - lm.T < 0.07f) return lm;
            var (min, max) = StartPositions.Bounds();
            float x0 = min.x - 1.5f, x1 = max.x + 1.5f;
            int n = (int)((x1 - x0) / 0.5f) + 1;
            lm = new LaneMap { T = now, Z = p.z, X0 = x0, X1 = x1, N = n, Clear = new float[n], Feet = new float[n] };
            float minClear = float.MaxValue; int floorLanes = 0;
            for (int i = 0; i < n; i++)
            {
                float x = x0 + i * 0.5f;
                if (!HasFloor(x, p.y, p.z)) { lm.Clear[i] = lm.Feet[i] = -1f; continue; }
                floorLanes++;
                // two rays per lane (feet, body); each splits what it meets into walls (too tall to hop) and bars
                Ray2(x, p.y + 1.1f, p.z, p.y, out float w1, out float b1);
                Ray2(x, p.y + 0.5f, p.z, p.y, out float w2, out float b2);
                lm.Clear[i] = Math.Min(Math.Min(w1, w2), 80f);
                lm.Feet[i] = Math.Min(Math.Min(b1, b2), 80f);
                minClear = Math.Min(minClear, lm.Clear[i]);
            }
            if (minClear > 12f) lm.ScanX = Scan(b, p, x0, x1, out _);     // far walls still rising out of the goo
            // The late-round corridor: most of the width has no floor at standing height (blocks on both sides).
            // A wall sliding over a row looks the same for a moment, so it takes many readings in a row to decide.
            if (floorLanes < n * 0.6f) _corridorVotes = Math.Min(_corridorVotes + 1, 60); else _corridorVotes = Math.Max(_corridorVotes - 1, 0);
            if (!_inCorridor && _corridorVotes >= 30) { _inCorridor = true; MelonLogger.Msg("[bots] Block Party: corridor phase"); }
            _laneMaps[key] = lm;
            if (_laneMaps.Count > 200) _laneMaps.Clear();
            _raysThisPeriod += n * 3;
            return lm;
        }

        // nearest wall and nearest bar straight ahead, in one cast
        private static void Ray2(float x, float y, float z, float floorY, out float wall, out float bar)
        {
            wall = bar = float.MaxValue;
            foreach (var hit in Physics.RaycastAll(new Vector3(x, y, z), Vector3.forward, 90f, -1, QueryTriggerInteraction.Ignore))
            {
                var col = hit.collider;
                if (col == null || Math.Abs(hit.normal.y) > 0.5f) continue;
                if (hit.distance >= wall && hit.distance >= bar) continue;
                if (!_ignoreCol.TryGetValue(col.Pointer, out bool skip))
                {
                    var size = col.bounds.size;
                    skip = Players.IsBean(col) || size.y < 0.6f || size.z > 40f;
                    _ignoreCol[col.Pointer] = skip;
                }
                if (skip) continue;
                var bb = col.bounds;
                if (bb.max.y <= floorY + 0.6f || !IsMoving(col)) continue;
                if (bb.max.y <= floorY + HopHeight) { if (hit.distance < bar) bar = hit.distance; }
                else if (hit.distance < wall) wall = hit.distance;
            }
        }

        // where every bot is and is heading, gathered once per physics step
        private static readonly List<float> _crowdX = new List<float>();
        private static readonly List<Vector3> _crowdPos = new List<Vector3>();
        private static readonly List<uint> _crowdId = new List<uint>();
        private static readonly List<float> _crowdHole = new List<float>();
        private static void GatherCrowd()
        {
            _crowdX.Clear(); _crowdPos.Clear(); _crowdId.Clear(); _crowdHole.Clear();
            foreach (var o in _bots.Values)
            {
                if (o.Agent == null) continue;
                var pos = o.Agent.transform.position;
                _crowdPos.Add(pos); _crowdId.Add(o.NetId); _crowdHole.Add(o.HoleX);
                _crowdX.Add(float.IsNaN(o.TargetX) ? pos.x : o.TargetX);
            }
        }

        // how hard the bots work the server (logged every 5 s while any bot thinks)
        private static int _raysThisPeriod, _botStride = 1, _attachedThisStep; private static uint _botStep;
        private static double _botMs; private static int _frames; private static float _nextPerfLog, _frameTimeSum;
        private static void PerfLog(double ms)
        {
            _botMs += ms; _frames++; _frameTimeSum += Time.unscaledDeltaTime;
            float now = Time.realtimeSinceStartup;
            if (now < _nextPerfLog) return;
            if (_frames > 0 && _nextPerfLog > 0f)
                MelonLogger.Msg($"[bots] perf: {_bots.Count} bot(s), bot brains {_botMs / _frames:0.00} ms per physics step, " +
                                $"server ~{_frames / Math.Max(0.001f, _frameTimeSum):0} physics steps/s, {_raysThisPeriod / 5} rays/s{(_botStride > 1 ? $", race bots think every {_botStride} steps (big lobby)" : "")}{LapReport(_frames)}");
            _nextPerfLog = now + 5f; _botMs = 0; _frames = 0; _frameTimeSum = 0f; _raysThisPeriod = 0;
        }
        // called by the round when a player is eliminated: if it was one of our Block Party bots, say what it was thinking
        public static void OnEliminated(uint netId, string why)
        {
            if (!_bots.TryGetValue(netId, out var b) || !b.OwnBlockParty || b.TrailAt == 0) return;
            var sb = new System.Text.StringBuilder($"[bots] bot {netId} died ({why}). Its last decisions:");
            int n = Math.Min(b.TrailAt, b.Trail.Length);
            for (int i = b.TrailAt - n; i < b.TrailAt; i++) sb.Append("\n    ").Append(b.Trail[i % b.Trail.Length]);
            MelonLogger.Msg(sb.ToString());
        }
        // Every ~7 s (each bot on its own clock, drifting a little so they don't sync up): 15% chance of a tap grab on
        // the nearest bean within 2 m. 'allowed' = the round is going and nothing urgent is happening.
        private static int _grabLogs;
        private static void TickGrab(Bot b, MotorTaskCollection tasks, Vector3 p, float now, ref Vector3 move, bool allowed)
        {
            float grabEvery = Tune("-fgbp_grab_every", 7f);
            if (b.NextGrabRoll < 0f && allowed) b.NextGrabRoll = now + (float)_rng.NextDouble() * grabEvery;
            if (b.NextGrabRoll >= 0f && now >= b.NextGrabRoll)
            {
                b.NextGrabRoll = now + grabEvery * (0.85f + (float)_rng.NextDouble() * 0.3f);
                if (allowed && _rng.NextDouble() < Tune("-fgbp_grab", 0.15f) && NearestBean(b, p, 2f, out b.GrabGo, out b.GrabAt))
                    b.GrabUntil = now + 0.5f;
            }
            var grabTask = tasks.GetTask<MotorTaskGrab>();
            if (grabTask == null) return;
            bool wants = now < b.GrabUntil && b.GrabGo != null;
            Vector3 toT = wants ? b.GrabAt - p : Vector3.zero; toT.y = 0f;
            // Press the button like a player: only once they're within reach (chasing someone with the button held
            // just re-reached over and over), and never sooner than ~0.5-0.8 s after letting go of the last grab.
            // (once the button's down, a little slack; once actually holding someone, the full leash)
            bool holding = b.GrabPressed && b.Fgcc != null && BotGrabConfirmPatch.Holding(b.Fgcc.gameObject);
            float keep = holding ? HoldLeash : b.GrabPressed ? GrabReach + 0.4f : GrabReach;
            bool press = wants && toT.magnitude < keep && (b.GrabPressed || now >= b.NextGrabPress);
            if (b.GrabPressed && !press) b.NextGrabPress = now + 0.5f + (float)_rng.NextDouble() * 0.3f;   // let go
            b.GrabPressed = press;
            if (wants)
            {
                // A character run by the server doesn't look for something to grab by itself: only the player who
                // controls a bean does (the game then sends the target along with the button). So hand it the target.
                try
                {
                    if (grabTask.playerGrabTarget == null) grabTask.playerGrabTarget = new GrabTarget();
                    grabTask.playerGrabTarget.TargetGameObject = b.GrabGo;
                    grabTask.playerGrabTarget.GrabPoint = b.GrabAt;
                }
                catch { }
                // run at them, then lean in once in reach (so the arms reach the right way)
                // (while holding, keep up with them at full pace so the hold isn't stretched)
                if (toT.sqrMagnitude > 0.01f) move = toT.normalized * (toT.magnitude > 1.2f || (holding && toT.magnitude > 0.9f) ? 1f : 0.4f);
                if (press && !b.GrabLogged) { b.GrabLogged = true; if (_grabLogs++ < 20) MelonLogger.Msg($"[bots] bot {b.NetId} grabs '{b.GrabGo.name}' {toT.magnitude:0.0} m away"); }
            }
            else if (grabTask.isRequested || b.GrabGo != null)
            {
                try { grabTask.playerGrabTarget?.Clear(); } catch { }
                b.GrabGo = null; b.GrabLogged = false;
            }
            grabTask.isRequested = press;
        }

        private static readonly List<(Vector3, GameObject)> _realPos = new List<(Vector3, GameObject)>();
        private static float _realPosAt = -1f;
        // the closest other bean (bot or real player) within r, and the spot on it to grab (chest height)
        private static bool NearestBean(Bot b, Vector3 p, float r, out GameObject go, out Vector3 at)
        {
            go = null; at = Vector3.zero; float bestD = r * r;
            foreach (var o in _bots.Values)
            {
                if (o == b || o.Agent == null || o.Fgcc == null) continue;
                Vector3 q = o.Agent.transform.position, d = q - p; d.y = 0f;
                if (d.sqrMagnitude < bestD) { bestD = d.sqrMagnitude; go = o.Fgcc.gameObject; at = q + Vector3.up * 0.9f; }
            }
            float now = Time.realtimeSinceStartup;
            if (now - _realPosAt > 0.2f) { _realPosAt = now; Players.RealPlayers(_realPos); }
            foreach (var (q, g) in _realPos)
            {
                Vector3 d = q - p; d.y = 0f;
                if (d.sqrMagnitude < bestD) { bestD = d.sqrMagnitude; go = g; at = q + Vector3.up * 0.9f; }
            }
            return go != null;
        }
        // the holes of the wall pressing on us, read just inside its face: floor visible from above = no wall there
        private class PinScan { public float T; public List<(float lo, float hi)> Holes = new List<(float, float)>(); }
        private static readonly Dictionary<int, PinScan> _pinScans = new Dictionary<int, PinScan>();
        private static float PinnedHole(Vector3 p, float x0, int n, float prefer)
        {
            float now = Time.realtimeSinceStartup;
            int key = Mathf.RoundToInt(p.z * 2f) * 1000 + Mathf.RoundToInt(p.y);
            if (!_pinScans.TryGetValue(key, out var ps) || now - ps.T > 0.08f)
            {
                if (ps == null) { if (_pinScans.Count > 100) _pinScans.Clear(); _pinScans[key] = ps = new PinScan(); }
                ps.T = now; ps.Holes.Clear();
                float zIn = p.z + 0.9f;                       // just inside the wall's face (walls come from +z)
                int start = -1;
                for (int i = 0; i <= n; i++)
                {
                    bool open = i < n && HasFloor(x0 + i * 0.5f, p.y, zIn);
                    if (open && start < 0) start = i;
                    if (!open && start >= 0)
                    {
                        if (i - start >= 2) ps.Holes.Add((x0 + start * 0.5f, x0 + (i - 1) * 0.5f));   // at least ~1 m wide
                        start = -1;
                    }
                }
                _raysThisPeriod += n;
            }
            float bestX = float.NaN, bestD = float.MaxValue;
            foreach (var (lo, hi) in ps.Holes)
            {
                float c = (lo + hi) * 0.5f;
                float d = Math.Abs(c - p.x);
                if (!float.IsNaN(prefer) && Math.Abs(c - prefer) < 1.5f) d -= 3f;     // stick with the hole we were already going for
                if (d < bestD) { bestD = d; bestX = c; }
            }
            return bestX;
        }
        private static uint FirstBot() { foreach (var k in _bots.Keys) return k; return 0; }

        // Pieces of the next wall anywhere in front (also still under the goo): returns the x of the nearest uncovered
        // stretch at least a bean wide, NaN if there's no wall ahead or no gap.
        private static float Scan(Bot b, Vector3 p, float x0, float x1, out float wallDist)
        {
            wallDist = float.MaxValue;
            var center = new Vector3((x0 + x1) * 0.5f, p.y - 4f, p.z + 33f);
            var half = new Vector3((x1 - x0) * 0.5f + 2f, 9f, 31f);
            var cols = Physics.OverlapBox(center, half, Quaternion.identity, -1, QueryTriggerInteraction.Ignore);
            var pieces = new List<Bounds>();
            foreach (var c in cols)
            {
                if (c == null) continue;
                if (!_ignoreCol.TryGetValue(c.Pointer, out bool skip))
                {
                    var size = c.bounds.size;
                    skip = Players.IsBean(c) || size.y < 0.6f || size.z > 40f;
                    _ignoreCol[c.Pointer] = skip;
                }
                if (skip) continue;
                var bb = c.bounds;
                if (bb.min.z < p.z + 0.5f || bb.max.y < p.y - 6f || bb.min.y > p.y + 4f) continue;   // starts under/behind us (the floor), deep down, or overhead
                if (bb.size.x > (x1 - x0) + 8f) continue;                                             // platform-wide structure, not a wall
                if (bb.max.y <= p.y + 0.4f && bb.size.y < 2.5f) continue;                            // floor tiles ahead (late-round corridor)
                if (!IsMoving(c)) continue;                                                           // fixed scenery (corridor sides)
                pieces.Add(bb);
            }
            if (pieces.Count == 0) return float.NaN;
            // nearest wall = nearest piece + everything touching it front to back
            // nearest wall = the nearest piece and whatever starts before it ends (not the next row touching it)
            float near = float.MaxValue, bandMax = float.MinValue;
            foreach (var bb in pieces) if (bb.min.z < near) { near = bb.min.z; bandMax = bb.max.z; }
            wallDist = Math.Max(0f, near - p.z);
            // covered x stretches of that wall (a bean is ~0.5 m from its middle to its side)
            int n = (int)((x1 - x0) / 0.25f) + 1;
            var covered = new bool[n];
            foreach (var bb in pieces)
            {
                if (bb.min.z > bandMax - 0.3f) continue;
                for (int i = 0; i < n; i++) { float x = x0 + i * 0.25f; if (x > bb.min.x - 0.45f && x < bb.max.x + 0.45f) covered[i] = true; }
            }
            float best = float.MaxValue, bestX = float.NaN; int start = -1;
            for (int i = 0; i <= n; i++)
            {
                bool open = i < n && !covered[i] && HasFloor(x0 + i * 0.25f, p.y, p.z);
                if (open && start < 0) start = i;
                if (!open && start >= 0)
                {
                    if (i - start >= 2) { float cx = x0 + (start + i - 1) * 0.125f; float d = Math.Abs(cx - p.x); if (d < best) { best = d; bestX = cx; } }
                    start = -1;
                }
            }
            if (b.NetId == FirstBot() && Time.realtimeSinceStartup >= _nextScanLog)
            {
                _nextScanLog = Time.realtimeSinceStartup + 1f;
                MelonLogger.Msg($"[bots] Block Party scan: {pieces.Count} piece(s) ahead, next wall {wallDist:0.0} m (z {near:0.0}..{bandMax:0.0}), " +
                                (float.IsNaN(bestX) ? "no gap" : $"gap at x={bestX:0.0}"));
            }
            return bestX;
        }
        private static float _nextScanLog;

        // How far the floor runs along z at this x, out from the bots' home line (stops at the platform's edge or at
        // a block standing on it). Shared by every bot using the hole, refreshed 4x a second.
        private class Depth { public float T, Lo, Hi; }
        private static readonly Dictionary<int, Depth> _depths = new Dictionary<int, Depth>();
        private static (float, float) HoleDepth(float x, float y, float baseZ)
        {
            int key = Mathf.RoundToInt(x * 2f);
            float now = Time.time;
            if (_depths.TryGetValue(key, out var d) && now - d.T < 0.5f) return (d.Lo, d.Hi);
            if (d == null) _depths[key] = d = new Depth();
            d.T = now;
            float hi = baseZ, lo = baseZ;
            for (float z = baseZ + 1f; z <= baseZ + 16f && HasFloor(x, y, z); z += 1f) hi = z;
            for (float z = baseZ - 1f; z >= baseZ - 16f && HasFloor(x, y, z); z -= 1f) lo = z;
            d.Lo = lo; d.Hi = hi;
            return (lo, hi);
        }

        // something to stand on at this x, level with us (not a bean, not a wall top)
        private static readonly Dictionary<IntPtr, bool> _isChar = new Dictionary<IntPtr, bool>();
        private static bool HasFloor(float x, float y, float z)
        {
            var hits = Physics.RaycastAll(new Vector3(x, y + 3f, z), Vector3.down, 5f, -1, QueryTriggerInteraction.Ignore);
            float bestDist = float.MaxValue; bool ok = false;
            foreach (var hit in hits)
            {
                if (hit.collider == null || hit.distance >= bestDist) continue;
                if (!_isChar.TryGetValue(hit.collider.Pointer, out bool ch))
                    _isChar[hit.collider.Pointer] = ch = Players.IsBean(hit.collider);
                if (ch) continue;
                bestDist = hit.distance;
                // the first thing from above: floor at our height = can stand; a block top higher up = a corridor side
                ok = hit.normal.y >= 0.5f && hit.point.y <= y + 0.6f;
            }
            return ok;
        }


        // Walls slide towards you; the late-round corridor's sides (stacked blocks) stand still. Only MOVING things
        // count as an incoming wall: the corridor sides had been read as "a wall 2 m ahead" all the time, hiding the
        // real walls coming down the corridor. A collider seen for the first time counts as moving until proven still.
        private class Motion { public float Z, T; public bool Moving = true; }
        private static readonly Dictionary<IntPtr, Motion> _motion = new Dictionary<IntPtr, Motion>();
        private static bool IsMoving(Collider c)
        {
            float now = Time.time, z = c.bounds.center.z;
            if (!_motion.TryGetValue(c.Pointer, out var mo)) { _motion[c.Pointer] = new Motion { Z = z, T = now }; return true; }
            if (now - mo.T >= 0.2f)
            {
                mo.Moving = Math.Abs(z - mo.Z) > 0.05f;
                mo.Z = z; mo.T = now;
            }
            return mo.Moving;
        }
        private struct Hit { public float Dist, Z; public Collider Col; }
        private static readonly Dictionary<IntPtr, bool> _ignoreCol = new Dictionary<IntPtr, bool>();

        // first thing straight ahead that is a WALL: skips beans (any character, whatever layer its bits are on), the
        // floor and slopes (surfaces facing up), and anything running the whole length of the arena
        // kind: -1 anything, 0 walls only (too tall to hop), 1 bars only (low enough to hop)
        private const float HopHeight = 1.7f;
        private static Hit Ray(float x, float y, float z, float floorY, int kind = -1)
        {
            var hits = Physics.RaycastAll(new Vector3(x, y, z), Vector3.forward, 90f, -1, QueryTriggerInteraction.Ignore);
            Hit best = new Hit { Dist = float.MaxValue, Z = float.MaxValue };
            foreach (var hit in hits)
            {
                if (hit.distance >= best.Dist) continue;
                var col = hit.collider;
                if (col == null || Math.Abs(hit.normal.y) > 0.5f) continue;
                if (!_ignoreCol.TryGetValue(col.Pointer, out bool skip))
                {
                    var size = col.bounds.size;
                    skip = Players.IsBean(col) || size.y < 0.6f || size.z > 40f;
                    _ignoreCol[col.Pointer] = skip;
                }
                if (skip) continue;
                if (col.bounds.max.y <= floorY + 0.6f) continue;     // the edge of the next floor tile, not a wall
                if (!IsMoving(col)) continue;                         // corridor sides and other fixed scenery
                bool low = col.bounds.max.y <= floorY + HopHeight;
                if ((kind == 0 && low) || (kind == 1 && !low)) continue;
                best = new Hit { Dist = hit.distance, Z = hit.point.z, Col = col };
            }
            return best;
        }

        // how close (centre to centre, metres) a bot must be to START a grab on someone; -fg_grab_reach to tune
        internal static float GrabReach => Tune("-fg_grab_reach", 1.3f);
        // a tail is grabbed from further off (4 Dec: the bots had to get really close to grab a tail): 2 m, the
        // distance a player's own grab reaches in S1 (CharacterControllerData.playerGrabCheckDistance)
        internal const float TailGrabReach = 2.0f;
        // the reach for this round's grabs
        internal static float ReachNow => Tails.IsTailRound(Show.CurrentRound) ? Math.Max(TailGrabReach, GrabReach) : GrabReach;
        // how far a HELD target can get before the grab drops (-fg_grab_leash)
        internal static float HoldLeash => Tune("-fg_grab_leash", 2.2f);

        private static float Tune(string arg, float def)
            => float.TryParse(Mod.ArgValue(arg), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def;

        private static bool _loggedSpan;
        private static void LogWaypointSpan(BotAIWaypoints w, float playersZ)
        {
            if (_loggedSpan) return;
            _loggedSpan = true;
            try
            {
                float lo = float.MaxValue, hi = float.MinValue; int n = 0, jumps = 0;
                foreach (var g in w.OrderedWaypoints)
                    if (g?.Waypoints != null)
                        foreach (var d in g.Waypoints)
                            if (d?.Transform != null) { float z = d.Transform.position.z; lo = Math.Min(lo, z); hi = Math.Max(hi, z); n++; if (d.Jump) jumps++; }
                MelonLogger.Msg($"[bots] Block Party: players at z={playersZ:0.0}, first wall set root z={w.transform.position.z:0.0}, its {n} points z={lo:0.0}..{hi:0.0} ({jumps} jump points)");
            }
            catch (Exception e) { MelonLogger.Msg("[bots] waypoint span: " + e.Message); }
        }

        private static void SetBrainsEnabled(bool on)
        {
            foreach (var b in _bots.Values)
                try { if (b.Brain != null) b.Brain.enabled = on; } catch { }
        }

        private static void AttachBrain(Bot b)
        {
            b.BrainTried = true;
            string round = Show.CurrentRound;
            if (round == null || !Brains.TryGetValue(round, out var kind)) return;
            // the bot scripts look the character up on their own GameObject: put them where the controller lives
            var fgcc = b.Agent.Character ?? b.Agent.GetComponentInParent<FallGuysCharacterController>() ?? b.Agent.GetComponentInChildren<FallGuysCharacterController>();
            if (fgcc == null) { MelonLogger.Warning($"[bots] bot {b.NetId}: no character controller found"); return; }
            var go = fgcc.gameObject;
            b.Fgcc = fgcc;
            if (go != b.Agent.gameObject) MelonLogger.Msg($"[bots] bot {b.NetId}: controller on '{go.name}', motor agent on '{b.Agent.gameObject.name}'");
            try
            {
                if (kind == "BlockPartyOwn" && Mod.ArgValue("-fgbp_official") == "1") kind = "BlockParty";
                switch (kind)
                {
                    case "EggScrambleOwn":
                    {
                        b.OwnEggScramble = true;
                        int team = Round.TeamOfPlaying(b.NetId);
                        if (fgcc != null && team >= 0) fgcc.SetTeamID(team);
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Egg Scramble (our egg brain), team {team}");
                        break;
                    }
                    case "TailOwn":
                    {
                        b.OwnTail = true;
                        int team = Round.TeamOfPlaying(b.NetId);
                        if (fgcc != null && team >= 0 && Teams.IsTeamRound(round)) fgcc.SetTeamID(team);
                        TailSetup(b);
                        break;
                    }
                    case "RaceOwn":
                        b.OwnRace = true;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: race (our course map)");
                        break;
                    case "JumpClubOwn":
                        b.OwnJumpClub = true;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Jump Club (our beam brain)");
                        break;
                    case "RollOutOwn":
                        b.OwnRollOut = true;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Roll Out (our ring brain)");
                        break;
                    case "HoopsOwn":
                    {
                        b.OwnHoops = true;
                        int team = Round.TeamOfPlaying(b.NetId);
                        if (fgcc != null && team >= 0) fgcc.SetTeamID(team);
                        TailSetup(b);
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Hoopsie Daisy (our hoop brain), team {team}");
                        break;
                    }
                    case "FallBallOwn":
                        b.OwnFallBall = true;
                        FallBallSetup(b);
                        break;
                    case "RnrOwn":
                        b.OwnRnr = true;
                        RnrSetup(b);
                        break;
                    case "HoardersOwn":
                        b.OwnHoarders = true;
                        HoardersSetup(b);
                        break;
                    case "HexOwn":
                        b.OwnHex = true;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Hex-A-Gone (our tile brain)");
                        break;
                    case "TipToeOwn":
                        b.OwnTipToe = true;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Tip Toe (our tile brain)");
                        break;
                    case "PerfectMatchOwn":
                        b.OwnPerfectMatch = true;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Perfect Match (our fruit memoriser)");
                        break;
                    case "DoorDashOwn":
                        b.OwnDoorDash = true;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Door Dash (our door brain)");
                        break;
                    case "BlockPartyOwn":
                    {
                        b.OwnBlockParty = true;
                        _ignoreCol.Clear(); _motion.Clear(); _isChar.Clear(); _laneMaps.Clear(); _depths.Clear(); _pinScans.Clear();   // new level, new colliders
                        var (bmin, bmax) = StartPositions.Bounds();
                        b.HomeZ = (bmin.z + bmax.z) * 0.5f + Tune("-fgbp_home", 2f) + ((float)_rng.NextDouble() - 0.5f) * 3f;
                        b.HomeX = b.Agent.transform.position.x;                           // spread over the platform like players do
                        b.BaseZ = (bmin.z + bmax.z) * 0.5f + Tune("-fgbp_home", 2f);
                        b.FloorY = bmin.y;
                        b.SlotJx = (float)_rng.NextDouble() * 2f - 1f; b.SlotJz = (float)_rng.NextDouble() * 2f - 1f;
                        b.NextHomeRoll = 0f; b.DiveFor = float.NaN; b.DiveAt = -1f; b.NextRunSpot = 0f; b.NextGrabRoll = -1f;
                        b.IdleSpot = new Vector3(b.HomeX, 0f, b.HomeZ);
                        b.React = 0.1f + (float)_rng.NextDouble() * 0.25f;           // not everyone sees the gap at once
                        b.AimOffset = ((float)_rng.NextDouble() - 0.5f) * 0.8f;        // and they don't all aim at its exact middle
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Block Party (our wall reader), reaction {b.React:0.00} s");
                        return;
                    }
                    case "BlockParty":
                    {
                        var ai = go.AddComponent<BlockPartyBotAI>();
                        if (ai._characterController == null) ai._characterController = fgcc;   // its Start never ran here: give it the character ourselves
                        // its Start only hears about wall sections created after it, ours already exist: hand them over
                        var sets = new List<BotAIWaypoints>();
                        foreach (var w in UnityEngine.Object.FindObjectsOfType<BotAIWaypoints>()) if (StartPositions.InLevel(w)) sets.Add(w);
                        sets.Sort((x, y) => x.transform.position.z.CompareTo(y.transform.position.z));
                        foreach (var w in sets) ai.ParseWaypoints(w);
                        // tuning lived on a prefab that isn't in this build; the constructor gave the floats, the vectors are ours
                        var (min, max) = StartPositions.Bounds();
                        ai._randomPosMin = min; ai._randomPosMax = max;
                        // its z thresholds are world positions from an older Block Party layout (start lining up at z < -15,
                        // walk into the gap at z < -25): here the players stand around z = mid, so move them with the platform
                        float mid = (min.z + max.z) * 0.5f;
                        ai._waypointZToStartTargetting = mid + Tune("-fgbp_target", 30f);
                        ai._maxBotZ = mid + Tune("-fgbp_enter", 4f);
                        if (sets.Count > 0) LogWaypointSpan(sets[0], mid);
                        ai._waypointDistToTryJump = new Vector3(2f, 2f, 3f);
                        ai._waypointVariance = new Vector3(0.75f, 0f, 0.5f);
                        b.Brain = ai;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Block Party AI, {sets.Count} wall waypoint set(s), wanders {min}..{max}");
                        break;
                    }
                    case "DoorRush":
                    {
                        var ai = go.AddComponent<DoorRushBotAI>();     // Awake adds and sets up its own NavMeshAgent
                        if (ai._characterController == null) ai._characterController = fgcc;   // its Start never ran here: give it the character ourselves
                        b.Brain = ai;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Door Dash AI (navmesh agent {(go.GetComponent<UnityEngine.AI.NavMeshAgent>() == null ? "MISSING" : "ok")})");
                        break;
                    }
                    case "EggGrab":
                    {
                        int team = Round.TeamOfPlaying(b.NetId);
                        if (fgcc != null && team >= 0) fgcc.SetTeamID(team);   // it picks its own nest by the character's team
                        var ai = go.AddComponent<EggGrabBotAI>();
                        if (ai._characterController == null) ai._characterController = fgcc;   // its Start never ran here: give it the character ourselves
                        b.Brain = ai;
                        MelonLogger.Msg($"[bots] bot {b.NetId}: Egg Scramble AI, team {team}");
                        break;
                    }
                }
                if (b.Brain != null && _manual) b.Brain.enabled = false;
                var rb = b.Brain?.TryCast<BotController>();
                if (rb != null)
                    MelonLogger.Msg($"[bots] bot {b.NetId}: controller read back {(rb._characterController == null ? "NULL" : "ok")}, " +
                                    $"GetComponent finds it: {(rb.GetComponent<FallGuysCharacterController>() != null)}, script on '{rb.gameObject.name}'");
            }
            catch (Exception e) { MelonLogger.Warning($"[bots] bot {b.NetId}: attaching the {kind} AI failed: {e}"); }
        }

        // what the Block Party AI is looking at, to find what it trips over
        private static string DescribeBlockParty(BlockPartyBotAI ai)
        {
            var s = new System.Text.StringBuilder();
            try
            {
                // the wall it's lining up for: its gap points, and where it's actually heading
                try
                {
                    var seg = ai._allWaypoints[ai._currentWallSegmentWaypointsIndex];
                    var grp = seg.OrderedWaypoints[ai._currentWaypointIndex];
                    s.Append($"wall {ai._currentWaypointIndex} gaps:");
                    foreach (var d in grp.Waypoints)
                        s.Append($" ({d.Transform.position.x:0.0},{d.Transform.position.z:0.0}{(d.Jump ? " jump" : "")})");
                    s.Append($" -> heading for {ai._currentWaypointTargetPos} (offset {ai._currentWaypointTargetPosOffset}); ");
                }
                catch { }
                s.Append($"controller={(ai._characterController == null ? "NULL" : "ok")} segment={ai._currentWallSegmentWaypointsIndex} wp={ai._currentWaypointIndex} " +
                         $"target={(ai._currentWaypointTarget == null ? "none" : "set")} default={ai._defaultPos}; sets: ");
                var all = ai._allWaypoints;
                if (all == null) return s.Append("LIST NULL").ToString();
                for (int i = 0; i < all.Count; i++)
                {
                    var w = all[i];
                    if (w == null) { s.Append($"[{i}] DESTROYED; "); continue; }
                    var ord = w.OrderedWaypoints;
                    s.Append($"[{i}] '{w.name}' z={w.transform.position.z:0} groups={(ord == null ? -1 : ord.Length)}");
                    if (ord != null)
                    {
                        int nullDefs = 0, nullTf = 0, total = 0;
                        foreach (var g in ord)
                        {
                            if (g == null || g.Waypoints == null) { nullDefs++; continue; }
                            foreach (var d in g.Waypoints) { total++; if (d == null || d.Transform == null) nullTf++; }
                        }
                        s.Append($" points={total} nullGroups={nullDefs} nullPoints={nullTf}");
                    }
                    s.Append("; ");
                }
            }
            catch (Exception e) { s.Append("(" + e.Message + ")"); }
            return s.ToString();
        }

        private static void BrainDiagnostics()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextBrainLog) return;
            _nextBrainLog = now + 1f;
            foreach (var b in _bots.Values)
            {
                if (b.Brain == null || b.Agent == null) continue;
                try
                {
                    var mv = b.Agent.MotorTasks?.GetTask<MotorTaskMove>();
                    MelonLogger.Msg($"[bots] {b.Brain.GetIl2CppType().Name} bot {b.NetId} at {b.Agent.transform.position} " +
                                    $"move={(mv == null ? Vector3.zero : mv.DesiredMove)} enabled={b.Brain.enabled}");
                    var bp = b.Brain.TryCast<BlockPartyBotAI>();
                    if (bp != null) MelonLogger.Msg("[bots]   " + DescribeBlockParty(bp));
                }
                catch { }
                break;
            }
        }

        /// <summary>New round / dummies cleared: forget them (orders stay).</summary>
        public static void Reset() { _bots.Clear(); }
    }
}
