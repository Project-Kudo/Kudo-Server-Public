// Hex-A-Gone: our bot brain (22 Nov). The level: 9 layers of hex tiles (20 big ones ~7 m apart at the top where everyone
// starts, then 109, 120, 120, 228, 228, 227, 231, 351 at the bottom, 4 m apart), ~15-19 m between layers, slime under the
// last one. A tile drops 1 s after something first touches it (every tile's _delay is 1.0 in the level file); the server's
// FloorFall_FloorController for that layer hears it first (ServerTriggerTileSteppedOn, its own tile numbers) and tells
// everyone. Last one standing wins.
//
// How they play: they try to cut other beans off. Alone on a patch of tiles, with the others far away, they save tiles by
// hopping from one to the next; with a lot of beans around they cut them off or try a quick grab. Out of tiles where they
// are, they jump and dive to the nearest platform. So each bot
// looks at the layer it's on every time it steps onto a new tile (and a few times a
// second besides):
//   - its territory: the fresh tiles it can reach before anyone else can (a walk across the tiles, counted in steps, from
//     every bean on the layer at once; the classic way to play Tron). Moving to cut someone off grows it, so "cut them off"
//     is just picking the step that leaves it the most;
//   - nobody within 4 steps and room to spare: it saves, tile to tile: lands, stands until just before the tile goes, then
//     hops onto the next one (a bean in the air touches nothing; ~1.7 s a tile). The next one is the fresh neighbour with
//     the fewest fresh neighbours of its own (eats its patch from the outside in, so it doesn't cut its own patch in two),
//     as long as that leaves it nearly all the room it had. (1st try waited too, but the touches weren't being heard and it
//     fell back on waiting 1.6 s, so they stood still for a second; the 2nd hopped again after 0.2 s, which burned
//     through the layers and looked like spam);
//   - others close: it fights for room. Runs to the step that leaves it the most territory, and tap grabs a bean within
//     reach now and then, more when that bean's tile is about to drop under them;
//   - nothing fresh next to it: across a touched tile that's still up, or a jump (and a dive if it's coming down short)
//     over one missing tile to a fresh patch; else off the edge on purpose, over the best patch on the layer below;
//   - in the air with nothing planned (falling, a missed jump): the best tile below it can still get to, steering for the
//     speed that lands on it. A dive only when nothing at all is in reach by steering ("they should dive to it", 22 Nov;
//     but the 2nd test showed a dive landing keeps the bean down for its landing animation while the tile goes from under
//     it: 129 dives, most of them straight on through the next layer). Standing on a tile that's going down: jump off it.
// Skill: pros play like that; amateurs pick a worse step now and then and are a little slower off the mark; noobs often
// just run. (A level of 59 perfect bots would go on for ever and nobody would ever beat them.)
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
    internal static class Hex
    {
        public const string Round = "knockout_hex-a-gone_large";
        public static bool IsRound => Show.CurrentRound == Round;

        public class Tile
        {
            public int Idx, Layer, GameIdx = -1;
            public Vector3 C;                       // middle of its top
            public float Delay = 1f, R = 1.95f;     // R: middle to the middle of an edge
            public FloorFall_FallingPlatform Pf; public Collider Col;
            public float TouchedAt = float.NaN, SinkAt = float.NaN; public bool Gone;
            public readonly List<int> Nb = new List<int>();        // the tiles around it (same layer)
            public readonly List<int> Far = new List<int>();       // one missing tile away (jump and dive)
            // this tick: the two nearest beans (in steps across fresh tiles)
            public int D1, D2; public uint Id1, Id2;
            public bool Fresh => !Gone && float.IsNaN(TouchedAt);
            // when it starts going down: from then on a bean on it isn't on the ground and can't jump (the level's _delay,
            // 1 s, is when it's gone; it starts dropping well before that: 3rd test, 22 Nov, bots standing on it until
            // 0.25 s before the 1 s all went down with it, "game said it couldn't jump"). Measured as the round goes.
            public float FallAt => float.IsNaN(TouchedAt) ? float.PositiveInfinity : TouchedAt + Math.Min(Delay, SinkDelay);
        }
        public static readonly List<Tile> Tiles = new List<Tile>();
        public static readonly List<float> LayerY = new List<float>();          // top of each layer, highest first
        private static readonly Dictionary<long, List<int>> _cells = new Dictionary<long, List<int>>();
        private static readonly Dictionary<int, int> _byGameIdx = new Dictionary<int, int>();
        // (each layer has its own floor controller numbering its own tiles from 0: by tile number alone a touch on the
        // top layer was put on the bottom one, 1st test 22 Nov)
        private static readonly Dictionary<(IntPtr, int), int> _byCtrl = new Dictionary<(IntPtr, int), int>();
        public static readonly List<float> LayerSp = new List<float>();
        private static int _loadId = -1; private static float _gatherTry;
        public static float Inradius = 3.4f, Spacing = 6.95f;
        public static int Touches, TouchesHeard, TouchesUnmapped;
        // touch -> starts going down: 0.6 s from the 3rd test's positions until this round has measured its own
        public static float SinkDelay = 0.6f, SinkRaw = float.NaN;
        private static readonly List<float> _sinks = new List<float>();
        private static readonly List<int> _ticking = new List<int>();
        private static float _sinkCheckAt = -1f;
        public static int SinkSamples => _sinks.Count;
        private static bool _header;

        private static string LogFile => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "HexAI.log");
        public static void Log(string msg)
        {
            MelonLogger.Msg(msg);
            try
            {
                if (!_header) { _header = true; AiLogs.Header("HexAI"); }
                AiLogs.Line("HexAI", msg);
            }
            catch { }
        }

        private static long Key(int layer, int ix, int iz) => ((long)layer << 40) ^ ((long)(ix + 100000) << 20) ^ (long)(iz + 100000);

        public static bool Ready => Tiles.Count > 0 && _loadId == StartPositions.LoadId;

        public static void Gather()
        {
            if (_loadId == StartPositions.LoadId && Tiles.Count > 0) return;
            float now = Time.realtimeSinceStartup;
            if (now < _gatherTry) return;
            _gatherTry = now + 1f;
            HexTouchPatch.Apply();
            Tiles.Clear(); LayerY.Clear(); LayerSp.Clear(); _cells.Clear(); _byGameIdx.Clear(); _byCtrl.Clear(); _header = false; Touches = TouchesHeard = TouchesUnmapped = 0; _ticking.Clear(); _sinks.Clear(); SinkDelay = 0.6f;
            try
            {
                var raw = new List<Tile>();
                foreach (var pf in UnityEngine.Object.FindObjectsOfType<FloorFall_FallingPlatform>())
                {
                    if (pf == null || !StartPositions.InLevel(pf)) continue;
                    Collider col = null;
                    foreach (var c in pf.GetComponentsInChildren<Collider>(true)) { if (c != null && !c.isTrigger) { col = c; break; } }
                    if (col == null) continue;
                    var bb = col.bounds;
                    var t = new Tile { Pf = pf, Col = col, C = new Vector3(bb.center.x, bb.max.y, bb.center.z) };
                    try { t.GameIdx = pf._tileIndex; } catch { }
                    try { float d = pf._delay; if (d > 0.05f && d < 10f) t.Delay = d; } catch { }
                    raw.Add(t);
                }
                if (raw.Count == 0) return;
                // layers: tops within 2 m of each other, highest first
                raw.Sort((a, b) => b.C.y.CompareTo(a.C.y));
                foreach (var t in raw)
                {
                    if (LayerY.Count == 0 || LayerY[LayerY.Count - 1] - t.C.y > 2f) LayerY.Add(t.C.y);
                    t.Layer = LayerY.Count - 1; t.Idx = Tiles.Count; Tiles.Add(t);
                    if (t.GameIdx >= 0) _byGameIdx[t.GameIdx] = t.Idx;
                }
                // spacing: the nearest other tile on the same layer, typically (each layer: the top one's tiles are bigger)
                var all = new List<float>();
                for (int L = 0; L < LayerY.Count; L++)
                {
                    var nn = new List<float>();
                    var lt = Tiles.FindAll(t => t.Layer == L);
                    for (int i = 0; i < lt.Count && nn.Count < 40; i += Math.Max(1, lt.Count / 40))
                    {
                        float best = float.MaxValue;
                        foreach (var o in lt) if (o != lt[i]) best = Math.Min(best, HD(o.C, lt[i].C));
                        if (best < 30f) nn.Add(best);
                    }
                    nn.Sort();
                    float sp = nn.Count > 0 ? nn[nn.Count / 2] : 4f;
                    LayerSp.Add(sp); all.AddRange(nn);
                    foreach (var t in lt) t.R = sp * 0.5f - 0.05f;
                }
                all.Sort(); if (all.Count > 0) Spacing = all[all.Count / 2];
                Inradius = Spacing * 0.5f - 0.05f;
                foreach (var t in Tiles)
                {
                    int ix = Mathf.FloorToInt(t.C.x / Spacing), iz = Mathf.FloorToInt(t.C.z / Spacing);
                    long k = Key(t.Layer, ix, iz);
                    if (!_cells.TryGetValue(k, out var l)) _cells[k] = l = new List<int>();
                    l.Add(t.Idx);
                }
                foreach (var t in Tiles)
                {
                    float sp = LayerSp[t.Layer];
                    foreach (var o in Near(t.Layer, t.C, sp * 2.1f))
                    {
                        if (o == t.Idx) continue;
                        float d = HD(Tiles[o].C, t.C);
                        if (d < sp * 1.15f) t.Nb.Add(o); else if (d < sp * 2.1f) t.Far.Add(o);
                    }
                }
                // each floor controller's list of its tiles: (controller, number) -> tile
                var byPtr = new Dictionary<IntPtr, int>();
                foreach (var t in Tiles) byPtr[t.Pf.Pointer] = t.Idx;
                int nCtrl = 0, nOwn = 0, nOrder = 0;
                foreach (var fc in UnityEngine.Object.FindObjectsOfType<FloorFall_FloorController>())
                {
                    if (fc == null || !StartPositions.InLevel(fc)) continue;
                    try
                    {
                        var list = fc._platforms;
                        if (list == null) continue;
                        nCtrl++;
                        // the touch carries a tile number: the tile's own (_tileIndex) when they're all read and none repeats,
                        // else its place in the controller's list
                        var mine = new List<(int i, int k)>(); var seen = new HashSet<int>(); bool own = true;
                        for (int i = 0; i < list.Count; i++)
                        {
                            var pf = list[i];
                            if (pf == null || !byPtr.TryGetValue(pf.Pointer, out int k)) continue;
                            mine.Add((i, k));
                            if (Tiles[k].GameIdx < 0 || !seen.Add(Tiles[k].GameIdx)) own = false;
                        }
                        foreach (var (i, k) in mine) _byCtrl[(fc.Pointer, own ? Tiles[k].GameIdx : i)] = k;
                        if (own) nOwn++; else nOrder++;
                    }
                    catch { }
                }
                _loadId = StartPositions.LoadId;
                var sb = new System.Text.StringBuilder();
                for (int L = 0; L < LayerY.Count; L++) { int n = 0; foreach (var t in Tiles) if (t.Layer == L) n++; sb.Append(L == 0 ? "" : ", ").Append($"y {LayerY[L]:0.0}: {n} {LayerSp[L]:0.0} m apart"); }
                Log($"[hex] {Tiles.Count} tile(s) in {LayerY.Count} layer(s) ({sb}); drop {Tiles[0].Delay:0.00} s after a touch; {nCtrl} floor controller(s), {_byCtrl.Count} tiles mapped to them ({nOwn} by the tiles' own numbers, {nOrder} by list order)");
            }
            catch (Exception e) { Log("[hex] looking for the tiles: " + e.Message); }
        }

        public static void Reset() { _loadId = -1; Tiles.Clear(); LayerY.Clear(); LayerSp.Clear(); _cells.Clear(); _byGameIdx.Clear(); _byCtrl.Clear(); _header = false; _ticking.Clear(); _sinks.Clear(); SinkDelay = 0.6f; }

        public static float HD(Vector3 a, Vector3 b) { float dx = a.x - b.x, dz = a.z - b.z; return MathF.Sqrt(dx * dx + dz * dz); }

        // the tiles of a layer within r (horizontally) of p
        private static readonly List<int> _near = new List<int>();
        public static List<int> Near(int layer, Vector3 p, float r)
        {
            _near.Clear();
            int n = Mathf.CeilToInt(r / Spacing);
            int ix = Mathf.FloorToInt(p.x / Spacing), iz = Mathf.FloorToInt(p.z / Spacing);
            for (int a = -n; a <= n; a++)
                for (int c = -n; c <= n; c++)
                    if (_cells.TryGetValue(Key(layer, ix + a, iz + c), out var l))
                        foreach (int k in l) if (HD(Tiles[k].C, p) <= r) _near.Add(k);
            return _near;
        }

        // the layer a point is standing on or just above (-1: between layers / below them all)
        public static int LayerAt(Vector3 p)
        {
            for (int L = 0; L < LayerY.Count; L++) if (p.y > LayerY[L] - 1.2f && p.y < LayerY[L] + 3.5f) return L;
            return -1;
        }
        // the first layer below a point
        public static int LayerBelow(float y)
        {
            for (int L = 0; L < LayerY.Count; L++) if (LayerY[L] < y - 1.2f) return L;
            return -1;
        }
        // the tile under a point on a layer (still there), or -1
        public static int TileAt(int layer, Vector3 p)
        {
            if (layer < 0) return -1;
            int best = -1; float bd = (layer < LayerSp.Count ? LayerSp[layer] : Spacing) * 0.6f;
            int ix = Mathf.FloorToInt(p.x / Spacing), iz = Mathf.FloorToInt(p.z / Spacing);
            for (int a = -1; a <= 1; a++)
                for (int c = -1; c <= 1; c++)
                    if (_cells.TryGetValue(Key(layer, ix + a, iz + c), out var l))
                        foreach (int k in l) { if (Tiles[k].Gone) continue; float d = HD(Tiles[k].C, p); if (d < bd) { bd = d; best = k; } }
            return best;
        }

        // a touch: from the floor controller (the server's own call), or seen by us (a bean standing on it)
        public static void Touched(IntPtr ctrl, int idx, bool heard)
        {
            if (!_byCtrl.TryGetValue((ctrl, idx), out int i)) { if (heard) TouchesUnmapped++; return; }
            TouchedTile(i, heard);
        }
        public static void TouchedTile(int i, bool heard)
        {
            var t = Tiles[i];
            if (heard) TouchesHeard++;
            if (!float.IsNaN(t.TouchedAt)) return;
            t.TouchedAt = Time.realtimeSinceStartup; Touches++;
            if (heard) _ticking.Add(i);                      // (timed from the floor controller's word only: exact)
        }

        // tiles gone: the ones touched over a second ago (checked), and a slow sweep of the rest in case we missed a touch
        private static int _sweep; private static float _stateAt;
        public static void UpdateStates(float now)
        {
            // every frame, the tiles counting down: has it started going down yet? (its top under where it was)
            if (now != _sinkCheckAt)
            {
                _sinkCheckAt = now;
                for (int k = _ticking.Count - 1; k >= 0; k--)
                {
                    var t = Tiles[_ticking[k]];
                    bool sank = t.Gone;
                    if (!sank) { try { sank = !t.Col.enabled || t.Col.bounds.max.y < t.C.y - 0.06f; } catch { sank = true; } }
                    if (!sank && now - t.TouchedAt < 3f) continue;
                    _ticking.RemoveAt(k);
                    if (!sank || t.Gone) continue;
                    t.SinkAt = now;
                    float d = now - t.TouchedAt;
                    if (d > 0.1f && d < 2f)
                    {
                        _sinks.Add(d); if (_sinks.Count > 60) _sinks.RemoveAt(0);
                        // (kept within 0.35-0.75 s: the positions said ~0.6; anything far off that is the measuring gone wrong)
                        if (_sinks.Count >= 5) { var so = new List<float>(_sinks); so.Sort(); SinkRaw = so[so.Count / 2]; SinkDelay = Mathf.Clamp(SinkRaw, 0.35f, 0.75f); }
                    }
                }
            }
            if (now < _stateAt) return;
            _stateAt = now + 0.1f;
            for (int i = 0; i < Tiles.Count; i++)
            {
                var t = Tiles[i];
                if (t.Gone || float.IsNaN(t.TouchedAt) || now < t.TouchedAt + t.Delay - 0.15f) continue;
                if (!Alive(t)) t.Gone = true;
                else if (now > t.TouchedAt + t.Delay + 3f) t.TouchedAt = float.NaN;    // still there 3 s after it should have gone: never really touched
            }
            int step = Math.Max(1, Tiles.Count / 20);
            for (int k = 0; k < step && Tiles.Count > 0; k++)
            {
                _sweep = (_sweep + 1) % Tiles.Count;
                var t = Tiles[_sweep];
                if (!t.Gone && !Alive(t)) { t.Gone = true; if (float.IsNaN(t.TouchedAt)) t.TouchedAt = now - t.Delay; }
            }
        }
        private static bool Alive(Tile t)
        {
            try { return t.Pf != null && t.Pf.gameObject.activeInHierarchy && t.Col != null && t.Col.enabled && t.Col.gameObject.activeInHierarchy && t.Col.bounds.max.y > t.C.y - 1f; }
            catch { return false; }
        }
        // standing on a tile we'd marked gone: it's still there after all
        public static int Revive(int layer, Vector3 p)
        {
            if (layer < 0) return -1;
            int best = -1; float bd = (layer < LayerSp.Count ? LayerSp[layer] : Spacing) * 0.55f;
            int ix = Mathf.FloorToInt(p.x / Spacing), iz = Mathf.FloorToInt(p.z / Spacing);
            for (int a = -1; a <= 1; a++)
                for (int c = -1; c <= 1; c++)
                    if (_cells.TryGetValue(Key(layer, ix + a, iz + c), out var l))
                        foreach (int k in l) { float d = HD(Tiles[k].C, p); if (d < bd) { bd = d; best = k; } }
            if (best < 0 || !Alive(Tiles[best])) return -1;
            var t = Tiles[best]; t.Gone = false;
            if (!float.IsNaN(t.TouchedAt) && Time.realtimeSinceStartup > t.TouchedAt + t.Delay + 0.5f) t.TouchedAt = float.NaN;
            return best;
        }
    }

    // the server's floor controller hearing about a tile being stepped on (and the RMI it sends): when the drop starts.
    // (Patched by hand the first time the tiles are gathered, in a try: an attribute patch that failed to apply would stop
    // every patch after it in this mod)
    public static class HexTouchPatch
    {
        private static bool _tried;
        public static void Postfix(FloorFall_FloorController __instance, int tileIndex) { try { if (Hex.IsRound && __instance != null) Hex.Touched(__instance.Pointer, tileIndex, true); } catch { } }
        public static void Apply()
        {
            if (_tried) return;
            _tried = true;
            try
            {
                var h = new HarmonyLib.Harmony("kudo.hex");
                var post = new HarmonyMethod(typeof(HexTouchPatch).GetMethod(nameof(Postfix)));
                int n = 0;
                foreach (var name in new[] { "ServerTriggerTileSteppedOn", "TriggerTileSteppedOn" })
                {
                    var m = AccessTools.Method(typeof(FloorFall_FloorController), name);
                    if (m != null) { h.Patch(m, postfix: post); n++; }
                }
                Hex.Log($"[hex] listening to the floor controller's tile touches ({n} of 2 hooks)");
            }
            catch (Exception e) { Hex.Log("[hex] couldn't listen to the floor controller (" + e.Message + "): touches are worked out from where the beans stand"); }
        }
    }

    public static partial class Bots
    {
        // a bean: gravity, top speed, and a jump's time in the air on the level (Tail Tag logs, 26 Oct: ~2 m up at the top);
        // a dive carries on at ~10 m/s (Hoopsie logs)
        private const float HexG = 23.6f, HexRun = 9.5f, HexAir = 0.82f, HexDiveV = 10f, HexAccel = 25f;
        private class HexState
        {
            public int Skill;                                   // 0 pro, 1 amateur, 2 noob
            public float Think, NextThink, React, Mistake, GrabEvery, NextGrabRoll;
            public int Tile = -1, Next = -1, Layer = -1, Land = -1, FlyTo = -1, FlyKind;   // FlyKind 1 hop, 2 leap
            public string Mode = "", Was = "";
            public float ModeSince, LastLog, TileSince, HopAt, LandSince;
            public float WantJumpUntil, JumpY, TookOffAt = -1f, FallT0 = -1f, FallD0; public int FallLayer = -1;
            public Vector3 Aim; public bool Hop, Leap, Drop, Stone, Dived, FallDived, LandNeedsDive, FallCounted;
            public float PressSince = -1f, DiveLandAt = -1f, LastOnTileAt, Lead; public int Room, LastOnTile = -1;
            public string Cause, LastMode = "";
        }
        private static readonly Dictionary<uint, HexState> _hex = new Dictionary<uint, HexState>();
        private static readonly List<(uint id, Vector3 p, int layer, int tile)> _hexBeans = new List<(uint, Vector3, int, int)>();
        private static readonly List<(uint, Vector3, GameObject, bool)> _hexReal = new List<(uint, Vector3, GameObject, bool)>();
        private static readonly Dictionary<int, int> _hexAim = new Dictionary<int, int>();   // tile -> bots coming down on it
        private static float _hexFieldAt, _hexLogAt;
        private static int[] _hexLayerFresh = new int[0], _hexLayerBeans = new int[0];
        private static int _hexLogs, _hexEventLogs, _hexJumps, _hexJumpFails, _hexHops, _hexLeaps, _hexLeapDives, _hexFallDives, _hexFalls;
        private static int _hexFlyLost, _hexFallLogs, _hexLanded, _hexMissed, _hexRescues, _hexGetUpLogs;
        private static readonly Dictionary<string, int> _hexCauses = new Dictionary<string, int>();

        public static void HexReset()
        {
            _hex.Clear(); _hexAim.Clear(); _hexFieldAt = 0f; _hexLogAt = 0f; _hexLogs = _hexEventLogs = 0;
            _hexJumps = _hexJumpFails = _hexHops = _hexLeaps = _hexLeapDives = _hexFallDives = _hexFalls = 0;
            _hexFlyLost = _hexFallLogs = _hexLanded = _hexMissed = _hexRescues = _hexGetUpLogs = 0; _hexCauses.Clear();
            Hex.Reset();
        }

        // Every 0.2 s for everyone: where all the beans are (bots and real players still in), which tile each is on (a bean
        // standing on a tile has touched it), and for every tile the two nearest beans counted in steps across fresh tiles.
        private static readonly Queue<int> _hexQ = new Queue<int>();
        private static void HexField(float now)
        {
            if (now < _hexFieldAt) return;
            _hexFieldAt = now + 0.2f;
            _hexBeans.Clear();
            foreach (var o in _bots.Values)
            {
                if (o.Agent == null || !Round.IsPlayingNetId(o.NetId)) continue;
                Vector3 q; try { q = o.Agent.transform.position; } catch { continue; }
                AddBean(o.NetId, q);
            }
            try { Players.RealPlayersEx(_hexReal); } catch { _hexReal.Clear(); }
            foreach (var (id, q, _, _) in _hexReal) if (Round.IsPlayingNetId(id)) AddBean(id, q);
            _hexAim.Clear();
            foreach (var kv in _hex)
                if (kv.Value.Land >= 0 && Round.IsPlayingNetId(kv.Key)) { _hexAim.TryGetValue(kv.Value.Land, out int n); _hexAim[kv.Value.Land] = n + 1; }

            if (_hexLayerFresh.Length != Hex.LayerY.Count) { _hexLayerFresh = new int[Hex.LayerY.Count]; _hexLayerBeans = new int[Hex.LayerY.Count]; }
            Array.Clear(_hexLayerFresh, 0, _hexLayerFresh.Length); Array.Clear(_hexLayerBeans, 0, _hexLayerBeans.Length);
            foreach (var t in Hex.Tiles) { t.D1 = t.D2 = int.MaxValue; t.Id1 = t.Id2 = 0; if (t.Fresh) _hexLayerFresh[t.Layer]++; }
            foreach (var bn in _hexBeans) if (bn.layer >= 0) _hexLayerBeans[bn.layer]++;
            // one walk from every bean at once; a tile keeps its two nearest (different) beans
            _hexQ.Clear();
            foreach (var (id, _, _, tile) in _hexBeans)
                if (tile >= 0) { var t = Hex.Tiles[tile]; if (Offer(t, 0, id)) _hexQ.Enqueue(tile); }
            while (_hexQ.Count > 0)
            {
                int k = _hexQ.Dequeue(); var t = Hex.Tiles[k];
                for (int pass = 0; pass < 2; pass++)
                {
                    int d = pass == 0 ? t.D1 : t.D2; uint id = pass == 0 ? t.Id1 : t.Id2;
                    if (d == int.MaxValue || d >= 12) continue;
                    foreach (int n in t.Nb)
                    {
                        var u = Hex.Tiles[n];
                        if (!u.Fresh) continue;
                        if (Offer(u, d + 1, id)) _hexQ.Enqueue(n);
                    }
                }
            }

            void AddBean(uint id, Vector3 q)
            {
                int L = Hex.LayerAt(q), tile = L >= 0 ? Hex.TileAt(L, q) : -1;
                // standing on it (feet on the top), in case the floor controller's word didn't reach us
                if (tile >= 0 && q.y < Hex.Tiles[tile].C.y + 0.6f && Hex.HD(q, Hex.Tiles[tile].C) < Hex.Tiles[tile].R + 0.3f) Hex.TouchedTile(tile, false);
                _hexBeans.Add((id, q, L, tile));
            }
            bool Offer(Hex.Tile t, int d, uint id)
            {
                if (id == t.Id1) { if (d < t.D1) { t.D1 = d; return true; } return false; }
                if (id == t.Id2) { if (d < t.D2) { t.D2 = d; if (t.D2 < t.D1) { (t.D1, t.D2) = (t.D2, t.D1); (t.Id1, t.Id2) = (t.Id2, t.Id1); } return true; } return false; }
                if (d < t.D1) { t.D2 = t.D1; t.Id2 = t.Id1; t.D1 = d; t.Id1 = id; return true; }
                if (d < t.D2) { t.D2 = d; t.Id2 = id; return true; }
                return false;
            }
        }
        // how far the nearest other bean is from a tile (steps)
        private static int HexOther(Hex.Tile t, uint self) => t.Id1 != self ? t.D1 : t.D2;

        // from a tile (just stepped on), not going back over 'from': the fresh tiles we'd get to first (mine), and all the
        // fresh tiles we can still walk to (room), up to a limit
        private static readonly Queue<(int k, int d)> _hexQ2 = new Queue<(int, int)>();
        private static readonly HashSet<int> _hexSeen = new HashSet<int>();
        private static void HexRoom(int start, int from, uint self, out int mine, out int room, int cap = 120)
        {
            mine = 0; room = 0;
            _hexQ2.Clear(); _hexSeen.Clear();
            _hexQ2.Enqueue((start, 1)); _hexSeen.Add(start); if (from >= 0) _hexSeen.Add(from);
            while (_hexQ2.Count > 0 && room < cap)
            {
                var (k, d) = _hexQ2.Dequeue(); var t = Hex.Tiles[k];
                room++;
                if (d < HexOther(t, self)) mine++;
                foreach (int n in t.Nb) if (!_hexSeen.Contains(n) && Hex.Tiles[n].Fresh) { _hexSeen.Add(n); _hexQ2.Enqueue((n, d + 1)); }
            }
        }
        // another bean within r of us on this layer, or in the air over it (coming down on it)
        private static bool HexBeansNear(uint me, Hex.Tile cur, Vector3 p, float r)
        {
            float top = Hex.LayerY[cur.Layer];
            foreach (var (id, q, _, tile) in _hexBeans)
            {
                if (id == me) continue;
                bool onIt = q.y > top - 1.5f && q.y < top + 4f, over = tile < 0 && q.y >= top + 4f && q.y < top + 25f;
                if ((onIt || over) && Hex.HD(q, p) < r) return true;
            }
            return false;
        }
        private static int HexFreshNb(int k, int except)
        {
            int n = 0; foreach (int o in Hex.Tiles[k].Nb) if (o != except && Hex.Tiles[o].Fresh) n++;
            return n;
        }

        // in the air for tl more seconds, going u0 m/s that way now: how far that way we can still get, stick held (it takes
        // a moment to get up to speed), and with a dive now
        private static float HexSteerReach(float u0, float tl)
        {
            float ta = Mathf.Clamp((HexRun - u0) / HexAccel, 0f, tl);
            return u0 * ta + 0.5f * HexAccel * ta * ta + HexRun * (tl - ta);
        }
        private static float HexDiveReach(float tl) => HexDiveV * Math.Max(0f, tl - 0.05f);
        // seconds until we're back down at height y, going up at vy now
        private static float HexTimeDown(float py, float vy, float y)
        {
            float disc = vy * vy + 2f * HexG * Math.Max(py - y, 0f);
            return Math.Max((vy + MathF.Sqrt(disc)) / HexG, 0.06f);
        }

        // press jump and keep it pressed until we're off the ground (just after a landing the game won't jump for a moment,
        // landingJumpDelay, and one 0.15 s press then could miss it, 22 Nov)
        private static void HexJump(Bot b, HexState s, Vector3 p, float now, int to, int kind)
        {
            s.WantJumpUntil = now + 0.5f; s.JumpY = p.y; s.TookOffAt = -1f; s.PressSince = -1f;
            s.FlyTo = to; s.FlyKind = kind; s.Dived = false;
            _hexJumps++; if (kind == 1) _hexHops++; else if (kind == 2) _hexLeaps++;
        }

        private static void HexThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            Vector3 move = Vector3.zero;
            Hex.Gather();
            if (!Hex.Ready || !Round.Running || now < Round.GoTime) { Apply(); return; }
            Hex.UpdateStates(now);
            HexField(now);
            HexSummary(now);
            Vector3 p = b.Agent.transform.position;
            if (!_hex.TryGetValue(b.NetId, out var s))
            {
                double r = _rng.NextDouble();
                var (hp, hn) = TierMix(0.3f, 0.12f);     // (the offline Play menu's difficulty)
                int sk = r < hp ? 0 : r < 1.0 - hn ? 1 : 2;
                _hex[b.NetId] = s = new HexState
                {
                    Skill = sk,
                    Think = sk == 0 ? 0.15f : sk == 1 ? 0.22f : 0.35f,
                    React = sk == 0 ? 0.02f : sk == 1 ? 0.06f : 0.12f,
                    Mistake = Mathf.Min(0.9f, Mistakes(sk == 0 ? 0.03f : sk == 1 ? 0.12f : 0.35f)),
                    GrabEvery = 1.2f + (float)_rng.NextDouble() * 1.5f,
                };
                s.NextThink = now + (float)_rng.NextDouble() * 0.3f;
            }
            bool grounded = true, stunned = false, canJump = true; Vector3 vel = Vector3.zero;
            try { grounded = b.Fgcc.IsTouchingGround; stunned = b.Fgcc.IsStunned; var rb = b.Fgcc.RigidBody; if (rb != null) vel = rb.velocity; } catch { }
            try { canJump = b.Fgcc.CanJump; } catch { }
            Vector3 hv = vel; hv.y = 0f;

            int L = Hex.LayerAt(p), tile = L >= 0 ? Hex.TileAt(L, p) : -1;
            if (tile < 0 && grounded && L >= 0) tile = Hex.Revive(L, p);
            float hOver = tile >= 0 ? p.y - Hex.Tiles[tile].C.y : 99f;

            // a jump asked for: hold it until we're off the ground
            if (s.WantJumpUntil > 0f)
            {
                if (!grounded && (vel.y > 2f || p.y > s.JumpY + 0.3f)) { s.WantJumpUntil = 0f; s.TookOffAt = now; b.JumpUntil = now; }
                else if (now >= s.WantJumpUntil || (!grounded && p.y < s.JumpY - 0.4f && vel.y < -1f))
                {
                    s.WantJumpUntil = 0f; s.FlyTo = -1; b.JumpUntil = now; _hexJumpFails++; s.Cause = "a jump that never happened";
                    HexEvent(b, s, $"jump didn't happen in 0.5 s ({(grounded ? "on the ground" : "not on the ground")}{(stunned ? ", stunned" : "")}{(canJump ? "" : ", game said it couldn't jump")})");
                }
                // pressed only while the game would take it (it won't for a moment after a landing), and let go and pressed
                // again every 0.12 s in case a press held through a landing doesn't count
                else if (!canJump) { b.JumpUntil = now; s.PressSince = -1f; }
                else
                {
                    if (s.PressSince < 0f) s.PressSince = now;
                    if (now - s.PressSince > 0.12f) { b.JumpUntil = now; s.PressSince = -1f; }
                    else b.JumpUntil = now + 0.05f;
                }
            }
            // on the floor: the game says so, or feet just on a tile and not going up or down much (running flat out a bean
            // skips over the seams)
            bool onFloor = tile >= 0 && hOver > -0.6f &&
                           (grounded ? hOver < 1.5f : hOver < 0.5f && Math.Abs(vel.y) < 3f && s.WantJumpUntil <= 0f && s.TookOffAt < 0f);
            // (a jump asked for and not off yet: still on the tile, keep running at it)
            if (!onFloor && s.WantJumpUntil > 0f && tile >= 0 && hOver > -0.6f && hOver < 1.5f) onFloor = true;

            // 1. a hop or a leap in the air: steer it down onto the tile it's for
            if (s.FlyTo >= 0 && s.TookOffAt > 0f)
            {
                var t = Hex.Tiles[s.FlyTo];
                if ((grounded || onFloor) && now - s.TookOffAt > 0.12f) { s.FlyTo = -1; s.TookOffAt = -1f; }        // down
                else if (t.Gone || (p.y < t.C.y - 0.5f && vel.y < 0f) || now - s.TookOffAt > 2f ||
                         t.FallAt < now + HexTimeDown(p.y, vel.y, t.C.y) + 0.1f)
                {
                    // it won't be there: pick again (below)
                    if (_hexFallLogs++ < 40) Hex.Log($"[hex] bot {b.NetId}: {(s.FlyKind == 2 ? "leap" : "hop")} to tile {t.Idx} lost it in the air ({(t.Gone ? "gone" : float.IsNaN(t.TouchedAt) ? "?" : $"touched {s.TookOffAt - t.TouchedAt:+0.00;-0.00} s from take-off")}, {Hex.HD(p, t.C):0.0} m to go, {p.y - t.C.y:+0.0;-0.0} m over it)");
                    s.FlyTo = -1; s.TookOffAt = -1f; _hexFlyLost++; s.Cause = s.FlyKind == 2 ? "a leap that lost its tile" : "a hop that lost its tile";
                }
                else
                {
                    move = HexAirSteer(b, s, t, p, vel, now);
                    SetMode(s, s.FlyKind == 2 ? "leap" : s.Mode, b, p, now);
                    Apply(); return;
                }
            }

            // 2. in the air with nothing planned (falling, a missed jump, knocked off): the best tile below we can still get
            // to; steer for the speed that comes down on it, dive when steering alone won't get there
            if (!onFloor)
            {
                if (s.WantJumpUntil > 0f && !grounded) { s.WantJumpUntil = 0f; b.JumpUntil = now; }      // (went off the edge before it jumped)
                s.FlyTo = -1; s.TookOffAt = -1f;
                // standing on a tile that's going down (the game says we're on the ground, we're under its top): jump off it
                // onto one still up next to it (1st try: rode them down, the brain thought it was falling)
                if (grounded && s.Layer >= 0 && p.y < Hex.LayerY[s.Layer] - 0.1f && p.y > Hex.LayerY[s.Layer] - 1.6f && s.LastOnTile >= 0)
                {
                    int to = -1; float bs = float.MinValue;
                    foreach (int n in Hex.Tiles[s.LastOnTile].Nb)
                    {
                        var t = Hex.Tiles[n];
                        if (t.Gone || t.FallAt < now + 1f) continue;
                        HexRoom(n, s.LastOnTile, b.NetId, out int mine, out int room, 40);
                        float sc = mine + room * 0.3f - Hex.HD(t.C, p) * 0.5f;
                        if (sc > bs) { bs = sc; to = n; }
                    }
                    if (to >= 0)
                    {
                        Vector3 tt = Hex.Tiles[to].C - p; tt.y = 0f;
                        move = tt.sqrMagnitude > 0.01f ? tt.normalized : Vector3.zero;
                        if (s.WantJumpUntil <= 0f) { HexJump(b, s, p, now, to, 1); _hexRescues++; }
                        Apply(); return;
                    }
                }
                // the layer we'll come down on: the first whose top is under our feet (still ours while we're above it)
                int below = Hex.LayerBelow(p.y + 1.5f);
                if (below >= 0)
                {
                    float tl = HexTimeDown(p.y, vel.y, Hex.LayerY[below]);
                    bool newFall = s.Mode != "falling" && s.Mode != "air";
                    if (newFall)
                    {
                        s.FallDived = false; s.FallCounted = false; s.FallT0 = now; s.FallLayer = below; s.FallD0 = -1f;
                        if (s.Cause == null)
                            s.Cause = s.Drop || s.LastMode == "drop" ? "dropped on purpose (no room left)" :
                                      s.LastOnTile >= 0 && (Hex.Tiles[s.LastOnTile].Gone || Hex.Tiles[s.LastOnTile].FallAt < now + 0.15f) ? $"its tile went ({s.LastMode}{(stunned ? ", stunned" : "")})" :
                                      $"off an edge ({s.LastMode})";
                    }
                    if (!s.FallCounted && s.Layer >= 0 && below != s.Layer)
                    {
                        s.FallCounted = true; _hexFalls++;
                        string c = s.Cause ?? "?"; _hexCauses.TryGetValue(c, out int nc); _hexCauses[c] = nc + 1;
                    }
                    else if (s.FallT0 > 0f && below != s.FallLayer)
                    {
                        // went past the layer it was coming down on: a hole (over our own layer, the fall's already counted)
                        if (s.FallLayer != s.Layer)
                        {
                            _hexMissed++;
                            if (_hexFallLogs++ < 40) Hex.Log($"[hex] bot {b.NetId}: missed layer {s.FallLayer + 1} (the tile it went for was {s.FallD0:0.0} m away at the start, {(s.FallDived ? "dived" : "no dive")}), on to layer {below + 1}");
                            string c = "went through a hole"; _hexCauses.TryGetValue(c, out int nc); _hexCauses[c] = nc + 1;
                        }
                        s.FallT0 = now; s.FallLayer = below; s.FallD0 = -1f; s.FallDived = false; s.Land = -1;
                    }
                    var lt = s.Land >= 0 ? Hex.Tiles[s.Land] : null;
                    if (lt == null || lt.Layer != below || lt.Gone || lt.FallAt < now + tl + 0.3f || now >= s.NextThink)
                    {
                        s.NextThink = now + s.Think;
                        HexPickLanding(b, s, p, hv, below, tl, now);
                    }
                    if (s.Land >= 0)
                    {
                        var t = Hex.Tiles[s.Land];
                        Vector3 to = t.C - p; to.y = 0f; float d = to.magnitude, need = Math.Max(0f, d - t.R * 0.6f);
                        if (s.FallD0 < 0f) s.FallD0 = d;
                        Vector3 needV = to / tl;
                        move = Vector3.ClampMagnitude((needV + (needV - hv) * 1.5f) / HexRun, 1f);
                        // A dive only when no tile at all can be had by steering: landing from one, the bean lies there for the
                        // landing animation and the tile goes from under it (1st try, 22 Nov: 129 dives onto the layers, most
                        // of them straight through the next one). And not near the end, it's no help there.
                        if (!s.FallDived && s.LandNeedsDive && tl > 0.45f && need > 0.5f && now - s.LandSince > 0.12f && (hv.magnitude < 2f || Vector3.Angle(hv, to) < 35f))
                        {
                            float u0 = d > 0.01f ? Vector3.Dot(hv, to / d) : 0f;
                            // steering won't make it, and a dive now doesn't sail past the middle of it (else wait for it)
                            if (HexSteerReach(u0, tl) < need && HexDiveReach(tl) <= d + t.R * 0.5f)
                            {
                                b.DiveUntil = now + 0.15f; s.FallDived = true; _hexFallDives++;
                                HexEvent(b, s, $"dives for a tile {d:0.0} m away on layer {below + 1} ({tl:0.00} s from landing)");
                            }
                        }
                    }
                    SetMode(s, below != s.Layer ? "falling" : "air", b, p, now);
                }
                s.Tile = -1; s.Leap = s.Hop = s.Drop = s.Stone = false;
                Apply();
                return;
            }

            // 3. on a tile
            bool newTile = tile != s.Tile;
            if (newTile)
            {
                if (s.FallT0 > 0f)
                {
                    _hexLanded++;
                    float off = s.Land >= 0 ? Hex.HD(p, Hex.Tiles[s.Land].C) : -1f;
                    if (_hexFallLogs++ < 40) Hex.Log($"[hex] bot {b.NetId}: down on layer {L + 1} after {now - s.FallT0:0.00} s, {(off < 0f ? "nothing picked" : $"{off:0.0} m from the middle of the tile it went for ({(s.Land == tile ? "on it" : "a different one")})")}, {(s.FallDived ? "dived" : "no dive")}, it was {s.FallD0:0.0} m off at the start");
                    if (s.FallDived) s.DiveLandAt = now;
                    s.FallT0 = -1f;
                }
                if (s.Dived) { s.DiveLandAt = now; s.Dived = false; }
                s.Cause = null;
                s.Tile = tile; s.Layer = L; s.TileSince = now;
                s.Leap = s.Drop = s.Stone = false; s.Land = -1;
                if (s.Next == tile) s.Next = -1;
            }
            s.Land = -1;
            var cur = Hex.Tiles[tile];
            s.LastOnTile = tile; s.LastOnTileAt = now; s.LastMode = s.Mode;
            // (how long a dive landing keeps a bean down: evidence for the dive rules)
            if (s.DiveLandAt > 0f && canJump && grounded)
            {
                if (_hexGetUpLogs++ < 12) Hex.Log($"[hex] bot {b.NetId}: up again {now - s.DiveLandAt:0.00} s after a dive landing ({left0(cur, now)} left on its tile)");
                s.DiveLandAt = -1f;
            }

            // decide: straight away on a new tile (no standing about after a landing), and a few times a second
            if (newTile || (now >= s.NextThink && s.WantJumpUntil <= 0f))
            {
                bool wasHop = s.Hop;
                s.NextThink = now + s.Think * (0.8f + 0.4f * (float)_rng.NextDouble());
                HexDecide(b, s, cur, p, now);
                // how long before our tile goes we hop off it (a little different every tile)
                // (before it starts going down: pros 0.08-0.14 s, amateurs 0.12-0.22 s)
                if (s.Hop && (newTile || !wasHop)) s.Lead = (s.Skill == 0 ? 0.08f : 0.12f) + (float)_rng.NextDouble() * (s.Skill == 0 ? 0.06f : 0.10f);
            }

            // do it
            float left = cur.FallAt - now;                                   // (the tile we're on)
            if (s.Leap && s.Next >= 0)
            {
                // a jump (and a dive if it's coming down short) over the missing tile: run at it, jump near the edge
                var t = Hex.Tiles[s.Next];
                Vector3 to = t.C - p; to.y = 0f;
                Vector3 dir = to.sqrMagnitude > 0.01f ? to.normalized : Vector3.forward;
                move = dir;
                float outM = Vector3.Dot(p - cur.C, dir);
                if (s.WantJumpUntil <= 0f && (outM > cur.R - 1.1f || left < 0.3f))
                {
                    HexJump(b, s, p, now, s.Next, 2);
                    HexEvent(b, s, $"jumps {Hex.HD(t.C, p):0.0} m over a gap at {hv.magnitude:0.0} m/s ({HexFreshNb(s.Next, -1)} fresh round the tile it's for)");
                }
            }
            else if (s.Drop)
            {
                // off the edge, over the patch we want below
                Vector3 to = s.Aim - p; to.y = 0f;
                if (to.sqrMagnitude > 0.01f) move = to.normalized;
            }
            else if (s.Next >= 0)
            {
                var t = Hex.Tiles[s.Next];
                Vector3 to = t.C - p; to.y = 0f; float d = to.magnitude;
                Vector3 dir = d > 0.01f ? to / d : Vector3.forward;
                if (s.Hop)
                {
                    // Saving: land, stand on the tile until just before it goes, then hop onto the next one (22 Nov:
                    // land, wait till a few milliseconds before the tile disappears, then jump to another;
                    // the 2nd test hopped again after 0.2 s, burned through the layers and looked like spam). The tile goes
                    // 1 s after it was first touched (heard from the floor controller; if that hasn't come yet, when we got
                    // on it). Waiting ~1.2 m short of the line to the next tile, braced against being pushed over it.
                    Vector3 nAB = t.C - cur.C; nAB.y = 0f; nAB = nAB.sqrMagnitude > 0.01f ? nAB.normalized : dir;
                    float toLine = Vector3.Dot((cur.C + t.C) * 0.5f - p, nAB);          // how far to the line between them
                    float goesAt = Math.Min(cur.FallAt, s.TileSince + Math.Min(cur.Delay, Hex.SinkDelay));
                    bool go = now >= goesAt - s.Lead;
                    // (2nd test: pressing on at the next tile while the game wasn't taking the jump yet, the bean touched it
                    // just before take-off, and it went just as the bean came down on it: not within 0.9 m of the line)
                    if (s.WantJumpUntil > 0f) move = toLine > 0.9f ? dir : Vector3.zero;
                    else if (go)
                    {
                        if (!t.Fresh) { HexDecide(b, s, cur, p, now); }           // (it went while we stood here: another)
                        else { move = toLine > 0.9f ? dir : Vector3.zero; HexJump(b, s, p, now, s.Next, 1); }
                    }
                    else
                    {
                        Vector3 aim = cur.C + nAB * Math.Min(0.8f, cur.R - 1.1f), ta = aim - p; ta.y = 0f;
                        move = Vector3.ClampMagnitude(ta * 2.5f, 4f) / HexRun;
                    }
                }
                else
                {
                    move = dir;
                    // running: a hop now and then across tile boundaries (noobs do), the others don't waste time
                    if (s.Skill == 2 && s.WantJumpUntil <= 0f && !s.Stone && _rng.NextDouble() < 0.0015) HexJump(b, s, p, now, s.Next, 1);
                }
            }
            else
            {
                // nowhere picked (yet): stay off the edges of our tile
                Vector3 tc = cur.C - p; tc.y = 0f;
                if (tc.magnitude > 1.2f) move = tc.normalized * 0.6f;
            }

            // a tap grab on someone in reach (fighting for room only)
            if (s.Mode == "fight") HexGrab(b, s, p, now);
            TickGrab(b, tasks, p, now, ref move, false);
            if (stunned) move = Vector3.zero;
            Apply();

            void Apply()
            {
                if (move.sqrMagnitude > 1f) move.Normalize();
                if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
                if (jump != null) jump.isRequested = now < b.JumpUntil;
                if (dive != null) dive.isRequested = now < b.DiveUntil;
            }
        }

        private static string left0(Hex.Tile t, float now) => float.IsInfinity(t.FallAt) ? "all its time" : $"{t.FallAt - now:0.00} s";

        // in the air on a hop or a leap: the stick that comes down on the tile
        private static Vector3 HexAirSteer(Bot b, HexState s, Hex.Tile t, Vector3 p, Vector3 vel, float now)
        {
            Vector3 hv = vel; hv.y = 0f;
            Vector3 to = t.C - p; to.y = 0f; float d = to.magnitude;
            float tl = HexTimeDown(p.y, vel.y, t.C.y);
            Vector3 need = to / tl;
            if (s.FlyKind == 2 && d > t.R)
            {
                // still over the gap: hold on forward (braking in the air drops a bean short, Tail Tag 26 Oct), take out only
                // the drift sideways; dive near the top if it's coming down short of the middle
                Vector3 fwd = d > 0.01f ? to / d : Vector3.forward;
                Vector3 corr = need - hv, side = corr - fwd * Vector3.Dot(corr, fwd);
                if (!s.Dived && (vel.y < 1.5f || now - s.TookOffAt > 0.35f) && HexSteerReach(Vector3.Dot(hv, fwd), tl) < d - t.R + 0.6f)
                {
                    b.DiveUntil = now + 0.15f; s.Dived = true; _hexLeapDives++;
                }
                return (fwd + Vector3.ClampMagnitude(side / 6f, 0.8f)).normalized;
            }
            // (a bit more than the speed that's needed: the bean only gets up to what the stick asks for slowly in the air)
            return Vector3.ClampMagnitude((need + (need - hv) * 1.5f) / HexRun, 1f);
        }

        // falling: the tile to come down on. Somewhere we can get to (steering, or with a dive: a dive costs getting up
        // again), a big patch that's ours, near, not one other bots are already coming down on
        private static void HexPickLanding(Bot b, HexState s, Vector3 p, Vector3 hv, int layer, float tl, float now)
        {
            float diveR = s.FallDived ? 0f : HexDiveReach(tl);
            float r = Math.Max(diveR, HexRun * tl) + 3f;
            int best = -1, nearest = -1; float bestScore = float.MinValue, nearD = float.MaxValue;
            foreach (int k in Hex.Near(layer, p, r))
            {
                var t = Hex.Tiles[k];
                if (t.Gone || t.FallAt < now + tl + 0.35f) continue;
                Vector3 to = t.C - p; to.y = 0f; float d = to.magnitude, need = Math.Max(0f, d - t.R * 0.6f);
                if (d < nearD) { nearD = d; nearest = k; }
                float u0 = d > 0.01f ? Vector3.Dot(hv, to / d) : 0f;
                bool steer = need <= HexSteerReach(u0, tl) * 0.9f, diveOk = !steer && need <= diveR - 0.3f;
                if (!steer && !diveOk) continue;
                HexRoom(k, -1, b.NetId, out int mine, out int room, 40);
                _hexAim.TryGetValue(k, out int aim); if (s.Land == k) aim--;
                float score = mine * 1.5f + room * 0.3f - d * 0.25f - (diveOk ? 40f : 0f) - (t.Fresh ? 0f : 6f) - aim * 3f;
                if (_rng.NextDouble() < s.Mistake) score += (float)_rng.NextDouble() * 8f;
                if (score > bestScore) { bestScore = score; best = k; s.LandNeedsDive = diveOk; }
            }
            if (best < 0) { best = nearest; s.LandNeedsDive = true; }       // nothing in reach: the nearest, and hope
            if (best != s.Land) { s.Land = best; s.LandSince = now; }
        }

        private static void HexDecide(Bot b, HexState s, Hex.Tile cur, Vector3 p, float now)
        {
            uint me = b.NetId;
            int nearOther = HexOther(cur, me);                               // steps to the nearest other bean
            int roomNow = 0, freshNb = 0;
            foreach (int n in cur.Nb) if (Hex.Tiles[n].Fresh) freshNb++;
            // the room we have (all fresh tiles reachable from here)
            {
                HexRoom(cur.Idx, -1, me, out _, out roomNow);
                if (cur.Fresh) roomNow--;                                    // (not counting our own tile)
                s.Room = roomNow;
            }
            // keep the step we're making unless it went
            if (s.Next >= 0 && !s.Leap)
            {
                var nt = Hex.Tiles[s.Next];
                if (s.Stone ? nt.Gone || nt.FallAt < now + 0.3f : !nt.Fresh) { s.Next = -1; s.Stone = false; }
            }

            // a jump over a gap lined up: keep it while the tile it's for is still fresh
            if (s.Leap) { if (s.Next >= 0 && Hex.Tiles[s.Next].Fresh) return; s.Leap = false; s.Next = -1; }
            // nothing fresh next to us
            if (freshNb == 0)
            {
                if (s.Stone && s.Next >= 0) return;
                // across a touched tile that's still up (someone just went that way) to fresh ones beyond it
                int stone = -1; float stoneS = float.MinValue;
                foreach (int n in cur.Nb)
                {
                    var t = Hex.Tiles[n];
                    if (t.Gone || t.FallAt - now < 0.25f + Hex.HD(t.C, p) / HexRun) continue;
                    foreach (int m in t.Nb)
                    {
                        if (m == cur.Idx || !Hex.Tiles[m].Fresh) continue;
                        HexRoom(m, n, me, out int mine, out int room);
                        float sc = mine * 1.5f + Math.Min(room, 40) * 0.3f;
                        if (sc > stoneS) { stoneS = sc; stone = n; }
                    }
                }
                if (stone >= 0 && stoneS > 1f)
                {
                    s.Next = stone; s.Stone = true; s.Hop = s.Leap = s.Drop = false;
                    SetMode(s, "run", b, p, now);
                    return;
                }
                // a jump (and a dive) over a missing tile to a fresh patch
                int best = -1; float bestScore = float.MinValue;
                foreach (int k in cur.Far)
                {
                    var t = Hex.Tiles[k];
                    if (!t.Fresh) continue;
                    // (from ~1 m inside our edge to its near edge: up to ~8.3 m, a running jump and a dive)
                    if (Hex.HD(t.C, cur.C) - cur.R - t.R + 1.1f > 8.3f) continue;
                    HexRoom(k, cur.Idx, me, out int mine, out int room);
                    float score = mine * 1.5f + Math.Min(room, 40) * 0.3f - Hex.HD(t.C, p) * 0.2f;
                    if (score > bestScore) { bestScore = score; best = k; }
                }
                // a noob doesn't think of it half the time
                if (best >= 0 && bestScore > 1f && !(s.Skill == 2 && _rng.NextDouble() < 0.5))
                {
                    s.Next = best; s.Leap = true; s.Hop = false; s.Drop = false;
                    SetMode(s, "leap", b, p, now);
                    return;
                }
                if (!s.Drop) HexPlanDrop(b, s, cur, p, now);
                SetMode(s, "drop", b, p, now);
                return;
            }
            s.Drop = false; s.Stone = false;

            // Score each fresh step: the room it leaves us (all of it, and the part we'd get to first), and how many fresh
            // tiles it touches (fewest first when saving: eats the patch from the outside in)
            // (in and out of saving at different distances: at the edge of it, flipping every think between standing to
            // save and running looked like twitching and hopping about with beans around, 22 Nov)
            // Saving only when really on our own (with others around they should run, not hop from tile to tile, least of
            // all on the first layer, with the fewest tiles and the most players): far
            // from everyone counted in steps, nobody close by on this layer or in the air over it (at the start
            // they all come down at once and the steps only count beans already standing on a tile), and not a layer
            // that's crowded for its tiles (fewer than 10 fresh tiles a bean).
            int L = cur.Layer;
            bool crowdedLayer = L < _hexLayerBeans.Length && _hexLayerBeans[L] >= 4 && _hexLayerFresh[L] < _hexLayerBeans[L] * 10;
            bool alone = (s.Hop ? nearOther >= 3 : nearOther >= 5) && roomNow >= 6 && !crowdedLayer && !HexBeansNear(me, cur, p, s.Hop ? 9f : 13f);
            bool crowded = nearOther <= 2;
            // saving and already lined up to hop to a tile that's still fine: keep it
            if (alone && s.Hop && s.Next >= 0 && Hex.Tiles[s.Next].Fresh && cur.Nb.Contains(s.Next)) return;
            int pick = -1; float bestS = float.MinValue;
            int bestMine = 0, bestRoom = 0;
            foreach (int n in cur.Nb)
            {
                var t = Hex.Tiles[n];
                if (!t.Fresh) continue;
                HexRoom(n, cur.Idx, me, out int mine, out int room);
                int fnb = HexFreshNb(n, cur.Idx);
                float sc;
                if (alone && s.Skill < 2)
                {
                    // saving: keep nearly all our room, then the fewest fresh neighbours, then the most territory
                    sc = (room >= roomNow - 2 ? 100f : 0f) - fnb * 3f + mine * 0.2f + room * 0.05f;
                }
                else
                {
                    // room fight: the most of it that's ours (cuts the others off), then the most room
                    sc = mine * 2f + Math.Min(room, 60) * 0.3f;
                    if (room <= 2 && roomNow > 4) sc -= 50f;                    // (not into a dead end)
                }
                if (_rng.NextDouble() < s.Mistake) sc += (float)_rng.NextDouble() * 40f;   // a worse pick now and then
                if (sc > bestS) { bestS = sc; pick = n; bestMine = mine; bestRoom = room; }
            }
            if (pick < 0) return;
            // (don't change our mind every tick while running at one: only for a clearly better step)
            if (s.Next >= 0 && s.Next != pick && !s.Hop && Hex.Tiles[s.Next].Fresh && cur.Nb.Contains(s.Next))
            {
                HexRoom(s.Next, cur.Idx, me, out int m0, out int r0);
                float sc0 = m0 * 2f + Math.Min(r0, 60) * 0.3f;
                if (!(alone && s.Skill < 2) && bestS < sc0 + 3f) pick = s.Next;
            }
            s.Next = pick; s.Leap = false;
            s.Hop = alone && s.Skill < 2;
            SetMode(s, s.Hop ? "save" : crowded ? "fight" : "run", b, p, now);
            if (_hexLogs < 60 && now - s.LastLog > 3f)
            {
                s.LastLog = now; _hexLogs++;
                Hex.Log($"[hex] bot {b.NetId} ({(s.Skill == 0 ? "pro" : s.Skill == 1 ? "amateur" : "noob")}) layer {cur.Layer + 1} tile {cur.Idx}: {s.Mode}, nearest other {(nearOther == int.MaxValue ? "none" : nearOther + " step(s)")}, room {roomNow}, next tile leaves {bestRoom} ({bestMine} ours)");
            }
        }

        // off the edge on purpose: over the best fresh patch on the layer below, through a gap next to us
        private static void HexPlanDrop(Bot b, HexState s, Hex.Tile cur, Vector3 p, float now)
        {
            int below = cur.Layer + 1 < Hex.LayerY.Count ? cur.Layer + 1 : -1;
            float sp = Hex.LayerSp[cur.Layer];
            Vector3 away = p - cur.C; away.y = 0f; if (away.sqrMagnitude < 0.01f) away = Vector3.forward;
            Vector3 bestAim = cur.C + away.normalized * sp; float bestScore = float.MinValue;
            if (below >= 0)
                foreach (int k in Hex.Near(below, cur.C, sp * 2.5f))
                {
                    var t = Hex.Tiles[k];
                    if (!t.Fresh) continue;
                    // through which gap: the direction of that tile from ours must be a hole on our layer
                    Vector3 d = t.C - cur.C; d.y = 0f;
                    if (d.sqrMagnitude < 0.01f) d = Vector3.forward;
                    Vector3 edge = cur.C + d.normalized * (cur.R + 1.5f);
                    if (Hex.TileAt(cur.Layer, edge) >= 0) continue;
                    HexRoom(k, -1, b.NetId, out int mine, out int room, 40);
                    float score = mine * 1.5f + room * 0.3f - d.magnitude * 0.2f;
                    if (score > bestScore) { bestScore = score; bestAim = t.C; }
                }
            s.Aim = bestAim; s.Drop = true; s.Next = -1; s.Hop = s.Leap = s.Stone = false;
            HexEvent(b, s, $"drops off layer {cur.Layer + 1} for a patch below" + (bestScore > float.MinValue ? $" (score {bestScore:0})" : " (nothing fresh below in reach)"));
        }

        // fighting for room: tap grab a bean in reach, more often when its tile is about to go
        private static void HexGrab(Bot b, HexState s, Vector3 p, float now)
        {
            if (now < s.NextGrabRoll || now < b.GrabUntil + 0.6f) return;
            s.NextGrabRoll = now + s.GrabEvery * (0.7f + 0.6f * (float)_rng.NextDouble());
            if (!NearestBean(b, p, GrabReach + 0.3f, out var go, out var at)) return;
            int L = Hex.LayerAt(at), t = L >= 0 ? Hex.TileAt(L, at) : -1;
            float theirLeft = t >= 0 ? Hex.Tiles[t].FallAt - now : 0f;
            double chance = theirLeft < 0.6f ? 0.8 : s.Skill == 0 ? 0.35 : s.Skill == 1 ? 0.25 : 0.15;
            if (_rng.NextDouble() >= chance) return;
            b.GrabGo = go; b.GrabAt = at; b.GrabUntil = now + 0.35f + (float)_rng.NextDouble() * 0.2f;
        }

        private static void SetMode(HexState s, string mode, Bot b, Vector3 p, float now)
        {
            if (s.Mode == mode) return;
            s.Was = s.Mode; s.Mode = mode; s.ModeSince = now;
        }
        private static void HexEvent(Bot b, HexState s, string what)
        {
            if (_hexEventLogs++ < 60) Hex.Log($"[hex] bot {b.NetId}: {what}");
        }

        // every 5 s: what the layers look like and what the bots are doing
        private static void HexSummary(float now)
        {
            if (!Hex.Ready || now < _hexLogAt) return;
            _hexLogAt = now + 5f;
            var sb = new System.Text.StringBuilder($"[hex] {now - Round.GoTime:0} s: ");
            for (int L = 0; L < Hex.LayerY.Count; L++)
            {
                int fresh = 0, ticking = 0, beans = 0;
                foreach (var t in Hex.Tiles) if (t.Layer == L) { if (t.Fresh) fresh++; else if (!t.Gone) ticking++; }
                foreach (var bn in _hexBeans) if (bn.layer == L) beans++;
                if (fresh + ticking + beans == 0) continue;
                sb.Append($"L{L + 1} {fresh} fresh{(ticking > 0 ? $"+{ticking} going" : "")}/{beans} bean(s)  ");
            }
            var modes = new Dictionary<string, int>();
            foreach (var st in _hex.Values) { modes.TryGetValue(st.Mode, out int n); modes[st.Mode] = n + 1; }
            sb.Append("| ");
            foreach (var kv in modes) sb.Append($"{kv.Key} {kv.Value} ");
            sb.Append($"| jumps {_hexJumps} ({_hexHops} hops, {_hexLeaps} leaps, {_hexJumpFails} never left the ground, {_hexFlyLost} lost their tile in the air), dives {_hexLeapDives} on leaps + {_hexFallDives} falling; {_hexFalls} fall(s): {_hexLanded} came down on a tile, {_hexMissed} went through a hole");
            if (_hexCauses.Count > 0)
            {
                sb.Append(" | down a layer from:");
                foreach (var kv in _hexCauses) sb.Append($" {kv.Key} {kv.Value},");
                sb.Length--;
            }
            if (_hexRescues > 0) sb.Append($" | {_hexRescues} jump(s) off a tile going down");
            sb.Append($" | tiles start going down {Hex.SinkDelay:0.00} s after a touch{(Hex.SinkSamples < 5 ? " (not measured yet)" : $" (measured {Hex.SinkRaw:0.00}, median of {Hex.SinkSamples})")}");
            sb.Append($" | touches {Hex.Touches} ({Hex.TouchesHeard} from the floor controllers{(Hex.TouchesUnmapped > 0 ? $", {Hex.TouchesUnmapped} we couldn't place" : "")})");
            Hex.Log(sb.ToString());
        }
    }
}
