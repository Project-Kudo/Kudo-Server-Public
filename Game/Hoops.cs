// Hoopsie Daisy. HoopsManager in this build is data only: the hoop logic was server-only code, stripped from the
// client. What the level gives us: the hoop prefab, the HoopSlots (possible positions, normal/gold/any), scores and
// timings. The hoop itself (COMMON_Hoop) still has its server half: PlayEnter / PlayExit move it (its transform is
// streamed) and play the client effects over RPC, and its trigger reports players going through via Setup().
//
// Here: spawn the active share of hoops when the level is prepared, score a team when one of its players goes
// through, retire that hoop and bring it back in another free slot (sometimes gold) after the level's delays.
using System;
using System.Collections;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;

namespace KudoServer
{
    public static class Hoops
    {
        private class Slot { public HoopSlot S; public COMMON_Hoop Hoop; }

        private static HoopsManager _mgr;
        private static readonly List<Slot> _slots = new List<Slot>();
        private static readonly Dictionary<IntPtr, Slot> _slotOfHoop = new Dictionary<IntPtr, Slot>();
        private static readonly System.Random _rng = new System.Random();
        private static string _preparedScene;

        /// <summary>Once per level load, before the first player spawn: put the hoops in so they go out with the world.</summary>
        public static void Prepare()
        {
            if (!ServerMode.Active) return;
            string scene = StartPositions.CurrentScene;
            if (scene == null || scene == _preparedScene) return;
            _preparedScene = scene;
            _mgr = null; _slots.Clear(); _slotOfHoop.Clear(); _roots.Clear();
            try
            {
                foreach (var m in UnityEngine.Object.FindObjectsOfType<HoopsManager>())
                    if (StartPositions.InLevel(m)) { _mgr = m; break; }
                if (_mgr == null) return;

                foreach (var s in UnityEngine.Object.FindObjectsOfType<HoopSlot>())
                    if (StartPositions.InLevel(s)) _slots.Add(new Slot { S = s });
                int active = Math.Max(1, (int)Math.Round(_slots.Count * _mgr._percentageHoopsActive / 100.0));
                var boot = _mgr._hoopPrefab == null ? null : _mgr._hoopPrefab.GetComponent<MPGNetObjectBootstrapper>();
                MelonLogger.Msg($"[hoops] {_slots.Count} slot(s), {active} active, score {_mgr._hoopScore}/{_mgr._goldHoopScore} (gold), " +
                                $"gold {_mgr._percentageGoldHoopChance}% after {_mgr._goldHoopSpawnDelay} s, respawn {_mgr._hoopRespawnDelay} s, " +
                                $"flying in {_mgr._hoopEnterTime} s, out {_mgr._hoopExitTime} s, colour change {_mgr._hoopColourChangeDelay} s, " +
                                $"prefab '{(_mgr._hoopPrefab == null ? "none" : _mgr._hoopPrefab.name)}' bootstrapper={(boot == null ? "MISSING" : boot.GetIl2CppType().Name)}");
                if (boot == null) return;

                var enter = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<COMMON_Hoop, GameObject, int>>(
                    new Action<COMMON_Hoop, GameObject, int>(OnThrough));
                var exit = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<COMMON_Hoop, GameObject, int>>(
                    new Action<COMMON_Hoop, GameObject, int>((h, g, d) => { }));

                for (int i = 0; i < active; i++)
                {
                    var slot = PickSlot(false, null);
                    if (slot == null) break;
                    var t = slot.S.transform;
                    GameObject go = ServerMode.Bootstrap(boot, true, t.position, t.rotation, _mgr._hoopPrefab.transform.localScale, null);
                    var hoop = go == null ? null : go.GetComponentInChildren<COMMON_Hoop>(true);
                    if (hoop == null) { MelonLogger.Warning("[hoops] spawned hoop has no COMMON_Hoop"); continue; }
                    _roots.Add(go);
                    try { hoop.SetupForRPC(); } catch (Exception e) { MelonLogger.Warning("[hoops] SetupForRPC: " + e.Message); }
                    hoop.Setup(enter, exit);
                    Place(slot, hoop, false, true);
                    if (i == 0) Dump(hoop);
                }
            }
            catch (Exception e) { MelonLogger.Warning("[hoops] prepare failed: " + e); }
        }

        private static Slot PickSlot(bool gold, Slot not)
        {
            var free = new List<Slot>();
            foreach (var s in _slots)
            {
                if (s.Hoop != null || s == not) continue;
                var type = s.S.PossibleHoopType;
                bool ok = type == HoopSlot.HoopType.Any || (gold ? type == HoopSlot.HoopType.Gold : type == HoopSlot.HoopType.Normal);
                if (ok) free.Add(s);
            }
            if (free.Count == 0 && gold) return PickSlot(false, not);
            return free.Count == 0 ? null : free[_rng.Next(free.Count)];
        }

        private static void Place(Slot slot, COMMON_Hoop hoop, bool gold, bool firstRun)
        {
            slot.Hoop = hoop;
            slot.S.Hoop = hoop;
            _slotOfHoop[hoop.Pointer] = slot;
            var t = slot.S.transform;
            hoop.PlayEnter(gold, _mgr._hoopEnterTime, t.position, t.rotation, firstRun);
        }

        // COMMON_Hoop's trigger: a player touched it (dir: which side they came from).
        // (16 Nov: jumping beside a hoop, not through it, scored. The hoop reports a whole player (their
        // net object), not which of their colliders touched it, and a bean has more colliders than its body.
        // 2nd try, same evening: checking that the body was in the trigger box wasn't enough. Running past
        // hoop 52 side-on, 1.2 m in front of the ring, scored again: the box is 2 m thick, so it reaches
        // 1 m out of the ring on both sides,
        // and the body clipped that front part from the side ("body 0.20 m into its trigger") without ever going through.
        // Now a point needs the body's middle to cross the hoop's own plane while the body is in its opening.
        // Touching the trigger only starts the watch.)
        private static void OnThrough(COMMON_Hoop hoop, GameObject who, int dir)
        {
            try
            {
                if (_mgr == null || hoop == null || who == null) return;
                if (!(Round.Running && Time.realtimeSinceStartup >= Round.GoTime)) return;
                if (hoop.CurrentState != COMMON_Hoop.State.Active) return;
                var net = who.GetComponentInParent<MPGNetObject>();
                if (net == null) return;
                uint id = net.netID_.m_NetworkID;
                int team = Round.TeamOfPlaying(id);
                if (team < 0) return;

                BoxCollider box = null;
                try { var cv = hoop.CollisionVolume; box = cv == null ? null : cv.TryCast<BoxCollider>(); } catch { }
                Collider body = BodyOf(who);
                DumpBean(hoop, who, body);
                if (box == null || !Capsule(body, out Vector3 a, out Vector3 b, out float rad))
                {
                    Score(hoop, id, team, dir, "(not checked: no body or no box)");
                    return;
                }
                var key = (hoop.Pointer, id);
                if (!_watching.Add(key)) return;
                var st = new WatchState { Scene = _preparedScene, Since = Time.realtimeSinceStartup, MinAbsT = float.MaxValue, CrossOut = float.NaN };
                Local(box, a, b, st);
                st.MinAbsT = Math.Abs(st.T);
                MelonCoroutines.Start(Watch(hoop, box, body, id, team, dir, key, st));
            }
            catch (Exception e) { MelonLogger.Warning("[hoops] scoring failed: " + e.Message); }
        }

        private static void Score(COMMON_Hoop hoop, uint id, int team, int dir, string how)
        {
            bool gold = hoop.IsGold;
            int points = gold ? _mgr._goldHoopScore : _mgr._hoopScore;
            ServerMode.SetTeamScore(team, ServerMode.TeamScore(team) + points);
            ThroughAt[id] = Time.realtimeSinceStartup;
            MelonLogger.Msg($"[hoops] netId {id} (team {team}) through a {(gold ? "GOLD " : "")}hoop: +{points} -> {ServerMode.TeamScore(team)} {how}");

            hoop.PlayExit(team, _mgr._hoopColourChangeDelay, _mgr._hoopExitTime, _mgr._hoopRespawnDelay, dir > 0);
            if (_slotOfHoop.TryGetValue(hoop.Pointer, out var slot)) { slot.Hoop = null; slot.S.Hoop = null; }
            MelonCoroutines.Start(Respawn(hoop, slot));
        }

        // ---- through it, or only near it ----
        private const float ThroughSlack = 0.1f, WatchMax = 15f;
        private static readonly HashSet<(IntPtr, uint)> _watching = new HashSet<(IntPtr, uint)>();
        private static int _nearLogs;
        private sealed class WatchState
        {
            public Vector3 LA, LB;            // the body's middle line, in the box's own frame (metres along its axes, from its middle)
            public float T;                   // how far the body's middle is in front of (+) or behind (-) the hoop's plane
            public float MinAbsT, CrossOut;   // closest it got to the plane; how far outside the opening it crossed it (NaN: never)
            public float Since, AwaySince = -1f; public string Scene;
        }

        private static IEnumerator Watch(COMMON_Hoop hoop, BoxCollider box, Collider body, uint id, int team, int dir, (IntPtr, uint) key, WatchState st)
        {
            int state = 0;                       // 0 still watching, 1 went through (scored), 2 hoop gone / taken / bean gone, 3 left it
            while (state == 0 && Time.realtimeSinceStartup - st.Since < WatchMax)
            {
                yield return null;
                state = WatchStep(hoop, box, body, id, team, dir, st);
            }
            _watching.Remove(key);
            if (state == 3 && _nearLogs++ < 80)
                MelonLogger.Msg($"[hoops] netId {id} came into a hoop's trigger and left without going through it: " +
                                (float.IsNaN(st.CrossOut) ? $"its middle stayed {st.MinAbsT:0.00} m off the hoop's plane" : $"it crossed the hoop's plane {st.CrossOut:0.00} m outside the opening") +
                                ": no point");
        }

        // the thin axis of the box is the way through the hoop
        private static int ThinAxis(BoxCollider box, out Vector3 half)
        {
            Vector3 ls = box.transform.lossyScale, sz = box.size;
            half = new Vector3(Math.Abs(sz.x * ls.x), Math.Abs(sz.y * ls.y), Math.Abs(sz.z * ls.z)) * 0.5f;
            return half.x <= half.y && half.x <= half.z ? 0 : half.y <= half.z ? 1 : 2;
        }
        private static Vector3 ToBox(BoxCollider box, Vector3 p)
        {
            var t = box.transform;
            Vector3 ls = t.lossyScale;
            Vector3 q = t.InverseTransformPoint(p) - box.center;
            return new Vector3(q.x * Math.Abs(ls.x), q.y * Math.Abs(ls.y), q.z * Math.Abs(ls.z));
        }
        private static void Local(BoxCollider box, Vector3 a, Vector3 b, WatchState st)
        {
            int k = ThinAxis(box, out _);
            st.LA = ToBox(box, a); st.LB = ToBox(box, b);
            st.T = (Ax(st.LA, k) + Ax(st.LB, k)) * 0.5f;
        }
        private static float Ax(Vector3 v, int i) => i == 0 ? v.x : i == 1 ? v.y : v.z;
        // how far a line (in the box's frame) is from the box's opening: across it only, ignoring the way through
        private static float OffOpening(Vector3 la, Vector3 lb, int k, Vector3 half)
        {
            float best = float.MaxValue;
            for (int i = 0; i <= 8 && best > 0f; i++)
            {
                Vector3 q = Vector3.Lerp(la, lb, i / 8f);
                float d2 = 0f;
                for (int ax = 0; ax < 3; ax++)
                {
                    if (ax == k) continue;
                    float e = Math.Max(0f, Math.Abs(Ax(q, ax)) - Ax(half, ax));
                    d2 += e * e;
                }
                best = Math.Min(best, MathF.Sqrt(d2));
            }
            return best;
        }

        private static int WatchStep(COMMON_Hoop hoop, BoxCollider box, Collider body, uint id, int team, int dir, WatchState st)
        {
            try
            {
                if (st.Scene != _preparedScene || _mgr == null || hoop == null || box == null || body == null) return 2;
                if (hoop.CurrentState != COMMON_Hoop.State.Active) return 2;
                if (!Capsule(body, out Vector3 a, out Vector3 b, out float rad)) return 2;
                Vector3 pa = st.LA, pb = st.LB; float pt = st.T;
                Local(box, a, b, st);
                st.MinAbsT = Math.Min(st.MinAbsT, Math.Abs(st.T));
                // its middle went from one side of the plane to the other (or onto it) since last frame: where it crossed
                if ((pt > 0f && st.T <= 0f) || (pt < 0f && st.T >= 0f))
                {
                    int k = ThinAxis(box, out Vector3 half);
                    float f = Math.Abs(pt - st.T) < 1e-5f ? 1f : pt / (pt - st.T);
                    float off = OffOpening(Vector3.Lerp(pa, st.LA, f), Vector3.Lerp(pb, st.LB, f), k, half) - rad;
                    if (off <= ThroughSlack)
                    {
                        Score(hoop, id, team, dir, $"(went through its plane {Math.Max(0f, -off):0.00} m inside the opening's edge)");
                        return 1;
                    }
                    st.CrossOut = float.IsNaN(st.CrossOut) ? off : Math.Min(st.CrossOut, off);
                }
                // gone: the body more than a metre clear of the whole box for half a second
                float away = SegBox(box, a, b) - rad;
                if (away > 1f) { if (st.AwaySince < 0f) st.AwaySince = Time.realtimeSinceStartup; else if (Time.realtimeSinceStartup - st.AwaySince > 0.5f) return 3; }
                else st.AwaySince = -1f;
                return 0;
            }
            catch { return 2; }
        }

        // the bean's own body: the character controller's main collider
        private static Collider BodyOf(GameObject who)
        {
            FallGuysCharacterController fg = null;
            try { fg = who.GetComponentInChildren<FallGuysCharacterController>(); } catch { }
            if (fg == null) try { fg = who.GetComponentInParent<FallGuysCharacterController>(); } catch { }
            if (fg == null) return null;
            try { return fg.Collider; } catch { return null; }
        }

        // a collider as a capsule: the two ends of its middle line, and its radius (anything but a capsule: its bounds, upright)
        private static bool Capsule(Collider body, out Vector3 a, out Vector3 b, out float rad)
        {
            a = b = Vector3.zero; rad = 0f;
            if (body == null) return false;
            CapsuleCollider cap = null;
            try { cap = body.TryCast<CapsuleCollider>(); } catch { }
            var t = body.transform;
            if (cap != null)
            {
                Vector3 ls = t.lossyScale; ls = new Vector3(Math.Abs(ls.x), Math.Abs(ls.y), Math.Abs(ls.z));
                int d = cap.direction;
                Vector3 axL = d == 0 ? Vector3.right : d == 2 ? Vector3.forward : Vector3.up;
                float axS = d == 0 ? ls.x : d == 2 ? ls.z : ls.y;
                float crossS = d == 0 ? Math.Max(ls.y, ls.z) : d == 2 ? Math.Max(ls.x, ls.y) : Math.Max(ls.x, ls.z);
                rad = cap.radius * crossS;
                float half = Math.Max(0f, cap.height * axS * 0.5f - rad);
                Vector3 c = t.TransformPoint(cap.center), ax = t.TransformDirection(axL).normalized;
                a = c - ax * half; b = c + ax * half;
                return true;
            }
            Bounds bb = body.bounds;
            rad = Math.Min(bb.extents.x, bb.extents.z);
            float h2 = Math.Max(0f, bb.extents.y - rad);
            a = bb.center - Vector3.up * h2; b = bb.center + Vector3.up * h2;
            return true;
        }

        // how far a point is from a box collider (0 inside), in metres
        private static float BoxDist(BoxCollider box, Vector3 p)
        {
            var t = box.transform;
            Vector3 ls = t.lossyScale; ls = new Vector3(Math.Abs(ls.x), Math.Abs(ls.y), Math.Abs(ls.z));
            Vector3 q = t.InverseTransformPoint(p) - box.center;
            q = new Vector3(q.x * ls.x, q.y * ls.y, q.z * ls.z);
            Vector3 sz = box.size;
            float ex = Math.Max(0f, Math.Abs(q.x) - Math.Abs(sz.x * ls.x) * 0.5f);
            float ey = Math.Max(0f, Math.Abs(q.y) - Math.Abs(sz.y * ls.y) * 0.5f);
            float ez = Math.Max(0f, Math.Abs(q.z) - Math.Abs(sz.z * ls.z) * 0.5f);
            return MathF.Sqrt(ex * ex + ey * ey + ez * ez);
        }
        // ... and a line from a to b (the middle line of a capsule)
        private static float SegBox(BoxCollider box, Vector3 a, Vector3 b)
        {
            float best = float.MaxValue;
            for (int i = 0; i <= 8 && best > 0f; i++) best = Math.Min(best, BoxDist(box, Vector3.Lerp(a, b, i / 8f)));
            return best;
        }

        // once a level: what a player is made of (which of its colliders can set a hoop off), for the logs
        private static bool _beanDumped;
        private static void DumpBean(COMMON_Hoop hoop, GameObject who, Collider body)
        {
            if (_beanDumped) return;
            _beanDumped = true;
            try
            {
                Vector3 o = who.transform.position;
                int mask = 0; try { mask = hoop.detectedLayerMask.value; } catch { }
                var sb = new System.Text.StringBuilder($"[hoops] a hoop picks up layers 0x{mask:X}; a player's colliders (body '{(body == null ? "none" : body.name)}'): ");
                foreach (var c in who.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null) continue;
                    Bounds b = c.bounds; Vector3 off = b.center - o;
                    sb.Append($"'{c.name}' {c.GetIl2CppType().Name} {(c.isTrigger ? "trigger" : "solid")} layer {c.gameObject.layer}{((mask >> c.gameObject.layer & 1) != 0 ? " (picked up)" : "")} " +
                              $"{(c.enabled ? "" : "(off) ")}size ({b.size.x:0.00}, {b.size.y:0.00}, {b.size.z:0.00}) at ({off.x:+0.00;-0.00}, {off.y:+0.00;-0.00}, {off.z:+0.00;-0.00}); ");
                }
                if (Capsule(body, out var a, out var bb, out float rad))
                    sb.Append($"body as a capsule: radius {rad:0.00}, from {(a - o).y:+0.00;-0.00} to {(bb - o).y:+0.00;-0.00} m up");
                MelonLogger.Msg(sb.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[hoops] bean dump: " + e.Message); }
        }

        private static IEnumerator Respawn(COMMON_Hoop hoop, Slot was)
        {
            string scene = _preparedScene;
            // (16 Nov: tried bringing hoops back 7.5 s after the score instead of 11 s. Wrong: the hoop's own leaving sequence
            // (PlayExit gets the respawn delay too) runs the full colour change + fly off + 7.5 s, and a hoop sent back in before
            // that's over came back as a dud: there, solid, but its trigger never Active again, so nobody scored on it and the
            // bots (who only go for Active hoops) left it alone. Back to waiting for the whole sequence.)
            float wait = _mgr._hoopColourChangeDelay + _mgr._hoopExitTime + _mgr._hoopRespawnDelay + 0.1f;
            float until = Time.realtimeSinceStartup + wait;
            while (Time.realtimeSinceStartup < until) yield return null;
            if (scene != _preparedScene || hoop == null || !Round.Running) yield break;
            bool gold = Time.realtimeSinceStartup - Round.GoTime >= _mgr._goldHoopSpawnDelay &&
                        _rng.Next(100) < _mgr._percentageGoldHoopChance;
            var slot = PickSlot(gold, was) ?? was;
            if (slot == null) yield break;
            try { Place(slot, hoop, gold, false); } catch (Exception e) { MelonLogger.Warning("[hoops] respawn failed: " + e.Message); }
            // and check it really came back to life
            float check = Time.realtimeSinceStartup + _mgr._hoopEnterTime + 1.5f;
            while (Time.realtimeSinceStartup < check) yield return null;
            try
            {
                if (hoop != null && slot.Hoop == hoop && hoop.CurrentState != COMMON_Hoop.State.Active)
                    MelonLogger.Warning($"[hoops] a hoop sent back in is still {hoop.CurrentState} {_mgr._hoopEnterTime + 1.5f:0.0} s later (slot at {slot.S.transform.position})");
            }
            catch { }
        }

        public static void OnLevelChanged() { _preparedScene = null; _mgr = null; _slots.Clear(); _slotOfHoop.Clear(); _roots.Clear(); ThroughAt.Clear(); _dumped = false; _beanDumped = false; _watching.Clear(); _nearLogs = 0; }
        // every hoop we put out, whole (the COMMON_Hoop is on its trigger, a child: the ring itself, 'PB_Hoop_Master', is above it)
        private static readonly List<GameObject> _roots = new List<GameObject>();

        // ---- for the bots (Bots/HoopsBot.cs) ----
        public struct Info
        {
            public IntPtr Ptr; public int Slot; public bool Gold, Active;
            public Vector3 C, N;          // the middle of the hoop's trigger, and which way you go through it (flat, unit)
            public float R, W;            // its half-height and half-width (across, in its plane)
            public int Points;
            public Transform Tr;          // what turns (gold hoops spin)
            public Vector3 CNow;          // where its trigger is right now (a new hoop flies in from high up: C is where it's going)
            public bool Arrived;          // in its slot (only then can anyone go through it)
        }
        /// <summary>When each player last went through a hoop and scored (Time.realtimeSinceStartup).</summary>
        public static readonly Dictionary<uint, float> ThroughAt = new Dictionary<uint, float>();
        /// <summary>The ring's inside radius, from its middle to the rim (measured on the first hoop; the trigger is smaller).</summary>
        public static float InnerR = 2.6f;
        public static bool InnerMeasured;
        public static bool Ready => _mgr != null && _slots.Count > 0;
        public static float RespawnDelay => _mgr == null ? 0f : _mgr._hoopColourChangeDelay + _mgr._hoopExitTime + _mgr._hoopRespawnDelay;

        /// <summary>Every hoop out on the level just now, with where its trigger is and which way it faces.</summary>
        public static void Snapshot(List<Info> into)
        {
            into.Clear();
            if (_mgr == null) return;
            for (int i = 0; i < _slots.Count; i++)
            {
                var h = _slots[i].Hoop;
                if (h == null) continue;
                try
                {
                    var info = new Info { Ptr = h.Pointer, Slot = i, Gold = h.IsGold, Active = h.CurrentState == COMMON_Hoop.State.Active,
                                          Points = h.IsGold ? _mgr._goldHoopScore : _mgr._hoopScore };
                    Geometry(h, ref info);
                    // (16 Nov: a hoop that comes back flies in from ~100 m up, and the bots worked out the way in to it from up
                    // there: "out of reach" for good, so most of the level was written off. Where it's going is its slot.)
                    Vector3 target = _slots[i].S.transform.position;
                    info.CNow = info.C; info.Arrived = (info.C - target).sqrMagnitude < 0.6f * 0.6f; info.C = target;
                    into.Add(info);
                }
                catch { }
            }
        }

        // The trigger's middle, its flat facing (the thinnest way through it) and its size. A box: its own axes. Anything
        // else: its bounds, facing the hoop's own forward.
        private static void Geometry(COMMON_Hoop h, ref Info info)
        {
            Collider cv = null;
            try { cv = h.CollisionVolume; } catch { }
            if (cv == null) { info.C = h.transform.position; info.N = Flat(h.transform.forward); info.R = 1.5f; info.W = 1.5f; info.Tr = h.transform; return; }
            var tr = cv.transform; info.Tr = tr;
            var box = cv.TryCast<BoxCollider>();
            if (box != null)
            {
                Vector3 ls = tr.lossyScale;
                Vector3 sz = new Vector3(Math.Abs(box.size.x * ls.x), Math.Abs(box.size.y * ls.y), Math.Abs(box.size.z * ls.z));
                info.C = tr.TransformPoint(box.center);
                Vector3[] ax = { tr.right, tr.up, tr.forward };
                float[] len = { sz.x, sz.y, sz.z };
                // the way through: the thinnest axis that's about flat
                int thin = -1; float tl = float.MaxValue;
                for (int k = 0; k < 3; k++) if (Math.Abs(ax[k].y) < 0.6f && len[k] < tl) { tl = len[k]; thin = k; }
                if (thin < 0) thin = 2;
                info.N = Flat(ax[thin]);
                // half-height: along whichever axis is most upright; half-width: the other one
                int upA = -1; float best = -1f;
                for (int k = 0; k < 3; k++) if (k != thin && Math.Abs(ax[k].y) > best) { best = Math.Abs(ax[k].y); upA = k; }
                int sideA = 3 - thin - upA;
                info.R = len[upA] * 0.5f; info.W = len[sideA] * 0.5f;
                return;
            }
            Bounds b = cv.bounds;
            info.C = b.center; info.N = Flat(h.transform.forward);
            info.R = b.extents.y;
            Vector3 side = Vector3.Cross(Vector3.up, info.N);
            info.W = Math.Abs(side.x) * b.extents.x + Math.Abs(side.z) * b.extents.z;
        }
        private static Vector3 Flat(Vector3 v) { v.y = 0f; return v.sqrMagnitude > 1e-4f ? v.normalized : Vector3.forward; }

        /// <summary>The solid parts of every hoop (frames, bumpers): left out of the bots' map of the level, which is
        /// drawn while the hoops are already out and they move about afterwards.</summary>
        public static void SolidColliders(List<Collider> into)
        {
            into.Clear();
            // (16 Nov: from the COMMON_Hoop down found nothing: it sits on the trigger, under the ring. The rings stayed on the
            // map, the spots under them had "no room".)
            foreach (var go in _roots)
            {
                if (go == null) continue;
                try { foreach (var c in go.GetComponentsInChildren<Collider>(true)) if (c != null && !c.isTrigger && c.enabled) into.Add(c); } catch { }
            }
        }

        /// <summary>Where the hoop slots are (the map has to reach them).</summary>
        public static bool SlotBounds(out Vector3 mn, out Vector3 mx)
        {
            mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); mx = -mn;
            foreach (var sl in _slots) { try { var q = sl.S.transform.position; mn = Vector3.Min(mn, q); mx = Vector3.Max(mx, q); } catch { } }
            return _slots.Count > 0;
        }

        // once: what a hoop is made of, so the bots' idea of it can be checked against the real thing
        private static bool _dumped;
        private static void Dump(COMMON_Hoop h)
        {
            if (_dumped || h == null) return;
            _dumped = true;
            try
            {
                var sb = new System.Text.StringBuilder($"[hoops] a hoop is: root '{h.name}' at {h.transform.position} rot {h.transform.eulerAngles} scale {h.transform.lossyScale}; ");
                Collider cv = null; try { cv = h.CollisionVolume; } catch { }
                sb.Append($"trigger '{(cv == null ? "none" : cv.name)}' {(cv == null ? "" : cv.GetIl2CppType().Name)}; ");
                foreach (var c in h.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null) continue;
                    Bounds b = c.bounds;
                    sb.Append($"'{c.name}' {c.GetIl2CppType().Name} {(c.isTrigger ? "trigger" : "solid")} layer {c.gameObject.layer} {(c.enabled ? "" : "(off) ")}" +
                              $"bounds ({b.min.x:0.0}, {b.min.y:0.0}, {b.min.z:0.0})..({b.max.x:0.0}, {b.max.y:0.0}, {b.max.z:0.0}); ");
                }
                try { var r = h._rotator; sb.Append($"rotator {(r == null ? "none" : r.name)}, gold spin {h._rotateSpeedIfGold}; "); } catch { }
                var info = new Info(); Geometry(h, ref info);
                sb.Append($"read as: middle {info.C}, facing {info.N}, half-height {info.R:0.00}, half-width {info.W:0.00}; ");
                // the ring's inside: rays out from the middle, against the ring alone, down / up / to each side
                try
                {
                    var root = _roots.Count > 0 ? _roots[_roots.Count - 1] : null;
                    float down = -1f, upR = -1f, sideR = -1f;
                    Vector3 side = Vector3.Cross(Vector3.up, info.N);
                    if (root != null)
                        foreach (var c in root.GetComponentsInChildren<Collider>(true))
                        {
                            if (c == null || c.isTrigger) continue;
                            if (c.Raycast(new Ray(info.C, Vector3.down), out RaycastHit h1, 6f)) down = down < 0f ? h1.distance : Math.Min(down, h1.distance);
                            if (c.Raycast(new Ray(info.C, Vector3.up), out RaycastHit h2, 6f)) upR = upR < 0f ? h2.distance : Math.Min(upR, h2.distance);
                            if (c.Raycast(new Ray(info.C, side), out RaycastHit h3, 6f)) sideR = sideR < 0f ? h3.distance : Math.Min(sideR, h3.distance);
                        }
                    sb.Append($"ring inside: {down:0.00} down, {upR:0.00} up, {sideR:0.00} to the side");
                    float m = float.MaxValue;
                    foreach (float v in new[] { down, upR, sideR }) if (v > 0.5f) m = Math.Min(m, v);
                    if (m < 10f) { InnerR = m; InnerMeasured = true; }
                }
                catch (Exception e) { sb.Append("ring inside: " + e.Message); }
                MelonLogger.Msg(sb.ToString());
                var all = new System.Text.StringBuilder($"[hoops] slots ({_slots.Count}):");
                foreach (var sl in _slots)
                {
                    var t = sl.S.transform;
                    all.Append($" ({t.position.x:0.0}, {t.position.y:0.0}, {t.position.z:0.0}) yaw {t.eulerAngles.y:0} {sl.S.PossibleHoopType};");
                }
                MelonLogger.Msg(all.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[hoops] dump: " + e.Message); }
        }
    }
}
