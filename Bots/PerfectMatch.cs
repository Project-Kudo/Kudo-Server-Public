// Perfect Match: our bot brain. (Directors.cs runs the round itself: the tiles flash their fruit, the screens show the
// fruit to stand on, every other tile drops. It tells this file what happens when, through PerfectMatchInfo.)
//
// A bot plays it like a person:
//   - While the tiles flash, it memorises some of them: a sharp one more than a dozy one, the ones near it more than
//     the far side of the grid, fewer when there are more kinds of fruit (later rounds). Now and then it remembers one
//     wrong.
//   - When the screens show the fruit, it takes a moment to react, then runs to the nearest tile it remembers having
//     that fruit. Remembers none: it waits a beat to see where everyone's going and follows the crowd (the crowd's
//     usually right), or makes a guess.
//   - It stands on the tile and stays put (stepping back on if it gets shoved), and changes its mind on the way only
//     if it wasn't sure and the crowd clearly went elsewhere.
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
    /// <summary>What the Perfect Match round director is doing, for the bots (set from Directors.cs).</summary>
    internal static class PerfectMatchInfo
    {
        public static readonly List<Vector3> Tiles = new List<Vector3>();   // tile centres, on top
        public static float TileHalf = 1f;                                  // half a tile's width
        public static Vector3 Mid; public static float Spread = 5f;         // middle of the grid, its half-size
        public static readonly HashSet<int> Correct = new HashSet<int>();   // this round's right tiles (bots only use it once the screens show the fruit)
        public static int Round = -1, Choices = 3, Generation;
        public static float TargetShownAt = -1f, DropAt = -1f;
        // how many bots are sure of a WRONG tile this round: lots in round 2, and in the late rounds (lots of fruit
        // kinds) one time in five most of them get it wrong, so a big chunk of the lobby falls
        public static float DoomedShare; public static bool Disaster;
        private static readonly System.Random _rng = new System.Random();
        public static readonly List<(float at, HashSet<int> lit)> Flashes = new List<(float, HashSet<int>)>();

        public static void Setup(Il2CppSystem.Collections.Generic.List<MatchFallTile> tiles)
        {
            Tiles.Clear(); Correct.Clear(); Flashes.Clear(); Round = -1; TargetShownAt = -1f; DropAt = -1f; Generation++;
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue, half = float.MaxValue;
            foreach (var t in tiles)
            {
                if (t == null) { Tiles.Add(Vector3.zero); continue; }
                Bounds bb = new Bounds(t.transform.position, Vector3.zero); bool any = false;
                foreach (var c in t.GetComponentsInChildren<Collider>(true)) { if (c == null || c.isTrigger) continue; if (!any) { bb = c.bounds; any = true; } else bb.Encapsulate(c.bounds); }
                if (!any) foreach (var rr in t.GetComponentsInChildren<Renderer>(true)) { if (rr == null) continue; if (!any) { bb = rr.bounds; any = true; } else bb.Encapsulate(rr.bounds); }
                Vector3 c0 = any ? new Vector3(bb.center.x, bb.max.y, bb.center.z) : t.transform.position;
                Tiles.Add(c0);
                if (any) half = Math.Min(half, Math.Min(bb.extents.x, bb.extents.z));
                minX = Math.Min(minX, c0.x); maxX = Math.Max(maxX, c0.x); minZ = Math.Min(minZ, c0.z); maxZ = Math.Max(maxZ, c0.z);
            }
            // tile size: from its collider, or else half the gap to the nearest other tile
            if (half == float.MaxValue || half < 0.3f || half > 4f)
            {
                float gap = float.MaxValue;
                for (int i = 0; i < Tiles.Count; i++) for (int j = i + 1; j < Tiles.Count; j++)
                { float d = new Vector2(Tiles[i].x - Tiles[j].x, Tiles[i].z - Tiles[j].z).magnitude; if (d > 0.3f) gap = Math.Min(gap, d); }
                half = gap < 100f ? gap * 0.45f : 1f;
            }
            TileHalf = half;
            Mid = new Vector3((minX + maxX) * 0.5f, Tiles.Count > 0 ? Tiles[0].y : 0f, (minZ + maxZ) * 0.5f);
            Spread = Math.Max(2f, Math.Max(maxX - minX, maxZ - minZ) * 0.5f);
            MelonLogger.Msg($"[pm] {Tiles.Count} tile(s), each about {TileHalf * 2f:0.0} m across, grid {Spread * 2f:0} m wide");
        }

        public static void NewRound(int idx, Il2CppSystem.Collections.Generic.HashSet<int> correct, int choices)
        {
            Round = idx; Choices = Math.Max(2, choices); Correct.Clear(); Flashes.Clear(); TargetShownAt = -1f; DropAt = -1f;
            if (correct != null) for (int k = 0; k < Tiles.Count; k++) if (correct.Contains(k)) Correct.Add(k);
            Disaster = idx >= 2 && _rng.NextDouble() < 1.0 / 15;             // rare: most of them fall
            DoomedShare = Disaster ? 0.7f : idx == 1 ? 0.15f : idx >= 2 ? 0.06f : 0.02f;
            MelonLogger.Msg($"[pm] round {idx + 1}: {Choices} kinds of fruit, about {DoomedShare * 100f:0}% of the bots will be sure of a wrong tile{(Disaster ? " (a bad one: most of them fall)" : "")}");
        }

        public static void Flash(HashSet<int> lit) => Flashes.Add((Time.realtimeSinceStartup, lit));
        public static void TargetShown(float lockIn) { TargetShownAt = Time.realtimeSinceStartup; DropAt = TargetShownAt + lockIn; }
        public static void Stop() { Tiles.Clear(); Correct.Clear(); Flashes.Clear(); Round = -1; Generation++; }
    }

    public static partial class Bots
    {
        private class PmState
        {
            public int Gen = -1, Round = -2, FlashSeen;
            public float Skill, React, NextSpot, NextHop, DecideAt = -1f, NextRethink;
            public Vector3 Spot, Slot;
            public readonly Dictionary<int, bool> Memory = new Dictionary<int, bool>();   // tile -> "it's the one" (as remembered)
            public int Tile = -1; public bool Sure, Doomed; public string Why = "";
            public float NextSlot, ShoveUntil; public Vector3 ShoveDir;
        }
        private static readonly Dictionary<uint, PmState> _pm = new Dictionary<uint, PmState>();
        private static int _pmLoggedKey = -1;

        private static void PerfectMatchThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var info = PerfectMatchInfo.Tiles;
            Vector3 p = b.Agent.transform.position;
            if (!_pm.TryGetValue(b.NetId, out var s))
            {
                _pm[b.NetId] = s = new PmState
                {
                    Skill = Skilled(0.35f + (float)_rng.NextDouble() * 0.6f),                 // some sharp, some not
                    React = 0.25f + (float)_rng.NextDouble() * 0.7f,
                    NextHop = now + 2f + (float)_rng.NextDouble() * 4f,
                };
            }
            if (s.Gen != PerfectMatchInfo.Generation) { s.Gen = PerfectMatchInfo.Generation; s.Round = -2; s.NextSpot = 0f; }
            Vector3 move = Vector3.zero;
            if (info.Count == 0) { Apply(); return; }

            // a new round: forget the old tiles, find somewhere to watch from
            if (s.Round != PerfectMatchInfo.Round)
            {
                s.Round = PerfectMatchInfo.Round; s.Memory.Clear(); s.FlashSeen = 0; s.Tile = -1; s.Sure = false; s.Why = ""; s.DecideAt = -1f; s.NextSpot = 0f;
                s.Doomed = _rng.NextDouble() < PerfectMatchInfo.DoomedShare;          // this round it's sure of the wrong one
            }

            // memorise what the tiles show while they flash (the ones near us more than the far side)
            var flashes = PerfectMatchInfo.Flashes;
            for (; s.FlashSeen < flashes.Count; s.FlashSeen++)
            {
                float hard = 3f / Math.Max(3, PerfectMatchInfo.Choices);            // more kinds of fruit: harder
                foreach (int k in flashes[s.FlashSeen].lit)
                {
                    if (k < 0 || k >= info.Count) continue;
                    float d = HorizDist(info[k], p);
                    float near = d < 5f ? 1f : Mathf.Lerp(1f, 0.25f, Mathf.Clamp01((d - 5f) / 15f));
                    if (_rng.NextDouble() >= s.Skill * near * hard * 0.6f) continue;
                    bool right = PerfectMatchInfo.Correct.Contains(k);
                    bool wrong = _rng.NextDouble() < 0.03;                           // remembered it wrong
                    if (!s.Memory.ContainsKey(k) || _rng.NextDouble() < 0.5) s.Memory[k] = wrong ? !right : right;
                }
            }

            float shown = PerfectMatchInfo.TargetShownAt;
            if (shown < 0f)
            {
                // watching: wander anywhere on the platform, like players do while the tiles flash (a spot, then another
                // one, sometimes a jog, sometimes a stroll, now and then a hop)
                if (now >= s.NextSpot || s.Spot == Vector3.zero)
                {
                    s.NextSpot = now + 1.5f + (float)_rng.NextDouble() * 3.5f;
                    float lim = Math.Max(1f, PerfectMatchInfo.Spread + PerfectMatchInfo.TileHalf - 1f);
                    s.Spot = PerfectMatchInfo.Mid + new Vector3(((float)_rng.NextDouble() * 2f - 1f) * lim, 0f, ((float)_rng.NextDouble() * 2f - 1f) * lim);
                    s.React = 0.25f + (float)_rng.NextDouble() * 0.7f;
                }
                Vector3 to = s.Spot - p; to.y = 0f;
                if (to.magnitude > 0.6f) move = to.normalized * (s.React < 0.6f ? 1f : 0.55f);
                if (now >= s.NextHop) { s.NextHop = now + 2f + (float)_rng.NextDouble() * 4f; if (_rng.NextDouble() < 0.35 && now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.15f; }
                Crowd(0.35f);
                TickGrab(b, tasks, p, now, ref move, true);
                Apply();
                return;
            }

            // the fruit is on the screens: react, then pick a tile
            if (s.DecideAt < 0f) s.DecideAt = shown + s.React;
            bool lastMoment = PerfectMatchInfo.DropAt > 0f && now > PerfectMatchInfo.DropAt - 1.2f;
            if (now >= s.DecideAt && (s.Tile < 0 || (!s.Sure && now >= s.NextRethink && !lastMoment)))
            {
                s.NextRethink = now + 0.7f + (float)_rng.NextDouble() * 0.5f;
                int pick = -1; float best = float.MaxValue;
                // 0. this round it's sure of the wrong one (misremembered): the nearest wrong tile, and it won't budge
                if (s.Doomed && s.Tile < 0)
                {
                    for (int k = 0; k < info.Count; k++)
                    {
                        if (PerfectMatchInfo.Correct.Contains(k)) continue;
                        float score = HorizDist(info[k], p) + (float)_rng.NextDouble() * 3f;
                        if (score < best) { best = score; pick = k; }
                    }
                    if (pick >= 0) { s.Tile = pick; s.Sure = true; s.Why = "misremembered"; NewSlot(s); }
                    pick = -1; best = float.MaxValue;
                }
                // 1. a tile we remember having that fruit: the nearest (a little further if the near one is packed)
                foreach (var kv in s.Memory)
                {
                    if (!kv.Value) continue;
                    float score = HorizDist(info[kv.Key], p) + BeansOnTile(kv.Key, b.NetId) * 1.2f;
                    if (score < best) { best = score; pick = kv.Key; }
                }
                if (s.Doomed && s.Tile >= 0) { }
                else if (pick >= 0) { if (s.Tile != pick) { s.Tile = pick; s.Sure = true; s.Why = "remembered"; NewSlot(s); } }
                else if (now >= shown + s.React + 0.6f || lastMoment)
                {
                    // 2. remember none: go where the others are heading (tiles with beans on or right next to them)
                    int crowdPick = -1; float crowdBest = float.MaxValue;
                    for (int k = 0; k < info.Count; k++)
                    {
                        int n = BeansOnTile(k, b.NetId);
                        if (n < 2) continue;
                        float score = HorizDist(info[k], p) - n * 1.5f;
                        if (score < crowdBest) { crowdBest = score; crowdPick = k; }
                    }
                    if (crowdPick >= 0) { if (s.Tile != crowdPick) { s.Tile = crowdPick; s.Why = "followed the others"; NewSlot(s); } }
                    else if (s.Tile < 0)
                    {
                        // 3. nobody's anywhere yet: a guess, among the tiles close by
                        var near = new List<int>();
                        for (int k = 0; k < info.Count; k++) if (HorizDist(info[k], p) < Math.Max(6f, PerfectMatchInfo.TileHalf * 5f)) near.Add(k);
                        if (near.Count == 0) for (int k = 0; k < info.Count; k++) near.Add(k);
                        s.Tile = near[_rng.Next(near.Count)]; s.Why = "guessed"; NewSlot(s);
                    }
                }
            }
            PmLogRound(now);
            if (s.Tile >= 0) TickGrab(b, tasks, p, now, ref move, false);           // only the deliberate grabs above, no random taps

            if (s.Tile >= 0)
            {
                // to our tile (each bot to its own bit of it, so a few fit), then stay on it
                Vector3 aim = info[s.Tile] + s.Slot;
                Vector3 to = aim - p; to.y = 0f;
                float d = to.magnitude;
                Vector3 toC = info[s.Tile] - p; toC.y = 0f;
                bool onIt = Math.Abs(toC.x) < PerfectMatchInfo.TileHalf - 0.25f && Math.Abs(toC.z) < PerfectMatchInfo.TileHalf - 0.25f;
                if (d > 0.25f) move = to.normalized * (onIt ? Mathf.Clamp01(d * 1.5f) : 1f);
                if (!onIt) Crowd(0.25f);                                             // squeeze past on the way
                else
                {
                    // On it: nobody stands like a statue. Shuffle about (a new spot on the tile every second or two), and
                    // shove whoever's next to us now and then, a bump or a grab, to knock them off.
                    if (now >= s.NextSlot) { s.NextSlot = now + 0.8f + (float)_rng.NextDouble() * 1.4f; NewSlot(s); }
                    if (now >= s.ShoveUntil + 0.6f && _rng.NextDouble() < 0.02 && NearestBean(b, p, 1.4f, out var vgo, out var vat))
                    {
                        Vector3 sd = vat - p; sd.y = 0f;
                        if (sd.sqrMagnitude > 0.01f)
                        {
                            s.ShoveDir = sd.normalized; s.ShoveUntil = now + 0.35f;
                            if (_rng.NextDouble() < 0.4) { b.GrabGo = vgo; b.GrabAt = vat + Vector3.up * 0.9f; b.GrabUntil = now + 0.5f; }   // grab and yank
                        }
                    }
                    // (pushing, but not off our own tile: no shove that takes us near its edge)
                    if (now < s.ShoveUntil)
                    {
                        Vector3 after = p + s.ShoveDir * 0.6f - info[s.Tile];
                        if (Math.Abs(after.x) < PerfectMatchInfo.TileHalf - 0.3f && Math.Abs(after.z) < PerfectMatchInfo.TileHalf - 0.3f) move = s.ShoveDir;
                    }
                    if (now >= s.NextHop) { s.NextHop = now + 2f + (float)_rng.NextDouble() * 3f; if (_rng.NextDouble() < 0.2 && now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.15f; }
                }
            }
            Apply();

            void Crowd(float k)
            {
                for (int c = 0; c < _crowdPos.Count; c++)
                {
                    if (_crowdId[c] == b.NetId) continue;
                    Vector3 dd = p - _crowdPos[c]; dd.y = 0f;
                    float dist = dd.magnitude;
                    if (dist > 0.01f && dist < 0.9f) move += dd / dist * (0.9f - dist) * k;
                }
            }
            void Apply()
            {
                if (move.sqrMagnitude > 1f) move.Normalize();
                if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
                if (jump != null) jump.isRequested = now < b.JumpUntil;
            }
        }

        private static void NewSlot(PmState s)
        {
            float h = Math.Max(0f, PerfectMatchInfo.TileHalf - 0.45f);
            s.Slot = new Vector3(((float)_rng.NextDouble() * 2f - 1f) * h, 0f, ((float)_rng.NextDouble() * 2f - 1f) * h);
        }

        // beans (bots and players) standing on a tile or right at its edge
        private static readonly List<(uint, Vector3, GameObject, bool)> _pmReal = new List<(uint, Vector3, GameObject, bool)>();
        private static float _pmRealAt = -1f;
        private static int BeansOnTile(int k, uint self)
        {
            var info = PerfectMatchInfo.Tiles;
            float lim = PerfectMatchInfo.TileHalf + 0.3f;
            int n = 0;
            for (int c = 0; c < _crowdPos.Count; c++)
            {
                if (_crowdId[c] == self) continue;
                Vector3 d = _crowdPos[c] - info[k];
                if (Math.Abs(d.x) < lim && Math.Abs(d.z) < lim && Math.Abs(d.y) < 2f) n++;
            }
            float now = Time.realtimeSinceStartup;
            if (now - _pmRealAt > 0.2f) { _pmRealAt = now; try { Players.RealPlayersEx(_pmReal); } catch { _pmReal.Clear(); } }
            foreach (var (_, pos, _, _) in _pmReal)
            {
                Vector3 d = pos - info[k];
                if (Math.Abs(d.x) < lim && Math.Abs(d.z) < lim && Math.Abs(d.y) < 2f) n++;
            }
            return n;
        }

        // once per round: how the bots chose (and, once the tiles have dropped, how many picked right)
        private static void PmLogRound(float now)
        {
            int round = PerfectMatchInfo.Round, key = PerfectMatchInfo.Generation * 100 + round;
            if (_pmLoggedKey != key && now > PerfectMatchInfo.TargetShownAt + 2.5f)
            {
                _pmLoggedKey = key;
                int rem = 0, fol = 0, gue = 0, none = 0, right = 0;
                foreach (var st in _pm.Values)
                {
                    if (st.Round != round) continue;
                    if (st.Tile < 0) none++; else if (st.Why == "remembered" || st.Why == "misremembered") rem++; else if (st.Why == "followed the others") fol++; else gue++;
                    if (st.Tile >= 0 && PerfectMatchInfo.Correct.Contains(st.Tile)) right++;
                }
                MelonLogger.Msg($"[pm] round {round + 1}: {rem} bot(s) going by memory, {fol} following the others, {gue} guessing, {none} undecided; {right} heading for a right tile");
            }
        }
    }
}
