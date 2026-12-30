// Wall Guys: dragging the movable boxes.
//
// The July 2020 build has the whole level: FallGuy_WallGuys (level14) with 4 WallGuysSegmentGenerator, which run on the
// server only (on a client they destroy themselves) and drop random Prefab_WallGuys_Moveable_Box_1..5_Networked into
// rows: loose rigidbodies of 175 / 250 / 375 / 450 / 500 kg with a NetworkAwareGeneric, so they come out through our
// Bootstrap like eggs or fruit, server-owned and streamed to everyone.
//
// The real server ran your full character, and grabbing a box made GrabController.CreateJoint put a SpringJoint between
// your body and the box: maxDistance = armLength, minDistance = minimumArmLength, spring = armSpringValue, damper =
// armSpringDamper, and the box's angular drag set to objectAngularDragWhenGrabbed while held. On top of that,
// MotorFunctionGrabStateGrab.ApplyAdditionalForce pushed the box along your stick every physics step:
// stick x box mass x (objectGrabAdditionalForceScale + objectGrabAdditionalPushForceScale x clamp01(dot(facing, stick))),
// at your hands (IDA, 25 Nov). Our server copy of you isn't a full character, so the same joint goes on a kinematic
// "hands" body that follows where your game says you are, and the same force is added here, with the game's own numbers
// read off the character data.
//
// Your game only sends which object you grabbed (GrabTarget.Serialize writes just the JointTargetDescription: net id +
// type), not where, so the grab point is the spot on the box closest to your hands.
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;

namespace KudoServer
{
    public static partial class Players
    {
        private class BoxHold
        {
            public uint Player, Box;
            public Rigidbody Rb;
            public GameObject Hands; public Rigidbody HandsRb; public SpringJoint Joint;
            public Vector3 HandLocal;          // the hands in the player's facing frame
            public Vector3 Start; public float Since, FarSince = -1f, NextLog;
            public string Name;
            public bool Slack;                 // mantling: no spring, no assist
        }
        private static readonly Dictionary<uint, BoxHold> _boxHolds = new Dictionary<uint, BoxHold>();        // by player net id
        private static readonly Dictionary<IntPtr, (int holders, float drag)> _boxDrag = new Dictionary<IntPtr, (int, float)>();
        private struct GrabTune { public float Arm, MinArm, Spring, Damper, AngDrag, Pull, Push; }
        private static GrabTune? _grabTune;
        private static int _boxLogs;

        /// <summary>Wall Guys' movable boxes (the server's spawned copies are "(Clone)"s of the registered prefab)</summary>
        internal static bool IsDraggableBox(GameObject go) =>
            go != null && go.name.StartsWith("Prefab_WallGuys_Moveable", StringComparison.OrdinalIgnoreCase);

        private static GrabTune TuneFor(Proxy p)
        {
            if (_grabTune.HasValue) return _grabTune.Value;
            // fallbacks only if the data can't be read (logged)
            var t = new GrabTune { Arm = 1f, MinArm = 0f, Spring = 1000f, Damper = 50f, AngDrag = 5f, Pull = 1f, Push = 1f };
            try
            {
                var d = p.Go?.GetComponent<FallGuysCharacterController>()?._data;
                if (d != null)
                {
                    t = new GrabTune
                    {
                        Arm = d.armLength, MinArm = d.minimumArmLength, Spring = d.armSpringValue, Damper = d.armSpringDamper,
                        AngDrag = d.objectAngularDragWhenGrabbed, Pull = d.objectGrabAdditionalForceScale, Push = d.objectGrabAdditionalPushForceScale,
                    };
                    MelonLogger.Msg($"[wallguys] the game's object grab: arm {t.Arm} (min {t.MinArm}), spring {t.Spring}, damper {t.Damper}, " +
                                    $"angular drag while held {t.AngDrag}, pull assist x{t.Pull} (+x{t.Push} pushing forward)");
                }
                else MelonLogger.Warning("[wallguys] no character data on the server copy: object grab with fallback numbers");
            }
            catch (Exception e) { MelonLogger.Warning("[wallguys] character data unreadable, fallback grab numbers: " + e.Message); }
            _grabTune = t;
            return t;
        }

        private static Quaternion Facing(Quaternion rot) => Quaternion.Euler(0f, rot.eulerAngles.y, 0f);

        /// <summary>where the copy's hands are relative to it (its GrabController's hand mid point), in its facing frame</summary>
        private static Vector3 HandOffset(Proxy p)
        {
            var off = new Vector3(0f, 0.95f, 0.5f);
            try
            {
                var gc = p.Go?.GetComponent<GrabController>();
                if (gc != null)
                {
                    var tr = p.Go.transform;
                    Vector3 l = Quaternion.Inverse(Facing(tr.rotation)) * (gc.GetHandMidPointWorld() - tr.position);
                    if (l.y > 0.2f && l.y < 1.8f && l.magnitude < 1.6f) off = l;
                }
            }
            catch { }
            return off;
        }

        private static void StartBoxHold(Proxy p, MPGNetObject target, uint boxId)
        {
            Rigidbody rb = null;
            try { rb = target.GetComponent<Rigidbody>() ?? target.GetComponentInChildren<Rigidbody>(); } catch { }
            string name = target.gameObject.name.Replace("(Clone)", "").Replace("Prefab_WallGuys_Moveable_", "");
            if (rb == null) { MelonLogger.Warning($"[wallguys] netId {p.NetId} grabbed {name} ({boxId}), which has no rigidbody on the server"); return; }
            if (rb.isKinematic) { MelonLogger.Warning($"[wallguys] netId {p.NetId} grabbed {name} ({boxId}), kinematic on the server: nothing to drag"); return; }
            var t = TuneFor(p);
            try
            {
                Vector3 local = HandOffset(p);
                Vector3 hands = p.Target + Facing(p.TargetRot) * local;
                Collider col = null;
                try { col = rb.GetComponentInChildren<Collider>(); } catch { }
                Vector3 grab = col != null ? col.ClosestPoint(hands) : rb.worldCenterOfMass;

                var go = new GameObject($"Hands [{p.NetId}]");
                go.transform.position = hands;
                var hrb = go.AddComponent<Rigidbody>();
                hrb.isKinematic = true; hrb.useGravity = false; hrb.interpolation = RigidbodyInterpolation.None;
                var j = go.AddComponent<SpringJoint>();
                j.autoConfigureConnectedAnchor = false;
                j.anchor = Vector3.zero;
                j.connectedBody = rb;
                j.connectedAnchor = rb.transform.InverseTransformPoint(grab);
                j.enableCollision = true;
                j.maxDistance = t.Arm; j.minDistance = t.MinArm; j.spring = t.Spring; j.damper = t.Damper;

                if (_boxDrag.TryGetValue(rb.Pointer, out var bd)) _boxDrag[rb.Pointer] = (bd.holders + 1, bd.drag);
                else { _boxDrag[rb.Pointer] = (1, rb.angularDrag); rb.angularDrag = t.AngDrag; }
                rb.WakeUp();

                _boxHolds[p.NetId] = new BoxHold
                {
                    Player = p.NetId, Box = boxId, Rb = rb, Hands = go, HandsRb = hrb, Joint = j, HandLocal = local,
                    Start = rb.position, Since = Time.realtimeSinceStartup, NextLog = Time.realtimeSinceStartup + 0.5f, Name = name,
                };
                MelonLogger.Msg($"[wallguys] netId {p.NetId} grabbed {name} ({boxId}, {rb.mass:0} kg), hands {Vector3.Distance(hands, grab):0.00} m from it: " +
                                $"dragging it server-side");
            }
            catch (Exception e) { MelonLogger.Warning($"[wallguys] netId {p.NetId} grab of {name} failed: {e.Message}"); }
        }

        private static void EndBoxHold(uint player, string why)
        {
            if (!_boxHolds.TryGetValue(player, out var h)) return;
            _boxHolds.Remove(player);
            float moved = 0f;
            try
            {
                if (h.Rb != null)
                {
                    moved = Vector3.Distance(h.Start, h.Rb.position);
                    var key = h.Rb.Pointer;
                    if (_boxDrag.TryGetValue(key, out var bd))
                    {
                        if (bd.holders <= 1) { _boxDrag.Remove(key); h.Rb.angularDrag = bd.drag; }
                        else _boxDrag[key] = (bd.holders - 1, bd.drag);
                    }
                }
            }
            catch { }
            try { if (h.Hands != null) UnityEngine.Object.Destroy(h.Hands); } catch { }
            MelonLogger.Msg($"[wallguys] netId {player} let go of {h.Name} ({why}) after {Time.realtimeSinceStartup - h.Since:0.0} s, moved it {moved:0.00} m");
        }

        private static void TickBoxHolds()
        {
            TickMantles();
            if (_boxHolds.Count == 0) return;
            List<(uint, string)> drop = null;
            foreach (var h in _boxHolds.Values)
            {
                if (!_proxies.TryGetValue(h.Player, out var p)) { (drop ??= new List<(uint, string)>()).Add((h.Player, "left")); continue; }
                if (h.Rb == null || h.HandsRb == null) { (drop ??= new List<(uint, string)>()).Add((h.Player, "box gone")); continue; }
                var t = TuneFor(p);
                Quaternion facing = Facing(p.TargetRot);
                Vector3 hands = p.Target + facing * h.HandLocal;
                h.HandsRb.MovePosition(hands);

                // mantling: the real game had no joint and no assist then (see mantling below)
                bool slack = IsMantling(h.Player);
                if (slack != h.Slack)
                {
                    h.Slack = slack;
                    h.Joint.spring = slack ? 0f : t.Spring; h.Joint.damper = slack ? 0f : t.Damper;
                }

                // MotorFunctionGrabStateGrab.ApplyAdditionalForce
                Vector3 stick = p.Desired;
                float k = 0f;
                if (!slack && stick.sqrMagnitude > 1e-4f)
                {
                    k = t.Pull + t.Push * Mathf.Clamp01(Vector3.Dot(facing * Vector3.forward, stick));
                    h.Rb.AddForceAtPosition(stick * h.Rb.mass * k, hands);
                }

                // your game lets go when its own grab breaks; if the release got lost and we drift apart, give up
                float gap = Vector3.Distance(hands, h.Rb.transform.TransformPoint(h.Joint.connectedAnchor));
                if (gap > t.Arm + 3f) { if (h.FarSince < 0f) h.FarSince = Time.time; else if (Time.time - h.FarSince > 1f) (drop ??= new List<(uint, string)>()).Add((h.Player, $"{gap:0.0} m apart")); }
                else h.FarSince = -1f;

                if (Time.realtimeSinceStartup >= h.NextLog && _boxLogs < 120)
                {
                    h.NextLog = Time.realtimeSinceStartup + 1f; _boxLogs++;
                    MelonLogger.Msg($"[wallguys] netId {h.Player} holding {h.Name}: box at {h.Rb.position} moving {h.Rb.velocity.magnitude:0.00} m/s, " +
                                    $"hands {gap:0.00} m from the grab point (arm {t.Arm}), stick {stick.magnitude:0.00} (assist x{k:0.00}), you at {p.ClientVel.magnitude:0.0} m/s" +
                                    (slack ? " [mantling: slack]" : ""));
                }
            }
            if (drop != null) foreach (var (id, why) in drop) EndBoxHold(id, why);
        }

        // ---- mantling (25 Nov: the box also moved in the direction you were climbing) ----
        // Hanging on a box's edge and climbing up comes through the same grab task, with the ledge in mantleGrabTarget (your
        // game's MotorFunctionMantle.CanHang puts it there, see Race.cs BotMantlePatch), and grabTarget naming the box as
        // well. So the server took every climb for a drag: in that test the pull assist pushed the box at x13 ("pushing
        // forward") while you stood still on its side, 1 -> 3.5 m/s in two seconds. The real game ran the mantle function
        // then, not the grab state, so the box got no joint and no assist. Here, while a player's grab task names a mantle
        // target: their box hold goes slack and gets no assist, and their pusher capsule stops touching that box (it
        // follows your position up the box's side and would shove it the way you climb). 0.4 s after the mantle target
        // goes away, all back to normal.
        private struct MantleOn { public uint Target; public float Until; public GameObject Box; }
        private static readonly Dictionary<uint, MantleOn> _mantles = new Dictionary<uint, MantleOn>();
        private static int _mantleLogs;

        /// <summary>the player's grab task names something to mantle (target: its net id, 0 for level geometry)</summary>
        internal static void OnMantleTask(uint netId, uint target)
        {
            if (!_proxies.TryGetValue(netId, out var p)) return;
            float until = Time.time + 0.4f;
            if (_mantles.TryGetValue(netId, out var m))
            {
                if (m.Target == target) { m.Until = until; _mantles[netId] = m; return; }
                EndMantle(netId, "climbing something else");
            }
            GameObject box = null;
            string what = "a ledge";
            if (target != 0)
            {
                try
                {
                    var obj = ServerMode.NetObjects?.pGetNetObject(new MPGNetID(target));
                    if (obj != null)
                    {
                        what = obj.gameObject.name.Replace("(Clone)", "").Replace("Prefab_WallGuys_Moveable_", "");
                        if (IsDraggableBox(obj.gameObject)) { box = obj.gameObject; IgnoreBox(p, box, true); }
                    }
                }
                catch { }
            }
            _mantles[netId] = new MantleOn { Target = target, Until = until, Box = box };
            if (_mantleLogs++ < 80)
                MelonLogger.Msg($"[wallguys] netId {netId} mantling onto {what}{(target != 0 ? $" ({target})" : "")}" +
                                (box != null ? ": not dragging it, and your capsule lets it be" : "") +
                                (_boxHolds.ContainsKey(netId) ? " (box hold on pause)" : ""));
        }

        private static bool IsMantling(uint netId) => _mantles.TryGetValue(netId, out var m) && Time.time < m.Until;

        private static void EndMantle(uint netId, string why)
        {
            if (!_mantles.TryGetValue(netId, out var m)) return;
            _mantles.Remove(netId);
            if (m.Box != null && _proxies.TryGetValue(netId, out var p)) IgnoreBox(p, m.Box, false);
            if (_mantleLogs++ < 80) MelonLogger.Msg($"[wallguys] netId {netId} done mantling ({why})");
        }

        private static void TickMantles()
        {
            if (_mantles.Count == 0) return;
            List<uint> done = null;
            foreach (var kv in _mantles) if (Time.time >= kv.Value.Until) (done ??= new List<uint>()).Add(kv.Key);
            if (done != null) foreach (var id in done) EndMantle(id, "no ledge in the grab task for 0.4 s");
        }

        /// <summary>the player's pusher capsule and a box stop (or start again) touching</summary>
        private static void IgnoreBox(Proxy p, GameObject box, bool ignore)
        {
            if (p?.PusherCol == null || box == null) return;
            try { foreach (var c in box.GetComponentsInChildren<Collider>()) Physics.IgnoreCollision(p.PusherCol, c, ignore); } catch { }
        }

        private static void ClearBoxHolds()
        {
            foreach (var id in new List<uint>(_mantles.Keys)) EndMantle(id, "round over");
            _mantleLogs = 0;
            foreach (var id in new List<uint>(_boxHolds.Keys)) EndBoxHold(id, "round over");
            _boxDrag.Clear();
            _boxLogs = 0;
        }
    }
}
