// Tip Toe: our bot brain. The server knows which tiles are fake (TipToe_Platform.IsFakePlatform), so the bots do too;
// they play it like people anyway:
//   - At GO most of them rush the first rows and jump-dive onto whatever tile is in front of them, fake or not (that's
//     what players do: someone has to find the fakes). The further down the field, the more careful they get.
//   - Careful bots only step onto real tiles, one row at a time along the path, but first stand and wait a while
//     (players waiting for someone else to go first): short at the start rows, 10 to 30 s at the last ones. While they
//     wait they shuffle about and now and then step onto another real tile next to them.
//   - A careful step still goes onto a fake now and then (the mistake percentage).
//   - A bot that fell (back at the start) is less careless the next time, and a fake that has dropped is a hole for
//     everyone.
// Settings (command line or the admin panel's overrides):
//   -fgtiptoe_mistake <percent>   chance that a careful step goes onto a fake tile (default 25)
//   -fgtiptoe_wait_min <s>        how long a bot waits before stepping onto one of the last rows: from... (default 8)
//   -fgtiptoe_wait_max <s>        ...to (default 25). The start rows get a fraction of that (see Care).
// Bots light the tiles they stand on for the players (TipToeLights: the game only lights a tile for a bean the
// player's own game sees land on it, and it never saw ours), and grab each other while they stand around in a huddle.
//   -fgtiptoe_careless <percent>  how many bots rush the first row without looking (default 85; less on later rows)
// When the round's time can't fit everyone's waits, they wait less (nobody stands there until the timer runs out).
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;
using Il2CppFG.Common.Character.MotorSystem;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace KudoServer
{
    /// <summary>The Tip Toe tile field, read from the level when the round starts.</summary>
    internal static class TipToeInfo
    {
        public class Tile
        {
            public TipToe_Platform P;
            public Vector3 C;                     // the middle of its top
            public int Row, Col, Dist = -1;       // Dist: steps over real tiles to the last row (-1: not on the path)
            public bool Fake;
        }
        public static readonly List<Tile> Tiles = new List<Tile>();
        public static Tile[,] Grid;
        public static int Rows, Cols;
        public static float Half = 1f, Pitch = 2f, TopY;
        public static Vector3 Axis = Vector3.forward, Right = Vector3.right, Start, Finish;
        public static float FirstAlong, LastAlong;
        public static bool Ready, Failed;
        public static int Generation;
        private static float _builtFor = float.NaN;

        public static float Along(Vector3 p) => Vector3.Dot(p - Start, Axis);

        /// <summary>A fake tile that has dropped (somebody stood on it): a hole now.</summary>
        public static bool Gone(Tile t)
        {
            if (!t.Fake) return false;
            try { return t.P == null || t.P.IsTriggered; } catch { return true; }
        }

        /// <summary>Read the tiles once per round (at GO).</summary>
        public static void Ensure()
        {
            if (_builtFor == Round.GoTime) return;
            _builtFor = Round.GoTime; Ready = false; Failed = false; Generation++;
            Tiles.Clear(); Grid = null; Rows = Cols = 0;
            try { Build(); }
            catch (Exception e) { Failed = true; MelonLogger.Warning("[tiptoe] couldn't read the tiles: " + e.Message); }
        }

        private static void Build()
        {
            var found = new List<(TipToe_Platform p, Vector3 c, float half)>();
            foreach (var t in UnityEngine.Object.FindObjectsOfType<TipToe_Platform>())
            {
                if (t == null) continue;
                Bounds bb = default; bool any = false;
                foreach (var c in t.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null || c.isTrigger) continue;
                    if (!any) { bb = c.bounds; any = true; } else bb.Encapsulate(c.bounds);
                }
                if (!any) foreach (var r in t.GetComponentsInChildren<Renderer>(true)) { if (r == null) continue; if (!any) { bb = r.bounds; any = true; } else bb.Encapsulate(r.bounds); }
                Vector3 top = any ? new Vector3(bb.center.x, bb.max.y, bb.center.z) : t.transform.position;
                found.Add((t, top, any ? Math.Min(bb.extents.x, bb.extents.z) : 1f));
            }
            if (found.Count < 4) { Failed = true; MelonLogger.Warning($"[tiptoe] only {found.Count} tile(s) in the level: no Tip Toe brain"); return; }

            // which way the course runs: from the start markers to the finish (or, without a finish, to the tiles)
            var (smin, smax) = StartPositions.Bounds();
            Start = (smin + smax) * 0.5f;
            Vector3 tilesMid = Vector3.zero; foreach (var f in found) tilesMid += f.c; tilesMid /= found.Count;
            var fz = Round.FinishZones;
            if (fz != null && fz.Count > 0) { Finish = Vector3.zero; foreach (var z in fz) Finish += z.center; Finish /= fz.Count; }
            else Finish = tilesMid + (tilesMid - Start);
            Vector3 ax = Finish - Start; ax.y = 0f;
            if (ax.sqrMagnitude < 1f) { ax = tilesMid - Start; ax.y = 0f; }
            Axis = ax.normalized; Right = new Vector3(Axis.z, 0f, -Axis.x);

            // tile spacing: the nearest other tile's distance
            float pitch = float.MaxValue;
            for (int i = 0; i < found.Count; i++)
                for (int j = i + 1; j < found.Count; j++)
                {
                    Vector3 d = found[i].c - found[j].c; d.y = 0f;
                    float m = d.magnitude; if (m > 0.3f && m < pitch) pitch = m;
                }
            Pitch = pitch < 50f ? pitch : 2f;
            float half = float.MaxValue; foreach (var f in found) half = Math.Min(half, f.half);
            Half = half > 0.3f && half < Pitch ? half : Pitch * 0.45f;

            // rows (along the course) and columns (across it): group the positions, a new group past half a tile's gap
            var along = new List<float>(); var lat = new List<float>();
            foreach (var f in found) { along.Add(Along(f.c)); lat.Add(Vector3.Dot(f.c - Start, Right)); }
            var rowOf = Groups(along, Pitch * 0.5f, out Rows);
            var colOf = Groups(lat, Pitch * 0.5f, out Cols);
            Grid = new Tile[Rows, Cols];
            TopY = 0f;
            for (int i = 0; i < found.Count; i++)
            {
                bool fake = false;
                try { fake = found[i].p.IsFakePlatform; } catch { }
                var t = new Tile { P = found[i].p, C = found[i].c, Row = rowOf[i], Col = colOf[i], Fake = fake };
                if (Grid[t.Row, t.Col] != null) MelonLogger.Warning($"[tiptoe] two tiles at row {t.Row} column {t.Col}");
                Grid[t.Row, t.Col] = t; Tiles.Add(t); TopY += t.C.y;
            }
            TopY /= Tiles.Count;
            FirstAlong = float.MaxValue; LastAlong = float.MinValue;
            foreach (var t in Tiles) { float a = Along(t.C); FirstAlong = Math.Min(FirstAlong, a); LastAlong = Math.Max(LastAlong, a); }

            // the path: steps over real tiles from each tile to the last row (side by side or one row on, not diagonal)
            bool ok = PathFrom(false);
            if (!ok) { MelonLogger.Warning("[tiptoe] no way along real tiles side by side: allowing diagonal steps"); ok = PathFrom(true); }
            int fakes = 0; foreach (var t in Tiles) if (t.Fake) fakes++;
            if (fakes == 0) MelonLogger.Warning("[tiptoe] the server says no tile is fake (the path isn't set yet?): the bots won't fall");
            MelonLogger.Msg($"[tiptoe] {Tiles.Count} tiles in {Rows} rows x {Cols} columns ({fakes} fake), {Pitch:0.0} m apart, a way through: {(ok ? "yes" : "NO")}");
            for (int r = 0; r < Rows; r++)
            {
                var sb = new System.Text.StringBuilder();
                for (int c = 0; c < Cols; c++) { var t = Grid[r, c]; sb.Append(t == null ? ' ' : t.Fake ? '.' : t.Dist >= 0 ? '#' : 'o'); }
                MelonLogger.Msg($"[tiptoe]   row {r,2}: {sb}");
            }
            Ready = ok;
            Failed = !ok;
        }

        private static int[] Groups(List<float> v, float gap, out int count)
        {
            var idx = new List<int>(); for (int i = 0; i < v.Count; i++) idx.Add(i);
            idx.Sort((a, b) => v[a].CompareTo(v[b]));
            var g = new int[v.Count]; count = 0; float last = float.NaN;
            foreach (int i in idx)
            {
                if (count == 0 || v[i] - last > gap) count++;
                g[i] = count - 1; last = v[i];
            }
            return g;
        }

        private static bool PathFrom(bool diagonal)
        {
            foreach (var t in Tiles) t.Dist = -1;
            var q = new Queue<Tile>();
            for (int c = 0; c < Cols; c++) { var t = Grid[Rows - 1, c]; if (t != null && !t.Fake) { t.Dist = 0; q.Enqueue(t); } }
            while (q.Count > 0)
            {
                var t = q.Dequeue();
                foreach (var n in Neighbours(t, diagonal))
                    if (!n.Fake && n.Dist < 0) { n.Dist = t.Dist + 1; q.Enqueue(n); }
            }
            for (int c = 0; c < Cols; c++) { var t = Grid[0, c]; if (t != null && t.Dist >= 0) return true; }
            return false;
        }

        public static IEnumerable<Tile> Neighbours(Tile t, bool diagonal)
        {
            for (int dr = -1; dr <= 1; dr++)
                for (int dc = -1; dc <= 1; dc++)
                {
                    if (dr == 0 && dc == 0) continue;
                    if (!diagonal && dr != 0 && dc != 0) continue;
                    int r = t.Row + dr, c = t.Col + dc;
                    if (r < 0 || r >= Rows || c < 0 || c >= Cols) continue;
                    var n = Grid[r, c]; if (n != null) yield return n;
                }
        }

        /// <summary>The nearest tile still there (for a bean at the edge of one).</summary>
        public static Tile Nearest(Vector3 p)
        {
            Tile best = null; float bd = float.MaxValue;
            foreach (var t in Tiles) { if (Gone(t)) continue; Vector3 d = p - t.C; d.y = 0f; float m = d.sqrMagnitude; if (m < bd) { bd = m; best = t; } }
            return best;
        }

        /// <summary>The tile a bean is standing on (or over), or null.</summary>
        public static Tile Under(Vector3 p)
        {
            Tile best = null; float bd = float.MaxValue;
            foreach (var t in Tiles)
            {
                Vector3 d = p - t.C;
                if (Math.Abs(d.y) > 2f) continue;
                float lx = Math.Abs(Vector3.Dot(d, Right)), lz = Math.Abs(Vector3.Dot(d, Axis));
                if (lx > Pitch * 0.5f || lz > Pitch * 0.5f) continue;
                float m = lx + lz; if (m < bd) { bd = m; best = t; }
            }
            return best;
        }
    }

    public static partial class Bots
    {
        private class ToeState
        {
            public int Gen = -1, WaitedRow = -1, Falls, BestRow = -1;
            public float React, WaitUntil = -1f, NextShuffle, DiveAt = -1f, NextHop, DecideAt = -1f, NextGrab;
            public TipToeInfo.Tile Target, Idle;
            public bool Dive, Falling, Careless;
            public Vector3 Slot;
            public string Doing = "";
        }
        private static readonly Dictionary<uint, ToeState> _toe = new Dictionary<uint, ToeState>();
        private static float _toeLogAt;
        private static int _toeFakeSteps, _toeCarelessSteps, _toeFalls;

        private static float ToeMistake => Mathf.Clamp01(Mistakes(Tune("-fgtiptoe_mistake", 25f) / 100f));
        private static float ToeMistakeKnown => Mathf.Clamp01(Tune("-fgtiptoe_mistake_known", 5f) / 100f);   // onto a tile someone walked on
        // real tiles somebody (bot or player) has stood on this round, and the rows they're in
        private static readonly HashSet<TipToeInfo.Tile> _toeWalked = new HashSet<TipToeInfo.Tile>();
        private static readonly HashSet<int> _toeWalkedRows = new HashSet<int>();
        private static float ToeWaitMin => Math.Max(0f, Tune("-fgtiptoe_wait_min", 8f));
        private static float ToeWaitMax => Math.Max(ToeWaitMin, Tune("-fgtiptoe_wait_max", 25f));
        private static float ToeCareless => Mathf.Clamp01(Tune("-fgtiptoe_careless", 85f) / 100f);

        /// <summary>How careful players are on a row: 0 on the first one (they just go), 1 on the last.</summary>
        private static float ToeCare(int row) => TipToeInfo.Rows <= 1 ? 1f : (float)Math.Pow(Mathf.Clamp01(row / (float)(TipToeInfo.Rows - 1)), 1.6);
        // the rush only lasts the first third of the field or so (10 Nov: rushing through rows 1-4 too, they fell 137 times
        // in 45 s and nobody got past row 5)
        private static float ToeRush(int row) => (float)Math.Pow(1f - Mathf.Clamp01(row / Math.Max(1f, TipToeInfo.Rows * 0.35f)), 1.5);

        private static void TipToeThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            Vector3 move = Vector3.zero;
            TipToeInfo.Ensure();
            ToeLights(now);
            if (!_toe.TryGetValue(b.NetId, out var s)) _toe[b.NetId] = s = new ToeState();
            if (s.Gen != TipToeInfo.Generation)
            {
                s.Gen = TipToeInfo.Generation; s.WaitedRow = -1; s.Falls = 0; s.BestRow = -1; s.Target = null; s.WaitUntil = -1f; s.Falling = false;
                s.React = 0.05f + (float)_rng.NextDouble() * 0.3f; s.NextHop = now + 2f + (float)_rng.NextDouble() * 5f;
                if (TipToeInfo.Generation != _toeLoggedGen) { _toeLoggedGen = TipToeInfo.Generation; _toeFakeSteps = _toeCarelessSteps = _toeFalls = 0; _toeLogAt = now + 15f; }
            }
            if (!TipToeInfo.Ready || now < Round.GoTime + s.React) { Apply(); return; }
            var info = TipToeInfo.Tiles;
            Vector3 p = b.Agent.transform.position;

            // falling through a fake (or off the side): no buttons until the game puts us back at the start
            if (p.y < TipToeInfo.TopY - 2.5f)
            {
                if (!s.Falling) { s.Falling = true; s.Falls++; _toeFalls++; s.Target = null; s.WaitedRow = -1; s.Doing = "falling"; }
                Apply(); return;
            }
            s.Falling = false;
            var cur = TipToeInfo.Under(p);
            float along = TipToeInfo.Along(p);

            // on the last row or past it: off to the finish
            // (there's a gap between the last row and the finish: run straight off the end and jump + dive across it, like
            // players do; walking off it was a fall, 10 Nov)
            // (also from the second-to-last row when the tile straight ahead is real: the last two rows are joined in
            // straight lines, so on the way there's nothing left to find, 11 Nov)
            if (along > TipToeInfo.LastAlong + TipToeInfo.Pitch * 0.5f || (cur != null && !cur.Fake &&
                (cur.Row == TipToeInfo.Rows - 1 || (cur.Row == TipToeInfo.Rows - 2 && TipToeInfo.Grid[TipToeInfo.Rows - 1, cur.Col] is TipToeInfo.Tile ahead && !ahead.Fake))))
            {
                s.Doing = "to the finish"; s.Target = null;
                bool onLast = along <= TipToeInfo.LastAlong + TipToeInfo.Pitch * 0.5f;
                if (onLast)
                {
                    move = TipToeInfo.Axis;                                      // straight at the gap
                    float edge = TipToeInfo.LastAlong + TipToeInfo.Half;
                    if (along > edge - 0.9f && s.DiveAt < 0f && now >= b.JumpUntil + 0.6f && p.y > TipToeInfo.TopY - 0.3f)
                    {
                        b.JumpUntil = now + 0.15f; s.DiveAt = now + 0.2f + (float)_rng.NextDouble() * 0.1f;
                    }
                }
                else
                {
                    Vector3 to = TipToeInfo.Finish - p; to.y = 0f;
                    move = to.sqrMagnitude > 1f ? Vector3.Lerp(TipToeInfo.Axis, to.normalized, 0.5f).normalized : TipToeInfo.Axis;
                }
                if (s.DiveAt > 0f && now >= s.DiveAt) { b.DiveUntil = now + 0.15f; s.DiveAt = -1f; }
                Apply(); return;
            }

            // in the air over the field (a hop, a dive) with nowhere set: wait to land before choosing (not back to row 0)
            // (10 Nov: "over the field" alone froze bots standing at the start right next to row 0 for the whole round)
            if (cur == null && s.Target == null && along >= TipToeInfo.FirstAlong - TipToeInfo.Pitch * 0.5f)
            {
                if (p.y > TipToeInfo.TopY + 0.8f) { Apply(); return; }
                if (along >= TipToeInfo.FirstAlong - TipToeInfo.Half) cur = TipToeInfo.Nearest(p);   // at a tile's edge: that tile
            }

            // a fake we were heading for has dropped: think again
            if (s.Target != null && TipToeInfo.Gone(s.Target)) { s.Target = null; s.Dive = false; }
            // got there
            // (on ground it knows, a bot doesn't slow down to the middle of each tile: it carries straight on)
            if (s.Target != null && cur == s.Target && (HorizDist(p, s.Target.C + s.Slot) < 0.5f || (ToeKnown(s, cur.Row + 1) && HorizDist(p, s.Target.C) < TipToeInfo.Half * 0.7f))) s.Target = null;
            if (cur != null && !cur.Fake && cur.Row > s.BestRow) s.BestRow = cur.Row;

            if (s.Target == null)
            {
                int nextRow = cur == null ? 0 : cur.Row + 1;
                // a row we haven't stepped onto yet: wait a bit first (the start rows hardly at all). Steps sideways along
                // the path stay in the row we waited for, so they don't wait again.
                // Rows it has already been past (back from a fall) or rows somebody walked: no waiting, it knows the way
                // (10 Nov: after respawning they stopped at every tile of a path they knew).
                bool known = ToeKnown(s, nextRow);
                if (nextRow > s.WaitedRow) { s.WaitedRow = nextRow; s.WaitUntil = known ? now : now + ToeWaitFor(nextRow, now); s.Idle = cur; }
                // everyone takes a moment to react before choosing (0.1-0.3 s, less on a known way), so they don't all go at once
                if (s.DecideAt < 0f) s.DecideAt = Math.Max(now, s.WaitUntil) + (known ? 0.03f + (float)_rng.NextDouble() * 0.1f : 0.1f + (float)_rng.NextDouble() * 0.2f);
                if (now < s.WaitUntil || now < s.DecideAt)
                {
                    s.Doing = "waiting";
                    // somebody just walked the row we're waiting for (a player ran ahead): go now, no more standing around
                    if (s.WaitUntil > now + 1f && _toeWalkedRows.Contains(s.WaitedRow)) { s.WaitUntil = now + 0.15f + (float)_rng.NextDouble() * 0.5f; s.DecideAt = -1f; }
                    ToeIdle(b, s, cur, p, now, ref move);
                    ToeHuddleGrab(b, s, p, now);
                    TickGrab(b, tasks, p, now, ref move, false);
                    ToeLog(now);
                    Apply(); return;
                }
                s.DecideAt = -1f;
                ToePick(s, cur, p, nextRow);
                if (s.Target == null)
                {
                    // nowhere to go from here (off the path, everything round us dropped): the nearest tile that is
                    s.Doing = "lost";
                    TipToeInfo.Tile best = null; float bd = float.MaxValue;
                    foreach (var t in info) { if (t.Dist < 0 || TipToeInfo.Gone(t)) continue; float d = HorizDist(t.C, p) + t.Dist * 0.3f; if (d < bd) { bd = d; best = t; } }
                    s.Target = best; s.Dive = best != null && HorizDist(best.C, p) > TipToeInfo.Pitch * 0.8f; NewToeSlot(s);
                }
            }

            if (s.Target != null)
            {
                Vector3 aim = s.Target.C + s.Slot;
                Vector3 to = aim - p; to.y = 0f;
                float d = to.magnitude;
                if (d > 0.2f) move = to.normalized * (d < 0.8f ? Mathf.Clamp01(d * 1.5f) : 1f);
                // the rushers jump and dive at their tile from a couple of metres out
                if (s.Dive && s.DiveAt < 0f && d < TipToeInfo.Pitch * 1.2f && d > TipToeInfo.Half * 0.5f && now >= b.JumpUntil + 0.4f)
                {
                    b.JumpUntil = now + 0.15f; s.DiveAt = now + 0.22f + (float)_rng.NextDouble() * 0.15f;
                }
                if (s.DiveAt > 0f && now >= s.DiveAt) { b.DiveUntil = now + 0.15f; s.DiveAt = -1f; s.Dive = false; }
            }
            TickGrab(b, tasks, p, now, ref move, false);          // (lets go of a huddle grab)
            ToeLog(now);
            Apply();

            void Apply()
            {
                if (move.sqrMagnitude > 1f) move.Normalize();
                if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
                if (jump != null) jump.isRequested = now < b.JumpUntil;
                if (dive != null) dive.isRequested = now < b.DiveUntil;
            }
        }
        private static int _toeLoggedGen = -1;

        /// <summary>How long to stand before stepping onto <paramref name="row"/>: short on the start rows, 10-30 s at the end.</summary>
        private static float ToeWaitFor(int row, float now)
        {
            if (row == 0) return (float)_rng.NextDouble() * 0.25f;   // the start: straight in (11 Nov: they took a while to get going)
            float care = ToeCare(row);
            float careful = ToeWaitMin + (float)_rng.NextDouble() * (ToeWaitMax - ToeWaitMin);
            float wait = care * careful + (1f - care) * (float)_rng.NextDouble() * 1.5f;
            // the next tile on the way already walked on by somebody: no need to wait as long
            if (_toeWalkedRows.Contains(row)) wait = Math.Min(wait, 0.2f + (float)_rng.NextDouble() * 0.6f);   // walked: just follow (was 30% of it: 1-3 s behind you, 11 Nov)
            // the time left has to fit the rest of the rows (and the walk to the finish)
            int rowsLeft = Math.Max(1, TipToeInfo.Rows - row);
            float left = Round.EndTime - now - 8f;
            if (wait * rowsLeft > left) wait = Math.Max(0.2f, left / rowsLeft * (0.3f + (float)_rng.NextDouble() * 0.6f));
            return wait;
        }

        /// <summary>The next tile: a rush onto anything in front (careless), or the next real one along the path (with the odd mistake).</summary>
        private static void ToePick(ToeState s, TipToeInfo.Tile cur, Vector3 p, int nextRow)
        {
            var info = TipToeInfo.Tiles;
            s.Target = null; s.Dive = false; s.DiveAt = -1f;
            float careless = ToeCareless * ToeRush(nextRow) * (float)Math.Pow(0.5, s.Falls);   // fell once: half as reckless
            var options = new List<TipToeInfo.Tile>();
            if (_rng.NextDouble() < careless && nextRow < TipToeInfo.Rows)
            {
                // careless: any tile still there in the next row, in front of us or one to the side
                foreach (var t in info)
                {
                    if (t.Row != nextRow || TipToeInfo.Gone(t)) continue;
                    if (cur != null && Math.Abs(t.Col - cur.Col) > 1) continue;
                    options.Add(t);
                }
                if (cur == null && options.Count > 3)
                {
                    // from the start: one of the few tiles nearest to us
                    options.Sort((a, c) => HorizDist(a.C, p).CompareTo(HorizDist(c.C, p)));
                    options.RemoveRange(3, options.Count - 3);
                }
                if (options.Count > 0)
                {
                    s.Target = options[_rng.Next(options.Count)]; s.Dive = _rng.NextDouble() < 0.75; s.Careless = true;
                    _toeCarelessSteps++; if (s.Target.Fake) _toeFakeSteps++;
                    s.Doing = s.Target.Fake ? "rushing a fake" : "rushing";
                    NewToeSlot(s); return;
                }
            }
            s.Careless = false;
            // careful: real tiles closer to the end (from the start: the real ones in the first row)
            int best = int.MaxValue;
            if (cur == null)
                foreach (var t in info) { if (t.Row == 0 && t.Dist >= 0) { if (t.Dist < best) { best = t.Dist; options.Clear(); } if (t.Dist == best) options.Add(t); } }
            else
                foreach (var n in TipToeInfo.Neighbours(cur, false)) { if (n.Dist >= 0 && n.Dist < cur.Dist) options.Add(n); }
            if (cur != null && cur.Dist < 0)
                foreach (var n in TipToeInfo.Neighbours(cur, true)) if (n.Dist >= 0) options.Add(n);
            // a mistake: a fake one next to the way instead (one still there). A tile somebody already walked on is
            // remembered: only a 5% chance of missing it.
            bool known = false; foreach (var o in options) if (_toeWalked.Contains(o)) known = true;
            if (known) { var kept = options.FindAll(o => _toeWalked.Contains(o)); options = kept; }
            if (options.Count > 0 && _rng.NextDouble() < (known ? ToeMistakeKnown : ToeMistake))
            {
                var wrong = new List<TipToeInfo.Tile>();
                if (cur == null) { foreach (var t in info) if (t.Row == 0 && t.Fake && !TipToeInfo.Gone(t)) wrong.Add(t); }
                else foreach (var n in TipToeInfo.Neighbours(cur, false)) if (n.Fake && !TipToeInfo.Gone(n) && n.Row >= cur.Row) wrong.Add(n);
                if (wrong.Count > 0) { options = wrong; _toeFakeSteps++; s.Doing = "a wrong step"; }
            }
            if (options.Count == 0) return;
            s.Target = options[_rng.Next(options.Count)];
            if (s.Doing != "a wrong step") s.Doing = "stepping";
            NewToeSlot(s);
        }

        /// <summary>Waiting: shuffle about on the tile, hop now and then, sometimes step onto another real tile beside us.</summary>
        private static void ToeIdle(Bot b, ToeState s, TipToeInfo.Tile cur, Vector3 p, float now, ref Vector3 move)
        {
            if (now >= s.NextShuffle)
            {
                s.NextShuffle = now + 0.5f + (float)_rng.NextDouble() * 1.2f;
                // a little step from where it stands (half a metre or so), now and then onto a real tile beside it
                s.Slot = Vector3.ClampMagnitude(s.Slot + TipToeInfo.Right * (((float)_rng.NextDouble() * 2f - 1f) * 0.6f) + TipToeInfo.Axis * (((float)_rng.NextDouble() * 2f - 1f) * 0.6f), Math.Max(0f, TipToeInfo.Half - 0.5f));
                if (cur != null && _rng.NextDouble() < 0.12)
                {
                    var side = new List<TipToeInfo.Tile>();
                    foreach (var n in TipToeInfo.Neighbours(cur, false)) if (!n.Fake && n.Row <= cur.Row) side.Add(n);
                    if (side.Count > 0) { s.Idle = side[_rng.Next(side.Count)]; }
                }
                else s.Idle = cur;
            }
            if (cur == null) return;            // on the start platform: stand there
            var at = s.Idle != null && !s.Idle.Fake ? s.Idle : cur;
            Vector3 to = at.C + s.Slot - p; to.y = 0f;
            float d = to.magnitude;
            if (d > 0.15f) move = to.normalized * Mathf.Clamp(d, 0.25f, 0.5f);
            if (now >= s.NextHop) { s.NextHop = now + 3f + (float)_rng.NextDouble() * 5f; if (_rng.NextDouble() < 0.25 && now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.15f; }
        }

        /// <summary>In a huddle (two or more beans close round us while we wait): now and then grab the nearest one, as long as
        /// they're standing on a real tile (a grab pulls you along, and nobody wants to be pulled onto a fake).</summary>
        /// <summary>The last half second of the countdown: hold forward like players do, so they're off at GO.</summary>
        internal static bool ToePreGoActive;
        public static void ToePreGo(float now)
        {
            ToePreGoActive = false;
            if (now < Round.GoTime - 0.5f || now >= Round.GoTime + 0.05f) return;
            TipToeInfo.Ensure();
            if (!TipToeInfo.Ready) return;
            ToePreGoActive = true;                       // (the idle loop below leaves their buttons alone meanwhile)
            foreach (var b in _bots.Values)
            {
                try
                {
                    var mv = b.Agent?.MotorTasks?.GetTask<MotorTaskMove>();
                    if (mv != null) { mv.DesiredMove = TipToeInfo.Axis; mv.isRequested = true; }
                }
                catch { }
            }
        }

        private static bool ToeKnown(ToeState s, int row) => row <= s.BestRow || _toeWalkedRows.Contains(row);

        private static void ToeHuddleGrab(Bot b, ToeState s, Vector3 p, float now)
        {
            if (now < s.NextGrab || now < b.GrabUntil + 0.5f) return;
            s.NextGrab = now + 0.8f + (float)_rng.NextDouble() * 1.5f;
            int near = 0;
            for (int c = 0; c < _crowdPos.Count; c++) { if (_crowdId[c] == b.NetId) continue; if (HorizDist(_crowdPos[c], p) < 1.6f) near++; }
            if (near < 1 || _rng.NextDouble() > 0.6) return;
            if (!NearestBean(b, p, 1.4f, out var go, out var at)) return;
            var t = TipToeInfo.Under(at);
            if (t == null || t.Fake) return;
            b.GrabGo = go; b.GrabAt = at + Vector3.up * 0.9f; b.GrabUntil = now + 1.5f + (float)_rng.NextDouble() * 1.5f;
        }

        // ---- lighting the tiles bots stand on ----
        // A real tile lights up when the game on your PC sees a bean land on it (its own collision, nothing from the
        // server), and it never sees that for our bots: in the middle and at the end, where only bots were, no tile lit
        // up (10 Nov). So the server tells every game "somebody is on this tile now / nobody is any more", the same calls
        // the tile makes for itself (TipToe_Platform.HandleRealPlatformTriggerEntered / Exited).
        private static readonly Dictionary<TipToeInfo.Tile, int> _toeOn = new Dictionary<TipToeInfo.Tile, int>();
        private static readonly Dictionary<TipToeInfo.Tile, int> _toeOnNow = new Dictionary<TipToeInfo.Tile, int>();
        private static float _toeLightsAt; private static int _toeLightsGen = -1, _toeLightCalls, _toeLightFails;
        private static void ToeLights(float now)
        {
            if (!TipToeInfo.Ready || now < _toeLightsAt) return;
            _toeLightsAt = now + 0.1f;
            if (_toeLightsGen != TipToeInfo.Generation) { _toeLightsGen = TipToeInfo.Generation; _toeOn.Clear(); _toeWalked.Clear(); _toeWalkedRows.Clear(); _toeLightCalls = _toeLightFails = 0; }
            try
            {
                Players.RealPlayersEx(_toeReal);
                foreach (var (_, rp, _, _) in _toeReal) { var rt = TipToeInfo.Under(rp); if (rt != null && !rt.Fake && Math.Abs(rp.y - rt.C.y) < 1.2f) Walked(rt); }
            }
            catch { }
            _toeOnNow.Clear();
            foreach (var b in _bots.Values)
            {
                if (b.Agent == null) continue;
                Vector3 p;
                try { p = b.Agent.transform.position; } catch { continue; }
                var t = TipToeInfo.Under(p);
                if (t == null || t.Fake || Math.Abs(p.y - t.C.y) > 1.2f) continue;       // (not mid-jump)
                _toeOnNow[t] = _toeOnNow.TryGetValue(t, out int n) ? n + 1 : 1;
                Walked(t);
            }
            // (the lighting itself is done by each player's game now, client mod TipToeLights.cs: the RPCs couldn't reach
            // the tile's private methods, "Invoke" was an ambiguous match, 10 Nov)
            var off = new List<TipToeInfo.Tile>();
            foreach (var kv in _toeOn) if (!_toeOnNow.ContainsKey(kv.Key)) off.Add(kv.Key);

            _toeOn.Clear(); foreach (var kv in _toeOnNow) _toeOn[kv.Key] = kv.Value;
        }
        private static readonly List<(uint, Vector3, GameObject, bool)> _toeReal = new List<(uint, Vector3, GameObject, bool)>();
        private static void Walked(TipToeInfo.Tile t) { if (_toeWalked.Add(t)) _toeWalkedRows.Add(t.Row); }
        private static void NewToeSlot(ToeState s)
        {
            float h = Math.Max(0f, TipToeInfo.Half - 0.45f);
            s.Slot = TipToeInfo.Right * (((float)_rng.NextDouble() * 2f - 1f) * h) + TipToeInfo.Axis * (((float)_rng.NextDouble() * 2f - 1f) * h);
        }

        // every 15 s: where the bots are
        private static void ToeLog(float now)
        {
            if (now < _toeLogAt) return;
            _toeLogAt = now + 15f;
            int waiting = 0, moving = 0, falling = 0, done = 0, start = 0; int far = -1;
            foreach (var kv in _toe)
            {
                var st = kv.Value; if (st.Gen != TipToeInfo.Generation) continue;
                if (st.Doing == "waiting") waiting++; else if (st.Doing == "falling") falling++; else if (st.Doing == "to the finish") done++; else moving++;
                if (_bots.TryGetValue(kv.Key, out var b) && b.Agent != null)
                {
                    var t = TipToeInfo.Under(b.Agent.transform.position);
                    if (t == null) { if (TipToeInfo.Along(b.Agent.transform.position) < TipToeInfo.FirstAlong) start++; }
                    else far = Math.Max(far, t.Row);
                }
            }
            MelonLogger.Msg($"[tiptoe] {now - Round.GoTime:0} s: {waiting} waiting, {moving} moving, {falling} falling, {done} heading to the finish, {start} at the start; furthest on row {far + 1}/{TipToeInfo.Rows}; " +
                            $"{_toeCarelessSteps} rush(es), {_toeFakeSteps} step(s) onto a fake, {_toeFalls} fall(s) so far");
        }
    }
}
