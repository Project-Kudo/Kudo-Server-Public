// Races: our bot brain for the "run to the finish" rounds (first: Hit Parade, knockout_gauntlet_01).
//
// None of the race levels in this build kept any navigation data (the -fgsurvey run: no navmesh, no bot waypoints),
// so the bots work the course out themselves, the same way the Egg Scramble nests get mapped (EggNav.cs):
//
//   The map. While the countdown runs, the server looks straight down every 50 cm over the whole course (start to
//   finish, plus some room) and keeps every surface a bean can stand on with room above it, several per spot where
//   things overlap (a walkway over the floor, the conveyors under the pendulum deck). Things that move or get pushed
//   (pendulums, sliding walls and poles, the turnstiles) aren't part of that map: they're watched while the round runs.
//   Then, for every spot, the cheapest way to the finish line: walking, dropping down, or jumping up a step. Spots next
//   to a drop or a wall cost a bit more (so the way keeps off edges), so do spots next to a bumper.
//
//   Running. A bot follows that, a few metres ahead at a time, but keeps to its own line across the track instead of
//   everyone queueing on the shortest one, as long as its line isn't much longer. Steps up get a running jump at the
//   distance a jump clears them from (the jump numbers in EggNav.cs). Knocked down, shoved, fell onto the conveyors:
//   it just carries on from wherever it is, because the map covers the whole course, not just the "right" path.
//
//   Moving obstacles. Every physics step the server notes where each one is and how fast it goes. A swinging
//   pendulum's swing gets measured (which way, how wide, how fast), so where the ball WILL be is known a second ahead.
//   A bot near one tries a handful of directions (and stopping) over the next second or so and takes the one that
//   doesn't meet the ball and still gets somewhere: it waits for a ball to pass, or goes behind it. A sliding wall in
//   the way: it looks along the wall for the gap and runs for that. Not perfectly: now and then a bot isn't paying
//   attention for a moment, and the ones looking less far ahead misjudge, so some still get smacked, like people.
//
//   Things on a timetable. A sliding block or pole (COMMON_MovingPlatform) runs a fixed timetable that the server can
//   read straight off it (where it starts and ends, how long a slide takes, the stops), so where it'll be is exact,
//   turnarounds included. A spinning arm (COMMON_Rotator, Slime Climb's hammers) gets its turning speed measured round
//   its pivot. A block sliding along the way a bot runs has a lane: pros keep to the room beside it. One sliding across
//   the way (Slime Climb's third ramp) gets timed: wait for it to pull back, then go.
//
//   Being a person. Each bot has its own reaction at the start, how much it hops around, whether it dives over the
//   line, its own lane, the occasional grab at a neighbour, and a little weave.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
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
        private static readonly HashSet<string> RaceRounds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "knockout_gauntlet_01",     // Hit Parade
            "knockout_gatecrash",       // Gate Crash
            "knockout_slimbclimb",      // Slime Climb
            "knockout_fallmountain_final",  // Fall Mountain (the crown at the top instead of a finish line)
            "knockout_whirlygig_opener",    // The Whirlygig (spinning bars on the floor, big fans across the course)
            "knockout_fruitchute",          // Fruit Chute (uphill against a conveyor, fruit fired down it at you)
            "knockout_dizzyheights_opener", // Dizzy Heights (turntables to cross, balls rolled down at you: RaceSpin.cs)
            "knockout_seesaw_opener",       // See Saw (planks that tip left/right as people stand on them: SeeSaw.cs)
        };
        // See Saw (20 Nov): the planks (COMMON_SeeSaw, physics bodies on a hinge along the course) are floor for the map, which
        // is made with them level. Crossing one away from its hinge line costs more the further out (a bean out there tips it
        // and slides off the low end), so the way keeps near the hinge lines and changes over between planks where they meet.
        // While running, a bot on a tilted plank is looked up as if the plank were level (SeeSaw.Flatten: the map's heights),
        // leans back towards the hinge line when its side is tipped down, and jumps a step up onto the next plank when the
        // two have tipped apart (RaceSawSteer).
        private static bool RaceSawRound => Show.CurrentRound == "knockout_seesaw_opener";
        private static bool RaceFruitRound => Show.CurrentRound == "knockout_fruitchute";
        private static bool RaceFmRound => Show.CurrentRound == "knockout_fallmountain_final";
        private static bool RaceWgRound => Show.CurrentRound == "knockout_whirlygig_opener";
        // Rounds where everything spinning is followed as what it really is: a bar or blade turning round its pivot about
        // whatever axis it turns (The Whirlygig's bars are 18-36 m long and sweep the whole floor; its fans turn about an
        // axis along the course). The old way (a box going round in a circle, only small things) stays for the rounds
        // already tuned with it.
        private static readonly HashSet<string> RaceSegRounds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "knockout_whirlygig_opener",
        };
        private static bool RaceSegRound => Show.CurrentRound != null && RaceSegRounds.Contains(Show.CurrentRound);
        // how much room around start + finish the map takes in (Slime Climb's tiers reach well past its start markers)
        private static readonly Dictionary<string, float> RacePad = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            { "knockout_slimbclimb", 28f },
            { "knockout_fallmountain_final", 20f },
            { "knockout_whirlygig_opener", 30f },     // (the last part has side ways out round small spinning discs, ~50-60 m off the middle)
            { "knockout_dizzyheights_opener", 20f },  // (the first floor and its turntables reach 44 m out each side; start and finish are under 30)
            { "knockout_seesaw_opener", 50f },        // (the widest row of planks reaches x -76..63; start and finish are within x -28..24)
        };
        // Rounds with 3-4 m gaps to jump on the level (Slime Climb's third ramp is three platforms with 2.5-3.5 m gaps
        // between them, all at the same height: the "only downhill" rule for jumps that long cut the map in two there,
        // so no bot had a way from the start). A running jump clears ~5 m on the level, so it's safe; it stays off for
        // the rounds already tuned without it.
        private static readonly HashSet<string> RaceLevelLeaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "knockout_slimbclimb",
            "knockout_whirlygig_opener",
        };
        // Rounds with bigger jumps than the defaults allow (The Whirlygig: a 1.9 m block to jump up onto, then a jump 2.2 m
        // across and 1.6 m up onto the raised floor past the first fan (the only way on: the map had no way from the start);
        // and a 4.2 m jump on the level from the checkpoint onto the big disc at the end). A jump tops out 2.5 m up, and a
        // running one on the level carries ~6 m, so these are all fine for a bean.
        private static readonly HashSet<string> RaceBigJumps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "knockout_whirlygig_opener",
            // See Saw (21 Nov): every checkpoint platform is 1.85 m above the planks with a ~0.6 m gap before it; jumps up
            // were capped at 1.7 m, so the map had no way from the start at all ("no way from the start: it stops about
            // 437 m along", every bot 'lost', running straight ahead). Up to 2.05 m over a gap of up to 2 m here.
            "knockout_seesaw_opener",
        };
        private static float RaceGapUpMax(RaceMap m, float glen) =>
            m.BigJumps && glen <= 6.01f ? (m.Saws.Count > 0 && glen <= 4.01f ? 2.05f : 1.7f) : 0.8f;
        // Rounds with inflatable walls (round tubes) to go round, never step onto or jump through: Slime Climb.
        private static readonly HashSet<string> RaceTubeRounds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "knockout_slimbclimb",
        };
        private static bool IsRaceRound => Show.CurrentRound != null && RaceRounds.Contains(Show.CurrentRound);

        // The last half second of the countdown: every bot already holds "forward" like a player does, so at GO they're
        // off at a run instead of standing there for a moment. (Until GO the server keeps the bodies where they stand.)
        private static void RacePreGo(float now)
        {
            if (now < Round.GoTime - 0.5f || now >= Round.GoTime + 0.05f) return;
            Vector3 fwd = _rm != null ? _rm.Axis : Vector3.forward;
            foreach (var b in _bots.Values)
            {
                try
                {
                    var t = b.Agent != null ? b.Agent.MotorTasks : null;
                    var mv = t?.GetTask<MotorTaskMove>();
                    if (mv != null) { mv.DesiredMove = fwd; mv.isRequested = true; }
                }
                catch { }
            }
        }

        // ---------------------------------------------------------------- the map of the course

        private class RaceMap
        {
            public float X0, Z0, Y0, Y1, Cell; public int W, D;
            public int[] First; public byte[] Count;
            public readonly List<float> Build = new List<float>(), BuildNy = new List<float>(); public readonly List<bool> BuildConv = new List<bool>();
            public bool[] OnConv;                                               // per spot: on a conveyor belt
            public readonly List<byte> BuildWall = new List<byte>(); public byte[] WallMask;   // per spot: invisible wall that way (1 +x, 2 -x, 4 +z, 8 -z)
            public bool[] NearTube;
            public float[] GradX, GradZ;
            public float[] Lat, Along; public bool LaneBias;                    // per spot: across / along the course from the start (Fall Mountain's lanes)                                        // per spot: which way (and how steeply) its floor rises
            public List<(float x, float z, float y, float r)> Rotors;           // spinning hammers: pivot, height, how far they reach                                             // per spot: within ~1 m of an inflatable wall standing over it
            public float ConvAx, ConvAz, ConvSize;                              // the (biggest) conveyor's long direction
            public float[] H, Ny; public int[] CellOf; public float[] Pen;     // Ny: how flat the surface is (1 = flat)
            public bool[] Narrow;                                               // on something too narrow to keep off its edges (a log, a walkway)
            public NavField FieldSafe, DzMidField;   // (DzMidField: Dizzy Heights' way over the middle discs, for the 10% that take it)                                          // the way for careful players: the same, but logs and walkways cost a lot
            // Variants of both, each with its own random "this bit looks a little slower" over the course (3 m patches,
            // up to +40%): bots on different variants take different logs, sides and lines instead of one queue.
            // [2]: the hoppers' ways (a few pros): the bold one, plus hopping an inflatable wall low enough to clear
            public readonly NavField[][] Var = { new NavField[RaceVariants], new NavField[RaceVariants], new NavField[RaceVariants] };
            public float[] TubeTop;                                             // per column: the top of an inflatable wall there (or -inf)
            public float FirstTube = float.PositiveInfinity;                    // the lowest wall's top (the first one, at the start)
            public float[] ConvTop;                                             // per column: the top of a conveyor belt there (or -inf)
            // everything solid the scan saw in each column (the top of each collider there, standable or not): a jump
            // over a hole must not go through something sticking up in between (a rail, an inflatable wall, a roller)
            public readonly List<float> BuildSolid = new List<float>(); public int[] SolidFirst; public byte[] SolidCount; public float[] SolidY;
            public Vector3 Axis, Right;                                         // the course's general direction, and across it
            public int NextCell; public bool Ready, Failed, FieldBusy; public NavField Field;
            public int LoadId; public float StartedAt, ScanMs; public int Targets, Deadly; public float[] BeltVx, BeltVz; public List<int> TargetList; public float ClimbUsed; public bool FanPenDone, EndLanes; public bool[] BumpCell; public float[] RowMinX, RowMaxX; public float[] FcSide, FcBumpD; public bool[] FcLee; public List<(float x0, float x1, float z0, float z1, int side)> FcShelters;
            public List<(float px, float py, float pz, float ax, float az, float reach, float band)> Fans; public bool LevelLeaps, BigJumps, Tubes, HopsReady, HopsLogged, RouteLogged;
            public bool DeepDrops, TubeWalls; public List<(float cx, float cz, float top, float r, float w)> Spins;
            public readonly List<byte> BuildSpin = new List<byte>(); public byte[] SpinOf; public float[] SpinV;   // per spot: which turntable it's on (1..; 0: none)   // jumps down further allowed; turntables (as plain numbers)
            public readonly List<Bounds> Bumpers = new List<Bounds>();
            public readonly List<(float x0, float x1, float z0, float z1, float y0, float y1)> Shelters = new List<(float, float, float, float, float, float)>();         // Fall Mountain's diamond blocks: boulders split round them
            public readonly List<Bounds> Finish = new List<Bounds>();
            public readonly List<(float cx, float cz, float hx, float hz, float top)> Saws = new List<(float, float, float, float, float)>();   // See Saw's planks, level (plain numbers)
            public float[] SawPen;                                              // per spot: how far out from its plank's hinge line (cost)
        }
        private const float RaceCell = 0.5f;
        private const int RaceVariants = 5;
        private static RaceMap _rm;
        // the field the bot being thought about uses: the bold one (logs and walkways welcome) or the careful one
        private static NavField _rcCur;
        private static NavField RF(RaceMap m) => _rcCur ?? m.Field;
        private static float _rmStep = -1f, _rmNextTry;
        private static readonly Dictionary<int, byte> _rcCol = new Dictionary<int, byte>();   // collider -> 0 solid, 1 ignore, 2 moving obstacle

        private class RaceHaz
        {
            public Collider C; public string Name; public bool Pendulum, Moved, Logged, Gate, Boulder, LogRoll;
            public Bounds B; public Vector3 Pos, Vel, Prev, C0, Axis; public float PrevT = -1f;
            public float MinS = float.MaxValue, MaxS = float.MinValue, Omega; public int OmegaN; public float FirstAt = -1f;
            // where it'll be every 0.1 s for the next 1.2 s, worked out once per physics step for every bot to share
            public bool Avoid; public float Ex, Ez, Y0, Y1; public readonly float[] Px = new float[RacePredN + 1], Pz = new float[RacePredN + 1];
            // a sliding platform/block/pole (COMMON_MovingPlatform): its whole timetable is in the component, so where it
            // will be is exact, turnarounds included. Sw*: the whole stretch it sweeps.
            public COMMON_MovingPlatform Plat; public bool PlatOk; public int PlState; public bool PlRep;
            public float PlSx, PlSz, PlEx, PlEz, PlDur, PlD0, PlSd, PlEd, PlEl, PlOx, PlOz, SwX0, SwX1, SwZ0, SwZ1, PlTx, PlTz;
            // a spinning arm (COMMON_Rotator turning about the vertical): measured angle and speed around its pivot
            public Transform RotT; public bool Rot, RotHas, RotTilted; public float RotPx, RotPz, RotR, RotAng, RotW; public int RotN;
            // (and the same read off how the rotator's own rotation changes, like the turntables: yaw rate about +y, how upright its axis is)
            public Quaternion RotQ; public bool RotQHas; public float RotYaw, RotAxY, RotSpan; public int RotQN;
            // a spinning bar/blade as a capsule (segment A-B, radius R) fixed to the spinning thing: its ends in that thing's
            // own space, the axis and speed it turns at (measured from how its rotation changes every physics step), and
            // where the ends will be every 0.1 s
            public bool FanHas; public float FanCx, FanCz, FanApp, SegThin;              // a fan: where the way goes through it, and from which side
            public bool Seg, SegHas, SegLow, SegLogged; public Vector3 SegLA, SegLB; public float SegR, SegLen, SegW, SegAxX, SegAxY, SegAxZ = 1f;
            public float SegQx, SegQy, SegQz, SegQw = 1f, SegPx, SegPy, SegPz, SegTop, SegBot; public int SegN;
            public readonly float[] SAx = new float[RacePredN + 1], SAy = new float[RacePredN + 1], SAz = new float[RacePredN + 1];
            public readonly float[] SBx = new float[RacePredN + 1], SBy = new float[RacePredN + 1], SBz = new float[RacePredN + 1];
        }
        private const int RacePredN = 12;
        private static readonly List<RaceHaz> _rcHaz = new List<RaceHaz>();
        private static float _rcHazStep = -1f, _rcHazLogAt = -1f;

        private const int Pro = 0, Amateur = 1, Noob = 2;
        // default share of pros and noobs per round (the rest are amateurs); -fgrace_pro / -fgrace_noob override
        private static readonly Dictionary<string, (float pro, float noob)> RaceSkillMix = new Dictionary<string, (float, float)>(StringComparer.OrdinalIgnoreCase)
        {
            { "knockout_gatecrash", (0.53f, 0.05f) },     // (was 45/35/20: noobs down to 5%, the rest kept in proportion)
        };
        private static readonly string[] SkillName = { "pro", "amateur", "noob" };
        private static readonly int[] _rcSkillN = new int[3], _rcSkillFin = new int[3];

        private class RcState
        {
            public int Skill, Variant; public float HazWeight, Weave, PauseUntil, PauseTurn, NextPauseRoll, NextDiveRoll;
            public float React, Aware, Horizon, HopEvery, NextHop, Lane, NextLaneRoll, WeavePh, WeaveFq, AimErr;
            public bool Diver, Attentive = true; public float NextAttn;
            public float NextPlan; public Vector3 Aim, LastPos, LastVel; public bool HasAim;
            public int ClimbFrom = -1, ClimbTo = -1; public float JumpCd, ClimbStall = -1f, Slope; public bool ClimbGap;
            public Vector3 ClimbPushDir; public float ClimbPushUntil; public bool PushIsClimb; public float JumpHoldSince = -1f, JumpHoldMax;
            public bool BunnyHop;
            public float LineUpAt = -10f, StepBackUntil, StepBackAt = -10f;
            public bool BlockDiver; public int FaceFrom = -1; public float FaceUntil, FaceCheckAt;   // dives off the blocks; a less crowded face picked
            public float RunupUntil, RunupTo, TallAt = -1f, TallTop, TallV, TallD; public Vector3 TallFrom;   // run-ups for tall steps / jumps up
            public float HopRoll, HopSince = -1f, HopTryAt; public bool HopGaveUp, ClimbHop; public Vector3 HopPos, HopWall, HopDir;
            public float BestDist = float.PositiveInfinity, BestAt;
            public float UnstickUntil, UnstickSide; public int Unsticks;
            public float GapUntil; public Vector3 GapAim;
            public float SawCheckAt, SawSpread, SawSideX, SawEdge, SawRise, SawGap, SawGoAt, SawHeldSince = -1f; public bool SawInit; public int SawMode;
            public float SawTgt = float.NaN, SawLaneX = float.NaN, SawLaneA, SawLaneB, SawLowSince = -1f, SawNoReachSince = -1f, SawAdmitCd, SawLaneHeld = -1f; public SeeSaw.Plank SawPl, SawLanePl; public bool SawDropLogged;
            public float SawLineE, SawLineM, SawLineO, SawArriveAt, SawLaneCheckAt, SawSideAt, SawUnderAt; public int SawLaneIdx; public bool SawRepick; public Collider SawUnder;
            public float AvoidUntil; public bool Waiting;
            public int Hits; public float HitAt = -10f, SelfJumpAt = -10f;
            public bool Finished; public float FinishAt;
            public float NextPushCheck, PushSide, NextBarge; public Vector3 PushRight;
            public RaceGate GateRef; public float GateRechoose, GateLat, GateHalf; public bool GateGreedy, GateWait;
            public RaceHaz PushFor; public bool PushTimes, PushEntered; public float PushGoAt, PushErr, PushHoldSince = -1f, PushGoUntil, LeapAimUntil; public Vector3 LeapAim;
            public int Tick; public Vector3 LastMove; public bool Careful, HoldLeap, LeapLogged; public float LeapDiveAt, GatePredErr, LastDist = float.PositiveInfinity, LeapGoUntil, LeapLogAt;
            public float CrownUntil, CrownGrabAt, CrownBest, CrownFrom, GoLogNext; public bool CrownMissLog;
            public float CrownReach, CrownSkew; public bool CrownEager;
            public bool Riding;
            // Dizzy Heights, who does what: over the first part's turntables 30% bunny-hop, 65% go round with the
            // spin (3/5 out or more), 5% straight over; 10% fall off one of the floating discs; 10% take the middle discs; and each
            // rides the floating discs its own way out from the rim (so they don't all run the one line)
            public int DzStyle, DzFallSeq, DzRides; public bool DzFall, DzMid, DzFell; public float DzEdge, DzFallFrom = -1f;                                                  // riding a turntable round to where it throws it at the next one (RaceSpin.cs)
            public bool BarJumper, TakesBoost, FellVoid, InLane; public Vector3 LanePrev; public float BarLead, EndBest, LaneCheckAt, LogLead, LogJumpAt = -9f; public RaceHaz LogJumped; public bool EdgeLogged; public int FcLane; public float EdgeU, FcOff, TapUntil, TapNext, TapAng; public int ShIdx = -1, ShPhase; public float ShHoldFrom = -1f; public bool ShLogged;
            public float HamLogAt = -99f, HamX, HamFirstZ, HamStartZ, HamEndZ, HamAt, HamProg, HamProgAt, HamSkipZ, HamSkipUntil = -1f; public bool HamOn, HamRail, HamLearned; public int HamHits;
            public bool WgDecided, WgSkip, WgDived, WgLedgeNow, WgOnBlock; public int WgPhase, WgTries, WgLedges, WgSwaps; public bool WgBackUp; public int WgCorner; public float WgCornerAt, WgAt, WgDiveAt, WgJumpCd, WgGrabFrom, WgHangAt, WgWallX, WgBlockX, WgRouteAt;   // (The Whirlygig's conveyor skip, RaceWgSkip)
            public RaceHaz FanFor, FanLogFor; public bool FanTimes; public float FanWaitSince = -1f;                         // jumps the low spinning bars, and how early          // this go at the crown: how high it jumps for it from, off-line by how much
            public string Doing = ""; public bool Gone, SpreadSet, FmDropJump, FmDropLogged; public float ProgDist, SpreadLane, SpreadFrom, FmOff, FmOffAt;
        }
        private static readonly Dictionary<uint, RcState> _rc = new Dictionary<uint, RcState>();
        private static float _rcLogAt; private static bool _rcCarefulLogged;
        private static int _rcHopLogs, _rcHopUp, _rcHopMiss, _rcGoneLogs, _rcSlowLogs, _rcVarNext, _rcGoLogs;
        private static int _rcHitLogs, _rcStuckLogs, _rcGapLogs, _rcFinishLogs, _rcHitsTotal, _rcFinished, _rcPushLogs;

        // Only what a bean actually bumps into counts: the level is full of camera-only colliders (the "CameraCollider"
        // layer, which beans go straight through) that made fake floors and ceilings all over the first map.
        // (Physics.GetIgnoreLayerCollision answers "ignored" for every layer on this server, which gave an empty mask and
        // no map at all. The game's own collision table, read from globalgamemanagers: what the Player layer (9) hits.)
        private const int RacePlayerHits = unchecked((int)0xfca55bcd);
        private static int _rcMask; private static bool _rcMaskSet;
        private static int RaceMask()
        {
            if (_rcMaskSet) return _rcMask;
            _rcMaskSet = true;
            int pl = 9;
            try { var cc = UnityEngine.Object.FindObjectOfType<FallGuysCharacterController>(); if (cc != null && cc.Collider != null) pl = cc.Collider.gameObject.layer; } catch { }
            int m = 0;
            try { for (int l = 0; l < 32; l++) if (!Physics.GetIgnoreLayerCollision(pl, l)) m |= 1 << l; } catch { m = 0; }
            string how = "Unity's collision table";
            if ((m & 1) == 0 || (m & (1 << 13)) != 0 || pl != 9) { m = RacePlayerHits; how = "the game's table for the Player layer (Unity's answer was unusable)"; }
            _rcMask = m;
            var names = new List<string>();
            for (int l = 0; l < 32; l++) if ((m & (1 << l)) == 0) { string n = LayerMask.LayerToName(l); if (!string.IsNullOrEmpty(n)) names.Add(n); }
            MelonLogger.Msg($"[race] beans are on layer {pl}; mask from {how}; the map ignores: {string.Join(", ", names)}");
            return m;
        }

        // Fall Mountain's lanes: the three starting lanes run ~32 m from the start; from there to ~235 m up, left or right
        private const float FmStartLanes = 32f, FmSideEnd = 235f; private const int FmLeftVariant = 4;
        // (24 Nov: they all filed into one line up each side. Now variants 3-4 keep left, 0-2 right, each its own line
        // across its side, and each bot takes the side nearer where it started)
        private static bool FmLeft(int v) => v >= 3;
        private static float FmPref(int v) => v == 0 ? 12f : v == 1 ? 7.5f : v == 2 ? 16f : v == 3 ? -7.5f : -12.5f;

        // How long before GO the bots are let go (they show up a little behind on your screen): -fgearlygo <s>
        public static float EarlyGo => Tune("-fgearlygo", 0.1f);

        private static void RaceReset()
        {
            // the map was built before the round started (during the intro), for this very level: keep it, start the bots afresh
            if (_rm != null && _rm.LoadId == StartPositions.LoadId)
            {
                Array.Clear(_rcSkillN, 0, 3); Array.Clear(_rcSkillFin, 0, 3);
                _rcCrownLogs = 0; _rcHamLogs = 0; _rcHamWhy.Clear(); _rcTiltLogs = 0; _rcHamPicks = 0; _rcHamDone = 0; _rcFmSideLogs = 0; _rcWgLogs = 0; Array.Clear(_wgN, 0, _wgN.Length); _wgSumHash = 0; _wgSumAt = 0f; _rcMantle.Clear(); BotMantlePatch.Reset(); _rcMantleLogs = 0; _rcBouldersAt = 0f; _rcFruitNames.Clear(); _rcFruitSeen = 0; _rcLogSeen = 0; _rcLogJumpLogs = 0; _rcEdgeDiag = 0; _rcChuteFor = null; _rcBeltDropLogs = 0; _rcRampHopLogs = 0; _rcBarLogs = 0; _rcTallLogs = 0; _rcFaceLogs = 0; _rcFanLogs = 0; _rcLaneLogs = 0; _rcBeltSummary = false;
                _rcLeapLogs = 0; _rcCarefulLogged = false; _rcPushLogs = 0; _rcEdgeLogs = 0; _rcHopLogs = _rcHopUp = _rcHopMiss = _rcGoneLogs = _rcSlowLogs = _rcGoLogs = 0; _rcVarNext = _rng.Next(RaceVariants);
                _rc.Clear(); _rcLogAt = 0f; _rcHitLogs = _rcStuckLogs = _rcGapLogs = _rcFinishLogs = _rcHitsTotal = _rcFinished = 0;
                _rcSawLogs = _rcSawJumpLogs = _rcSawBoardLogs = _rcSawDropLogs = 0; _rcSawPlanAt = _rcSawPlanLogAt = 0f; _sawBy.Clear(); _sawStartEdgeZ = float.NaN;
                if (_rm.Ready) MelonLogger.Msg("[race] the way was worked out before the round started (during the intro)");
                return;
            }
            _rcMask = 0; _rcMaskSet = false; RaceSpinReset();
            _rcBarLogs = 0; _rcTallLogs = 0; _rcFaceLogs = 0; _rcFanLogs = 0; _rcLaneLogs = 0; _rcBeltSummary = false; _rcSawLogs = _rcSawJumpLogs = _rcSawBoardLogs = _rcSawDropLogs = 0; _rcSawPlanAt = _rcSawPlanLogAt = 0f; _sawBy.Clear(); _sawStartEdgeZ = float.NaN;
            _rm = null; _rmStep = -1f; _rmNextTry = 0f; _rcCol.Clear(); _rcTube.Clear(); _rcConv.Clear(); _rcWalls.Clear(); _rcBelts.Clear(); _rcBeltsAt = -1f; _rcBeltLogAt = 0f; _rcHaz.Clear(); _rcHazStep = -1f; _rcHazLogAt = -1f;
            _rcGates.Clear(); _rcGatesBuilt = false; _rcGatesTry = 0f; _rcGateLogAt = 0f;
            Array.Clear(_rcSkillN, 0, 3); Array.Clear(_rcSkillFin, 0, 3);
            _rcCrown = null; _rcCrownCol = null; _rcCrownGo = null; _rcCrownSizeLogged = false; _rcCrownZones.Clear(); _rcCrownLogs = 0; _rcBouldersAt = 0f;
            _rcLeapLogs = 0; _rcCarefulLogged = false; _rcPushLogs = 0; _rcEdgeLogs = 0; _rcHopLogs = _rcHopUp = _rcHopMiss = _rcGoneLogs = _rcSlowLogs = _rcGoLogs = 0; _rcVarNext = _rng.Next(RaceVariants);
            _rc.Clear(); _rcLogAt = 0f; _rcHitLogs = _rcStuckLogs = _rcGapLogs = _rcFinishLogs = _rcHitsTotal = _rcFinished = 0;
        }

        private static byte RaceClass(Collider c)
        {
            if (c == null) return 1;
            int id = c.GetInstanceID();
            if (_rcCol.TryGetValue(id, out var k)) return k;
            k = 0;
            try
            {
                if (NavIgnore(c)) k = 1;
                else if (c.GetComponentInParent<COMMON_MovingPlatform>() != null || c.GetComponentInParent<COMMON_Pendulum>() != null) k = 2;
                else if (c.GetComponentInParent<COMMON_Rotator>() is COMMON_Rotator crot) k = RaceIsTurntable(c, crot) ? (byte)0 : (byte)2;   // (a turntable is floor)
                else if (RaceSawRound && c.GetComponentInParent<COMMON_SeeSaw>() != null) k = 0;      // (See Saw's planks are floor)
                else
                {
                    var rb = c.attachedRigidbody;
                    if (rb != null && !rb.isKinematic) k = 1;      // gets pushed around (the turnstiles): neither floor nor wall
                }
            }
            catch { k = 0; }
            _rcCol[id] = k;
            return k;
        }

        // the part of the level the course is in: start to finish, plus room, cut down to where there's level
        // ---------------------------------------------------------------- Fall Mountain's crown
        //
        // No finish line: the crown hangs over the end of the top platform, about 4 m above the two ledges either side of
        // it. Players run up onto a ledge, jump off it towards the crown and grab it at the top of the jump (the level's
        // own AI helpers mark exactly that: "CrownJumpPoint Left/Right" on the ledges). The way leads to those ledges; from
        // there the bot runs at the crown, jumps, and grabs. A grab that reaches it qualifies the bot, like a player's.
        private static COMMON_GrabToQualify _rcCrown; private static Collider _rcCrownCol; private static GameObject _rcCrownGo;
        private static readonly List<Bounds> _rcCrownZones = new List<Bounds>();
        private static int _rcCrownLogs;
        private static List<Bounds> RaceCrownZones()
        {
            _rcCrownZones.Clear();
            try
            {
                foreach (var g in UnityEngine.Object.FindObjectsOfType<COMMON_GrabToQualify>())
                {
                    if (g == null || !StartPositions.InLevel(g)) continue;
                    _rcCrown = g; _rcCrownGo = g.gameObject;
                    _rcCrownCol = g.GetComponent<Collider>() ?? g.GetComponentInChildren<Collider>();
                    break;
                }
                if (_rcCrown == null) return _rcCrownZones;
                Vector3 c = _rcCrownGo.transform.position;
                foreach (var t in UnityEngine.Object.FindObjectsOfType<Transform>())
                {
                    if (t == null || !(t.name ?? "").StartsWith("CrownJumpPoint", StringComparison.OrdinalIgnoreCase) || t.name.Contains("Destination")) continue;
                    Vector3 q = t.position;
                    if ((q - c).magnitude > 15f) continue;
                    _rcCrownZones.Add(new Bounds(q + Vector3.up * 0.5f, new Vector3(3f, 3f, 3f)));
                }
                if (_rcCrownZones.Count == 0) _rcCrownZones.Add(new Bounds(c - Vector3.up * 5f, new Vector3(10f, 4f, 10f)));
                MelonLogger.Msg($"[race] the crown at ({c.x:0.0},{c.y:0.0},{c.z:0.0}): the way leads to {_rcCrownZones.Count} spot(s) to jump for it from" +
                                string.Concat(_rcCrownZones.ConvertAll(z => $" ({z.center.x:0.0},{z.center.y - 0.5f:0.0},{z.center.z:0.0})")));
            }
            catch (Exception e) { MelonLogger.Warning("[race] crown: " + e.Message); }
            return _rcCrownZones;
        }

        // Near the crown, up on one of the ledges beside it: wait there while it's still too high to reach (it comes down as
        // the round goes on), then run at it, jump off the ledge's edge towards it, and hold grab through the jump. A grab
        // that gets the hands to it qualifies the bot, like a player's. (Waiting for it to get within ~2.4 m of the end of
        // the ledge and then running at it, they ran straight off the edge without jumping: the ledge ends ~5 m out.)
        private static bool RaceCrownTick(Bot b, RcState s, MotorTaskCollection tasks, Vector3 p, float now, bool grounded, ref Vector3 move, ref bool wantJump)
        {
            if (_rcCrownGo == null || s.Finished) return false;
            var m = _rm;
            Vector3 c = _rcCrownGo.transform.position, d = c - p; d.y = 0f;
            float hd = d.magnitude, above = c.y - p.y;
            bool jumping = now < s.CrownUntil;
            // on a ledge: by one of the jump spots, about level with it
            bool onLedge = false;
            foreach (var z in _rcCrownZones)
            {
                Vector3 zc = z.center; zc.y -= 0.5f;
                Vector3 dz = zc - p; float dy = dz.y; dz.y = 0f;
                if (dz.magnitude < 4.5f && Math.Abs(dy) < 1.5f) { onLedge = true; break; }
            }
            if (!jumping && !onLedge) return false;
            Vector3 dir = hd > 0.05f ? d / hd : (move.sqrMagnitude > 0.01f ? move.normalized : Vector3.forward);
            var gt = tasks.GetTask<MotorTaskGrab>();
            if (!jumping)
            {
                // still too high to reach from a jump (the hands get ~4.6 m above the ledge at the top of one): stay by the
                // jump spot, shuffling a little like players do
                // (how high it is when this bot thinks it can get it: most wait for it to come within reach, some go too early;
                // rolled once per go at it)
                if (s.CrownReach <= 0f)
                {
                    double er = _rng.NextDouble();
                    s.CrownEager = er < (s.Skill == Pro ? 0.08 : s.Skill == Amateur ? 0.2 : 0.35);
                    s.CrownReach = s.CrownEager ? 5.4f + (float)_rng.NextDouble() * 0.8f : 4.9f;
                    // and some just misjudge it: run and jump a bit off to one side of it, so the hands go past (pros a
                    // quarter of the time, amateurs nearly half, noobs most of the time)
                    double mr = _rng.NextDouble();
                    bool off = mr < (s.Skill == Pro ? 0.25 : s.Skill == Amateur ? 0.45 : 0.65);
                    s.CrownSkew = off ? (1.6f + (float)_rng.NextDouble() * 0.8f) * (_rng.NextDouble() < 0.5 ? -1f : 1f) : 0f;
                }
                bool reachable = above < s.CrownReach;
                if (!reachable)
                {
                    s.Doing = "crown-wait";
                    Vector3 home = Vector3.zero; float best = 99f;
                    foreach (var z in _rcCrownZones) { Vector3 zc = z.center; float dd = (zc - p).magnitude; if (dd < best) { best = dd; home = zc; } }
                    Vector3 h = home - p; h.y = 0f;
                    move = h.magnitude > 0.8f ? h.normalized * 0.6f : dir * (Mathf.Sin(now * 1.7f + b.NetId) * 0.15f);
                    if (gt != null) gt.isRequested = false;
                    return true;
                }
                s.Doing = "crown-run";
                if (s.CrownSkew != 0f)
                {
                    Vector3 off = c + Vector3.Cross(Vector3.up, dir) * s.CrownSkew - p; off.y = 0f;
                    if (off.sqrMagnitude > 0.01f) dir = off.normalized;
                }
                move = dir;
                // jump at the end of the ledge (no floor at ledge height just ahead), or once close enough under it
                bool edge = m != null && m.Ready && RaceNodeLevelXZ(m, p.x + dir.x * 0.8f, p.z + dir.z * 0.8f, p.y, 0.6f, 0.8f) < 0;
                float closeAt = s.Skill == Noob ? 2.4f + (float)(_rng.NextDouble() - 0.5) * 1.2f : 2.4f;
                if (grounded && now >= s.JumpCd && (edge || hd < closeAt))
                {
                    wantJump = true; s.JumpCd = now + 1.0f; s.CrownUntil = now + 1.1f; s.CrownGrabAt = now + (s.Skill == Noob ? 0.2f + (float)_rng.NextDouble() * 0.25f : 0.12f);
                    s.CrownMissLog = true; s.CrownBest = 99f; s.CrownFrom = hd;
                    bool off = s.CrownSkew != 0f;
                    s.CrownReach = 0f;                                                 // (rolled again for the next go)
                    if (_rcCrownLogs < 12 && (off || s.CrownEager))
                        MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} goes for the crown {(s.CrownEager ? $"too early ({above:0.0} m above)" : "")}{(s.CrownEager && off ? " and " : "")}{(off ? $"{Math.Abs(s.CrownSkew):0.0} m off to one side" : "")}");
                }
                return true;
            }
            // in the air on the jump for it: steer at it, hold grab
            s.Doing = "crown-jump";
            move = dir;
            if (s.CrownSkew != 0f)
            {
                Vector3 off = c + Vector3.Cross(Vector3.up, dir) * s.CrownSkew - p; off.y = 0f;
                if (off.sqrMagnitude > 0.01f) move = off.normalized;
            }
            if (now >= s.CrownGrabAt && gt != null)
            {
                try
                {
                    if (gt.playerGrabTarget == null) gt.playerGrabTarget = new GrabTarget();
                    gt.playerGrabTarget.TargetGameObject = _rcCrownGo; gt.playerGrabTarget.GrabPoint = c;
                    gt.isRequested = true;
                }
                catch { }
            }
            // the hands (above the head, an arm out in front) within reach of it: it's theirs
            Vector3 hands = p + Vector3.up * 1.5f + dir * 0.35f;
            float reach = 99f;
            try
            {
                // The crown's collider is much wider than the crown (25 Oct: a bot "grabbed" it 4 m out to the side,
                // 0.05 s after leaving the ledge; on everyone else's screen it was still standing on the ledge). Measured
                // against a box no wider than the crown itself, so a bot has to really get its hands to it.
                Bounds cb = _rcCrownCol != null ? _rcCrownCol.bounds : new Bounds(c, Vector3.one * 1.5f);
                if (!_rcCrownSizeLogged) { _rcCrownSizeLogged = true; MelonLogger.Msg($"[race] crown collider '{(_rcCrownCol == null ? "none" : _rcCrownCol.name)}' is {cb.size.x:0.0} x {cb.size.y:0.0} x {cb.size.z:0.0} m: bots' hands must reach a {Math.Min(cb.size.x, CrownWidth):0.0} x {cb.size.y:0.0} x {Math.Min(cb.size.z, CrownWidth):0.0} m box"); }
                Vector3 ext = cb.extents;
                ext.x = Math.Min(ext.x, CrownWidth * 0.5f); ext.z = Math.Min(ext.z, CrownWidth * 0.5f);
                cb = new Bounds(cb.center, ext * 2f);
                reach = Mathf.Sqrt(cb.SqrDistance(hands));
            }
            catch { }
            s.CrownBest = Math.Min(s.CrownBest, reach);
            if (now >= s.CrownGrabAt && reach < 0.9f && !s.Finished)
            {
                s.Finished = true; s.FinishAt = now; _rcFinished++; _rcSkillFin[s.Skill]++;
                MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} GRABS THE CROWN {now - Round.GoTime:0.0} s in (jumped from {s.CrownFrom:0.0} m out, hands {reach:0.00} m from it)");
                try
                {
                    var net = ServerMode.NetObjects?.pGetNetObject(new MPGNetID(b.NetId));
                    if (net != null && _rcCrown != null) { try { _rcCrown.OnGrabbed(net); } catch { } _rcCrown.ObjectiveSatisfied(net); }
                    else Round.QualifyByNetId(b.NetId, "grabbed the crown");
                }
                catch (Exception e) { MelonLogger.Warning("[race] crown grab: " + e.Message); Round.QualifyByNetId(b.NetId, "grabbed the crown"); }
            }
            else if (s.CrownMissLog && now >= s.CrownUntil - 0.05f && _rcCrownLogs < 12)
            {
                s.CrownMissLog = false; _rcCrownLogs++;
                MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} jumped for the crown from {s.CrownFrom:0.0} m out and missed (hands got {s.CrownBest:0.00} m from it; it's {above:0.0} m above)");
            }
            if (grounded && now - (s.CrownUntil - 1.1f) > 0.3f) s.CrownUntil = 0f;     // landed (or fell): the go's over
            return true;
        }

        private const float CrownWidth = 1.6f;      // m: about the crown's own width
        private static bool _rcCrownSizeLogged;

        // Fall Mountain's boulders (rolled down by the cannons, spawned all round): moving obstacles to dodge like any other.
        // Fruit Chute's fruit the same way (fired down the chute by the cannons at the top). Their names aren't known yet
        // (the round had never run here), so on that level anything loose, not a bean, and fruit-sized counts, and the
        // names seen go in the log.
        private static float _rcBouldersAt;
        private static int _rcBeltDropLogs, _rcRampHopLogs;
        private static readonly HashSet<string> _rcFruitNames = new HashSet<string>();
        private static int _rcFruitSeen, _rcLogSeen, _rcLogJumpLogs, _rcEdgeDiag;
        private static RaceMap _rcChuteFor; private static Vector3 _rcChuteDir;
        // distance (in x/z) to the nearest bit of pink bumper, up to r (r if none that close)
        private static float RaceBumpDist(RaceMap m, float x, float z, float r)
        {
            if (m.BumpCell == null) return r;
            int ci = (int)MathF.Floor((x - m.X0) / m.Cell), cj = (int)MathF.Floor((z - m.Z0) / m.Cell), R = (int)MathF.Ceiling(r / m.Cell);
            float best = r * r;
            for (int dj = -R; dj <= R; dj++)
            {
                int j = cj + dj; if (j < 0 || j >= m.D) continue;
                for (int di = -R; di <= R; di++)
                {
                    int i = ci + di; if (i < 0 || i >= m.W || !m.BumpCell[j * m.W + i]) continue;
                    float dx = Math.Max(0f, Math.Abs(di) - 0.5f) * m.Cell, dz = Math.Max(0f, Math.Abs(dj) - 0.5f) * m.Cell, d2 = dx * dx + dz * dz;
                    if (d2 < best) best = d2;
                }
            }
            return MathF.Sqrt(best);
        }
        // The side bots' way from bumper to bumper (Fruit Chute). Shelter i on the bot's side: its box x0..x1 / z0..z1, its tip
        // the inner x. Phase 0: to the lee, 1.5 m below it and 1.5 m in from the tip towards the side; there, wait while fruit
        // is coming down the lane out past the tip (pros up to 2.5 s, others less). Phase 1: step out beside the tip. Phase 2:
        // up past its top end. Then the next one. False = no bumper left ahead on its side: the normal way.
        private static int _rcShLogs;
        private static bool RaceShelterAim(Bot b, RcState s, RaceMap m, int node, Vector3 p, float now, out Vector3 aim)
        {
            aim = Vector3.zero;
            var L = m.FcShelters;
            if (L == null || L.Count == 0 || node < 0 || m.BeltVx == null || (m.BeltVx[node] == 0f && m.BeltVz[node] == 0f)) { s.ShIdx = -1; return false; }
            int side = s.FcLane == 1 ? -1 : 1;
            // the current one done (past its top), or none yet: the nearest ahead on our side
            if (s.ShIdx >= 0 && (s.ShIdx >= L.Count || p.z > L[s.ShIdx].z1 + 0.5f)) s.ShIdx = -1;
            if (s.ShIdx < 0)
            {
                float bestZ = float.MaxValue;
                for (int i = 0; i < L.Count; i++)
                {
                    var sh = L[i];
                    if (sh.side != side || sh.z1 < p.z + 0.5f || sh.z0 > p.z + 30f) continue;
                    if (sh.z0 < bestZ) { bestZ = sh.z0; s.ShIdx = i; }
                }
                if (s.ShIdx < 0) return false;
                var nsh = L[s.ShIdx];
                float tipN = side > 0 ? nsh.x0 : nsh.x1;
                // already beside it: inside (between it and the side) = behind it, else straight on up past it
                s.ShPhase = p.z < nsh.z0 - 0.5f ? 0 : (side > 0 ? p.x > tipN : p.x < tipN) ? 1 : 2;
                s.ShHoldFrom = -1f;
            }
            var t = L[s.ShIdx];
            float tip = side > 0 ? t.x0 : t.x1;
            Vector3 lee = new Vector3(tip + side * 1.5f, p.y, t.z0 - 1.5f);
            Vector3 outSide = new Vector3(tip - side * 1.8f, p.y, t.z0 - 0.6f);
            Vector3 past = new Vector3(tip - side * 1.8f, p.y, t.z1 + 1.2f);
            if (s.ShPhase == 0)
            {
                Vector3 d = lee - p; d.y = 0f;
                if (d.magnitude < 1.3f || p.z > lee.z + 0.3f)
                {
                    // in its lee: fruit coming down the lane we'd step out into?
                    if (s.ShHoldFrom < 0f) s.ShHoldFrom = now;
                    float maxHold = s.Skill == Pro ? 2.5f : s.Skill == Amateur ? 1.5f : 0.6f;
                    bool fruitComing = false;
                    if (now - s.ShHoldFrom < maxHold)
                        foreach (var h in _rcHaz)
                        {
                            if (!h.Boulder || h.LogRoll || h.C == null || !h.Moved) continue;
                            float hx = h.Pos.x, hz = h.Pos.z;
                            if (hz < p.z - 1f || hz > p.z + 20f || h.Vel.z > -1f) continue;
                            float lane0 = Math.Min(tip, tip - side * 5f), lane1 = Math.Max(tip, tip - side * 5f);
                            if (hx + h.Ex < lane0 || hx - h.Ex > lane1) continue;
                            float tArr = (hz - p.z) / Math.Max(1f, -h.Vel.z);
                            if (tArr < 1.6f) { fruitComing = true; break; }
                        }
                    if (fruitComing)
                    {
                        aim = new Vector3(lee.x, p.y, lee.z - 0.4f);      // (keep tucked in: the belt carries us back, so keep stepping up)
                        if (!s.ShLogged && _rcShLogs++ < 8) { s.ShLogged = true; MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} waits behind the pink bumper at ({tip:0.0},{t.z0:0.0}) for the fruit coming down to pass"); }
                        return true;
                    }
                    s.ShPhase = 1;
                }
                else { aim = lee; return true; }
            }
            if (s.ShPhase == 1)
            {
                Vector3 d = outSide - p; d.y = 0f;
                if (d.magnitude < 1.0f || (side > 0 ? p.x < tip - 1.2f : p.x > tip + 1.2f)) s.ShPhase = 2;
                else { aim = outSide; return true; }
            }
            aim = past;
            return true;
        }

        // Fruit Chute's start platform: where its front edge is, and how wide (found once from the map)
        private static RaceMap _rcPlatFor; private static float _rcPlatEdgeZ, _rcPlatMinX, _rcPlatMaxX;
        private static bool RacePlatEdge(RaceMap m)
        {
            if (_rcPlatFor == m) return _rcPlatMaxX > _rcPlatMinX;
            _rcPlatFor = m; _rcPlatMinX = 0f; _rcPlatMaxX = -1f;
            if (m.BeltVx == null) { _rcPlatFor = null; return false; }
            float ez = float.NegativeInfinity, cx = m.X0 + m.W * m.Cell * 0.5f;
            for (int a = 0; a < m.H.Length; a++)
            {
                if (m.H[a] < 30f || m.BeltVx[a] != 0f || m.BeltVz[a] != 0f) continue;
                Vector3 q = RPos(m, a);
                if (q.z > -30f || Math.Abs(q.x - cx) > 15f) continue;
                if (q.z > ez) ez = q.z;
            }
            if (float.IsInfinity(ez)) return false;
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
            for (int a = 0; a < m.H.Length; a++)
            {
                if (m.H[a] < 30f || m.BeltVx[a] != 0f || m.BeltVz[a] != 0f) continue;
                Vector3 q = RPos(m, a);
                if (q.z < ez - 1.0f || q.z > ez + 0.1f) continue;
                lo = Math.Min(lo, q.x); hi = Math.Max(hi, q.x);
            }
            _rcPlatEdgeZ = ez; _rcPlatMinX = lo; _rcPlatMaxX = hi;
            MelonLogger.Msg($"[race] the start platform's front edge: z {ez:0.0}, x {lo:0.0}..{hi:0.0}: each bot jumps from its own spot along it");
            return hi > lo;
        }
        // straight down a chute whose belts run back (Fruit Chute): the opposite of the belts' average push; else the course line
        private static Vector3 RaceChuteDir(RaceMap m)
        {
            Vector3 ax = m.Axis; ax.y = 0f; ax.Normalize();
            if (m.BeltVx == null) return ax;
            if (_rcChuteFor == m) return _rcChuteDir;
            Vector3 sum = Vector3.zero;
            int n = Math.Min(m.BeltVx.Length, m.BeltVz.Length);
            for (int a = 0; a < n; a++)
            {
                float bx = m.BeltVx[a], bz = m.BeltVz[a];
                if (bx * ax.x + bz * ax.z < -1f) { sum.x -= bx; sum.z -= bz; }
            }
            if (sum.sqrMagnitude <= 1f) return ax;          // (no belts known yet: ask again later)
            _rcChuteDir = sum.normalized; _rcChuteFor = m;
            MelonLogger.Msg($"[race] straight down the chute (against the belts): ({_rcChuteDir.x:0.00},{_rcChuteDir.z:0.00}); the start-to-finish line is ({ax.x:0.00},{ax.z:0.00})");
            return _rcChuteDir;
        }
        private static void RaceBoulderScan(float now)
        {
            if (now < _rcBouldersAt) return;
            bool fruit = RaceFruitRound;
            _rcBouldersAt = now + (fruit ? 0.15f : 0.5f);          // (fruit come fast: catch them soon after they're fired)
            _rcHaz.RemoveAll(h => h.Boulder && (h.C == null || !h.C.gameObject.activeInHierarchy));
            try
            {
                foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
                {
                    if (rb == null || rb.isKinematic) continue;
                    string rn = rb.name ?? "";
                    bool isBoulder = rn.IndexOf("Boulder", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!isBoulder && !fruit) continue;
                    // Fruit Chute's wood log (PB_DodgeFall_Fruit_Log, 600 kg, rolls down across the chute): jumped, not dodged
                    bool isLog = fruit && rn.IndexOf("Fruit_Log", StringComparison.OrdinalIgnoreCase) >= 0;
                    foreach (var c in rb.GetComponentsInChildren<Collider>())
                    {
                        if (c == null || c.isTrigger) continue;
                        if (!isBoulder && !isLog)
                        {
                            if (Players.IsBean(c)) continue;
                            Vector3 sz = c.bounds.size;
                            if (Math.Max(sz.x, Math.Max(sz.y, sz.z)) > 5f) continue;        // (not a fruit: something big that moves)
                        }
                        bool known = false; foreach (var h in _rcHaz) if (h.C == c) { known = true; break; }
                        if (known) continue;
                        RaceAddHaz(c); _rcHaz[_rcHaz.Count - 1].Boulder = true;
                        if (isLog)
                        {
                            _rcHaz[_rcHaz.Count - 1].LogRoll = true;
                            if (_rcLogSeen++ < 3)
                            {
                                Vector3 cp = c.bounds.center, cs = c.bounds.size;
                                MelonLogger.Msg($"[race] log: '{rn}' ({c.GetIl2CppType().Name} {cs.x:0.0}x{cs.y:0.0}x{cs.z:0.0} m) first seen at ({cp.x:0.0},{cp.y:0.0},{cp.z:0.0}): bots jump it");
                            }
                        }
                        else if (fruit)
                        {
                            _rcFruitSeen++;
                            if (_rcFruitNames.Add(rn) && _rcFruitNames.Count <= 12)
                            {
                                Vector3 cp = c.bounds.center, cs = c.bounds.size;
                                MelonLogger.Msg($"[race] fruit: '{rn}' ({c.GetIl2CppType().Name} {cs.x:0.0}x{cs.y:0.0}x{cs.z:0.0} m) first seen at ({cp.x:0.0},{cp.y:0.0},{cp.z:0.0}), {_rcFruitSeen} fruit so far");
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static List<Bounds> RaceEndZonesNow()
        {
            var l = new List<Bounds>();
            try
            {
                foreach (var ez in UnityEngine.Object.FindObjectsOfType<COMMON_ObjectiveReachEndZone>())
                    if (StartPositions.InLevel(ez))
                        foreach (var c in ez.GetComponentsInChildren<Collider>(true)) l.Add(c.bounds);
            }
            catch { }
            return l;
        }

        private static bool RaceArea(out Bounds area, List<Bounds> finish)
        {
            area = default;
            // (before the round starts the server hasn't read this level's finish yet: read it here)
            var fin = Round.Running ? Round.FinishZones : RaceEndZonesNow();
            if (fin == null || fin.Count == 0) fin = RaceCrownZones();
            if (fin == null || fin.Count == 0) return false;
            var (smin, smax) = StartPositions.Bounds();
            var box = new Bounds((smin + smax) * 0.5f, smax - smin);
            foreach (var z in fin) { box.Encapsulate(z); finish.Add(z); }
            float pad = Tune("-fgrace_pad", RacePad.TryGetValue(Show.CurrentRound ?? "", out var pd) ? pd : 15f);
            box.SetMinMax(new Vector3(box.min.x - pad, box.min.y - 25f, box.min.z - pad), new Vector3(box.max.x + pad, box.max.y + 20f, box.max.z + pad));
            bool any = false; Bounds u = default;
            foreach (var c in Physics.OverlapBox(box.center, box.extents, Quaternion.identity, RaceMask(), QueryTriggerInteraction.Ignore))
            {
                if (c == null || RaceClass(c) != 0) continue;
                var cb = c.bounds;
                if (cb.size.x > 400f || cb.size.z > 600f) continue;          // sea / sky planes
                if (!any) { u = cb; any = true; } else u.Encapsulate(cb);
            }
            if (!any) return false;
            Vector3 lo = Vector3.Max(box.min, u.min), hi = Vector3.Min(box.max, u.max);
            area = new Bounds(); area.SetMinMax(lo, hi);
            return hi.x > lo.x && hi.z > lo.z;
        }

        // A slice of the map each physics step (more while the countdown's still running), then the way to the finish
        // is worked out on another thread (plain numbers, nothing of Unity's), so the server doesn't hitch.
        // ms of mapping a physics step before GO (0: 8, or -fgrace_build_ms). The offline game on a phone: more, the intro's
        // time is all it has (its bots come in at the countdown)
        public static float BuildMsBeforeGo;

        private static void RaceBuildStep()
        {
            if (Time.fixedTime == _rmStep) return;
            _rmStep = Time.fixedTime;
            float now = Time.realtimeSinceStartup;
            if (_rm != null && _rm.LoadId != StartPositions.LoadId && !_rm.FieldBusy) { _rm = null; RaceReset(); }   // (a map of the last level)
            if (_rm == null)
            {
                if (now < _rmNextTry) return;
                _rmNextTry = now + 1f;
                var m0 = new RaceMap { Cell = RaceCell, StartedAt = now, LoadId = StartPositions.LoadId, LevelLeaps = RaceLevelLeaps.Contains(Show.CurrentRound ?? ""), BigJumps = RaceBigJumps.Contains(Show.CurrentRound ?? ""),
                                     DeepDrops = RaceSpinRound, TubeWalls = RaceSpinRound,
                                     Tubes = RaceTubeRounds.Contains(Show.CurrentRound ?? "") };
                try
                {
                    if (!RaceArea(out var area, m0.Finish)) return;           // finish zones / level not loaded yet
                    if (RaceSawRound)
                    {
                        SeeSaw.Gather();
                        foreach (var pl in SeeSaw.Planks) m0.Saws.Add((pl.Cx, pl.Cz, pl.HalfLen, pl.HalfWid, pl.Top));
                        // (where each plank can be crossed, now while they're level and nobody's waiting: ~8000 rays, and
                        // worked out in the first frames after GO they were part of a half-second hitch there, 22 Nov.
                        // The course runs +z here)
                        var swx = System.Diagnostics.Stopwatch.StartNew();
                        foreach (var pl in SeeSaw.Planks) if (!pl.ExitsDone && pl.T != null) RaceSawExits(pl, 1f);
                        MelonLogger.Msg($"[race] See Saw: where to cross each plank worked out in {swx.ElapsedMilliseconds} ms");
                        MelonLogger.Msg($"[race] See Saw: {m0.Saws.Count} plank(s) on the map as floor, level");
                    }
                    m0.X0 = area.min.x; m0.Z0 = area.min.z; m0.Y0 = area.min.y - 1f; m0.Y1 = area.max.y + 3f;
                    m0.W = Mathf.CeilToInt(area.size.x / RaceCell); m0.D = Mathf.CeilToInt(area.size.z / RaceCell);
                    m0.First = new int[m0.W * m0.D]; m0.Count = new byte[m0.W * m0.D];
                    m0.SolidFirst = new int[m0.W * m0.D]; m0.SolidCount = new byte[m0.W * m0.D];
                    m0.TubeTop = new float[m0.W * m0.D]; Array.Fill(m0.TubeTop, float.NegativeInfinity);
                    m0.ConvTop = new float[m0.W * m0.D]; Array.Fill(m0.ConvTop, float.NegativeInfinity);
                    foreach (var c in Physics.OverlapBox(area.center, area.extents + Vector3.one, Quaternion.identity, RaceMask(), QueryTriggerInteraction.Ignore))
                    {
                        if (c == null) continue;
                        byte k = RaceClass(c);
                        // (an inflatable wall is thinner than a map spot: put its whole box on the map, or the rays
                        // between it miss it and the way jumps "a hole" straight over it)
                        if (m0.Tubes && RaceIsTube(c)) RaceTubeRaster(m0, c.bounds);
                        // invisible walls (Fall Mountain's "WallCollider_COL": thin upright panels the rays down from above go
                        // straight past, so the map had a way through them; the bots piled into one by the top conveyor)
                        if (k == 0 && (c.gameObject.name ?? "").IndexOf("WallCollider", StringComparison.OrdinalIgnoreCase) >= 0) _rcWalls.Add(c);
                        // (the diamond blocks on Fall Mountain's boulder slope: "collisionMesh_prism01".. "11", the ones out in the
                        // open, not the half ones against the side walls)
                        if (k == 0 && _rcCrownGo != null && (c.gameObject.name ?? "").IndexOf("prism", StringComparison.OrdinalIgnoreCase) >= 0)
                        { var sb = c.bounds; m0.Shelters.Add((sb.min.x, sb.max.x, sb.min.z, sb.max.z, sb.min.y, sb.max.y)); }   // (as plain numbers: used on the worker thread)
                        if (k == 2) RaceAddHaz(c);
                        else if (k == 0) { bool bump = false; try { bump = c.GetComponentInParent<COMMON_Bumper>() != null; } catch { } if (bump) { m0.Bumpers.Add(c.bounds); if (m0.DeepDrops) _rcBumpCols.Add(c); } }
                    }
                    if (m0.DeepDrops) RaceBumpRaster(m0);
                    {
                        var (smin, smax) = StartPositions.Bounds();
                        Vector3 s0 = (smin + smax) * 0.5f, fc = Vector3.zero; foreach (var z in m0.Finish) fc += z.center; fc /= Math.Max(1, m0.Finish.Count);
                        Vector3 ax = fc - s0; ax.y = 0f; m0.Axis = ax.sqrMagnitude > 1f ? ax.normalized : Vector3.forward; m0.Right = Vector3.Cross(Vector3.up, m0.Axis);
                    }
                    if (RaceFruitRound)
                        try
                        {
                            int nb = 0;
                            foreach (var bp in UnityEngine.Object.FindObjectsOfType<COMMON_Bumper>())
                            {
                                if (bp == null || !StartPositions.InLevel(bp)) continue;
                                foreach (var c in bp.GetComponentsInChildren<Collider>(true))
                                {
                                    if (c == null || c.isTrigger) continue;
                                    var bb = c.bounds; bool have = false;
                                    foreach (var o in m0.Bumpers) if (o.center == bb.center && o.size == bb.size) { have = true; break; }
                                    bool huge = Math.Max(bb.size.x, bb.size.z) > 12f;
                                    if (huge) m0.Bumpers.RemoveAll(o => o.center == bb.center && o.size == bb.size);
                                    if (huge)
                                    {
                                        // the pink bumpers are bits of this one mesh: look straight down on every spot of the chute, and
                                        // where this mesh is the first thing a ray meets, that's bumper (or the side strip it sits on)
                                        if (m0.BumpCell == null) m0.BumpCell = new bool[m0.W * m0.D];
                                        int pbHits = 0, pbInner = 0; float pbCx = m0.X0 + m0.W * m0.Cell * 0.5f;
                                        var pbSamples = new System.Text.StringBuilder(); int pbLast = int.MinValue, pbShown = 0;
                                        for (int pj = 0; pj < m0.D; pj++)
                                            for (int pi = 0; pi < m0.W; pi++)
                                            {
                                                float px0 = m0.X0 + (pi + 0.5f) * m0.Cell, pz0 = m0.Z0 + (pj + 0.5f) * m0.Cell;
                                                if (px0 < bb.min.x || px0 > bb.max.x || pz0 < bb.min.z || pz0 > bb.max.z) continue;
                                                if (!Physics.Raycast(new Vector3(px0, m0.Y1 + 5f, pz0), Vector3.down, out var pbRh, m0.Y1 - m0.Y0 + 10f, RaceMask(), QueryTriggerInteraction.Ignore)) continue;
                                                if (pbRh.collider != c) continue;
                                                m0.BumpCell[pj * m0.W + pi] = true; pbHits++;
                                                if (Math.Abs(px0 - pbCx) < 18f)
                                                {
                                                    pbInner++;
                                                    int pbBand = (int)MathF.Floor(pz0 / 6f);
                                                    if (pbBand != pbLast && pbShown < 10) { pbLast = pbBand; pbShown++; pbSamples.Append($" ({px0:0.0},{pbRh.point.y:0.0},{pz0:0.0})"); }
                                                }
                                            }
                                        MelonLogger.Msg($"[race] pink bumpers (bits of '{c.gameObject.name}' seen from above): {pbHits} spot(s), {pbInner} more than 4 m in from the sides, e.g.{pbSamples}");
                                        // each pink bumper sticking out into the chute on its own: the bumper bits more than 3 m in from
                                        // the sides, joined up (the strip along the side joins them all, so it's left out)
                                        m0.FcShelters = new List<(float, float, float, float, int)>();
                                        var pbSeen = new bool[m0.W * m0.D]; var pbQ = new Queue<int>(); var pbLog = new System.Text.StringBuilder();
                                        for (int pc = 0; pc < m0.W * m0.D; pc++)
                                        {
                                            if (!m0.BumpCell[pc] || pbSeen[pc] || Math.Abs(m0.X0 + (pc % m0.W + 0.5f) * m0.Cell - pbCx) > 18.5f) continue;
                                            float sx0 = float.MaxValue, sx1 = float.MinValue, sz0 = float.MaxValue, sz1 = float.MinValue; int cnt = 0;
                                            pbSeen[pc] = true; pbQ.Enqueue(pc);
                                            while (pbQ.Count > 0)
                                            {
                                                int qc = pbQ.Dequeue(); cnt++;
                                                float qxx = m0.X0 + (qc % m0.W + 0.5f) * m0.Cell, qzz = m0.Z0 + (qc / m0.W + 0.5f) * m0.Cell;
                                                sx0 = Math.Min(sx0, qxx); sx1 = Math.Max(sx1, qxx); sz0 = Math.Min(sz0, qzz); sz1 = Math.Max(sz1, qzz);
                                                for (int nd8 = 0; nd8 < 4; nd8++)
                                                {
                                                    int ni = qc % m0.W + (nd8 == 0 ? 1 : nd8 == 1 ? -1 : 0), nj = qc / m0.W + (nd8 == 2 ? 1 : nd8 == 3 ? -1 : 0);
                                                    if (ni < 0 || nj < 0 || ni >= m0.W || nj >= m0.D) continue;
                                                    int nc = nj * m0.W + ni;
                                                    if (pbSeen[nc] || !m0.BumpCell[nc] || Math.Abs(m0.X0 + (ni + 0.5f) * m0.Cell - pbCx) > 18.5f) continue;
                                                    pbSeen[nc] = true; pbQ.Enqueue(nc);
                                                }
                                            }
                                            if (cnt < 6) continue;
                                            int sd = (sx0 + sx1) * 0.5f < pbCx ? -1 : 1;
                                            m0.FcShelters.Add((sx0 - 0.25f, sx1 + 0.25f, sz0 - 0.25f, sz1 + 0.25f, sd));
                                            if (m0.FcShelters.Count <= 16) pbLog.Append($" {(sd < 0 ? "L" : "R")}[x {sx0:0}..{sx1:0}, z {sz0:0}..{sz1:0}]");
                                        }
                                        MelonLogger.Msg($"[race] {m0.FcShelters.Count} pink bumper(s) sticking out into the chute (the side bots shelter behind them from the fruit):{pbLog}");
                                    }
                                    else if (!have) m0.Bumpers.Add(bb);
                                    if (nb++ < 12) MelonLogger.Msg($"[race] bumper '{bp.name}/{c.gameObject.name}' at ({bb.center.x:0.0},{bb.center.y:0.0},{bb.center.z:0.0}) size {bb.size.x:0.0}x{bb.size.y:0.0}x{bb.size.z:0.0}" +
                                                                   (huge ? " (the whole chute's sides as one: its box covers everything, so it's left off the map)" : have ? "" : " (added: the map had missed it)"));
                                }
                            }
                        }
                        catch (Exception e) { MelonLogger.Warning("[race] fruit chute bumpers: " + e.Message); }
                    _rm = m0;
                    MelonLogger.Msg($"[race] mapping the course: {area.min} .. {area.max}, {m0.W}x{m0.D} spots of {RaceCell} m, " +
                                    $"{_rcHaz.Count} moving obstacle collider(s), {m0.Bumpers.Count} bumper(s), {m0.Finish.Count} finish zone(s)" +
                                    (m0.Shelters.Count > 0 ? $", {m0.Shelters.Count} diamond block(s) to keep behind" : ""));
                }
                catch (Exception e) { MelonLogger.Warning("[race] couldn't start the map: " + e.Message); }
                return;
            }
            var m = _rm;
            if (m.Ready || m.Failed || m.FieldBusy) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double budget = !Round.Running || now < Round.GoTime ? (BuildMsBeforeGo > 0f ? BuildMsBeforeGo : Tune("-fgrace_build_ms", 8f)) : 3.0;
            try
            {
                while (m.NextCell < m.W * m.D)
                {
                    RaceScanCell(m, m.NextCell++);
                    if (sw.Elapsed.TotalMilliseconds > budget) { m.ScanMs += (float)sw.Elapsed.TotalMilliseconds; return; }
                }
                m.ScanMs += (float)sw.Elapsed.TotalMilliseconds;
                RaceFinishScan(m);
            }
            catch (Exception e) { m.Failed = true; MelonLogger.Warning("[race] mapping the course failed: " + e); }
        }

        // Room to stand: nothing solid straight above, from knee height to above the head. A thin line, not a bean-wide
        // capsule: a fat one also caught the face of any step or kerb next to the spot, so the spot right before every
        // step up vanished from the map and the step was never joined up (that cut Hit Parade in two at the end of the
        // bridge, where a 45 cm lip leads onto the crash pad). Staying off walls is the edge cost's job.
        private static bool RaceHeadroom(Vector3 at) => RaceHeadroomBy(at) == null;
        private static Collider RaceHeadroomBy(Vector3 at)
        {
            foreach (var c in Physics.OverlapCapsule(at + Vector3.up * 0.45f, at + Vector3.up * 1.6f, 0.05f, RaceMask(), QueryTriggerInteraction.Ignore))
                if (c != null && RaceClass(c) == 0) return c;
            return null;
        }

        // The way from the start, as the map sees it: where it climbs and where it jumps a hole (and what's under the
        // first hole, in case the map missed a floor there).
        private static void RaceRouteLog(RaceMap m, int a, NavField f = null, string what = "the way from the start")
        {
            f = f ?? m.Field;
            var sb = new System.Text.StringBuilder("[race] " + what + ":");
            int climbs = 0, leaps = 0, drops = 0; bool dumped = false; float len = 0f;
            for (int k = 0; k < 4000 && a >= 0 && f.Next[a] >= 0; k++)
            {
                int nx = f.Next[a]; Vector3 q0 = RPos(m, a), q1 = RPos(m, nx);
                len += HorizDist(q0, q1);
                byte kind = f.Kind[a];
                if (kind == 2) { climbs++; if (climbs <= 12) sb.Append($"\n    {len,5:0} m: step up {q1.y - q0.y:0.00} m at ({q0.x:0.0},{q0.y:0.0},{q0.z:0.0})"); }
                else if (kind == 3)
                {
                    leaps++;
                    if (leaps <= 12) sb.Append($"\n    {len,5:0} m: jump a {HorizDist(q0, q1):0.0} m hole ({q1.y - q0.y:+0.00;-0.00} m) from ({q0.x:0.0},{q0.y:0.0},{q0.z:0.0}) to ({q1.x:0.0},{q1.y:0.0},{q1.z:0.0})");
                    if (!dumped)
                    {
                        dumped = true;
                        Vector3 mid = (q0 + q1) * 0.5f;
                        sb.Append($"\n      under the middle of it ({mid.x:0.0},{mid.z:0.0}):");
                        foreach (var h in Physics.RaycastAll(new Vector3(mid.x, q0.y + 6f, mid.z), Vector3.down, 20f, -1, QueryTriggerInteraction.Collide))
                        {
                            if (h.collider == null) continue;
                            var blk = RaceHeadroomBy(h.point);
                            sb.Append($" '{h.collider.name}' L{h.collider.gameObject.layer} k{RaceClass(h.collider)}{(h.collider.isTrigger ? " trigger" : "")} y{h.point.y:0.00} n{h.normal.y:0.0}" +
                                      (blk != null ? $" roof:'{blk.name}'" : ""));
                        }
                    }
                }
                else if (kind == 4) { climbs++; if (climbs <= 12) sb.Append($"\n    {len,5:0} m: hop an inflatable wall {RaceTubeBetween(m, q0, q1) - q0.y:0.00} m high from ({q0.x:0.0},{q0.y:0.0},{q0.z:0.0}) to ({q1.x:0.0},{q1.y:0.0},{q1.z:0.0})"); }
                else if (kind == 1 && q0.y - q1.y > 1.2f) { drops++; if (drops <= 6) sb.Append($"\n    {len,5:0} m: drop {q0.y - q1.y:0.0} m at ({q0.x:0.0},{q0.y:0.0},{q0.z:0.0})"); }
                a = nx;
            }
            sb.Insert(0, "");
            MelonLogger.Msg($"[race] {what}: {len:0} m, {climbs} step(s) up, {leaps} hole(s) to jump, {drops} big drop(s)" + sb.ToString().Substring(("[race] " + what + ":").Length));
        }

        // The start has no way to the finish: find where along the course the way stops, and say what's there.
        private static void RaceBreakDiag(RaceMap m, Vector3 s0, Vector3 ax, float len)
        {
            int n = Mathf.CeilToInt(len) + 20;
            var ok = new int[n]; var tot = new int[n];
            for (int a = 0; a < m.H.Length; a++)
            {
                int k = Mathf.FloorToInt(Vector3.Dot(RPos(m, a) - s0, ax)) + 10;
                if (k < 0 || k >= n) continue;
                tot[k]++; if (!float.IsInfinity(m.Field.Dist[a])) ok[k]++;
            }
            int cut = -1;
            for (int k = n - 1; k >= 0; k--) if (tot[k] > 0 && ok[k] == 0) { cut = k; break; }
            if (cut < 0 || cut + 1 >= n) return;
            // the reachable spot just past the break nearest the middle of the course
            int best = -1; float bd = float.MaxValue;
            Vector3 right = Vector3.Cross(Vector3.up, ax);
            for (int a = 0; a < m.H.Length; a++)
            {
                if (float.IsInfinity(m.Field.Dist[a])) continue;
                Vector3 q = RPos(m, a);
                int k = Mathf.FloorToInt(Vector3.Dot(q - s0, ax)) + 10;
                if (k != cut + 1) continue;
                float off = Math.Abs(Vector3.Dot(q - s0, right));
                if (off < bd) { bd = off; best = a; }
            }
            if (best < 0) return;
            Vector3 b0 = RPos(m, best);
            var sb = new System.Text.StringBuilder($"[race] no way from the start: it stops about {cut - 10} m along the course; " +
                $"the first spot with a way after it is ({b0.x:0.0},{b0.y:0.0},{b0.z:0.0}). Straight down through the course there, going back:");
            for (float d = 0.5f; d >= -3.01f; d -= 0.5f)
            {
                Vector3 q = b0 + ax * d;
                sb.Append($"\n    ({q.x:0.0},{q.z:0.0}) spots:");
                int i = Mathf.FloorToInt((q.x - m.X0) / m.Cell), j = Mathf.FloorToInt((q.z - m.Z0) / m.Cell);
                if (i >= 0 && j >= 0 && i < m.W && j < m.D)
                {
                    int c = j * m.W + i;
                    for (int k = 0; k < m.Count[c]; k++) { int a = m.First[c] + k; sb.Append($" {m.H[a]:0.00}{(float.IsInfinity(m.Field.Dist[a]) ? "" : "*")}"); }
                }
                sb.Append(" | hits:");
                foreach (var h in Physics.RaycastAll(new Vector3(q.x, b0.y + 6f, q.z), Vector3.down, 14f, RaceMask(), QueryTriggerInteraction.Ignore))
                {
                    if (h.collider == null) continue;
                    var blk = RaceHeadroomBy(h.point);
                    sb.Append($" '{h.collider.name}' L{h.collider.gameObject.layer} k{RaceClass(h.collider)} y{h.point.y:0.00} n{h.normal.y:0.0}" +
                              (blk != null ? $" roof:'{blk.name}'" : ""));
                }
            }
            MelonLogger.Msg(sb.ToString());
        }

        // Where the part of the course with a way to the finish begins (the furthest back it reaches, with a way all along
        // from there on): the spot there, the column of the course straight back from it, and every jump onto it from
        // behind with why the map doesn't allow it.
        private static void RaceFrontDiag(RaceMap m, Vector3 s0, Vector3 ax, float len)
        {
            int n = Mathf.CeilToInt(len) + 20;
            var ok = new int[n];
            for (int a = 0; a < m.H.Length; a++)
            {
                if (float.IsInfinity(m.Field.Dist[a])) continue;
                int k = Mathf.FloorToInt(Vector3.Dot(RPos(m, a) - s0, ax)) + 10;
                if (k >= 0 && k < n) ok[k]++;
            }
            // (every spot with a way is joined up to the finish, so the one furthest back is where it begins)
            int front = -1;
            for (int k = 0; k < n; k++) if (ok[k] > 0) { front = k; break; }
            if (front < 0) return;
            int best = -1; float bd = float.MaxValue;
            Vector3 right = Vector3.Cross(Vector3.up, ax);
            for (int a = 0; a < m.H.Length; a++)
            {
                if (float.IsInfinity(m.Field.Dist[a])) continue;
                Vector3 q = RPos(m, a);
                if (Mathf.FloorToInt(Vector3.Dot(q - s0, ax)) + 10 != front) continue;
                float off = Math.Abs(Vector3.Dot(q - s0, right));
                if (off < bd) { bd = off; best = a; }
            }
            if (best < 0) return;
            Vector3 b0 = RPos(m, best);
            var sb = new System.Text.StringBuilder($"[race] the part with a way to the finish starts {front - 10} m along the course, at ({b0.x:0.0},{b0.y:0.0},{b0.z:0.0}) " +
                                                   $"(ny {m.Ny[best]:0.00}). The course straight back from there (spots: height/flatness, * = has a way):");
            for (float d = 1f; d >= -7.01f; d -= 0.5f)
            {
                Vector3 q = b0 + ax * d;
                sb.Append($"\n    ({q.x:0.0},{q.z:0.0}) spots:");
                int i = Mathf.FloorToInt((q.x - m.X0) / m.Cell), j = Mathf.FloorToInt((q.z - m.Z0) / m.Cell);
                if (i >= 0 && j >= 0 && i < m.W && j < m.D)
                {
                    int c = j * m.W + i;
                    for (int k = 0; k < m.Count[c]; k++) { int a = m.First[c] + k; sb.Append($" {m.H[a]:0.00}/{m.Ny[a]:0.00}{(float.IsInfinity(m.Field.Dist[a]) ? "" : "*")}"); }
                    if (m.SolidY != null) { sb.Append(" solids:"); for (int k = 0; k < m.SolidCount[c]; k++) sb.Append($" {m.SolidY[m.SolidFirst[c] + k]:0.00}"); }
                }
                sb.Append(" | hits:");
                foreach (var h in Physics.RaycastAll(new Vector3(q.x, b0.y + 6f, q.z), Vector3.down, 14f, RaceMask(), QueryTriggerInteraction.Ignore))
                    if (h.collider != null) sb.Append($" '{h.collider.name}' k{RaceClass(h.collider)} y{h.point.y:0.00} n{h.normal.y:0.0}");
            }
            MelonLogger.Msg(sb.ToString());
            // the jumps onto spots along the front, from spots behind with no way
            var sb2 = new System.Text.StringBuilder("[race] jumps onto the front from behind, and why each isn't on the map:");
            int shown = 0;
            int bi = m.CellOf[best] % m.W, bj = m.CellOf[best] / m.W;
            foreach (var (gdi, gdj, glen, pts) in RaceGapOffsets)
            {
                if (shown >= 14) break;
                int ai = bi - gdi, aj = bj - gdj;
                if (ai < 0 || aj < 0 || ai >= m.W || aj >= m.D) continue;
                // (only ones coming from behind)
                if (gdi * ax.x + gdj * ax.z < 0.5f * glen) continue;
                int ca = aj * m.W + ai;
                for (int k = 0; k < m.Count[ca]; k++)
                {
                    int a = m.First[ca] + k;
                    if (!float.IsInfinity(m.Field.Dist[a])) continue;
                    if (Math.Abs(m.H[a] - m.H[best]) > 2f) continue;
                    Vector3 qa = RPos(m, a);
                    sb2.Append($"\n    from ({qa.x:0.0},{qa.y:0.0},{qa.z:0.0}) {glen * m.Cell:0.0} m: {RaceGapWhy(m, a, best, gdi, gdj, glen, pts)}");
                    shown++;
                }
            }
            if (shown == 0) sb2.Append(" none: no spot at about that height within 8 m behind it");
            MelonLogger.Msg(sb2.ToString());

        }

        // the same tests the map makes for a jump from a onto b (RaceDijkstra), saying which one fails
        private static string RaceGapWhy(RaceMap m, int a, int b, int gdi, int gdj, float glen, int[] pts)
        {
            float ha = m.H[a], hb = m.H[b], dh = hb - ha;
            int ai = m.CellOf[a] % m.W, aj = m.CellOf[a] / m.W;
            if (m.Ny[b] < 0.8f) return $"lands on a slope (ny {m.Ny[b]:0.00})";
            if (dh > RaceGapUpMax(m, glen) || dh < -3f) return $"too far up/down ({dh:+0.00;-0.00} m)";
            if (glen > 6.01f && glen <= 8.01f && dh > (m.LevelLeaps ? 0.5f : -0.4f)) return $"3-4 m and not going down enough ({dh:+0.00;-0.00} m)";
            if (glen > 8.01f && dh > (m.BigJumps && glen <= 13.1f ? 0.3f : -0.2f)) return $"over 4 m and not going down enough ({dh:+0.00;-0.00} m)";
            if (glen > 8.01f && m.Ny[a] < 0.85f) return $"takes off from a slope (ny {m.Ny[a]:0.00})";
            float low = Math.Min(ha, hb) - 0.3f;
            for (int t = 0; t < pts.Length; t += 2)
            {
                float near = (pts[t] * pts[t] + pts[t + 1] * pts[t + 1]) * m.Cell * m.Cell;
                if (!RaceHole(m, ai + pts[t], aj + pts[t + 1], near <= 1f ? ha - 0.15f : low))
                {
                    int c = (aj + pts[t + 1]) * m.W + ai + pts[t]; var hs = new List<string>();
                    for (int k = 0; k < m.Count[c]; k++) hs.Add($"{m.H[m.First[c] + k]:0.00}");
                    return $"not over a hole: floor in between at ({m.X0 + (ai + pts[t] + 0.5f) * m.Cell:0.0},{m.Z0 + (aj + pts[t + 1] + 0.5f) * m.Cell:0.0}) y {string.Join("/", hs)}";
                }
            }
            if (m.NearTube[b] && !m.NearTube[a]) return "by an inflatable wall";
            if (dh > -0.1f && RaceSideOn(m, a, b, gdi, gdj)) return "onto a ramp's side";
            if (m.WallMask != null && RaceWallBlocks(m, a, b, Math.Sign(gdi), Math.Sign(gdj))) return "an invisible wall";
            if (m.OnConv[b] && !m.OnConv[a]) return "onto a conveyor";
            if (RaceOverConveyor(m, ai, aj, pts, Math.Min(ha, hb) - 0.3f)) return "over a conveyor";
            float top = Math.Max(ha, hb);
            if (!float.IsNegativeInfinity(RaceTubeOver(m, ai, aj, pts, top))) return "over an inflatable wall";
            if (!RaceArcClear(m, ai, aj, pts, top)) return "something solid over the jump";
            return "ALLOWED (so it's not this)";
        }

        private static readonly List<(float y, float ny, bool conv)> _rcTmp = new List<(float, float, bool)>();
        private static void RaceScanCell(RaceMap m, int c)
        {
            int i = c % m.W, j = c / m.W;
            float x = m.X0 + (i + 0.5f) * m.Cell, z = m.Z0 + (j + 0.5f) * m.Cell;
            _rcTmp.Clear(); _rcSolidTmp.Clear(); _rcConvTmp.Clear();
            foreach (var h in Physics.RaycastAll(new Vector3(x, m.Y1, z), Vector3.down, m.Y1 - m.Y0, RaceMask(), QueryTriggerInteraction.Ignore))
            {
                var col = h.collider;
                if (col != null && RaceClass(col) == 0 && _rcSolidTmp.Count < 8) _rcSolidTmp.Add(h.point.y);
                if (col != null && (m.Tubes || m.TubeWalls) && RaceIsTube(col))
                {
                    // (Dizzy Heights' wall mesh also has parts high overhead: keep the lowest, the wall on the floor)
                    if (m.TubeWalls && !m.Tubes) { if (float.IsNegativeInfinity(m.TubeTop[c]) || h.point.y < m.TubeTop[c]) m.TubeTop[c] = h.point.y; }
                    else if (h.point.y > m.TubeTop[c]) m.TubeTop[c] = h.point.y;
                    if (h.point.y < m.FirstTube) m.FirstTube = h.point.y;
                }
                // (a conveyor belt that isn't on the map as floor: Slime Climb's belt edge along the side of the ramp up to it)
                if (col != null && m.Tubes && RaceIsConveyor(col))
                {
                    if (h.point.y > m.ConvTop[c]) m.ConvTop[c] = h.point.y;
                    if (_rcConvTmp.Count < 4) _rcConvTmp.Add(h.point.y);
                    // its long way (the way the belt runs): the longer side of its box
                    var cb = col.bounds; float sx = cb.size.x, sz = cb.size.z;
                    if (Math.Max(sx, sz) > m.ConvSize) { m.ConvSize = Math.Max(sx, sz); m.ConvAx = sx >= sz ? 1f : 0f; m.ConvAz = sx >= sz ? 0f : 1f; }
                }
                if (col == null || h.normal.y < 0.6f || RaceClass(col) != 0 || ((m.Tubes || m.TubeWalls) && RaceIsTube(col))) continue;
                // (a round log: only its crest is somewhere to run; on its rounded sides a bean slides off, and the bots ran
                // down Slime Climb's middle log off to one side and dropped back onto the conveyor)
                if (m.Tubes && h.normal.y < 0.93f && col.TryCast<CapsuleCollider>() != null) continue;
                float y = h.point.y;
                bool dup = false;
                for (int k = 0; k < _rcTmp.Count; k++)
                {
                    if (Math.Abs(_rcTmp[k].y - y) >= 0.25f) continue;
                    dup = true;
                    // (Dizzy Heights' first part: its 16 turntables sit 0.1 m proud of the floor plate they're set in. The hits
                    // come back in no order, and with the plate first the turntable went as the duplicate: the map had none of
                    // them (radius 0 on all 16), so no steering against them, and bots ran on the spot at a rim for 10 s)
                    if (RaceSpinRound && y > _rcTmp[k].y && _rcSpins.Count > 0)
                    {
                        byte si = RaceSpinIndex(col);
                        if (si > 0)
                        {
                            float oy = _rcTmp[k].y;
                            _rcTmp[k] = (y, h.normal.y, false);
                            for (int q = 0; q < _rcTmpSpin.Count; q++) if (_rcTmpSpin[q].y == oy) { _rcTmpSpin[q] = (y, si); break; }
                        }
                    }
                    break;
                }
                if (dup) continue;
                var at = new Vector3(x, y, z);
                if (!RaceHeadroom(at)) continue;
                if (Round.IsDeadly(at + Vector3.up * 0.3f)) { m.Deadly++; continue; }
                _rcTmp.Add((y, h.normal.y, false));
                if (_rcSpins.Count > 0) _rcTmpSpin.Add((y, RaceSpinIndex(col)));
            }
            // On a conveyor: the belt itself (on a moving body, so not floor on the map), or the floor right under it
            // (Slime Climb's: the ramp the belt lies on is the "floor" the map has there)
            if (_rcConvTmp.Count > 0)
                for (int k = 0; k < _rcTmp.Count; k++)
                {
                    var e = _rcTmp[k];
                    foreach (float cy in _rcConvTmp) if (cy > e.y - 0.4f && cy < e.y + 0.8f) { _rcTmp[k] = (e.y, e.ny, true); break; }
                }
            _rcTmp.Sort((u, v) => u.y.CompareTo(v.y));
            int cnt = Math.Min(_rcTmp.Count, 6);
            m.First[c] = m.Build.Count; m.Count[c] = (byte)cnt;
            for (int k = _rcTmp.Count - cnt; k < _rcTmp.Count; k++)
            {
                m.Build.Add(_rcTmp[k].y); m.BuildNy.Add(_rcTmp[k].ny); m.BuildConv.Add(_rcTmp[k].conv); m.BuildWall.Add(RaceWallBits(x, _rcTmp[k].y, z));
                byte sp = 0; foreach (var (sy, si) in _rcTmpSpin) if (sy == _rcTmp[k].y) { sp = si; break; }
                m.BuildSpin.Add(sp);
                if (sp > 0) RaceSpinSeen(sp, x, z);
            }
            _rcTmpSpin.Clear();
            m.SolidFirst[c] = m.BuildSolid.Count; m.SolidCount[c] = (byte)_rcSolidTmp.Count;
            m.BuildSolid.AddRange(_rcSolidTmp);
        }
        private static readonly List<float> _rcSolidTmp = new List<float>(), _rcConvTmp = new List<float>();
        private static readonly List<(float y, byte spin)> _rcTmpSpin = new List<(float, byte)>();

        // (Rounds with tubes, i.e. Slime Climb.) Its inflatable walls (round tubes lying across the inside of each corner): there to be
        // gone round, not stood on. The map had their round tops as somewhere to step up onto, and the way climbed over
        // one at the top of the conveyor ramp, where the bots piled up. Still solid, so no jumping through them either.
        private static readonly Dictionary<int, bool> _rcTube = new Dictionary<int, bool>();
        private static bool RaceIsTube(Collider c)
        {
            int id = c.GetInstanceID();
            if (_rcTube.TryGetValue(id, out bool t)) return t;
            t = false;
            try
            {
                string n = c.gameObject.name ?? "";
                var par = c.transform.parent;
                string pn = par != null ? par.name ?? "" : "";
                t = n.IndexOf("inflated", StringComparison.OrdinalIgnoreCase) >= 0 || pn.IndexOf("inflated", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { }
            _rcTube[id] = t;
            return t;
        }

        // Nothing sticking up between a jump's take-off and landing that it would hit: anything solid in the cells it
        // crosses from a quarter metre above the higher end to 1.5 m above it (higher up is an overhang, out of the way).
        // (Slime Climb: the way "jumped" from the end of the third ramp over the conveyor's raised side, which the map had
        // as a hole, and everyone piled up against it instead of going round to the conveyor's end.)
        private static readonly Dictionary<int, bool> _rcConv = new Dictionary<int, bool>();
        private static bool RaceIsConveyor(Collider c)
        {
            int id = c.GetInstanceID();
            if (_rcConv.TryGetValue(id, out bool t)) return t;
            t = false;
            try
            {
                for (var tr = c.transform; tr != null && !t; tr = tr.parent)
                    t = (tr.name ?? "").IndexOf("conveyor", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { }
            _rcConv[id] = t;
            return t;
        }

        // a jump's straight line over a conveyor belt (not floor on the map) at or above the lower side
        private static bool RaceOverConveyor(RaceMap m, int ai, int aj, int[] pts, float low)
        {
            if (m.ConvTop == null) return false;
            for (int t = 0; t < pts.Length; t += 2)
            {
                int i = ai + pts[t], j = aj + pts[t + 1];
                if (i < 0 || j < 0 || i >= m.W || j >= m.D) continue;
                float y = m.ConvTop[j * m.W + i];
                if (y > low && y < low + 6f) return true;
            }
            return false;
        }

        private static void RaceTubeRaster(RaceMap m, Bounds b)
        {
            int i0 = Mathf.FloorToInt((b.min.x - 0.25f - m.X0) / m.Cell), i1 = Mathf.FloorToInt((b.max.x + 0.25f - m.X0) / m.Cell);
            int j0 = Mathf.FloorToInt((b.min.z - 0.25f - m.Z0) / m.Cell), j1 = Mathf.FloorToInt((b.max.z + 0.25f - m.Z0) / m.Cell);
            for (int j = Math.Max(0, j0); j <= Math.Min(m.D - 1, j1); j++)
                for (int i = Math.Max(0, i0); i <= Math.Min(m.W - 1, i1); i++)
                {
                    float cx = m.X0 + (i + 0.5f) * m.Cell, cz = m.Z0 + (j + 0.5f) * m.Cell;
                    if (cx < b.min.x - 0.25f || cx > b.max.x + 0.25f || cz < b.min.z - 0.25f || cz > b.max.z + 0.25f) continue;
                    int c = j * m.W + i;
                    if (b.max.y > m.TubeTop[c]) m.TubeTop[c] = b.max.y;
                }
            if (b.max.y < m.FirstTube) m.FirstTube = b.max.y;
        }

        private static readonly List<Collider> _rcWalls = new List<Collider>();
        private static readonly Vector3[] _rcWallDirs = { Vector3.right, Vector3.left, Vector3.forward, Vector3.back,
            new Vector3(0.7071f, 0f, 0.7071f), new Vector3(-0.7071f, 0f, 0.7071f), new Vector3(0.7071f, 0f, -0.7071f), new Vector3(-0.7071f, 0f, -0.7071f) };
        private static byte RaceWallBits(float x, float y, float z)
        {
            if (_rcWalls.Count == 0) return 0;
            byte bits = 0;
            foreach (var w in _rcWalls)
            {
                if (w == null) continue;
                var wb = w.bounds;
                if (x < wb.min.x - 1f || x > wb.max.x + 1f || z < wb.min.z - 1f || z > wb.max.z + 1f || y < wb.min.y - 2f || y > wb.max.y + 1f) continue;
                // (out to the next spot and a bit: 0.75 m straight, 0.9 m diagonally, so a fence at a slant between two
                // spots shows up too: Fall Mountain's purple platforms by the top conveyor are walled off at a slant)
                for (int d = 0; d < 8; d++)
                {
                    if ((bits & (1 << d)) != 0) continue;
                    for (int hgt = 0; hgt < 2; hgt++)
                    {
                        var ray = new Ray(new Vector3(x, y + (hgt == 0 ? 0.5f : 1.3f), z), _rcWallDirs[d]);
                        try { if (w.Raycast(ray, out _, d < 4 ? 0.75f : 0.9f)) { bits |= (byte)(1 << d); break; } } catch { }
                    }
                }
            }
            return bits;
        }
        // an invisible wall between a spot and the next one that way (di, dj: -1..1 each)
        private static bool RaceWallBlocks(RaceMap m, int a, int b, int di, int dj)
        {
            if (m.WallMask == null) return false;
            int wa = m.WallMask[a], wb = m.WallMask[b];
            if (di > 0 && ((wa & 1) != 0 || (wb & 2) != 0)) return true;
            if (di < 0 && ((wa & 2) != 0 || (wb & 1) != 0)) return true;
            if (dj > 0 && ((wa & 4) != 0 || (wb & 8) != 0)) return true;
            if (dj < 0 && ((wa & 8) != 0 || (wb & 4) != 0)) return true;
            // diagonally: the slanted rays (16 +x+z, 32 -x+z, 64 +x-z, 128 -x-z)
            if (di > 0 && dj > 0 && ((wa & 16) != 0 || (wb & 128) != 0)) return true;
            if (di < 0 && dj > 0 && ((wa & 32) != 0 || (wb & 64) != 0)) return true;
            if (di > 0 && dj < 0 && ((wa & 64) != 0 || (wb & 32) != 0)) return true;
            if (di < 0 && dj < 0 && ((wa & 128) != 0 || (wb & 16) != 0)) return true;
            return false;
        }

        // The highest inflatable wall a jump's straight line passes over (only ones not far below where it jumps; -inf: none)
        private static float RaceTubeOver(RaceMap m, int ai, int aj, int[] pts, float top)
        {
            float best = float.NegativeInfinity;
            if (m.TubeTop == null) return best;
            for (int t = 0; t < pts.Length; t += 2)
            {
                int i = ai + pts[t], j = aj + pts[t + 1];
                if (i < 0 || j < 0 || i >= m.W || j >= m.D) continue;
                float y = m.TubeTop[j * m.W + i];
                if (y > top - 0.5f && y < top + 8f && y > best) best = y;
            }
            return best;
        }

        // the same from a bot's two spots (how high the wall it's about to hop is)
        private static float RaceTubeBetween(RaceMap m, Vector3 a0, Vector3 a1)
        {
            float best = float.NegativeInfinity;
            if (m.TubeTop == null) return best;
            for (int t = 0; t <= 16; t++)
            {
                Vector3 q = Vector3.Lerp(a0, a1, t / 16f);
                int i = Mathf.FloorToInt((q.x - m.X0) / m.Cell), j = Mathf.FloorToInt((q.z - m.Z0) / m.Cell);
                if (i < 0 || j < 0 || i >= m.W || j >= m.D) continue;
                best = Math.Max(best, m.TubeTop[j * m.W + i]);
            }
            return best;
        }

        private static bool RaceArcClear(RaceMap m, int ai, int aj, int[] pts, float top)
        {
            if (m.SolidY == null) return true;
            for (int t = 0; t < pts.Length; t += 2)
            {
                int i = ai + pts[t], j = aj + pts[t + 1];
                if (i < 0 || j < 0 || i >= m.W || j >= m.D) continue;
                int c = j * m.W + i;
                for (int k = 0; k < m.SolidCount[c]; k++)
                {
                    float y = m.SolidY[m.SolidFirst[c] + k];
                    if (y > top + 0.25f && y < top + 1.5f) return false;
                }
            }
            return true;
        }

        private static void RaceFinishScan(RaceMap m)
        {
            m.H = m.Build.ToArray(); m.Build.Clear(); m.Ny = m.BuildNy.ToArray(); m.BuildNy.Clear(); m.OnConv = m.BuildConv.ToArray(); m.BuildConv.Clear();
            m.SpinOf = m.BuildSpin.Count == m.H.Length ? m.BuildSpin.ToArray() : null; m.BuildSpin.Clear();
            m.WallMask = m.BuildWall.ToArray(); m.BuildWall.Clear();
            if (_rcWalls.Count > 0) { int nw = 0; foreach (byte wb in m.WallMask) if (wb != 0) nw++; MelonLogger.Msg($"[race] {_rcWalls.Count} invisible wall collider(s): {nw} spots have one beside them"); }
            if (m.ConvSize > 0f)
            {
                int nc = 0; foreach (bool cv in m.OnConv) if (cv) nc++;
                MelonLogger.Msg($"[race] conveyor: {nc} spots on it, running along ({m.ConvAx:0},{m.ConvAz:0}) ({m.ConvSize:0} m long): got onto only at its ends, well in from its sides");
            }
            m.SolidY = m.BuildSolid.ToArray(); m.BuildSolid.Clear();
            m.CellOf = new int[m.H.Length];
            for (int c = 0; c < m.W * m.D; c++) for (int k = 0; k < m.Count[c]; k++) m.CellOf[m.First[c] + k] = c;
            // Dizzy Heights: the middle of each floating disc (the pink ring ~3 m out, the candy in it) is a collider of its
            // own, so the map had it as plain floor, not turntable. The way across a disc "left" it into its middle by
            // walking, so there was no jump off it to ride round for, and the bots walked to the middle instead of running
            // round the rim; and a jump
            // coming down there was "off the disc", so the best line-up of all was turned down every time round.
            if (m.SpinOf != null && RaceSpinRound && _rcSpins.Count > 0)
            {
                int filled = 0;
                for (int a = 0; a < m.H.Length; a++)
                {
                    if (m.SpinOf[a] != 0) continue;
                    Vector3 q = RPos(m, a);
                    for (int i2 = 0; i2 < _rcSpins.Count; i2++)
                    {
                        var sp = _rcSpins[i2];
                        if (sp.MapR < 3f || sp.MapR > RideMaxR) continue;
                        float dx = q.x - sp.Cx, dz = q.z - sp.Cz;
                        if (dx * dx + dz * dz > sp.MapR * sp.MapR || Math.Abs(q.y - sp.Top) > 1.0f) continue;
                        m.SpinOf[a] = (byte)(i2 + 1); filled++; break;
                    }
                }
                if (filled > 0) MelonLogger.Msg($"[race] {filled} spot(s) in the middle of the floating discs (their own collider) counted as the disc they're on");
            }
            // Right up against an inflatable wall: not somewhere to go (the strip between a wall and the edge in front of
            // it, the gap beside its end post: Slime Climb's bots stepped up onto the ledge in front of the wall at the top
            // of the ramp to the hammers and stood there, instead of going round by the corner)
            m.NearTube = new bool[m.H.Length]; int nearN = 0;
            if (m.TubeTop != null)
                for (int a = 0; a < m.H.Length; a++)
                {
                    int ca = m.CellOf[a], ci = ca % m.W, cj = ca / m.W; float ha = m.H[a];
                    for (int dj = -2; dj <= 2 && !m.NearTube[a]; dj++)
                        for (int di = -2; di <= 2; di++)
                        {
                            if (di * di + dj * dj > 4) continue;
                            int i = ci + di, j = cj + dj;
                            if (i < 0 || j < 0 || i >= m.W || j >= m.D) continue;
                            float t = m.TubeTop[j * m.W + i];
                            if (t > ha + 0.3f && t < ha + 5f) { m.NearTube[a] = true; nearN++; break; }
                        }
                }
            if (nearN > 0) MelonLogger.Msg($"[race] {nearN} spots right by an inflatable wall: kept off");
            // across / along the course from the start (Fall Mountain: the variants keep to a left, middle or right lane at first)
            m.LaneBias = _rcCrownGo != null;
            m.EndLanes = _rcSegOn;
            if (m.LaneBias)
            {
                var (sa, sb) = StartPositions.Bounds(); Vector3 s0 = (sa + sb) * 0.5f;
                m.Lat = new float[m.H.Length]; m.Along = new float[m.H.Length];
                for (int a = 0; a < m.H.Length; a++) { Vector3 d0 = RPos(m, a) - s0; m.Lat[a] = Vector3.Dot(d0, m.Right); m.Along[a] = Vector3.Dot(d0, m.Axis); }
            }
            // which way each floor rises (from the same floor a spot either side)
            m.GradX = new float[m.H.Length]; m.GradZ = new float[m.H.Length];
            for (int a = 0; a < m.H.Length; a++)
            {
                Vector3 q = RPos(m, a);
                float Hs(float dx, float dz) { int c2 = RaceNodeLevelXZ(m, q.x + dx, q.z + dz, q.y, 0.45f, 0.45f); return c2 < 0 ? float.NaN : m.H[c2]; }
                float xp = Hs(m.Cell, 0f), xm = Hs(-m.Cell, 0f), zp = Hs(0f, m.Cell), zm = Hs(0f, -m.Cell);
                m.GradX[a] = !float.IsNaN(xp) && !float.IsNaN(xm) ? (xp - xm) / (2f * m.Cell) : !float.IsNaN(xp) ? (xp - q.y) / m.Cell : !float.IsNaN(xm) ? (q.y - xm) / m.Cell : 0f;
                m.GradZ[a] = !float.IsNaN(zp) && !float.IsNaN(zm) ? (zp - zm) / (2f * m.Cell) : !float.IsNaN(zp) ? (zp - q.y) / m.Cell : !float.IsNaN(zm) ? (q.y - zm) / m.Cell : 0f;
            }
            var targets = new List<int>();
            for (int a = 0; a < m.H.Length; a++)
            {
                Vector3 q = RPos(m, a);
                foreach (var z in m.Finish)
                    if (q.x >= z.min.x && q.x <= z.max.x && q.z >= z.min.z && q.z <= z.max.z && q.y >= z.min.y - 1.5f && q.y <= z.max.y) { targets.Add(a); break; }
            }
            m.Targets = targets.Count;
            if (_rcSegOn || RaceFruitRound) RaceBeltsForMap(m);     // (Fruit Chute too: without it every belt check there saw no belt)
            // bumpers as plain numbers for the worker thread
            var bump = new List<(float, float, float, float, float, float)>();
            foreach (var bb in m.Bumpers) bump.Add((bb.min.x, bb.min.y, bb.min.z, bb.max.x, bb.max.y, bb.max.z));
            var push = RacePushersForMap();
            m.Spins = RaceSpinsForMap();
            m.Rotors = new List<(float, float, float, float)>();
            foreach (var h in _rcHaz)
            {
                if (!h.Rot || h.RotT == null) continue;
                try
                {
                    Vector3 pv = h.RotT.position, bc = h.B.center;
                    float r = MathF.Sqrt((bc.x - pv.x) * (bc.x - pv.x) + (bc.z - pv.z) * (bc.z - pv.z)) + Math.Max(h.B.extents.x, h.B.extents.z);
                    if (r > 1f && r < 8f) m.Rotors.Add((pv.x, pv.z, h.B.center.y, r));
                }
                catch { }
            }
            // the upright fans (The Whirlygig), as plain numbers for the worker thread: hub, the way they face, how far the
            // blades reach. Every spinning part there turns about its own up (the bars on the floor and the fans alike).
            m.Fans = new List<(float px, float py, float pz, float ax, float az, float reach, float band)>();
            if (_rcSegOn)
                foreach (var h in _rcHaz)
                {
                    if (!h.Seg || h.RotT == null) continue;
                    try
                    {
                        Vector3 up = h.RotT.up, pv = h.RotT.position;
                        if (Math.Abs(up.y) > 0.5f) continue;
                        float al = MathF.Sqrt(up.x * up.x + up.z * up.z);
                        // (how far below the blade's middle line it still hits: its half width, and for the wide paddles
                        // 1.5 m more (they hit beans further out than that). Put on the hub's height: "lowest the blade
                        // comes at this distance out" = hub - sqrt(len^2 - out^2) - this.)
                        float drop = RaceFanDrop(h);
                        m.Fans.Add((pv.x, pv.y - drop, pv.z, up.x / al, up.z / al, h.SegLen * 0.5f + h.SegR, Math.Max(h.SegThin, 0.75f) + 1.3f));   // (+: the blades are wide paddles, they reached past the box's size)
                    }
                    catch { }
                }
            if (m.Fans.Count > 0) MelonLogger.Msg($"[race] {m.Fans.Count} upright fan blade(s): the floor they sweep costs on the map, so the way goes through them square on");
            float climb = Tune("-fgrace_climb", m.BigJumps ? 2.0f : 1.5f);
            m.TargetList = targets; m.ClimbUsed = climb;
            m.FieldBusy = true;
            float t0 = Time.realtimeSinceStartup;
            Task.Run(() =>
            {
                try
                {
                    RacePenalties(m, bump, push);
                    // (the normal way first, and go: on Fall Mountain the map wasn't ready until a second after GO)
                    var f = m.Var[0][0] = RaceDijkstra(m, targets, climb, false, 0);
                    m.FieldSafe = m.Var[1][0] = f;
                    m.Field = f; m.Ready = true;
                    if (m.DeepDrops) RaceDumpMap(m, f);
                    MelonLogger.Msg($"[race] the way is ready {Time.realtimeSinceStartup - Round.GoTime:+0.0;-0.0} s from GO");
                    // (the rest is the variants and the careful way: the bots can go without them. Low priority, so they don't
                    // take the server's main thread's time through the start: with 100 bots the start, the countdown and GO all
                    // fell in one 7 s server frame while these took 11.6 s instead of ~5, 24 Nov)
                    try { System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.Lowest; } catch { }
                    m.FieldSafe = m.Var[1][0] = RaceDijkstra(m, targets, climb, true, 0);
                    var sw2 = System.Diagnostics.Stopwatch.StartNew();
                    // (Fall Mountain: two ledges to jump for the crown from, one each side; every other variant heads
                    // for the other one, so the bots split up the whole way instead of all taking the same side)
                    List<int>[] side = null; int leftZ = 0;
                    if (_rcCrownGo != null && m.Finish.Count >= 2)
                    {
                        side = new List<int>[m.Finish.Count];
                        for (int z = 0; z < side.Length; z++) side[z] = new List<int>();
                        foreach (int t in targets)
                        {
                            Vector3 q = RPos(m, t);
                            for (int z = 0; z < m.Finish.Count; z++) { var fz = m.Finish[z]; if (q.x >= fz.min.x && q.x <= fz.max.x && q.z >= fz.min.z && q.z <= fz.max.z) { side[z].Add(t); break; } }
                        }
                        foreach (var sl in side) if (sl.Count == 0) { side = null; break; }
                        if (side != null && side.Length == 2)
                            leftZ = Vector3.Dot(m.Finish[0].center - m.Finish[1].center, m.Right) < 0f ? 0 : 1;
                    }
                    for (int v = side != null ? 0 : 1; v < RaceVariants; v++)
                    {
                        // (the left-hand ledge for the left variant, the right-hand one for the rest)
                        var tv = side != null ? side[side.Length == 2 ? (FmLeft(v) ? leftZ : 1 - leftZ) : v % side.Length] : targets;
                        m.Var[0][v] = RaceDijkstra(m, tv, climb, false, v);
                        m.Var[1][v] = RaceDijkstra(m, tv, climb, true, v);
                    }
                    if (side != null) MelonLogger.Msg($"[race] the bots split between the {side.Length} ledges by the crown ({string.Join(" / ", Array.ConvertAll(side, l => l.Count.ToString()))} spots to jump from)");
                    MelonLogger.Msg($"[race] {RaceVariants - 1} more variant(s) of the way worked out ({sw2.ElapsedMilliseconds} ms), so the bots spread over different lines");
                    // the hoppers' ways (logged from the main thread)
                    if (m.Tubes)
                    {
                        for (int v = 0; v < RaceVariants; v++) m.Var[2][v] = RaceDijkstra(m, targets, climb, false, v, true);
                        m.HopsReady = true;
                    }
                    if (m.DeepDrops)
                    {
                        m.DzMidField = RaceDijkstra(m, targets, climb, false, 2, false, true);
                        MelonLogger.Msg("[race] the way over the middle discs worked out (for the bots that take the middle)");
                    }
                }
                catch (Exception e) { m.Failed = true; MelonLogger.Warning("[race] working out the way failed: " + e.Message); }
                finally { m.FieldBusy = false; try { System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.Normal; } catch { } }
            });
            MelonLogger.Msg($"[race] course scanned in {Time.realtimeSinceStartup - m.StartedAt:0.0} s ({m.ScanMs:0} ms of work): {m.H.Length} standing spots, " +
                            $"{targets.Count} in the finish zone, {m.Deadly} skipped as deadly; working out the way to the finish...");
        }

        // extra cost: next to a drop or a wall (keep off the edges), next to a bumper
        // The big sliding blocks (Slime Climb's pushers), as plain numbers for the worker thread: the box each one sweeps,
        // which way it slides, where its middle is at the start of its slide, how far it goes, and its half length that way.
        // (Only blocks at least 3 m both ways that slide sideways: not doors, poles or the thin wall lines.)
        // The map is made before GO, when no platform has its timetable yet (COMMON_MovingPlatform's leg time is its
        // initial delay, 0, until the game starts: PlatOk false), so no Slime Climb round ever had these (not one "on a
        // timetable" line in the logs): the way ran the shortest line, along the side the blocks come out of, and the bots
        // queued and jumped right where the block is 90-100% of the time: the wrong side, so they got pushed off straight
        // away. The platform's own plan has it already: start, end, and where the block sits on it.
        private static List<(float x0, float x1, float z0, float z1, float y0, float y1, float tx, float tz, float c0, float len, float half)> RacePushersForMap()
        {
            var push = new List<(float, float, float, float, float, float, float, float, float, float, float)>();
            int n = 0;
            foreach (var h in _rcHaz)
            {
                try
                {
                    if (h.C == null || h.Plat == null && !h.PlatOk) continue;
                    var bb = h.C.bounds;
                    float sx, sz, cx0, cz0;
                    if (h.PlatOk)
                    {
                        sx = h.PlEx - h.PlSx; sz = h.PlEz - h.PlSz;
                        float f0 = RacePlatFrac(h, 0f);
                        cx0 = bb.center.x - sx * f0; cz0 = bb.center.z - sz * f0;
                    }
                    else
                    {
                        // the block's middle where the platform starts its slide: its middle now, less where the platform is now
                        Vector3 st = h.Plat._startPosition, en = h.Plat._endPosition, at = h.Plat.transform.position;
                        sx = en.x - st.x; sz = en.z - st.z;
                        cx0 = bb.center.x - (at.x - st.x); cz0 = bb.center.z - (at.z - st.z);
                    }
                    float len = MathF.Sqrt(sx * sx + sz * sz);
                    if (len < 1f || Math.Min(bb.size.x, bb.size.z) < 3f) continue;
                    float tx = sx / len, tz = sz / len;
                    float ex = bb.extents.x, ez = bb.extents.z;
                    push.Add((Math.Min(cx0, cx0 + sx) - ex, Math.Max(cx0, cx0 + sx) + ex, Math.Min(cz0, cz0 + sz) - ez, Math.Max(cz0, cz0 + sz) + ez,
                              bb.min.y, bb.max.y, tx, tz, cx0 * tx + cz0 * tz, len, ex * Math.Abs(tx) + ez * Math.Abs(tz)));
                    n++;
                }
                catch { }
            }
            if (n > 0) MelonLogger.Msg($"[race] {n} sliding block(s) on a timetable: the way keeps to where they reach least often");
            if (n > 0)
                foreach (var (x0, x1, z0, z1, y0, y1, tx, tz, c0, len, half) in push)
                    MelonLogger.Msg($"[race]   block sweep x {x0:0.0}..{x1:0.0} z {z0:0.0}..{z1:0.0} at {y0:0.0}..{y1:0.0}, slides {len:0.0} m ({tx:0.00},{tz:0.00}), {half * 2f:0.0} m long that way");
            return push;
        }

        private static void RacePenalties(RaceMap m, List<(float x0, float y0, float z0, float x1, float y1, float z1)> bumpers,
                                          List<(float x0, float x1, float z0, float z1, float y0, float y1, float tx, float tz, float c0, float len, float half)> pushers)
        {
            int n = m.H.Length;
            var pen = new float[n];
            // See Saw: on a plank, the further from its hinge line the dearer (nothing within 4 m of it, then up to 3x the
            // cost per metre out at its ends): the way keeps near the hinge lines, like players do
            if (m.Saws.Count > 0)
            {
                m.SawPen = new float[n]; int onSaw = 0;
                for (int a = 0; a < n; a++)
                {
                    var q = RPos(m, a);
                    foreach (var sw in m.Saws)
                    {
                        if (Math.Abs(q.z - sw.cz) > sw.hz + 0.3f || Math.Abs(q.x - sw.cx) > sw.hx + 0.3f || Math.Abs(m.H[a] - sw.top) > 0.8f) continue;
                        float off = Math.Abs(q.x - sw.cx);
                        m.SawPen[a] = off <= 4f ? 0f : 2f * MathF.Pow(Math.Min(1f, (off - 4f) / Math.Max(1f, sw.hx - 4f)), 1.5f);
                        onSaw++; break;
                    }
                }
                MelonLogger.Msg($"[race] See Saw: {onSaw} map spot(s) on planks");
            }
            // (the diamond blocks: drop the half ones built into the side walls, the outermost each side)
            if (m.Shelters.Count >= 5)
            {
                float lo = float.MaxValue, hi = float.MinValue;
                foreach (var b in m.Shelters) { float cx = (b.x0 + b.x1) * 0.5f; lo = Math.Min(lo, cx); hi = Math.Max(hi, cx); }
                m.Shelters.RemoveAll(b => (b.x0 + b.x1) * 0.5f < lo + 3f || (b.x0 + b.x1) * 0.5f > hi - 3f);
            }
            // first: which spots are right at an edge (a drop or a wall next to them)
            var edge = new bool[n];
            for (int a = 0; a < n; a++)
            {
                int c = m.CellOf[a], ci = c % m.W, cj = c / m.W; float h = m.H[a];
                for (int d = 0; d < 8 && !edge[a]; d++)
                {
                    int ni = ci + NavDI[d], nj = cj + NavDJ[d];
                    bool ok = false;
                    if (ni >= 0 && nj >= 0 && ni < m.W && nj < m.D)
                    {
                        int nc = nj * m.W + ni;
                        for (int k = 0; k < m.Count[nc]; k++) { float hh = m.H[m.First[nc] + k]; if (hh - h < 0.4f && h - hh < 0.6f) { ok = true; break; } }
                    }
                    if (!ok) edge[a] = true;
                }
            }
            // On something narrow (a log, a thin walkway) every spot is near an edge: there's no "keeping off the edge",
            // so charging for it only made the way jump off at once. Narrow = the good footing (flat enough, no drop)
            // across it is 2.5 m or less one way or the other. Those spots cost just a little, the sloped sides of a log
            // a bit more (so the way runs along its top).
            var narrow = new bool[n];
            for (int a = 0; a < n; a++)
            {
                int c = m.CellOf[a], ci = c % m.W, cj = c / m.W;
                int wx = 1 + RaceRun(m, a, ci, cj, 1, 0) + RaceRun(m, a, ci, cj, -1, 0);
                int wz = 1 + RaceRun(m, a, ci, cj, 0, 1) + RaceRun(m, a, ci, cj, 0, -1);
                narrow[a] = Math.Min(wx, wz) <= 5 && Math.Max(wx, wz) >= 4;     // (long one way, thin the other: not a lone bump)
            }
            m.Narrow = narrow;
            for (int a = 0; a < n; a++)
            {
                int c = m.CellOf[a], ci = c % m.W, cj = c / m.W; float h = m.H[a];
                float p = 0f;
                if (narrow[a]) { pen[a] = m.Ny[a] < 0.8f ? 1.5f : 0.05f; continue; }
                for (int r = 1; r <= 2 && p == 0f; r++)
                    for (int dj = -r; dj <= r && p == 0f; dj++)
                        for (int di = -r; di <= r; di++)
                        {
                            if (Math.Max(Math.Abs(di), Math.Abs(dj)) != r) continue;
                            int ni = ci + di, nj = cj + dj;
                            bool ok = false;
                            if (ni >= 0 && nj >= 0 && ni < m.W && nj < m.D)
                            {
                                int nc = nj * m.W + ni;
                                for (int k = 0; k < m.Count[nc]; k++) { float hh = m.H[m.First[nc] + k]; if (hh - h < 0.4f * r && h - hh < 0.6f * r) { ok = true; break; } }
                            }
                            if (!ok) { p = r == 1 ? 2.5f : 0.8f; break; }
                        }
                float qx = m.X0 + (ci + 0.5f) * m.Cell, qz = m.Z0 + (cj + 0.5f) * m.Cell, qy = h;
                // (Dizzy Heights: by their real shape, from the cells where a ray down meets the bumper first; their boxes are
                // twice the size of the triangles, and covered the gaps between them that players run through)
                // (2 m off them, not 1.5: the way hugged them on the way into each gap, and 66 bumps in one round, most at the same
                // few corners; the gaps are 4.5 m, so down the middle of one still costs nothing)
                if (m.DeepDrops && m.BumpCell != null) { float bd = RaceBumpDist(m, qx, qz, 2f); if (bd < 2f) p += (2f - bd) * 4f; }
                else
                foreach (var bb in bumpers)
                {
                    if (qy > bb.y1 + 0.5f || qy + 1.8f < bb.y0) continue;
                    float dx = Math.Max(0f, Math.Max(bb.x0 - qx, qx - bb.x1)), dz = Math.Max(0f, Math.Max(bb.z0 - qz, qz - bb.z1));
                    float d = MathF.Sqrt(dx * dx + dz * dz);
                    if (RaceFruitRound) { if (d < 3f) p += (3f - d) * 4f; }      // (Fruit Chute: they ran into the same one over and over)
                    else if (d < 1.5f) p += (1.5f - d) * 3f;
                }
                // a sliding block's sweep: costs by how much of the time it's there (Slime Climb's pushers come out of the
                // wall: right by the wall they're there nearly all the time, along the far edge only for a moment, which is
                // where players run; through the middle there's almost never a gap past two of them in a row)
                foreach (var q in pushers)
                {
                    if (qy + 1.8f < q.y0 || qy + 0.2f > q.y1) continue;
                    if (qx < q.x0 - 0.6f || qx > q.x1 + 0.6f || qz < q.z0 - 0.6f || qz > q.z1 + 0.6f) continue;
                    float u = qx * q.tx + qz * q.tz, rr = q.half + 0.6f;
                    float lo = Math.Clamp((u - rr - q.c0) / q.len, 0f, 1f), hi = Math.Clamp((u + rr - q.c0) / q.len, 0f, 1f);
                    p += (hi - lo) * 3f;
                }
                // Slime Climb: off the edges (a pusher's tip, a bumper, a bean: any knock there and you're over and in the
                // slime; the way ran along the very edge of the first tier, where the pushers come out least, and a dozen
                // bots a round went over it): up to 1.5 m in from a drop costs more the closer it is
                if (m.Tubes)
                {
                    float dropAt = 99f, wallAt = 99f;
                    for (int dir = 0; dir < 8 && dropAt > 0.5f; dir++)
                        for (float o = 0.5f; o <= 1.51f && o < dropAt; o += 0.5f)
                        {
                            float ox = NavDI[dir], oz = NavDJ[dir], ol = MathF.Sqrt(ox * ox + oz * oz);
                            float x2 = qx + ox / ol * o, z2 = qz + oz / ol * o;
                            int i2 = (int)MathF.Floor((x2 - m.X0) / m.Cell), j2 = (int)MathF.Floor((z2 - m.Z0) / m.Cell);
                            if (i2 < 0 || j2 < 0 || i2 >= m.W || j2 >= m.D) { dropAt = o; break; }
                            int c2 = j2 * m.W + i2; bool level = false, above = false;
                            for (int k2 = 0; k2 < m.Count[c2]; k2++)
                            {
                                float h2 = m.H[m.First[c2] + k2] - qy;
                                if (h2 > 0.6f) above = true; else if (h2 > -1.5f) level = true;
                            }
                            if (above && !level) { wallAt = Math.Min(wallAt, o); break; }   // a wall that way, not a drop
                            if (!level && (m.TubeTop == null || m.TubeTop[c2] < qy)) { dropAt = o; break; }
                        }
                    p += dropAt <= 0.5f ? 3f : dropAt <= 1f ? 2f : dropAt <= 1.5f ? 1f : 0f;
                    // ...and a little off the walls: the way cut every corner tight against them (round the top of the last
                    // pushers onto the last ramp, a whole crowd squeezed into the corner by its rim)
                    if (dropAt > 1.5f) p += wallAt <= 0.5f ? 2f : wallAt <= 1f ? 1f : wallAt <= 1.5f ? 0.4f : 0f;
                }
                // Fruit Chute: well in from the sides. The belt carries you back, the fruit knock you about, and the pink
                // bumpers sit along the edges: anywhere near a side, a knock puts you over. Up to 4 m in from a drop or a wall
                // (a bumper) costs more the closer it is.
                if (RaceFruitRound)
                {
                    float sideAt = 99f;
                    for (int sg = -1; sg <= 1 && sideAt > 1f; sg += 2)
                        for (float o = 1f; o <= 4.01f && o < sideAt; o += 0.5f)
                        {
                            float x2 = qx + m.Right.x * o * sg, z2 = qz + m.Right.z * o * sg;
                            int i2 = (int)MathF.Floor((x2 - m.X0) / m.Cell), j2 = (int)MathF.Floor((z2 - m.Z0) / m.Cell);
                            if (i2 < 0 || j2 < 0 || i2 >= m.W || j2 >= m.D) { sideAt = o; break; }
                            int c2 = j2 * m.W + i2; bool level = false;
                            for (int k2 = 0; k2 < m.Count[c2]; k2++) { float h2 = m.H[m.First[c2] + k2] - qy; if (h2 <= 0.6f && h2 > -1.5f) level = true; }
                            if (!level) { sideAt = o; break; }                       // a drop or a wall (a bumper) that way
                        }
                    float fs = 0f;
                    if (sideAt <= 4f) fs += (4.5f - sideAt) * 1.2f;
                    // and keep to the middle third: the strips along the sides don't carry you back, so the way ran up
                    // them, into the pink bumpers along there and off at the corners (28 Oct). More than 6 m off the
                    // middle costs more the further out.
                    float cx = m.X0 + m.W * m.Cell * 0.5f, off = Math.Abs(qx - cx);       // (the chute runs along z)
                    if (off > 13f) fs += (off - 13f) * 0.8f;          // (the side lanes are 9 m out: RaceDijkstra)
                    // the pink bumpers along the sides (bits of the sides' mesh, found by looking down on the chute): keep 3 m off
                    // (all of these are added per way in RaceDijkstra: the side bots' ways tuck in right behind a bumper)
                    if (m.FcSide == null || m.FcSide.Length != n) { m.FcSide = new float[n]; m.FcBumpD = new float[n]; m.FcLee = new bool[n]; }
                    m.FcSide[a] = fs;
                    m.FcBumpD[a] = m.BumpCell != null ? RaceBumpDist(m, qx, qz, 3f) : 3f;
                    // in a bumper's lee: up to 5 m below it (the fruit come down the chute), between its tip and the side
                    m.FcLee[a] = false;
                    if (m.FcShelters != null)
                        foreach (var sh in m.FcShelters)
                        {
                            if (qz > sh.z0 + 0.3f || qz < sh.z0 - 5f) continue;
                            bool inX = sh.side > 0 ? qx >= sh.x0 - 0.3f : qx <= sh.x1 + 0.3f;
                            if (inX) { m.FcLee[a] = true; break; }
                        }
                }
                // where a spinning hammer swings round (it comes round every couple of seconds): costs, so the way threads
                // between them rather than straight through their reach
                if (m.Rotors != null)
                    foreach (var (rx, rz, ry, rr) in m.Rotors)
                    {
                        if (qy < ry - 2.5f || qy > ry + 1f) continue;
                        float ddx = qx - rx, ddz = qz - rz, rd = MathF.Sqrt(ddx * ddx + ddz * ddz);
                        if (rd < rr + 0.6f) p += rd > rr - 0.8f ? 1.2f : 2.5f;
                    }
                // on a ramp: off its side edges (the last pushers' lane ends in a steep ramp up to the corner platform, and
                // they all went up it hugging the wall side, straight into the corner by the last ramp's rim, and jammed
                // there sliding back down): up to 2.5 m in from a ramp's side costs more the closer it is
                if (m.Tubes && m.GradX != null && !m.Narrow[a])
                {
                    float gx = m.GradX[a], gz = m.GradZ[a], gl = MathF.Sqrt(gx * gx + gz * gz);
                    if (gl >= 0.05f)
                    {
                        float px2 = -gz / gl, pz2 = gx / gl, side = 99f;
                        for (int sgn = -1; sgn <= 1; sgn += 2)
                            for (float o = 0.5f; o <= 2.51f && o < side; o += 0.5f)
                            {
                                int c3 = RaceNodeLevelXZ(m, qx + px2 * o * sgn, qz + pz2 * o * sgn, qy, 0.5f, 0.5f);
                                if (c3 < 0) { side = o; break; }
                            }
                        p += side <= 1f ? 3f : side <= 2f ? 2f : side <= 2.5f ? 1f : 0f;
                    }
                }
                // on the conveyor: away from its sides (it carries you back as you go, and a bot running up its very edge
                // got nudged off it sooner or later): up to 3 m in from either side costs more the closer it is
                if (m.OnConv != null && m.OnConv[a] && m.ConvSize > 0f)
                {
                    float px = -m.ConvAz, pz = m.ConvAx, cEdge = 99f;
                    for (int sgn = -1; sgn <= 1 && cEdge > 0.5f; sgn += 2)
                        for (float o = 0.5f; o <= 3.01f && o < cEdge; o += 0.5f)
                        {
                            int c2 = RaceNodeLevelXZ(m, qx + px * o * sgn, qz + pz * o * sgn, qy, 0.6f, 0.6f);
                            if (c2 < 0 || !m.OnConv[c2]) { cEdge = o; break; }
                        }
                    p += cEdge <= 1f ? 3f : cEdge <= 2f ? 1.5f : cEdge <= 3f ? 0.6f : 0f;
                }
                // Fall Mountain's boulder slope: out in the open costs, right behind a diamond block (downhill of it, in line
                // with its widest part: a boulder coming down splits round it) or close alongside it costs nothing, so the way
                // runs from one diamond's shadow to the next like players do
                if (m.Shelters.Count > 0) p += RaceExposed(m, qx, qy, qz);
                // under an upright fan, where its blades come down to a bean (The Whirlygig): costs, so the way crosses
                // it square on through its opening, not along under it
                if (m.Fans != null)
                    foreach (var fn in m.Fans)
                    {
                        float fx = qx - fn.px, fz = qz - fn.pz, dP = fx * fn.ax + fz * fn.az;
                        if (Math.Abs(dP) > fn.band) continue;
                        float L = MathF.Sqrt(Math.Max(0f, fx * fx + fz * fz - dP * dP));
                        if (L >= fn.reach || fn.py - MathF.Sqrt(fn.reach * fn.reach - L * L) > qy + 2.0f) continue;
                        p += 3f; break;
                    }
                // on a turntable: the faster the floor goes under you there, the more it costs (so the way keeps to the
                // slow middle; out at the rim of most of Dizzy Heights' discs it goes about as fast as a bean runs)
                if (m.Spins != null && m.SpinOf != null && m.SpinOf[a] > 0)
                {
                    p += RaceSpinCost(m.Spins[m.SpinOf[a] - 1], qx, qz);
                    if (m.SpinV == null) m.SpinV = new float[n];
                    var st = m.Spins[m.SpinOf[a] - 1]; m.SpinV[a] = Math.Abs(st.w) * MathF.Sqrt((qx - st.cx) * (qx - st.cx) + (qz - st.cz) * (qz - st.cz)) / 9.5f;
                }
                // Dizzy Heights' middle part: the way is over the floating discs, jumping from one to the next; the pit under
                // them (spinning doors, a ramp back up at the end) is only where you end up if you fall. The map had the pit
                // as the cheaper way (flat, no jumps), so the bots would have dropped in on purpose. It still has a way out.
                if (m.DeepDrops && qz > DhPitZ0 && qz < DhPitZ1 && qy < DhPitY) p += 3f;
                // The Whirlygig, in front of the first fan (24 Nov: a crowd stuck in the right-hand corner
                // of the blue platform, against the big yellow bouncy slope). The log: a dozen bots at x 8..10, z 26..28 waiting
                // for the fan or lining up a jump off the corner of the raised side mat (4.8, 43.6, 29.7) down onto the slope in
                // front of the fan, hit 8-15 times each, some thrown 35 m back. The bouncy slopes (COL_BouncyPyramidLarge, faces
                // at x ~10.9 and ~-18.9 at the platform's height, z 21..36) throw anyone who touches them, and the side mats
                // beside them (COL_FloorMat06, x 4.95..17.25 / -25.25..-12.95, z 28.45..37.75) only lead into that corner.
                // Players drop off the platform's front edge in the middle and time the fan there. So: near those slopes costs a
                // lot, and the side mats cost, so the way (and the spot it waits for the fan at) stays in the middle.
                if (RaceWgRound && qy > 42.8f && qz > 20.5f && qz < 38.5f)
                {
                    float wx = qx > -4f ? qx - 7.0f : -15.0f - qx;          // metres into the zone next to either bouncy slope
                    if (wx > 0f && qz < 36.8f) { p += wx > 1.5f ? 5f : 2.5f; _rcWgPenSpots++; }
                    else if (qy > 43.0f && qz > 28.3f && (qx > 4.2f || qx < -12.2f)) { p += 3f; _rcWgPenSpots++; }
                }
                pen[a] = p;
            }
            m.Pen = pen;
            if (_rcWgPenSpots > 0) { MelonLogger.Msg($"[race] Whirlygig: {_rcWgPenSpots} spot(s) by the big bouncy slopes and on the side mats in front of the first fan cost extra (the way and the fan wait stay in the middle)"); _rcWgPenSpots = 0; }
            if (m.Shelters.Count > 0)
            {
                int open = 0, hid = 0;
                for (int a = 0; a < n; a++) { float e = RaceExposed(m, RPos(m, a).x, m.H[a], RPos(m, a).z); if (e >= 0.4f) open++; else if (e == 0f && RaceInShelterZone(m, RPos(m, a).z)) hid++; }
                MelonLogger.Msg($"[race] boulder slope: {hid} spots behind or beside a diamond block, {open} out in the open");
            }
        }

        // The diamond blocks on the boulder slope (the ones out on the slope: not the half ones against the side walls, those
        // are no use as cover and nobody runs along the wall), and how exposed a spot there is: 0 behind or beside one,
        // 0.45 in the open (kept under 0.5: more than that and the steering treats it as narrow footing)
        private static bool RaceIsShelter((float x0, float x1, float z0, float z1, float y0, float y1) b)
            => b.x1 - b.x0 < 8f && b.z1 - b.z0 > 5f && b.z1 - b.z0 < 12f;
        private static bool RaceInShelterZone(RaceMap m, float z)
        {
            float z0 = float.MaxValue, z1 = float.MinValue;
            foreach (var b in m.Shelters) if (RaceIsShelter(b)) { z0 = Math.Min(z0, b.z0); z1 = Math.Max(z1, b.z1); }
            return z >= z0 - 8f && z <= z1 + 3f;
        }
        private static float RaceExposed(RaceMap m, float x, float y, float z)
        {
            if (!RaceInShelterZone(m, z)) return 0f;
            float best = 0.45f;
            foreach (var b in m.Shelters)
            {
                if (!RaceIsShelter(b) || y > b.y1 + 1f || y < b.y0 - 6f) continue;
                float cx = (b.x0 + b.x1) * 0.5f, hx = (b.x1 - b.x0) * 0.5f, dx = Math.Abs(x - cx);
                // behind it (downhill, up to 8 m), within its widest part less half a bean
                if (z <= b.z0 + 1f && z >= b.z0 - 8f && dx <= hx - 0.3f) return 0f;
                // alongside it (passing it, the diamond's tip covers you a bit less)
                if (z > b.z0 && z <= b.z1 && dx <= hx + 1.5f) best = Math.Min(best, 0.1f);
            }
            return best;
        }

        // A tall step everyone's climbing at the same face (The Whirlygig's two yellow blocks: the whole field piled onto one
        // face and blocked each other): if 3+ beans are at the face this bot is going for, it looks within 9 m for another
        // face onto the same height with fewer, and goes for that one instead for a couple of seconds.
        private static int _rcFaceLogs;
        private static int RaceCrowdAt(Bot b, Vector3 q, float r)
        {
            int n = 0;
            for (int k = 0; k < _crowdPos.Count; k++)
            {
                if (_crowdId[k] == b.NetId) continue;
                var cp = _crowdPos[k]; float dx = cp.x - q.x, dz = cp.z - q.z;
                if (dx * dx + dz * dz < r * r && Math.Abs(cp.y - q.y) < 1.5f) n++;
            }
            return n;
        }
        private static void RaceFaceSet(RcState s, RaceMap m, NavField f, int from)
        {
            s.ClimbFrom = from; s.ClimbTo = f.Next[from]; s.ClimbGap = false; s.ClimbHop = false; s.HasAim = true;
            Vector3 a0 = RPos(m, from), a1 = RPos(m, s.ClimbTo), cd = a1 - a0; cd.y = 0f;
            s.Aim = a1 + (cd.sqrMagnitude > 0.0001f ? cd.normalized : Vector3.zero) * 0.8f;
        }
        private static void RaceFacePick(Bot b, RcState s, RaceMap m, Vector3 p, float now)
        {
            var f = RF(m);
            if (now < s.FaceUntil && s.FaceFrom >= 0)
            {
                int to = f.Next[s.FaceFrom];
                if (to >= 0 && f.Kind[s.FaceFrom] == 2 && HorizDist(p, RPos(m, s.FaceFrom)) < 10f && p.y < m.H[to] - 0.5f) { RaceFaceSet(s, m, f, s.FaceFrom); return; }
                s.FaceUntil = 0f; s.FaceFrom = -1;
            }
            if (s.ClimbFrom < 0 || s.ClimbTo < 0 || s.ClimbGap || s.ClimbHop) return;
            float top = m.H[s.ClimbTo];
            if (top - m.H[s.ClimbFrom] <= 1.4f || now < s.FaceCheckAt) return;
            s.FaceCheckAt = now + 0.6f;
            Vector3 a0 = RPos(m, s.ClimbFrom);
            int c0 = RaceCrowdAt(b, a0, 1.6f);
            if (c0 < 2) return;
            float bestScore = HorizDist(p, a0) + 2.5f * c0 - 1.5f; int best = -1, bestC = 0;
            int pi = Mathf.FloorToInt((p.x - m.X0) / m.Cell), pj = Mathf.FloorToInt((p.z - m.Z0) / m.Cell);
            for (int dj = -18; dj <= 18; dj++)
                for (int di = -18; di <= 18; di++)
                {
                    int i = pi + di, j = pj + dj;
                    if (i < 0 || j < 0 || i >= m.W || j >= m.D) continue;
                    int c = j * m.W + i;
                    for (int k = 0; k < m.Count[c]; k++)
                    {
                        int a = m.First[c] + k;
                        if (f.Kind[a] != 2 || Math.Abs(m.H[a] - a0.y) > 0.4f) continue;
                        int nx = f.Next[a];
                        if (nx < 0 || m.H[nx] - m.H[a] < 1.4f || Math.Abs(m.H[nx] - top) > 0.4f) continue;
                        Vector3 q = RPos(m, a);
                        int cn = RaceCrowdAt(b, q, 1.6f);
                        float sc = HorizDist(p, q) + 2.5f * cn + 0.5f * Math.Max(0f, f.Dist[a] - f.Dist[s.ClimbFrom]);
                        if (sc < bestScore) { bestScore = sc; best = a; bestC = cn; }
                    }
                }
            if (best < 0) return;
            s.FaceFrom = best; s.FaceUntil = now + 2.5f;
            RaceFaceSet(s, m, f, best);
            if (_rcFaceLogs++ < 10)
            {
                Vector3 q = RPos(m, best);
                MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId}: {c0} at the block face by ({a0.x:0.0},{a0.z:0.0}), goes for the one by ({q.x:0.0},{q.z:0.0}) ({bestC} there)");
            }
        }

        // how many good spots (flat enough, no step or drop) follow from 'a' going one way, up to 6
        // (far enough that a spot next to a wall on a wide floor doesn't look "narrow")
        private static int RaceRun(RaceMap m, int a, int ci, int cj, int dx, int dz)
        {
            float h = m.H[a]; int run = 0;
            for (int k = 1; k <= 6; k++)
            {
                int ni = ci + dx * k, nj = cj + dz * k;
                if (ni < 0 || nj < 0 || ni >= m.W || nj >= m.D) break;
                int nc = nj * m.W + ni, found = -1;
                for (int t = 0; t < m.Count[nc]; t++) { int b = m.First[nc] + t; if (Math.Abs(m.H[b] - h) < 0.6f && m.Ny[b] >= 0.8f) { found = b; break; } }
                if (found < 0) break;
                h = m.H[found]; run++;
            }
            return run;
        }

        private static float RaceNoise(RaceMap m, int cell, int seed)
        {
            if (seed == 0) return 0f;
            uint bx = (uint)(cell % m.W / 6), bz = (uint)(cell / m.W / 6);
            uint h = bx * 73856093u ^ bz * 19349663u ^ (uint)seed * 83492791u;
            h ^= h >> 13; h *= 0x5bd1e995u; h ^= h >> 15;
            return (h & 0xffffu) / 65535f;
        }

        private static NavField RaceDijkstra(RaceMap m, List<int> targets, float maxClimb, bool careful, int seed, bool hops = false, bool mid = false)
        {
            int n = m.H.Length;
            var f = new NavField { Dist = new float[n], Next = new int[n], Kind = new byte[n] };
            for (int a = 0; a < n; a++) { f.Dist[a] = float.PositiveInfinity; f.Next[a] = -1; }
            var pq = new PriorityQueue<int, float>();
            foreach (int t in targets) { f.Dist[t] = 0f; pq.Enqueue(t, 0f); }
            while (pq.TryDequeue(out int b, out float db))
            {
                if (db > f.Dist[b]) continue;
                int cb = m.CellOf[b], bi = cb % m.W, bj = cb / m.W; float hb = m.H[b];
                float mul = 1f + 0.4f * RaceNoise(m, cb, seed);
                // (the middle way: the two floating discs down the middle, (0,54) and (0,97), at under half the cost)
                if (mid && m.SpinOf != null && m.Spins != null && m.SpinOf[b] > 0 && m.SpinOf[b] - 1 < m.Spins.Count)
                {
                    var spm = m.Spins[m.SpinOf[b] - 1];
                    if (Math.Abs(spm.cx) < 3f && spm.cz > 30f && spm.cz < 110f && spm.r <= RideMaxR) mul *= 0.45f;
                }
                // Fruit Chute's side costs (off the sides, off the pink bumpers): the side ways tucked in a bumper's lee only
                // keep off touching it
                float fcPenB = m.SawPen != null ? m.SawPen[b] : 0f;
                if (m.FcSide != null)
                {
                    bool fcSideWay = (seed == 1 || seed == 2) && m.FcLee[b];
                    fcPenB += fcSideWay ? (m.FcBumpD[b] < 0.8f ? (0.8f - m.FcBumpD[b]) * 4f : 0f) : m.FcSide[b] + (m.FcBumpD[b] < 3f ? (3f - m.FcBumpD[b]) * 3f : 0f);
                }
                // Fall Mountain, the way players run it: everyone up the middle of the three starting lanes; after that one
                // in five keeps left, the rest go right (the quicker side), all the way up to the ledge by the crown on
                // their side (variant 4 is the left one)
                // The Whirlygig's last stretch (checkpoint to the big disc): three ways, round the discs on the right, round the
                // ones on the left, or straight over the middle. Variants 0-1 keep right, 2-3 left, 4 the middle (40/40/20):
                // they all went for the middle, and walked back to it from the side ways when knocked off course.
                // Dizzy Heights' three purple ramps up past the ball cannons: every bot went for the two side ones (the left
                // one 4 m "shorter"), 29 on one 4.6 m ramp, and they jammed at its foot. Variants 0 and 3 take the left one,
                // 1 and 4 the right one, 2 the middle one.
                if (m.DeepDrops)
                {
                    float bz = m.Z0 + (cb / m.W + 0.5f) * m.Cell, bx = m.X0 + (cb % m.W + 0.5f) * m.Cell;
                    if (bz > DhLaneZ0 && bz < DhLaneZ1)
                    {
                        int ln = seed % 3; float pref = ln == 0 ? -DhRampX : ln == 1 ? DhRampX : 0f;
                        float fade = bz < DhLaneZ0 + 12f ? (bz - DhLaneZ0) / 12f : 1f;
                        mul += 1.0f * fade * Math.Min(1.5f, Math.Abs(bx - pref) / 8f);
                    }
                }
                if (m.EndLanes)
                {
                    float bz = m.Z0 + (cb / m.W + 0.5f) * m.Cell, bx = m.X0 + (cb % m.W + 0.5f) * m.Cell;
                    if (bz > WgLaneZ0 && bz < WgLaneZ1)
                    {
                        float pref = seed <= 1 ? WgLaneRight : seed <= 3 ? WgLaneLeft : WgLaneMid;
                        float fade = bz > WgLaneZ1 - 15f ? (WgLaneZ1 - bz) / 15f : 1f;
                        mul += 1.0f * fade * Math.Min(1.5f, Math.Abs(bx - pref) / 12f);
                    }
                }
                // Fruit Chute's three lanes, on the belt only (from where they land): left for variant 1, right for 2, the
                // middle for the rest; the side lanes 9 m out (less where it narrows; none where there isn't room)
                if (RaceFruitRound && m.RowMinX != null && m.BeltVx != null && (m.BeltVx[b] != 0f || m.BeltVz[b] != 0f))
                {
                    int fcJ = cb / m.W; float fcLo = m.RowMinX[fcJ], fcHi = m.RowMaxX[fcJ];
                    if (fcHi > fcLo)
                    {
                        float fcMid = (fcLo + fcHi) * 0.5f, fcLane = Math.Min(9f, (fcHi - fcLo) * 0.5f - 6f);
                        float fcX = m.X0 + (cb % m.W + 0.5f) * m.Cell;
                        if (fcLane >= 2f && (seed == 1 || seed == 2) && m.FcShelters != null && m.FcShelters.Count > 0 && m.FcLee != null)
                        {
                            // a side way: anywhere on its side (more than 4 m out from the middle), and out in the open costs:
                            // it goes from one pink bumper's lee to the next, like the players who hide from the fruit
                            float wrong = seed == 1 ? fcX - (fcMid - 4f) : (fcMid + 4f) - fcX;
                            if (wrong > 0f) mul += 0.8f * Math.Min(1.5f, wrong / 6f);
                            if (!m.FcLee[b]) mul += 0.5f;
                        }
                        else
                        {
                            float fcPref = fcLane < 2f ? fcMid : seed == 1 ? fcMid - fcLane : seed == 2 ? fcMid + fcLane : fcMid;
                            mul += 0.8f * Math.Min(1.5f, Math.Max(0f, Math.Abs(fcX - fcPref) - 4f) / 6f);   // (flat 4 m each side: each bot holds its own line in there)
                        }
                    }
                }
                if (m.LaneBias && m.Along != null)
                {
                    float al = m.Along[b], lat = m.Lat[b];
                    // (24 Nov: not everyone onto the middle line at once, that looked weird: straight up from where they
                    // start across the platform, and all into the middle corridor only from ~14 m on, before its drop)
                    if (al < FmStartLanes) { if (al > 14f) mul += 2.0f * Math.Min(1.5f, Math.Abs(lat) / 5f); }
                    else if (al < FmSideEnd)
                    {
                        float pref = FmPref(seed);
                        float fade = al < FmStartLanes + 10f ? (al - FmStartLanes) / 10f : al > FmSideEnd - 30f ? (FmSideEnd - al) / 30f : 1f;
                        mul += 0.8f * fade * Math.Min(1.5f, Math.Abs(lat - pref) / 12f);
                    }
                }
                for (int d = 0; d < 8; d++)
                {
                    int ai = bi + NavDI[d], aj = bj + NavDJ[d];
                    if (ai < 0 || aj < 0 || ai >= m.W || aj >= m.D) continue;
                    int ca = aj * m.W + ai;
                    float step = (d < 4 ? m.Cell : m.Cell * 1.4142f) * mul;
                    for (int k = 0; k < m.Count[ca]; k++)
                    {
                        int a = m.First[ca] + k; float ha = m.H[a];
                        float dh = hb - ha;
                        int kind;
                        // On a ramp the height changes a lot from one spot to the next without being a step: walking it
                        // is fine as long as the change fits the slope (it was counted as a "step up" every 50 cm on the
                        // steep ramps up from the conveyors, so the bots hopped all the way up and slid back).
                        float walk = NavStep, sy = Math.Min(m.Ny[a], m.Ny[b]);
                        if (sy < 0.97f) walk = Math.Max(NavStep, step * MathF.Sqrt(1f - sy * sy) / sy + 0.12f);

                        if (dh > maxClimb) continue;
                        if (m.NearTube[b] && !m.NearTube[a]) continue;
                        if (RaceWallBlocks(m, a, b, -NavDI[d], -NavDJ[d])) continue;
                        // onto a conveyor belt only at its end, walking on level: never stepping or jumping up its side
                        // (Slime Climb's: they all piled up against its edge by the ramp instead of going round to the end)
                        else if (dh > walk && m.OnConv[b] && !m.OnConv[a]) continue;
                        else if (dh > (RaceOtherFloor(m, a, b) ? -0.1f : walk) && RaceSideOn(m, a, b, -NavDI[d], -NavDJ[d])) continue;
                        // ...and only onto its end, along the way it runs: not over its side (on Slime Climb they cut the
                        // corner onto it by the ramp, where its side is half a metre up, and piled up against it)
                        else if (m.OnConv[b] && !m.OnConv[a] && !RaceAlongConv(m, NavDI[d], NavDJ[d])) continue;
                        else if (dh > walk)
                        {
                            kind = 2;
                            // (Dizzy Heights: not up the side of a steep ramp. Squeezed off the foot of the cannon ramps, the map
                            // had them jump 2 m up onto the ramp's side from the floor beside it: they landed on the 33 deg
                            // slope, slid off and jumped again, over and over. From there it's back to the foot and up it.)
                            if (m.DeepDrops && m.Ny[b] < 0.9f) continue;
                            // a tall step (over 1.4 m: The Whirlygig's 1.9 m blocks) needs a run-up: only from where there's
                            // 2.5 m of level floor straight back from it. (From the 2 m slot between the blocks and the wall
                            // behind them, the bots that fell in there tried to jump up the blocks' backs with no room to get
                            // going, and sat there for good: from there the way is round the block to its front.)
                            if (m.BigJumps && dh > 1.4f)
                            {
                                Vector3 qa = RPos(m, a); float ux = -NavDI[d], uz = -NavDJ[d], ul = MathF.Sqrt(ux * ux + uz * uz); ux /= ul; uz /= ul;
                                // ...and only head-on, up the course: from the side, out of the 6 m lane between the two blocks,
                                // the whole field squeezed into that lane and nobody got going (and the climb landed in the
                                // back corner by the wall). From the front there's the whole floor to run up on.
                                // (any side now, players do; only not from the 2 m slot against the wall behind the blocks: the
                                // ones in there jumped at the block's back over and over and stayed put)
                                // (room behind is no longer needed: walking at it square and jumping gets you up from a
                                // standstill, the 2 m slot behind the blocks included; that's how most got out of there)
                                bool room = true;
                                // and onto the block properly, not its edge: landing with block top on both sides of it and
                                // ahead of it (they kept going for its back corners, from the slot behind it, and never got on)
                                Vector3 qb = RPos(m, b);
                                for (int t2 = 0; t2 < 3 && room; t2++)
                                {
                                    float ox = t2 == 0 ? ux : -uz, oz = t2 == 0 ? uz : ux, sg = t2 == 2 ? -1f : 1f;
                                    room = RaceNodeLevelXZ(m, qb.x + ox * 0.6f * sg, qb.z + oz * 0.6f * sg, hb, 0.3f, 0.3f) >= 0;
                                }
                                if (!room) continue;
                            }
                        }
                        else if (dh < -walk) { if (dh < -14f) continue; kind = 1; }
                        else kind = 0;
                        // no cutting a corner past a wall: one of the two side spots must be walkable
                        if (d >= 4 && !RaceSideOk(m, ai + NavDI[d], aj, ha, hb) && !RaceSideOk(m, ai, aj + NavDJ[d], ha, hb)) continue;
                        // (a big drop costs: you land in a heap and lose a second or two, players avoid them when there's another way)
                        // (onto the belt well in from its sides, like players do: its corners are where everyone squeezes)
                        float conE = m.OnConv[b] && !m.OnConv[a] && RaceConvSide(m, b) ? 6f : 0f;
                        if (RaceSlopeSide(m, a, b)) conE += 6f;
                        float cost = conE + (kind == 2 ? step + 1f + dh * 1.5f : kind == 1 ? step + 0.3f + Math.Max(0f, -dh - 1.5f) * 1.2f : step);
                        // once on a log, you stay on it: stepping off the side is how players lose the most time there
                        if (kind == 1 && dh < -1.5f && m.Narrow[a]) cost += 6f;
                        // on a conveyor belt: quicker going its way, much slower against it (The Whirlygig: the middle ramps
                        // carry you up the course, the side lanes by the second fan carry you back)
                        // (not on Fruit Chute: the whole course is a belt carrying you back, all but a strip along each side, so
                        // "against the belt costs more" sent every bot to the very edge, where the belt and the bumpers along the
                        // sides pushed them off. 28 Oct)
                        if (m.BeltVx != null && (m.BeltVx[a] != 0f || m.BeltVz[a] != 0f) && !RaceFruitRound)
                        {
                            float ux = -NavDI[d], uz = -NavDJ[d], along = (m.BeltVx[a] * ux + m.BeltVz[a] * uz) / MathF.Sqrt(ux * ux + uz * uz);
                            cost += step * (Math.Clamp(9.5f / Math.Max(1f, 9.5f + along), 0.5f, 3f) - 1f);
                        }
                        float nd = db + cost + (m.Pen[b] + fcPenB + (careful && m.Narrow[b] ? 2f : 0f)) * step;
                        if (nd < f.Dist[a]) { f.Dist[a] = nd; f.Next[a] = b; f.Kind[a] = (byte)kind; pq.Enqueue(a, nd); }
                    }
                }
                // A running jump over a hole onto here (kind 3), from any direction up to 3 m away: from one log onto the
                // next one off to the side, over a gap in a walkway. Only over a real hole (nothing in between at or above
                // the lower side, so never "through" a wall), onto something flat enough to land on, at most 0.8 m up or
                // 3 m down, and costing a bit more than walking so the bots only jump where it saves something.
                if (m.Ny[b] >= 0.8f && !(careful && m.Narrow[b]))
                    foreach (var (gdi, gdj, glen, pts) in RaceGapOffsets)
                    {
                        int ai = bi - gdi, aj = bj - gdj;
                        if (ai < 0 || aj < 0 || ai >= m.W || aj >= m.D) continue;
                        int ca = aj * m.W + ai;
                        for (int k = 0; k < m.Count[ca]; k++)
                        {
                            int a = m.First[ca] + k; float ha = m.H[a], dh = hb - ha;
                            // (Dizzy Heights: the only way onto the big turntables at the end is a jump 6 m out and 3.9 m down off
                            // the end of the last walkway; at most 3 m down cut the whole course off from the finish. Further
                            // down only makes a running jump carry further.)
                            if (dh > RaceGapUpMax(m, glen) || dh < (m.DeepDrops ? -8f : -3f)) continue;
                            // (Dizzy Heights: onto or off a turntable, a jump and a dive on the level or a little up, up to 6 m:
                            // landing well in from the rim, where the disc goes slower, instead of right on its fast edge)
                            bool spinJ = m.SpinOf != null && (m.SpinOf[a] > 0 || m.SpinOf[b] > 0);
                            if (glen > 6.01f && glen <= 8.01f && dh > (m.LevelLeaps || spinJ ? 0.5f : -0.4f)) continue;   // (3-4 m: only going down, or level where allowed)
                            if (glen > 8.01f && dh > (m.BigJumps && glen <= 13.1f ? 0.3f : spinJ && glen <= 12.01f ? 0.5f : -0.2f)) continue;   // (4-8 m: a jump and a dive, only going down; up to 5.3 m spot to spot on the level where allowed)
                            // (and only from flat enough ground: the game won't let you dive if the last thing you stood on
                            // was steeper than the bean's slope limit, e.g. the bevelled lip at the end of Gate Crash's ramp)
                            if (glen > 8.01f && m.Ny[a] < 0.85f) continue;
                            float low = Math.Min(ha, hb) - 0.3f;
                            bool holes = true;
                            // (right after the take-off the jump is already above a lip or a bevelled edge lower than where it
                            // started: those don't block it; further on, only a real hole counts)
                            for (int t = 0; t < pts.Length && holes; t += 2)
                            {
                                float near = (pts[t] * pts[t] + pts[t + 1] * pts[t + 1]) * m.Cell * m.Cell;
                                holes = RaceHole(m, ai + pts[t], aj + pts[t + 1], near <= 1f ? ha - 0.15f : low);
                            }
                            // (a hop over an inflatable wall goes from floor to floor, more than a metre either side of it)
                            if (!holes && !(hops && !float.IsNegativeInfinity(RaceTubeOver(m, ai, aj, pts, Math.Max(ha, hb))))) continue;
                            if (m.NearTube[b] && !m.NearTube[a]) continue;
                            if (dh > -0.1f && RaceSideOn(m, a, b, gdi, gdj)) continue;
                            if (m.WallMask != null)
                            {
                                // (a jump through an invisible wall: one beside where it takes off or lands, or beside a spot it
                                // passes over, facing the way it goes)
                                int sdi = Math.Sign(gdi), sdj = Math.Sign(gdj);
                                if (RaceWallBlocks(m, a, b, sdi, sdj)) continue;
                                bool wallIn = false;
                                for (int t = 0; t < pts.Length && !wallIn; t += 2)
                                {
                                    int ii = ai + pts[t], jj = aj + pts[t + 1];
                                    if (ii < 0 || jj < 0 || ii >= m.W || jj >= m.D) continue;
                                    int cc = jj * m.W + ii;
                                    for (int kk = 0; kk < m.Count[cc]; kk++) if (m.WallMask[m.First[cc] + kk] != 0) { wallIn = true; break; }
                                }
                                if (wallIn) continue;
                            }
                            // Slime Climb's conveyor: got onto at its end, round the corner, never jumped onto across the belt's
                            // edge from the side (where they all piled up, landing on the edge and carried back off it)
                            // Onto the conveyor: only over the seam at its end (a few cm between the round corner and the belt,
                            // a whole 0.5 m spot on the map), along the way it runs, level, walked over like floor; never
                            // a jump onto it from the side.
                            byte seam = 255;
                            if (m.OnConv[b] && !m.OnConv[a])
                            {
                                if (glen > 2.3f || Math.Abs(dh) > 0.5f || !RaceAlongConv(m, gdi, gdj)) continue;
                                seam = 0;
                            }
                            if (RaceOverConveyor(m, ai, aj, pts, Math.Min(ha, hb) - 0.3f)) continue;
                            // Slime Climb's inflatable walls: never jumped over (they're gone round), except by the few pros
                            // who hop the first one (the lowest, ~1.75 m) with a running jump, over its middle (not its taller
                            // end posts), from 1-3 m before it to about as far past it, level or nearly
                            float top = Math.Max(ha, hb), tube = RaceTubeOver(m, ai, aj, pts, top);
                            byte gk = 3;
                            if (!float.IsNegativeInfinity(tube))
                            {
                                if (!hops || tube > m.FirstTube + 1f || tube - Math.Min(ha, hb) > 1.95f || glen > 7.01f || Math.Abs(dh) > 0.6f) continue;
                                gk = 4;
                            }
                            else if (!RaceArcClear(m, ai, aj, pts, top)) continue;
                            if (seam == 0) gk = 0;
                            // (The Whirlygig: a jump costs more the longer it is, so the way crosses between two discs where
                            // they nearly touch, not on a long diagonal 6 m across that some of them came up short on)
                            float jl = glen * m.Cell;
                            float jc = gk == 0 ? (RaceConvSide(m, b) ? 6f : 0f) : gk == 4 ? 2f : m.BigJumps ? 1f + 0.6f * jl * jl : glen > 8.01f ? 4f : 1f;
                            // (landing on a turntable where it goes fast throws you about: it costs by the floor's speed there)
                            if (m.SpinV != null && gk == 3) { if (m.SpinOf[b] > 0) jc += 3f * m.SpinV[b] * m.SpinV[b]; if (m.SpinOf[a] > 0) jc += 1.5f * m.SpinV[a] * m.SpinV[a]; }
                            float nd = db + glen * m.Cell * mul + jc + (m.Pen[b] + fcPenB) * m.Cell;
                            if (nd < f.Dist[a]) { f.Dist[a] = nd; f.Next[a] = b; f.Kind[a] = gk; pq.Enqueue(a, nd); }
                        }
                    }
            }
            return f;
        }

        // every jump offset (in spots) from 1 to 3 m, with the spots its straight line passes over
        private static readonly List<(int di, int dj, float len, int[] pts)> RaceGapOffsets = MakeGapOffsets(8);
        private static List<(int, int, float, int[])> MakeGapOffsets(int r)
        {
            var list = new List<(int, int, float, int[])>();
            var cand = new List<(int, int)>();
            for (int dj = -r; dj <= r; dj++) for (int di = -r; di <= r; di++) cand.Add((di, dj));
            // and the long ones (4.5-7 m, a jump with a dive at the end, only ever going down) in 24 directions
            for (int k = 0; k < 24; k++)
                for (int rr = 9; rr <= 16; rr++)
                {
                    float ang = k * MathF.PI / 12f;
                    var o = ((int)MathF.Round(MathF.Cos(ang) * rr), (int)MathF.Round(MathF.Sin(ang) * rr));
                    if (!cand.Contains(o)) cand.Add(o);
                }
            foreach (var (di, dj) in cand)
                {
                    float len = MathF.Sqrt(di * di + dj * dj);
                    if (len <= 1.5f || len > 16.01f) continue;
                    var pts = new List<int>(); var seen = new HashSet<(int, int)>();
                    int n = (int)MathF.Ceiling(len * 2f);
                    for (int t = 1; t < n; t++)
                    {
                        float f = t / (float)n;
                        int ci = (int)MathF.Round(di * f), cj = (int)MathF.Round(dj * f);
                        if ((ci == 0 && cj == 0) || (ci == di && cj == dj) || !seen.Add((ci, cj))) continue;
                        pts.Add(ci); pts.Add(cj);
                    }
                    list.Add((di, dj, len, pts.ToArray()));
                }
            return list;
        }

        // nothing to stand on at or above 'lowest' in this spot
        private static bool RaceHole(RaceMap m, int i, int j, float lowest)
        {
            if (i < 0 || j < 0 || i >= m.W || j >= m.D) return false;
            int c = j * m.W + i;
            for (int k = 0; k < m.Count[c]; k++) if (m.H[m.First[c] + k] >= lowest) return false;
            return true;
        }

        private static bool RaceSideOk(RaceMap m, int i, int j, float ha, float hb)
        {
            if (i < 0 || j < 0 || i >= m.W || j >= m.D) return false;
            int c = j * m.W + i; float lo = Math.Min(ha, hb) - 0.5f, hi = Math.Max(ha, hb) + 0.4f;
            for (int k = 0; k < m.Count[c]; k++) { float h = m.H[m.First[c] + k]; if (h >= lo && h <= hi) return true; }
            return false;
        }

        private static Vector3 RPos(RaceMap m, int a)
        {
            int c = m.CellOf[a];
            // (V3, not new Vector3: that's a call into the game every time, ~60,000 of them working out the way, 24 Nov)
            return V3(m.X0 + (c % m.W + 0.5f) * m.Cell, m.H[a], m.Z0 + (c / m.W + 0.5f) * m.Cell);
        }

        // the surface we're on (or the highest one under us in the air)
        private static int RaceNodeAt(RaceMap m, Vector3 p)
        {
            int i = Mathf.FloorToInt((p.x - m.X0) / m.Cell), j = Mathf.FloorToInt((p.z - m.Z0) / m.Cell);
            // (the nearest spot about level with the bot, up to a metre to the side, beats one far below it: on the side of a
            // round log, where the map only has its crest, the spot "under" the bot was the conveyor 3 m down, so it
            // planned from down there, turned back and walked off the log)
            int best = -1; float bestScore = float.MaxValue;
            for (int r = 0; r <= 2 && !(best >= 0 && bestScore - (r - 1) * 0.3f < 0.8f); r++)
                for (int dj = -r; dj <= r; dj++)
                    for (int di = -r; di <= r; di++)
                    {
                        if (Math.Max(Math.Abs(di), Math.Abs(dj)) != r) continue;
                        int ci = i + di, cj = j + dj;
                        if (ci < 0 || cj < 0 || ci >= m.W || cj >= m.D) continue;
                        int c = cj * m.W + ci;
                        for (int k = 0; k < m.Count[c]; k++)
                        {
                            int a = m.First[c] + k; float h = m.H[a];
                            if (h > p.y + 0.5f) continue;
                            float score = (p.y - h) + r * 0.3f;
                            if (score < bestScore) { bestScore = score; best = a; }
                        }
                    }
            return best;
        }

        private static int RaceNodeLevel(RaceMap m, Vector3 q, float y, float up, float down)
        {
            int i = Mathf.FloorToInt((q.x - m.X0) / m.Cell), j = Mathf.FloorToInt((q.z - m.Z0) / m.Cell);
            if (i < 0 || j < 0 || i >= m.W || j >= m.D) return -1;
            int c = j * m.W + i, best = -1; float bd = float.MaxValue;
            for (int k = 0; k < m.Count[c]; k++)
            {
                int a = m.First[c] + k; float dh = m.H[a] - y;
                if (dh > up || dh < -down) continue;
                if (Math.Abs(dh) < bd) { bd = Math.Abs(dh); best = a; }
            }
            return best;
        }

        // Up onto a sloping floor over its side (across the way it slopes), not its end: Slime Climb's tiers are ramps with
        // a rim along their sides; the map saw a step or a little hole there and the bots piled up against it (the last
        // ramp up, from the corner at the top of the last pushers) instead of going round onto its end like players do
        private static bool RaceSideOn(RaceMap m, int a, int b, float dx, float dz)
        {
            if (!m.Tubes || m.GradX == null || m.Narrow[b]) return false;
            float gx = m.GradX[b], gz = m.GradZ[b], gl = MathF.Sqrt(gx * gx + gz * gz), dl = MathF.Sqrt(dx * dx + dz * dz);
            if (gl < 0.05f || dl < 0.001f) return false;                     // (flat: no sides to speak of)
            return Math.Abs(gx * dx + gz * dz) / (gl * dl) < 0.5f;
        }

        // Onto a ramp from flat ground near its side edge (within 2.5 m, across the way it slopes): Slime Climb's last ramp
        // up starts right in the corner by the top of the last pushers, and the way squeezed everyone into that corner
        // instead of out round the platform and onto the ramp's end well in from its edges (like the conveyor)
        private static bool RaceSlopeSide(RaceMap m, int a, int b)
        {
            if (!m.Tubes || m.GradX == null || m.Narrow[b]) return false;
            float gx = m.GradX[b], gz = m.GradZ[b], gl = MathF.Sqrt(gx * gx + gz * gz);
            float ax = m.GradX[a], az = m.GradZ[a];
            if (gl < 0.05f || ax * ax + az * az >= 0.0025f) return false;      // (not a ramp, or already on one)
            Vector3 q = RPos(m, b);
            float px = -gz / gl, pz = gx / gl;
            for (int sgn = -1; sgn <= 1; sgn += 2)
                for (float o = 0.5f; o <= 2.51f; o += 0.5f)
                {
                    int c = RaceNodeLevelXZ(m, q.x + px * o * sgn, q.z + pz * o * sgn, q.y, 0.5f, 0.5f);
                    if (c < 0) return true;
                    float cx = m.GradX[c], cz = m.GradZ[c];
                    if (cx * cx + cz * cz < 0.0025f) return true;              // the ramp ends that way
                }
            return false;
        }

        // a different floor (sloping another way, or more/less steeply): crossing from one to the other is over an edge or a
        // rim, even level (the top corner of the last pushers' steep ramp is level with the last ramp's side, rim between)
        private static bool RaceOtherFloor(RaceMap m, int a, int b)
        {
            if (m.GradX == null) return false;
            float dx = m.GradX[a] - m.GradX[b], dz = m.GradZ[a] - m.GradZ[b];
            return dx * dx + dz * dz > 0.0025f || Math.Abs(m.Ny[a] - m.Ny[b]) > 0.03f;
        }

        // a conveyor spot within 2.5 m of the belt's side (across the way it runs, the belt ends there)
        private static bool RaceConvSide(RaceMap m, int a)
        {
            if (m.ConvSize <= 0f) return false;
            Vector3 q = RPos(m, a);
            float px = -m.ConvAz, pz = m.ConvAx;
            for (int sgn = -1; sgn <= 1; sgn += 2)
                for (float o = 0.5f; o <= 2.51f; o += 0.5f)
                {
                    int c = RaceNodeLevelXZ(m, q.x + px * o * sgn, q.z + pz * o * sgn, q.y, 0.6f, 0.6f);
                    if (c < 0 || !m.OnConv[c]) return true;
                }
            return false;
        }

        // The level's conveyor belts and how fast they carry things (it picks up as the round goes on: read it live)
        private static readonly List<(COMMON_ConveyorBelt belt, Bounds area)> _rcBelts = new List<(COMMON_ConveyorBelt, Bounds)>();
        private static float _rcBeltsAt = -1f, _rcBeltLogAt;
        private static Vector3 RaceBeltSteer(Vector3 p, Vector3 move, float now)
        {
            if (_rcBeltsAt < 0f || now - _rcBeltsAt > 10f)
            {
                _rcBeltsAt = now; _rcBelts.Clear();
                try
                {
                    foreach (var cb in UnityEngine.Object.FindObjectsOfType<COMMON_ConveyorBelt>())
                    {
                        if (cb == null || !cb.isActiveAndEnabled) continue;
                        Bounds bb = default; bool any = false;
                        foreach (var c in cb.GetComponentsInChildren<Collider>())
                        {
                            if (c == null || !c.enabled || c.isTrigger) continue;
                            if (!any) { bb = c.bounds; any = true; } else bb.Encapsulate(c.bounds);
                        }
                        if (any) { bb.Expand(new Vector3(0.5f, 3f, 0.5f)); _rcBelts.Add((cb, bb)); }
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[race] conveyor belts: " + e.Message); }
            }
            foreach (var (belt, area) in _rcBelts)
            {
                if (!area.Contains(p)) continue;
                Vector3 vb;
                try { vb = belt.ConveyorVelocity; } catch { return move; }
                vb.y = 0f;
                if (vb.sqrMagnitude < 0.01f) return move;
                float mag = Math.Min(1f, move.magnitude), V = _navRunSpeed;
                Vector3 want = move.normalized * (V * mag), cmd = want - vb; cmd.y = 0f;
                if (now >= _rcBeltLogAt)
                {
                    _rcBeltLogAt = now + 20f;
                    MelonLogger.Msg($"[race] on the conveyor at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): belt carries {vb.magnitude:0.0} m/s ({vb.x:0.0},{vb.z:0.0}); " +
                                    $"wants ({want.x:0.0},{want.z:0.0}), steers ({cmd.normalized.x:0.00},{cmd.normalized.z:0.00})");
                }
                return cmd.sqrMagnitude > 0.0001f ? cmd.normalized * mag : move;
            }
            return move;
        }

        // Which way each conveyor carries you, on the map (per spot: the belt's velocity on the level). Read live; before the
        // round starts they may not be running yet, then from the belt's own speed setting along its forward.
        private static void RaceBeltsForMap(RaceMap m)
        {
            int n = m.H.Length, ns = 0;
            m.BeltVx = new float[n]; m.BeltVz = new float[n];
            try
            {
                foreach (var cb in UnityEngine.Object.FindObjectsOfType<COMMON_ConveyorBelt>())
                {
                    if (cb == null) continue;
                    Vector3 v = cb.ConveyorVelocity; string src = "running";
                    if (v.sqrMagnitude < 0.01f) { v = cb.transform.forward * cb._speed; src = "not running yet: its speed setting"; }
                    v.y = 0f;
                    int here = 0;
                    foreach (var c in cb.GetComponentsInChildren<Collider>())
                    {
                        if (c == null || !c.enabled || c.isTrigger) continue;
                        var bb = c.bounds;
                        for (int a = 0; a < n; a++)
                        {
                            Vector3 q = RPos(m, a);
                            if (q.x < bb.min.x + 0.1f || q.x > bb.max.x - 0.1f || q.z < bb.min.z + 0.1f || q.z > bb.max.z - 0.1f || q.y < bb.min.y - 0.3f || q.y > bb.max.y + 0.3f) continue;
                            m.BeltVx[a] = v.x; m.BeltVz[a] = v.z; here++;
                        }
                    }
                    ns += here;
                    Vector3 cp = cb.transform.position;
                    // each row's belt from side to side (Fruit Chute's lanes: their middles move in where it narrows)
                    m.RowMinX = new float[m.D]; m.RowMaxX = new float[m.D];
                    Array.Fill(m.RowMinX, float.PositiveInfinity); Array.Fill(m.RowMaxX, float.NegativeInfinity);
                    for (int a = 0; a < n; a++)
                    {
                        if (m.BeltVx[a] == 0f && m.BeltVz[a] == 0f) continue;
                        int ca = m.CellOf[a], ja = ca / m.W; float xa = m.X0 + (ca % m.W + 0.5f) * m.Cell;
                        if (xa < m.RowMinX[ja]) m.RowMinX[ja] = xa;
                        if (xa > m.RowMaxX[ja]) m.RowMaxX[ja] = xa;
                    }
                    MelonLogger.Msg($"[race] conveyor at ({cp.x:0.0},{cp.y:0.0},{cp.z:0.0}) carries ({v.x:0.0},{v.z:0.0}) m/s ({src}), " +
                                    $"{(Vector3.Dot(v, m.Axis) < -0.3f ? "back down the course: the way keeps off it" : Vector3.Dot(v, m.Axis) > 0.3f ? "up the course: the way takes it" : "across")}, {here} spots");
                }
            }
            catch (Exception e) { MelonLogger.Warning("[race] conveyors on the map: " + e.Message); }
        }

        // a step in this direction runs along the conveyor (onto its end), not across its side
        private static bool RaceAlongConv(RaceMap m, float dx, float dz)
        {
            if (m.ConvSize <= 0f) return true;
            float l = MathF.Sqrt(dx * dx + dz * dz);
            return l < 0.001f || Math.Abs(dx * m.ConvAx + dz * m.ConvAz) / l >= 0.9f;
        }

        // can a bean run straight from p to q on the map (no wall, no drop, no step on the way, not onto a conveyor's side)?
        private static bool RaceLineOk(RaceMap m, Vector3 p, Vector3 q)
        {
            float x0 = p.x, z0 = p.z, dx = q.x - x0, dz = q.z - z0;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 0.01f) return true;
            int n = (int)MathF.Ceiling(len / (m.Cell * 0.9f));
            float h = p.y; int prev = -1;
            bool along = RaceAlongConv(m, dx, dz);
            for (int k = 1; k <= n; k++)
            {
                float f = k / (float)n;
                int a = RaceNodeLevelXZ(m, x0 + dx * f, z0 + dz * f, h, 0.4f, 0.7f);
                if (a < 0) return false;
                if (!along && m.OnConv != null && m.OnConv[a] && prev >= 0 && !m.OnConv[prev]) return false;
                // (and not through an invisible wall: the bots carried back down Fall Mountain's top conveyor aimed for the
                // purple platform beside it, straight through its wall, and stood against it)
                if (prev >= 0 && prev != a && m.WallMask != null)
                {
                    int pc = m.CellOf[prev], ac = m.CellOf[a];
                    int ddi = ac % m.W - pc % m.W, ddj = ac / m.W - pc / m.W;
                    if (RaceWallBlocks(m, prev, a, Math.Sign(ddi), Math.Sign(ddj))) return false;
                }
                h = m.H[a]; prev = a;
            }
            return true;
        }

        private static int RaceNodeLevelXZ(RaceMap m, float x, float z, float y, float up, float down)
        {
            int i = (int)MathF.Floor((x - m.X0) / m.Cell), j = (int)MathF.Floor((z - m.Z0) / m.Cell);
            if (i < 0 || j < 0 || i >= m.W || j >= m.D) return -1;
            int c = j * m.W + i, best = -1; float bd = float.MaxValue;
            for (int k = 0; k < m.Count[c]; k++)
            {
                int a = m.First[c] + k; float dh = m.H[a] - y;
                if (dh > up || dh < -down) continue;
                if (Math.Abs(dh) < bd) { bd = Math.Abs(dh); best = a; }
            }
            return best;
        }

        // ---------------------------------------------------------------- moving obstacles

        private static void RaceAddHaz(Collider c)
        {
            foreach (var o in _rcHaz) if (o.C == c) return;
            bool pend = false; try { pend = c.GetComponentInParent<COMMON_Pendulum>() != null; } catch { }
            string name = c.gameObject.name; try { var t = c.transform.parent; if (t != null) name = t.name + "/" + name; } catch { }
            var h = new RaceHaz { C = c, Name = name, Pendulum = pend };
            if (!pend)
            {
                try { h.Plat = c.GetComponentInParent<COMMON_MovingPlatform>(); } catch { h.Plat = null; }
                if (h.Plat == null)
                {
                    try
                    {
                        var rot = c.GetComponentInParent<COMMON_Rotator>();
                        if (rot != null) { h.Rot = true; h.RotT = rot.transform; var tp = h.RotT.position; h.RotPx = tp.x; h.RotPz = tp.z; if (RaceSegRound || RaceSpinRound) RaceSegInit(h, c); if (RaceSpinRound && h.Seg) RaceSegUpright(h); }
                    }
                    catch { h.Rot = false; }
                }
            }
            _rcHaz.Add(h);
        }

        // once per physics step: where every moving obstacle is, how fast it goes, and how the pendulums swing
        private static void RaceHazTick()
        {
            float t = Time.fixedTime;
            if (t == _rcHazStep) return;
            _rcHazStep = t;
            float now = Time.realtimeSinceStartup;
            RaceSpinTick(t, now);
            foreach (var h in _rcHaz)
            {
                try
                {
                    if (h.C == null) continue;
                    h.B = h.C.bounds; h.Pos = h.B.center;
                    if (h.PrevT < 0f) { h.Prev = h.Pos; h.PrevT = t; h.C0 = h.Pos; h.FirstAt = now; continue; }
                    float dt = t - h.PrevT;
                    if (dt <= 0f) continue;
                    Vector3 v = (h.Pos - h.Prev) / dt;
                    h.Vel = Vector3.Lerp(h.Vel, v, 0.5f);
                    h.Prev = h.Pos; h.PrevT = t;
                    Vector3 vh = h.Vel; vh.y = 0f;
                    if (vh.magnitude > 0.3f || Math.Abs(h.Vel.y) > 0.3f) h.Moved = true;      // (doors move up and down)
                    if (h.Plat != null) { RacePlatRead(h); continue; }
                    if (h.Seg) { RaceSegRead(h, dt); continue; }
                    if (h.Rot) { RaceRotRead(h, dt); continue; }
                    if (!h.Pendulum) continue;
                    // the swing: which way (horizontally), how far each side, how fast it comes round
                    if (vh.magnitude > 2f)
                    {
                        Vector3 ax = vh.normalized;
                        if (h.Axis.sqrMagnitude < 0.5f) h.Axis = ax;
                        else { if (Vector3.Dot(ax, h.Axis) < 0f) ax = -ax; h.Axis = Vector3.Lerp(h.Axis, ax, 0.05f).normalized; }
                    }
                    if (h.Axis.sqrMagnitude < 0.5f) continue;
                    float sNow = Vector3.Dot(h.Pos - h.C0, h.Axis);
                    // (the edges of the swing decay slowly, so a swing that gets smaller is noticed)
                    float decay = 0.15f * dt;
                    if (h.MaxS > h.MinS) { h.MaxS -= decay; h.MinS += decay; }
                    h.MaxS = Math.Max(h.MaxS, sNow); h.MinS = Math.Min(h.MinS, sNow);
                    float A = (h.MaxS - h.MinS) * 0.5f, x = sNow - (h.MaxS + h.MinS) * 0.5f, vs = Vector3.Dot(h.Vel, h.Axis);
                    if (A > 1f && Math.Abs(x) < A * 0.7f && now - h.FirstAt > 2f)
                    {
                        float w = Math.Abs(vs) / Mathf.Sqrt(A * A - x * x);
                        if (w > 0.2f && w < 5f) { h.Omega = h.OmegaN == 0 ? w : Mathf.Lerp(h.Omega, w, 0.08f); h.OmegaN++; }
                    }
                }
                catch { }
            }
            foreach (var h in _rcHaz) { try { RacePredict(h); } catch { h.Avoid = false; } }
            try { RaceGateTick(now); } catch (Exception e) { MelonLogger.Warning("[race] sliding walls: " + e.Message); }
            // (RaceFanPenalties, working the way out again once the fans turn, took 25 s: the fans go on the map from the start
            // instead, in RacePenalties: they all turn about their own "up", so that's known before they move)
            // (12 s after it starts watching; on The Whirlygig 4 s after GO: nothing there turns until the round starts)
            if (_rcHazLogAt < 0f && _rcHaz.Count > 0)
            {
                if (!_rcSegOn) _rcHazLogAt = now + 12f;
                else if (Round.Running && Round.GoTime > 0f) _rcHazLogAt = Math.Max(now, Round.GoTime + 4f);
            }
            if (_rcHazLogAt > 0f && now >= _rcHazLogAt)
            {
                _rcHazLogAt = 0f;
                var sb = new System.Text.StringBuilder("[race] moving obstacles after a few seconds of watching:");
                foreach (var h in _rcHaz)
                {
                    if (h.C == null || h.B.size.y > 8f && !h.Moved) continue;
                    Vector3 vh = h.Vel; vh.y = 0f;
                    sb.Append($"\n    {h.Name} at ({h.Pos.x:0.0},{h.Pos.y:0.0},{h.Pos.z:0.0}) size ({h.B.size.x:0.0},{h.B.size.y:0.0},{h.B.size.z:0.0})" +
                              (h.Moved ? $" moving {vh.magnitude:0.0} m/s" : " NOT moving"));
                    if (h.Pendulum) sb.Append($", swings ({h.Axis.x:0.00},{h.Axis.z:0.00}) {(h.MaxS - h.MinS) * 0.5f:0.0} m each side, {h.Omega:0.00} rad/s ({h.OmegaN} readings)");
                    else if (h.PlatOk)
                    {
                        float travel = MathF.Sqrt((h.PlEx - h.PlSx) * (h.PlEx - h.PlSx) + (h.PlEz - h.PlSz) * (h.PlEz - h.PlSz));
                        sb.Append($", slides {travel:0.0} m ({(h.PlEx - h.PlSx) / Math.Max(0.01f, travel):0.00},{(h.PlEz - h.PlSz) / Math.Max(0.01f, travel):0.00}) " +
                                  $"in {h.PlDur:0.0} s, stops {h.PlEd:0.0}/{h.PlSd:0.0} s{(h.PlRep ? "" : ", once")}{(h.Avoid ? "" : " (not dodged)")}");
                    }
                    else if (h.Seg)
                    {
                        float tilt = Mathf.Acos(Math.Min(1f, Math.Abs(h.SegAxY))) * Mathf.Rad2Deg;
                        sb.Append(h.SegN < 5 ? ", a spinning bar, NOT seen turning yet" :
                                  $", a spinning bar {h.SegLen + 2f * h.SegR:0.0} m long, {h.SegR * 2f:0.0} m thick, turns {h.SegW * Mathf.Rad2Deg:0} deg/s about " +
                                  $"({h.SegAxX:0.00},{h.SegAxY:0.00},{h.SegAxZ:0.00}) ({(tilt < 20f ? "flat, like a sweeper" : tilt > 70f ? "upright, like a fan" : $"{tilt:0} deg off upright")}), " +
                                  $"{(h.SegLow ? $"low ({h.SegTop - h.SegBot:0.0} m tall): jumped over" : $"y {h.SegBot:0.0}..{h.SegTop:0.0}")}");
                    }
                    else if (h.Rot) sb.Append(h.RotTilted ? ", spins (not flat: dodged as if it slid)" : $", spins {h.RotW:0.00} rad/s, {h.RotR:0.0} m from its pivot ({h.RotN} readings)");
                }
                MelonLogger.Msg(sb.ToString());
            }
            // the conveyor belts, 5 s into the round: which way they carry you and how fast (for working out how to treat them)
            if (!_rcBeltSummary && Round.Running && now >= Round.GoTime + 5f && _rm != null)
            {
                _rcBeltSummary = true;
                try
                {
                    foreach (var cb in UnityEngine.Object.FindObjectsOfType<COMMON_ConveyorBelt>())
                    {
                        if (cb == null) continue;
                        Vector3 v = cb.ConveyorVelocity, cp = cb.transform.position;
                        MelonLogger.Msg($"[race] conveyor '{cb.gameObject.name}' at ({cp.x:0.0},{cp.y:0.0},{cp.z:0.0}) carries ({v.x:0.0},{v.y:0.0},{v.z:0.0}) m/s " +
                                        $"({(Vector3.Dot(v, _rm != null ? _rm.Axis : Vector3.forward) < -0.3f ? "BACK down the course" : Vector3.Dot(v, _rm != null ? _rm.Axis : Vector3.forward) > 0.3f ? "on up the course" : "across it")})");
                    }
                }
                catch (Exception e) { MelonLogger.Warning("[race] conveyor log: " + e.Message); }
            }
        }

        // ---------------------------------------------------------------- sliding walls ("gates")
        //
        // A line of walls that slide across the course (Hit Parade's brick walls) opens and closes in turns: the middle,
        // then the sides. Every 0.2 s the server checks, every 50 cm along the line, whether a bean fits through right
        // now, and keeps a running share of how often each bit is open. The bots use that like players do: pick the gap
        // that's big and often open (mostly the middle), go stand in front of it, and the moment it opens, run through.

        private class RaceGate
        {
            public float Along, Y, Lat0; public int N; public string Name = "";
            public float[] Open; public bool[] Now; public float NextSample; public int Samples;
            public readonly List<(float lo, float hi, float mean, float nowW)> Regions = new List<(float, float, float, float)>();
            // every spot along the line: when it last opened and shut, how long a whole open-shut turn takes there and
            // how long it stays open (the doors and walls run on fixed timers, so this predicts the next opening)
            public float[] OpenedAt, ClosedAt, Period, OpenDur; public int[] Floor, EverOpen; public float LastNear;
        }
        private static readonly List<RaceGate> _rcGates = new List<RaceGate>();
        private static bool _rcGatesBuilt; private static float _rcGatesTry, _rcGateLogAt;
        private const float GateBin = 0.5f;

        private static void RaceGateTick(float now)
        {
            var m = _rm;
            if (m == null || !m.Ready) return;
            if (!_rcGatesBuilt)
            {
                if (now < _rcGatesTry) return;
                _rcGatesTry = now + 1f;
                // the moving things, by what moves them together
                var parts = new Dictionary<int, (Bounds u, List<RaceHaz> hs)>();
                foreach (var h in _rcHaz)
                {
                    // (not the spinning hammers: they're dodged as they come round, not waited out like a door; as
                    // "doors" the bots stood at the line for a gap that never comes the way a door's does, or walked in)
                    if (h.C == null || h.Pendulum || h.Rot) continue;
                    Rigidbody rb = null; try { rb = h.C.attachedRigidbody; } catch { }
                    if (rb == null) continue;
                    int key = rb.GetInstanceID();
                    if (parts.TryGetValue(key, out var e)) { e.u.Encapsulate(h.B); e.hs.Add(h); parts[key] = e; }
                    else parts[key] = (h.B, new List<RaceHaz> { h });
                }
                // (not waiting for them to move: the walls start late, after the poles, and waiting for "anything moved"
                // made the first try see the walls standing still and give up on them for good)
                _rcGatesBuilt = true;
                // A wall line: moving parts at least 3 m wide across the course and thin along it (a sliding wall, a door
                // that lifts or rises out of the floor), lined up across the course, 6 m or more of them together.
                // (Gate Crash has a row of separate doors, Hit Parade two long walls; thin poles never count.)
                var lines = new List<(float along, float y, float top, float across, List<(Bounds u, List<RaceHaz> hs)> ps)>();
                foreach (var e in parts.Values)
                {
                    float across = e.u.size.x * Math.Abs(m.Right.x) + e.u.size.z * Math.Abs(m.Right.z);
                    float deep = e.u.size.x * Math.Abs(m.Axis.x) + e.u.size.z * Math.Abs(m.Axis.z);
                    if (across < 3f || deep > 3f) continue;
                    float al = Vector3.Dot(e.u.center, m.Axis);
                    int li = lines.FindIndex(l => Math.Abs(l.along - al) < 2.5f && Math.Abs(l.y - e.u.min.y) < 2f);
                    if (li < 0) lines.Add((al, e.u.min.y, e.u.max.y, across, new List<(Bounds, List<RaceHaz>)> { e }));
                    else { var l = lines[li]; l.ps.Add(e); lines[li] = (l.along, l.y, Math.Max(l.top, e.u.max.y), l.across + across, l.ps); }
                }
                lines.RemoveAll(l => l.across < 6f);
                // across the whole course there
                float latMin = float.MaxValue, latMax = float.MinValue;
                foreach (var cx in new[] { m.X0, m.X0 + m.W * m.Cell })
                    foreach (var cz in new[] { m.Z0, m.Z0 + m.D * m.Cell })
                    { float l = cx * m.Right.x + cz * m.Right.z; latMin = Math.Min(latMin, l); latMax = Math.Max(latMax, l); }
                foreach (var l in lines)
                {
                    var g = new RaceGate { Y = l.y, Lat0 = latMin };
                    float al = 0f; foreach (var e in l.ps) { al += Vector3.Dot(e.u.center, m.Axis); foreach (var h in e.hs) { h.Gate = true; g.Name = h.Name; } }
                    g.Along = al / l.ps.Count;
                    // the floor there (the parts may rest below it, like doors that rise out of the floor): the most
                    // common standing height on the line within the parts' height range
                    var hs = new List<float>();
                    float mid = (l.y + l.top) * 0.5f;
                    for (float lat = latMin; lat <= latMax; lat += 1f)
                    {
                        Vector3 q = m.Axis * g.Along + m.Right * lat;
                        int a = RaceNodeLevelXZ(m, q.x, q.z, mid, l.top + 1f - mid, mid - (l.y - 1f));
                        if (a >= 0 && !float.IsInfinity(m.Field.Dist[a])) hs.Add(m.H[a]);
                    }
                    if (hs.Count > 0) { hs.Sort(); g.Y = hs[hs.Count / 2]; }
                    g.N = Mathf.CeilToInt((latMax - latMin) / GateBin);
                    g.Open = new float[g.N]; g.Now = new bool[g.N];
                    g.OpenedAt = new float[g.N]; g.ClosedAt = new float[g.N]; g.Period = new float[g.N]; g.OpenDur = new float[g.N];
                    g.Floor = new int[g.N]; g.EverOpen = new int[g.N];
                    for (int i = 0; i < g.N; i++) g.Open[i] = 0.5f;
                    _rcGates.Add(g);
                    MelonLogger.Msg($"[race] moving walls/doors across the course {g.Along:0.0} m along it (floor y {g.Y:0.0}): {l.ps.Count} moving part(s), e.g. '{g.Name}'");
                }
                MelonLogger.Msg($"[race] {parts.Count} moving thing(s) looked at for sliding walls, {_rcGates.Count} wall line(s) found");
                return;
            }
            foreach (var g in _rcGates)
            {
                if (now < g.NextSample) continue;
                g.NextSample = now + (now - g.LastNear < 1f ? 0.1f : 0.3f); g.Samples++;   // (finer while someone's coming up to it)
                float k = g.Samples < 10 ? 0.3f : 0.03f;          // (settle fast at first, then a few seconds' memory)
                for (int i = 0; i < g.N; i++)
                {
                    float lat = g.Lat0 + (i + 0.5f) * GateBin;
                    Vector3 q = m.Axis * g.Along + m.Right * lat; q.y = g.Y;
                    int a = RaceNodeLevel(m, q, g.Y, 0.8f, 0.8f);
                    bool open = false;
                    if (a >= 0 && !float.IsInfinity(m.Field.Dist[a]))
                    {
                        // (from 40 cm up: Gate Crash's last doors rest with their tops a hair above the floor, and a test
                        // that started lower saw them as shut all the time)
                        float fy = m.H[a]; open = true; g.Floor[i] = 1;
                        foreach (var c in Physics.OverlapCapsule(new Vector3(q.x, fy + 0.75f, q.z), new Vector3(q.x, fy + 1.6f, q.z), 0.35f, RaceMask(), QueryTriggerInteraction.Ignore))
                            if (c != null && RaceClass(c) != 1) { open = false; break; }
                    }
                    bool was = g.Now[i];
                    g.Now[i] = open;
                    if (open) g.EverOpen[i] = 1;
                    g.Open[i] = a < 0 ? 0f : g.Open[i] + ((open ? 1f : 0f) - g.Open[i]) * k;
                    if (g.Samples > 1 && open != was)
                    {
                        if (open)
                        {
                            if (g.OpenedAt[i] > 0f) { float per = now - g.OpenedAt[i]; if (per > 0.8f && per < 30f) g.Period[i] = g.Period[i] <= 0f ? per : g.Period[i] + (per - g.Period[i]) * 0.3f; }
                            g.OpenedAt[i] = now;
                        }
                        else
                        {
                            if (g.OpenedAt[i] > 0f) { float dur = now - g.OpenedAt[i]; if (dur > 0.1f && dur < 30f) g.OpenDur[i] = g.OpenDur[i] <= 0f ? dur : g.OpenDur[i] + (dur - g.OpenDur[i]) * 0.3f; }
                            g.ClosedAt[i] = now;
                        }
                    }
                }
                g.Regions.Clear();
                int i0 = -1;
                for (int i = 0; i <= g.N; i++)
                {
                    bool inR = i < g.N && g.Open[i] >= 0.1f;          // (Gate Crash's last doors are open only ~17% of the time)
                    if (inR && i0 < 0) i0 = i;
                    if (!inR && i0 >= 0)
                    {
                        float mean = 0f, nowW = 0f;
                        for (int t = i0; t < i; t++) { mean += g.Open[t]; if (g.Now[t]) nowW += GateBin; }
                        float lo = g.Lat0 + i0 * GateBin, hi = g.Lat0 + i * GateBin;
                        if (hi - lo >= 1.2f) g.Regions.Add((lo, hi, mean / (i - i0), nowW));
                        i0 = -1;
                    }
                }
            }
            if (_rcGates.Count > 0 && _rcGateLogAt >= 0f && now >= _rcGateLogAt)
            {
                if (_rcGateLogAt == 0f) { _rcGateLogAt = now + 15f; return; }
                _rcGateLogAt = -1f;
                foreach (var g in _rcGates)
                {
                    var sb = new System.Text.StringBuilder($"[race] the moving walls/doors at {g.Along:0.0}: gaps (across the course, how often open, every how many s):");
                    foreach (var r in g.Regions)
                    {
                        int ci = Math.Clamp((int)(((r.lo + r.hi) * 0.5f - g.Lat0) / GateBin), 0, g.N - 1);
                        sb.Append($" [{r.lo:0.0}..{r.hi:0.0} m, {r.mean * 100f:0}%, {(g.Period[ci] > 0f ? $"{g.Period[ci]:0.0} s" : "?")}]");
                    }
                    {
                        int fl = 0, ev = 0; for (int i = 0; i < g.N; i++) { fl += g.Floor[i]; ev += g.EverOpen[i]; }
                        sb.Append((g.Regions.Count == 0 ? " NONE" : "") + $" ({fl} of {g.N} spots along it have floor, {ev} were ever open)");
                    }
                    MelonLogger.Msg(sb.ToString());
                }
            }
        }

        private static RaceGate RaceGateAhead(RaceMap m, Vector3 p)
        {
            RaceGate best = null; float bd = float.MaxValue;
            float al = Vector3.Dot(p, m.Axis);
            foreach (var g in _rcGates)
            {
                float d = g.Along - al;
                if (d > -1f && d < 40f && Math.Abs(p.y - g.Y) < 5f) g.LastNear = Time.realtimeSinceStartup;
                if (d < -0.4f || d > 14f || Math.Abs(p.y - g.Y) > 3.5f || g.Regions.Count == 0) continue;
                if (d < bd) { bd = d; best = g; }
            }
            return best;
        }

        private static bool GateNowOpen(RaceGate g, float lat, float half)
        {
            int i0 = Mathf.FloorToInt((lat - half - g.Lat0) / GateBin), i1 = Mathf.FloorToInt((lat + half - g.Lat0) / GateBin);
            if (i0 < 0 || i1 >= g.N) return false;
            for (int i = i0; i <= i1; i++) if (!g.Now[i]) return false;
            return true;
        }

        // What a stretch of the line will do: open now?, in how long it shuts (if open), in how long it opens (if shut).
        // NaN = its timing isn't known yet. (All the spots across the stretch must be open for a bean to get through.)
        private static void GatePredict(RaceGate g, float lat, float half, float now, out bool openNow, out float tClose, out float tOpen)
        {
            openNow = true; tClose = float.PositiveInfinity; tOpen = 0f;
            int i0 = Mathf.FloorToInt((lat - half - g.Lat0) / GateBin), i1 = Mathf.FloorToInt((lat + half - g.Lat0) / GateBin);
            if (i0 < 0 || i1 >= g.N) { openNow = false; tClose = 0f; tOpen = float.NaN; return; }
            for (int i = i0; i <= i1; i++)
            {
                float per = g.Period[i], dur = g.OpenDur[i];
                if (g.Now[i])
                {
                    float c = dur > 0f ? g.OpenedAt[i] + dur - now : float.NaN;
                    if (float.IsNaN(c)) tClose = float.NaN; else if (!float.IsNaN(tClose)) tClose = Math.Min(tClose, Math.Max(0f, c));
                }
                else
                {
                    openNow = false;
                    if (per <= 0f || float.IsNaN(tOpen)) { tOpen = float.NaN; continue; }
                    float o = g.OpenedAt[i] + per - now;
                    while (o < 0f) o += per;                       // (missed a turn: the next one)
                    tOpen = Math.Max(tOpen, o);
                }
            }
            if (openNow) tOpen = 0f;
        }

        // Where to go at a line of moving walls or doors, and whether to jump and dive through one that's shutting.
        // True = holding for the gap to open (not stuck).
        //   pro      knows the doors' timing: picks the gap it'll get through soonest counting the run there, and times
        //            the run so it arrives as the gap opens instead of stopping in front of it
        //   amateur  the same, but its sense of the timing is a bit off, and it picks less carefully
        //   noob     goes for any gap and waits until it sees it open
        private static bool RaceGateAim(RcState s, RaceMap m, RaceGate g, Vector3 p, float now, float speed, out Vector3 aim, out bool squeeze, out bool use, bool checkLos = true)
        {
            squeeze = false; use = true;
            float myLat = Vector3.Dot(p, m.Right), myAl = Vector3.Dot(p, m.Axis), dA = Math.Max(0f, g.Along - myAl);
            bool predicts = s.Skill != Noob;
            if (s.GateRef != g || now >= s.GateRechoose)
            {
                s.GateRef = g;
                s.GateRechoose = now + (s.Skill == Pro ? 0.6f : s.Skill == Amateur ? 1.5f : 2f + (float)_rng.NextDouble() * 2f);
                s.GatePredErr = s.Skill == Amateur ? ((float)_rng.NextDouble() - 0.5f) * 0.8f : 0f;
                float best = float.MaxValue; float bl = myLat, blo = myLat - 1f, bhi = myLat + 1f;
                int pick = s.Skill == Noob ? _rng.Next(g.Regions.Count) : -1, ri = -1;
                bool any = false;
                foreach (var r in g.Regions)
                {
                    ri++;
                    // (only gaps we can run straight to: there are fixed walls between some of Gate Crash's doors)
                    float tl = Math.Clamp(myLat, r.lo + 0.7f, Math.Max(r.lo + 0.7f, r.hi - 0.7f));
                    if (checkLos && !RaceLineOk(m, p, At(tl, g.Along - 1.1f))) { if (ri == pick) pick = -2; continue; }
                    if (pick >= 0) { if (ri == pick) { bl = (r.lo + r.hi) * 0.5f; blo = r.lo; bhi = r.hi; any = true; } continue; }
                    // the nearest point of the gap (with room for a bean), the run there, and the wait once there
                    float run = MathF.Sqrt(dA * dA + (tl - myLat) * (tl - myLat)) / speed;
                    GatePredict(g, tl, 0.5f, now, out bool on, out float tc, out float to);
                    float wait;
                    if (on && (float.IsNaN(tc) || tc > run + 0.25f)) wait = 0f;
                    else if (!float.IsNaN(to) && !on) wait = Math.Max(0f, to + s.GatePredErr - run);
                    else wait = (1f - r.mean) * 3f;                // (don't know its timing yet)
                    float score = run + wait + (s.Skill == Amateur ? (float)_rng.NextDouble() * 0.8f : 0f) + (s.GateGreedy && on ? -0.5f : 0f);
                    if (score < best) { best = score; bl = tl; blo = r.lo; bhi = r.hi; any = true; }
                }
                if (!any)
                {
                    // no gap we can run straight to from here: follow the way for now and look again shortly
                    s.GateRef = null; use = false; aim = p;
                    return false;
                }
                s.GateLat = pick >= 0 ? bl + ((float)_rng.NextDouble() * 2f - 1f) * Math.Max(0f, (bhi - blo) * 0.5f - 0.8f) : bl;
                s.GateHalf = (bhi - blo) * 0.5f;
            }
            Vector3 At(float lat, float al) { Vector3 q = m.Right * lat + m.Axis * al; q.y = p.y; return q; }
            float lateral = s.GateLat - myLat, dist = MathF.Sqrt(dA * dA + lateral * lateral), arrive = dist / speed;
            GatePredict(g, s.GateLat, 0.5f, now, out bool openT, out float tCloseT, out float tOpenT);
            bool hereOpen = GateNowOpen(g, myLat, 0.5f) && Math.Abs(lateral) < s.GateHalf + 0.3f;

            // right at it and it's open: through, and if it's about to shut on us, jump and dive through
            if (hereOpen && dA < 3f)
            {
                aim = At(myLat + lateral * 0.3f, g.Along + 3f); s.Doing = "gate-go";
                GatePredict(g, myLat, 0.5f, now, out _, out float tc, out _);
                if (!float.IsNaN(tc) && tc < dA / speed + 0.45f) squeeze = true;
                return false;
            }
            if (openT)
            {
                // open now: go, unless (if we can tell) it'll shut before we get there
                bool inTime = float.IsNaN(tCloseT) || tCloseT > arrive + 0.1f || !predicts;
                if (inTime || s.Skill == Amateur && _rng.NextDouble() < 0.3)
                {
                    aim = At(s.GateLat, g.Along + 2.5f); s.Doing = "gate-run";
                    if (dA < 3f && !float.IsNaN(tCloseT) && tCloseT < arrive + 0.45f) squeeze = true;
                    return false;
                }
            }
            else if (predicts && !float.IsNaN(tOpenT))
            {
                // shut now, but we know when it opens: run so we get there as it does (a pro even a touch early)
                float lead = s.Skill == Pro ? 0.15f : 0f;
                if (tOpenT + s.GatePredErr - lead <= arrive)
                {
                    aim = At(s.GateLat, g.Along + 2.5f); s.Doing = "gate-time";
                    return false;
                }
            }
            aim = At(s.GateLat, g.Along - 1.1f); s.Doing = "gate-wait";
            return true;
        }

        // A jump over a hole that lands at a row of doors: pick the door like any other row, then go for the jump only if
        // that door will be open when we land (run-up + flight), otherwise hold back a few metres from the edge, lined up
        // with it, and set off when the timing's right. True = holding.
        private static bool RaceGateLeap(RcState s, RaceMap m, RaceGate g, Vector3 p, float now, float speed, float curSpeed, out Vector3 aim)
        {
            Vector3 a0 = RPos(m, s.ClimbFrom), a1 = RPos(m, s.ClimbTo);
            float takeAl = Vector3.Dot(a0, m.Axis), landAl = Vector3.Dot(a1, m.Axis), myAl = Vector3.Dot(p, m.Axis), myLat = Vector3.Dot(p, m.Right);
            // pick the door (while still well back: from 6 m before the edge on, it's settled, no more changing sides)
            if (myAl < takeAl - 6f || s.GateRef != g)
                RaceGateAim(s, m, g, p, now, speed, out _, out _, out _, false);   // (the hole's in the way: no straight-line check)
            else s.GateRechoose = now + 5f;
            Vector3 At(float lat, float al) { Vector3 q = m.Right * lat + m.Axis * al; q.y = p.y; return q; }
            if (now < s.LeapGoUntil)                                        // already set off: no second thoughts
            {
                aim = At(s.GateLat, landAl + 1.5f); s.Doing = "gate-leap";
                return false;
            }
            float tTake = Math.Max(0f, takeAl - myAl) / speed + (curSpeed < 4f ? 0.25f : 0f);
            float tArrive = tTake + (landAl - takeAl) / speed + 0.15f + Math.Max(0f, g.Along - landAl) / speed;
            GatePredict(g, s.GateLat, 0.5f, now, out bool on, out float tc, out float to);
            bool go;
            if (s.Skill == Noob) go = on;                                   // sees it open and goes (usually too late)
            else if (on) go = float.IsNaN(tc) || tc > tArrive + 0.15f;
            else go = !float.IsNaN(to) && to + s.GatePredErr - (s.Skill == Pro ? 0.1f : 0f) <= tArrive;
            bool lined = Math.Abs(myLat - s.GateLat) < 1f;                  // (a jump at an angle is longer: line up first)
            if ((go && lined) || myAl > takeAl - 0.5f)                      // (or too close to stop now: commit)
            {
                s.LeapGoUntil = now + 1.5f;
                aim = At(s.GateLat, landAl + 1.5f); s.Doing = "gate-leap";
                return false;
            }
            s.HoldLeap = true;
            aim = At(s.GateLat, takeAl - 4f); s.Doing = "gate-wait";        // (far enough back to get up to speed)
            return true;
        }

        // the first long jumps of a round, with what came of them (did the dive happen, did it land)
        private static int _rcLeapLogs;
        private static void RaceLeapLog(Bot b, RcState s, RaceMap m, Vector3 p, Vector3 a0, Vector3 a1, float now)
        {
            if (_rcLeapLogs >= 12) return;
            _rcLeapLogs++;
            string slope = "?", lim = "?";
            try { lim = $"{b.Fgcc.Data.maxSlopeIncline:0}"; } catch { }
            try { var nrm = b.Fgcc._lastSurfaceNormal; slope = $"{Vector3.Angle(Vector3.up, nrm):0}"; } catch { }
            MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} jumps the {HorizDist(a0, a1):0.0} m hole from ({p.x:0.0},{p.y:0.0},{p.z:0.0}), " +
                            $"ground there {slope}° (dive allowed up to {lim}°), aiming for ({a1.x:0.0},{a1.y:0.0},{a1.z:0.0})");
            s.LeapLogAt = now; s.LeapLogged = true;
        }

        // where an obstacle's middle will be over the next 1.2 s (plain numbers: this runs for every obstacle every step)
        private static void RacePredict(RaceHaz h)
        {
            if (h.Seg) { h.Avoid = false; return; }           // (followed as a spinning bar instead: RaceSegRead)
            if (h.LogRoll) { h.Avoid = false; return; }       // (Fruit Chute's log spans the chute: jumped, RaceLogJump)
            float big = Math.Max(h.B.size.x, h.B.size.z);
            float slide = h.PlatOk ? MathF.Sqrt((h.PlEx - h.PlSx) * (h.PlEx - h.PlSx) + (h.PlEz - h.PlSz) * (h.PlEz - h.PlSz)) : 0f;
            // (a long block sliding on a known timetable can be dodged too; anything else that big is a wall line, or scenery)
            h.Avoid = h.C != null && h.Moved && !h.Gate && (big <= 6f || h.Boulder && big <= 10f || slide >= 1f && big <= 20f
                      || RaceFmRound && h.Rot && !h.RotTilted && big <= 9f);   // (Fall Mountain's hammers: their box turns with them, 23 Nov)
            // which way it slides (to tell, where a bot is running, whether it's a lane beside it or a sweep across it)
            if (slide >= 1f) { h.PlTx = (h.PlEx - h.PlSx) / slide; h.PlTz = (h.PlEz - h.PlSz) / slide; } else h.PlTx = h.PlTz = 0f;
            if (!h.Avoid) return;
            Vector3 ext = h.B.extents, mn = h.B.min, mx = h.B.max;
            h.Ex = ext.x; h.Ez = ext.z; h.Y0 = mn.y; h.Y1 = mx.y;
            if (h.PlatOk)
            {
                for (int k = 0; k <= RacePredN; k++)
                {
                    float f = RacePlatFrac(h, k * 0.1f);
                    h.Px[k] = h.PlSx + (h.PlEx - h.PlSx) * f + h.PlOx; h.Pz[k] = h.PlSz + (h.PlEz - h.PlSz) * f + h.PlOz;
                }
                h.SwX0 = Math.Min(h.PlSx, h.PlEx) + h.PlOx - h.Ex; h.SwX1 = Math.Max(h.PlSx, h.PlEx) + h.PlOx + h.Ex;
                h.SwZ0 = Math.Min(h.PlSz, h.PlEz) + h.PlOz - h.Ez; h.SwZ1 = Math.Max(h.PlSz, h.PlEz) + h.PlOz + h.Ez;
                return;
            }
            if (h.Rot && !h.RotTilted && h.RotN > 10 && h.RotR > 0.3f)
            {
                // a spinning part: round its pivot (its box turns with it, so take its widest)
                float e = Math.Max(h.Ex, h.Ez); h.Ex = h.Ez = e;
                for (int k = 0; k <= RacePredN; k++)
                {
                    float a = h.RotAng + h.RotW * k * 0.1f;
                    h.Px[k] = h.RotPx + h.RotR * MathF.Cos(a); h.Pz[k] = h.RotPz + h.RotR * MathF.Sin(a);
                }
                return;
            }
            float px = h.Pos.x, pz = h.Pos.z, vx = h.Vel.x, vz = h.Vel.z;
            float ax = h.Axis.x, az = h.Axis.z, A = (h.MaxS - h.MinS) * 0.5f;
            bool swing = h.Pendulum && h.OmegaN > 5 && ax * ax + az * az > 0.5f && A > 1f;
            float c = 0f, sNow = 0f, th = 0f;
            if (swing)
            {
                c = (h.MaxS + h.MinS) * 0.5f; sNow = (px - h.C0.x) * ax + (pz - h.C0.z) * az;
                float x = Math.Clamp(sNow - c, -A, A), vs = vx * ax + vz * az;
                th = MathF.Atan2(x / A, vs / (h.Omega * A));
            }
            for (int k = 0; k <= RacePredN; k++)
            {
                float t = k * 0.1f;
                if (swing) { float d = c + A * MathF.Sin(th + h.Omega * t) - sNow; h.Px[k] = px + ax * d; h.Pz[k] = pz + az * d; }
                else { h.Px[k] = px + vx * t; h.Pz[k] = pz + vz * t; }
            }
        }

        // The platform's timetable, as COMMON_MovingPlatform runs it: wait, slide to the end (straight, steady speed),
        // wait, slide back, wait... The state and the time spent in it are read every physics step.
        private static void RacePlatRead(RaceHaz h)
        {
            try
            {
                var pl = h.Plat;
                h.PlState = (int)pl._platformState; h.PlEl = pl._elapsedStateDuration; h.PlDur = pl._moveStateDuration;
                if (!h.PlatOk)
                {
                    Vector3 a = pl._startPosition, e = pl._endPosition;
                    h.PlSx = a.x; h.PlSz = a.z; h.PlEx = e.x; h.PlEz = e.z;
                    h.PlD0 = pl._initialDelay; h.PlSd = pl.startDelay; h.PlEd = pl.endDelay; h.PlRep = pl._shouldRepeat;
                }
                // where this collider sits on the platform
                float f = RacePlatFrac(h, 0f);
                h.PlOx = h.Pos.x - (h.PlSx + (h.PlEx - h.PlSx) * f); h.PlOz = h.Pos.z - (h.PlSz + (h.PlEz - h.PlSz) * f);
                h.PlatOk = h.PlDur > 0.05f;
            }
            catch { h.PlatOk = false; }
        }

        // how far along start -> end the platform will be in dt seconds (0 = start, 1 = end)
        private static float RacePlatFrac(RaceHaz h, float dt)
        {
            int st = h.PlState; float t = h.PlEl + dt, dur = Math.Max(0.05f, h.PlDur);
            for (int g = 0; g < 10; g++)
            {
                switch (st)
                {
                    case 0: if (t <= h.PlD0) return 0f; t -= h.PlD0; st = 1; break;
                    case 1: if (t <= dur) return t / dur; t -= dur; st = h.PlRep ? 2 : 5; break;
                    case 2: if (t <= h.PlEd) return 1f; t -= h.PlEd; st = 3; break;
                    case 3: if (t <= dur) return 1f - t / dur; t -= dur; st = 4; break;
                    case 4: if (t <= h.PlSd) return 0f; t -= h.PlSd; st = 1; break;
                    default: return 1f;
                }
            }
            return 0f;
        }

        // a spinning part: which angle it's at round its pivot, and how fast that angle turns
        private static void RaceRotRead(RaceHaz h, float dt)
        {
            if (Math.Abs(h.Vel.y) > 1.0f)                                // goes up and down: turning about a level axis
            {
                if (!h.RotTilted && RaceFmRound && _rcTiltLogs++ < 8)
                    MelonLogger.Msg($"[race] '{h.Name}' counted as not flat: its box went {h.Vel.y:0.0} m/s up/down, now at ({h.Pos.x:0.0},{h.Pos.y:0.0},{h.Pos.z:0.0}) size ({h.B.size.x:0.0},{h.B.size.y:0.0},{h.B.size.z:0.0}); its own turning says axis up {h.RotAxY:0.00} ({h.RotQN} readings)");
                h.RotTilted = true;
            }
            // (Fall Mountain, 23 Nov, 2nd round of it: the hammer-line never once saw the two rows of hammers before the
            // colourful steps, only the two small ones after them. So there the spin is read off the rotator's own rotation,
            // the way the turntables are, and that says whether it's flat and which way it goes, not its box.)
            if (h.RotT != null)
            {
                try
                {
                    Quaternion q = h.RotT.rotation;
                    if (h.RotQHas && dt > 0f)
                    {
                        Quaternion dq = q * Quaternion.Inverse(h.RotQ);
                        dq.ToAngleAxis(out float qa, out Vector3 qax);
                        if (qa > 180f) qa -= 360f;
                        if (Math.Abs(qa) > 0.01f && !float.IsNaN(qa) && !float.IsNaN(qax.y) && !float.IsInfinity(qax.y))
                        {
                            float wy = qa * Mathf.Deg2Rad / dt * (qax.y >= 0f ? 1f : -1f);
                            h.RotYaw = h.RotQN == 0 ? wy : h.RotYaw + (wy - h.RotYaw) * 0.1f;
                            h.RotAxY = h.RotQN == 0 ? Math.Abs(qax.y) : h.RotAxY + (Math.Abs(qax.y) - h.RotAxY) * 0.1f;
                            h.RotQN++;
                        }
                    }
                    h.RotQ = q; h.RotQHas = true;
                }
                catch { }
            }
            float rx = h.Pos.x - h.RotPx, rz = h.Pos.z - h.RotPz, r = MathF.Sqrt(rx * rx + rz * rz);
            if (r < 0.3f) { h.RotHas = false; return; }                   // (the hub itself)
            float ang = MathF.Atan2(rz, rx);
            if (h.RotHas)
            {
                float d = ang - h.RotAng;
                if (d > MathF.PI) d -= 2f * MathF.PI; else if (d < -MathF.PI) d += 2f * MathF.PI;
                float w = d / dt;
                h.RotW = h.RotN == 0 ? w : h.RotW + (w - h.RotW) * 0.1f; h.RotN++;
            }
            h.RotAng = ang; h.RotR = r; h.RotHas = true;
            h.RotSpan = Math.Max(h.RotSpan, Math.Max(h.B.size.x, h.B.size.z));     // (its box turns with it: the longest it's been)
            // (Unity's +yaw turns +x towards -z: the other way round from atan2(z, x), hence the minus)
            if (RaceFmRound && h.RotQN > 10)
            {
                h.RotTilted = h.RotAxY < 0.9f;
                if (!h.RotTilted && Math.Abs(h.RotYaw) > 0.05f) h.RotW = -h.RotYaw;
            }
        }

        // How much a spot is in the way of swinging pendulums: 1 under the middle of a swing, less towards its ends,
        // 0 outside its sweep. Also the whole lane a sliding block runs up and down, and the circle a spinning arm sweeps:
        // a pro keeps out of those when there's another way past.
        // (wx, wz: which way the bot runs there. A block sliding the same way has a lane with room beside it; one sliding
        // across the way sweeps the whole width, so there's no "out of its way" to prefer: dodging and timing do that.)
        private static float RaceExposure(float x, float y, float z, float wx, float wz)
        {
            float e = 0f;
            foreach (var h in _rcHaz)
            {
                if (!h.Avoid) continue;
                if (h.PlatOk)
                {
                    if (Math.Abs(h.PlTx * wx + h.PlTz * wz) < 0.7f || y < h.Y0 - 3f || y > h.Y1 || x < h.SwX0 - 0.7f || x > h.SwX1 + 0.7f || z < h.SwZ0 - 0.7f || z > h.SwZ1 + 0.7f) continue;
                    e += 1f;
                    continue;
                }
                if (h.Rot)
                {
                    if (h.RotTilted || h.RotN <= 10 || y < h.Y0 - 3f || y > h.Y1) continue;
                    float dx = x - h.RotPx, dz = z - h.RotPz, reach = h.RotR + Math.Max(h.Ex, h.Ez) + 0.7f;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < reach * reach) e += 1f - 0.5f * MathF.Sqrt(d2) / reach;
                    continue;
                }
                if (!h.Pendulum || h.OmegaN < 5) continue;
                float ax = h.Axis.x, az = h.Axis.z;
                if (ax * ax + az * az < 0.5f || y < h.Y0 - 3f || y > h.Y1) continue;
                float rx = x - h.C0.x, rz = z - h.C0.z;
                float along = rx * ax + rz * az, perp = Math.Abs(-rx * az + rz * ax);
                float ext = Math.Max(h.Ex, h.Ez);
                if (perp > ext + 0.8f) continue;
                float A = (h.MaxS - h.MinS) * 0.5f, c = (h.MaxS + h.MinS) * 0.5f;
                float u = Math.Abs(along - c) / (A + ext);
                if (u < 1f) e += 1f - u;
            }
            return e;
        }

        private static readonly List<RaceHaz> _rcNear = new List<RaceHaz>(), _rcNearSeg = new List<RaceHaz>();
        private static bool _rcBeltSummary;
        private static bool _rcSegOn => RaceSegRound;     // (this round's spinning things are followed as bars)

        // ---------------------------------------------------------------- spinning bars and blades (The Whirlygig)
        //
        // Each spinning collider as a capsule: the long way through its box (in its own space), shortened by its thickness at
        // each end, and that thickness. Kept in the spinning thing's own space, so wherever it has turned to, its ends in the
        // world are just that thing's transform applied to them.
        private static float V3(Vector3 v, int i) => i == 0 ? v.x : i == 1 ? v.y : v.z;
        private static Vector3 VAx(int i) => i == 0 ? Vector3.right : i == 1 ? Vector3.up : Vector3.forward;
        private static void RaceSegInit(RaceHaz h, Collider c)
        {
            try
            {
                Vector3 lc, ls;
                var mc = c.TryCast<MeshCollider>(); var bc = c.TryCast<BoxCollider>(); var sc = c.TryCast<SphereCollider>(); var cc = c.TryCast<CapsuleCollider>();
                if (mc != null && mc.sharedMesh != null) { var mb = mc.sharedMesh.bounds; lc = mb.center; ls = mb.size; }
                else if (bc != null) { lc = bc.center; ls = bc.size; }
                else if (sc != null) { lc = sc.center; ls = Vector3.one * (sc.radius * 2f); }
                else if (cc != null)
                {
                    lc = cc.center; float d = cc.radius * 2f, hh = Math.Max(cc.height, d);
                    ls = cc.direction == 0 ? new Vector3(hh, d, d) : cc.direction == 1 ? new Vector3(d, hh, d) : new Vector3(d, d, hh);
                }
                else return;
                var t = c.transform;
                // its size in the world, each of its own three ways
                float w0 = t.TransformVector(VAx(0) * ls.x).magnitude, w1 = t.TransformVector(VAx(1) * ls.y).magnitude, w2 = t.TransformVector(VAx(2) * ls.z).magnitude;
                int li = w0 >= w1 && w0 >= w2 ? 0 : w1 >= w2 ? 1 : 2;
                float wl = li == 0 ? w0 : li == 1 ? w1 : w2, wa = li == 0 ? w1 : w0, wb = li == 2 ? w1 : w2;
                float R = Math.Max(wa, wb) * 0.5f, inner = Math.Max(0f, wl * 0.5f - R);
                Vector3 dir = t.TransformVector(VAx(li)).normalized, cw = t.TransformPoint(lc);
                h.SegLA = h.RotT.InverseTransformPoint(cw - dir * inner); h.SegLB = h.RotT.InverseTransformPoint(cw + dir * inner);
                h.SegR = R; h.SegThin = Math.Min(wa, wb) * 0.5f; h.SegLen = inner * 2f; h.Seg = true;
            }
            catch (Exception e) { MelonLogger.Warning($"[race] spinning bar '{h.Name}': {e.Message}"); h.Seg = false; }
        }

        // every physics step: how its rotation changed since the last one (that turn's axis and angle = how fast it spins and
        // about what), and from that where its ends will be over the next 1.2 s
        private static void RaceSegRead(RaceHaz h, float dt)
        {
            var T = h.RotT;
            if (T == null) return;
            Quaternion q = T.rotation; Vector3 pv = T.position;
            if (h.SegHas)
            {
                // d = q * inverse(prev)
                float ax = -h.SegQx, ay = -h.SegQy, az = -h.SegQz, aw = h.SegQw;
                float dw = q.w * aw - q.x * ax - q.y * ay - q.z * az;
                float dx = q.w * ax + q.x * aw + q.y * az - q.z * ay;
                float dy = q.w * ay - q.x * az + q.y * aw + q.z * ax;
                float dz = q.w * az + q.x * ay - q.y * ax + q.z * aw;
                if (dw < 0f) { dw = -dw; dx = -dx; dy = -dy; dz = -dz; }
                float sn = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                if (sn > 1e-5f)
                {
                    float ang = 2f * MathF.Atan2(sn, dw), w = ang / Math.Max(dt, 1e-4f);
                    float ux = dx / sn, uy = dy / sn, uz = dz / sn;
                    if (h.SegN > 0 && ux * h.SegAxX + uy * h.SegAxY + uz * h.SegAxZ < 0f) { ux = -ux; uy = -uy; uz = -uz; w = -w; }
                    if (h.SegN == 0) { h.SegAxX = ux; h.SegAxY = uy; h.SegAxZ = uz; h.SegW = w; }
                    else
                    {
                        h.SegAxX += (ux - h.SegAxX) * 0.2f; h.SegAxY += (uy - h.SegAxY) * 0.2f; h.SegAxZ += (uz - h.SegAxZ) * 0.2f;
                        float l = MathF.Sqrt(h.SegAxX * h.SegAxX + h.SegAxY * h.SegAxY + h.SegAxZ * h.SegAxZ);
                        if (l > 1e-4f) { h.SegAxX /= l; h.SegAxY /= l; h.SegAxZ /= l; }
                        h.SegW += (w - h.SegW) * 0.2f;
                    }
                    h.SegN++; h.Moved = true;
                }
                else if (h.SegN > 0) h.SegW *= 0.9f;          // (stopped)
            }
            h.SegQx = q.x; h.SegQy = q.y; h.SegQz = q.z; h.SegQw = q.w; h.SegHas = true;
            h.SegPx = pv.x; h.SegPy = pv.y; h.SegPz = pv.z;
            Vector3 A = T.TransformPoint(h.SegLA), B = T.TransformPoint(h.SegLB);
            h.SegTop = Math.Max(A.y, B.y) + h.SegR; h.SegBot = Math.Min(A.y, B.y) - h.SegR;
            // low: lying (nearly) flat and turning about the upright: a bar along the floor, to jump
            h.SegLow = Math.Abs(h.SegAxY) > 0.9f && h.SegTop - h.SegBot < 1.6f;
            bool turns = h.SegN >= 5 && Math.Abs(h.SegW) > 0.05f;
            for (int k = 0; k <= RacePredN; k++)
            {
                float th = turns ? h.SegW * k * 0.1f : 0f;
                Rodrigues(A.x - pv.x, A.y - pv.y, A.z - pv.z, h.SegAxX, h.SegAxY, h.SegAxZ, th, out float rx, out float ry, out float rz);
                h.SAx[k] = pv.x + rx; h.SAy[k] = pv.y + ry; h.SAz[k] = pv.z + rz;
                Rodrigues(B.x - pv.x, B.y - pv.y, B.z - pv.z, h.SegAxX, h.SegAxY, h.SegAxZ, th, out rx, out ry, out rz);
                h.SBx[k] = pv.x + rx; h.SBy[k] = pv.y + ry; h.SBz[k] = pv.z + rz;
            }
        }

        // A spinning bar coming at a spot: which way it would knock a bean standing there, along the course: + = on up the
        // course (a free boost: on The Whirlygig's floor bars players let those hit them), - = back down it
        private static float RaceSegPushAlong(RaceHaz h, float x, float z)
        {
            if (_rm == null) return 0f;
            float rx = x - h.SegPx, rz = z - h.SegPz;
            // v = w * (axis x r), on the level (the floor bars turn about the upright)
            float vx = h.SegW * (h.SegAxY * rz), vz = h.SegW * (-h.SegAxY * rx);
            float l = MathF.Sqrt(vx * vx + vz * vz);
            return l < 0.01f ? 0f : (vx * _rm.Axis.x + vz * _rm.Axis.z) / l;
        }

        // The Whirlygig's big fans turn upright across the way, a blade sweeping the floor every second or two. Players stop
        // short of it while a blade's coming down, and run through right behind it. Here: within ~6 m of a fan's plane,
        // heading through it, the bot runs the next 1.2 s in its head (straight on, at running speed) against where the
        // blades will be; a blade in the way while it's still short of the swept band: stop and wait there. Already in the
        // band: keep going (stopping under it is the worst). Pros nearly always do this, amateurs mostly, noobs now and then.
        private static int _rcFanLogs;
        // The Whirlygig's last stretch and its three ways (x of each, z range)
        private const float WgBoostZ = 0f;
        private const float WgStartHopZ = -122f;   // (the start and its slope end where the course narrows, at z -124)    // (letting a bar knock you on: only the bars at the start, before the yellow blocks)
        private const float WgLaneZ0 = 205f, WgLaneZ1 = 285f, WgLaneRight = 30f, WgLaneLeft = -38f, WgLaneMid = -4f;
        private static int _rcLaneLogs;
        private static int LaneOf(int v) => v <= 1 ? 0 : v <= 3 ? 1 : 2;
        private static readonly string[] LaneName = { "right", "left", "middle" };
        // Fallen into the void (and back at the checkpoint): 20% go for the same way again, the rest another of the three.
        // Knocked over onto another way and still up: carry on along that one from where it landed.
        private static void RaceEndLaneCheck(Bot b, RcState s, Vector3 p, float now)
        {
            // (fell: below the floors there, or just put back somewhere else, a jump of more than 8 m in one go)
            Vector3 prev = s.LanePrev; s.LanePrev = p;
            if (p.y < 36f && p.z > WgLaneZ0 - 5f && p.z < WgLaneZ1 + 25f) { s.FellVoid = true; return; }
            if (prev != Vector3.zero && (p - prev).sqrMagnitude > 64f && s.EndBest > WgLaneZ0) s.FellVoid = true;
            if (p.z < WgLaneZ0 - 5f || p.z > WgLaneZ1 + 20f) return;
            if (!s.FellVoid)
            {
                if (now < s.LaneCheckAt) return;
                s.LaneCheckAt = now + 0.5f;
                int cur = LaneOf(s.Variant);
                float px = cur == 0 ? WgLaneRight : cur == 1 ? WgLaneLeft : WgLaneMid;
                if (p.z > s.EndBest) s.EndBest = p.z;
                if (Math.Abs(p.x - px) < 12f) { s.InLane = true; return; }
                if (!s.InLane || p.z < WgLaneZ0 + 8f) return;          // (still on its way over to its way: everyone comes up the middle ramp)
                float dr = Math.Abs(p.x - WgLaneRight), dl = Math.Abs(p.x - WgLaneLeft), dm = Math.Abs(p.x - WgLaneMid);
                int near = dr < dl && dr < dm ? 0 : dl < dm ? 1 : 2;
                if (near == cur) return;
                s.Variant = near == 0 ? _rng.Next(2) : near == 1 ? 2 + _rng.Next(2) : 4; s.NextPlan = 0f; s.InLane = true;
                if (_rcLaneLogs++ < 10) MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} knocked over to the {LaneName[near]} way at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): carries on along it");
                return;
            }
            if (p.y < 38f) return;                 // (still falling / not back up yet)
            s.FellVoid = false;
            int lane = LaneOf(s.Variant), nl = lane;
            if (_rng.NextDouble() >= 0.2) nl = (lane + 1 + _rng.Next(2)) % 3;
            if (nl != lane) s.Variant = nl == 0 ? _rng.Next(2) : nl == 1 ? 2 + _rng.Next(2) : 4;
            float best = s.EndBest; s.EndBest = p.z; s.NextPlan = 0f; s.InLane = false;
            if (_rcLaneLogs++ < 10)
                MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} fell off on the {LaneName[lane]} way (got to z {best:0}, now back at ({p.x:0.0},{p.y:0.0},{p.z:0.0})): " +
                                (nl == lane ? "tries it again" : $"tries the {LaneName[nl]} way"));
        }
        private const float FanWaitGap = 2.2f;
        // how far below its middle line a fan blade still hits a bean: its half width; the wide paddles (first fan, giant fan)
        // 1.5 m more. (A flat +2 m on every fan made the gaps between the three narrow-bladed fans count as under them: the
        // way stopped going through the gaps, and the whole field lined up in front of the middle fan waiting for a chance
        // that, with a blade every 0.75 s, never came.)
        private static float RaceFanDrop(RaceHaz h) => h.SegR < 2f ? h.SegR : h.SegR + 1.5f;          // how far short of the blades' reach the bots wait for a fan
        private static bool RaceFanTiming(Bot b, RcState s, RaceMap m, int node, Vector3 p, Vector3 hv, float now, bool grounded, ref Vector3 move)
        {
            if (!grounded || move.sqrMagnitude < 0.01f) { return false; }
            Vector3 dir = move; dir.y = 0f; dir.Normalize();
            foreach (var h in _rcHaz)
            {
                if (!h.Seg || h.SegN < 5 || Math.Abs(h.SegAxY) > 0.5f || Math.Abs(h.SegW) < 0.1f) continue;
                if (p.y > h.SegPy || h.SegPy - (h.SegLen * 0.5f + h.SegR) > p.y + 1.8f) continue;   // (blades that never come down to this floor)
                float ax = h.SegAxX, az = h.SegAxZ, al = MathF.Sqrt(ax * ax + az * az);
                if (al < 0.5f) continue;
                ax /= al; az /= al;
                float dP = (p.x - h.SegPx) * ax + (p.z - h.SegPz) * az;     // across the fan's plane
                float toward = -(dir.x * ax + dir.z * az) * Math.Sign(dP == 0f ? 1f : dP);
                // (how far either side of its plane the blades reach: their thickness, not their width: the giant fan at the
                // end has paddles 14 m wide but under 2 m thick, and with the width the whole last disc counted as "under
                // it", so they never waited there and jumped right into a paddle)
                float band = Math.Max(h.SegThin, 0.75f) + 1.1f;
                if (Math.Abs(dP) > 8f) continue;
                bool haveCross = false; float crossX = 0f, crossZ = 0f;
                // Where the way goes through the fan (the opening), and the spot to wait at: square in front of it, just
                // out of the blades' reach. Knocked aside by a blade (they pile up in the corner it sweeps them into),
                // walking along under the fan to the opening, the blade came round again and got them again, for good.
                // So: off to the side of the opening and not through yet: back to the waiting spot first, then go.
                // (a jump over a hole lined up: no steering about here, that walked them off the edge of the last disc instead
                // of jumping to the end platform; just wait for the blade, then go and jump)
                bool jumpAhead = s.ClimbFrom >= 0 && s.ClimbGap;
                if (node >= 0 && !jumpAhead)
                {
                    var f = RF(m); int a = node; bool found = false; float cx = 0f, cz = 0f, sgnRoute = 0f;
                    for (int k = 0; k < 80; k++)
                    {
                        int nx = f.Next[a]; if (nx < 0) break;
                        Vector3 q0 = RPos(m, a), q1 = RPos(m, nx);
                        float d0 = (q0.x - h.SegPx) * ax + (q0.z - h.SegPz) * az, d1 = (q1.x - h.SegPx) * ax + (q1.z - h.SegPz) * az;
                        if (d0 == 0f || Math.Sign(d0) != Math.Sign(d1)) { cx = q1.x - ax * d1; cz = q1.z - az * d1; sgnRoute = Math.Sign(d1 - d0); found = true; break; }
                        a = nx;
                    }
                    // (remembered per fan: a bot thrown past the fan into the pocket beside it, between the fan and the
                    // wall behind it, has no way through the fan any more, so its own way can't say where the opening is)
                    // (the bot's own way through, when it has one: with three fans side by side the bots go through
                    // different gaps, and sending them all to the first one's opening had them all milling about)
                    if (found && sgnRoute != 0f && !h.FanHas) { h.FanHas = true; h.FanCx = cx; h.FanCz = cz; h.FanApp = -sgnRoute; }
                    else if (!found && h.FanHas) { found = true; cx = h.FanCx; cz = h.FanCz; sgnRoute = -h.FanApp; }
                    // Where the way goes through: can this fan's blades get down to a bean there at all? The three fans
                    // side by side reach the floor only under their middles; between them the blades pass ~4 m up, always
                    // clear: no waiting there (they stood there waiting on blades that couldn't touch them).
                    if (found)
                    {
                        float hx = cx - h.SegPx, hz = cz - h.SegPz, L = MathF.Sqrt(hx * hx + hz * hz), reach = h.SegLen * 0.5f + h.SegR;
                        // (the extra: wide paddles reach further to the side than their length; the narrow blades of the three
                        // fans side by side don't, and with a flat +2 m the gaps between those fans counted as under a fan too:
                        // the whole field lined up waiting in front of them)
                        if (L >= reach || h.SegPy - RaceFanDrop(h) - MathF.Sqrt(reach * reach - L * L) > p.y + 1.9f) continue;
                    }
                    if (found && sgnRoute != 0f)
                    {
                        float app = -sgnRoute, dPa = dP * app;                // (+ = on the side it comes from)
                        float ox = p.x - cx, oz = p.z - cz, onN = ox * ax + oz * az;
                        float latOff = MathF.Sqrt(Math.Max(0f, ox * ox + oz * oz - onN * onN));
                        // (the way back is square out of the blades' reach first, then along to the waiting spot: cutting
                        // straight across to it kept them in the fan's way and the blade got them on the way)
                        // Down on the floor under the fan already (in its reach, or in the pocket beside it): the raised floor
                        // they came from is 2 m up behind them, no backing out there (they stood stuck against its edge, right in
                        // the blade's way). Players just get out of there: straight for the way out through the opening.
                        if (latOff > 1.5f && dPa < band + 0.3f && dPa > -(band + 1.5f))
                        {
                            float ex = cx - ax * app * (band + 1.5f), ez = cz - az * app * (band + 1.5f);
                            Vector3 te = new Vector3(ex - p.x, 0f, ez - p.z);
                            if (te.magnitude > 0.6f) { move = te.normalized; s.Doing = "fan-escape"; s.FanWaitSince = -1f; return true; }
                        }
                        if (latOff > 1.5f && dPa > -(band + 1.5f))
                        {
                            float sx = cx + ax * app * (band + FanWaitGap), sz = cz + az * app * (band + FanWaitGap);
                            Vector3 to = new Vector3(sx - p.x, 0f, sz - p.z);
                            if (to.magnitude > 0.6f)
                            {
                                if (dPa < band + FanWaitGap - 0.4f) { move = new Vector3(ax * app, 0f, az * app); s.Doing = "fan-backout"; }
                                else { to = to - new Vector3(ax, 0f, az) * Math.Min(0f, (to.x * ax + to.z * az) * app) * app; move = to.normalized; s.Doing = "fan-regroup"; }
                                if (s.FanLogFor != h && _rcFanLogs++ < 10)
                                {
                                    s.FanLogFor = h;
                                    MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} is {latOff:0.0} m off to the side of the way through the fan '{h.Name}': back to wait in front of it at ({sx:0.0},{sz:0.0})");
                                }
                                return true;
                            }
                        }
                        // lined up with the opening: through it square on, straight across the blades' path
                        if (dPa > -band) { haveCross = true; crossX = -ax * app; crossZ = -az * app; }
                    }
                }
                if (haveCross)
                {
                    dir = new Vector3(crossX, 0f, crossZ);
                    toward = -(dir.x * ax + dir.z * az) * Math.Sign(dP == 0f ? 1f : dP);
                }
                if (toward < 0.3f) continue;
                // along the plane: within the blades' reach at all?
                float lx = p.x - h.SegPx, lz = p.z - h.SegPz, lat = MathF.Sqrt(Math.Max(0f, lx * lx + lz * lz - dP * dP));
                if (lat > h.SegLen * 0.5f + h.SegR + 1f) continue;
                if (Math.Abs(dP) < band) { s.FanWaitSince = -1f; if (haveCross) { move = dir; s.Doing = "fan-dash"; return true; } return false; }      // in it: go (square across)
                // a new fan: does this bot time it at all
                if (s.FanFor != h) { s.FanFor = h; double r = _rng.NextDouble(); s.FanTimes = s.Skill == Pro ? r < 0.95 : s.Skill == Amateur ? r < 0.85 : r < 0.4; }
                if (!s.FanTimes) continue;
                // run it through: from a standstill a moment to get going
                float v = Math.Max(Vector3.Dot(hv, dir), 0f), t0 = v < 3f ? 0.2f : 0f, vRun = Math.Max(v, jumpAhead ? 6f : 8f);
                bool hit = false; float when = 0f;
                // (up to 2.2 s ahead: from the waiting spot it takes ~1.5 s to get right through)
                for (int k = 1; k <= 22; k++)
                {
                    float t = k * 0.1f, d = Math.Max(0f, t - t0) * vRun;
                    float qx = p.x + dir.x * d, qz = p.z + dir.z * d;
                    float qP = (qx - h.SegPx) * ax + (qz - h.SegPz) * az;
                    if (Math.Sign(qP) != Math.Sign(dP) && Math.Abs(qP) > band) break;     // through and out the other side
                    float bax, bay, baz, bbx, bby, bbz;
                    if (k <= RacePredN) { bax = h.SAx[k]; bay = h.SAy[k]; baz = h.SAz[k]; bbx = h.SBx[k]; bby = h.SBy[k]; bbz = h.SBz[k]; }
                    else
                    {
                        Rodrigues(h.SAx[0] - h.SegPx, h.SAy[0] - h.SegPy, h.SAz[0] - h.SegPz, h.SegAxX, h.SegAxY, h.SegAxZ, h.SegW * t, out float rx1, out float ry1, out float rz1);
                        Rodrigues(h.SBx[0] - h.SegPx, h.SBy[0] - h.SegPy, h.SBz[0] - h.SegPz, h.SegAxX, h.SegAxY, h.SegAxZ, h.SegW * t, out float rx2, out float ry2, out float rz2);
                        bax = h.SegPx + rx1; bay = h.SegPy + ry1; baz = h.SegPz + rz1; bbx = h.SegPx + rx2; bby = h.SegPy + ry2; bbz = h.SegPz + rz2;
                    }
                    float c = SegDist(qx, p.y + 0.3f, qz, qx, p.y + 1.6f, qz, bax, bay, baz, bbx, bby, bbz) - h.SegR - 0.45f;
                    if (c < 0f) { hit = true; when = t; break; }
                }
                if (!hit) continue;          // (clear of this one: the next fan part may not be; the giant fan is two paddles, and only the first was ever checked)
                if (s.FanWaitSince < 0f)
                {
                    s.FanWaitSince = now;
                    if (_rcFanLogs++ < 10)
                        MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} waits for the fan '{h.Name}' at ({p.x:0.0},{p.y:0.0},{p.z:0.0}), {Math.Abs(dP):0.0} m from it: a blade would hit it {when:0.0} s from now");
                }
                if (now - s.FanWaitSince > 3f) return false;                 // (waited long enough: go anyway)
                // stop short of the band (pull back if right at its edge)
                float room = Math.Abs(dP) - band;
                // (~2 m further back than the edge of the blades' reach: on The Whirlygig's first fan that's back up on the
                // raised light blue floor; waiting right at the edge they got jostled down onto the floor under the fan)
                move = room > FanWaitGap + 0.5f ? dir * Math.Min(1f, (room - FanWaitGap) / 2f) : room < FanWaitGap - 0.5f ? -dir * 0.7f : Vector3.zero;
                // (a jump over a hole to make first, the end platform past the giant fan: wait back from the edge it jumps
                // from, not out over the hole)
                if (jumpAhead)
                {
                    float dEdge = HorizDist(p, RPos(m, s.ClimbFrom));
                    move = dEdge > 7f ? dir * 0.5f : dEdge < 5.5f ? -dir * 0.6f : Vector3.zero;     // (~6 m back: a full-speed run-up for the jump)
                }
                return true;
            }
            s.FanWaitSince = -1f;
            return false;
        }

        // Once the fans are turning (a couple of seconds after GO: nothing turns before), the floor each upright fan's blades
        // sweep down to goes on the map as costly, and the way is worked out again. The way then crosses a fan square on,
        // through its opening, instead of running along under it (down the side ramp past the first fan, into the pocket
        // beside it, where the blade came round and swept them all into the corner).
        private static void RaceFanPenalties(float now)
        {
            var m = _rm;
            if (!_rcSegOn || m == null || m.FanPenDone || !m.Ready || m.FieldBusy || m.TargetList == null || !Round.Running || now < Round.GoTime + 2.5f) return;
            var fans = new List<(float px, float py, float pz, float ax, float az, float reach, float band)>();
            foreach (var h in _rcHaz)
            {
                if (!h.Seg || h.SegN < 5 || Math.Abs(h.SegAxY) > 0.5f || Math.Abs(h.SegW) < 0.1f) continue;
                float ax = h.SegAxX, az = h.SegAxZ, al = MathF.Sqrt(ax * ax + az * az);
                if (al < 0.5f) continue;
                fans.Add((h.SegPx, h.SegPy, h.SegPz, ax / al, az / al, h.SegLen * 0.5f + h.SegR, h.SegR + 0.8f));
            }
            m.FanPenDone = true;
            if (fans.Count == 0) return;
            var hazCopy = new List<RaceHaz>(_rcHaz);
            m.FieldBusy = true;
            var targets = m.TargetList; float climb = m.ClimbUsed;
            Task.Run(() =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    int n = m.H.Length, hitSpots = 0;
                    var pen = (float[])m.Pen.Clone();
                    for (int a = 0; a < n; a++)
                    {
                        Vector3 q = RPos(m, a);
                        foreach (var fn in fans)
                        {
                            float dx = q.x - fn.px, dz = q.z - fn.pz, dP = dx * fn.ax + dz * fn.az;
                            if (Math.Abs(dP) > fn.band) continue;
                            float L = MathF.Sqrt(Math.Max(0f, dx * dx + dz * dz - dP * dP));
                            if (L >= fn.reach || fn.py - MathF.Sqrt(fn.reach * fn.reach - L * L) > q.y + 2.0f) continue;
                            pen[a] += 3f; hitSpots++; break;
                        }
                    }
                    m.Pen = pen;
                    var f0 = RaceDijkstra(m, targets, climb, false, 0);
                    var fs = RaceDijkstra(m, targets, climb, true, 0);
                    var v0 = new NavField[RaceVariants]; var v1 = new NavField[RaceVariants];
                    v0[0] = f0; v1[0] = fs;
                    for (int v = 1; v < RaceVariants; v++) { v0[v] = RaceDijkstra(m, targets, climb, false, v); v1[v] = RaceDijkstra(m, targets, climb, true, v); }
                    for (int v = 0; v < RaceVariants; v++) { m.Var[0][v] = v0[v]; m.Var[1][v] = v1[v]; }
                    m.Field = f0; m.FieldSafe = fs;
                    foreach (var h in hazCopy) h.FanHas = false;      // (openings remembered from the old way: worked out again)
                    MelonLogger.Msg($"[race] {fans.Count} fan blade(s) turning: {hitSpots} spots of floor they sweep now cost, the way worked out again ({sw.ElapsedMilliseconds} ms): through them square on");
                }
                catch (Exception e) { MelonLogger.Warning("[race] fans on the map: " + e.Message); }
                finally { m.FieldBusy = false; }
            });
        }

        // v turned by th radians about the unit axis (ux,uy,uz)
        private static void Rodrigues(float vx, float vy, float vz, float ux, float uy, float uz, float th, out float rx, out float ry, out float rz)
        {
            if (th == 0f) { rx = vx; ry = vy; rz = vz; return; }
            float c = MathF.Cos(th), sn = MathF.Sin(th), d = (ux * vx + uy * vy + uz * vz) * (1f - c);
            rx = vx * c + (uy * vz - uz * vy) * sn + ux * d;
            ry = vy * c + (uz * vx - ux * vz) * sn + uy * d;
            rz = vz * c + (ux * vy - uy * vx) * sn + uz * d;
        }

        // the shortest distance between segments P0-P1 and Q0-Q1
        private static float SegDist(float p0x, float p0y, float p0z, float p1x, float p1y, float p1z, float q0x, float q0y, float q0z, float q1x, float q1y, float q1z)
        {
            float ux = p1x - p0x, uy = p1y - p0y, uz = p1z - p0z, vx = q1x - q0x, vy = q1y - q0y, vz = q1z - q0z, wx = p0x - q0x, wy = p0y - q0y, wz = p0z - q0z;
            float a = ux * ux + uy * uy + uz * uz, b = ux * vx + uy * vy + uz * vz, c = vx * vx + vy * vy + vz * vz;
            float d = ux * wx + uy * wy + uz * wz, e = vx * wx + vy * wy + vz * wz, D = a * c - b * b;
            float sN, sD = D, tN, tD = D;
            if (a < 1e-6f && c < 1e-6f) return MathF.Sqrt(wx * wx + wy * wy + wz * wz);
            if (a < 1e-6f) { sN = 0f; sD = 1f; tN = e; tD = c; }
            else if (c < 1e-6f) { tN = 0f; tD = 1f; sN = -d; sD = a; }
            else if (D < 1e-6f) { sN = 0f; sD = 1f; tN = e; tD = c; }
            else
            {
                sN = b * e - c * d; tN = a * e - b * d;
                if (sN < 0f) { sN = 0f; tN = e; tD = c; } else if (sN > sD) { sN = sD; tN = e + b; tD = c; }
            }
            if (tN < 0f) { tN = 0f; if (-d < 0f) sN = 0f; else if (-d > a) sN = sD; else { sN = -d; sD = a; } }
            else if (tN > tD) { tN = tD; if (-d + b < 0f) sN = 0f; else if (-d + b > a) sN = sD; else { sN = -d + b; sD = a; } }
            float sc = Math.Abs(sN) < 1e-6f ? 0f : sN / sD, tc = Math.Abs(tN) < 1e-6f ? 0f : tN / tD;
            float dx = wx + sc * ux - tc * vx, dy = wy + sc * uy - tc * vy, dz = wz + sc * uz - tc * vz;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        // A low spinning bar coming at the bot along the floor: jump it as it arrives, like players do (a jump keeps the feet
        // over ~1.2 m from ~0.1 s to ~0.55 s after take-off; the bars are ~1 m tall and pass in about a quarter second).
        // Pros time it well, amateurs a bit worse, noobs badly. True = jump now.
        private static int _rcBarLogs, _rcTallLogs;
        // Fruit Chute's log rolls down across the chute: nowhere to dodge it, so jump it, timed so it goes under while the
        // feet are up top (it gets to the bot's middle about LogLead s after take-off). Noobs only when paying attention.
        private static bool RaceLogJump(Bot b, RcState s, RaceMap m, Vector3 p, Vector3 hv, float now)
        {
            if (s.Skill == Noob && !s.Attentive) return false;
            Vector3 ax = m.Axis; ax.y = 0f; if (ax.sqrMagnitude < 0.01f) return false; ax.Normalize();
            Vector3 rt = new Vector3(ax.z, 0f, -ax.x);
            foreach (var h in _rcHaz)
            {
                if (!h.LogRoll || h.C == null || h == s.LogJumped && now - s.LogJumpAt < 2f) continue;
                Bounds B = h.B; Vector3 e = B.extents;
                if (B.min.y > p.y + 1.6f || B.max.y < p.y + 0.15f) continue;            // (bouncing over, or below)
                Vector3 d = B.center - p; d.y = 0f;
                float halfW = Math.Abs(e.x * rt.x) + Math.Abs(e.z * rt.z), halfL = Math.Abs(e.x * ax.x) + Math.Abs(e.z * ax.z);
                if (Math.Abs(Vector3.Dot(d, rt)) > halfW + 0.7f) continue;               // (not across our spot)
                float along = Vector3.Dot(d, ax);
                if (along < -halfL) continue;                                             // (already past)
                float close = Vector3.Dot(hv, ax) - Vector3.Dot(h.Vel, ax);              // (how fast it comes at us)
                if (close < 1f) continue;
                float t = along / close;
                if (t > s.LogLead + 0.03f || t < s.LogLead - 0.12f) continue;
                s.LogJumped = h; s.LogJumpAt = now;
                if (_rcLogJumpLogs++ < 10)
                    MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} jumps the log '{h.Name}' at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): " +
                                    $"{B.size.y:0.0} m tall, comes at {close:0.0} m/s, its middle gets here in {t:0.00} s");
                return true;
            }
            return false;
        }

        private static bool RaceSegJump(Bot b, RcState s, Vector3 p, Vector3 move, float speed)
        {
            if (!s.BarJumper) return false;
            float ml = move.magnitude; float vx = ml > 0.05f ? move.x / ml * speed * Math.Min(1f, ml) : 0f, vz = ml > 0.05f ? move.z / ml * speed * Math.Min(1f, ml) : 0f;
            foreach (var h in _rcHaz)
            {
                if (!h.Seg || !h.SegLow || h.SegN < 5 || h.SegBot > p.y + 0.6f || h.SegBot < p.y - 0.8f) continue;
                if (SegDist(p.x, p.y + 0.4f, p.z, p.x, p.y + 0.4f, p.z, h.SAx[0], h.SAy[0], h.SAz[0], h.SBx[0], h.SBy[0], h.SBz[0]) > h.SegR + 9f) continue;
                for (int k = 1; k <= 6; k++)
                {
                    float t = k * 0.1f, qx = p.x + vx * t, qz = p.z + vz * t;
                    float d = SegDist(qx, p.y + 0.4f, qz, qx, p.y + 0.4f, qz, h.SAx[k], h.SAy[k], h.SAz[k], h.SBx[k], h.SBy[k], h.SBz[k]) - h.SegR - 0.5f;
                    if (d > 0.15f) continue;
                    // it gets here in t. Knocking it on up the course: most let it (chaos, and a boost); back down: jump it
                    if (s.TakesBoost && p.z < WgBoostZ && RaceSegPushAlong(h, qx, qz) > 0.3f) return false;
                    // jump if that's inside this bot's window
                    // (a jump keeps the feet over a 1.2 m bar from 0.09 s to 0.57 s after take-off, and the bar goes past in
                    // ~0.1 s: anything from ~0.1 to ~0.4 s ahead clears it. The old +-0.08 s window, with the prediction in
                    // 0.1 s steps, only ever matched "0.2 s", and the fast tips (~35 m/s) skipped past that between steps)
                    float lo = Math.Max(0.1f, s.BarLead - 0.1f), hi = Math.Min(0.4f, s.BarLead + 0.15f);
                    if (t < lo || t > hi) return false;
                    if (_rcBarLogs++ < 10)
                        MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} jumps the spinning bar '{h.Name}' at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): it gets there in {t:0.0} s");
                    return true;
                }
            }
            return false;
        }
        // A bot's ledge hang: MotorFunctionMantle.CanHang (GameAssembly 0xC91140) has two ways. For the bean this game controls
        // (_isControlledLocally) it looks for the ledge itself (CheckForMantleTarget) and puts it in the grab task; for any other
        // it takes the ledge from the grab task (on a game server), and that never once said yes for our bots (3rd go: 0 hangs
        // in a round). For our bots' mantle functions only, the first way: exactly what CanHang does for a player's own bean.
        internal static class BotMantlePatch
        {
            public static readonly Dictionary<IntPtr, uint> Bots = new Dictionary<IntPtr, uint>();      // a bot's mantle function -> its net id
            private static bool _tried; private static int _asked, _hung, _logs, _hangLogs;
            private static bool _self;
            private sealed class Hang { public uint Bot; public float T0, NextLog, ClimbAt; public int Natural, Ours, States; public bool Drive, Climbing; public Animator An; public AnimatorCullingMode Cull; public bool CullSet; }
            private static readonly Dictionary<IntPtr, Hang> _hang = new Dictionary<IntPtr, Hang>();        // by the bot's mantle function
            public static void Reset()
            {
                foreach (var h in _hang.Values) Uncull(h);
                Bots.Clear(); _hang.Clear(); _asked = _hung = _logs = _hangLogs = 0;
            }
            public static void Apply()
            {
                if (_tried) return;
                _tried = true;
                try
                {
                    var h = new HarmonyLib.Harmony("kudo.mantle");
                    var m = HarmonyLib.AccessTools.Method(typeof(MotorFunctionMantle), "CanHang");
                    if (m == null) { MelonLogger.Warning("[race] MotorFunctionMantle.CanHang not found: bots can't hang on ledges"); return; }
                    h.Patch(m, prefix: new HarmonyLib.HarmonyMethod(typeof(BotMantlePatch).GetMethod(nameof(Prefix))));
                    void P(Type t, string name, string pre, string post)
                    {
                        try
                        {
                            var mi = HarmonyLib.AccessTools.Method(t, name);
                            if (mi == null) { MelonLogger.Warning($"[race] {t.Name}.{name} not found"); return; }
                            h.Patch(mi, prefix: pre == null ? null : new HarmonyLib.HarmonyMethod(typeof(BotMantlePatch).GetMethod(pre)),
                                        postfix: post == null ? null : new HarmonyLib.HarmonyMethod(typeof(BotMantlePatch).GetMethod(post)));
                        }
                        catch (Exception e) { MelonLogger.Warning($"[race] couldn't hook {t.Name}.{name}: {e.Message}"); }
                    }
                    P(typeof(MotorFunctionMantleStateGrab), "Begin", null, nameof(GrabBegin));
                    P(typeof(MotorFunctionMantleStateGrab), "Update", nameof(GrabUpdate), null);
                    P(typeof(MotorFunctionMantleStateGrab), "UpdateState", nameof(GrabUpdateState), null);
                    P(typeof(MotorFunctionMantleStateGrab), "End", nameof(GrabEnd), null);
                    P(typeof(MotorFunctionMantleStateClimbUp), "Begin", null, nameof(ClimbBegin));
                    P(typeof(MotorFunctionMantleStateClimbUp), "End", nameof(ClimbEnd), null);
                    P(typeof(MotorFunctionMantleStateClimbUp), "UpdateState", null, nameof(ClimbUpdateState));
                    MelonLogger.Msg("[race] bots' ledge hangs: they look for the ledge themselves, like a player's own bean (and the hang and climb are watched)");
                }
                catch (Exception e) { MelonLogger.Warning("[race] couldn't hook the ledge hang: " + e.Message); }
            }
            public static bool Prefix(MotorFunctionMantle __instance, ref bool __result)
            {
                try
                {
                    if (__instance == null || !Bots.ContainsKey(__instance.Pointer)) return true;
                    bool r = __instance.CheckForMantleTarget();
                    var gt = __instance._grabTask;
                    if (gt != null)
                    {
                        if (gt.mantleGrabTarget == null) gt.mantleGrabTarget = new GrabTarget();
                        __instance.grabTarget.CopyChangesTo(gt.mantleGrabTarget);
                        gt.mantleLocalDirection = __instance.MantleLocalDirection;
                        gt.mantleLocalPosition = __instance.MantleLocalPosition;
                    }
                    _asked++; if (r) _hung++;
                    if (_logs < 12 && (r || _asked % 50 == 1)) { _logs++; MelonLogger.Msg($"[race] a bot's motor asked if it can hang on a ledge: {(r ? "yes, one's there" : "no ledge in reach")} ({_hung} yes of {_asked})"); }
                    __result = r;
                    return false;
                }
                catch (Exception e) { if (_logs++ < 12) MelonLogger.Warning("[race] bot ledge hang: " + e.Message); return true; }
            }

            // (4th go, 24 Nov: "still not mantling". The hang check now said yes (7 of 200) and still nobody went up. After the
            // hang check the motor goes into MotorFunctionMantleStateGrab: it pulls the bean onto the ledge over
            // mantlePauseBeforeClimbDuration (its own Update does that, GameAssembly 0xC90820), and only then climbs up
            // (ShouldStartClimbingUp 0xC904A0: that pull finished, the stick pushed within mantleForwardThreshold degrees of
            // facing, nothing in the way), and only while grab stays held. The bots let go of grab 1 s after the jump, and
            // nothing calls that Update from any code in the game: it's hooked up some other way, maybe not on this server.
            // So: every hang and climb of a bot is logged; if the game never runs the hang's Update, the server does, once
            // each time the motor updates the state, like the game would; and while it hangs and climbs, its animator runs
            // even with nobody looking (the climb is the animation's root motion).)
            private static bool Bot(MotorFunctionState st, out IntPtr mfp, out uint id)
            {
                mfp = IntPtr.Zero; id = 0;
                if (st == null) return false;
                var mf = st.MotorFunction; if (mf == null) return false;
                mfp = mf.Pointer;
                return Bots.TryGetValue(mfp, out id);
            }
            private static void Uncull(Hang h)
            {
                try { if (h.CullSet && h.An != null) h.An.cullingMode = h.Cull; } catch { }
                h.CullSet = false;
            }
            private static string Pos(FallGuysCharacterController c)
            {
                try { var p = c.transform.position; return $"({p.x:0.0},{p.y:0.0},{p.z:0.0})"; } catch { return "(?)"; }
            }
            public static void GrabBegin(MotorFunctionMantleStateGrab __instance)
            {
                try
                {
                    if (!Bot(__instance, out var mfp, out uint id)) return;
                    var h = new Hang { Bot = id, T0 = Time.time, NextLog = Time.time + 0.15f };
                    _hang[mfp] = h;
                    var c = __instance.Character;
                    string an = "no animator";
                    try
                    {
                        h.An = c?.Animator;
                        if (h.An != null)
                        {
                            h.Cull = h.An.cullingMode;
                            an = $"animator {(h.An.enabled ? "on" : "OFF")}, culling {h.Cull}";
                            if (h.Cull != AnimatorCullingMode.AlwaysAnimate) { h.An.cullingMode = AnimatorCullingMode.AlwaysAnimate; h.CullSet = true; }
                        }
                    }
                    catch { }
                    string tune = "";
                    try { var d = c.Data; tune = $", pull onto the ledge {d.mantlePauseBeforeClimbDuration:0.00} s, stick within {d.mantleForwardThreshold:0} deg"; } catch { }
                    if (_hangLogs++ < 30) MelonLogger.Msg($"[race] bot {id} hangs on the ledge at {Pos(c)} ({an}{tune})");
                }
                catch (Exception e) { if (_hangLogs++ < 30) MelonLogger.Warning("[race] bot hang begin: " + e.Message); }
            }
            public static void GrabUpdate(MotorFunctionMantleStateGrab __instance)
            {
                if (_self || _hang.Count == 0) return;
                try { var mf = __instance.MotorFunction; if (mf != null && _hang.TryGetValue(mf.Pointer, out var h)) h.Natural++; } catch { }
            }
            public static void GrabUpdateState(MotorFunctionMantleStateGrab __instance)
            {
                if (_hang.Count == 0) return;
                try
                {
                    var mf = __instance.MotorFunction; if (mf == null || !_hang.TryGetValue(mf.Pointer, out var h)) return;
                    h.States++;
                    if (!h.Drive && h.Natural == 0 && h.States >= 3)
                    {
                        h.Drive = true;
                        if (_hangLogs++ < 30) MelonLogger.Msg($"[race] bot {h.Bot}: nothing ran its hang's update in {h.States - 1} motor update(s): the server runs it");
                    }
                    if (h.Drive)
                    {
                        _self = true;
                        try { __instance.Update(); h.Ours++; } finally { _self = false; }
                    }
                    float now = Time.time;
                    if (now >= h.NextLog && _hangLogs < 60)
                    {
                        h.NextLog = now + 0.3f; _hangLogs++;
                        var c = __instance.Character;
                        string stick = "?", grab = "?";
                        try
                        {
                            var mt = __instance._moveTask; var dm = mt.DesiredMove; var f = c.transform.forward;
                            float a1 = MathF.Atan2(dm.x, dm.z), a2 = MathF.Atan2(f.x, f.z), da = MathF.Abs((a1 - a2) * 57.29578f) % 360f; if (da > 180f) da = 360f - da;
                            stick = mt.ShouldMove ? $"pushed {da:0} deg off facing" : "not pushed";
                        }
                        catch { }
                        try { grab = __instance._grabTask.isRequested ? "held" : "LET GO"; } catch { }
                        bool up = false; try { up = __instance.ShouldStartClimbingUp(); } catch { }
                        MelonLogger.Msg($"[race] bot {h.Bot} hanging {now - h.T0:0.00} s at {Pos(c)}: pulled onto the ledge {__instance._currentBlendTime * 100f:0}%, stick {stick}, grab {grab}, " +
                                        $"would climb now: {up} (updates: game {h.Natural}, server {h.Ours})");
                    }
                }
                catch (Exception e) { if (_hangLogs++ < 60) MelonLogger.Warning("[race] bot hang update: " + e.Message); }
            }
            public static void GrabEnd(MotorFunctionMantleStateGrab __instance, int nextState)
            {
                try
                {
                    var mf = __instance.MotorFunction; if (mf == null || !_hang.TryGetValue(mf.Pointer, out var h)) return;
                    bool climb = false; try { climb = nextState == __instance._mantleClimbUpStateId; } catch { }
                    if (_hangLogs++ < 60)
                        MelonLogger.Msg($"[race] bot {h.Bot} {(climb ? "climbs up from the ledge" : "drops off the ledge")} after {Time.time - h.T0:0.00} s hanging at {Pos(__instance.Character)} " +
                                        $"(pulled on {__instance._currentBlendTime * 100f:0}%, updates: game {h.Natural}, server {h.Ours})");
                    if (climb) { h.Climbing = true; h.ClimbAt = Time.time; }
                    else { Uncull(h); _hang.Remove(mf.Pointer); }
                }
                catch { }
            }
            public static void ClimbBegin(MotorFunctionMantleStateClimbUp __instance)
            {
                try { if (Bot(__instance, out var mfp, out uint id) && !_hang.ContainsKey(mfp) && _hangLogs++ < 60) MelonLogger.Msg($"[race] bot {id} starts climbing up (no hang seen first)"); } catch { }
            }
            // (5th go, 24 Nov: they climbed, but each climb took 2.3 s on the server. MotorFunctionMantleStateClimbUp.UpdateState
            // (0xC8FDF0) lets a bean controlled where it runs stop climbing once it's past mantleClimbUpMinDuration with the
            // stick pushed: that's how a player's climb ends (they're holding forward), and everyone else's game follows. For
            // anything else it waits for the whole animation. A bot is run here like a player's own bean, so it ends the same way.)
            public static void ClimbUpdateState(MotorFunctionMantleStateClimbUp __instance, ref int __result)
            {
                if (_hang.Count == 0) return;
                try
                {
                    var mf = __instance.MotorFunction; if (mf == null || !_hang.TryGetValue(mf.Pointer, out var h)) return;
                    int idle = mf.InactiveStateID;
                    if (__result == idle) return;
                    var c = __instance.Character; if (c == null || c.IsControlledLocally) return;
                    var mt = __instance._moveTask; if (mt == null || !mt.ShouldMove) return;
                    float min = c.Data.mantleClimbUpMinDuration;
                    if (__instance._climbTimeActive > min)
                    {
                        __result = idle;
                        if (_hangLogs++ < 60) MelonLogger.Msg($"[race] bot {h.Bot} stops climbing {__instance._climbTimeActive:0.00} s in, stick pushed (past the {min:0.00} s a player's climb takes at least)");
                    }
                }
                catch { }
            }
            public static void ClimbEnd(MotorFunctionMantleStateClimbUp __instance)
            {
                try
                {
                    var mf = __instance.MotorFunction; if (mf == null || !_hang.TryGetValue(mf.Pointer, out var h)) return;
                    if (_hangLogs++ < 60) MelonLogger.Msg($"[race] bot {h.Bot} finished climbing up after {Time.time - h.ClimbAt:0.00} s, at {Pos(__instance.Character)}");
                    Uncull(h); _hang.Remove(mf.Pointer);
                }
                catch { }
            }
        }

        // ---------------------------------------------------------------- The Whirlygig's conveyor skip
        // (The conveyor, then the yellow blocks at the start: some of the bots jump dive at the very end of the conveyor
        // onto the blue platform in front; if that fails, they jump and climb the wall.) From the level file
        // (FallGuy_Gauntlet_03): the ramp's conveyor runs up +z, x -6.55..-1.45, its top end at z 13.0, y 40.3; flat floor
        // from there (y 40.25) to the raised blue platform's front wall at z 21.1, its top at y 43.65 (3.4 m up); the two
        // yellow blocks (1.9 m) stand either side, x -11.9..-7.1 and -0.9..3.9, z 16.15..18.85, so the conveyor's lane runs
        // straight between them to the wall. Half the bots (picked once each): straight up the belt, jump at its very end,
        // dive at the top of the jump. Short of the top: walk up to the wall in that lane and jump at it till they mantle
        // (4 tries), else the usual way over a yellow block.
        private const float WgConvX0 = -6.3f, WgConvX1 = -1.7f, WgConvEndZ = 13.0f, WgWallZ = 21.1f, WgTopY = 43.65f, WgFloorY = 40.25f;
        private static int _rcWgLogs, _rcWgPenSpots;
        // (the round's tally, logged every 10 s while it changes: the per-bot lines stop after 60)
        private static readonly int[] _wgN = new int[22];
        private const int WgNSkip = 0, WgNUsual = 1, WgNBelt = 2, WgNJump = 3, WgNDive = 4, WgNShort = 5, WgNMantle = 6, WgNBlocks = 7, WgNKnocked = 8, WgNMissed = 9,
                          WgNWallTries = 10, WgNWallTime = 11, WgNWallAway = 12, WgNBlkStart = 13, WgNBlkOn = 14, WgNBlkUp = 15, WgNBlkGap = 16, WgNBlkGiveUp = 17, WgNWallStart = 18,
                          WgNCorner = 19;
        private static int _wgSumHash; private static float _wgSumAt;
        private static void WgCount(int i) => _wgN[i]++;
        private static void WgSummary(float now)
        {
            if (now < _wgSumAt) return;
            _wgSumAt = now + 10f;
            int h = 17; foreach (int v in _wgN) h = h * 31 + v;
            if (h == _wgSumHash) return;
            _wgSumHash = h;
            MelonLogger.Msg($"[race] Whirlygig skip so far: {_wgN[WgNSkip]} bot(s) going for it, {_wgN[WgNUsual]} the usual way; {_wgN[WgNBelt]} got on the conveyor, " +
                            $"{_wgN[WgNMissed]} didn't make it onto it, {_wgN[WgNKnocked]} knocked off it; {_wgN[WgNJump]} jumped off its end: {_wgN[WgNDive]} made the dive, " +
                            $"{_wgN[WgNShort]} came up short. At the wall: {_wgN[WgNWallStart]} went at it, {_wgN[WgNMantle]} mantled up, {_wgN[WgNBlocks]} gave up " +
                            $"({_wgN[WgNWallTries]} after 7 jumps, {_wgN[WgNWallTime]} after 20 s, {_wgN[WgNWallAway]} knocked away). Yellow blocks: {_wgN[WgNBlkStart]} went for one, " +
                            $"{_wgN[WgNBlkOn]} got up on it, {_wgN[WgNBlkUp]} got from it onto the blue platform, {_wgN[WgNBlkGap]} dropped behind it (to the wall), {_wgN[WgNBlkGiveUp]} gave up. First fan: {_wgN[WgNCorner]} got out of a side corner back to the middle, {_wgN[WgNCorner + 1]} didn't");
        }
        // (2nd go, 24 Nov: dive 0.07 s later, and they didn't climb the wall: 0 of 9 got up in 4 jumps
        // each. In this build a mantle is a ledge grab: the motor only hangs on a ledge with the grab button held and a ledge
        // in the grab task (MotorFunctionMantle.CanHang, GameAssembly 0xC91140). For a bean someone plays, its own game finds
        // the ledge (CheckForMantleTarget) and sends it along with the button; for a character the server runs (a bot)
        // nothing ever looks, so it never had one. Now the bot asks the game's own check while it's in the air at the wall,
        // puts what it finds in its grab task the way a player's game does, and holds grab.)
        private static readonly Dictionary<uint, MotorFunctionMantle> _rcMantle = new Dictionary<uint, MotorFunctionMantle>();
        private static int _rcMantleLogs;
        private static bool RaceMantleTry(Bot b, MotorTaskCollection tasks)
        {
            try
            {
                if (!_rcMantle.TryGetValue(b.NetId, out var mf) || mf == null)
                {
                    mf = b.Agent.GetMotorFunction<MotorFunctionMantle>(); _rcMantle[b.NetId] = mf;
                    if (mf != null) { BotMantlePatch.Apply(); BotMantlePatch.Bots[mf.Pointer] = b.NetId; }
                }
                if (mf == null) return false;
                var gt = tasks.GetTask<MotorTaskGrab>();
                if (gt == null) return false;
                if (!mf.CheckForMantleTarget()) return false;
                if (gt.mantleGrabTarget == null) gt.mantleGrabTarget = new GrabTarget();
                mf.grabTarget.CopyChangesTo(gt.mantleGrabTarget);
                gt.mantleLocalDirection = mf.MantleLocalDirection;
                gt.mantleLocalPosition = mf.MantleLocalPosition;
                gt.isRequested = true;
                return true;
            }
            catch (Exception e) { if (_rcMantleLogs++ < 5) MelonLogger.Warning($"[race] bot {b.NetId}: looking for a ledge to mantle failed: {e.Message}"); return false; }
        }
        private static void RaceMantleRelease(MotorTaskCollection tasks)
        {
            try { var gt = tasks.GetTask<MotorTaskGrab>(); if (gt != null) { gt.isRequested = false; gt.mantleGrabTarget?.Clear(); } } catch { }
        }
        private static void RaceWgSkip(Bot b, RcState s, MotorTaskCollection tasks, Vector3 p, Vector3 vel, bool grounded, ref Vector3 move, ref bool wantJump, ref bool wantDive, float now)
        {
            if (!s.WgDecided)
            {
                s.WgDecided = true; s.WgSkip = _rng.NextDouble() < 0.8;      // (80% go for it, was half)
                WgCount(s.WgSkip ? WgNSkip : WgNUsual);
            }
            WgSummary(now);
            if (RaceWgCorner(b, s, p, ref move, ref wantJump, ref wantDive, now)) return;
            if (s.WgPhase == 4) return;
            bool log = _rcWgLogs < 60;
            if (!s.WgSkip && s.WgPhase == 0)
            {
                // the usual way: up a yellow block, then up onto the blue platform (see RaceWgBlocks)
                if (!grounded || p.z < 11.5f || p.z > 19.0f || p.y < 39.5f || p.y > 42.6f || p.x < -16f || p.x > 9f) return;
                WgStartBlocks(s, p, now);
                if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} at the yellow blocks ({p.x:0.0},{p.y:0.0},{p.z:0.0}): goes up the one at x {s.WgBlockX:0.0}"); }
            }
            if (s.WgPhase >= 10) { RaceWgBlocks(b, s, tasks, p, vel, grounded, ref move, ref wantJump, ref wantDive, now, log); return; }
            if (s.WgPhase == 0)
            {
                // (24 Nov: a lot still jumped on the yellow blocks. The start mat and the ramp up to the yellow blocks are
                // 20.7 m wide (COL_FloorMat03, COL_Ramp01, x -14.4..6.4) and the conveyor is only the middle 5.1 m of it
                // (x -6.55..-1.45); the yellow blocks (PB_solidBlock04 at x -9.5 and 1.5) sit straight up the course from
                // the two sides. Only bots that happened to run up the middle were ever on the belt, so most of the "80%"
                // never got the chance and went up the sides onto the blocks. Now a bot going for it heads for the belt from
                // wherever it is on the mat or the ramp, on a straight line that has it on the belt by z 8, like a player
                // lining up the skip.)
                bool onBelt = p.x >= WgConvX0 - 0.3f && p.x <= WgConvX1 + 0.3f && p.z >= -1f && p.z <= WgConvEndZ - 1.2f && p.y >= 34f && p.y <= 41.5f;
                if (!onBelt)
                {
                    bool onRamp = p.x > -15f && p.x < 7f && p.z > -11f && p.z < WgConvEndZ - 1.2f && p.y > 34f && p.y < 41.5f;
                    if (!onRamp) return;
                    if (!grounded) return;        // (a jump or a knock: carry on once it's down)
                    if (p.z > 9f && (p.x < WgConvX0 - 1.5f || p.x > WgConvX1 + 1.5f))
                    {
                        s.WgPhase = 0; s.WgSkip = false; WgCount(WgNMissed);         // (up a yellow block instead, RaceWgBlocks)
                        if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} didn't get onto the conveyor in time, at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): the usual way"); }
                        return;
                    }
                    float xc0 = Math.Clamp(p.x, -5.4f, -2.6f), dx = xc0 - p.x;
                    float ahead = Math.Max(8f - p.z, 1.5f);
                    float lat = Math.Clamp(dx / ahead, -1.5f, 1.5f);
                    move = V3(lat, 0f, 1f).normalized;
                    wantJump = false; wantDive = false; s.ClimbPushUntil = 0f;
                    s.Doing = "to-conveyor";
                    return;
                }
                s.WgPhase = 1; s.WgAt = now; WgCount(WgNBelt);
                if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} on the conveyor at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): goes for the jump-dive off its end onto the blue platform"); }
            }
            if (s.WgPhase == 1)
            {
                // straight up the belt, kept between its edges; jump at its very end
                if (p.x < WgConvX0 - 1.2f || p.x > WgConvX1 + 1.2f || p.z < -2f || now - s.WgAt > 8f)
                {
                    s.WgPhase = 0; s.WgSkip = false; WgCount(WgNKnocked);
                    if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} knocked off its run up the conveyor at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): the usual way"); }
                    return;
                }
                float xc = Math.Clamp(p.x, -5.4f, -2.6f);
                move = V3(Math.Clamp((xc - p.x) * 0.8f, -0.4f, 0.4f), 0f, 1f).normalized;
                wantJump = false; wantDive = false; s.ClimbPushUntil = 0f;
                s.Doing = "conveyor-skip";
                if (grounded && p.z >= WgConvEndZ - 0.6f)
                {
                    wantJump = true; s.WgPhase = 2; s.WgAt = now; s.WgDiveAt = now + 0.31f; s.WgDived = false; WgCount(WgNJump);      // (0.24 s first; 0.07 s later is better)
                    if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} jumps off the end of the conveyor at ({p.x:0.0},{p.y:0.0},{p.z:0.0})"); }
                }
                return;
            }
            if (s.WgPhase == 2)
            {
                // in the air: hold forward, dive at the top of the jump; then see where it came down
                move = V3(0f, 0f, 1f); wantJump = false; s.ClimbPushUntil = 0f; s.Doing = "conveyor-skip";
                if (!s.WgDived && now >= s.WgDiveAt) { wantDive = true; s.WgDived = true; } else wantDive = false;
                if (p.y > WgTopY - 0.5f && p.z > WgWallZ - 0.3f)
                {
                    s.WgPhase = 4; WgCount(WgNDive);
                    if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} made the jump-dive onto the blue platform, at ({p.x:0.0},{p.y:0.0},{p.z:0.0}) {now - s.WgAt:0.0} s after jumping"); }
                    return;
                }
                if ((grounded && now - s.WgAt > 0.6f && p.y < WgTopY - 1f) || now - s.WgAt > 3f)
                {
                    WgCount(WgNShort); WgStartWall(s, p, now);
                    if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} came up short of the blue platform, at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): jumps at the wall to mantle up"); }
                }
                return;
            }
            // phase 3: up to the wall and jump at it till it mantles up
            if (WgHoldLedge(b, s, tasks, ref move, ref wantJump, ref wantDive, now)) return;
            if (p.y > WgTopY - 0.5f && p.z > WgWallZ - 0.5f)
            {
                s.WgPhase = 4; RaceMantleRelease(tasks); WgCount(WgNMantle);
                if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} mantled up the wall onto the blue platform ({s.WgTries} jump(s), {s.WgLedges} ledge grab(s))"); }
                return;
            }
            // (24 Nov, 2nd round with the tally: 33 came up short, 15 mantled, 18 gave up. They all queued for the same 4 m of wall
            // (x -6..-2, the lane between the blocks) and jumped into each other, and had 4 jumps / 12 s. The wall is 40 m wide and
            // the strip behind the blocks (z 18.85..21.1) is open, so each bot now takes its own spot a few metres either side of
            // where it came down, moves along a bit after every two misses, and has 7 jumps / 20 s.)
            int why = s.WgTries >= 7 ? WgNWallTries : now - s.WgAt > 20f ? WgNWallTime : p.z < WgConvEndZ - 3f || p.x < -17f || p.x > 10f ? WgNWallAway : -1;
            if (why >= 0)
            {
                s.WgPhase = 4; RaceMantleRelease(tasks); WgCount(WgNBlocks); WgCount(why);
                if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} couldn't mantle the wall ({s.WgTries} jump(s), the game's ledge check found the ledge {s.WgLedges} time(s), at ({p.x:0.0},{p.y:0.0},{p.z:0.0})): the usual way from here"); }
                return;
            }
            float dxw = s.WgWallX - p.x;
            float dz = WgWallZ - 0.5f - p.z;
            // (round a yellow block's side: get into the strip behind the blocks before going sideways)
            float latMax = p.z < 19.0f && WgBehindBlock(p.x + Math.Sign(dxw) * 1.2f) ? 0.15f : 1f;
            move = V3(Math.Clamp(dxw * 0.8f, -latMax, latMax), 0f, dz > 0.2f ? 1f : 0.5f).normalized;
            wantDive = false; s.ClimbPushUntil = 0f; s.Doing = "mantle-wall";
            wantJump = false;
            if (grounded && p.y < WgFloorY + 0.8f && WgWallZ - p.z < 1.6f && MathF.Abs(dxw) < 1.2f && now >= s.WgJumpCd)
            {
                wantJump = true; s.WgTries++; s.WgJumpCd = now + 1.1f; s.WgGrabFrom = now + 0.08f;
                if (s.WgTries % 2 == 0) s.WgWallX = WgPickWallX(p.x);
            }
            WgAirGrab(b, s, tasks, p, grounded, now, log);
        }

        // The first fan's side corners (24 Nov: bots in the corner of the raised side mat to the right of the first fan
        // try to walk to the middle opening, but there isn't enough time, so the fan hits them). The fan
        // (PB_Propellor_2BladeACW, axle at x -4, y 58.8, z 33; blades 33.8 m long and ~4 m wide, 4.5 m deep:
        // z 30.75..35.25) comes down to the floor only in the middle. Out on the side mats (COL_FloorMat06, top 43.65) a blade
        // passes over a standing bean's head from 7.5 m right of the axle's line outwards (11.5 m from it: the blade's lowest
        // edge there is 46.7, 1.3 m over a bean). The blades fling bots out there; the course's way from there goes along
        // under the blades to the middle, and the blade comes round first.
        // 1st go: out to that safe strip by the bouncy slope's foot, along it past the fan and down the back of the ramp
        // into the middle. That had them walking in the wrong direction. The log: they
        // all stopped at z 35.7 against the mat's back rail
        // (it's at ~36.1, not the mat box's 37.75), still inside the blades' depth, and there's no way round behind them.
        // 2nd go: the way out is back the way they came. Sideways out of the blades' reach if under it, back along the safe
        // strip (x 8.0..8.6) onto the blue platform, over to the middle of its front edge (z 26.3, clear of the blades by 4 m)
        // and from there the usual: drop off in the middle and time the fan with everyone else. Left side mirrored about the
        // axle (x' = -8 - x).
        private static bool RaceWgCorner(Bot b, RcState s, Vector3 p, ref Vector3 move, ref bool wantJump, ref bool wantDive, float now)
        {
            float xr = p.x >= -4f ? p.x : -8f - p.x;          // right-side coordinates (mirrored on the left)
            float sx = p.x >= -4f ? 1f : -1f;
            if (s.WgCorner == 4 && now - s.WgCornerAt > 3f) s.WgCorner = 0;      // (lost its way out: may try again in a bit)
            if (s.WgCorner == 5)
            {
                // back at the middle: for a while, if its way pulls it back over toward the side mat, keep it in the middle
                // (its way from out there went along the side mat; from the middle it should drop off right there)
                if (now - s.WgCornerAt > 10f || p.y < 42.8f) { s.WgCorner = 0; return false; }
                // (only off the side mat's edge: a way through the fan at x 3.3 is fine, and pushing those back to 0.5 kept
                // them hovering over the platform's edge instead of waiting for the blade)
                if (p.y < 43.2f || p.z < 25.0f || xr < 4.2f) return false;
                float gx = -1f, gz = p.z > 27.5f ? -0.4f : 0f;
                float gl = MathF.Sqrt(gx * gx + gz * gz);
                move = V3(gx * sx / gl, 0f, gz / gl); wantJump = false; wantDive = false; s.Doing = "fan-corner-round";
                s.FanWaitSince = -1f;
                return true;
            }
            if (s.WgCorner == 0)
            {
                if (p.y < 43.2f || p.y > 44.6f || xr < 4.6f || xr > 9.6f || p.z < 28.6f || p.z > 36.3f) return false;
                s.WgCorner = 1; s.WgCornerAt = now;
                if (_rcWgLogs < 60) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} on the side mat by the first fan at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): back out of the blades' way, round to the middle"); }
            }
            if (s.WgCorner == 4) return false;
            bool done = s.WgCorner == 3 && xr < 1.0f;
            bool lost = now - s.WgCornerAt > 14f || p.y < 42.8f || xr > 11.5f || p.z < 21.5f;
            if (done || lost)
            {
                s.WgCorner = done ? 5 : 4; WgCount(done ? WgNCorner : WgNCorner + 1); s.FanWaitSince = -1f;
                if (_rcWgLogs < 60) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} {(done ? "is back at the middle in front of the first fan" : "lost its way out of the side corner")} at ({p.x:0.0},{p.y:0.0},{p.z:0.0}) after {now - s.WgCornerAt:0.0} s"); }
                s.WgCornerAt = now;
                return false;
            }
            bool inBand = p.z > 29.8f && p.z < 36.4f;
            if (s.WgCorner == 1 && !(xr < 7.5f && inBand)) s.WgCorner = 2;
            if (s.WgCorner == 2 && p.z < 27.0f) s.WgCorner = 3;
            float mx, mz;
            if (s.WgCorner == 1) { mx = 1f; mz = -0.3f; s.Doing = "fan-corner-out"; }              // under the blades' reach: straight out sideways
            else if (s.WgCorner == 2) { mx = Math.Clamp((Math.Clamp(xr, 8.0f, 8.6f) - xr) * 0.8f, -0.5f, 0.5f); mz = -1f; s.Doing = "fan-corner-back"; }
            else { mx = Math.Clamp((0.5f - xr) * 0.5f, -1f, 1f) * (xr > 7.0f && p.z > 27.6f ? 0f : 1f); mz = Math.Clamp((26.3f - p.z) * 0.6f, -1f, 0.6f); if (MathF.Abs(mx) < 0.05f && MathF.Abs(mz) < 0.05f) mx = -1f; s.Doing = "fan-corner-round"; }
            float l = MathF.Sqrt(mx * mx + mz * mz);
            move = V3(mx * sx / l, 0f, mz / l);
            wantJump = false; wantDive = false; s.ClimbPushUntil = 0f;
            // (24 Nov: back in the middle they didn't wait for the fan like the others, they jumped whether it was about
            // to hit them or not. The fan code kept timing them all the way round, so its wait clock (FanWaitSince) had been
            // running for 10 s or more by the time they got back, and past 3 s of waiting it lets a bot go regardless. It starts
            // again from when they're back in front of the fan.)
            s.FanWaitSince = -1f;
            return true;
        }

        // the yellow blocks (PB_solidBlock04: x -11.9..-7.1 and -0.9..3.9, z 16.15..18.85, top 42.05, 1.8 m over the floor) and
        // the blue platform's wall behind them (z 21.1, top 43.65, 1.6 m over a block, 2.25 m behind its back)
        private const float WgBlkZ0 = 16.15f, WgBlkZ1 = 18.85f, WgBlkTopY = 42.05f;
        private static bool WgBehindBlock(float x) => (x > -12.3f && x < -6.7f) || (x > -1.3f && x < 4.3f);
        private static float WgPickWallX(float x) => Math.Clamp(x + (float)(_rng.NextDouble() * 7.0 - 3.5), -14f, 7f);
        private static void WgStartWall(RcState s, Vector3 p, float now)
        {
            s.WgPhase = 3; s.WgTries = 0; s.WgJumpCd = now + 0.5f; s.WgAt = now; s.WgWallX = WgPickWallX(p.x); s.WgGrabFrom = 0f; s.WgLedgeNow = false;
            WgCount(WgNWallStart);
        }
        private static void WgStartBlocks(RcState s, Vector3 p, float now)
        {
            float bx = p.x < -4f ? -9.5f : 1.5f;
            s.WgBlockX = bx + (float)(_rng.NextDouble() * 2.8 - 1.4);
            s.WgPhase = 10; s.WgTries = 0; s.WgJumpCd = now + 0.3f; s.WgAt = now; s.WgRouteAt = now; s.WgGrabFrom = 0f; s.WgLedgeNow = false; s.WgOnBlock = false; s.WgBackUp = false;
            WgCount(WgNBlkStart);
        }
        // while its mantle is on (hanging, or climbing up): hold grab and push up the course, like a player does
        private static bool WgHoldLedge(Bot b, RcState s, MotorTaskCollection tasks, ref Vector3 move, ref bool wantJump, ref bool wantDive, float now)
        {
            bool onLedge = false;
            try { onLedge = _rcMantle.TryGetValue(b.NetId, out var mfn) && mfn != null && mfn.IsActive; } catch { }
            if (!onLedge) { s.WgHangAt = 0f; return false; }
            if (s.WgHangAt <= 0f) s.WgHangAt = now;
            if (now - s.WgHangAt < 3f)
            {
                move = V3(0f, 0f, 1f); wantJump = false; wantDive = false; s.ClimbPushUntil = 0f; s.Doing = "mantle";
                try { var gt = tasks.GetTask<MotorTaskGrab>(); if (gt != null) gt.isRequested = true; } catch { }
                return true;
            }
            RaceMantleRelease(tasks);       // (stuck hanging 3 s: let go, and try again)
            return true;
        }
        // in the air off one of those jumps: look for the ledge like a player's game does, and hold grab on it
        // (3rd go: the motor's own hang check (CanHang) takes a ledge from the grab task only for a bean on a game server proper;
        // a bean someone plays looks for its own ledge right there. BotMantlePatch makes a bot's CanHang do what a player's
        // does. Grab is held for the whole jump, the way a player holds it, so the motor asks when it's ready.)
        private static void WgAirGrab(Bot b, RcState s, MotorTaskCollection tasks, Vector3 p, bool grounded, float now, bool log)
        {
            if (!grounded && s.WgGrabFrom > 0f && now >= s.WgGrabFrom && now < s.WgGrabFrom + 1.0f)
            {
                if (RaceMantleTry(b, tasks) && !s.WgLedgeNow)
                { s.WgLedgeNow = true; s.WgLedges++; if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} has the ledge at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): holds grab to mantle up"); } }
                try { var gt = tasks.GetTask<MotorTaskGrab>(); if (gt != null) gt.isRequested = true; } catch { }
            }
            else if (grounded && now > s.WgGrabFrom + 0.3f && s.WgGrabFrom > 0f) { s.WgLedgeNow = false; s.WgGrabFrom = 0f; RaceMantleRelease(tasks); }
        }

        // (24 Nov: the ones going the usual way faced the block and kept jumping but never got on, and once up they tried
        // to jump dive but usually failed. The course's own step-up code went at the block's side from right against
        // it, and dived off the top, which drops you short of a ledge 1.6 m higher. Now, like a player: a running jump at the
        // block's front face; on top, run to its back edge and jump at the platform's wall holding grab, no dive (that wall
        // can be mantled). Dropped into the gap behind the block: the wall mantle from there. 15 s for the lot, then the
        // course's own way.
        // 2nd go (the yellow block can't be climbed): so it has to be a clean jump. A jump puts the feet ~2 m up at
        // its top, 0.41 s in (g ~23.6, HoopsBot); they're over the block's 1.8 m only from 0.30 to 0.53 s into it. Jumped from
        // right against the face (what they did), they're past the top by the time they'd get over it. At a run, the front of
        // the bean has to reach the face in that window, so it takes off 0.4 s worth of its speed out from the face (3.7 m at
        // full pace, 2.3 m at 4.5 m/s, the least it goes at), square on. Too close or too slow: back off down the ramp, 2.5 m
        // more run-up, and go at it again.)
        private static void RaceWgBlocks(Bot b, RcState s, MotorTaskCollection tasks, Vector3 p, Vector3 vel, bool grounded, ref Vector3 move, ref bool wantJump, ref bool wantDive, float now, bool log)
        {
            if (WgHoldLedge(b, s, tasks, ref move, ref wantJump, ref wantDive, now)) return;
            wantJump = false; wantDive = false; s.ClimbPushUntil = 0f;
            if (p.y > WgTopY - 0.5f && p.z > WgWallZ - 0.5f)
            {
                s.WgPhase = 4; RaceMantleRelease(tasks); WgCount(WgNBlkUp);
                if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} got up the yellow block onto the blue platform, {now - s.WgRouteAt:0.0} s after starting"); }
                return;
            }
            bool onTop = p.y > WgBlkTopY - 0.25f && p.y < WgBlkTopY + 0.9f && p.z > WgBlkZ0 - 0.2f && p.z < WgBlkZ1 + 0.3f && WgBehindBlock(p.x);
            if (grounded && onTop && !s.WgOnBlock) { s.WgOnBlock = true; s.WgPhase = 11; s.WgTries = 0; s.WgJumpCd = now + 0.15f; WgCount(WgNBlkOn); }
            if (grounded && p.y < WgFloorY + 0.6f && p.z > WgBlkZ1 + 0.1f)
            {
                // in the gap behind the blocks (dropped off the back, or walked round): the wall from here
                WgCount(WgNBlkGap); WgStartWall(s, p, now); s.WgSkip = true;
                if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} dropped behind the yellow block at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): mantles the wall from there"); }
                return;
            }
            if (now - s.WgRouteAt > 15f || p.z < 9f || p.x < -17f || p.x > 10f)
            {
                s.WgPhase = 4; RaceMantleRelease(tasks); WgCount(WgNBlkGiveUp);
                if (log) { _rcWgLogs++; MelonLogger.Msg($"[race] bot {b.NetId} gave up on the yellow block at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): the course's own way"); }
                return;
            }
            if (s.WgPhase == 11 && grounded && p.y < WgFloorY + 0.6f && p.z < WgBlkZ0) { s.WgPhase = 10; s.WgOnBlock = false; s.WgBackUp = true; }    // fell off the front: once more
            if (s.WgPhase == 10)
            {
                // a running jump at the block's front face, square on
                float dx = s.WgBlockX - p.x;
                const float BeanR = 0.45f, Lead = 0.4f;
                float takeoff = WgBlkZ0 - BeanR - Lead * Math.Max(vel.z, 4.5f);       // where to leave the ground at this speed
                float lastOff = WgBlkZ0 - BeanR - Lead * 4.5f + 0.3f;                  // past here it's too close at any speed
                if (!grounded) { move = V3(0f, 0f, 1f); s.Doing = "block-jump"; }
                else
                {
                    if (!s.WgBackUp && p.z > lastOff && p.y < WgFloorY + 0.6f) s.WgBackUp = true;     // too close to take off: back off
                    if (s.WgBackUp && p.z < lastOff - 3.6f) s.WgBackUp = false;
                    if (s.WgBackUp)
                    {
                        move = V3(Math.Clamp(dx * 0.6f, -0.6f, 0.6f), 0f, -1f).normalized; s.Doing = "block-runup";
                    }
                    else
                    {
                        bool far = p.z < lastOff - 2.6f;
                        move = V3(Math.Clamp(dx * 0.8f, far ? -1f : -0.35f, far ? 1f : 0.35f), 0f, 1f).normalized;
                        s.Doing = "to-block";
                        if (p.z >= takeoff - 0.3f && now >= s.WgJumpCd)
                        {
                            if (vel.z >= 4.5f && MathF.Abs(dx) < 0.9f) { wantJump = true; s.WgTries++; s.WgJumpCd = now + 0.8f; s.WgGrabFrom = 0f; }
                            else s.WgBackUp = true;          // there, but too slow or not square on
                        }
                    }
                }
                return;
            }
            else
            {
                // on top: to its back edge and jump at the platform's wall, holding grab (no dive)
                float dx = Math.Clamp(p.x, s.WgBlockX < -4f ? -11.3f : -0.3f, s.WgBlockX < -4f ? -7.7f : 3.3f) - p.x;
                move = V3(Math.Clamp(dx * 0.8f, -0.4f, 0.4f), 0f, 1f).normalized;
                s.Doing = "block-top";
                if (!grounded) move = V3(0f, 0f, 1f);
                if (grounded && onTop && p.z > WgBlkZ1 - 0.6f && now >= s.WgJumpCd)
                {
                    wantJump = true; s.WgTries++; s.WgJumpCd = now + 1.0f; s.WgGrabFrom = now + 0.08f;
                }
            }
            WgAirGrab(b, s, tasks, p, grounded, now, log);
        }

        // ---------------------------------------------------------------- Fall Mountain's hammers
        //
        // (23 Nov: before the colourful steps at the end the bots walked into the hammers and got pushed back. They
        // should go with the hammer's swing, so it pushes them forward instead.) A hammer spins round its post:
        // on one side of the post its head sweeps up the course, on the other back down it. Players go past on the side where
        // it comes from behind them, and get knocked on up. Bots now steer for that side, a little over half the head's reach
        // out from the post, and their dodging no longer counts a head coming from behind as danger. (Noobs: half of them don't
        // know the trick.)
        private static int _rcHamLogs, _rcTiltLogs;
        private static readonly HashSet<RaceHaz> _rcHamWhy = new HashSet<RaceHaz>();
        // its head at step k sweeps (roughly) the way (wx, wz) the bot is going
        private static bool RaceHammerPushesOn(RaceHaz h, int k, float wx, float wz)
        {
            if (!h.Rot || h.RotTilted || h.RotN <= 10) return false;
            float rx = h.Px[k] - h.RotPx, rz = h.Pz[k] - h.RotPz;
            float tx = -rz * h.RotW, tz = rx * h.RotW, tl = MathF.Sqrt(tx * tx + tz * tz);
            return tl > 0.5f && (tx * wx + tz * wz) / tl > 0.3f;
        }
        // (2nd go, 23 Nov, from a video of a player going up the far right by the rail: the first row's hammer there doesn't reach it,
        // the second row's sweeps you on up there. The bots took the nearest hammer only, and mostly not even that (its box
        // turns with it, and at some angles it counted as too big to dodge, and dropped out), so they piled into the middle
        // and got knocked back again and again. Now: every hammer in the next 16 m, and a line across the way that, for each
        // of them, is either out of its reach or on its sweep-up side, as near as there is to where the bot is going.)
        // (3rd go, 23 Nov: the hammers turn at ~350 deg/s, a full turn a second, and their box tilts as they go, which
        // had them counted as "not flat" and left out; now read off their own rotation. With them seen, the bots still
        // flip-flopped between the line left of one hammer and right of the next, stood in front of them waiting for a
        // gap that never comes at that speed (dodging), and moved only once hit: three of them parked
        // between the two right-hand hammers. So now each bot picks its line ONCE as it comes up the slope, for both rows
        // together, and keeps it: x where each hammer is out of reach or sweeps it on up. Some take the rails, like players do,
        // past every head's reach (x ~23.5 right, ~-20.5 left); the rest the sweep-up lines next to the posts, spread out.
        // It gets across to its line before the heads' reach (sideways if it must), and doesn't stop for the hammers.
        // Half the noobs don't know which side: they pick by nearness only, until a hammer knocks them back.)
        private static readonly List<(float x, float z, float y0, float reach, float good, RaceHaz h)> _rcHamSec = new List<(float, float, float, float, float, RaceHaz)>();
        private static int _rcHamPicks, _rcHamDone, _rcFmSideLogs;
        // (4th go, 23 Nov: past the small hammers at the top the way narrows to the orange ramp between two purple walls,
        // gold posts on the corners. Lines that kept clear of the hammers ran straight into those: bots pushed on into a
        // wall or a post for good. Now the line has to go on: floor all along it, from just before the heads' reach to 6 m
        // past the last row, 0.8 m either side too, each metre nearer the finish than the one before.)
        private static bool RaceHamLineOk(RaceMap m, float x, float zA, float zB, float y)
        {
            var F = RF(m);
            if (F == null || F.Dist == null) return true;
            int n0 = RaceNodeLevelXZ(m, x, zA, y - 1f, 3f, 4f);
            if (n0 < 0 || float.IsInfinity(F.Dist[n0])) return false;
            float yy = m.H[n0], d = F.Dist[n0], dA = d;
            for (float z = zA + 1f; z <= zB + 0.01f; z += 1f)
            {
                int n = RaceNodeLevelXZ(m, x, z, yy, 1.5f, 2f);
                if (n < 0 || float.IsInfinity(F.Dist[n]) || F.Dist[n] > d + 0.5f) return false;
                if (RaceNodeLevelXZ(m, x - 0.8f, z, yy, 1.5f, 2f) < 0 || RaceNodeLevelXZ(m, x + 0.8f, z, yy, 1.5f, 2f) < 0) return false;
                d = F.Dist[n]; yy = m.H[n];
            }
            return d < dA - 0.5f * (zB - zA);
        }
        private static void RaceHammerSide(Bot b, RcState s, RaceMap m, Vector3 p, ref Vector3 move, float now, bool grounded)
        {
            // (the course runs up +z through both sets of hammers)
            if (s.HamOn && (p.z > s.HamEndZ || p.z < s.HamFirstZ - 65f || now - s.HamAt > 40f))
            {
                s.HamOn = false;
                if (p.z > s.HamEndZ && _rcHamDone++ < 30)
                    MelonLogger.Msg($"[race] bot {b.NetId} past the hammers (line x {s.HamX:0.0}{(s.HamRail ? ", the rail" : "")}) in {now - s.HamAt:0.0} s, hit {s.Hits - s.HamHits} time(s) on the way");
            }
            bool knows = !(s.Skill == Noob && (b.NetId & 1) == 0) || s.HamLearned;
            // knocked back before the hammers on a line that didn't work: pick again (and a noob now knows which side)
            if (s.HamOn && s.Hits > s.HamHits && p.z < s.HamFirstZ - 1f && now - s.HitAt > 0.6f && now - s.HitAt < 3f && now - s.HamAt > 1.5f)
            {
                if (!knows) s.HamLearned = knows = true;
                s.HamOn = false;
            }
            // (and if it's getting nowhere on it, neither forward nor across to it, for 2 s: give it up, the usual way on)
            if (s.HamOn)
            {
                float prog = p.z - 0.8f * Math.Abs(s.HamX - p.x);
                if (prog > s.HamProg + 0.3f) { s.HamProg = prog; s.HamProgAt = now; }
                else if (now - s.HamProgAt > 2f && now - s.HitAt > 1f)
                {
                    s.HamOn = false; s.HamSkipZ = s.HamFirstZ; s.HamSkipUntil = now + 5f;
                    if (_rcHamDone++ < 30) MelonLogger.Msg($"[race] bot {b.NetId} gives up its line at x {s.HamX:0.0} through the hammers: stuck at ({p.x:0.0},{p.y:0.0},{p.z:0.0})");
                }
            }
            if (!s.HamOn)
            {
                if (!grounded) return;
                _rcHamSec.Clear();
                float near = 99f;
                foreach (var h in _rcHaz)
                {
                    if (!h.Rot || h.C == null) continue;
                    float along = h.RotPz - p.z;
                    if (along < 1f || along > 55f || Math.Abs(h.RotPx - p.x) > 45f) continue;
                    float y0 = h.B.min.y, y1 = h.B.max.y;
                    string why = h.RotTilted ? "not flat" : h.RotN <= 10 ? "not read yet" : Math.Abs(h.RotW) < 0.3f ? "too slow" : h.RotR < 0.5f ? "the hub"
                               : p.y < y0 - 22f || p.y > y1 + 1f ? "at another height" : null;
                    if (why != null)
                    {
                        if (_rcHamWhy.Count < 12 && _rcHamWhy.Add(h) && why != "at another height")
                            MelonLogger.Msg($"[race] hammer-line leaves out '{h.Name}' for bot {b.NetId} at ({p.x:0.0},{p.y:0.0},{p.z:0.0}), {along:0} m ahead: {why} " +
                                            $"(by its box: spins {h.RotW:0.00} rad/s, {h.RotN} readings, {h.RotR:0.0} m out, y {y0:0.0}..{y1:0.0}; by its own turning: {-h.RotYaw:0.00} rad/s, axis up {h.RotAxY:0.00}, {h.RotQN} readings)");
                        continue;
                    }
                    float reach = h.RotR + 0.5f * Math.Max(h.RotSpan, Math.Max(h.B.size.x, h.B.size.z)) + 0.4f;
                    _rcHamSec.Add((h.RotPx, h.RotPz, y0, reach, h.RotW > 0f ? 1f : -1f, h));     // good: +1 = on its +x side
                    near = Math.Min(near, along - reach);
                }
                // (24 Nov: picked ~40 m back, not 18: the turn onto it was too sharp; now it drifts over to it on the way up)
                if (_rcHamSec.Count == 0 || near > 40f) return;
                // the rows of this stretch only (not the next set further up)
                float z0 = float.MaxValue; foreach (var t in _rcHamSec) z0 = Math.Min(z0, t.z);
                _rcHamSec.RemoveAll(t => t.z > z0 + 12f);
                if (now < s.HamSkipUntil && Math.Abs(z0 - s.HamSkipZ) < 1f) return;
                float zA = float.MaxValue, zB = float.MinValue, yA = 0f;
                foreach (var t in _rcHamSec) { if (t.z - t.reach < zA) { zA = t.z - t.reach; yA = t.y0; } zB = Math.Max(zB, t.z); }
                zA -= 1f; zB += 6f;
                bool rail = knows && _rng.NextDouble() < (s.Skill == Pro ? 0.5 : s.Skill == Amateur ? 0.4 : 0.25);
                float bestX = float.NaN, bestC = float.MaxValue;
                // (if no line goes on clear, as the map has it, the best that only has floor at the rows: it gives up if stuck)
                bool loose = false;
                for (int pass = 0; pass < 2 && float.IsNaN(bestX); pass++)
                for (float x = p.x - 30f; x <= p.x + 30.01f; x += 0.5f)
                {
                    loose = pass == 1;
                    float c = Math.Abs(x - p.x) * (rail ? 0.04f : 0.12f);
                    bool floor = true;
                    foreach (var t in _rcHamSec)
                    {
                        float dl = x - t.x;
                        // (floor there at each row, and either side of it: not right at the edge)
                        if (m != null && m.Ready && (RaceNodeLevelXZ(m, x, t.z, t.y0, 1.5f, 2.5f) < 0 || RaceNodeLevelXZ(m, x - 0.8f, t.z, t.y0, 1.5f, 2.5f) < 0
                                                     || RaceNodeLevelXZ(m, x + 0.8f, t.z, t.y0, 1.5f, 2.5f) < 0)) { floor = false; break; }
                        if (Math.Abs(dl) > t.reach) continue;
                        if (!knows) { c += 0.3f; continue; }
                        c += Math.Sign(dl) == Math.Sign(t.good) && Math.Abs(dl) >= 1.2f ? (rail ? 1.5f : 0.3f) : 6f;
                    }
                    if (!floor) continue;
                    if (!loose && m != null && m.Ready && !RaceHamLineOk(m, x, zA, zB, yA)) continue;
                    // (not everyone on the same line: others already on it count against it)
                    foreach (var kv in _rc)
                    {
                        var o = kv.Value;
                        if (o == s || !o.HamOn || Math.Abs(o.HamFirstZ - z0) > 3f) continue;
                        if (Math.Abs(o.HamX - x) < 2f) c += 0.3f;
                    }
                    c += (float)_rng.NextDouble() * 0.3f;
                    if (c < bestC) { bestC = c; bestX = x; }
                }
                if (float.IsNaN(bestX))
                {
                    s.HamSkipZ = z0; s.HamSkipUntil = now + 5f;
                    if (_rcHamDone++ < 30) MelonLogger.Msg($"[race] bot {b.NetId} at ({p.x:0.0},{p.z:0.0}): no open line through the hammers at z {z0:0}, takes the usual way");
                    return;
                }
                float endZ = float.MinValue, startZ = float.MaxValue;
                foreach (var t in _rcHamSec) { endZ = Math.Max(endZ, t.z + t.reach * 0.5f); startZ = Math.Min(startZ, t.z - t.reach); }
                s.HamOn = true; s.HamX = bestX; s.HamRail = rail; s.HamFirstZ = z0; s.HamStartZ = startZ; s.HamEndZ = endZ; s.HamAt = now; s.HamHits = s.Hits;
                s.HamProg = p.z - 0.8f * Math.Abs(bestX - p.x); s.HamProgAt = now;
                bool clear = true; foreach (var t in _rcHamSec) if (Math.Abs(bestX - t.x) <= t.reach) clear = false;
                if (_rcHamPicks++ < 40)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var t in _rcHamSec)
                    {
                        float dl = bestX - t.x;
                        sb.Append($" '{t.h.Name.Split('/')[0]}' (x {t.x:0.0}, z {t.z:0}): {(Math.Abs(dl) > t.reach ? "out of reach" : Math.Sign(dl) == Math.Sign(t.good) && Math.Abs(dl) >= 1.2f ? "sweeps it on up" : "IN THE WAY")};");
                    }
                    MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} at ({p.x:0.0},{p.z:0.0}) takes the hammers at x {bestX:0.0}{(rail ? (clear ? " (out past every head)" : " (wanted out past every head, none open)") : "")}{(knows ? "" : " (doesn't know the sides)")}{(loose ? " (NO line goes on clear past them: floor at the rows only)" : "")}:{sb}");
                }
            }
            // get across to the line before the heads can reach, sideways if need be; then straight up it
            float e = s.HamX - p.x, fl = MathF.Sqrt(move.x * move.x + move.z * move.z);
            if (fl < 0.1f) fl = 1f;
            // (spread evenly over the metres left before the heads' reach: a gentle diagonal, at most ~30 degrees off; in among
            // them, back onto it quicker; only if it's still well off its line right at them, straight across)
            float zLeft = s.HamStartZ - 1.5f - p.z;
            Vector3 dir = zLeft <= 0f && Math.Abs(e) > 2.5f && p.z < s.HamFirstZ
                ? new Vector3(Math.Sign(e), 0f, 0f)
                : zLeft > 0f ? new Vector3(Math.Clamp(e / Math.Max(4f, zLeft), -0.6f, 0.6f), 0f, 1f)
                : new Vector3(Math.Clamp(e * 0.5f, -1f, 1f), 0f, 1f);
            // (something in the way of that, a diamond block: the usual way round it this time)
            if (zLeft > 3f && m != null && m.Ready && !RaceLineOk(m, p, p + dir.normalized * 3f)) { s.Doing = "hammer-line (round)"; return; }
            move = dir.normalized * Math.Min(1f, fl);
            s.Doing = "hammer-line";
            if (Math.Abs(e) > 1f) s.BestAt = Math.Max(s.BestAt, now - 1.5f);     // (going across is getting somewhere)
        }

        private static readonly float[] RaceAngles = { 0f, 25f, -25f, 50f, -50f, 80f, -80f, 115f, -115f, 180f, 0f, 0f };
        private static readonly float[] RaceCos = Array.ConvertAll(RaceAngles, d => MathF.Cos(d * MathF.PI / 180f));
        private static readonly float[] RaceSin = Array.ConvertAll(RaceAngles, d => MathF.Sin(d * MathF.PI / 180f));

        // Try a few directions (and stopping) over the next second: keep the one that doesn't meet anything moving and
        // still gets somewhere. False = nothing near, carry on. On a ramp only small swerves: stopping or turning
        // back there just slides you down it.
        private static bool RaceAvoid(RcState s, RaceMap m, Vector3 p, int node, ref Vector3 move, float speed, bool timedPush = false)
        {
            if (!s.Attentive) return false;
            float wx = move.x, wz = move.z, wl = MathF.Sqrt(wx * wx + wz * wz);
            if (wl < 0.1f) return false;
            wx /= wl; wz /= wl;
            float px = p.x, py = p.y, pz = p.z;
            _rcNear.Clear();
            bool fmHam = RaceFmRound && s.HamOn;       // (on its line through the hammers: no stopping for them, see RaceHammerSide)
            foreach (var h in _rcHaz)
            {
                if (!h.Avoid || h.Y1 < py + 0.1f || h.Y0 > py + 1.9f) continue;
                if (fmHam && h.Rot) continue;
                // (on its way through pushers it timed: no dodging them half way, which turned bots round in the lane
                // right as it came; the timing already says they're clear)
                if (timedPush && h.PlatOk && h.PlTx * h.PlTx + h.PlTz * h.PlTz >= 0.5f) continue;
                float dx = Math.Max(0f, Math.Abs(px - h.Px[0]) - h.Ex), dz = Math.Max(0f, Math.Abs(pz - h.Pz[0]) - h.Ez);
                if (dx * dx + dz * dz < (RaceFruitRound || RaceSpinRound && h.Boulder ? 484f : 100f)) _rcNear.Add(h);     // (fruit and Dizzy Heights' balls come fast: watch further)
            }
            _rcNearSeg.Clear();
            if (_rcSegOn || RaceSpinRound)
                foreach (var h in _rcHaz)
                {
                    if (!h.Seg || h.SegN < 5) continue;
                    // (a low bar this bot jumps over: RaceSegJump times that; dodging it as well only fought the jump)
                    if (h.SegLow && s.BarJumper && h.SegBot < py + 0.6f && h.SegBot > py - 0.8f) continue;
                    // (one that would knock it on up the course: let it, that's a free boost and the fun of it)
                    if (h.SegLow && s.TakesBoost && pz < WgBoostZ && RaceSegPushAlong(h, px, pz) > 0.3f) continue;
                    float d = SegDist(px, py + 0.35f, pz, px, py + 1.45f, pz, h.SAx[0], h.SAy[0], h.SAz[0], h.SBx[0], h.SBy[0], h.SBz[0]) - h.SegR;
                    if (d < 10f) _rcNearSeg.Add(h);
                }
            if (_rcNear.Count == 0 && _rcNearSeg.Count == 0) return false;
            bool ramp = s.Slope > 0.18f;      // (~10°: Slime Climb's gentle ramps are 6°, and stopping there is fine)
            int K = Math.Clamp((int)MathF.Round(s.Horizon / 0.1f), 3, RacePredN);
            // Fruit Chute: the fruit come down at 10-20 m/s, ~4.5 m across: half a second's look isn't enough to get out of
            // the way. And the belt carries the bot back at 6 m/s whichever way it runs: count that in where it'll be.
            float bvx = 0f, bvz = 0f;
            if (RaceSpinRound) foreach (var h in _rcNear) if (h.Boulder) { K = Math.Max(K, s.Skill == Noob ? 8 : RacePredN); break; }
            if (RaceFruitRound)
            {
                K = Math.Max(K, s.Skill == Noob ? 8 : RacePredN);
                if (node >= 0 && m.BeltVx != null) { bvx = m.BeltVx[node]; bvz = m.BeltVz[node]; }
            }
            var F = RF(m);
            float d0 = node >= 0 ? F.Dist[node] : float.PositiveInfinity;
            float best = float.MaxValue, firstDanger = 0f; int bestI = 0;
            for (int ci = 0; ci < RaceAngles.Length; ci++)
            {
                bool stop = ci == 10, slow = ci == 11;
                if (ramp && (stop || slow || Math.Abs(RaceAngles[ci]) > 50f)) continue;
                float dirx = wx * RaceCos[ci] + wz * RaceSin[ci], dirz = -wx * RaceSin[ci] + wz * RaceCos[ci];
                float v = stop ? 0f : slow ? speed * 0.35f : speed;
                float danger = 0f;
                for (int k = 1; k <= K; k++)
                {
                    float t = k * 0.1f, qx = px + (dirx * v + bvx) * t, qz = pz + (dirz * v + bvz) * t, wt = 1.2f - 0.6f * k / K;
                    for (int n = 0; n < _rcNear.Count; n++)
                    {
                        var h = _rcNear[n];
                        float dx = Math.Max(0f, Math.Abs(qx - h.Px[k]) - h.Ex), dz = Math.Max(0f, Math.Abs(qz - h.Pz[k]) - h.Ez);
                        float clear = MathF.Sqrt(dx * dx + dz * dz) - 0.55f;
                        if (clear < 0.6f && RaceFmRound && RaceHammerPushesOn(h, k, wx, wz)) continue;   // (it'd knock it on up: let it)
                        if (clear < 0.6f) danger += (0.9f - clear) * wt;
                    }
                    for (int n = 0; n < _rcNearSeg.Count; n++)
                    {
                        var h = _rcNearSeg[n];
                        float clear = SegDist(qx, py + 0.35f, qz, qx, py + 1.45f, qz, h.SAx[k], h.SAy[k], h.SAz[k], h.SBx[k], h.SBy[k], h.SBz[k]) - h.SegR - 0.55f;
                        if (clear < 0.6f) danger += (0.9f - clear) * wt;
                    }
                }
                // (Fruit Chute: dodging a fruit into a pink bumper is no dodge)
                if (RaceFruitRound && m.BumpCell != null && v > 0f)
                    for (int bk = 3; bk <= 6; bk += 3)
                    {
                        float bt = bk * 0.1f;
                        if (RaceBumpDist(m, px + (dirx * v + bvx) * bt, pz + (dirz * v + bvz) * bt, 1f) < 0.9f) danger += 1.5f;
                    }
                if (ci == 0) firstDanger = danger;
                if (danger <= 0f && ci == 0) break;              // the way ahead is clear: nothing to do
                float progress = 0f;
                if (v > 0f)
                {
                    int a = RaceNodeLevel(m, new Vector3(px + dirx * v * 0.5f, py, pz + dirz * v * 0.5f), py, 0.5f, 1.0f);
                    if (a < 0 || float.IsInfinity(F.Dist[a])) danger += 6f;
                    else if (!float.IsInfinity(d0)) progress = d0 - F.Dist[a];
                }
                float score = danger * 4f + Math.Abs(RaceAngles[ci]) / 90f * 0.6f - progress * 0.25f + (stop ? 0.5f : slow ? 0.3f : 0f);
                if (score < best) { best = score; bestI = ci; }
            }
            if (bestI == 0 || firstDanger <= 0f) return false;
            float nx = wx * RaceCos[bestI] + wz * RaceSin[bestI], nz = -wx * RaceSin[bestI] + wz * RaceCos[bestI];
            move = bestI == 10 ? Vector3.zero : new Vector3(nx, 0f, nz) * (bestI == 11 ? 0.35f : 1f);
            return true;
        }

        // ---------------------------------------------------------------- sliding pushers
        //
        // Slime Climb's pushers slide out across the way and back on a fixed timetable, and between them (or before the
        // first) there's room they never reach. A player waits there and goes when the whole stretch through will be
        // clear: when the next pusher has just started pulling back, and the one after it will have by the time they
        // get there. Same here: from a spot no pusher reaches, the bot runs the way ahead in its head (running ~9 m/s,
        // jumping the holes) for up to 6 s and checks, for every metre of it, where each pusher will be at that moment
        // (their timetables are exact). Something in the way: it waits where it is, or a step back from a jump's edge so
        // it has a run-up. Pros nearly always do this and get it right; amateurs mostly, a bit off; noobs now and then.

        private static readonly List<RaceHaz> _rcPush = new List<RaceHaz>();
        private static int _rcEdgeLogs;

        // the pusher whose whole sweep this spot is in (with a little room), or null
        private static RaceHaz RaceInSweep(float x, float y, float z, float room)
        {
            foreach (var h in _rcPush)
            {
                if (y + 1.8f < h.Y0 || y + 0.2f > h.Y1) continue;
                if (x < h.SwX0 - room || x > h.SwX1 + room || z < h.SwZ0 - room || z > h.SwZ1 + room) continue;
                return h;
            }
            return null;
        }

        // How much of its timetable a pusher's block covers this spot (0 never .. 1 all the time), the worst of the pushers
        // whose sweep it's in. A block slides out across the way from one side: the side it comes from is covered nearly
        // all the time, the far side only at the end of its stroke (so on Slime Climb they jump on the far side, on the
        // edge, not on the side the pusher comes from).
        private static float RacePushCover(float x, float y, float z)
        {
            float worst = 0f;
            foreach (var h in _rcPush)
            {
                if (!h.PlatOk || y + 1.8f < h.Y0 || y + 0.2f > h.Y1) continue;
                if (x < h.SwX0 || x > h.SwX1 || z < h.SwZ0 || z > h.SwZ1) continue;
                float sx = h.PlSx + h.PlOx, sz = h.PlSz + h.PlOz, ex = h.PlEx + h.PlOx, ez = h.PlEz + h.PlOz;
                float L = MathF.Sqrt((ex - sx) * (ex - sx) + (ez - sz) * (ez - sz));
                if (L < 0.5f) continue;
                float tx = (ex - sx) / L, tz = (ez - sz) / L;
                float hl = Math.Abs(tx) * h.Ex + Math.Abs(tz) * h.Ez, hw = Math.Abs(tz) * h.Ex + Math.Abs(tx) * h.Ez;
                if (Math.Abs(-tz * (x - sx) + tx * (z - sz)) > hw) continue;
                // along its slide: covered while the block's middle is within half its length of here
                float s = tx * (x - sx) + tz * (z - sz);
                float over = Math.Max(0f, Math.Min(L, s + hl) - Math.Max(0f, s - hl));
                float dur = Math.Max(0.05f, h.PlDur), sd = Math.Max(0f, h.PlSd), ed = Math.Max(0f, h.PlEd);
                float cov = (2f * dur * over / L + (Math.Abs(s) <= hl ? sd : 0f) + (Math.Abs(s - L) <= hl ? ed : 0f)) / (2f * dur + sd + ed);
                if (cov > worst) worst = cov;
            }
            return worst;
        }

        // a bot that minds pushers (all but most noobs) runs and jumps their lanes at the end the block gets to last
        private static bool RacePushSmart(RcState s) => s.PushFor == null ? s.Skill != Noob : s.PushTimes;

        // Slime Climb's rising slime: Lava_LavaController lifts the slime and its kill zone up its sections on the round
        // clock (14.7 m in the first 10 s, then 0.33 m/s). Waiting for a pusher costs height the slime makes up: bots that
        // queued for the first sliding blocks were still there when it reached their tier (5 of 9 in one go at 24.5 s, the
        // rest at the next blocks at 52-56 s). So a bot stops waiting (and goes for it) once the slime would come within
        // 2.5 m of its feet in under 4 s.
        private static Lava_LavaController _rcSlime; private static Collider _rcSlimeKill; private static float _rcSlimeLookAt = -99f;
        private static float _rcSlimeY = float.NaN, _rcSlimeYAt, _rcSlimeRate;
        private static int _rcSlimeLogs;
        // the kill zone's top now and how fast it comes up (m/s, measured); false: no rising slime in this level
        private static bool RaceSlime(float now, out float top, out float rate)
        {
            top = 0f; rate = 0f;
            try
            {
                if (_rcSlime == null || _rcSlimeKill == null)
                {
                    if (Math.Abs(now - _rcSlimeLookAt) < 5f) return false;
                    _rcSlimeLookAt = now; _rcSlime = null; _rcSlimeKill = null; _rcSlimeY = float.NaN; _rcSlimeRate = 0f;
                    var lc = UnityEngine.Object.FindObjectOfType<Lava_LavaController>();
                    if (lc == null || lc.lavaKillZone == null) return false;
                    var kc = lc.lavaKillZone.GetComponent<Collider>() ?? lc.lavaKillZone.GetComponentInChildren<Collider>();
                    if (kc == null) return false;
                    _rcSlime = lc; _rcSlimeKill = kc;
                    if (_rcSlimeLogs++ < 3) MelonLogger.Msg($"[race] rising slime: kill zone '{kc.name}' top at {kc.bounds.max.y:0.0}; bots won't wait for pushers once it's closing in");
                }
                top = _rcSlimeKill.bounds.max.y;
                if (float.IsNaN(_rcSlimeY) || now < _rcSlimeYAt) { _rcSlimeY = top; _rcSlimeYAt = now; }
                else if (now - _rcSlimeYAt >= 0.5f)
                {
                    _rcSlimeRate = Math.Max(0f, (top - _rcSlimeY) / (now - _rcSlimeYAt));
                    _rcSlimeY = top; _rcSlimeYAt = now;
                }
                rate = _rcSlimeRate;
                return true;
            }
            catch (Exception e) { if (_rcSlimeLogs++ < 3) MelonLogger.Warning("[race] slime: " + e.Message); _rcSlime = null; return false; }
        }

        // true = hold here (move set to stand, creep up, or step back)
        private static bool RacePushTiming(Bot b, RcState s, RaceMap m, int node, Vector3 p, Vector3 hv, float now, bool grounded, ref Vector3 move)
        {
            if (node < 0) return false;
            // Once it's gone, it's gone: no second thoughts half way. (It used to check again in mid-air over the hole, where
            // the spot under it counts as "out of reach", and pulled back: straight down into the hole, most of them.)
            if (!grounded || now - s.SelfJumpAt < 0.8f) return false;
            if (now < s.PushGoUntil)
            {
                // going through the one it timed: until it's been in its sweep and come out the other side (a fixed
                // 0.3 s on top of the time it should take carried them 2-3 m on, right up to the next pusher's lane on the
                // first tier, too late to stop for it)
                bool inLane = RaceInSweep(p.x, p.y, p.z, 0.6f) != null;
                if (inLane) s.PushEntered = true;
                if (inLane || !s.PushEntered) return false;
                s.PushGoUntil = 0f;
            }
            var f = RF(m);
            _rcPush.Clear();
            foreach (var h in _rcHaz)
            {
                if (!h.PlatOk || !h.Avoid || h.PlTx * h.PlTx + h.PlTz * h.PlTz < 0.5f) continue;
                float dx = Math.Max(0f, Math.Max(h.SwX0 - p.x, p.x - h.SwX1)), dz = Math.Max(0f, Math.Max(h.SwZ0 - p.z, p.z - h.SwZ1));
                if (dx * dx + dz * dz < 900f && p.y < h.Y1 + 3f && p.y > h.Y0 - 4f) _rcPush.Add(h);
            }
            if (_rcPush.Count == 0) { s.PushHoldSince = -1f; return false; }
            // already inside a sweep: no standing about in there, keep going (the dodging does what it can)
            if (RaceInSweep(p.x, p.y, p.z, 0.3f) != null) { s.PushHoldSince = -1f; return false; }
            // how far along the way until it gets into one (and where the jump before it takes off, if there is one). 6 m
            // ahead, or past a jump on the way to where it lands and a few metres on: Slime Climb's middle tier is a 4 m
            // hole straight into a pusher's lane (PRP_SlidingBlock_5Bricks), then a 3.8 m hole into the next one's. Only
            // looking 6 m ahead, the lane after the hole came into view inside the last 2 m before take-off (too late to
            // stop, "go"): every bot jumped blind, got shoved back into the hole and tried again, 3-4 goes each, the middle
            // of the pack stuck there for 20 s and 6 of 9 caught by the slime (2 Dec log).
            int a = node; float d = 0f, dTake = -1f; bool gapJump = false; RaceHaz first = null;
            for (int k = 0; k < 90 && d < (dTake >= 0f ? Math.Max(6f, dTake + 7f) : 6f); k++)
            {
                int nx = f.Next[a]; if (nx < 0) break;
                Vector3 q0 = RPos(m, a), q1 = RPos(m, nx);
                if ((f.Kind[a] == 3 || f.Kind[a] == 4) && dTake < 0f) { dTake = d; gapJump = f.Kind[a] == 3; }
                d += HorizDist(q0, q1);
                first = RaceInSweep(q1.x, q1.y, q1.z, 0.6f);
                if (first != null) break;
                a = nx;
            }
            if (first == null) { s.PushHoldSince = -1f; return false; }
            // A jump right in front, running: too late to stop (holding there sent them skidding off the edge into the
            // hole: Slime Climb's jump to the middle platform comes straight out of one pusher's lane, the next pusher's
            // lane straight after it). Go, like a player would.
            if (dTake >= 0f && dTake < 2.2f && hv.magnitude > 3f) { s.PushHoldSince = -1f; return false; }
            // a new lot of pushers: does this bot time them at all, and how well
            if (s.PushFor != first)
            {
                s.PushFor = first;
                double r = _rng.NextDouble();
                s.PushTimes = s.Skill == Pro ? r < 0.97 : s.Skill == Amateur ? r < 0.9 : r < 0.5;
                float spread = s.Skill == Pro ? 0.06f : s.Skill == Amateur ? 0.18f : 0.35f;
                s.PushErr = ((float)_rng.NextDouble() * 2f - 1f) * spread;
            }
            if (!s.PushTimes) return false;
            // the slime under it: no standing about once it'd be within 2.5 m of the bot's feet in under 4 s
            if (RaceSlime(now, out float slimeTop, out float slimeRate))
            {
                float margin = p.y - slimeTop - 2.5f;
                if (margin <= 0f || (slimeRate > 0.01f && margin / slimeRate < 4f)) { s.PushHoldSince = -1f; return false; }
            }
            bool standing = hv.magnitude < 3f;
            // (run it along the bot's own line across the way, not the way's: a bot that keeps to the far end of the lanes
            // only has to have that end clear)
            Vector3 shift = Vector3.zero;
            {
                int n1 = f.Next[node];
                if (n1 >= 0)
                {
                    Vector3 dn = RPos(m, n1) - RPos(m, node); dn.y = 0f;
                    if (dn.sqrMagnitude > 0.0001f)
                    {
                        Vector3 rn = Vector3.Cross(Vector3.up, dn.normalized);
                        shift = rn * Mathf.Clamp(Vector3.Dot(p - RPos(m, node), rn), -6f, 6f);
                    }
                }
            }
            if (RacePushClear(m, f, node, standing ? 0.2f : 0f, s.PushErr, shift, out var who, out float when))
            {
                // clear: go, and stick with it until through (when = how long that takes)
                s.PushHoldSince = -1f; s.PushGoUntil = now + Math.Min(when, 5f) + 1.0f; s.PushGoAt = now; s.PushEntered = false;
                return false;
            }
            // not now: wait (a few seconds at most, then go anyway)
            if (s.PushHoldSince < 0f)
            {
                s.PushHoldSince = now;
                if (_rcPushLogs++ < 15)
                    MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} waits at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): '{who.Name}' would be in its way {when:0.0} s from now " +
                                    $"({d:0.0} m to its sweep{(dTake >= 0f ? $", a jump {dTake:0.0} m ahead" : "")})");
            }
            // (5 s, not 8: with the bots on the lanes' busy end there was rarely a clear go, and 8 s at every block was
            // most of the round: too much waiting)
            if (now - s.PushHoldSince > 5f) return false;
            // where to wait: a step back from a jump's edge (a run-up: 3 m for a hole, a standing start from 1.6 m doesn't
            // clear 4 m), else just short of the sweep
            float room = dTake >= 0f ? dTake - (gapJump ? 3f : 1.6f) : d - 1.6f;      // (1 m short got them shoved into the lane by the crowd)
            // (between two pushers there's only a metre or two to stop in: pull back hard, like a player does, or the run
            // carries them on into the next one's lane)
            if (room > 0.4f) move *= Math.Min(1f, room / 2f);
            else if (room < -0.5f) move = -move * 0.5f;
            else move = hv.magnitude > 2.5f ? -move * 0.8f : Vector3.zero;
            return true;
        }

        // Runs the way ahead (from a standstill: a moment to get going) and checks each spot against where every pusher
        // will be when the bot gets there. True: nothing in the way until it's through and out the other side (when: how
        // long until then). False: who would be in the way, and when.
        private static bool RacePushClear(RaceMap m, NavField f, int node, float delay, float err, Vector3 shift, out RaceHaz who, out float when)
        {
            who = null; when = 0f;
            int a = node; float t = delay, past = -1f, exitT = 0f; bool entered = false;
            for (int k = 0; k < 320 && t < 6f; k++)
            {
                int nx = f.Next[a]; if (nx < 0) break;
                Vector3 q0 = RPos(m, a), q1 = RPos(m, nx);
                float len = HorizDist(q0, q1);
                t += f.Kind[a] == 3 || f.Kind[a] == 4 ? len / 8.5f + 0.12f : len / 9f;
                q1.x += shift.x; q1.z += shift.z;
                bool inside = false;
                foreach (var h in _rcPush)
                {
                    if (q1.y + 1.8f < h.Y0 || q1.y + 0.2f > h.Y1) continue;
                    if (q1.x < h.SwX0 - 0.6f || q1.x > h.SwX1 + 0.6f || q1.z < h.SwZ0 - 0.6f || q1.z > h.SwZ1 + 0.6f) continue;
                    inside = true;
                    float fr = RacePlatFrac(h, t + err);
                    float cx = h.PlSx + (h.PlEx - h.PlSx) * fr + h.PlOx, cz = h.PlSz + (h.PlEz - h.PlSz) * fr + h.PlOz;
                    if (Math.Abs(q1.x - cx) < h.Ex + 0.7f && Math.Abs(q1.z - cz) < h.Ez + 0.7f) { who = h; when = t; return false; }
                }
                // out the other side with room to stop before the next one (1.2 m clear): clear. Less room than that, the
                // next one has to be clear too: go through both, then stop. A jump is no room to stop in (over a hole, in
                // the air): what it lands in has to be clear too.
                if (inside) { entered = true; past = -1f; }
                else if (entered && (f.Kind[a] == 3 || f.Kind[a] == 4)) { past = -1f; }
                else if (entered)
                {
                    if (past < 0f) { past = 0f; exitT = t; }
                    past += len;
                    if (past >= 1.2f) { when = exitT; return true; }
                }
                a = nx;
            }
            when = t;
            return true;
        }

        // A sliding wall in front (up to 9 m ahead): look along it for the open bits and run for the nearest one, like
        // players do (straight for the gap, not queueing at the wall). Not for pendulums or the moving poles: those are
        // single things to time, and the dodging handles them.
        private static bool RaceFindGap(RcState s, RaceMap m, Vector3 p, Vector3 dir, float now)
        {
            if (!Physics.Raycast(p + Vector3.up * 1.0f, dir, out var hit, 9f, RaceMask(), QueryTriggerInteraction.Ignore)) return false;
            if (RaceClass(hit.collider) != 2) return false;
            Vector3 right = Vector3.Cross(Vector3.up, dir);
            // a block sliding across the way on a known timetable (Slime Climb's): looking along it for "the gap" means
            // chasing it back and forth across the track (bots ran 15-18 m sideways after one); the dodging times it instead.
            // (By its platform: the ray hits whichever of the block's colliders, not always the one tracked, and 4 Dec bots
            // still went "for the gap -5.3 m to the side" of PRP_SlidingBlock_3Bricks, then +3.0, back and forth)
            COMMON_MovingPlatform hitPlat = null;
            try { hitPlat = hit.collider.GetComponentInParent<COMMON_MovingPlatform>(); } catch { }
            foreach (var h in _rcHaz)
                if ((h.C == hit.collider || hitPlat != null && h.Plat == hitPlat) && h.PlatOk && h.Avoid && Math.Abs(h.PlTx * right.x + h.PlTz * right.z) > 0.7f) return false;
            if (RaceFmRound) foreach (var h in _rcHaz) if (h.C == hit.collider && h.Rot) return false;
            try
            {
                if (hit.collider.GetComponentInParent<COMMON_Pendulum>() != null) return false;
                // how wide is the thing across our way (its pieces that are level with the one we hit)
                Bounds u = hit.collider.bounds;
                var rb = hit.collider.attachedRigidbody;
                if (rb != null)
                    foreach (var c in rb.GetComponentsInChildren<Collider>())
                    {
                        if (c == null || c.isTrigger || ((1 << c.gameObject.layer) & RaceMask()) == 0) continue;
                        var cb = c.bounds;
                        if (Math.Abs(Vector3.Dot(cb.center - hit.point, dir)) < 1.5f) u.Encapsulate(cb);
                    }
                float width = u.size.x * Math.Abs(right.x) + u.size.z * Math.Abs(right.z);
                if (width < 4f) return false;
            }
            catch { return false; }
            _raysThisPeriod++;
            float reach = hit.distance + 1.6f, bestC = float.NaN, bestScore = float.MaxValue;
            float runStart = float.NaN, last = float.NaN;
            const float span = 24f, stepO = 0.75f;
            for (float o = -span; o <= span + stepO + 0.01f; o += stepO)
            {
                bool free = false;
                if (o <= span + 0.01f)
                {
                    Vector3 org = p + right * o + Vector3.up * 1.0f;
                    free = RaceNodeLevel(m, org, p.y, 0.5f, 0.8f) >= 0;
                    if (free)
                    {
                        _raysThisPeriod++;
                        foreach (var h in Physics.RaycastAll(org, dir, reach, RaceMask(), QueryTriggerInteraction.Ignore))
                            if (h.collider != null && h.normal.y < 0.6f && RaceClass(h.collider) != 1) { free = false; break; }
                    }
                }
                if (free) { if (float.IsNaN(runStart)) runStart = o; last = o; continue; }
                if (!float.IsNaN(runStart))
                {
                    float w = last - runStart + stepO, c = (runStart + last) * 0.5f;
                    if (w >= 1.5f) { float sc = Math.Abs(c) - w * 0.15f; if (sc < bestScore) { bestScore = sc; bestC = c; } }
                    runStart = float.NaN;
                }
            }
            if (float.IsNaN(bestC)) return false;
            s.GapAim = p + right * bestC + dir * (hit.distance + 2f);
            s.GapUntil = now + 0.4f;
            if (_rcGapLogs++ < 12) MelonLogger.Msg($"[race] a bot at ({p.x:0.0},{p.y:0.0},{p.z:0.0}) has '{hit.collider.name}' {hit.distance:0.0} m ahead: going for the gap {bestC:+0.0;-0.0} m to the side");
            return true;
        }

        // ---------------------------------------------------------------- one bot

        // Three kinds of player (shares tunable: -fgrace_pro, -fgrace_noob; the rest are amateurs):
        //   pro      what the bots were: quick off the line, watch everything, time the pendulums from the quiet ends of
        //            their swing, take the logs, clean jumps.
        //   amateur  good but not perfect: run down the middle (also right through the pendulums), only notice moving
        //            things now and then, jumps a bit off, mostly take the floor, the odd pause.
        //   noob     slow off the line, hardly look at anything, wobbly line, hop and dive for no reason, stop to look
        //            around, misjudge jumps and fall off things, pick any old gap at the walls.
        private static RcState RaceNewState(float now)
        {
            double r() => _rng.NextDouble();
            var (dPro, dNoob) = RaceSkillMix.TryGetValue(Show.CurrentRound ?? "", out var mix) ? mix : (0.32f, 0.05f);   // (5% noobs; pros:amateurs 1:2 as before)
            double roll = r(), pPro = Tune("-fgrace_pro", dPro), pNoob = Tune("-fgrace_noob", dNoob);
            (float tp, float tn) = TierMix((float)pPro, (float)pNoob); pPro = tp; pNoob = tn;   // (the offline Play menu's difficulty)
            int skill = roll < pPro ? Pro : roll > 1.0 - pNoob ? Noob : Amateur;
            var s = new RcState { Skill = skill, Variant = (_rcVarNext++) % RaceVariants, WeavePh = (float)r() * 6.28f, WeaveFq = 0.6f + (float)r() * 0.9f, BestAt = now };
            s.FmDropJump = _rng.NextDouble() < 0.25;      // (Fall Mountain: the drop off the orange start into the corridor, see RaceFmDrop)
            { double u = r(); s.DzStyle = u < 0.30 ? DzHop : u < 0.95 ? DzCircle : DzStraight; s.DzFall = r() < 0.10; s.DzFallSeq = _rng.Next(3); s.DzMid = r() < 0.10; s.DzEdge = (float)r(); }
            // Fruit Chute: once down on the belt, a third keep left, a third right, the rest up the middle (variant 1 = left,
            // 2 = right, the others the middle: RaceDijkstra). And each picks its own spot along the platform's edge to jump
            // from (on its side for the side ones) instead of all following the one way to the same spot.
            if (RaceFruitRound)
            {
                double lr = r();
                s.FcLane = lr < 0.375 ? 1 : lr < 0.75 ? 2 : 0;          // (75% take a side, 25% the middle)
                s.Variant = s.FcLane == 1 ? 1 : s.FcLane == 2 ? 2 : new[] { 0, 3, 4 }[_rng.Next(3)];
                s.EdgeU = s.FcLane == 1 ? (float)r() * 0.45f : s.FcLane == 2 ? 0.55f + (float)r() * 0.45f : 0.25f + (float)r() * 0.5f;
                s.FcOff = ((float)r() * 2f - 1f) * 4f;       // (its own line within its lane, up to 4 m either side of the lane's middle)
            }
            switch (skill)
            {
                case Pro:
                    s.React = r() < 0.85 ? (float)r() * 0.06f : 0.08f + (float)r() * 0.15f;     // off the line at GO (forward held through the countdown)
                    s.Aware = 0.88f + (float)r() * 0.1f; s.Horizon = 0.6f + (float)r() * 0.5f;
                    s.HopEvery = r() < 0.3 ? 1.3f + (float)r() * 1.5f : 5f + (float)r() * 9f;
                    s.Lane = ((float)r() - 0.5f) * 3f; s.Diver = r() < 0.6; s.GateGreedy = r() < 0.3; s.Careful = r() < 0.2;
                    s.AimErr = ((float)r() - 0.5f) * 0.3f; s.HazWeight = 4f; s.Weave = 0.12f;
                    break;
                case Amateur:
                    s.React = 0.03f + (float)r() * 0.17f;
                    s.Aware = 0.45f + (float)r() * 0.2f; s.Horizon = 0.5f + (float)r() * 0.25f;
                    s.HopEvery = r() < 0.35 ? 1.2f + (float)r() * 1.5f : 4f + (float)r() * 8f;
                    s.Lane = ((float)r() - 0.5f) * 1.5f; s.Diver = r() < 0.4; s.GateGreedy = r() < 0.5; s.Careful = r() < 0.5;
                    s.AimErr = ((float)r() - 0.5f) * 0.5f; s.HazWeight = 0f; s.Weave = 0.12f;
                    s.NextPauseRoll = now + 15f + (float)r() * 20f;
                    break;
                default:
                    s.React = 0.15f + (float)r() * 0.45f;
                    s.Aware = 0.2f + (float)r() * 0.15f; s.Horizon = 0.4f + (float)r() * 0.15f;
                    s.HopEvery = r() < 0.6 ? 0.8f + (float)r() * 1.2f : 3f + (float)r() * 6f;
                    s.Lane = ((float)r() - 0.5f) * 4f; s.Diver = r() < 0.5; s.GateGreedy = false; s.Careful = r() < 0.7;
                    s.AimErr = ((float)r() - 0.5f) * 1.0f; s.HazWeight = 0f; s.Weave = 0.25f;
                    s.NextPauseRoll = now + 4f + (float)r() * 8f; s.NextDiveRoll = now + 6f + (float)r() * 10f;
                    break;
            }
            // Fall Mountain is a straight sprint up to one crown: nobody stops to look round there, hops are rarer (a hop up
            // a slope costs you ground), no weaving
            if (_rcCrownGo != null)
            {
                s.Weave *= 0.25f; s.HopEvery *= 3f; s.React *= 0.5f;
                s.NextPauseRoll = skill == Noob ? now + 25f + (float)r() * 20f : float.MaxValue;
                s.NextDiveRoll = now + 20f + (float)r() * 20f;
            }
            // the low spinning bars (The Whirlygig): nearly every player jumps them; how early they jump before it gets there
            // (0.2 s is right: later and it clips the feet, earlier and you come down onto it)
            {
                double jr = r();
                s.BarJumper = skill == Pro ? jr < 0.97 : skill == Amateur ? jr < 0.85 : jr < 0.6;
                s.TakesBoost = r() < 0.85;           // (most let a bar that knocks them forward hit them)
                s.BarLead = skill == Pro ? 0.2f + ((float)r() - 0.5f) * 0.06f : skill == Amateur ? 0.2f + ((float)r() - 0.5f) * 0.16f : 0.2f + ((float)r() - 0.5f) * 0.3f;
                // Fruit Chute's rolling log: jumped so the feet are at the top as it goes under (a jump peaks ~0.33 s in)
                s.LogLead = skill == Pro ? 0.32f + ((float)r() - 0.5f) * 0.06f : skill == Amateur ? 0.32f + ((float)r() - 0.5f) * 0.14f : 0.32f + ((float)r() - 0.5f) * 0.26f;
            }
            s.BlockDiver = r() < 0.6;
            // the offline Play menu's difficulty: aim, reactions, how often it isn't paying attention, the bars' and logs' timing
            s.AimErr = Mistakes(s.AimErr); s.React = Mistakes(s.React);
            s.Aware = Mathf.Clamp(1f - Mistakes(1f - s.Aware), 0.05f, 0.98f);
            s.BarLead = 0.2f + Mistakes(s.BarLead - 0.2f); s.LogLead = 0.32f + Mistakes(s.LogLead - 0.32f);
            // The Whirlygig: every pro and 60% of the amateurs bunny hop, a jump about every second
            s.BunnyHop = _rcSegOn && (skill == Pro || (skill == Amateur && r() < 0.6));
            s.NextHop = now + 1f + (float)r() * s.HopEvery;
            s.HopRoll = (float)r();
            s.NextLaneRoll = now + 6f + (float)r() * 10f;
            _rcSkillN[skill]++;
            return s;
        }

        // (24 Nov, 200 beans: the race brains were ~12 ms of a ~33 ms physics step. Which part: timed between these marks,
        // logged with the [bots] perf line. Only with more than 65 beans, see ServerPerf.On)
        private static readonly double[] _lapMs = new double[16];
        private static readonly string[] LapName = { "setup", "node+belts", "plan", "gates+steer", "climb/leap", "unstick", "weave/crowd", "push", "hammers", "avoid", "hops/grab", "after", "conveyor/apply",
                                                     "per step (crowd list, hazards, logs)", "per bot outside its brain", "?" };
        private static double _lapT; private static int _lapI = -1;
        private static void Lap(int i) { if (!ServerPerf.On) { _lapI = -1; return; } double t = ServerPerf.Now; if (_lapI >= 0) _lapMs[_lapI] += t - _lapT; _lapT = t; _lapI = i; }
        private static void LapStop() { if (!ServerPerf.On) { _lapI = -1; return; } double t = ServerPerf.Now; if (_lapI >= 0) _lapMs[_lapI] += t - _lapT; _lapI = -1; }
        private static string LapReport(int steps)
        {
            double tot = 0; for (int i = 0; i < _lapMs.Length; i++) tot += _lapMs[i];
            if (tot <= 0 || steps <= 0) return "";
            var sb = new System.Text.StringBuilder("; race brain by part, ms per step:");
            for (int i = 0; i < _lapMs.Length; i++) if (_lapMs[i] / steps >= 0.05) sb.Append($" {LapName[i]} {_lapMs[i] / steps:0.0}");
            Array.Clear(_lapMs, 0, _lapMs.Length);
            return sb.ToString();
        }
        private static void RaceThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            Vector3 pReal = b.Agent.transform.position, p = pReal;
            if (RaceSawRound) p = SeeSaw.Flatten(pReal);         // (on a tilted plank: where that is with the plank level, as on the map)
            RaceBuildStep(); RaceHazTick();
            if (!_rc.TryGetValue(b.NetId, out var s)) { _rc[b.NetId] = s = RaceNewState(now); s.LastPos = p; }
            NavPhysicsFromData(b);
            RaceLog(now);
            _rcCur = null;
            if (_rm != null && _rm.Ready && _rm.EndLanes) RaceEndLaneCheck(b, s, p, now);
            if (_rm != null && _rm.Ready)
            {
                // a few pros (about a third) hop the low inflatable wall at the start instead of going round it
                bool hops = s.Skill == Pro && s.HopRoll < 0.35f && !s.HopGaveUp && _rm.HopsReady;
                _rcCur = (hops ? _rm.Var[2][s.Variant] : null) ?? _rm.Var[s.Careful ? 1 : 0][s.Variant] ?? (s.Careful ? _rm.FieldSafe : _rm.Field) ?? _rm.Field;
                if (s.DzMid && _rm.DzMidField != null) _rcCur = _rm.DzMidField;
            }
            // Half the bots think on even physics steps, half on odd ones (30 times a second each is plenty, people don't
            // react faster than that), except while lining up a jump. In between, the buttons stay as they were.
            s.Tick++;
            if (((s.Tick + (int)b.NetId) & 1) == 1 && s.ClimbFrom < 0 && now >= Round.GoTime + 0.5f)
            {
                if (mv != null) { mv.DesiredMove = s.LastMove; mv.isRequested = s.LastMove.sqrMagnitude > 0.0001f; }
                if (jump != null) jump.isRequested = now < b.JumpUntil;
                if (dive != null) dive.isRequested = now < b.DiveUntil;
                return;
            }

            bool grounded = true, stunned = false; Vector3 vel = Vector3.zero;
            try { grounded = b.Fgcc.IsTouchingGround; stunned = b.Fgcc.IsStunned; var rb = b.Fgcc.RigidBody; if (rb != null) vel = rb.velocity; } catch { }
            Vector3 hv = vel; hv.y = 0f;
            float speed = Math.Max(NavRunSpeed(b, false), 3f);

            // got hit? (a sudden change of speed we didn't ask for)
            Vector3 dv = vel - s.LastVel; bool landing = s.LastVel.y < -4f; s.LastVel = vel; dv.y = 0f;      // (sideways only, and not a landing)
            if (!landing && dv.magnitude > 6f && now - s.SelfJumpAt > 0.4f && now - s.HitAt > 1f) RaceOnHit(b, s, p, dv, now);
            // put back somewhere else (respawn, teleport): plan again from there
            if ((p - s.LastPos).sqrMagnitude > 36f) { s.NextPlan = 0f; s.BestDist = float.PositiveInfinity; s.BestAt = now; s.ClimbFrom = -1; }
            s.LastPos = p;

            Vector3 move = Vector3.zero; bool wantJump = false, wantDive = false;
            var m = _rm;
            bool inFinish = false;
            if (m != null && _rcCrownGo == null) foreach (var z in m.Finish) if (z.Contains(p + Vector3.up * 0.5f)) inFinish = true;
            if (inFinish && !s.Finished) { s.Finished = true; s.FinishAt = now; _rcFinished++; _rcSkillFin[s.Skill]++; if (_rcFinishLogs++ < 5) MelonLogger.Msg($"[race] bot {b.NetId} crossed the line {now - Round.GoTime:0.0} s in ({s.Hits} hit(s) on the way)"); }

            if (now < Round.GoTime + s.React || s.Finished)
            {
                s.Doing = s.Finished ? "finished" : "start";
                if (!s.Finished) { move = m != null ? m.Axis : Vector3.forward; s.BestAt = now; }     // still holding forward from the countdown (and not "stuck")
            }
            else if (stunned) { s.Doing = "stunned"; s.BestAt = now; }
            else if (m == null || !m.Ready)
            {
                // the map isn't done yet: head for the finish
                s.Doing = "nomap";
                Vector3 fin = Vector3.zero; int nf = 0;
                // (Fall Mountain has no finish zones, only the crown's jump spots: with nothing to head for they stood still
                // for the second the map took after GO)
                var fz = Round.FinishZones != null && Round.FinishZones.Count > 0 ? Round.FinishZones : _rcCrownZones;
                foreach (var z in fz) { fin += z.center; nf++; }
                // (each a little off the straight line, its own lane's way: 59 bots on the exact same heading looked like
                // a drill)
                if (nf > 0) { Vector3 d = fin / nf - p; d.y = 0f; d = d.normalized; move = (d * 8f + Vector3.Cross(Vector3.up, d) * s.Lane).normalized; }
                else move = m != null ? m.Axis : Vector3.forward;
            }
            else
            {
                Lap(1);
                var f = RF(m);
                int node = RaceNodeAt(m, p);
                float dist = node >= 0 ? f.Dist[node] : float.PositiveInfinity;
                // A careful bot never jumps onto narrow footing, so where that's the only way on (Slime Climb's beams near
                // the hammers) its careful way has nothing at all: half the bots stood "lost" and walked straight off the
                // start into the slime. There it takes the jump like everyone else.
                if (node >= 0 && float.IsInfinity(dist) && s.Careful)
                {
                    var bold = m.Var[0][s.Variant] ?? m.Field;
                    if (bold != null && !float.IsInfinity(bold.Dist[node]))
                    {
                        _rcCur = bold; f = bold; dist = bold.Dist[node];
                        if (!_rcCarefulLogged) { _rcCarefulLogged = true; MelonLogger.Msg($"[race] the careful way has no way on from ({p.x:0.0},{p.y:0.0},{p.z:0.0}) (only jumps onto narrow footing go on): careful bots take the normal way there"); }
                    }
                }
                if (!float.IsInfinity(dist)) s.LastDist = dist;
                if (now >= s.NextAttn) { s.NextAttn = now + 0.5f + (float)_rng.NextDouble() * 0.4f; s.Attentive = _rng.NextDouble() < s.Aware + (RaceFruitRound ? 0.25f : 0f); }
                if (now >= s.NextLaneRoll) { s.NextLaneRoll = now + 6f + (float)_rng.NextDouble() * 12f; s.Lane = Mathf.Clamp(s.Lane + ((float)_rng.NextDouble() - 0.5f) * 2f, -2.5f, 2.5f); }

                // A drop onto a conveyor that runs back down the course (Fruit Chute's start: the platform, then a 7 m drop
                // onto a belt carrying everything back at 6 m/s, 28 Oct). Walking off the edge and dropping straight down
                // landed them at the belt's back end and it carried them off. Like a player: jump off the edge with the
                // run-up, and hold forward all the way down.
                Vector3 edgeDir = Vector3.zero;
                if (grounded && now >= s.JumpCd && m.BeltVx != null)
                {
                    // (straight down the chute: the belt's own direction. The start-to-finish line is a few degrees off,
                    // and they jumped off at that slant)
                    Vector3 fw = RaceChuteDir(m);
                    // the edge: the first spot ahead (0.6..1.8 m) with no floor at about this level (a bit lower is the slope)
                    float edgeAt = -1f; int low = -1;
                    for (float dd = 0.6f; dd <= 1.81f; dd += 0.3f)
                    {
                        if (RaceNodeLevelXZ(m, p.x + fw.x * dd, p.z + fw.z * dd, p.y, 0.6f, 1.2f) >= 0) continue;
                        edgeAt = dd;
                        // the belt below it, somewhere 1-6 m on (where a jump comes down)
                        for (float ld = dd + 1f; ld <= dd + 6.01f && low < 0; ld += 1f)
                        {
                            int q = RaceNodeLevelXZ(m, p.x + fw.x * ld, p.z + fw.z * ld, p.y - 7f, 5.5f, 9f);
                            if (q >= 0 && RPos(m, q).y < p.y - 1.5f && m.BeltVx[q] * fw.x + m.BeltVz[q] * fw.z < -1f) low = q;
                        }
                        break;
                    }
                    if (edgeAt > 0f && low < 0 && RaceFruitRound && !s.EdgeLogged && _rcEdgeDiag++ < 6)
                    {
                        s.EdgeLogged = true;
                        int any = RaceNodeLevelXZ(m, p.x + fw.x * (edgeAt + 2f), p.z + fw.z * (edgeAt + 2f), p.y, 1f, 20f);
                        MelonLogger.Msg($"[race] bot {b.NetId} at an edge at ({p.x:0.0},{p.y:0.0},{p.z:0.0}) {edgeAt:0.0} m ahead but no belt found below it " +
                                        $"(2 m past it: {(any < 0 ? "nothing" : $"y {RPos(m, any).y:0.0}, belt {m.BeltVx[any]:0.0},{m.BeltVz[any]:0.0}")}); fw ({fw.x:0.00},{fw.z:0.00})");
                    }
                    // coming up to it: square up, straight down the chute (they came at it on a slant from the start pads)
                    if (edgeAt > 0f && low >= 0) edgeDir = fw;
                    if (edgeAt > 0f && edgeAt <= 1.25f && low >= 0)
                    {
                        // jump off with the run-up, then dive at the top of it for the extra distance, holding forward all the way
                        wantJump = true; s.JumpCd = now + 1.0f;
                        s.LeapAim = p + fw * 200f; s.LeapAimUntil = now + 2.5f;     // (a far point: a direction. 8 m out they flew past it and turned back)
                        if (RaceFruitRound) s.LeapDiveAt = now + 0.28f;
                        if (_rcBeltDropLogs++ < 6) MelonLogger.Msg($"[race] bot {b.NetId} jumps off the edge at ({p.x:0.0},{p.y:0.0},{p.z:0.0}) (edge {edgeAt:0.0} m ahead) onto the belt {p.y - RPos(m, low).y:0.0} m below that runs back: diving forward down to it");
                    }
                }
                if (!grounded && now >= s.LeapAimUntil && m.BeltVx != null)
                {
                    // falling onto a belt that runs back (walked off, knocked off): hold straight forward till we land
                    Vector3 fwd = RaceChuteDir(m);
                    int under = RaceNodeLevelXZ(m, p.x, p.z, p.y, 0.3f, 12f);
                    if (under >= 0 && RPos(m, under).y < p.y - 0.8f && m.BeltVx[under] * fwd.x + m.BeltVz[under] * fwd.z < -1f)
                    { s.LeapAim = p + fwd * 200f; s.LeapAimUntil = now + 0.3f; }
                }
                // Fruit Chute's start platform: head for its own spot along the front edge (not where everyone else goes)
                Vector3 platDir = Vector3.zero;
                if (RaceFruitRound && edgeDir == Vector3.zero && grounded && now >= s.LeapAimUntil && RacePlatEdge(m)
                    && p.y > 30f && p.z < _rcPlatEdgeZ - 1.5f && p.z > _rcPlatEdgeZ - 60f && (node < 0 || m.BeltVx == null || (m.BeltVx[node] == 0f && m.BeltVz[node] == 0f)))
                {
                    float pdx = Mathf.Lerp(_rcPlatMinX + 2f, _rcPlatMaxX - 2f, s.EdgeU);
                    Vector3 pdv = new Vector3(pdx - p.x, 0f, _rcPlatEdgeZ - p.z);
                    if (pdv.sqrMagnitude > 0.25f)
                    {
                        pdv.Normalize();
                        if (RaceNodeLevelXZ(m, p.x + pdv.x, p.z + pdv.z, p.y, 0.6f, 1.2f) >= 0) platDir = pdv;
                    }
                }
                if (edgeDir != Vector3.zero)
                {
                    move = edgeDir; s.Doing = "edge"; s.NextPlan = 0f; s.BestAt = now;
                }
                else if (platDir != Vector3.zero)
                {
                    move = platDir; s.Doing = "to-edge"; s.BestAt = now;
                }
                else if (!grounded && now < s.LeapAimUntil)
                {
                    // In the air on our own jump over a hole: keep going for the far side. (The spot "under" the bot there is
                    // the floor below the hole; planning from it, half way across, turned them round in mid-air and they
                    // dropped straight into it: most of Slime Climb's falls at its gaps.)
                    Vector3 d = s.LeapAim - p; d.y = 0f;
                    move = d.sqrMagnitude > 0.04f ? d.normalized : s.LastMove;
                    s.Doing = "leap"; s.NextPlan = 0f; s.BestAt = now;
                }
                else if (grounded && !stunned && RaceSpinRide(b, s, m, node, p, now, ref move, ref wantJump)) { }
                else if (grounded && !stunned && RaceSpinCircle(b, s, m, node, p, now, ref move)) { }
                else if (float.IsInfinity(dist))
                {
                    // somewhere the map has no way on from (under something, a spot it didn't see): go for the nearest
                    // spot that has one
                    s.Doing = "lost";
                    int near = RaceNearestWay(m, p);
                    if (near >= 0)
                    {
                        Vector3 d = RPos(m, near) - p; d.y = 0f; move = d.normalized;
                        if (RPos(m, near).y > p.y + 0.5f && d.magnitude < 1.6f && grounded && now >= s.JumpCd) { wantJump = true; s.JumpCd = now + 0.8f; }
                    }
                    else
                    {
                        Vector3 fin = Vector3.zero; foreach (var z in m.Finish) fin += z.center; fin /= Math.Max(1, m.Finish.Count);
                        Vector3 d = fin - p; d.y = 0f; move = d.normalized;
                    }
                }
                else
                {
                    // (up on the step it was climbing: plan again right now. Running onto a block at 9-10 m/s the next plan
                    // came up to 0.3 s later, by when they'd crossed the whole 2.8 m block and gone off its back edge
                    // without jumping on up)
                    Lap(2);
                    if (s.ClimbFrom >= 0 && s.ClimbTo >= 0 && !s.ClimbGap && grounded && p.y > m.H[s.ClimbTo] - 0.3f) { s.NextPlan = 0f; s.FaceUntil = 0f; s.JumpCd = Math.Min(s.JumpCd, now); }
                    // (and free to jump again at once: the wait between jumps (0.5-0.8 s, against spamming at the block) was
                    // still running when the fast ones got across the block, so they ran off its back instead of jumping)
                    if (now >= s.NextPlan || !s.HasAim) { RacePlan(b, s, m, node, p, now); s.NextPlan = now + 0.2f + (float)_rng.NextDouble() * 0.1f; if (m.BigJumps) RaceFacePick(b, s, m, p, now); }
                    Lap(3);
                    Vector3 aim = now < s.GapUntil ? s.GapAim : s.Aim;
                    s.Doing = now < s.GapUntil ? "gap" : s.ClimbFrom >= 0 ? (s.ClimbGap ? "leap" : "climb") : "run";
                    // Fruit Chute, the side bots: from one pink bumper to the next on their side, tucking in right behind each
                    // (out of the fruit's way), waiting there a moment if fruit is coming down their way out, then stepping
                    // out past its tip and up to the next one
                    if (RaceFruitRound && s.FcLane != 0 && grounded && RaceShelterAim(b, s, m, node, p, now, out Vector3 shAim)) { aim = shAim; s.Doing = "shelter"; }
                    var gate = RaceGateAhead(m, p);
                    s.GateWait = false;
                    s.HoldLeap = false;
                    bool leapToGate = false;
                    if (gate != null && s.ClimbFrom >= 0 && s.ClimbGap)
                        leapToGate = Math.Abs(Vector3.Dot(RPos(m, s.ClimbTo), m.Axis) - gate.Along) < 3f;
                    if (leapToGate)
                    {
                        // a jump over a hole that lands right at the doors (Gate Crash's finish): time the jump itself
                        s.GateWait = RaceGateLeap(s, m, gate, p, now, speed, hv.magnitude, out aim); s.GapUntil = 0f;
                    }
                    else if (gate != null)
                    {
                        Vector3 planAim = aim;
                        s.GateWait = RaceGateAim(s, m, gate, p, now, speed, out aim, out bool squeeze, out bool useGate);
                        if (!useGate) { aim = planAim; s.Doing = "run"; }
                        else { s.ClimbFrom = -1; s.GapUntil = 0f; }
                        // a door about to shut in front of us: jump, then dive through (a noob only sometimes thinks of it)
                        if (squeeze && grounded && now >= s.JumpCd && (s.Skill != Noob || _rng.NextDouble() < 0.4))
                        { wantJump = true; s.JumpCd = now + 0.9f; s.LeapDiveAt = now + 0.2f; s.Doing = "gate-dive"; }
                    }
                    else s.GateRef = null;
                    Vector3 to = aim - p; to.y = 0f;
                    move = to.sqrMagnitude > 0.01f ? to.normalized : Vector3.zero;
                    if (s.GateWait && to.magnitude < 0.8f)
                    {
                        // in front of the closed gap: shuffle about, hop now and then, like everyone else there
                        Vector3 r = m.Right;
                        move = r * (Mathf.Sin(now * 2.3f + s.WeavePh) * 0.35f);
                        if (grounded && now >= s.JumpCd && now >= s.NextBarge)
                        {
                            s.NextBarge = now + 0.5f + (float)_rng.NextDouble() * 0.7f;
                            if (_rng.NextDouble() < 0.25) { wantJump = true; s.JumpCd = now + 0.8f; }
                        }
                    }

                    // sliding pushers on the way (Slime Climb's): from a spot they can't reach, time the dash through them
                    if (gate == null && RacePushTiming(b, s, m, node, p, hv, now, grounded, ref move))
                    { s.HoldLeap = true; s.GateWait = true; s.Doing = "time-push"; }
                    // a big fan across the way (The Whirlygig): wait for a blade to go by, then run through
                    if (_rcSegOn && gate == null && RaceFanTiming(b, s, m, node, p, hv, now, grounded, ref move))
                    { s.HoldLeap = true; s.GateWait = true; if (!s.Doing.StartsWith("fan-")) s.Doing = "wait-fan"; }

                    // a step up ahead: a running jump from where it clears it
                    Lap(4);
                    if (s.ClimbFrom >= 0 && s.ClimbTo >= 0)
                    {
                        Vector3 a0 = RPos(m, s.ClimbFrom), a1 = RPos(m, s.ClimbTo), face = (a0 + a1) * 0.5f;
                        Vector3 cd = a1 - a0; cd.y = 0f; cd.Normalize();
                        float dFace = Vector3.Dot(face - p, cd), H = m.H[s.ClimbTo] - m.H[s.ClimbFrom];
                        float v = Math.Max(Vector3.Dot(hv, cd), 3f), jumpAt;
                        if (TakeoffWindow(false, H, v, 0.5f, 0.5f, 99f, out float lo, out float hi)) jumpAt = Math.Min(lo + 0.3f * (hi - lo), lo + 0.8f);
                        else jumpAt = 0.9f;
                        if (H < 0.7f) jumpAt = Math.Max(jumpAt, 0.75f);
                        // a hole: take off right at its edge (a long one at the very last moment: they were landing half a
                        // metre short of Gate Crash's last one)
                        if (s.ClimbGap) { float gl = HorizDist(a0, a1); jumpAt = gl * 0.5f + 0.1f; }
                        if (s.ClimbHop)
                        {
                            // An inflatable wall to hop: a running jump from where the feet are over its top as the bean
                            // gets to it (~3 m out at full speed for the 1.8 m one). Not over within a few seconds (bumped,
                            // knocked back, too slow): round it like everyone else from now on.
                            float wy = RaceTubeBetween(m, a0, a1), wh = float.IsNegativeInfinity(wy) ? 1.8f : wy - m.H[s.ClimbFrom];
                            if (TakeoffWindow(false, wh + 0.12f, v, 0.5f, 0.5f, 99f, out float hl, out float hh)) jumpAt = Math.Min(hl + 0.3f * (hh - hl), hl + 0.8f);
                            else jumpAt = 2.8f;
                            jumpAt = Mathf.Clamp(jumpAt, 1.6f, 4f);
                            if (s.HopSince < 0f || HorizDist(s.HopPos, a1) > 3f) { s.HopSince = now; s.HopPos = a1; }
                            else if (now - s.HopSince > 6f)
                            {
                                s.HopGaveUp = true; s.HopSince = -1f; s.NextPlan = 0f;
                                MelonLogger.Msg($"[race] pro bot {b.NetId} couldn't hop the inflatable wall at ({face.x:0.0},{face.y:0.0},{face.z:0.0}): goes round it");
                            }
                        }
                        else s.HopSince = -1f;
                        // (a long jump on The Whirlygig: never early, every bit of the run-up counts; a little late at most)
                        if (m.BigJumps && s.ClimbGap && HorizDist(a0, a1) > 3.8f) jumpAt += Math.Min(0f, s.AimErr) * 0.4f;
                        else jumpAt += s.AimErr;
                        // A tall step (over ~1.4 m: The Whirlygig's 1.9 m blocks) or a jump up across a hole (off a block,
                        // 2.2 m across and 1.6 m up): only a jump at speed makes it. Jumping from a standstill at the wall,
                        // the bean rises against it and drops back: the whole crowd sat there doing that. So, too slow and
                        // too close to pick up speed: back off for a run-up (as far as the floor allows), then go; the jump
                        // goes off where, at the speed it's really going, the feet clear the top as it gets there.
                        bool tall = m.BigJumps && !s.ClimbHop && ((!s.ClimbGap && H > 1.4f) || (s.ClimbGap && H > 0.9f)), tallGo = false;
                        if (tall)
                        {
                            float vNow = Math.Max(0f, Vector3.Dot(hv, cd)), gapLen = s.ClimbGap ? HorizDist(a0, a1) : 0f;
                            float need = 5f;          // (x0.8: at 3.2-3.3 m/s they didn't make the 1.9 m blocks, from 4 m/s they did)
                            if (s.ClimbGap && JumpAbove(0, H + 0.1f, out _, out float tUp)) need = Math.Max(4f, gapLen / Math.Max(0.2f, tUp) + 0.5f);
                            float wlo = 0f, whi = 0f;
                            bool win = !s.ClimbGap && TakeoffWindow(false, H, Math.Max(vNow, 0.3f), 0.5f, 0.5f, 99f, out wlo, out whi);
                            float takeoff = s.ClimbGap ? gapLen * 0.5f : TakeoffWindow(false, H, need, 0.5f, 0.5f, 99f, out float nlo, out _) ? nlo : 1.5f;
                            // No backing off for a run-up (it cost them ages, in a crowd): at speed, the jump goes off where it
                            // clears the top; slow and right at it, keep pushing in and jump again and again, like players
                            // mashing jump at a ledge (the crowd shoves some of them up)
                            // Walking straight at it, facing it, and jumping gets a bean up there, no run-up needed: what failed
                            // was the bots jumping while the crowd steering had them going sideways, and then not pushing on at
                            // it in the air. So near it: head square at it, and hold that through the jump.
                            if (dFace < 2.5f && dFace > -0.3f) move = cd;
                            // (off the block up to the raised floor: take off ~0.7 m before the edge, still rising as it
                            // reaches the far side; at the very edge or past it they came up short and dropped into the slot)
                            float gapAt = gapLen * 0.5f + 0.7f;
                            if (s.ClimbGap)
                            {
                                // Only going the right way: up onto the block from its side and straight off again, they jumped
                                // still heading sideways and missed. Not lined up (or too slow) that close to the edge: step back
                                // square to it (there's ~2.8 m of block), turn, and go.
                                float hs = hv.magnitude;
                                bool lined = hs > 2f && Vector3.Dot(hv, cd) / hs > 0.8f;
                                if (now < s.RunupUntil)
                                {
                                    if (dFace >= s.RunupTo) s.RunupUntil = 0f;
                                    else { move = -cd; s.Doing = "line-up"; }
                                }
                                // (one line-up only: on a block crowded with beans there's no getting up to speed, and they
                                // shuffled back and forth on it for ages; after it, they go whatever)
                                else if (lined || now - s.LineUpAt < 2f) tallGo = dFace <= gapAt && dFace > -0.3f;
                                else if (grounded && dFace < gapAt + 0.3f && dFace > -0.3f)
                                { s.RunupUntil = now + 0.6f; s.RunupTo = gapAt + 1.0f; s.LineUpAt = now + 0.6f; move = -cd; s.Doing = "line-up"; }
                            }
                            // Pressed up against it, not moving (in the slot behind the blocks, or shoved there): a jump from
                            // there just goes up the face and drops back (Dummy Gumdrop did that for 30 s). Players step back
                            // half a metre and walk in: so step back ~0.35 s, then walk at it and jump on the way in.
                            else if (now < s.StepBackUntil) { move = -cd; s.Doing = "step-back"; if (dFace >= 1.3f) s.StepBackUntil = 0f; }
                            else if (grounded && vNow < 1.0f && dFace < 0.8f && dFace > -0.3f && now - s.StepBackAt > 1.5f)
                            { s.StepBackUntil = now + 0.35f; s.StepBackAt = now; move = -cd; s.Doing = "step-back"; }
                            else if (vNow >= need * 0.8f) tallGo = win && dFace <= wlo + 0.35f * (whi - wlo) && dFace > -0.3f;
                            else if (dFace < 1.0f && dFace > -0.3f) { tallGo = true; s.Doing = "climb-jump"; }
                            // and whatever the plan says: walking into it, nearly stopped, its side right in front: jump
                            if (!tallGo && !s.ClimbGap && grounded && now >= s.StepBackUntil && vNow < 1.5f && move.sqrMagnitude > 0.01f &&
                                Physics.Raycast(p + Vector3.up * 1.0f, move.normalized, out var fh, 0.9f, RaceMask(), QueryTriggerInteraction.Ignore) &&
                                RaceClass(fh.collider) == 0 && m.H[s.ClimbTo] - p.y < 2.2f)
                            { tallGo = true; s.Doing = "climb-jump"; }
                            // A bean right in the way of the jump (in front, or about to land where this one's going): hold the
                            // jump a moment and edge along the face instead. Jumping into each other over and over, beans
                            // knock each other down (two of them colliding in the air hard enough ragdolls both).
                            // (not off the block up to the next part: holding that one just runs them off the edge)
                            if (tallGo && !s.ClimbGap)
                            {
                                float rx = cd.z, rz = -cd.x; int blockers = 0; float side = 0f;
                                for (int k = 0; k < _crowdPos.Count; k++)
                                {
                                    if (_crowdId[k] == b.NetId) continue;
                                    var cp = _crowdPos[k]; float ox = cp.x - p.x, oz = cp.z - p.z, oy = cp.y - p.y;
                                    float fwd = ox * cd.x + oz * cd.z, lat = ox * rx + oz * rz;
                                    if (fwd < -0.2f || fwd > 1.6f || Math.Abs(lat) > 0.9f || oy < -0.6f || oy > 2.6f) continue;
                                    blockers++; side += lat;
                                }
                                // (but not for long: after 0.6-1.2 s of waiting it goes anyway, like players do)
                                if (blockers == 0) s.JumpHoldSince = -1f;
                                else if (s.JumpHoldSince < 0f) { s.JumpHoldSince = now; s.JumpHoldMax = 0.6f + (float)_rng.NextDouble() * 0.6f; }
                                if (blockers > 0 && now - s.JumpHoldSince < s.JumpHoldMax)
                                {
                                    tallGo = false; s.Doing = "wait-turn";
                                    float sg = side > 0f ? -1f : 1f;                    // (away from them, along the face)
                                    move = (cd * 0.4f + new Vector3(rx, 0f, rz) * sg).normalized;
                                }
                            }
                            if (tallGo)
                            {
                                s.TallAt = now; s.TallTop = m.H[s.ClimbTo]; s.TallV = vNow; s.TallD = dFace; s.TallFrom = p;
                                Vector3 land = a1 + cd * (s.ClimbGap ? 1.2f : 0.4f) - p; land.y = 0f;
                                s.ClimbPushDir = land.sqrMagnitude > 0.01f ? land.normalized : cd; s.ClimbPushUntil = now + 0.75f; s.PushIsClimb = !s.ClimbGap;
                            }
                        }
                        bool stalled = dFace < 0.9f && hv.magnitude < 1f;
                        if (stalled) { if (s.ClimbStall < 0f) s.ClimbStall = now; } else s.ClimbStall = -1f;
                        // A long jump on The Whirlygig (to the end platform past the giant fan, onto the big disc from the sides):
                        // only going fast enough to make it, with a dive if need be. Slow at the edge (knocked about by the bar
                        // there, or just after jumping it), it took off anyway and dropped short: back off for a run-up instead.
                        bool longJ = m.BigJumps && s.ClimbGap && !tall && HorizDist(a0, a1) > 3.8f, longOk = true;
                        if (longJ)
                        {
                            float vJ = Math.Max(0f, Vector3.Dot(hv, cd)), tL = (15f + MathF.Sqrt(Math.Max(0f, 225f - 90f * H))) / 45f;
                            longOk = vJ >= 6f && vJ * tL + 0.8f >= HorizDist(a0, a1) - 0.7f;   // (+0.8: what a late dive adds; the side discs' 4-5 m gaps were
                                                                                                  // being jumped from ~4 m/s, and they dropped short)
                            if (now < s.RunupUntil) { move = -cd; s.Doing = "run-up"; if (dFace >= s.RunupTo) s.RunupUntil = 0f; longOk = false; }
                            else if (!longOk && grounded && dFace <= jumpAt + 1.5f && dFace > -0.3f && !s.HoldLeap)
                            { s.RunupUntil = now + 1.2f; s.RunupTo = jumpAt + 5f; move = -cd; s.Doing = "run-up"; }
                        }
                        // Fall Mountain's drop off the orange start platform into the middle corridor (a 1.5 m hole, 1.8 m down):
                        // they all jumped it and came down hard enough to ragdoll, which costs them the start (24 Nov).
                        // A quarter jump it, the rest just run off the edge and drop (running pace clears 1.5 m easily falling 1.8)
                        bool fmDrop = RaceFmRound && s.ClimbGap && H < -1f && m.Along != null && m.Along[s.ClimbFrom] < FmStartLanes;
                        if (fmDrop && !s.FmDropJump)
                        {
                            if (!s.FmDropLogged && _rcFmSideLogs++ < 24) { s.FmDropLogged = true; MelonLogger.Msg($"[race] bot {b.NetId} runs off the start drop ({-H:0.0} m down, {HorizDist(a0, a1):0.0} m across) without jumping"); }
                        }
                        else if (!s.HoldLeap && grounded && now >= s.JumpCd && (!longJ || longOk) && (tall ? tallGo : ((dFace <= jumpAt && dFace > -0.3f) || (s.ClimbStall > 0f && now - s.ClimbStall > 0.3f))))
                        {
                            wantJump = true; s.JumpCd = now + (tall ? 0.5f + (float)_rng.NextDouble() * 0.3f : 0.7f); s.ClimbStall = -1f; s.JumpHoldSince = -1f;
                            // (off the block up to the next part: 60% of them jump and dive, which carries further)
                            if (tall && s.ClimbGap && s.BlockDiver) s.LeapDiveAt = now + 0.3f;
                            if (s.ClimbGap || s.ClimbHop) { s.LeapAim = a1 + cd * 1.5f; s.LeapAimUntil = now + 1.2f; }
                            if (s.ClimbGap && m.Narrow[s.ClimbTo])
                            {
                                // Onto a log or a thin walkway: steer in the air for where the way goes on along it, not
                                // straight on past the landing (from the end of one log onto the next one off to the side,
                                // the jump carried them across the 1.2 m top and off the far side)
                                var ff = RF(m); int q = s.ClimbTo; float run = 0f;
                                for (int k = 0; k < 12 && run < 2.5f; k++) { int nx = ff.Next[q]; if (nx < 0) break; run += HorizDist(RPos(m, q), RPos(m, nx)); q = nx; }
                                if (run > 1f) s.LeapAim = RPos(m, q);
                            }
                            if (s.ClimbHop) { s.HopTryAt = now; s.HopWall = face; s.HopDir = cd; }
                            if (s.ClimbGap && HorizDist(a0, a1) > 3.8f)
                            {
                                // A long one: a dive stretches it, but only past ~4.6 m between spots. Diving this early on a
                                // shorter level one flattens the arc: on Slime Climb's 4 m gaps 4 bots of 12 dropped into the
                                // hole that way and 2 more landed on their belly. (Gate Crash's last one is 7 m: still dives.)
                                // (The Whirlygig's 4.2 m gap onto the big disc is 5 m spot to spot, on the level: a plain running
                                // jump carries ~6 m there, so no dive)
                                if (m.BigJumps)
                                {
                                    // The Whirlygig's long jumps (5-8 m spot to spot, level or a little down): dive only when the
                                    // jump alone won't carry it over, and then near the top of the jump. Diving at 0.15 s
                                    // flattened the arc and they came up short; diving when not needed landed them on their
                                    // bellies right where the giant fan's paddle comes round.
                                    float vNowJ = Math.Max(0f, Vector3.Dot(hv, cd));
                                    float tLand = (15f + MathF.Sqrt(Math.Max(0f, 225f - 90f * H))) / 45f;
                                    if (vNowJ * tLand < HorizDist(a0, a1) - 0.7f) s.LeapDiveAt = now + 0.3f;
                                }
                                else if (HorizDist(a0, a1) > 4.6f) s.LeapDiveAt = now + 0.15f;
                                RaceLeapLog(b, s, m, p, a0, a1, now);
                            }
                            if (s.ClimbGap && m.SpinOf != null && (m.SpinOf[s.ClimbFrom] > 0 || m.SpinOf[s.ClimbTo] > 0)) RaceSpinLeap(b, s, p, a1, cd, now);
                        }
                        if (dFace < -0.6f || (!s.ClimbGap && !s.ClimbHop && p.y > m.H[s.ClimbTo] - 0.2f)) s.NextPlan = 0f;       // up (or past it): carry on
                    }

                    // squeezed against the wall on the way to its gap: players hop and barge rather than wait politely
                    Lap(5);
                    if (now < s.GapUntil && grounded && hv.magnitude < 2f && now >= s.JumpCd && now >= s.NextBarge)
                    {
                        s.NextBarge = now + 0.4f + (float)_rng.NextDouble() * 0.5f;
                        if (_rng.NextDouble() < 0.35) { wantJump = true; s.JumpCd = now + 0.7f; }
                    }

                    // stuck? (no headway for a while that a moving obstacle doesn't explain)
                    if (dist < s.BestDist - 0.8f) { s.BestDist = dist; s.BestAt = now; s.Unsticks = 0; }
                    else if (dist > s.BestDist + 4f) { s.BestDist = dist; s.BestAt = now; }        // knocked back / fell: fine, from here
                    if (s.Waiting || s.GateWait) s.BestAt = Math.Max(s.BestAt, now - 1.5f);
                    if (grounded && now - s.BestAt > 2.5f && now >= s.UnstickUntil)
                    {
                        s.Unsticks++; s.BestAt = now;
                        s.UnstickUntil = now + 0.6f; s.UnstickSide = _rng.NextDouble() < 0.5 ? -1f : 1f;
                        if (s.Slope < 0.1f || s.Unsticks % 2 == 0) { wantJump = true; s.JumpCd = now + 0.6f; }
                        if (s.Unsticks % 3 == 0) { s.Lane = ((float)_rng.NextDouble() - 0.5f) * 5f; RaceStuckDiag(b, s, m, p, node, dist, move); }
                    }
                    if (now < s.UnstickUntil && !(node >= 0 && m.Narrow[node]))      // (on a log: no side-step, that's off it)
                    {
                        Vector3 r = Vector3.Cross(Vector3.up, move.sqrMagnitude > 0.01f ? move : Vector3.forward);
                        move = (r * s.UnstickSide + move * 0.4f).normalized; s.Doing = "unstick";
                    }

                    // the way it's heading: a little weave, a little room from the bean in front
                    // (not on narrow footing: on top of a log or a walkway, weaving or side-stepping a neighbour is how you
                    // fall off; there players just run straight along the middle)
                    Lap(6);
                    bool narrow = node >= 0 && (m.Narrow[node] || m.Pen[node] > 0.5f);
                    if (s.ClimbFrom < 0 && now >= s.GapUntil && !s.GateWait && !narrow && move.sqrMagnitude > 0.01f)
                    {
                        float mx = move.x, mz = move.z, ml = MathF.Sqrt(mx * mx + mz * mz); mx /= ml; mz /= ml;
                        float rx = mz, rz = -mx;                                      // (Cross(up, move))
                        float w = MathF.Sin(now * s.WeaveFq + s.WeavePh) * s.Weave;
                        mx += rx * w; mz += rz * w;
                        float px0 = p.x, py0 = p.y, pz0 = p.z;
                        for (int k = 0; k < _crowdPos.Count; k++)
                        {
                            if (_crowdId[k] == b.NetId) continue;
                            var cp = _crowdPos[k];
                            float ox = cp.x - px0, oz = cp.z - pz0, od = MathF.Sqrt(ox * ox + oz * oz);
                            if (od < 0.05f || od > 1.3f || ox * mx + oz * mz < 0f || Math.Abs(cp.y - py0) > 1.2f) continue;
                            float side = ox * rx + oz * rz >= 0f ? 1f : -1f;
                            mx -= rx * side * (1.3f - od) * 0.5f; mz -= rz * side * (1.3f - od) * 0.5f;
                        }
                        ml = MathF.Sqrt(mx * mx + mz * mz);
                        move = ml > 0.01f ? new Vector3(mx / ml, 0f, mz / ml) : move;
                    }

                    // Fruit Chute, on the belt: now and then a quick sidestep, like a player tapping A or D for a moment while
                    // holding forward (30-50 degrees off for 0.15-0.5 s, every 0.6-2.5 s), not a laser-straight line. Leaning back
                    // towards its own line more often than away; never into a pink bumper.
                    if (RaceFruitRound && grounded && node >= 0 && m.BeltVx != null && (m.BeltVx[node] != 0f || m.BeltVz[node] != 0f) && move.sqrMagnitude > 0.01f)
                    {
                        if (now >= s.TapNext)
                        {
                            bool tapNoob = s.Skill == Noob;
                            s.TapNext = now + (tapNoob ? 0.4f : 0.6f) + (float)_rng.NextDouble() * (tapNoob ? 1.4f : 1.9f);
                            float toLine = Vector3.Dot(s.Aim - p, Vector3.Cross(Vector3.up, move.normalized));
                            float sgn = _rng.NextDouble() < (Math.Abs(toLine) > 1.5f ? 0.75 : 0.5) ? Math.Sign(toLine == 0f ? 1f : toLine) : -Math.Sign(toLine == 0f ? 1f : toLine);
                            s.TapAng = sgn * (30f + (float)_rng.NextDouble() * 20f);
                            s.TapUntil = now + 0.15f + (float)_rng.NextDouble() * 0.35f;
                        }
                        if (now < s.TapUntil)
                        {
                            Vector3 tm = Quaternion.Euler(0f, s.TapAng, 0f) * move;
                            if (m.BumpCell == null || RaceBumpDist(m, p.x + tm.x * 1.5f, p.z + tm.z * 1.5f, 1.2f) >= 1.2f) move = tm;
                            else s.TapUntil = now;
                        }
                    }

                    // A turnstile wing in front: push it well out from where it turns (pushing next to the pole does nothing)
                    Lap(7);
                    if (now >= s.NextPushCheck)
                    {
                        s.NextPushCheck = now + 0.25f; s.PushSide = 0f;
                        if (move.sqrMagnitude > 0.01f && Physics.Raycast(p + Vector3.up * 1.0f, move.normalized, out var ph, 2f, RaceMask(), QueryTriggerInteraction.Ignore)
                            && RaceClass(ph.collider) == 1 && !NavIgnore(ph.collider))
                        {
                            var prb = ph.collider.attachedRigidbody;
                            if (prb != null)
                            {
                                Vector3 r = Vector3.Cross(Vector3.up, move.normalized), piv = prb.worldCenterOfMass;
                                float side = Vector3.Dot(ph.point - piv, r);
                                if (Math.Abs(side) < 3f) { s.PushSide = side >= 0f ? 1f : -1f; s.PushRight = r; }
                            }
                        }
                    }
                    if (s.PushSide != 0f) { move = (move + s.PushRight * (s.PushSide * 0.7f)).normalized; s.Doing = "push"; }

                    // moving obstacles (a low spinning bar coming: jump it)
                    if (_rcSegOn && grounded && now >= s.JumpCd && RaceSegJump(b, s, p, move, speed))
                    { wantJump = true; s.JumpCd = now + 0.7f; s.Doing = "jump-bar"; }
                    if (RaceFruitRound && grounded && now >= s.JumpCd && RaceLogJump(b, s, m, p, hv, now))
                    {
                        wantJump = true; s.JumpCd = now + 0.8f; s.Doing = "jump-log";
                        // and keep going forward over it (no turning in the air)
                        Vector3 fwl = RaceChuteDir(m); move = fwl;
                        s.LeapAim = p + fwl * 200f; s.LeapAimUntil = now + 0.9f;
                    }
                    Lap(8);
                    if (RaceFmRound) RaceHammerSide(b, s, m, p, ref move, now, grounded);
                    Lap(9);
                    s.Waiting = RaceAvoid(s, m, p, node, ref move, speed, now < s.PushGoUntil);
                    if (s.Waiting) s.Doing = move.sqrMagnitude < 0.01f ? "wait" : "dodge";
                    s.Waiting |= s.GateWait;

                    // hops (some players never stop), and a dive over the line
                    Lap(10);
                    bool calm = !s.Waiting && s.ClimbFrom < 0 && now >= s.GapUntil && node >= 0 && m.Pen[node] < 0.5f && !m.Narrow[node];
                    bool flat = s.Slope < 0.1f;            // (a hop on a ramp lands you sliding back: nobody does that twice)
                    if (s.Skill == Noob) { calm = !s.Waiting && s.ClimbFrom < 0; flat = true; }   // (a noob does it anyway, logs and ramps included)
                    // (The Whirlygig's start, down the slope to where it narrows: the bunny hoppers go every 0.3 s there,
                    // slope or not, i.e. straight back up as they land)
                    bool startHop = _rcSegOn && s.BunnyHop && p.z < WgStartHopZ;
                    if (startHop) { calm = !s.Waiting && s.ClimbFrom < 0; flat = true; }
                    if (grounded && now >= s.NextHop)
                    {
                        s.NextHop = now + (startHop ? 0.3f : s.BunnyHop ? 0.9f + (float)_rng.NextDouble() * 0.2f : s.HopEvery * (0.6f + (float)_rng.NextDouble() * 0.8f));
                        if (calm && flat && now >= s.JumpCd) { wantJump = true; s.JumpCd = now + (startHop ? 0.25f : 0.6f); }
                    }
                    // Dizzy Heights' bunny hops, where players do them: from the purple strip at the end of the first part down
                    // through the dip and up the hump into the ball part (z -116 to -88, every landing). Nowhere else: not up
                    // the 33 deg purple ramps by the cannons (they landed on the slope, slid back and hopped again at the bottom
                    // for good; players run up those), and not up the climb to the finish (18 Nov: they jumped uphill
                    // there).
                    // (and the 30% that bunny-hop the first part, over its turntables: in the air the floor doesn't carry you)
                    bool dhZone = RaceSpinRound && ((p.z > DhHopZ0 && p.z < DhHopZ1) || (s.DzStyle == DzHop && p.z > DhS1Z0 && p.z <= DhHopZ0));
                    if (dhZone && grounded && node >= 0 && s.ClimbFrom < 0 && !s.Riding && now >= s.JumpCd && move.sqrMagnitude > 0.01f)
                    {
                        wantJump = true; s.JumpCd = now + 0.25f; s.Doing = "ramp-hop";
                        if (_rcRampHopLogs++ < 6) MelonLogger.Msg($"[race] bot {b.NetId} bunny-hops into the ball part at ({p.x:0.0},{p.y:0.0},{p.z:0.0})");
                    }
                    if (s.Diver && _rcCrownGo == null && dist < 4.5f && dist > 0.5f && grounded && hv.magnitude > 4f) wantDive = true;   // (no "dive over the line" by the crown: off the ledge they went)
                    // a noob dives now and then for no reason (and lies there a moment getting up)
                    if (s.Skill == Noob && now >= s.NextDiveRoll)
                    {
                        s.NextDiveRoll = now + 10f + (float)_rng.NextDouble() * 12f;
                        if (grounded && hv.magnitude > 4f && _rng.NextDouble() < 0.2 && !(_rcCrownGo != null && dist < 25f)) wantDive = true;
                    }
                    // amateurs and noobs stop or turn to look around now and then
                    if (s.Skill != Pro && now >= s.NextPauseRoll && s.ClimbFrom < 0 && !s.GateWait)
                    {
                        bool noob = s.Skill == Noob;
                        s.NextPauseRoll = now + (noob ? 6f + (float)_rng.NextDouble() * 10f : 15f + (float)_rng.NextDouble() * 25f);
                        if (_rng.NextDouble() < (noob ? 0.3 : 0.12))
                        {
                            s.PauseUntil = now + (noob ? 0.25f + (float)_rng.NextDouble() * 0.35f : 0.15f + (float)_rng.NextDouble() * 0.2f);
                            s.PauseTurn = noob && _rng.NextDouble() < 0.6 ? (_rng.NextDouble() < 0.5 ? -80f : 80f) : 0f;
                        }
                    }
                    if (now < s.PauseUntil)
                    {
                        if (s.PauseTurn == 0f) move = Vector3.zero;
                        else move = Quaternion.Euler(0f, s.PauseTurn, 0f) * move * 0.5f;
                        s.Doing = "dawdle";
                    }

                    TickGrab(b, tasks, p, now, ref move, calm && dist > 15f);
                }
            }

            // how the jumps up tall steps went (the first dozen each round): landed up there, or not
            Lap(11);
            if (s.TallAt > 0f && (now - s.TallAt > 1.6f || (grounded && now - s.TallAt > 0.35f)))
            {
                if (_rcTallLogs++ < 12)
                    MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} jumped up to {s.TallTop:0.0} from ({s.TallFrom.x:0.0},{s.TallFrom.y:0.0},{s.TallFrom.z:0.0}) " +
                                    $"at {s.TallV:0.0} m/s, {s.TallD:0.0} m out: {(p.y > s.TallTop - 0.3f ? "made it" : $"didn't (now at y {p.y:0.0})")}");
                s.TallAt = -1f;
            }
            // how the pros' hops over the inflatable wall went (the first few each round)
            if (s.HopTryAt > 0f && (now - s.HopTryAt > 2f || (grounded && now - s.HopTryAt > 0.35f)))
            {
                Vector3 dw = p - s.HopWall; dw.y = 0f;
                bool over = Vector3.Dot(dw, s.HopDir) > 0.3f;
                if (over) _rcHopUp++; else _rcHopMiss++;
                if (_rcHopLogs < 10)
                {
                    _rcHopLogs++;
                    MelonLogger.Msg($"[race] pro bot {b.NetId} hopped the inflatable wall at ({s.HopWall.x:0.0},{s.HopWall.z:0.0}): " +
                                    (over ? "over" : "bounced back") + $" ({_rcHopUp} over, {_rcHopMiss} bounced so far)");
                }
                s.HopTryAt = 0f;
            }

            if (RaceFruitRound) RaceBoulderScan(now);
            if (RaceSpinRound) RaceSpawnScan(now);
            if (_rcCrownGo != null)
            {
                RaceBoulderScan(now);
                if (!stunned && now >= Round.GoTime + s.React) RaceCrownTick(b, s, tasks, p, now, grounded, ref move, ref wantJump);
            }

            if (s.LeapDiveAt > 0f && now >= s.LeapDiveAt)
            {
                s.LeapDiveAt = 0f; wantDive = true;
                if (s.LeapLogged)
                {
                    bool g2 = false; try { g2 = b.Fgcc.IsTouchingGround; } catch { }
                    MelonLogger.Msg($"[race] bot {b.NetId} dives {now - s.LeapLogAt:0.00} s into the jump at ({p.x:0.0},{p.y:0.0},{p.z:0.0}) (on the ground: {g2})");
                }
            }
            if (s.LeapLogged && now - s.LeapLogAt > 1.2f)
            {
                s.LeapLogged = false;
                MelonLogger.Msg($"[race] bot {b.NetId} 1.2 s after its jump is at ({p.x:0.0},{p.y:0.0},{p.z:0.0}), doing '{s.Doing}'");
            }
            if (RaceSawRound && !s.Finished && !stunned && now >= Round.GoTime + s.React) RaceSawSteer(b, s, pReal, grounded, ref move, ref wantJump, now);
            if (RaceWgRound && !s.Finished && !stunned && now >= Round.GoTime + s.React) RaceWgSkip(b, s, tasks, p, vel, grounded, ref move, ref wantJump, ref wantDive, now);
            if (wantJump) { b.JumpUntil = now + 0.2f; s.SelfJumpAt = now; }
            if (wantDive) { b.DiveUntil = now + 0.2f; s.SelfJumpAt = now; }
            // the first half second after GO, for two bots: how fast they actually get going (you saw them walk a moment first)
            if (_rcGoLogs < 14 && b.NetId <= 1002 && now >= Round.GoTime && now < Round.GoTime + 0.75f && now - Round.GoTime >= s.GoLogNext)
            {
                s.GoLogNext = now - Round.GoTime + 0.1f; _rcGoLogs++;
                Vector3 hv0 = vel; hv0.y = 0f;
                MelonLogger.Msg($"[race] GO +{now - Round.GoTime:0.00} s: bot {b.NetId} speed {hv0.magnitude:0.0} m/s, stick ({move.x:0.00},{move.z:0.00}) |{move.magnitude:0.00}|, " +
                                $"'{s.Doing}', {(grounded ? "on the ground" : "in the air")}, map {(m != null && m.Ready ? "ready" : "not ready")}");
            }

            // On a conveyor: steer against the belt, so the way the bot actually goes is where it means to go (the belt
            // carries it back while it runs; running at a slant, that turned into drifting sideways, off the edge in the end)
            Lap(12);
            if (grounded && move.sqrMagnitude > 0.01f && _rm != null && _rm.Ready && _rm.OnConv != null)
            {
                int cn = RaceNodeAt(_rm, p);
                if (cn >= 0 && _rm.OnConv[cn]) move = RaceBeltSteer(p, move, now);
            }
            // On a turntable: steer against the way it turns (the same idea)
            if (grounded && move.sqrMagnitude > 0.01f && _rcSpins.Count > 0 && !s.Riding) move = RaceSpinSteer(p, move, now);
            // (up onto a block: stop pushing once up there. Pushing on, the fast ones (9-13 m/s) went straight across the 2.8 m
            // block and off its back into the slot behind it before they could jump on up)
            if (now < s.ClimbPushUntil && s.PushIsClimb && grounded && p.y > s.TallTop - 0.3f) s.ClimbPushUntil = 0f;
            if (now < s.ClimbPushUntil && !stunned) move = s.ClimbPushDir;      // (through a jump up onto a step: keep pushing at it)
            s.LastMove = move;
            if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
            if (jump != null) jump.isRequested = now < b.JumpUntil;
            if (dive != null) dive.isRequested = now < b.DiveUntil;
        }

        // See Saw, every step. 21 Nov, first test (they didn't try to balance the seesaws, so they tilted all the way,
        // and they ran into the void when one was tilted to the other side; the log:
        // a bean 10 m out tips a plank ~16 deg, ten on one side pin it at its 40 deg stop). Second test (at the start
        // they just kept jumping, and they all fell because they were all on one side; the log: the
        // look-ahead saw the beans in front as edges with gaps, and the bots that couldn't get across stood still on the low
        // side right by the far edge, where balancing was off, and kept the plank pinned at 40 deg all round).
        //   - balance, all the time on a plank: the bot goes to its spot across the plank: its own offset either side of the
        //     hinge line (up to 4 m, half of them each side) moved towards the side that's up, 0.3 m a degree it's tipped
        //     (and how fast it's going), up to 7 m. Their weight levels it. Only right at the far edge, about to jump across,
        //     does the way take over;
        //   - crossing: every 0.15 s it looks ahead along the course (beans ignored) for the edge of what it's on and where it'd
        //     land past it. Up to 1.8 m higher or 6 m lower: fine (jump the gap or step at the edge). Too high, or nothing
        //     there (the next plank tipped away): along the edge to the nearest place it can get across (within 18 m); none:
        //     back off the edge and keep balancing (that's what brings the planks round) instead of standing on the low side.
        //     On the low half of a plank tipped over 20 deg, getting back up comes first.
        private const int SawNone = 0, SawSide = 1, SawWait = 2;
        private static int _rcSawLogs, _rcSawJumpLogs, _rcSawBoardLogs, _rcSawDropLogs, _rcFloorMask = -1;
        private static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<RaycastHit> _rcFloorHits;
        // the floor under a point: the highest floor hit, whatever else is in the way. (3rd test, 21 Nov: the beans in front
        // at the start still read as edges with gaps, "jumps across ... gap 0.5 m, landing +0.0" all over the spawn
        // platform: their colliders aren't all on the bean layer. Anything that isn't floor is skipped now.)
        private static bool RaceFloorAt(Vector3 at, float fromY, float down, out float y, out Collider c)
        {
            y = 0f; c = null;
            if (_rcFloorMask == -1)
            {
                _rcFloorMask = RaceMask() & ~(1 << 9);
                int cp = LayerMask.NameToLayer("ClientPlayer"); if (cp >= 0) _rcFloorMask &= ~(1 << cp);
            }
            if (_rcFloorHits == null) _rcFloorHits = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<RaycastHit>(16);
            int n = Physics.RaycastNonAlloc(new Ray(new Vector3(at.x, fromY, at.z), Vector3.down), _rcFloorHits, down, _rcFloorMask, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                var h = _rcFloorHits[i];
                if (h.distance >= best || RaceClass(h.collider) != 0) continue;
                best = h.distance; y = h.point.y; c = h.collider;
            }
            return c != null;
        }
        // boarding a plank here: not onto the low half of one tipped over 12 deg (that's what pinned the first plank at
        // 40 deg all round: everyone boarded wherever they could get on, which was its low side), nor onto a half that
        // will be by then (tipping that way: a second later, at the rate it's going), so a crowd boarding one side waits
        // for the first of them to spread out instead of all landing on it at once
        // (12 deg / 1 s ahead before the planks were made 4x stiffer: too many waits; 15 since. 11th test, 22 Nov: bots
        // shouldn't be waiting, and a crowd was waiting at most crossings for the next plank to level. Only a plank
        // tipped right over (25 deg, or getting there) is worth waiting for now; the lines level the rest once they're on)
        private static bool RaceSawGoodBoard(Vector3 land) => RaceSawBoardDown(land) < 25f;
        // how far down where it'd land is (deg), or will be in 0.6 s at the rate it's going (0: not a plank, or near its hinge)
        private static float RaceSawBoardDown(Vector3 land)
        {
            if (!SeeSaw.OnPlank(land + Vector3.up * 0.1f, out var pl, out float outM, out float down)) return 0f;
            if (Math.Abs(outM) < 3f) return 0f;
            float rateHere = SeeSaw.DownPlusRate(pl) * (outM >= 0f ? 1f : -1f);
            return down + Math.Max(0f, rateHere) * 0.6f;
        }
        // looking ahead from x along the course: how far to the edge of what we're on (0: none within 5 m) and the height of
        // where we'd land past it (NaN: nothing)
        private static float RaceSawAhead(float x, Vector3 pr, float fz, Collider c0, out float landY, out float gap) => RaceSawAhead(x, pr, fz, c0, out landY, out gap, out _);
        private static float RaceSawAhead(float x, Vector3 pr, float fz, Collider c0, out float landY, out float gap, out float landZ)
        {
            landY = float.NaN; gap = 0f; landZ = float.NaN;
            float top = pr.y + 4f;
            for (float k = 0.5f; k <= 5.01f; k += 0.5f)
            {
                var q = new Vector3(x, 0f, pr.z + fz * k);
                bool hit = RaceFloorAt(q, top, 10f, out float y, out var c);
                if (hit && (c == c0 || Math.Abs(y - pr.y) <= 0.4f)) continue;      // (still on it, or the next thing flush with it)
                for (float k2 = k; k2 <= k + 3.01f; k2 += 0.5f)
                {
                    if (RaceFloorAt(new Vector3(x, 0f, pr.z + fz * k2), top, 10f, out float y2, out _)) { landY = y2; gap = k2 - k; landZ = pr.z + fz * (k2 + 0.5f); break; }
                }
                return k;
            }
            return 0f;
        }
        // 4th test, 21 Nov (they waited on the edge when they could just jump on the other side, and at the very start a
        // lot of them fell off the second seesaw because they all jumped on one side instead of the middle: they need to
        // spread out more and come from different directions; the log: at the far
        // edge of the first plank most of the field waited, "nowhere to cross within 18 m": looking along the edge, every
        // spot more than 3 m higher or lower on its own tipped plank was skipped, so the middle of the next plank was never
        // found; and the ones that had boarded the second plank first all landed ~8-15 m out on its one side):
        //   - towards a plank (the last 10 m before it, from a plank or a platform), each bot heads for that plank's hinge
        //     line, at its own offset either side (up to 3 m): they board it in the middle, spread out, from either side;
        //   - looking along the edge for a place to get across, the height of where it's standing doesn't rule a spot out;
        //   - held back from boarding onto a low half for 2.5 s with the jump in reach: it goes anyway (no waiting all day);
        //   - off the start they set off over 1.2 s instead of all at once, so they don't all reach the planks together.
        // 5th test, 21 Nov (stuck; the log: 46 of 59 bots 'climb back' from 12 s on, the first plank pinned
        // at its 40 deg stop with ~37 bots on its low side and the second at its stop the other way with 11). How it went:
        // the whole field reached the first plank's far edge within a couple of seconds, and every one of them headed for
        // the next plank's hinge line, 11 m off the first one's to the same side (and, held back from the second's low
        // half, walked along the edge further that way still): ~-374 kN m on a spring of 280 kN m/rad, pinned in 3 s, the
        // second pinned by the ones that got across. Nobody can walk up a plank at 40 deg, so 'climb back' held them there
        // for good. Each bot balancing for itself can't fix that: forty of them all doing the same thing is forty times
        // too much (and at the far edge the way took over anyway). So now:
        //   - each plank is planned as a whole, ten times a second: where everyone on it stands across it, so their weight
        //     (and real players', where they are) adds up to nothing, plus a little against the way it's tipped and
        //     tipping. The ones heading off it (the last 8 m) and the ones just on (the first 4 m) count where they really
        //     are; the rest share out the difference between them, each around its own spot (up to 3 m either side);
        //   - heading off a plank, each bot takes a crossing lane (worked out once per plank from the level: the stretches
        //     of its far edge with something to land on): onto a plank, halfway between the two hinge lines; onto solid
        //     ground, its middle. Where there's a choice, the side that evens out the ones already heading off (a plank
        //     onto two islands: left, right, left...);
        //   - on a plank nobody walks along the edge looking for a better place to cross (that's what moved the crowd):
        //     it waits back from the edge on its lane, and only gets a new lane if its own has had nowhere to land for 4 s;
        //   - stuck on the low half of a plank pinned over 28 deg for 4 s: drops off its low end (back to the checkpoint),
        //     which lets the plank come back, rather than standing there all round;
        //   - off the start they set off over 2.5 s instead of 1.2 (a simulation of the first plank: 40 bots over 1.2 s
        //     tipped it ~20 deg even planned like this; over 2.5 s ~10).
        // 6th test, 21 Nov (stuck at the beginning; the log: the second plank and on fine now, but the first one
        // pinned again from 9 s: at 6 s 26 of its 39 bots were already on their way off it at once (one lane, 5.5 m out),
        // the second plank had tipped 13 deg under the first few to land, so they all waited on their lane "until it
        // levels", 26 x 5.5 m on one side with 10 left to hold it: over in 3 s, and tipped that far the second plank's
        // edge was 2-4 m up, out of reach. The ones that dropped off got back on at the start onto its low half (held
        // back 2.5 s, then went anyway) and pinned it again.) So:
        //   - near the far edge a bot waits its turn (4.5 m or more back, holding the plank level with the rest) and is let
        //     off while what the let-off ones weigh out on their lanes stays within 8 m + 4 m per bot left to hold it, or
        //     evens it out; and only while its side of this plank isn't tipped down 10 deg+ and where it'd land isn't 8+;
        //   - let off but it can't get across from its lane after all: a second there, then it gives its turn back;
        //   - from solid ground, the 2.5 s "go anyway" only onto a plank tipped less than 22 deg.
        // (simulated: the first two planks, 40 bots: ~10 deg at most on the first, ~13 on the second, 1-2 s slower overall)
        // 7th test, 21 Nov (some bots waited when they could clearly just hop on; the log: a 3-minute round,
        // 37 of 59 in by the end, ~18 bots 'saw-queue' and ~10 'saw-wait' at any time). What held them: lanes picked to
        // even out a plank's weight first and the distance second (bot 1009 walked 29 m along a plank's far edge to the
        // lane onto the plank on the right, the one straight ahead being a hop away); no letting off while their own side
        // was tipped 10 deg+, nor onto a landing side tipped 8+, crowd or not (most planks had 2-4 bots on them); and
        // then a second of waiting and 1.5 s before trying again. Now: the nearest lane it can get across from the way
        // things are tipped right now (worked out from both planks' tops: up to 1.9 m up, 5.5 m down; not onto the low
        // half of a plank tipped 15+), crossing onto ground right where it is; the weight rule only with 8+ on the plank;
        // half a second on a lane it then can't get across from, 0.3 s before the next pick; from solid ground onto a
        // tipped plank, 1.5 s held back instead of 2.5. (The checkpoint islands are 0.4 m below the planks' tops, not
        // 1.85 above: the bots got onto them from the low side too.)
        // 8th test, 21 Nov (they gathered at the purple seesaw waiting for the blue one to tilt back, then all jumped on
        // it and ended up on one side instead of in the middle to keep it balanced. At the start they have to get through
        // the first set of seesaws without stopping once. The server was very slow too: the game clock
        // ran at 78-84% of real time while 40+ bots stood packed
        // in the queue on the first plank). The log: 47 bots on the first plank at once, 44 'waiting their turn'; the
        // second plank pinned at 38-40 deg by the first 8 to get across: they landed 5.5 m right of its hinge and its way
        // off (onto the third) is 5 m right of it too, so nothing ever put weight on its left. (The weight rule only
        // started at 8 bots on a plank, 7th test.) No more queue and no more letting off; instead each bot gets its own
        // line across each plank when it gets on: from where it landed (e) to its crossing (o), via the middle at
        // -(e + o) / 2, so over the plank it weighs out to nothing on its own whatever the others do; the plan shares out
        // what's left (bunching) as before. Crossing onto another plank now 3/4 of the way to its hinge line (lands
        // nearer the middle); onto an island, at its end nearest the hinge. Lane picked at boarding for the least walking
        // across, re-picked near the far edge (every 0.3 s) if it's out of reach the way things are tipped then. Sideways
        // up to 1.2 against 0.8 forward on a plank (0.75 before: they couldn't keep to a line). Off the start they all set
        // off at GO but pace themselves to reach the first plank over 1.6..6.6 s, and get on it spread up to 12 m either
        // side of its hinge. Fewer planks, simulated (59 bots, three planks, the first two hinges 11 m apart): 11-16 deg
        // at most, every crossing in reach, nobody stops; with 1.2 sideways and a 2.5 s spread: 17-34 deg. The line only
        // weighs as much as the plank's crowd: with 1 bot on it, straight from e to o; full from 6.
        // 9th test, 22 Nov (they didn't go on the blue one; the log: all 59 got onto the first plank within 4.3 s
        // of the first, 46-54 on it at once, their average 1.5-3.5 m left of its hinge (planned: on their lines, a metre
        // or two right), over to 40 deg by 9 s, the crossing onto the second plank out of reach from its low side. A plank
        // with 50 on it at 4x moves 1 deg for every 2.5 bean-metres: a metre off on average is 20 deg, and in a crowd
        // that size they're more than that off. Simulated again with each bot up to a metre or so off its line, sliding
        // down a slope past 6 deg and slower going up one, that reproduces it: 5 s of spread at the start goes over.)
        // So: off the start, spread over 1.6..10 s (down to a slow walk, 15%; nobody stands); each plank's pull towards
        // level grows with its crowd (0.5 + 0.08 a bot, bean-metres a degree, up to 4; it was 0.5 whatever the crowd); the
        // line's swing in full from 4 on the plank; getting on a tipped plank, aimed up to 10 m towards its high side
        // (the ones held back from its low half all went along the edge to within 3 m of its hinge on the low side); a
        // crossing out of reach near the edge: the nearest point along any stretch that's in reach (the high side, when
        // it's tipped; going there levels it), not just each stretch's one lane point. Simulated, same realism, 4 seeds:
        // 9-13 deg at most, every crossing in reach, nobody stopping, the last one over the third plank at ~23 s.
        private const float SawExitZone = 8f, SawEntryZone = 4f, SawStagger = 0f, SawKp = 0.5f, SawKd = 0.8f, SawCross = 0.75f;
        private sealed class SawOcc { public RcState S; public float Out, X, ToExit, ToEntry, Pref, Lo, Hi, T, W; public bool Act, Free; }
        private static readonly List<SawOcc> _sawPool = new List<SawOcc>();
        private static readonly Dictionary<SeeSaw.Plank, List<SawOcc>> _sawBy = new Dictionary<SeeSaw.Plank, List<SawOcc>>();
        private static float _rcSawPlanAt, _rcSawPlanLogAt, _sawStartEdgeZ = float.NaN;

        private static void RaceSawPlan(float now, float fz)
        {
            if (now < _rcSawPlanAt) return;
            _rcSawPlanAt = now + 0.1f;
            if (SeeSaw.Planks.Count == 0) return;
            int todo = 4;                                   // (a few planks' crossings a go: ~90 x 5 rays each)
            foreach (var pl in SeeSaw.Planks) if (!pl.ExitsDone && pl.T != null && todo-- > 0) RaceSawExits(pl, fz);
            if (float.IsNaN(_sawStartEdgeZ))
            {
                float best = float.MaxValue;
                foreach (var pl in SeeSaw.Planks) best = Math.Min(best, (pl.Cz - fz * pl.HalfWid) * fz);
                _sawStartEdgeZ = best * fz;
            }
            foreach (var l in _sawBy.Values) l.Clear();
            int used = 0;
            foreach (var b in _bots.Values)
            {
                if (!_rc.TryGetValue(b.NetId, out var s)) continue;
                s.SawPl = null;
                if (s.Finished) continue;
                Vector3 p;
                try { if (b.Agent == null || !Round.IsPlayingNetId(b.NetId)) continue; p = b.Agent.transform.position; } catch { continue; }
                if (!SeeSaw.OnPlank(p, out var pl, out float outM, out _)) continue;
                if (s.SawLanePl != pl) { s.SawLanePl = null; s.SawLaneX = float.NaN; s.SawRepick = false; }
                if (used == _sawPool.Count) _sawPool.Add(new SawOcc());
                var o = _sawPool[used++];
                o.S = s; o.Out = outM; o.X = p.x;
                o.ToExit = (pl.Cz + fz * pl.HalfWid - p.z) * fz; o.ToEntry = (p.z - (pl.Cz - fz * pl.HalfWid)) * fz;
                if (!_sawBy.TryGetValue(pl, out var list)) _sawBy[pl] = list = new List<SawOcc>();
                list.Add(o); s.SawPl = pl;
            }
            bool log = now >= _rcSawPlanLogAt;
            if (log) _rcSawPlanLogAt = now + 3f;
            foreach (var kv in _sawBy) if (kv.Value.Count > 0) RaceSawPlanPlank(kv.Key, kv.Value, log, now, fz);
        }

        // where on stretch i of a plank's far edge to cross: onto another plank, 3/4 of the way from this one's hinge line
        // to that one's (at its own offset); onto ground, its end nearest this plank's hinge line (1 m in and a bit)
        private static float RaceSawLanePoint(SeeSaw.Plank pl, int i, float spread)
        {
            var ex = pl.Exits[i];
            var to = i < pl.ExitTo.Count ? pl.ExitTo[i] : null;
            float a = ex.x + 1.5f, bb = ex.y - 1.5f;
            if (a > bb) a = bb = (ex.x + ex.y) * 0.5f;
            float xc;
            if (to != null) xc = pl.HingeX + SawCross * (ex.z - pl.HingeX) + spread * 0.8f;
            else
            {
                float mid = (a + bb) * 0.5f, inner = Mathf.Clamp(pl.HingeX, a, bb);
                xc = inner + Math.Sign(mid - inner) * (1f + Math.Abs(spread) * 0.3f);
            }
            return Mathf.Clamp(xc, a, bb);
        }

        // can it get across there the way both are tipped right now (its own edge vs what's past it: up to 1.9 m up, 5.5
        // down; not onto the low half of a plank tipped 15 deg+ or getting there)
        // (the tops of a plank and the planks past it, read once per plan for the reach checks below: those ran up to ~70
        // times a bot along a stretch, each reading transforms and the rigidbody, and bot brains went from ~5.5 to ~7.5 ms
        // a physics step, 22 Nov; now each check is arithmetic)
        private static Vector3 _sawOwnP0, _sawOwnN;
        private static readonly Vector3[] _sawToP0 = new Vector3[8], _sawToN = new Vector3[8];
        private static readonly float[] _sawToDown = new float[8], _sawToRate = new float[8];
        private static void RaceSawTops(SeeSaw.Plank pl)
        {
            _sawOwnP0 = pl.T.TransformPoint(new Vector3(pl.LocalPivot.x, pl.LocalTop, pl.LocalPivot.z)); _sawOwnN = pl.T.up;
            for (int i = 0; i < pl.Exits.Count && i < 8; i++)
            {
                var to = i < pl.ExitTo.Count ? pl.ExitTo[i] : null;
                if (to == null) continue;
                _sawToP0[i] = to.T.TransformPoint(new Vector3(to.LocalPivot.x, to.LocalTop, to.LocalPivot.z)); _sawToN[i] = to.T.up;
                _sawToDown[i] = SeeSaw.DownPlus(to); _sawToRate[i] = SeeSaw.DownPlusRate(to);
            }
        }
        private static float RaceSawPlaneY(Vector3 p0, Vector3 n, float x, float z) => n.y < 0.2f ? p0.y : p0.y - (n.x * (x - p0.x) + n.z * (z - p0.z)) / n.y;

        // can it get across there the way both are tipped right now (its own edge vs what's past it: up to 1.9 m up, 5.5
        // down; not onto the low half of a plank tipped 15 deg+ or getting there). (RaceSawTops first)
        private static bool RaceSawLaneOk(SeeSaw.Plank pl, int i, float xc, float fz)
        {
            if (i >= 8) return true;
            var to = i < pl.ExitTo.Count ? pl.ExitTo[i] : null;
            float yLand = to != null ? RaceSawPlaneY(_sawToP0[i], _sawToN[i], xc, to.Cz - fz * (to.HalfWid - 0.8f)) : (i < pl.ExitY.Count ? pl.ExitY[i] : pl.Top);
            float rise = yLand - RaceSawPlaneY(_sawOwnP0, _sawOwnN, xc, pl.Cz + fz * (pl.HalfWid - 0.5f));
            if (rise > 1.9f || rise < -5.5f) return false;
            if (to != null)
            {
                float lo2 = (xc - to.HingeX) * to.Rx, sg2 = lo2 >= 0f ? 1f : -1f;
                if (Math.Abs(lo2) >= 3f && sg2 * _sawToDown[i] + Math.Max(0f, sg2 * _sawToRate[i]) * 0.6f >= 25f) return false;
            }
            return true;
        }

        private static void RaceSawSetLane(SeeSaw.Plank pl, RcState s, int i, float xc)
        {
            var ex = pl.Exits[i];
            s.SawLanePl = pl; s.SawLaneIdx = i; s.SawLaneX = xc; s.SawLaneA = ex.x; s.SawLaneB = ex.y;
            s.SawLineO = (xc - pl.HingeX) * pl.Rx; s.SawLaneHeld = -1f;
        }

        private static void RaceSawPlanPlank(SeeSaw.Plank pl, List<SawOcc> occ, bool log, float now, float fz)
        {
            float hx = pl.HingeX, rx = pl.Rx, lim = pl.HalfLen - 3f, half = pl.HalfWid;
            int n = occ.Count, nExit = 0, nNew = 0, nRepick = 0;
            bool topsRead = false;
            foreach (var o in occ)
            {
                var s = o.S;
                if (pl.Exits.Count == 0) { s.SawLaneX = float.NaN; s.SawLineE = s.SawLineM = s.SawLineO = s.SawSpread; continue; }
                if (s.SawLanePl != pl || float.IsNaN(s.SawLaneX))
                {
                    // just on: its line. The crossing with the least walking across on the way (in to the middle and out)
                    float e = o.Out, w = Mathf.Clamp01((n - 1) / 3f), best = float.MaxValue; int bi = 0; float bx = 0f, bm = 0f;
                    for (int i = 0; i < pl.Exits.Count; i++)
                    {
                        float xc = RaceSawLanePoint(pl, i, s.SawSpread), oc = (xc - hx) * rx;
                        float m = Mathf.Clamp(-(e + oc) * 0.5f * w, -lim, lim);
                        float cost = Math.Abs(m - e) + Math.Abs(oc - m) + (float)_rng.NextDouble() * 0.5f;
                        if (cost < best) { best = cost; bi = i; bx = xc; bm = m; }
                    }
                    RaceSawSetLane(pl, s, bi, bx);
                    s.SawLineE = e; s.SawLineM = bm; s.SawRepick = false; s.SawLaneCheckAt = 0f; nNew++;
                }
                else if (o.ToExit < SawExitZone && (now >= s.SawLaneCheckAt || s.SawRepick))
                {
                    // nearing the far edge: still in reach that way? If not (or it couldn't get across there), the nearest
                    // one that is
                    s.SawLaneCheckAt = now + 0.3f;
                    if (!topsRead) { RaceSawTops(pl); topsRead = true; }
                    if (s.SawRepick || !RaceSawLaneOk(pl, s.SawLaneIdx, s.SawLaneX, fz))
                    {
                        // (anywhere along each stretch, 1 m apart, nearest first: tipped, the high side is the way across,
                        // and going there levels it too)
                        float best = float.MaxValue; int bi = -1; float bx = 0f;
                        for (int i = 0; i < pl.Exits.Count; i++)
                        {
                            var ex = pl.Exits[i];
                            float a = ex.x + 1.5f, bb = ex.y - 1.5f;
                            if (a > bb) a = bb = (ex.x + ex.y) * 0.5f;
                            float x0 = Mathf.Clamp(o.X, a, bb);
                            bool found = false;
                            for (float dd = 0f; dd <= bb - a + 0.01f && !found; dd += 1f)
                            {
                                if (Math.Abs(x0 - o.X) + dd >= best) break;
                                for (int sg = 0; sg < 2 && !found; sg++)
                                {
                                    if (dd == 0f && sg == 1) break;
                                    float xc = x0 + (sg == 0 ? dd : -dd);
                                    if (xc < a - 0.01f || xc > bb + 0.01f) continue;
                                    if (s.SawRepick && i == s.SawLaneIdx && Math.Abs(xc - s.SawLaneX) < 2f) continue;
                                    if (!RaceSawLaneOk(pl, i, xc, fz)) continue;
                                    float cost = Math.Abs(xc - o.X);
                                    if (cost < best) { best = cost; bi = i; bx = xc; }
                                    found = true;
                                }
                            }
                        }
                        if (bi >= 0 && (bi != s.SawLaneIdx || Math.Abs(bx - s.SawLaneX) > 0.5f)) { RaceSawSetLane(pl, s, bi, bx); nRepick++; }
                        s.SawRepick = false;
                    }
                }
            }
            // where each one's line has it now (along the plank from where it got on), the last 3 m before the edge right
            // on its crossing; the rest share what's left to level it (and a little against the way it's tipped), less and
            // less from 9 m before the edge (11th test, 22 Nov: shared out evenly, bots 3 m from the edge were sent up to 20
            // m off their crossing, then had to walk all that way along the edge, 'saw-wait', to get across)
            float tilt = SeeSaw.DownPlus(pl), rate = SeeSaw.DownPlusRate(pl);
            float bean = SeeSaw.BeanMass * Math.Abs(Physics.gravity.y);
            float mp = pl.PlayerTorqueNow / bean;                    // (real players on it, where they are)
            float kp = Math.Min(SawKp + 0.08f * n, 4f), kd = kp * (SawKd / SawKp);
            float mt = Mathf.Clamp(-(kp * tilt + kd * rate), -60f, 60f);
            float sum = mp, wsum = 0f;
            foreach (var o in occ)
            {
                var s = o.S;
                float u = Mathf.Clamp(o.ToEntry, 0f, 2f * half), line;
                if (float.IsNaN(s.SawLaneX)) line = s.SawSpread;
                else if (u < half) line = s.SawLineE + (s.SawLineM - s.SawLineE) * u / half;
                else line = s.SawLineM + (s.SawLineO - s.SawLineM) * (u - half) / half;
                o.Pref = o.T = line; o.Lo = -lim; o.Hi = lim;
                o.Free = o.ToExit > 3f || float.IsNaN(s.SawLaneX);
                o.W = float.IsNaN(s.SawLaneX) ? 1f : Mathf.Clamp((o.ToExit - 3f) / 6f, 0.05f, 1f);
                if (!o.Free) { o.T = s.SawLineO; nExit++; }
                sum += o.T;
                if (o.Free) wsum += o.W;
            }
            float share = 0f;
            for (int pass = 0; pass < 3 && wsum > 0f; pass++)
            {
                float d = mt - sum;
                if (Math.Abs(d) < 0.05f) break;
                if (pass == 0) share = d / wsum;
                float w2 = 0f;
                foreach (var o in occ)
                {
                    if (!o.Free) continue;
                    float t = o.T + d * o.W / wsum, tc = Mathf.Clamp(t, o.Lo, o.Hi);
                    if (tc != t) o.Free = false; else w2 += o.W;
                    sum += tc - o.T; o.T = tc;
                }
                wsum = w2;
            }
            foreach (var o in occ) o.S.SawTgt = o.T;
            if (log)
                SeeSaw.Log($"[race] plan '{pl.Name}' x {pl.Cx:0} z {pl.Cz:0}: {n} on it ({nNew} just on, {nExit} about to cross{(nRepick > 0 ? $", {nRepick} new crossing(s)" : "")}), tilted {tilt:+0.0;-0.0} deg going {rate:+0;-0} deg/s, " +
                           $"weight now {pl.BotTorqueNow / bean + mp:+0;-0} bean-m, each moved {share:+0.0;-0.0} m off its line, {sum - mt:+0;-0} bean-m off the plan");
        }

        // where a plank's far edge can be crossed, worked out once (level, before anyone's out there): the stretches of x
        // along it with something to land on past it (within 3 m, from 1.5 m lower to 2.3 m higher): another plank (where
        // its hinge line is) or solid ground (one stretch per bit of ground, gaps in between)
        private static void RaceSawExits(SeeSaw.Plank pl, float fz)
        {
            pl.ExitsDone = true; pl.Exits.Clear(); pl.ExitTo.Clear(); pl.ExitY.Clear();
            float ze = pl.Cz + fz * pl.HalfWid;
            int ownId = pl.Col != null ? pl.Col.GetInstanceID() : 0;
            int runKey = 0; float runA = 0f, runB = 0f, runY = float.MinValue; Collider runC = null;
            var sb = new System.Text.StringBuilder();
            for (float x = pl.Cx - pl.HalfLen + 0.75f; x <= pl.Cx + pl.HalfLen - 0.74f; x += 0.5f)
            {
                Collider c = null; float cy = 0f;
                for (float k = 0.6f; k <= 3.01f && c == null; k += 0.6f)
                    if (RaceFloorAt(new Vector3(x, 0f, ze + fz * k), pl.Top + 4f, 10f, out float y, out var c2) && c2.GetInstanceID() != ownId
                        && y >= pl.Top - 1.5f && y <= pl.Top + 2.3f) { c = c2; cy = y; }
                int key = 0;
                if (c != null)
                {
                    key = -1;                                                        // (solid ground: one stretch while it lasts)
                    int id = c.GetInstanceID();
                    foreach (var q in SeeSaw.Planks) if (q.Col != null && q.Col.GetInstanceID() == id) { key = id; break; }
                }
                if (key != 0 && key == runKey) { runB = x; runY = Math.Max(runY, cy); continue; }
                RaceSawExitAdd(pl, runKey, runC, runA, runB, runY, sb);
                runKey = key; runC = c; runA = runB = x; runY = cy;
            }
            RaceSawExitAdd(pl, runKey, runC, runA, runB, runY, sb);
            SeeSaw.Log($"[race] plank '{pl.Name}' x {pl.Cx:0} z {pl.Cz:0} (hinge line x {pl.HingeX:0.0}): across its far edge " + (pl.Exits.Count == 0 ? "nowhere" : sb.ToString()));
        }
        private static void RaceSawExitAdd(SeeSaw.Plank pl, int key, Collider c, float a, float b, float y, System.Text.StringBuilder sb)
        {
            if (key == 0 || b - a < 2f) return;
            float h = float.NaN; SeeSaw.Plank to = null;
            if (key != -1) foreach (var q in SeeSaw.Planks) if (q.Col != null && q.Col.GetInstanceID() == key) { h = q.HingeX; to = q; break; }
            pl.Exits.Add(new Vector3(a, b, h)); pl.ExitTo.Add(to); pl.ExitY.Add(y);
            string what = float.IsNaN(h) ? $"ground {y - pl.Top:+0.0;-0.0} m" : $"a plank (hinge x {h:0.0})";
            try { if (float.IsNaN(h) && c != null) what = $"ground ('{c.name}', {y - pl.Top:+0.0;-0.0} m)"; } catch { }
            sb.Append(sb.Length > 0 ? ", " : "").Append($"x {a:0.0}..{b:0.0} onto {what}");
        }

        private static void RaceSawSteer(Bot b, RcState s, Vector3 pr, bool grounded, ref Vector3 move, ref bool wantJump, float now)
        {
            if (!s.SawInit)
            {
                s.SawInit = true; s.SawSpread = ((float)_rng.NextDouble() - 0.5f) * 6f;
                s.SawArriveAt = Round.GoTime + 1.6f + (float)_rng.NextDouble() * SawStagger; s.SawHeldSince = -1f;
            }
            float fz = _rm != null && _rm.Axis.z < 0f ? -1f : 1f;      // (the course runs along z)
            RaceSawPlan(now, fz);
            if (!grounded) return;
            var fwd = new Vector3(0f, 0f, fz);
            Collider under = null;
            bool onPlank = SeeSaw.OnPlank(pr, out var pl, out float outM, out float downHere);
            // where across to be (world x): on a plank, where its plan puts it (its line); on solid ground nearing a plank,
            // that plank's hinge line at its own offset (up to 12 m either side), as far as the ground it's on goes
            float xWant = float.NaN, toExit = 99f;
            SeeSaw.Plank next = null;
            if (onPlank)
            {
                under = pl.Col;
                toExit = (pl.Cz + fz * pl.HalfWid - pr.z) * fz;
                float tgt = s.SawPl == pl && !float.IsNaN(s.SawTgt) ? s.SawTgt
                          : Mathf.Clamp(-0.3f * (SeeSaw.DownPlus(pl) + 0.6f * SeeSaw.DownPlusRate(pl)), -7f, 7f) + s.SawSpread;
                xWant = pr.x + (tgt - outM) * pl.Rx;
            }
            else
            {
                if (now >= s.SawUnderAt) { s.SawUnderAt = now + 0.15f; s.SawUnder = RaceFloorAt(pr, pr.y + 0.5f, 1.5f, out _, out var cu) ? cu : null; }
                under = s.SawUnder;
                next = SeeSaw.PlankAhead(pr, fz, 10f, null, out _);
                if (next != null && under != null)
                {
                    var bb = under.bounds;
                    float lo = bb.min.x + 1.5f, hi = bb.max.x - 1.5f;
                    // (tipped: shifted to its high side, up to 10 m, so the ones getting on level it instead of sliding
                    // down its low side; 8th test: the ones held back from its low half all went along the edge to
                    // within 3 m of its hinge on the low side, 2.4 m left on average, and it went over)
                    float high = -Math.Sign(SeeSaw.DownPlus(next)) * Math.Min(Math.Abs(SeeSaw.DownPlus(next)) * 0.6f, 10f) * next.Rx;
                    if (lo < hi) xWant = Mathf.Clamp(Mathf.Clamp(next.HingeX, Math.Min(lo + 3f, hi), Math.Max(hi - 3f, lo)) + s.SawSpread * 4f + high, lo, hi);
                }
            }
            float latMax = onPlank ? 1.2f : 0.75f;
            Vector3 bal = Vector3.zero;
            float xErr = 0f;
            if (!float.IsNaN(xWant))
            {
                xErr = xWant - pr.x;
                float be = Math.Abs(xErr) <= 0.3f ? 0f : xErr - Math.Sign(xErr) * 0.3f;      // (within 0.3 m: no weaving)
                bal = new Vector3(Mathf.Clamp(be / 2f, -latMax, latMax), 0f, 0f);
            }

            // on the low half of a steep plank: back up it; pinned over (28 deg+) for 4 s: off its low end instead
            bool low = onPlank && downHere > 22f && Math.Abs(outM) > 3f;
            if (low && downHere > 28f) { if (s.SawLowSince < 0f) s.SawLowSince = now; }
            else if (!low) s.SawLowSince = -1f;
            if (low && s.SawLowSince >= 0f && now - s.SawLowSince > 4f)
            {
                move = new Vector3(Math.Sign(outM) * pl.Rx, 0f, 0f); wantJump = false; s.Doing = "drop off";
                if (!s.SawDropLogged && _rcSawDropLogs++ < 12)
                {
                    s.SawDropLogged = true;
                    SeeSaw.Log($"[race] bot {b.NetId} {outM:+0.0;-0.0} m out on '{pl.Name}', {downHere:0} deg down for {now - s.SawLowSince:0} s: drops off its low end (back to the checkpoint)");
                }
                return;
            }

            // on solid ground with no plank within 10 m ahead: the way's own (11th test, 22 Nov: some bots got stuck
            // here: on the last checkpoint the middle island runs out 2 m past where it meets the right one; the way went
            // right, onto that one, but the island's edge was "ahead, nothing to land on past it", and the only places along
            // it to cross had to have an edge too, so they waited there for good)
            if (!onPlank && next == null) { s.SawMode = SawNone; s.SawEdge = 0f; s.SawHeldSince = -1f; return; }

            if (now >= s.SawCheckAt)
            {
                s.SawCheckAt = now + 0.15f;
                int was = s.SawMode;
                s.SawMode = SawNone;
                float edge = RaceSawAhead(pr.x, pr, fz, under, out float landY, out float gap, out float landZ);
                float rise = float.IsNaN(landY) ? float.NaN : landY - pr.y;
                s.SawEdge = edge; s.SawRise = rise; s.SawGap = gap;
                // (up to 2 m up: the first checkpoint test; the islands turned out to be 0.4 m below the planks' tops)
                bool reach = edge > 0f && !float.IsNaN(rise) && rise <= 2.0f && rise >= -6f;
                bool board = reach && RaceSawGoodBoard(new Vector3(pr.x, landY, landZ));
                // from solid ground, held back from the low half of a plank for 1.5 s: goes anyway, unless it's tipped
                // right over (5th test: the ones back at the start after dropping off got back on the first plank's low
                // half while it was still at 35-40 deg and pinned it again)
                if (!onPlank && reach && !board && edge <= 4f)
                {
                    if (s.SawHeldSince < 0f) s.SawHeldSince = now;
                    else if (now - s.SawHeldSince > 1.5f && RaceSawBoardDown(new Vector3(pr.x, landY, landZ)) < 30f) board = true;
                }
                else s.SawHeldSince = -1f;
                bool ok = reach && board;
                if (edge > 0f && !ok && edge <= 4f)
                {
                    float best = float.NaN;
                    if (onPlank)
                    {
                        // on a plank and it can't get across here: on its way to its crossing, or (there) half a second, then
                        // the nearest other crossing it can get across from (RaceSawPlanPlank)
                        s.SawMode = SawWait;
                        if (Math.Abs(xErr) < 1.5f)
                        {
                            if (s.SawLaneHeld < 0f) s.SawLaneHeld = now;
                            else if (now - s.SawLaneHeld > 0.5f) { s.SawRepick = true; s.SawLaneHeld = -1f; }
                        }
                    }
                    else if (now >= s.SawSideAt || was != SawSide)
                    {
                        // on solid ground: along the edge to the nearest place it can get across, only as far as the ground
                        // it's on goes (not across the void to the next island). (Up to 12 m, every 0.45 s: up to ~400 rays
                        // a go, and with bots waiting at the start that was most of a frame)
                        s.SawSideAt = now + 0.45f;
                        for (int sg = -1; sg <= 1; sg += 2)
                        {
                            float yPrev = pr.y;
                            for (float o = 1.5f; o <= 12.01f; o += 1.5f)
                            {
                                if (!float.IsNaN(best) && o >= Math.Abs(best - pr.x)) break;
                                float x = pr.x + sg * o;
                                if (!RaceFloorAt(new Vector3(x, 0f, pr.z), pr.y + 3f, 6f, out float yHere, out _) || Math.Abs(yHere - yPrev) > 1f) break;
                                yPrev = yHere;
                                float e2 = RaceSawAhead(x, new Vector3(x, yHere, pr.z), fz, under, out float l2, out _, out float lz2);
                                if (e2 <= 0f || float.IsNaN(l2)) continue;
                                float r2 = l2 - yHere;
                                if (r2 <= 1.9f && r2 >= -5f && RaceSawGoodBoard(new Vector3(x, l2, lz2))) { best = x; break; }
                            }
                        }
                        s.SawMode = float.IsNaN(best) ? SawWait : SawSide; s.SawSideX = best;
                    }
                    else { s.SawMode = SawSide; best = s.SawSideX; }
                    if (reach && !board && _rcSawBoardLogs++ < 15)
                        SeeSaw.Log($"[race] bot {b.NetId} at ({pr.x:0.0},{pr.y:0.0},{pr.z:0.0}): could get across, but onto the low half of a tipped plank: " +
                                   (s.SawMode == SawSide ? $"along the edge to x {best:0.0}" : onPlank ? "waits on its crossing" : "holds back until it levels"));
                    else if (!reach && _rcSawLogs++ < 25)
                        SeeSaw.Log($"[race] bot {b.NetId} at ({pr.x:0.0},{pr.y:0.0},{pr.z:0.0}){(onPlank ? $" on '{pl.Name}' {outM:+0.0;-0.0} m out" : "")}: edge {edge:0.0} m ahead, " +
                                   (float.IsNaN(rise) ? "nothing to land on past it" : $"landing {rise:+0.0;-0.0} m") +
                                   (s.SawMode == SawSide ? $": along the edge to x {best:0.0}" : onPlank ? (Math.Abs(xErr) > 1.5f ? $": on its way to its crossing ({xErr:+0.0;-0.0} m)" : ": waits on its crossing") : ": nowhere to cross from here, waits"));
                }
                else if (ok) s.SawLaneHeld = -1f;
            }
            bool crossing = s.SawMode == SawNone && s.SawEdge > 0f && s.SawEdge <= 3f && !float.IsNaN(s.SawRise);
            if (s.SawMode == SawWait || low)
            {
                Vector3 m2 = bal;
                if (s.SawEdge > 0f && s.SawEdge < 2.5f) m2 -= fwd * 0.5f;
                move = m2.sqrMagnitude > 1f ? m2.normalized : m2; wantJump = false;
                s.Doing = low ? "climb back" : "saw-wait";
                return;
            }
            if (s.SawMode == SawSide)
            {
                float dx = s.SawSideX - pr.x;
                Vector3 m2 = new Vector3(Math.Sign(dx), 0f, 0f) * Mathf.Clamp01(Math.Abs(dx) / 1.5f + 0.3f);
                if (s.SawEdge < 1.5f) m2 -= fwd * 0.4f;           // (not right at the edge)
                move = m2; wantJump = false; s.Doing = "saw-side";
                return;
            }
            // along the course, on its line across. Nearly at the far edge and still well off its crossing: less forward,
            // and right at the edge none, so it gets there before the edge does
            if (!float.IsNaN(xWant) && move.sqrMagnitude > 0.0001f)
            {
                Vector3 mv = move; mv.y = 0f;
                float along = Math.Max(Vector3.Dot(mv, fwd), 0.8f);
                float ae = Math.Abs(xErr);
                if (onPlank && toExit < 4f && ae > 2f) along = toExit < 2.5f ? 0f : Mathf.Lerp(0.8f, 0.3f, (ae - 2f) / 6f);
                Vector3 latOld = mv - fwd * Vector3.Dot(mv, fwd);
                Vector3 lat = Vector3.Lerp(latOld, bal, onPlank ? 1f : 0.8f);
                if (lat.magnitude > latMax) lat = lat.normalized * latMax;
                Vector3 m3 = fwd * along + lat;
                move = m3.sqrMagnitude > 0.0001f ? m3.normalized : Vector3.zero;
                if (ae > 0.6f) s.Doing = !onPlank ? "to the plank" : toExit < SawExitZone ? "to its crossing" : "on its line";
            }
            // (off the start nobody holds back any more, 22 Nov: bots that wait look unrealistic. The 9th
            // test spread them over 10 s, the 10th over 6 at down to a quarter speed; now it's the first set's
            // stiffness, 7x, and their own lines that have to take them all at once)
            // across a gap or up a step, right at the edge: jump (a step up on the same plank, its own slope, isn't one)
            if (crossing && s.SawEdge <= 1.5f && now >= s.JumpCd && move.sqrMagnitude > 0.01f && Vector3.Dot(move, fwd) > 0.3f
                && (s.SawRise > 0.4f || s.SawGap >= 0.5f))
            {
                wantJump = true; s.JumpCd = now + 0.7f; s.Doing = "saw-jump";
                if (_rcSawJumpLogs++ < 15)
                    SeeSaw.Log($"[race] bot {b.NetId} jumps across at ({pr.x:0.0},{pr.y:0.0},{pr.z:0.0}): edge {s.SawEdge:0.0} m, gap {s.SawGap:0.0} m, landing {s.SawRise:+0.0;-0.0} m");
            }
        }

        // Where to run for the next few metres: along the way to the finish, at the bot's own spot across the track.
        private static void RacePlan(Bot b, RcState s, RaceMap m, int node, Vector3 p, float now)
        {
            var f = RF(m);
            s.HasAim = true; s.ClimbFrom = s.ClimbTo = -1; s.ClimbHop = false;
            int a = node, L = node; float len = 0f; Vector3 prev = RPos(m, node);
            // (looking 7 m ahead for a step or a hole, so a jump is lined up in time; the spot to run at is 4.5 m ahead)
            bool past = false;
            for (int k = 0; k < 40 && len < 7f; k++)
            {
                int nx = f.Next[a];
                if (nx < 0) break;
                if (f.Kind[a] == 2 || f.Kind[a] == 3 || f.Kind[a] == 4) { s.ClimbFrom = a; s.ClimbTo = nx; s.ClimbGap = f.Kind[a] == 3; s.ClimbHop = f.Kind[a] == 4; break; }
                Vector3 q = RPos(m, nx);
                if (f.Kind[a] == 1 && m.H[a] - m.H[nx] > 1.2f) { if (!past) L = nx; break; }     // a drop: aim over the edge
                len += HorizDist(prev, q); prev = q; a = nx;
                if (!past) L = a;
                if (len >= 4.5f) past = true;
            }
            if (s.ClimbFrom >= 0)
            {
                // run square at the step, and land a bit past its edge
                Vector3 a0 = RPos(m, s.ClimbFrom), a1 = RPos(m, s.ClimbTo), cd = a1 - a0; cd.y = 0f; cd.Normalize();
                s.Aim = a1 + cd * 0.8f;
                // A hole straight into a pusher's lane (Slime Climb's middle tier): jump it at the edge the block gets to
                // last, ~0.75 m in from it, square across from the same edge (where the way's line crosses, mid-lane, the
                // block is there most of the time). Off to the side of that line: get in line first, then go.
                // (The lane is judged 1.5 m past the landing spot, where the bot is in it: the landing spot itself is the
                // lane's edge or just short of it. Slime Climb's first middle-tier hole lands 0.1 m outside the block's sweep,
                // so this never kicked in there, and the next hole's "0%" spots were its lip, out of the block's reach.)
                Vector3 a1in = a1 + cd * 1.5f;
                if (s.ClimbGap && _rcPush.Count > 0 && RacePushSmart(s) && RaceInSweep(a1in.x, a1in.y, a1in.z, 0f) != null)
                {
                    Vector3 rr = Vector3.Cross(Vector3.up, cd);
                    float bestC = RacePushCover(a1in.x, a1in.y, a1in.z), bestO = 0f;
                    // (up to 10 m across: the way's line can be at the lane's busy end, the quiet one 8-10 m off)
                    for (float o = -10f; o <= 10.01f; o += 0.5f)
                    {
                        if (Math.Abs(o) < 0.25f) continue;
                        Vector3 q0 = a0 + rr * o, q1 = a1 + rr * o, q1o = a1 + rr * (o + Math.Sign(o) * 0.75f), q0o = a0 + rr * (o + Math.Sign(o) * 0.75f), qin = a1in + rr * o;
                        if (RaceNodeLevel(m, q0, m.H[s.ClimbFrom], 0.4f, 0.7f) < 0 || RaceNodeLevel(m, q1, m.H[s.ClimbTo], 0.4f, 0.7f) < 0) continue;
                        if (RaceNodeLevel(m, q1o, m.H[s.ClimbTo], 0.4f, 0.7f) < 0 || RaceNodeLevel(m, q0o, m.H[s.ClimbFrom], 0.4f, 0.7f) < 0) continue;
                        if (!RaceLineOk(m, p, q0)) continue;
                        float c = RacePushCover(qin.x, qin.y, qin.z);
                        if (c < bestC - 0.02f || (Math.Abs(c - bestC) <= 0.02f && Math.Abs(o) < Math.Abs(bestO) && bestO != 0f)) { bestC = c; bestO = o; }
                    }
                    if (bestO != 0f && RacePushCover(a1in.x, a1in.y, a1in.z) - bestC > 0.1f)
                    {
                        Vector3 take = a0 + rr * bestO;
                        float off = Math.Abs(Vector3.Dot(p - take, rr));
                        s.Aim = off > 1f ? take - cd * 2f : a1 + rr * bestO + cd * 0.8f;
                        if (_rcEdgeLogs++ < 10)
                            MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {b.NetId} jumps the hole into '{RaceInSweep(a1in.x, a1in.y, a1in.z, 0f).Name}' at its far edge: {bestO:+0.0;-0.0} m across from the way's line, the block there {bestC * 100f:0}% of the time (on the line {RacePushCover(a1in.x, a1in.y, a1in.z) * 100f:0}%){(off > 1f ? ", lining up first" : "")}");
                    }
                }
                return;
            }
            Vector3 Lp = RPos(m, L), dir = Lp - p; dir.y = 0f;
            s.Slope = Math.Abs(m.H[L] - m.H[node]) / Math.Max(1f, HorizDist(RPos(m, node), Lp));
            if (dir.sqrMagnitude < 0.04f)
            {
                int nx = f.Next[L];
                if (nx >= 0) { dir = RPos(m, nx) - Lp; dir.y = 0f; }
                if (dir.sqrMagnitude < 0.0001f) { s.Aim = Lp; return; }
            }
            dir.Normalize();
            Vector3 right = Vector3.Cross(Vector3.up, dir);
            if (m.Narrow[L])
            {
                // on a log / thin walkway: run down its middle, whatever lane the bot had
                float lo = float.MaxValue, hi = float.MinValue;
                for (float o = -2f; o <= 2.01f; o += 0.25f)
                    if (RaceNodeLevelXZ(m, Lp.x + right.x * o, Lp.z + right.z * o, m.H[L], 0.4f, 0.5f) >= 0) { lo = Math.Min(lo, o); hi = Math.Max(hi, o); }
                float mid = lo <= hi ? (lo + hi) * 0.5f : 0f;
                s.Aim = Lp + right * mid;
                return;
            }
            // keep running parallel to the way (the bot's own line), drifting to its preferred side of it
            float keep = Mathf.Clamp(Vector3.Dot(p - Lp, right), -6f, 6f);
            float want = keep * 0.85f + s.Lane * 0.15f;
            // At the start (Slime Climb's first ~60 m): every bot holds its own line across the way, from where it
            // started, instead of all filing onto the one shortest line; a wide start area fills up like it does with
            // players, and they squeeze together only where it narrows
            bool spread = false; float tol = 0f;
            // Fall Mountain (24 Nov: at the beginning they all converged into a single line, and up the slope they
            // followed each other perfectly. They should just go forward, to whichever side is closer): straight up the
            // starting lanes from where it started, the side (left/right) nearer that, and on the way up its own line,
            // up to 5 m either side of its way's, drifting now and then, and keeping 2.5 m off the others
            bool fmSpread = RaceFmRound && m.LaneBias && m.Lat != null && m.Along != null && node >= 0 && !float.IsInfinity(f.Dist[node]);
            if (fmSpread)
            {
                if (!s.SpreadSet)
                {
                    s.SpreadSet = true; s.SpreadFrom = f.Dist[node]; s.SpreadLane = m.Lat[node];
                    s.FmOff = ((float)_rng.NextDouble() * 2f - 1f) * 4.5f; s.FmOffAt = now + 3f + (float)_rng.NextDouble() * 5f;
                    int fv = s.SpreadLane < 0f ? 3 + _rng.Next(2) : _rng.Next(3);
                    if (fv != s.Variant) { s.Variant = fv; s.NextPlan = 0f; }
                    if (_rcFmSideLogs++ < 12) MelonLogger.Msg($"[race] bot {b.NetId} starts {s.SpreadLane:+0.0;-0.0} m across: straight up, into the middle corridor, then the {(FmLeft(fv) ? "left" : "right")} side (its line {FmPref(fv):+0;-0} m, {s.FmOff:+0.0;-0.0} m off it)");
                }
                float fal = m.Along[node];
                if (fal < FmStartLanes)
                {
                    // (forward first, but in the end all of them into the middle corridor: straight up for the
                    // first ~6 m, then over into the middle corridor by ~17 m (it drops into it at ~20), each to its own spot
                    // across it, up to 1.4 m either side of its middle)
                    float fmid = Mathf.Clamp(s.SpreadLane, -2f, 2f) * 0.7f, fk = Mathf.Clamp01((fal - 6f) / 11f);
                    spread = true; tol = 1.5f; want = Mathf.Clamp(Mathf.Lerp(s.SpreadLane, fmid, fk) - m.Lat[L], -6f, 6f);
                }
                else if (fal < FmSideEnd)
                {
                    if (now >= s.FmOffAt) { s.FmOffAt = now + 3f + (float)_rng.NextDouble() * 6f; s.FmOff = Mathf.Clamp(s.FmOff + ((float)_rng.NextDouble() - 0.5f) * 4f, -5f, 5f); }
                    float ffade = fal > FmSideEnd - 30f ? (FmSideEnd - fal) / 30f : 1f;
                    spread = true; tol = 1.2f; want = s.FmOff * ffade;
                }
            }
            else if ((m.Tubes || _rcCrownGo != null || _rcSegOn) && node >= 0 && !float.IsInfinity(f.Dist[node]))
            {
                // (Fall Mountain: all of them up the middle starting lane, spread across it only, ~2.5 m each side)
                // (The Whirlygig: spread over the whole width of the start and down the slope, ~40 m, till it narrows: they
                // split into two files down the slope)
                float sw = m.Tubes ? 6f : 2.5f, sLen = m.Tubes ? 60f : _rcSegOn ? 60f : FmStartLanes;
                if (_rcSegOn)
                {
                    // (The Whirlygig: a place across the course itself, not across the way's line (which runs down one side),
                    // where it started squeezed into the 20 m the slope narrows to, a bit of jitter on top: clamped to the
                    // way's +-10 m they all ended up in two files along its two walls)
                    var (sa0, sb0) = StartPositions.Bounds(); Vector3 sc0 = (sa0 + sb0) * 0.5f;
                    float half = Math.Max(1f, (sb0 - sa0).magnitude * 0.5f);
                    if (!s.SpreadSet)
                    {
                        s.SpreadSet = true; s.SpreadFrom = f.Dist[node];
                        s.SpreadLane = Mathf.Clamp(Vector3.Dot(p - sc0, m.Right) / half * 7f, -7f, 7f) + ((float)_rng.NextDouble() - 0.5f) * 3f;
                    }
                    if (s.SpreadFrom - f.Dist[node] < sLen)
                    { spread = true; tol = 1.2f; want = Mathf.Clamp(s.SpreadLane - Vector3.Dot(Lp - sc0, m.Right), -6f, 6f); }
                }
                else
                {
                    if (!s.SpreadSet) { s.SpreadSet = true; s.SpreadLane = Mathf.Clamp(keep, -sw, sw) + ((float)_rng.NextDouble() - 0.5f) * 1.5f; s.SpreadFrom = f.Dist[node]; }
                    if (s.SpreadFrom - f.Dist[node] < sLen) { spread = true; want = s.SpreadLane; tol = 1.2f; }
                }
            }
            // Fruit Chute, on the belt: each bot keeps its own line in its lane (FcOff) and keeps clear of the others, instead
            // of the whole lane filing up one line in a clump
            bool fcSpread = RaceFruitRound && node >= 0 && m.BeltVx != null && (m.BeltVx[node] != 0f || m.BeltVz[node] != 0f);
            if (fcSpread)
            {
                spread = true; tol = 1.5f; want = s.FcOff;
                // (measured from its lane's middle across the chute, not from the way's line: that wanders within the lane)
                int fj = (int)MathF.Floor((Lp.z - m.Z0) / m.Cell);
                if (m.RowMinX != null && fj >= 0 && fj < m.D && m.RowMaxX[fj] > m.RowMinX[fj])
                {
                    float flo = m.RowMinX[fj], fhi = m.RowMaxX[fj], fmid = (flo + fhi) * 0.5f, flane = Math.Min(9f, (fhi - flo) * 0.5f - 6f);
                    float fpref = flane < 2f ? fmid : s.FcLane == 1 ? fmid - flane : s.FcLane == 2 ? fmid + flane : fmid;
                    float ftx = Mathf.Clamp(fpref + s.FcOff, flo + 3f, fhi - 3f);
                    want = Mathf.Clamp((ftx - Lp.x) * right.x, -6f, 6f);
                    // (a side bot follows its way from one bumper's lee to the next: only a little of its own line)
                    if (s.FcLane != 0 && m.FcShelters != null && m.FcShelters.Count > 0) { want = s.FcOff * 0.25f; tol = 0.6f; }
                }
            }
            // where a pendulum swings across the way, a pro goes for the ends of its swing (it's slow there, and gone
            // half the time), and lets go of its own line for that
            float keepW = 1f;
            if (s.HazWeight > 0f && RaceExposure(Lp.x, Lp.y, Lp.z, dir.x, dir.z) > 0f) keepW = 0.25f;
            float dL = f.Dist[L], bestScore = float.MaxValue; Vector3 best = Lp;
            bool pushSide = _rcPush.Count > 0 && RacePushSmart(s) && RaceInSweep(Lp.x, Lp.y, Lp.z, 1f) != null;
            for (float o = -6f; o <= 6.01f; o += 0.75f)
            {
                Vector3 q = Lp + right * o;
                int c = RaceNodeLevel(m, q, m.H[L], 0.4f, 0.7f);
                if (c < 0 || float.IsInfinity(f.Dist[c])) continue;
                float extra = f.Dist[c] - dL;
                if (extra > 0.6f + tol + (spread ? 0.3f : 0.12f) * Math.Abs(o)) continue;
                Vector3 cq = RPos(m, c);
                if (!RaceLineOk(m, p, cq)) continue;
                int crowd = 0;
float cqx = cq.x, cqz = cq.z;
                float crowdR2 = fcSpread || fmSpread ? 6.25f : 2.25f;     // (Fruit Chute, Fall Mountain: 2.5 m apart, not 1.5)
                for (int k = 0; k < _crowdPos.Count; k++) { if (_crowdId[k] == b.NetId) continue; var cp = _crowdPos[k]; float ddx = cp.x - cqx, ddz = cp.z - cqz; if (ddx * ddx + ddz * ddz < crowdR2) crowd++; }
                float score = Math.Abs(o - want) * keepW + (spread ? 0.15f : 0.4f) * extra + crowd * (fcSpread || fmSpread ? 1.2f : 0.6f) + m.Pen[c] * 0.3f;
                if (s.HazWeight > 0f) score += s.HazWeight * RaceExposure(cq.x, cq.y, cq.z, dir.x, dir.z);
                // through a pusher's lane: along its far end, ~0.75 m in from the edge
                if (pushSide)
                {
                    float cov = RacePushCover(cq.x, cq.y, cq.z);
                    if (cov > 0f)
                    {
                        score += 12f * cov;
                        if (RaceNodeLevel(m, cq + right * 0.75f, m.H[c], 0.4f, 0.7f) < 0 || RaceNodeLevel(m, cq - right * 0.75f, m.H[c], 0.4f, 0.7f) < 0) score += 1.5f;
                    }
                }
                if (score < bestScore) { bestScore = score; best = cq; }
            }
            s.Aim = best;
            // something moving right in the way (a sliding wall): find its gap
            if (RaceGateAhead(m, p) == null) RaceFindGap(s, m, p, dir, now);
        }

        private static int RaceNearestWay(RaceMap m, Vector3 p)
        {
            int i = Mathf.FloorToInt((p.x - m.X0) / m.Cell), j = Mathf.FloorToInt((p.z - m.Z0) / m.Cell);
            for (int r = 1; r <= 10; r++)
            {
                int best = -1; float bd = float.MaxValue;
                for (int dj = -r; dj <= r; dj++)
                    for (int di = -r; di <= r; di++)
                    {
                        if (Math.Max(Math.Abs(di), Math.Abs(dj)) != r) continue;
                        int ci = i + di, cj = j + dj;
                        if (ci < 0 || cj < 0 || ci >= m.W || cj >= m.D) continue;
                        int c = cj * m.W + ci;
                        for (int k = 0; k < m.Count[c]; k++)
                        {
                            int a = m.First[c] + k;
                            if (float.IsInfinity(RF(m).Dist[a]) || m.H[a] > p.y + 1.4f) continue;
                            float sc = Math.Abs(m.H[a] - p.y) + RF(m).Dist[a] * 0.01f;
                            if (sc < bd) { bd = sc; best = a; }
                        }
                    }
                if (best >= 0) return best;
            }
            return -1;
        }

        // ---------------------------------------------------------------- what the log says

        private static void RaceOnHit(Bot b, RcState s, Vector3 p, Vector3 dv, float now)
        {
            s.HitAt = now; s.Hits++; _rcHitsTotal++;
            if (_rcHitLogs >= 80) return;
            string what = "nothing moving near (a bean or a bumper?)"; float bestD = 6f;
            foreach (var h in _rcHaz)
            {
                if (h.C == null || !h.Moved) continue;
                float dx = Math.Max(0f, Math.Max(h.B.min.x - p.x, p.x - h.B.max.x)), dz = Math.Max(0f, Math.Max(h.B.min.z - p.z, p.z - h.B.max.z));
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                if (d < bestD) { bestD = d; what = $"'{h.Name}' {d:0.0} m away"; }
            }
            if (bestD >= 6f && _rm != null && _rm.Bumpers.Count > 0)
                foreach (var bb in _rm.Bumpers) { Vector3 cp = bb.ClosestPoint(p); if ((cp - p).magnitude < 1.5f) { what = "a bumper"; break; } }
            _rcHitLogs++;
            MelonLogger.Msg($"[race] bot {b.NetId} got hit at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): speed jumped {dv.magnitude:0.0} m/s, by {what}; " +
                            $"it was '{s.Doing}' heading for ({s.Aim.x:0.0},{s.Aim.y:0.0},{s.Aim.z:0.0}), {(s.Attentive ? "paying attention" : "NOT paying attention")}, looks {s.Horizon:0.0} s ahead; " +
                            $"{SkillName[s.Skill]}, pushers: {(s.PushFor == null ? "none yet" : !s.PushTimes ? "doesn't time them" : now < s.PushGoUntil ? $"going ({now - s.PushGoAt:0.0} s ago, err {s.PushErr:+0.00;-0.00} s)" : s.PushHoldSince >= 0f ? "waiting" : "times them")}");
        }

        private static void RaceStuckDiag(Bot b, RcState s, RaceMap m, Vector3 p, int node, float dist, Vector3 move)
        {
            if (_rcStuckLogs >= 20) return;
            _rcStuckLogs++;
            string ahead = "nothing";
            Vector3 d = move; d.y = 0f;
            if (d.sqrMagnitude > 0.01f && Physics.Raycast(p + Vector3.up * 0.8f, d.normalized, out var hit, 3f, RaceMask(), QueryTriggerInteraction.Ignore))
                ahead = $"'{hit.collider.name}' {hit.distance:0.0} m (kind {RaceClass(hit.collider)})";
            string next = "-";
            var F = RF(m);
            if (node >= 0 && F.Next[node] >= 0) { var q = RPos(m, F.Next[node]); next = $"({q.x:0.0},{q.y:0.0},{q.z:0.0}) kind {F.Kind[node]}"; }
            MelonLogger.Msg($"[race] bot {b.NetId} stuck at ({p.x:0.0},{p.y:0.0},{p.z:0.0}) ({s.Unsticks} tries): {dist:0.0} m to go, doing '{s.Doing}', " +
                            $"aim ({s.Aim.x:0.0},{s.Aim.y:0.0},{s.Aim.z:0.0}), next spot {next}, in front: {ahead}");
        }

        private static readonly Dictionary<string, int> _rcDoing = new Dictionary<string, int>();
        private static void RaceRouteLogEarly(float now)
        {
            if (_rm != null && _rm.Ready && !_rm.RouteLogged) RaceLog(now);
        }

        private static void RaceLog(float now)
        {
            var lm = _rm;
            if (lm != null && lm.HopsReady && lm.RouteLogged && !lm.HopsLogged)
            {
                lm.HopsLogged = true;
                try
                {
                    var (smin0, smax0) = StartPositions.Bounds();
                    int sn0 = RaceNodeAt(lm, (smin0 + smax0) * 0.5f + Vector3.up * 0.5f);
                    if (sn0 >= 0 && lm.Var[2][0] != null)
                        RaceRouteLog(lm, sn0, lm.Var[2][0], $"the hopping pros' way, cost {lm.Var[2][0].Dist[sn0]:0} vs {lm.Field.Dist[sn0]:0}");
                }
                catch (Exception e) { MelonLogger.Warning("[race] hoppers' way log: " + e.Message); }
            }
            if (now < _rcLogAt && !(lm != null && lm.Ready && !lm.RouteLogged)) return;
            bool first = _rcLogAt == 0f;
            _rcLogAt = now + 10f;
            var m = _rm;
            if (m != null && m.Ready && !m.RouteLogged)
            {
                m.RouteLogged = true;
                int reach = 0; float far = 0f;
                foreach (float d in m.Field.Dist) if (!float.IsInfinity(d)) { reach++; far = Math.Max(far, d); }
                float startD = float.NaN;
                var (smin, smax) = StartPositions.Bounds();
                int sn = RaceNodeAt(m, (smin + smax) * 0.5f + Vector3.up * 0.5f);
                if (sn >= 0) startD = m.Field.Dist[sn];
                MelonLogger.Msg($"[race] way to the finish worked out: {reach} of {m.H.Length} spots have a way ({100f * reach / Math.Max(1, m.H.Length):0}%), " +
                                $"from the start it's {startD:0} (cost, ~metres), furthest {far:0}");
                if (RaceFruitRound)
                    try
                    {
                        // across the chute at a few places: the way's cost to the finish (and the spot's own penalty) every 3 m
                        foreach (float zz in new[] { -34f, -28f, -20f, -10f, 5f, 25f, 45f })
                        {
                            var sbAcross = new System.Text.StringBuilder();
                            for (float xx = -21f; xx <= 21.01f; xx += 3f)
                            {
                                int i = (int)MathF.Floor((xx - m.X0) / m.Cell), j = (int)MathF.Floor((zz - m.Z0) / m.Cell);
                                int bestA = -1;
                                if (i >= 0 && j >= 0 && i < m.W && j < m.D)
                                {
                                    int c = j * m.W + i;
                                    for (int k = 0; k < m.Count[c]; k++) { int a = m.First[c] + k; if (bestA < 0 || m.Field.Dist[a] < m.Field.Dist[bestA]) bestA = a; }
                                }
                                sbAcross.Append(bestA < 0 ? "   -   " : float.IsInfinity(m.Field.Dist[bestA]) ? "  inf  " : $" {m.Field.Dist[bestA],4:0}{(m.OnConv[bestA] ? "c" : " ")}{m.Pen[bestA],1:0}");
                            }
                            MelonLogger.Msg($"[race] across z {zz,4:0} (x -21..21 every 3 m, cost / c = belt / penalty):{sbAcross}");
                        }
                    }
                    catch (Exception e) { MelonLogger.Warning("[race] chute costs: " + e.Message); }
                // along the course, every 10 m: how many spots, how many with a way on, and how high those are
                Vector3 s0 = (smin + smax) * 0.5f, fc = Vector3.zero; foreach (var z in m.Finish) fc += z.center; fc /= Math.Max(1, m.Finish.Count);
                Vector3 ax = fc - s0; ax.y = 0f; float axLen = ax.magnitude; ax /= Math.Max(0.01f, axLen);
                int nb = Mathf.CeilToInt(axLen / 10f) + 3;
                var tot = new int[nb]; var ok = new int[nb]; var lo = new float[nb]; var hi = new float[nb];
                for (int k = 0; k < nb; k++) { lo[k] = float.MaxValue; hi[k] = float.MinValue; }
                for (int a = 0; a < m.H.Length; a++)
                {
                    int k = Mathf.FloorToInt(Vector3.Dot(RPos(m, a) - s0, ax) / 10f) + 1;
                    if (k < 0 || k >= nb) continue;
                    tot[k]++;
                    if (!float.IsInfinity(m.Field.Dist[a])) { ok[k]++; lo[k] = Math.Min(lo[k], m.H[a]); hi[k] = Math.Max(hi[k], m.H[a]); }
                }
                var sb2 = new System.Text.StringBuilder("[race] along the course (metres from the start: spots, with a way on, their heights):");
                for (int k = 0; k < nb; k++) if (tot[k] > 0) sb2.Append($"\n    {(k - 1) * 10,4}: {tot[k],5} spots, {ok[k],5} with a way" + (ok[k] > 0 ? $" (y {lo[k]:0.0}..{hi[k]:0.0})" : ""));
                MelonLogger.Msg(sb2.ToString());
                if (float.IsInfinity(startD)) { RaceBreakDiag(m, s0, ax, axLen); try { RaceFrontDiag(m, s0, ax, axLen); } catch (Exception e) { MelonLogger.Warning("[race] front diag: " + e.Message); } }
                else RaceRouteLog(m, sn);
            }
            if (first || _rc.Count == 0) return;
            _rcDoing.Clear();
            var dists = new List<float>();
            foreach (var kv in _rc)
            {
                var s = kv.Value;
                if (!s.Finished && s.LastDist < 6f && !_bots.ContainsKey(kv.Key)) { s.Finished = true; _rcFinished++; _rcSkillFin[s.Skill]++; s.Doing = "finished"; }
                else if (!s.Finished && !s.Gone && !_bots.ContainsKey(kv.Key))
                {
                    s.Gone = true;
                    if (_rcGoneLogs++ < 25)
                        MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {kv.Key} is out: last seen at ({s.LastPos.x:0.0},{s.LastPos.y:0.0},{s.LastPos.z:0.0}) doing '{s.Doing}'" +
                                        $"{(s.ClimbFrom >= 0 ? (s.ClimbGap ? ", lining up a jump" : ", lining up a step up") : "")}, {s.LastDist:0} m to go, hit {s.Hits} time(s)");
                }
                _rcDoing[s.Doing] = _rcDoing.TryGetValue(s.Doing, out int c) ? c + 1 : 1;
                // hardly any headway in the last 10 s (not waiting on anything): where, and what it's trying
                if (!s.Finished && !s.Gone && _bots.ContainsKey(kv.Key) && !float.IsInfinity(s.LastDist))
                {
                    if (s.ProgDist > 0f && s.ProgDist - s.LastDist < 3f && s.LastDist > 8f && _rcSlowLogs < (RaceSpinRound ? 70 : 30) && m != null && m.Ready
                        && s.Doing != "time-push" && s.Doing != "wait" && s.Doing != "stunned" && !(RaceSpinRound && s.Doing == "ride"))
                    {
                        _rcSlowLogs++;
                        var F = RF(m);
                        string plan = s.ClimbFrom >= 0 && s.ClimbTo >= 0
                            ? $", lining up {(s.ClimbGap ? "a jump" : s.ClimbHop ? "a hop" : "a step up")} from ({RPos(m, s.ClimbFrom).x:0.0},{RPos(m, s.ClimbFrom).y:0.0},{RPos(m, s.ClimbFrom).z:0.0}) to ({RPos(m, s.ClimbTo).x:0.0},{RPos(m, s.ClimbTo).y:0.0},{RPos(m, s.ClimbTo).z:0.0})"
                            : "";
                        MelonLogger.Msg($"[race] {SkillName[s.Skill]} bot {kv.Key} made {s.ProgDist - s.LastDist:0.0} m in 10 s: at ({s.LastPos.x:0.0},{s.LastPos.y:0.0},{s.LastPos.z:0.0}) doing '{s.Doing}', " +
                                        $"{s.LastDist:0} m to go, aiming at ({s.Aim.x:0.0},{s.Aim.y:0.0},{s.Aim.z:0.0}){plan}, slope {s.Slope:0.00}, hit {s.Hits} time(s)");
                    }
                    s.ProgDist = s.LastDist;
                }
                if (m != null && m.Ready && !s.Finished && _bots.TryGetValue(kv.Key, out var bb) && bb.Agent != null)
                {
                    int n = RaceNodeAt(m, bb.Agent.transform.position);
                    if (n >= 0 && !float.IsInfinity(m.Field.Dist[n])) dists.Add(m.Field.Dist[n]);
                }
            }
            dists.Sort();
            var sb = new System.Text.StringBuilder($"[race] {now - Round.GoTime:0} s: {_rc.Count} bot(s), {_rcFinished} finished " +
                $"(pro {_rcSkillFin[Pro]}/{_rcSkillN[Pro]}, amateur {_rcSkillFin[Amateur]}/{_rcSkillN[Amateur]}, noob {_rcSkillFin[Noob]}/{_rcSkillN[Noob]}), {_rcHitsTotal} hit(s) so far;");
            foreach (var kv in _rcDoing) sb.Append($" {kv.Key} {kv.Value}");
            if (dists.Count > 0) sb.Append($"; still to go: leader {dists[0]:0}, middle {dists[dists.Count / 2]:0}, last {dists[dists.Count - 1]:0}");
            // Dizzy Heights: where the field is (by part of the course)
            if (RaceSpinRound)
            {
                int s1 = 0, ramp = 0, cages = 0, discs = 0, pit = 0, cp2 = 0, bigTt = 0, climb = 0, nHop = 0, nCirc = 0, nStr = 0, nFall = 0, nMid = 0;
                foreach (var kv in _rc)
                {
                    if (kv.Value.DzStyle == DzHop) nHop++; else if (kv.Value.DzStyle == DzCircle) nCirc++; else nStr++;
                    if (kv.Value.DzFall) nFall++; if (kv.Value.DzMid) nMid++;
                    if (kv.Value.Finished || kv.Value.Gone || !_bots.TryGetValue(kv.Key, out var bz) || bz.Agent == null) continue;
                    Vector3 q = bz.Agent.transform.position;
                    if (q.z < -128f) s1++; else if (q.z < -25f) ramp++; else if (q.z < 5f) cages++;
                    else if (q.z < 125f) { if (q.y < DhPitY) pit++; else discs++; }
                    else if (q.z < 160f) cp2++; else if (q.z < 215f) bigTt++; else climb++;
                }
                sb.Append($"; where: first part {s1}, ball ramp {ramp}, by the cannons {cages}, on the discs {discs}, in the pit {pit}, " +
                          $"checkpoint 2 to the big gap {cp2}, big turntables {bigTt}, last climb {climb}; " +
                          $"over the first turntables {nHop} hop / {nCirc} go round / {nStr} straight, {nFall} to fall off a disc, {nMid} by the middle discs");
            }
            MelonLogger.Msg(sb.ToString());
        }
    }
}
