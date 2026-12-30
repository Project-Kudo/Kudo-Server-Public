// Roll Out: our bot brain.
//
// The level: a drum 60 m across and 90 m long lying on its side, made of five 18 m rings that turn opposite ways
// (5 to 8 degrees a second at the start, twice that by the end: the top of a ring slides along at 2.6-4.2 m/s, then
// 5-8). You stand on top. Each ring is one of a few designs picked at random, with holes in it and blocks on it, and
// whatever is on a ring comes round to the top sooner or later. Fall off the side or through a hole: slime, out.
//
// The rings are only built by the players' games (when the level's data arrives). The server had none: the bots would
// have been standing on nothing. So the server builds the same rings itself (RolloutManager.CreateLevel, RoFindRings).
//
// How a bot plays it:
//   - Before GO each ring is turned into a map in its own frame: every degree round, every half metre along, how high
//     the surface is there (rays from outside in). Floor, hole, low block (a jump clears it) or high block.
//   - Every step it reads how far each ring has turned and how fast, so for any spot on top it knows how long until a
//     hole or a block comes under it (a table: degrees until the next one, per lane).
//   - It stands a little up-ring of the very top (where things come from), running against the ring to stay there:
//     what the ring carries it with is taken out of the stick, and what it actually moved by corrects that guess.
//   - When something is coming at its spot within its lookahead (2-5 s, each bot different) it takes a moment to
//     react, then picks the spot within reach that stays clear longest (not too far, not crowded, not a ring too fast
//     to stand on) and can be reached without crossing a hole or a block on the way, and goes there.
//   - Nowhere clear in reach: it jumps what's coming if a jump clears it: standing if the ring carries it past in
//     time, running up-ring at it if not.
//   - Now and then it only notices at the last moment (-fgrollout_miss, percent of the things that come at it, default
//     10, more as the rings speed up), and more often than not doesn't think to jump then: those are the ones that go.
//   - A ring going faster than it can comfortably run against (the fast ones near the end) it leaves for a slower one.
// -fgrollout_look <s>: how far ahead they look on average (default 3.2).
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
        private sealed class RoRing
        {
            public Transform T; public COMMON_Rotator Rot; public string Name;
            public float S0, S1, LaneW;         // along the drum's axis (metres from _roA)
            public int Lanes;
            public float R, Probe, Floor;       // the walking surface's radius; where the rays start; how far in they look
            public float[,] Rad;                // [lane, degree in the ring's frame]: radius of the surface, NaN = nothing there
            public sbyte[,] Kind;               // 0 floor, 1 hole, 2 low block (jumpable), 3 wall (too tall), 4 ledge (jump and climb on)
            public float[,] H;                  // height above the walking surface (m), -99 for a hole
            public short[,] Next, NextHard, NextBig;   // NextBig: only what can't be jumped (holes longer than a running jump, walls)     // degrees until the next hazard comes under a spot standing still (0 = on one);
                                                // NextHard: holes and high blocks only. 400 = none on this lane
            public Vector3 RefL;                // a direction fixed in the ring, across the axis
            public float Theta, Omega, Measured, LastTheta = float.NaN;   // turned to (degrees); deg/s (+ = towards +phi)
            public int Step = 1;                // which way the degrees run as they come under a still spot
            public int Colliders; public float SpeedDeg;
            public int LaneOf(float s) => Mathf.Clamp((int)((s - S0) / LaneW), 0, Lanes - 1);
        }

        private sealed class RoState
        {
            public int Load = -1;
            public float Start, HomeS, HomeMag, Look, React, Sloppy;
            public float TS, TPhi;                               // where it wants to stand (along the drum, degrees from the top)
            public float NextPlan, NoticeAt = -1f, NextWander, Clear = 99f;
            public Vector3 Res, LastPos, LastCmd; public float LastT = -1f; public int LastRing = -1; public bool WasAir;
            public int Jump;                                     // 0 none, 1 standing jump planned, 2 running jump planned, 3 in the air
            public float JumpLead, JumpSpan, JumpT; public int AirTicks, GroundTicks; public bool JumpHole, JumpRun, AirSeen, Running, JumpLedge;
            public bool Gone, Late, NoJump; public string Doing = "start", Last = "";
            public float LastHazAt = -1f; public sbyte LastUnder;
            public int Dodges, Jumps, Holds;
            public bool Roaming; public float RoamUntil, NextJumpTry, GapAt = float.NaN, GapDir, GapEnd, PlanGapEnd; public bool Holding, Walled; public int GapJumps; public string PlanInfo = "";
            public float Want = float.NaN, Pace, PaceUntil = -1f, Surv = 99f;
            public readonly float[] HT = new float[12], HS = new float[12], HP = new float[12], HV = new float[12], HC = new float[12]; public int HN;   // its last routes (for the log when it goes)
            public float EvacCheckT, EvacLead = 3.5f; public int Evacs;
            public float Horizon = 12f, CrowdW = 0.6f, WantW = 1f; public int LeaveSteps = 20;   // its own way of seeing it (23 Nov)
            public float DesperateUntil = -1f, VtMeas; public bool JumpLong;   // getting off a ring before a gap it can't jump sweeps across it (23 Nov)
            public float StuckCheckT, StuckErr = -1f, StuckUntil = -1f, StuckPace, VsMeas; public int Stucks; public bool WanderOther; public float TraceT, WallRecheck, BlockedT, LastRelT, LastHopT = -99f; public int Hops, HopFails; public bool Probed, Escaping; public float RouteTPhi, TPace, RouteUntil = -1f, SurvX;   // the route: where it would like to be, how fast to go now, how long it survives                             // till then: roams about the rings as it likes (the start of the round)
        }

        private static readonly List<RoRing> _ro = new List<RoRing>();
        private static readonly Dictionary<int, int> _roCol = new Dictionary<int, int>();      // collider -> ring
        private static readonly Dictionary<uint, RoState> _roBots = new Dictionary<uint, RoState>();
        private static readonly List<(uint, Vector3, GameObject, bool)> _roReal = new List<(uint, Vector3, GameObject, bool)>();
        private static int _roLoad = -1, _roBuildRing, _roBuildLane, _roBuildDeg, _roRays;
        private static bool _roReady, _roFailed, _roCreated, _roMeasured;
        private static float _roFirstLook = -1f, _roLogAt, _roRealAt, _roBuildStart;
        private static Vector3 _roA, _roU = Vector3.forward, _roUp = Vector3.up, _roSide = Vector3.right;
        private static int _roFalls, _roFallHole, _roFallSide, _roFallLate, _roDodges, _roJumps, _roJumpsOk, _roNotices, _roMisses, _roFallLogs, _roJumpLogs, _roErrLogs, _roHolds, _roLate, _roGapJumps, _roGapLogs, _roWalls, _roLastResort, _roNoJumpLogs, _roStucks, _roStuckLogs, _roWallLogs, _roTraceLogs, _roBadLandings, _roHops, _roHopLogs, _roProbeLogs;

        public static bool IsRollOutRound => Show.CurrentRound == "knockout_roll_out";
        // its log: UserData/RollOutAI.log, and a copy of every round's in UserData/AILogs (AiLogs)
        private static bool _roLogHeader;
        internal static void RoLog(string msg)
        {
            MelonLogger.Msg(msg);
            try { if (!_roLogHeader) { _roLogHeader = true; AiLogs.Header("RollOutAI"); } AiLogs.Line("RollOutAI", msg); } catch { }
        }
        internal static void RoWarn(string msg)
        {
            MelonLogger.Warning(msg);
            try { if (!_roLogHeader) { _roLogHeader = true; AiLogs.Header("RollOutAI"); } AiLogs.Line("RollOutAI", "(!) " + msg); } catch { }
        }
        // (No mistakes for now. Was 10: one bot in ten noticing too late, often not jumping.)
        private static float RoMiss => Mathf.Clamp01(Tune("-fgrollout_miss", 0f) / 100f);
        private const float RoLedgeMax = 1.7f;   // (no climbing in Roll Out: anything taller than a jump is a wall)
        // how far up-ring of the very top a bot likes to stand (degrees; a few stand a little past it)
        // (15 Nov: was 0-6: they all sat on the very top. 23 Nov: still more or less in a line across the top: now from 2 degrees
        // past the top to 12 up-ring of it, so they're spread over the top instead of all on one line)
        private static float RoRandMag() => -2f + (float)_rng.NextDouble() * 14f;
        private static int RoRank(sbyte k) => k == 2 ? 1 : k == 4 ? 2 : k == 3 ? 3 : 0;
        private static bool RoStandable(sbyte k) => k == 2 || k == 4;                                 // the top of it is somewhere to stand
        private static float RoLook => Mathf.Clamp(Tune("-fgrollout_look", 3.2f), 1f, 8f);

        // ---------------------------------------------------------------- where things are on the drum

        // along the axis (m), round it (degrees from the top, + towards _roSide), out from it (m)
        private static void RoCoords(Vector3 p, out float s, out float phi, out float rad)
        {
            Vector3 d = p - _roA;
            s = Vector3.Dot(d, _roU);
            Vector3 perp = d - _roU * s;
            rad = perp.magnitude;
            phi = Mathf.Atan2(Vector3.Dot(perp, _roSide), Vector3.Dot(perp, _roUp)) * Mathf.Rad2Deg;
        }
        private static Vector3 RoDir(float phi) { float a = phi * Mathf.Deg2Rad; return _roUp * Mathf.Cos(a) + _roSide * Mathf.Sin(a); }
        private static int RoBin(float deg) { int b = Mathf.RoundToInt(deg) % 360; return b < 0 ? b + 360 : b; }
        private static float RoAngleOf(Vector3 w) => Mathf.Atan2(Vector3.Dot(w, _roSide), Vector3.Dot(w, _roUp)) * Mathf.Rad2Deg;
        private static int RoRingAt(float s)
        {
            for (int i = 0; i < _ro.Count - 1; i++) if (s < (_ro[i].S1 + _ro[i + 1].S0) * 0.5f) return i;
            return _ro.Count - 1;
        }

        // seconds from now until a hazard is under a spot that stays put in the world (looking from t0 seconds on)
        private static float RoTimeToHaz(RoRing r, int lane, float phi, float t0, bool hardOnly = false)
        {
            float w = Math.Abs(r.Omega);
            if (w < 0.2f) return 99f;
            int n = (hardOnly ? r.NextHard : r.Next)[lane, RoBin(phi - r.Theta - r.Omega * t0)];
            return n >= 400 ? 99f : t0 + n / w;
        }
        private static float RoTimeToHazAt(float s, float phi, float t0, bool hardOnly = false)
        {
            var r = _ro[RoRingAt(s)];
            return RoTimeToHaz(r, r.LaneOf(s), phi, t0, hardOnly);
        }

        // a hole and nothing else around (s, phi) t seconds from now: a gap to jump across, not a block to run into
        private static bool RoHoleOnly(float s, float phi, float t)
        {
            var r = _ro[RoRingAt(s)]; int l0 = r.LaneOf(s), b0 = RoBin(phi - r.Theta - r.Omega * t);
            bool hole = false;
            for (int dl = -1; dl <= 1; dl++)
            {
                int l = l0 + dl; if (l < 0 || l >= r.Lanes) continue;
                for (int dd = -1; dd <= 1; dd++) { sbyte k = r.Kind[l, (b0 + dd + 360) % 360]; if (k == 1) hole = true; else if (k != 0) return false; }
            }
            if (!hole) { if (Math.Abs(s - r.S0) < 0.6f || Math.Abs(s - r.S1) < 0.6f) hole = true; }   // the slit between two rings
            return hole;
        }
        private const float RoGapMax = 3.5f;
        // a wall right up-ring of (s, phi), touching: it's pushing us, so don't count it as "in the way" of stepping sideways
        private static bool RoAgainstWall(RoRing r, float s, float phi)
        {
            int l0 = r.LaneOf(s), b0 = RoBin(phi - r.Theta), up = r.Step;   // (Step: the way the degrees run as they come at us)
            for (int dl = -1; dl <= 1; dl++)
            {
                int l = l0 + dl; if (l < 0 || l >= r.Lanes) continue;
                for (int k = 0; k <= 3; k++) if (r.Kind[l, ((b0 + up * k) % 360 + 360) % 360] == 3) return true;
            }
            return false;
        }
        // a sideways gap: a hole at s that stays a hole round the ring for a while (a slit), not the front of a hole coming at us
        private static bool RoSlit(float s, float phi, float t0, float t1)
        {
            for (float tt = 0f; tt <= t1 + 0.01f; tt += 0.25f) if (!RoHoleOnly(s, phi, tt)) return false;
            return true;
        }
        private const float RoJumpableHole = 4.6f;    // (no longer used for the big-hole table: RoRunJumpShare below)
        // (15 Nov: the 4.2 m holes (8 degrees) were too long in the game: bots fell short. 3.6 m ones they clear. A running
        // jump is trusted for 75% of what the model says: holes up to about 4 m. The route counts longer ones as "go round".)
        private const float RoRunJumpShare = 0.75f;
        private static float RoTimeToBig(RoRing r, int lane, float phi, float t0)
        {
            float w = Math.Abs(r.Omega);
            if (w < 0.2f || r.NextBig == null) return 99f;
            int n = r.NextBig[lane, RoBin(phi - r.Theta - r.Omega * t0)];
            return n >= 400 ? 99f : t0 + n / w;
        }     // the widest gap (as the map sees it, edges and all) jumped sideways

        // ---------------------------------------------------------------- every physics step: find the rings, map them, follow them

        private static void RoStep(float now)
        {
            if (_roLoad != StartPositions.LoadId)
            {
                _roLoad = StartPositions.LoadId; _ro.Clear(); _roCol.Clear(); _roBots.Clear(); _roPosts = 0; _roHurdles = 0; _roSideCells = 0; _roSideNames.Clear(); _roSideHeights.Clear();
                _roReady = _roFailed = _roCreated = _roMeasured = false; _roFirstLook = -1f; _roBuildRing = _roBuildLane = _roBuildDeg = _roRays = 0;
                _roFalls = _roFallHole = _roFallSide = _roFallLate = _roDodges = _roJumps = _roJumpsOk = _roNotices = _roMisses = _roFallLogs = _roJumpLogs = _roErrLogs = _roHolds = _roLate = _roGapJumps = _roGapLogs = _roWalls = _roLastResort = _roRoutes = _roTight = _roNoJumpLogs = _roStucks = _roStuckLogs = _roWallLogs = _roTraceLogs = _roBadLandings = _roHops = _roHopLogs = _roProbeLogs = 0; _roEvacs = _roEvacLogs = _roSwitchNotJump = 0; _roClaims.Clear(); _roFallBurstT = -99f; _roFallBurst = 0; _roTabs.Clear(); _roNPos = 0; _roTab2 = null; _roTab2Builds = 0; _roTab2Ms = 0; _roDilKey = null; _roBigDil = null; _roSmDil = null; _roBigDilX = null; _roFeas = null;
                _roLogAt = 0f; _roLogHeader = false;
            }
            if (_roFailed) return;
            if (_ro.Count == 0) { RoFindRings(now); return; }
            RoTurn(now);
            if (!_roReady) RoBuildSome();
        }

        private static void RoFindRings(float now)
        {
            if (_roFirstLook < 0f) _roFirstLook = now;
            var found = new List<COMMON_Rotator>();
            RolloutManager mgr = null;
            var slots = new List<Vector3>();
            try
            {
                foreach (var m in UnityEngine.Object.FindObjectsOfType<RolloutManager>()) if (m != null && StartPositions.InLevel(m)) { mgr = m; break; }
                var schemas = mgr != null ? mgr.GetRingSegmentSchemas : null;
                if (schemas != null) foreach (var sc in schemas) if (sc != null && sc.RingSlot != null) slots.Add(sc.RingSlot.position);
                var taken = new HashSet<int>();
                foreach (var r in UnityEngine.Object.FindObjectsOfType<COMMON_Rotator>())
                {
                    if (r == null) continue;
                    // a ring sits on one of the manager's ring slots. (Not "is in the level's scene": the level is loaded
                    // next to the server's own scene, and what gets built at run time lands in that one.)
                    int slot = -1;
                    for (int k = 0; k < slots.Count; k++) if ((r.transform.position - slots[k]).sqrMagnitude < 4f) { slot = k; break; }
                    if (slot < 0 && (slots.Count > 0 || !StartPositions.InLevel(r))) continue;
                    var par = r.transform.parent;
                    if (par != null && par.GetComponentInParent<COMMON_Rotator>() != null) continue;   // something spinning on a ring, not a ring
                    if (slot >= 0 && !taken.Add(slot)) { RoWarn($"[rollout] two rings on slot {slot}: the second one is left out"); continue; }
                    if (mgr != null && par == null && !StartPositions.InLevel(r))
                    {
                        // into the level's scene, so it goes when the level does (or it would still be there next round)
                        try { UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(r.gameObject, mgr.gameObject.scene); }
                        catch (Exception e) { RoWarn("[rollout] couldn't move a ring into the level's scene: " + e.Message); }
                    }
                    found.Add(r);
                }
            }
            catch (Exception e) { RoWarn("[rollout] looking for the rings: " + e.Message); }
            if (found.Count == 0)
            {
                // The rings are made when the level's data arrives (RolloutManager.NetDeserialise): on players' games only.
                // Nothing in this build makes them on the server, so do what the real server did: pick the designs (done
                // in LevelPrep, the same ones the players get) and build them.
                if (!_roCreated && now - _roFirstLook > 0.5f)
                {
                    _roCreated = true;
                    try
                    {
                        var rm = mgr;
                        if (rm == null) { RoWarn("[rollout] no RolloutManager in the level: no rings, no brain"); _roFailed = true; return; }
                        LevelPrep.PrepareRollout(rm);
                        rm.CreateLevel();
                        RoLog("[rollout] the server had no rings (only players' games build them): built them here from the same designs");
                    }
                    catch (Exception e) { RoWarn("[rollout] couldn't build the rings on the server: " + e.Message); }
                }
                else if (now - _roFirstLook > 12f) { _roFailed = true; RoWarn("[rollout] still no rings after 12 s: the bots have nothing to stand on"); }
                return;
            }

            // the drum's axis: the line the rings' middles are on
            Vector3 a = found[0].transform.position, bFar = a; float far = 0f;
            foreach (var r in found) foreach (var q in found)
            {
                float d = (r.transform.position - q.transform.position).sqrMagnitude;
                if (d > far) { far = d; a = q.transform.position; bFar = r.transform.position; }
            }
            Vector3 u;
            if (far > 1f) u = (bFar - a).normalized;
            else
            {
                // one ring: the axis it turns about
                Vector3 sp = Vector3.forward; try { sp = found[0]._rotationSpeed; } catch { }
                u = found[0].transform.TransformDirection(sp.sqrMagnitude > 0.0001f ? sp.normalized : Vector3.forward).normalized;
            }
            if (u.z < -0.001f || (Math.Abs(u.z) <= 0.001f && u.x < 0f)) { u = -u; a = bFar; }
            _roU = u; _roA = a;
            Vector3 up = Vector3.up - u * Vector3.Dot(Vector3.up, u);
            _roUp = up.sqrMagnitude > 0.01f ? up.normalized : Vector3.forward;
            _roSide = Vector3.Cross(_roU, _roUp).normalized;

            // how far apart the rings' middles are (= how wide one is)
            float spacing = 0f;
            {
                var mids = new List<float>(); foreach (var r in found) mids.Add(Vector3.Dot(r.transform.position - _roA, _roU));
                mids.Sort();
                for (int k = 1; k < mids.Count; k++) { float gap = mids[k] - mids[k - 1]; if (gap > 1f && (spacing == 0f || gap < spacing)) spacing = gap; }
            }
            foreach (var r in found)
            {
                var ring = new RoRing { T = r.transform, Rot = r, Name = r.gameObject.name };
                Bounds bb = default; bool any = false; int n = 0;
                var cols = r.GetComponentsInChildren<Collider>(true);
                foreach (var c in cols)
                {
                    if (c == null || c.isTrigger || !c.enabled) continue;
                    n++;
                    if (!any) { bb = c.bounds; any = true; } else bb.Encapsulate(c.bounds);
                }
                if (!any) { RoLog($"[rollout] rotator '{ring.Name}' has nothing solid: left out"); continue; }
                ring.Colliders = n;
                float lo = float.MaxValue, hi = float.MinValue;
                for (int k = 0; k < 8; k++)
                {
                    Vector3 corner = bb.center + Vector3.Scale(bb.extents, new Vector3((k & 1) == 0 ? -1 : 1, (k & 2) == 0 ? -1 : 1, (k & 4) == 0 ? -1 : 1));
                    float s = Vector3.Dot(corner - _roA, _roU);
                    lo = Math.Min(lo, s); hi = Math.Max(hi, s);
                }
                // (a box round something turned is bigger than the thing: along the axis it's exact only when the axis
                // is a world axis, which it is here; anything else gets the box's reach along the axis)
                if (spacing > 1f && hi - lo > spacing + 0.2f)
                {
                    float mid = Vector3.Dot(r.transform.position - _roA, _roU);
                    lo = Math.Max(lo, mid - spacing * 0.5f); hi = Math.Min(hi, mid + spacing * 0.5f);
                }
                ring.S0 = lo; ring.S1 = hi;
                ring.Lanes = Math.Max(4, Mathf.RoundToInt((hi - lo) / 0.5f));
                ring.LaneW = (hi - lo) / ring.Lanes;
                Vector3 e = bb.extents;
                float reach = Math.Abs(e.x * _roUp.x) + Math.Abs(e.y * _roUp.y) + Math.Abs(e.z * _roUp.z);
                ring.Probe = reach + 2f; ring.Floor = reach * 0.7f;
                ring.RefL = r.transform.InverseTransformDirection(_roUp);
                ring.Rad = new float[ring.Lanes, 360];
                try { ring.SpeedDeg = r._rotationSpeed.magnitude; } catch { }
                _ro.Add(ring);
            }
            _ro.Sort((x, y) => x.S0.CompareTo(y.S0));
            for (int i = 0; i < _ro.Count; i++)
            {
                foreach (var c in _ro[i].T.GetComponentsInChildren<Collider>(true))
                    if (c != null && !c.isTrigger) _roCol[c.GetInstanceID()] = i;
            }
            if (_ro.Count == 0) { _roFailed = true; RoWarn("[rollout] rotators but no rings: no brain"); return; }
            _roBuildStart = now;
            RoLog($"[rollout] {_ro.Count} ring(s){(_roCreated ? " (built by the server)" : "")}: the drum's axis runs from ({_roA.x:0.0},{_roA.y:0.0},{_roA.z:0.0}) along ({_roU.x:0.00},{_roU.y:0.00},{_roU.z:0.00}); mapping them");
        }

        // how far each ring has turned and how fast (its own setting x the round's speed-up; what it really did is logged)
        private static void RoTurn(float now)
        {
            float dt = Time.fixedDeltaTime;
            foreach (var r in _ro)
            {
                if (r.T == null) continue;
                Quaternion q = r.T.rotation;
                r.Theta = RoAngleOf(q * r.RefL);
                float nominal = 0f;
                try
                {
                    Vector3 sp = r.Rot._rotationSpeed;
                    float sc = 1f;
                    try { var scaler = r.Rot._speedScaler; if (scaler != null) sc = scaler.FixedUpdateScalar; } catch { }
                    if (sc < 0.05f) sc = 1f;
                    Vector3 w1 = (q * Quaternion.Euler(sp * 0.05f)) * r.RefL;
                    nominal = Mathf.DeltaAngle(r.Theta, RoAngleOf(w1)) / 0.05f * sc;
                }
                catch { }
                if (!float.IsNaN(r.LastTheta) && dt > 0f)
                {
                    float m = Mathf.DeltaAngle(r.LastTheta, r.Theta) / dt;
                    r.Measured = Mathf.Lerp(r.Measured, m, 0.05f);
                }
                r.LastTheta = r.Theta;
                r.Omega = Math.Abs(nominal) > 0.01f ? nominal : r.Measured;
                int step = r.Omega > 0f ? -1 : 1;
                if (step != r.Step && Math.Abs(r.Omega) > 0.2f) { r.Step = step; if (_roReady) RoNextTables(r); }
            }
            if (_roReady && Round.Running && now >= Round.GoTime + 3f && !_roMeasured)
            {
                _roMeasured = true;
                var parts = new List<string>();
                foreach (var r in _ro) parts.Add($"{r.Omega:+0.0;-0.0} (really {r.Measured:+0.0;-0.0})");
                RoLog($"[rollout] 3 s in, the rings turn at {string.Join(", ", parts)} degrees a second");
            }
        }

        // The map: a few thousand rays a step (8 ms' worth before GO, 3 after) until every ring is done. Each ray comes from outside
        // straight at the axis; what it meets first that belongs to a ring is the surface there (beans standing on top
        // and the holders beside the drum are passed through).
        private static void RoBuildSome()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double budget = Round.Running && Time.realtimeSinceStartup >= Round.GoTime ? 3.0 : 8.0;   // (before GO the server has nothing else to do)
            while (_roBuildRing < _ro.Count)
            {
                var r = _ro[_roBuildRing];
                if (r.T == null) { _roFailed = true; return; }
                float theta = RoAngleOf(r.T.rotation * r.RefL);
                for (; _roBuildLane < r.Lanes; _roBuildLane++, _roBuildDeg = 0)
                {
                    float s = r.S0 + (_roBuildLane + 0.5f) * r.LaneW;
                    Vector3 onAxis = _roA + _roU * s;
                    for (; _roBuildDeg < 360; _roBuildDeg++)
                    {
                        Vector3 dir = RoDir(_roBuildDeg + theta);
                        Vector3 o = onAxis + dir * r.Probe;
                        float left = r.Probe - r.Floor, gone = 0f, rad = float.NaN;
                        for (int tries = 0; tries < 8 && left > 0.05f; tries++)
                        {
                            _roRays++;
                            if (!Physics.Raycast(o, -dir, out RaycastHit hit, left, -1, QueryTriggerInteraction.Ignore)) break;
                            if (hit.collider != null && _roCol.ContainsKey(hit.collider.GetInstanceID())) { rad = r.Probe - gone - hit.distance; break; }
                            float adv = hit.distance + 0.05f;
                            o -= dir * adv; gone += adv; left -= adv;
                        }
                        r.Rad[_roBuildLane, _roBuildDeg] = rad;
                        if ((_roBuildDeg & 31) == 31 && sw.Elapsed.TotalMilliseconds > budget) { _roBuildDeg++; return; }
                    }
                }
                _roBuildRing++; _roBuildLane = 0; _roBuildDeg = 0;
            }
            RoFinishMap();
            if (_roPosts > 0) RoLog($"[rollout] {_roPosts} bumper pole(s)/post(s) put on the map as walls");
            if (_roSideCells > 0)
            {
                var top = new List<string>(); foreach (var kv in _roSideNames) top.Add($"{kv.Key} x{kv.Value}");
                RoLog($"[rollout] side pass: {_roSideCells} wall cell(s) found only from the side ({string.Join(", ", top.GetRange(0, Math.Min(6, top.Count)))})");
                var hs = new List<string>(); var keys = new List<int>(_roSideHeights.Keys); keys.Sort();
                foreach (int k in keys) hs.Add($"{k / 10f:0.0} m x{_roSideHeights[k]}");
                RoLog($"[rollout] side pass heights: {string.Join(", ", hs)}");
            }
            if (_roHurdles > 0) RoLog($"[rollout] {_roHurdles} low bar(s) right across a ring (up to {RoHurdleMax:0.0} m): jumped over, not gone round");
        }

        // (15 Nov: bots got stuck against something and carried down the side, on the rings with the bumper poles. The poles
        // are thin capsules the map's rays slip past.) Put every pole/post-like collider of a ring on the map as a wall,
        // with half a metre spare all round: the poles also bounce beans away.
        // (15 Nov: ring P4_03 has three bars right across it, 1, 1.5 and 2 m tall: the hurdles. Taken as walls (over 1.2 m)
        // there was no way round and no jump: bots waited in front of them and got pushed off the side.) A row of blocks
        // across 70%+ of the ring's width, no taller than 2.2 m, is something to jump over, not to go round.
        private static int _roHurdles;
        // (15 Nov: the lime slabs right across the rings are under 1.6 m (the probe hit them at 1.0 m, not 1.6); the 2 m
        // orange bar can't be cleared. Up to 1.6 m: jump it.)
        private const float RoHurdleMax = 1.75f;   // (measured heights are the last ray that hit + 0.2: a slab hit at 1.5 m reads 1.7)
        private static void RoMarkHurdles(RoRing r)
        {
            for (int d = 0; d < 360; d++)
            {
                int n = 0;
                // (15 Nov: the 2 m one is a wall in the game, they jumped against it. Only low bars: up to 1.3 m.)
                for (int l = 0; l < r.Lanes; l++) { sbyte k = r.Kind[l, d]; if ((k == 2 || k == 3) && r.H[l, d] <= RoHurdleMax) n++; }
                if (n < 0.7f * r.Lanes) continue;
                for (int l = 0; l < r.Lanes; l++) { sbyte k = r.Kind[l, d]; if ((k == 2 || k == 3) && r.H[l, d] <= RoHurdleMax) r.Kind[l, d] = 2; }
                if (d == 0 || !(RoRowIsHurdle(r, d - 1))) _roHurdles++;
            }
        }
        private static bool RoRowIsHurdle(RoRing r, int d)
        {
            int n = 0; for (int l = 0; l < r.Lanes; l++) if (r.Kind[l, d] == 2) n++;
            return n >= 0.7f * r.Lanes;
        }
        // (15 Nov: the lime slabs on the yellow rings, ENV_TunnnelMat, are about 1-1.5 m tall and the rays from above go
        // straight through them (only their sides are solid, it seems): "floor" on the map, bots got pushed off the side by
        // them.) A second pass with short rays along the surface, 0.6 m up, both ways round: whatever of this ring they hit
        // is a wall.
        private static int _roSideCells; private static readonly Dictionary<string, int> _roSideNames = new Dictionary<string, int>();
        private static readonly Dictionary<int, int> _roSideHeights = new Dictionary<int, int>();
        private static void RoSidePass(RoRing r)
        {
            float theta = RoAngleOf(r.T.rotation * r.RefL);
            int ringIdx = _ro.IndexOf(r), marked = 0;
            for (int l = 0; l < r.Lanes; l++)
            {
                float sl = r.S0 + (l + 0.5f) * r.LaneW;
                Vector3 onAxis = _roA + _roU * sl;
                for (int d = 0; d < 360; d += 2)
                    for (int dir = -1; dir <= 1; dir += 2)
                    {
                        float a0 = d + theta;
                        Vector3 rd = RoDir(a0);
                        Vector3 o = onAxis + rd * (r.R + 0.6f);
                        float aRad = a0 * Mathf.Deg2Rad;
                        Vector3 tan = (-_roUp * Mathf.Sin(aRad) + _roSide * Mathf.Cos(aRad)) * dir;
                        float len = 2.5f * Mathf.Deg2Rad * r.R;
                        if (!Physics.Raycast(o, tan, out RaycastHit hit, len, -1, QueryTriggerInteraction.Ignore) || hit.collider == null) continue;
                        if (!_roCol.TryGetValue(hit.collider.GetInstanceID(), out int owner) || owner != ringIdx) continue;
                        RoCoords(hit.point, out float hs, out float hphi, out float hrad);
                        if (hrad < r.R + 0.3f) continue;                                  // (the floor's own edges)
                        if (hs < r.S0 || hs > r.S1) continue;
                        int hl = r.LaneOf(hs), hb = RoBin(hphi - theta);
                        // how tall: the same ray higher up, till it misses
                        float top = 0.6f;
                        foreach (float hg in new[] { 0.9f, 1.2f, 1.5f, 1.8f, 2.1f, 2.5f })
                        {
                            Vector3 o2 = onAxis + rd * (r.R + hg);
                            if (Physics.Raycast(o2, tan, out RaycastHit h2, len + 0.3f, -1, QueryTriggerInteraction.Ignore) && h2.collider != null
                                && _roCol.TryGetValue(h2.collider.GetInstanceID(), out int ow2) && ow2 == ringIdx) top = hg; else break;
                        }
                        float hgtM = top + 0.2f;                                           // (it's between this and the next try up)
                        int hk = Mathf.Clamp(Mathf.RoundToInt(hgtM * 10f), 0, 99); _roSideHeights[hk] = _roSideHeights.TryGetValue(hk, out int hc) ? hc + 1 : 1;
                        // a little into it (the face is the cell's edge)
                        int hb2 = ((hb + (dir > 0 ? 1 : -1)) % 360 + 360) % 360;
                        foreach (int bb in new[] { hb, hb2 })
                            if (r.Kind[hl, bb] == 0 || r.Kind[hl, bb] == 2) { r.Kind[hl, bb] = 3; r.H[hl, bb] = Math.Max(r.H[hl, bb] < 0f ? 0f : r.H[hl, bb], hgtM); marked++; }
                        string nm = "?"; try { nm = hit.collider.gameObject.name; } catch { }
                        _roSideNames[nm] = _roSideNames.TryGetValue(nm, out int c) ? c + 1 : 1;
                    }
            }
            _roSideCells += marked;
            if (marked > 0) RoLog($"[rollout]   ring '{r.Name}': {marked} wall cell(s) the rays from above missed, found from the side");
        }
        private static int _roPosts;
        private static void RoMarkPosts(RoRing r)
        {
            float theta = RoAngleOf(r.T.rotation * r.RefL), arc = Math.Max(0.1f, r.R * Mathf.Deg2Rad);
            foreach (var c in r.T.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || c.isTrigger) continue;
                string nm = "";
                try { nm = c.gameObject.name ?? ""; } catch { }
                CapsuleCollider cap = null;
                try { cap = c.TryCast<CapsuleCollider>(); } catch { }
                if (cap == null && nm.IndexOf("Bumper", StringComparison.OrdinalIgnoreCase) < 0 && nm.IndexOf("Post", StringComparison.OrdinalIgnoreCase) < 0
                    && nm.IndexOf("Pole", StringComparison.OrdinalIgnoreCase) < 0) continue;
                Bounds bb = c.bounds;
                RoCoords(bb.center, out float cs, out float cph, out _);
                // how far it reaches out from the axis (the bounds' farthest corner): only things sticking up out of the floor
                float top = 0f;
                for (int k = 0; k < 8; k++)
                {
                    Vector3 corner = bb.center + Vector3.Scale(bb.extents, new Vector3((k & 1) == 0 ? -1 : 1, (k & 2) == 0 ? -1 : 1, (k & 4) == 0 ? -1 : 1));
                    RoCoords(corner, out _, out _, out float cr); top = Math.Max(top, cr);
                }
                if (top < r.R + 0.6f) continue;
                if (cs < r.S0 - 1f || cs > r.S1 + 1f) continue;
                float rad = 0.5f;
                if (cap != null) try { Vector3 ls = c.transform.lossyScale; rad = cap.radius * Math.Max(Math.Abs(ls.x), Math.Max(Math.Abs(ls.y), Math.Abs(ls.z))); } catch { }
                float m = Mathf.Clamp(rad, 0.15f, 1.5f) + 0.5f;
                int d0 = RoBin(cph - theta), dd = Mathf.CeilToInt(m / arc);
                for (float x = cs - m; x <= cs + m + 0.01f; x += r.LaneW * 0.5f)
                {
                    if (x < r.S0 || x > r.S1) continue;
                    int l = r.LaneOf(x);
                    for (int k = -dd; k <= dd; k++)
                    {
                        int d = ((d0 + k) % 360 + 360) % 360;
                        if (r.Kind[l, d] != 1) { r.Kind[l, d] = 3; r.H[l, d] = Math.Max(r.H[l, d], top - r.R); }
                    }
                }
                _roPosts++;
            }
        }

        private static void RoFinishMap()
        {
            foreach (var r in _ro)
            {
                // the walking surface: the radius most of the ring is at
                var hist = new Dictionary<int, int>();
                foreach (float v in r.Rad) if (!float.IsNaN(v)) { int k = Mathf.RoundToInt(v * 10f); hist[k] = hist.TryGetValue(k, out int c) ? c + 1 : 1; }
                int bestK = 0, bestC = 0;
                foreach (var kv in hist) if (kv.Value > bestC) { bestC = kv.Value; bestK = kv.Key; }
                r.R = bestK / 10f;
                r.Kind = new sbyte[r.Lanes, 360]; r.H = new float[r.Lanes, 360];
                int holes = 0, low = 0, high = 0, ledges = 0; float top = 0f; var heights = new int[21];
                for (int l = 0; l < r.Lanes; l++)
                    for (int d = 0; d < 360; d++)
                    {
                        float v = r.Rad[l, d];
                        float h = float.IsNaN(v) ? -99f : v - r.R;
                        // (15 Nov: ring P4_03's long fence is 1-2 m tall; as a "low block" bots waited to jump onto it while it shoved them
                        // off the side. Up to 1.2 m is jumpable; taller is a wall.)
                        sbyte k = h < -0.8f ? (sbyte)1 : h <= 0.35f ? (sbyte)0 : h <= 1.2f ? (sbyte)2 : (sbyte)3;
                        r.Kind[l, d] = k; r.H[l, d] = h;
                        if (k == 1) holes++; else if (k == 2) low++; else if (k == 3) high++; else if (k == 4) ledges++;
                        if (k >= 2) { int hb = Mathf.Clamp(Mathf.RoundToInt(h * 2f), 0, 20); heights[hb]++; }
                        if (h > top) top = h;
                    }
                RoSidePass(r);
                RoMarkHurdles(r);
                RoMarkPosts(r);
                RoNextTables(r);
                int cells = r.Lanes * 360;
                if ((holes + low + high + ledges) * 2 > cells) RoWarn($"[rollout] ring '{r.Name}': more than half of it reads as hole or block: the map has probably gone wrong (surface taken as {r.R:0.0} m out)");
                RoLog($"[rollout] ring '{r.Name}': {r.S0:0.0} to {r.S1:0.0} m along, surface {r.R:0.0} m out, {r.Colliders} collider(s), turns {r.SpeedDeg:0.#} deg/s " +
                                $"(the top moves {r.SpeedDeg * Mathf.Deg2Rad * r.R:0.0} m/s at the start); {holes * 100f / cells:0.#}% hole, {low * 100f / cells:0.#}% low block, {ledges * 100f / cells:0.#}% ledge, {high * 100f / cells:0.#}% wall (tallest {top:0.0} m)");
                var hs = new List<string>(); for (int hb = 0; hb <= 20; hb++) if (heights[hb] > 0) hs.Add($"{hb * 0.5f:0.0} m x{heights[hb]}");
                if (hs.Count > 0) RoLog($"[rollout]   its blocks by height: {string.Join(", ", hs)}");
            }
            // the rings side by side, 3 degrees a row: '.' floor, ' ' hole, 'o' low block, '=' ledge, '#' wall
            for (int row = 0; row < 120; row++)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var r in _ro)
                {
                    for (int l = 0; l < r.Lanes; l++)
                    {
                        sbyte k = 0;
                        for (int d = row * 3; d < row * 3 + 3; d++) { sbyte c = r.Kind[l, d]; if (c == 1 && k == 0) k = 1; else if (c >= 2 && (k < 2 || RoRank(c) > RoRank(k))) k = c; }
                        sb.Append(k == 0 ? '.' : k == 1 ? ' ' : k == 2 ? 'o' : k == 4 ? '=' : '#');
                    }
                    sb.Append('|');
                }
                RoLog($"[rollout] {row * 3,3}: {sb}");
            }
            _roReady = true;
            RoLog($"[rollout] the map is done: {_roRays} rays over {Time.realtimeSinceStartup - _roBuildStart:0.0} s");
        }

        // per lane: from each degree, how many degrees until a hazard comes under a spot standing still. A bean is about
        // a metre wide: a cell counts if anything within half a metre of it (one lane, one degree) is in the way.
        private static void RoNextTables(RoRing r)
        {
            r.Next = new short[r.Lanes, 360]; r.NextHard = new short[r.Lanes, 360];
            var haz = new bool[360]; var hard = new bool[360];
            for (int l = 0; l < r.Lanes; l++)
            {
                for (int d = 0; d < 360; d++)
                {
                    bool a = false, h = false;
                    // (what's coming at a spot, for the jump code: walls a lane and a degree out. The metre off walls is the
                    // route's job (NextBig): here it hid the hole behind a wall row from the jump code.)
                    for (int dl = -1; dl <= 1; dl++)
                    {
                        int ll = l + dl; if (ll < 0 || ll >= r.Lanes) continue;
                        for (int dd = -1; dd <= 1; dd++)
                        {
                            sbyte k = r.Kind[ll, (d + dd + 360) % 360];
                            if (k == 1 && dl != 0) continue;     // (a hole beside us isn't under us: strips with gaps either side are fine to stand on)
                            if (k != 0) a = true;
                            if (k == 1 || k == 3) h = true;
                        }
                    }
                    haz[d] = a; hard[d] = h;
                }
                RoFill(r.Next, l, haz, r.Step); RoFill(r.NextHard, l, hard, r.Step);
            }
            // what can't be jumped: a hole longer round the ring than a running jump clears, or a wall
            r.NextBig = new short[r.Lanes, 360];
            // (a hole is jumpable if hole + 1 m <= 85% of a running jump: the same sum RoPlanJump does. 9.5 m/s, 0.7 s up.)
            int bigDeg = Mathf.FloorToInt((9.5f * (2f * _jm[0].Vy0 / _jm[0].G - 0.1f) * RoRunJumpShare - 1f) / Math.Max(0.1f, r.R * Mathf.Deg2Rad));
            var big = new bool[360];
            for (int l = 0; l < r.Lanes; l++)
            {
                Array.Clear(big, 0, 360);
                for (int d = 0; d < 360; d++)
                {
                    // (walls a lane out sideways, which with the route's whole-metre check makes about a metre, and 2 degrees round)
                    for (int dl = -1; dl <= 1; dl++)
                    {
                        int ll = l + dl; if (ll < 0 || ll >= r.Lanes) continue;
                        for (int dd = -2; dd <= 2; dd++) if (r.Kind[ll, (d + dd + 360) % 360] == 3) big[d] = true;
                    }
                    if (r.Kind[l, d] == 1 && (d == 0 || r.Kind[l, d - 1] != 1))
                    {
                        int len = 0; while (len < 360 && r.Kind[l, (d + len) % 360] == 1) len++;
                        if (d == 0) { int back = 0; while (back < 360 && r.Kind[l, (360 - 1 - back) % 360] == 1) back++; len += back; }
                        if (len > bigDeg) for (int k = 0; k < len; k++) big[(d + k) % 360] = true;
                    }
                }
                RoFill(r.NextBig, l, big, r.Step);
            }
        }
        private static void RoFill(short[,] into, int lane, bool[] haz, int step)
        {
            bool any = false; for (int d = 0; d < 360; d++) if (haz[d]) { any = true; break; }
            if (!any) { for (int d = 0; d < 360; d++) into[lane, d] = 400; return; }
            // walk against the way they come, twice round, counting up from the last hazard seen
            int n = 400, at = 0;
            for (int k = 0; k < 720; k++)
            {
                if (haz[at]) n = 0; else if (n < 400) n++;
                if (k >= 360 || n < 400) into[lane, at] = (short)n;
                at = ((at - step) % 360 + 360) % 360;
            }
        }

        // ---------------------------------------------------------------- the bot

        private static void RollOutThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            Vector3 move = Vector3.zero;
            if (!_roBots.TryGetValue(b.NetId, out var s) || s.Load != _roLoad)
            {
                _roBots[b.NetId] = s = new RoState
                {
                    Load = _roLoad,
                    Start = (float)_rng.NextDouble() * 0.25f,
                    HomeMag = RoRandMag(),
                    Look = Mathf.Clamp(RoLook - 1f + (float)_rng.NextDouble() * 2.4f, 1.2f, 8f),
                    React = 0.15f + (float)_rng.NextDouble() * 0.3f,
                    Sloppy = Mistakes(0.02f + (float)_rng.NextDouble() * 0.08f),
                    HomeS = float.NaN,
                    RoamUntil = Round.GoTime + 8f + (float)_rng.NextDouble() * 6f,
                    EvacLead = 2.6f + (float)_rng.NextDouble() * 1.8f,   // (23 Nov: not all off the ring in the same half second)
                    // (23 Nov: they still all moved together at the same time. They all read the same table the same way, so
                    // when a spot is the one place that lasts the full 12 s, all of them go for it together. People don't look
                    // that far ahead or weigh things alike: each now counts a spot as fine once it lasts 6-10 s, and minds
                    // crowds, where it wants to go, and how soon a spot goes, each to its own degree.)
                    // (horizon 6-10 s: quick deaths, 12 off by 20 s against 3 the round before: they took spots good
                    // for 8 s, then 7, then had nowhere left. Back to everyone looking the whole way ahead; only the weighing differs.)
                    Horizon = 11f,
                    CrowdW = 0.5f + (float)_rng.NextDouble() * 1.0f,
                    WantW = 0.6f + (float)_rng.NextDouble() * 0.9f,
                    LeaveSteps = 12 + _rng.Next(13),
                };
            }
            if (!_roReady || _ro.Count == 0 || s.Gone || now < Round.GoTime + s.Start) { Apply(); return; }

            float t = Time.fixedTime, dt = Math.Max(Time.fixedDeltaTime, 0.001f);
            Vector3 p = b.Agent.transform.position;
            RoCoords(p, out float sp, out float phi, out float rad);
            int ri = RoRingAt(sp); var ring = _ro[ri];
            int lane = ring.LaneOf(sp), bin = RoBin(phi - ring.Theta);
            sbyte under = ring.Kind[lane, bin];
            float surf = ring.R + (under == 1 ? 0f : Math.Max(0f, ring.H[lane, bin]));
            bool air = rad > surf + 0.5f;
            float V = Math.Max(NavRunSpeed(b, false), 4f);
            if (float.IsNaN(s.HomeS))
            {
                s.HomeS = Mathf.Clamp(sp + ((float)_rng.NextDouble() * 2f - 1f) * 2.5f, _ro[0].S0 + 2f, _ro[_ro.Count - 1].S1 - 2f);
                s.TS = sp; s.TPhi = phi; s.NextPlan = t + (float)_rng.NextDouble() * 0.3f; s.NextWander = t + 3f + (float)_rng.NextDouble() * 5f;
            }

            // off the drum: nothing more to do (the slime takes it out)
            if (rad < ring.R - 4f || Math.Abs(phi) > 62f || sp < _ro[0].S0 - 2f || sp > _ro[_ro.Count - 1].S1 + 2f)
            {
                s.Gone = true; RoFell(b, s, sp, phi, rad, ring, now);
                Apply(); return;
            }
            if (!air) { s.LastUnder = under; s.GroundTicks++; s.AirTicks = 0; } else { s.AirTicks++; s.GroundTicks = 0; }

            // what the ring carries us with here (sideways, along the top), and what it turned out to be
            float wr = ring.Omega * Mathf.Deg2Rad * rad;                          // m/s towards +phi
            float cosPhi = Mathf.Cos(phi * Mathf.Deg2Rad);
            Vector3 pred = _roSide * (wr * cosPhi);
            if (s.LastT > 0f && !air && !s.WasAir && ri == s.LastRing && t - s.LastT < dt * 3f)
            {
                Vector3 vm = (p - s.LastPos) / (t - s.LastT); vm.y = 0f;
                Vector3 sample = vm - s.LastCmd * V - pred;
                // (15 Nov: pressed against a bar it can't see, the "carry" it learnt grew to 5.5 m/s on a 3.9 m/s ring. Not
                // while it's blocked, and never more than 2 m/s off what the ring's turning says.)
                if (s.BlockedT <= 0f)
                {
                    s.Res = Vector3.Lerp(s.Res, sample, 1f - Mathf.Exp(-dt / 0.5f));
                    s.Res = Vector3.ClampMagnitude(s.Res, Math.Min(Math.Abs(wr) + 1.5f, 2f));
                }
            }
            else if (ri != s.LastRing) s.Res *= 0.3f;                              // a new ring: mostly a new guess
            Vector3 carry = pred + s.Res;
            if (s.LastT > 0f && t - s.LastT > 0.001f && t - s.LastT < dt * 3f)
            {
                s.VsMeas = Mathf.Lerp(s.VsMeas, Vector3.Dot(p - s.LastPos, _roU) / (t - s.LastT), 0.4f);
                s.VtMeas = Mathf.Lerp(s.VtMeas, Vector3.Dot(p - s.LastPos, _roSide) / (t - s.LastT), 0.4f);
            }
            float carryT = Vector3.Dot(carry, _roSide), carryS = Vector3.Dot(carry, _roU);
            float up = ring.Omega > 0f ? -1f : 1f;                                 // which way along _roSide is up-ring (where things come from)
            float arcPerDeg = rad * Mathf.Deg2Rad;

            // ---- a jump under way ----
            if (s.Jump == 3)
            {
                s.Doing = "in the air";
                if (air) s.AirSeen = true;
                if ((s.AirSeen && s.GroundTicks >= 3) || t - s.JumpT > 1.6f) { s.Jump = 0; s.Running = false; s.NextPlan = t; if (under == 0 || RoStandable(under)) _roJumpsOk++; s.NextWander = t; s.WanderOther = true; }
            }
            if (s.Jump == 1 || s.Jump == 2)
            {
                int n = ring.Next[lane, bin];
                float dist = n * arcPerDeg;
                float vrel = s.Jump == 2 ? V : Math.Abs(wr);
                if (n >= 400 || (n > 0 && dist / Math.Max(Math.Abs(wr), 0.5f) > 4f)) { s.Jump = 0; s.Running = false; s.NextPlan = t; }   // gone past, or not coming after all
                else
                {
                    float trigger = vrel * s.JumpLead + 0.55f + vrel * 0.06f + s.Sloppy * vrel * ((float)_rng.NextDouble() * 2f - 1f);
                    // a running jump: stand until it's close, then 0.4 s of run-up straight at it
                    s.Running = s.Jump == 2 && dist <= V * (s.JumpLead + (s.JumpLong ? 0.9f : 0.45f)) + 0.55f;
                    s.Doing = s.Running ? "running at it" : "waiting to jump";
                    if (!air && dist <= trigger && (s.Jump == 1 || s.Running))
                    {
                        b.JumpUntil = now + 0.2f; s.JumpRun = s.Jump == 2; s.Jump = 3; s.JumpT = t; s.AirSeen = false; s.GroundTicks = 0; s.Jumps++; _roJumps++;
                        if (_roJumpLogs++ < 12)
                            RoLog($"[rollout] bot {b.NetId} jumps {(s.JumpHole ? "a hole" : s.JumpLedge ? "onto a ledge" : s.JumpSpan <= 1.6f ? "a bar" : "a block")} {s.JumpSpan:0.0} m long on ring {ri} ({(vrel == V ? "running" : "standing")}, it's {dist:0.0} m off, coming at {vrel:0.0} m/s{(vrel == V ? $"; really running {(s.VtMeas - carryT) * up:0.0} m/s against the ring" : "")}{(s.JumpLong ? ", a long one: nothing else left" : "")})");
                    }
                }
            }

            // ---- where to stand (14 Nov, rewritten) ----
            // Planned through time (RoRoute): for the next 12 s, which places along the drum stay clear of anything that
            // can't be jumped, and which of those can be run between in time. It follows the route that lasts longest,
            // with the most time to spare, heading for where it would like to be. Short holes coming at it get jumped.
            bool onBlock = !air && RoStandable(under);
            float tHere = RoTimeToHaz(ring, lane, phi, 0f, onBlock);
            float bigHere = RoTimeToBig(ring, lane, phi, 0f);
            if (s.Jump == 0)
            {
                bool coming = tHere < s.Look || bigHere < s.Look + 1.5f;
                if (coming && s.NoticeAt < 0f)
                {
                    // seen it: a moment to react (now and then a long one)
                    _roNotices++;
                    float prog = Round.EndTime > Round.GoTime ? Mathf.Clamp01((now - Round.GoTime) / (Round.EndTime - Round.GoTime)) : 0f;
                    s.Late = _rng.NextDouble() < RoMiss * (0.6f + 0.9f * prog);
                    if (s.Late) _roMisses++;
                    // (late: looks up when it's a few tenths of a second away, and 6 times in 10 doesn't think to jump)
                    s.NoticeAt = s.Late ? t + Math.Max(s.React, Math.Min(tHere, bigHere) - (0.15f + (float)_rng.NextDouble() * 0.35f)) : t + s.React;
                    s.NoJump = s.Late && _rng.NextDouble() < 0.6;
                    s.LastHazAt = t;
                }
                if (!coming) { s.NoticeAt = -1f; s.Late = false; s.NoJump = false; }

                // somewhere it would like to be: at the start it wanders all over (other rings too), later now and then
                if (float.IsNaN(s.Want)) s.Want = sp;
                if (t >= s.NextWander)
                {
                    // (15 Nov: keep moving: over to other rings, and on each one walking into its spin, not just sitting
                    // on the top.) Mostly a neighbouring ring (always after a jump), somewhere along its middle; and a new spot
                    // 1-13 degrees up-ring, so it walks into the spin (neighbours spin opposite ways: switching crosses the top).
                    bool roam = now < s.RoamUntil;
                    s.NextWander = t + (roam ? 2f + (float)_rng.NextDouble() * 2f : 2f + (float)_rng.NextDouble() * 3f);
                    int cur = RoRingAt(sp);
                    if (_ro.Count > 1 && (s.WanderOther || roam || _rng.NextDouble() < 0.65))
                    {
                        // (23 Nov: at the start they just stayed on their own ring at a slow speed: while roaming, always
                        // to another ring, a third of the time two over)
                        int hop = 1;   // (two over: across a whole ring it never checked, 23 Nov)
                        int nr = cur + (_rng.NextDouble() < 0.5 ? -hop : hop);
                        if (nr < 0) nr = cur + hop; if (nr >= _ro.Count) nr = cur - hop;
                        if (nr < 0) nr = 1; if (nr >= _ro.Count) nr = _ro.Count - 2;
                        var R = _ro[nr];
                        // (of three spots along it, the one with fewest beans on it or heading for it: 23 Nov, "packs")
                        float bestW = float.NaN, fewest = float.MaxValue, prefPhi = (R.Omega > 0f ? -1f : 1f) * s.HomeMag;
                        for (int c = 0; c < 3; c++)
                        {
                            // (its near half: 23 Nov, bots that went right across to a ring's far side, the end ring above all,
                            // had nowhere to go when the next gap came)
                            float half = Math.Max(1f, (R.S1 - R.S0) * 0.5f - 2f);
                            float w = nr > cur ? R.S0 + 2f + (float)_rng.NextDouble() * half : R.S1 - 2f - (float)_rng.NextDouble() * half;
                            float cr = RoCrowdAt(b.NetId, w, prefPhi, t);
                            if (cr < fewest) { fewest = cr; bestW = w; }
                        }
                        s.Want = bestW;
                        RoClaim(bestW, prefPhi, t + 3f);
                    }
                    else
                    {
                        float jumpTo = (3f + (float)_rng.NextDouble() * 7f) * (_rng.NextDouble() < 0.5 ? -1f : 1f);
                        s.Want = Mathf.Clamp(sp + jumpTo, _ro[0].S0 + 1.5f, _ro[_ro.Count - 1].S1 - 1.5f);
                    }
                    s.WanderOther = false;
                    s.HomeMag = RoRandMag();
                }
                // (not paying attention: no new route till it notices)
                bool attentive = !coming || t >= s.NoticeAt;
                if (attentive && !air && t >= s.NextPlan)
                {
                    s.NextPlan = t + 0.25f;
                    s.Roaming = now < s.RoamUntil;
                    RoRoute2(b, s, sp, phi, rad, t, V);
                    // (23 Nov: barely any bots switched rings. The route weighs where it'd like to be against the crowd and
                    // what's coming a metre at a time, and staying put nearly always won. At the start nothing has come round to the
                    // top yet (every ring is clear for the first 50-odd degrees either side): roaming then, it runs straight for its
                    // pick on the other ring as long as nothing's coming at it for a good while (the check at the next ring's edge
                    // still holds it back from a hole there). Later on it's the route again, which switches when it needs to.)
                    // (2nd try, 23 Nov: beans walked up to a gap and just fell into it, and half of that round's
                    // falls were in the first 10 s: they ran flat out along the drum, two rings over, checking only where they
                    // started and where they were going, and slid down the side as they ran. Now: one ring over (the wander),
                    // only while near its spot round the drum, every metre of the way clear when it gets there and for 1.5 s
                    // after, and at 60% pace so it can still hold its place round the drum.)
                    float prefNow = (ring.Omega > 0f ? -1f : 1f) * s.HomeMag;
                    if (s.Roaming && !float.IsNaN(s.Want) && s.Surv >= RoH - 0.5f && tHere > 4f && bigHere > 6f
                        && Math.Abs(phi - prefNow) < 8f && RoRoamClear(sp, s.Want, phi, 0.6f * V))
                    { s.TS = s.Want; s.Pace = Math.Sign(s.Want - sp) * 0.6f * V; s.PaceUntil = t + 0.3f; }
                }
                // ---- off this ring, now, before a gap too long to jump sweeps right across it (23 Nov) ----
                // (Seven bots or so fell all together. The log: their route said 12 s to spare, and a quarter of a
                // second later 2 s and no way out. They were counting on stepping onto the next ring at the very last moment,
                // all of them at once, and it never opened. People see a gap like that coming and go to the next ring early.)
                // When the route's own spot gets hit by something it can't jump within 3.5 s, and nowhere on this ring it could
                // get to in time lasts much longer, it goes to whichever next ring is clear where it'd step on (for the first
                // 1.2 s there, and 3 s with nothing it can't jump), straight away, at full tilt.
                if (attentive && !air && s.Jump == 0 && t >= s.EvacCheckT && t >= s.StuckUntil)
                {
                    s.EvacCheckT = t + 0.25f;
                    if (bigHere < s.EvacLead && bigHere > 0.3f) RoEvacuate(b, s, sp, phi, ri, ring, V, bigHere, t, true);
                    // (23 Nov: rather switch rings than jump: a hole it'd have to jump, coming: the next
                    // ring if it can get onto it in time and it's clear there; the jump is what's left if not)
                    else if (tHere < s.EvacLead - 0.7f && tHere > 0.5f) RoEvacuate(b, s, sp, phi, ri, ring, V, tHere, t, false);
                }
                bool moving = Math.Abs(s.TS - sp) > 0.8f;
                // Short holes reaching where we stand: jump them (unless we're getting off this bit in time).
                if (s.Jump == 0 && !s.NoJump && !air && s.NoticeAt >= 0f && t >= s.NoticeAt && tHere < 1.6f && t >= s.NextJumpTry)
                {
                    s.NextJumpTry = t + 0.05f;
                    // (15 Nov: whether it's getting out of the way went by the route's target, which changes every quarter
                    // second, so a bot could be "escaping" one moment and standing still the next with the hole on it. Now
                    // by where it's really going: its own sideways speed, and whether that spot is clear when it gets there.)
                    float sThen = sp + s.VsMeas * Math.Max(tHere, 0.1f);
                    bool escaping = Math.Abs(s.VsMeas) > 1.5f && RoTimeToHazAt(sThen, phi, 0f, onBlock) > tHere + 0.6f;
                    if (!escaping) { RoPlanJump(b, s, phi, rad, lane, ring, V); if (s.Jump != 0) { s.TS = sp; s.TPhi = phi; s.PaceUntil = -1f; s.RouteUntil = -1f; } else s.NextJumpTry = t + 0.15f; }
                }
                if (s.Jump == 0)
                    s.Doing = coming && t < s.NoticeAt ? (s.Late ? "hasn't noticed" : "reacting")
                            : moving ? (s.Surv < RoH - 0.5f ? "getting out of the way" : now < s.RoamUntil ? "roaming" : "moving")
                            : s.Surv < RoH - 0.5f ? "nowhere better" : onBlock ? "riding a block" : "standing";
            }
            // where round the drum: its usual bit up-ring of the top of the ring it's on (or going to), unless what's coming
            // gets there sooner than where it is
            if (s.Jump == 0)
            {
                var tr = _ro[RoRingAt(s.TS)]; int tl = tr.LaneOf(s.TS);
                float pref = (tr.Omega > 0f ? -1f : 1f) * s.HomeMag;
                // (15 Nov: five bots held at 55 degrees round because the top was "worse", and slid off. A bean can't stay
                // that far down: past 12 degrees it always heads back up.)
                s.TPhi = Math.Abs(phi) > 12f || RoTimeToBig(tr, tl, pref, 0f) >= RoTimeToBig(tr, tl, phi, 0f) - 0.3f ? pref : phi;
                if (t < s.RouteUntil) s.TPhi = s.RouteTPhi;                         // (the route says where round the drum, now)
            }

            // ---- the stick ----
            float es = s.TS - sp, earc = Mathf.DeltaAngle(phi, s.TPhi) * Mathf.Deg2Rad * rad;
            float vLat = 0.9f * V;
            // (15 Nov: going round the drum to its spot used to be up to 0.9 of the stick, so when the route needed it to step
            // sideways out of a wall's way, there was nothing left and it got hit. Round the drum is unhurried now: 3 m/s,
            // under 1 while the route is moving it sideways; more only when it's far down the side.)
            bool latBusy = (t < s.PaceUntil && Math.Abs(s.Pace) > 2f) || s.Surv < RoH - 0.5f || t < s.StuckUntil;
            // (15 Nov: but below its spot it's being carried towards the side: climbing back can't wait. Full strength.)
            float below = -Mathf.DeltaAngle(s.TPhi, phi) * up;                    // degrees down-ring of its spot
            float approach = below > 2f || Math.Abs(phi) > 15f ? 0.9f * V : latBusy ? 0.8f : 3f;
            float vS = Mathf.Clamp(2.5f * es, -vLat, vLat), vT = Mathf.Clamp(1.8f * earc, -approach, approach);
            // (the route's timing matters: keep its pace, along the drum and round it. 15 Nov: a pace near 0 used to be ignored
            // and the bot headed straight for where the route would be in 1.2 s: when the route was "wait here 3 steps for the
            // hole to pass, then go", it walked into the hole. Waiting is part of the route too.)
            if (t < s.PaceUntil) vS = Mathf.Clamp(s.Pace, -vLat, vLat);
            if (t < s.RouteUntil) vT = Mathf.Clamp(1.3f * s.TPace, -0.9f * V, 0.9f * V);
            // (not through each other: ease away from a bean right next to us)
            if (!air)
                for (int c = 0; c < _crowdPos.Count; c++)
                {
                    if (_crowdId[c] == b.NetId) continue;
                    Vector3 dd = p - _crowdPos[c]; dd.y = 0f;
                    float dist = dd.magnitude;
                    if (dist > 0.01f && dist < 1.0f) { vS += Vector3.Dot(dd, _roU) / dist * (1.0f - dist) * 3f; vT += Vector3.Dot(dd, _roSide) / dist * (1.0f - dist) * 2f; }
                }
            // Never step onto a bit of drum that has a hole or a block on it now or in a moment (11 Nov: bots changing ring
            // walked straight into a pit; they get there later than planned). Wait at the edge till it's gone past.
            // a gap on the way across: take off at its edge (and go full tilt at it, so we carry over)
            if (!float.IsNaN(s.GapAt))
            {
                float gd = Math.Sign(es);
                if (s.Jump != 0 || Math.Abs(es) < 0.4f) s.GapAt = float.NaN;
                else if (!air)
                {
                    vS = gd * 0.95f * V;
                    if (Math.Abs(phi) > 22f) s.GapAt = float.NaN;
                    else if (gd * (sp - s.GapAt) >= -0.15f)
                    {
                        b.JumpUntil = now + 0.2f; s.Jump = 3; s.JumpRun = false; s.JumpT = t; s.AirSeen = false; s.GroundTicks = 0; s.GapDir = gd; s.GapEnd = s.PlanGapEnd;
                        s.Jumps++; s.GapJumps++; _roJumps++; _roGapJumps++;
                        if (_roGapLogs++ < 12) RoLog($"[rollout] bot {b.NetId} jumps across a gap at {s.GapAt:0.0} m along (going to {s.TS:0.0}), ring {ri}, {phi:0} degrees round");
                        s.GapAt = float.NaN;
                    }
                }
            }
            // (14 Nov: full tilt all the way to the target overshot narrow strips. Full tilt till past the gap, then brake.)
            if (s.GapDir != 0f)
            {
                bool past = !float.IsNaN(s.GapEnd) && s.GapDir * (sp - s.GapEnd) >= 0f;
                if (s.Jump == 3 && !past && Math.Abs(es) > 0.5f) vS = s.GapDir * 0.95f * V;
                else { s.GapDir = 0f; if (Math.Abs(es) < 2f) vS = Mathf.Clamp(es * 4f, -0.6f * V, 0.6f * V); }
            }
            bool holding = false;
            if (!air && s.Jump == 0 && Math.Abs(es) > 0.05f && float.IsNaN(s.GapAt))
            {
                float dir = Math.Sign(es);
                float ahead = Math.Min(Math.Abs(es), 1.4f);
                for (float k = 0.35f; k <= ahead + 0.01f; k += 0.35f)
                {
                    float sA = sp + dir * k;
                    int ra = RoRingAt(sA); var rA = _ro[ra]; int la = rA.LaneOf(sA);
                    if (ra == ri && la == lane) continue;
                    bool blockedA = false;
                    // (onto another ring: clear there for the first 1.2 s on it too, the route's RoSmSoon)
                    float tEnd = k / Math.Max(1f, V) + (ra != ri ? RoNewRingSteps * RoDT : 0.12f);
                    for (float tt = 0f; tt <= tEnd + 0.001f && !blockedA; tt += 0.06f) blockedA = RoStepBlockedAt(rA, la, phi, tt);
                    if (tHere > 0.9f && blockedA && !(onBlock && ra == ri) && !(s.Escaping && t < s.StuckUntil))
                    {
                        if (dir * vS > 0f) vS = -dir * 0.5f;
                        holding = true; if (!s.Holding) { s.Holds++; _roHolds++; }
                        s.Doing = "waiting at the edge";
                        if (s.NextPlan > t + 0.15f) s.NextPlan = t + 0.15f;
                        break;
                    }
                }
            }
            s.Holding = holding;
            // (15 Nov: a bumper pole's margin on the map made a bot "against a wall" while touching nothing, and the wall
            // rule had it ride the ring off the side. Only when it's really being dragged: a wall right there AND it's
            // slipping below its spot.)
            // (15 Nov: by the time they'd slipped 3 degrees the escape to the next ring started too late. Touching it, i.e.
            // pushing and not getting anywhere, is enough.)
            bool wallHere = !air && s.Jump == 0 && RoAgainstWall(ring, sp, phi);
            bool walled = wallHere && (below > 3f || s.BlockedT > 0.08f);
            if (walled)
            {
                // to the nearest safe floor beside it (sideways first, below)
                if ((!s.Walled || t > s.StuckUntil) && t >= s.WallRecheck)
                {
                    float target = RoSafeGround(sp, phi, out float far);
                    if (!float.IsNaN(target))
                    {
                        float side = Math.Sign(target - sp); if (side == 0f) side = 1f;
                        s.TS = Mathf.Clamp(target, _ro[0].S0 + 1f, _ro[_ro.Count - 1].S1 - 1f);
                        s.StuckPace = side * 0.95f * V; s.StuckUntil = t + Math.Max(0.4f, far / (0.75f * V) + 0.2f); s.NextPlan = s.StuckUntil + 0.1f;
                        if (_roWallLogs++ < 8) RoLog($"[rollout] bot {b.NetId} is against a wall at {sp:0.0} m along ({phi:0} degrees round): safe floor {far:0.0} m {(side > 0 ? "+" : "-")}, going there");
                    }
                    else
                    {
                        // nowhere safe beside it yet: carry on as normal (holding on), look again in a moment
                        s.WallRecheck = t + 0.25f;
                        if (_roWallLogs++ < 8) RoLog($"[rollout] bot {b.NetId} is against a wall at {sp:0.0} m along ({phi:0} degrees round): no safe floor beside it yet");
                    }
                }
                s.Doing = "against a wall";
                if (!s.Walled) _roWalls++;
            }
            s.Walled = walled;
            // Stuck: well off where it wants to be round the drum, trying to get there, and not getting any closer in half a
            // second. Something not on the map is in the way (a pole, a lip): put it on the map, step round it.
            if (!air && s.Jump == 0 && t >= s.StuckCheckT)
            {
                // (how far down-ring of where it wants to be: being carried off is the danger; up-ring sorts itself out)
                float err = -Mathf.DeltaAngle(s.TPhi, phi) * up;
                bool marked = false;
                if (s.StuckErr >= 0f && err > 8f && err > s.StuckErr - 1.0f && t > s.StuckUntil)
                {
                    float endAt = RoSafeGround(sp, phi, out float far);
                    if (float.IsNaN(endAt)) { endAt = RoWallEnd(sp, phi, out far, true); }
                    float side = far < 50f ? Math.Sign(endAt - sp) : RoFreeSide(ring, lane, phi, sp, s);
                    if (side == 0f) side = 1f;
                    if (side == 0f) side = _rng.NextDouble() < 0.5 ? -1f : 1f;
                    float go = Mathf.Clamp(far, 1.8f, 6f);
                    s.TS = Mathf.Clamp(sp + side * go, _ro[0].S0 + 1f, _ro[_ro.Count - 1].S1 - 1f);
                    s.StuckPace = side * 0.85f * V; s.StuckUntil = t + Math.Max(0.5f, go / (0.75f * V) + 0.2f); s.NextPlan = s.StuckUntil + 0.1f;
                    s.Stucks++; _roStucks++;
                    if (_roStuckLogs++ < 10) RoLog($"[rollout] bot {b.NetId} is stuck {err:0} degrees off where it wants to be (ring {ri}, {sp:0.0} m along, {phi:0} degrees round): " +
                                                              $"stepping {(side > 0 ? "+" : "-")}{go:0.0} m round it");
                    s.StuckErr = -1f;
                }
                else s.StuckErr = err;
                s.StuckCheckT = t + 1.0f;
            }
            if (t < s.StuckUntil) vS = Mathf.Clamp(s.StuckPace, -vLat, vLat);
            // (15 Nov: after a running jump it landed past the hole, and its pull back towards its spot near the top walked it
            // straight back into that hole as the ring carried it away. Never step down-ring, on the ring, towards a hole or a
            // wall just behind: ride with the ring instead, which never gets any closer to it.)
            if (!air && s.Jump == 0 && (vT - carryT) * up < 0f)
            {
                int b0 = RoBin(phi - ring.Theta);
                for (int k = 1; k <= 7; k++)
                {
                    sbyte kk = ring.Kind[lane, ((b0 - ring.Step * k) % 360 + 360) % 360];
                    if (kk == 1 || kk == 3) { vT = carryT; if (s.Doing == "standing" || s.Doing == "moving") s.Doing = "letting the hole go"; break; }
                }
            }
            float relT = (vT - carryT) / V, relS = (vS - carryS) / V;
            bool runJump = s.Running || (s.Jump == 3 && s.JumpRun);
            if (runJump) { relT = up; relS = 0f; }                                 // running up-ring at it (and through the air): all of the stick, nothing sideways
            // staying on top comes first: what's left of the stick goes along the drum (except while stepping round
            // something: then sideways first, or it never gets round)
            if (t >= s.StuckUntil) s.Escaping = false;
            if (t < s.StuckUntil && !air && !runJump && (s.Walled || s.Escaping || below < 6f))
            {
                relS = Mathf.Clamp(relS, -0.9f, 0.9f);
                float roomT = Mathf.Sqrt(Math.Max(0f, 1f - relS * relS));
                relT = Mathf.Clamp(relT, -roomT, roomT);
            }
            else
            {
                // (while the route is moving it sideways, keep at least half the stick for that)
                float capT = latBusy && Math.Abs(relS) > 0.2f && !runJump ? 0.85f : 1f;   // (15 Nov: not during a running jump: they came up short)
                relT = Mathf.Clamp(relT, -capT, capT);
                float room = Mathf.Sqrt(Math.Max(0f, 1f - relT * relT));
                relS = Mathf.Clamp(relS, -room, room);
            }
            move = _roSide * relT + _roU * relS; move.y = 0f;
            if (!air && below > 6f && _roTraceLogs < 60 && t >= s.TraceT)
            {
                s.TraceT = t + 0.3f; _roTraceLogs++;
                Vector3 vmw = s.LastT > 0f && t - s.LastT > 0.001f ? (p - s.LastPos) / (t - s.LastT) : Vector3.zero;
                RoLog($"[rollout] trace bot {b.NetId}: ring {ri} {sp:0.0} m, {phi:0.0} deg (spot {s.TPhi:0.0}, {below:0} below), stick round {relT:+0.00;-0.00} along {relS:+0.00;-0.00}; " +
                                $"moving round {Vector3.Dot(vmw, _roSide):+0.0;-0.0} m/s along {Vector3.Dot(vmw, _roU):+0.0;-0.0}; ring carry {Vector3.Dot(pred, _roSide):+0.0;-0.0} (+{Vector3.Dot(s.Res, _roSide):+0.0;-0.0} learnt); " +
                                $"{s.Doing}, under {under}, walled {s.Walled}");
            }
            // Blocked: pushing hard towards the top (up-ring) and hardly moving against the ring for 0.3 s. Something low
            // the map can't see is in the way (the thin cross-beams between panels): hop it, running.
            if (!air && s.Jump == 0 && s.LastT > 0f && t - s.LastT > 0.001f && t - s.LastT < dt * 3f)
            {
                Vector3 vmB = (p - s.LastPos) / (t - s.LastT);
                float relUp = (Vector3.Dot(vmB, _roSide) - Vector3.Dot(pred, _roSide)) * up;   // m/s up-ring against the ring
                if (s.LastRelT * up > 0.6f && relUp < 1.0f) s.BlockedT += t - s.LastT; else s.BlockedT = 0f;
                if (s.BlockedT > 0.3f && !s.Probed && _roProbeLogs < 10)
                {
                    // what is it? short rays straight ahead (up-ring), at knee, waist and head height
                    s.Probed = true; _roProbeLogs++;
                    var hits = new List<string>();
                    Vector3 fwd = _roSide * up; fwd.y = 0f; fwd.Normalize();
                    foreach (float hgt in new[] { 0.25f, 0.6f, 1.0f, 1.6f })
                    {
                        Vector3 o = p + Vector3.up * hgt + fwd * 0.3f;
                        if (Physics.Raycast(o, fwd, out RaycastHit hit, 1.5f, -1, QueryTriggerInteraction.Ignore) && hit.collider != null)
                        {
                            string nm = "?"; try { nm = hit.collider.gameObject.name; var par = hit.collider.transform.parent; if (par != null) nm = par.gameObject.name + "/" + nm; } catch { }
                            hits.Add($"{hgt:0.00} m up: {nm} at {hit.distance + 0.3f:0.0} m{(_roCol.ContainsKey(hit.collider.GetInstanceID()) ? " (ring)" : "")}");
                        }
                        else hits.Add($"{hgt:0.00} m up: nothing");
                    }
                    RoLog($"[rollout] bot {b.NetId} blocked on ring {ri} at {sp:0.0} m, {phi:0} degrees round (map says {(under == 0 ? "floor" : under.ToString())} here, height {ring.H[lane, bin]:0.00}): " + string.Join("; ", hits));
                }
                // (15 Nov: on the yellow rings a hop didn't get them past whatever it is: 33 hops, then off the side.) A hop
                // that didn't help (blocked again within a second of it): go round it like a wall instead, to safe floor.
                if (s.BlockedT > 0.3f && !s.NoJump && !wallHere && (s.HopFails > 0 || t - s.LastHopT < 1.5f))
                {
                    s.HopFails++;
                    float target = RoSafeGround(sp, phi, out float far);
                    if (float.IsNaN(target)) { target = sp + RoFreeSide(ring, lane, phi, sp, s) * 3f; far = 3f; }
                    float side = Math.Sign(target - sp); if (side == 0f) side = 1f;
                    s.TS = Mathf.Clamp(target, _ro[0].S0 + 1f, _ro[_ro.Count - 1].S1 - 1f);
                    s.StuckPace = side * 0.95f * V; s.StuckUntil = t + Math.Max(0.4f, far / (0.75f * V) + 0.2f); s.NextPlan = s.StuckUntil + 0.1f;
                    s.BlockedT = 0f; s.Escaping = true;
                    if (_roHopLogs++ < 12) RoLog($"[rollout] bot {b.NetId} is still blocked after hopping (ring {ri}, {sp:0.0} m along, {phi:0} degrees round): going round, {far:0.0} m {(side > 0 ? "+" : "-")}");
                }
                else if (s.BlockedT > 0.3f && !s.NoJump && !wallHere)
                {
                    b.JumpUntil = now + 0.2f; s.Jump = 3; s.JumpRun = true; s.JumpT = t; s.AirSeen = false; s.GroundTicks = 0;
                    s.Jumps++; s.Hops++; _roJumps++; _roHops++; s.BlockedT = 0f; s.LastHopT = t;
                    if (_roHopLogs++ < 12) RoLog($"[rollout] bot {b.NetId} is blocked by something low (ring {ri}, {sp:0.0} m along, {phi:0} degrees round, {relUp:0.0} m/s against the ring at full stick): hopping it");
                }
                if (s.BlockedT == 0f && t - s.LastHopT > 3f) s.HopFails = 0;
            }
            else if (air) s.BlockedT = 0f;
            s.LastRelT = relT;
            if (!air) { s.LastCmd = move; }
            s.LastPos = p; s.LastT = t; s.LastRing = ri; s.WasAir = air;
            RoLog(now, t);
            Apply();

            void Apply()
            {
                if (move.sqrMagnitude > 1f) move.Normalize();
                if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
                if (jump != null) jump.isRequested = now < b.JumpUntil;
                if (dive != null) dive.isRequested = now < b.DiveUntil;
            }
        }


        // ---------------------------------------------------------------- the route, round the drum too (15 Nov)
        //
        // (15 Nov: they bunched up and the whole group dropped at once: 11 "nowhere better" on one ring within a second.
        // The route only moved them along the drum, at whatever angle round it they were; and spreading out only broke exact
        // ties, so they all went for the same few safe places.) Now places along the drum (a metre apart) AND round it (2
        // degrees apart, 14 either side of the top), steps of 0.2 s over 12 s; a bot can move a step either way, or both.
        // One table for every bot. Stepping onto a hole (or low block) is never allowed, a hole coming at you is (jump it).
        private const int RoNJ = 15; private const float RoPhi0 = -14f, RoDPhi = 2f;
        private sealed class RoTab2 { public float T = -99f; public float[,,] V, VS; public bool[,,] Safe, SafeX, Sm; public bool[] Edge; public int[,] RingOf, LaneOf; }
        private static RoTab2 _roTab2;
        private static bool[][,] _roBigDil, _roSmDil;     // per ring: [lane, degree], dilated round by how far it turns in 0.15 s
        // (a second, stricter look: 0.6 s either side. A way through that's only open in the loose one is a gap between two
        // things that the next look, a tenth of a second on, may not see at all; in the sim, bots followed such ways and got
        // shut in. A bot goes by both: (loose + strict) / 2.)
        private static bool[][,] _roBigDilX;
        private const float RoStrictT = 0.6f;               // (sim, 6 rounds: 0.35 s -> 1.8 falls a round, 0.6 s -> 0.5)
        private static int _roTab2Builds; private static double _roTab2Ms;
        private static int[] _roDilKey;
        private static bool[,,] _roFeas;                    // per ring: can a bean make this step (di, dj) against the floor's speed

        private static void RoDilate(float t)
        {
            if (_roBigDil == null || _roBigDil.Length != _ro.Count) { _roBigDil = new bool[_ro.Count][,]; _roSmDil = new bool[_ro.Count][,]; _roBigDilX = new bool[_ro.Count][,]; _roDilKey = new int[_ro.Count]; }
            for (int q = 0; q < _ro.Count; q++)
            {
                var r = _ro[q];
                if (_roBigDil[q] == null || _roBigDil[q].GetLength(0) != r.Lanes) { _roBigDil[q] = new bool[r.Lanes, 360]; _roSmDil[q] = new bool[r.Lanes, 360]; _roBigDilX[q] = new bool[r.Lanes, 360]; _roDilKey[q] = 0; }
                int db = Mathf.CeilToInt(Math.Abs(r.Omega) * 0.15f), ds = Mathf.CeilToInt(Math.Abs(r.Omega) * 0.1f) + 1;
                int dx = Mathf.CeilToInt(Math.Abs(r.Omega) * RoStrictT);
                int key = 1 + db * 100 + ds + dx * 10000;
                if (_roDilKey[q] == key) continue;
                _roDilKey[q] = key;
                for (int l = 0; l < r.Lanes; l++)
                    for (int d = 0; d < 360; d++)
                    {
                        bool big = false, sm = false, bigX = false;
                        for (int k = -db; k <= db && !big; k++) if (r.NextBig[l, ((d + k) % 360 + 360) % 360] == 0) big = true;
                        for (int k = -dx; k <= dx && !bigX; k++) if (r.NextBig[l, ((d + k) % 360 + 360) % 360] == 0) bigX = true;
                        _roBigDilX[q][l, d] = bigX;
                        for (int k = -ds; k <= ds && !sm; k++) { sbyte kk = r.Kind[l, ((d + k) % 360 + 360) % 360]; if (kk == 1 || kk == 2) sm = true; }
                        _roBigDil[q][l, d] = big; _roSmDil[q][l, d] = sm;
                    }
            }
        }

        private static RoTab2 RoTable2(float t, float Vrun)
        {
            if (_roNPos == 0)
            {
                _roPos0 = _ro[0].S0 + 0.5f;
                _roNPos = Math.Max(1, Mathf.FloorToInt(_ro[_ro.Count - 1].S1 - 0.5f - _roPos0) + 1);
            }
            var tb = _roTab2 ?? (_roTab2 = new RoTab2());
            int n = _roNPos;
            if (tb.V != null && t >= tb.T && t - tb.T < 0.1f && tb.V.GetLength(1) == n) return tb;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (tb.V == null || tb.V.GetLength(1) != n)
            {
                tb.V = new float[RoNS + 1, n, RoNJ]; tb.Safe = new bool[RoNS + 1, n, RoNJ]; tb.Sm = new bool[RoNS + 1, n, RoNJ];
                tb.VS = new float[RoNS + 1, n, RoNJ]; tb.SafeX = new bool[RoNS + 1, n, RoNJ];
                tb.Edge = new bool[n]; tb.RingOf = new int[n, 3]; tb.LaneOf = new int[n, 3];
                for (int i = 0; i < n; i++)
                {
                    float x = _roPos0 + i; bool e = false;
                    for (int q = 0; q < _ro.Count - 1; q++) if (Math.Abs(x - (_ro[q].S1 + _ro[q + 1].S0) * 0.5f) < 0.6f) e = true;
                    tb.Edge[i] = e;
                    for (int ee = 0; ee < 3; ee++)
                    {
                        float xe = Mathf.Clamp(x + (ee - 1) * 0.5f, _ro[0].S0 + 0.01f, _ro[_ro.Count - 1].S1 - 0.01f);
                        int q = RoRingAt(xe); tb.RingOf[i, ee] = q; tb.LaneOf[i, ee] = _ro[q].LaneOf(xe);
                    }
                }
            }
            tb.T = t;
            RoDilate(t);
            int nr = _ro.Count;
            var binOf = new int[nr, RoNJ];
            var fast = new bool[nr];
            for (int q = 0; q < nr; q++) fast[q] = Math.Abs(_ro[q].Omega) * Mathf.Deg2Rad * _ro[q].R > 0.85f * Vrun;
            // (a step round the drum against a ring's spin, or along and round at once, can be more than a bean can run)
            if (_roFeas == null || _roFeas.GetLength(0) != nr) _roFeas = new bool[nr, 3, 3];
            for (int q = 0; q < nr; q++)
                for (int di = -1; di <= 1; di++)
                    for (int dj = -1; dj <= 1; dj++)
                    {
                        float rel = (dj * RoDPhi / RoDT - _ro[q].Omega) * Mathf.Deg2Rad * _ro[q].R, lat = di / RoDT;
                        _roFeas[q, di + 1, dj + 1] = (di == 0 && dj == 0) || rel * rel + lat * lat <= 0.85f * 0.85f * Vrun * Vrun;
                    }
            for (int k = 0; k <= RoNS; k++)
            {
                float tt = k * RoDT;
                for (int q = 0; q < nr; q++)
                    for (int j = 0; j < RoNJ; j++) binOf[q, j] = RoBin(RoPhi0 + j * RoDPhi - _ro[q].Theta - _ro[q].Omega * tt);
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < RoNJ; j++)
                    {
                        bool safe = true, sm = false, safeX = true;
                        for (int ee = 0; ee < 3; ee++)
                        {
                            int q = tb.RingOf[i, ee], l = tb.LaneOf[i, ee], bb = binOf[q, j];
                            if (_roBigDil[q][l, bb] || (k > 0 && fast[q])) safe = false;
                            if (_roBigDilX[q][l, bb] || (k > 0 && fast[q])) safeX = false;
                            if (_roSmDil[q][l, bb]) sm = true;
                        }
                        tb.Safe[k, i, j] = safe; tb.SafeX[k, i, j] = safe && safeX; tb.Sm[k, i, j] = sm;
                    }
            }
            RoDP2(tb, tb.Safe, tb.V); RoDP2(tb, tb.SafeX, tb.VS);
            _roTab2Builds++; _roTab2Ms += sw.Elapsed.TotalMilliseconds;
            return tb;
        }

        private static void RoDP2(RoTab2 tb, bool[,,] safeT, float[,,] V)
        {
            int n = tb.Edge.Length;
            for (int i = 0; i < n; i++) for (int j = 0; j < RoNJ; j++) V[RoNS, i, j] = safeT[RoNS, i, j] ? RoH : RoNS * RoDT;
            for (int k = RoNS - 1; k >= 0; k--)
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < RoNJ; j++)
                    {
                        if (!safeT[k, i, j]) { V[k, i, j] = k * RoDT; continue; }
                        float best = (k + 1) * RoDT;
                        for (int di = -1; di <= 1; di++)
                        {
                            int ii = i + di; if (ii < 0 || ii >= n) continue;
                            if (tb.Edge[i] && di == 0) continue;                              // (no staying on a ring edge)
                            for (int dj = -1; dj <= 1; dj++)
                            {
                                int jj = j + dj; if (jj < 0 || jj >= RoNJ) continue;
                                bool stay = di == 0 && dj == 0;
                                if (!stay && (tb.Sm[k + 1, ii, jj] || tb.Sm[k, ii, jj])) continue;
                                if (di != 0 && tb.RingOf[ii, 1] != tb.RingOf[i, 1] && RoSmSoon(tb, k + 1, ii, jj)) continue;
                                if (!_roFeas[tb.RingOf[i, 1], di + 1, dj + 1] || !_roFeas[tb.RingOf[ii, 1], di + 1, dj + 1]) continue;
                                float v = V[k + 1, ii, jj]; if (v > best) best = v;
                            }
                        }
                        V[k, i, j] = best;
                    }
        }

        // Onto another ring (23 Nov: when switching they just fell in the gaps of the ring they were going to): the spot
        // it steps onto has to stay clear of holes and low blocks for a while after, not just the
        // step it gets there. It lands on that ring moving, the ring carries it its own way (a new carry to learn), and a
        // gap reaching it in that first second is one it's in no state to jump: 6 steps, 1.2 s.
        private const int RoNewRingSteps = 6;
        private static bool RoSmSoon(RoTab2 tb, int k, int i, int j)
        {
            // (and 2 degrees either side: 23 Nov, most bots that went came off right by a ring's edge, just after crossing it:
            // the new ring takes the bean its own way before it catches up with it)
            for (int c = 0; c < RoNewRingSteps && k + c <= RoNS; c++)
                for (int dj = -1; dj <= 1; dj++)
                {
                    int jj = j + dj; if (jj < 0 || jj >= RoNJ) continue;
                    if (tb.Sm[k + c, i, jj]) return true;
                }
            return false;
        }

        private static int RoSlack2(RoTab2 tb, int k, int i, int j)
        {
            int c = 0; float v = tb.V[k, i, j];
            while (k + c < RoNS && c < 6 && tb.V[k + c + 1, i, j] >= v - 0.01f) c++;
            return c;
        }

        private static void RoRoute2(Bot b, RoState s, float sp, float phi, float rad, float t, float V)
        {
            var tb = RoTable2(t, V);
            int n = _roNPos;
            int Idx(float x) => Mathf.Clamp(Mathf.RoundToInt(x - _roPos0), 0, n - 1);
            int Jdx(float f) => Mathf.Clamp(Mathf.RoundToInt((f - RoPhi0) / RoDPhi), 0, RoNJ - 1);
            int i0 = Idx(sp), j0 = Jdx(phi), want = Idx(s.Want);
            // beans about: spread out over the safe places
            var crowd = new int[n, RoNJ];
            for (int c = 0; c < _crowdPos.Count; c++)
            {
                if (_crowdId[c] == b.NetId) continue;
                RoCoords(_crowdPos[c], out float cs, out float cph, out _);
                int ci = Idx(cs), cj = Jdx(cph);
                for (int di = -2; di <= 2; di++) for (int dj = -2; dj <= 2; dj++)
                {
                    int ii = ci + di, jj = cj + dj; if (ii < 0 || ii >= n || jj < 0 || jj >= RoNJ) continue;
                    int ad = Math.Max(Math.Abs(di), Math.Abs(dj));
                    crowd[ii, jj] += ad == 0 ? 4 : ad == 1 ? 2 : 1;
                }
            }
            int pi = i0, pj = j0, pi2 = i0, pj2 = j0;
            for (int k = 0; k < 6; k++)
            {
                int bi = pi, bj = pj; float bv = float.MinValue; int bsl = -1; float bcost = float.MaxValue; bool bstay = false;
                for (int di = -1; di <= 1; di++)
                    for (int dj = -1; dj <= 1; dj++)
                    {
                        int ii = pi + di, jj = pj + dj;
                        if (ii < 0 || ii >= n || jj < 0 || jj >= RoNJ) continue;
                        bool stay = di == 0 && dj == 0;
                        if (!stay && (tb.Sm[k + 1, ii, jj] || tb.Sm[k, ii, jj])) continue;   // never step onto a hole
                        if (di != 0 && tb.RingOf[ii, 1] != tb.RingOf[pi, 1] && RoSmSoon(tb, k + 1, ii, jj)) continue;   // nor onto a ring with one about to come
                        if (tb.Edge[pi] && di == 0 && k < 5) continue;                       // nor stay on a ring edge
                        if (!_roFeas[tb.RingOf[pi, 1], di + 1, dj + 1] || !_roFeas[tb.RingOf[ii, 1], di + 1, dj + 1]) continue;
                        float v = Mathf.Round((tb.V[k + 1, ii, jj] + tb.VS[k + 1, ii, jj]) * 5f) / 10f;
                        int sl = RoSlack2(tb, k + 1, ii, jj);
                        // (lasting its own horizon is as good as lasting longer, and then room to stand still doesn't decide either:
                        // the crowd, where it wants to be and how soon a spot goes do)
                        float hz = Math.Min(s.Horizon, RoH - (k + 1) * RoDT);
                        float slPen = 0f;
                        if (v >= hz) { v = hz; slPen = (6 - sl) * 0.3f; sl = 0; }   // (lasting 11 s or more is as good as 12; room to stand still is then weighed with the rest)
                        // where it'd like to be: its spot round the drum (up-ring of the top of that ring), and along it
                        var rr = _ro[RoRingAt(_roPos0 + ii)];
                        float pref = (rr.Omega > 0f ? -1f : 1f) * s.HomeMag;
                        float cost = Math.Abs(ii - want) * (s.Roaming ? 0.6f : 0.25f) * s.WantW + Math.Abs(RoPhi0 + jj * RoDPhi - pref) * 0.15f + crowd[ii, jj] * s.CrowdW + (tb.Edge[ii] ? 1f : 0f);
                        // (23 Nov: a lot of them fell at the same time: 11 bots on one ring went through the same gap in a third of
                        // a second, as on 15 Nov. Every way that lasts the 12 s scores the same, so they stayed put on a ring that a
                        // gap too long to jump was about to sweep right across, counting on getting off it at the last moment, and
                        // all together they didn't. Now a spot that's going within 4 s if you stay on it costs more the sooner it
                        // goes: they move off in good time, while there's still room.)
                        int until = 0; while (until < s.LeaveSteps && k + 1 + until <= RoNS && tb.Safe[k + 1 + until, ii, jj]) until++;
                        if (until < s.LeaveSteps) cost += (s.LeaveSteps - until) * 0.25f;
                        // (and one where a hole it'd have to jump comes under it within 2 s: rather somewhere it needn't)
                        int untilSm = 0; while (untilSm < 10 && k + 1 + untilSm <= RoNS && !tb.Sm[k + 1 + untilSm, ii, jj]) untilSm++;
                        if (untilSm < 10) cost += (10 - untilSm) * 0.2f;
                        cost += slPen;
                        bool better = v > bv || (v == bv && (sl > bsl || (sl == bsl && (cost < bcost - 0.01f || (Math.Abs(cost - bcost) <= 0.01f && stay && !bstay)))));
                        if (better) { bi = ii; bj = jj; bv = v; bsl = sl; bcost = cost; bstay = stay; }
                    }
                pi = bi; pj = bj;
                if (k == 1) { pi2 = pi; pj2 = pj; }
            }
            s.TS = _roPos0 + pi;
            s.Pace = 1.4f * ((_roPos0 + pi2) - sp) / (2f * RoDT); s.PaceUntil = t + 0.3f;
            float phi2 = RoPhi0 + pj2 * RoDPhi;
            s.RouteTPhi = phi2;                     // (where it should be round the drum now-ish: 0.4 s on)
            float phi6 = RoPhi0 + pj * RoDPhi;
            s.TPace = Mathf.DeltaAngle(phi, phi2) * Mathf.Deg2Rad * rad / (2f * RoDT); s.RouteUntil = t + 0.35f;
            float was = s.Surv;
            s.Surv = tb.V[0, i0, j0];
            s.SurvX = tb.VS[0, i0, j0];
            { int h = s.HN++ % 12; s.HT[h] = t; s.HS[h] = sp; s.HP[h] = phi; s.HV[h] = s.Surv; s.HC[h] = RoRingAt(sp); }
            _roRoutes++;
            if (s.Surv < RoH - 0.5f && was >= RoH - 0.5f) _roTight++;
            s.PlanInfo = $"route from {sp:0.0} m at {phi:0} degrees round: lasts {s.Surv:0.0} s (of {RoH:0}; {s.SurvX:0.0} with room to spare), heading for {s.TS:0.0} m at {phi6:0} degrees, would like {s.Want:0.0} m";
        }

        // ---------------------------------------------------------------- the route (14 Nov)
        //
        // For one angle round the drum: places along it a metre apart, and steps of 0.2 s over the next 12 s. A place is
        // safe at a step if nothing that can't be jumped (a long hole, a wall) is under it then, give or take 0.15 s, and
        // its ring isn't turning faster than a bean can stand on. From each place and step, how long can a bean last
        // if it moves at most a metre a step (5 m/s: they really run 7-8 sideways, the rest is margin)? Worked out
        // backwards from the 12 s mark. Stepping sideways onto a hole of any size isn't allowed (you can only jump
        // what comes at you); standing still while a short one comes is. One table per 2 degrees, shared by every bot,
        // rebuilt every 0.1 s. In the stand-in on the real maps: from 11-19 of 20 off in the first minute to 1-7.
        private const float RoH = 12f, RoDT = 0.2f;
        private const int RoNS = 60;
        private sealed class RoTab { public float T = -99f; public float[,] V; public bool[,] Safe, Sm; public bool[] Edge; }
        private static readonly Dictionary<int, RoTab> _roTabs = new Dictionary<int, RoTab>();
        private static float _roPos0; private static int _roNPos;
        private static int _roRoutes, _roTight;

        private static bool RoStepBlockedAt(RoRing r, int l, float phi, float t)
        {
            int b = RoBin(phi - r.Theta - r.Omega * t);
            for (int dd = -1; dd <= 1; dd++) { sbyte k = r.Kind[l, ((b + dd) % 360 + 360) % 360]; if (k == 1 || k == 2) return true; }
            return false;
        }
        private static bool RoBigAt(RoRing r, int l, float phi, float t) => r.NextBig[l, RoBin(phi - r.Theta - r.Omega * t)] == 0;
        private static bool RoAnyAt(RoRing r, int l, float phi, float t) => r.Next[l, RoBin(phi - r.Theta - r.Omega * t)] == 0;

        // (15 Nov: going round the end of a wall took them straight into the next ring's gap.) The nearest place along
        // the drum, either way, that's real floor clear of the wall, with nothing unjumpable due there for a while, and no hole
        // on the way to it right now. NaN: none within 10 m.
        private static float RoSafeGround(float sp, float phi, out float far)
        {
            bool WallNear(float x)
            {
                var rr = _ro[RoRingAt(x)]; int l = rr.LaneOf(x), bb = RoBin(phi - rr.Theta);
                for (int dl = -1; dl <= 1; dl++)
                {
                    int ll = l + dl; if (ll < 0 || ll >= rr.Lanes) continue;
                    for (int dd = -2; dd <= 5; dd++) { sbyte kk = rr.Kind[ll, ((bb + rr.Step * dd) % 360 + 360) % 360]; if (kk == 3 || kk == 2) return true; }
                }
                return false;
            }
            bool HoleSoon(float x, float until)
            {
                var rr = _ro[RoRingAt(x)]; int l = rr.LaneOf(x);
                for (float tt = 0f; tt <= until + 0.001f; tt += 0.1f) if (RoStepBlockedAt(rr, l, phi, tt)) return true;
                return false;
            }
            float lo = _ro[0].S0 + 0.6f, hi = _ro[_ro.Count - 1].S1 - 0.6f;
            float best = float.NaN; far = 99f;
            for (int dir = -1; dir <= 1; dir += 2)
            {
                for (float k = 0.5f; k <= 10f; k += 0.5f)
                {
                    float x = sp + dir * k;
                    if (x < lo || x > hi) break;
                    if (HoleSoon(x, 0.15f + k / 7f)) break;                       // a hole on the way when we'd get there: not this way
                    var rr = _ro[RoRingAt(x)];
                    bool ok = !WallNear(x) && !WallNear(x + dir * 0.5f) && !HoleSoon(x, k / 7f + 1.2f)
                              && RoTimeToBig(rr, rr.LaneOf(x), phi, 0f) > k / 7f + 2f;
                    if (ok) { if (k < far) { far = k; best = x + dir * 0.4f; } break; }
                }
            }
            return best;
        }

        // where the wall in front of us ends along the drum (the nearer end, plus a metre), and how far that is
        private static float RoWallEnd(float sp, float phi, out float far, bool blocksToo = false)
        {
            bool WallAt(float x)
            {
                var rr = _ro[RoRingAt(x)]; int l = rr.LaneOf(x), bb = RoBin(phi - rr.Theta);
                for (int dd = -1; dd <= 4; dd++) { sbyte kk = rr.Kind[l, ((bb + rr.Step * dd) % 360 + 360) % 360]; if (kk == 3 || (blocksToo && kk == 2)) return true; }
                return false;
            }
            float lo = _ro[0].S0 + 0.5f, hi = _ro[_ro.Count - 1].S1 - 0.5f;
            float best = sp; far = 99f;
            for (int dir = -1; dir <= 1; dir += 2)
                for (float k = 0.5f; k <= 20f; k += 0.5f)
                {
                    float x = sp + dir * k;
                    if (x < lo || x > hi) break;
                    if (!WallAt(x) && !WallAt(x + dir * 0.5f))
                    {
                        if (k + 1f < far) { far = k + 1f; best = sp + dir * (k + 1f); }
                        break;
                    }
                }
            if (far > 50f) { far = 2f; best = sp + (_rng.NextDouble() < 0.5 ? -2f : 2f); }
            return best;
        }

        // which way along the drum is clear of walls right by us (towards where it wants to be if both are)
        private static float RoFreeSide(RoRing r, int lane, float phi, float sp, RoState s)
        {
            int b0 = RoBin(phi - r.Theta);
            int Wall(int dir)
            {
                int n = 0;
                for (int k = 1; k <= 4; k++)
                {
                    float x = sp + dir * k * 0.5f; var rr = _ro[RoRingAt(x)]; int l = rr.LaneOf(x), bb = RoBin(phi - rr.Theta);
                    for (int dd = -1; dd <= 3; dd++) if (rr.Kind[l, ((bb + rr.Step * dd) % 360 + 360) % 360] == 3) { n += 5 - k; break; }
                }
                return n;
            }
            int wl = Wall(-1), wr = Wall(1);
            if (wl != wr) return wl < wr ? -1f : 1f;
            float w = Math.Sign(s.Want - sp);
            return w != 0f ? w : (_rng.NextDouble() < 0.5 ? -1f : 1f);
        }

        // a hole (or a wall) at the world spot phi, at time t, under any part of the bean (0.5 m either side, any ring)
        private static bool RoLandingBad(Bot b, float phiLand, float t, RoRing own, float drift = 0f)
        {
            RoCoords(b.Agent.transform.position, out float sp, out _, out _);
            // (23 Nov: where it is now, and where its slide along the drum takes it while it's up: a bot on its way to the
            // next ring that jumped a hole on its own came down on the next one, in a gap there)
            for (int e = -1; e <= 4; e++)
            {
                float x0 = e <= 1 ? sp + e * 0.5f : sp + drift + (e - 3) * 0.5f;
                float x = Mathf.Clamp(x0, _ro[0].S0 + 0.01f, _ro[_ro.Count - 1].S1 - 0.01f);
                var rr = _ro[RoRingAt(x)];
                if (rr == own) continue;                                           // (its own ring is RoPlanJump's job, and that works: only a ring it's half over)
                int l = rr.LaneOf(x), bb = RoBin(phiLand - rr.Theta - rr.Omega * t);
                for (int dd = -3; dd <= 3; dd++) { sbyte k = rr.Kind[l, ((bb + dd) % 360 + 360) % 360]; if (k == 1 || k == 3) return true; }
            }
            return false;
        }

        private static RoTab RoTableFor(float phi, float t, float V)
        {
            int key = Mathf.RoundToInt(phi / 2f);
            if (!_roTabs.TryGetValue(key, out var tb)) _roTabs[key] = tb = new RoTab();
            if (tb.V != null && t >= tb.T && t - tb.T < 0.1f && tb.V.GetLength(1) == _roNPos) return tb;
            int n = _roNPos;
            if (tb.V == null || tb.V.GetLength(1) != n) { tb.V = new float[RoNS + 1, n]; tb.Safe = new bool[RoNS + 1, n]; tb.Sm = new bool[RoNS + 1, n]; tb.Edge = new bool[n]; }
            // (15 Nov: bots standing on the line between two rings jumped a hole on one and landed in the other's. Places
            // within 0.6 m of a ring edge are for passing through only: a route can cross them, never stop on them.)
            for (int i = 0; i < n; i++)
            {
                float x = _roPos0 + i; bool e = false;
                for (int q = 0; q < _ro.Count - 1; q++) if (Math.Abs(x - (_ro[q].S1 + _ro[q + 1].S0) * 0.5f) < 0.6f) e = true;
                tb.Edge[i] = e;
            }
            tb.T = t;
            float ph = key * 2f;
            var ringOf = new int[n]; var laneOf = new int[n];
            for (int i = 0; i < n; i++) { float x = _roPos0 + i; ringOf[i] = RoRingAt(x); laneOf[i] = _ro[ringOf[i]].LaneOf(x); }
            for (int k = 0; k <= RoNS; k++)
            {
                float tt = k * RoDT;
                for (int i = 0; i < n; i++)
                {
                    var r = _ro[ringOf[i]]; int l = laneOf[i];
                    bool tooFast = k > 0 && Math.Abs(r.Omega) * Mathf.Deg2Rad * r.R > 0.85f * V;
                    // (15 Nov: one point a metre used to stand for the whole metre. On the yellow ring's edge that point is
                    // the solid rim while the long opening runs right next to it: "safe", and the bean, a few tenths in,
                    // fell. Now the whole metre round the place has to be clear.)
                    bool safe = !tooFast;
                    for (int e = -1; e <= 1 && safe; e++)
                    {
                        float xe = Mathf.Clamp(_roPos0 + i + e * 0.5f, _ro[0].S0 + 0.01f, _ro[_ro.Count - 1].S1 - 0.01f);
                        var re = _ro[RoRingAt(xe)]; int le = re.LaneOf(xe);
                        if (RoBigAt(re, le, ph, tt) || RoBigAt(re, le, ph, Math.Max(0f, tt - 0.15f)) || RoBigAt(re, le, ph, tt + 0.15f)) safe = false;
                    }
                    tb.Safe[k, i] = safe;
                    // (15 Nov: places are a metre apart but lanes half a metre: a short hole in the lane between was
                    // missed and bots changing ring stepped into it. Look half a metre either side too.)
                    bool sm = false;
                    for (int e = -1; e <= 1 && !sm; e++)
                    {
                        float xe = _roPos0 + i + e * 0.5f; var re = _ro[RoRingAt(xe)]; int le = re.LaneOf(xe);
                        // (15 Nov: walls' 1 m margin used to count here too, so a bot beside a wall wasn't allowed to step away
                        // from it, and hugged it till it hit. Only holes and low blocks: walls are the safe table's job.)
                        sm = RoStepBlockedAt(re, le, ph, tt) || RoStepBlockedAt(re, le, ph, Math.Max(0f, tt - 0.1f)) || RoStepBlockedAt(re, le, ph, tt + 0.1f);
                    }
                    tb.Sm[k, i] = sm;
                }
            }
            for (int i = 0; i < n; i++) tb.V[RoNS, i] = tb.Safe[RoNS, i] ? RoH : RoNS * RoDT;
            for (int k = RoNS - 1; k >= 0; k--)
                for (int i = 0; i < n; i++)
                {
                    if (!tb.Safe[k, i]) { tb.V[k, i] = k * RoDT; continue; }
                    float best = tb.Edge[i] ? (k + 1) * RoDT : tb.V[k + 1, i];        // (no staying on a ring edge)
                    if (i > 0 && tb.V[k + 1, i - 1] > best && !tb.Sm[k + 1, i - 1] && !tb.Sm[k, i - 1]) best = tb.V[k + 1, i - 1];
                    if (i < n - 1 && tb.V[k + 1, i + 1] > best && !tb.Sm[k + 1, i + 1] && !tb.Sm[k, i + 1]) best = tb.V[k + 1, i + 1];
                    tb.V[k, i] = best;
                }
            return tb;
        }

        // how many steps it can stay at place j from step k and still do as well
        private static int RoSlack(RoTab tb, int k, int j)
        {
            int n = 0; float v = tb.V[k, j];
            while (k + n < RoNS && n < 6 && tb.V[k + n + 1, j] >= v - 0.01f) n++;
            return n;
        }

        private static void RoRoute(Bot b, RoState s, float sp, float phi, float rad, float t, float V)
        {
            if (_roNPos == 0)
            {
                _roPos0 = _ro[0].S0 + 0.5f;
                _roNPos = Math.Max(1, Mathf.FloorToInt(_ro[_ro.Count - 1].S1 - 0.5f - _roPos0) + 1);
            }
            var tb = RoTableFor(phi, t, V);
            int n = _roNPos;
            int Idx(float x) => Mathf.Clamp(Mathf.RoundToInt(x - _roPos0), 0, n - 1);
            int i0 = Idx(sp), want = Idx(s.Want);
            // beans near each place (at about our angle), so they spread out
            var crowd = new int[n];
            float arc = rad * Mathf.Deg2Rad;
            for (int c = 0; c < _crowdPos.Count; c++)
            {
                if (_crowdId[c] == b.NetId) continue;
                RoCoords(_crowdPos[c], out float cs, out float cph, out _);
                if (Math.Abs(Mathf.DeltaAngle(cph, phi)) * arc > 2.2f) continue;
                int ci = Idx(cs); crowd[ci]++;
            }
            int p = i0, p2 = i0;
            for (int k = 0; k < 6; k++)
            {
                int bestJ = p; float bv = float.MinValue; int bsl = -1, bcr = int.MaxValue, bd = int.MaxValue; bool bstay = true;
                for (int j = p - 1; j <= p + 1; j++)
                {
                    if (j < 0 || j >= n) continue;
                    if (j != p && (tb.Sm[k + 1, j] || tb.Sm[k, j])) continue;      // never step sideways onto a hole
                    if (j == p && tb.Edge[j] && k < 5) continue;                    // nor stop on a ring edge
                    float v = Mathf.Round(tb.V[k + 1, j] * 10f) / 10f;
                    int sl = RoSlack(tb, k + 1, j), cr = Math.Min(crowd[j], 3), d = Math.Abs(j - want);
                    bool stay = j == p;
                    // longest-lasting, then most time to spare, then fewest beans, then towards where it wants to be, then staying put
                    bool better = v > bv || (v == bv && (sl > bsl || (sl == bsl && (cr < bcr || (cr == bcr && (d < bd || (d == bd && stay && !bstay)))))));
                    if (better) { bestJ = j; bv = v; bsl = sl; bcr = cr; bd = d; bstay = stay; }
                }
                p = bestJ;
                if (k == 1) p2 = p;
            }
            s.TS = _roPos0 + p;
            s.Pace = 1.4f * ((_roPos0 + p2) - sp) / (2f * RoDT); s.PaceUntil = t + 0.3f;
            float was = s.Surv;
            s.Surv = tb.V[0, i0];
            _roRoutes++;
            if (s.Surv < RoH - 0.5f && was >= RoH - 0.5f) _roTight++;
            s.PlanInfo = $"route from {sp:0.0} m at {phi:0} degrees round: lasts {s.Surv:0.0} s (of {RoH:0}), heading for {s.TS:0.0} m, would like {s.Want:0.0} m";
        }

        private static void RoPlanJump(Bot b, RoState s, float phi, float rad, int lane, RoRing ring, float V, bool blocksOnly = false)
        {
            int bin = RoBin(phi - ring.Theta);
            int n = ring.Next[lane, bin];
            if (n >= 400) return;
            // what's coming: how long it is round the ring, how tall, whether there's a hole in it
            int at = ((bin + ring.Step * n) % 360 + 360) % 360, len = 0; float tall = 0f; bool hole = false, high = false, ledge = false;
            // (15 Nov: Next is padded a degree, so 'at' is a degree in front of the hole and that degree was counted too: the
            // yellow ring's 8-degree holes measured 9, just over what a running jump clears, and nobody jumped them while the
            // route planner, measuring right, kept them there to jump. Skip the padding.)
            int pad = 0;
            for (; pad < 3; pad++)
            {
                int d = ((at + ring.Step * pad) % 360 + 360) % 360; bool any0 = false;
                for (int dl = -1; dl <= 1; dl++)
                {
                    int ll = lane + dl; if (ll < 0 || ll >= ring.Lanes) continue;
                    sbyte kd = ring.Kind[ll, d];
                    if (kd != 0 && !(kd == 1 && dl != 0)) any0 = true;
                }
                if (any0) break;
            }
            at = ((at + ring.Step * pad) % 360 + 360) % 360;
            for (int k = 0; k < 120; k++)
            {
                int d = ((at + ring.Step * k) % 360 + 360) % 360;
                bool any = false;
                for (int dl = -1; dl <= 1; dl++)
                {
                    int ll = lane + dl; if (ll < 0 || ll >= ring.Lanes) continue;
                    sbyte kd = ring.Kind[ll, d];
                    if (kd == 0 || (kd == 1 && dl != 0)) continue;
                    any = true;
                    if (kd == 1) hole = true; else if (kd == 3) high = true; else { tall = Math.Max(tall, ring.H[ll, d]); if (kd == 4) ledge = true; }
                }
                if (!any && k > 0) break;
                len++;
            }
            if (high) return;                                                       // nothing jumps that
            if (blocksOnly && hole) return;
            float arc0 = rad * Mathf.Deg2Rad, dist0 = n * arc0, hold0 = Math.Abs(ring.Omega) * Mathf.Deg2Rad * rad;
            if (!hole && tall > 0.05f && tall <= RoHurdleMax && len * arc0 <= 2.6f)
            {
                // A thin bar (a hurdle): jump OVER it, timed so the bean is above it (with 15 cm spare) as it passes under.
                if (!JumpAbove(0, tall + 0.15f, out float h1, out float h2)) return;
                float win = h2 - h1, spanB = len * arc0 + 1.0f;
                float leadB = h1 + 0.03f;
                float trigSB = hold0 * leadB + 0.55f + hold0 * 0.06f, trigRB = V * leadB + 0.55f + V * 0.06f;
                int mb = spanB <= hold0 * win * 0.95f && dist0 >= trigSB ? 1
                       : spanB <= V * win * 0.9f && Math.Abs(phi) < 22f && dist0 >= trigRB - 0.3f ? 2 : 0;
                // (15 Nov: already right at it, or pushing us: hop now. It keeps pushing while we rise, then passes under.)
                if (mb == 0 && dist0 < trigSB) { mb = 1; leadB = 0f; }
                if (mb == 0)
                {
                    _roLate++;
                    if (_roNoJumpLogs++ < 15) RoLog($"[rollout] bot {b.NetId} won't jump the {tall:0.0} m bar coming on ring {_ro.IndexOf(ring)}: above it for {win:0.00} s, {dist0:0.0} m off, {phi:0} degrees round");
                    return;
                }
                s.Jump = mb; s.JumpLead = leadB; s.JumpSpan = len * arc0; s.JumpHole = false; s.JumpLedge = false; s.Running = false;
                return;
            }
            if (!hole && tall > 0.05f)
            {
                // A block or a ledge with no hole in it: jump up ONTO it (hands catch the edge of the taller ones and the
                // bean climbs up), ride it, and drop off the back when it's gone under. Clears the low short ones outright.
                float need = ledge ? Math.Max(0.4f, tall - 1.1f) : tall + 0.25f;
                if (!JumpAbove(0, need, out float u1, out _))
                {
                    if (_roNoJumpLogs++ < 15) RoLog($"[rollout] bot {b.NetId} can't get onto the {tall:0.0} m block coming on ring {_ro.IndexOf(ring)} ({len * arc0:0.0} m long)");
                    return;
                }
                float leadOn = u1 + 0.05f;
                float trigS = hold0 * leadOn + 0.55f + hold0 * 0.06f, trigR = V * leadOn + 0.55f + V * 0.06f;
                int m = dist0 >= trigS + 0.15f ? 1 : Math.Abs(phi) < 22f && dist0 >= trigR - 0.3f ? 2 : 0;
                if (m == 0) { _roLate++; return; }
                s.Jump = m; s.JumpLead = leadOn; s.JumpSpan = len * arc0; s.JumpHole = false; s.JumpLedge = ledge; s.Running = false;
                return;
            }
            float arc = rad * Mathf.Deg2Rad, span = len * arc + 1.0f;               // + the bean itself
            float lead = 0f, window = 2f * _jm[0].Vy0 / _jm[0].G - 0.1f;
            if (tall > 0.05f)
            {
                if (!JumpAbove(0, tall + 0.25f, out float t1, out float t2)) return;
                lead = t1; if (!hole) window = t2 - t1; else window = Math.Min(window, t2) - 0f;
            }
            float hold = Math.Abs(ring.Omega) * Mathf.Deg2Rad * rad;
            // (11 Nov: most falls were running jumps started with the hole already under them, "0.0 m off", over the
            // 4 m holes. Now: only if there's still room to take off before the edge, and none over holes that long.)
            float dist = n * arc;
            float trigStand = hold * lead + 0.55f + hold * 0.06f, trigRun = V * lead + 0.55f + V * 0.06f;
            // (a standing hop is fine however close it is, if the hole is short enough to pass right under while we're up)
            int mode = span <= hold * window * 1.1f && ((hole && tall <= 0.05f) || dist >= trigStand + 0.15f) ? 1
                     : span <= V * window * RoRunJumpShare && Math.Abs(phi) < 22f && dist >= trigRun - 0.3f ? 2 : 0;
            // (23 Nov: bots with no ring to step onto in time just stood there and went through gaps of 4.2-4.7 m together.
            // A person in that spot jumps it anyway. Over a gap up to 10 degrees, with a long run-up to get going properly.)
            bool longOne = false;
            if (mode == 0 && hole && tall <= 0.05f && Time.fixedTime < s.DesperateUntil && len <= 10 && Math.Abs(phi) < 22f && dist >= trigRun - 0.3f)
            { mode = 2; longOne = true; }
            if (mode != 0)
            {
                // Where it comes down, when, on every ring under the bean (it may straddle two)
                float vrel = mode == 2 ? V : hold;
                float trigger = vrel * lead + 0.55f + vrel * 0.06f;
                float tLand = Math.Max(0f, (dist - trigger) / Math.Max(1f, vrel)) + 0.8f;
                float upW = ring.Omega > 0f ? -1f : 1f;
                float worldMove = mode == 2 ? Math.Max(0f, V - hold) * 0.8f : 0.3f;   // up-ring, in the world, while it's up
                float phiLand = phi + upW * worldMove / Math.Max(0.1f, arc);
                if (RoLandingBad(b, phiLand, tLand, ring, s.VsMeas * 0.7f))
                {
                    if (_roNoJumpLogs++ < 15) RoLog($"[rollout] bot {b.NetId} won't jump: where it'd come down ({phiLand:0} degrees round, in {tLand:0.0} s) is a hole on a ring under it");
                    _roBadLandings++;
                    return;
                }
            }
            if (mode == 0)
            {
                if (dist < trigRun - 0.3f) _roLate++;
                if ((hole || len > 1) && _roNoJumpLogs++ < 15)
                    RoLog($"[rollout] bot {b.NetId} won't jump the {(hole ? "hole" : "thing")} coming on ring {_ro.IndexOf(ring)}: {len} degree(s) = {span - 1f:0.0} m long " +
                                    $"(a running jump clears {V * window * RoRunJumpShare - 1f:0.0}), {dist:0.0} m off (needs {trigRun - 0.3f:0.0}), {phi:0} degrees round");
                return;
            }
            s.Jump = mode; s.JumpLead = lead; s.JumpSpan = span - 1f; s.JumpHole = hole; s.JumpLedge = false; s.Running = false; s.JumpLong = longOne;
        }

        // every metre from a to b clear of anything (holes, blocks) from just before it gets there till 1.5 s after
        private static bool RoRoamClear(float a, float bTo, float phi, float speed)
        {
            float d = Math.Abs(bTo - a), dir = Math.Sign(bTo - a);
            for (float x = 1f; x <= d + 0.01f; x += 1f)
            {
                float xs = a + dir * x, ta = x / Math.Max(1f, speed);
                if (RoTimeToHazAt(xs, phi, Math.Max(0f, ta - 0.4f)) < ta + 1.5f) return false;
            }
            return true;
        }

        private static int _roEvacs, _roEvacLogs, _roSwitchNotJump;
        // beans on a spot (within 2.5 m along and 10 degrees round), and those that have just picked it to go to
        private static readonly List<(float x, float phi, float until)> _roClaims = new List<(float, float, float)>();
        private static void RoClaim(float x, float phi, float until) { if (_roClaims.Count > 200) _roClaims.RemoveRange(0, 100); _roClaims.Add((x, phi, until)); }
        private static float RoCrowdAt(uint self, float x, float phi, float t)
        {
            float n = 0f;
            for (int c = 0; c < _crowdPos.Count; c++)
            {
                if (_crowdId[c] == self) continue;
                RoCoords(_crowdPos[c], out float cs, out float cph, out _);
                if (Math.Abs(cs - x) < 2.5f && Math.Abs(Mathf.DeltaAngle(cph, phi)) < 10f) n += 1f;
            }
            foreach (var cl in _roClaims) if (cl.until > t && Math.Abs(cl.x - x) < 2.5f && Math.Abs(Mathf.DeltaAngle(cl.phi, phi)) < 10f) n += 1f;
            return n;
        }
        private static void RoEvacuate(Bot b, RoState s, float sp, float phi, int ri, RoRing ring, float V, float bigHere, float t, bool big)
        {
            float run = 0.75f * V;
            // somewhere on this ring it can get to in time that lasts well past it: the route can sort that out
            for (int l2 = 0; l2 < ring.Lanes; l2++)
            {
                float x2 = ring.S0 + (l2 + 0.5f) * ring.LaneW;
                if (Math.Abs(x2 - sp) / run > bigHere - 0.4f) continue;
                if ((big ? RoTimeToBig(ring, l2, phi, 0f) : RoTimeToHaz(ring, l2, phi, 0f)) > bigHere + 2.5f) return;
            }
            float bestM = -1f, bestX = float.NaN; int bestR = -1;
            // (1st try, 23 Nov: "clear there for 3 s" took four of them onto a ring where the next gap had them 4 s later, no way
            // off again. Now by the route table: how long it can last from that spot, moving on as it needs to. At least 6 s.)
            RoTab2 tb = null; try { tb = RoTable2(t, V); } catch { }
            // (23 Nov: they moved in packs, each should go its own way: everyone off a ring went to the same
            // spot 2.5 m onto the next one. Now three spots on each, 2.5 m in up to 11 m in, and the one with fewest beans on it
            // or already heading for it wins, as long as it lasts.)
            float bestScore = float.MinValue;
            for (int sd = -1; sd <= 1; sd += 2)
            for (int dpt = 0; dpt < 3; dpt++)
            {
                int nr = ri + sd; if (nr < 0 || nr >= _ro.Count) continue;
                var R = _ro[nr];
                float deep = 2.5f + dpt * 2f + (float)(_rng.NextDouble() - 0.5);   // (2.5-6.5 m in: not over to its far side, 23 Nov)
                float x = (sd < 0 ? ring.S0 : ring.S1) + sd * Mathf.Clamp(deep, 2f, R.S1 - R.S0 - 1.5f);
                float travel = Math.Abs(x - sp) / run;
                if (travel > bigHere - 0.3f) continue;                                  // not there before it comes
                int l = R.LaneOf(x);
                bool blocked = false;
                for (float tt = Math.Max(0f, travel - 0.3f); tt <= travel + RoNewRingSteps * RoDT && !blocked; tt += 0.06f) blocked = RoStepBlockedAt(R, l, phi, tt);
                if (blocked) continue;
                if (!big && RoTimeToHaz(R, l, phi, travel) - travel < 2.5f) continue;     // (not swapping one jump for another straight away)
                float m = RoTimeToBig(R, l, phi, travel) - travel;                      // how long it stays clear there once it's on it
                if (tb != null && _roNPos > 0)
                {
                    int i = Mathf.Clamp(Mathf.RoundToInt(x - _roPos0), 0, _roNPos - 1), j = Mathf.Clamp(Mathf.RoundToInt((phi - RoPhi0) / RoDPhi), 0, RoNJ - 1);
                    int k = Mathf.Clamp(Mathf.CeilToInt(travel / RoDT), 0, RoNS);
                    m = Math.Max(m, tb.V[k, i, j] - travel);                            // how long it lasts from there, moving on as it must
                    if (tb.V[k, i, j] - travel < 6f && m < 6f) continue;
                }
                else if (m < 3f) continue;
                float score = Math.Min(m, 10f) - RoCrowdAt(b.NetId, x, phi, t) * 2.5f - travel * 0.5f;
                if (score > bestScore) { bestScore = score; bestM = m; bestX = x; bestR = nr; }
            }
            if (bestR < 0)
            {
                if (!big) return;                                                       // it jumps it, then
                s.DesperateUntil = t + 3f;
                if (_roEvacLogs++ < 30) RoLog($"[rollout] bot {b.NetId} on ring {ri} ({sp:0.0} m, {phi:0} degrees round): something it can't jump in {bigHere:0.0} s, and neither next ring is clear to step onto in time");
                return;
            }
            float side = Math.Sign(bestX - sp); if (side == 0f) side = 1f;
            s.TS = bestX; s.StuckPace = side * 0.95f * V; s.StuckUntil = t + Math.Abs(bestX - sp) / run + 0.3f; s.NextPlan = s.StuckUntil + 0.05f; s.Escaping = true;
            var RR = _ro[bestR]; s.Want = bestX; s.NextWander = t + 3f;
            RoClaim(bestX, phi, t + 2f);
            s.Evacs++; _roEvacs++; if (!big) _roSwitchNotJump++;
            s.NoticeAt = -1f;                                                           // (no jumping it on the way off)
            if (_roEvacLogs++ < 30) RoLog($"[rollout] bot {b.NetId} gets off ring {ri} ({sp:0.0} m, {phi:0} degrees round): something it {(big ? "can't jump" : "would have to jump")} comes in {bigHere:0.0} s; to ring {bestR} at {bestX:0.0} m, clear there for {bestM:0.0} s");
        }

        private static float _roFallBurstT = -99f; private static int _roFallBurst;
        private static void RoFell(Bot b, RoState s, float sp, float phi, float rad, RoRing ring, float now)
        {
            _roFalls++;
            if (now - _roFallBurstT > 1.5f) { _roFallBurstT = now; _roFallBurst = 0; }
            _roFallBurst++;
            string why = rad < ring.R - 4f && Math.Abs(phi) < 40f ? "through a hole" : "off the side";
            if (why == "through a hole") _roFallHole++; else _roFallSide++;
            if (s.Late) _roFallLate++;
            if (_roFallLogs++ < 40)
                RoLog($"[rollout] bot {b.NetId} is off the drum {now - Round.GoTime:0} s in: {why}, at {sp:0.0} m along, {phi:0} degrees round; it was {s.Doing}" +
                                $"{(s.Late ? " (noticed late)" : "")}{" [" + s.PlanInfo + "]"}, last stood on {(s.LastUnder == 0 ? "floor" : s.LastUnder == 2 ? "a low block" : s.LastUnder == 4 ? "a ledge" : s.LastUnder == 3 ? "a wall" : "a hole")}, {s.Dodges} dodge(s), {s.Jumps} jump(s) before" +
                                $"{(_roFallBurst > 1 ? $" ({_roFallBurst} off in the last {now - _roFallBurstT:0.0} s)" : "")}; its routes before: {RoHist(s, Time.fixedTime)}");
        }

        private static string RoHist(RoState s, float t)
        {
            var sb = new System.Text.StringBuilder();
            for (int c = Math.Min(s.HN, 12); c >= 1; c--)
            {
                int h = (s.HN - c) % 12; if (t - s.HT[h] > 3.2f) continue;
                sb.Append($"-{t - s.HT[h]:0.0}s ring {s.HC[h]} {s.HS[h]:0.0} m {s.HP[h]:0} deg lasts {s.HV[h]:0.0}; ");
            }
            return sb.ToString();
        }

        // every 10 s: how it's going
        private static void RoLog(float now, float t)
        {
            if (now < _roLogAt) return;
            _roLogAt = now + 10f;
            int up = 0, stand = 0, dodge = 0, jumpN = 0, late = 0; float phiSum = 0f, resSum = 0f, worst = 0f;
            foreach (var kv in _roBots)
            {
                var st = kv.Value; if (st.Load != _roLoad || st.Gone) continue;
                if (!_bots.TryGetValue(kv.Key, out var bb) || bb.Agent == null) continue;
                up++;
                RoCoords(bb.Agent.transform.position, out _, out float ph, out _);
                phiSum += Math.Abs(ph); worst = Math.Max(worst, Math.Abs(ph)); resSum += st.Res.magnitude;
                if (st.Jump != 0) jumpN++; else if (st.Doing == "getting out of the way" || st.Doing == "moving" || st.Doing == "roaming" || st.Doing == "waiting at the edge") dodge++; else if (st.Doing == "hasn't noticed") late++; else stand++;
            }
            if (up == 0) return;
            var sp = new List<string>(); foreach (var r in _ro) sp.Add($"{r.Omega:+0.0;-0.0}");
            RoLog($"[rollout] {now - Round.GoTime:0} s: {up} bot(s) on the drum ({stand} standing, {dodge} moving, {jumpN} jumping, {late} not looking), on average {phiSum / up:0.0} degrees from the top (worst {worst:0}); " +
                            $"rings at {string.Join(" ", sp)} deg/s; so far {_roNotices} thing(s) seen coming ({_roMisses} late), {_roDodges} dodge(s), {_roJumps} jump(s) ({_roGapJumps} across gaps, {_roJumpsOk} landed on something), " +
                            $"{_roHolds} wait(s) at an edge, {_roWalls} time(s) against a wall, {_roStucks} time(s) stuck on something unmapped, {_roBadLandings} jump(s) not taken (bad landing), {_roHops} hop(s) over something low, {_roTight} time(s) a bot saw itself boxed in, {_roEvacs} early move(s) off a ring ({_roSwitchNotJump} instead of a jump), route table {(_roTab2Builds > 0 ? _roTab2Ms / _roTab2Builds : 0):0.0} ms, {_roLate} jump check(s) too late, {_roFalls} off ({_roFallHole} through holes, {_roFallSide} off the side, {_roFallLate} of them after noticing late); the stick is corrected by {resSum / up:0.0} m/s on average");
        }
    }
}
