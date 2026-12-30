// Our Tail Tag / Royal Fumble brain (the game has no bot for these).
//
// The rules live in Round.cs: grabbing someone who holds a tail while you don't steals it (and protects it for
// Tails.ProtectSeconds); whoever holds a tail when time runs out goes through. A bot plays it like a player:
//   - without a tail: goes after someone holding one, reconsidering every so often (closest by the way you'd actually
//     run there, not swarmed by everyone else, not still protected, and giving up on one it isn't gaining on), runs to
//     where they're going, and grabs once in reach. A held grab is a steal, the same as a real player's.
//   - with a tail: picks a spot that takes it away from whoever's coming (ramps and the raised middle included) and
//     goes there; jukes to one side, sometimes with a jump or a dive, when someone's right on it.
// Everyone can see who has a tail, so the bots know it too; they don't know anything a player couldn't see.
//
// The arena map (without it they only stay on the floor, never go up the ramps, and run into walls): before GO,
// the arena is sampled every 0.8 m from above: every surface a bean can stand on (floor, ramps, the middle, wall tops
// are found too but nothing leads there), and which neighbouring spots connect: a walk (ramps are just small steps),
// a hop up (up to ~1.3 m) or a drop. Bots find their way on it, so they go round walls and up ramps.
// Logged as [tail].
using System;
using System.Collections.Generic;
using System.Diagnostics;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;
using Il2CppFG.Common.Character.MotorSystem;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace KudoServer
{
    public static partial class Bots
    {
        private class TtState
        {
            public uint Target; public float RetargetAt, React, Speed = 1f, Lead;
            public float TargetSince, BestGap = float.MaxValue, BestGapAt;     // giving up on someone we don't gain on
            public float JukeUntil, JukeSide, NextJuke, JumpUntil, DiveUntil, NextHop;
            public Vector3 LastPos; public float LastMoveCheck, StuckUntil; public Vector3 StuckDir;
            public float NextProbe; public Vector3 ProbeDir, ProbeResult; public bool ProbeJump;
            public bool HadTail; public float GrabbingSince = -1f;
            public readonly List<int> Path = new List<int>(); public int PathAt; public float ReplanAt; public int Goal = -1; public int PathGoal = -1;
            public float NextFlee;
            public Vector3 LastDir; public float GoalScore = float.MinValue;
            public bool Cutter; public Vector3 CutAim; public float NextCut;
            public float ConfusedUntil, NextConfuse, Bias, WobblePhase;
            public float FailUntil = -1f; public int FailGoal = -1;   // no way to that goal: don't search again for a moment
            public float Aim;                                         // 0..1: how well it picks who it grabs (and when)
            public float GapJumpUntil;                                // a jump across a gap: the one jump allowed off a slope
            public float JumpDiveAt = -1f, JumpDiveFromY;             // a long jump across a gap: dive near the top of it for the extra reach
            public int JumpFrom = -1, JumpTo = -1; public float JumpCheckAt = -1f;   // a jump on the route: did we make it?
            public float RawUntil, LaunchUntil, LaunchFloorY, LaunchPeak, RideSince, RideLast = -9f, ClimbUntil; public Vector3 LaunchAim;
            public float AirLockUntil, LaunchDiveAt, PrevAngle = 999f, RampUntil; public Vector3 AirAim;                         // jumped: hold the line to the landing until we're down   // a launch off a spinner (no floor compensation)
            public Vector3 LastP; public float LastPT = -1f; public Vector3 VelW;     // our own speed in the world (spinners carry us)
            public float GrabUntil = -1f, NextGrabAt; public uint GrabId; public GameObject GrabGo; public bool GrabWrong, GrabEarly;
        }

        private struct TtBean { public uint Id; public Vector3 Pos, Vel; public GameObject Go; public bool Tail, Safe, Bot; public int Node, Team; }

        private static readonly Dictionary<uint, TtState> _tt = new Dictionary<uint, TtState>();
        private static readonly List<TtBean> _ttBeans = new List<TtBean>();
        private static readonly List<TtBean> _ttNear = new List<TtBean>();
        private static readonly List<(uint, Vector3, Vector3, GameObject)> _ttReal = new List<(uint, Vector3, Vector3, GameObject)>();
        private static readonly Dictionary<uint, int> _ttChasers = new Dictionary<uint, int>();
        private static int _ttFrame = -1;
        private static Vector3 _ttCenter, _mapMid; private static float _ttRadius = 20f, _ttFloorY, _mapR = 30f; private static bool _ttArena;
        private static float _ttLogAt, _ttStartAt = -1f;
        private static int _npMe, _npGoal, _npRoute;
        private static int _jumpDives;
        private static int _ttGrabTries, _ttSteals, _ttRetargets, _ttGaveUp, _ttNoPath, _ttConfused, _ttWrongGrabs, _ttEarlyGrabs, _ttCheapRetargets;
        // Arrays in the game's own memory: a plain C# array handed to RaycastNonAlloc is copied for the call and the results
        // land in the copy (our array stayed empty: no map, no walls seen), and the copy each call was garbage that froze
        // the server for seconds at a time (25 Oct). Made on first use, once the game's runtime is up.
        private static Il2CppStructArray<RaycastHit> _ttHitsA;
        private static Il2CppStructArray<RaycastHit> _ttHits => _ttHitsA ??= new Il2CppStructArray<RaycastHit>(128);   // (32 could cut a column's floor off on a level stacked with invisible walls)

        // ---- the arena map ----
        private const float TtCell = 0.8f, TtStep = 0.6f, TtHop = 1.9f, TtDrop = 7.5f;   // (hop: a jump onto a ledge up to 1.9 m, grabbing the edge; your climb off the block's side step was 1.7 m, 26 Oct)   // (drops: 4.5 m left no way off the disc, 26 Oct)
        private const byte EdgeWalk = 0, EdgeHop = 1, EdgeDrop = 2, EdgeJump = 3, EdgeLaunch = 4;
        private static readonly List<Vector3> _nP = new List<Vector3>();
        private static readonly List<float> _nUp = new List<float>();         // how flat each spot is (normal.y: 1 = flat)
        private const float WalkUp = 0.70f;                                     // steeper than ~45°: a bean slides back down
        private static readonly List<bool> _nPlat = new List<bool>();          // on a moving platform (Royal Fumble's disc)
        private static readonly List<bool> _nSlide = new List<bool>();         // a slide: can go down it, never up
        private static readonly List<bool> _nKin = new List<bool>();           // on something that moves by itself (the spinning disc)
        private static readonly List<IntPtr> _nFloor = new List<IntPtr>();     // the collider each spot is on
        private static readonly Dictionary<IntPtr, Collider> _floorCols = new Dictionary<IntPtr, Collider>();

        // A slide, not a ramp? Steepness alone can't tell: Royal Fumble's orange take-off wedges are ~50° and you run up
        // them; its purple slides are steep too and you slide back. The slides should be slippery, so: steep AND slippery,
        // or just very steep (over ~63°). (The map scan logs every steep surface with its material, to check this.)
        private static bool IsSlide(float up, Collider c)
        {
            if (up >= WalkUp) return false;
            if (up < 0.45f) return true;
            try { var m = c != null ? c.sharedMaterial : null; if (m != null && m.dynamicFriction < 0.25f) return true; } catch { }
            return false;
        }
        private class SlopeInfo { public int N; public float MinUp = 1f, MaxUp; public string Mat; public float Fric = -1f; public int Slides; }
        private static readonly Dictionary<string, SlopeInfo> _slopes = new Dictionary<string, SlopeInfo>();
        private static readonly List<List<int>> _nTo = new List<List<int>>();
        private static readonly List<List<byte>> _nKind = new List<List<byte>>();
        private static List<int>[] _nCol;
        private static int _nx, _nz, _navStage = -1, _navAt, _navLoadId = -1, _navMask, _navHops, _navDrops, _navLinks, _navJumps;
        private static Vector3 _nMin; private static float _navTop, _navBottom;
        private static readonly Stopwatch _navWatch = new Stopwatch();
        private static int _navFrames;
        private static bool NavReady => _navStage == 3 && _eStart != null && _eStart.Length == _nP.Count + 1;

        public static bool IsTailRound => Tails.UsesAccessory(Show.CurrentRound);    // (Team Tail Tag too: by teams; and Jinxed)
        // Jinxed is tail tag turned inside out: the jinxed (who "have" the accessory) do the chasing and the un-jinxed run.
        // So for the brain, "has a tail" means "is someone the others want to grab": in Jinxed that's the un-jinxed.
        private static bool TtJinx => Tails.IsJinxRound(Show.CurrentRound);
        private static bool Prey(uint id) => TtJinx ? Round.IsPlayingNetId(id) && !Round.HasTailNetId(id) : Round.HasTailNetId(id);
        private static bool TtTeams => Teams.IsTeamRound(Show.CurrentRound);
        // can they take a tail off us / we off them? Not your own team in Team Tail Tag
        private static bool Foes(int a, int b) => !TtTeams || a < 0 || b < 0 || a != b;

        private static void TailReset()
        {
            _tt.Clear(); _ttBeans.Clear(); _ttChasers.Clear(); _ttFrame = -1; _ttArena = false; _ttLogAt = 0f; _ttStartAt = -1f;
            _ttGrabTries = 0; _ttSteals = 0; _ttRetargets = 0; _ttGaveUp = 0; _ttNoPath = 0; _ttConfused = 0; _ttWrongGrabs = 0; _ttEarlyGrabs = 0; _ttCheapRetargets = 0; _jumpDives = 0; _probeN = 0; _npMe = _npGoal = _npRoute = _jumpsStruck = _launchTries = _launchOk = _launchLogs = 0; ClearFields(); _launchWatch.Clear(); _explainLogs = 0; _rampLogs = 0; _dangerAt = -99f; _dangerByTeam.Clear(); _movers.Clear(); _moverLogged = false; _moverNames.Clear();
            if (_navLoadId != StartPositions.LoadId) _navStage = -1;     // a new level: map it again (same level: keep it)
        }

        // called every physics step from FixedUpdate while a tail round's level is in (before GO too): builds the map in slices
        // (16 Nov, Hoopsie Daisy: the hoops are already out while the map's drawn, and they move to other slots once scored.
        // Their frames are left out of the map: switched off for the length of each slice of the drawing, on again after.)
        private static readonly List<Collider> _navHide = new List<Collider>();
        private static void HideHoops(bool hide)
        {
            if (hide) { _navHide.Clear(); if (!IsHoopsRound) return; Hoops.SolidColliders(_navHide); }
            foreach (var c in _navHide) { try { if (c != null) c.enabled = !hide; } catch { } }
            if (!hide) _navHide.Clear();
        }

        private static void TailNavStep()
        {
            if (NavReady && _navLoadId == StartPositions.LoadId)
            {
                // (only once the round's going: before GO the spinners stand still and nothing looked like it moved, 26 Oct)
                if (!Round.Running || Time.realtimeSinceStartup < Round.GoTime + 1f) return;
                if (_motionDone) return;
                bool finishing = _motionAt >= 0f && Time.fixedTime - _motionAt >= 0.5f;     // (the step that looks for room again)
                if (finishing) HideHoops(true);
                try { MotionCheck(); } catch (Exception e) { _motionDone = true; MelonLogger.Warning("[tail] motion check: " + e.Message); }
                finally { if (finishing) HideHoops(false); }
                return;
            }
            if (!StartPositions.HasPoints || StartPositions.Loading) return;
            _navWatch.Start(); _navFrames++;
            HideHoops(true);
            try
            {
                if (_navStage == -1 || _navLoadId != StartPositions.LoadId)
                {
                    _navLoadId = StartPositions.LoadId; _navRetried = false;
                    _nP.Clear(); _nUp.Clear(); _nPlat.Clear(); _nSlide.Clear(); _nKin.Clear(); _nFloor.Clear(); _roomLater.Clear(); _floorCols.Clear(); _motionAt = -1f; _motionDone = false; _launches.Clear(); _slopes.Clear(); _nTo.Clear(); _nKind.Clear(); _eStart = null; ClearFields(); _jumpFails.Clear(); _jumpOk.Clear(); _navHops = _navDrops = _navLinks = _navJumps = 0; _navFrames = 1;
                    _navWatch.Reset(); _navWatch.Start();
                    int m = 0;
                    try { m = RaceMask(); } catch { m = ~0; }
                    _navMask = m & ~(1 << 9) & ~(1 << 14) & ~(1 << 15);   // not beans or their ragdoll bones
                    var (mn, mx) = StartPositions.Bounds();
                    if (IsHoopsRound && Hoops.SlotBounds(out var hmn, out var hmx)) { mn = Vector3.Min(mn, hmn); mx = Vector3.Max(mx, hmx); }   // (the hoops can be out past where everyone starts)
                    _ttCenterGuess = (mn + mx) * 0.5f;
                    _nMin = new Vector3(mn.x - 30f, 0f, mn.z - 30f);
                    _nx = Mathf.CeilToInt((mx.x - mn.x + 60f) / TtCell) + 1;
                    _nz = Mathf.CeilToInt((mx.z - mn.z + 60f) / TtCell) + 1;
                    _navTop = mx.y + 35f; _navBottom = mn.y - 20f;
                    _nCol = new List<int>[_nx * _nz];
                    _navStage = 1; _navAt = 0;
                    return;
                }
                if (_navStage == 1) { NavSample(800); return; }      // (a few rays per column now: fewer columns a step)
                if (_navStage == 2) { NavLink(1500); return; }
                if (_navStage == 4) { NavJumps(600); return; }
            }
            catch (Exception e) { MelonLogger.Warning("[tail] map: " + e.Message); _navStage = 3; }
            finally { _navWatch.Stop(); HideHoops(false); }
        }

        // scan counters, for the map log line (why spots were or weren't kept)
        private static int _cCols, _cAnyHit, _cSurf, _cSteep, _cLoose, _cOtherLayer, _cRoom, _cBigIgnored, _cPlatform, _cFull, _cSlip;
        private static readonly List<float> _slipYs = new List<float>();
        private static readonly List<RaycastHit> _colList = new List<RaycastHit>(32);
        private static readonly Dictionary<string, int> _cSlipBy = new Dictionary<string, int>();
        private static readonly Dictionary<string, int> _roomSamples = new Dictionary<string, int>();
        private static readonly Dictionary<string, int> _cRoomBy = new Dictionary<string, int>(), _cLayerBy = new Dictionary<string, int>();
        private static Il2CppReferenceArray<Collider> _ttOverA;
        private static Il2CppReferenceArray<Collider> _ttOver => _ttOverA ??= new Il2CppReferenceArray<Collider>(16);
        private static readonly int[] _cLayerN = new int[32];
        private static bool _navRetried;
        private static readonly Dictionary<IntPtr, float> _colHit = new Dictionary<IntPtr, float>();

        private static void NavSample(int budget)
        {
            if (_navAt == 0) { _cCols = _cAnyHit = _cSurf = _cSteep = _cLoose = _cOtherLayer = _cRoom = _cBigIgnored = _cPlatform = _cFull = _cSlip = 0; _cRoomBy.Clear(); _cLayerBy.Clear(); _cSlipBy.Clear(); _roomSamples.Clear(); Array.Clear(_cLayerN, 0, 32); }
            int total = _nx * _nz;
            int end = Math.Min(total, _navAt + budget);
            var ys = new List<(float y, float up, bool plat, bool slide, IntPtr col, bool kin)>(8);
            for (int c = _navAt; c < end; c++)
            {
                int ix = c % _nx, iz = c / _nx;
                float x = _nMin.x + ix * TtCell, z = _nMin.z + iz * TtCell;
                _cCols++;
                // every layer: anything the beans don't stand on is skipped below (and counted, so the log says what it was)
                // Every surface down the column, one ray at a time, each starting just under the last thing it met. (A ray
                // that collects all its hits gets one per collider, the top one: Team Tail Tag's ramps run in under the top
                // floor, both parts of one big collider, and the bottom 4-5 m of every ramp wasn't on the map. 26 Oct.)
                _colList.Clear();
                float y0 = _navTop;
                for (int g = 0; g < 32; g++)
                {
                    if (!Physics.Raycast(new Vector3(x, y0, z), Vector3.down, out RaycastHit rh, y0 - _navBottom, -1, QueryTriggerInteraction.Ignore)) break;
                    _colList.Add(rh);
                    y0 = rh.point.y - 0.05f;
                    if (y0 <= _navBottom) break;
                    if (g == 31) _cFull++;
                }
                int n = _colList.Count;
                if (n == 0) continue;
                _cAnyHit++;
                ys.Clear(); _colHit.Clear(); _slipYs.Clear();
                // slippery stuff in this column (any layer): the pink slime slopes (26 Oct, Team Tail Tag: bots ran up them)
                for (int i = 0; i < n; i++)
                {
                    var hc = _colList[i].collider;
                    if (hc == null) continue;
                    string hn = hc.name ?? "";
                    if (hn.IndexOf("slip", StringComparison.OrdinalIgnoreCase) >= 0 || hn.IndexOf("slime", StringComparison.OrdinalIgnoreCase) >= 0) _slipYs.Add(_colList[i].point.y);
                }
                for (int i = 0; i < n; i++)
                {
                    var h = _colList[i];
                    if (h.collider == null) continue;
                    int layer = h.collider.gameObject.layer;
                    if ((_navMask & (1 << layer)) == 0) { _cOtherLayer++; _cLayerN[layer]++; Count(_cLayerBy, LayerMask.LayerToName(layer) + "(" + layer + ")"); continue; }
                    if (!_colHit.ContainsKey(h.collider.Pointer)) _colHit[h.collider.Pointer] = h.point.y;   // where this column first meets each collider (its top here)
                    if (h.normal.y < 0.6f) { _cSteep++; continue; }                               // too steep to stand on
                    var rb = h.collider.attachedRigidbody;
                    // loose things (balls, eggs) aren't floor; a physics object wider than 3 m is a platform (Royal
                    // Fumble's big spinning disc in the middle: skipped as "loose", so nobody could ever follow you up there)
                    bool plat = false;
                    if (rb != null && !rb.isKinematic) { Vector3 bs = h.collider.bounds.size; if (bs.x < 3f || bs.z < 3f) { _cLoose++; continue; } _cPlatform++; plat = true; }
                    bool slide = IsSlide(h.normal.y, h.collider);
                    // a slope that's slippery (slime on it, or a very low-friction surface): you slide down it, you can't run up
                    if (!slide && h.normal.y < 0.985f)
                    {
                        bool slip = false;
                        foreach (float sy in _slipYs) if (Math.Abs(sy - h.point.y) < 0.7f) { slip = true; break; }
                        if (!slip) try { var pm = h.collider.sharedMaterial; if (pm != null && pm.dynamicFriction < 0.15f) slip = true; } catch { }
                        if (slip) { slide = true; _cSlip++; Count(_cSlipBy, h.collider.name); }
                    }
                    if (h.normal.y < 0.8f)
                    {
                        string nm = h.collider.name ?? "?";
                        if (!_slopes.TryGetValue(nm, out var si))
                        {
                            si = _slopes[nm] = new SlopeInfo();
                            try { var m = h.collider.sharedMaterial; si.Mat = m != null ? m.name : "none"; si.Fric = m != null ? m.dynamicFriction : -1f; } catch { si.Mat = "?"; }
                        }
                        si.N++; si.MinUp = Math.Min(si.MinUp, h.normal.y); si.MaxUp = Math.Max(si.MaxUp, h.normal.y); if (slide) si.Slides++;
                    }
                    ys.Add((h.point.y, h.normal.y, plat, slide, h.collider.Pointer, rb != null && rb.isKinematic));
                    if (!_floorCols.ContainsKey(h.collider.Pointer)) _floorCols[h.collider.Pointer] = h.collider;
                }
                ys.Sort((a, b) => b.y.CompareTo(a.y));
                float last = float.MaxValue;
                foreach (var (y, up, plat, slide, own, kin) in ys)
                {
                    if (last - y < 0.4f) continue;
                    last = y;
                    _cSurf++;
                    Vector3 p = new Vector3(x, y, z);
                    // room for a bean to stand here (no wall or ceiling in the way). Arena-sized volumes don't count: an
                    // invisible box round the whole level would otherwise rule out every spot.
                    int k = Physics.OverlapCapsuleNonAlloc(p + Vector3.up * 0.6f, p + Vector3.up * 1.35f, 0.28f, _ttOver, _navMask, QueryTriggerInteraction.Ignore);
                    Collider blocker = null;
                    for (int i = 0; i < k; i++)
                    {
                        var o = _ttOver[i];
                        if (o == null) continue;
                        if (o.Pointer == own) continue;   // the floor isn't in its own way
                        // Floors built from two colliders stacked a few cm apart (Royal Fumble's disc, orange blocks and bridges:
                        // 26 Oct, x460/x309/x367 "no room"): the one just under our feet isn't in the way either. Anything this
                        // column met at or below floor level is underneath us; a wall beside us or a roof above still counts.
                        if (_colHit.TryGetValue(o.Pointer, out float topHere) && topHere <= y + 0.3f) continue;
                        var ob = o.attachedRigidbody;
                        if (ob != null && !ob.isKinematic) continue;
                        Vector3 sz = o.bounds.size;
                        if (sz.x > 60f && sz.z > 60f) { _cBigIgnored++; continue; }
                        blocker = o; break;
                    }
                    if (blocker != null)
                    {
                        _cRoom++; Count(_cRoomBy, blocker.name); _roomLater.Add((p, up, plat, slide, own, kin, c, blocker.name ?? "?"));
                        string bn = blocker.name ?? "?";
                        int seen = _roomSamples.TryGetValue(bn, out int sv) ? sv : 0;
                        if (seen < 2)
                        {
                            _roomSamples[bn] = seen + 1;
                            Bounds bb = blocker.bounds;
                            string fl = _floorCols.TryGetValue(own, out var fc) && fc != null ? $"'{fc.name}' layer {fc.gameObject.layer}" : "?";
                            MelonLogger.Msg($"[tail] no room at ({p.x:0.0}, {p.y:0.00}, {p.z:0.0}) on {fl} (flat {up:0.00}): '{bn}' layer {blocker.gameObject.layer} " +
                                            $"{(blocker.attachedRigidbody != null ? (blocker.attachedRigidbody.isKinematic ? "kinematic" : "moving") : "static")} {blocker.GetIl2CppType().Name}, " +
                                            $"bounds ({bb.min.x:0.0}, {bb.min.y:0.0}, {bb.min.z:0.0})..({bb.max.x:0.0}, {bb.max.y:0.0}, {bb.max.z:0.0}), " +
                                            $"{(_colHit.TryGetValue(blocker.Pointer, out float bh) ? $"this column meets it at y {bh:0.00}" : "this column never meets it")}");
                        }
                        continue;
                    }
                    int id = _nP.Count;
                    _nP.Add(p); _nUp.Add(up); _nPlat.Add(plat); _nSlide.Add(slide); _nKin.Add(kin); _nFloor.Add(own); _nTo.Add(new List<int>(6)); _nKind.Add(new List<byte>(6));
                    (_nCol[c] ??= new List<int>(2)).Add(id);
                }
            }
            _navAt = end;
            if (_navAt >= total)
            {
                _navStage = 2; _navAt = 0;
                MelonLogger.Msg($"[tail] map scan: {_cCols} columns, {_cAnyHit} hit something, {_cSurf} surfaces to stand on " +
                                $"(skipped: {_cSteep} too steep, {_cLoose} loose objects ({_cPlatform} on moving platforms kept), {_cOtherLayer} on layers beans ignore [{Top(_cLayerBy)}]), " +
                                $"{_cRoom} with no room [{Top(_cRoomBy)}], {_cBigIgnored} arena-sized volume(s) ignored; {_cSlip} slippery (slides) [{Top(_cSlipBy)}]; {_cFull} column(s) with 32+ surfaces");
                if (_nP.Count == 0)
                {
                    NavExplainCentre();
                    // the floor may be on a layer our mask left out: once, add the layers the rays kept meeting and scan again
                    if (!_navRetried && _cOtherLayer > 200)
                    {
                        _navRetried = true;
                        var added = new List<string>();
                        for (int l = 0; l < 32; l++)
                            if (_cLayerN[l] > 200 && l != 9 && l != 14 && l != 15) { _navMask |= 1 << l; added.Add(LayerMask.LayerToName(l) + "(" + l + ")"); }
                        if (added.Count > 0)
                        {
                            MelonLogger.Msg($"[tail] scanning again with {string.Join(", ", added)} counted as floor");
                            _navStage = 1; _navAt = 0;
                            for (int i = 0; i < _nCol.Length; i++) _nCol[i] = null;
                        }
                    }
                }
            }
        }

        private static void Count(Dictionary<string, int> d, string k) { k ??= "?"; d[k] = (d.TryGetValue(k, out int v) ? v : 0) + 1; }
        private static string Top(Dictionary<string, int> d)
        {
            var l = new List<KeyValuePair<string, int>>(d); l.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < Math.Min(4, l.Count); i++) sb.Append(i > 0 ? ", " : "").Append(l[i].Key).Append(" x").Append(l[i].Value);
            return sb.ToString();
        }

        // no spot at all: say exactly what a ray straight down the middle of the arena meets
        private static void NavExplainCentre()
        {
            try
            {
                Vector3 from = new Vector3(_ttCenterGuess.x, _navTop, _ttCenterGuess.z);
                int n = Physics.RaycastNonAlloc(from, Vector3.down, _ttHits, _navTop - _navBottom, -1, QueryTriggerInteraction.Collide);
                var sb = new System.Text.StringBuilder($"[tail] nothing to stand on found; straight down at ({from.x:0.0}, {from.z:0.0}) from y {_navTop:0} to {_navBottom:0}: {n} hit(s)");
                for (int i = 0; i < n; i++)
                {
                    var h = _ttHits[i]; var c = h.collider; if (c == null) continue;
                    sb.Append($"\n    '{c.name}' {c.GetIl2CppType().Name} layer {LayerMask.LayerToName(c.gameObject.layer)}({c.gameObject.layer}) " +
                              $"at y {h.point.y:0.00} normal.y {h.normal.y:0.00} trigger={c.isTrigger} size {c.bounds.size} " +
                              $"inMask={((_navMask & (1 << c.gameObject.layer)) != 0)}");
                }
                MelonLogger.Msg(sb.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[tail] explain: " + e.Message); }
        }
        private static Vector3 _ttCenterGuess;

        private static readonly int[] _dx = { 1, -1, 0, 0, 1, 1, -1, -1 }, _dz = { 0, 0, 1, -1, 1, -1, 1, -1 };

        // something solid between two neighbouring spots? A big moving platform doesn't count: that's what we're stepping
        // onto (the disc's own rim cut every way onto it)
        private static bool LinkBlocked(Vector3 a, Vector3 b)
        {
            Vector3 d = b - a; float len = d.magnitude;
            if (len < 0.001f) return false;
            int n = Physics.RaycastNonAlloc(a, d / len, _ttHits, len, _navMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                var c = _ttHits[i].collider;
                if (c == null) continue;
                var rb = c.attachedRigidbody;
                if (rb != null && !rb.isKinematic) continue;
                return true;
            }
            return false;
        }
        // a sheer side between a spot and a higher one: a ray just above our feet towards it meets a near-vertical face
        private static bool Ledge(Vector3 a, Vector3 b)
        {
            Vector3 from = a + Vector3.up * 0.15f, to = new Vector3(b.x, from.y, b.z);
            Vector3 d = to - from; float len = d.magnitude;
            if (len < 0.001f) return false;
            int n = Physics.RaycastNonAlloc(from, d / len, _ttHits, len, _navMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                var c = _ttHits[i].collider;
                if (c == null) continue;
                var rb = c.attachedRigidbody;
                if (rb != null && !rb.isKinematic) continue;
                if (_ttHits[i].normal.y < 0.5f) return true;
            }
            return false;
        }
        // link a to b if a bean can get from one to the other (walk, hop up, drop down); returns whether it did
        private static bool TryLink(int a, int b)
        {
            Vector3 pa = _nP[a], pb = _nP[b];
            float dy = pb.y - pa.y;
            byte kind;
            // up a slope too steep to walk (the purple slides): beans slide back down, so never plan to go up
            // there (25 Oct: bots kept jumping at them and sliding down). Down it is fine.
            bool steep = _nSlide[a] || _nSlide[b];
            if (dy > 0.12f && steep) return false;
            // a steady rise up a slope is walking, not a series of hops: jumping on a slope makes a bean slip back
            // down (25 Oct: bots hopped all the way up a purple ramp and never got up it)
            float horiz = new Vector2(pb.x - pa.x, pb.z - pa.z).magnitude;
            bool onSlope = _nUp[a] < 0.92f || _nUp[b] < 0.92f;
            // (a step up with a sheer side, like the orange block at the top of a purple slope, is a hop: you
            // can't walk up a 0.45 m ledge. 26 Oct: bots walked into the block's side at the top of the slope.)
            bool ledge = dy > 0.3f && dy <= TtHop && Ledge(pa, pb);
            if (!ledge && (Math.Abs(dy) <= TtStep || (onSlope && !steep && Math.Abs(dy) <= horiz * 1.45f)))
            {
                if (LinkBlocked(pa + Vector3.up * 0.9f, pb + Vector3.up * 0.9f)) return false;
                kind = EdgeWalk;
            }
            else if (dy > 0f && dy <= TtHop)
            {
                // only onto something flat (26 Oct: with hops up to 1.9 m, a ramp's side counted as a ledge, and a
                // holder jumped onto a ramp from the side; land sideways on a slope and you slide straight off it)
                if (_nUp[b] < 0.97f || _nSlide[b]) return false;
                // up onto it: the way over the lip must be clear at the top of the hop
                if (LinkBlocked(pa + Vector3.up * (dy + 0.8f), pb + Vector3.up * 0.8f)) return false;
                kind = EdgeHop; _navHops++;
            }
            else if (dy < 0f && -dy <= TtDrop)
            {
                // off a ledge: clear going out at our own height
                if (LinkBlocked(pa + Vector3.up * 0.9f, new Vector3(pb.x, pa.y + 0.9f, pb.z))) return false;
                kind = EdgeDrop; _navDrops++;
            }
            else return false;
            _nTo[a].Add(b); _nKind[a].Add(kind); _navLinks++;
            return true;
        }

        private static void NavLink(int budget)
        {
            int end = Math.Min(_nP.Count, _navAt + budget);
            for (int a = _navAt; a < end; a++)
            {
                Vector3 pa = _nP[a];
                int ix = Mathf.RoundToInt((pa.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((pa.z - _nMin.z) / TtCell);
                for (int k = 0; k < 8; k++)
                {
                    int jx = ix + _dx[k], jz = iz + _dz[k];
                    if (jx < 0 || jz < 0 || jx >= _nx || jz >= _nz) continue;
                    var col = _nCol[jz * _nx + jx];
                    if (col == null) continue;
                    foreach (int b in col) TryLink(a, b);
                }
            }
            _navAt = end;
            if (_navAt >= _nP.Count) { _navStage = 4; _navAt = 0; }
        }

        // Jumps across gaps (the only way onto Royal Fumble's disc is jumping to it from the orange blocks).
        // From every spot at the edge of something, look out 1.6-7.2 m in 16 directions: somewhere to land within a real
        // jump's reach (JumpReach), a gap in between (if you could just walk there, it's not a jump), nothing in the way of the arc.
        private static readonly float[] _jumpDist = { 1.6f, 2.2f, 2.8f, 3.4f, 4.0f, 4.8f, 5.6f, 6.4f, 7.2f };
        // How far a running jump carries. From the logs (26 Oct): running ~9.5 m/s, gravity ~23.6 m/s², and a jump from
        // flat ground tops out ~2 m up (bots jumping off the small spinner at y 0.85 peaked at 2.8; your 2.6 m jump onto the
        // disc was off the top of a rising ramp, which throws you higher). Bots plan with 80% of the distance, and only onto
        // something at most 1.2 m higher (feet have to clear the lip with room to land).
        private const float JumpRise = 2.0f, JumpGravity = 23.6f, JumpRun = 8.5f, JumpClimb = 1.2f;
        private static float JumpReach(float dy)
        {
            if (dy > JumpClimb) return 0f;                                      // can't get that high
            float tUp = MathF.Sqrt(2f * JumpRise / JumpGravity), tDown = MathF.Sqrt(2f * (JumpRise - dy) / JumpGravity);
            return 0.8f * JumpRun * (tUp + tDown);
        }
        private static void NavJumps(int budget)
        {
            int end = Math.Min(_nP.Count, _navAt + budget);
            for (int a = _navAt; a < end; a++)
            {
                int walkable = 0;
                foreach (byte k in _nKind[a]) if (k == EdgeWalk) walkable++;
                if (walkable >= 7) continue;                                    // in the middle of a floor: nothing to jump across
                if (_nSlide[a]) continue;                                       // no taking off from a slide
                // nor from something moving (a spinner): the bot can't line up a run-up while it's being carried round, and
                // the jumps from the small spinners only work with the spin's momentum (26 Oct)
                if (_nKin[a] || _nPlat[a]) continue;
                Vector3 pa = _nP[a];
                for (int dir = 0; dir < 16; dir++)
                {
                    float ang = dir * Mathf.PI / 8f;
                    Vector3 fwd = new Vector3(Mathf.Cos(ang), 0f, Mathf.Sin(ang));
                    foreach (float dist in _jumpDist)
                    {
                        Vector3 t = pa + fwd * dist;
                        int ix = Mathf.RoundToInt((t.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((t.z - _nMin.z) / TtCell);
                        if (ix < 0 || iz < 0 || ix >= _nx || iz >= _nz) break;
                        var col = _nCol[iz * _nx + ix];
                        if (col == null) continue;
                        int land = -1;
                        foreach (int b in col)
                        {
                            float dy = _nP[b].y - pa.y;
                            if (dist > JumpReach(dy) || dy < -3.5f || _nSlide[b] || b == a) continue;
                            if (_nTo[a].Contains(b)) continue;
                            land = b; break;
                        }
                        if (land < 0) continue;
                        // a gap: halfway there, nothing to stand on at about our height
                        Vector3 mid = pa + fwd * (dist * 0.5f);
                        int mx = Mathf.RoundToInt((mid.x - _nMin.x) / TtCell), mz = Mathf.RoundToInt((mid.z - _nMin.z) / TtCell);
                        bool gap = true;
                        var mcol = _nCol[mz * _nx + mx];
                        if (mcol != null) foreach (int m in mcol) if (Math.Abs(_nP[m].y - pa.y) < 0.5f || Math.Abs(_nP[m].y - _nP[land].y) < 0.5f) { gap = false; break; }
                        if (!gap) break;                                        // walkable that way: the normal links cover it
                        Vector3 pb = _nP[land];
                        Vector3 top = new Vector3(mid.x, Math.Max(pa.y, pb.y) + (dist > 4.2f ? 2.2f : 1.6f), mid.z);
                        if (LinkBlocked(pa + Vector3.up * 1.0f, top) || LinkBlocked(top, pb + Vector3.up * 1.0f)) continue;
                        _nTo[a].Add(land); _nKind[a].Add(EdgeJump); _navLinks++; _navJumps++;
                        break;                                                  // the shortest jump that way is enough
                    }
                }
            }
            _navAt = end;
            if (_navAt >= _nP.Count)
            {
                BuildArrays();
                _navStage = 3;
                MelonLogger.Msg($"[tail] arena map: {_nP.Count} spots to stand on, {_navLinks} links ({_navHops} hops up, {_navDrops} drops, {_navJumps} jumps across gaps), " +
                                $"{_navWatch.ElapsedMilliseconds} ms over {_navFrames} physics steps");
                NavExplainSlopes();
                NavExplainPlatforms();
            }
        }

        // Moving platforms (Royal Fumble's disc): how many ways lead onto them, and if none, why the spots around don't link
        private static void NavExplainPlatforms()
        {
            try
            {
                int plat = 0, inLinks = 0, outLinks = 0;
                for (int a = 0; a < _nP.Count; a++)
                {
                    if (_nPlat[a]) plat++;
                    for (int i = 0; i < _nTo[a].Count; i++)
                    {
                        int b = _nTo[a][i];
                        if (!_nPlat[a] && _nPlat[b]) inLinks++;
                        if (_nPlat[a] && !_nPlat[b]) outLinks++;
                    }
                }
                if (plat == 0) return;
                var why = new Dictionary<string, int>();
                float minUp = 1f, maxUp = 0f, minDy = 99f;
                if (inLinks == 0)
                {
                    for (int b = 0; b < _nP.Count; b++)
                    {
                        if (!_nPlat[b]) continue;
                        Vector3 pb = _nP[b];
                        int ix = Mathf.RoundToInt((pb.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((pb.z - _nMin.z) / TtCell);
                        for (int k = 0; k < 8; k++)
                        {
                            int jx = ix + _dx[k], jz = iz + _dz[k];
                            if (jx < 0 || jz < 0 || jx >= _nx || jz >= _nz) continue;
                            var col = _nCol[jz * _nx + jx]; if (col == null) continue;
                            foreach (int a in col)
                            {
                                if (_nPlat[a]) continue;
                                Vector3 pa = _nP[a]; float dy = pb.y - pa.y;
                                if (dy < -0.5f) continue;                          // (spots under the disc)
                                minUp = Math.Min(minUp, _nUp[a]); maxUp = Math.Max(maxUp, _nUp[a]); minDy = Math.Min(minDy, dy);
                                string r;
                                if (dy > 0.12f && (_nSlide[a] || _nSlide[b])) r = $"a slide (normal {Math.Min(_nUp[a], _nUp[b]):0.00})";
                                else if (dy > TtHop) r = "too high to hop";
                                else if (Physics.Linecast(pa + Vector3.up * (Math.Max(dy, 0f) + 0.8f), pb + Vector3.up * 0.8f, out var hit, _navMask, QueryTriggerInteraction.Ignore))
                                    r = "blocked by '" + (hit.collider != null ? hit.collider.name : "?") + "'";
                                else r = "should link";
                                Count(why, r);
                            }
                        }
                    }
                }
                // the best take-off spots: the nearest spots around the platforms, at most 2.5 m lower and not above them
                if (inLinks == 0)
                {
                    var cands = new List<(float d, float dy, int a)>();
                    for (int a = 0; a < _nP.Count; a++)
                    {
                        if (_nPlat[a]) continue;
                        float bestD = 99f, bestDy = 0f;
                        for (int b = 0; b < _nP.Count; b++)
                        {
                            if (!_nPlat[b]) continue;
                            float dy = _nP[b].y - _nP[a].y;
                            if (dy < -1f || dy > 2.5f) continue;
                            Vector3 h = _nP[b] - _nP[a]; h.y = 0f;
                            float d = h.magnitude;
                            if (d < bestD) { bestD = d; bestDy = dy; }
                        }
                        if (bestD < 5f) cands.Add((bestD, bestDy, a));
                    }
                    cands.Sort((x, y) => x.d.CompareTo(y.d));
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < Math.Min(6, cands.Count); i++)
                    {
                        var (d, dy, a) = cands[i];
                        int walk = 0; foreach (byte k in _nKind[a]) if (k == EdgeWalk) walk++;
                        sb.Append($" [{d:0.0} m away, platform {dy:+0.0;-0.0} m higher, flatness {_nUp[a]:0.00}{(_nSlide[a] ? " SLIDE" : "")}, {walk} walk links, {_nTo[a].Count} links]");
                    }
                    MelonLogger.Msg($"[tail] nearest take-off spots for the platforms ({cands.Count} within 5 m):{(cands.Count == 0 ? " none" : sb.ToString())}");
                }
                MelonLogger.Msg($"[tail] moving platforms: {plat} spot(s), {inLinks} way(s) on, {outLinks} way(s) off" +
                                (inLinks == 0 ? $"; nothing leads on: neighbours' height below {minDy:0.00} m+, flatness {minUp:0.00}-{maxUp:0.00}; {Top(why)}" : ""));
            }
            catch (Exception e) { MelonLogger.Warning("[tail] platforms: " + e.Message); }
        }

        private static void NavExplainSlopes()
        {
            var l = new List<KeyValuePair<string, SlopeInfo>>(_slopes);
            l.Sort((x, y) => y.Value.N.CompareTo(x.Value.N));
            var sb = new System.Text.StringBuilder("[tail] steep surfaces (over ~37°):");
            for (int i = 0; i < Math.Min(8, l.Count); i++)
            {
                var v = l[i].Value;
                sb.Append($" '{l[i].Key}' x{v.N} normal {v.MinUp:0.00}-{v.MaxUp:0.00} material '{v.Mat}' friction {v.Fric:0.00} ({v.Slides} counted as slide);");
            }
            MelonLogger.Msg(sb.ToString());
        }

        // ---- probe (26 Oct: bots never came onto the disc, three fixes on guesses; this logs what's really there) ----
        private static int _probeN;
        private const bool ProbeOn = false;   // (a ~30 ms hitch each time: only for chasing a map problem)
        private static string ColDesc(Collider c)
        {
            if (c == null) return "?";
            string t = "?"; try { t = c.GetIl2CppType().Name; } catch { }
            try { var mc = c.TryCast<MeshCollider>(); if (mc != null) t += mc.convex ? "(convex)" : "(not convex)"; } catch { }
            string rb = "static";
            try { var r = c.attachedRigidbody; if (r != null) rb = r.isKinematic ? "kinematic body '" + r.name + "'" : "moving body '" + r.name + "'"; } catch { }
            int l = c.gameObject.layer;
            Bounds bd = c.bounds;
            return $"'{c.name}' {t} layer {LayerMask.LayerToName(l)}({l}){((_navMask & (1 << l)) != 0 ? "" : " NOT-IN-MASK")} {rb}{(c.isTrigger ? " TRIGGER" : "")} " +
                   $"bounds y {bd.min.y:0.00}..{bd.max.y:0.00} size ({bd.size.x:0.0}, {bd.size.y:0.0}, {bd.size.z:0.0})";
        }
        private static void ProbeSpot(string who, Vector3 pos, int node)
        {
            if (_probeN >= 6) return;
            _probeN++;
            try
            {
                var sb = new System.Text.StringBuilder($"[tail] probe {who} at ({pos.x:0.0}, {pos.y:0.00}, {pos.z:0.0}): map spot under them = {node}");
                if (node >= 0) sb.Append($" at y {_nP[node].y:0.00} flat {_nUp[node]:0.00} platform={_nPlat[node]} slide={_nSlide[node]} {_nTo[node].Count} links");
                // everything straight down through them
                int n = Physics.RaycastNonAlloc(new Vector3(pos.x, _navTop, pos.z), Vector3.down, _ttHits, _navTop - _navBottom, -1, QueryTriggerInteraction.Ignore);
                var hits = new List<(float y, float up, Collider c)>();
                for (int i = 0; i < n; i++) { var h = _ttHits[i]; if (h.collider != null) hits.Add((h.point.y, h.normal.y, h.collider)); }
                hits.Sort((x, y) => y.y.CompareTo(x.y));
                sb.Append($"\n    straight down: {hits.Count} hit(s)");
                var colTop = new Dictionary<IntPtr, float>();
                foreach (var (y, up, c) in hits) { colTop[c.Pointer] = y; sb.Append($"\n      y {y:0.00} normal.y {up:0.00} {ColDesc(c)}"); }
                // map spots in this column and the ones around it
                int ix = Mathf.RoundToInt((pos.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((pos.z - _nMin.z) / TtCell);
                sb.Append("\n    map spots here and around:");
                for (int jz = iz - 1; jz <= iz + 1; jz++)
                    for (int jx = ix - 1; jx <= ix + 1; jx++)
                    {
                        if (jx < 0 || jz < 0 || jx >= _nx || jz >= _nz) continue;
                        var col = _nCol[jz * _nx + jx];
                        sb.Append($" [{jx - ix:+0;-0;0},{jz - iz:+0;-0;0}:");
                        if (col == null) sb.Append(" none");
                        else foreach (int m in col) sb.Append($" y{_nP[m].y:0.00}{(_nPlat[m] ? "P" : "")}/{_nTo[m].Count}l");
                        sb.Append("]");
                    }
                // the room test on the floor right under them (the first floor-ish hit at or below their feet)
                foreach (var (y, up, c) in hits)
                {
                    if (y > pos.y + 0.5f || up < 0.6f) continue;
                    if ((_navMask & (1 << c.gameObject.layer)) == 0) continue;
                    Vector3 fp = new Vector3(pos.x, y, pos.z);
                    int k = Physics.OverlapCapsuleNonAlloc(fp + Vector3.up * 0.6f, fp + Vector3.up * 1.35f, 0.28f, _ttOver, _navMask, QueryTriggerInteraction.Ignore);
                    sb.Append($"\n    room test on '{c.name}' at y {y:0.00}: {k} overlap(s)");
                    for (int i = 0; i < k; i++)
                    {
                        var o = _ttOver[i]; if (o == null) continue;
                        string ch = colTop.TryGetValue(o.Pointer, out float cy) ? $"column meets it at y {cy:0.00}" : "column never meets it";
                        string pen = "";
                        try
                        {
                            // how far and which way it actually pushes a bean standing here
                            var cap = _probeCap;
                            if (cap != null)
                            {
                                cap.transform.position = fp + Vector3.up * 0.975f;
                                if (Physics.ComputePenetration(cap, cap.transform.position, Quaternion.identity, o, o.transform.position, o.transform.rotation, out Vector3 dir, out float dist))
                                    pen = $", pushes {dist:0.00} m towards ({dir.x:0.0}, {dir.y:0.0}, {dir.z:0.0})";
                                else pen = ", no real overlap";
                            }
                        }
                        catch { }
                        sb.Append($"\n      {(o.Pointer == c.Pointer ? "(the floor itself) " : "")}{ColDesc(o)}; {ch}{pen}");
                    }
                    try { if (_probeCapC != null) _probeCapC.transform.position = new Vector3(0f, -10000f, 0f); } catch { }
                    break;
                }
                // the flat area they're on: how it connects to the rest of the map
                if (node >= 0)
                {
                    var inComp = new HashSet<int> { node };
                    var q = new Queue<int>(); q.Enqueue(node);
                    while (q.Count > 0 && inComp.Count < 4000)
                    {
                        int a = q.Dequeue();
                        for (int i = 0; i < _nTo[a].Count; i++)
                            if (_nKind[a][i] == EdgeWalk && Math.Abs(_nP[_nTo[a][i]].y - _nP[a].y) < 0.5f && inComp.Add(_nTo[a][i])) q.Enqueue(_nTo[a][i]);
                    }
                    int inWalk = 0, inHop = 0, inJump = 0, outAny = 0;
                    var compY = new Dictionary<int, float>();
                    foreach (int m in inComp)
                    {
                        Vector3 pm = _nP[m];
                        compY[Mathf.RoundToInt((pm.x - _nMin.x) / TtCell) + Mathf.RoundToInt((pm.z - _nMin.z) / TtCell) * _nx] = pm.y;
                        foreach (int t in _nTo[m]) if (!inComp.Contains(t)) outAny++;
                    }
                    var near = new List<(float d, float dy, int a)>();
                    for (int a = 0; a < _nP.Count; a++)
                    {
                        if (inComp.Contains(a)) continue;
                        for (int i = 0; i < _nTo[a].Count; i++)
                            if (inComp.Contains(_nTo[a][i])) { byte kk = _nKind[a][i]; if (kk == EdgeWalk) inWalk++; else if (kk == EdgeHop) inHop++; else if (kk == EdgeJump) inJump++; }
                        Vector3 pa = _nP[a];
                        int ax = Mathf.RoundToInt((pa.x - _nMin.x) / TtCell), az = Mathf.RoundToInt((pa.z - _nMin.z) / TtCell);
                        float best = 99f, bdy = 0f;
                        for (int dz = -6; dz <= 6; dz++)
                            for (int dx = -6; dx <= 6; dx++)
                            {
                                if (!compY.TryGetValue(ax + dx + (az + dz) * _nx, out float cy)) continue;
                                float dyc = cy - pa.y; if (dyc < -1f || dyc > 3f) continue;
                                float d = Mathf.Sqrt(dx * dx + dz * dz) * TtCell;
                                if (d < best) { best = d; bdy = dyc; }
                            }
                        if (best < 5f) near.Add((best, bdy, a));
                    }
                    near.Sort((x, y) => x.d.CompareTo(y.d));
                    sb.Append($"\n    their flat area: {inComp.Count}{(inComp.Count >= 4000 ? "+ (the main floor)" : "")} spot(s); ways in: {inWalk} walk, {inHop} hop, {inJump} jump; {outAny} way(s) out");
                    sb.Append("\n    nearest spots outside it:");
                    for (int i = 0; i < Math.Min(8, near.Count); i++)
                    {
                        var (d, dy, a) = near[i];
                        int w = 0, j = 0; for (int ei = 0; ei < _nKind[a].Count; ei++) { if (_nKind[a][ei] == EdgeWalk) w++; else if (_nKind[a][ei] == EdgeJump) j++; }
                        sb.Append($" [{d:0.0} m, area {dy:+0.00;-0.00} m higher, at ({_nP[a].x:0.0}, {_nP[a].y:0.00}, {_nP[a].z:0.0}) flat {_nUp[a]:0.00}{(_nSlide[a] ? " SLIDE" : "")}, {w} walk/{j} jump links]");
                    }
                    if (near.Count == 0) sb.Append(" none within 5 m");
                }
                MelonLogger.Msg(sb.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[tail] probe: " + e); }
        }
        // a bean-sized capsule used only to measure overlaps (no physics: a trigger on an ignored layer, kinematic)
        private static CapsuleCollider _probeCapC;
        private static CapsuleCollider _probeCap
        {
            get
            {
                if (_probeCapC != null) return _probeCapC;
                var go = new GameObject("KudoProbeCapsule");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.layer = 13;                                   // CameraCollider: nothing we care about hits it
                var c = go.AddComponent<CapsuleCollider>();
                c.radius = 0.28f; c.height = 0.75f + 0.56f; c.direction = 1; c.isTrigger = true;
                _probeCapC = c;
                return c;
            }
        }

        // the spot under a position (its own column first, then the neighbours)
        private static int NavNodeAt(Vector3 p)
        {
            if (!NavReady || _nCol == null) return -1;
            int ix = Mathf.RoundToInt((p.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((p.z - _nMin.z) / TtCell);
            int best = -1; float bestD = float.MaxValue;
            for (int r = 0; r <= 2 && best < 0; r++)
                for (int jx = ix - r; jx <= ix + r; jx++)
                    for (int jz = iz - r; jz <= iz + r; jz++)
                    {
                        if (jx < 0 || jz < 0 || jx >= _nx || jz >= _nz) continue;
                        var col = _nCol[jz * _nx + jx];
                        if (col == null) continue;
                        foreach (int n in col)
                        {
                            float dy = p.y - _nP[n].y;
                            if (dy < -0.8f || dy > 3f) continue;                 // a floor under us, not the one above or far below
                            float d = (_nP[n] - p).sqrMagnitude + dy * dy;
                            if (d < bestD) { bestD = d; best = n; }
                        }
                    }
            return best;
        }

        // ---- shortest ways from one spot to everywhere within reach (Dijkstra, stops past maxCost) ----
        private static float[] _dist; private static int[] _came, _stamp; private static int _stampN;
        private static readonly List<(float, int)> _heap = new List<(float, int)>();
        private static readonly List<int> _settled = new List<int>();
        private static void NavFlood(int from, float maxCost, int maxSettle = 2500)
        {
            int n = _nP.Count;
            if (_dist == null || _dist.Length < n) { _dist = new float[n]; _came = new int[n]; _stamp = new int[n]; _stampN = 0; }
            _stampN++; _heap.Clear(); _settled.Clear();
            _dist[from] = 0f; _came[from] = -1; _stamp[from] = _stampN;
            HeapPush(0f, from);
            _floods++;
            while (_heap.Count > 0)
            {
                var (d, u) = HeapPop();
                if (d > _dist[u] + 0.0001f) continue;
                if (d > maxCost || _settled.Count >= maxSettle) break;    // bounded work per search (Royal Fumble: 48 ms steps)
                _settled.Add(u);
                for (int j = _eStart[u], je = _eStart[u + 1]; j < je; j++)
                {
                    int v = _eTo[j];
                    float nd = d + _eW[j];
                    if (_stamp[v] != _stampN || nd < _dist[v]) { _stamp[v] = _stampN; _dist[v] = nd; _came[v] = u; HeapPush(nd, v); }
                }
            }
            _floodSettled += _settled.Count;
        }
        private static float FloodDist(int node) => node >= 0 && _stamp[node] == _stampN ? _dist[node] : float.MaxValue;
        private static void FloodPath(int node, List<int> into)
        {
            into.Clear();
            for (int c = node; c >= 0 && _stamp[c] == _stampN; c = _came[c]) into.Add(c);
            into.Reverse();
        }
        private static void HeapPush(float k, int v)
        {
            _heap.Add((k, v)); int i = _heap.Count - 1;
            while (i > 0) { int p = (i - 1) / 2; if (_heap[p].Item1 <= k) break; _heap[i] = _heap[p]; i = p; }
            _heap[i] = (k, v);
        }
        private static (float, int) HeapPop()
        {
            var top = _heap[0]; var last = _heap[_heap.Count - 1]; _heap.RemoveAt(_heap.Count - 1);
            int n = _heap.Count; if (n == 0) return top;
            int i = 0;
            while (true)
            {
                int l = i * 2 + 1, r = l + 1, m = i;
                float mk = last.Item1;
                if (l < n && _heap[l].Item1 < mk) { m = l; mk = _heap[l].Item1; }
                if (r < n && _heap[r].Item1 < mk) m = r;
                if (m == i) break;
                _heap[i] = _heap[m]; i = m;
            }
            _heap[i] = last;
            return top;
        }

        // at most a few big searches per physics step across all bots; the rest keep their route one more step
        private static float _searchStep = -1f; private static int _searchesThisStep, _holderThisStep, _chaserThisStep;
        // (28 Oct, 57 bots on Tail Tag: one holder's pick of where to run (a 6000-spot search and ~150 spots scored along
        // their routes) took the whole 2 ms by itself, so the chasers after it in the list got no searches at all, step after
        // step (20 000 "out of time" every 10 s): they never noticed their target had lost its tail and kept grabbing a
        // bean with none. Now: one holder pick per step at most, and the chasers' picks have their own allowance.)
        private static bool HolderBudget()
        {
            NewStep();
            if (_holderThisStep >= 1 || !SearchBudget()) return false;
            _holderThisStep++;
            return true;
        }
        private static readonly long ChaserBudgetTicks = Stopwatch.Frequency * 5 / 1000;
        private static bool ChaserBudget()
        {
            NewStep();
            if (_chaserThisStep >= 5) return false;
            if (Stopwatch.GetTimestamp() - _stepStart > ChaserBudgetTicks) { _budgetHits++; return false; }
            _chaserThisStep++;
            return true;
        }
        private static bool SearchBudget()
        {
            NewStep();
            if (_searchesThisStep >= 4) return false;
            // and a time ceiling: once the tail bots have used ~2 ms this physics step, no new searches until the next one
            if (Stopwatch.GetTimestamp() - _stepStart > StepBudgetTicks) { _budgetHits++; return false; }
            _searchesThisStep++;
            return true;
        }
        private static readonly long StepBudgetTicks = Stopwatch.Frequency * 2 / 1000;
        private static long _stepStart; private static int _budgetHits, _profSteps;
        private static void NewStep()
        {
            if (Time.fixedTime == _searchStep) return;
            _searchStep = Time.fixedTime; _searchesThisStep = 0; _holderThisStep = 0; _chaserThisStep = 0; _stepStart = Stopwatch.GetTimestamp(); _profSteps++;
        }

        // where the tail bots' time goes (logged every 5 s as [tail] time ...)
        private static readonly double[] _prof = new double[8];
        private static readonly string[] _profName = { "gather", "chaser decisions", "holder decisions", "(of which route searches)", "route following", "wall checks", "rest", "(of which choosing)" };
        private static int _aStarRuns, _aStarFails, _floods; private static long _aStarExp, _floodSettled;
        private static float _profLogAt;
        private static long Tick() => Stopwatch.GetTimestamp();
        private static void Prof(int k, long t0) { _prof[k] += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; }
        private static void ProfLog(float now)
        {
            if (now < _profLogAt) return;
            if (_profLogAt > 0f && _profSteps > 0)
            {
                var sb = new System.Text.StringBuilder($"[tail] time per physics step (ms):");
                double total = _prof[0] + _prof[1] + _prof[2] + _prof[5] + _prof[6];   // (3 and 7 are parts of 1 and 2)
                sb.Append($" total {total / _profSteps:0.00} =");
                for (int i = 0; i < _prof.Length; i++) if (_prof[i] > 0) sb.Append($" {_profName[i]} {_prof[i] / _profSteps:0.00},");
                sb.Append($" | {_aStarRuns} route search(es), {_aStarFails} failed, {(_aStarRuns > 0 ? _aStarExp / _aStarRuns : 0)} spots each; " +
                          $"{_floods} spot search(es), {(_floods > 0 ? _floodSettled / _floods : 0)} spots each; {_fieldRuns} distance map(s); out of time {_budgetHits} time(s)");
                MelonLogger.Msg(sb.ToString());
            }
            _profLogAt = now + 5f; Array.Clear(_prof, 0, _prof.Length); _profSteps = 0;
            _aStarRuns = _aStarFails = _floods = _budgetHits = _fieldRuns = 0; _aStarExp = _floodSettled = 0;
        }

        // ---- the map as flat arrays, built once when it's done ----
        // (26 Oct: every search worked out each step's length from Unity vectors, and each of those is a call into the game's
        // runtime: slow enough that a search was capped at 2500 spots, and routes onto the disc need more than that, so they
        // all failed and the bots waited under you instead.) Lengths and positions are plain numbers now.
        private static float[] _px, _py, _pz, _eW, _rW;
        private static int[] _eStart, _eTo, _rStart, _rFrom;
        private static float EdgeExtra(byte k) => k == EdgeHop ? 1.2f : k == EdgeDrop ? 0.6f : k == EdgeJump ? 2f : k == EdgeLaunch ? 6f : 0f;
        private static float H(int a, float gx, float gy, float gz)
        {
            float dx = _px[a] - gx, dy = _py[a] - gy, dz = _pz[a] - gz;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }
        private static bool _hoopsMap => IsHoopsRound;
        private static void BuildArrays()
        {
            int n = _nP.Count, m = 0;
            _px = new float[n]; _py = new float[n]; _pz = new float[n];
            for (int i = 0; i < n; i++) { Vector3 q = _nP[i]; _px[i] = q.x; _py[i] = q.y; _pz[i] = q.z; m += _nTo[i].Count; }
            var eStart = new int[n + 1]; _eTo = new int[m]; _eW = new float[m];
            var walkDeg = new int[n];
            for (int i = 0; i < n; i++) foreach (byte kk in _nKind[i]) if (kk == EdgeWalk) walkDeg[i]++;
            var inDeg = new int[n];
            int e = 0;
            for (int u = 0; u < n; u++)
            {
                eStart[u] = e;
                var to = _nTo[u]; var k = _nKind[u];
                for (int i = 0; i < to.Count; i++)
                {
                    int v = to[i];
                    float dx = _px[v] - _px[u], dy = _py[v] - _py[u], dz = _pz[v] - _pz[u];
                    // (a big drop costs a little extra: landing from high up takes a moment; and walking onto a spot at an edge
                    // costs a little, so routes keep a step in from edges where there's room instead of hugging every inside
                    // corner, 26 Oct)
                    _eTo[e] = v; _eW[e] = MathF.Sqrt(dx * dx + dy * dy + dz * dz) + EdgeExtra(k[i]) + (k[i] == EdgeDrop ? Math.Max(0f, -dy - 2f) * 0.3f : 0f)
                                         + (k[i] == EdgeWalk && walkDeg[v] < 7 ? 0.45f : 0f);
                    // (16 Nov, Hoopsie Daisy: the shortest way often went straight over a spinning disc; on it, the rule for
                    // getting off a spinner sent them out the nearest side, so they stepped on and straight back off, again and
                    // again. Nothing there needs the discs: going over one costs four times as much, so the way goes round.)
                    if (_hoopsMap && (_moverCols.Contains(_nFloor[u]) || _moverCols.Contains(_nFloor[v]))) _eW[e] *= 4f;
                    // (16 Nov: the conveyor belts on the big yellow ramps. First guess was that they push you down; wrong way
                    // round. The ramp trace showed a bot heading down one carried back up at 3-4 m/s (165 deg off where it was
                    // going) while bots heading up went 8-9 m/s. So going down a belt costs four times as much; up one is plain
                    // floor (no discount: the A* guess is straight-line distance and must never be more than a way's real cost).)
                    else if (_hoopsMap && dy < -0.05f && ((_nKin[u] && !_moverCols.Contains(_nFloor[u])) || (_nKin[v] && !_moverCols.Contains(_nFloor[v])))) _eW[e] *= 4f;
                    inDeg[v]++; e++;
                }
            }
            eStart[n] = e;
            // and backwards (who leads to each spot), for distance maps worked out from the target
            _rStart = new int[n + 1];
            for (int v = 0; v < n; v++) _rStart[v + 1] = _rStart[v] + inDeg[v];
            _rFrom = new int[m]; _rW = new float[m];
            var fill = new int[n];
            for (int u = 0; u < n; u++)
                for (int j = eStart[u]; j < eStart[u + 1]; j++) { int v = _eTo[j]; int at = _rStart[v] + fill[v]++; _rFrom[at] = u; _rW[at] = _eW[j]; }
            if (n > 0)
            {
                var ys = new float[n]; Array.Copy(_py, ys, n); Array.Sort(ys);
                _ttFloorY = ys[n * 3 / 10];
                // the map's middle and size: where 90% of its spots are within
                double sx = 0, sz = 0; for (int i = 0; i < n; i++) { sx += _px[i]; sz += _pz[i]; }
                _mapMid = new Vector3((float)(sx / n), 0f, (float)(sz / n));
                var ds = new float[n];
                for (int i = 0; i < n; i++) { float ddx = _px[i] - _mapMid.x, ddz = _pz[i] - _mapMid.z; ds[i] = MathF.Sqrt(ddx * ddx + ddz * ddz); }
                Array.Sort(ds);
                _mapR = Math.Max(10f, ds[n * 9 / 10]);
            }
            _eStart = eStart;   // last: NavReady checks it
        }

        // ---- distance maps: how far every spot is from one target, along the map ----
        // One search from the bean being chased gives every chaser its way there at once (they just walk downhill on it),
        // instead of 11 separate searches that each had to find the way up onto the disc by themselves.
        private sealed class TtField { public int Root = -1; public float[] D; public float At = -99f; }
        private static readonly TtField[] _fields = new TtField[6];
        private static int _fieldRuns;
        private static void ClearFields() { for (int i = 0; i < _fields.Length; i++) if (_fields[i] != null) { _fields[i].Root = -1; _fields[i].At = -99f; } }
        private static float Dist2(int a, int b) { float dx = _px[a] - _px[b], dy = _py[a] - _py[b], dz = _pz[a] - _pz[b]; return dx * dx + dy * dy + dz * dz; }
        private static TtField FieldFor(int root, float now)
        {
            if (root < 0) return null;
            TtField older = null; float olderD = float.MaxValue;
            foreach (var f in _fields)
            {
                if (f == null || f.Root < 0 || f.D == null || f.D.Length != _nP.Count) continue;
                float d2 = Dist2(f.Root, root), age = now - f.At;
                if (d2 <= 2f * 2f && age < 0.6f) return f;                       // fresh, and from about where they are
                if (d2 <= 5f * 5f && age < 2f && d2 < olderD) { older = f; olderD = d2; }
            }
            if (!SearchBudget()) return older;                                  // no time this step: a slightly older one will do
            TtField slot = null;
            for (int i = 0; i < _fields.Length; i++)
            {
                if (_fields[i] == null) { slot = _fields[i] = new TtField(); break; }
                if (slot == null || _fields[i].At < slot.At) slot = _fields[i];
            }
            int n = _nP.Count;
            if (slot.D == null || slot.D.Length != n) slot.D = new float[n];
            var D = slot.D;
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
            slot.Root = root; slot.At = now; _fieldRuns++;
            return slot;
        }
        // the way from a spot down the distance map to its target
        private static bool FieldPath(int me, TtField f, List<int> into)
        {
            into.Clear();
            if (me < 0 || !(f.D[me] < Unreachable * 0.5f)) return false;
            int cur = me; into.Add(cur);
            for (int step = 0; step < 1000 && cur != f.Root; step++)
            {
                int best = -1; float bestC = float.MaxValue;
                for (int j = _eStart[cur], je = _eStart[cur + 1]; j < je; j++)
                {
                    float c = _eW[j] + f.D[_eTo[j]];
                    if (c < bestC) { bestC = c; best = _eTo[j]; }
                }
                if (best < 0 || !(f.D[best] < f.D[cur])) break;
                cur = best; into.Add(cur);
            }
            return true;
        }

        // A*: the way from one spot to another, searching towards it (a route across open floor touches a few hundred spots,
        // not the whole arena). Gives up after maxExpand spots (no way there, or a huge detour).
        private static bool NavAStar(int from, int to, List<int> into, int maxExpand = 4000)
        {
            into.Clear();
            if (from < 0 || to < 0) return false;
            if (from == to) { into.Add(to); return true; }
            int n = _nP.Count;
            if (_dist == null || _dist.Length < n) { _dist = new float[n]; _came = new int[n]; _stamp = new int[n]; _stampN = 0; }
            _stampN++; _heap.Clear();
            float gx = _px[to], gy = _py[to], gz = _pz[to];
            _dist[from] = 0f; _came[from] = -1; _stamp[from] = _stampN;
            HeapPush(H(from, gx, gy, gz), from);
            int expanded = 0;
            _aStarRuns++;
            try {
            while (_heap.Count > 0)
            {
                var (f, u) = HeapPop();
                float g = _dist[u];
                if (f > g + H(u, gx, gy, gz) + 0.0001f) continue;               // a stale entry
                if (u == to) { FloodPath(to, into); return true; }
                if (++expanded > maxExpand) { _aStarFails++; return false; }
                for (int j = _eStart[u], je = _eStart[u + 1]; j < je; j++)
                {
                    int v = _eTo[j];
                    float ng = g + _eW[j];
                    if (_stamp[v] != _stampN || ng < _dist[v])
                    {
                        _stamp[v] = _stampN; _dist[v] = ng; _came[v] = u;
                        HeapPush(ng + H(v, gx, gy, gz), v);
                    }
                }
            }
            _aStarFails++;
            return false;
            } finally { _aStarExp += expanded; }
        }

        private static void TailSetup(Bot b)
        {
            var s = new TtState();
            // not everyone is equally sharp: how quickly they react, how well they lead a runner, how fast they choose
            s.React = 0.12f + (float)_rng.NextDouble() * 0.3f;
            s.Lead = 0.3f + (float)_rng.NextDouble() * 0.5f;
            s.Speed = 0.92f + (float)_rng.NextDouble() * 0.08f;
            s.Bias = ((float)_rng.NextDouble() * 2f - 1f) * 1.6f;          // which side it likes to come at you from
            s.WobblePhase = (float)_rng.NextDouble() * 10f;
            s.Aim = 0.55f + (float)_rng.NextDouble() * 0.4f;
            _tt[b.NetId] = s;
            if (!_ttArena)
            {
                _ttArena = true;
                var (mn, mx) = StartPositions.Bounds();
                _ttCenter = (mn + mx) * 0.5f;
                _ttRadius = Math.Max(10f, Math.Max(mx.x - mn.x, mx.z - mn.z) * 0.5f + 8f);
                MelonLogger.Msg($"[tail] {Show.CurrentRound}: bots play it (centre {_ttCenter}, map {(NavReady ? "ready" : "not ready yet")})");
            }
            MelonLogger.Msg($"[bots] bot {b.NetId}: {(TtJinx ? "jinx" : "tail")} brain, reaction {s.React:0.00} s");
        }

        // everyone still playing, once per frame for all bots
        private static void TailGather()
        {
            if (_ttFrame == Time.frameCount) return;
            _ttFrame = Time.frameCount;
            _ttBeans.Clear(); _ttChasers.Clear();
            foreach (var o in _bots.Values)
            {
                if (o.Agent == null || o.Fgcc == null || !Round.IsPlayingNetId(o.NetId)) continue;
                Vector3 v = Vector3.zero;
                try { var rb = o.Fgcc.RigidBody; if (rb != null) v = rb.velocity; } catch { }
                Vector3 pos = o.Agent.transform.position;
                _ttBeans.Add(new TtBean { Id = o.NetId, Pos = pos, Vel = v, Go = o.Fgcc.gameObject, Node = NavNodeAt(pos),
                                          Tail = Prey(o.NetId), Safe = Round.TailProtectedNetId(o.NetId), Bot = true, Team = Round.TeamOfPlaying(o.NetId) });
            }
            Players.RealBeans(_ttReal);
            foreach (var (id, pos, vel, go) in _ttReal)
            {
                if (!Round.IsPlayingNetId(id)) continue;
                _ttBeans.Add(new TtBean { Id = id, Pos = pos, Vel = vel, Go = go, Node = NavNodeAt(pos),
                                          Tail = Prey(id), Safe = Round.TailProtectedNetId(id), Team = Round.TeamOfPlaying(id) });
            }
            foreach (var s in _tt.Values) if (s.Target != 0) _ttChasers[s.Target] = (_ttChasers.TryGetValue(s.Target, out int c) ? c : 0) + 1;
            try { WatchPlayers(Time.fixedTime); } catch (Exception e) { MelonLogger.Warning("[tail] watching launches: " + e.Message); }
        }

        private static void TailThink(Bot b, MotorTaskCollection tasks, float now)
        {
            if (!_tt.TryGetValue(b.NetId, out var s)) { TailSetup(b); s = _tt[b.NetId]; }
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            var grab = tasks.GetTask<MotorTaskGrab>();
            Vector3 p = b.Agent.transform.position;
            bool playing = Round.Running && now >= Round.GoTime && Round.IsPlayingNetId(b.NetId);
            if (!playing)
            {
                if (mv != null) mv.isRequested = false;
                if (jump != null) jump.isRequested = false;
                if (dive != null) dive.isRequested = false;
                if (grab != null) grab.isRequested = false;
                return;
            }
            if (_ttStartAt < 0f) _ttStartAt = now;
            NewStep(); ProfLog(now);
            long t0 = Tick();
            TailGather();
            Prof(0, t0); t0 = Tick();
            if (NavReady) CheckJump(s, p, now);
            if (s.LastPT >= 0f && now - s.LastPT > 0.001f) s.VelW = Vector3.Lerp(s.VelW, (p - s.LastP) / (now - s.LastPT), 0.5f);
            s.LastP = p; s.LastPT = now;
            bool hasTail = Prey(b.NetId);                       // (Jinxed: not jinxed yet = run)
            if (hasTail != s.HadTail)
            {
                uint victim = s.GrabId != 0 ? s.GrabId : s.Target;
                s.HadTail = hasTail; s.Target = 0; s.RetargetAt = 0f; s.GrabbingSince = -1f; s.Path.Clear(); s.Goal = -1; s.NextFlee = 0f;
                if (hasTail && now - _ttStartAt > 1f) _ttSteals++;
                // just got one: straight off to the ramp up that's furthest from who we took it from
                if (hasTail && now - _ttStartAt > 1f && victim != 0) try { RampAfterSteal(b, s, p, now, victim); } catch (Exception e) { MelonLogger.Warning("[tail] ramp after steal: " + e.Message); }
            }

            Vector3 want; bool press = false; GameObject grabGo = null; Vector3 grabAt = Vector3.zero;
            if (!hasTail) { want = Chase(b, s, p, now, ref press, ref grabGo, ref grabAt); Prof(1, t0); }
            else { want = Keep(b, s, p, now); Prof(2, t0); }
            t0 = Tick();

            // stuck (pressing on and not getting anywhere): a second in another direction, with a hop, then a new route
            if (now >= s.LastMoveCheck)
            {
                int underS = NavNodeAt(p);
                float stuckDist = underS >= 0 && _nUp[underS] < 0.9f ? 0.25f : 0.6f;     // climbing a ramp is slow, not stuck
                if (s.LastMoveCheck > 0f && want.sqrMagnitude > 0.25f && (p - s.LastPos).sqrMagnitude < stuckDist * stuckDist && now >= s.StuckUntil && now >= s.LaunchUntil && now >= s.AirLockUntil)
                {
                    s.StuckUntil = now + 0.8f;
                    bool onSlopeS = underS >= 0 && _nUp[underS] < 0.9f;
                    float turn = onSlopeS ? 15f + (float)_rng.NextDouble() * 15f : 70f + (float)_rng.NextDouble() * 60f;
                    s.StuckDir = Quaternion.Euler(0f, (_rng.NextDouble() < 0.5 ? -1f : 1f) * turn, 0f) * want.normalized;
                    s.JumpUntil = now + 0.2f;
                    s.ReplanAt = 0f; s.NextFlee = 0f;
                }
                s.LastPos = p; s.LastMoveCheck = now + 1.2f;
            }
            if (now < s.StuckUntil) want = s.StuckDir;

            // turn like a player, not a robot: the heading swings round at a limited rate (fast, but not instant).
            // Jukes, getting unstuck and the last metre of a grab turn at once.
            if (want.sqrMagnitude > 0.0004f)
            {
                float mag = Mathf.Min(want.magnitude, 1f);
                Vector3 wdir = want.normalized;
                bool sharp = now < s.JukeUntil || now < s.StuckUntil || now < s.RawUntil || press || s.LastDir.sqrMagnitude < 0.01f;
                if (!sharp)
                {
                    float rate = 540f * Mathf.Deg2Rad * Math.Max(Time.fixedDeltaTime, 0.005f);
                    wdir = Vector3.RotateTowards(s.LastDir.normalized, wdir, rate, 0f);
                }
                s.LastDir = wdir;
                want = wdir * mag;
            }

            Prof(6, t0); t0 = Tick();
            // in the air after a jump on the route: straight at where it lands, no wall checks, no floor allowance, no
            // re-thinking (26 Oct: they jumped off the middle spinner and turned away mid-air). Down again: back to normal.
            if (now < s.AirLockUntil && now >= s.LaunchUntil)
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
            if (now >= s.RawUntil) want = Steer(s, p, want, now);   // (not while riding a spinner or flying at a ledge to grab it)
            if (now >= s.RawUntil) want = OnMover(p, want);
            if (now >= s.LaunchUntil && now >= s.AirLockUntil) want = WithSpin(p, want);
            Prof(5, t0); t0 = Tick();
            want.y = 0f;
            if (want.sqrMagnitude > 1f) want.Normalize();
            want *= now < s.RawUntil ? 1f : s.Speed;     // (riding a spinner up to launch speed: flat out)
            if (mv != null) { mv.DesiredMove = want; mv.isRequested = want.sqrMagnitude > 0.0004f; }
            // never jump on a slope (you slip back down it), except the take-off of a jump across a gap
            if (now < s.JumpUntil && now >= s.GapJumpUntil)
            {
                int under = NavNodeAt(p);
                if (under >= 0 && _nUp[under] < 0.9f) s.JumpUntil = 0f;
            }
            if (jump != null) jump.isRequested = now < s.JumpUntil;
            // the dive of a jump-dive: only once we're actually up in the air (not if the jump never happened)
            if (s.JumpDiveAt > 0f && now >= s.JumpDiveAt)
            {
                if (p.y > s.JumpDiveFromY + 0.4f && now < s.AirLockUntil) { s.DiveUntil = now + 0.15f; s.JumpDiveAt = -1f; }
                else if (now > s.JumpDiveAt + 0.3f) s.JumpDiveAt = -1f;
            }
            if (dive != null) dive.isRequested = now < s.DiveUntil;

            // the grab button, with what it's grabbing (a server-run bean doesn't pick its own grab target)
            if (grab != null)
            {
                if (press && grabGo != null)
                {
                    try
                    {
                        if (grab.playerGrabTarget == null) grab.playerGrabTarget = new GrabTarget();
                        grab.playerGrabTarget.TargetGameObject = grabGo;
                        grab.playerGrabTarget.GrabPoint = grabAt;
                    }
                    catch { }
                    if (s.GrabbingSince < 0f) { s.GrabbingSince = now; _ttGrabTries++; }
                }
                else
                {
                    if (grab.isRequested) { try { grab.playerGrabTarget?.Clear(); } catch { } }
                    s.GrabbingSince = -1f;
                }
                grab.isRequested = press && grabGo != null;
            }
            // a grab that took hold is a steal attempt, exactly like a real player's (Round checks tails, protection...)
            bool holding = b.Fgcc != null && BotGrabConfirmPatch.Holding(b.Fgcc.gameObject);
            Round.OnPlayerGrab(b.NetId, holding && press ? s.GrabId : 0);   // whoever we actually caught
            Prof(6, t0);

            if (now >= _ttLogAt)
            {
                _ttLogAt = now + 10f;
                int tails = 0, botTails = 0, high = 0;
                foreach (var t in _ttBeans) { if (t.Tail) { tails++; if (t.Bot) botTails++; } if (t.Pos.y > _ttCenter.y + 1.5f) high++; }
                MelonLogger.Msg($"[tail] {now - _ttStartAt:0} s: {tails} tail(s) held ({botTails} by bots, {tails - botTails} by players), {_ttBeans.Count - tails} chasing, " +
                                $"{high} bean(s) up off the floor; bots: {_ttGrabTries} grab(s), {_ttSteals} steal(s), {_ttRetargets} change(s) of target, " +
                                $"{_ttWrongGrabs} grabbed the wrong bean, {_ttEarlyGrabs} grabbed too early, {_ttGaveUp} gave up on someone, {_ttConfused} confused after a steal, {_ttNoPath} time(s) with no way there " +
                                $"({_npMe} not on the map, {_npGoal} target not on the map, {_npRoute} no route), {_jumpsStruck} jump(s) struck off, {_jumpDives} jump-dive(s), {_ttCheapRetargets} quick re-pick(s) after a target lost its tail");
                if (TtTeams)
                {
                    var per = new SortedDictionary<int, (int tails, int players)>();
                    foreach (var t in _ttBeans) { per.TryGetValue(t.Team, out var pv); per[t.Team] = (pv.tails + (t.Tail ? 1 : 0), pv.players + 1); }
                    var sbT = new System.Text.StringBuilder("[tail] teams (tails/players):");
                    foreach (var kv in per) sbT.Append($" team {kv.Key} {kv.Value.tails}/{kv.Value.players};");
                    MelonLogger.Msg(sbT.ToString());
                }
                // a player with a tail up on something, or somewhere the map has no spot for: say exactly what's there
                foreach (var t in _ttBeans)
                    if (ProbeOn && !t.Bot && (t.Node < 0 || t.Pos.y > _ttCenter.y + 1.5f)) ProbeSpot("player " + t.Id, t.Pos, t.Node);
            }
        }

        // ---- no tail: get one ----
        private static Vector3 Chase(Bot b, TtState s, Vector3 p, float now, ref bool press, ref GameObject grabGo, ref Vector3 grabAt)
        {
            int me = NavNodeAt(p);
            // confused after a steal in a crowd: drift apart, look around, then pick someone again
            if (now < s.ConfusedUntil) return Disperse(b, s, p, now);
            // (after a steal in a crowd; or now and then simply stuck in a pile of 4+, which breaks piles up)
            bool afterSteal = s.Target != 0 && FindBean(s.Target, out var tc) && tc.Safe && (tc.Pos - p).sqrMagnitude < 5f * 5f && Crowd(b.NetId, p, 3.5f) >= 3;
            bool inPile = !afterSteal && Crowd(b.NetId, p, 2.5f) >= 4 && _rng.NextDouble() < 0.006;
            if (now >= s.NextConfuse && (afterSteal || inPile))
            {
                s.ConfusedUntil = now + 1.6f + (float)_rng.NextDouble() * 1.4f + s.React;     // ~1.7-3.4 s
                s.NextConfuse = s.ConfusedUntil + 4f;
                s.RetargetAt = s.ConfusedUntil; s.Target = 0; s.Path.Clear();
                _ttConfused++;
                return Disperse(b, s, p, now);
            }
            // (our target's tail just went: always pick someone else at once, by plain distance if there's no time for a
            // proper look this step; it used to wait for one, and kept grabbing a bean with no tail meanwhile)
            bool lost = s.Target != 0 && !StillHasTail(s.Target);
            bool reconsider = (now >= s.RetargetAt || lost) && ChaserBudget();
            bool cheap = !reconsider && lost;
            long tsel = Tick();
            if (reconsider || cheap)
            {
                s.RetargetAt = cheap ? now + 0.3f : now + s.React + 0.3f + (float)_rng.NextDouble() * 0.4f;
                if (cheap) _ttCheapRetargets++;
                int myTeam = Round.TeamOfPlaying(b.NetId);
                int candidates = 0; foreach (var t in _ttBeans) if (t.Tail && t.Id != b.NetId && Foes(myTeam, t.Team)) candidates++;
                if (!cheap && me >= 0 && candidates > 1)
                {
                    // only as far as the nearest tail (plus room for a detour): searching the whole arena for every chaser
                    // several times a second took 14 ms of every physics step (25 Oct)
                    float near = 999f;
                    foreach (var t in _ttBeans) if (t.Tail && t.Id != b.NetId && Foes(myTeam, t.Team)) near = Math.Min(near, (t.Pos - p).magnitude);
                    NavFlood(me, Mathf.Clamp(near * 1.6f + 8f, 12f, 45f));
                }
                // still gaining on our current one? If not for ~5 s, try someone else for a while
                bool fedUp = false;
                if (s.Target != 0 && FindBean(s.Target, out var cur))
                {
                    float gap = !cheap && me >= 0 && cur.Node >= 0 && candidates > 1 && FloodDist(cur.Node) < float.MaxValue ? FloodDist(cur.Node) : (cur.Pos - p).magnitude;
                    if (gap < s.BestGap - 1.5f) { s.BestGap = gap; s.BestGapAt = now; }
                    else if (now - s.BestGapAt > 5f && gap > 3f) fedUp = true;
                }
                uint best = 0; float bestScore = float.MaxValue;
                foreach (var t in _ttBeans)
                {
                    if (!t.Tail || t.Id == b.NetId || !Foes(myTeam, t.Team)) continue;   // (not a teammate's tail)
                    float d = !cheap && me >= 0 && t.Node >= 0 && candidates > 1 ? FloodDist(t.Node) : float.MaxValue;
                    if (d == float.MaxValue) { Vector3 e = t.Pos - p; e.y *= 3f; d = e.magnitude * 1.5f + 10f; }   // no known way: looks far
                    float score = d;
                    int others = _ttChasers.TryGetValue(t.Id, out int c) ? c - (s.Target == t.Id ? 1 : 0) : 0;
                    score += others == 0 ? 0f : others == 1 ? 2f : 8f + others * 4f;   // two can work one tail together; more is a crowd
                    if (t.Safe) score += 6f;                           // its tail can't be taken for a moment
                    // coming our way = easy; running off = harder
                    Vector3 to = t.Pos - p; to.y = 0f;
                    if (to.sqrMagnitude > 0.01f) score += Vector3.Dot(new Vector3(t.Vel.x, 0f, t.Vel.z), to.normalized) * 0.6f;
                    if (t.Id == s.Target) score -= fedUp ? -12f : 1.5f; // a little loyalty, unless we're getting nowhere
                    if (score < bestScore) { bestScore = score; best = t.Id; }
                }
                if (best != s.Target)
                {
                    if (s.Target != 0) { _ttRetargets++; if (fedUp) _ttGaveUp++; }
                    s.Target = best; s.TargetSince = now; s.BestGap = float.MaxValue; s.BestGapAt = now; s.ReplanAt = 0f;
                }
                Prof(7, tsel);
            }
            if (s.Target == 0 || !FindBean(s.Target, out var tb)) return Roam(s, p, me, now);
            if (!tb.Tail) { s.Target = 0; s.RetargetAt = 0f; s.GrabUntil = -1f; s.GrabGo = null; return Roam(s, p, me, now); }

            Vector3 to2 = tb.Pos - p; float flat = new Vector3(to2.x, 0f, to2.z).magnitude;
            // Grabbing, like a player pressing a button: one attempt lasts ~0.4 s, then a short pause before the next.
            // Players fumble: in a scrum you grab whoever's in front of you, not always the one with the tail, and now and
            // then you press too early and grab air. The less sharp the bot, the more often (s.Aim).
            Vector3 f = new Vector3(to2.x, 0f, to2.z);
            if (now < s.GrabUntil && s.GrabGo != null)
            {
                FindBean(s.GrabId, out var gb);
                press = true; grabGo = s.GrabGo; grabAt = (gb.Go != null ? gb.Pos : tb.Pos) + Vector3.up * 0.9f;
                Vector3 g = (gb.Go != null ? gb.Pos : tb.Pos) - p; g.y = 0f;
                return g.sqrMagnitude > 0.01f ? g.normalized * (g.magnitude > 0.9f ? 1f : 0.5f) : Vector3.zero;
            }
            if (s.GrabUntil > 0f) { s.GrabUntil = -1f; s.NextGrabAt = now + 0.45f + (float)_rng.NextDouble() * 0.4f; s.GrabGo = null; s.GrabId = 0; }
            bool inReach = flat < TailGrabReach + 0.15f && Mathf.Abs(to2.y) < 1.6f;
            bool tooEarly = !inReach && flat < TailGrabReach + 1.1f && Mathf.Abs(to2.y) < 1.6f && _rng.NextDouble() < (1f - s.Aim) * 0.04f;
            if ((inReach || tooEarly) && !tb.Safe && now >= s.NextGrabAt)
            {
                // who's actually in front of us, within arm's length
                uint pick = tb.Id; GameObject pickGo = tb.Go; bool wrong = false;
                if (_rng.NextDouble() > s.Aim * 0.85f)
                {
                    // anyone within arm's length roughly in front of us could end up in our hands (not just the nearest)
                    var near = _ttNear; near.Clear();
                    foreach (var o in _ttBeans)
                    {
                        if (o.Id == b.NetId || o.Id == tb.Id) continue;
                        if (o.Tail && !Foes(Round.TeamOfPlaying(b.NetId), o.Team)) continue;   // (a teammate's tail: the server lets you take it, our bots don't)
                        Vector3 od = o.Pos - p; od.y = 0f;
                        float m = od.magnitude;
                        if (m > TailGrabReach + 0.4f || Mathf.Abs(o.Pos.y - p.y) > 1.6f) continue;
                        if (f.sqrMagnitude > 0.01f && m > 0.01f && Vector3.Dot(od / m, f.normalized) < 0.1f) continue;   // behind us
                        near.Add(o);
                    }
                    if (near.Count > 0) { var o = near[_rng.Next(near.Count)]; pick = o.Id; pickGo = o.Go; wrong = true; }
                }
                s.GrabId = pick; s.GrabGo = pickGo; s.GrabWrong = wrong; s.GrabEarly = tooEarly;
                s.GrabUntil = now + 0.3f;                                   // each grab is held 0.3 s
                if (wrong) _ttWrongGrabs++; if (tooEarly) _ttEarlyGrabs++;
                press = true; grabGo = pickGo; grabAt = tb.Pos + Vector3.up * 0.9f;
                return f.sqrMagnitude > 0.01f ? f.normalized : Vector3.zero;
            }
            if (inReach)
                return f.sqrMagnitude > 0.01f ? f.normalized * (flat > 0.9f ? 1f : 0.5f) : Vector3.zero;   // (protected, or between grabs: stay on them)
            Vector3 tv = new Vector3(tb.Vel.x, 0f, tb.Vel.z);
            // Where can I meet them? Their position after t seconds at their current pace, vs how far I run in t
            // (beans run ~9 m/s). Aiming there instead of at where they are is what lets you catch up with someone.
            const float run = 9f;
            float tMeet = Mathf.Clamp(flat / run, 0f, 1.6f);
            for (int i = 0; i < 3; i++) { Vector3 fut = tb.Pos + tv * tMeet - p; fut.y = 0f; tMeet = Mathf.Clamp(fut.magnitude / run, 0f, 1.6f); }
            Vector3 meet = tb.Pos + tv * (tMeet * s.Lead * 1.6f);       // the sharper ones read the runner better
            if (flat > 4f)
            {
                // everyone coming from their own side, not in single file behind each other
                Vector3 toT = new Vector3(to2.x, 0f, to2.z) / Math.Max(flat, 0.01f);
                meet += Vector3.Cross(Vector3.up, toT) * s.Bias * Mathf.Clamp01((flat - 4f) / 6f);
            }
            // Two on one: whoever's further back of the pair doesn't follow them, it cuts in ahead of them (into the way
            // they're running, from the other side to the first chaser), so they run into it or have to turn into the first.
            s.Cutter = false;
            // With several on one tail (Royal Fumble: everyone on the only one) they fan out by how close they are: the
            // nearest chases, the 2nd to 5th cut in further and further ahead on alternating sides, the rest go for
            // where they'd meet it.
            int rank = ChaserRank(tb, b.NetId, p, out Vector3 firstPos);
            // only the three closest go in; the rest hang back on a ring ~6.5 m round them, each on its own side, and
            // move in when the runner breaks out (no more piles of ten on one bean)
            if (rank >= 3 && flat < 8f)
            {
                Vector3 from = p - tb.Pos; from.y = 0f;
                if (from.sqrMagnitude < 0.01f) from = Vector3.forward;
                Vector3 ring = tb.Pos + Quaternion.Euler(0f, s.Bias * 35f, 0f) * from.normalized * 6.5f;
                Vector3 go = ring - p; go.y = 0f;
                return Separate(b.NetId, s.Target, p, go.sqrMagnitude > 0.25f ? go.normalized * Mathf.Clamp01(go.magnitude / 2f) : Vector3.zero);
            }
            if (tv.magnitude > 2f && flat > 3f && flat < 26f && rank >= 1 && rank <= 4)
            {
                s.Cutter = true;
                if (now >= s.NextCut)
                {
                    s.NextCut = now + 0.35f + s.React;
                    Vector3 fwd = tv.normalized, side = Vector3.Cross(Vector3.up, fwd);
                    float fromSide = Vector3.Dot(firstPos - tb.Pos, side);
                    float away = -Mathf.Sign(fromSide == 0f ? 1f : fromSide) * (rank % 2 == 1 ? 1f : -1f);   // 2nd opposite the 1st, 3rd same side...
                    float ahead = Mathf.Clamp(flat * 0.6f, 3f, 7f) + (rank - 1) * 2f;
                    s.CutAim = tb.Pos + fwd * ahead + side * away * (2f + (rank - 1) * 1.5f);
                }
                meet = s.CutAim;
            }
            Vector3 aim = meet - p; aim.y = 0f;
            // close and nothing between us: straight there
            if (flat < 7f && Mathf.Abs(to2.y) < 1f && !Physics.Linecast(p + Vector3.up * 0.9f, meet + Vector3.up * 0.9f, _navMask, QueryTriggerInteraction.Ignore))
            {
                float closing = -Vector3.Dot(tv, new Vector3(to2.x, 0f, to2.z).normalized);
                if (flat > 1.8f && flat < 3.2f && closing < 1f && !tb.Safe && now >= s.NextJuke && _rng.NextDouble() < 0.012)
                { s.DiveUntil = now + 0.15f; s.NextJuke = now + 3f; }
                return Separate(b.NetId, s.Target, p, aim.sqrMagnitude > 0.01f ? aim.normalized : Vector3.zero);
            }
            // otherwise the way there on the map: round walls, up ramps, getting ahead of them onto the middle
            int meetNode = NavNodeAt(meet + Vector3.up * 0.5f);
            if (meetNode < 0) meetNode = tb.Node;
            return Separate(b.NetId, s.Target, p, FollowTo(s, p, me, meetNode, meet, now, tb.Node));
        }

        // ---- holding a tail: keep it ----
        private static Vector3 Keep(Bot b, TtState s, Vector3 p, float now)
        {
            int me = NavNodeAt(p);
            int myTeamK = Round.TeamOfPlaying(b.NetId);
            _scoreTeam = myTeamK;
            float nearest = float.MaxValue; TtBean close = default; bool any = false;
            Vector3 away = Vector3.zero;
            foreach (var t in _ttBeans)
            {
                if (t.Tail || t.Id == b.NetId || !Foes(myTeamK, t.Team)) continue;   // only the other teams' tail-less want ours
                Vector3 d = p - t.Pos; d.y = 0f;
                float dist = d.magnitude;
                if (dist > 14f || dist < 0.01f) continue;
                float approach = Vector3.Dot(new Vector3(t.Vel.x, 0f, t.Vel.z), d / dist);
                float w = (14f - dist) * (14f - dist) / 196f * (1f + Mathf.Clamp(approach, 0f, 8f) / 4f);
                away += d / dist * w;
                if (dist < nearest) { nearest = dist; close = t; any = true; }
            }
            // someone's right on us: juke to one side for a moment (sometimes a jump or a dive on top)
            if (any && nearest < 2.6f && now >= s.NextJuke)
            {
                s.NextJuke = now + 0.9f + (float)_rng.NextDouble() * 0.8f;
                s.JukeUntil = now + 0.35f + (float)_rng.NextDouble() * 0.2f;
                s.JukeSide = _rng.NextDouble() < 0.5 ? -1f : 1f;
                double r = _rng.NextDouble();
                if (r < 0.25) s.JumpUntil = now + 0.2f;
                else if (r < 0.37) s.DiveUntil = now + 0.15f;
                s.NextFlee = 0f;
            }
            if (any && now < s.JukeUntil)
            {
                Vector3 from = p - close.Pos; from.y = 0f;
                if (from.sqrMagnitude > 0.01f) return (Vector3.Cross(Vector3.up, from.normalized) * s.JukeSide + from.normalized * 0.4f).normalized;
            }
            // pick somewhere to be: away from who's coming (by the way they'd have to run), not in a corner. Re-picked
            // every ~0.6 s, sooner when someone gets close.
            bool arriving = s.Goal >= 0 && (_nP[s.Goal] - p).sqrMagnitude < 2.5f * 2.5f;
            bool toRamp = now < s.RampUntil && s.Goal >= 0 && !arriving;            // (just stole it: off to the ramp, no second thoughts)
            if (!toRamp && NavReady && me >= 0 && (now >= s.NextFlee || s.Goal < 0 || arriving || (any && nearest < 5f && now >= s.NextFlee - 0.3f)) && HolderBudget())
            {
                s.NextFlee = now + 0.7f + (float)_rng.NextDouble() * 0.4f;
                float curScore = float.MinValue;
                BuildDanger(now, myTeamK);
                // far enough to include the disc (a ramp and a jump away)
                // (26 Oct: 38 m of route often didn't reach the disc from the floor: a ramp and a jump away)
                // (with lots of holders (30 of 60 on Tail Tag) a smaller look each: they pick more often between them)
                int holders = 0; foreach (var t in _ttBeans) if (t.Tail && t.Bot) holders++;
                bool crowd = holders > 14;
                NavFlood(me, crowd ? 40f : 55f, crowd ? 3500 : 6000);   // (stacked floors make the map denser: 4500 spots stayed in the middle; 9000 was 3-4 ms a step with 12 holders, 26 Oct)
                int bestN = -1; float bestScore = float.MinValue;
                int step = Math.Max(1, _settled.Count / (crowd ? 60 : 100));       // look at up to ~100 spots
                int stepHigh = Math.Max(1, _settled.Count / (crowd ? 120 : 200));  // and more closely at the ones up off the floor
                for (int i = 0; i < _settled.Count; i++)
                {
                    int n = _settled[i];
                    bool high = _nP[n].y > _ttFloorY + 1.5f;
                    if (i % (high ? stepHigh : step) != 0) continue;
                    float score = SpotScore(n, p, b.NetId, FloodDist(n), out _) + (float)_rng.NextDouble() * (any ? 0.5f : 3f);
                    if (score > bestScore) { bestScore = score; bestN = n; }
                }
                // the current goal, scored the same way (without the dice): only swap for something clearly better,
                // not every time the dice land differently (that's what made them hesitate and turn)
                if (s.Goal >= 0 && !arriving && FloodDist(s.Goal) < float.MaxValue)
                    curScore = SpotScore(s.Goal, p, b.NetId, FloodDist(s.Goal), out _);
                float margin = any && nearest < 5f ? 1.5f : 4f;
                if (bestN >= 0 && bestN != s.Goal && (s.Goal < 0 || arriving || bestScore > curScore + margin))
                { s.Goal = bestN; FloodPath(bestN, s.Path); s.PathAt = 0; s.ReplanAt = now + 1f; }
            }
            if (NavReady && s.Goal >= 0)
            {
                Vector3 dir = FollowTo(s, p, me, s.Goal, _nP[s.Goal], now);
                if (dir.sqrMagnitude < 0.0001f) dir = s.LastDir;          // between goals: keep going, don't stop dead
                if (dir.sqrMagnitude > 0.0001f) return any ? dir : dir * 0.75f;
                s.Goal = -1;
            }
            // no map (yet): straight away from them
            if (!any) return Roam(s, p, me, now) * 0.6f;
            return away.sqrMagnitude > 0.0001f ? away.normalized : Vector3.zero;
        }

        // How good a spot is to run to with a tail (straight, not somewhere it can be cut off, and as far as possible).
        // For the spot and two points on the straight way there, how much sooner we'd be there
        // than the quickest chaser (everyone runs about as fast, so it's a race in metres). A spot where anyone could get in
        // front of us on the way is out; among the rest, far and straight wins.
        private static float SpotScore(int n, Vector3 p, uint me, float myDist, out float margin)
        {
            Vector3 q = _nP[n];
            Vector3 dq = q - p;
            float straight = new Vector3(dq.x, 0f, dq.z).magnitude + Math.Abs(dq.y);
            margin = 40f;
            bool byRoute = myDist < float.MaxValue && _danger != null && _danger.Length == _nP.Count;
            if (myDist == float.MaxValue) myDist = straight * 1.5f + 5f;
            // Along our real route there (not a straight line: 26 Oct, a holder's "straight" spot was behind the chasers and
            // its route ran right through them), how much sooner we're at each point than the quickest chaser, going by the
            // routes THEY'D have to take (up onto the disc is a long way round for someone standing under it).
            if (byRoute)
                for (int c = n, guard = 0; c >= 0 && _stamp[c] == _stampN && guard < 500; c = _came[c], guard++)
                {
                    float mine = _dist[c];
                    if (mine < 1f) break;                                        // (where we're standing)
                    margin = Math.Min(margin, _danger[c] - mine);
                }
            else
            for (int k = 1; k <= 3; k++)
            {
                Vector3 x = p + dq * (k / 3f);
                float mine = myDist * (k / 3f);
                foreach (var t in _ttBeans)
                {
                    if (t.Tail || t.Id == me || !Foes(_scoreTeam, t.Team)) continue;
                    Vector3 tp = t.Pos + new Vector3(t.Vel.x, 0f, t.Vel.z) * 0.3f;
                    Vector3 d = x - tp;
                    float theirs = new Vector3(d.x, 0f, d.z).magnitude + Math.Abs(d.y) * 1.5f;   // a level up is further
                    margin = Math.Min(margin, theirs - mine);
                }
            }
            float ratio = straight > 0.5f ? myDist / straight : 1f;            // 1 = a straight run, more = a detour
            // (cornered: near the outer edge of the whole map, not "far from where everyone started": Team Tail Tag's start
            // spots are in the low middle, and its whole top path counted as a corner, so holders kept dropping back in)
            Vector3 mid = q - _mapMid; mid.y = 0f;
            float corner = Mathf.Max(0f, mid.magnitude - _mapR * 0.85f);
            float score = Mathf.Clamp(margin, -10f, 12f) * 2f + Math.Min(myDist, 25f) * 0.35f - (ratio - 1f) * (byRoute ? 3f : 8f)
                          + _nTo[n].Count / 8f * 1.5f - corner * 0.6f;
            // up off the floor and the middle are where it's fun (26 Oct: bot holders stayed on the ground; send them up
            // ramps, onto the blocks and the disc more, for more chasing). Safe still comes first: the margin weighs more.
            score += Mathf.Clamp(q.y - _ttFloorY, 0f, 6f) * 1.0f;
            Vector3 fromMid = q - (_pivotSet ? _pivot : _ttCenter); fromMid.y = 0f;
            if (Show.CurrentRound == "knockout_royal_fumble")
            {
                score += Mathf.Clamp01(1f - fromMid.magnitude / 18f) * 7f;
                if (_nKin[n] && fromMid.magnitude < 12f) score += 3f;          // on the middle spinner itself
            }
            if (margin < 1.5f) score -= 15f;                                    // someone can cut us off on the way
            if (_nSlide[n]) score -= 20f;                                       // not a spot on a slide
            if (straight < 4f) score -= 6f;                                     // (somewhere to keep running to, not to stop at)
            return score;
        }

        // how far every spot is from the nearest chaser, along the map (one search from all of them at once). Team Tail Tag:
        // one per team (the chasers that matter are the other teams' ones without a tail), each kept for 0.4 s.
        private static float[] _danger; private static float _dangerAt = -99f; private static int _scoreTeam = -1;
        private static readonly Dictionary<int, (float[] d, float at)> _dangerByTeam = new Dictionary<int, (float[], float)>();
        private static void BuildDanger(float now, int team)
        {
            int n = _nP.Count;
            int key = TtTeams ? team : -1;
            if (_dangerByTeam.TryGetValue(key, out var cached) && cached.d != null && cached.d.Length == n && now - cached.at <= 0.4f)
            { _danger = cached.d; _dangerAt = cached.at; return; }
            var D = cached.d != null && cached.d.Length == n ? cached.d : new float[n];
            _danger = D;
            Array.Fill(D, float.PositiveInfinity);
            _heap.Clear();
            foreach (var t in _ttBeans)
            {
                if (t.Tail || t.Node < 0 || !Foes(key, t.Team)) continue;
                if (D[t.Node] > 0f) { D[t.Node] = 0f; HeapPush(0f, t.Node); }
            }
            while (_heap.Count > 0)
            {
                var (d, u) = HeapPop();
                if (d > D[u]) continue;
                for (int j = _eStart[u], je = _eStart[u + 1]; j < je; j++)
                {
                    int v = _eTo[j]; float nd = d + _eW[j];
                    if (nd < D[v]) { D[v] = nd; HeapPush(nd, v); }
                }
            }
            _dangerAt = now; _fieldRuns++;
            _dangerByTeam[key] = (D, now);
        }

        // ---- ramps up to a higher level (Team Tail Tag's ramps to the top floor) ----
        // Walkable slopes (not slides) joined into ramps; one that rises 2.5 m+ is a way up. Found once the map's final.
        private static readonly List<(int bottom, int top)> _ramps = new List<(int, int)>();
        private static void FindRamps()
        {
            _ramps.Clear();
            int n = _nP.Count;
            var comp = new int[n]; Array.Fill(comp, -1);
            var q = new Queue<int>();
            bool IsRamp(int i) => _nUp[i] < 0.975f && _nUp[i] > 0.6f && !_nSlide[i] && !_moverCols.Contains(_nFloor[i]);
            int nc = 0;
            for (int i = 0; i < n; i++)
            {
                if (comp[i] >= 0 || !IsRamp(i)) continue;
                int lo = i, hi = i, size = 0;
                comp[i] = nc; q.Enqueue(i);
                while (q.Count > 0)
                {
                    int u = q.Dequeue(); size++;
                    if (_nP[u].y < _nP[lo].y) lo = u;
                    if (_nP[u].y > _nP[hi].y) hi = u;
                    for (int j = 0; j < _nTo[u].Count; j++)
                    {
                        int v = _nTo[u][j];
                        if (_nKind[u][j] != EdgeWalk || comp[v] >= 0 || !IsRamp(v)) continue;
                        comp[v] = nc; q.Enqueue(v);
                    }
                }
                nc++;
                if (size >= 8 && _nP[hi].y - _nP[lo].y >= 2.5f) _ramps.Add((lo, hi));
            }
            var sb = new System.Text.StringBuilder();
            foreach (var (lo, hi) in _ramps) sb.Append($" ({_nP[lo].x:0}, {_nP[lo].y:0.0}, {_nP[lo].z:0})->{_nP[hi].y:0.0};");
            MelonLogger.Msg($"[tail] ramps up: {_ramps.Count}{(_ramps.Count > 0 ? ":" + sb : "")}");
        }

        // Just stole a tail: up the ramp we can get to safely. Scored like any spot a holder picks (along the way there, could
        // someone from another team get there first?), plus a bonus for being a ramp up, more the higher it goes. (The first
        // try took "furthest from the one we took it from" literally: they're right next to us, so that meant the ramp
        // furthest from us, 80-94 m away through the crowd, and the tail was gone before we got anywhere. 26 Oct)
        private static void RampAfterSteal(Bot b, TtState s, Vector3 p, float now, uint victim)
        {
            if (!NavReady || _ramps.Count == 0) return;
            int me = NavNodeAt(p);
            if (me < 0) return;
            int team = Round.TeamOfPlaying(b.NetId);
            _scoreTeam = team;
            BuildDanger(now, team);
            NavFlood(me, 70f, 14000);
            int best = -1; float bestScore = float.MinValue, bestMargin = 0f;
            foreach (var (lo, hi) in _ramps)
            {
                if (FloodDist(hi) == float.MaxValue) continue;
                float score = SpotScore(hi, p, b.NetId, FloodDist(hi), out float margin) + 6f + (_nP[hi].y - _nP[lo].y) * 1.2f;
                if (score > bestScore) { bestScore = score; best = hi; bestMargin = margin; }
            }
            if (best < 0) return;
            s.Goal = best; FloodPath(best, s.Path); s.PathAt = 0; s.PathGoal = best;
            s.ReplanAt = now + 1.5f; s.NextFlee = now + 3f; s.RampUntil = now + 4f;
            if (_rampLogs < 6) { _rampLogs++; MelonLogger.Msg($"[tail] bot {b.NetId} stole a tail: off to the ramp up to ({_nP[best].x:0.0}, {_nP[best].y:0.0}, {_nP[best].z:0.0}), {FloodDist(best):0} m for it, {bestMargin:0.0} m ahead of anyone who could cut it off"); }
        }
        private static int _rampLogs;

        // nobody to chase / nobody chasing: jog to random spots around the arena (any level the map can reach)
        private static Vector3 Roam(TtState s, Vector3 p, int me, float now)
        {
            if (NavReady && me >= 0)
            {
                if ((s.Goal < 0 || now >= s.NextFlee || (_nP[s.Goal] - p).sqrMagnitude < 4f) && SearchBudget())
                {
                    s.NextFlee = now + 3f + (float)_rng.NextDouble() * 3f;
                    NavFlood(me, 20f);
                    if (_settled.Count > 0) { s.Goal = _settled[_rng.Next(_settled.Count)]; FloodPath(s.Goal, s.Path); s.PathAt = 0; s.ReplanAt = now + 2f; }
                }
                if (s.Goal >= 0) return FollowTo(s, p, me, s.Goal, _nP[s.Goal], now);
            }
            Vector3 d = _ttCenter - p; d.y = 0f;
            return d.sqrMagnitude > 9f ? d.normalized : Vector3.zero;
        }

        // ---- following a route on the map ----
        private static Vector3 FollowTo(TtState s, Vector3 p, int me, int goal, Vector3 goalPos, float now, int beanNode = -1)
        {
            Vector3 direct = goalPos - p; direct.y = 0f;
            if (!NavReady || me < 0 || goal < 0) { if (me < 0) { _ttNoPath++; _npMe++; } else if (goal < 0) { _ttNoPath++; _npGoal++; } return direct.sqrMagnitude > 0.01f ? direct.normalized : Vector3.zero; }
            // a new route when the goal moved to another spot, we've left the route, or now and then anyway
            bool off = s.Path.Count == 0 || s.PathAt >= s.Path.Count || (_nP[s.Path[Math.Min(s.PathAt, s.Path.Count - 1)]] - p).sqrMagnitude > 4f * 4f;
            // the goal moved: only worth a new route once it's moved away from where the old one ends
            // (the goal the route was planned for: a route down a distance map ends at the bean, not at the meeting point)
            bool moved = s.Path.Count > 0 && s.PathGoal != goal && (s.PathGoal < 0 || Dist2(s.PathGoal, goal) > 1.5f * 1.5f);
            // (no way there a moment ago: keep the stand-in route for a bit instead of searching every step: retrying an
            // impossible route on every physics step for 11 bots took 36-40 ms a step, Royal Fumble 26 Oct)
            bool failing = now < s.FailUntil && (s.FailGoal == goal || (_nP[s.FailGoal] - _nP[goal]).sqrMagnitude < 3f * 3f);
            TtField fld = null;
            // (just landed on the block's side after a launch: keep to the climb up until we're there)
            if (now < s.ClimbUntil && (s.Path.Count == 0 || s.PathAt >= s.Path.Count || p.y >= _nP[s.Path[s.Path.Count - 1]].y - 0.4f || p.y < _nP[s.Path[0]].y - 1f)) s.ClimbUntil = 0f;
            bool climbing = now < s.ClimbUntil;
            if (!climbing && !failing && (off || moved || now >= s.ReplanAt) && ((fld = FieldFor(beanNode, now)) != null || SearchBudget()))
            {
                long ts = Tick();
                try {
                s.ReplanAt = now + 1.0f + (float)_rng.NextDouble() * 0.5f;
                bool ok;
                if (fld != null)
                {
                    // chasing a bean: straight to where we mean to meet them if that's a short, sensible way (cutting them
                    // off on open floor); otherwise the way to them down the distance map (up onto the disc, round to a bridge)
                    ok = fld.D[me] < Unreachable * 0.5f;
                    if (ok && !(goal != fld.Root && NavAStar(me, goal, s.Path, 600) && _dist[goal] <= fld.D[me] + 10f))
                        FieldPath(me, fld, s.Path);
                }
                else ok = NavAStar(me, goal, s.Path);
                s.PathGoal = goal;
                if (ok) s.PathAt = 0;
                else
                {
                    // can't get there (on top of something with no way up, or across a gap): go to the closest spot we CAN
                    // reach and wait there, like a player camping under a ledge
                    _ttNoPath++; _npRoute++;
                    s.FailUntil = now + 1.0f + (float)_rng.NextDouble() * 0.6f; s.FailGoal = goal;
                    NavFlood(me, 30f, 1500);
                    // close to them, but also close to us (no running across the arena to wait somewhere), and on flat
                    // ground: not the top of a slope (25 Oct: everyone ran for the purple slopes whenever you were on the disc)
                    int bestN = me; float bestD = float.MaxValue;
                    foreach (int n in _settled)
                    {
                        Vector3 dg = _nP[n] - goalPos;
                        float toThem = Mathf.Sqrt(dg.x * dg.x + dg.z * dg.z) + Math.Abs(dg.y) * 0.5f;
                        float dd = toThem + FloodDist(n) * 0.35f + (_nUp[n] < 0.9f ? 6f : 0f);
                        if (dd < bestD) { bestD = dd; bestN = n; }
                    }
                    FloodPath(bestN, s.Path); s.PathAt = 0;
                }
                } finally { Prof(3, ts); }
            }
            if (s.Path.Count == 0) return failing ? Vector3.zero : (direct.sqrMagnitude > 0.01f ? direct.normalized : Vector3.zero);
            Vector3 launchDir = Vector3.zero;
            bool launching = false;
            try { launching = LaunchMove(s, p, now, out launchDir); } catch (Exception e) { MelonLogger.Warning("[tail] launch: " + e.Message); }
            if (launching) return launchDir;
            // On a spinner and the way on is off it: head out from its middle (the spin doesn't fight that) and towards the
            // way off, without trying to cancel the spin (26 Oct: a couple of bots walked against the spin forever, trying to
            // reach spots on it that the spin keeps carrying away).
            try
            {
                int uS = NavNodeAt(p);
                if (uS >= 0 && _nKin[uS] && Math.Abs(p.y - _nP[uS].y) < 0.4f && _floorCols.TryGetValue(_nFloor[uS], out var sc) && sc != null && _moverCols.Contains(_nFloor[uS]))
                {
                    Vector3 vs = FloorVelAt(_nFloor[uS], sc, p); vs.y = 0f;
                    if (vs.magnitude > 2f)
                    {
                        int exit = -1;
                        for (int k = Math.Max(0, s.PathAt); k < s.Path.Count; k++) if (!_nKin[s.Path[k]]) { exit = s.Path[k]; break; }
                        if (exit >= 0)
                        {
                            Vector3 outw = p - sc.transform.position; outw.y = 0f;
                            Vector3 d2 = (outw.sqrMagnitude > 0.01f ? outw.normalized * 0.7f : Vector3.zero) + vs.normalized * 0.5f;
                            if (d2.sqrMagnitude > 0.0004f) { s.RawUntil = now + 0.05f; return d2.normalized; }
                        }
                    }
                }
            }
            catch { }
            if (failing && s.PathAt >= s.Path.Count - 1 && (_nP[s.Path[s.Path.Count - 1]] - p).sqrMagnitude < 1f) return Vector3.zero;   // there: wait
            // move along: the next spot we're not on yet (we "reach" one within ~0.7 m)
            while (s.PathAt < s.Path.Count - 1)
            {
                Vector3 w = _nP[s.Path[s.PathAt]] - p; w.y = 0f;
                if (w.sqrMagnitude > 0.7f * 0.7f) break;
                s.PathAt++;
            }
            int at = s.PathAt;
            // look ahead along the route as far as the way is straight and level enough (smooth running, no zigzag)
            int aim = at;
            for (int k = at + 1; k < Math.Min(s.Path.Count, at + 6); k++)
            {
                Vector3 q = _nP[s.Path[k]];
                if (Math.Abs(q.y - p.y) > 0.8f) break;
                // onto or up a ramp: follow the route spot by spot. Cutting across a ramp's bottom corner put bots on its
                // steep side wedge, where they slid back down and piled up (26 Oct screenshot)
                int prevK = s.Path[k - 1];
                if (_nUp[s.Path[k]] < 0.92f || _nUp[prevK] < 0.92f || Math.Abs(q.y - _nP[prevK].y) > 0.25f) break;
                if (Physics.Linecast(p + Vector3.up * 0.7f, q + Vector3.up * 0.7f, _navMask, QueryTriggerInteraction.Ignore)) break;
                // and floor under the whole straight line (26 Oct: a holder cut the inside corner at the top of the L-shaped
                // ramp: nothing in the way, but nothing underneath either)
                if (!FloorAlong(p, q)) break;
                aim = k;
            }
            // the next step is a hop up: jump as we get to the lip
            if (at > 0 && at < s.Path.Count)
            {
                int from = s.Path[at - 1], next = s.Path[at];
                int idx = _nTo[from].IndexOf(next);
                if (idx >= 0 && _nKind[from][idx] == EdgeHop)
                {
                    Vector3 w = _nP[next] - p; w.y = 0f;
                    if (w.magnitude < 1.5f && now >= s.NextHop) { s.JumpUntil = now + 0.2f; s.GapJumpUntil = s.JumpUntil; s.NextHop = now + 0.7f; WatchJump(s, from, next, now); s.AirAim = _nP[next]; s.AirLockUntil = now + 1.2f; }
                }
                else if (idx >= 0 && _nKind[from][idx] == EdgeJump)
                {
                    // a jump across a gap: run at it and take off right at the edge (the take-off spot), held for full height
                    Vector3 jd = _nP[next] - _nP[from]; jd.y = 0f; jd = jd.sqrMagnitude > 0.01f ? jd.normalized : Vector3.forward;
                    Vector3 rel = p - _nP[from]; rel.y = 0f;
                    float along = Vector3.Dot(rel, jd), aside = (rel - jd * along).magnitude;
                    // at the take-off spot and lined up: keep running to the very edge of what we're on, THEN go (30 Oct:
                    // on Jinxed's ramps they jumped from the take-off spot, a couple of metres short of the ramp's end,
                    // and fell short of the disc). The edge = no floor a step ahead at about our height.
                    float spanAll = Vector3.Distance(new Vector3(_nP[from].x, 0f, _nP[from].z), new Vector3(_nP[next].x, 0f, _nP[next].z));
                    bool lined = along > -0.45f && aside < 0.9f;
                    bool atEdge = lined && (along > 3.5f || along > spanAll - 1.2f || !FloorAhead(p, jd, 0.9f));
                    if (atEdge && now >= s.NextHop)
                    {
                        s.JumpUntil = now + 0.3f; s.GapJumpUntil = s.JumpUntil; s.NextHop = now + 1.0f; WatchJump(s, from, next, now); s.AirAim = _nP[next]; s.AirLockUntil = now + 1.5f;
                        // jump-dive like players do (30 Oct: off Jinxed's ramps onto the spinning disc they fell short):
                        // anything but a short step across (1.8 m), and anything up, gets a dive near the top of the jump
                        Vector3 span = _nP[next] - p; float dyJ = span.y; span.y = 0f;
                        if (span.magnitude > 1.8f || dyJ > 0.3f) { s.JumpDiveAt = now + 0.28f; s.JumpDiveFromY = p.y; _jumpDives++; }
                    }
                    Vector3 to = _nP[next] - p; to.y = 0f;
                    return to.sqrMagnitude > 0.01f ? to.normalized : direct.normalized;
                }
            }
            Vector3 d = _nP[s.Path[aim]] - p; d.y = 0f;
            if (d.sqrMagnitude < 0.04f) d = direct;
            // a sharp turn just ahead: ease off through it, or the run carries us wide and off the edge
            float ease = 1f;
            if (aim == at && at + 1 < s.Path.Count)
            {
                Vector3 v2 = _nP[s.Path[at + 1]] - _nP[s.Path[at]]; v2.y = 0f;
                if (d.magnitude < 1.8f && v2.sqrMagnitude > 0.01f && Vector3.Angle(d, v2) > 60f && s.VelW.magnitude > 5f) ease = 0.55f;
            }
            // going up a slope: lean the way straight up it. Running across a steep slope slides a bean down sideways
            // (26 Oct video: bots zigzagged up the purple slopes and slid back).
            if (_nP[s.Path[aim]].y > p.y + 0.2f && d.sqrMagnitude > 0.0001f)
            {
                int under = NavNodeAt(p);
                if (under >= 0 && _nUp[under] < 0.9f && Physics.Raycast(p + Vector3.up * 0.5f, Vector3.down, out RaycastHit gh, 1.5f, _navMask, QueryTriggerInteraction.Ignore))
                {
                    Vector3 upHill = -new Vector3(gh.normal.x, 0f, gh.normal.z);
                    if (upHill.sqrMagnitude > 0.01f)
                    {
                        upHill.Normalize();
                        Vector3 dn = d.normalized;
                        // only when the route already goes about straight up it: on a ramp's side wedge "uphill" is sideways,
                        // up the wedge, and that's the corner they kept failing on (26 Oct)
                        if (Vector3.Dot(dn, upHill) > 0.8f) d = upHill * 0.5f + dn * 0.5f;
                    }
                }
            }
            return d.sqrMagnitude > 0.0001f ? d.normalized * ease : Vector3.zero;
        }

        // ---- floors that move (26 Oct: the small spinners turn with no physics body, so only the main disc was known) ----
        // Once the map is built, every floor's position and rotation is noted, and again half a second later: whatever moved
        // is a moving floor. Its spots can't be jumped from, and a bot standing on it allows for how it moves.
        private static bool _motionDone; private static float _motionAt = -1f;
        private static readonly Dictionary<IntPtr, (Vector3 pos, Quaternion rot)> _motion0 = new Dictionary<IntPtr, (Vector3, Quaternion)>();
        private static readonly HashSet<IntPtr> _moverCols = new HashSet<IntPtr>();
        private static Vector3 _pivot; private static bool _pivotSet;
        private static void MotionCheck()
        {
            if (_motionDone) return;
            float t = Time.fixedTime;
            if (_motionAt < 0f)
            {
                _motion0.Clear(); _moverCols.Clear(); _pivotSet = false;
                foreach (var kv in _floorCols) { try { if (kv.Value == null) continue; var tr = kv.Value.transform; _motion0[kv.Key] = (tr.position, tr.rotation); } catch { } }
                _motionAt = t;
                return;
            }
            if (t - _motionAt < 0.5f) return;
            _motionDone = true;
            float dt = t - _motionAt, bestSize = 0f;
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _motion0)
            {
                if (!_floorCols.TryGetValue(kv.Key, out var c) || c == null) continue;
                var tr = c.transform;
                Vector3 pos = tr.position; Quaternion rot = tr.rotation;
                Vector3 v = (pos - kv.Value.pos) / dt;
                Quaternion dq = rot * Quaternion.Inverse(kv.Value.rot);
                dq.ToAngleAxis(out float ang, out Vector3 axis);
                if (ang > 180f) ang -= 360f;
                bool turns = Math.Abs(ang) > 0.5f && !float.IsNaN(axis.x);
                if (v.magnitude < 0.05f && !turns) continue;
                _moverCols.Add(kv.Key);
                Bounds bd = c.bounds; float size = bd.size.x * bd.size.z;
                if (turns && size > bestSize) { bestSize = size; _pivot = pos; _pivotSet = true; }
                int on = 0; for (int i = 0; i < _nFloor.Count; i++) if (_nFloor[i] == kv.Key) on++;
                sb.Append($" '{c.name}' at ({pos.x:0.0}, {pos.y:0.0}, {pos.z:0.0}) {(turns ? $"turning {ang / dt:0} deg/s" : "")} {(v.magnitude >= 0.05f ? $"moving {v.magnitude:0.0} m/s" : "")} ({on} spots);");
            }
            // their spots: moving floor, and no jumping off them (a bot can't line up a run-up while being carried round)
            int changed = 0, jumpsGone = 0;
            for (int i = 0; i < _nFloor.Count; i++)
            {
                if (!_moverCols.Contains(_nFloor[i])) continue;
                if (!_nKin[i]) { _nKin[i] = true; changed++; }
                for (int e = _nKind[i].Count - 1; e >= 0; e--)
                    if (_nKind[i][e] == EdgeJump) { _nKind[i].RemoveAt(e); _nTo[i].RemoveAt(e); jumpsGone++; }
            }
            MelonLogger.Msg($"[tail] moving floors ({_moverCols.Count}):{(sb.Length > 0 ? sb.ToString() : " none")} {changed} spot(s) newly marked, {jumpsGone} jump(s) off them dropped");
            RecheckRoom();
            LoadLaunches();
            BuildArrays(); ClearFields();
            FindRamps();
        }

        // Spots turned down at the scan (before GO) because something was in the way: tested again once the round's going.
        // (26 Oct, Team Tail Tag: the bottom 4-5 m of every ramp up to the top floor had no spots, "SlipperyRamp" in the way
        // at the scan, gone during the round: the bots had no way up.) New spots go on the end, so every spot number the bots
        // already use stays the same.
        private static readonly List<(Vector3 p, float up, bool plat, bool slide, IntPtr own, bool kin, int col, string by)> _roomLater =
            new List<(Vector3, float, bool, bool, IntPtr, bool, int, string)>();
        private static void RecheckRoom()
        {
            if (_roomLater.Count == 0) return;
            int first = _nP.Count;
            var freedBy = new Dictionary<string, int>();
            foreach (var r in _roomLater)
            {
                Vector3 p = r.p;
                int k = Physics.OverlapCapsuleNonAlloc(p + Vector3.up * 0.6f, p + Vector3.up * 1.35f, 0.28f, _ttOver, _navMask, QueryTriggerInteraction.Ignore);
                bool blocked = false;
                for (int i = 0; i < k && !blocked; i++)
                {
                    var o = _ttOver[i];
                    if (o == null || o.Pointer == r.own) continue;
                    var ob = o.attachedRigidbody;
                    if (ob != null && !ob.isKinematic) continue;
                    Bounds bo = o.bounds;
                    if (bo.size.x > 60f && bo.size.z > 60f) continue;
                    if (bo.max.y <= p.y + 0.3f) continue;                              // under our feet
                    if (_moverCols.Contains(o.Pointer)) continue;                      // a hammer swinging through: not a wall
                    blocked = true;
                }
                if (blocked) continue;
                int id = _nP.Count;
                _nP.Add(p); _nUp.Add(r.up); _nPlat.Add(r.plat); _nSlide.Add(r.slide); _nKin.Add(r.kin || _moverCols.Contains(r.own)); _nFloor.Add(r.own);
                _nTo.Add(new List<int>(6)); _nKind.Add(new List<byte>(6));
                (_nCol[r.col] ??= new List<int>(2)).Add(id);
                freedBy[r.by] = (freedBy.TryGetValue(r.by, out int v) ? v : 0) + 1;
            }
            int added = _nP.Count - first, links = 0;
            if (added == 0) { MelonLogger.Msg($"[tail] after GO: none of the {_roomLater.Count} spot(s) blocked at the scan are free now"); return; }
            // link the new spots both ways with everything around them
            for (int a = first; a < _nP.Count; a++)
            {
                Vector3 pa = _nP[a];
                int ix = Mathf.RoundToInt((pa.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((pa.z - _nMin.z) / TtCell);
                for (int k = 0; k < 8; k++)
                {
                    int jx = ix + _dx[k], jz = iz + _dz[k];
                    if (jx < 0 || jz < 0 || jx >= _nx || jz >= _nz) continue;
                    var col = _nCol[jz * _nx + jx];
                    if (col == null) continue;
                    foreach (int b in col)
                    {
                        if (TryLink(a, b)) links++;
                        if (b < first && TryLink(b, a)) links++;                       // (new-new pairs get both ways from the loop)
                    }
                }
            }
            var sb = new System.Text.StringBuilder();
            foreach (var kv in freedBy) sb.Append($" {kv.Key} x{kv.Value};");
            MelonLogger.Msg($"[tail] after GO: {added} of {_roomLater.Count} spot(s) blocked at the scan are free now (were blocked by:{sb}), {links} new link(s)");
            _roomLater.Clear();
        }

        // ---- launches off a spinner, learned from players ----
        // (26 Oct: the orange block by the small spinner can only be reached by riding the spinner and letting it
        // throw you at the block, then grabbing the edge. Your run in the log: off the spinner at ~20 m/s, peaked 3 m up,
        // grabbed the edge and climbed 4.2 m above the spinner.) When a player gets from a moving floor to somewhere at least
        // 0.8 m higher that the map has no sensible way to, the take-off (where, which way and how fast) and the landing are
        // saved. Bots copy it: ride the spinner at the same distance from its middle, and jump when they pass the take-off
        // point moving the same way. Saved per level in UserData/TailLaunches.txt; copied to the arena's other quarters when
        // the level is symmetrical (checked: the copy must start on a moving floor and land on a spot at the right height).
        private sealed class Launch { public Vector3 P0, V0, L; public int A, B; public IntPtr Col; }
        private static readonly Dictionary<long, Launch> _launches = new Dictionary<long, Launch>();
        private static readonly List<(string round, Vector3 p0, Vector3 v0, Vector3 l)> _launchRecipes = new List<(string, Vector3, Vector3, Vector3)>();
        private static bool _launchFileRead;
        private static string LaunchFileLocal => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "TailLaunches.txt");
        // (each server slot's UserData is a copy of the base server's, made when the slot is set up: what one slot learns
        // would stay in that slot. The file next to the slots is shared by all of them.)
        private static string LaunchFile
        {
            get
            {
                try
                {
                    var root = new System.IO.DirectoryInfo(MelonLoader.Utils.MelonEnvironment.GameRootDirectory);
                    if (root.Name.StartsWith("slot-") && root.Parent != null) return System.IO.Path.Combine(root.Parent.FullName, "TailLaunches.txt");
                }
                catch { }
                return LaunchFileLocal;
            }
        }
        private static long EdgeKey(int a, int b) => (long)a * 1000003L + b;
        private static string F(float f) => f.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        private static void ReadLaunchFile()
        {
            if (_launchFileRead) return;
            _launchFileRead = true;
            try
            {
                string file = System.IO.File.Exists(LaunchFile) ? LaunchFile : LaunchFileLocal;
                if (!System.IO.File.Exists(file)) return;
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                foreach (var line in System.IO.File.ReadAllLines(file))
                {
                    var a = line.Split(' ');
                    if (a.Length < 9) continue;
                    float P(int i) => float.Parse(a[i], ci);
                    _launchRecipes.Add((a[0], new Vector3(P(1), P(2), P(3)), new Vector3(P(4), 0f, P(5)), new Vector3(P(6), P(7), P(8))));
                }
            }
            catch (Exception e) { MelonLogger.Warning("[tail] couldn't read " + LaunchFile + ": " + e.Message); }
        }
        private static void SaveLaunchFile()
        {
            try
            {
                var lines = new List<string>();
                foreach (var r in _launchRecipes)
                    lines.Add($"{r.round} {F(r.p0.x)} {F(r.p0.y)} {F(r.p0.z)} {F(r.v0.x)} {F(r.v0.z)} {F(r.l.x)} {F(r.l.y)} {F(r.l.z)}");
                System.IO.File.WriteAllLines(LaunchFile, lines);
                if (LaunchFile != LaunchFileLocal) try { System.IO.File.WriteAllLines(LaunchFileLocal, lines); } catch { }
            }
            catch (Exception e) { MelonLogger.Warning("[tail] couldn't save " + LaunchFile + ": " + e.Message); }
        }
        private static void LoadLaunches()
        {
            ReadLaunchFile();
            int added = 0, recipes = 0;
            foreach (var r in _launchRecipes)
                if (r.round == Show.CurrentRound) { recipes++; added += AddLaunch(r.p0, r.v0, r.l); }
            if (recipes > 0) MelonLogger.Msg($"[tail] {recipes} learned launch(es) for this level: {added} way(s) onto the map (with copies for the arena's other quarters)");
        }
        // the launch and its copies turned 90/180/270 degrees round the arena's middle; returns how many made it onto the map
        private static int AddLaunch(Vector3 p0, Vector3 v0, Vector3 l)
        {
            int added = 0;
            Vector3 pv = _pivotSet ? _pivot : _ttCenterGuess;
            for (int k = 0; k < 4; k++)
            {
                Quaternion q = Quaternion.Euler(0f, 90f * k, 0f);
                Vector3 P0 = pv + q * (p0 - pv), V0 = q * v0, L = pv + q * (l - pv);
                int a = NavNodeAt(P0 + Vector3.up * 0.3f), b = NavNodeAt(L + Vector3.up * 0.3f);
                if (a < 0 || b < 0 || a == b) continue;
                if (!_nKin[a] || Math.Abs(_nP[a].y - P0.y) > 0.4f) continue;           // must start on a moving floor
                if (Math.Abs(_nP[b].y - L.y) > 0.4f || _nKin[b]) continue;              // and land where the original did
                long key = EdgeKey(a, b);
                if (_launches.ContainsKey(key)) continue;
                _launches[key] = new Launch { P0 = P0, V0 = V0, L = L, A = a, B = b, Col = _nFloor[a] };
                _nTo[a].Add(b); _nKind[a].Add(EdgeLaunch); _navLinks++;
                added++;
            }
            return added;
        }

        // watching players: a take-off from a moving floor and where it led
        // A launch is the whole move, up to where they end up: off the spinner, onto a step on the side of the block, a jump
        // up, the edge, the top (26 Oct: the first version stopped at the first thing touched, a step on the block's side,
        // and the bots aimed there). Watched for 4.5 s after the take-off; the landing is the highest spot they then stood
        // on for at least 0.3 s.
        private sealed class LaunchWatch
        {
            public int Phase, A = -1; public Vector3 P0, AirPos; public float T0 = -1f, AirT = -1f;
            public int GroundNode = -1; public float GroundSince = -1f; public Vector3 GroundPos;
            public int BestNode = -1; public Vector3 BestPos; public float BestY = float.MinValue; public float FirstStand = -1f;
            public readonly List<Vector3> Trail = new List<Vector3>();
        }
        private static readonly Dictionary<uint, LaunchWatch> _launchWatch = new Dictionary<uint, LaunchWatch>();
        private static readonly List<int> _tmpPath = new List<int>();
        private static void WatchPlayers(float now)
        {
            if (!NavReady || !_motionDone || _moverCols.Count == 0) return;
            foreach (var (id, pos, vel, go) in _ttReal)
            {
                if (!_launchWatch.TryGetValue(id, out var w)) _launchWatch[id] = w = new LaunchWatch();
                int node = NavNodeAt(pos);
                bool grounded = node >= 0 && Math.Abs(pos.y - _nP[node].y) < 0.25f;
                if (grounded && _nKin[node])
                {
                    if (w.Phase == 2) LaunchDone(id, w);                               // back on a spinner: that one's over
                    w.Phase = 1; w.A = node; w.P0 = pos; w.T0 = now; w.AirT = -1f;
                    w.GroundNode = -1; w.GroundSince = -1f; w.BestNode = -1; w.BestY = float.MinValue; w.FirstStand = -1f;
                    w.Trail.Clear(); w.Trail.Add(pos);
                    continue;
                }
                if (w.Phase == 1) w.Phase = 2;                                        // off it
                if (w.Phase != 2) continue;
                if (w.Trail.Count < 400 && (w.Trail.Count == 0 || (w.Trail[w.Trail.Count - 1] - pos).sqrMagnitude > 0.3f * 0.3f)) w.Trail.Add(pos);
                if (!grounded)
                {
                    if (w.AirT < 0f || now - w.T0 <= 0.12f) { w.AirPos = pos; w.AirT = now; }
                    w.GroundSince = -1f;
                }
                else
                {
                    if (w.GroundSince < 0f || w.GroundNode < 0 || Math.Abs(_nP[node].y - _nP[w.GroundNode].y) > 0.3f)
                    { w.GroundSince = now; w.GroundNode = node; w.GroundPos = pos; }
                    else if (now - w.GroundSince >= 0.3f && _nP[w.GroundNode].y > w.BestY)
                    { w.BestY = _nP[w.GroundNode].y; w.BestNode = w.GroundNode; w.BestPos = w.GroundPos; if (w.FirstStand < 0f) w.FirstStand = now; }
                }
                // (the climb off a step on the block's side takes ~1.5 s; after that they're just running about up there)
                if (now - w.T0 > 4.5f || (w.FirstStand > 0f && now - w.FirstStand > 1.6f)) LaunchDone(id, w);
            }
        }
        private static int _explainLogs;
        // Along a player's path: is each spot on the map, linked to the one before? If not, why not.
        private static void ExplainTrail(List<Vector3> trail)
        {
            try
            {
                var sb = new System.Text.StringBuilder($"[tail] where you went, and what the map makes of it ({trail.Count} points):");
                int prev = -1; Vector3 last = new Vector3(9999f, 0f, 0f); int shown = 0;
                foreach (var q in trail)
                {
                    if ((q - last).sqrMagnitude < 0.75f * 0.75f) continue;
                    last = q;
                    if (++shown > 40) { sb.Append("\n    ..."); break; }
                    // a spot right under them (in their own column)
                    int ix = Mathf.RoundToInt((q.x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((q.z - _nMin.z) / TtCell);
                    int node = -1; float bd = 9f;
                    if (ix >= 0 && iz >= 0 && ix < _nx && iz < _nz && _nCol[iz * _nx + ix] != null)
                        foreach (int n in _nCol[iz * _nx + ix]) { float dd = Math.Abs(_nP[n].y - q.y); if (dd < 0.7f && dd < bd) { bd = dd; node = n; } }
                    sb.Append($"\n    ({q.x:0.0}, {q.y:0.00}, {q.z:0.0}): ");
                    if (node < 0)
                    {
                        sb.Append("NO SPOT;");
                        int k = Physics.RaycastNonAlloc(new Vector3(q.x, q.y + 3f, q.z), Vector3.down, _ttHits, 4f, -1, QueryTriggerInteraction.Ignore);
                        for (int i = 0; i < k; i++)
                        {
                            var h = _ttHits[i]; if (h.collider == null) continue;
                            int l = h.collider.gameObject.layer;
                            sb.Append($" '{h.collider.name}' y {h.point.y:0.00} n.y {h.normal.y:0.00} layer {l}{((_navMask & (1 << l)) == 0 ? "(ignored)" : "")};");
                        }
                        Vector3 fp = new Vector3(q.x, q.y, q.z);
                        int o = Physics.OverlapCapsuleNonAlloc(fp + Vector3.up * 0.6f, fp + Vector3.up * 1.35f, 0.28f, _ttOver, _navMask, QueryTriggerInteraction.Ignore);
                        if (o > 0) { sb.Append(" in the way:"); for (int i = 0; i < o; i++) if (_ttOver[i] != null) sb.Append($" '{_ttOver[i].name}' (layer {_ttOver[i].gameObject.layer}, {(_ttOver[i].attachedRigidbody != null ? (_ttOver[i].attachedRigidbody.isKinematic ? "kinematic" : "moving") : "static")}, bounds y {_ttOver[i].bounds.min.y:0.0}..{_ttOver[i].bounds.max.y:0.0})"); }
                        prev = -1;
                        continue;
                    }
                    sb.Append($"spot y {_nP[node].y:0.00} flat {_nUp[node]:0.00}{(_nKin[node] ? " moving" : "")}{(_nSlide[node] ? " SLIDE" : "")}");
                    if (prev >= 0 && prev != node)
                    {
                        int li = _nTo[prev].IndexOf(node);
                        if (li >= 0) sb.Append($", linked from the last ({(new[] { "walk", "hop", "drop", "jump", "launch" })[_nKind[prev][li]]})");
                        else
                        {
                            float dy = _nP[node].y - _nP[prev].y;
                            Vector3 h2 = _nP[node] - _nP[prev]; h2.y = 0f;
                            string why = h2.magnitude > 1.25f ? "not neighbours" : $"dy {dy:+0.00;-0.00}";
                            if (Physics.Linecast(_nP[prev] + Vector3.up * 0.9f, _nP[node] + Vector3.up * 0.9f, out var hit, _navMask, QueryTriggerInteraction.Ignore))
                                why += $", blocked by '{hit.collider.name}' (layer {hit.collider.gameObject.layer})";
                            sb.Append($", NOT linked from the last ({why})");
                        }
                    }
                    prev = node;
                }
                MelonLogger.Msg(sb.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[tail] explain: " + e.Message); }
        }

        private static void LaunchDone(uint id, LaunchWatch w)
        {
            w.Phase = 0;
            int a = w.A, b = w.BestNode;
            if (a < 0 || b < 0 || w.AirT < 0f || w.AirT - w.T0 < 0.03f) return;
            if (_nKin[b]) return;                                                     // onto another moving floor: no
            Vector3 h = _nP[b] - _nP[a]; h.y = 0f;
            bool climb = _nP[b].y >= _nP[a].y + 0.8f, across = h.magnitude >= 4f && _nP[b].y >= _nP[a].y - 1.5f;
            if (!climb && !across) return;                                            // stepped or fell off, not a launch
            if (NavAStar(a, b, _tmpPath, 2000) && _dist[b] < h.magnitude * 1.3f + 3f) return;   // the map's way is about as direct
            // the map had no sensible way along where they went: say why, spot by spot (26 Oct, Team Tail Tag: bots never went
            // up to the top floor, and the way you went up wasn't on the map)
            if (_explainLogs < 4) { _explainLogs++; ExplainTrail(w.Trail); }
            // only off something that turns is it a launch to copy (a conveyor belt is just a floor that carries you: the
            // way along it belongs on the map, 26 Oct)
            if (!_moverCols.Contains(_nFloor[a])) return;
            Vector3 v0 = (w.AirPos - w.P0) / (w.AirT - w.T0); v0.y = 0f;
            if (v0.magnitude < 2f) return;
            Vector3 pos = w.BestPos;
            // the same launch again (start and landing within a couple of metres): the new one replaces it, the newest
            // measurement is the one to copy (takes effect next round; this round keeps the old one too)
            bool dup = false;
            for (int ri = _launchRecipes.Count - 1; ri >= 0; ri--)
            {
                var r = _launchRecipes[ri];
                if (r.round == Show.CurrentRound && (r.p0 - w.P0).sqrMagnitude < 2.5f * 2.5f && (r.l - pos).sqrMagnitude < 2.5f * 2.5f) { _launchRecipes.RemoveAt(ri); dup = true; }
            }
            _launchRecipes.Add((Show.CurrentRound, w.P0, v0, pos));
            SaveLaunchFile();
            int added = AddLaunch(w.P0, v0, pos);
            BuildArrays(); ClearFields();
            MelonLogger.Msg($"[tail] {(dup ? "measured a launch again" : "learned a launch")} from player {id}: off the moving floor at ({w.P0.x:0.0}, {w.P0.y:0.00}, {w.P0.z:0.0}) going {v0.magnitude:0.0} m/s, " +
                            $"ending up on ({pos.x:0.0}, {pos.y:0.00}, {pos.z:0.0}), {pos.y - w.P0.y:0.0} m up: {added} new way(s) onto the map{(dup ? " (saved over the old one)" : "")}");
        }

        // a bot whose route has a launch on it, once it's on that spinner: ride it at the take-off's distance from the middle,
        // run the way the player did, and jump as we pass the take-off point going the right way. Returns false if not now.
        private static bool LaunchMove(TtState s, Vector3 p, float now, out Vector3 dir)
        {
            dir = Vector3.zero;
            if (now < s.LaunchUntil)
            {
                // after the take-off: straight at the landing (into the edge, to grab it). Landed on a step part-way
                // (your runs: a step at ~2.7, then ~4.4, then the top at 5.03): jump again towards it, like you did.
                // up there (high enough, and near it: a jump across to about the same height is "high enough" from the start)
                // or fell to the floor
                Vector3 hL = s.LaunchAim - p; hL.y = 0f;
                if ((p.y >= s.LaunchAim.y - 0.4f && hL.magnitude < 2.5f) || p.y < Math.Min(s.LaunchFloorY, s.LaunchAim.y) - 1.2f) { s.LaunchUntil = 0f; return false; }
                if (p.y > s.LaunchPeak) s.LaunchPeak = p.y;
                int uL = NavNodeAt(p);
                // back down on the spinner: ride round and try again
                if (uL >= 0 && _nKin[uL] && Math.Abs(p.y - _nP[uL].y) < 0.25f && now > s.LaunchUntil - 3.2f) { s.LaunchUntil = 0f; return false; }
                // In the air: steer for the speed that comes down ON the landing, not just towards it (26 Oct: off the middle
                // spinner at 21 m/s, straight at the ramp, they sailed 8 m past it and off the far side; you brake and steer in
                // the air). Time until we're back down at the landing's height, from how fast we're rising or falling now;
                // the speed that covers what's left in that time; push for the difference.
                Vector3 vh = new Vector3(s.VelW.x, 0f, s.VelW.z);
                float aboveL = p.y - s.LaunchAim.y, vy = s.VelW.y;
                float disc = vy * vy + 2f * JumpGravity * aboveL;
                if (disc > 0f && hL.magnitude > 0.4f)
                {
                    // Hold forward at it, like a player; only steer out the sideways drift. (Pushing back to brake, the first
                    // try: Fall Guys brakes hard in the air, they lost half their speed and dropped into the gap, 26 Oct.)
                    float tl = Mathf.Max((vy + MathF.Sqrt(disc)) / JumpGravity, 0.12f);
                    Vector3 fwd = hL.normalized, need = hL / tl, corr = need - vh;
                    Vector3 side = corr - fwd * Vector3.Dot(corr, fwd);
                    dir = (fwd + Vector3.ClampMagnitude(side / 6f, 0.8f)).normalized;
                    // near the top of the jump and it's going to come down short: dive now (not once already falling)
                    float shortBy = Vector3.Dot(need, fwd) - Vector3.Dot(vh, fwd);
                    if (Math.Abs(vy) < 2f && shortBy > 3f && hL.magnitude < 9f && now >= s.LaunchDiveAt) { s.DiveUntil = now + 0.15f; s.LaunchDiveAt = s.LaunchUntil; }
                }
                else dir = hL.sqrMagnitude > 0.01f ? hL.normalized : s.LastDir;      // still below it: straight at it, into the edge
                bool standing = uL >= 0 && Math.Abs(p.y - _nP[uL].y) < 0.2f && Math.Abs(s.VelW.y) < 0.6f && !_nKin[uL];
                // landed on the block (a step part-way up is on the map too): the map knows the way up from here (26 Oct: a
                // bot on the 4.2 level kept running straight at the landing spot and hopping, and walked off the end)
                if (standing && now > s.LaunchUntil - 3.3f)
                {
                    // the map's way up from this step to the landing, followed through without re-planning (re-planning on the
                    // step found the way to you went back down: they dropped off, 26 Oct)
                    int bN = NavNodeAt(s.LaunchAim + Vector3.up * 0.3f);
                    if (bN >= 0 && bN != uL && NavAStar(uL, bN, s.Path, 1500) && _dist[bN] < 25f)
                    {
                        bool up = true;
                        foreach (int n in s.Path) if (_nP[n].y < p.y - 0.6f) { up = false; break; }
                        if (up) { s.PathAt = 0; s.PathGoal = bN; s.ClimbUntil = now + 4f; s.LaunchUntil = 0f; return false; }
                    }
                    if (now >= s.NextHop) { s.JumpUntil = now + 0.3f; s.GapJumpUntil = s.JumpUntil; s.NextHop = now + 0.7f; }   // no way up on the map: jump at it, like you did
                }
                s.RawUntil = now + 0.05f;
                return true;
            }
            if (_launches.Count == 0 || s.Path.Count < 2) return false;
            int under = NavNodeAt(p);
            if (under < 0 || !_nKin[under]) return false;
            // the first launch anywhere further along the route (26 Oct: only the next 5 steps were looked at; crossing the
            // spinner to the take-off point is more than that, so the bots followed the route as if the spinner were still
            // and walked against the spin to stay on its spots)
            for (int i = Math.Max(0, s.PathAt - 1); i < s.Path.Count - 1; i++)
            {
                if (!_launches.TryGetValue(EdgeKey(s.Path[i], s.Path[i + 1]), out var L)) continue;
                if (!_floorCols.TryGetValue(L.Col, out var col) || col == null) return false;
                // on that spinner? (by where we are, not which collider: a spinner can be several pieces)
                Bounds sb = col.bounds;
                Vector3 off = p - sb.center; off.y = 0f;
                if (off.magnitude > Math.Max(sb.extents.x, sb.extents.z) + 0.5f || Math.Abs(p.y - L.P0.y) > 0.6f) return false;
                Vector3 c = col.transform.position;
                Vector3 vsP0 = FloorVelAt(L.Col, col, L.P0); vsP0.y = 0f;
                Vector3 run = L.V0 - vsP0; run.y = 0f;
                Vector3 runDir = run.sqrMagnitude > 4f ? run.normalized : Vector3.zero;
                Vector3 rel = p - c; rel.y = 0f; float r = rel.magnitude;
                Vector3 rel0 = L.P0 - c; rel0.y = 0f; float r0 = rel0.magnitude;
                Vector3 dP = L.P0 - p; dP.y = 0f;
                Vector3 vw = s.VelW; vw.y = 0f;
                // there, going the right way, nearly as fast as the player did: go (26 Oct: allowed at half the speed and 40°
                // off, they fell short of the block)
                if (now - s.RideLast > 1f) s.RideSince = now;
                s.RideLast = now;
                // (can't get up to speed after 6 s of riding round: settle for a bit less)
                float angNow = Vector3.Angle(vw, L.V0);
                bool fastEnough = vw.magnitude > L.V0.magnitude * (now - s.RideSince > 6f ? 0.7f : 0.85f) && vw.magnitude < 25f;
                // lined up: the spin swings our heading round, so wait for it to stop getting closer (the best it gets this
                // time round) instead of going the moment it's within the window (always a little early, the same side, 26 Oct)
                bool rightWay = angNow < 12f && (angNow < 2.5f || angNow > s.PrevAngle);
                s.PrevAngle = dP.magnitude < 2.5f ? angNow : 999f;
                if (dP.magnitude < 1.6f && fastEnough && rightWay && now >= s.NextHop)
                {
                    s.JumpUntil = now + 0.3f; s.GapJumpUntil = s.JumpUntil; s.NextHop = now + 0.6f;
                    s.LaunchUntil = now + 3.5f; s.LaunchAim = L.L; s.LaunchFloorY = L.P0.y; s.LaunchPeak = p.y; s.LaunchDiveAt = now + 0.2f;
                    _launchTries++;
                    if (_launchLogs < 12) { _launchLogs++; MelonLogger.Msg($"[tail] bot launch at ({p.x:0.0}, {p.y:0.00}, {p.z:0.0}): {vw.magnitude:0.0} m/s ({L.V0.magnitude:0.0} wanted), {Vector3.Angle(vw, L.V0):0}° off, aiming at ({L.L.x:0.0}, {L.L.y:0.00}, {L.L.z:0.0})"); }
                    s.PathAt = Math.Min(i + 1, s.Path.Count - 1);
                    WatchJump(s, L.A, L.B, now, true);
                    s.JumpFrom = L.A; s.JumpTo = L.B; s.JumpCheckAt = now + 3.8f;
                    Vector3 to = L.L - p; to.y = 0f;
                    dir = to.sqrMagnitude > 0.01f ? to.normalized : runDir;
                    s.RawUntil = now + 0.05f;
                    return true;
                }
                // riding round: hold the take-off's distance from the middle and run WITH the spin the whole way round (flat
                // out: that's where the speed comes from); in the last few metres, the player's own heading. (26 Oct: running
                // the take-off's fixed heading all the way round meant running against the spin on the far side.)
                Vector3 radial = r > 0.1f ? rel / r * Mathf.Clamp((r0 - r) * 1.2f, -1f, 1f) : Vector3.zero;
                Vector3 vHere = FloorVelAt(L.Col, col, p); vHere.y = 0f;
                Vector3 tangent = vHere.sqrMagnitude > 0.25f ? vHere.normalized : runDir;
                dir = dP.magnitude < 3f && runDir.sqrMagnitude > 0f ? radial * 0.5f + runDir : radial + tangent;
                if (dir.sqrMagnitude < 0.0004f) dir = tangent;
                s.RawUntil = now + 0.05f;
                return true;
            }
            return false;
        }
        // how fast a moving floor's surface goes at a point (from its own turning, measured every 0.1 s)
        private static Vector3 FloorVelAt(IntPtr key, Collider c, Vector3 p)
        {
            var tr = c.transform;
            float t = Time.fixedTime;
            if (!_movers.TryGetValue(key, out var m)) { _movers[key] = m = new Mover { Pos = tr.position, Rot = tr.rotation, At = t }; return Vector3.zero; }
            if (t - m.At >= 0.1f)
            {
                float dt = t - m.At;
                Vector3 pos = tr.position; Quaternion rot = tr.rotation;
                m.V = dt < 1f ? (pos - m.Pos) / dt : Vector3.zero;
                Quaternion dq = rot * Quaternion.Inverse(m.Rot);
                dq.ToAngleAxis(out float ang, out Vector3 axis);
                if (ang > 180f) ang -= 360f;
                m.W = (dt < 1f && Math.Abs(ang) > 0.01f && !float.IsNaN(axis.x) && !float.IsInfinity(axis.x)) ? axis * (ang * Mathf.Deg2Rad / dt) : Vector3.zero;
                m.Pos = pos; m.Rot = rot; m.At = t;
                if (_moverNames.Add(c.name ?? "?")) MelonLogger.Msg($"[tail] moving floor '{c.name}': turning {m.W.magnitude * Mathf.Rad2Deg:0} deg/s, moving {m.V.magnitude:0.0} m/s");
            }
            return m.V + Vector3.Cross(m.W, p - m.Pos);
        }

        // ---- jumps that don't work in practice ----
        // The map's idea of a jump is physics on paper. If bots try one twice and end up below where it lands both times,
        // it's struck off (26 Oct: bots kept jumping at an orange block from the small spinner, which you can't do without
        // the spin's momentum).
        private static readonly Dictionary<long, int> _jumpFails = new Dictionary<long, int>();
        private static readonly HashSet<long> _jumpOk = new HashSet<long>();
        private static int _jumpsStruck, _launchTries, _launchOk, _launchLogs;
        // something to stand on a step ahead, not far below our feet (a ramp going on, or flat floor): not the edge yet
        private static bool FloorAhead(Vector3 p, Vector3 dir, float ahead)
        {
            Vector3 o = p + dir * ahead + Vector3.up * 0.6f;
            if (!Physics.Raycast(o, Vector3.down, out RaycastHit h, 1.9f, _navMask, QueryTriggerInteraction.Ignore)) return false;
            return h.normal.y > 0.5f;
        }

        private static void WatchJump(TtState s, int from, int to, float now, bool launch = false)
        {
            if (s.JumpCheckAt > 0f) return;
            s.JumpFrom = from; s.JumpTo = to; s.JumpCheckAt = now + (launch ? 2.6f : 1.6f);
        }
        private static void CheckJump(TtState s, Vector3 p, float now)
        {
            if (s.JumpCheckAt < 0f || now < s.JumpCheckAt) return;
            int a = s.JumpFrom, b = s.JumpTo;
            s.JumpCheckAt = -1f;
            if (a < 0 || b < 0 || b >= _nP.Count) return;
            long key = (long)a * 1000003L + b;
            bool isLaunch = _launches.ContainsKey(key);
            if (p.y >= _nP[b].y - 0.5f)
            {
                _jumpOk.Add(key);
                if (isLaunch) { _launchOk++; if (_launchLogs < 24) { _launchLogs++; MelonLogger.Msg($"[tail] bot launch made it up ({_launchOk} of {_launchTries} so far)"); } }
                return;
            }
            if (isLaunch && _launchLogs < 24) { _launchLogs++; MelonLogger.Msg($"[tail] bot launch fell short: got as high as {s.LaunchPeak:0.00}, now at ({p.x:0.0}, {p.y:0.00}, {p.z:0.0}), landing was ({_nP[b].x:0.0}, {_nP[b].y:0.00}, {_nP[b].z:0.0})"); }
            if (_jumpOk.Contains(key)) return;                                  // it has worked before: just a bump this time
            int f = (_jumpFails.TryGetValue(key, out int v) ? v : 0) + 1;
            _jumpFails[key] = f;
            if (f < (_launches.ContainsKey(key) ? 8 : 2)) return;                  // (a learned launch gets more tries: it's tricky)
            for (int j = _eStart[a]; j < _eStart[a + 1]; j++) if (_eTo[j] == b) _eW[j] = Unreachable;
            for (int j = _rStart[b]; j < _rStart[b + 1]; j++) if (_rFrom[j] == a) _rW[j] = Unreachable;
            ClearFields();
            _jumpsStruck++;
            MelonLogger.Msg($"[tail] jump from ({_nP[a].x:0.0}, {_nP[a].y:0.00}, {_nP[a].z:0.0}) to ({_nP[b].x:0.0}, {_nP[b].y:0.00}, {_nP[b].z:0.0}) failed twice: not using it any more");
        }
        private const float Unreachable = 1e6f;

        // ---- standing on something that moves (the spinning disc) ----
        // 26 Oct: you got off the disc and the bots on it walked against the spin and went nowhere. The stick moves a bean
        // relative to what it stands on, so to go somewhere in the world, aim for (where we want to go) minus (how the floor
        // under us is moving). The disc's motion is measured from its own turning, every 0.1 s.
        private const float RunSpeed = 9.5f;
        private sealed class Mover { public Vector3 Pos; public Quaternion Rot; public float At; public Vector3 V, W; }
        private static readonly Dictionary<IntPtr, Mover> _movers = new Dictionary<IntPtr, Mover>();
        private static Vector3 OnMover(Vector3 p, Vector3 want)
        {
            if (want.sqrMagnitude < 0.0004f || !NavReady) return want;
            int under = NavNodeAt(p);
            if (under < 0 || under >= _nKin.Count || !_nKin[under]) return want;
            // only while standing on it: in the air above it (just jumped off the disc) nothing is carrying us, and
            // "cancelling" its 15 m/s swung the bots round mid-jump (26 Oct: jumped off the middle spinner, turned, fell)
            if (Math.Abs(p.y - _nP[under].y) > 0.3f) return want;
            Vector3 vs = SurfaceVel(p); vs.y = 0f;
            if (vs.sqrMagnitude < 0.25f) return want;
            Vector3 w = new Vector3(want.x, 0f, want.z);
            if (w.sqrMagnitude > 1f) w.Normalize();
            Vector3 input = (w * RunSpeed - vs) / RunSpeed;
            if (input.sqrMagnitude > 1f) input.Normalize();
            return input.sqrMagnitude > 0.0004f ? input : want;
        }
        // On a spinner (its floor going faster than 2 m/s here): never push against the spin, only with it or across it
        // (always in the spin's direction). Bots on the same spinner as who they're after
        // are carried round together anyway; anywhere else, going round with it and off is quicker than fighting it.
        private static Vector3 WithSpin(Vector3 p, Vector3 want)
        {
            if (want.sqrMagnitude < 0.0004f || !NavReady) return want;
            int u = NavNodeAt(p);
            if (u < 0 || u >= _nKin.Count || !_nKin[u] || Math.Abs(p.y - _nP[u].y) > 0.4f) return want;
            Vector3 vs; bool turning = false;
            if (_moverCols.Contains(_nFloor[u]) && _floorCols.TryGetValue(_nFloor[u], out var c) && c != null)
            {
                vs = FloorVelAt(_nFloor[u], c, p);
                turning = _movers.TryGetValue(_nFloor[u], out var mv) && mv.W.magnitude > 0.3f;
            }
            else { vs = SurfaceVel(p); foreach (var mv2 in _movers.Values) if (mv2.W.magnitude > 0.3f && (mv2.Pos - p).sqrMagnitude < 15f * 15f) { turning = true; break; } }
            vs.y = 0f;
            if (vs.magnitude < 2f || !turning) return want;                    // (a conveyor: walking up it is fine)
            Vector3 vd = vs.normalized;
            float a = Vector3.Dot(want, vd);
            if (a >= 0f) return want;
            Vector3 w = want - vd * a;                                         // drop the part against the spin
            return w.sqrMagnitude > 0.04f ? w : vd * 0.5f;
        }

        private static Vector3 SurfaceVel(Vector3 p)
        {
            try
            {
                if (!Physics.Raycast(p + Vector3.up * 0.5f, Vector3.down, out RaycastHit h, 1.6f, _navMask, QueryTriggerInteraction.Ignore)) return Vector3.zero;
                var c = h.collider; if (c == null) return Vector3.zero;
                if (_moverCols.Contains(c.Pointer)) return FloorVelAt(c.Pointer, c, p);
                var rb = c.attachedRigidbody; if (rb == null || !rb.isKinematic) return Vector3.zero;
                // a conveyor belt: its body doesn't move, but has a velocity it gives whatever stands on it
                try { Vector3 bv = rb.velocity; if (bv.sqrMagnitude > 0.04f) { if (_moverNames.Add(c.name ?? "?")) MelonLogger.Msg($"[tail] conveyor '{c.name}': {bv.magnitude:0.0} m/s"); return bv; } } catch { }
                var tr = rb.transform;
                float t = Time.fixedTime;
                if (!_movers.TryGetValue(rb.Pointer, out var m))
                {
                    _movers[rb.Pointer] = new Mover { Pos = tr.position, Rot = tr.rotation, At = t };
                    return Vector3.zero;
                }
                if (t - m.At >= 0.1f)
                {
                    float dt = t - m.At;
                    Vector3 pos = tr.position; Quaternion rot = tr.rotation;
                    m.V = t - m.At < 1f ? (pos - m.Pos) / dt : Vector3.zero;
                    Quaternion dq = rot * Quaternion.Inverse(m.Rot);
                    dq.ToAngleAxis(out float ang, out Vector3 axis);
                    if (ang > 180f) ang -= 360f;
                    m.W = (t - m.At < 1f && Math.Abs(ang) > 0.01f && !float.IsNaN(axis.x) && !float.IsInfinity(axis.x)) ? axis * (ang * Mathf.Deg2Rad / dt) : Vector3.zero;
                    m.Pos = pos; m.Rot = rot; m.At = t;
                    if (_moverNames.Add(c.name ?? "?")) { MelonLogger.Msg($"[tail] moving floor '{c.name}': turning {m.W.magnitude * Mathf.Rad2Deg:0} deg/s, moving {m.V.magnitude:0.0} m/s"); }
                }
                return m.V + Vector3.Cross(m.W, p - m.Pos);
            }
            catch { return Vector3.zero; }
        }
        #pragma warning disable CS0414
        private static bool _moverLogged;
        #pragma warning restore CS0414
        private static readonly HashSet<string> _moverNames = new HashSet<string>();

        // is there map floor under the straight line from a to b (every half metre, at about the line's height)?
        private static bool FloorAlong(Vector3 a, Vector3 b)
        {
            Vector3 d = b - a;
            float len = new Vector2(d.x, d.z).magnitude;
            int steps = Mathf.CeilToInt(len / 0.5f);
            for (int i = 1; i < steps; i++)
            {
                float t = i / (float)steps;
                float x = a.x + d.x * t, z = a.z + d.z * t, y = a.y + d.y * t;
                int ix = Mathf.RoundToInt((x - _nMin.x) / TtCell), iz = Mathf.RoundToInt((z - _nMin.z) / TtCell);
                if (ix < 0 || iz < 0 || ix >= _nx || iz >= _nz) return false;
                var col = _nCol[iz * _nx + ix];
                bool ok = false;
                if (col != null) foreach (int n in col) if (Math.Abs(_nP[n].y - y) < 0.6f && !_nSlide[n]) { ok = true; break; }
                if (!ok) return false;
            }
            return true;
        }

        // other beans within r of p (not counting us)
        private static int Crowd(uint me, Vector3 p, float r)
        {
            int n = 0; float r2 = r * r;
            foreach (var t in _ttBeans) if (t.Id != me && (t.Pos - p).sqrMagnitude < r2) n++;
            return n;
        }

        // keep a little room from other chasers (not from the one we're after)
        private static Vector3 Separate(uint me, uint target, Vector3 p, Vector3 dir)
        {
            if (dir.sqrMagnitude < 0.0001f) return dir;
            int under = NavNodeAt(p);
            if (under >= 0 && _nUp[under] < 0.9f) return dir;           // on a ramp: just climb, don't shuffle sideways off it
            Vector3 push = Vector3.zero;
            foreach (var t in _ttBeans)
            {
                if (t.Id == me || t.Id == target || t.Tail) continue;
                Vector3 d = p - t.Pos; d.y = 0f;
                float m = d.magnitude;
                if (m < 0.01f || m > 1.8f) continue;
                push += d / m * (1.8f - m) * 0.7f;
            }
            Vector3 r = dir + push;
            return r.sqrMagnitude > 0.0001f ? r.normalized * Mathf.Min(1f, dir.magnitude) : dir;
        }

        // the scrum just after a steal: slowly drift away from the middle of the pile, wobbling, "who's got it?"
        private static Vector3 Disperse(Bot b, TtState s, Vector3 p, float now)
        {
            Vector3 centre = Vector3.zero; int n = 0;
            foreach (var t in _ttBeans)
            {
                if (t.Id == b.NetId) continue;
                Vector3 d = t.Pos - p; d.y = 0f;
                if (d.sqrMagnitude > 6f * 6f) continue;
                centre += t.Pos; n++;
            }
            Vector3 away = n > 0 ? p - centre / n : Vector3.zero; away.y = 0f;
            if (away.sqrMagnitude < 0.01f) away = Quaternion.Euler(0f, s.WobblePhase * 37f, 0f) * Vector3.forward;
            float wob = Mathf.Sin(now * 2.3f + s.WobblePhase) * 70f;               // looking left and right
            return (Quaternion.Euler(0f, wob, 0f) * away.normalized) * 0.65f;
        }

        // how many other chasers of this target are closer to it than we are (0 = we're the closest), and where the closest is
        private static int ChaserRank(TtBean target, uint me, Vector3 myPos, out Vector3 firstPos)
        {
            firstPos = Vector3.zero;
            float mine = (target.Pos - myPos).sqrMagnitude, best = float.MaxValue;
            int closer = 0;
            foreach (var kv in _tt)
            {
                if (kv.Key == me || kv.Value.Target != target.Id || kv.Value.HadTail) continue;
                if (!FindBean(kv.Key, out var o)) continue;
                float d = (target.Pos - o.Pos).sqrMagnitude;
                if (d < mine) { closer++; if (d < best) { best = d; firstPos = o.Pos; } }
            }
            return closer;
        }

        private static bool StillHasTail(uint id) { foreach (var t in _ttBeans) if (t.Id == id) return t.Tail; return false; }
        private static bool FindBean(uint id, out TtBean bean)
        {
            foreach (var t in _ttBeans) if (t.Id == id) { bean = t; return true; }
            bean = default; return false;
        }

        // ---- last-moment avoidance (other beans, things the map didn't know) ----
        // Every ~0.1 s, look along the way we want to go: a wall at body height, or no floor a step and a half ahead,
        // means turn. Try angles either side, nearest first, and take the first clear one. A knee-high obstacle gets a jump.
        private static Vector3 Steer(TtState s, Vector3 p, Vector3 want, float now)
        {
            if (want.sqrMagnitude < 0.0004f) return want;
            Vector3 dir = want.normalized;
            if (now < s.NextProbe && Vector3.Angle(dir, s.ProbeDir) < 20f)
            {
                if (s.ProbeJump && now >= s.NextHop) { s.JumpUntil = now + 0.2f; s.NextHop = now + 0.8f; }
                return s.ProbeResult * want.magnitude;
            }
            s.NextProbe = now + 0.1f; s.ProbeDir = dir; s.ProbeJump = false;
            float[] tries = { 0f, 25f, -25f, 50f, -50f, 80f, -80f, 115f, -115f, 150f, -150f, 180f };
            foreach (float a in tries)
            {
                Vector3 d = Quaternion.Euler(0f, a, 0f) * dir;
                int clear = Clear(p, d, a == 0f && NavReady);
                if (clear == 0) { s.ProbeResult = d; return d * want.magnitude; }
                if (clear == 1 && a == 0f) { s.ProbeJump = true; s.ProbeResult = d; return d * want.magnitude; }
            }
            s.ProbeResult = dir;
            return want;
        }

        // 0 = clear, 1 = low obstacle (jump it), 2 = wall or drop. onRoute: the map already chose this way (drops included)
        private static int Clear(Vector3 p, Vector3 d, bool onRoute)
        {
            int lowK = BlockedKind(p + Vector3.up * 0.35f, d, 1.1f);
            if (lowK == 2) return 2;                                   // a slope too steep to walk up: hopping at it just slides back
            bool low = lowK == 1;
            int midK = BlockedKind(p + Vector3.up * 1.0f, d, 1.4f);
            if (midK != 0)
            {
                // waist-high (a block, a ramp's side): hop up onto it if there's room on top; taller, or a steep slope: a wall
                if (midK == 2 || Blocked(p + Vector3.up * 1.9f, d, 1.4f)) return 2;
                return 1;
            }
            if (!onRoute)
            {
                // the floor a step and a half ahead: nothing within 3 m below = an edge
                Vector3 ahead = p + d * 1.6f + Vector3.up * 1.2f;
                int n = Physics.RaycastNonAlloc(ahead, Vector3.down, _ttHits, 4.2f, -1, QueryTriggerInteraction.Ignore);
                bool floor = false;
                for (int i = 0; i < n; i++) if (_ttHits[i].collider != null && !Players.IsBean(_ttHits[i].collider)) { floor = true; break; }
                if (!floor) return 2;
            }
            return low ? 1 : 0;
        }

        private static bool Blocked(Vector3 from, Vector3 d, float len) => BlockedKind(from, d, len) != 0;

        // 0 = nothing in the way, 1 = a wall, 2 = a slope too steep to walk up
        private static int BlockedKind(Vector3 from, Vector3 d, float len)
        {
            int n = Physics.RaycastNonAlloc(from, d, _ttHits, len, -1, QueryTriggerInteraction.Ignore);
            int kind = 0;
            for (int i = 0; i < n; i++)
            {
                var c = _ttHits[i].collider;
                if (c == null || Players.IsBean(c)) continue;
                var rb = c.attachedRigidbody;
                if (rb != null && !rb.isKinematic && (c.bounds.size.x < 3f || c.bounds.size.z < 3f)) continue;   // loose things get shoved, not avoided
                float up = Vector3.Dot(_ttHits[i].normal, Vector3.up);
                if (up > 0.3f && !IsSlide(up, c)) continue;                  // a ramp you can run up
                if (up > 0.3f) { kind = Math.Max(kind, 2); continue; }       // a slide
                return 1;                                                    // a wall
            }
            return kind;
        }
    }
}
