// Jump Club and Jump Showdown: our bot brain. Same map idea: beams spin round a middle post over a
// round platform; the low beam has to be jumped over, the high one passes over a standing bean's head and knocks a
// jumping one off. Jump Showdown also drops the platform's pieces one by one until a few are left.
//
// How a bot plays it:
//   - At the start, each spinning thing in the level (COMMON_Rotator / RotatingRigidBody) is turned into a map of
//     where its colliders are, around its post: rings every 0.5 m, every 2 degrees, the top of whatever is there.
//     Low (top under 1.4 m above the floor) = jump over it; high (above) = don't be in the air when it comes.
//     Rings that are full all the way round are the post or the floor, not a beam.
//   - Every step it reads how far each spinner has turned and how fast (they speed up), and from that how long until
//     a low beam and a high beam reach where it stands. It jumps when the low beam is its "lead" away (~0.2 s, each
//     bot a bit different, a bit sloppier the faster the beams go), unless the high beam would arrive while it's up.
//   - Now and then it simply misses a jump (more often as the beams speed up and the round goes on), so a round ends.
//   - It jogs about the platform, and when the high and the low beam are about to line up over it, moves to where
//     they don't. A slow low beam it runs at and hops over instead of waiting to be shoved. On Jump Showdown it moves
//     off a piece that starts shaking, to the nearest piece that isn't.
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
        private sealed class Spinner
        {
            public Transform T; public Vector3 Pivot; public string Name;
            public float Yaw0, LastYaw, Omega, LastAt = -1f;        // Omega: how fast it turns in the world, degrees per second (+ = yaw going up)
            // The map is kept in the spinner's own frame (angle round the world-up axis as the spinner sees it), so it
            // doesn't matter how the thing is rotated (Unity's euler angles can't be trusted for one that's flipped over).
            public Vector3 UpL, E1, E2; public float LastLA = float.NaN, OmegaL;   // OmegaL: how fast a fixed world point turns in that frame
            public const int Rings = 64, Steps = 180;               // 0.5 m rings up to 32 m, 2 degrees
            public sbyte[,] Kind = new sbyte[Rings, Steps];         // 0 nothing, 1 low beam, 2 high beam a jumping bean hits,
                                                                    // 3 high beam so low underneath it hits a standing bean too, 4 high beam out of reach
            public float[] Under = new float[Rings];                // lowest underside of the high beam on each ring (m above the floor), 99 none
            public bool[] Wall = new bool[Rings];
            public Matrix4x4 W2L; public float W2LAt = float.NaN;    // its worldToLocalMatrix, read once a physics step (LocalAngle)
        }
        private static readonly List<Spinner> _spinners = new List<Spinner>();
        private static int _jcLoad = -1; private static float _jcFloor, _jcStart = -1f, _jcLogAt;
        private static int _jcMigrates, _jcJumps, _jcMisses, _jcHeld, _jcDodges, _jcEdge, _jcStuck, _jcGapTries, _jcGapJumps, _jcRuns, _jcPushJumps, _jcMapMiss, _jcGapFail;
        private static float _jcOuter = 15f, _jcInner = 3f; private static int _jcLowSpin = -1;
        private static float[] _jsAngle = new float[0];
        private static readonly List<(Collider c, Vector3 center)> _jsPieces = new List<(Collider, Vector3)>();
        private static readonly List<JumpShowdown_Platform> _jsPlatforms = new List<JumpShowdown_Platform>();
        private static float[] _jsShakeAt = new float[0];

        private sealed class JcState
        {
            public Vector3 Home, Spot; public float NextSpot, Lead, Sloppy, NextJumpOk, MissUntil = -1f, LastLow = 99f;
            public bool PassDecided;
            public Vector3 LastPos, Vel; public float LastAt = -1f, NextEval, ChargeUntil, HoldSpotUntil;
            public Vector3 ChargeDir;
            public float TouchSince = -1f, DbgLow, DbgHigh, DbgTtc; public bool Reported; public Vector3 LastGround; public string DbgWhat = "";
            public float MigrateUntil, NextMigrateCheck, MigAng, MigR; public int MigDir;
            public bool Stander, WasGrabbed; public float NoJumpUntil;
            public int Run; public Vector3 RunDir; public float RunUntil, RunSpeed;
            public int GapPhase; public float GapT; public Vector3 GapRun, GapLaunch, GapLand;
            public float EscapeEval, AwayAt; public Vector3 Away; public int Gaps; public int Mode, LapDir; public float LapR, LapSpeed, ArcLo, ArcHi;   // 0 wander a spot, 1 laps of the ring, 2 back and forth over a run of pieces
        }
        private static readonly Dictionary<uint, JcState> _jc = new Dictionary<uint, JcState>();

        public static bool IsJumpClubRound => Show.CurrentRound == "knockout_jump_club" || Show.CurrentRound == "knockout_jump_showdown";

        private static void JumpClubSetup(Bot b)
        {
            var s = new JcState
            {
                Home = b.Agent.transform.position,
                Lead = 0.17f + (float)_rng.NextDouble() * 0.08f,
                Sloppy = Mistakes(0.02f + (float)_rng.NextDouble() * 0.05f),
            };
            s.Spot = s.Home;
            s.LapSpeed = 0.75f + (float)_rng.NextDouble() * 0.25f;
            s.LapDir = _rng.Next(2) == 0 ? 1 : -1;
            s.Stander = _jsPlatforms.Count == 0 && _rng.NextDouble() < 0.45;   // Jump Club: some stand about (spread out), the rest run laps
            _jc[b.NetId] = s;
        }

        private static void JumpClubMap()
        {
            if (_jcLoad == StartPositions.LoadId && _spinners.Count > 0) return;
            _jcLoad = StartPositions.LoadId; _spinners.Clear(); _jc.Clear(); _beingGrabbed.Clear(); _jsPieces.Clear(); _jsPlatforms.Clear();
            _floorCache.Clear(); _floorRays = _floorCached = 0;
            _cellPieces.Clear(); _colPiece.Clear(); _colLowSpin.Clear(); _cellRays = 0; _jsStateAt = float.NaN; _jcTouchChecks = 0;
            _jcMigrates = _jcJumps = _jcMisses = _jcHeld = _jcDodges = _jcEdge = _jcStuck = _jcGapTries = _jcGapJumps = _jcRuns = _jcPushJumps = _jcMapMiss = _jcGapFail = 0; _jcStart = -1f;
            var (mn, mx) = StartPositions.Bounds();
            _jcFloor = mn.y;
            var roots = new List<Transform>();
            try { foreach (var r in UnityEngine.Object.FindObjectsOfType<COMMON_Rotator>()) if (StartPositions.InLevel(r)) roots.Add(r.transform); } catch (Exception e) { MelonLogger.Warning("[jump] rotators: " + e.Message); }
            try { foreach (var r in UnityEngine.Object.FindObjectsOfType<RotatingRigidBody>()) if (StartPositions.InLevel(r)) roots.Add(r.transform); } catch { }
            foreach (var root in roots)
            {
                var sp = new Spinner { T = root, Pivot = root.position, Name = root.name, Yaw0 = root.eulerAngles.y };
                for (int ri = 0; ri < Spinner.Rings; ri++) sp.Under[ri] = 99f;
                sp.UpL = root.InverseTransformDirection(Vector3.up).normalized;
                sp.E1 = Vector3.Cross(sp.UpL, Math.Abs(sp.UpL.x) < 0.9f ? Vector3.right : Vector3.forward).normalized;
                sp.E2 = Vector3.Cross(sp.E1, sp.UpL).normalized;
                sp.LastYaw = WorldYaw(sp);
                int low = 0, high = 0, full = 0;
                var cols = root.GetComponentsInChildren<Collider>();
                for (int ri = 0; ri < Spinner.Rings; ri++)
                {
                    float r = 0.25f + ri * 0.5f;
                    int occ = 0;
                    var row = new sbyte[Spinner.Steps];
                    for (int wi = 0; wi < 360; wi++)
                    {
                        float a = wi * Mathf.Deg2Rad;
                        // (world angle measured like Unity's yaw: 0 = +z, clockwise from above)
                        Vector3 at = sp.Pivot + new Vector3(Mathf.Sin(a) * r, 0f, Mathf.Cos(a) * r);
                        float top = float.MinValue, bottom = float.MaxValue;
                        foreach (var c in cols)
                        {
                            if (c == null || c.isTrigger) continue;
                            var ray = new Ray(new Vector3(at.x, _jcFloor + 6f, at.z), Vector3.down);
                            if (c.Raycast(ray, out RaycastHit h, 6.6f))
                            {
                                if (h.point.y > top) top = h.point.y;
                                // and its underside: from the floor up (no hit = the floor point is inside it = no gap under)
                                var up = new Ray(new Vector3(at.x, _jcFloor + 0.02f, at.z), Vector3.up);
                                float bt = c.Raycast(up, out RaycastHit h2, 8f) ? h2.point.y : _jcFloor;
                                if (bt < bottom) bottom = bt;
                            }
                        }
                        if (top == float.MinValue) continue;
                        float above = top - _jcFloor, under = bottom - _jcFloor;
                        if (above < 0.15f) continue;                       // the platform itself, if it's part of it
                        int ai = (int)(LocalAngle(sp, at) / 2f) % Spinner.Steps;
                        sbyte k2;
                        if (above < 1.4f) k2 = 1;
                        else { k2 = (sbyte)(under < StandClear ? 3 : under < JumpClear ? 2 : 4); if (under < sp.Under[ri]) sp.Under[ri] = under; }
                        if (row[ai] == 0) occ++;
                        if (row[ai] == 0 || Rank(k2) > Rank(row[ai])) row[ai] = k2;   // (low wins, then the worst of the high)
                    }
                    if (occ > Spinner.Steps * 0.6f) { full++; continue; }       // the post / a disc: not a beam
                    for (int ai = 0; ai < Spinner.Steps; ai++) { sp.Kind[ri, ai] = row[ai]; if (row[ai] == 1) low++; else if (row[ai] >= 2) high++; if (row[ai] == 3) sp.Wall[ri] = true; }
                }
                if (low + high == 0) { MelonLogger.Msg($"[jump] spinner '{sp.Name}' at {sp.Pivot}: nothing beam-like ({cols.Length} collider(s), {full} full ring(s))"); continue; }
                _spinners.Add(sp);
                int rLo = 99, rHi = -1; for (int ri = 0; ri < Spinner.Rings; ri++) for (int ai = 0; ai < Spinner.Steps; ai++) if (sp.Kind[ri, ai] != 0) { rLo = Math.Min(rLo, ri); rHi = Math.Max(rHi, ri); }
                MelonLogger.Msg($"[jump] spinner '{sp.Name}' at {sp.Pivot}: {cols.Length} collider(s), beam map {low} low / {high} high cells from {0.25f + rLo * 0.5f:0.0} to {0.25f + rHi * 0.5f:0.0} m out, {full} full ring(s) left out; floor at {_jcFloor:0.00}");
                if (high > 0)
                {
                    var prof = new List<string>();
                    for (int ri = 2; ri < Spinner.Rings; ri += 3) if (sp.Under[ri] < 98f) prof.Add($"{0.25f + ri * 0.5f:0}m:{sp.Under[ri]:0.0}{(sp.Wall[ri] ? "!" : sp.Under[ri] < JumpClear ? "*" : "")}");
                    MelonLogger.Msg($"[jump]   its underside above the floor, by distance out (! hits a standing bean, * hits a jumping one): {string.Join(" ", prof)}");
                }
            }
            try
            {
                foreach (var p in UnityEngine.Object.FindObjectsOfType<JumpShowdown_Platform>())
                {
                    if (!StartPositions.InLevel(p)) continue;
                    var c = p.GetComponentInChildren<Collider>();
                    _jsPlatforms.Add(p);
                    _jsPieces.Add((c, c != null ? c.bounds.center : p.transform.position));
                }
            }
            catch { }
            // how far out the platform goes (the shortest of 16 directions), and which spinner has the low beam
            _jcLowSpin = -1; int mostLow = 0;
            for (int i = 0; i < _spinners.Count; i++) { int n = 0; foreach (var v in _spinners[i].Kind) if (v == 1) n++; if (n > mostLow) { mostLow = n; _jcLowSpin = i; } }
            Vector3 mid = _spinners.Count > 0 ? _spinners[0].Pivot : (mn + mx) / 2f;
            var ins = new List<float>(); var outs = new List<float>();
            for (int k = 0; k < 16; k++)
            {
                // (longest run of floor along this direction)
                float a = (k + 0.5f) * Mathf.PI / 8f, runStart = -1f, bestLen = 0f, bestIn = 0f, bestOut = 0f;
                for (float r = 0.5f; r <= 32f; r += 0.5f)
                {
                    bool floor = IsFloor(mid + new Vector3(Mathf.Sin(a) * r, 0f, Mathf.Cos(a) * r));
                    if (floor && runStart < 0f) runStart = r;
                    if ((!floor || r >= 32f) && runStart >= 0f)
                    {
                        float end = floor ? r : r - 0.5f;
                        if (end - runStart > bestLen) { bestLen = end - runStart; bestIn = runStart; bestOut = end; }
                        runStart = -1f;
                    }
                }
                if (bestLen > 2f) { ins.Add(bestIn); outs.Add(bestOut); }
            }
            ins.Sort(); outs.Sort();
            _jcInner = ins.Count > 0 ? ins[ins.Count / 2] : 3f;
            _jcOuter = outs.Count > 0 ? outs[outs.Count / 2] : 15f;
            _jsAngle = new float[_jsPieces.Count];
            _jsShakeAt = new float[_jsPieces.Count]; for (int k = 0; k < _jsShakeAt.Length; k++) _jsShakeAt[k] = -1f;
            for (int k = 0; k < _jsPieces.Count; k++) { Vector3 d = _jsPieces[k].center - mid; _jsAngle[k] = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg; }
            MelonLogger.Msg($"[jump] {Show.CurrentRound}: {_spinners.Count} spinner(s) mapped, {_jsPlatforms.Count} falling piece(s), platform from {_jcInner:0.0} to {_jcOuter:0.0} m out");
        }

        // seconds until the edge of a beam of this kind touches a bean standing at p (the beam comes from behind the
        // spin), or 99. toward = which way along the circle the beam is, from the bean; metres = the gap along the arc.
        private static bool Is(sbyte cell, int kind) => kind == 2 ? (cell == 2 || cell == 3) : cell == kind;
        private static float TimeTo(Spinner sp, Vector3 p, int kind) => TimeTo(sp, p, kind, out _, out _);
        private static float TimeTo(Spinner sp, Vector3 p, int kind, out Vector3 toward, out float metres)
        {
            toward = default; metres = 99f;
            if (Math.Abs(sp.Omega) < 0.5f) return 99f;
            float dx = p.x - sp.Pivot.x, dz = p.z - sp.Pivot.z;
            float r = MathF.Sqrt(dx * dx + dz * dz);
            int ri = (int)((r - 0.25f + 0.25f) / 0.5f);
            if (ri < 0 || ri >= Spinner.Rings || r < 0.3f) return 99f;
            if (Math.Abs(sp.OmegaL) < 0.5f) return 99f;
            float yaw = MathF.Atan2(dx, dz) * R2D;                              // world angle of the bean
            float local = LocalAngle(sp, p);                                    // in the map's frame
            int dir = sp.OmegaL > 0f ? 1 : -1;                                  // the way I move through that frame
            int a0 = (int)(local / 2f);
            float a = yaw * D2R, sg = sp.Omega > 0f ? -1f : 1f;
            toward = V3(sg * MathF.Cos(a), 0f, -sg * MathF.Sin(a));
            float marginDeg = 0.45f / r * R2D;                                  // the bean is ~0.9 m wide
            for (int k = 0; k < Spinner.Steps; k++)
            {
                int ai = ((a0 + dir * k) % Spinner.Steps + Spinner.Steps) % Spinner.Steps;
                bool hit = Is(sp.Kind[ri, ai], kind) || (ri > 0 && Is(sp.Kind[ri - 1, ai], kind)) || (ri + 1 < Spinner.Rings && Is(sp.Kind[ri + 1, ai], kind));
                if (hit)
                {
                    float gap = Math.Max(0f, k * 2f - marginDeg);
                    metres = gap * D2R * r;
                    return Math.Min(99f, gap / Math.Abs(sp.OmegaL));
                }
            }
            return 99f;
        }

        // metres along the circle to a beam of this kind just ahead of p in the spin direction (one I'd run into the back of)
        private static float AheadM(Spinner sp, Vector3 p, int kind)
        {
            float r = Hyp(p.x - sp.Pivot.x, p.z - sp.Pivot.z);
            int ri = (int)(r / 0.5f);
            if (ri < 0 || ri >= Spinner.Rings || r < 0.3f) return 99f;
            float local = LocalAngle(sp, p);
            int dir = sp.OmegaL > 0f ? -1 : 1, a0 = (int)(local / 2f);
            for (int k = 0; k < 20; k++)
            {
                int ai = ((a0 + dir * k) % Spinner.Steps + Spinner.Steps) % Spinner.Steps;
                if (sp.Kind[ri, ai] == kind) return Math.Max(0f, k * 2f * D2R * r - 0.45f);
            }
            return 99f;
        }

        // 1 = all of the ring is there (Jump Club, or no piece gone yet): laps. 2 = I'm on a run of 3+ good pieces next to
        // each other: back and forth over them. 0 = an odd piece on its own: stand about on it.
        private static int RingMode(Vector3 p, JcState s)
        {
            if (_spinners.Count == 0) return 0;
            int n = _jsPieces.Count;
            if (n == 0)
            {
                if (s.Stander) { s.ArcLo = -180f; s.ArcHi = 180f; s.Run = 99; return 0; }   // the whole ring to spread out on
                return 1;
            }
            int bad = 0; for (int k = 0; k < n; k++) if (PieceBad(k)) bad++;
            if (bad == 0) return 1;
            s.Run = 0;
            int mine = PieceUnder(p); if (mine < 0) mine = NearestPiece(p);
            if (mine < 0 || PieceBad(mine)) return 0;
            // pieces in order round the ring
            var order = new List<int>(); for (int k = 0; k < n; k++) order.Add(k);
            order.Sort((x, y) => _jsAngle[x].CompareTo(_jsAngle[y]));
            int at = order.IndexOf(mine), lo = at, hi = at, run = 1;
            while (run < n && !PieceBad(order[(lo - 1 + n) % n])) { lo = (lo - 1 + n) % n; run++; }
            while (run < n && !PieceBad(order[(hi + 1) % n])) { hi = (hi + 1) % n; run++; }
            float half = 180f / n, margin = half * (run < 3 ? 0.2f : 0.7f);
            s.ArcLo = _jsAngle[order[lo]] - half + margin;
            s.ArcHi = _jsAngle[order[hi]] + half - margin;
            s.Run = run;
            return run < 3 ? 0 : 2;
        }

        private static void Beams(Vector3 q, out float low, out float high)
        {
            low = 99f; high = 99f;
            foreach (var sp in _spinners) { low = Math.Min(low, TimeTo(sp, q, 1)); high = Math.Min(high, TimeTo(sp, q, 2)); }
        }
        // the high beam turning up while a bean standing here would be in the air for the low one
        private static bool Clash(Vector3 q)
        {
            Beams(q, out float low, out float high);
            return low < 6f && high > low - 0.55f && high < low + 0.8f;
        }
        private static float ClashScore(Vector3 q)
        {
            Beams(q, out float low, out float high);
            if (low >= 4f) return 99f;
            return Math.Abs(high - (low + 0.2f));
        }
        // somewhere a bean can stand: floor under it, not on the post, not on a piece that's going
        // real floor under q: something at platform height that isn't part of a spinner (the hub in the middle is not
        // floor, there's lava round it) and isn't a Jump Showdown piece that's shaking or gone
        private static int PieceUnder(Vector3 q)
        {
            if (_jsPlatforms.Count == 0) return -1;
            return (CellPieces((int)MathF.Round(q.x * 4f), (int)MathF.Round(q.z * 4f), q.x, q.z) & 0xFF) - 1;
        }
        private static bool IsFloor(Vector3 q) => IsFloorXZ(q.x, q.z, false);
        // Floor checks, cached (1 Nov: Jump Club's bars drifted up to a half turn off what players saw. The bots took 10 to
        // 25 ms of every 16 ms physics step, the server dropped time to keep up (10 s behind after a minute), and the
        // bars turn on the server's clock. Nearly all of it was this: every check a physics ray through the interop, ~500
        // for one "where do I stand" search, and more searches the faster the bars go). Jump Club's floor never changes:
        // each 25 cm cell is looked at once a round. Jump Showdown's pieces shake and drop: kept a tenth of a second.
        private static readonly Dictionary<long, (float at, bool v)> _floorCache = new Dictionary<long, (float, bool)>();
        private static int _floorRays, _floorCached;
        private static bool IsFloor(Vector3 q, bool shakingOk) => IsFloorXZ(q.x, q.z, shakingOk);
        private static bool IsFloorXZ(float x, float z, bool shakingOk)
        {
            int ix = (int)MathF.Round(x * 4f), iz = (int)MathF.Round(z * 4f);
            if (_jsPlatforms.Count > 0)
            {
                // Jump Showdown: the piece(s) under this cell, looked up once a round, still good this step?
                int v = CellPieces(ix, iz, x, z); _floorCached++;
                if (v == 0) return false;
                JsRefresh();
                return PieceOk((v & 0xFF) - 1, shakingOk) || PieceOk(((v >> 8) & 0xFF) - 1, shakingOk);
            }
            long key = ((((long)ix) << 32) | (uint)iz) * 2 + (shakingOk ? 1 : 0);
            if (_floorCache.TryGetValue(key, out var e)) { _floorCached++; return e.v; }      // (Jump Club's floor never changes)
            if (_floorCache.Count > 200000) _floorCache.Clear();
            bool r = IsFloorRay(V3(x, 0f, z), shakingOk);
            _floorCache[key] = (0f, r); _floorRays++;
            return r;
        }
        private static bool PieceOk(int k, bool shakingOk) => k >= 0 && k < _jsBadC.Length && (shakingOk ? !_jsGoneC[k] && _jsDyC[k] < 0.3f : !_jsBadC[k]);

        // ---- (24 Nov: Jump Showdown with 59 bots lagged: the bots' brains took 25-70 ms of every 16 ms physics step and
        // the server fell to 16 steps a second; with 12 it was ~3 ms. Two things. Floor rays: ~17,000 a second, each a
        // RaycastAll through the interop and then, for every bean in its way, a walk up the hierarchy and GetComponentInParent.
        // And in this build every Vector3 sum, new Vector3, .magnitude, Mathf call and Time.fixedTime is a call into il2cpp
        // (il2cpp_runtime_invoke, checked in UnityEngine.CoreModule's IL), done in loops over every other bean, for every bean.
        // Now: which piece is under each 25 cm cell is looked up once a round (the pieces don't move till they drop), the
        // pieces' state once a physics step, and the hot paths do their sums in plain floats.)
        private const float D2R = 0.017453292f, R2D = 57.29578f;
        private static float _jcNow;                                             // Time.fixedTime, read once a step
        private static Vector3 V3(float x, float y, float z) { Vector3 v = default; v.x = x; v.y = y; v.z = z; return v; }
        private static float Hyp(float x, float z) => MathF.Sqrt(x * x + z * z);
        private static float DeltaDeg(float from, float to) { float d = to - from; d -= MathF.Floor(d / 360f) * 360f; return d > 180f ? d - 360f : d; }
        private static readonly Dictionary<long, int> _cellPieces = new Dictionary<long, int>();     // (piece+1) | (2nd piece+1) << 8, 0 none
        private static readonly Dictionary<IntPtr, int> _colPiece = new Dictionary<IntPtr, int>();   // collider -> piece, -1 none
        private static readonly Dictionary<IntPtr, bool> _colLowSpin = new Dictionary<IntPtr, bool>();
        private static int _cellRays, _jcTouchChecks;
        private static int CellPieces(int ix, int iz, float x, float z)
        {
            long key = (((long)ix) << 32) | (uint)iz;
            if (_cellPieces.TryGetValue(key, out int v)) return v;
            v = 0;
            try
            {
                var hits = Physics.RaycastAll(V3(x, _jcFloor + 2f, z), V3(0f, -1f, 0f), 4f, -1, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < hits.Length; i++)
                {
                    var h = hits[i];
                    if (MathF.Abs(h.point.y - _jcFloor) > 0.5f) continue;
                    var col = h.collider; if (col == null) continue;
                    int k = PieceOf(col);
                    if (k < 0 || k > 250) continue;
                    int a = v & 0xFF;
                    if (a == 0) v = k + 1; else if (a != k + 1 && (v >> 8) == 0) v |= (k + 1) << 8;
                }
            }
            catch { }
            _cellRays++; _floorRays++;
            _cellPieces[key] = v;
            return v;
        }
        private static int PieceOf(Collider col)
        {
            IntPtr ptr = col.Pointer;
            if (_colPiece.TryGetValue(ptr, out int k)) return k;
            k = -1;
            try { Transform t = col.transform; for (int i = 0; i < _jsPlatforms.Count; i++) { var pl = _jsPlatforms[i]; if (pl != null && t.IsChildOf(pl.transform)) { k = i; break; } } } catch { }
            _colPiece[ptr] = k;
            return k;
        }
        // the pieces' state, once a physics step: shaking/gone (PieceBad), gone, and how far it's dropped
        private static bool[] _jsBadC = new bool[0], _jsGoneC = new bool[0]; private static float[] _jsDyC = new float[0]; private static float _jsStateAt = float.NaN;
        private static void JsRefresh()
        {
            int n = _jsPlatforms.Count;
            if (_jsStateAt == _jcNow && _jsBadC.Length == n) return;
            _jsStateAt = _jcNow;
            if (_jsBadC.Length != n) { _jsBadC = new bool[n]; _jsGoneC = new bool[n]; _jsDyC = new float[n]; }
            for (int k = 0; k < n; k++)
            {
                _jsBadC[k] = PieceBadRaw(k);
                try
                {
                    var pl = _jsPlatforms[k];
                    bool gone = pl == null || !pl.gameObject.activeInHierarchy;
                    var c = _jsPieces[k].c;
                    _jsGoneC[k] = gone;
                    _jsDyC[k] = gone || c == null ? 99f : MathF.Abs(c.bounds.center.y - _jsPieces[k].center.y);
                }
                catch { _jsGoneC[k] = true; _jsDyC[k] = 99f; }
            }
        }
        private static bool IsFloorRay(Vector3 q, bool shakingOk)
        {
            try
            {
                var hits = Physics.RaycastAll(new Vector3(q.x, _jcFloor + 2f, q.z), Vector3.down, 4f, -1, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < hits.Length; i++)
                {
                    var h = hits[i];
                    if (Math.Abs(h.point.y - _jcFloor) > 0.5f || h.collider == null) continue;
                    Transform t = h.collider.transform;
                    bool spinner = false;
                    foreach (var sp in _spinners) if (sp.T != null && t.IsChildOf(sp.T)) { spinner = true; break; }
                    if (spinner) continue;
                    if (t.GetComponentInParent<FallGuysCharacterController>() != null) continue;     // another bean
                    bool badPiece = false, onPiece = false;
                    for (int k = 0; k < _jsPlatforms.Count; k++)
                    {
                        var pl = _jsPlatforms[k];
                        if (pl != null && t.IsChildOf(pl.transform)) { onPiece = true; badPiece = shakingOk ? (pl == null || !pl.gameObject.activeInHierarchy || Math.Abs(h.point.y - _jcFloor) > 0.3f) : PieceBad(k); break; }
                    }
                    // (Jump Showdown: only the pieces count; there's a rim round the outside at floor height that isn't one)
                    if (_jsPlatforms.Count > 0 && !onPiece) continue;
                    if (!badPiece) return true;
                }
            }
            catch { }
            return false;
        }
        // somewhere a bean can stand: floor under it and a bit round it
        private static bool StandOk(Vector3 q)
        {
            if (!IsFloorXZ(q.x, q.z, false) || UnderWall(q)) return false;
            for (int k = 0; k < 4; k++)
            {
                float a = k * MathF.PI / 2f + MathF.PI / 4f;
                if (!IsFloorXZ(q.x + MathF.Sin(a) * 1.4f, q.z + MathF.Cos(a) * 1.4f, false)) return false;
            }
            return true;
        }
        // is going this way safe: floor 0.8 m and 1.6 m ahead, and (jumping) where I'd come down
        private static bool WayOk(Vector3 p, Vector3 dir, float land, float speed = 0f, bool shakingOk = false)
        {
            float stop = 1.6f + speed * 0.35f;                        // beans don't stop dead: look further the faster I go
            for (float d = 0.8f; d <= stop + 0.01f; d += 0.8f) if (!IsFloorXZ(p.x + dir.x * d, p.z + dir.z * d, shakingOk)) return false;
            if (land > 0f) for (float d = Math.Max(2.4f, stop); d <= land + 1.2f; d += 0.8f) if (!IsFloorXZ(p.x + dir.x * d, p.z + dir.z * d, shakingOk)) return false;
            return true;
        }

        // a bean is ~1.5 m tall and a jump takes its head to ~2.9 m (both a guess, see the underside line in the log)
        private const float StandClear = 1.5f, JumpClear = 2.9f;
        private static int Rank(sbyte k) => k == 1 ? 4 : k == 3 ? 3 : k == 2 ? 2 : k == 4 ? 1 : 0;
        // a high beam so low here that it knocks over a bean just standing: don't stand at this distance out
        private static bool UnderWall(Vector3 q)
        {
            foreach (var sp in _spinners)
            {
                int ri = (int)(Hyp(q.x - sp.Pivot.x, q.z - sp.Pivot.z) / 0.5f);
                for (int k = ri - 1; k <= ri + 1; k++) if (k >= 0 && k < Spinner.Rings && sp.Wall[k]) return true;
            }
            return false;
        }

        private static float LocalAngle(Spinner sp, Vector3 w)
        {
            if (sp.W2LAt != _jcNow) { sp.W2L = sp.T.worldToLocalMatrix; sp.W2LAt = _jcNow; }
            var M = sp.W2L;
            float lx = M.m00 * w.x + M.m01 * w.y + M.m02 * w.z + M.m03;
            float ly = M.m10 * w.x + M.m11 * w.y + M.m12 * w.z + M.m13;
            float lz = M.m20 * w.x + M.m21 * w.y + M.m22 * w.z + M.m23;
            Vector3 e1 = sp.E1, e2 = sp.E2;
            float deg = MathF.Atan2(lx * e1.x + ly * e1.y + lz * e1.z, lx * e2.x + ly * e2.y + lz * e2.z) * R2D;
            deg -= MathF.Floor(deg / 360f) * 360f;
            return deg;
        }
        private static float WorldYaw(Spinner sp)
        {
            Vector3 d = sp.T.TransformDirection(sp.E2);
            return Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
        }

        private static void JumpClubTick(float now)
        {
            JsRefresh();
            for (int k = 0; k < _jsPlatforms.Count && k < _jsShakeAt.Length; k++)
                if (_jsShakeAt[k] < 0f && PieceBad(k)) _jsShakeAt[k] = now;
            foreach (var sp in _spinners)
            {
                float y = WorldYaw(sp);
                float la = LocalAngle(sp, V3(sp.Pivot.x, sp.Pivot.y, sp.Pivot.z + 10f));
                if (sp.LastAt >= 0f && now > sp.LastAt)
                {
                    float w = Mathf.DeltaAngle(sp.LastYaw, y) / (now - sp.LastAt);
                    sp.Omega = sp.Omega == 0f ? w : Mathf.Lerp(sp.Omega, w, 0.2f);
                    float wl = Mathf.DeltaAngle(sp.LastLA, la) / (now - sp.LastAt);
                    sp.OmegaL = sp.OmegaL == 0f ? wl : Mathf.Lerp(sp.OmegaL, wl, 0.2f);
                }
                sp.LastYaw = y; sp.LastLA = la; sp.LastAt = now;
            }
        }

        private static float _jcTickAt = -1f;
        private static readonly List<Vector3> _jcCands = new List<Vector3>();
        private static void JumpClubThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            Vector3 move = Vector3.zero;
            bool playing = Round.Running && now >= Round.GoTime && Round.IsPlayingNetId(b.NetId);
            if (!playing) { if (mv != null) mv.isRequested = false; if (jump != null) jump.isRequested = false; return; }
            JumpClubMap();
            float ft = Time.fixedTime;
            if (_jcTickAt != ft) { _jcTickAt = ft; _jcNow = ft; JumpClubTick(ft); }
            if (_jcStart < 0f) _jcStart = now;
            if (!_jc.TryGetValue(b.NetId, out var s)) { JumpClubSetup(b); s = _jc[b.NetId]; }
            Vector3 p = b.Agent.transform.position;
            if (Math.Abs(p.y - _jcFloor) < 0.3f && IsFloor(p, true)) s.LastGround = p;
            if (!s.Reported && p.y < _jcFloor - 1.5f)
            {
                s.Reported = true;
                Vector3 g = s.LastGround, dg = g - (_spinners.Count > 0 ? _spinners[0].Pivot : g); dg.y = 0f;
                Vector3 ahead = g + (s.Vel.sqrMagnitude > 0.01f ? s.Vel.normalized : Vector3.zero) * 1.5f;
                MelonLogger.Msg($"[jump] FELL: bot {b.NetId} last on the floor {dg.magnitude:0.0} m out at {Mathf.Atan2(dg.x, dg.z) * Mathf.Rad2Deg:0} deg, going {s.Vel.magnitude:0.0} m/s; " +
                    $"mode {s.Mode}{(now < s.RunUntil + 1f ? $", bar line-up run at {s.RunSpeed:0.0} m/s" : "")}{(s.GapPhase > 0 ? $", gap jump phase {s.GapPhase}" : "")}; " +
                    $"low bar {s.DbgLow:0.00} s (ttc {s.DbgTtc:0.00}), high bar {s.DbgHigh:0.00} s; floor there: {FloorWhy(g)}; 1.5 m on: {FloorWhy(ahead)}");
            }

            // Jump Showdown: standing on a piece that's shaking (or no proper floor under me at all)? get off it, now, to the
            // nearest good floor. (While doing that the shaking piece still counts as floor, or I'd freeze on it.)
            bool escaping = false;
            if (_jsPlatforms.Count > 0 && !IsFloor(p))
            {
                escaping = true;
                if (now >= s.EscapeEval || !StandOk(s.Spot))
                {
                    s.EscapeEval = now + 0.3f;
                    // walk the ring both ways from here (over the shaking piece, never over a gap) to the first good floor
                    Vector3 best = p; float bd = float.MaxValue;
                    if (_spinners.Count > 0)
                    {
                        Vector3 mid = _spinners[0].Pivot; float d0x = p.x - mid.x, d0z = p.z - mid.z;
                        float r0 = Hyp(d0x, d0z), ang0 = MathF.Atan2(d0x, d0z) * R2D;
                        float rr = Math.Clamp(r0, _jcInner + 2f, Math.Max(_jcInner + 2f, _jcOuter - 2f));
                        for (int sgn = -1; sgn <= 1; sgn += 2)
                            for (float deg = 2f; deg <= 180f; deg += 2f)
                            {
                                float a2 = (ang0 + sgn * deg) * D2R;
                                float qx = mid.x + MathF.Sin(a2) * rr, qz = mid.z + MathF.Cos(a2) * rr;
                                if (!IsFloorXZ(qx, qz, true))
                                {
                                    // a crack between two pieces isn't a gap: is there floor again within ~1 m?
                                    float a4 = (ang0 + sgn * (deg + 1f / rr * R2D)) * D2R;
                                    if (!IsFloorXZ(mid.x + MathF.Sin(a4) * rr, mid.z + MathF.Cos(a4) * rr, true)) break;   // a gap that way
                                    continue;
                                }
                                float len = deg * D2R * rr;
                                if (len >= bd) break;
                                Vector3 q = V3(qx, mid.y, qz);
                                if (StandOk(q))
                                {
                                    // a couple of metres onto the good piece, not its very edge
                                    float a3 = (ang0 + sgn * (deg + 2.5f / rr * R2D)) * D2R;
                                    Vector3 q2 = V3(mid.x + MathF.Sin(a3) * rr, mid.y, mid.z + MathF.Cos(a3) * rr);
                                    best = StandOk(q2) ? q2 : q; bd = len; break;
                                }
                            }
                    }
                    if (bd == float.MaxValue)                                           // not on the ring proper: nearest good spot round me
                        for (int ring = 1; ring <= 8; ring++)
                            for (int k = 0; k < 16; k++)
                            {
                                float a = (k * 22.5f + ring * 11f) * D2R, r = ring * 1.2f;
                                if (r >= bd) continue;
                                Vector3 q = V3(p.x + MathF.Sin(a) * r, p.y, p.z + MathF.Cos(a) * r);
                                if (StandOk(q)) { bd = r; best = q; }
                            }
                    if (bd == float.MaxValue) { if (s.GapPhase == 0 && GapPlan(p, s)) { s.GapPhase = 1; s.GapT = now; _jcGapTries++; } else if (s.GapPhase == 0) _jcStuck++; }
                    else if (s.GapPhase == 1) s.GapPhase = 0;                    // a way off on foot after all
                    if (bd < float.MaxValue) { s.Spot = best; s.Home = best; }
                }
                s.HoldSpotUntil = now + 0.5f; s.Mode = 0; s.NextSpot = now + 1.5f;
            }
            if (now < s.MigrateUntil) escaping = true;      // crossing a shaking piece on purpose
            // how fast am I going (for timing jumps while running)
            if (s.LastAt >= 0f && now > s.LastAt + 0.01f)
            {
                float idt = 1f / (now - s.LastAt), vx = (p.x - s.LastPos.x) * idt, vz = (p.z - s.LastPos.z) * idt;
                Vector3 ov = s.Vel; s.Vel = V3(ov.x + (vx - ov.x) * 0.3f, ov.y * 0.7f, ov.z + (vz - ov.z) * 0.3f);
            }
            s.LastPos = p; s.LastAt = now;

            // the beams where I stand right now
            float low = 99f, high = 99f, speed = 0f, lowM = 99f; Vector3 lowToward = Vector3.zero; float lowBeamV = 0f;
            foreach (var sp in _spinners)
            {
                float t = TimeTo(sp, p, 1, out var tw, out var m);
                float rSp = Hyp(p.x - sp.Pivot.x, p.z - sp.Pivot.z);
                if (t < low) { low = t; lowToward = tw; lowM = m; lowBeamV = Math.Abs(sp.Omega) * D2R * rSp; }
                // (the high one counting how I'm moving: running away from it, it takes longer to reach me)
                float th = TimeTo(sp, p, 2, out var twh, out var mh);
                if (th < 98f) { float vh = Math.Abs(sp.Omega) * D2R * rSp; float ch = vh + s.Vel.x * twh.x + s.Vel.y * twh.y + s.Vel.z * twh.z; th = ch > 0.3f ? mh / ch : 99f; }
                high = Math.Min(high, th);
                speed = Math.Max(speed, Math.Abs(sp.Omega));
            }

            // where to be: every so often a new spot (jog about like a person would), and when the high and the low beam
            // are about to line up over me, the nearest spot where they don't
            if (now >= s.NextEval)
            {
                s.NextEval = now + 0.25f;
                // a piece next to mine started shaking and I'm about to be left on a little island: go over to the
                // biggest one while the shaking piece is still there to walk on
                if (_jsPlatforms.Count > 0 && now >= s.MigrateUntil && now >= s.NextMigrateCheck && s.GapPhase == 0)
                {
                    s.NextMigrateCheck = now + 0.5f;
                    if (MigratePlan(p, s, out float migDist))
                    {
                        s.MigrateUntil = now + migDist / 6f + 1.5f; s.HoldSpotUntil = s.MigrateUntil; s.Mode = 0; s.RunUntil = 0f; s.ChargeUntil = 0f; _jcMigrates++;
                    }
                }
                bool migrating = now < s.MigrateUntil;
                // standing where the big bar comes so low it'd knock me over: pick somewhere else now
                if (!migrating && s.GapPhase == 0 && s.Mode == 0 && now >= s.HoldSpotUntil && UnderWall(p) && s.NextSpot > now) s.NextSpot = now;
                // (going the way I'm going, at the speed I'm going: that's when the bars really reach me)
                bool clashHere = !migrating && ClashMoving(p, s.Vel);
                bool clashSpot = !migrating && !clashHere && (s.Spot - p).sqrMagnitude > 0.5f && s.Vel.magnitude < 1.5f && Clash(s.Spot);
                // first try a change of pace round the ring: keep going, stop, go on faster, turn back (closest to what I'm
                // doing now first). Only if none works, look for somewhere else to stand.
                if (clashHere && now >= s.RunUntil && RunPlan(p, s, out var rdir0, out var rdur0, out var ru0))
                {
                    s.RunDir = rdir0; s.RunSpeed = Math.Abs(ru0); s.RunUntil = now + rdur0; s.HoldSpotUntil = now + rdur0; s.Spot = p; _jcRuns++;
                }
                else if (clashHere || clashSpot)
                {
                    Vector3 best = p; float bestCost = float.MaxValue; bool found = false;
                    Vector3 fallback = p; float fbScore = -1f;
                    var cands = _jcCands; cands.Clear();
                    for (int ring = 1; ring <= 4; ring++)
                        for (int k = 0; k < 12; k++)
                        {
                            float a = (k * 30f + ring * 15f) * D2R, r = ring * 1.3f;
                            cands.Add(V3(p.x + MathF.Sin(a) * r, p.y, p.z + MathF.Cos(a) * r));
                        }
                    if (_spinners.Count > 0)
                    {
                        // along the ring, either way, up to ~12 m, at my distance out and a bit in/out
                        Vector3 mid1 = _spinners[0].Pivot; float d1x = p.x - mid1.x, d1z = p.z - mid1.z;
                        float r1 = Hyp(d1x, d1z), a1 = MathF.Atan2(d1x, d1z);
                        if (r1 > 1f)
                            for (float l = 1.5f; l <= 12f; l += 1.5f)
                                for (int sgn = -1; sgn <= 1; sgn += 2)
                                    for (float dr = -2f; dr <= 2f; dr += 2f)
                                    {
                                        float a2 = a1 + sgn * l / r1;
                                        cands.Add(V3(mid1.x + MathF.Sin(a2) * (r1 + dr), mid1.y, mid1.z + MathF.Cos(a2) * (r1 + dr)));
                                    }
                    }
                    foreach (var q in cands)
                        {
                            float qdx = q.x - p.x, qdy = q.y - p.y, qdz = q.z - p.z, r = MathF.Sqrt(qdx * qdx + qdy * qdy + qdz * qdz);
                            if (!StandOk(q)) continue;
                            // can I get there before the low bar does? (~7 m/s, plus a moment to turn)
                            Beams(q, out float lq, out _);
                            if (lq < 98f && r / 7f + 0.3f > lq - 0.25f) continue;
                            if (!Clash(q))
                            {
                                float cost = r + Crowd(q, b.NetId) * 2.5f + (float)_rng.NextDouble() * 0.6f;   // (not where everyone else is going)
                                if (cost < bestCost) { bestCost = cost; best = q; found = true; }
                            }
                            else { float sc = ClashScore(q); if (sc > fbScore) { fbScore = sc; fallback = q; } }
                        }
                    // nowhere to stand that's clear (one piece left, bars about to line up): run with the spin, away from the
                    // high bar. It's slower than me so it never catches me, the low one does and I hop it.
                    if (found || fbScore >= 0f) { s.Spot = found ? best : fallback; s.HoldSpotUntil = now + 1.5f; s.NextSpot = now + 2f + (float)_rng.NextDouble() * 2f; _jcDodges++; }
                }
                else if (now >= s.HoldSpotUntil && (s.Mode = RingMode(p, s)) != 0) { }
                else if (now >= s.NextSpot && now >= s.HoldSpotUntil && low > 0.9f)
                {
                    s.NextSpot = now + 1.5f + (float)_rng.NextDouble() * 3f;
                    Vector3 c = p;
                    if (s.Run > 0 && _spinners.Count > 0) { var sp2 = SpreadSpot(b, s); if (sp2.HasValue) { s.Spot = sp2.Value; s.NextSpot = now + 2.5f + (float)_rng.NextDouble() * 2f; goto spotDone; } }
                    for (int tries = 0; tries < 8; tries++)
                    {
                        float a = (float)(_rng.NextDouble() * Math.PI * 2), r = 1f + (float)_rng.NextDouble() * (_jsPlatforms.Count > 0 ? 2.5f : 4f);
                        Vector3 q = V3(c.x + MathF.Sin(a) * r, c.y, c.z + MathF.Cos(a) * r);
                        if (StandOk(q) && !Clash(q)) { s.Spot = q; break; }
                    }
                    spotDone:;
                }
            }
            if (now < s.MigrateUntil && _spinners.Count > 0)
            {
                Vector3 mid0 = _spinners[0].Pivot; Vector3 dm = p - mid0; dm.y = 0f;
                float angNow = Mathf.Atan2(dm.x, dm.z) * Mathf.Rad2Deg;
                float left = Mathf.DeltaAngle(angNow, s.MigAng) * s.MigDir;      // degrees still to go, my way round
                if (left < 0f) left += 360f; if (left > 300f) left = 0f;
                float leftM = left * Mathf.Deg2Rad * s.MigR;
                if (leftM < 1.2f && IsFloor(p)) s.MigrateUntil = 0f;              // there
                float step = Math.Min(left, 3f / s.MigR * Mathf.Rad2Deg);
                float ta = (angNow + s.MigDir * step) * Mathf.Deg2Rad;
                Vector3 tgt = mid0 + new Vector3(Mathf.Sin(ta), 0f, Mathf.Cos(ta)) * s.MigR;
                Vector3 tt = tgt - p; tt.y = 0f;
                move = tt.sqrMagnitude > 0.04f ? tt.normalized : Vector3.zero;
                s.Spot = tgt;
            }
            else if (now >= s.HoldSpotUntil && s.Mode != 0 && _spinners.Count > 0)
            {
                // run round the ring at my radius (against the low beam, so it comes at me and not up behind me)
                Vector3 mid = _spinners[0].Pivot;
                float dmx = p.x - mid.x, dmz = p.z - mid.z;
                float r = Hyp(dmx, dmz), ang = MathF.Atan2(dmx, dmz) * R2D;
                if (s.LapR <= 0f)
                {
                    float lo = _jcInner + 2f, hi = Math.Max(_jcInner + 2f, _jcOuter - 2f);
                    s.LapR = _jsPlatforms.Count == 0 ? lo + (float)_rng.NextDouble() * (hi - lo) : Mathf.Clamp(r, lo, hi);   // (Jump Club: anywhere across the ring)
                    // not at a distance where the big bar's underside is low enough to knock a standing bean over
                    for (float off = 0f; off <= hi - lo; off += 0.5f)
                    {
                        float a1 = s.LapR + off, a2 = s.LapR - off;
                        if (a1 <= hi && !UnderWall(mid + new Vector3(0f, 0f, a1))) { s.LapR = a1; break; }
                        if (a2 >= lo && !UnderWall(mid + new Vector3(0f, 0f, a2))) { s.LapR = a2; break; }
                    }
                }
                float lowW = _jcLowSpin >= 0 ? _spinners[_jcLowSpin].Omega : 0f;
                if (s.Mode == 1 && Math.Abs(lowW) > 0.5f) s.LapDir = lowW > 0f ? -1 : 1;
                if (s.Mode == 2)
                {
                    float rel = Mathf.DeltaAngle(s.ArcLo, ang), span = Mathf.DeltaAngle(s.ArcLo, s.ArcHi); if (span < 0f) span += 360f;
                    if (rel < 0f && rel < -(360f - span) / 2f) rel += 360f;
                    if (rel <= 0f) s.LapDir = 1; else if (rel >= span) s.LapDir = -1;
                    // going the beam's way: if it's just ahead of me, turn round rather than run into its back
                    if (Math.Abs(lowW) > 0.5f && (s.LapDir > 0) == (lowW > 0f) && _jcLowSpin >= 0 && AheadM(_spinners[_jcLowSpin], p, 1) < 2.5f) s.LapDir = -s.LapDir;
                }
                float step = 3f / Math.Max(r, 1f) * R2D;
                float ta = (ang + s.LapDir * step) * D2R;
                float ttx = mid.x + MathF.Sin(ta) * s.LapR - p.x, ttz = mid.z + MathF.Cos(ta) * s.LapR - p.z;
                // keep my distance round the ring: slow down if the bean ahead is closer than the one behind, so the
                // runners string out round the ring instead of running as a pack
                float ahead = 360f, behind = 360f;
                for (int c = 0; c < _crowdPos.Count; c++)
                {
                    if (_crowdId[c] == b.NetId) continue;
                    var cp = _crowdPos[c];
                    float dcx = cp.x - mid.x, dcz = cp.z - mid.z;
                    if (Math.Abs(Hyp(dcx, dcz) - r) > 4f) continue;
                    float da = DeltaDeg(ang, MathF.Atan2(dcx, dcz) * R2D) * s.LapDir;
                    if (da > 0f) ahead = Math.Min(ahead, da); else behind = Math.Min(behind, -da);
                }
                float pace = ahead + behind > 1f ? Math.Clamp(0.75f + 0.5f * (ahead - behind) / (ahead + behind), 0.3f, 1f) : 1f;
                float ttl = Hyp(ttx, ttz);
                if (ttl > 0.1f) { float k = s.LapSpeed * pace / ttl; move = V3(ttx * k, 0f, ttz * k); }
            }
            else
            {
                float tox = s.Spot.x - p.x, toz = s.Spot.z - p.z, tol = Hyp(tox, toz);
                if (tol > 0.4f) { float k = Math.Clamp(tol / 1.5f + 0.35f, 0f, 1f) / tol; move = V3(tox * k, 0f, toz * k); }
                s.LapR = 0f;
            }
            // keep a little room from other beans
            {
                float pmx = 0f, pmz = 0f;
                for (int c = 0; c < _crowdPos.Count; c++)
                {
                    if (_crowdId[c] == b.NetId) continue;
                    var cp = _crowdPos[c];
                    float ddx = p.x - cp.x, ddz = p.z - cp.z;
                    if (ddx > 1.8f || ddx < -1.8f || ddz > 1.8f || ddz < -1.8f) continue;
                    float dist = Hyp(ddx, ddz);
                    if (dist > 0.01f && dist < 1.8f) { float k = (1.8f - dist) * 0.6f / dist; pmx += ddx * k; pmz += ddz * k; }      // (a bit of personal space)
                }
                if (pmx != 0f || pmz != 0f) move = V3(move.x + pmx, move.y, move.z + pmz);
            }

            // a slow beam: don't wait for it to shove me, run at it and hop over (that's what people do)
            // the low beam coming: go at it and hop over (standing still and jumping lands you on a slow one)
            bool slow = lowBeamV < 7f;
            if (low < 1.2f && lowM < 3.5f && now >= s.MissUntil && !escaping)
            {
                if (WayOk(p, lowToward, 7f, 6f)) { s.ChargeDir = lowToward; s.ChargeUntil = Math.Max(s.ChargeUntil, now + 0.3f); }
                else if (now >= s.ChargeUntil) { move *= 0.2f; s.ChargeUntil = 0f; }     // a hole past the beam: hop it standing, don't run
            }
            if (now < s.RunUntil && _spinners.Count > 0)
            {
                // keep running round the ring the planned way (tangent where I am now)
                Vector3 d = p - _spinners[0].Pivot; d.y = 0f;
                float a = Mathf.Atan2(d.x, d.z);
                Vector3 tan = new Vector3(Mathf.Cos(a), 0f, -Mathf.Sin(a));
                move = s.RunSpeed < 0.5f ? Vector3.zero : (Vector3.Dot(tan, s.RunDir) >= 0f ? tan : -tan) * Mathf.Clamp01(s.RunSpeed / 8.5f);
                if (s.RunSpeed >= 0.5f) s.ChargeUntil = 0f;                // (standing still: still run at the low bar to hop it)
            }
            if (now < s.ChargeUntil && s.ChargeDir != Vector3.zero) move = s.ChargeDir;

            // a new pass of the low beam: decide once whether this one gets missed
            if (low > s.LastLow + 0.3f) s.PassDecided = false;
            s.LastLow = low;
            float elapsed = now - _jcStart;
            float sloppy = s.Sloppy * (1f + speed / 90f);
            float lead = s.Lead + (float)(_rng.NextDouble() * 2 - 1) * sloppy * 0.3f;
            if (!s.PassDecided && low < 1.2f)
            {
                s.PassDecided = true;
                // a missed jump on purpose. Jump Club: ~1% at the start, ~6-8% fast and late (nothing else ends the round).
                // Jump Showdown: 0.1% (the falling pieces and the bar line-ups do that)
                double miss = _jsPlatforms.Count > 0 ? 0.001 : 0.008 + speed / 3000.0 + elapsed / 6000.0;
                if (_rng.NextDouble() < miss) { s.MissUntil = now + low + 0.3f; _jcMisses++; }
            }
            bool missing = now < s.MissUntil;
            bool grabbed = IsGrabbed(b);
            // just let go of: a moment to come to, not a frame-perfect hop
            if (s.WasGrabbed && !grabbed) s.NoJumpUntil = now + 0.25f + (float)_rng.NextDouble() * 0.35f;
            s.WasGrabbed = grabbed;
            if (now < s.NoJumpUntil) grabbed = true;
            if (grabbed) { b.JumpUntil = 0f; s.ChargeUntil = 0f; }
            // the low bar actually touching me (whatever the map says): that's being pushed along. Jump it.
            bool touching = false;
            // (only with the low bar near: it only counts below 0.4 s, and every check is a physics query plus, for every
            // collider round the bean, an interop call; 59 of them in a crowd every step was a good part of the lag)
            if (_jcLowSpin >= 0 && low < 0.8f)
            {
                try
                {
                    var lt = _spinners[_jcLowSpin].T;
                    var cols = Physics.OverlapSphere(V3(p.x, p.y + 0.6f, p.z), 0.75f, -1, QueryTriggerInteraction.Ignore);
                    _jcTouchChecks++;
                    for (int i = 0; i < cols.Length; i++)
                    {
                        var col = cols[i]; if (col == null) continue;
                        IntPtr cpt = col.Pointer;
                        if (!_colLowSpin.TryGetValue(cpt, out bool isLow)) { isLow = col.transform.IsChildOf(lt); _colLowSpin[cpt] = isLow; }
                        if (isLow) { touching = true; break; }
                    }
                }
                catch { }
            }
            if (touching) { if (s.TouchSince < 0f) { s.TouchSince = now; if (low > 0.6f && _jcMapMiss < 12) { _jcMapMiss++; Vector3 dd = p - _spinners[0].Pivot; dd.y = 0f; MelonLogger.Msg($"[jump] low bar touching a bot at {dd.magnitude:0.0} m out, {Mathf.Atan2(dd.x, dd.z) * Mathf.Rad2Deg:0} deg, but the map said it was {low:0.00} s away"); } } }
            else s.TouchSince = -1f;
            bool grounded = Math.Abs(p.y - _jcFloor) < 0.35f;
            if (touching && grounded && now - s.TouchSince > 0.12f && now >= s.NextJumpOk && s.GapPhase < 2 && low < 0.4f && !(high > 0f && high < 0.9f) && !grabbed)
            {
                b.JumpUntil = now + 0.2f; s.NextJumpOk = now + 0.45f; _jcJumps++; _jcPushJumps++;
                s.ChargeDir = lowToward != Vector3.zero ? lowToward : -s.Vel.normalized; s.ChargeUntil = now + 0.5f;
            }
            s.DbgLow = low; s.DbgHigh = high;
            // time until it touches me, counting me running at it
            float closing = Math.Max(0.5f, lowBeamV + Vector3.Dot(s.Vel, lowToward));
            float ttc = lowM < 98f && closing > 0.1f ? lowM / closing : low;
            s.DbgTtc = ttc;
            if (!missing && !grabbed && ttc <= lead && now >= s.NextJumpOk && s.GapPhase < 2)
            {
                // (the high beam arriving while it's up: hold it, unless the low one is about to hit anyway)
                if (high > 0.05f && high < 0.85f && ttc > 0.08f) _jcHeld++;
                else
                {
                    b.JumpUntil = now + 0.2f; s.NextJumpOk = now + 0.45f; _jcJumps++;
                    { s.ChargeDir = lowToward; s.ChargeUntil = now + (slow ? 0.8f : 0.5f); }     // carry on over it
                }
            }
            // stuck on a shaking piece with gaps both sides: jump-dive the gap, from the inner part of the piece
            bool gapJumping = false;
            if (s.GapPhase > 0)
            {
                gapJumping = true;
                Vector3 dir = s.GapLand - s.GapLaunch; dir.y = 0f; dir.Normalize();
                if (s.GapPhase == 1)
                {
                    // get to the run-up spot
                    Vector3 to = s.GapRun - p; to.y = 0f;
                    if (now >= s.ChargeUntil) move = to.magnitude > 0.3f ? to.normalized * Mathf.Clamp01(to.magnitude / 1.2f + 0.3f) : Vector3.zero;
                    if (to.magnitude < 0.7f && GapClear(s)) { s.GapPhase = 2; s.GapT = now; }
                    if (now - s.GapT > 8f) { s.GapPhase = 0; MelonLogger.Msg($"[jump] gap jump: gave up waiting ({(to.magnitude < 0.7f ? "bars never clear" : $"couldn't reach the run-up, {to.magnitude:0.0} m off")})"); }
                }
                else if (s.GapPhase == 2)
                {
                    // run at the gap and go at the launch spot
                    move = dir;
                    Vector3 rel = p - s.GapLaunch; rel.y = 0f;
                    if (Vector3.Dot(rel, dir) > -0.3f) { b.JumpUntil = now + 0.2f; b.DiveAt = now + 0.28f; s.GapPhase = 3; s.GapT = now; _jcGapJumps++; }
                    else if (now - s.GapT > 2.5f) s.GapPhase = 1;
                }
                else
                {
                    move = dir;                                               // keep pushing over in the air
                    if (now - s.GapT > 1.8f || (now - s.GapT > 0.6f && IsFloor(p))) s.GapPhase = 0;
                }
            }
            if (b.DiveAt > 0f && now >= b.DiveAt) { b.DiveUntil = now + 0.15f; b.DiveAt = -1f; }

            // never walk or jump off: check the way ahead (and where a running jump comes down); turn if it's not there
            if (move.sqrMagnitude > 0.0004f && !gapJumping)
            {
                Vector3 dir = move; dir.y = 0f; dir.Normalize();
                bool airborne = now < b.JumpUntil + 0.7f;
                float spd = s.Vel.magnitude;
                float land = (now < s.ChargeUntil || airborne) ? Math.Max(3.5f, Math.Max(spd, 6f) * 0.9f + 0.5f) : 0f;
                if (!WayOk(p, dir, land, spd, escaping))
                {
                    if (now < s.ChargeUntil) { s.ChargeUntil = 0f; land = 0f; }       // no run-up over a hole: hop in place
                    Vector3 found = Vector3.zero;
                    // (only real turns: a slight one still edges me closer every step until I'm on the lip)
                    float[] turns = { 90f, -90f, 125f, -125f, 160f, -160f, 180f };
                    foreach (float tdeg in turns)
                    {
                        Vector3 d2 = Quaternion.Euler(0f, tdeg, 0f) * dir;
                        if (WayOk(p, d2, airborne ? 2.5f : 0f, 0f, escaping)) { found = d2 * Math.Max(0.6f, Math.Min(1f, move.magnitude)); break; }
                    }
                    move = found;
                    // and stop wanting to go there: laps turn round, a spot gets picked again
                    if (s.Mode != 0) s.LapDir = -s.LapDir;
                    else { s.Spot = p; s.NextSpot = now; s.HoldSpotUntil = 0f; }
                }
            }
            // safe zone: an edge within ~1.3 m of me? step back from it, and don't go any further that way
            if (!gapJumping)
            {
                Vector3 away = s.Away; int gaps = s.Gaps;
                if (now >= s.AwayAt) { s.AwayAt = now + 0.1f; away = Vector3.zero; gaps = 0;
                float awx = 0f, awz = 0f;
                for (int k = 0; k < 8; k++)
                {
                    float a = k * MathF.PI / 4f, sx = MathF.Sin(a), sz = MathF.Cos(a);
                    if (!IsFloorXZ(p.x + sx * 0.7f, p.z + sz * 0.7f, escaping) || !IsFloorXZ(p.x + sx * 1.3f, p.z + sz * 1.3f, escaping)) { awx -= sx; awz -= sz; gaps++; }
                }
                away = V3(awx, 0f, awz);
                s.Away = away; s.Gaps = gaps; }
                if (gaps > 0 && gaps < 8 && away.sqrMagnitude > 0.01f)
                {
                    away.Normalize();
                    float into = Vector3.Dot(move, -away);
                    if (into > 0f) move += away * into;             // nothing towards the edge
                    move += away * 0.8f;                            // and a push back in
                    _jcEdge++;
                }
            }
            if (mv != null) { if (move.sqrMagnitude > 1f) move.Normalize(); mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0004f; }
            if (grabbed) b.JumpUntil = 0f;                                   // held by someone: no jumping out of it
            if (jump != null) jump.isRequested = now < b.JumpUntil;
            var diveT = tasks.GetTask<MotorTaskDive>();
            if (diveT != null) diveT.isRequested = now < b.DiveUntil;

            if (now >= _jcLogAt)
            {
                _jcLogAt = now + 10f;
                string spins = string.Join(", ", _spinners.ConvertAll(x => $"'{x.Name}' {x.Omega:0} deg/s (own frame {x.OmegaL:0})"));
                int bad = 0; for (int k = 0; k < _jsPlatforms.Count; k++) if (PieceBad(k)) bad++;
                MelonLogger.Msg($"[jump] {elapsed:0} s: spinners {spins}; bots {_jcJumps} jump(s), {_jcMisses} meant miss(es), {_jcHeld} held for the high beam, {_jcDodges} dodge(s), {_jcEdge} edge step(s) back, {_jcStuck} stuck on a shaking piece, {_jcGapJumps}/{_jcGapTries} gap jump-dive(s), {_jcRuns} run(s) from a bar line-up, {_jcPushJumps} jump(s) when pushed, {_jcMigrates} move(s) to a bigger island" +
                                (_jsPlatforms.Count > 0 ? $"; {bad}/{_jsPlatforms.Count} piece(s) shaking or gone" + (bad > 0 ? " at " + string.Join("/", BadAngles()) + " deg" : "") : "") +
                                $"; floor checks {_floorRays + _floorCached} ({(_floorRays + _floorCached > 0 ? 100L * _floorCached / (_floorRays + _floorCached) : 0)}% from the cache, {_floorRays} rays, {_cellRays} of them mapping cells), {_jcTouchChecks} low-bar touch check(s)");
            }
        }

        // a shaking piece with gaps both sides: from the inner part of the ring (shortest gap), which way is the nearest
        // good floor, and where to run up / take off / land
        private static bool GapPlan(Vector3 p, JcState s)
        {
            if (_spinners.Count == 0) return false;
            Vector3 mid = _spinners[0].Pivot; Vector3 d0 = p - mid; d0.y = 0f;
            float ang0 = Mathf.Atan2(d0.x, d0.z) * Mathf.Rad2Deg;
            float rr = _jcInner + 1.1f;
            Vector3 At(float deg) { float a = deg * Mathf.Deg2Rad; return mid + new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a)) * rr; }
            float bestGap = float.MaxValue;
            // (the inner edge isn't quite round: try a few lines from the inside out, shortest gap wins)
            float[] radii = { _jcInner + 1.8f, _jcInner + 2.4f, _jcInner + 3.2f, _jcInner + 4.2f, _jcInner + 5.5f };
            foreach (float rTry in radii)
            for (int sgn = -1; sgn <= 1; sgn += 2)
            {
                rr = rTry;
                if (!IsFloor(At(ang0), true)) break;                       // this line isn't on my piece
                float edge = float.NaN, land = float.NaN;
                for (float deg = 0f; deg <= 120f; deg += 1f)
                {
                    Vector3 q = At(ang0 + sgn * deg);
                    if (float.IsNaN(edge)) { if (!IsFloor(q, true) && !IsFloor(At(ang0 + sgn * (deg + 1f / rr * Mathf.Rad2Deg)), true)) edge = deg - 1f; }
                    else if (IsFloor(q) && IsFloor(At(ang0 + sgn * (deg + 1.2f / rr * Mathf.Rad2Deg))) && IsFloor(At(ang0 + sgn * (deg + 2.4f / rr * Mathf.Rad2Deg)))) { land = deg; break; }
                }
                if (float.IsNaN(edge) || float.IsNaN(land) || edge < 0f) continue;
                Vector3 e = At(ang0 + sgn * edge), l = At(ang0 + sgn * land);
                float gap = (l - e).magnitude;
                if (gap >= bestGap - 0.3f) continue;
                float m = Mathf.Rad2Deg / rr;
                Vector3 launch = At(ang0 + sgn * (edge - 0.6f * m)), landAt = At(ang0 + sgn * (land + 1.5f * m));
                // a straight jump between two points on a circle cuts inside it: keep the middle of it well off the hole
                Vector3 cm = (launch + landAt) / 2f - mid; cm.y = 0f;
                if (cm.magnitude < _jcInner + 1.0f) continue;
                Vector3 jd = landAt - launch; jd.y = 0f; jd.Normalize();
                Vector3 run = launch - jd * 3.5f;                              // run-up on the same straight line
                if (!IsFloor(run, true)) { run = launch - jd * 2f; if (!IsFloor(run, true)) continue; }
                bestGap = gap;
                s.GapLaunch = launch; s.GapRun = run; s.GapLand = landAt;
            }
            if (bestGap == float.MaxValue)
            {
                if (_jcGapFail++ < 6) { Vector3 dd = p - mid; dd.y = 0f; MelonLogger.Msg($"[jump] stuck on a shaking piece at {dd.magnitude:0.0} m out, {ang0:0} deg, and no gap to jump found; floor at my angle near the inside: {FloorWhy(mid + new Vector3(Mathf.Sin(ang0 * Mathf.Deg2Rad), 0f, Mathf.Cos(ang0 * Mathf.Deg2Rad)) * (_jcInner + 1.1f))}"); }
                return false;
            }
            MelonLogger.Msg($"[jump] a bot is stuck on a shaking piece: jump-diving a {bestGap:0.0} m gap");
            return true;
        }
        // OK to go now? It's ~0.4 s to the take-off and ~1 s in the air: the high bar mustn't reach the take-off, the middle
        // of the gap or the landing in the next ~1.6 s (on the run-up I'm on the ground, it goes over my head). And the low
        // bar shouldn't be about to hit me on the run-up.
        private static bool GapClear(JcState s)
        {
            Vector3 mid = (s.GapLaunch + s.GapLand) / 2f;
            foreach (var q in new[] { s.GapLaunch, mid, s.GapLand })
            {
                Beams(q, out _, out float high);
                if (high < 1.6f) return false;
            }
            Beams(s.GapRun, out float low, out _);
            if (low > 0.1f && low < 0.7f) return false;
            return true;
        }

        // a run round the ring that keeps the high bar off me while I'm up for the low one: try running either way at a
        // couple of speeds, work out when each bar reaches me while I run, keep the slowest one with no clash and floor
        // the whole way
        // when each bar reaches me if I keep moving at vel (bars sweep round, so only my speed along the ring matters)
        private static void BarTimes(Vector3 p, Vector3 vel, out float tL, out float tH)
        {
            tL = 99f; tH = 99f;
            foreach (var sp in _spinners)
            {
                float v = Math.Abs(sp.Omega) * D2R * Hyp(p.x - sp.Pivot.x, p.z - sp.Pivot.z);
                float t1 = TimeTo(sp, p, 1, out var tw1, out var m1);
                if (t1 < 98f) { float c = v + vel.x * tw1.x + vel.y * tw1.y + vel.z * tw1.z; if (c > 0.3f) tL = Math.Min(tL, m1 / c); }
                float t2 = TimeTo(sp, p, 2, out var tw2, out var m2);
                if (t2 < 98f) { float c = v + vel.x * tw2.x + vel.y * tw2.y + vel.z * tw2.z; if (c > 0.3f) tH = Math.Min(tH, m2 / c); }
            }
        }
        // (the high bar is a ~1.5 m thick tube: its front edge arriving 0.5 s before the low bar still has it over me when I jump)
        private static bool Lines(float tL, float tH) => tL < 6f && tH > tL - 0.55f && tH < tL + 0.8f;
        private static bool ClashMoving(Vector3 p, Vector3 vel) { BarTimes(p, vel, out float tL, out float tH); return Lines(tL, tH); }

        // a pace round the ring that keeps the high bar off me while I'm up for the low one. Tries what I'm doing now,
        // standing still, then forward and back at a few speeds (closest to now first), and needs floor the whole way.
        private static bool RunPlan(Vector3 p, JcState s, out Vector3 dir, out float dur, out float speed)
        {
            dir = Vector3.zero; dur = 0f; speed = 0f;
            if (_spinners.Count == 0) return false;
            Vector3 mid = _spinners[0].Pivot; Vector3 d0 = p - mid; d0.y = 0f;
            float r = d0.magnitude; if (r < 1f) return false;
            float ang = Mathf.Atan2(d0.x, d0.z);
            Vector3 tan = new Vector3(Mathf.Cos(ang), 0f, -Mathf.Sin(ang));          // the way yaw goes up
            float ucur = Vector3.Dot(s.Vel, tan);
            var speeds = new List<float> { 0f, 3f, -3f, 5.5f, -5.5f, 8.5f, -8.5f };
            speeds.Sort((x, y) => Math.Abs(x - ucur).CompareTo(Math.Abs(y - ucur)));
            foreach (float u in speeds)
            {
                BarTimes(p, tan * u, out float tL, out float tH);
                if (tL > 6f || Lines(tL, tH)) continue;
                float runFor = Math.Min(tL + 0.6f, 4f), dist = Math.Abs(u) * runFor + 1.5f;
                bool ok = true;
                if (Math.Abs(u) > 0.1f)
                    for (float l = 0.8f; l <= dist; l += 0.8f)
                    {
                        float a2 = ang + Math.Sign(u) * l / r;
                        if (!IsFloor(mid + new Vector3(Mathf.Sin(a2), 0f, Mathf.Cos(a2)) * r)) { ok = false; break; }
                    }
                if (!ok) continue;
                dir = Math.Abs(u) > 0.1f ? tan * Math.Sign(u) : Vector3.zero; dur = runFor; speed = u;
                return true;
            }
            return false;
        }

        // the late game, one or two pieces: a spot on them that's as far from the other beans (and where other bots are
        // heading) as it can be, so they share the room out instead of piling up
        private static Vector3? SpreadSpot(Bot b, JcState s)
        {
            Vector3 mid = _spinners[0].Pivot;
            float span = Mathf.DeltaAngle(s.ArcLo, s.ArcHi); if (span <= 0f) span += 360f;
            Vector3? best = null; float bestScore = float.MinValue;
            for (int i = 0; i < 28; i++)
            {
                float a = (s.ArcLo + (float)_rng.NextDouble() * span) * Mathf.Deg2Rad;
                float r = _jcInner + 1.5f + (float)_rng.NextDouble() * Math.Max(0.5f, _jcOuter - _jcInner - 3f);
                Vector3 q = mid + new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a)) * r;
                if (!StandOk(q) || Clash(q)) continue;
                float near = 99f;
                for (int c = 0; c < _crowdPos.Count; c++)
                {
                    if (_crowdId[c] == b.NetId) continue;
                    var cp = _crowdPos[c]; near = Math.Min(near, Hyp(cp.x - q.x, cp.z - q.z));
                }
                foreach (var kv in _jc)
                {
                    if (kv.Key == b.NetId) continue;
                    var sp = kv.Value.Spot; near = Math.Min(near, Hyp(sp.x - q.x, sp.z - q.z));
                }
                Vector3 me = q - b.Agent.transform.position; me.y = 0f;
                float score = Math.Min(near, 6f) - me.magnitude * 0.08f + (float)_rng.NextDouble() * 0.4f;
                if (score > bestScore) { bestScore = score; best = q; }
            }
            return best;
        }

        // piece k still physically there (shaking counts; fallen or gone doesn't)
        private static bool PiecePresent(int k) { JsRefresh(); return k >= 0 && k < _jsGoneC.Length && !_jsGoneC[k] && _jsDyC[k] < 0.4f; }

        // what's left after the shaking pieces drop: islands of good pieces. If mine is 1-2 pieces and a bigger one is
        // reachable over the shaking piece(s) in time, go there (the nearest piece of the biggest one).
        private static bool MigratePlan(Vector3 p, JcState s, out float dist)
        {
            dist = 0f;
            int n = _jsPieces.Count;
            if (n < 3 || _spinners.Count == 0) return false;
            int mine = PieceUnder(p); if (mine < 0) mine = NearestPiece(p);
            if (mine < 0 || PieceBad(mine)) return false;
            var order = new List<int>(); for (int k = 0; k < n; k++) order.Add(k);
            order.Sort((x, y) => _jsAngle[x].CompareTo(_jsAngle[y]));
            int at = order.IndexOf(mine);
            // my island (good pieces next to mine)
            int mySize = 1;
            for (int i = 1; i < n && !PieceBad(order[(at + i) % n]); i++) mySize++;
            for (int i = 1; i < n && mySize < n && !PieceBad(order[(at - i + n) % n]); i++) mySize++;
            if (mySize > 2 || mySize >= n) return false;
            float now = Time.fixedTime, stepDeg = 360f / n;
            int bestSize = mySize, bestSgn = 0, bestSteps = 0;
            for (int sgn = -1; sgn <= 1; sgn += 2)
            {
                // walk out of my island, over shaking pieces only (a gone one is a gap: can't walk it)
                int i = 1;
                while (i < n && !PieceBad(order[(at + sgn * i + 2 * n) % n])) i++;
                float minLeft = 99f; bool ok = true;
                while (i < n)
                {
                    int k = order[(at + sgn * i + 2 * n) % n];
                    if (!PieceBad(k)) break;
                    if (!PiecePresent(k)) { ok = false; break; }
                    float shook = _jsShakeAt[k] >= 0f ? now - _jsShakeAt[k] : 0f;
                    minLeft = Math.Min(minLeft, 3.8f - shook);
                    i++;
                }
                if (!ok || i >= n) continue;
                // the island over there
                int size = 0, j = i;
                while (j < n + i && !PieceBad(order[(at + sgn * j + 2 * n) % n]) && size < n) { size++; j++; }
                Vector3 dm = p - _spinners[0].Pivot; dm.y = 0f;
                float r = Mathf.Clamp(dm.magnitude, _jcInner + 2.5f, Math.Max(_jcInner + 2.5f, _jcOuter - 2.5f));
                // into that island: its first piece's middle
                float myAng = Mathf.Atan2(dm.x, dm.z) * Mathf.Rad2Deg;
                float targ = _jsAngle[mine] + sgn * i * stepDeg;
                float arc = Mathf.DeltaAngle(myAng, targ) * sgn; if (arc < 0f) arc += 360f;
                float d = arc * Mathf.Deg2Rad * r;
                if (d / 8f + 0.6f > minLeft) continue;                       // wouldn't make it across before it drops
                if (size > bestSize || (size == bestSize && bestSgn != 0 && i < bestSteps))
                {
                    bestSize = size; bestSgn = sgn; bestSteps = i;
                    s.MigAng = Mathf.Repeat(targ + 180f, 360f) - 180f; s.MigR = r; s.MigDir = sgn; dist = d;
                }
            }
            if (bestSgn == 0) return false;
            MelonLogger.Msg($"[jump] a bot on a {mySize}-piece island heads for a {bestSize}-piece one, {dist:0} m away over the shaking piece(s)");
            return true;
        }

        private static readonly Dictionary<uint, MotorFunctionBeingGrabbed> _beingGrabbed = new Dictionary<uint, MotorFunctionBeingGrabbed>();
        private static bool IsGrabbed(Bot b)
        {
            try
            {
                if (!_beingGrabbed.TryGetValue(b.NetId, out var fn) || fn == null) { fn = b.Agent.GetMotorFunction<MotorFunctionBeingGrabbed>(); _beingGrabbed[b.NetId] = fn; }
                return fn != null && fn.IsBeingGrabbed;
            }
            catch { return false; }
        }

        // how crowded a spot is: beans near it, and other bots already headed there
        private static float Crowd(Vector3 q, uint me)
        {
            float c = 0f, qx = q.x, qz = q.z;
            for (int i = 0; i < _crowdPos.Count; i++)
            {
                if (_crowdId[i] == me) continue;
                var cp = _crowdPos[i];
                float m = Hyp(cp.x - qx, cp.z - qz); if (m < 2.5f) c += 2.5f - m;
            }
            foreach (var kv in _jc)
            {
                if (kv.Key == me) continue;
                var sp = kv.Value.Spot;
                float m = Hyp(sp.x - qx, sp.z - qz); if (m < 2f) c += 2f - m;
            }
            return c;
        }

        private static string FloorWhy(Vector3 q)
        {
            try
            {
                var hits = Physics.RaycastAll(new Vector3(q.x, _jcFloor + 2f, q.z), Vector3.down, 4f, -1, QueryTriggerInteraction.Ignore);
                var l = new List<string>();
                for (int i = 0; i < hits.Length && l.Count < 4; i++)
                {
                    var h = hits[i]; if (h.collider == null) continue;
                    Transform t = h.collider.transform; string what = t.name;
                    for (int k = 0; k < _jsPlatforms.Count; k++) { var pl = _jsPlatforms[k]; if (pl != null && t.IsChildOf(pl.transform)) { what += $" (piece {(k < _jsAngle.Length ? _jsAngle[k] : 0):0} deg{(PieceBad(k) ? ", bad" : "")})"; break; } }
                    foreach (var sp in _spinners) if (sp.T != null && t.IsChildOf(sp.T)) what += " (spinner)";
                    l.Add($"{what} y={h.point.y:0.00}");
                }
                return (IsFloor(q) ? "FLOOR" : "no floor") + (l.Count > 0 ? " [" + string.Join(", ", l) + "]" : " [nothing]");
            }
            catch (Exception e) { return "? " + e.Message; }
        }

        private static List<string> BadAngles()
        {
            var l = new List<string>();
            for (int k = 0; k < _jsPlatforms.Count && k < _jsAngle.Length; k++) if (PieceBad(k)) l.Add(_jsAngle[k].ToString("0"));
            return l;
        }
        private static int NearestPiece(Vector3 p)
        {
            int best = -1; float bd = float.MaxValue;
            for (int k = 0; k < _jsPieces.Count; k++) { Vector3 d = _jsPieces[k].center - p; d.y = 0f; if (d.sqrMagnitude < bd) { bd = d.sqrMagnitude; best = k; } }
            return best;
        }
        private static bool PieceBad(int k) { JsRefresh(); return k < 0 || k >= _jsBadC.Length || _jsBadC[k]; }
        private static bool PieceBadRaw(int k)
        {
            try { var pl = _jsPlatforms[k]; return pl == null || !pl.gameObject.activeInHierarchy || pl._hasTriggered || pl.IsShaking; }
            catch { return true; }
        }
    }
}
