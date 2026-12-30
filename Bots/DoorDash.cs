// Our own Door Dash brain (the game's DoorRushBotAI needs a NavMeshAgent and a tuning prefab this build doesn't have).
//
// The course runs from the start towards the finish through rows of doors. In each row a few doors break when you run
// into them, the rest are fake and bounce you. A bot does what a player does: heads for a door of the next row, and
// if it bounces, tries a neighbour. Doors that someone already broke are visible to everybody, so those get picked
// first. The bot never peeks at which doors are real before trying them.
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
        private class DoorRow
        {
            public float Along;                 // position along the course
            public Vector3[] Doors;             // door centres
            public bool[] Real;                 // breaks when run into (server knowledge, only used to "bounce")
            public bool[] Broken;               // broken already: anyone can see the hole
        }

        private class DdState
        {
            public int Row = -1, Door = -1;
            public bool[] Tried;
            public float RetargetAt = -1f, NextHop, LastAlong, LastProgressAt, UnstickUntil, UnstickSide, ArriveDive = -1f;
            public bool DiveThisDoor, Jumpy, WantOpen;
            public int BrokenSeen;
            public readonly HashSet<(int, int)> KnownFake = new HashSet<(int, int)>();   // (row, door) others found fake
            public float SlideUntil;
            public float BestAlong, StallSince = -1f, StallAlong, DivedAt = -10f, AimOff, NextShove, WeavePhase = -1f, WeaveFreq;
        }

        private static readonly List<DoorRow> _ddRows = new List<DoorRow>();
        private static readonly Dictionary<uint, DdState> _dd = new Dictionary<uint, DdState>();
        private static Vector3 _ddFwd = Vector3.forward, _ddFinish;
        private static bool _ddBuilt; private static float _ddNextBuild, _ddNextBreakScan;
        private static readonly List<(Vector3 pos, RealDoorController ctl)> _ddRealDoors = new List<(Vector3, RealDoorController)>();

        private static void DoorDashReset() { _ddPrevAlong.Clear(); _ddRows.Clear(); _dd.Clear(); _ddBuilt = false; _ddNextBuild = 0f; _ddRealDoors.Clear(); }

        // read the level's door rows (once the randomiser has picked the real doors)
        private static void DoorDashBuild(float now)
        {
            if (_ddBuilt || now < _ddNextBuild) return;
            _ddNextBuild = now + 1f;
            try
            {
                var rows = new List<DoorRow>();
                foreach (var r in UnityEngine.Object.FindObjectsOfType<COMMON_FakeDoorRandomiser>())
                {
                    if (!StartPositions.InLevel(r) || r._DoorList == null || r._DoorList.Count == 0) continue;
                    var idx = r._openDoorIndexes;
                    if (idx == null || idx.Length == 0) return;           // not randomised yet: try again in a second
                    int n = r._DoorList.Count;
                    var row = new DoorRow { Doors = new Vector3[n], Real = new bool[n], Broken = new bool[n] };
                    for (int i = 0; i < n; i++)
                    {
                        var d = r._DoorList[i];
                        Transform t = null;
                        try { t = d._doorPosition; } catch { }
                        row.Doors[i] = (t != null ? t : d.transform).position;
                    }
                    foreach (int k in idx) if (k >= 0 && k < n) row.Real[k] = true;
                    rows.Add(row);
                }
                if (rows.Count == 0) return;

                // which way the course runs: from the start towards the finish (or the far door row)
                var (smin, smax) = StartPositions.Bounds();
                Vector3 start = (smin + smax) * 0.5f;
                var fin = Round.FinishZones;
                if (fin != null && fin.Count > 0)
                {
                    Vector3 c = Vector3.zero; foreach (var z in fin) c += z.center; _ddFinish = c / fin.Count;
                }
                else
                {
                    Vector3 far = start; float fd = 0f;
                    foreach (var row in rows) foreach (var d in row.Doors) { float dd = (d - start).sqrMagnitude; if (dd > fd) { fd = dd; far = d; } }
                    _ddFinish = far;
                }
                Vector3 f = _ddFinish - start; f.y = 0f;
                _ddFwd = f.sqrMagnitude > 1f ? f.normalized : Vector3.forward;
                foreach (var row in rows)
                {
                    Vector3 c = Vector3.zero; foreach (var d in row.Doors) c += d; c /= row.Doors.Length;
                    row.Along = Vector3.Dot(c, _ddFwd);
                }
                rows.Sort((a, b2) => a.Along.CompareTo(b2.Along));
                // Trust what's physically there over the index list: a door slot is real if a breakable door was
                // built at it. (If the two disagree, the bots used to push forever on a door they thought was real.)
                var realDoors = new List<Vector3>();
                foreach (var rd in UnityEngine.Object.FindObjectsOfType<RealDoorController>())
                    if (StartPositions.InLevel(rd)) realDoors.Add(rd.transform.position);
                if (realDoors.Count > 0)
                {
                    int mismatch = 0; float worst = 0f;
                    foreach (var row in rows)
                        for (int i = 0; i < row.Doors.Length; i++)
                        {
                            float best = float.MaxValue;
                            foreach (var rp in realDoors) { Vector3 d = rp - row.Doors[i]; d.y = 0f; best = Math.Min(best, d.magnitude); }
                            bool phys = best < 1.5f;
                            if (phys) worst = Math.Max(worst, best);
                            if (phys != row.Real[i]) mismatch++;
                            row.Real[i] = phys;
                        }
                    MelonLogger.Msg($"[bots] Door Dash: {realDoors.Count} breakable door(s) found in the level, {mismatch} slot(s) disagreed with the index list, door offset up to {worst:0.00} m");
                }
                else MelonLogger.Msg("[bots] Door Dash: no breakable door objects found yet, using the index list");
                _ddRows.Clear(); _ddRows.AddRange(rows);
                _ddBuilt = true;
                var sb = new System.Text.StringBuilder($"[bots] Door Dash: {rows.Count} door row(s), course runs ({_ddFwd.x:0.00},{_ddFwd.z:0.00}):");
                foreach (var row in rows) sb.Append($" [{row.Doors.Length} doors, {Array.FindAll(row.Real, x => x).Length} real]");
                MelonLogger.Msg(sb.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[bots] Door Dash rows: " + e.Message); _ddNextBuild = now + 5f; }
        }

        // doors somebody already broke (the real door's pieces fly off and the hole is open for everyone)
        // The crowd's shared memory of which doors are open. Watching the door objects alone wasn't enough (a door
        // you break on your own screen may never break in the server's copy of the level), so also: anybody, bot or
        // real player, who goes THROUGH a row proves the door they went through is open, for every bot at once.
        private static readonly Dictionary<long, float> _ddPrevAlong = new Dictionary<long, float>();
        private static readonly List<(Vector3, GameObject)> _ddRealTmp = new List<(Vector3, GameObject)>();
        private static void DoorDashWatchCrossings()
        {
            Vector3 right = Vector3.Cross(Vector3.up, _ddFwd);
            void Saw(long key, Vector3 pos)
            {
                float along = Vector3.Dot(pos, _ddFwd);
                if (_ddPrevAlong.TryGetValue(key, out float prev))
                    foreach (var row in _ddRows)
                    {
                        if (!(prev < row.Along - 0.2f && along > row.Along + 0.3f)) continue;
                        // went through this row: the door slot closest sideways is open
                        int best = -1; float bd = 1.6f;
                        for (int i = 0; i < row.Doors.Length; i++)
                        {
                            float d = Math.Abs(Vector3.Dot(row.Doors[i] - pos, right));
                            if (d < bd) { bd = d; best = i; }
                        }
                        if (best >= 0 && !row.Broken[best])
                        {
                            row.Broken[best] = true;
                            MelonLogger.Msg($"[bots] Door Dash: someone went through door {best + 1} of row {_ddRows.IndexOf(row) + 1}, everyone knows it's open now");
                        }
                    }
                _ddPrevAlong[key] = along;
            }
            foreach (var o in _bots.Values)
                if (o.Agent != null) Saw(o.NetId, o.Agent.transform.position);
            Players.RealPlayers(_ddRealTmp);
            foreach (var (pos, go) in _ddRealTmp)
                if (go != null) Saw(-1 - (long)go.GetInstanceID(), pos);
        }

        private static void DoorDashScanBroken(float now)
        {
            if (now < _ddNextBreakScan) return;
            _ddNextBreakScan = now + 0.1f;
            try { DoorDashWatchCrossings(); } catch (Exception e) { MelonLogger.Warning("[bots] door crossings: " + e.Message); }
            try
            {
                if (_ddRealDoors.Count == 0)
                    foreach (var rd in UnityEngine.Object.FindObjectsOfType<RealDoorController>())
                        if (StartPositions.InLevel(rd)) _ddRealDoors.Add((rd.transform.position, rd));
                foreach (var (pos, ctl) in _ddRealDoors)
                {
                    bool broken;
                    try { broken = ctl == null || ctl._hasBroken; } catch { broken = true; }
                    if (!broken) continue;
                    // mark the closest door slot as broken
                    foreach (var row in _ddRows)
                        for (int i = 0; i < row.Doors.Length; i++)
                            if (row.Real[i] && !row.Broken[i] && (row.Doors[i] - pos).sqrMagnitude < 4f) row.Broken[i] = true;
                }
            }
            catch { }
        }

        private static void DoorDashThink(Bot b, MotorTaskCollection tasks, float now)
        {
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            Vector3 p = b.Agent.transform.position;
            DoorDashBuild(now);
            if (!_ddBuilt) return;
            DoorDashScanBroken(now);
            if (!_dd.TryGetValue(b.NetId, out var s)) { _dd[b.NetId] = s = new DdState { LastAlong = Vector3.Dot(p, _ddFwd), LastProgressAt = now, NextHop = now + 1f + (float)_rng.NextDouble() * 4f, Jumpy = _rng.NextDouble() < 0.3 }; }

            Vector3 right = Vector3.Cross(Vector3.up, _ddFwd);
            float along = Vector3.Dot(p, _ddFwd);

            // the next row we haven't gone through yet
            int rowIdx = -1;
            for (int i = 0; i < _ddRows.Count; i++) if (along < _ddRows[i].Along + 0.9f) { rowIdx = i; break; }
            if (rowIdx != s.Row)
            {
                s.Row = rowIdx; s.Door = -1; s.Tried = rowIdx >= 0 ? new bool[_ddRows[rowIdx].Doors.Length] : null; s.StallSince = -1f;
                if (s.Tried != null) foreach (var (kr, kd) in s.KnownFake) if (kr == rowIdx && kd < s.Tried.Length) s.Tried[kd] = true;   // heard about these earlier
                s.BrokenSeen = rowIdx >= 0 ? CountBroken(_ddRows[rowIdx]) : 0; s.WantOpen = false;
            }

            Vector3 move = Vector3.zero;
            if (rowIdx < 0)
            {
                // all rows done: run for the finish
                Vector3 d = _ddFinish - p; d.y = 0f;
                move = d.sqrMagnitude > 0.25f ? d.normalized : _ddFwd;
            }
            else
            {
                var row = _ddRows[rowIdx];
                // A door of THIS row just opened (someone broke it while we were still on our way to a closed one):
                // most players notice and switch to it, unless they're already right at their own door.
                int brokenNow = CountBroken(row);
                if (brokenNow > s.BrokenSeen)
                {
                    s.BrokenSeen = brokenNow;
                    if (s.Door >= 0 && !row.Broken[s.Door] && Vector3.Dot(row.Doors[s.Door] - p, _ddFwd) > 1.5f && _rng.NextDouble() < 0.85)
                    {
                        s.Door = -1; s.WantOpen = true;
                        s.RetargetAt = now + 0.2f + (float)_rng.NextDouble() * 0.4f;   // a moment to notice
                    }
                }
                if (s.Door < 0 && now >= s.RetargetAt) s.Door = PickDoor(b, s, row, p, right);
                if (s.Door >= 0)
                {
                    Vector3 to = row.Doors[s.Door] - p;
                    float lat = Vector3.Dot(to, right), dist = Vector3.Dot(to, _ddFwd);
                    float aimLat = lat + s.AimOff;                      // everyone aims at their own bit of the door
                    // Run straight AT that spot from wherever we are (diagonals and all), full tilt. Only right at the
                    // door, if we're still off to the side, slide over so we don't faceplant the pillar next to it.
                    if (dist > 1.8f || Math.Abs(aimLat) < 0.9f)
                    {
                        Vector3 t = right * aimLat + _ddFwd * (dist + 1.5f);
                        move = t.normalized;
                    }
                    else move = right * Mathf.Sign(aimLat) + _ddFwd * 0.3f;
                    // nobody runs a laser-straight line: a lazy weave on the open floor, gone near the door
                    if (s.WeavePhase < 0f) { s.WeavePhase = (float)_rng.NextDouble() * 6.28f; s.WeaveFreq = 1.2f + (float)_rng.NextDouble() * 1.5f; }
                    if (dist > 5f) move += right * Mathf.Sin(now * s.WeaveFreq + s.WeavePhase) * 0.45f;
                    // Ran into a fake door: it stops us dead or knocks us back. Notice that quickly (a player sees the
                    // bounce right away): touching it, or no headway / pushed back for a third of a second right at it.
                    bool atDoor = dist < 4.5f && Math.Abs(lat) < 1.8f;
                    if (atDoor && along > s.BestAlong) s.BestAlong = along;
                    if (!atDoor) s.StallSince = -1f;
                    else if (s.StallSince < 0f || along > s.StallAlong + 0.15f) { s.StallSince = now; s.StallAlong = along; }
                    bool stalled = atDoor && s.StallSince > 0f && now - s.StallSince > 0.35f && now - s.DivedAt > 1.3f;
                    bool knockedBack = atDoor && along < s.BestAlong - 0.3f;
                    // Wedged in the corner between the door and the pillar next to it (aimed too close to the edge, or
                    // got shoved there): stop aiming at the edge, slide to the middle of the door, then go again.
                    if (atDoor && dist < 2.5f && Math.Abs(lat) > 0.45f && s.StallSince > 0f && now - s.StallSince > 0.3f && now >= s.SlideUntil)
                    {
                        s.AimOff = 0f;
                        s.SlideUntil = now + 0.5f;
                        s.StallSince = now; s.StallAlong = along;     // give the slide a chance before calling it stuck again
                    }
                    if (now < s.SlideUntil) move = right * Mathf.Clamp(lat * 2.5f, -1f, 1f) + _ddFwd * 0.15f;
                    // Stuck against the door's foot (a missed jump, a bump): a player hits jump again right away instead of
                    // jogging into the step. Blocked at the door for a fifth of a second: jump.
                    if (atDoor && dist < 2.5f && s.StallSince > 0f && now - s.StallSince > Tune("-fgdd_rejump", 0.2f)
                        && now - s.DivedAt > 1.3f && now >= b.JumpUntil + 0.4f)
                        b.JumpUntil = now + 0.2f;
                    // and whatever the door is: shoving at it for 2 s without getting anywhere means pick another
                    bool givingUp = atDoor && s.StallSince > 0f && now - s.StallSince > 2f && now - s.DivedAt > 1.3f;
                    if (atDoor && ((!row.Real[s.Door] && (dist < 1.3f || knockedBack || stalled)) || givingUp))
                    {
                        s.Tried[s.Door] = true;
                        if (!row.Real[s.Door]) ShareFakeDoor(b.NetId, rowIdx, s.Door, now);   // "this one's fake!" (40% hear it)
                        s.Door = -1;
                        s.RetargetAt = now + 0.1f + (float)_rng.NextDouble() * 0.25f;
                        s.StallSince = -1f; s.BestAlong = float.MinValue;
                        move = -_ddFwd * 0.5f;
                    }
                    // 25%: jump-dive into the door instead of running into it
                    else if (s.DiveThisDoor && dist > 2.2f && dist < 3.5f && Math.Abs(aimLat) < 0.6f && now >= b.JumpUntil + 0.5f)
                    {
                        s.DiveThisDoor = false;
                        b.JumpUntil = now + 0.15f; s.ArriveDive = now + 0.2f; s.DivedAt = now;
                    }
                }
                else move = _ddFwd * 0.3f;   // looking around for a door
            }

            // CHAOS at the door: someone right in front of us and we're not getting anywhere? Don't wait your turn:
            // jump on them, dive past, grab them out of the way, or barge round the side.
            if (rowIdx >= 0 && now >= s.NextShove && now - s.LastProgressAt > 0.4f)
            {
                int ahead = -1; float aheadD = 1.4f;
                for (int c = 0; c < _crowdPos.Count; c++)
                {
                    if (_crowdId[c] == b.NetId) continue;
                    Vector3 d = _crowdPos[c] - p; d.y = 0f;
                    float dd = d.magnitude;
                    if (dd < aheadD && Vector3.Dot(d, _ddFwd) > dd * 0.5f) { aheadD = dd; ahead = c; }
                }
                if (ahead >= 0)
                {
                    s.NextShove = now + 0.6f + (float)_rng.NextDouble() * 0.8f;
                    double roll = _rng.NextDouble();
                    if (roll < 0.40) { if (now >= b.JumpUntil + 0.3f) b.JumpUntil = now + 0.2f; }                 // climb over
                    else if (roll < 0.55 && now - s.DivedAt > 1.3f) { b.JumpUntil = now + 0.15f; s.ArriveDive = now + 0.2f; s.DivedAt = now; }
                    else if (roll < 0.80 && NearestBean(b, p, 1.6f, out b.GrabGo, out b.GrabAt)) b.GrabUntil = now + 0.5f;   // yank them
                    else { s.UnstickUntil = now + 0.5f; s.UnstickSide = _rng.Next(2) == 0 ? -1f : 1f; }       // barge round
                }
            }

            // stuck (crowd at a door, a ledge): hop and shuffle sideways for a moment
            if (along > s.LastAlong + 0.5f) { s.LastAlong = along; s.LastProgressAt = now; }
            else if (now - s.LastProgressAt > 2f && now >= s.UnstickUntil)
            {
                s.UnstickUntil = now + 0.8f; s.UnstickSide = _rng.Next(2) == 0 ? -1f : 1f; s.LastProgressAt = now;
                if (now >= b.JumpUntil + 0.5f) b.JumpUntil = now + 0.15f;
            }
            if (now < s.UnstickUntil) move += right * s.UnstickSide * 0.8f;

            // a little elbow room while running between rows; none at the doors: that's where the shoving happens
            bool nearDoor = rowIdx >= 0 && _ddRows[rowIdx].Along - along < 6f;
            if (!nearDoor)
                for (int c = 0; c < _crowdPos.Count; c++)
                {
                    if (_crowdId[c] == b.NetId) continue;
                    Vector3 d = p - _crowdPos[c]; d.y = 0f;
                    float dist = d.magnitude;
                    if (dist > 0.01f && dist < 1f) move += d / dist * (1f - dist) * 0.3f;
                }
            if (move.sqrMagnitude > 1f) move.Normalize();

            // hops while running, like players do; some bots are the jump-spamming kind
            if (now >= s.NextHop)
            {
                s.NextHop = now + (s.Jumpy ? 0.8f + (float)_rng.NextDouble() * 1.5f : 2f + (float)_rng.NextDouble() * 4f);
                if (_rng.NextDouble() < (s.Jumpy ? 0.7 : 0.35) && now >= b.JumpUntil + 0.5f && now - s.DivedAt > 1.3f) b.JumpUntil = now + 0.15f;
            }
            if (s.ArriveDive > 0f && now >= s.ArriveDive) { b.DiveUntil = now + 0.15f; s.ArriveDive = -1f; }

            TickGrab(b, tasks, p, now, ref move, true);
            if (mv != null) { mv.DesiredMove = move; mv.isRequested = move.sqrMagnitude > 0.0001f; }
            if (jump != null) jump.isRequested = now < b.JumpUntil;
            var dive = tasks.GetTask<MotorTaskDive>();
            if (dive != null) dive.isRequested = now < b.DiveUntil;
        }

        // A bot bounced off a fake door. Players see that and avoid it, but not all of them are watching: each other
        // bot has a 40% chance to take note, whether it's at that row already or still on its way to it.
        private static void ShareFakeDoor(uint finder, int row, int door, float now)
        {
            float chance = Tune("-fgdd_share", 0.40f);
            foreach (var kv in _dd)
            {
                if (kv.Key == finder || kv.Value.Row > row || _rng.NextDouble() >= chance) continue;
                var o = kv.Value;
                o.KnownFake.Add((row, door));
                if (o.Row == row && o.Tried != null)
                {
                    o.Tried[door] = true;
                    // was heading for it: change course after a moment
                    if (o.Door == door) { o.Door = -1; o.RetargetAt = now + 0.2f + (float)_rng.NextDouble() * 0.4f; }
                }
            }
        }

        private static int CountBroken(DoorRow row) { int k = 0; foreach (bool x in row.Broken) if (x) k++; return k; }

        // Which door of this row to go for: an open one if anybody broke one (most of the time), otherwise a door we
        // haven't tried, nearer ones more likely, crowded ones less likely.
        private static int PickDoor(Bot b, DdState s, DoorRow row, Vector3 p, Vector3 right)
        {
            int n = row.Doors.Length;
            // First pick for this row: everyone pours out of the same few holes, so picking by where we stand sent
            // them all in single file to the same doors. Players fan out: decide from a spot somewhere off to the
            // side of us (more often near, sometimes across the course), then go for a door near THAT spot.
            if (!s.WantOpen && Array.IndexOf(s.Tried, true) < 0)
                p += right * (((float)(_rng.NextDouble() + _rng.NextDouble()) - 1f) * Tune("-fgdd_spread", 7f));
            int nearestBroken = -1; float nb = float.MaxValue;
            for (int i = 0; i < n; i++)
                if (row.Broken[i]) { float d = Math.Abs(Vector3.Dot(row.Doors[i] - p, right)); if (d < nb) { nb = d; nearestBroken = i; } }
            s.DiveThisDoor = _rng.NextDouble() < Tune("-fgdd_dive", 0.25f);
            s.BestAlong = float.MinValue; s.StallSince = -1f;
            s.AimOff = ((float)_rng.NextDouble() - 0.5f) * Tune("-fgdd_doorwidth", 1.4f);   // anywhere across the door, not the dead centre
            bool wantOpen = s.WantOpen; s.WantOpen = false;
            if (nearestBroken >= 0 && (wantOpen ? nb < 15f : nb < 8f && _rng.NextDouble() < 0.65))
            {
                // an open door: the closest one, or the next closest open one (half the time, if there is one)
                int second = -1; float sb = float.MaxValue;
                for (int i = 0; i < n; i++)
                    if (row.Broken[i] && i != nearestBroken) { float d = Math.Abs(Vector3.Dot(row.Doors[i] - p, right)); if (d < sb) { sb = d; second = i; } }
                return second >= 0 && sb < nb + 5f && _rng.Next(2) == 0 ? second : nearestBroken;
            }

            // otherwise one of the two closest doors we haven't tried, 50/50
            int c1 = -1, c2 = -1; float d1 = float.MaxValue, d2 = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                if (s.Tried[i]) continue;
                float d = Math.Abs(Vector3.Dot(row.Doors[i] - p, right));
                if (d < d1) { c2 = c1; d2 = d1; c1 = i; d1 = d; }
                else if (d < d2) { c2 = i; d2 = d; }
            }
            if (c1 >= 0) return c2 >= 0 && _rng.Next(2) == 0 ? c2 : c1;

            // the door in front of you, sometimes its neighbour: nobody crosses the whole course to try a far door
            float minLat = float.MaxValue;
            for (int i = 0; i < n; i++) if (!s.Tried[i]) minLat = Math.Min(minLat, Math.Abs(Vector3.Dot(row.Doors[i] - p, right)));
            var w = new float[n]; float sum = 0f;
            for (int i = 0; i < n; i++)
            {
                if (s.Tried[i]) continue;
                float lat = Math.Abs(Vector3.Dot(row.Doors[i] - p, right));
                if (lat > minLat + 4f) continue;
                int crowd = 0;
                foreach (var o in _dd)
                    if (o.Key != b.NetId && o.Value.Row == s.Row && o.Value.Door == i) crowd++;
                w[i] = Mathf.Exp(-(lat - minLat) / 1.5f) / (1f + crowd * 0.3f);
                sum += w[i];
            }
            if (sum <= 0f) { Array.Clear(s.Tried, 0, n); return _rng.Next(n); }   // tried them all (someone else broke it meanwhile?): start over
            double roll = _rng.NextDouble() * sum;
            for (int i = 0; i < n; i++) { if (w[i] <= 0f) continue; roll -= w[i]; if (roll <= 0) return i; }
            return n - 1;
        }
    }
}
