// Dizzy Heights (knockout_dizzyheights_opener): the race brain, plus the two things that level has and the others don't.
//
//   Turntables. Spinning discs you stand on (COMMON_Rotator, turning about the vertical at 20-70 deg/s, only once the round
//   starts): 23 of them set into the floor at the start (3.65 m across... radius), floating ones over the drop in the middle
//   part, and three big ones (8-13 m radius) on the way up to the finish. A COMMON_Rotator collider is normally a moving
//   obstacle to dodge (Slime Climb's hammers); a flat round one is floor instead: it goes on the map like the rest (a disc
//   is the same shape however it's turned), and a bot standing on one steers against the way the disc carries it, the
//   way they already do on conveyor belts. Its speed is measured from how its rotation changes every physics step.
//
//   Balls. Five spawners (COMMON_PrefabSpawner): four in the cages at the top of the ramp after the first checkpoint
//   (sending a ball down it at 20 m/s every 3-5 s, two at a time each) and the cannon above the finish. What they have
//   out right now is read off the spawners themselves (their own list of live instances), so the balls' names don't
//   matter; they're dodged like Fall Mountain's boulders, watched from further away (they're fast).
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using Il2Cpp;

namespace KudoServer
{
    public static partial class Bots
    {
        private static readonly HashSet<string> RaceSpinRounds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "knockout_dizzyheights_opener",
        };
        private static bool RaceSpinRound => Show.CurrentRound != null && RaceSpinRounds.Contains(Show.CurrentRound);
        // the pit under the floating discs in the middle part (floor at 19.7 m, discs at 37.8 m), along the course
        private const float DhPitZ0 = 5f, DhPitZ1 = 125f, DhPitY = 30f;
        private const int DzHop = 0, DzCircle = 1, DzStraight = 2;
        private const float DhS1Z0 = -235f;   // (the first part's turntables start about here)
        private const float DhHopZ0 = -116f, DhHopZ1 = -88f, DhLaneZ0 = -58f, DhLaneZ1 = -14f, DhRampX = 11.5f;   // (the hops into the ball part; the lanes to the 3 cannon ramps)

        private class RaceSpin
        {
            public Collider C; public Transform T; public COMMON_Rotator Rot; public string Name;
            public float Cx, Cz, Top, R;                   // middle, top, radius
            public float W;                                // measured: rad/s about +y (Unity's +yaw: clockwise seen from above)
            public float AxY = 1f;                         // how upright the axis it turns about is (1 = straight up)
            public Quaternion Prev; public float PrevT = -1f; public int N;
            public float MapR;                             // how far out the map found floor of it (its real radius)
        }
        private static readonly List<RaceSpin> _rcSpins = new List<RaceSpin>();
        private static float _rcSpinLogAt = -1f, _rcSpinSteerLogAt;
        private static int _rcSpinSteerLogs;

        private static readonly Dictionary<IntPtr, byte> _rcSpinPtr = new Dictionary<IntPtr, byte>();
        private static readonly List<Collider> _rcBumpCols = new List<Collider>();
        private static void RaceSpinReset()
        {
            _rcSpins.Clear(); _rcSpinPtr.Clear(); _rcBumpCols.Clear(); _rcSpinLogAt = -1f; _rcSpinSteerLogAt = 0f; _rcSpinSteerLogs = 0;
            _rcSpawners.Clear(); _rcSpawnersAt = -1f; _rcSpawnAt = 0f; _rcBallLogs = 0; _rcBallsSeen = 0; _rcSpinLeapLogs = 0; _rcRide.Clear(); _rcRideLogs = 0; _rcRideJumps = 0; _rcRidePlanLogs = 0; _rcRideStuckLogs = 0; _rcRideTraceLines = 0; _rcRideTraced.Clear(); _rcCircle.Clear(); _rcCircleLogs = 0; _rcFallLogs = 0;
        }

        // A spinning floor: a COMMON_Rotator's collider that's flat and round (on this round only). Registered as it's found.
        private static bool RaceIsTurntable(Collider c, COMMON_Rotator rot)
        {
            if (!RaceSpinRound || c == null || rot == null) return false;
            var b = c.bounds;
            float sx = b.size.x, sz = b.size.z, big = Math.Max(sx, sz);
            if (b.size.y > 2.5f || Math.Min(sx, sz) < 4f || Math.Abs(sx - sz) > 0.2f * big) return false;
            foreach (var s in _rcSpins) if (s.C == c) return true;
            string name = c.gameObject.name; try { var t = c.transform.parent; if (t != null) name = t.name + "/" + name; } catch { }
            var sp = new RaceSpin { C = c, T = rot.transform, Rot = rot, Name = name, Cx = b.center.x, Cz = b.center.z, Top = b.max.y, R = big * 0.5f };
            if (_rcSpins.Count < 250) { _rcSpins.Add(sp); _rcSpinPtr[c.Pointer] = (byte)_rcSpins.Count; }
            return true;
        }

        // every physics step (from RaceHazTick): how fast each turntable turns
        private static void RaceSpinTick(float t, float now)
        {
            if (_rcSpins.Count == 0) return;
            foreach (var s in _rcSpins)
            {
                try
                {
                    if (s.T == null) continue;
                    Quaternion q = s.T.rotation;
                    if (s.PrevT >= 0f && t > s.PrevT)
                    {
                        Quaternion dq = q * Quaternion.Inverse(s.Prev);
                        dq.ToAngleAxis(out float ang, out Vector3 axis);
                        if (ang > 180f) ang -= 360f;
                        float w = ang * Mathf.Deg2Rad / (t - s.PrevT) * (axis.y >= 0f ? 1f : -1f);
                        if (float.IsNaN(w) || Math.Abs(ang) < 1e-4f) w = 0f;
                        s.W = s.N == 0 ? w : s.W + (w - s.W) * 0.25f; s.N++;
                        if (Math.Abs(ang) > 0.01f) s.AxY = s.AxY + (Math.Abs(axis.y) - s.AxY) * 0.25f;
                    }
                    s.Prev = q; s.PrevT = t;
                }
                catch { }
            }
            // what they do, once: 4 s after GO (they wait for the round to start)
            if (_rcSpinLogAt < 0f && Round.Running && Round.GoTime > 0f) _rcSpinLogAt = Round.GoTime + 4f;
            if (_rcSpinLogAt > 0f && now >= _rcSpinLogAt)
            {
                _rcSpinLogAt = 0f;
                var sb = new System.Text.StringBuilder($"[race] {_rcSpins.Count} turntable(s) (floor that turns: bots steer against it):");
                foreach (var s in _rcSpins)
                {
                    string set = "?"; try { var v = s.Rot._rotationSpeed; set = $"({v.x:0},{v.y:0},{v.z:0})"; } catch { }
                    sb.Append($"\n    {s.Name} at ({s.Cx:0.0},{s.Top:0.0},{s.Cz:0.0}) radius {s.R:0.0} m: turns {s.W * Mathf.Rad2Deg:+0;-0} deg/s " +
                              $"(axis {s.AxY:0.00} upright, set to {set}), {Math.Abs(s.W) * s.R:0.0} m/s at the rim");
                }
                MelonLogger.Msg(sb.ToString());
            }
        }

        // which turntable a collider is (1..; 0: not one), for the map
        private static byte RaceSpinIndex(Collider c) => c != null && _rcSpinPtr.TryGetValue(c.Pointer, out byte i) ? i : (byte)0;
        // the map found floor of turntable i here: how far out it really goes (its box is bigger than the disc)
        private static void RaceSpinSeen(byte i, float x, float z)
        {
            var s = _rcSpins[i - 1];
            float dx = x - s.Cx, dz = z - s.Cz, d = MathF.Sqrt(dx * dx + dz * dz);
            if (d > s.MapR) s.MapR = d;
        }

        // the turntable a bot at p is standing on (null: none): the map knows which spots are on which one. (Before the
        // map's ready: by distance. The three at the end are stacked like a cake, each tier 0.8-0.9 m above the one below:
        // the highest one under the feet is the one it's on.)
        private static RaceSpin RaceSpinUnder(Vector3 p)
        {
            var m = _rm;
            if (m != null && m.Ready && m.SpinOf != null)
            {
                int n = RaceNodeAt(m, p);
                if (n < 0 || m.SpinOf[n] == 0 || Math.Abs(m.H[n] - p.y) > 0.9f) return null;
                return _rcSpins[m.SpinOf[n] - 1];
            }
            RaceSpin best = null;
            foreach (var s in _rcSpins)
            {
                float dx = p.x - s.Cx, dz = p.z - s.Cz;
                if (dx * dx + dz * dz > (s.R + 0.3f) * (s.R + 0.3f) || p.y < s.Top - 0.5f || p.y > s.Top + 0.9f) continue;
                if (best == null || s.Top > best.Top) best = s;
            }
            return best;
        }

        // the turntables as plain numbers for the map (worked out on another thread): middle, top, radius, and how fast
        // it's set to turn (they only start once the round does; the setting is what they turn at, the log showed)
        private static List<(float cx, float cz, float top, float r, float w)> RaceSpinsForMap()
        {
            var l = new List<(float, float, float, float, float)>();
            foreach (var s in _rcSpins)
            {
                float w = s.W;
                try { if (s.N < 3 || Math.Abs(w) < 0.01f) w = s.Rot.ModifiedRotationSpeed.y * Mathf.Deg2Rad; } catch { }
                try { if (Math.Abs(w) < 0.01f) w = s.Rot._rotationSpeed.y * Mathf.Deg2Rad; } catch { }
                l.Add((s.Cx, s.Cz, s.Top, s.MapR > 0f ? s.MapR : s.R, w));
            }
            if (l.Count > 0)
            {
                var sb = new System.Text.StringBuilder($"[race] {l.Count} turntable(s) on the map (radius by the floor the map found on each, box half-size in brackets):");
                for (int i = 0; i < _rcSpins.Count; i++) sb.Append($" ({_rcSpins[i].Cx:0},{_rcSpins[i].Cz:0}) {_rcSpins[i].MapR:0.0}[{_rcSpins[i].R:0.0}] m;");
                MelonLogger.Msg(sb.ToString());
            }
            return l;
        }
        // a spot on a turntable: costs a little more the faster the floor goes there (so the way leans to the slow middle,
        // but still goes straight over: 16 Nov, at 3x the speed squared the whole field went round the sides instead, along
        // the wall, and jammed there)
        private static float RaceSpinCost((float cx, float cz, float top, float r, float w) t, float x, float z)
        {
            float dx = x - t.cx, dz = z - t.cz;
            float v = Math.Abs(t.w) * MathF.Sqrt(dx * dx + dz * dz) / 9.5f;      // the floor's speed there, in bean run speeds
            return 0.6f * v * v;
        }

        // Dizzy Heights' bumpers (the yellow triangles) by their real shape: the cells where a ray straight down meets one first
        private static void RaceBumpRaster(RaceMap m)
        {
            if (_rcBumpCols.Count == 0) return;
            if (m.BumpCell == null) m.BumpCell = new bool[m.W * m.D];
            int hits = 0;
            foreach (var c in _rcBumpCols)
            {
                if (c == null) continue;
                var bb = c.bounds;
                int i0 = Math.Max(0, (int)MathF.Floor((bb.min.x - m.X0) / m.Cell)), i1 = Math.Min(m.W - 1, (int)MathF.Floor((bb.max.x - m.X0) / m.Cell));
                int j0 = Math.Max(0, (int)MathF.Floor((bb.min.z - m.Z0) / m.Cell)), j1 = Math.Min(m.D - 1, (int)MathF.Floor((bb.max.z - m.Z0) / m.Cell));
                for (int j = j0; j <= j1; j++)
                    for (int i = i0; i <= i1; i++)
                    {
                        float x = m.X0 + (i + 0.5f) * m.Cell, z = m.Z0 + (j + 0.5f) * m.Cell;
                        if (!Physics.Raycast(new Vector3(x, bb.max.y + 2f, z), Vector3.down, out var rh, bb.size.y + 3f, RaceMask(), QueryTriggerInteraction.Ignore)) continue;
                        if (rh.collider != c) continue;
                        if (!m.BumpCell[j * m.W + i]) { m.BumpCell[j * m.W + i] = true; hits++; }
                    }
            }
            MelonLogger.Msg($"[race] {_rcBumpCols.Count} bumper(s) by their real shape: {hits} spot(s) under them ({hits * m.Cell * m.Cell:0} m2); the way keeps 2 m off them, not off their boxes");
        }

        // Dizzy Heights: the whole map to a file once (UserData/RaceMap_<level>.bin), to see where the way breaks.
        // Per spot: its height, flatness and cost to the finish (inf: no way); and what's solid in each column.
        private static void RaceDumpMap(RaceMap m, NavField f)
        {
            try
            {
                string path = System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "RaceMap_dizzy.bin");
                using var fs = new System.IO.FileStream(path, System.IO.FileMode.Create);
                using var bw = new System.IO.BinaryWriter(fs);
                bw.Write(0x4D434152); bw.Write(1); bw.Write(m.W); bw.Write(m.D); bw.Write(m.X0); bw.Write(m.Z0); bw.Write(m.Cell);
                bw.Write(m.H.Length);
                for (int c = 0; c < m.W * m.D; c++) bw.Write(m.Count[c]);
                for (int a = 0; a < m.H.Length; a++) { bw.Write(m.H[a]); bw.Write(m.Ny[a]); bw.Write(f.Dist[a]); bw.Write(m.Pen != null ? m.Pen[a] : 0f); }
                bw.Write(m.SolidY != null ? m.SolidY.Length : 0);
                if (m.SolidY != null)
                {
                    for (int c = 0; c < m.W * m.D; c++) bw.Write(m.SolidCount[c]);
                    foreach (float y in m.SolidY) bw.Write(y);
                }
                MelonLogger.Msg($"[race] the map went to {path} ({fs.Length / 1024} KB)");
            }
            catch (Exception e) { MelonLogger.Warning("[race] map dump: " + e.Message); }
        }

        // On a turntable: run so the way it really goes (turntable and all) is the way it means to go.
        private static Vector3 RaceSpinSteer(Vector3 p, Vector3 move, float now)
        {
            var s = RaceSpinUnder(p);
            if (s == null || s.N < 3 || Math.Abs(s.W) < 0.05f || s.AxY < 0.9f) return move;
            float mag = Math.Min(1f, move.magnitude);
            if (mag < 0.05f) return move;
            float rx = p.x - s.Cx, rz = p.z - s.Cz;
            Vector3 vs = new Vector3(s.W * rz, 0f, -s.W * rx);              // (Unity: +yaw turns +z towards +x)
            float V = _navRunSpeed;
            Vector3 want = move.normalized * (V * mag), cmd = want - vs; cmd.y = 0f;
            if (cmd.sqrMagnitude < 0.0001f) return move;
            Vector3 res = cmd.normalized * Math.Min(1f, Math.Max(mag, cmd.magnitude / V));
            if (_rcSpinSteerLogs < 12 && now >= _rcSpinSteerLogAt)
            {
                _rcSpinSteerLogAt = now + 3f; _rcSpinSteerLogs++;
                MelonLogger.Msg($"[race] on turntable {s.Name} at ({p.x:0.0},{p.y:0.0},{p.z:0.0}), {MathF.Sqrt(rx * rx + rz * rz):0.0} m from its middle: " +
                                $"it carries {vs.magnitude:0.0} m/s ({vs.x:0.0},{vs.z:0.0}); wants ({want.x:0.0},{want.z:0.0}), steers ({res.x:0.00},{res.z:0.00})");
            }
            return res;
        }

        // the way the turntable's floor goes under p (m/s)
        private static Vector3 RaceSpinVel(RaceSpin s, Vector3 p) => new Vector3(s.W * (p.z - s.Cz), 0f, -s.W * (p.x - s.Cx));

        // A jump onto or off a turntable: always a jump and a dive (16 Nov: they missed a lot of jumps on the first one,
        // and hardly ever got from one to the next), aimed upstream of where it's
        // going by how far the disc it takes off from carries it sideways in the air (~0.7 s).
        private static int _rcSpinLeapLogs;
        private static void RaceSpinLeap(Bot b, RcState s, Vector3 p, Vector3 a1, Vector3 cd, float now)
        {
            s.LeapDiveAt = now + 0.2f;
            Vector3 vs = Vector3.zero;
            var on = RaceSpinUnder(p);
            if (on != null && on.N >= 3) vs = RaceSpinVel(on, p);
            s.LeapAim = a1 + cd * 2.5f - vs * 0.7f; s.LeapAimUntil = now + 1.2f;
            if (_rcSpinLeapLogs < 16)
            {
                _rcSpinLeapLogs++;
                MelonLogger.Msg($"[race] bot {b.NetId} jumps and dives {(on != null ? "off" : "onto")} a turntable at ({p.x:0.0},{p.y:0.0},{p.z:0.0}) for ({a1.x:0.0},{a1.y:0.0},{a1.z:0.0})" +
                                (on != null ? $"; the disc carries it {vs.magnitude:0.0} m/s ({vs.x:0.0},{vs.z:0.0}), aimed off against that" : ""));
            }
        }

        // ---- riding a turntable (16 Nov: they all gathered at one point because they went against the spin. They have
        // to use the momentum: jump on, get carried round, dive onto the platform, and do the same on the next ones.)
        // 18 Nov, a bot next to a real player: the bot landed, walked straight for where it meant to jump,
        // saw it couldn't make it, stood at the edge and waited a whole turn. What a player does: land, go to the edge,
        // walk round with the spin to the point where the jump is, THEN jump, and do it again.
        // So: spiral out to the rim going with the spin, then run round the rim with it (the disc's speed there plus our own
        // run, ~20 m/s over the ground on the middle discs, and round to the jump point in under 3 s instead of up to 5),
        // and jump and dive the moment the way we're actually going over the ground (measured, not worked out) carries us
        // onto the next platform.
        private class SpinRideSt
        {
            public RaceSpin D; public Vector3 T, PrevP, Vg, JumpDir;
            public float RL, TR, LandY, PlanAt, JumpedAt = -1f, RideFrom = -1f, PrevT = -1f, PrevMiss = float.PositiveInfinity, BestMiss = float.PositiveInfinity;
            public byte LandSpin; public bool None, StuckLogged, ToDisc; public int Attempt; public float PhiBest = float.NaN, PhiMiss = float.PositiveInfinity, NextTrace;
        }
        private static readonly Dictionary<uint, SpinRideSt> _rcRide = new Dictionary<uint, SpinRideSt>();
        private static int _rcRideLogs, _rcRideJumps, _rcRidePlanLogs, _rcRideStuckLogs, _rcRideTraceLines; private static readonly HashSet<uint> _rcRideTraced = new HashSet<uint>();
        private const float RideFlight = 0.75f, RideDiveAdd = 1.5f;   // a jump and a dive on the level: ~0.75 s in the air, the dive ~1.5 m on top
        private const float RideMaxR = 15f;                            // (the small floating discs; not the three big ones at the end)

        // where a jump going vg over the ground from p comes down (the middle of the guess), and how far that is
        private static float RideRange(Vector3 vg) => vg.magnitude * RideFlight + RideDiveAdd;
        // is there floor of the platform we're jumping for at (x, z)?
        private static bool RideLandOk(RaceMap m, SpinRideSt r, float x, float z)
        {
            int q = RaceNodeLevelXZ(m, x, z, r.LandY, 1.2f, 1.2f);
            if (q < 0 || float.IsInfinity(RF(m).Dist[q])) return false;
            return m.SpinOf[q] == r.LandSpin;
        }

        private static bool RaceSpinRide(Bot b, RcState s, RaceMap m, int node, Vector3 p, float now, ref Vector3 move, ref bool wantJump)
        {
            s.Riding = false;
            if (m == null || m.SpinOf == null || node < 0 || _rcSpins.Count == 0) return false;
            var D = RaceSpinUnder(p);
            if (D == null || D.N < 3 || Math.Abs(D.W) < 0.2f || D.MapR < 3f || D.MapR > RideMaxR) { _rcRide.Remove(b.NetId); return false; }
            // just jumped off this disc, still on the ground for a moment: keep running the way it jumped
            if (_rcRide.TryGetValue(b.NetId, out var j0) && j0.JumpedAt >= 0f)
            {
                if (now - j0.JumpedAt < 0.5f) { move = j0.JumpDir; s.Doing = "launch"; s.Riding = true; return true; }
                _rcRide.Remove(b.NetId);
            }
            // (one plan per disc; again only if it's been round for 10 s without going)
            if (!_rcRide.TryGetValue(b.NetId, out var r) || r.D != D || now >= r.PlanAt)
            {
                // (round for 10 s and never lined up: round again at a bit over half a run, then flat out again)
                int att = r != null && r.D == D && !r.None ? r.Attempt + 1 : 0;
                bool newDisc = r == null || r.D != D;
                r = RaceRidePlan(m, node, D, now, s.DzEdge) ?? new SpinRideSt { D = D, None = true, PlanAt = now + 0.6f };
                if (newDisc && !r.None) s.DzRides++;
                r.Attempt = Math.Min(att, 2);
                _rcRide[b.NetId] = r;
            }
            if (r.None) return false;
            if (r.RideFrom < 0f) r.RideFrom = now;

            // how fast we're really going over the ground (from where we've been: that's what we'll take off with)
            if (r.PrevT < 0f) { r.PrevP = p; r.PrevT = now; }
            else if (now - r.PrevT >= 0.03f)
            {
                Vector3 inst = (p - r.PrevP) / (now - r.PrevT); inst.y = 0f;
                r.Vg = r.Vg == Vector3.zero ? inst : Vector3.Lerp(r.Vg, inst, 0.7f);
                r.PrevP = p; r.PrevT = now;
            }

            float rx = p.x - D.Cx, rz = p.z - D.Cz, rr = MathF.Sqrt(rx * rx + rz * rz);
            Vector3 radN = rr > 0.05f ? new Vector3(rx / rr, 0f, rz / rr) : Vector3.forward;
            // round the way the disc turns (its floor goes W * (rz, -rx))
            Vector3 tan = D.W >= 0f ? new Vector3(radN.z, 0f, -radN.x) : new Vector3(-radN.z, 0f, radN.x);
            float er = rr - r.RL;
            // out to the rim going round with it, then hold the rim at a run (steering in as much as it takes to stay on it:
            // running round that fast it wants to fly off outwards)
            float runK = r.Attempt == 1 ? 0.6f : 1f;    // (standing still, the throw alone, 11 m/s, never reaches well in on the next disc)
            // (well in from the rim: out to it faster, ~55 deg off the way round instead of ~40: up from the dive onto it, the
            // bots got to the rim just after the point to jump from had gone by, and went round again)
            move = tan * runK + radN * Mathf.Clamp(-er * 1.0f, -1.2f, er < -2f ? 1.5f : 0.9f);
            if (move.sqrMagnitude > 1f) move.Normalize();
            s.Doing = "ride"; s.Riding = true; s.BestAt = now;

            // the jump: where the way we're going would put us down, against where we want to come down
            float vgm = r.Vg.magnitude;
            float miss = float.PositiveInfinity;
            Vector3 dir = Vector3.zero, Lp = Vector3.zero;
            string why = null;
            // (not only once at the rim: on the way out to it as well, whenever the way it's going lands it well in)
            if (vgm <= 4f) why = $"slow {vgm:0.0} m/s";
            else if (rr <= D.MapR * 0.55f) why = $"in at {rr:0.0} m";
            else if (er >= 1.3f) why = $"out at {rr:0.0} m";
            else if (now - r.RideFrom <= 0.3f) why = "just on";
            else
            {
                dir = r.Vg / vgm;
                float rng = RideRange(r.Vg);
                Vector3 rel = r.T - p; rel.y = 0f;
                float along = Vector3.Dot(rel, dir), perp = (rel - dir * along).magnitude;
                Lp = p + dir * rng;
                // (and it must come down on that platform, at the guess and a bit short of it: falling short is the miss)
                if (along <= 0.4f * rng || along >= 1.5f * rng) why = $"wrong distance ({along:0.0} m to go, throws {rng:0.0})";
                else if (!RideLandOk(m, r, Lp.x, Lp.z)) why = $"lands off it at ({Lp.x:0.0},{Lp.z:0.0})";
                else if (!RideLandOk(m, r, p.x + dir.x * rng * 0.8f, p.z + dir.z * rng * 0.8f)) why = $"short of it at ({p.x + dir.x * rng * 0.8f:0.0},{p.z + dir.z * rng * 0.8f:0.0})";
                else miss = perp + 0.35f * Math.Abs(along - rng);
            }
            // where round the disc we are against where (worked out at the start) the jump lines up best; >0: gone past it
            float ang = MathF.Atan2(rz, rx), dAng = float.NaN;
            if (!float.IsNaN(r.PhiBest))
            {
                dAng = (D.W >= 0f ? r.PhiBest - ang : ang - r.PhiBest);
                while (dAng > MathF.PI) dAng -= 2f * MathF.PI;
                while (dAng < -MathF.PI) dAng += 2f * MathF.PI;
            }
            // (what each bot saw, round its first discs: some went round twice and the log couldn't say why)
            if (_rcRideTraceLines < 400 && now >= r.NextTrace && (_rcRideTraced.Contains(b.NetId) || _rcRideTraced.Count < 10))
            {
                _rcRideTraced.Add(b.NetId); _rcRideTraceLines++; r.NextTrace = now + 0.2f;
                MelonLogger.Msg($"[race] ride trace bot {b.NetId} ({D.Cx:0},{D.Cz:0}) +{now - r.RideFrom:0.0}s: {rr:0.0} m out at {ang * Mathf.Rad2Deg:0} deg" +
                                $"{(float.IsNaN(dAng) ? "" : $" ({dAng * Mathf.Rad2Deg:+0;-0} past the best)")}, {vgm:0.0} m/s; " +
                                (why != null ? "no: " + why : $"lands ({Lp.x:0.0},{Lp.z:0.0}), {miss:0.0} m off"));
            }
            // and if the measured line-up won't say go right at the best point on the rim, going near full speed: go anyway,
            // as long as it comes down on the platform
            if (float.IsInfinity(miss) && !float.IsNaN(dAng) && Math.Abs(dAng) < 0.12f && r.PhiMiss < r.TR && rr > D.MapR - 2.2f && vgm > 14f)
            {
                dir = r.Vg / vgm; Lp = p + dir * RideRange(r.Vg);
                if (RideLandOk(m, r, Lp.x, Lp.z)) { miss = r.TR * 0.4f; r.PrevMiss = float.PositiveInfinity; }
            }
            if (miss < r.BestMiss) r.BestMiss = miss;
            // go as it lines up: right on it, or just past the best it gets this time round
            bool go = miss < r.TR * 0.5f || (r.PrevMiss < r.TR && miss > r.PrevMiss && miss < r.TR * 1.5f);
            // the 10% that fall: on one of their first three discs they go too early, at full tilt, and come down in the pit
            // (from there it's the walk along the bottom and the ramp back up at the end)
            bool failHere = s.DzFall && !s.DzFell && s.DzRides - 1 == s.DzFallSeq && r.ToDisc;
            if (failHere)
            {
                if (s.DzFallFrom < 0f) s.DzFallFrom = now;
                go = false;
                if (now - s.DzFallFrom > 6f) s.DzFell = true;          // (no bad line-up in 6 s: forget it, go properly)
                else if (vgm > 14f && rr > D.MapR - 2.4f && !float.IsNaN(dAng) && dAng < -0.5f && dAng > -1.3f)
                {
                    Vector3 df = r.Vg / vgm, Lf = p + df * vgm * 0.667f;
                    if (Lf.z > DhPitZ0 && Lf.z < DhPitZ1 && RaceNodeLevelXZ(m, Lf.x, Lf.z, D.Top, 2f, 2f) < 0 && RaceNodeLevelXZ(m, Lf.x, Lf.z, DhPitY - 6f, 6f, 6f) >= 0)
                    {
                        go = true; dir = df; Lp = Lf; s.DzFell = true;
                        if (_rcFallLogs++ < 10) MelonLogger.Msg($"[race] bot {b.NetId} goes too early off turntable ({D.Cx:0},{D.Cz:0}) ({-dAng * Mathf.Rad2Deg:0} deg before the point) and drops into the pit, on purpose (one in ten do)");
                    }
                }
            }
            r.PrevMiss = miss;
            if (go)
            {
                Vector3 jd = dir != Vector3.zero ? dir : move;
                wantJump = true; s.JumpCd = now + 0.9f; s.SelfJumpAt = now;
                // dive only if it needs the extra metres: diving onto the next disc they lay there ~1.3 s getting up while it
                // carried them round, then got out to its rim just after the point to jump from, and went round again (the
                // log: 3.0 s on the second disc, every one jumping 20-25 deg late). On its feet, a bean lands near the rim
                // and is running straight away. At 20 m/s a plain jump reaches ~13 m.
                float rng0 = vgm * 0.667f;
                bool noDive = dir != Vector3.zero && RideLandOk(m, r, p.x + dir.x * rng0, p.z + dir.z * rng0)
                              && RideLandOk(m, r, p.x + dir.x * rng0 * 0.85f, p.z + dir.z * rng0 * 0.85f);
                if (failHere) noDive = true;
                s.LeapDiveAt = noDive ? 0f : now + 0.2f;
                // in the air: hold for where we want to come down (the momentum does the distance; holding for it steers the rest)
                Vector3 toT = r.T - p; toT.y = 0f;
                s.LeapAim = r.ToDisc ? r.T : r.T + (toT.sqrMagnitude > 0.01f ? toT.normalized * 3f : Vector3.zero); s.LeapAimUntil = now + 1.4f;
                if (failHere) s.LeapAim = p + jd * 200f;      // (and no steering back for the disc in the air: it's meant to miss)
                _rcRideJumps++;
                if (_rcRideLogs < 40)
                {
                    _rcRideLogs++;
                    MelonLogger.Msg($"[race] bot {b.NetId} ran round turntable ({D.Cx:0},{D.Cz:0}) {now - r.RideFrom:0.0} s{(r.Attempt > 0 ? $" (try {r.Attempt + 1})" : "")} and jumps off at ({p.x:0.0},{p.y:0.0},{p.z:0.0}), {rr:0.0} m out, " +
                                    $"going {vgm:0.0} m/s over the ground ({r.Vg.x:0.0},{r.Vg.z:0.0}); comes down about ({Lp.x:0.0},{Lp.z:0.0}), " +
                                    $"{Math.Min(miss, r.PrevMiss):0.0} m off ({r.T.x:0.0},{r.T.y:0.0},{r.T.z:0.0}) on {(r.ToDisc ? "the next disc" : "the platform")}, {(noDive ? "no dive" : "diving")}");
                }
                r.JumpedAt = now; r.JumpDir = jd;
                return true;
            }
            if (!r.StuckLogged && now - r.RideFrom > 8f && _rcRideStuckLogs < 12)
            {
                r.StuckLogged = true; _rcRideStuckLogs++;
                MelonLogger.Msg($"[race] bot {b.NetId} has run round turntable ({D.Cx:0},{D.Cz:0}) {now - r.RideFrom:0} s without going: {rr:0.0} m out (wants {r.RL:0.0}), " +
                                $"going {vgm:0.0} m/s over the ground, best line-up {r.BestMiss:0.0} m (goes under {r.TR:0.0}); for ({r.T.x:0.0},{r.T.y:0.0},{r.T.z:0.0})");
            }
            return true;
        }

        // the jump off disc D the way goes (the field leaves D with a jump): what it's for. The next disc: come down well in
        // on it (its middle, give or take 6 m). A platform: a few metres past where the jump lands. Null: the way off isn't a jump.
        private static SpinRideSt RaceRidePlan(RaceMap m, int node, RaceSpin D, float now, float edge)
        {
            var F = RF(m);
            int di = _rcSpins.IndexOf(D) + 1, n = node, land = -1;
            for (int k = 0; k < 400 && n >= 0; k++)
            {
                int nx = F.Next[n];
                if (nx < 0) break;
                if (m.SpinOf[nx] != di)
                {
                    if (m.SpinOf[n] == di && (F.Kind[n] == 3 || F.Kind[n] == 4)) land = nx;
                    break;
                }
                n = nx;
            }
            if (land < 0) return null;
            // (each its own way in from the rim, 1.2-2.2 m, so they don't look like they're all following one path)
            var r = new SpinRideSt { D = D, RL = Math.Max(2f, D.MapR - 1.2f - edge), LandY = m.H[land], LandSpin = m.SpinOf[land], PlanAt = now + 10f };
            if (r.LandSpin > 0 && r.LandSpin - 1 < _rcSpins.Count && _rcSpins[r.LandSpin - 1].MapR > 3f)
            {
                var B = _rcSpins[r.LandSpin - 1];
                r.ToDisc = true; r.T = new Vector3(B.Cx, m.H[land], B.Cz); r.TR = Math.Min(6f, B.MapR * 0.6f);
            }
            else
            {
                int t = land; float run = 0f;
                for (int k = 0; k < 20 && run < 3f; k++) { int nx = F.Next[t]; if (nx < 0 || F.Kind[t] == 3) break; run += HorizDist(RPos(m, t), RPos(m, nx)); t = nx; }
                r.T = RPos(m, t); r.TR = 4f;
            }
            // where round the rim it lines up best, running flat out with the spin (they ride ~0.5 m out from where they aim)
            {
                float Rr = r.RL + 0.5f, vv = Math.Abs(D.W) * Rr + _navRunSpeed, rng = vv * RideFlight + RideDiveAdd;
                for (int i = 0; i < 180; i++)
                {
                    float ph = i * MathF.PI / 90f, cx = MathF.Cos(ph), cz = MathF.Sin(ph);
                    Vector3 L = new Vector3(D.Cx + Rr * cx, r.LandY, D.Cz + Rr * cz);
                    Vector3 td = D.W >= 0f ? new Vector3(cz, 0f, -cx) : new Vector3(-cz, 0f, cx);
                    Vector3 rel = r.T - L; rel.y = 0f;
                    float along = Vector3.Dot(rel, td), perp = (rel - td * along).magnitude;
                    if (along <= 0.4f * rng || along >= 1.5f * rng) continue;
                    if (!RideLandOk(m, r, L.x + td.x * rng, L.z + td.z * rng) || !RideLandOk(m, r, L.x + td.x * rng * 0.8f, L.z + td.z * rng * 0.8f)) continue;
                    float ms = perp + 0.35f * Math.Abs(along - rng);
                    if (ms < r.PhiMiss) { r.PhiMiss = ms; r.PhiBest = ph; }
                }
            }
            if (_rcRidePlanLogs < 16)
            {
                _rcRidePlanLogs++;
                MelonLogger.Msg($"[race] ride plan on turntable ({D.Cx:0},{D.Cz:0}) ({D.W * Mathf.Rad2Deg:+0;-0} deg/s): round the rim {r.RL:0.0} m out with the spin, " +
                                $"jump for ({r.T.x:0.0},{r.T.y:0.0},{r.T.z:0.0}) ({(r.ToDisc ? "the next disc's middle" : "the platform")}, within {r.TR:0.0} m); " +
                                (float.IsNaN(r.PhiBest) ? "no point on the rim lines up at full speed" : $"best from {r.PhiBest * Mathf.Rad2Deg:0} deg round, {r.PhiMiss:0.0} m off"));
            }
            return r;
        }

        // ---- the first part's turntables (18 Nov: the bots still went through the pink ring in the middle instead of
        // round the circle. It doesn't have to be the very edge, three fifths of the way out is enough).
        // Most (65%) go round each one the way it turns, 0.6-0.75 of the way out, from where they get on to where the way
        // leaves it on the far side: the floor carries them round as they run (~15 m/s over the ground), where straight over
        // the middle it pushes them sideways the whole way.
        private class SpinCircleSt { public RaceSpin D; public Vector3 E; public float AE, Rc, Sgn; public bool None; }
        private static readonly Dictionary<uint, SpinCircleSt> _rcCircle = new Dictionary<uint, SpinCircleSt>();
        private static int _rcCircleLogs, _rcFallLogs;
        private static bool RaceSpinCircle(Bot b, RcState s, RaceMap m, int node, Vector3 p, float now, ref Vector3 move)
        {
            if (!RaceSpinRound || s.DzStyle != DzCircle || m == null || m.SpinOf == null || node < 0) return false;
            var D = RaceSpinUnder(p);
            if (D == null || D.N < 3 || Math.Abs(D.W) < 0.2f || D.MapR < 3f || D.MapR > RideMaxR || p.z > DhHopZ0) { _rcCircle.Remove(b.NetId); return false; }
            float rx = p.x - D.Cx, rz = p.z - D.Cz, rr = MathF.Sqrt(rx * rx + rz * rz), ang = MathF.Atan2(rz, rx);
            if (!_rcCircle.TryGetValue(b.NetId, out var c) || c.D != D)
            {
                c = new SpinCircleSt { D = D, None = true, Sgn = D.W >= 0f ? -1f : 1f };       // (+W: the angle goes down)
                _rcCircle[b.NetId] = c;
                // where the way leaves this disc
                var F = RF(m); int di = _rcSpins.IndexOf(D) + 1, n = node, exit = -1;
                for (int k = 0; k < 400 && n >= 0; k++)
                {
                    int nx = F.Next[n]; if (nx < 0) break;
                    if (m.SpinOf[nx] != di) { if (F.Kind[n] == 0 || F.Kind[n] == 1) exit = nx; break; }
                    n = nx;
                }
                if (exit >= 0)
                {
                    c.E = RPos(m, exit);
                    c.AE = MathF.Atan2(c.E.z - D.Cz, c.E.x - D.Cx);
                    float left = (c.AE - ang) * c.Sgn; while (left < 0f) left += 2f * MathF.PI; while (left >= 2f * MathF.PI) left -= 2f * MathF.PI;
                    // (round the way it turns only if that's not the long way round; nearly there already: just go)
                    if (left > 0.4f && left < 1.25f * MathF.PI)
                    {
                        c.None = false; c.Rc = D.MapR * (0.6f + 0.15f * s.DzEdge);
                        if (_rcCircleLogs++ < 8)
                            MelonLogger.Msg($"[race] bot {b.NetId} goes round turntable ({D.Cx:0},{D.Cz:0}) the way it turns ({D.W * Mathf.Rad2Deg:+0;-0} deg/s), {c.Rc:0.0} m out, " +
                                            $"{left * Mathf.Rad2Deg:0} deg to where the way leaves it at ({c.E.x:0.0},{c.E.z:0.0}), instead of straight over the middle");
                    }
                }
            }
            if (c.None) return false;
            float rem = (c.AE - ang) * c.Sgn; while (rem < 0f) rem += 2f * MathF.PI; while (rem >= 2f * MathF.PI) rem -= 2f * MathF.PI;
            // round far enough (or gone past it): off it the normal way
            if (rem < 0.3f || rem > 1.6f * MathF.PI) { c.None = true; return false; }
            Vector3 radN = rr > 0.05f ? new Vector3(rx / rr, 0f, rz / rr) : Vector3.forward;
            Vector3 tan = D.W >= 0f ? new Vector3(radN.z, 0f, -radN.x) : new Vector3(-radN.z, 0f, radN.x);
            move = (tan + radN * Mathf.Clamp(-(rr - c.Rc) * 1.0f, -1.2f, 1.2f)).normalized;
            s.Doing = "circle"; s.BestAt = now;
            return true;
        }

        // The spinning doors in the pit: tall panels (5.7 m tall, 0.5 m thick, 21 m across) turning about the vertical. As
        // a spinning bar their capsule came out 2.85 m thick (half their height), so a bean would keep 3 m off a 0.5 m door;
        // instead: the bar at bean height, as thick as a bean is tall.
        private static void RaceSegUpright(RaceHaz h)
        {
            try
            {
                if (h.RotT == null) return;
                Vector3 A = h.RotT.TransformPoint(h.SegLA), B = h.RotT.TransformPoint(h.SegLB);
                float bot = h.C.bounds.min.y, tall = h.C.bounds.size.y;
                if (tall < 2.5f || Math.Abs(A.y - B.y) > 0.5f) return;      // (not a tall upright panel turning flat)
                float y = bot + 0.9f; A.y = y; B.y = y;
                h.SegLA = h.RotT.InverseTransformPoint(A); h.SegLB = h.RotT.InverseTransformPoint(B);
                h.SegR = Math.Max(h.SegThin, 0.9f);
            }
            catch { }
        }

        // ---- the balls
        private static readonly List<COMMON_PrefabSpawner> _rcSpawners = new List<COMMON_PrefabSpawner>();
        private static float _rcSpawnersAt = -1f, _rcSpawnAt;
        private static int _rcBallLogs, _rcBallsSeen;

        private static void RaceSpawnScan(float now)
        {
            if (now < _rcSpawnAt) return;
            _rcSpawnAt = now + 0.15f;
            _rcHaz.RemoveAll(h => h.Boulder && (h.C == null || !h.C.gameObject.activeInHierarchy));
            try
            {
                if (_rcSpawnersAt < 0f || now - _rcSpawnersAt > 15f)
                {
                    _rcSpawnersAt = now; _rcSpawners.Clear();
                    foreach (var sp in UnityEngine.Object.FindObjectsOfType<COMMON_PrefabSpawner>())
                        if (sp != null && StartPositions.InLevel(sp)) _rcSpawners.Add(sp);
                }
                foreach (var sp in _rcSpawners)
                {
                    if (sp == null) continue;
                    var list = sp._currentInstances;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var go = list[i];
                        if (go == null || !go.activeInHierarchy) continue;
                        foreach (var c in go.GetComponentsInChildren<Collider>())
                        {
                            if (c == null || c.isTrigger || !c.enabled) continue;
                            bool known = false; foreach (var h in _rcHaz) if (h.C == c) { known = true; break; }
                            if (known) continue;
                            RaceAddHaz(c); _rcHaz[_rcHaz.Count - 1].Boulder = true; _rcBallsSeen++;
                            if (_rcBallLogs < 6)
                            {
                                _rcBallLogs++;
                                Vector3 cp = c.bounds.center, cs = c.bounds.size, spp = sp.transform.position;
                                float mass = 0f; try { var rb = c.attachedRigidbody; if (rb != null) mass = rb.mass; } catch { }
                                MelonLogger.Msg($"[race] ball: '{go.name}' ({c.GetIl2CppType().Name} {cs.x:0.0}x{cs.y:0.0}x{cs.z:0.0} m, {mass:0} kg) from spawner " +
                                                $"'{sp.gameObject.name}' at ({spp.x:0.0},{spp.y:0.0},{spp.z:0.0}), first seen at ({cp.x:0.0},{cp.y:0.0},{cp.z:0.0}); {_rcBallsSeen} so far");
                            }
                        }
                    }
                }
            }
            catch (Exception e) { if (_rcBallLogs < 8) { _rcBallLogs++; MelonLogger.Warning("[race] balls: " + e.Message); } }
        }
    }
}
