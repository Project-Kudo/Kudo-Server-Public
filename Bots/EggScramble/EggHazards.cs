// Egg Scramble: the hammers (and anything else in the arena that swings or spins).
//
// Carriers coming out of a nest walked straight into the spinning hammers on the way home: knocked flat, egg flying
// back into the nest it came from. Real players see them coming and go round. So:
//   - At round start every moving obstacle in the level is found: anything with the game's rotator/pendulum
//     components, plus any kinematic body that turns or moves in the first seconds of the round (whatever drives it).
//     For each: where it turns around, how far out it reaches (the area it sweeps), and at what height. Logged as
//     [hazard] lines.
//   - Bots outside the nests that are about to walk through that area go round its edge instead (a little further
//     round with an egg, it makes them wider). The nests' ways out (EggNav.cs) avoid it too.
//   - A small chance (about 1 in 25 hammers a bot comes up to) that it isn't paying attention and walks in anyway:
//     players get caught now and then too.
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;

namespace KudoServer
{
    public static partial class Bots
    {
        private class Hazard
        {
            public string Name, Kind; public Transform T; public Collider[] Cols;
            public Vector3 Pivot; public float R = float.MaxValue, MinY = float.MaxValue, MaxY = float.MinValue;
            public Quaternion Rot0; public Vector3 Pos0; public bool Known, Rotates, Moves, Confirmed; public float SeenR;
            public Vector3 PosSum; public int PosN;
        }
        private static readonly List<Hazard> _hazards = new List<Hazard>();
        private static readonly List<Hazard> _hazardCands = new List<Hazard>();
        private static int _hazardStage; private static float _hazardCheckAt, _hazardGiveUpAt, _hazardStep = -1f;
        private static bool _hazardsChanged; private static float _hazardFieldsAt, _hazardRescanAt;
        private static readonly HashSet<IntPtr> _hazardKnownBodies = new HashSet<IntPtr>();

        // every kinematic body near the arena with something solid on it (beans and eggs aside) that we don't have yet
        private static void HazardCollect()
        {
            Vector3 mid = Vector3.zero; foreach (var n in _esNests) mid += n.Center; if (_esNests.Count > 0) mid /= _esNests.Count;
            foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
            {
                // (no "is it part of the level" check: the hammers are spawned over the network, like the eggs:
                // PB_SpinningHammer, Prefab_SmallSpinningHammer...; the distance to the arena does the job)
                if (rb == null || _hazardKnownBodies.Contains(rb.Pointer)) continue;
                if (Players.IsBean(rb) || rb.GetComponentInParent<CarryObject>() != null) continue;
                bool known = HazardKnownComponent(rb.gameObject);
                if (!rb.isKinematic && !known) continue;
                if (HorizDist(rb.transform.position, mid) > 70f) continue;
                var cols = new List<Collider>();
                foreach (var c in rb.GetComponentsInChildren<Collider>(true)) if (c != null && !c.isTrigger) cols.Add(c);
                if (cols.Count == 0) continue;
                _hazardKnownBodies.Add(rb.Pointer);
                _hazardCands.Add(new Hazard { Name = rb.gameObject.name, T = rb.transform, Cols = cols.ToArray(), Known = known,
                                              Rot0 = rb.transform.rotation, Pos0 = rb.transform.position, Kind = known ? "obstacle" : "moving body" });
            }
        }

        private static void HazardReset() { _hazards.Clear(); _hazardCands.Clear(); _hazardKnownBodies.Clear(); _hazardStage = 0; _hazardStep = -1f; _hazardsChanged = false; _hazardOops = 0; }

        private static bool HazardKnownComponent(GameObject go)
        {
            try
            {
                var root = go.transform.root != null ? go.transform.root.name : go.name;
                foreach (var key in new[] { "Hammer", "Spinner", "Pendulum", "Moving_Bumper", "Bumper_Pole_Moving", "Rotating" })
                    if (go.name.Contains(key) || root.Contains(key)) return true;
                return go.GetComponentInParent<COMMON_Rotator>() != null || go.GetComponentInParent<RotatingRigidBody>() != null
                    || go.GetComponentInParent<COMMON_Pendulum>() != null || go.GetComponentInParent<COMMON_PendulumBumper>() != null
                    || go.GetComponentInParent<AnimRotateObject>() != null;
            }
            catch { return false; }
        }

        // once per physics step: find the moving obstacles at round start, then keep their reach measured
        private static void HazardTick(float now)
        {
            if (Time.fixedTime == _hazardStep) return;
            _hazardStep = Time.fixedTime;
            try
            {
                if (_hazardStage == 0)
                {
                    HazardCollect();
                    _hazardStage = 1; _hazardCheckAt = now + 1f; _hazardGiveUpAt = now + 15f; _hazardRescanAt = now + 3f;
                    return;
                }
                // (hammers spawned a little after the round started: look again every few seconds at first)
                if (_hazardStage == 1 && now >= _hazardRescanAt) { _hazardRescanAt = now + 3f; HazardCollect(); }
                if (_hazardStage == 1 && now >= _hazardCheckAt)
                {
                    // which of them actually move (some only start when the round does: keep checking for a while)
                    _hazardCheckAt = now + 1f;
                    for (int i = _hazardCands.Count - 1; i >= 0; i--)
                    {
                        var h = _hazardCands[i];
                        if (h.T == null) { _hazardCands.RemoveAt(i); continue; }
                        h.Rotates |= Quaternion.Angle(h.T.rotation, h.Rot0) > 4f;
                        h.Moves |= Vector3.Distance(h.T.position, h.Pos0) > 0.3f;
                        if (!h.Rotates && !h.Moves) continue;
                        h.Pivot = h.T.position; h.Confirmed = true;
                        HazardMeasure(h);
                        if (h.R > 12f || h.R < 0.3f) { MelonLogger.Msg($"[hazard] ignoring '{h.Name}' (sweeps {h.R:0.0} m: too big/small to be a hammer)"); _hazardCands.RemoveAt(i); continue; }
                        _hazards.Add(h); _hazardCands.RemoveAt(i); _hazardsChanged = true;
                        MelonLogger.Msg($"[hazard] {(h.Rotates ? "spinning/swinging" : "moving")} {h.Kind} '{h.Name}' at ({h.Pivot.x:0.0},{h.Pivot.y:0.0},{h.Pivot.z:0.0}): " +
                                        $"reaches {h.R:0.0} m out, from y {h.MinY:0.0} to {h.MaxY:0.0}. Bots go round it.");
                    }
                    if (now >= _hazardGiveUpAt)
                    {
                        _hazardStage = 2;
                        int known = 0; foreach (var c in _hazardCands) if (c.Known) known++;
                        MelonLogger.Msg($"[hazard] {_hazards.Count} moving obstacle(s) to keep clear of ({_hazardCands.Count} other kinematic bodies never moved, {known} of them obstacle components)");
                        _hazardCands.Clear();
                    }
                }
                // keep measuring: a turning arm's box is tightest when it lines up with the axes, so its reach is the
                // smallest seen (for things that slide, the biggest)
                foreach (var h in _hazards)
                    if (h.T != null && now >= h.SeenR) { h.SeenR = now + 0.25f; HazardMeasure(h); }
                if (_hazardsChanged && now >= _hazardFieldsAt)
                {
                    _hazardsChanged = false; _hazardFieldsAt = now + 2f;
                    foreach (var m in _navMaps.Values) if (m.Ready && m.H != null) { NavMakeExitFields(m); m.ToTarget.Clear(); }   // the ways out keep clear too
                }
            }
            catch (Exception e) { MelonLogger.Warning("[hazard] " + e.Message); _hazardStage = 2; }
        }

        private static void HazardMeasure(Hazard h)
        {
            // Something that travels (an arm on a turning parent, a pusher): it turns/slides around the middle of
            // where it's been. Something that only turns in place: around itself.
            h.PosSum += h.T.position; h.PosN++;
            if (h.Moves) h.Pivot = h.PosSum / h.PosN;
            float reach = 0f, lo = float.MaxValue, hi = float.MinValue;
            foreach (var c in h.Cols)
            {
                if (c == null) continue;
                var bb = c.bounds;
                lo = Math.Min(lo, bb.min.y); hi = Math.Max(hi, bb.max.y);
                for (int k = 0; k < 4; k++)
                {
                    Vector3 corner = new Vector3((k & 1) == 0 ? bb.min.x : bb.max.x, 0f, (k & 2) == 0 ? bb.min.z : bb.max.z);
                    reach = Math.Max(reach, HorizDist(corner, h.Pivot));
                }
            }
            if (reach <= 0f) return;
            // turning in place: its box is tightest when the arm lines up with the axes, so the smallest reach seen is the
            // real one; travelling: the biggest seen lately
            if (!h.Moves) h.R = Math.Min(h.R, reach);
            else h.R = Math.Max(reach, h.R == float.MaxValue ? 0f : h.R * 0.97f);
            h.MinY = Math.Min(h.MinY, lo); h.MaxY = Math.Max(h.MaxY, hi);
        }

        // is this spot inside a hammer's sweep (at that height)? for the nest maps
        private static float HazardPenaltyAt(Vector3 at)
        {
            foreach (var h in _hazards)
            {
                if (at.y + 1.7f < h.MinY || at.y > h.MaxY + 0.3f) continue;
                if (HorizDist(at, h.Pivot) < h.R + 0.8f) return 12f;
            }
            return 0f;
        }

        // Walking somewhere with a hammer's sweep in the way: go round its edge instead.
        private static bool HazardSteer(Bot b, EsState s, Vector3 p, float now, bool carrying, ref Vector3 goal)
        {
            if (_hazards.Count == 0) return false;
            Vector3 to = goal - p; to.y = 0f;
            float dist = to.magnitude;
            if (dist < 0.3f) return false;
            Vector3 dir = to / dist;
            float look = Math.Min(dist, 7f), pad = carrying ? 1.1f : 0.8f;
            int bestI = -1; float bestT = float.MaxValue;
            for (int i = 0; i < _hazards.Count; i++)
            {
                var h = _hazards[i];
                if (p.y + 1.7f < h.MinY || p.y > h.MaxY + 0.3f) continue;          // not at our height
                if (i == s.HazardIgnore && now < s.HazardIgnoreUntil) continue;     // not paying attention to this one
                float rr = h.R + pad;
                Vector3 c = h.Pivot - p; c.y = 0f;
                float cd = c.magnitude;
                if (cd - rr > look) continue;
                if (HorizDist(goal, h.Pivot) < rr) continue;                       // what we're after is IN there: nothing to go round
                float t;
                if (cd < rr) t = 0f;                                                 // already in it
                else
                {
                    float tca = Vector3.Dot(c, dir);
                    if (tca < 0f) continue;                                          // behind us
                    float d2 = cd * cd - tca * tca;
                    if (d2 > rr * rr) continue;                                      // the way misses it
                    t = tca - Mathf.Sqrt(rr * rr - d2);
                    if (t > look) continue;
                }
                if (t < bestT) { bestT = t; bestI = i; }
            }
            if (bestI < 0) { s.HazardSeen = -1; return false; }
            // a small chance of not paying attention, decided once each time we come up to one
            if (s.HazardSeen != bestI)
            {
                s.HazardSeen = bestI;
                s.HazardSide = 0f;
                if (_rng.NextDouble() < Tune("-fges_hammer_oops", 0.04f))
                {
                    s.HazardIgnore = bestI; s.HazardIgnoreUntil = now + 4f;
                    if (_hazardOops++ < 10) MelonLogger.Msg($"[hazard] bot {b.NetId} isn't watching the hammer '{_hazards[bestI].Name}' this time");
                    return false;
                }
            }
            var hz = _hazards[bestI];
            float r = hz.R + pad;
            Vector3 cv = hz.Pivot - p; cv.y = 0f;
            float cdist = cv.magnitude;
            if (cdist < r)
            {
                // inside its sweep: out the nearest way (toward where we're going if that's about as near)
                Vector3 outDir = cdist > 0.01f ? -cv / cdist : -dir;
                if (Vector3.Dot(outDir, dir) < -0.2f) outDir = (outDir + dir * 0.6f).normalized;
                goal = hz.Pivot + outDir * (r + 0.6f); goal.y = p.y;
                return true;
            }
            // go round: head along the tangent on the side that's closer to where we're going (and stick to that side)
            Vector3 cdirN = cv / cdist;
            float ang = Mathf.Asin(Mathf.Clamp01(r / cdist)) + 0.08f;
            Vector3 left = Quaternion.AngleAxis(-ang * Mathf.Rad2Deg, Vector3.up) * cdirN, right = Quaternion.AngleAxis(ang * Mathf.Rad2Deg, Vector3.up) * cdirN;
            if (s.HazardSide == 0f) s.HazardSide = Vector3.Dot(left, dir) >= Vector3.Dot(right, dir) ? -1f : 1f;
            Vector3 way = s.HazardSide < 0f ? left : right;
            goal = p + way * Math.Max(2f, Math.Min(cdist, 4f)); goal.y = p.y;
            return true;
        }
        private static int _hazardOops;
    }
}
