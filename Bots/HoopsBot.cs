// Our Hoopsie Daisy brain (16 Nov). The game never had a bot for it, and the hoop logic itself is ours too (Game/Hoops.cs).
//
// A bot plays it like a player on a team:
//   - picks a hoop: how much it's worth (gold counts more) against how long the way there is on the arena map (the same
//     map as Tail Tag: ramps, hops, jumps across gaps), leaving it to a teammate who's already closer, and going easy on
//     one that someone from another team is about to take;
//   - goes to a run-up spot in line with it, a few metres out (either side: both ways through count);
//   - runs straight through it, jumping just early enough that it's at the right height as it goes through (a hoop low
//     enough to run through gets no jump at all). A gold hoop that spins: it waits on its side for it to come round.
// Every try is logged with how it went (the jump, the height it went through at, how far off the middle), so the timing
// can be put right from what really happens. Logged as [hoops-ai].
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
        public static bool IsHoopsRound => Show.CurrentRound == "round_hoops";

        private class HdState
        {
            public IntPtr Hoop; public int Slot = -1; public bool Gold, Spin;
            public Vector3 U;                     // the way through it
            public int Phase;                     // 0 nothing, 1 to the run-up spot, 2 running at it, 3 through it (or in the air)
            public int ANode = -1; public Vector3 A; public float Eta, AOut, EdgeD = -1f, JumpAt = -1f; public int Mode;
            public int Backs; public float BacksSince;            // going round again, how often lately (a loop = give it up for a bit)
            public float PickAt, PhaseAt, StartedAt;
            public bool Jumped; public float JumpD, FeetAim, TookOffAt = -1f, TakeoffY, Rel, R;
            public Vector3 CarryV;                // what the floor was doing under it when it jumped (a spinning disc throws you sideways)
            public bool Dived;
            public bool Ride; public IntPtr Disc; public float RideR, RideOffAt = -1f;   // a hoop over a spinning disc: ride it round
            public float LastPlane = float.NaN, CrossFeet = float.NaN, CrossOff = float.NaN;
            public float TraceAt; public bool WasHigh;
            public IntPtr Ban; public float BanUntil;
            public bool HasHome; public Vector3 Home; public int HomeNode = -1; public float HomeAt;
            public int Tries, Scored;
            public bool EdgeTraced; public bool PressTouch, PressCan = true; public float PressSince = -1f, Rise = float.NaN;   // the jump: on the ground when pressed? how high 0.2 s on
        }
        private static readonly Dictionary<uint, HdState> _hd = new Dictionary<uint, HdState>();
        private static readonly List<Hoops.Info> _hdHoops = new List<Hoops.Info>();
        private static readonly Dictionary<IntPtr, (int slot, Vector3 n, float t)> _hdPrevN = new Dictionary<IntPtr, (int, Vector3, float)>();
        private static readonly Dictionary<IntPtr, float> _hdSpin = new Dictionary<IntPtr, float>();
        private static int _hdFrame = -1;
        private static float _hdLogAt, _hdStartAt = -1f; private static bool _hdListed;
        // run-up spots worked out once per hoop slot and side (a still hoop in a slot always faces the same way)
        private static readonly Dictionary<(int, int), (int node, Vector3 a, float feet, Vector3 u, float jd, bool edge, int mode)> _hdTake = new Dictionary<(int, int), (int, Vector3, float, Vector3, float, bool, int)>();
        private static float _hdLastJd; private static bool _hdLastEdge; private static int _hdLastMode;   // mode: 0 jump from the floor, 1 off the edge, 2 off the edge + dive, 3 drop off + dive      // (the run-up search's take-off point, alongside its answer)
        private static int _hdTakeFor = -1;
        private static int _hdTries, _hdScores, _hdMisses, _hdLost, _hdTimeouts, _hdNoWay, _hdTryLogs, _hdBackOff, _hdWaitSpin;
        private static int _hdSlotLogs, _hdBackLogs;
        private static readonly Dictionary<(IntPtr, int), float> _hdUpSince = new Dictionary<(IntPtr, int), float>();

        // Everything [hoops-ai] also goes to UserData/HoopsAI.log, kept across restarts (16 Nov: the round before was gone from
        // the server's own log by the time it could be read: the server had already been started again).
        private static string HdLogFile => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "HoopsAI.log");
        private static bool _hdLogHeader;
        private static void HdLog(string msg)
        {
            MelonLogger.Msg(msg);
            try
            {
                if (!_hdLogHeader) { _hdLogHeader = true; System.IO.File.AppendAllText(HdLogFile, $"\n==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} new round ====\n"); }
                System.IO.File.AppendAllText(HdLogFile, $"{DateTime.Now:HH:mm:ss.fff} {msg}\n");
            }
            catch { }
        }
        private static int _hdNoneCrowded;
        private static int _hdPicks, _hdPickNone, _hdNoneNoHoop, _hdNoneNoRun, _hdNoneUnreach, _hdNoneMixed, _hdNoneLogs;

        // ---- how far every spot is from a run-up spot: one table per run-up spot, worked out once, shared by every bot ----
        // (16 Nov: each bot searched the whole map itself whenever it picked; a bot that found nothing searched again the very
        // next step, used up the step's allowance before anyone else got a look in, and from 2 s in nobody picked a hoop again:
        // they all hung round where their last one had been, walking in circles.)
        private static readonly Dictionary<int, float[]> _hdFields = new Dictionary<int, float[]>();
        private static readonly List<int> _hdWant = new List<int>();
        private static object _hdFieldsOn;                   // the map they were worked out on (it's built again once after GO)
        private static float _hdBuildStep = -1f;
        private static int _hdFieldRuns; private static double _hdFieldMs;
        private static readonly HashSet<int> _hdSeen = new HashSet<int>();

        private static float[] HdField(int node)
        {
            if (!ReferenceEquals(_hdFieldsOn, _rFrom)) { _hdFields.Clear(); _hdWant.Clear(); _hdFieldsOn = _rFrom; }
            if (node < 0) return null;
            if (_hdFields.TryGetValue(node, out var D)) return D;
            if (!_hdWant.Contains(node)) _hdWant.Add(node);
            return null;
        }
        private static void HdBuildFields()
        {
            if (_hdBuildStep == Time.fixedTime) return;
            _hdBuildStep = Time.fixedTime;
            if (_hdWant.Count == 0 || !NavReady || _rFrom == null) return;
            if (!ReferenceEquals(_hdFieldsOn, _rFrom)) { _hdFields.Clear(); _hdWant.Clear(); _hdFieldsOn = _rFrom; return; }
            if (!SearchBudget()) return;
            int root = _hdWant[0]; _hdWant.RemoveAt(0);
            if (root < 0 || root >= _nP.Count || _hdFields.ContainsKey(root)) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var D = new float[_nP.Count];
            Array.Fill(D, float.PositiveInfinity);
            D[root] = 0f; _heap.Clear(); HeapPush(0f, root);
            while (_heap.Count > 0)
            {
                var (d, u) = HeapPop();
                if (d > D[u]) continue;
                for (int j = _rStart[u], je = _rStart[u + 1]; j < je; j++)
                {
                    int v = _rFrom[j]; float nd = d + _rW[j];
                    if (nd < D[v]) { D[v] = nd; HeapPush(nd, v); }
                }
            }
            _hdFields[root] = D; _hdFieldRuns++; _hdFieldMs += sw.Elapsed.TotalMilliseconds;
        }
        // the way from `me` to the table's run-up spot: downhill on it
        private static bool HdFieldPath(int me, float[] D, List<int> into)
        {
            into.Clear();
            if (me < 0 || !(D[me] < float.PositiveInfinity)) return false;
            int cur = me; into.Add(cur);
            for (int step = 0; step < 1000 && D[cur] > 0f; step++)
            {
                int best = -1; float bestC = float.MaxValue;
                for (int j = _eStart[cur], je = _eStart[cur + 1]; j < je; j++)
                {
                    float c = _eW[j] + D[_eTo[j]];
                    if (c < bestC) { bestC = c; best = _eTo[j]; }
                }
                if (best < 0 || !(D[best] < D[cur])) break;
                cur = best; into.Add(cur);
            }
            return true;
        }

        private const float HdRun = 3.4f;                          // the run-up: how far out in front of the hoop it lines up
        // the jump, from the Tail Tag logs (26 Oct): feet ~2 m up at the top, gravity ~23.6 m/s²
        private const float HdG = 23.6f, HdApex = 2.0f;
        private static readonly float HdVy0 = MathF.Sqrt(2f * HdG * 2.0f);
        private const float HdBeanH = 1.5f;                        // a bean, feet to top (what has to go through the hoop)

        private static void HoopsReset()
        {
            _hd.Clear(); _hdHoops.Clear(); _hdTake.Clear(); _hdTakeFor = -1; _hdPrevN.Clear(); _hdSpin.Clear(); _hdFrame = -1; _hdLogAt = 0f; _hdStartAt = -1f; _hdListed = false;
            _hdTries = _hdScores = _hdMisses = _hdLost = _hdTimeouts = _hdNoWay = _hdTryLogs = _hdBackOff = _hdWaitSpin = 0;
            _hdSlotLogs = 0; _hdBackLogs = 0; _hdTraceLogs = 0; _hdJumpDataLogged = false; _hdEdgeTraces = 0; _hdUpSince.Clear(); _hdLogHeader = false;
            _hdNoneCrowded = 0; _hdRides = 0; _hdRideLogs = 0; _hdDiscOf.Clear(); _hdDiscSpots.Clear(); _hdDiscSpotsFor = -1;
            _hdPicks = _hdPickNone = _hdNoneNoHoop = _hdNoneNoRun = _hdNoneUnreach = _hdNoneMixed = _hdNoneLogs = 0;
            _hdFields.Clear(); _hdWant.Clear(); _hdFieldsOn = null; _hdBuildStep = -1f; _hdFieldRuns = 0; _hdFieldMs = 0;
        }

        private static Vector3 HdFlat(Vector3 v) { v.y = 0f; return v.sqrMagnitude > 1e-4f ? v.normalized : Vector3.zero; }
        private static float HDist(Vector3 a, Vector3 b) { float dx = a.x - b.x, dz = a.z - b.z; return MathF.Sqrt(dx * dx + dz * dz); }

        // the hoops, once per frame for every bot; and how fast each one's turning (gold ones spin)
        private static void HoopsGather()
        {
            if (_hdFrame == Time.frameCount) return;
            _hdFrame = Time.frameCount;
            Hoops.Snapshot(_hdHoops);
            float t = Time.fixedTime;
            foreach (var x in _hdHoops)
            {
                if (_hdPrevN.TryGetValue(x.Ptr, out var pv) && pv.slot == x.Slot)
                {
                    if (t - pv.t < 0.2f) continue;
                    float ang = Vector3.SignedAngle(pv.n, x.N, Vector3.up);
                    if (ang > 90f) ang -= 180f; else if (ang < -90f) ang += 180f;     // a facing is a line: 180 round looks the same
                    float w = ang / (t - pv.t);
                    _hdSpin[x.Ptr] = _hdSpin.TryGetValue(x.Ptr, out float o) ? Mathf.Lerp(o, w, 0.5f) : w;
                }
                else _hdSpin[x.Ptr] = 0f;
                _hdPrevN[x.Ptr] = (x.Slot, x.N, t);
            }
        }
        private static float HdSpinOf(Hoops.Info x) => _hdSpin.TryGetValue(x.Ptr, out float w) ? w : 0f;
        private static bool HdSpinning(Hoops.Info x) => Math.Abs(HdSpinOf(x)) > 8f;

        // How high the feet have to be as it goes through a hoop whose middle is `rel` above where it took off, `r` its
        // half-height: the bean (feet to top HdBeanH) must overlap the opening by half a metre, clear of the rim.
        // NaN: can't be done from that floor (too high). <= 0: just run through it.
        // the feet heights (above the floor it jumps from) at which a bean goes through the hoop without touching the ring
        private static void HdRange(float rel, float r, out float lo, out float hi)
        {
            // (16 Nov, 2nd round: hoops 4.4 m up were written off as out of reach, though one 4.1 m up was scored with feet
            // +1.9. Margins down: 0.3 m of bean into the trigger, 0.1 m over the ring's inside.)
            lo = rel - r + 0.3f - (HdBeanH - 0.3f);           // lowest feet height that still gets 0.3 m of bean into the trigger
            hi = rel + r - 0.3f - 0.3f;                      // highest that still has 0.3 m in under its top
            // and the ring itself is solid (16 Nov): feet over its inside bottom, head under its inside top
            lo = Math.Max(lo, rel - Hoops.InnerR + 0.1f);
            hi = Math.Min(hi, rel + Hoops.InnerR - 0.1f - HdBeanH);
        }
        private static float HdFeetAim(float rel, float r)
        {
            HdRange(rel, r, out float lo, out float hi);
            if (hi < 0f) return float.NaN;                    // the hoop's down below this floor
            if (lo <= 0.05f) return 0f;                       // low enough to run through
            if (lo > HdApex) return float.NaN;                // out of reach
            return Mathf.Clamp((lo + Math.Min(hi, HdApex)) * 0.5f, lo, Math.Min(hi, HdApex));
        }
        // for planning: a jump that needs the very top of a jump (lowest feet within 0.2 m of it) is one that misses
        // (16 Nov, 3rd round: hoops 11, 33, 59 from the low floor, 4.5-5 m up: picked, run at, "out of reach", given up, again)
        private static float HdPlanAim(float rel, float r)
        {
            HdRange(rel, r, out float lo, out _);
            return lo > HdApex - 0.2f ? float.NaN : HdFeetAim(rel, r);
        }
        private static float HdFeetAt(float t) => HdVy0 * t - 0.5f * HdG * t * t;     // feet height t seconds after a jump
        // time after take-off to get the feet up to f (on the way up)
        private static float HdTimeTo(float f)
        {
            float disc = HdVy0 * HdVy0 - 2f * HdG * f;
            return disc <= 0f ? HdVy0 / HdG : (HdVy0 - MathF.Sqrt(disc)) / HdG;
        }

        // the game's own "touching the ground" for a bot (and how long since it last was); our map's guess if it can't be read
        // (and whether the game would let it jump right now: just after landing it won't, for landingJumpDelay)
        private static bool HdTouching(Bot b, bool fallback, out float since) => HdTouching(b, fallback, out since, out _);
        private static bool HdTouching(Bot b, bool fallback, out float since, out bool can)
        {
            since = -1f; can = fallback;
            try
            {
                var fg = b.Fgcc;
                if (fg != null) { since = fg.TimeSinceGrounded; can = fg.CanJump; return fg.IsTouchingGround; }
            }
            catch { }
            return fallback;
        }
        // feet height (above take-off) on reaching a hoop d m ahead, jumping now at vh m/s; with a dive at the top of the jump
        // (the dive carries on at ~10 m/s as it starts to drop)
        private static float HdFlyFeet(float d, float vh, bool dive)
        {
            float xa = vh * HdVy0 / HdG;
            if (!dive || d <= xa) return HdFeetAt(d / Math.Max(vh, 1f));
            float dd = (d - xa) / 10f;
            return HdApex - 0.5f * HdG * dd * dd;
        }

        // once a round: the game's own numbers for a bean's jump (to check the jump model above against)
        private static bool _hdJumpDataLogged; private static int _hdEdgeTraces;
        private static void HdLogJumpData(Bot b)
        {
            if (_hdJumpDataLogged || b.Fgcc == null) return;
            _hdJumpDataLogged = true;
            try
            {
                var d = b.Fgcc.Data;
                if (d == null) { HdLog("[hoops-ai] jump data: none"); return; }
                HdLog($"[hoops-ai] jump data: jumpForce {d.jumpForce}, gravityScale {d.gravityScale:0.00}, maxGravityVelocity {d.maxGravityVelocity:0.0}, " +
                      $"groundedJumpTimeTolerance {d.groundedJumpTimeTolerance:0.000}, landingJumpDelay {d.landingJumpDelay:0.000}, jumpSlopeFactor {d.jumpSlopeFactor:0.00}, " +
                      $"maxSlopeIncline {d.maxSlopeIncline:0.0}, normalMaxSpeed {d.normalMaxSpeed:0.0}, diveForce {d.diveForce:0.0}, airDiveForce {d.airDiveForce:0.0}, " +
                      $"Physics.gravity {Physics.gravity}");
            }
            catch (Exception e) { HdLog("[hoops-ai] jump data: " + e.Message); }
        }

        private static float HdTakeoffDist(float feet, float vh) => feet <= 0f ? 0f : vh * (HdTimeTo(feet) + 0.03f) + vh * 0.04f;

        // A run-up spot for going through hoop x along u: floor in line with it, the floor followed in from there towards the
        // hoop, and the jump: from the point where a full-speed jump comes through at the right height, if the floor gets
        // that far; else off the edge where it stops, if the jump from there still comes through at a height that goes
        // through (16 Nov: hoops hanging off the side of the ramps and the platforms, "no floor all the way in", were all
        // written off). Nothing in the way, somewhere to come down. -1: none, and `why` says what stopped the best one.
        private static readonly List<(float d, float y)> _hdWalk = new List<(float, float)>();
        private static int HdTakeoff(Hoops.Info x, Vector3 u, out Vector3 at, out float feet, out string why)
        {
            at = Vector3.zero; feet = float.NaN; why = "no floor in line with it"; int stage = 0;
            if (!NavReady || _nCol == null) { why = "no map yet"; return -1; }
            int best = -1; float bestScore = float.MaxValue;
            _hdSeen.Clear();
            for (float d = 1.6f; d <= 7.01f; d += 0.4f)
            {
                Vector3 q = x.C - u * d;
                int ix = Mathf.RoundToInt((q.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((q.z - _nMin.z) / TtCell);
                for (int jx = ix - 1; jx <= ix + 1; jx++)
                    for (int jz = iz - 1; jz <= iz + 1; jz++)
                    {
                        if (jx < 0 || jz < 0 || jx >= _nx || jz >= _nz) continue;
                        var col = _nCol[jz * _nx + jx];
                        if (col == null) continue;
                        foreach (int n in col)
                        {
                            if (!_hdSeen.Add(n)) continue;
                            Vector3 np = _nP[n];
                            Vector3 rel3 = np - x.C; float along = -Vector3.Dot(rel3, u); Vector3 side = rel3 + u * along; side.y = 0f;
                            if (side.magnitude > 0.7f || along < 1.2f || along > 7.2f) continue;
                            // (the conveyor belts up the big ramps count as floor; floors that really move, the spinners, don't;
                            // slopes a bean can run on do, 16 Nov: the purple rims round the spinners)
                            if (!HdRunnable(n)) { if (stage < 1) { stage = 1; why = "only steep or moving floor in line with it"; } continue; }
                            if (x.C.y - np.y > 6.5f || x.C.y - np.y < -1f) { if (stage < 2) { stage = 2; why = $"floor in line with it {np.y - x.C.y:+0.0;-0.0} m from its middle: out of reach"; } continue; }
                            // the floor from here in towards the hoop, as far as it goes
                            _hdWalk.Clear(); _hdWalk.Add((along, np.y));
                            Vector3 last = np;
                            for (float k = 0.4f; k < along - 0.2f; k += 0.4f)
                            {
                                Vector3 q2 = np + u * k;
                                // (16 Nov: on the top walkways they walked straight off instead of jumping at the red stripe: the
                                // top of the climbing frame just under the edge passed as "more floor", so no edge was ever seen)
                                int fn = HdFloorNear(q2, last.y, 0.4f);
                                if (fn < 0 || !HdRunnable(fn)) break;
                                Vector3 fp = _nP[fn];
                                Vector3 off = fp - q2; off.y = 0f;
                                if (off.magnitude > 0.9f) break;
                                last = fp; _hdWalk.Add((along - k, fp.y));
                            }
                            // where the jump goes from: the first point in (from the far end) where a full-speed jump for that
                            // height would go; if the floor runs out first, its edge
                            float tkD = -1f, tkY = 0f, f2 = float.NaN; bool edge = false; int mode = 0;
                            foreach (var (wd, wy) in _hdWalk)
                            {
                                float fw = HdPlanAim(x.C.y - wy, x.R);
                                if (float.IsNaN(fw)) continue;
                                float need = HdTakeoffDist(fw, 9f);
                                if (wd <= need + 0.3f) { tkD = wd; tkY = wy; f2 = fw; break; }
                            }
                            if (tkD < 0f)
                            {
                                var (ed, ey) = _hdWalk[_hdWalk.Count - 1];
                                // off the edge, flat out: where are its feet when it gets to the hoop?
                                float t = ed / 9f;
                                float fe = HdFeetAt(t);
                                HdRange(x.C.y - ey, x.R, out float lo, out float hi);
                                // jump then dive (jump at the red stripe and dive through the hoop): up to the top of
                                // the jump, then the dive carries it on (~10 m/s) as it starts to drop
                                float xa = 9f * HdVy0 / HdG;
                                float dd = Math.Max(0f, ed - xa) / 10f;
                                float fdv = ed <= xa ? fe : HdApex - 0.5f * HdG * dd * dd;
                                float relE = x.C.y - ey;
                                if (t <= 0.8f && fe >= lo && fe <= hi) { tkD = ed; tkY = ey; f2 = fe; edge = true; mode = 1; }
                                else if (ed <= 7f && fdv >= lo && fdv <= hi) { tkD = ed; tkY = ey; f2 = fdv; edge = true; mode = 2; }
                                // a hoop down below the edge: walk off, fall, and dive at it on the way down
                                else if (relE < -0.5f && relE > -7f && ed <= 4.5f) { tkD = ed; tkY = ey; f2 = relE; edge = true; mode = 3; }
                                else
                                {
                                    // a short run-up instead (from close in, slower): only if what's close in will do
                                    float fw = HdPlanAim(x.C.y - ey, x.R);
                                    if (!float.IsNaN(fw) && ed >= HdTakeoffDist(fw, 6f) - 0.2f) { tkD = ed; tkY = ey; f2 = fw; }
                                    else
                                    {
                                        if (stage < 3) { stage = 3; why = float.IsNaN(fw) ? $"floor in line with it {ey - x.C.y:+0.0;-0.0} m from its middle: out of reach" :
                                                                                           $"the floor stops {ed:0.0} m short of it: off that edge it'd go through with feet {fe:+0.0;-0.0} (needs {lo:0.0} to {hi:0.0})"; }
                                        continue;
                                    }
                                }
                            }
                            Vector3 tp = x.C - u * tkD; tp.y = tkY;
                            if (Physics.Linecast(np + Vector3.up * 0.9f, tp + Vector3.up * 0.9f, _navMask, QueryTriggerInteraction.Ignore)) { if (stage < 5) { stage = 5; why = "something in the way of the run-up"; } continue; }
                            if (!HdLanding(x, u, tkY)) { if (stage < 6) { stage = 6; why = "nowhere to come down past it"; } continue; }
                            // best: about 1.8 m of run before the jump; the higher floor where two are stacked; a jump from the
                            // floor before one off an edge
                            float score = Math.Abs(along - (tkD + 1.8f)) - np.y * 0.05f + (edge ? 0.5f : 0f);
                            if (score < bestScore) { bestScore = score; best = n; at = np; feet = f2; _hdLastJd = tkD; _hdLastEdge = edge; _hdLastMode = mode; }
                        }
                    }
            }
            if (best >= 0) why = null;
            return best;
        }
        private static bool HdRunnable(int n) => _nUp[n] >= WalkUp && !_nSlide[n] && !(_nKin[n] && _moverCols.Contains(_nFloor[n]));

        // A way in to a hoop from one side: straight at it if there is one, else at an angle (up to 45 degrees: the trigger is
        // 2 m deep and 3.5 m wide, the ring's inside 5 m across, a bean goes through at that angle easily).
        private static readonly float[] _hdAngles = { 0f, 25f, -25f, 45f, -45f };
        private static int HdWayIn(Hoops.Info x, int side, out Vector3 u, out Vector3 at, out float feet, out string why)
        {
            Vector3 n = side == 0 ? x.N : -x.N;
            string first = null;
            foreach (float ang in _hdAngles)
            {
                Vector3 uu = Quaternion.AngleAxis(ang, Vector3.up) * n;
                int node = HdTakeoff(x, uu, out at, out feet, out string w);
                if (node >= 0) { u = uu; why = null; return node; }
                first ??= w;
            }
            u = n; at = Vector3.zero; feet = float.NaN; why = first;
            return -1;
        }

        // the floor in the column at q (or next to it) closest to height y, within tol; -1: none
        private static int HdFloorNear(Vector3 q, float y, float tol)
        {
            int ix = Mathf.RoundToInt((q.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((q.z - _nMin.z) / TtCell);
            int best = -1; float bestD = float.MaxValue;
            for (int r = 0; r <= 1 && best < 0; r++)
                for (int jx = ix - r; jx <= ix + r; jx++)
                    for (int jz = iz - r; jz <= iz + r; jz++)
                    {
                        if (jx < 0 || jz < 0 || jx >= _nx || jz >= _nz) continue;
                        var col = _nCol[jz * _nx + jx];
                        if (col == null) continue;
                        foreach (int n in col)
                        {
                            float dy = Math.Abs(_nP[n].y - y);
                            if (dy > tol || _nSlide[n]) continue;
                            float d = (new Vector3(_nP[n].x - q.x, 0f, _nP[n].z - q.z)).sqrMagnitude + dy * dy;
                            if (d < bestD) { bestD = d; best = n; }
                        }
                    }
            return best;
        }

        private static bool HdLanding(Hoops.Info x, Vector3 u, float fromY)
        {
            for (float d = 1.6f; d <= 4.8f; d += 0.8f)
            {
                Vector3 q = x.C + u * d;
                if (Physics.Raycast(new Vector3(q.x, Math.Max(fromY, x.C.y) + 2f, q.z), Vector3.down, out RaycastHit rh, 22f, _navMask, QueryTriggerInteraction.Ignore)
                    && rh.normal.y > 0.6f && rh.point.y > fromY - 15f) return true;
            }
            return false;
        }

        // ---- hoops over a spinning disc (they used to walk in a straight line and get thrown off instead of going round
        // with it) ----
        // The gold hoops hang over the edge of the two middle discs, facing round the disc: whoever stands on the disc that far
        // out from its middle gets carried straight through it once a turn. So a bot gets on the disc at that distance, holds
        // that circle (only steering in and out, the disc does the rest), and jumps as the hoop comes round.
        private struct HdDisc { public bool Ok; public IntPtr Key; public Collider Col; public float R; public bool Facing; }
        private static readonly Dictionary<int, HdDisc> _hdDiscOf = new Dictionary<int, HdDisc>();     // by slot
        private static HdDisc HdDiscUnder(Hoops.Info x)
        {
            if (_hdDiscOf.TryGetValue(x.Slot, out var d)) return d;
            d = new HdDisc();
            if (_motionDone && _moverCols.Count > 0)
            {
                try
                {
                    if (Physics.Raycast(x.C, Vector3.down, out RaycastHit rh, 8f, _navMask, QueryTriggerInteraction.Ignore) && rh.collider != null &&
                        _moverCols.Contains(rh.collider.Pointer))
                    {
                        Vector3 c = rh.collider.transform.position;
                        Vector3 rad = x.C - c; rad.y = 0f;
                        d.Ok = true; d.Key = rh.collider.Pointer; d.Col = rh.collider; d.R = rad.magnitude;
                        Vector3 tan = rad.sqrMagnitude > 0.01f ? Vector3.Cross(Vector3.up, rad.normalized) : x.N;
                        d.Facing = Math.Abs(Vector3.Dot(tan, x.N)) > 0.7f;          // it faces round the disc: riding goes through it
                    }
                }
                catch { }
                _hdDiscOf[x.Slot] = d;               // (only kept once the moving floors are known)
            }
            return d;
        }
        // a spot on the disc at radius r from its middle, the nearest to p (-1: none)
        private static int HdDiscSpot(HdDisc d, Vector3 p)
        {
            Vector3 c = d.Col.transform.position;
            int best = -1; float bestD = float.MaxValue;
            if (!_hdDiscSpots.TryGetValue(d.Key, out var spots) || _hdDiscSpotsFor != _nP.Count)
            {
                if (_hdDiscSpotsFor != _nP.Count) { _hdDiscSpots.Clear(); _hdDiscSpotsFor = _nP.Count; }
                spots = new List<int>();
                for (int i = 0; i < _nP.Count; i++) if (_nFloor[i] == d.Key) spots.Add(i);
                _hdDiscSpots[d.Key] = spots;
            }
            foreach (int i in spots)
            {
                Vector3 q = _nP[i] - c; q.y = 0f;
                if (Math.Abs(q.magnitude - d.R) > 0.8f) continue;
                float dd = (_nP[i] - p).sqrMagnitude;
                if (dd < bestD) { bestD = dd; best = i; }
            }
            return best;
        }
        private static int _hdRides, _hdRideLogs;
        // how much floor there is round a spot at its height (spots within 1.6 m): a wide floor has ~12, a walkway a block wide ~6
        private static readonly Dictionary<int, int> _hdRoom = new Dictionary<int, int>();
        private static int _hdRoomFor = -1;
        private static int HdRoom(int n)
        {
            if (_hdRoomFor != _nP.Count) { _hdRoom.Clear(); _hdRoomFor = _nP.Count; }
            if (_hdRoom.TryGetValue(n, out int k)) return k;
            Vector3 q = _nP[n];
            int ix = Mathf.RoundToInt((q.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((q.z - _nMin.z) / TtCell);
            k = 0;
            for (int jx = ix - 2; jx <= ix + 2; jx++)
                for (int jz = iz - 2; jz <= iz + 2; jz++)
                {
                    if (jx < 0 || jz < 0 || jx >= _nx || jz >= _nz) continue;
                    var col = _nCol[jz * _nx + jx];
                    if (col == null) continue;
                    foreach (int m in col)
                    {
                        Vector3 d = _nP[m] - q;
                        if (Math.Abs(d.y) < 0.4f && d.x * d.x + d.z * d.z <= 1.6f * 1.6f) k++;
                    }
                }
            _hdRoom[n] = k;
            return k;
        }
        private static readonly Dictionary<IntPtr, List<int>> _hdDiscSpots = new Dictionary<IntPtr, List<int>>();
        private static int _hdDiscSpotsFor = -1;
        // the stick that makes the bean really go along `dir` (unit, flat) on a floor moving at fv: as fast as it can that way
        // (16 Nov: "(dir * run - floor) / run", cut down to length when too long, turned the cut-down stick off the line)
        private static Vector3 HdAgainstFloor(Vector3 dir, Vector3 fv)
        {
            float uf = Vector3.Dot(dir, fv);
            float disc = uf * uf - fv.sqrMagnitude + RunSpeed * RunSpeed;
            Vector3 input = disc > 0f ? (dir * (uf + MathF.Sqrt(disc)) - fv) / RunSpeed : -(fv - dir * uf).normalized;
            if (input.sqrMagnitude > 1f) input.Normalize();
            return input;
        }

        // ---- picking a hoop ----
        private static void HdPick(Bot b, TtState s, HdState h, Vector3 p, int me, int team, float now)
        {
            h.PickAt = now + 0.6f + (float)_rng.NextDouble() * 0.4f;
            bool nav = NavReady && me >= 0;
            float bestV = float.MinValue; Hoops.Info bx = default; Vector3 bu = Vector3.zero, ba = Vector3.zero; int bn = -1; float beta = 0f; bool any = false;
            float bjd = -1f; bool bedge = false; int bmode = 0;
            int seen = 0, noRun = 0, unreach = 0, crowded = 0;
            foreach (var x in _hdHoops)
            {
                if (!x.Active) continue;
                if (x.Ptr == h.Ban && now < h.BanUntil) continue;
                seen++;
                bool spin = HdSpinning(x);
                var disc = nav ? HdDiscUnder(x) : default;
                if (disc.Ok && disc.Facing)
                {
                    int dn = HdDiscSpot(disc, p);
                    if (dn < 0) { noRun++; continue; }
                    float fd = HdFeetAim(x.C.y - _nP[dn].y, x.R);
                    if (float.IsNaN(fd)) { noRun++; continue; }
                    var Dd = HdField(dn);
                    float distD = Dd != null ? Dd[me] : HDist(p, _nP[dn]) * 1.4f + Math.Abs(_nP[dn].y - p.y) * 2f;
                    if (!(distD < float.PositiveInfinity)) { unreach++; continue; }
                    float etaD = distD / 8.5f + 3f;                                  // (+ on average half a turn of waiting)
                    float valD = x.Points / (etaD + 2.5f);
                    // others already on it: a teammate there leaves it to them; up to three from other teams can ride for it
                    int ridersOn = 0; bool mateOn = false;
                    foreach (var kv in _hd)
                    {
                        if (kv.Key == b.NetId || kv.Value.Hoop != x.Ptr || kv.Value.Slot != x.Slot) continue;
                        ridersOn++;
                        if (team >= 0 && Round.TeamOfPlaying(kv.Key) == team && kv.Value.Phase >= 2) mateOn = true;
                    }
                    if (mateOn) valD *= 0.05f;
                    if (ridersOn >= 3 && !(x.Ptr == h.Hoop && x.Slot == h.Slot)) { crowded++; continue; }
                    if (x.Ptr == h.Hoop && x.Slot == h.Slot) valD *= 1.3f;
                    valD *= 0.9f + (float)_rng.NextDouble() * 0.2f;
                    if (valD > bestV) { bestV = valD; bx = x; bu = x.N; ba = _nP[dn]; bn = dn; beta = etaD; any = true; }
                    continue;
                }
                for (int side = 0; side < (spin ? 1 : 2); side++)
                {
                    Vector3 u = side == 0 ? x.N : -x.N;
                    if (spin)
                    {
                        // (16 Nov: from whatever side it was on, then waiting for the hoop to come round: thousands of steps of
                        // standing about. Now: the way it'll be facing by the time we get there, on our side of it.)
                        float eta0 = HDist(p, x.C) / 8f + 0.6f;
                        Vector3 nPred = Quaternion.AngleAxis(HdSpinOf(x) * eta0, Vector3.up) * x.N;
                        u = Vector3.Dot(nPred, x.C - p) >= 0f ? nPred : -nPred;
                    }
                    if (u.sqrMagnitude < 0.5f) u = x.N;
                    float dist; int node = -1; Vector3 a; float feet; float[] Dc = null; float jd = -1f; bool edgeJ = false; int modeJ = 0;
                    if (nav)
                    {
                        if (_hdTakeFor != _nP.Count) { _hdTake.Clear(); _hdTakeFor = _nP.Count; }   // (the map grew: spots found again after GO)
                        if (spin) { node = HdTakeoff(x, u, out a, out feet, out _); jd = _hdLastJd; edgeJ = _hdLastEdge; modeJ = _hdLastMode; }
                        else if (_hdTake.TryGetValue((x.Slot, side), out var tk)) { node = tk.node; a = tk.a; feet = tk.feet; u = tk.u; jd = tk.jd; edgeJ = tk.edge; modeJ = tk.mode; }
                        else
                        {
                            node = HdWayIn(x, side, out u, out a, out feet, out string why);
                            jd = _hdLastJd; edgeJ = _hdLastEdge; modeJ = _hdLastMode;
                            _hdTake[(x.Slot, side)] = (node, a, feet, u, jd, edgeJ, modeJ);
                            if (_hdSlotLogs++ < 80)
                                HdLog($"[hoops-ai] hoop slot {x.Slot} ({x.C.x:0.0}, {x.C.y:0.0}, {x.C.z:0.0}) side {(side == 0 ? "+" : "-")}: " +
                                                (node >= 0 ? $"run-up at ({a.x:0.0}, {a.y:0.0}, {a.z:0.0}){(Vector3.Dot(u, side == 0 ? x.N : -x.N) < 0.99f ? $", {Vector3.Angle(u, side == 0 ? x.N : -x.N):0} degrees off straight" : "")}, " +
                                                              $"{(modeJ == 3 ? $"drop off the edge {jd:0.0} m out and dive" : modeJ == 2 ? $"jump off the edge {jd:0.0} m out and dive" : modeJ == 1 ? $"jump off the edge {jd:0.0} m out" : feet <= 0f ? "run through" : $"jump for feet +{feet:0.0}")}" : "no way in: " + why));
                        }
                        if (node < 0) { noRun++; continue; }
                        var D = spin ? null : HdField(node); Dc = D;
                        if (D != null) { dist = D[me]; if (!(dist < float.PositiveInfinity)) { unreach++; continue; } }
                        else dist = HDist(p, a) * 1.4f + Math.Abs(a.y - p.y) * 2f;      // (its table isn't worked out yet: a guess)
                    }
                    else
                    {
                        a = x.C - u * HdRun; a.y = p.y; feet = HdFeetAim(x.C.y - p.y, x.R);
                        if (float.IsNaN(feet)) { noRun++; continue; }
                        dist = HDist(p, a);
                    }
                    float eta = dist / 8.5f + 0.8f + (spin ? 0.8f : 0f);
                    // Who gets there first (16 Nov video: they all went for the same hoop in one big pack, the gold one most of all,
                    // and 147 times a bot lost its hoop to someone faster). Everyone, bots and players, by the way they'd run to
                    // the same run-up spot: someone who'll be there before us takes it. A teammate: then it's the team's anyway,
                    // go somewhere else. Someone from another team: we'd most likely lose the race. More so if they're already
                    // going for it (we know what the bots are after; a player close to it probably is).
                    float val = x.Points / (eta + 2.5f);
                    int ahead = 0;
                    foreach (var t in _ttBeans)
                    {
                        if (t.Id == b.NetId) continue;
                        float theirs = Dc != null && t.Node >= 0 ? Dc[t.Node] : HDist(t.Pos, a) * 1.4f + Math.Abs(t.Pos.y - a.y) * 2f;
                        if (!(theirs < dist - 1.5f)) continue;
                        bool going = _hd.TryGetValue(t.Id, out var o) ? (o.Hoop == x.Ptr && o.Slot == x.Slot) : HDist(t.Pos, x.C) < 8f;
                        bool runIn = going && o != null && o.Phase >= 2;
                        bool mate = team >= 0 && t.Team == team;
                        if (mate) val *= going ? 0.05f : 0.75f;
                        else if (going)
                        {
                            // (two or three from other teams can still go for the same hoop if they're close enough.)
                            // A race worth running: we're near it, and not far behind them. Otherwise they'll have it first.
                            bool race = dist < 15f && dist - theirs < 6f;
                            val *= race ? (runIn ? 0.6f : 0.85f) : (runIn ? 0.1f : 0.3f);
                        }
                        else val *= 0.7f;
                        if (++ahead >= 4) break;
                    }
                    // not one we'd almost surely lose: a teammate's already getting there first, or others are well ahead of us
                    // (16 Nov log: all 20 bots on the one hoop, over and over, while the rest stood there)
                    if (val < x.Points / (eta + 2.5f) * 0.12f) { crowded++; continue; }
                    // and never more than three on one hoop (one per team: teammates leave it to whoever's first)
                    int onIt = 0;
                    foreach (var kv in _hd) if (kv.Key != b.NetId && kv.Value.Hoop == x.Ptr && kv.Value.Slot == x.Slot) onIt++;
                    // (16 Nov: up on the narrow top walkways they just fell off: three waiting on a run-up spot a block wide
                    // push each other over the side. Where the run-up is narrow, one at a time.)
                    int cap = node >= 0 && HdRoom(node) < 8 ? 1 : 3;
                    if (onIt >= cap && !(x.Ptr == h.Hoop && x.Slot == h.Slot)) { crowded++; continue; }
                    // and a little towards its own end of the arena: players spread out, they don't all start from one spot
                    if (h.HasHome) val /= 1f + HDist(h.Home, x.C) / 60f;
                    if (x.Ptr == h.Hoop && x.Slot == h.Slot) val *= 1.3f;          // (no flip-flopping between two about as good)
                    val *= 0.9f + (float)_rng.NextDouble() * 0.2f;
                    if (val > bestV) { bestV = val; bx = x; bu = u; ba = a; bn = node; beta = eta; any = true; bjd = jd; bedge = edgeJ; bmode = modeJ; }
                }
            }
            _hdPicks++;
            if (!any)
            {
                // nothing it can get to: look again in a bit (not every step), and meanwhile wander, not back to the old spot
                _hdPickNone++;
                if (seen == 0) _hdNoneNoHoop++; else if (crowded > 0) _hdNoneCrowded++; else if (unreach == 0) _hdNoneNoRun++; else if (noRun == 0) _hdNoneUnreach++; else _hdNoneMixed++;
                if (_hdNoneLogs++ < 6)
                    HdLog($"[hoops-ai] bot {b.NetId} at ({p.x:0.0}, {p.y:0.0}, {p.z:0.0}) {(me < 0 ? "(not on the map)" : "")}: nothing to go for: " +
                                    $"{seen} hoop(s) up, {noRun} way(s) in with no run-up, {unreach} run-up(s) it can't get to from here, {crowded} someone else will get first");
                if (h.Hoop != IntPtr.Zero) { h.Hoop = IntPtr.Zero; h.Phase = 0; s.Goal = -1; s.NextFlee = 0f; s.Path.Clear(); }
                h.PickAt = now + 0.4f + (float)_rng.NextDouble() * 0.3f;
                return;
            }
            bool changed = bx.Ptr != h.Hoop || bx.Slot != h.Slot || Vector3.Dot(bu, h.U) < 0.7f;
            h.Hoop = bx.Ptr; h.Slot = bx.Slot; h.Gold = bx.Gold; h.Spin = HdSpinning(bx); h.U = bu; h.A = ba; h.ANode = bn; h.Eta = beta;
            h.AOut = Vector3.Dot(bx.C - ba, bu);
            h.EdgeD = bedge ? bjd : -1f; h.Mode = bmode; h.JumpAt = bjd;
            var bd = NavReady ? HdDiscUnder(bx) : default;
            bool ride = bd.Ok && bd.Facing;
            if (ride != h.Ride) changed = true;
            h.Ride = ride; h.Disc = bd.Key; h.RideR = bd.R;
            if (changed)
            {
                h.Phase = 1; h.StartedAt = now; h.PhaseAt = now; h.Jumped = false; h.LastPlane = float.NaN;
                s.Goal = bn; s.PathGoal = bn; s.PathAt = 0; s.ReplanAt = now + 2.5f; s.FailUntil = -1f;
                var D = bn >= 0 && !h.Spin ? HdField(bn) : null;
                if (D == null || !HdFieldPath(me, D, s.Path)) s.Path.Clear();
            }
        }

        // ---- nothing to go for: its own part of the arena ----
        // (16 Nov: they wandered off a few metres at a time from wherever they were, so the pack stayed a pack.) Each bot has
        // a home somewhere on the ground floor, its own; with nothing to go for it heads there and mills about near it.
        private static Vector3 HdIdle(TtState s, HdState h, Vector3 p, int me, float now)
        {
            if (!NavReady || me < 0) return Roam(s, p, me, now) * 0.7f;
            if (!h.HasHome)
            {
                float floorY = float.MaxValue;
                for (int i = 0; i < _nP.Count; i += 7) if (_nUp[i] > 0.95f) floorY = Math.Min(floorY, _nP[i].y);
                for (int tries = 0; tries < 200; tries++)
                {
                    int n = _rng.Next(_nP.Count);
                    if (_nUp[n] < 0.95f || _nSlide[n] || _nKin[n] || _nP[n].y > floorY + 2.5f) continue;
                    h.Home = _nP[n]; h.HasHome = true; break;
                }
                if (!h.HasHome) { h.Home = p; h.HasHome = true; }
            }
            if (h.HomeNode < 0 || now >= h.HomeAt || HDist(p, _nP[h.HomeNode]) < 1.5f)
            {
                h.HomeAt = now + 2.5f + (float)_rng.NextDouble() * 2f;
                // somewhere within a few metres of home
                Vector3 q = h.Home + new Vector3((float)_rng.NextDouble() * 8f - 4f, 0f, (float)_rng.NextDouble() * 8f - 4f);
                int n = HdFloorNear(q, h.Home.y, 1.5f);
                h.HomeNode = n >= 0 ? n : NavNodeAt(h.Home);
            }
            if (h.HomeNode < 0) return Roam(s, p, me, now) * 0.7f;
            return FollowTo(s, p, me, h.HomeNode, _nP[h.HomeNode], now) * 0.8f;
        }

        // ---- going for it ----
        private static Vector3 HoopGo(Bot b, TtState s, HdState h, Vector3 p, float now)
        {
            int me = NavNodeAt(p);
            int team = Round.TeamOfPlaying(b.NetId);
            // through one: scored
            if (h.Hoop != IntPtr.Zero && Hoops.ThroughAt.TryGetValue(b.NetId, out float th) && th >= h.StartedAt)
            {
                HdDone(b, h, true, now, default);
                return s.LastDir.sqrMagnitude > 0.01f ? s.LastDir : Vector3.zero;
            }
            Hoops.Info x = default; bool have = false;
            if (h.Hoop != IntPtr.Zero) foreach (var o in _hdHoops) if (o.Ptr == h.Hoop && o.Slot == h.Slot) { x = o; have = true; break; }
            if (h.Hoop != IntPtr.Zero && (!have || !x.Active))
            {
                // someone else got it (or it went): forget the way to it too (16 Nov: they kept walking to the old run-up spot)
                if (h.Phase == 3) HdDone(b, h, false, now, x);
                else { _hdLost++; h.Hoop = IntPtr.Zero; h.Phase = 0; }
                h.PickAt = 0f; s.Goal = -1; s.NextFlee = 0f; s.Path.Clear();
            }
            if (h.Phase <= 1 && now >= h.PickAt) HdPick(b, s, h, p, me, team, now);
            if (h.Hoop == IntPtr.Zero) return HdIdle(s, h, p, me, now);
            have = false;
            foreach (var o in _hdHoops) if (o.Ptr == h.Hoop && o.Slot == h.Slot) { x = o; have = true; break; }
            if (!have) return Vector3.zero;

            // the way through: a still hoop's own facing (whichever way we picked); a spinning one, the way we came at it
            Vector3 u = h.U;
            Vector3 toC = x.C - p;
            float dPlane = Vector3.Dot(toC, u);
            Vector3 lat3 = toC - u * dPlane; lat3.y = 0f;
            float lat = lat3.magnitude;
            int uA = NavNodeAt(p);
            // (16 Nov: running up or down the purple rims counted as "in the air", so the jump never went: "past it without going
            // through, in the air". On a slope the feet go up and down with the run.)
            bool grounded = uA >= 0 && Math.Abs(p.y - _nP[uA].y) < 0.45f && Math.Abs(s.VelW.y) < (_nUp[uA] < 0.95f ? 4.5f : 1.5f);

            if (h.Ride && (h.Phase == 1 || h.Phase == 2))
                return HdRideGo(b, s, h, x, p, me, uA, grounded, now);

            if (h.Phase == 1)
            {
                // still flying in: get to the run-up spot and wait there for it
                if (!x.Arrived && HDist(p, h.A) < 1.2f && grounded) { h.StartedAt = Math.Max(h.StartedAt, now - 2f); return Vector3.zero; }
                // in line already and on the right floor: go
                // (16 Nov: standing on the floor below the run-up spot counted as "there", and they jumped for a hoop 5-6 m
                // up from down there: on its floor (or about: a ramp), or not at all)
                bool onFloor = h.ANode < 0 || Math.Abs(p.y - _nP[h.ANode].y) < (_nUp[h.ANode] < 0.95f ? 0.9f : 0.5f);
                // (an edge jump can go from up to 2.6 m before the edge now, so the run-in starts further out for those)
                float lineOut = Math.Max(HdRun, h.AOut) + ((h.Mode == 1 || h.Mode == 2) && h.EdgeD > 0f ? Math.Max(1.0f, h.EdgeD + 2.8f - Math.Max(HdRun, h.AOut)) : 1.0f);
                bool onLine = dPlane > 1.4f && dPlane < lineOut && lat < 0.6f && grounded && onFloor;
                float near = h.ANode >= 0 && _nUp[h.ANode] < 0.95f ? 1.5f : 0.9f;     // (on a slope you can't stand still on the spot)
                if (x.Arrived && (onLine || (HDist(p, h.A) < near && grounded && onFloor)))
                {
                    h.Phase = 2; h.PhaseAt = now; h.Jumped = false; h.LastPlane = float.NaN; h.EdgeTraced = false;
                }
                else
                {
                    if (now - h.StartedAt > h.Eta * 2f + 6f)
                    {
                        _hdTimeouts++; h.Ban = h.Hoop; h.BanUntil = now + 4f; h.Hoop = IntPtr.Zero; h.Phase = 0; h.PickAt = 0f;
                        return Vector3.zero;
                    }
                    if (NavReady && h.ANode >= 0)
                    {
                        // the way there straight off its table (no searching): when off the route, or every couple of seconds
                        var Dp = h.Spin ? null : HdField(h.ANode);
                        if (Dp != null && me >= 0)
                        {
                            bool offR = s.Path.Count == 0 || s.PathAt >= s.Path.Count || (_nP[s.Path[Math.Min(s.PathAt, s.Path.Count - 1)]] - p).sqrMagnitude > 16f;
                            if ((offR || now >= s.ReplanAt - 0.05f || s.PathGoal != h.ANode) && HdFieldPath(me, Dp, s.Path))
                            { s.PathAt = 0; s.PathGoal = h.ANode; s.ReplanAt = now + 2.5f; s.FailUntil = -1f; }
                        }
                        return FollowTo(s, p, me, h.ANode, h.A, now);
                    }
                    Vector3 dA = h.A - p; dA.y = 0f;
                    return dA.sqrMagnitude > 0.01f ? dA.normalized : Vector3.zero;
                }
            }

            if (h.Phase == 2)
            {
                if (!x.Arrived) { h.Phase = 1; h.PhaseAt = now; return Vector3.zero; }
                // a spinning hoop: only set off when it'll be facing us by the time we get there
                if (h.Spin)
                {
                    float tArr = Math.Max(0f, dPlane) / 8.5f + 0.15f;
                    Vector3 nPred = Quaternion.AngleAxis(HdSpinOf(x) * tArr, Vector3.up) * x.N;
                    if (Math.Abs(Vector3.Dot(nPred, u)) < 0.9f && dPlane > 1.5f)
                    {
                        if (h.PhaseAt + 6f < now) { h.Ban = h.Hoop; h.BanUntil = now + 4f; h.Hoop = IntPtr.Zero; h.Phase = 0; h.PickAt = 0f; _hdTimeouts++; return Vector3.zero; }
                        _hdWaitSpin++;
                        Vector3 back = h.A - p; back.y = 0f;
                        return back.sqrMagnitude > 0.25f ? back.normalized * 0.5f : Vector3.zero;
                    }
                }
                // (16 Nov: a run-up 7.6 m out started the run-in, which then gave up for being "7.6 m out", every step)
                if (lat > 1.8f || dPlane > Math.Max(HdRun, h.AOut) + 2.5f || dPlane < -0.5f || now - h.PhaseAt > 3f)
                {
                    if (_hdBackLogs++ < 40)
                        HdLog($"[hoops-ai] bot {b.NetId} going round again at hoop {h.Slot}: " +
                              (lat > 1.8f ? $"{lat:0.0} m off its line" : dPlane > Math.Max(HdRun, h.AOut) + 2.5f ? $"{dPlane:0.0} m out" : dPlane < -0.5f ? "past it without going through" : "3 s on the run-in") +
                              $" (speed {new Vector3(s.VelW.x, 0f, s.VelW.z).magnitude:0.0} m/s, {(grounded ? "on the ground" : "in the air")})");
                    h.StartedAt = Math.Min(h.StartedAt, now);
                    HdBack(h, now);
                    return Vector3.zero;
                }
                float rel = x.C.y - p.y;
                float feet = HdFeetAim(rel, x.R);
                Vector3 target = x.C + u * 2.5f;
                Vector3 want = target - p; want.y = 0f; want = want.sqrMagnitude > 0.01f ? want.normalized : u;
                // On a spinning disc (16 Nov video: the gold hoop over the middle disc; they ran in, the disc carried them 2 m
                // off the line, they gave up, again and again): run so the way it really goes, disc and all, is the line.
                Vector3 floorV = Vector3.zero;
                if (grounded && uA >= 0 && _nKin[uA]) { floorV = SurfaceVel(p); floorV.y = 0f; }
                if (floorV.sqrMagnitude > 0.25f) want = HdAgainstFloor(want, floorV);
                s.RawUntil = now + 0.05f;
                if (h.Mode == 3)
                {
                    // a hoop down below the edge: walk off it (steady, not flat out) and dive at it on the way down
                    if (grounded && HdDropAhead(p, u, 0.5f) > 0.5f && Math.Abs(dPlane - h.EdgeD) < 1.5f)
                    { HdGoThrough(h, p, now, false, dPlane, 0f, rel, x.R); h.TakeoffY = p.y; }
                    return want * 0.75f;
                }
                if (float.IsNaN(feet) && (h.Mode == 1 || h.Mode == 2)) feet = HdApex - 0.1f;   // (off an edge: the edge decides, not a jump from here)
                if (float.IsNaN(feet))
                {
                    // (16 Nov: two stood stock still beside a hoop. Its run-up is at the foot of the purple rim and the jump
                    // goes from up the slope: from the foot it's "out of reach", so back they went, and in again, 9 000 times.
                    // Out of reach only counts where the jump goes from.)
                    // (16 Nov, 3rd round: 0.6 m short of the take-off they were still on the low floor before the slope up to it,
                    // "out of reach (5.0 m up)", three times and the hoop given up. Checked at the take-off spot itself.)
                    if (dPlane > Math.Max(h.JumpAt - 0.2f, 1.5f)) return want;
                    if (_hdBackLogs++ < 40) HdLog($"[hoops-ai] bot {b.NetId} going round again at hoop {h.Slot}: out of reach from here ({rel:0.0} m up)");
                    HdBack(h, now);
                    return Vector3.zero;
                }
                if (feet <= 0f)
                {
                    // low enough to run through (unless the floor stops before it: then off the edge, where the plan said)
                    if (grounded && dPlane > 0.3f && HdDropAhead(p, u, 0.6f) > 0.5f && (h.EdgeD < 0f || Math.Abs(dPlane - h.EdgeD) < 1.5f) && now >= s.NextHop)
                    {
                        s.JumpUntil = now + 0.3f; s.GapJumpUntil = s.JumpUntil; s.NextHop = now + 0.9f; s.AirAim = target; s.AirLockUntil = now + 1.6f;
                        if (h.Mode == 2 || dPlane > 3.6f) { s.JumpDiveAt = now + 0.32f; s.JumpDiveFromY = p.y; }
                        HdGoThrough(h, p, now, true, dPlane, 0f, rel, x.R);
                        h.CarryV = floorV; h.PressTouch = HdTouching(b, grounded, out h.PressSince, out h.PressCan);
                    }
                    else if (dPlane < 0.6f) { HdGoThrough(h, p, now, false, dPlane, 0f, rel, x.R); h.CarryV = floorV; }
                    return want;
                }
                // (16 Nov: right after GO the measured speed was still wild and they jumped 4-5 m out: kept to what a bean can run)
                float vh = Mathf.Clamp(Vector3.Dot(new Vector3(s.VelW.x, 0f, s.VelW.z), u), 5.5f, 10f);
                float takeoff = HdTakeoffDist(feet, vh);             // (+ a physics step or two before the jump's really off)
                // (or it's at the edge of what it's on: the way in is a jump off it)
                // (16 Nov: a step down on the way in was taken for "the edge": they jumped 4-5 m out and went through the hoop's
                // plane 3-7 m below it. Only where the plan said the jump is off an edge, or about where it'd go anyway.)
                // (and 16 Nov: they walked off the top walkways without jumping. The edge = the floor just ahead is more
                // than half a metre down, not "no floor within 1.3 m": the climbing frame just under the edge hid it.)
                float drop = grounded ? HdDropAhead(p, u, 0.6f) : 0f;
                bool atEdge = grounded && dPlane > 0.3f && drop > 0.5f &&
                              ((h.EdgeD > 0f && Math.Abs(dPlane - h.EdgeD) < 1.5f) || dPlane <= takeoff + 2.5f);
                bool timed = h.Mode == 0 && dPlane <= takeoff && dPlane > 0.15f;      // (an edge jump waits for the edge)
                // (16 Nov: at the top of the end ramps they just let themselves fall and never jumped. The
                // trace: the jump was asked for 0-0.6 m before the edge and they went off it with no height at all, 8 times out of
                // 9. Up a 16 degree slope at 8.5 m/s a bean flies off the crest and is still in the air over the short flat bit at
                // the top, where a jump does nothing. Off an edge the jump now goes from up to 1.6 m before it, while the bean
                // is really on the ground (the game's own ground check), as soon as a jump from there still comes through high
                // enough; at the edge itself only if that never happened.)
                // (2nd round, 22:25: one scored that way (jumped 4.6 m out, on the ground, rose 1.7 m in 0.2 s), one didn't: in the
                // air over the crest the whole 1.6 m, then pressed at the edge, 0.03 s after it was last on the ground: nothing,
                // fell. The window now starts 2.6 m before the edge, back on the slope where it's still on the ground, and
                // the game has to say it can jump right then.)
                bool touching = HdTouching(b, grounded, out float since, out bool canJump);
                bool early = false;
                bool edgeMode = (h.Mode == 1 || h.Mode == 2) && h.EdgeD > 0f;
                float fNow = float.NaN, need = float.NaN;
                if (edgeMode && dPlane > h.EdgeD - 0.3f && dPlane <= h.EdgeD + 2.6f)
                {
                    HdRange(rel, x.R, out float lo, out float hi);
                    fNow = HdFlyFeet(dPlane, vh, h.Mode == 2 || dPlane > 3.6f); need = lo + 0.15f;
                    early = touching && canJump && fNow >= lo + 0.15f && fNow <= hi - 0.1f;
                }
                // (3rd round: 6 of 7 tries at the top hoops still went off
                // the edge with no jump, "NOT on the ground, game said it couldn't jump". The two that scored there had both
                // slowed down to line up at the top first. Flat out up the slope a bean skips: every touch is a landing, and
                // right after a landing the game won't jump (landingJumpDelay 0.05 s), so it never gets a frame where it can.
                // The last bit up a slope to an edge jump is taken at 60%; the dive still carries it the rest of the way.)
                bool slowUp = edgeMode && !h.Jumped && uA >= 0 && _nUp[uA] < 0.985f && dPlane <= h.EdgeD + 3.5f && dPlane > h.EdgeD - 0.3f;
                // per-step trace of the last few metres before an edge jump, for the first few tries a round
                if (edgeMode && dPlane <= h.EdgeD + 3.5f && (h.EdgeTraced || _hdEdgeTraces < 10))
                {
                    if (!h.EdgeTraced)
                    {
                        h.EdgeTraced = true; _hdEdgeTraces++;
                        HdLog($"[hoops-ai] edge trace {_hdEdgeTraces}: bot {b.NetId} at hoop {h.Slot}, edge {h.EdgeD:0.0} m out (mode {h.Mode}); " +
                              "d = to its plane, T = game says on the ground, J = game says it can jump");
                    }
                    float raw = Vector3.Dot(new Vector3(s.VelW.x, 0f, s.VelW.z), u);
                    HdLog($"[hoops-ai]   {b.NetId} d {dPlane:0.00} y {p.y:0.00} speed {raw:0.0} vy {s.VelW.y:+0.0;-0.0} slope {(uA >= 0 ? _nUp[uA] : -1f):0.00} " +
                          $"{(touching ? "T" : "-")}{(canJump ? "J" : "-")} since {since:0.00} drop {drop:0.0}" +
                          (float.IsNaN(fNow) ? "" : $" fly {fNow:+0.00;-0.00} need {need:+0.00;-0.00}") + (slowUp ? " slow" : "") +
                          ((((grounded && (timed || atEdge)) || early) && now >= s.NextHop) ? (early ? " JUMP (early)" : " JUMP (edge)") : ""));
                }
                if (((grounded && (timed || atEdge)) || early) && now >= s.NextHop)
                {
                    s.JumpUntil = now + 0.3f; s.GapJumpUntil = s.JumpUntil; s.NextHop = now + 0.9f;
                    s.AirAim = target; s.AirLockUntil = now + 1.6f;
                    // a long one: dive at the top of the jump for the extra reach
                    if (h.Mode == 2 || ((atEdge || early) && dPlane > 3.6f)) { s.JumpDiveAt = now + 0.32f; s.JumpDiveFromY = p.y; }
                    HdGoThrough(h, p, now, true, dPlane, feet, rel, x.R);
                    h.CarryV = floorV; h.PressTouch = touching; h.PressSince = since; h.PressCan = canJump;
                }
                else if (dPlane <= 0.15f && grounded)
                {
                    // too close to jump in time: go round and try again
                    if (_hdBackLogs++ < 40) HdLog($"[hoops-ai] bot {b.NetId} going round again at hoop {h.Slot}: got right up to it without jumping (needed feet +{feet:0.0}, speed {vh:0.0} m/s)");
                    HdBack(h, now);
                }
                return slowUp && h.Phase == 2 ? want * 0.6f : want;
            }

            // Phase 3: through it. Straight on; note the height and how far off the middle as we cross it.
            s.RawUntil = now + 0.05f;
            if (h.Mode == 3 && !h.Jumped)
            {
                // falling towards a hoop below: face it, and dive when we're about level with its middle (or about to drop
                // below it short of it). A dive goes forward from where the bean faces.
                Vector3 toH = x.C - p; toH.y = 0f;
                float mid = p.y + 0.8f;
                bool level = mid <= x.C.y + 0.6f;
                bool short_ = mid < x.C.y + 1.5f && dPlane > 1.5f;
                if ((level || short_) && dPlane > 0.2f && s.DiveUntil < now && !h.Dived) { s.DiveUntil = now + 0.15f; h.Dived = true; }
                if (!float.IsNaN(h.LastPlane) && h.LastPlane > 0f && dPlane <= 0f) { h.CrossFeet = p.y - h.TakeoffY; h.CrossOff = lat; }
                h.LastPlane = dPlane;
                if (dPlane < -1.5f || now - h.TookOffAt > 2.5f) HdDone(b, h, false, now, x);
                return toH.sqrMagnitude > 0.01f ? toH.normalized : u;
            }
            if (!float.IsNaN(h.LastPlane) && h.LastPlane > 0f && dPlane <= 0f) { h.CrossFeet = p.y - h.TakeoffY; h.CrossOff = lat; }
            h.LastPlane = dPlane;
            if (h.Jumped && float.IsNaN(h.Rise) && now - h.TookOffAt >= 0.2f) h.Rise = p.y - h.TakeoffY;
            if (dPlane < -1.5f || now - h.TookOffAt > 1.6f) HdDone(b, h, false, now, x);
            // (jumped off the disc: it still carries us sideways in the air; lean against that)
            if (h.CarryV.sqrMagnitude > 0.25f) return HdAgainstFloor(u, h.CarryV);
            return u;
        }

        private static Vector3 HdRideGo(Bot b, TtState s, HdState h, Hoops.Info x, Vector3 p, int me, int uA, bool grounded, float now)
        {
            var d = HdDiscUnder(x);
            if (!d.Ok || d.Col == null) { h.Ride = false; h.Phase = 1; return Vector3.zero; }
            bool onDisc = grounded && uA >= 0 && _nFloor[uA] == d.Key;
            if (h.Phase == 1)
            {
                if (onDisc) { h.Phase = 2; h.PhaseAt = now; h.RideOffAt = -1f; _hdRides++; return Vector3.zero; }
                if (now - h.StartedAt > h.Eta * 2f + 6f) { _hdTimeouts++; h.Ban = h.Hoop; h.BanUntil = now + 4f; h.Hoop = IntPtr.Zero; h.Phase = 0; h.PickAt = 0f; return Vector3.zero; }
                if (!x.Arrived && HDist(p, h.A) < 1.5f) return Vector3.zero;
                var Dp = HdField(h.ANode);
                if (Dp != null && me >= 0 && (s.Path.Count == 0 || s.PathGoal != h.ANode || now >= s.ReplanAt - 0.05f) && HdFieldPath(me, Dp, s.Path))
                { s.PathAt = 0; s.PathGoal = h.ANode; s.ReplanAt = now + 2.5f; s.FailUntil = -1f; }
                return FollowTo(s, p, me, h.ANode, h.A, now);
            }
            // riding: off the disc for more than a moment = back to getting on it; a whole lot of turns = give up
            if (!onDisc)
            {
                if (h.RideOffAt < 0f) h.RideOffAt = now;
                else if (now - h.RideOffAt > 0.6f) { h.Phase = 1; h.PickAt = 0f; return Vector3.zero; }
            }
            else h.RideOffAt = -1f;
            if (now - h.PhaseAt > 9f) { _hdTimeouts++; h.Ban = h.Hoop; h.BanUntil = now + 4f; h.Hoop = IntPtr.Zero; h.Phase = 0; h.PickAt = 0f; return Vector3.zero; }
            Vector3 c = d.Col.transform.position;
            Vector3 fv = FloorVelAt(d.Key, d.Col, p); fv.y = 0f;                       // the disc's own speed here
            Vector3 rad = p - c; rad.y = 0f;
            float r = rad.magnitude;
            Vector3 radN = r > 0.01f ? rad / r : Vector3.forward;
            float v = fv.magnitude;
            Vector3 tan = v > 0.3f ? fv / v : Vector3.Cross(Vector3.up, radN);
            // hold the circle: steer in or out, nothing along it (the disc carries us; a little with it to get there sooner)
            float er = r - h.RideR;
            Vector3 want = radN * Mathf.Clamp(-er * 0.9f, -0.7f, 0.7f) + tan * 0.15f;
            // when to jump: how far round the circle the hoop still is, the way the disc goes
            Vector3 hr = x.C - c; hr.y = 0f;
            // (in the flat x-z plane: which way round the disc carries us, from its velocity here, and how far the hoop's angle
            // is from ours that way round)
            float turn = rad.x * tan.z - rad.z * tan.x;                               // > 0: the angle atan2(z, x) grows
            float aB = MathF.Atan2(rad.z, rad.x), aH = MathF.Atan2(hr.z, hr.x);
            float ahead = (aH - aB) * (turn >= 0f ? 1f : -1f);
            while (ahead < 0f) ahead += 2f * MathF.PI;
            while (ahead >= 2f * MathF.PI) ahead -= 2f * MathF.PI;
            float arc = ahead * h.RideR;
            float rel = x.C.y - p.y;
            float feet = HdFeetAim(rel, x.R);
            if (float.IsNaN(feet)) feet = HdApex - 0.1f;
            float vt = Math.Max(v + 1.4f, 3f);                                          // (the disc, plus our own nudge with it)
            float takeoff = feet <= 0f ? 0.3f : vt * (HdTimeTo(feet) + 0.03f) + vt * 0.04f;
            if (onDisc && Math.Abs(er) < 1.2f && arc <= takeoff && arc > 0.05f && now >= s.NextHop)
            {
                s.JumpUntil = now + 0.3f; s.GapJumpUntil = s.JumpUntil; s.NextHop = now + 0.9f;
                h.U = Vector3.Dot(x.N, tan) >= 0f ? x.N : -x.N;
                HdGoThrough(h, p, now, true, arc, feet, rel, x.R);
                h.CarryV = fv;
                if (_hdRideLogs++ < 20) HdLog($"[hoops-ai] bot {b.NetId} jumps off the disc for hoop {h.Slot}: {arc:0.0} m round from it, {er:+0.0;-0.0} m off its circle (r {h.RideR:0.0}), disc {v:0.0} m/s, aiming feet +{feet:0.0}");
            }
            s.RawUntil = now + 0.05f;
            return want;
        }

        // how far down the floor is just ahead (99: none within 12 m); hoop rings don't count as floor
        private static float HdDropAhead(Vector3 p, Vector3 dir, float ahead)
        {
            Vector3 o = p + dir * ahead + Vector3.up * 0.6f;
            for (int i = 0; i < 3; i++)
            {
                if (!Physics.Raycast(o, Vector3.down, out RaycastHit h, 12f, _navMask, QueryTriggerInteraction.Ignore)) return 99f;
                var c = h.collider;
                if (c != null && c.name != null && c.name.StartsWith("PB_Hoop")) { o = h.point - Vector3.up * 0.05f; continue; }
                return h.normal.y > 0.5f ? p.y - h.point.y : 99f;
            }
            return 99f;
        }

        // (16 Nov: on the ramps up the far ends they try to get up, turn in a circle and fall off. What a bot on
        // a ramp up there is doing, every 0.4 s, and what happens when it comes off: to see what really goes on.)
        private static int _hdTraceLogs;
        private static void HdTrace(Bot b, TtState s, HdState h, Vector3 p, Vector3 wantPre, Vector3 want, float now)
        {
            if (_hdTraceLogs >= 400 || !NavReady) return;
            int u = NavNodeAt(p);
            bool onRamp = u >= 0 && _nUp[u] < 0.97f && _nP[u].y > _ttFloorY + 2f && Math.Abs(p.y - _nP[u].y) < 0.6f;
            bool high = p.y > _ttFloorY + 3f;
            if (h.WasHigh && !high && p.y < _ttFloorY + 1f)
            {
                _hdTraceLogs++;
                HdLog($"[hoops-ai] ramp: bot {b.NetId} came down off the high part, now at ({p.x:0.0}, {p.y:0.0}, {p.z:0.0}); phase {h.Phase} hoop {(h.Hoop == IntPtr.Zero ? -1 : h.Slot)}");
            }
            h.WasHigh = high;
            if (!onRamp || now < h.TraceAt) return;
            h.TraceAt = now + 0.4f;
            _hdTraceLogs++;
            float steer = wantPre.sqrMagnitude > 0.01f && want.sqrMagnitude > 0.01f ? Vector3.SignedAngle(wantPre, want, Vector3.up) : 0f;
            Vector3 v = s.VelW; v.y = 0f;
            int nxt = s.Path.Count > 0 && s.PathAt < s.Path.Count ? s.Path[s.PathAt] : -1;
            HdLog($"[hoops-ai] ramp: bot {b.NetId} phase {h.Phase} hoop {(h.Hoop == IntPtr.Zero ? -1 : h.Slot)} at ({p.x:0.0}, {p.y:0.0}, {p.z:0.0}) slope {_nUp[u]:0.00}, " +
                  $"heading ({want.x:0.0}, {want.z:0.0}){(Math.Abs(steer) > 5f ? $" (steered {steer:0} deg off its way)" : "")}{(now < s.StuckUntil ? " [unsticking]" : "")}, " +
                  $"moving {v.magnitude:0.0} m/s ({(v.sqrMagnitude > 0.01f ? Vector3.SignedAngle(want, v, Vector3.up) : 0f):0} deg off its heading), " +
                  $"next spot {(nxt < 0 ? "none" : $"({_nP[nxt].x:0.0}, {_nP[nxt].y:0.0}, {_nP[nxt].z:0.0})")} {s.PathAt}/{s.Path.Count}");
        }

        private static void HdBack(HdState h, float now)
        {
            _hdBackOff++; h.Phase = 1; h.PickAt = 0f;
            if (now - h.BacksSince > 6f) { h.BacksSince = now; h.Backs = 0; }
            if (++h.Backs >= 3) { h.Ban = h.Hoop; h.BanUntil = now + 6f; h.Hoop = IntPtr.Zero; h.Phase = 0; h.Backs = 0; }
        }

        private static void HdGoThrough(HdState h, Vector3 p, float now, bool jumped, float dPlane, float feet, float rel, float r)
        {
            h.Phase = 3; h.Jumped = jumped; h.TookOffAt = now; h.TakeoffY = p.y; h.JumpD = dPlane; h.FeetAim = feet; h.Rel = rel; h.R = r;
            h.CrossFeet = float.NaN; h.CrossOff = float.NaN; h.LastPlane = dPlane; h.CarryV = Vector3.zero; h.Dived = false;
            h.Rise = float.NaN; h.PressTouch = true; h.PressCan = true; h.PressSince = -1f;
            h.Tries++; _hdTries++;
        }

        private static void HdDone(Bot b, HdState h, bool scored, float now, Hoops.Info x)
        {
            if (scored) { h.Scored++; _hdScores++; } else _hdMisses++;
            _hdTryLogs++;
            HdLog($"[hoops-ai] bot {b.NetId} {(scored ? "SCORED" : "missed")} {(h.Gold ? "gold " : "")}hoop {h.Slot}{(h.Spin ? " (spinning)" : "")}: " +
                                (h.Phase == 3 || scored
                                    ? $"{(h.Mode == 3 ? $"dropped off {h.JumpD:0.0} m before it{(h.Dived ? " and dived" : "")}" : h.Jumped ? $"jumped {h.JumpD:0.0} m before it{(h.Mode == 2 ? " (+dive)" : h.Mode == 1 ? " (off the edge)" : "")} aiming feet +{h.FeetAim:0.0}" : "ran through")}; its middle {h.Rel:+0.0;-0.0} above take-off, half-height {h.R:0.0}; " +
                                      $"crossed {(float.IsNaN(h.CrossFeet) ? "(not seen)" : $"with feet {h.CrossFeet:+0.0;-0.0}, {h.CrossOff:0.0} m off its middle")}" +
                                      (h.Jumped ? $"; rose {(float.IsNaN(h.Rise) ? "(not measured)" : $"{h.Rise:+0.0;-0.0} m")} in its first 0.2 s, " +
                                                  $"{(h.PressTouch ? "on the ground" : "NOT on the ground")} when it jumped{(h.PressSince >= 0f ? $" ({h.PressSince:0.00} s since grounded)" : "")}{(h.PressCan ? "" : ", game said it couldn't jump")}" : "")
                                    : "it went before we got there") +
                                $"; {now - h.StartedAt:0.0} s since picking it");
            h.Hoop = IntPtr.Zero; h.Phase = 0; h.PickAt = 0f; h.Jumped = false;
        }

        // ---- every physics step, per bot ----
        private static void HoopsThink(Bot b, MotorTaskCollection tasks, float now)
        {
            if (!_tt.TryGetValue(b.NetId, out var s)) { TailSetup(b); s = _tt[b.NetId]; }
            if (!_hd.TryGetValue(b.NetId, out var h)) _hd[b.NetId] = h = new HdState();
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            var grab = tasks.GetTask<MotorTaskGrab>();
            Vector3 p = b.Agent.transform.position;
            bool playing = Round.Running && now >= Round.GoTime && Round.IsPlayingNetId(b.NetId);
            if (grab != null) grab.isRequested = false;
            if (!playing)
            {
                if (mv != null) mv.isRequested = false;
                if (jump != null) jump.isRequested = false;
                if (dive != null) dive.isRequested = false;
                return;
            }
            if (_hdStartAt < 0f) _hdStartAt = now;
            NewStep();
            TailGather();
            HoopsGather();
            HdBuildFields();
            if (!_hdListed && NavReady && _hdHoops.Count > 0) HdList();
            HdLogJumpData(b);
            if (NavReady) CheckJump(s, p, now);
            if (s.LastPT >= 0f && now - s.LastPT > 0.001f) s.VelW = Vector3.Lerp(s.VelW, (p - s.LastP) / (now - s.LastPT), 0.5f);
            s.LastP = p; s.LastPT = now;

            Vector3 want = HoopGo(b, s, h, p, now);
            bool committed = h.Phase >= 2;

            // stuck (pressing on and not getting anywhere): a second in another direction, with a hop, then a new route
            if (now >= s.LastMoveCheck)
            {
                // (16 Nov: on the ramps up to the top they turned in a circle and fell off. Climbing against the conveyor is slow,
                // that read as stuck, and "stuck" meant a hop and a turn of 70-130 degrees: straight off the side. On a slope or a
                // belt: a small turn, no hop, and slow counts as moving.)
                int us = NavNodeAt(p);
                bool slopeOrBelt = us >= 0 && (_nUp[us] < 0.95f || (_nKin[us] && !_moverCols.Contains(_nFloor[us])));
                float stuckD = slopeOrBelt ? 0.25f : 0.5f;
                if (!committed && s.LastMoveCheck > 0f && want.sqrMagnitude > 0.25f && (p - s.LastPos).sqrMagnitude < stuckD * stuckD && now >= s.StuckUntil && now >= s.AirLockUntil)
                {
                    s.StuckUntil = now + 0.8f;
                    float turn = slopeOrBelt ? 15f + (float)_rng.NextDouble() * 15f : 70f + (float)_rng.NextDouble() * 60f;
                    s.StuckDir = Quaternion.Euler(0f, (_rng.NextDouble() < 0.5 ? -1f : 1f) * turn, 0f) * want.normalized;
                    if (!slopeOrBelt) s.JumpUntil = now + 0.2f;
                    s.ReplanAt = 0f;
                }
                s.LastPos = p; s.LastMoveCheck = now + 1.2f;
            }
            if (now < s.StuckUntil && !committed) want = s.StuckDir;

            // turn like a player: fast, not instant (straight at once when lining up through a hoop)
            if (want.sqrMagnitude > 0.0004f)
            {
                float mag = Mathf.Min(want.magnitude, 1f);
                Vector3 wdir = want.normalized;
                bool sharp = committed || now < s.StuckUntil || now < s.RawUntil || s.LastDir.sqrMagnitude < 0.01f;
                if (!sharp)
                {
                    float rate = 540f * Mathf.Deg2Rad * Math.Max(Time.fixedDeltaTime, 0.005f);
                    wdir = Vector3.RotateTowards(s.LastDir.normalized, wdir, rate, 0f);
                }
                s.LastDir = wdir;
                want = wdir * mag;
            }
            // in the air after a jump on the route: straight at where it lands (not while going through a hoop: that's its own line)
            if (!committed && now < s.AirLockUntil && now >= s.LaunchUntil)
            {
                int uA = NavNodeAt(p);
                bool down = uA >= 0 && Math.Abs(p.y - _nP[uA].y) < 0.25f && now > s.AirLockUntil - 1.0f && s.VelW.y > -0.5f && s.VelW.y < 0.5f;
                if (down) s.AirLockUntil = 0f;
                else
                {
                    Vector3 toL = s.AirAim - p; toL.y = 0f;
                    if (toL.sqrMagnitude > 0.04f) { want = toL.normalized; s.RawUntil = now + 0.05f; }
                }
            }
            Vector3 wantPre = want;
            if (now >= s.RawUntil) want = Steer(s, p, want, now);
            if (now >= s.RawUntil) want = OnMover(p, want);
            if (now >= s.LaunchUntil && now >= s.AirLockUntil && !committed) want = WithSpin(p, want);
            want.y = 0f;
            if (want.sqrMagnitude > 1f) want.Normalize();
            want *= now < s.RawUntil || committed ? 1f : s.Speed;
            if (mv != null) { mv.DesiredMove = want; mv.isRequested = want.sqrMagnitude > 0.0004f; }
            HdTrace(b, s, h, p, wantPre, want, now);
            // never jump on a slope (you slip back), except a jump that's part of the way (or through a hoop)
            if (now < s.JumpUntil && now >= s.GapJumpUntil)
            {
                int under = NavNodeAt(p);
                if (under >= 0 && _nUp[under] < 0.9f) s.JumpUntil = 0f;
            }
            if (jump != null) jump.isRequested = now < s.JumpUntil;
            if (s.JumpDiveAt > 0f && now >= s.JumpDiveAt)
            {
                if (p.y > s.JumpDiveFromY + 0.4f && now < s.AirLockUntil) { s.DiveUntil = now + 0.15f; s.JumpDiveAt = -1f; }
                else if (now > s.JumpDiveAt + 0.3f) s.JumpDiveAt = -1f;
            }
            if (dive != null) dive.isRequested = now < s.DiveUntil;

            if (now >= _hdLogAt)
            {
                _hdLogAt = now + 10f;
                var sb = new System.Text.StringBuilder($"[hoops-ai] {now - _hdStartAt:0} s: ");
                int active = 0, gold = 0, flying = 0; foreach (var x in _hdHoops) { if (x.Active) active++; if (x.Gold) gold++; if (!x.Arrived) flying++; }
                sb.Append($"{active} hoop(s) up ({gold} gold, {flying} still flying in); bots: {_hdTries} tries, {_hdScores} scored, {_hdMisses} missed, {_hdLost} lost to someone else, " +
                          $"{_hdTimeouts} gave up getting there, {_hdBackOff} went round again, {_hdRides} rode a disc, {_hdWaitSpin} steps waiting for a spinning one; doing:");
                var doing = new int[4]; foreach (var o in _hd.Values) doing[Mathf.Clamp(o.Phase, 0, 3)]++;
                sb.Append($" {doing[0]} looking, {doing[1]} on the way, {doing[2]} running in, {doing[3]} going through; map {(NavReady ? "ready" : "not ready")}; " +
                          $"{_hdPicks} picks, {_hdPickNone} found nothing ({_hdNoneNoHoop} no hoop up, {_hdNoneCrowded} others getting there first, {_hdNoneNoRun} no run-up to any, {_hdNoneUnreach} none reachable, {_hdNoneMixed} mixed); " +
                          $"{_hdFieldRuns} distance tables ({(_hdFieldRuns > 0 ? _hdFieldMs / _hdFieldRuns : 0):0.0} ms each), {_hdWant.Count} waiting");
                HdLog(sb.ToString());
                var up = new System.Text.StringBuilder("[hoops-ai] hoops up:");
                foreach (var x in _hdHoops)
                {
                    if (!x.Active) continue;
                    var key = (x.Ptr, x.Slot);
                    if (!_hdUpSince.TryGetValue(key, out float since)) since = now;
                    int on = 0, runIn = 0; foreach (var o in _hd.Values) if (o.Hoop == x.Ptr && o.Slot == x.Slot) { on++; if (o.Phase >= 2) runIn++; }
                    bool r0 = _hdTake.TryGetValue((x.Slot, 0), out var t0) && t0.node >= 0, r1 = _hdTake.TryGetValue((x.Slot, 1), out var t1) && t1.node >= 0;
                    bool known = _hdTake.ContainsKey((x.Slot, 0));
                    up.Append($" {x.Slot}{(x.Gold ? "g" : "")}{(x.Arrived ? "" : "(flying in)")} up {now - since:0}s {on} bot(s){(runIn > 0 ? $" ({runIn} running in)" : "")} " +
                              $"{(HdSpinning(x) ? "spinning" : !known ? "not looked at" : r0 && r1 ? "2 ways in" : r0 || r1 ? "1 way in" : "NO WAY IN")};");
                }
                HdLog(up.ToString());
            }
            // when each hoop came up (for the line above)
            foreach (var x in _hdHoops) if (x.Active && !_hdUpSince.ContainsKey((x.Ptr, x.Slot))) _hdUpSince[(x.Ptr, x.Slot)] = now;
        }

        // once the map's in and the hoops are up: each hoop, and the way in from each side (or why there's none)
        private static void HdList()
        {
            _hdListed = true;
            var sb = new System.Text.StringBuilder($"[hoops-ai] {_hdHoops.Count} hoop(s) out:");
            foreach (var x in _hdHoops)
            {
                sb.Append($" [{x.Slot}{(x.Gold ? " gold" : "")}{(x.Active ? "" : " not up yet")}] middle ({x.C.x:0.0}, {x.C.y:0.0}, {x.C.z:0.0}) facing ({x.N.x:0.00}, {x.N.z:0.00}) " +
                          $"half-height {x.R:0.0} half-width {x.W:0.0} spin {HdSpinOf(x):0} deg/s;");
                for (int side = 0; side < 2; side++)
                {
                    int n = HdWayIn(x, side, out Vector3 u, out Vector3 a, out float feet, out string why);
                    if (n < 0)
                    {
                        Vector3 q = x.C - u * HdRun;
                        string fl = Physics.Raycast(new Vector3(q.x, x.C.y + 3f, q.z), Vector3.down, out RaycastHit rh, 30f, _navMask, QueryTriggerInteraction.Ignore)
                            ? $"floor {rh.point.y - x.C.y:+0.0;-0.0} from its middle ('{rh.collider.name}' up {rh.normal.y:0.00})" : "no floor";
                        sb.Append($" side {(side == 0 ? "+" : "-")}: no way in: {why} ({fl} {HdRun} m out);");
                        _hdNoWay++;
                    }
                    else sb.Append($" side {(side == 0 ? "+" : "-")}: run-up at ({a.x:0.0}, {a.y:0.0}, {a.z:0.0}), middle {x.C.y - a.y:+0.0} above it, {(feet <= 0f ? "run through" : $"jump for feet +{feet:0.0}")};");
                }
            }
            HdLog(sb.ToString());
        }
    }
}
