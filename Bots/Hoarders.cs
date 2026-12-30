// Hoarders (round_ballhogs_40_pl_vault, FallGuy_BallHogs_01): our ball-hoarding brain (22 Nov).
//
// The level (read off the level file, and again from the live objects when the round starts): three hexagons 72 m
// across, one per team (ScoreZone0/1/2, a TeamZone each, 10 m tall triggers), meeting at one corner in the middle of the
// arena (52, 7). Seven light balls (PB_HoardersBall_Neutral: r 3 m, 1.25 kg) start around that middle; a ball counts
// for the zone its centre is in (its own little trigger, ExclusiveScoreAwarder, 1 point). Every ball is always in
// somebody's zone: there are no neutral balls, only ours and theirs. The floor's shape (flat, the slopes up to the
// walls, the walls) isn't in the files we have, so it's measured when the round loads: a ray down every 2 m.
//
// How they play: about 20% of the team stays in its own colour to defend the balls and put them in the corner, while the
// rest goes out to take balls. So per team:
//   - defenders (a fifth of the team, at least one): push our balls into our zone's far corner (the flat floor of our
//     zone furthest from the other two zones), tackle anyone from another team who comes in near our balls, and
//     otherwise stand between the pile and the middle;
//   - attackers: the rest. Each goes for a ball in another team's zone (near ones first, ones close to our side, not
//     crowded, a little more for the leading team's) and pushes it home towards the corner until it's well inside our
//     zone (then it's the defenders'); with no ball to push, tackle someone who's pushing one. Spread out: a raider or
//     two go for the balls nobody's at, then one a ball, only then two (three on a big team) on the same one.
// Logged as [hoarders-ai], also to UserData/HoardersAI.log: the zones, the corner each team piles its balls in, a map
// of the floor, roles, every ball that changes zone, a summary every 10 s, bots that don't move.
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
        public static bool IsHoardersRound => Show.CurrentRound == "round_ballhogs_40_pl_vault";

        private const int HoAttack = 0, HoDefend = 1;
        private static readonly string[] HoRoleName = { "attacker", "defender" };
        private const float HoRun = 9.0f, HoCell = 2f;

        private class HoZone
        {
            public int Team; public Vector3 C; public float R, Apo; public bool PointyX = true;
            public Vector3 Stash; public float StashDepth; public bool StashFromFloor;
        }
        private class HoBall { public Rigidbody Rb; public Vector3 Pos, Vel; public float R = 3f; public int Zone = -1, Id; public float Depth; }
        private class HoState
        {
            public int Team = -1, Role = HoAttack, DefIndex;
            public float Speed = 1f, React, Skill;
            public HoBall Ball; public float Slot, SlotBias, SlotBiasUntil, StallSince = -1f;
            public Vector3 Pos, LastDir, LastPos, StuckDir;
            public float LastMoveCheck, StuckUntil, DiveUntil, NextDive, JumpUntil, RoundSide = 1f;
            public string Doing = "";
            public uint TackleId; public float TackleSince = -1f, HoldSince = -1f, NoTackleUntil;
            public Vector3 StillPos; public float StillSince = -1f, StillLogAt;
        }

        private static readonly Dictionary<uint, HoState> _ho = new Dictionary<uint, HoState>();
        private static readonly List<HoBall> _hoBalls = new List<HoBall>();
        private static readonly List<HoZone> _hoZones = new List<HoZone>();
        private static readonly List<(uint id, int team, Vector3 p, GameObject go)> _hoBeans = new List<(uint, int, Vector3, GameObject)>();
        private static readonly List<(uint, Vector3, GameObject, bool)> _hoReal = new List<(uint, Vector3, GameObject, bool)>();
        private static readonly Dictionary<string, int> _hoDoingFrames = new Dictionary<string, int>();
        private static Vector3 _hoMid;
        private static float _hoBaseY = float.NaN, _hoBallsAt = -1f, _hoBeansAt = -1f, _hoPlanAt = -1f, _hoLogAt, _hoStartAt = -1f;
        private static int _hoFrame = -1, _hoRolesFor, _hoBallIds;
        private static bool _hoRolesSet, _hoZonesRead, _hoLogHeader;
        private static int _hoPushes, _hoDives, _hoTackles, _hoHolds, _hoStills, _hoStillLogs, _hoMoveLogs, _hoRaids;
        // the floor: a cell every 2 m over the three zones. Kind: 0 not measured, 1 flat, 2 slope, 3 wall / high, 4 nothing
        private static float _hoX0, _hoZ0; private static int _hoNx, _hoNz, _hoGridAt = -1; private static bool _hoGridDone;
        private static float[] _hoFloor; private static byte[] _hoKind;

        private static string HoLogFile => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "HoardersAI.log");
        internal static void HoLog(string msg)
        {
            MelonLogger.Msg(msg);
            try
            {
                if (!_hoLogHeader) { _hoLogHeader = true; AiLogs.Header("HoardersAI"); }
                AiLogs.Line("HoardersAI", msg);
            }
            catch { }
        }

        private static void HoardersReset()
        {
            _ho.Clear(); _hoBalls.Clear(); _hoZones.Clear(); _hoBeans.Clear(); _hoDoingFrames.Clear();
            _hoBaseY = float.NaN; _hoBallsAt = _hoBeansAt = _hoPlanAt = -1f; _hoLogAt = 0f; _hoStartAt = -1f;
            _hoFrame = -1; _hoRolesFor = 0; _hoBallIds = 0; _hoRolesSet = _hoZonesRead = _hoLogHeader = false;
            _hoPushes = _hoDives = _hoTackles = _hoHolds = _hoStills = _hoStillLogs = _hoMoveLogs = _hoRaids = 0;
            _hoGridAt = -1; _hoGridDone = false; _hoFloor = null; _hoKind = null;
        }

        private static void HoardersSetup(Bot b)
        {
            var s = new HoState
            {
                Team = Round.TeamOfPlaying(b.NetId),
                Speed = 0.93f + (float)_rng.NextDouble() * 0.07f,
                React = 0.2f + (float)_rng.NextDouble() * 0.35f,
                Skill = Skilled(0.4f + (float)_rng.NextDouble() * 0.6f),
            };
            _ho[b.NetId] = s;
            if (b.Fgcc != null && s.Team >= 0) b.Fgcc.SetTeamID(s.Team);
            MelonLogger.Msg($"[bots] bot {b.NetId}: Hoarders (our ball-hoarding brain), team {s.Team}");
        }

        private static Vector3 HoFlat(Vector3 v) => new Vector3(v.x, 0f, v.z);
        private static float HoDist(Vector3 a, Vector3 c) { float dx = a.x - c.x, dz = a.z - c.z; return Mathf.Sqrt(dx * dx + dz * dz); }

        // ---- the zones: hexagons. Inside = within the apothem across each of its three pairs of sides ----
        private static float HoMargin(HoZone z, Vector3 p)
        {
            float dx = p.x - z.C.x, dz = p.z - z.C.z, m;
            if (z.PointyX) m = Math.Max(Math.Abs(dz), Math.Max(Math.Abs(0.866f * dx + 0.5f * dz), Math.Abs(-0.866f * dx + 0.5f * dz)));
            else m = Math.Max(Math.Abs(dx), Math.Max(Math.Abs(0.5f * dx + 0.866f * dz), Math.Abs(0.5f * dx - 0.866f * dz)));
            return z.Apo - m;                                    // >= 0 inside, how far in from the nearest side
        }
        private static int HoZoneOf(Vector3 p)
        {
            int best = -1; float bm = 0f;
            foreach (var z in _hoZones) { float m = HoMargin(z, p); if (m >= 0f && (best < 0 || m > bm)) { bm = m; best = z.Team; } }
            return best;
        }
        // how far a point inside team t's zone is from the other zones (the way the others come in)
        private static float HoDepth(int team, Vector3 p)
        {
            float d = float.MaxValue;
            foreach (var z in _hoZones) if (z.Team != team) d = Math.Min(d, Math.Max(0f, -HoMargin(z, p)));
            return d == float.MaxValue ? 0f : d;
        }
        private static HoZone HoZoneFor(int team) { foreach (var z in _hoZones) if (z.Team == team) return z; return null; }

        private static void HoReadZones()
        {
            if (_hoZonesRead) return;
            _hoZonesRead = true;
            try
            {
                float minY = float.MaxValue;
                foreach (var tz in UnityEngine.Object.FindObjectsOfType<TeamZone>())
                {
                    if (tz == null || !StartPositions.InLevel(tz)) continue;
                    var col = tz.GetComponent<Collider>() ?? tz.GetComponentInChildren<Collider>();
                    if (col == null) continue;
                    var bb = col.bounds;
                    var z = new HoZone { Team = tz.TeamID, C = new Vector3(bb.center.x, bb.min.y, bb.center.z) };
                    z.PointyX = bb.extents.x >= bb.extents.z;
                    z.R = Math.Max(bb.extents.x, bb.extents.z); z.Apo = Math.Min(bb.extents.x, bb.extents.z);
                    _hoZones.Add(z); minY = Math.Min(minY, bb.min.y);
                }
                if (_hoZones.Count == 0) { HoLog("[hoarders-ai] no team zones in the level"); return; }
                _hoZones.Sort((a, c) => a.Team.CompareTo(c.Team));
                Vector3 m = Vector3.zero; foreach (var z in _hoZones) m += z.C; _hoMid = m / _hoZones.Count;
                _hoBaseY = minY + 0.7f;
                foreach (var z in _hoZones)
                {
                    // until the floor's measured: halfway out to the far corner
                    Vector3 away = HoFlat(z.C - _hoMid); away = away.sqrMagnitude > 0.01f ? away.normalized : Vector3.forward;
                    z.Stash = z.C + away * z.R * 0.45f; z.Stash.y = _hoBaseY;
                    HoLog($"[hoarders-ai] team {z.Team}'s zone: a hexagon round ({z.C.x:0.0}, {z.C.z:0.0}), {z.R:0.0} m to its corners, {z.Apo:0.0} m to its sides");
                }
                HoLog($"[hoarders-ai] the zones meet at ({_hoMid.x:0.0}, {_hoMid.z:0.0}); floor about y {_hoBaseY:0.0}");
            }
            catch (Exception e) { HoLog("[hoarders-ai] reading the zones: " + e.Message); }
        }

        // ---- the floor, a few hundred rays a frame (during the intro) ----
        private static int HoCellOf(Vector3 p)
        {
            if (_hoKind == null) return -1;
            int i = Mathf.FloorToInt((p.x - _hoX0) / HoCell), k = Mathf.FloorToInt((p.z - _hoZ0) / HoCell);
            if (i < 0 || k < 0 || i >= _hoNx || k >= _hoNz) return -1;
            return k * _hoNx + i;
        }
        private static byte HoKindAt(Vector3 p) { int c = HoCellOf(p); return c < 0 ? (byte)4 : _hoKind[c]; }
        // somewhere a bean can't go: a wall, or no floor (until the floor's measured, anywhere inside a zone is fine)
        private static bool HoBlocked(Vector3 p)
        {
            if (!_hoGridDone) return HoZoneOf(p) < 0;
            byte k = HoKindAt(p); return k == 3 || k == 4;
        }

        private static void HoGridStep(int budget)
        {
            if (_hoGridDone || _hoZones.Count == 0) return;
            if (_hoKind == null)
            {
                float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
                foreach (var z in _hoZones) { x0 = Math.Min(x0, z.C.x - z.R); x1 = Math.Max(x1, z.C.x + z.R); z0 = Math.Min(z0, z.C.z - z.R); z1 = Math.Max(z1, z.C.z + z.R); }
                _hoX0 = x0 - 2f; _hoZ0 = z0 - 2f;
                _hoNx = Mathf.CeilToInt((x1 - x0 + 4f) / HoCell); _hoNz = Mathf.CeilToInt((z1 - z0 + 4f) / HoCell);
                _hoFloor = new float[_hoNx * _hoNz]; _hoKind = new byte[_hoNx * _hoNz];
                _hoGridAt = 0;
            }
            int n = _hoNx * _hoNz, end = Math.Min(n, _hoGridAt + budget);
            for (int c = _hoGridAt; c < end; c++)
            {
                float x = _hoX0 + (c % _hoNx + 0.5f) * HoCell, z = _hoZ0 + (c / _hoNx + 0.5f) * HoCell;
                float best = float.NaN;
                try
                {
                    // the highest fixed thing under here that isn't way up (a ceiling or an invisible cap is ignored;
                    // beans and balls have rigidbodies and are skipped)
                    foreach (var h in Physics.RaycastAll(new Vector3(x, _hoBaseY + 30f, z), Vector3.down, 50f, -1, QueryTriggerInteraction.Ignore))
                    {
                        if (h.collider == null || h.collider.attachedRigidbody != null) continue;
                        float y = h.point.y;
                        if (y > _hoBaseY + 12f) continue;
                        if (float.IsNaN(best) || y > best) best = y;
                    }
                }
                catch { }
                _hoFloor[c] = best;
            }
            _hoGridAt = end;
            if (_hoGridAt < n) return;
            _hoGridDone = true;
            HoGridFinish();
        }

        private static void HoGridFinish()
        {
            int n = _hoNx * _hoNz;
            // the floor's height: what's under the middle of the three zones, mostly
            var near = new List<float>();
            for (int c = 0; c < n; c++)
            {
                if (float.IsNaN(_hoFloor[c])) continue;
                Vector3 q = new Vector3(_hoX0 + (c % _hoNx + 0.5f) * HoCell, 0f, _hoZ0 + (c / _hoNx + 0.5f) * HoCell);
                foreach (var z in _hoZones) if (HoDist(q, z.C) < 14f) { near.Add(_hoFloor[c]); break; }
            }
            if (near.Count > 10) { near.Sort(); _hoBaseY = near[near.Count / 2]; }
            int[] count = new int[5];
            for (int c = 0; c < n; c++)
            {
                float f = _hoFloor[c];
                byte k = float.IsNaN(f) || f < _hoBaseY - 2f ? (byte)4 : Math.Abs(f - _hoBaseY) < 0.4f ? (byte)1 : f - _hoBaseY < 2.5f ? (byte)2 : (byte)3;
                _hoKind[c] = k; count[k]++;
            }
            HoLog($"[hoarders-ai] floor measured ({_hoNx}x{_hoNz} cells of {HoCell:0} m): {count[1]} flat at y {_hoBaseY:0.0}, {count[2]} sloped, {count[3]} wall, {count[4]} nothing");
            // each team's corner: the flat floor of its zone furthest from the other zones, with room for a ball round it
            foreach (var z in _hoZones)
            {
                float bestD = -1f; Vector3 bestP = z.Stash;
                for (int c = 0; c < n; c++)
                {
                    if (_hoKind[c] != 1) continue;
                    Vector3 q = new Vector3(_hoX0 + (c % _hoNx + 0.5f) * HoCell, _hoBaseY, _hoZ0 + (c / _hoNx + 0.5f) * HoCell);
                    if (HoZoneOf(q) != z.Team) continue;
                    float d = HoDepth(z.Team, q);
                    if (d <= bestD) continue;
                    bool room = true;
                    for (int a = -2; a <= 2 && room; a++)
                        for (int e = -2; e <= 2 && room; e++)
                        {
                            byte k = HoKindAt(q + new Vector3(a * HoCell, 0f, e * HoCell));
                            if (k == 3 || k == 4) room = false;
                        }
                    if (!room) continue;
                    bestD = d; bestP = q;
                }
                if (bestD > 0f)
                {
                    // (a ball's width back in from it, towards the middle of the zone: room to get behind the balls)
                    Vector3 inw = HoFlat(z.C - bestP); if (inw.sqrMagnitude > 0.01f) bestP += inw.normalized * 2f;
                    z.Stash = bestP; z.StashDepth = HoDepth(z.Team, bestP); z.StashFromFloor = true;
                }
                HoLog($"[hoarders-ai] team {z.Team} piles its balls at ({z.Stash.x:0.0}, {z.Stash.z:0.0}), {HoDepth(z.Team, z.Stash):0} m from the other zones{(z.StashFromFloor ? "" : " (a guess: no flat floor found for it)")}");
            }
            // the map, 4 m a character: zone number on flat floor, ':' slope, '#' wall, ' ' nothing, S a corner, M the middle
            try
            {
                var sb = new System.Text.StringBuilder("[hoarders-ai] floor map (x across, z up, 4 m a character):");
                for (int k = _hoNz - 1; k >= 0; k -= 2)
                {
                    sb.Append("\n    ");
                    for (int i = 0; i < _hoNx; i += 2)
                    {
                        int c = k * _hoNx + i;
                        Vector3 q = new Vector3(_hoX0 + (i + 0.5f) * HoCell, 0f, _hoZ0 + (k + 0.5f) * HoCell);
                        char ch = _hoKind[c] == 1 ? (char)('0' + Math.Max(0, HoZoneOf(q))) : _hoKind[c] == 2 ? ':' : _hoKind[c] == 3 ? '#' : ' ';
                        if (HoDist(q, _hoMid) < 2.9f) ch = 'M';
                        foreach (var z in _hoZones) if (HoDist(q, z.Stash) < 2.9f) ch = 'S';
                        sb.Append(ch);
                    }
                }
                HoLog(sb.ToString());
            }
            catch { }
        }

        // ---- the balls (looked up every second, followed every frame) and the beans (every 0.1 s) ----
        private static void HoGatherBalls(float now)
        {
            if (_hoFrame == Time.frameCount) return;
            _hoFrame = Time.frameCount;
            if (now >= _hoBallsAt)
            {
                _hoBallsAt = now + 1f;
                var seen = new HashSet<IntPtr>();
                try
                {
                    foreach (var sv in UnityEngine.Object.FindObjectsOfType<ScoreValue>())
                    {
                        if (sv == null || !sv.isActiveAndEnabled) continue;
                        var rb = sv.GetComponent<Rigidbody>() ?? sv.GetComponentInParent<Rigidbody>();
                        if (rb == null || seen.Contains(rb.Pointer)) continue;
                        seen.Add(rb.Pointer);
                        if (_hoBalls.Exists(x => x.Rb != null && x.Rb.Pointer == rb.Pointer)) continue;
                        float r = 3f;
                        foreach (var sc in rb.GetComponentsInChildren<SphereCollider>())
                            if (sc != null && !sc.isTrigger) { r = sc.radius * Math.Max(sc.transform.lossyScale.x, 0.01f); break; }
                        var x = new HoBall { Rb = rb, R = r, Id = ++_hoBallIds };
                        try { x.Pos = rb.position; } catch { }
                        x.Zone = HoZoneOf(x.Pos);
                        _hoBalls.Add(x);
                        HoLog($"[hoarders-ai] ball {x.Id} '{rb.gameObject.name}' at ({x.Pos.x:0.0}, {x.Pos.y:0.0}, {x.Pos.z:0.0}), radius {r:0.0} m, {rb.mass:0.00} kg, in team {x.Zone}'s zone");
                    }
                }
                catch (Exception e) { HoLog("[hoarders-ai] looking for balls: " + e.Message); }
                _hoBalls.RemoveAll(x => x.Rb == null || !seen.Contains(x.Rb.Pointer));
            }
            foreach (var x in _hoBalls)
            {
                try { x.Pos = x.Rb.position; x.Vel = x.Rb.velocity; } catch { x.Rb = null; continue; }
                int zn = HoZoneOf(x.Pos);
                if (zn != x.Zone && zn >= 0)
                {
                    if (_hoMoveLogs++ < 80) HoLog($"[hoarders-ai] {now - _hoStartAt:0.0} s: ball {x.Id} from team {x.Zone}'s zone to team {zn}'s at ({x.Pos.x:0}, {x.Pos.z:0})");
                    x.Zone = zn;
                }
                x.Depth = x.Zone >= 0 ? HoDepth(x.Zone, x.Pos) : 0f;
            }
            _hoBalls.RemoveAll(x => x.Rb == null);
        }

        private static void HoGatherBeans(float now)
        {
            if (now < _hoBeansAt) return;
            _hoBeansAt = now + 0.1f;
            _hoBeans.Clear();
            foreach (var o in _bots.Values)
            {
                if (o.Agent == null || o.Fgcc == null || !Round.IsPlayingNetId(o.NetId)) continue;
                try { _hoBeans.Add((o.NetId, Round.TeamOfPlaying(o.NetId), o.Agent.transform.position, o.Fgcc.gameObject)); } catch { }
            }
            try { Players.RealPlayersEx(_hoReal); } catch { _hoReal.Clear(); }
            foreach (var (id, q, go, _) in _hoReal) if (Round.IsPlayingNetId(id)) _hoBeans.Add((id, Round.TeamOfPlaying(id), q, go));
        }

        // how many beans not on team t are within r of a point
        private static int HoEnemiesNear(int team, Vector3 p, float r)
        {
            int n = 0; foreach (var bn in _hoBeans) if (bn.team != team && bn.team >= 0 && HoDist(bn.p, p) < r) n++;
            return n;
        }

        // ---- roles, a quarter second after GO (and again while more bots get their teams in the first seconds) ----
        private static void HoSetRoles(float now)
        {
            if (_hoZones.Count == 0 || _hoStartAt < 0f || now < _hoStartAt + 0.25f) return;
            int known = 0;
            foreach (var kv in _ho)
            {
                if (kv.Value.Team < 0)
                {
                    int t0 = Round.TeamOfPlaying(kv.Key);
                    if (t0 >= 0) { kv.Value.Team = t0; try { if (_bots.TryGetValue(kv.Key, out var b0) && b0.Fgcc != null) b0.Fgcc.SetTeamID(t0); } catch { } }
                }
                if (kv.Value.Team >= 0) known++;
            }
            if (_hoRolesSet && (known <= _hoRolesFor || now > _hoStartAt + 6f)) return;
            _hoRolesSet = true; _hoRolesFor = known;
            foreach (var z in _hoZones)
            {
                var list = new List<(uint id, float d)>();
                foreach (var kv in _ho)
                {
                    if (kv.Value.Team != z.Team || !_bots.TryGetValue(kv.Key, out var bb) || bb.Agent == null) continue;
                    kv.Value.Pos = bb.Agent.transform.position;
                    list.Add((kv.Key, HoDist(kv.Value.Pos, z.Stash)));
                }
                int size = 0; foreach (var bn in _hoBeans) if (bn.team == z.Team) size++;
                size = Math.Max(size, list.Count);
                // a fifth of the team (you count towards it), at least one, never the whole lot
                int defenders = list.Count >= 2 ? Mathf.Clamp(Mathf.RoundToInt(size * 0.2f), 1, list.Count - 1) : 0;
                list.Sort((a, c) => a.d.CompareTo(c.d));
                for (int i = 0; i < list.Count; i++)
                {
                    var s = _ho[list[i].id];
                    s.Role = i < defenders ? HoDefend : HoAttack; s.DefIndex = i;
                }
                HoLog($"[hoarders-ai] team {z.Team}: {defenders} defender(s), {list.Count - defenders} attacker(s) of {size} on the team ({known} bot(s) with a team so far)");
            }
        }

        // ---- the team plan, every 0.3 s: who tackles whom, who pushes which ball ----
        private static void HoPlan(float now)
        {
            if (now < _hoPlanAt || _hoZones.Count == 0) return;
            _hoPlanAt = now + 0.3f;
            foreach (var kv in _ho) if (_bots.TryGetValue(kv.Key, out var bb) && bb.Agent != null) kv.Value.Pos = bb.Agent.transform.position;
            // the team that's ahead (its balls are worth taking first)
            int leader = -1, lead = -1;
            foreach (var z in _hoZones) { int c = 0; foreach (var x in _hoBalls) if (x.Zone == z.Team) c++; if (c > lead) { lead = c; leader = z.Team; } }

            foreach (var z in _hoZones)
            {
                int t = z.Team;
                var team = new List<HoState>(); foreach (var s in _ho.Values) if (s.Team == t) team.Add(s);
                if (team.Count == 0) continue;
                var tackle = new Dictionary<HoState, uint>();
                var given = new Dictionary<HoState, HoBall>();
                var taken = new HashSet<uint>();
                // keep a tackle that's already holding on
                foreach (var s in team) if (s.TackleId != 0 && s.HoldSince > 0f) { tackle[s] = s.TackleId; taken.Add(s.TackleId); }

                // defenders: someone from another team in our zone near one of our balls first, then our balls that aren't
                // on the pile yet (the most exposed first), then stand guard
                var free = team.FindAll(s => s.Role == HoDefend && !tackle.ContainsKey(s));
                var threats = new List<(uint id, Vector3 p, float d)>();
                foreach (var bn in _hoBeans)
                {
                    if (bn.team == t || bn.team < 0 || taken.Contains(bn.id) || HoZoneOf(bn.p) != t) continue;
                    float nd = float.MaxValue;
                    foreach (var x in _hoBalls) if (x.Zone == t) nd = Math.Min(nd, HoDist(bn.p, x.Pos) - x.R);
                    if (nd < 5f) threats.Add((bn.id, bn.p, nd));
                }
                threats.Sort((a, c) => a.d.CompareTo(c.d));
                foreach (var th in threats)
                {
                    HoState best = null; float bd = 30f;
                    foreach (var s in free) { if (now < s.NoTackleUntil) continue; float d = HoDist(s.Pos, th.p); if (d < bd) { bd = d; best = s; } }
                    if (best == null) continue;
                    tackle[best] = th.id; taken.Add(th.id); free.Remove(best);
                }
                var loose = _hoBalls.FindAll(x => x.Zone == t && HoDist(x.Pos, z.Stash) > x.R + 4f);
                loose.Sort((a, c) => a.Depth.CompareTo(c.Depth));
                int ours = 0; foreach (var x in _hoBalls) if (x.Zone == t) ours++;
                if (ours == 0)
                {
                    // nothing of ours to look after: a ball just outside our zone is worth going out for
                    foreach (var x in _hoBalls) if (x.Zone != t && -HoMargin(z, x.Pos) < 12f) loose.Add(x);
                }
                foreach (var x in loose)
                {
                    HoState best = null; float bd = float.MaxValue;
                    foreach (var s in free)
                    {
                        float d = HoDist(s.Pos, x.Pos) - (s.Ball == x ? 6f : 0f);
                        if (d < bd) { bd = d; best = s; }
                    }
                    if (best == null) break;
                    given[best] = x; free.Remove(best);
                }

                // attackers: the other teams' balls, and ours that are on the edge with someone at them
                var atk = team.FindAll(s => s.Role == HoAttack && !tackle.ContainsKey(s));
                var cands = new List<HoBall>();
                foreach (var x in _hoBalls)
                {
                    if (x.Zone != t) { cands.Add(x); continue; }
                    bool mine = false; foreach (var s in atk) if (s.Ball == x) mine = true;
                    if (x.Depth < 12f && (mine || (x.Depth < 7f && HoEnemiesNear(t, x.Pos, x.R + 4f) > 0))) cands.Add(x);
                }
                if (cands.Count > 0 && atk.Count > 0)
                {
                    // Spread out (1st test, 22 Nov: 6 or 7 bots of all three teams on one ball in the middle while the
                    // balls piled in the corners sat there with nobody on them. So one bot goes for the untouched balls
                    // instead of chasing the same one):
                    //   1. a raider: the attacker nearest a ball nobody's at (no bean within 8 m of it, no other team's bot
                    //      going for it), one a ball, up to a third of the attackers;
                    //   2. then one attacker a ball;
                    //   3. only then a second (a third on a big team) on the same ball.
                    // And a ball other teams' bots are already going for costs more.
                    var others = new Dictionary<HoBall, int>();
                    foreach (var o in _ho.Values) if (o.Team != t && o.Ball != null) { others.TryGetValue(o.Ball, out int n0); others[o.Ball] = n0 + 1; }
                    var untouched = new HashSet<HoBall>();
                    foreach (var x in cands)
                    {
                        if (x.Zone == t) continue;
                        bool any = false; foreach (var bn in _hoBeans) if (HoDist(bn.p, x.Pos) < x.R + 5f) { any = true; break; }
                        if (!any && !others.ContainsKey(x)) untouched.Add(x);
                    }
                    var pairs = new List<(float c, HoState s, HoBall x)>();
                    foreach (var s in atk)
                        foreach (var x in cands)
                        {
                            float c = HoDist(s.Pos, x.Pos);
                            if (x.Zone != t) c += Math.Max(0f, -HoMargin(z, x.Pos)) * 0.8f;   // how far it has to go to be ours
                            else c -= 4f;                                                     // ours on the edge, under attack
                            c += HoEnemiesNear(t, x.Pos, x.R + 4f) * 5f;
                            others.TryGetValue(x, out int no); c += no * 6f;                 // other teams' bots already on it
                            if (x.Zone == leader && leader != t) c -= 4f;
                            if (s.Ball == x) c -= 6f;                                         // (stick with it)
                            pairs.Add((c, s, x));
                        }
                    pairs.Sort((p1, p2) => p1.c.CompareTo(p2.c));
                    var count = new Dictionary<HoBall, int>();
                    // 1. raiders, for the untouched balls (by distance: the cost above would never pick a ball deep in a corner)
                    int raiders = 0, maxRaiders = Math.Max(1, atk.Count / 3);
                    if (untouched.Count > 0)
                    {
                        var rp = new List<(float d, HoState s, HoBall x)>();
                        foreach (var sx in atk) foreach (var x in untouched) rp.Add((HoDist(sx.Pos, x.Pos) - (sx.Ball == x ? 10f : 0f), sx, x));
                        rp.Sort((a, c) => a.d.CompareTo(c.d));
                        foreach (var (d, sx, x) in rp)
                        {
                            if (raiders >= maxRaiders) break;
                            if (given.ContainsKey(sx) || count.ContainsKey(x)) continue;
                            given[sx] = x; count[x] = 1; raiders++; _hoRaids++;
                        }
                    }
                    // 2. one a ball, 3. then doubling up
                    int cap = atk.Count >= 6 ? 3 : 2;
                    for (int pass = 1; pass <= 2; pass++)
                        foreach (var (c, s, x) in pairs)
                        {
                            if (given.ContainsKey(s)) continue;
                            count.TryGetValue(x, out int nOn);
                            if (nOn >= (pass == 1 ? 1 : cap)) continue;
                            given[s] = x; count[x] = nOn + 1;
                        }
                }
                // attackers with no ball: tackle someone pushing a ball (not ours to them), the nearest within 18 m
                foreach (var s in atk)
                {
                    if (given.ContainsKey(s) || now < s.NoTackleUntil) continue;
                    uint best = 0; float bd = 18f;
                    foreach (var bn in _hoBeans)
                    {
                        if (bn.team == t || bn.team < 0 || taken.Contains(bn.id)) continue;
                        bool atBall = false; foreach (var x in _hoBalls) if (HoDist(bn.p, x.Pos) < x.R + 1.8f) atBall = true;
                        if (!atBall) continue;
                        float d = HoDist(s.Pos, bn.p); if (d < bd) { bd = d; best = bn.id; }
                    }
                    if (best != 0) { tackle[s] = best; taken.Add(best); }
                }
                foreach (var s in team)
                {
                    uint tk = tackle.TryGetValue(s, out uint tid) ? tid : 0u;
                    if (tk != s.TackleId) { s.TackleId = tk; s.TackleSince = tk != 0 ? now : -1f; s.HoldSince = -1f; if (tk != 0) _hoTackles++; }
                    s.Ball = tk == 0 && given.TryGetValue(s, out var gx) ? gx : null;
                }
                // two on one ball: from either side of it, not one behind the other
                foreach (var x in _hoBalls)
                {
                    var on = team.FindAll(s => s.Ball == x && s.Role == HoAttack);
                    if (on.Count == 0) continue;
                    Vector3 d = HoFlat(z.Stash - x.Pos); if (d.sqrMagnitude < 0.01f) d = Vector3.forward; d.Normalize();
                    Vector3 perp = new Vector3(-d.z, 0f, d.x);
                    on.Sort((a, c) => Vector3.Dot(HoFlat(a.Pos - x.Pos), perp).CompareTo(Vector3.Dot(HoFlat(c.Pos - x.Pos), perp)));
                    float[] slots = on.Count == 1 ? new[] { 0f } : on.Count == 2 ? new[] { -25f, 25f } : new[] { -32f, 0f, 32f };
                    for (int i = 0; i < on.Count; i++) on[i].Slot = slots[Math.Min(i, slots.Length - 1)];
                }
            }
        }

        // where to run to push ball x towards `to`, going round it first when we're on the wrong side (Fall Ball's push,
        // with the measured floor for the walls). slotDeg: the side we come at it from, a quarter of it left at contact
        private static Vector3 HoPushMove(HoState s, Vector3 p, HoBall x, Vector3 to, float now, float diveChance, float slotDeg, out bool pushing)
        {
            pushing = false;
            float dist = HoDist(p, x.Pos);
            Vector3 b = x.Pos + x.Vel * Mathf.Clamp(dist / (HoRun + 0.5f), 0f, 0.8f); b.y = p.y;
            Vector3 d = to - b; d.y = 0f;
            if (d.sqrMagnitude < 0.01f) d = Vector3.forward;
            d.Normalize();
            float R = x.R;
            float slotEff = slotDeg * (0.25f + 0.75f * Mathf.Clamp01((dist - R - 1.5f) / 6f));
            if (Math.Abs(slotEff) > 0.5f) d = Quaternion.Euler(0f, slotEff, 0f) * d;
            // the spot behind it is in a wall (a ball against the side): push it along, the nearest way we can get behind
            bool onWall = false;
            if (HoBlocked(b - d * (R + 1.6f)))
            {
                foreach (float a in new[] { 25f, -25f, 50f, -50f, 75f, -75f })
                {
                    Vector3 nd = Quaternion.Euler(0f, a, 0f) * d;
                    if (!HoBlocked(b - nd * (R + 1.6f))) { d = nd; onWall = true; break; }
                }
            }
            Vector3 rel = p - b; rel.y = 0f;
            float along = Vector3.Dot(rel, d);
            Vector3 perp = new Vector3(-d.z, 0f, d.x);
            float lat = Vector3.Dot(rel, perp);
            if (along < -R * 0.8f && Math.Abs(lat) < R * 0.5f)
            {
                pushing = true;
                Vector3 aim = b + d * 3f - perp * lat * 0.6f;
                Vector3 mv = aim - p; mv.y = 0f;
                s.Doing = onWall ? "pushes (ball on the wall)" : "pushes";
                float surf = rel.magnitude - R;
                if (diveChance > 0f && now >= s.NextDive && surf < 2.4f && surf > 0.3f && Math.Abs(lat) < R * 0.35f
                    && (s.LastDir.sqrMagnitude < 0.01f || Vector3.Angle(s.LastDir, mv) < 25f))
                {
                    if (_rng.NextDouble() < diveChance) { s.DiveUntil = now + 0.15f; s.NextDive = now + 2.5f + (float)_rng.NextDouble() * 2f; _hoDives++; }
                    else s.NextDive = now + 0.8f;
                }
                return mv.normalized;
            }
            Vector3 behind = b - d * (R + 1.6f);
            if (Math.Abs(lat) > 1f) s.RoundSide = lat >= 0f ? 1f : -1f;
            float side = s.RoundSide;
            Vector3 toBehind = behind - p; toBehind.y = 0f;
            Vector3 cc = b - p; cc.y = 0f;
            float tt = toBehind.sqrMagnitude > 0.01f ? Mathf.Clamp01(Vector3.Dot(cc, toBehind) / toBehind.sqrMagnitude) : 0f;
            Vector3 closest = p + toBehind * tt; closest.y = b.y;
            if ((closest - b).magnitude < R + 1.0f && along > -R)
            {
                Vector3 wp = b + perp * side * (R + 2.2f) - d * (R * 0.9f);
                if (HoBlocked(wp))
                {
                    Vector3 wp2 = b - perp * side * (R + 2.2f) - d * (R * 0.9f);
                    if (!HoBlocked(wp2)) { wp = wp2; s.RoundSide = -side; }
                }
                s.Doing = onWall ? "goes round (ball on the wall)" : "goes round";
                Vector3 mv = wp - p; mv.y = 0f;
                return mv.normalized;
            }
            s.Doing = onWall ? "gets behind (ball on the wall)" : "gets behind";
            return toBehind.sqrMagnitude > 0.01f ? toBehind.normalized : Vector3.zero;
        }

        private static Vector3 HoGoTo(Vector3 p, Vector3 spot, float stopAt = 0.8f)
        {
            Vector3 to = spot - p; to.y = 0f;
            return to.magnitude > stopAt ? to.normalized * Mathf.Clamp01(to.magnitude / 3f) : Vector3.zero;
        }

        // a tackle: run at them and grab (the shared grab code presses the button within reach); hold up to 1.6 s
        private static bool HoTackle(Bot b, HoState s, Vector3 p, float now)
        {
            GameObject go = null; Vector3 at = Vector3.zero; int team = -1;
            foreach (var bn in _hoBeans) if (bn.id == s.TackleId) { go = bn.go; at = bn.p; team = bn.team; break; }
            bool holding = false;
            try { holding = b.GrabPressed && b.Fgcc != null && BotGrabConfirmPatch.Holding(b.Fgcc.gameObject); } catch { }
            if (holding && s.HoldSince < 0f) { s.HoldSince = now; _hoHolds++; }
            bool done = go == null || team == s.Team || HoDist(p, at) > 26f
                        || (s.HoldSince > 0f && now - s.HoldSince > 1.6f)
                        || (s.HoldSince < 0f && now - s.TackleSince > 3.5f);
            if (done)
            {
                s.TackleId = 0; s.TackleSince = -1f; s.HoldSince = -1f; b.GrabUntil = 0f;
                s.NoTackleUntil = now + 1.2f + (float)_rng.NextDouble();
                return false;
            }
            b.GrabGo = go; b.GrabAt = at + Vector3.up * 0.9f; b.GrabUntil = now + 0.25f;
            s.Doing = holding ? "holds someone" : "tackles";
            return true;
        }

        private static void HoardersThink(Bot b, MotorTaskCollection tasks, float now)
        {
            if (!_ho.TryGetValue(b.NetId, out var s)) { HoardersSetup(b); s = _ho[b.NetId]; }
            var mv = tasks.GetTask<MotorTaskMove>();
            var jump = tasks.GetTask<MotorTaskJump>();
            var dive = tasks.GetTask<MotorTaskDive>();
            Vector3 p = b.Agent.transform.position;
            bool playing = Round.Running && now >= Round.GoTime && Round.IsPlayingNetId(b.NetId);
            if (!playing)
            {
                if (mv != null) mv.isRequested = false;
                if (jump != null) jump.isRequested = false;
                if (dive != null) dive.isRequested = false;
                var g0 = tasks.GetTask<MotorTaskGrab>(); if (g0 != null) g0.isRequested = false;
                s.StillSince = -1f;
                return;
            }
            if (_hoStartAt < 0f) _hoStartAt = now;
            if (s.Team < 0) { s.Team = Round.TeamOfPlaying(b.NetId); if (b.Fgcc != null && s.Team >= 0) b.Fgcc.SetTeamID(s.Team); }
            HoReadZones();
            HoGridStep(400);
            HoGatherBalls(now);
            HoGatherBeans(now);
            HoSetRoles(now);
            HoPlan(now);
            s.Pos = p;
            var zone = HoZoneFor(s.Team);

            Vector3 want = Vector3.zero;
            s.Doing = zone == null ? "idle (no zone)" : "idle";
            bool contact = false, tackling = false;
            if (zone != null && now >= Round.GoTime + s.React)
            {
                if (s.TackleId != 0) tackling = HoTackle(b, s, p, now);
                if (tackling) { }
                else if (s.Ball != null && s.Ball.Rb != null)
                {
                    var x = s.Ball;
                    bool def = s.Role == HoDefend;
                    // home: the pile in our corner. A dive into it only out in the open, never near the pile (it flies)
                    float toPile = HoDist(x.Pos, zone.Stash);
                    float chance = toPile < 16f ? 0f : def ? 0.15f : 0.15f + 0.3f * s.Skill;
                    want = HoPushMove(s, p, x, zone.Stash, now, chance, s.Role == HoAttack ? (now < s.SlotBiasUntil ? s.SlotBias : s.Slot) : (now < s.SlotBiasUntil ? s.SlotBias : 0f), out contact);
                    if (contact) _hoPushes++;
                    s.Doing = (def ? "takes a ball to the pile: " : x.Zone == s.Team ? "keeps one of ours: " : $"steals from team {x.Zone}: ") + s.Doing;
                    // pushing and getting nowhere: a dive, or another angle
                    if (contact && HoFlat(x.Vel).magnitude < 1f)
                    {
                        if (s.StallSince < 0f) s.StallSince = now;
                        else if (now - s.StallSince > 1.6f)
                        {
                            s.StallSince = -1f;
                            if (now >= s.NextDive && toPile > 10f) { s.DiveUntil = now + 0.15f; s.NextDive = now + 3f; _hoDives++; }
                            else { s.SlotBias = (_rng.NextDouble() < 0.5 ? -1f : 1f) * 50f; s.SlotBiasUntil = now + 1.8f; }
                        }
                    }
                    else s.StallSince = -1f;
                }
                else if (s.Role == HoDefend)
                {
                    // guard: between the pile and the middle (a second defender a bit to the side)
                    Vector3 toMid = HoFlat(_hoMid - zone.Stash); toMid = toMid.sqrMagnitude > 0.01f ? toMid.normalized : Vector3.forward;
                    Vector3 perp = new Vector3(-toMid.z, 0f, toMid.x);
                    float off = s.DefIndex == 0 ? 0f : (s.DefIndex % 2 == 1 ? 1f : -1f) * (3f + 2f * (s.DefIndex / 2));
                    Vector3 spot = zone.Stash + toMid * 9f + perp * off;
                    want = HoGoTo(p, spot, 1f);
                    s.Doing = "guards the pile";
                }
                else
                {
                    // nothing given: towards the nearest ball that isn't ours, stopping short on our side of it
                    HoBall near = null; float nd = float.MaxValue;
                    foreach (var x in _hoBalls) { if (x.Zone == s.Team) continue; float d = HoDist(p, x.Pos); if (d < nd) { nd = d; near = x; } }
                    if (near != null)
                    {
                        Vector3 back = HoFlat(zone.Stash - near.Pos); back = back.sqrMagnitude > 0.01f ? back.normalized : Vector3.zero;
                        want = HoGoTo(p, near.Pos + back * (near.R + 5f), 1.5f);
                        s.Doing = "waits near a ball";
                    }
                    else { want = HoGoTo(p, _hoMid, 3f); s.Doing = "waits (every ball is ours)"; }
                }

                // teammates keep a couple of meters apart (no queues)
                if (!tackling)
                {
                    Vector3 sep = Vector3.zero;
                    foreach (var o in _ho.Values)
                    {
                        if (o == s || o.Team != s.Team) continue;
                        Vector3 dd = HoFlat(p - o.Pos); float m = dd.magnitude;
                        if (m < 2.8f && m > 0.01f) sep += dd / m * (2.8f - m) / 2.8f;
                    }
                    if (sep.sqrMagnitude > 0.0001f) want += sep * (contact ? 0.35f : 0.9f);
                }
                // not into a wall or off the floor: the nearest way round that isn't
                if (want.sqrMagnitude > 0.0001f && _hoGridDone && HoBlocked(p + want.normalized * 1.5f) && !HoBlocked(p))
                {
                    foreach (float a in new[] { 30f, -30f, 60f, -60f, 90f, -90f })
                    {
                        Vector3 w2 = Quaternion.Euler(0f, a, 0f) * want;
                        if (!HoBlocked(p + w2.normalized * 1.5f)) { want = w2; break; }
                    }
                }
            }

            // stuck (pressing and not moving): a moment another way, with a hop
            if (now >= s.LastMoveCheck)
            {
                if (s.LastMoveCheck > 0f && want.sqrMagnitude > 0.25f && (p - s.LastPos).sqrMagnitude < 0.25f && now >= s.StuckUntil && !contact && !tackling)
                {
                    s.StuckUntil = now + 0.6f;
                    s.StuckDir = Quaternion.Euler(0f, (_rng.NextDouble() < 0.5 ? -1f : 1f) * (60f + (float)_rng.NextDouble() * 60f), 0f) * want.normalized;
                    s.JumpUntil = now + 0.2f;
                }
                s.LastPos = p; s.LastMoveCheck = now + 1.2f;
            }
            if (now < s.StuckUntil) want = s.StuckDir;

            // turn like a player: fast, not instant
            if (want.sqrMagnitude > 0.0004f)
            {
                float mag = Mathf.Min(want.magnitude, 1f);
                Vector3 wdir = want.normalized;
                if (s.LastDir.sqrMagnitude > 0.01f)
                    wdir = Vector3.RotateTowards(s.LastDir.normalized, wdir, 600f * Mathf.Deg2Rad * Math.Max(Time.fixedDeltaTime, 0.005f), 0f);
                s.LastDir = wdir;
                want = wdir * mag * s.Speed;
            }
            // the grab (a tackle): run at them and press within reach
            TickGrab(b, tasks, p, now, ref want, false);
            if (mv != null) { mv.DesiredMove = want; mv.isRequested = want.sqrMagnitude > 0.0004f; }
            if (jump != null) jump.isRequested = now < s.JumpUntil;
            if (dive != null) dive.isRequested = now < s.DiveUntil;

            // ---- what happened: bots that don't move, the summary ----
            string dk = $"{HoRoleName[s.Role]} {(s.Doing.Contains(":") ? s.Doing.Substring(0, s.Doing.IndexOf(':')) : s.Doing)}";
            _hoDoingFrames[dk] = _hoDoingFrames.TryGetValue(dk, out int fr) ? fr + 1 : 1;
            if (s.StillSince < 0f || HoDist(p, s.StillPos) > 1f) { s.StillPos = p; s.StillSince = now; }
            else if (now - s.StillSince > 3f && now >= s.StillLogAt)
            {
                bool meant = want.sqrMagnitude < 0.09f && !s.Doing.StartsWith("idle");
                if (!meant)
                {
                    _hoStills++;
                    s.StillLogAt = now + 8f;
                    if (_hoStillLogs++ < 40)
                    {
                        bool grounded = false, stunned = false;
                        try { grounded = b.Fgcc.IsTouchingGround; stunned = b.Fgcc.IsStunned; } catch { }
                        HoLog($"[hoarders-ai] bot {b.NetId} (team {s.Team} {HoRoleName[s.Role]}) hasn't moved for {now - s.StillSince:0.0} s at ({p.x:0.0},{p.y:0.0},{p.z:0.0}): " +
                              $"{s.Doing}, wants {want.magnitude:0.00}, floor here {(HoKindAt(p) switch { 1 => "flat", 2 => "slope", 3 => "wall", 4 => "none", _ => "?" })}, grounded {grounded}, stunned {stunned}" +
                              (s.Ball != null ? $", its ball at ({s.Ball.Pos.x:0},{s.Ball.Pos.z:0}) {HoDist(p, s.Ball.Pos) - s.Ball.R:0.0} m off" : ""));
                    }
                }
            }
            if (now >= _hoLogAt)
            {
                _hoLogAt = now + 10f;
                var sb = new System.Text.StringBuilder($"[hoarders-ai] {now - _hoStartAt:0} s: score");
                foreach (var z in _hoZones)
                {
                    int c = 0, piled = 0; foreach (var x in _hoBalls) if (x.Zone == z.Team) { c++; if (HoDist(x.Pos, z.Stash) < x.R + 4f) piled++; }
                    sb.Append($" team {z.Team} {ServerMode.TeamScore(z.Team)} ({c} ball(s) in its zone, {piled} on its pile);");
                }
                sb.Append(" balls:");
                foreach (var x in _hoBalls)
                {
                    int on = 0; foreach (var o in _ho.Values) if (o.Ball == x) on++;
                    sb.Append($" {x.Id} team {x.Zone} {x.Depth:0} m in, {on} on it;");
                }
                var doing = new Dictionary<string, int>();
                foreach (var o in _ho.Values) { string k = $"t{o.Team} {HoRoleName[o.Role]} {(o.Doing.Contains(":") ? o.Doing.Substring(0, o.Doing.IndexOf(':')) : o.Doing)}"; doing[k] = doing.TryGetValue(k, out int n) ? n + 1 : 1; }
                sb.Append(" now:"); foreach (var kv in doing) sb.Append($" {kv.Key} {kv.Value},");
                sb.Append($" | {_hoPushes} push steps, {_hoDives} dives, {_hoTackles} tackles ({_hoHolds} got a hold), {_hoStills} stood-still, raider picks {_hoRaids}");
                HoLog(sb.ToString());
                if (now - _hoStartAt > 25f && _hoDoingFrames.Count > 0)
                {
                    var tot = new System.Text.StringBuilder("[hoarders-ai] time spent:");
                    int all = 0; foreach (var v in _hoDoingFrames.Values) all += v;
                    var keys = new List<string>(_hoDoingFrames.Keys); keys.Sort((a, c) => _hoDoingFrames[c].CompareTo(_hoDoingFrames[a]));
                    foreach (var k in keys) tot.Append($" {k} {100f * _hoDoingFrames[k] / all:0}%,");
                    HoLog(tot.ToString());
                    _hoDoingFrames.Clear();
                }
            }
        }

        // before GO (the intro): the zones and the floor, so the bots know their corner from the start
        public static void HoardersPreGo()
        {
            HoReadZones();
            HoGridStep(600);
        }
    }
}
