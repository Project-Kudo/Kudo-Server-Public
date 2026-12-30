// Egg Scramble: the way out of each nest, learned from a real player.
//
// The nests are pits with steps round the wall. Following the level's sparse waypoints didn't work (they float above
// the steps, cut across the pit, and the jumps in between are unmarked). So: whenever a real player climbs out of a
// nest, the server records their path from the pit floor to outside it (positions every 0.1 s, plus where they
// jumped) and keeps the quickest one per nest, saved to UserData/EggScrambleExits.txt so it survives restarts.
// Bots in a pit then follow that path: same spots, same jumps.
// Now only a fallback: the nest maps in EggNav.cs (worked out from the nests themselves) are used as soon as they're
// ready, a second or two into the round.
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
        private class ExitPath { public List<Vector3> Pts = new List<Vector3>(); public List<bool> Jump = new List<bool>(); public float Seconds; public int Wins, Fails; }
        // several ways out per nest (the stairs on either side, ...): a climb that ends up somewhere new is kept as
        // another way; one that takes the same way as a known one only replaces it if it was quicker
        private static readonly Dictionary<int, List<ExitPath>> _exits = new Dictionary<int, List<ExitPath>>();
        private const int MaxExitsPerNest = 4;
        private static bool _exitsLoaded;
        private class Climber { public int Nest = -99; public List<Vector3> Pts = new List<Vector3>(); public float MinY = float.MaxValue; public bool Boosted; }
        private static readonly Dictionary<int, Climber> _climbers = new Dictionary<int, Climber>();
        private static readonly List<(Vector3, GameObject)> _exitTmp = new List<(Vector3, GameObject)>();
        private static float _nextExitSample;

        private static string ExitsFile => Path.Combine(MelonEnvironment.UserDataDirectory, "EggScrambleExits.txt");

        private static void LoadExits()
        {
            if (_exitsLoaded) return;
            _exitsLoaded = true;
            try
            {
                if (!File.Exists(ExitsFile)) { MelonLogger.Msg("[bots] Egg Scramble: no recorded nest exits yet. Climb out of each nest once and the bots will learn the way."); return; }
                foreach (var line in File.ReadAllLines(ExitsFile))
                {
                    var parts = line.Split('|');
                    if (parts.Length < 3) continue;
                    var e = new ExitPath { Seconds = float.Parse(parts[1], CultureInfo.InvariantCulture) };
                    foreach (var pt in parts[2].Split(';'))
                    {
                        var c = pt.Split(',');
                        if (c.Length < 4) continue;
                        e.Pts.Add(new Vector3(float.Parse(c[0], CultureInfo.InvariantCulture), float.Parse(c[1], CultureInfo.InvariantCulture), float.Parse(c[2], CultureInfo.InvariantCulture)));
                        e.Jump.Add(c[3] == "1");
                    }
                    if (e.Pts.Count <= 2) continue;
                    int team = int.Parse(parts[0]);
                    if (!_exits.TryGetValue(team, out var list)) _exits[team] = list = new List<ExitPath>();
                    list.Add(e);
                }
                var sb = new System.Text.StringBuilder("[bots] Egg Scramble: loaded recorded exits:");
                foreach (var kv in _exits) sb.Append($" nest {kv.Key}: {kv.Value.Count} way(s);");
                MelonLogger.Msg(sb.ToString());
            }
            catch (Exception ex) { MelonLogger.Warning("[bots] couldn't read nest exits: " + ex.Message); }
        }

        private static void SaveExits()
        {
            try
            {
                var lines = new List<string>();
                foreach (var kv in _exits)
                    foreach (var ep in kv.Value)
                    {
                        var sb = new System.Text.StringBuilder($"{kv.Key}|{ep.Seconds.ToString("0.00", CultureInfo.InvariantCulture)}|");
                        for (int i = 0; i < ep.Pts.Count; i++)
                        {
                            var v = ep.Pts[i];
                            if (i > 0) sb.Append(';');
                            sb.Append(string.Format(CultureInfo.InvariantCulture, "{0:0.00},{1:0.00},{2:0.00},{3}", v.x, v.y, v.z, ep.Jump[i] ? 1 : 0));
                        }
                        lines.Add(sb.ToString());
                    }
                File.WriteAllLines(ExitsFile, lines);
            }
            catch (Exception ex) { MelonLogger.Warning("[bots] couldn't save nest exits: " + ex.Message); }
        }

        // watch real players: in a pit, then out of it = a recorded way out
        private static void RecordExits(float now)
        {
            if (now < _nextExitSample) return;
            _nextExitSample = now + 0.1f;
            Players.RealPlayers(_exitTmp);
            foreach (var (pos, go) in _exitTmp)
            {
                if (go == null) continue;
                int key = go.GetInstanceID();
                if (!_climbers.TryGetValue(key, out var c)) _climbers[key] = c = new Climber();
                Nest inside = null;
                foreach (var n in _esNests) if (InBoxXZ(n.Box, pos, 0.3f)) { inside = n; break; }
                if (inside != null)
                {
                    if (c.Nest != inside.Team) { c.Nest = inside.Team; c.Pts.Clear(); c.MinY = float.MaxValue; c.Boosted = false; }
                    c.Pts.Add(pos);
                    if (c.Pts.Count > 600) c.Pts.RemoveAt(0);
                    // the climb starts the last time they were down on the pit floor
                    if (pos.y < c.MinY + 0.4f) { if (pos.y < c.MinY) c.MinY = pos.y; c.Pts.Clear(); c.Pts.Add(pos); c.Boosted = false; }
                    // standing on an egg or another bean on the way up: that's a boost the bots can't count on (the egg
                    // won't be there for them), so this climb won't be learned
                    else if (!c.Boosted && StandingOnSomethingLoose(pos, go)) c.Boosted = true;
                    continue;
                }
                // just left a nest: was it a climb out of the pit (risen at least a metre and a half)?
                if (c.Nest != -99 && c.Pts.Count >= 5)
                {
                    var nest = NestOf(c.Nest);
                    c.Pts.Add(pos);
                    float rise = pos.y - c.MinY, secs = c.Pts.Count * 0.1f;
                    if (!_exits.TryGetValue(c.Nest, out var known)) _exits[c.Nest] = known = new List<ExitPath>();
                    // the same way as one we know (it comes out of the pit at about the same place)?
                    int same = -1;
                    for (int k = 0; k < known.Count; k++)
                    {
                        Vector3 a = known[k].Pts[known[k].Pts.Count - 1] - pos; a.y = 0f;
                        Vector3 mid = known[k].Pts[known[k].Pts.Count / 2] - c.Pts[c.Pts.Count / 2]; mid.y = 0f;
                        if (a.magnitude < 3.5f && mid.magnitude < 3f) { same = k; break; }
                    }
                    bool keep = nest != null && rise > 1.5f && !c.Boosted &&
                                (same >= 0 ? secs < known[same].Seconds - 0.3f : known.Count < MaxExitsPerNest);
                    if (c.Boosted && rise > 1.5f)
                        MelonLogger.Msg($"[bots] Egg Scramble: not learning that climb out of nest {c.Nest}, it used an egg or a bean as a step");
                    if (keep)
                    {
                        var e = new ExitPath { Seconds = secs };
                        for (int i = 0; i < c.Pts.Count; i++)
                        {
                            e.Pts.Add(c.Pts[i]);
                            // a jump starts where the height goes up fast over the next couple of samples
                            bool j = i + 2 < c.Pts.Count && c.Pts[i + 2].y - c.Pts[i].y > 0.35f && (i == 0 || c.Pts[i].y - c.Pts[i - 1].y < 0.15f);
                            e.Jump.Add(j);
                        }
                        if (same >= 0) known[same] = e; else known.Add(e);
                        SaveExits();
                        int jumps = 0; foreach (bool jj in e.Jump) if (jj) jumps++;
                        MelonLogger.Msg($"[bots] Egg Scramble: {(same >= 0 ? $"quicker version of way {same + 1}" : $"NEW way out (#{known.Count})")} of nest {c.Nest} " +
                                        $"from a player: {e.Pts.Count} points, {jumps} jump(s), {secs:0.0} s, climbed {rise:0.0} m");
                    }
                }
                c.Nest = -99; c.Pts.Clear(); c.MinY = float.MaxValue;
            }
        }

        // is whatever's right under this player's feet an egg or another bean (not the level)?
        private static bool StandingOnSomethingLoose(Vector3 pos, GameObject self)
        {
            try
            {
                var selfRoot = self != null ? self.transform.root : null;
                foreach (var h in Physics.RaycastAll(pos + Vector3.up * 0.5f, Vector3.down, 1.1f, -1, QueryTriggerInteraction.Ignore))
                {
                    if (h.collider == null || (selfRoot != null && h.collider.transform.root == selfRoot)) continue;
                    if (h.collider.GetComponentInParent<CarryObject>() != null) return true;
                    if (Players.IsBean(h.collider)) return true;
                }
            }
            catch { }
            return false;
        }

        // A learned way the bots keep failing on (stuck at the same spot again and again, nobody ever making it out
        // that way): it's not a way out for them, whatever the player did. Forget it.
        private static void WayFailed(Nest nest, List<ExitPath> ways, ExitPath e)
        {
            e.Fails++;
            if (e.Fails < 6 || e.Wins > 0 || ways.Count < 2) return;
            ways.Remove(e);
            SaveExits();
            MelonLogger.Msg($"[bots] Egg Scramble: dropped a way out of nest {nest.Team}, bots got stuck on it {e.Fails} times and never made it out ({ways.Count} way(s) left)");
            foreach (var o in _es.Values) if (o.ExitNest == nest.Team) o.ExitNest = -99;   // everyone on it picks again
        }

        private static int _wayLogs, _exitStuckLogs;
        // beans (bots and players) on a way out from point 'from' to the end, apart from whoever is at 'self'
        private static int CrowdOnWay(ExitPath e, int from, Vector3 self)
        {
            int n = 0;
            foreach (var bn in _beans)
            {
                Vector3 ds = bn.Pos - self; ds.y = 0f;
                if (ds.sqrMagnitude < 0.25f) continue;                             // that's us
                for (int i = Math.Max(0, from); i < e.Pts.Count; i += 2)
                {
                    Vector3 d = bn.Pos - e.Pts[i];
                    if (Math.Abs(d.y) < 1.5f && new Vector2(d.x, d.z).sqrMagnitude < 1.3f * 1.3f) { n++; break; }
                }
            }
            return n;
        }

        // follow the recorded way out of this nest; false if there's none
        private static bool FollowRecordedExit(Bot b, EsState s, Nest nest, Vector3 p, float now, ref Vector3 goal)
        {
            if (!_exits.TryGetValue(nest.Team, out var ways) || ways.Count == 0) return false;
            // which way out: chosen once per climb, the nearer start more likely, a less crowded way more likely
            if (s.ExitNest != nest.Team || s.ExitWay >= ways.Count)
            {
                s.ExitNest = nest.Team; s.ExitAt = -1;
                float bestW = float.MaxValue; int pick = 0;
                for (int k = 0; k < ways.Count; k++)
                {
                    Vector3 d0 = ways[k].Pts[0] - p; d0.y = 0f;
                    int users = 0; foreach (var o in _es.Values) if (o != s && o.ExitNest == nest.Team && o.ExitWay == k) users++;
                    // beans actually standing on those stairs right now count most: nobody queues behind a pile-up
                    float w = d0.magnitude + CrowdOnWay(ways[k], 0, p) * 5f + users * 2f + (float)_rng.NextDouble() * 4f
                              + Math.Max(0, ways[k].Fails - ways[k].Wins) * 2f;         // a way that keeps failing, less likely
                    if (w < bestW) { bestW = w; pick = k; }
                }
                s.ExitWay = pick;
            }
            var e = ways[s.ExitWay];
            // where on the path are we: the furthest-along point that's close and at our height
            int at = -1; float bestScore = float.MaxValue;
            for (int i = 0; i < e.Pts.Count; i++)
            {
                Vector3 d = e.Pts[i] - p; float dy = Math.Abs(d.y); d.y = 0f;
                if (dy > 0.9f) continue;
                float score = d.magnitude - i * 0.02f;
                if (d.magnitude < 2.5f && score < bestScore) { bestScore = score; at = i; }
            }
            if (at < 0)
            {
                // not on it: head for its start (on the pit floor), hopping up if it's on a ledge above us
                goal = e.Pts[0];
                Vector3 ts = e.Pts[0] - p; float tsUp = ts.y; ts.y = 0f;
                if (tsUp > 0.45f && ts.magnitude < 1.4f && now >= b.JumpUntil + 0.35f) b.JumpUntil = now + 0.25f;
                if (s.ExitAt != -2) { s.ExitAt = -2; s.ExitAtSince = now; s.ExitRef = p; }
                else if ((p - s.ExitRef).magnitude > 1f) { s.ExitAtSince = now; s.ExitRef = p; }
                else if (now - s.ExitAtSince > 2f && now >= s.NextExitLog && _exitStuckLogs < 40)
                {
                    s.NextExitLog = now + 3f; _exitStuckLogs++;
                    Vector3 nc0 = nest.Center;
                    bool ce = false; try { ce = b.Fgcc != null && b.Fgcc.IsCarrying; } catch { }
                    MelonLogger.Msg($"[exit] bot {b.NetId} stuck {now - s.ExitAtSince:0.0} s in nest {nest.Team}, not on way {s.ExitWay + 1}: its start is {ts.magnitude:0.0} m away, {tsUp:0.00} m up; " +
                                    $"at ({p.x - nc0.x:0.0},{p.y - nc0.y:0.0},{p.z - nc0.z:0.0}) from its centre, carrying {ce}, {NestCrowd(nest)} beans in the nest");
                }
                return true;
            }
            // Look ahead along the path, but not round corners and never past the next step up: aiming 4 points ahead
            // cut the corner at the foot of the stairs and walked carriers straight into the tall side of the block
            // (the "middle"), a step far too big for them. Aim at the edge of the next step instead, then climb it.
            int ahead = at; float run = 0f;
            for (int i = at + 1; i < e.Pts.Count; i++)
            {
                Vector3 seg = e.Pts[i] - e.Pts[i - 1]; seg.y = 0f;
                run += seg.magnitude; ahead = i;
                if (run >= 1.5f || e.Pts[i].y - p.y > 0.45f) break;
            }
            Vector3 toAhead = e.Pts[ahead] - p; float rise = toAhead.y; toAhead.y = 0f;
            bool carryingEgg = false; try { carryingEgg = b.Fgcc != null && b.Fgcc.IsCarrying; } catch { }
            // Off to the side of the stairs (anywhere within 2.5 m counts as "on the way"), with a step coming up:
            // get back onto the line first. Heading for the step edge from beside the block walked them into its
            // tall side, and that's where they all piled up.
            Vector3 toLine = e.Pts[at] - p; toLine.y = 0f;
            bool offLine = toLine.magnitude > 0.7f;
            if (offLine && rise > 0.45f) goal = e.Pts[at];
            else goal = e.Pts[ahead] + (toAhead.sqrMagnitude > 0.01f ? toAhead.normalized * 0.5f : Vector3.zero);
            // (22:23 fix: a hop I added here last time sat between that 'if' and its 'else', so the 'else' hung off the hop
            // instead: bots beside the stairs aimed straight at the step edge again, into the tall side of the block,
            // and piled up there. That was the huddle.)
            // At the end of the way (the top step, the rim): keep going, OUT. The recorded way stops the moment the player
            // left the nest, but a bot still counts as in the nest for another half metre: it walked to the last point,
            // stood on it (nothing further to aim at), and mashed jump and turned left and right forever, egg in hand.
            // So past the end, aim 3 m further out along the way's last direction.
            int last = e.Pts.Count - 1;
            if (ahead >= last - 1 && !(offLine && rise > 0.45f))
            {
                Vector3 outDir = e.Pts[last] - e.Pts[Math.Max(0, last - 5)]; outDir.y = 0f;
                if (outDir.sqrMagnitude < 0.04f) { outDir = e.Pts[last] - nest.Center; outDir.y = 0f; }
                if (outDir.sqrMagnitude > 0.0001f) goal = e.Pts[last] + outDir.normalized * 3f;
            }
            // Is there really a step face in front of us, on the way to where we're heading? Look (knee high) instead of
            // guessing from distances to recorded points (those can be mid-air, or well back from the edge).
            float upThere = (offLine && rise > 0.45f ? e.Pts[at].y : e.Pts[ahead].y) - p.y;
            Vector3 hdg = goal - p; hdg.y = 0f;
            float face = 99f;
            if (upThere > 0.45f && hdg.sqrMagnitude > 0.01f) face = FreeDistAt(p, hdg.normalized, 2.5f, 0.35f);
            if (face > 2.4f) face = 99f;
            // empty-handed: a face right in front and the way goes up: hop
            if (!carryingEgg && face < 1.0f && now >= b.JumpUntil + 0.35f) b.JumpUntil = now + 0.22f + (float)_rng.NextDouble() * 0.1f;
            // (With an egg the nest's own map does the climbing now, EggNav.cs: this old way out is only the fallback for
            // the first second of a round, while the maps are still being made.)
            // A step up right in front: hop it. Carrying, the egg sticks out in front and the bean is slower: take off
            // only right at the edge (from further out the egg hits the step and blocks the jump).
            float hopFrom = carryingEgg ? 0.75f : 1.3f;
            if (!offLine && rise > 0.45f && toAhead.magnitude < hopFrom && now >= b.JumpUntil + 0.35f) b.JumpUntil = now + 0.22f + (float)_rng.NextDouble() * 0.1f;
            // the player jumped around here: so do we (carrying: only once we're at the very spot they jumped from)
            for (int i = at; i <= Math.Min(at + (carryingEgg ? 1 : 3), e.Pts.Count - 1); i++)
            {
                if (!e.Jump[i] || now < b.JumpUntil + 0.35f) continue;
                Vector3 toJ = e.Pts[i] - p; toJ.y = 0f;
                if (carryingEgg && toJ.magnitude > 0.6f) continue;
                b.JumpUntil = now + 0.22f + (float)_rng.NextDouble() * 0.12f; break;
            }
            // Stairs jammed (or we've been stuck on the same spot a while): if the other way is clearer, go that
            // way instead, like a player who sees the pile-up. Only early in the climb, and not back and forth.
            if (ways.Count > 1 && now >= s.ExitSwitchAt + 3f && at < e.Pts.Count * 2 / 3 && now >= s.NextCrowdCheck)
            {
                s.NextCrowdCheck = now + 0.5f;
                int here = CrowdOnWay(e, at, p);
                bool stuckLong = at == s.ExitAt && now - s.ExitAtSince > 1.2f;
                if (here >= 2 || stuckLong)
                {
                    int alt = -1, altCrowd = int.MaxValue;
                    for (int k = 0; k < ways.Count; k++)
                    {
                        if (k == s.ExitWay) continue;
                        int c2 = CrowdOnWay(ways[k], 0, p);
                        if (c2 < altCrowd) { altCrowd = c2; alt = k; }
                    }
                    if (alt >= 0 && altCrowd < here + (stuckLong ? 1 : 0))
                    {
                        s.ExitWay = alt; s.ExitAt = -1; s.ExitSwitchAt = now;
                        if (_wayLogs++ < 10) MelonLogger.Msg($"[bots] bot {b.NetId}: switching to way {s.ExitWay + 1} of nest {nest.Team}, it's clearer ({altCrowd} vs {here} beans{(stuckLong ? ", stuck" : "")})");
                        return true;                                       // next frame: head for the other stairs
                    }
                }
            }
            // Stuck on the way out (usually other beans on the step): mash jump like a player, uneven rhythm, and
            // shoulder past sideways a bit instead of pushing straight into the bean in front.
            // Climb assist: stuck at the foot of a step for a moment (the egg catching the edge, a bean in the way): a proper
            // hop up and onto it, like a player who times the jump right. Toward the next step of the path, never sideways
            // into the block.
            if (!offLine && rise > 0.45f && toAhead.magnitude < 1.4f && at == s.ExitAt && now - s.ExitAtSince > 0.6f && now >= s.NextClimbBoost)
            {
                s.NextClimbBoost = now + 1.2f;
                try
                {
                    var body = b.Fgcc != null ? b.Fgcc.RigidBody : null;
                    if (body != null)
                    {
                        Vector3 v = body.velocity, f = toAhead.normalized * 3f;
                        body.velocity = new Vector3(f.x, Mathf.Max(v.y, 4.5f + rise * 1.5f), f.z);
                    }
                }
                catch { }
                b.JumpUntil = now + 0.2f;
            }
            if (at == s.ExitAt && now - s.ExitAtSince > 2f && now >= s.NextExitLog && _exitStuckLogs < 40)
            {
                s.NextExitLog = now + 3f; _exitStuckLogs++;
                Vector3 nc = nest.Center, glx = goal - p; glx.y = 0f;
                MelonLogger.Msg($"[exit] bot {b.NetId} stuck {now - s.ExitAtSince:0.0} s on way {s.ExitWay + 1} of nest {nest.Team}: point {at + 1}/{e.Pts.Count}, " +
                                $"at ({p.x - nc.x:0.0},{p.y - nc.y:0.0},{p.z - nc.z:0.0}) from its centre, next step {rise:0.00} m up {toAhead.magnitude:0.00} m away, " +
                                $"goal {glx.magnitude:0.0} m, carrying {carryingEgg}, off the line {offLine}, beans on the way {CrowdOnWay(e, at, p)}");
            }
            if (at != s.ExitAt) { s.ExitAt = at; s.ExitAtSince = now; }
            else if (now - s.ExitAtSince > 3f && CrowdOnWay(e, at, p) == 0)
            {
                // stuck 3 s on the same spot with nobody in the way: the way itself is the problem
                s.ExitAtSince = now;
                WayFailed(nest, ways, e);
                if (s.ExitNest == -99) return true;                                // that way's gone: pick another next frame
            }
            else if (now - s.ExitAtSince > (at >= last - 1 ? 1.2f : 0.35f))   // (at the end: give it a moment to walk out first)
            {
                // (carrying in front of a step: mash only once at its edge, not from out where the egg hits it)
                bool mashOk = !carryingEgg || rise <= 0.45f || toAhead.magnitude < 0.9f;
                if (mashOk && now >= s.NextSpamJump && now >= b.JumpUntil + 0.05f)
                {
                    b.JumpUntil = now + 0.12f + (float)_rng.NextDouble() * 0.2f;
                    s.NextSpamJump = now + 0.25f + (float)_rng.NextDouble() * 0.45f;
                }
                if (now >= s.ShoveUntil + 0.3f) { s.ShoveUntil = now + 0.35f + (float)_rng.NextDouble() * 0.3f; s.ShoveSide = _rng.Next(2) == 0 ? -1f : 1f; }
            }
            if (now < s.ShoveUntil)
            {
                Vector3 fwd = goal - p; fwd.y = 0f;
                if (fwd.sqrMagnitude > 0.01f) goal += Vector3.Cross(Vector3.up, fwd.normalized) * s.ShoveSide * 1.2f;
            }
            return true;
        }
    }
}
