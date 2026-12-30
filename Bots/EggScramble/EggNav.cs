// Egg Scramble: getting out of a nest, worked out from the nest itself.
//
// Why: the recorded player climbs (EggExits.cs) were patchy. Some nests only had a climb that started on top of the
// big block, so a bot on the pit floor headed for a point 2.8 m above it and pressed into the block's face forever
// (the pile-up "in the middle" of the nest). And no rule for when to jump with an egg worked, because nothing knew
// how high or how far a bean actually jumps.
//
// How: when the round starts, the server maps every nest. It looks straight down every 30 cm and keeps each surface a
// bean can stand on (room for a bean above it), several per spot where something overhangs. From that it works out,
// for every spot, the cheapest way out of the nest: walking, dropping down, or jumping up a step no higher than a
// bean can jump. Two versions: empty-handed, and carrying (steps cost a carrier more).
//
// A bot in a nest follows that. When the next move is a step up, it doesn't just hop where it stands: it picks a spot
// on that step with nobody in the way, lines up square to the step's face, backs off for a run-up, runs at it and
// jumps at the distance where the jump clears the top with the body AND the egg sticking out in front (the game
// really does give a carrier an extra collider for the egg: FallGuysCharacterController.AddCarryObjectPlayerColliders).
// That distance comes from the jump itself (how high and how fast beans jump, measured off the bots' own jumps), the
// bot's speed at that moment, and where that egg collider actually is. Every attempt is checked afterwards: made it,
// hit the step while still going up (jumped too late, too close), or hit it on the way down (too early). The jump
// point for that step height moves accordingly, for every bot, and is saved (UserData/EggScrambleClimb.txt), so they
// get better at it the more they play.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using MelonLoader;
using MelonLoader.Utils;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;

namespace KudoServer
{
    public static partial class Bots
    {
        // ---------------------------------------------------------------- the map of a nest

        private class NestMap
        {
            public Nest Nest; public float X0, Z0, Cell; public int W, D;
            public int[] First; public byte[] Count;                  // per cell: its surfaces (nodes), consecutive
            public readonly List<float> Build = new List<float>();
            public float[] H; public int[] CellOf;                     // per node: height, cell
            public int NextCell; public bool Ready, Failed; public float FieldApex, FieldCarryMax;
            public NavField ExitEmpty, ExitCarry;
            public float[] Pen;                                         // per node: extra cost (inside a hammer's sweep, EggHazards.cs)
            public readonly Dictionary<long, NavField> ToTarget = new Dictionary<long, NavField>();
        }
        // for every node: the cost of the rest of the way, the next node, and what kind of move that is (0 walk, 1 drop, 2 jump up)
        private class NavField { public float[] Dist; public int[] Next; public byte[] Kind; public float Made; }

        private static readonly Dictionary<int, NestMap> _navMaps = new Dictionary<int, NestMap>();
        private const float NavCell = 0.3f, NavPad = 3f, NavStep = 0.35f;
        private static readonly int[] NavDI = { 1, -1, 0, 0, 1, 1, -1, -1 }, NavDJ = { 0, 0, 1, -1, 1, -1, 1, -1 };
        private static readonly List<float> _navTmp = new List<float>();
        private static float _navNextFieldCheck;

        private static void NavReset()
        {
            _navMaps.Clear(); _navLanes.Clear(); _navLanesNext.Clear(); _navFrame = -1f; _navNextFieldCheck = 0f; _navBuildStep = -1f;
            _jumpLogs = 0; _climbLogs = 0; _navStatsAt = 0f; _carryColLogged = false; _physLogged = false; _navStuckLogs = 0; _navNoWayLogs = 0; _navAlignLogs = 0;
        }

        // A slice of the nest maps each physics step (about 3 ms), until they're all done (a second or two at round start,
        // while everyone's still in the middle).
        private static float _navBuildStep = -1f;
        private static void NavBuild()
        {
            if (_esNests.Count == 0 || Time.fixedTime == _navBuildStep) return;   // once per physics step, not once per bot
            _navBuildStep = Time.fixedTime;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var n in _esNests)
            {
                if (!_navMaps.TryGetValue(n.Team, out var m))
                {
                    m = new NestMap { Nest = n, Cell = NavCell, X0 = n.Box.min.x - NavPad, Z0 = n.Box.min.z - NavPad };
                    m.W = Mathf.CeilToInt((n.Box.size.x + 2f * NavPad) / NavCell);
                    m.D = Mathf.CeilToInt((n.Box.size.z + 2f * NavPad) / NavCell);
                    m.First = new int[m.W * m.D]; m.Count = new byte[m.W * m.D];
                    _navMaps[n.Team] = m;
                }
                if (m.Ready || m.Failed) continue;
                try
                {
                    while (m.NextCell < m.W * m.D)
                    {
                        NavScanCell(m, m.NextCell++);
                        if (sw.Elapsed.TotalMilliseconds > 4.0) return;
                    }
                    NavFinish(m);
                }
                catch (Exception e) { m.Failed = true; MelonLogger.Warning($"[nav] nest {n.Team}: couldn't map it ({e.Message}), bots use the old way out there"); }
                if (sw.Elapsed.TotalMilliseconds > 4.0) return;
            }
            // the jump got measured differently from what the maps assumed: work the ways out again
            float now = Time.realtimeSinceStartup;
            if (now >= _navNextFieldCheck)
            {
                _navNextFieldCheck = now + 10f;
                foreach (var m in _navMaps.Values)
                    if (m.Ready && m.H != null && (Math.Abs(JumpApex(0) - m.FieldApex) > 0.25f || Math.Abs(NavMaxClimb(true) - m.FieldCarryMax) > 0.15f))
                    {
                        MelonLogger.Msg($"[nav] nest {m.Nest.Team}: beans jump {JumpApex(0):0.00} m, highest step with an egg {NavMaxClimb(true):0.00} m " +
                                        $"(the map assumed {m.FieldApex:0.00} / {m.FieldCarryMax:0.00} m): working its ways out again");
                        NavMakeExitFields(m); m.ToTarget.Clear();
                    }
            }
        }

        private static bool NavIgnore(Collider c)
        {
            try { return Players.IsBean(c) || c.GetComponentInParent<CarryObject>() != null; }
            catch { return false; }
        }

        // a bean fits standing here (nothing solid from knee height to above its head)
        private static bool NavHeadroom(Vector3 at)
        {
            foreach (var c in Physics.OverlapCapsule(at + Vector3.up * 0.5f, at + Vector3.up * 1.4f, 0.28f, -1, QueryTriggerInteraction.Ignore))
                if (c != null && !NavIgnore(c)) return false;
            return true;
        }

        private static void NavScanCell(NestMap m, int c)
        {
            int i = c % m.W, j = c / m.W;
            float x = m.X0 + (i + 0.5f) * m.Cell, z = m.Z0 + (j + 0.5f) * m.Cell;
            float top = m.Nest.Center.y + 12f, len = top - (m.Nest.Box.min.y - 1f);
            _navTmp.Clear();
            foreach (var h in Physics.RaycastAll(new Vector3(x, top, z), Vector3.down, len, -1, QueryTriggerInteraction.Ignore))
            {
                var col = h.collider;
                if (col == null || h.normal.y < 0.6f || NavIgnore(col)) continue;
                float y = h.point.y;
                bool dup = false;
                foreach (float e in _navTmp) if (Math.Abs(e - y) < 0.25f) { dup = true; break; }
                if (dup || !NavHeadroom(new Vector3(x, y, z))) continue;
                _navTmp.Add(y);
            }
            _navTmp.Sort();
            int cnt = Math.Min(_navTmp.Count, 4);
            m.First[c] = m.Build.Count; m.Count[c] = (byte)cnt;
            for (int k = _navTmp.Count - cnt; k < _navTmp.Count; k++) m.Build.Add(_navTmp[k]);
        }

        private static void NavFinish(NestMap m)
        {
            m.H = m.Build.ToArray(); m.Build.Clear();
            m.CellOf = new int[m.H.Length];
            for (int c = 0; c < m.W * m.D; c++) for (int k = 0; k < m.Count[c]; k++) m.CellOf[m.First[c] + k] = c;
            NavMakeExitFields(m);
            m.Ready = true;
            NavLogMap(m);
        }

        private static void NavMakeExitFields(NestMap m)
        {
            // out = anywhere a bean can stand past the nest's edge
            var exits = new List<int>();
            for (int a = 0; a < m.H.Length; a++) if (!InBoxXZ(m.Nest.Box, NavPos(m, a), 0.8f)) exits.Add(a);
            m.Pen = new float[m.H.Length];
            for (int a = 0; a < m.H.Length; a++) m.Pen[a] = HazardPenaltyAt(NavPos(m, a));
            m.ExitEmpty = NavDijkstra(m, exits, false);
            m.ExitCarry = NavDijkstra(m, exits, true);
            m.FieldApex = JumpApex(0); m.FieldCarryMax = NavMaxClimb(true);
        }

        private static Vector3 NavPos(NestMap m, int a)
        {
            int c = m.CellOf[a];
            return new Vector3(m.X0 + (c % m.W + 0.5f) * m.Cell, m.H[a], m.Z0 + (c / m.W + 0.5f) * m.Cell);
        }

        // the highest step a bean can jump up (with a margin). With an egg: the highest one where the jump clears it with
        // both the body and the egg in front, at carrying speed, with some room to spare on when to jump.
        private static float _navR = 0.5f, _navFront = 1.1f, _navEggBottom = 0.45f, _navEggHalf = 0.72f, _navCarrySpeed = 5f, _navRunSpeed = 7f;
        private static float NavMaxClimb(bool carry)
        {
            // (never under 1.6 m: players jump the nests' 1.3 and 1.5 m steps all the time, with or without an egg; a
            // model that says otherwise is wrong, and it left the map with no way out at all, bots walking into the net)
            // Same limit with or without an egg: they're the same steps, and carriers climb them fine (21 of 23 in a
            // test). A separate "with an egg" limit worked out from the egg's size came to 1.50 m one round, under the
            // 1.51 m block step: no way out with an egg, carriers wandered with the old way out, empty-handed ones were fine.
            return Mathf.Clamp(Math.Max(JumpApex(0), JumpApex(1)) - 0.3f, 1.6f, 2.4f);
        }

        // a move from height ha to height hb next door: 0 walk, 1 drop down, 2 jump up, -1 can't
        private static int NavEdge(float ha, float hb, float maxClimb)
        {
            float dh = hb - ha;
            if (dh > maxClimb) return -1;
            if (dh > NavStep) return 2;
            if (dh < -NavStep) return dh < -7f ? -1 : 1;
            return 0;
        }

        private static float NavCost(int kind, float dist, float dh, bool carry)
            => kind == 2 ? dist + (carry ? 2.5f + dh * 2.5f : 1f + dh) : kind == 1 ? dist + 0.3f : dist;

        // the cost from every node to the nearest of 'targets', and which way to go from there
        private static NavField NavDijkstra(NestMap m, List<int> targets, bool carry)
        {
            int n = m.H.Length;
            var f = new NavField { Dist = new float[n], Next = new int[n], Kind = new byte[n], Made = Time.realtimeSinceStartup };
            for (int a = 0; a < n; a++) { f.Dist[a] = float.PositiveInfinity; f.Next[a] = -1; }
            var pq = new PriorityQueue<int, float>();
            foreach (int t in targets) { f.Dist[t] = 0f; pq.Enqueue(t, 0f); }
            float maxClimb = NavMaxClimb(carry);
            while (pq.TryDequeue(out int b, out float db))
            {
                if (db > f.Dist[b]) continue;
                int cb = m.CellOf[b], bi = cb % m.W, bj = cb / m.W;
                for (int d = 0; d < 8; d++)
                {
                    int ai = bi + NavDI[d], aj = bj + NavDJ[d];
                    if (ai < 0 || aj < 0 || ai >= m.W || aj >= m.D) continue;
                    int ca = aj * m.W + ai;
                    float step = d < 4 ? m.Cell : m.Cell * 1.4142f;
                    for (int k = 0; k < m.Count[ca]; k++)
                    {
                        int a = m.First[ca] + k;
                        int kind = NavEdge(m.H[a], m.H[b], maxClimb);         // the move a -> b
                        if (kind < 0) continue;
                        float nd = db + NavCost(kind, step, m.H[b] - m.H[a], carry) + (m.Pen != null ? m.Pen[b] * step : 0f);
                        if (nd < f.Dist[a]) { f.Dist[a] = nd; f.Next[a] = b; f.Kind[a] = (byte)kind; pq.Enqueue(a, nd); }
                    }
                }
            }
            return f;
        }

        // the surface we're standing on (or the highest one under us when in the air)
        private static int NavNodeAt(NestMap m, Vector3 p)
        {
            int i = Mathf.FloorToInt((p.x - m.X0) / m.Cell), j = Mathf.FloorToInt((p.z - m.Z0) / m.Cell);
            int best = -1; float bestScore = float.MaxValue;
            for (int r = 0; r <= 2 && best < 0; r++)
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
                            if (h > p.y + 0.4f) continue;
                            float score = (p.y - h) + r * 0.3f;
                            if (score < bestScore) { bestScore = score; best = a; }
                        }
                    }
            return best;
        }

        // a node at (about) this height right here, or -1
        private static int NavNodeAtLevel(NestMap m, Vector3 q, float y, float tol)
        {
            int i = Mathf.FloorToInt((q.x - m.X0) / m.Cell), j = Mathf.FloorToInt((q.z - m.Z0) / m.Cell);
            if (i < 0 || j < 0 || i >= m.W || j >= m.D) return -1;
            int c = j * m.W + i;
            for (int k = 0; k < m.Count[c]; k++) { int a = m.First[c] + k; if (Math.Abs(m.H[a] - y) <= tol) return a; }
            return -1;
        }

        private static NavField NavFieldTo(NestMap m, Vector3 dest, bool carry, float now)
        {
            int t = NavNodeAt(m, dest + Vector3.up * 0.3f);
            if (t < 0) return null;
            long key = (long)t * 2 + (carry ? 1 : 0);
            if (m.ToTarget.TryGetValue(key, out var f) && now - f.Made < 5f) return f;
            if (m.ToTarget.Count > 24) m.ToTarget.Clear();
            f = NavDijkstra(m, new List<int> { t }, carry);
            m.ToTarget[key] = f;
            return f;
        }

        private static float HorizDist(Vector3 a, Vector3 b) { a.y = 0f; b.y = 0f; return Vector3.Distance(a, b); }

        // ---------------------------------------------------------------- how beans jump

        // how fast a jump starts going up and how hard it's pulled back down, per [0] empty-handed / [1] carrying.
        // Starting values from a real player's climbs out of the nests (EggScrambleExits.txt: up about 2.2-2.3 m,
        // top reached after about 0.4 s); replaced by what the bots' own jumps measure.
        private class JumpModel { public float Vy0 = 11.5f, G = 28.75f; public int N; }
        private static readonly JumpModel[] _jm = { new JumpModel(), new JumpModel() };
        private static int _jumpLogs;
        private static float JumpApex(int i) => _jm[i].Vy0 * _jm[i].Vy0 / (2f * _jm[i].G);

        // The game's own numbers for a jump (CharacterControllerData: jump force, gravity scale) as the starting point;
        // the bots' measured jumps only nudge it from there.
        private static bool _jmFromData;
        private static void NavPhysicsFromData(Bot b)
        {
            if (_jmFromData) return;
            _jmFromData = true;
            try
            {
                var d = b.Fgcc.Data;
                if (d == null) return;
                float vy0 = d.jumpForce.y, g = -Physics.gravity.y * d.gravityScale;
                if (vy0 < 5f || vy0 > 30f || g < 9f || g > 80f) return;
                foreach (var jm in _jm) { jm.Vy0 = vy0; jm.G = g; jm.N = 0; }
                _navCarrySpeed = Mathf.Clamp(d.carryMaxSpeed, 2f, 12f); _navRunSpeed = Mathf.Clamp(d.normalMaxSpeed, 2f, 14f);
                MelonLogger.Msg($"[nav] the game's jump: {vy0:0.0} m/s up, gravity {g:0.0} m/s², so a jump tops out {JumpApex(0):0.00} m up after {vy0 / g:0.00} s; " +
                                $"running {_navRunSpeed:0.0} m/s, carrying {_navCarrySpeed:0.0} m/s; a dive in the air: force {d.airDiveForce:0.0} at {d.airDiveAngleInDegrees:0} deg " +
                                $"(on the ground {d.diveForce:0.0} at {d.diveAngleInDegrees:0} deg)");
            }
            catch (Exception e) { MelonLogger.Msg("[nav] couldn't read the game's jump numbers: " + e.Message); }
        }

        // watch every bot's jumps (the ones it asked for): how high, how long to the top
        private static void NavMeasureJump(Bot b, EsState s, Vector3 p, bool carrying)
        {
            Rigidbody rb = null; try { rb = b.Fgcc != null ? b.Fgcc.RigidBody : null; } catch { }
            if (rb == null) return;
            float vy = rb.velocity.y, t = Time.fixedTime, now = Time.realtimeSinceStartup;
            NavPhysicsFromData(b);
            bool onGround = false; try { onGround = b.Fgcc.IsTouchingGround; } catch { }
            if (onGround && vy < 2f) { s.JmGroundY = p.y; s.JmGroundT = t; }
            if (s.JmT0 < 0f)
            {
                // (measured from the last moment it stood on the ground: by the time we see it going up fast it has
                // already risen a good bit, and measuring from there made every jump look ~0.4 m lower than it is)
                if (vy > 4f && s.JmPrevVy < 2.5f && now < b.JumpUntil + 0.15f)
                {
                    bool fresh = t - s.JmGroundT < 0.12f;
                    s.JmT0 = fresh ? s.JmGroundT : t; s.JmY0 = fresh ? s.JmGroundY : p.y; s.JmTop = p.y; s.JmCarry = carrying;
                }
            }
            else
            {
                if (p.y > s.JmTop) s.JmTop = p.y;
                if (vy <= 0f || t - s.JmT0 > 1.2f)
                {
                    float dt = t - s.JmT0, h = s.JmTop - s.JmY0;
                    var jm = _jm[s.JmCarry ? 1 : 0];
                    float vy0 = dt > 0.01f ? 2f * h / dt : 0f, g = dt > 0.01f ? vy0 / dt : 0f;
                    // A jump cut short (head hit something, landed on a step on the way up) isn't a full jump, and one odd
                    // sample mustn't wreck the model (it decides which steps count as jumpable): only plausible ones,
                    // and each only nudges it.
                    bool full = h > JumpApex(s.JmCarry ? 1 : 0) * 0.55f && g > jm.G * 0.6f && g < jm.G * 1.6f;
                    if (vy <= 0f && dt > 0.12f && dt < 1f && h > 0.4f && h < 5f && full)
                    {
                        const float k = 0.15f;
                        jm.Vy0 = Mathf.Lerp(jm.Vy0, vy0, k); jm.G = Mathf.Lerp(jm.G, g, k); jm.N++;
                        if (_jumpLogs < 8 || jm.N % 40 == 0)
                        {
                            _jumpLogs++;
                            MelonLogger.Msg($"[nav] jump measured ({(s.JmCarry ? "carrying" : "empty-handed")}): up {h:0.00} m, top after {dt:0.00} s. " +
                                            $"So far ({jm.N} jumps): starts at {jm.Vy0:0.0} m/s up, gravity {jm.G:0.0} m/s², top {JumpApex(s.JmCarry ? 1 : 0):0.00} m");
                        }
                    }
                    s.JmT0 = -1f;
                }
            }
            s.JmPrevVy = vy;
        }

        // the bean's body and, when carrying, the egg collider in front of it
        private static bool _carryColLogged, _physLogged;
        private static void NavBodyShape(Bot b, Vector3 p, Vector3 dir, bool carrying, out float r, out float front, out float eggBottom, out float feet)
        {
            r = 0.5f; front = r; eggBottom = 99f; feet = p.y;
            try
            {
                var body = b.Fgcc.Collider;
                if (body != null) { var bb = body.bounds; r = Mathf.Clamp(Math.Min(bb.extents.x, bb.extents.z), 0.25f, 0.9f); feet = bb.min.y; _navR = r; }
                front = r;
                if (carrying)
                {
                    front = r + 0.6f; eggBottom = 0.45f;                         // if the egg collider can't be read
                    var cc = b.Fgcc._carryObjectCollider;
                    if (cc != null && cc.enabled)
                    {
                        var eb = cc.bounds;
                        float reach = float.MinValue;
                        for (int k = 0; k < 8; k++)
                        {
                            Vector3 corner = new Vector3((k & 1) == 0 ? eb.min.x : eb.max.x, eb.min.y, (k & 2) == 0 ? eb.min.z : eb.max.z);
                            Vector3 rel = corner - p; rel.y = 0f;
                            reach = Math.Max(reach, Vector3.Dot(rel, dir));
                        }
                        front = Math.Max(r, reach); eggBottom = eb.min.y - feet;
                        _navEggHalf = Mathf.Clamp(Math.Min(eb.size.x, eb.size.z) * 0.5f, 0.4f, 0.9f);
                        // (only when we're facing the way we measure: sideways the "reach" means nothing)
                        if (Vector3.Dot(Facing(b), dir) > 0.8f) { _navFront = Mathf.Lerp(_navFront, front, 0.2f); _navEggBottom = Mathf.Lerp(_navEggBottom, eggBottom, 0.2f); }
                        if (!_carryColLogged)
                        {
                            _carryColLogged = true;
                            MelonLogger.Msg($"[nav] carrying: the egg collider reaches {front:0.00} m in front of the bean's centre (its body {r:0.00} m), " +
                                            $"its bottom is {eggBottom:0.00} m above the feet, size {eb.size.x:0.00}x{eb.size.y:0.00}x{eb.size.z:0.00}");
                        }
                    }
                }
                if (!_physLogged)
                {
                    _physLogged = true;
                    var d = b.Fgcc.Data;
                    if (d != null)
                        MelonLogger.Msg($"[nav] bean physics: run {d.normalMaxSpeed:0.0} m/s, carrying {d.carryMaxSpeed:0.0} m/s, jump force {d.jumpForce}, " +
                                        $"gravity x{d.gravityScale:0.00} (Physics.gravity {Physics.gravity.y:0.0}), max fall {d.maxGravityVelocity:0.0} m/s, body radius {r:0.00} m");
                }
            }
            catch { }
        }

        private static float NavRunSpeed(Bot b, bool carrying)
        {
            try
            {
                var d = b.Fgcc.Data;
                if (d != null) { _navCarrySpeed = Mathf.Clamp(d.carryMaxSpeed, 2f, 12f); _navRunSpeed = Mathf.Clamp(d.normalMaxSpeed, 2f, 14f); }
            }
            catch { }
            return carrying ? _navCarrySpeed : _navRunSpeed;
        }

        // the time a jump spends above height h (false: it never gets that high)
        private static bool JumpAbove(int model, float h, out float t1, out float t2)
        {
            float vy = _jm[model].Vy0, g = _jm[model].G;
            float disc = vy * vy - 2f * g * h;
            if (disc < 0f) { t1 = t2 = 0f; return false; }
            float sq = Mathf.Sqrt(disc);
            t1 = (vy - sq) / g; t2 = (vy + sq) / g;
            return true;
        }

        // From how far in front of a step face (distance to the face from the bean's centre) a running jump at speed v
        // gets over a step of height H: the body must reach the face while its feet are above the top, and the egg in
        // front (when carrying, if it hangs lower than the top) must reach it while its bottom is above the top.
        private static bool TakeoffWindow(bool carrying, float H, float v, float r, float front, float eggBottom, out float lo, out float hi)
        {
            int model = carrying ? 1 : 0;
            v = Math.Max(v, 0.3f);
            lo = hi = 0f;
            if (!JumpAbove(model, H + 0.08f, out float b1, out float b2)) return false;
            lo = r + v * b1; hi = r + v * b2;
            if (carrying && eggBottom < H)
            {
                if (!JumpAbove(model, H - eggBottom + 0.05f, out float e1, out float e2)) return false;
                lo = Math.Max(lo, front + v * e1); hi = Math.Min(hi, front + v * e2);
            }
            return hi > lo + 0.05f;
        }

        // ---------------------------------------------------------------- what the bots learn about jumping up steps

        private class ClimbStat { public float Offset; public int Ok, Fail; }
        private static readonly Dictionary<int, ClimbStat> _climbStats = new Dictionary<int, ClimbStat>();
        private static bool _climbLoaded, _climbDirty;
        private static float _climbSaveAt, _navStatsAt;
        private static int _climbLogs;
        private static string ClimbFile => Path.Combine(MelonEnvironment.UserDataDirectory, "EggScrambleClimb.txt");
        private static int ClimbKey(bool carrying, float H) => (carrying ? 1000 : 0) + Mathf.Clamp(Mathf.RoundToInt(H / 0.25f), 0, 20);

        private static ClimbStat ClimbStatFor(bool carrying, float H)
        {
            if (!_climbLoaded)
            {
                _climbLoaded = true;
                try
                {
                    if (File.Exists(ClimbFile))
                        foreach (var line in File.ReadAllLines(ClimbFile))
                        {
                            var a = line.Split(' ');
                            if (a.Length < 4) continue;
                            _climbStats[int.Parse(a[0])] = new ClimbStat { Offset = float.Parse(a[1], CultureInfo.InvariantCulture), Ok = int.Parse(a[2]), Fail = int.Parse(a[3]) };
                        }
                    if (_climbStats.Count > 0) MelonLogger.Msg($"[climb] loaded what the bots learned about jumping up steps ({_climbStats.Count} step size(s))");
                }
                catch (Exception e) { MelonLogger.Warning("[climb] couldn't read " + ClimbFile + ": " + e.Message); }
            }
            int key = ClimbKey(carrying, H);
            if (!_climbStats.TryGetValue(key, out var st)) _climbStats[key] = st = new ClimbStat();
            return st;
        }

        private static void ClimbSave(float now)
        {
            if (!_climbDirty || now < _climbSaveAt) return;
            _climbDirty = false; _climbSaveAt = now + 15f;
            try
            {
                var lines = new List<string>();
                foreach (var kv in _climbStats) lines.Add($"{kv.Key} {kv.Value.Offset.ToString("0.000", CultureInfo.InvariantCulture)} {kv.Value.Ok} {kv.Value.Fail}");
                File.WriteAllLines(ClimbFile, lines);
            }
            catch (Exception e) { MelonLogger.Warning("[climb] couldn't save: " + e.Message); }
        }

        // ---------------------------------------------------------------- following the map

        // lines where someone is taking a run-up at a step: everybody else keeps off them
        // (filled during one physics step, read during the next, so every bot sees all of them)
        private static List<(Vector3 a, Vector3 b, uint id)> _navLanes = new List<(Vector3, Vector3, uint)>(), _navLanesNext = new List<(Vector3, Vector3, uint)>();
        private static float _navFrame = -1f;
        private static void NavLaneFrame()
        {
            if (Time.fixedTime == _navFrame) return;
            _navFrame = Time.fixedTime;
            var t = _navLanes; _navLanes = _navLanesNext; _navLanesNext = t; _navLanesNext.Clear();
        }

        private static void NavKeepOffLanes(Bot b, Vector3 p, ref Vector3 move)
        {
            NavLaneFrame();
            foreach (var ln in _navLanes)
            {
                if (ln.id == b.NetId || Math.Abs(p.y - ln.a.y) > 1.5f) continue;
                Vector3 ab = ln.b - ln.a; ab.y = 0f;
                float len = ab.magnitude;
                if (len < 0.1f) continue;
                Vector3 u = ab / len, ap = p - ln.a; ap.y = 0f;
                float t = Mathf.Clamp(Vector3.Dot(ap, u), 0f, len + 0.8f);      // (and a bit past the step's foot)
                Vector3 off = ap - u * t; off.y = 0f;
                float od = off.magnitude;
                if (od < 1.0f) move += (od > 0.01f ? off / od : new Vector3(-u.z, 0f, u.x)) * (1.0f - od) * 0.8f;
            }
        }

        // a spot inside the nest that's up a step from where we are (an egg left on the ring or the block)
        private static bool NavTargetAbove(Nest nest, Vector3 p, Vector3 dest)
        {
            if (!_navMaps.TryGetValue(nest.Team, out var m) || !m.Ready || m.H == null) return false;
            int here = NavNodeAt(m, p), there = NavNodeAt(m, dest + Vector3.up * 0.3f);
            return here >= 0 && there >= 0 && m.H[there] > m.H[here] + NavStep;
        }

        // a bot that's been trying to get out of a nest for a long time: what's going on (for the log)
        private static int _navStuckLogs, _navNoWayLogs, _navAlignLogs;
        private static void NavStuckDiag(Bot b, EsState s, Nest nest, Vector3 p, float now, bool carrying, bool goingOut, bool navved)
        {
            if (!goingOut) { s.InNestSince = -1f; return; }
            if (s.InNestSince < 0f) { s.InNestSince = now; return; }
            if (now - s.InNestSince < 12f || _navStuckLogs >= 30) return;
            s.InNestSince = now; _navStuckLogs++;
            string where = "no map";
            if (_navMaps.TryGetValue(nest.Team, out var m) && m.Ready && m.H != null)
            {
                int node = NavNodeAt(m, p);
                var f = carrying ? m.ExitCarry : m.ExitEmpty;
                where = node < 0 ? "off the map" : $"standing at {m.H[node]:0.0}, way out costs {f.Dist[node]:0.0}";
            }
            Vector3 c = nest.Center;
            MelonLogger.Msg($"[nav] bot {b.NetId} has been trying to get out of nest {nest.Team} for 12 s ({(carrying ? "with an egg" : "empty-handed")}, " +
                            $"{(navved ? "on the map" : "old way out")}): at ({p.x - c.x:0.0},{p.y:0.0},{p.z - c.z:0.0}), {where}, " +
                            $"step phase {s.NavPhase}, step {s.NavH:0.00} m, run-up {s.NavStartD:0.0} of {s.NavRoom:0.0} m");
        }

        // phases of a jump up a step
        private const int NavNone = 0, NavAlign = 1, NavRun = 2, NavAir = 3;

        private static void NavClear(EsState s) { s.NavPhase = NavNone; s.NavLo = s.NavHi = -1; }

        // Find the way out of (or to a spot in) the nest we're in, and set the goal / jump for this step. False when the
        // map can't help here (not built yet, we're off it): the old way out takes over then.
        private static bool NestNav(Bot b, EsState s, Nest nest, Vector3 p, float now, bool carrying, Vector3 dest, bool toExit, ref Vector3 goal)
        {
            if (!_navMaps.TryGetValue(nest.Team, out var m) || !m.Ready || m.H == null) return false;
            NavLaneFrame();
            if (s.NavNest != nest.Team) { NavClear(s); s.NavNest = nest.Team; s.NavFails = 0; }
            var f = toExit ? (carrying ? m.ExitCarry : m.ExitEmpty) : NavFieldTo(m, dest, carrying, now);
            if (f == null) return false;
            // halfway through a jump up a step: see it through (while still lining up, look again every 2 s for a quieter spot)
            if (s.NavPhase != NavNone)
            {
                bool replan = s.NavPhase == NavAlign && now - s.NavPlanAt > 2f;
                if (!replan && NavClimbStep(b, s, m, p, now, carrying, ref goal)) return true;
            }
            int node = NavNodeAt(m, p);
            if (node < 0) return false;
            if (float.IsPositiveInfinity(f.Dist[node]))
            {
                // nothing from here (the map got this spot wrong): the old way out takes over. (Heading for "the nearest
                // spot that has a way" sent them to the back of the pit, into the net.)
                if (_navNoWayLogs++ < 10) MelonLogger.Msg($"[nav] bot {b.NetId}: no way out of nest {nest.Team} from where it stands ({p.x - nest.Center.x:0.0},{p.y:0.0},{p.z - nest.Center.z:0.0}), using the old way out");
                return false;
            }
            // follow the way: walk up to ~3 m ahead, or up to the next step to jump
            int cur = node, lo = -1, hi = -1; float run = 0f; bool bump = false;
            for (int k = 0; k < 80; k++)
            {
                int nx = f.Next[cur];
                if (nx < 0) break;
                if (f.Kind[cur] == 2) { lo = cur; hi = nx; break; }
                if (run < 1.2f && m.H[nx] - m.H[cur] > 0.2f) bump = true;     // a little ledge right ahead: hop it
                run += HorizDist(NavPos(m, cur), NavPos(m, nx));
                cur = nx;
                if (run >= 3f) break;
            }
            if (lo >= 0 && HorizDist(NavPos(m, lo), p) < 6f)
            {
                NavPlanClimb(b, s, m, f, p, lo, hi, now, carrying);
                if (s.NavPhase != NavNone && NavClimbStep(b, s, m, p, now, carrying, ref goal)) return true;
            }
            goal = NavPos(m, cur);
            if (bump && now >= b.JumpUntil + 0.5f) { bool g = false; try { g = b.Fgcc.IsTouchingGround; } catch { } if (g) b.JumpUntil = now + 0.15f; }
            return true;
        }

        // Which spot on the step to jump up at: the one the way goes through, or one nearby with nobody in the way
        // (a dozen bots queuing at one spot is how the old way out jammed).
        private static void NavPlanClimb(Bot b, EsState s, NestMap m, NavField f, Vector3 p, int lo, int hi, float now, bool carrying)
        {
            float baseY = m.H[lo], refDist = f.Dist[hi], maxClimb = NavMaxClimb(carrying);
            int bestLo = lo, bestHi = hi; float bestScore = float.MaxValue;
            int pi = Mathf.FloorToInt((p.x - m.X0) / m.Cell), pj = Mathf.FloorToInt((p.z - m.Z0) / m.Cell);
            int rad = Mathf.CeilToInt(5f / m.Cell);
            for (int cj = Math.Max(0, pj - rad); cj <= Math.Min(m.D - 1, pj + rad); cj++)
                for (int ci = Math.Max(0, pi - rad); ci <= Math.Min(m.W - 1, pi + rad); ci++)
                {
                    int c = cj * m.W + ci;
                    for (int k = 0; k < m.Count[c]; k++)
                    {
                        int a = m.First[c] + k;
                        if (Math.Abs(m.H[a] - baseY) > 0.3f) continue;
                        Vector3 pa = NavPos(m, a);
                        float toA = HorizDist(pa, p);
                        if (toA > 5f) continue;
                        for (int d = 0; d < 8; d++)
                        {
                            int ui = ci + NavDI[d], uj = cj + NavDJ[d];
                            if (ui < 0 || uj < 0 || ui >= m.W || uj >= m.D) continue;
                            int cu = uj * m.W + ui;
                            for (int q = 0; q < m.Count[cu]; q++)
                            {
                                int u = m.First[cu] + q;
                                if (NavEdge(m.H[a], m.H[u], maxClimb) != 2 || f.Dist[u] > refDist + 3f) continue;
                                float score = toA + NavCost(2, m.Cell, m.H[u] - m.H[a], carrying) + f.Dist[u] + NavCrowd(b, pa, NavPos(m, u)) * 3f;
                                if (score >= bestScore) continue;
                                // no room for a run-up behind this spot (the end of a narrow ledge): only if nothing else will do
                                Vector3 back = pa - NavPos(m, u); back.y = 0f;
                                if (back.sqrMagnitude > 0.0001f && NavRoomBack(m, pa, back.normalized, m.H[a]) < (carrying ? _navFront : _navR) + 0.7f) score += 12f;
                                if (s.NavBadUntil > now && HorizDist(pa, s.NavBadAt) < 1.2f) score += 15f;
                                // where we land: is there a run-up from there to the NEXT step, going forward? Landing right
                                // next to it means backing up along a narrow ledge, into everyone coming the other way (the
                                // ring jams that left carriers standing nose to nose).
                                float shortBy = NavNextRunNeeded(m, f, u, carrying, out float ahead) - ahead;
                                if (shortBy > 0f) score += shortBy * 4f;
                                if (score < bestScore) { bestScore = score; bestLo = a; bestHi = u; }
                            }
                        }
                    }
                }
            // keep the spot we're already lining up for if it's still the best (or right next to it): no dithering
            if (s.NavPhase == NavAlign && s.NavLo >= 0)
            {
                s.NavPlanAt = now;
                if (bestLo == s.NavLo || HorizDist(NavPos(m, bestLo), NavPos(m, s.NavLo)) < 0.7f) return;
            }
            NavSetClimb(b, s, m, bestLo, bestHi, p, now, carrying);
        }

        // From a spot, following the way: how far it walks on that level before the next step up (99: no step coming),
        // and how much run-up that step wants.
        private static float NavNextRunNeeded(NestMap m, NavField f, int from, bool carrying, out float ahead)
        {
            ahead = 0f;
            int cur = from;
            for (int k = 0; k < 60; k++)
            {
                int nx = f.Next[cur];
                if (nx < 0 || f.Kind[cur] == 1 || ahead > 6f) { ahead = 99f; return 0f; }
                if (f.Kind[cur] == 2)
                {
                    float h2 = m.H[nx] - m.H[cur];
                    float v = (carrying ? _navCarrySpeed : _navRunSpeed) * 0.7f;
                    if (h2 <= 0.8f) return 1.2f;
                    if (TakeoffWindow(carrying, h2, v, _navR, carrying ? _navFront : _navR, carrying ? _navEggBottom : 99f, out float lo, out float hi))
                        return Math.Min((lo + hi) * 0.5f, lo + 1.2f) + 0.8f;
                    return 3f;
                }
                ahead += HorizDist(NavPos(m, cur), NavPos(m, nx));
                cur = nx;
            }
            ahead = 99f; return 0f;
        }

        // how far back from the face a bean this fat can run along a straight line on this level (nothing in the way at
        // body/egg height, and the level goes on under it)
        private static float NavFatRoom(NestMap m, Vector3 face, Vector3 dir, float y, float fat)
        {
            float room = 0f;
            // (start far enough back that the check itself doesn't touch the step we're about to jump up)
            for (float t = Math.Max(0.6f, fat + 0.25f); t <= 4.5f; t += 0.35f)
            {
                Vector3 q = face - dir * t; q.y = y;
                if (NavNodeAtLevel(m, q, y, 0.3f) < 0) break;
                bool clear = true;
                foreach (var c in Physics.OverlapCapsule(q + Vector3.up * (fat + 0.2f), q + Vector3.up * 1.5f, fat, -1, QueryTriggerInteraction.Ignore))
                    if (c != null && !NavIgnore(c)) { clear = false; break; }
                if (!clear) break;
                room = t;
            }
            return room;
        }

        // how far back from a spot this level goes in a straight line (room for a run-up)
        private static float NavRoomBack(NestMap m, Vector3 from, Vector3 back, float y)
        {
            float room = 0f; int gaps = 0;
            for (float t = 0.3f; t <= 4.5f; t += 0.3f)
            {
                if (NavNodeAtLevel(m, from + back * t, y, 0.3f) < 0) { if (++gaps >= 2) break; continue; }
                gaps = 0; room = t;
            }
            return room;
        }

        // somebody on the stretch from p to q (within half a metre either side, about our height)
        private static bool NavSomeoneBetween(Bot self, Vector3 p, Vector3 q)
        {
            Vector3 d = q - p; d.y = 0f; float len = d.magnitude;
            if (len < 0.2f) return false;
            Vector3 u = d / len;
            foreach (var bn in _beans)
            {
                if (bn.Id == self.NetId || Math.Abs(bn.Pos.y - p.y) > 1f) continue;
                Vector3 r = bn.Pos - p; r.y = 0f;
                float t = Vector3.Dot(r, u);
                if (t < 0.2f || t > len + 0.6f) continue;
                if ((r - u * t).magnitude < 0.9f) return true;
            }
            return false;
        }

        // beans in the way of a jump at this spot: at the spot, in the run-up behind it, or on top where we'd land
        private static int NavCrowd(Bot self, Vector3 at, Vector3 top)
        {
            Vector3 dir = top - at; dir.y = 0f; if (dir.sqrMagnitude > 0.0001f) dir.Normalize();
            Vector3 back = at - dir * 1.5f;
            int n = 0;
            foreach (var bn in _beans)
            {
                if (bn.Id == self.NetId) continue;
                Vector3 q = bn.Pos;
                if ((Math.Abs(q.y - at.y) < 1.5f && (HorizDist(q, at) < 1.1f || HorizDist(q, back) < 1.1f)) || (Math.Abs(q.y - top.y) < 1.2f && HorizDist(q, top) < 0.9f)) n++;
            }
            return n;
        }

        private static void NavSetClimb(Bot b, EsState s, NestMap m, int lo, int hi, Vector3 p, float now, bool carrying)
        {
            Vector3 a = NavPos(m, lo), u = NavPos(m, hi);
            Vector3 d = u - a; d.y = 0f;
            if (d.sqrMagnitude < 0.0001f) { NavClear(s); return; }
            d.Normalize();
            // the step's face: look for it at knee height from a little way back
            Vector3 face = (a + u) * 0.5f; face.y = a.y;
            Vector3 dir = d; float best = float.MaxValue;
            Vector3 o = new Vector3(a.x, a.y + 0.3f, a.z) - d * 0.6f;
            foreach (var h in Physics.RaycastAll(o, d, 2.2f, -1, QueryTriggerInteraction.Ignore))
            {
                if (h.collider == null || Math.Abs(h.normal.y) > 0.6f || NavIgnore(h.collider) || h.distance >= best) continue;
                best = h.distance;
                face = h.point; face.y = a.y;
                Vector3 nrm = -h.normal; nrm.y = 0f;
                if (nrm.sqrMagnitude > 0.01f && Vector3.Dot(nrm.normalized, d) > 0.3f) dir = nrm.normalized;
            }
            // how high: the top where we'd land, a little way past the face
            float top = m.H[hi];
            int over = NavNodeAt(m, face + dir * 0.6f + Vector3.up * 3f);
            if (over >= 0 && m.H[over] > a.y + NavStep && m.H[over] - a.y < top - a.y + 0.5f) top = Math.Max(top, m.H[over]);
            // Room for a run-up on this level, straight back from the face, wide enough for US: with an egg a bean is
            // about 1.45 m across (the egg collider), and on the curved ring a straight run-up from the block's edge
            // runs into the outer wall. A start point squeezed against it can't be reached: the bot pushed into the
            // wall forever. So slide the line along the face (it stays on the same step) to where it fits best.
            float fat = carrying ? Math.Max(_navR, _navEggHalf * 0.8f) : _navR;   // (the egg's box is a bit bigger than what it bumps with)
            Vector3 perp = new Vector3(-dir.z, 0f, dir.x);
            float room = -1f, bestRoom = -1f; Vector3 bestFace = face;
            foreach (float off in new[] { 0f, 0.3f, -0.3f, 0.6f, -0.6f, 0.9f, -0.9f })
            {
                Vector3 f2 = face + perp * off;
                if (off != 0f)
                {
                    // still the same step face there? (a knee-high ray hits it about where the first one did)
                    bool hit = false;
                    foreach (var h in Physics.RaycastAll(new Vector3(f2.x, a.y + 0.3f, f2.z) - dir * 0.8f, dir, 1.3f, -1, QueryTriggerInteraction.Ignore))
                        if (h.collider != null && Math.Abs(h.normal.y) < 0.6f && !NavIgnore(h.collider) && h.distance > 0.5f && h.distance < 1.1f) { hit = true; f2 = h.point; f2.y = a.y; break; }
                    if (!hit || NavNodeAtLevel(m, f2 + dir * 0.6f, top, 0.35f) < 0) continue;
                }
                float rr = NavFatRoom(m, f2, dir, a.y, fat);
                // the straight-out line wins ties; the others have to be clearly better
                if (rr > bestRoom + (off == 0f ? 0f : 0.4f)) { bestRoom = rr; bestFace = f2; }
                if (off == 0f) room = rr;
                if (rr >= 3.5f) break;                                                // plenty: stop looking
            }
            if (bestRoom > room) { face = bestFace; room = bestRoom; }
            // nothing fits by that measure (a tight spot): go by the map alone rather than give up on a run-up
            if (room < 0.8f) room = Math.Max(room, NavRoomBack(m, face, -dir, a.y));
            room = Math.Max(room, 0f);
            s.NavLo = lo; s.NavHi = hi; s.NavFace = face; s.NavDir = dir; s.NavBase = a.y; s.NavH = top - a.y; s.NavRoom = room;
            s.NavPlanAt = now; s.NavPhase = NavAlign; s.NavPhaseAt = now; s.NavNoJump = 0; s.NavStillAt = now;
            // where to start the run from: far enough back to be up to speed when we reach the jump point
            NavBodyShape(b, p, dir, carrying, out float r, out float front, out float eggBottom, out _);
            float v = NavRunSpeed(b, carrying);
            var st = ClimbStatFor(carrying, s.NavH);
            float plan = r + 0.6f;
            if (TakeoffWindow(carrying, s.NavH, v, r, front, eggBottom, out float wlo, out float whi))
                plan = Mathf.Clamp((wlo + whi) * 0.5f + st.Offset, wlo + 0.1f, Math.Min(whi - 0.1f, wlo + 1.2f));
            if (s.NavH <= 0.8f) plan = Math.Min(plan, (carrying ? front : r) + 0.5f);   // a small step: just hop it
            // leave at least ~0.8 m to get up to speed, and never start the run off the edge of this level
            float minD = (carrying ? front : r) + 0.2f;
            plan = Math.Min(plan, Math.Max(room - 0.8f, minD));
            s.NavStartD = Math.Max(Math.Min(room, plan + 1.6f), Math.Min(room, minD + 0.3f));
        }

        // Carry out the jump up the current step: line up, run, jump at the right distance, check how it went.
        private static bool NavClimbStep(Bot b, EsState s, NestMap m, Vector3 p, float now, bool carrying, ref Vector3 goal)
        {
            Vector3 dir = s.NavDir, perp = new Vector3(-dir.z, 0f, dir.x);
            Vector3 rel = p - s.NavFace; rel.y = 0f;
            float along = Vector3.Dot(rel, dir), lat = Vector3.Dot(rel, perp), dist = -along;
            Rigidbody rb = null; try { rb = b.Fgcc.RigidBody; } catch { }
            Vector3 vel = rb != null ? rb.velocity : Vector3.zero;
            bool grounded = false; try { grounded = b.Fgcc.IsTouchingGround; } catch { }
            Vector3 runTo = s.NavFace + dir * 2.5f; runTo.y = s.NavBase + s.NavH;

            if (s.NavPhase == NavAlign)
            {
                // fell off the level we were on (knocked down, dropped off the ring): plan again from wherever we are
                if (grounded && Math.Abs(p.y - s.NavBase) > 0.6f) { NavClear(s); return false; }
                Vector3 start = s.NavFace - dir * s.NavStartD; start.y = s.NavBase;
                bool onLine = Math.Abs(lat) < 0.35f && dist >= s.NavStartD - 0.5f && dist <= s.NavStartD + 2f;
                // Can't get any closer to the start point (pressing into something we can't see from here): if we're far
                // enough from the face, take the run from where we are; the run steers us onto the line on the way.
                float hs = new Vector3(vel.x, 0f, vel.z).magnitude;
                if (hs > 0.6f || onLine) s.NavStillAt = now;
                else if (!onLine && now - s.NavStillAt > 1.2f && Math.Abs(lat) < 1.0f && dist > 0.3f)
                {
                    NavBodyShape(b, p, dir, carrying, out float r1, out float front1, out _, out _);
                    float closest1 = (carrying ? front1 : r1) + 0.08f;
                    if (dist >= closest1 + 0.6f) { s.NavStartD = dist; onLine = true; }
                }
                // on the line but too close, and someone's behind us where we'd back up to: don't back into them (that's
                // how two carriers end up nose to nose on a ledge). Take the run from here, it's what there is.
                if (!onLine && Math.Abs(lat) < 0.45f && dist < s.NavStartD - 0.5f && dist > 0.3f && NavSomeoneBetween(b, p, start))
                {
                    NavBodyShape(b, p, dir, carrying, out float r0, out float front0, out _, out _);
                    float closest0 = (carrying ? front0 : r0) + 0.08f;
                    s.NavStartD = Math.Max(dist, closest0 + 0.3f);
                    if (dist < closest0 + 0.3f) s.NavNoJump = Math.Max(s.NavNoJump, 2);   // too close even for that: jump as we are
                    onLine = true;
                }
                if (onLine) { s.NavPhase = NavRun; s.NavPhaseAt = now; }
                else
                {
                    goal = start;
                    _navLanesNext.Add((start, s.NavFace, b.NetId));
                    if (now - s.NavPhaseAt > 4.5f)
                    {
                        if (_navAlignLogs++ < 20)
                            MelonLogger.Msg($"[climb] bot {b.NetId} {(carrying ? "WITH an egg" : "empty-handed")}, nest {s.NavNest}: couldn't line up for the {s.NavH:0.00} m step in 4.5 s " +
                                            $"(run-up start {HorizDist(start, p):0.0} m away, {(NavSomeoneBetween(b, p, start) ? "somebody in the way" : "nobody in the way")}, {Math.Abs(lat):0.0} m off the line, {dist:0.0} m from the face), trying another spot");
                        NavFailed(s, now, "couldn't get lined up for it"); return false;
                    }
                    return true;
                }
            }
            if (s.NavPhase == NavRun)
            {
                goal = runTo;
                _navLanesNext.Add((s.NavFace - dir * s.NavStartD, s.NavFace, b.NetId));
                if (Math.Abs(lat) > 1.1f || dist > s.NavStartD + 2.5f || now - s.NavPhaseAt > 3.5f || (grounded && Math.Abs(p.y - s.NavBase) > 0.6f))
                { s.NavPhase = NavAlign; s.NavPhaseAt = now; return true; }
                float v = Vector3.Dot(new Vector3(vel.x, 0f, vel.z), dir);
                NavBodyShape(b, p, dir, carrying, out float r, out float front, out float eggBottom, out _);
                var st = ClimbStatFor(carrying, s.NavH);
                float closest = (carrying ? front : r) + 0.08f;
                if (dist < closest)
                {
                    // right up against it and never found a moment to jump (too slow, or no room for a run-up here). Twice
                    // already: jump from right here, it's the best there is. Otherwise back off further and run again.
                    if (s.NavNoJump >= 2 && grounded && now >= b.JumpUntil + 0.25f)
                    {
                        b.JumpUntil = now + 0.15f;
                        s.NavPhase = NavAir; s.NavPhaseAt = now; s.NavJumpD = dist; s.NavJumpV = v; s.NavWinLo = closest; s.NavWinHi = closest;
                        s.NavTop = p.y; s.NavLastAlong = along; s.NavBlocked = false; s.NavBlockVy = 0f; s.NavStartY = p.y; s.NavLandDist = 0f;
                        return true;
                    }
                    s.NavNoJump++;
                    float further = Math.Max(s.NavStartD + 0.6f, closest + 0.6f);
                    s.NavStartD = s.NavRoom > 0.3f ? Math.Min(further, s.NavRoom) : further;
                    s.NavPhase = NavAlign; s.NavPhaseAt = now;
                    return true;
                }
                bool feasible = TakeoffWindow(carrying, s.NavH, v, r, front, eggBottom, out float wlo, out float whi);
                if (!feasible && s.NavNoJump >= 2) { wlo = closest; whi = closest + 0.5f; feasible = true; }   // best we can do: jump right before touching it
                if (grounded && now >= b.JumpUntil + 0.25f && feasible)
                {
                    // the middle of the window (the body meets the step around the top of the jump), but never a huge leap
                    // from far out (that depends too much on the speed being just right), shifted by what we've learned
                    float at = Mathf.Clamp((wlo + whi) * 0.5f + st.Offset, wlo + 0.05f, Math.Min(whi - 0.05f, wlo + 1.2f));
                    if (s.NavH <= 0.8f) at = Math.Min(at, closest + 0.45f);
                    at = Math.Min(at, Math.Max(s.NavStartD - 0.3f, wlo + 0.05f));
                    if (dist - v * 0.04f <= at)
                    {
                        b.JumpUntil = now + 0.15f;
                        s.NavPhase = NavAir; s.NavPhaseAt = now; s.NavJumpD = dist; s.NavJumpV = v; s.NavWinLo = wlo; s.NavWinHi = whi;
                        s.NavTop = p.y; s.NavLastAlong = along; s.NavBlocked = false; s.NavBlockVy = 0f; s.NavStartY = p.y; s.NavLandDist = 0f;
                    }
                }
                return true;
            }
            if (s.NavPhase == NavAir)
            {
                goal = runTo;
                if (p.y > s.NavTop) s.NavTop = p.y;
                float sinceJump = now - s.NavPhaseAt;
                // didn't take off at all (the jump press was lost): back to running at it
                if (sinceJump > 0.35f && s.NavTop < s.NavStartY + 0.25f) { s.NavPhase = NavRun; s.NavPhaseAt = now; return true; }
                // bumped into the step: still going up then (jumped too late, too close), or already coming down (too early)?
                if (!s.NavBlocked && sinceJump > 0.06f && along - s.NavLastAlong < 0.004f && p.y < s.NavBase + s.NavH - 0.1f && dist < (carrying ? 1.6f : 1.1f))
                { s.NavBlocked = true; s.NavBlockVy = vel.y; }
                s.NavLastAlong = along;
                int on = NavNodeAt(m, p);
                bool up = on >= 0 && m.H[on] >= s.NavBase + s.NavH - 0.3f;
                if (up && grounded && sinceJump > 0.12f) { NavClimbDone(b, s, true, carrying, now); return false; }
                bool back = grounded && sinceJump > 0.35f && p.y < s.NavBase + 0.4f;
                if (back) s.NavLandDist = dist - 0.5f;                                 // gap between the body and the face
                if (back || sinceJump > 2f) { NavClimbDone(b, s, false, carrying, now); return true; }
                return true;
            }
            return false;
        }

        private static void NavFailed(EsState s, float now, string why)
        {
            s.NavFails++;
            if (s.NavFails >= 2) { s.NavBadAt = s.NavFace; s.NavBadUntil = now + 8f; s.NavFails = 0; }
            NavClear(s);
        }

        private static int _climbOk0, _climbFail0, _climbOk1, _climbFail1;
        private static void NavClimbDone(Bot b, EsState s, bool ok, bool carrying, float now)
        {
            var st = ClimbStatFor(carrying, s.NavH);
            string how;
            if (ok) { st.Ok++; how = "made it"; s.NavFails = 0; }
            else
            {
                st.Fail++;
                if (s.NavBlocked && s.NavBlockVy > 0.8f) { st.Offset = Math.Min(st.Offset + 0.15f, 1.5f); how = "hit the step still going up (too close): jump from further back"; }
                else if (s.NavBlocked && s.NavBlockVy < -0.8f) { st.Offset = Math.Max(st.Offset - 0.15f, -1.5f); how = "hit the step coming down (too far): jump from closer"; }
                else if (s.NavTop < s.NavBase + s.NavH - 0.05f) { st.Offset = Math.Max(st.Offset - 0.05f, -1.5f); how = $"only got {s.NavTop - s.NavBase:0.00} m up"; }
                else if (s.NavLandDist > 0.5f) { st.Offset = Math.Max(st.Offset - 0.1f, -1.5f); how = $"came down {s.NavLandDist:0.00} m short of the step (too far)"; }
                else how = "fell back (knocked, or missed sideways)";
                s.NavFails++;
                if (s.NavFails >= 2) { s.NavBadAt = s.NavFace; s.NavBadUntil = now + 8f; s.NavFails = 0; }
            }
            _climbDirty = true;
            if (carrying) { if (ok) _climbOk1++; else _climbFail1++; } else { if (ok) _climbOk0++; else _climbFail0++; }
            if (_climbLogs < 80 && (carrying || !ok || _climbLogs < 20))
            {
                _climbLogs++;
                MelonLogger.Msg($"[climb] bot {b.NetId} {(carrying ? "WITH an egg" : "empty-handed")}, nest {s.NavNest}, {s.NavH:0.00} m step: jumped {s.NavJumpD:0.00} m from the face at {s.NavJumpV:0.0} m/s " +
                                $"(it works from {s.NavWinLo:0.00} to {s.NavWinHi:0.00} m), {how}. This step size: {st.Ok} made, {st.Fail} failed, jump point {st.Offset:+0.00;-0.00} m");
            }
            if (now >= _navStatsAt)
            {
                _navStatsAt = now + 20f;
                MelonLogger.Msg($"[climb] so far: with an egg {_climbOk1} made / {_climbFail1} failed, empty-handed {_climbOk0} made / {_climbFail0} failed");
            }
            ClimbSave(now);
            NavClear(s);
        }

        // ---------------------------------------------------------------- what the map found (for the log)

        private static void NavLogMap(NestMap m)
        {
            try
            {
                // the heights a bean can stand at inside the nest, grouped
                var levels = new SortedDictionary<int, int>();
                for (int a = 0; a < m.H.Length; a++)
                    if (InBoxXZ(m.Nest.Box, NavPos(m, a), 0f)) { int k = Mathf.RoundToInt(m.H[a] * 5f); levels[k] = (levels.TryGetValue(k, out int c) ? c : 0) + 1; }
                var sb = new System.Text.StringBuilder($"[nav] nest {m.Nest.Team} mapped: {m.H.Length} spots to stand on; inside it, by height:");
                foreach (var kv in levels) if (kv.Value >= 12) sb.Append($" {kv.Key / 5f:0.0} m ({kv.Value})");
                MelonLogger.Msg(sb.ToString());
                // the way out from the lowest spot near the middle of the pit
                int start = -1; float bestS = float.MaxValue;
                for (int a = 0; a < m.H.Length; a++)
                {
                    float s = HorizDist(NavPos(m, a), m.Nest.Center) + m.H[a] * 3f;
                    if (s < bestS) { bestS = s; start = a; }
                }
                foreach (bool carry in new[] { false, true })
                {
                    var f = carry ? m.ExitCarry : m.ExitEmpty;
                    if (start < 0 || float.IsPositiveInfinity(f.Dist[start])) { MelonLogger.Msg($"[nav] nest {m.Nest.Team}: NO way out from the pit floor {(carry ? "with an egg" : "empty-handed")} (highest jump allowed {NavMaxClimb(carry):0.00} m)"); continue; }
                    var w = new System.Text.StringBuilder($"[nav] nest {m.Nest.Team} way out from the pit floor ({m.H[start]:0.0}) {(carry ? "with an egg" : "empty-handed")}:");
                    int cur = start; float walked = 0f;
                    for (int k = 0; k < 400; k++)
                    {
                        int nx = f.Next[cur]; if (nx < 0) break;
                        if (f.Kind[cur] == 2) w.Append($" walk {walked:0.0} m, jump up {m.H[nx] - m.H[cur]:0.00} m to {m.H[nx]:0.0};");
                        else if (f.Kind[cur] == 1 && m.H[cur] - m.H[nx] > 0.5f) w.Append($" walk {walked:0.0} m, drop {m.H[cur] - m.H[nx]:0.00} m;");
                        if (f.Kind[cur] != 0) walked = 0f; else walked += HorizDist(NavPos(m, cur), NavPos(m, nx));
                        cur = nx;
                    }
                    Vector3 o = NavPos(m, cur) - m.Nest.Center;
                    w.Append($" walk {walked:0.0} m: out at ({o.x:0.0},{o.y:0.0},{o.z:0.0}) from the nest's centre");
                    MelonLogger.Msg(w.ToString());
                }
            }
            catch (Exception e) { MelonLogger.Msg("[nav] map log: " + e.Message); }
        }
    }
}
