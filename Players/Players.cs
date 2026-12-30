// Server-side copies of the players.
//
// The real server ran a full character for every player and the level's server code reacted to it: end zones,
// elimination volumes, fall/respawn volumes, Hex-a-gone tiles (OnTriggerEnter), hoops, balls being pushed, the crown
// being grabbed. We spawn the same FallGuy prefab on the server with the player's own net id, keep it kinematic
// and move it to the position the client reports in its motor tasks. Kinematic bodies still fire triggers and push
// dynamic rigidbodies, so most of that level code now just works. Grabs are read out of the motor tasks.
using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;
using Il2CppFG.Common.Character.MotorSystem;

namespace KudoServer
{
    public static partial class Players
    {
        private class Proxy
        {
            public uint NetId;
            public GameObject Go;
            public MPGNetObject Net;
            public Rigidbody Body;
            public Vector3 Target;
            public Quaternion TargetRot = Quaternion.identity;
            public Vector3 ClientVel;        // velocity the client reports
            public Vector3 Desired;          // stick direction from the move task (world space, flat, <= 1)
            public float LastMoveLog;
            public bool HasTarget;
            public float TargetAt;           // Time.time the client's pose arrived
            public float TargetStamp = -1f;  // the client's own time stamp on that pose (its round clock)
            public Vector3 HoldPos; public Quaternion HoldRot = Quaternion.identity; public bool HoldSet;   // where a bot waits until GO
            public uint LastGrabTarget;
            public uint Carrying;            // net id of the object this player is carrying (egg...), 0 = none
            public uint PendingCarry; public float PendingAt;   // mirror: picked up through its own carry state (CopyCarryState)
            public bool Dummy;
            public bool Sim;                 // dummy run by the real character code (Stage 0), not puppeted
            public bool Mirror;              // real player whose server copy runs the character code from the client's
                                             // motor tasks, so the OTHER players see them run, jump and dive
            public GameConnection Owner;     // real player: their connection (their own movement isn't sent back to them)
            public FallGuysCharacterController Fgcc;
            public uint HeldBy;              // dummy: net id of the player dragging it (0 = free)
            public Vector3 HoldOffset;       // dummy: where it hangs, in the grabber's local frame
            public Vector3 HoldStart;        // dummy: where the grab started (log: how far it was dragged)
            public float HoldTime;
            public float LastRelayStamp = -1f;  // mirror: newest client sample passed on to the others
            public Vector3 LastRelayPos;
            public int Relayed;
            public Vector3 LastGood; public bool HasLastGood;   // last position at a sane speed (flung safety net)
            public List<Rigidbody> Bones = new List<Rigidbody>();   // real player's copy: ragdoll bodies (must stay kinematic)
            // real player with the character code on: the copy only makes the pose; this plain capsule does the pushing
            public GameObject PusherGo; public Rigidbody Pusher; public Collider PusherCol;
            public List<Collider> CopyCols = new List<Collider>();
            public HashSet<IntPtr> Separated = new HashSet<IntPtr>();
            public float NextSeparate;
            public float SteeredAt = -1f;    // Time.fixedTime of the last steer after the character code (CopySteerPatch)
        }

        private static readonly Dictionary<uint, Proxy> _proxies = new Dictionary<uint, Proxy>();

        // Slime Climb, from a log: a player's server copy touched Dummy 40 next to a spinning hammer and Dummy 40 went from
        // 47 m up to 640 m away in a quarter of a second (~2500 m/s), then that copy kept flinging bots it came near
        // (Dummy 9 and Dummy 3 at 21000 and 33000 m/s). Two bodies pushed into each other (the copy is put back on the
        // player's reported position when it's off, which can be inside another bean) are pushed apart by PhysX at up
        // to "max depenetration velocity", and this Unity version's default for that is unlimited (1e32).
        // So every bean's bodies get a sane cap, and anything still moving at an impossible speed is stopped and put
        // back where it last was at a normal speed.
        private const float DepenetrationCap = 10f;   // m/s: Unity's own default in later versions
        private const float FlungSpeed = 100f;        // m/s: no bean moves this fast on its own (a long fall is ~40)
        private static bool _depenLogged;
        private static float _nextFlungLog;
        private static int _flungQuiet;

        private static void CapDepenetration(GameObject go)
        {
            if (go == null) return;
            try
            {
                foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true))
                {
                    if (!_depenLogged) { _depenLogged = true; MelonLogger.Msg($"[players] bodies' max depenetration velocity was {rb.maxDepenetrationVelocity:G3} m/s: capping every bean's at {DepenetrationCap} m/s"); }
                    rb.maxDepenetrationVelocity = DepenetrationCap;
                }
            }
            catch (Exception e) { MelonLogger.Warning($"[players] couldn't cap '{go.name}' depenetration: {e.Message}"); }
        }

        // ---- real player's copy split in two (25 Oct): ----
        // With the character code running on the copy (so the others see you run, jump, dive), the copy kept getting
        // flung at hundreds to 180000 m/s, every physics step once it started, and threw every bot it touched into the
        // void (Slime Climb, Egg Scramble). With -fgmirror 0 (no character code on the copy) it never happened.
        // So now:
        //   - the copy still runs the character code, but touches only the level: other beans and loose physics
        //     objects (eggs, balls, boulders...) pass through it. Whatever its character code does, it can't fling
        //     anyone. Level triggers still see it.
        //   - a plain capsule ("pusher", same size, same layer, no character code) follows your position and does the
        //     shoving: bots, eggs, balls, seesaws. That's exactly what the copy did with -fgmirror 0.
        private static void StartPusher(Proxy p, string name)
        {
            try
            {
                CapsuleCollider shape = null;
                foreach (var c in p.Go.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null || c.isTrigger || !c.enabled) continue;
                    p.CopyCols.Add(c);
                    if (shape == null) { var cc = c.TryCast<CapsuleCollider>(); if (cc != null && p.Body != null && c.attachedRigidbody != null && c.attachedRigidbody.Pointer == p.Body.Pointer) shape = cc; }
                }
                var go = new GameObject($"Pusher [{p.NetId}]");
                go.layer = shape != null ? shape.gameObject.layer : p.Go.layer;
                go.transform.SetPositionAndRotation(p.Go.transform.position, p.Go.transform.rotation);
                var col = go.AddComponent<CapsuleCollider>();
                if (shape != null)
                {
                    float scale = shape.transform.lossyScale.y;
                    col.center = shape.center * scale; col.radius = shape.radius * scale; col.height = shape.height * scale; col.direction = shape.direction;
                    col.sharedMaterial = shape.sharedMaterial;
                }
                else { col.center = new Vector3(0f, 0.75f, 0f); col.radius = 0.45f; col.height = 1.6f; }
                var rb = go.AddComponent<Rigidbody>();
                rb.useGravity = false; rb.drag = 0f; rb.angularDrag = 0f;
                rb.constraints = RigidbodyConstraints.FreezeRotation;
                rb.interpolation = RigidbodyInterpolation.None;
                rb.mass = ProxyMass > 0f ? ProxyMass : (p.Body != null ? p.Body.mass : 64f);
                rb.maxDepenetrationVelocity = DepenetrationCap;
                p.PusherGo = go; p.Pusher = rb; p.PusherCol = col;
                if (p.Fgcc != null) _copyByFgcc[p.Fgcc.Pointer] = p;
                foreach (var c in p.CopyCols) Physics.IgnoreCollision(col, c, true);     // the two halves don't touch
                foreach (var sp in _spinners) IgnoreSpinner(p, sp);
                Separate(p);
                MelonLogger.Msg($"[players] {name}: pushing done by a plain capsule (r={col.radius:0.00} h={col.height:0.00} mass={rb.mass:0}); " +
                                $"their character copy ({p.CopyCols.Count} collider(s)) only touches the level");
            }
            catch (Exception e) { MelonLogger.Warning($"[players] {name}: pusher setup failed, the copy pushes by itself: {e.Message}"); p.PusherGo = null; p.Pusher = null; p.PusherCol = null; }
        }

        // the character copy passes through every other bean and every loose physics object (re-checked every second:
        // boulders, fruit, eggs and balls can appear during the round)
        private static void Separate(Proxy p)
        {
            if (p.CopyCols.Count == 0) return;
            int added = 0;
            void Ignore(Collider other)
            {
                if (other == null || p.Separated.Contains(other.Pointer)) return;
                if (p.PusherCol != null && other.Pointer == p.PusherCol.Pointer) return;
                p.Separated.Add(other.Pointer);
                foreach (var c in p.CopyCols) if (c != null) Physics.IgnoreCollision(c, other, true);
                added++;
            }
            foreach (var o in _proxies.Values)
            {
                if (o == p) continue;
                if (o.Go != null) foreach (var c in o.Go.GetComponentsInChildren<Collider>(true)) Ignore(c);
                if (o.PusherCol != null) Ignore(o.PusherCol);
            }
            foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
            {
                if (rb == null || rb.isKinematic) continue;
                if (p.Go != null && rb.transform.IsChildOf(p.Go.transform)) continue;
                foreach (var c in rb.GetComponentsInChildren<Collider>(true)) if (c != null && c.attachedRigidbody != null && c.attachedRigidbody.Pointer == rb.Pointer) Ignore(c);
            }
            if (added > 0 && Time.realtimeSinceStartup - _lastSepLog > 10f) { _lastSepLog = Time.realtimeSinceStartup; MelonLogger.Msg($"[players] netId {p.NetId}: character copy now passes through {p.Separated.Count} bean/object collider(s) (+{added})"); }
        }
        private static float _lastSepLog = -100f;

        private static void FollowPusher(Proxy p)
        {
            var rb = p.Pusher;
            if (rb == null || !p.HasTarget) return;
            float age = Mathf.Clamp(Time.time - p.TargetAt, 0f, 0.15f);
            if (Bots.IsFallBallRound && p.TargetStamp >= 0f) age = FallBallLead(p);
            Vector3 aim = p.Target + p.ClientVel * age;
            Vector3 delta = aim - rb.position;
            if (delta.sqrMagnitude > 4f * 4f || float.IsNaN(rb.position.x))
            {
                rb.position = aim; p.PusherGo.transform.position = aim; rb.velocity = Vector3.zero;
            }
            else
            {
                float dt = Math.Max(Time.fixedDeltaTime, 0.005f);
                Vector3 want = p.ClientVel + delta / (dt * 3f);
                if (want.sqrMagnitude > 25f * 25f) want = want.normalized * 25f;
                rb.velocity = want;
            }
            rb.angularVelocity = Vector3.zero;
            rb.MoveRotation(Quaternion.Euler(0f, p.TargetRot.eulerAngles.y, 0f));
        }

        // Fall Ball (19 Nov: you sank a little into the ball before it went): the ball you see is
        // where the server had it a moment ago (ServerMode.FallBallBuffer), so the server's copy of you has to touch it
        // that much earlier for the ball to move as you reach it on your screen. Here the pusher (what does the shoving)
        // is carried on from your last reported position by how old that report really is (your game's time stamp on it
        // against the server's clock: the few hundredths it took to arrive and to wait for your game's next send), plus
        // FallBallPushLead on top for the ball's delay on your screen. Running straight at it, the ball goes when you get
        // there. The cost: stopping dead within ~0.6 m of a ball can still nudge it, and the others see your hits land a
        // touch before your bean gets there.
        private const float FallBallPushLead = 0.07f;
        private static float _fbAgeSum, _fbAgeMax, _fbLeadLogAt; private static int _fbAgeN; private static bool _fbLeadLogged;
        private static float FallBallLead(Proxy p)
        {
            float a = ServerMode.SimTime - p.TargetStamp;
            float now = Time.realtimeSinceStartup;
            if (!_fbLeadLogged) { _fbLeadLogged = true; _fbLeadLogAt = now + 10f; Bots.FbLog($"[players] Fall Ball: your pusher is carried on by your report's age + {FallBallPushLead:0.00} s (first report {a:0.000} s old)"); }
            if (a > -0.5f && a < 1f) { _fbAgeSum += a; _fbAgeN++; if (a > _fbAgeMax) _fbAgeMax = a; }
            if (now >= _fbLeadLogAt && _fbAgeN > 0)
            {
                _fbLeadLogAt = now + 10f;
                Bots.FbLog($"[players] Fall Ball: your reports were {_fbAgeSum / _fbAgeN:0.000} s old on average when used (worst {_fbAgeMax:0.000} s); pusher {(_fbAgeSum / _fbAgeN + FallBallPushLead):0.000} s ahead of them");
                _fbAgeSum = 0f; _fbAgeN = 0; _fbAgeMax = 0f;
            }
            return Mathf.Clamp(a, 0f, 0.25f) + FallBallPushLead;
        }
        internal static void FallBallReset() { _fbLeadLogged = false; _fbAgeSum = 0f; _fbAgeN = 0; _fbAgeMax = 0f; }

        // ---- steering the character copy AFTER its character code (each physics step) ----
        // Even passing through every bean, the copy kept getting flung by itself (Door Dash, 25 Oct: ~50 times a
        // second at ~700 m/s, put back each time). The character code's own FixedUpdate writes the body's velocity
        // after ours did, so whatever it decided won. Now the copy is steered again right after it: our velocity is
        // the last word before physics runs. What the character code wanted is logged ([players] ... character code
        // wanted), which says why it was going wrong.
        private static readonly Dictionary<IntPtr, Proxy> _copyByFgcc = new Dictionary<IntPtr, Proxy>();
        private static float _nextWantLog;
        private static int _wantFast; private static float _wantWorst;

        internal static void AfterCharacterFixedUpdate(FallGuysCharacterController fgcc)
        {
            if (fgcc == null || !_copyByFgcc.TryGetValue(fgcc.Pointer, out var p)) return;
            var rb = p.Body;
            if (rb == null || !p.HasTarget || p.Pusher == null) return;
            if (rb.isKinematic) { rb.isKinematic = false; rb.useGravity = false; }
            Vector3 wanted = rb.velocity;
            float w = float.IsNaN(wanted.x) ? float.MaxValue : wanted.magnitude;
            if (w > 50f) { _wantFast++; if (w > _wantWorst) _wantWorst = w; }
            float now = Time.realtimeSinceStartup;
            if (now >= _nextWantLog && _wantFast > 0)
            {
                _nextWantLog = now + 5f;
                bool onMoving = false; try { onMoving = fgcc.StoodOnMoveableObject; } catch { }
                MelonLogger.Msg($"[players] netId {p.NetId}: the character code wanted over 50 m/s {_wantFast} time(s) in 5 s (worst {_wantWorst:0} m/s, on a moving object: {onMoving}): overridden");
                _wantFast = 0; _wantWorst = 0f;
            }
            float age = Mathf.Clamp(Time.time - p.TargetAt, 0f, 0.15f);
            Vector3 aim = p.Target + p.ClientVel * age;
            Vector3 delta = aim - rb.position;
            // a copy more than 1.5 m off is put straight back on the player (was 4 m). With a player whose game sends in
            // bursts (low FPS, high ping) the copy trailed up to 4 m behind (30 Oct, [push] copy-client gap 3.5-3.9 m)
            // while being yanked after him, so its own state went "in the air", arms flailing: on the others' screens he
            // slid along with a noodle upper body. The others see his own movement anyway; the copy is only there for his
            // pose, so it should always be where he is.
            if (float.IsNaN(rb.position.x) || delta.sqrMagnitude > 1.5f * 1.5f)
            {
                rb.position = aim; p.Go.transform.position = aim;
                rb.velocity = p.ClientVel;           // moving the way the player moves, so nothing reads the jump as speed
            }
            else
            {
                float dt = Math.Max(Time.fixedDeltaTime, 0.005f);
                Vector3 v = p.ClientVel + delta / (dt * 3f);
                if (v.sqrMagnitude > 25f * 25f) v = v.normalized * 25f;
                rb.velocity = v;
            }
            rb.angularVelocity = Vector3.zero;
            rb.MoveRotation(p.TargetRot);
            p.SteeredAt = Time.fixedTime;
        }

        // A real player's copy runs the character code (for the pose the others see). When that code ragdolls the copy
        // (a hammer, a bumper) it turns the bone bodies physical and drags the copy along with the hips. Those bones have
        // no colliders here (switched off at spawn), and on Slime Climb the copy then flew off at
        // 200 -> 180000 m/s for the rest of the round, flinging every bot it went through, and couldn't be put back
        // because the root kept following the hips. The others see the player's own movement samples anyway (relay),
        // so the copy never needs a real ragdoll: its bones are kept riding along, every physics step.
        private static float _nextBoneLog;
        private static int _boneFixes;
        private static void GuardBones(Proxy p)
        {
            int fixedNow = 0;
            foreach (var rb in p.Bones)
            {
                if (rb == null || rb.isKinematic) continue;
                try { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; } catch { }
                rb.isKinematic = true;
                fixedNow++;
            }
            var root = p.Body;
            if (root != null && root.isKinematic) { root.isKinematic = false; root.useGravity = false; fixedNow++; }
            if (fixedNow == 0) return;
            _boneFixes += fixedNow;
            float now = Time.realtimeSinceStartup;
            if (now >= _nextBoneLog)
            {
                _nextBoneLog = now + 5f;
                MelonLogger.Msg($"[players] netId {p.NetId}: the character code tried to ragdoll this player's server copy ({_boneFixes} body change(s) undone): kept it following the player");
                _boneFixes = 0;
            }
        }

        /// <summary>Stops a bean moving at an impossible speed (physics explosion). Returns true when it did.</summary>
        private static bool CatchFlung(Proxy p)
        {
            var b = p.Body;
            if (b == null || b.isKinematic) return false;
            Vector3 v = b.velocity;
            float v2 = v.x * v.x + v.y * v.y + v.z * v.z;      // (plain floats: Vector3's own maths is a call into the game each time)
            if (float.IsNaN(v.x) || v2 > FlungSpeed * FlungSpeed)
            {
                Vector3 from = b.position;
                b.velocity = Vector3.zero; b.angularVelocity = Vector3.zero;
                if (p.Owner != null && p.HasTarget) { b.position = p.Target; p.Go.transform.position = p.Target; }   // a real player: where their game says they are
                else if (p.HasLastGood) { b.position = p.LastGood; p.Go.transform.position = p.LastGood; }
                float now = Time.realtimeSinceStartup;
                if (now >= _nextFlungLog)
                {
                    _nextFlungLog = now + 1f;
                    int loose = 0; foreach (var rb in p.Bones) if (rb != null && !rb.isKinematic) loose++;
                    MelonLogger.Msg($"[players] netId {p.NetId} was flung at {v.magnitude:0} m/s (at {from}): stopped" +
                                    (p.Owner != null && p.HasTarget ? $", put back on the player at {p.Target}" : p.HasLastGood ? $", put back at {p.LastGood}" : "") +
                                    (p.Owner != null ? $" (bones loose: {loose})" : "") +
                                    (_flungQuiet > 0 ? $" ({_flungQuiet} more in the last second)" : ""));
                    _flungQuiet = 0;
                }
                else _flungQuiet++;
                return true;
            }
            if (v2 < 40f * 40f) { p.LastGood = b.position; p.HasLastGood = true; }
            return false;
        }
        private const float MaxAccel = 60f;          // m/s^2 the copy may use to follow the client
        private const float PushSpeed = 6f;          // how hard a blocked player leans into what's in front of it
        // Free-spinning hinged things (Fall Mountain's turnstiles): the copy doesn't touch them physically, because
        // it is glued to the client's position and stops them dead. Players push them with a force instead, and
        // they push players on the client side (the client collides with its streamed copy).
        private class Spinner { public Rigidbody Body; public Collider[] Cols; }
        private static readonly List<Spinner> _spinners = new List<Spinner>();
        private static int _spinnerScene = -1;
        private static float _lastPushLog;
        private static bool _loggedGrabData;
        private static float PushForce
        {
            get
            {
                float f = 4000f;
                var a = Mod.ArgValue("-fgpushforce");
                if (!string.IsNullOrEmpty(a)) float.TryParse(a, System.Globalization.NumberStyles.Float,
                                                              System.Globalization.CultureInfo.InvariantCulture, out f);
                return f;
            }
        }
        private static float ProxyMass
        {
            get
            {
                float.TryParse(Mod.ArgValue("-fgproxymass") ?? "", System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out float m);
                return m;
            }
        }
        public static bool Enabled => ServerMode.Active && Mod.ArgValue("-fgnoproxies") == null;
        public static int Count => _proxies.Count;

        public static bool MirrorEnabled => Mod.ArgValue("-fgmirror") != "0";

        public static void Spawn(NetObjectSpawnData clientData, string name, GameConnection owner = null)
        {
            if (!Enabled) return;
            uint id = clientData._netID.m_NetworkID;
            if (_proxies.ContainsKey(id)) return;
            try
            {
                var d = clientData;
                d._syncTransform = false;                       // don't stream this copy back to anyone
                var msg = new GameMessageServerSpawnObject();
                msg.Init(d, true);
                GameObject go = ServerMode.NetObjects.SpawnNetObject(msg);
                if (go == null) { MelonLogger.Warning($"[players] could not create a server copy of {name}"); return; }

                var p = new Proxy { NetId = id, Go = go, Net = go.GetComponent<MPGNetObject>(), Target = d._position, TargetRot = d._rotation, Owner = owner };
                // The copy follows what the client reports. Its root body stays DYNAMIC (no gravity) and is steered by
                // velocity: a kinematic body is an immovable wall in PhysX, which stopped swings and pendulums dead;
                // a dynamic one gets shoved like a real player and still pushes balls around.
                var root = go.GetComponent<Rigidbody>();
                foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true))
                {
                    rb.interpolation = RigidbodyInterpolation.None;
                    if (root != null && rb.Pointer == root.Pointer) continue;
                    rb.isKinematic = true;                         // ragdoll bones etc. just ride along
                    p.Bones.Add(rb);
                }
                DisableBoneColliders(go, root);
                if (root != null)
                {
                    root.isKinematic = false;
                    root.useGravity = false;
                    root.drag = 0f;                                 // the prefab's drag is the motor's job; here it only made the copy lag
                    root.constraints = RigidbodyConstraints.FreezeRotation;
                    if (ProxyMass > 0f) root.mass = ProxyMass;
                    p.Body = root;
                }
                foreach (var ma in go.GetComponentsInChildren<MotorAgent>(true)) ma.enabled = false;
                foreach (var an in go.GetComponentsInChildren<Animator>(true)) an.enabled = false;
                var fgcc = go.GetComponent<FallGuysCharacterController>();
                if (fgcc != null) fgcc.enabled = false;
                CapDepenetration(go);

                _proxies[id] = p;
                FindSpinners();
                foreach (var sp in _spinners) IgnoreSpinner(p, sp);
                if (owner != null && MirrorEnabled) { StartMirror(p, name); if (p.Mirror) StartPusher(p, name); }
                MelonLogger.Msg($"[players] server copy of {name} (netId {id}) at {d._position}, " +
                                $"{go.GetComponentsInChildren<Collider>(true).Length} collider(s), body={(p.Body == null ? "none" : p.Body.name)}, " +
                                $"mass={(p.Body == null ? 0f : p.Body.mass)}");
                try
                {
                    foreach (var col in go.GetComponentsInChildren<Collider>(true))
                        MelonLogger.Msg($"[players]   collider '{col.name}' {col.GetIl2CppType().Name} trigger={col.isTrigger} enabled={col.enabled} " +
                                        $"layer={LayerMask.LayerToName(col.gameObject.layer)}({col.gameObject.layer}) " +
                                        $"body={(col.attachedRigidbody == null ? "none" : col.attachedRigidbody.name + (col.attachedRigidbody.isKinematic ? " (kinematic)" : ""))}");
                }
                catch { }
            }
            catch (Exception e) { MelonLogger.Warning($"[players] spawning the server copy of {name} failed: {e}"); }
        }

        /// <summary>
        /// A server-made player: a real physics body (gravity on, stays upright) that the server owns and streams to
        /// the client like any other player. It stands where it lands; level obstacles and you can shove it.
        /// </summary>
        public static void SpawnDummy(NetObjectSpawnData data, string name)
        {
            if (!ServerMode.Active) return;
            uint id = data._netID.m_NetworkID;
            if (_proxies.ContainsKey(id)) return;
            try
            {
                var d = data;
                bool sim = DummySim;
                // a simulated dummy's position reaches your game inside its motor state (like a real player's), so the
                // plain transform stream is off; -fgdummysync 1 turns it back on if they stay frozen on your screen
                d._syncTransform = !sim || Mod.ArgValue("-fgdummysync") == "1";
                var msg = new GameMessageServerSpawnObject();
                msg.Init(d, true);
                GameObject go = ServerMode.NetObjects.SpawnNetObject(msg);
                if (go == null) { MelonLogger.Warning($"[dummies] could not create {name}"); return; }
                var p = new Proxy { NetId = id, Go = go, Net = go.GetComponent<MPGNetObject>(), Target = d._position, TargetRot = d._rotation, Dummy = true };
                CapDepenetration(go);
                if (sim && StartSim(p, name)) return;
                var root = go.GetComponent<Rigidbody>();
                foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true))
                {
                    if (root != null && rb.Pointer == root.Pointer) continue;
                    rb.isKinematic = true;
                }
                DisableBoneColliders(go, root);
                if (root != null)
                {
                    root.isKinematic = false;
                    root.useGravity = true;
                    root.constraints = RigidbodyConstraints.FreezeRotation;
                    root.interpolation = RigidbodyInterpolation.None;
                    p.Body = root;
                }
                foreach (var ma in go.GetComponentsInChildren<MotorAgent>(true)) ma.enabled = false;
                foreach (var an in go.GetComponentsInChildren<Animator>(true)) an.enabled = false;
                var fgcc = go.GetComponent<FallGuysCharacterController>();
                if (fgcc != null) fgcc.enabled = false;
                _proxies[id] = p;
                FindSpinners();
                foreach (var sp in _spinners) IgnoreSpinner(p, sp);
                MelonLogger.Msg($"[dummies] {name} (netId {id}) at {d._position}, body={(root == null ? "none" : root.name)}");
            }
            catch (Exception e) { MelonLogger.Warning($"[dummies] spawning {name} failed: {e}"); }
        }

        public static bool IsDummy(uint netId) => _proxies.TryGetValue(netId, out var p) && p.Dummy;
        public static bool IsSimDummy(uint netId) => _proxies.TryGetValue(netId, out var p) && p.Sim;

        // ---- Stage 0: dummies run by the real character code ----
        // The game's own server half is still in this build: FallGuysCharacterController.SetupOnServer gives a character
        // an MPGNetMotorAgentState, which every LateUpdate (while the game is playing) packs the motor agent's state
        // (position, velocity, which motor function/state it's in: running, stumbling, ragdoll, getting up...) into
        // GameMessageServerMotorAgentState and hands it to a sender. We send it to every client, where the dummy's
        // MPGNetMotorAgentStateReceiver (set up by the client's normal spawn code) plays it back.
        public static bool DummySim => Mod.ArgValue("-fgdummysim") != "0";
        public static List<(uint, GameObject)> SimDummies()
        {
            var list = new List<(uint, GameObject)>();
            foreach (var p in _proxies.Values) if (p.Sim && p.Go != null) list.Add((p.NetId, p.Go));
            return list;
        }
        /// <summary>A real player's server copy running the character code (their grabs, carries... are shown to the
        /// others from it).</summary>
        public static bool IsMirrorCopy(GameObject go)
        {
            if (go == null) return false;
            var net = go.GetComponentInParent<MPGNetObject>();
            return net != null && _proxies.TryGetValue(net.netID_.m_NetworkID, out var p) && p.Mirror && !p.Dummy;
        }

        public static bool IsSimDummy(GameObject go)
        {
            if (go == null) return false;
            var net = go.GetComponentInParent<MPGNetObject>();
            return net != null && _proxies.TryGetValue(net.netID_.m_NetworkID, out var p) && p.Sim;
        }

        public static readonly Dictionary<uint, (float, Vector3)> LastSent = new Dictionary<uint, (float, Vector3)>();
        private static readonly Dictionary<uint, float> _lastAgentSend = new Dictionary<uint, float>();
        private static readonly Dictionary<uint, int> _mirrorSends = new Dictionary<uint, int>();
        private static float _nextMirrorSend, _nextMirrorLog;

        // Real players as the OTHER players see them. If their server copy's own character code sends its motor state,
        // that's used (it carries the animation states). If it hasn't sent anything for a moment, the server builds the
        // message itself from the copy, 20 times a second, so the others at least see them move where they really are.
        public static void LateUpdate()
        {
            float now = Time.realtimeSinceStartup;
            bool send = now >= _nextMirrorSend;
            if (send) _nextMirrorSend = now + 0.05f;
            bool log = now >= _nextMirrorLog;
            if (log) _nextMirrorLog = now + 5f;
            if (!Round.Running && !log) return;
            foreach (var p in _proxies.Values)
            {
                if (p.Owner == null || p.Dummy || p.Go == null) continue;
                bool agentSends = (_lastAgentSend.TryGetValue(p.NetId, out float t) && now - t < 0.3f) || (Relay && RelayFresh(p.NetId));
                if (send && !agentSends && Round.Running)
                {
                    try
                    {
                        var agent = p.Fgcc != null ? p.Fgcc.MotorAgent : p.Go.GetComponentInChildren<MotorAgent>(true);
                        if (agent != null)
                        {
                            var snap = new NetMotorAgentStateSnapshot(ServerMode.SimTime, agent, false);
                            var msg = new GameMessageServerMotorAgentState();
                            msg.Init(new MPGNetID(p.NetId));
                            msg.AddSnapshot(snap);
                            ServerMode.SendToAllExcept(msg, p.Owner, false);
                            _mirrorSends[p.NetId] = (_mirrorSends.TryGetValue(p.NetId, out int c) ? c : 0) + 1;
                        }
                    }
                    catch (Exception e) { if (log) MelonLogger.Warning($"[players] netId {p.NetId}: building its motor state failed: {e.Message}"); }
                }
                if (log)
                {
                    string a = "?";
                    try { a = $"fgcc={(p.Fgcc != null && p.Fgcc.enabled)} agent={(p.Fgcc?.MotorAgent != null && p.Fgcc.MotorAgent.enabled)} state={(p.Fgcc?._netMotorAgentState != null)}"; } catch { }
                    int relayed = _relaySends.TryGetValue(p.NetId, out int rs) ? rs : 0; _relaySends[p.NetId] = 0;
                    MelonLogger.Msg($"[players] netId {p.NetId} for the others: {relayed} message(s) of their own movement passed on, character code {(agentSends ? "sending" : "SILENT")}, " +
                                    $"{(_mirrorSends.TryGetValue(p.NetId, out int c2) ? c2 : 0)} message(s) built by the server in 5 s ({a}) at {p.Go.transform.position}");
                    _mirrorSends[p.NetId] = 0;
                }
            }
        }
        private static MPGNetMotorAgentState.MessageSender _sender;
        private static int _sent, _sentReliable;
        private static float _nextSendLog, _nextStateLog;

        private static void SendMotorState(GameMessageServerMotorAgentState msg, MPGNetID id,
                                           FG_NetworkManager.DeliveryType toLocal, FG_NetworkManager.DeliveryType toRemote)
        {
            try
            {
                if (msg == null) return;
                // the agent reuses its message object: queue a copy, the connection sends it later this frame
                var copy = new GameMessageServerMotorAgentState();
                copy.CopyFrom(msg);
                try   // for the [syncstamps] diagnostic: the newest snapshot each bot sent (its time stamp and position)
                {
                    int n = msg.NumSnapshots; var snaps = msg._snapShots;
                    if (snaps != null && n > 0 && n <= snaps.Count)
                    {
                        var last = snaps[n - 1];
                        if (last != null) LastSent[id.m_NetworkID] = (last.Timestamp._timestamp, last.TransformData.position);
                        _lastAgentSend[id.m_NetworkID] = Time.realtimeSinceStartup;
                        if (_goKicked && !_firstAfterGoLogged && Round.Running && last != null)
                        {
                            _firstAfterGoLogged = true;
                            MelonLogger.Msg($"[sim] first character update of the round: netId {id.m_NetworkID}, stamped {last.Timestamp._timestamp:0.000} (round clock {ServerMode.SimTime:0.000})");
                        }
                    }
                }
                catch { }
                bool reliable = toRemote == FG_NetworkManager.DeliveryType.Reliable;
                if (_proxies.TryGetValue(id.m_NetworkID, out var who) && who.Owner != null && Relay && RelayFresh(who.NetId)) return;   // the others get this player's own samples (RelayToOthers)
                if (who != null && who.Owner != null) ServerMode.SendToAllExcept(copy, who.Owner, reliable);
                else ServerMode.SendToAll(copy, reliable);
                _sent++; if (reliable) _sentReliable++;
            }
            catch (Exception e) { if (_sent == 0) MelonLogger.Warning("[sim] sending motor state failed: " + e.Message); }
        }

        // A real player's server copy runs the real character code too (like a bot), but its "controller" is the
        // player's own game: the motor tasks it sends (stick, jump, dive, grab...) are copied in, and the body is still
        // kept on the position the player's game reports (FixedUpdate). The character's motor state (running, in the
        // air, diving, ragdoll...) goes to every OTHER client through the same sender the bots use.
        private static void StartMirror(Proxy p, string name)
        {
            try
            {
                var fgcc = p.Go.GetComponent<FallGuysCharacterController>();
                if (fgcc == null || p.Net == null) return;
                _sender ??= DelegateSupport.ConvertDelegate<MPGNetMotorAgentState.MessageSender>(
                    new Action<GameMessageServerMotorAgentState, MPGNetID, FG_NetworkManager.DeliveryType, FG_NetworkManager.DeliveryType>(SendMotorState));
                foreach (var ma in p.Go.GetComponentsInChildren<MotorAgent>(true)) ma.enabled = true;
                foreach (var an in p.Go.GetComponentsInChildren<Animator>(true)) an.enabled = true;
                fgcc.enabled = true;
                fgcc.SetupOnServer(_sender, p.Net);
                p.Fgcc = fgcc;
                p.Mirror = true;
                MelonLogger.Msg($"[players] {name}: shown to the other players through the character code (-fgmirror 0 turns it off)");
            }
            catch (Exception e) { MelonLogger.Warning($"[players] {name}: mirror setup failed, the others won't see them move: {e.Message}"); }
        }

        /// the player's own motor tasks (inputs), oldest first, into their server copy's character
        public static void OnClientTasks(uint netId, Il2CppSystem.Collections.Generic.List<NetMotorTasksSnapshot> snaps, int n)
        {
            if (!_proxies.TryGetValue(netId, out var p) || !p.Mirror || p.Fgcc == null) return;
            try
            {
                var agent = p.Fgcc.MotorAgent;
                if (agent == null) return;
                for (int i = 0; i < n; i++)
                {
                    var t = snaps[i]?._motorTasks;
                    if (t != null) agent.MotorTasks.CopyChangesFrom(t);
                }
                if (Relay && p.Owner != null) RelayToOthers(p, agent, snaps, n);
            }
            catch (Exception e) { if (Time.frameCount % 600 == 0) MelonLogger.Warning("[players] copying motor tasks failed: " + e.Message); }
        }

        // A real player as the OTHER players see them: their own game's samples, passed on.
        //
        // Before, the others saw the server's copy of that player: the character code fed with their inputs, with the
        // body dragged onto the position their game reports about 10 times a second. That copy is always a bit off and
        // keeps getting yanked back (3 to 5 m jumps within a quarter second, 95 of them for one player in one Door Dash),
        // so the others saw them stutter and skip. Their game's motor-task messages carry every sample it took
        // (position, rotation, velocity, and the time it was taken on the round clock), so each one becomes a movement
        // update for the others: exactly the path that player ran, stamped when they ran it. The pose (running,
        // jumping, diving, grabbing...) still comes from the server copy, which gets the same inputs.
        // -fgrelay 0 goes back to the server copy's own updates.
        public static readonly bool Relay = Mod.ArgValue("-fgrelay") != "0";
        private static bool _relayLogged;
        private static void RelayToOthers(Proxy p, MotorAgent agent, Il2CppSystem.Collections.Generic.List<NetMotorTasksSnapshot> snaps, int n)
        {
            if (!Round.Running) return;
            float now = ServerMode.SimTime;
            GameMessageServerMotorAgentState msg = null;
            for (int i = 0; i < n; i++)
            {
                var c = snaps[i];
                if (c == null) continue;
                float ts = c.Timestamp._timestamp;
                if (ts <= p.LastRelayStamp) continue;                    // already passed on (or out of order)
                if (Math.Abs(ts - now) > 1f) ts = Math.Max(p.LastRelayStamp + 0.001f, now - 0.05f);   // their clock is off: use ours
                var td = c.TransformData;
                var s = new NetMotorAgentStateSnapshot(ts, agent, false);
                s.TransformData = td;
                RelayAnimSpeed(p, s, td);
                if (p.Relayed > 0 && Vector3.Distance(td.position, p.LastRelayPos) > 5f) s.TransformFlags = TransformFlags.IsTeleport;   // respawn: jump, don't slide
                if (msg == null) { msg = new GameMessageServerMotorAgentState(); msg.Init(new MPGNetID(p.NetId)); }
                msg.AddSnapshot(s);
                if (!_relayLogged)
                {
                    _relayLogged = true;
                    MelonLogger.Msg($"[players] passing real players' own movement on to the others (first sample stamped {c.Timestamp._timestamp:0.000}, server clock {now:0.000})");
                }
                p.LastRelayStamp = ts; p.LastRelayPos = td.position; p.Relayed++;
            }
            if (msg == null) return;
            ServerMode.SendToAllExcept(msg, p.Owner, false);
            _lastRelay[p.NetId] = Time.realtimeSinceStartup;
            _relaySends[p.NetId] = (_relaySends.TryGetValue(p.NetId, out int k) ? k : 0) + 1;
        }

        // The walk / run blend of a relayed player (25 Nov: other players used the slow walk animation, not the running
        // one). Another game animates a bean from the snapshot's animation
        // velocity (NetMotorAgentStateSnapshot._animationVelocityForward / Sideways; a bean on a client takes them as
        // they come, IsRemoteCharacterOnClient). The snapshot took them from the server copy (FromMotorAgent: the
        // character's AnimationVelocityForward), but the copy doesn't run there itself: it's steered onto the position
        // the player's game reports, so its own sum (InferAnimationState) came out at walking pace. Worked out the
        // game's way from the player's own sample instead: their velocity flattened on the ground (ProjectOnPlane on
        // the surface normal), turned into the bean's facing, over normalMaxSpeed (the animator gets twice that: ~2 = a
        // full run, ~1 = a walk).
        private static readonly Dictionary<uint, float> _animLogAt = new Dictionary<uint, float>();
        private static int _animLogs;
        private static void RelayAnimSpeed(Proxy p, NetMotorAgentStateSnapshot s, TransformData td)
        {
            try
            {
                var fg = p.Fgcc;
                var d = fg != null ? fg.Data : null;
                float max = d != null ? d.normalMaxSpeed : 0f;
                if (max < 0.5f) return;
                Vector3 n = fg._surfaceNormal;
                if (n.sqrMagnitude < 0.5f) n = Vector3.up;
                Vector3 local = Quaternion.Inverse(td.rotation) * Vector3.ProjectOnPlane(td.velocity, n);
                float fwd = local.z / max, side = local.x / max;
                float copyFwd = s._animationVelocityForward;
                s._animationVelocityForward = fwd;
                s._animationVelocitySideways = side;
                // how far off the copy was (a few lines per player, while running)
                float now = Time.realtimeSinceStartup, speed = new Vector3(td.velocity.x, 0f, td.velocity.z).magnitude;
                if (_animLogs < 30 && speed > 3f && (!_animLogAt.TryGetValue(p.NetId, out float at) || now >= at))
                {
                    _animLogAt[p.NetId] = now + 20f; _animLogs++;
                    MelonLogger.Msg($"[players] netId {p.NetId} at {speed:0.0} m/s: run blend {fwd * 2f:0.00} from their own speed (the server copy said {copyFwd * 2f:0.00}; 2 = full run)");
                }
            }
            catch { }
        }

        private static readonly Dictionary<uint, float> _lastRelay = new Dictionary<uint, float>();
        /// relayed in the last half second (when their game goes quiet, e.g. standing still, the server copy fills in)
        private static bool RelayFresh(uint id) => _lastRelay.TryGetValue(id, out float t) && Time.realtimeSinceStartup - t < 0.5f;
        private static readonly Dictionary<uint, int> _relaySends = new Dictionary<uint, int>();

        private static bool StartSim(Proxy p, string name)
        {
            try
            {
                var fgcc = p.Go.GetComponent<FallGuysCharacterController>();
                if (fgcc == null || p.Net == null) { MelonLogger.Warning($"[sim] {name}: no character controller, falling back to the old dummy"); return false; }
                _sender ??= DelegateSupport.ConvertDelegate<MPGNetMotorAgentState.MessageSender>(
                    new Action<GameMessageServerMotorAgentState, MPGNetID, FG_NetworkManager.DeliveryType, FG_NetworkManager.DeliveryType>(SendMotorState));
                foreach (var ma in p.Go.GetComponentsInChildren<MotorAgent>(true)) ma.enabled = true;
                foreach (var an in p.Go.GetComponentsInChildren<Animator>(true)) an.enabled = true;
                fgcc.enabled = true;
                fgcc.SetupOnServer(_sender, p.Net);
                p.Sim = true;
                p.Fgcc = fgcc;
                p.Body = fgcc.RigidBody ?? p.Go.GetComponent<Rigidbody>();
                p.HoldPos = p.Go.transform.position; p.HoldRot = p.Go.transform.rotation; p.HoldSet = true;
                _proxies[p.NetId] = p;
                MelonLogger.Msg($"[sim] {name} (netId {p.NetId}) is run by the real character code at {p.Go.transform.position}" +
                                $" (body {(p.Body == null ? "none" : $"mass={p.Body.mass} kinematic={p.Body.isKinematic} gravity={p.Body.useGravity}")})");
                return true;
            }
            catch (Exception e) { MelonLogger.Warning($"[sim] {name}: setup failed, falling back to the old dummy: {e}"); return false; }
        }

        private static void SimDiagnostics()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= _nextSendLog && _sent > 0)
            {
                _nextSendLog = now + 5f;
                MelonLogger.Msg($"[sim] {_sent} motor state message(s) sent in the last 5 s ({_sentReliable} reliable)");
                _sent = 0; _sentReliable = 0;
            }
            if (now < _nextStateLog) return;
            _nextStateLog = now + 3f;
            // a real player's copy too: what the others are told they're doing (30 Oct: they looked like they slid or
            // slow-walked instead of running): its motor states, how fast its body goes vs what their game reports
            foreach (var p in _proxies.Values)
            {
                if (!p.Mirror || p.Fgcc == null) continue;
                try
                {
                    var agent = p.Fgcc.MotorAgent;
                    string snap = agent == null ? "no motor agent" : new NetMotorAgentStateSnapshot(Time.time, agent, false).ToString();
                    var names = new List<string>();
                    if (agent != null) foreach (var f in agent.MotorFunctions) { try { names.Add($"{f.GetIl2CppType().Name.Replace("MotorFunction", "")}={f.CurrentID}"); } catch { } }
                    MelonLogger.Msg($"[sim] player {p.NetId} copy vel={(p.Body == null ? 0f : p.Body.velocity.magnitude):0.0} client vel={p.ClientVel.magnitude:0.0} " +
                                    $"kinematic={(p.Body != null && p.Body.isKinematic)}: {string.Join(" ", names)} | {snap}");
                }
                catch (Exception e) { MelonLogger.Msg($"[sim] player {p.NetId}: state unreadable ({e.Message})"); }
            }
            foreach (var p in _proxies.Values)
            {
                if (!p.Sim || p.Fgcc == null) continue;
                try
                {
                    var agent = p.Go.GetComponent<MotorAgent>() ?? p.Go.GetComponentInChildren<MotorAgent>();
                    string snap = agent == null ? "no motor agent" : new NetMotorAgentStateSnapshot(Time.time, agent, false).ToString();
                    MelonLogger.Msg($"[sim] netId {p.NetId} at {p.Go.transform.position} vel={(p.Body == null ? 0f : p.Body.velocity.magnitude):0.0}: {snap}");
                }
                catch (Exception e) { MelonLogger.Msg($"[sim] netId {p.NetId}: state unreadable ({e.Message})"); }
                break;   // one is enough to see what's going on
            }
        }

        // where the real (non-dummy) players are, and their character object, for bots that want to know who's next to them
        /// real players: net id, where their game says they are, their velocity, and their character copy's GameObject
        public static void RealBeans(List<(uint, Vector3, Vector3, GameObject)> into)
        {
            into.Clear();
            foreach (var p in _proxies.Values)
            {
                if (p.Dummy || p.Go == null || !p.HasTarget) continue;
                try
                {
                    var fg = p.Fgcc != null ? p.Fgcc : p.Go.GetComponentInChildren<FallGuysCharacterController>();
                    into.Add((p.NetId, p.Target, p.ClientVel, fg != null ? fg.gameObject : p.Go));
                }
                catch { }
            }
        }

        public static void RealPlayers(List<(Vector3, GameObject)> into)
        {
            into.Clear();
            foreach (var p in _proxies.Values)
            {
                if (p.Dummy || p.Go == null) continue;
                try
                {
                    var fg = p.Go.GetComponentInChildren<FallGuysCharacterController>();
                    into.Add((p.Body != null ? p.Body.position : p.Go.transform.position, fg != null ? fg.gameObject : p.Go));
                }
                catch { }
            }
        }

        // same, with the network id and whether they're carrying something (for team tactics)
        public static void RealPlayersEx(List<(uint, Vector3, GameObject, bool)> into)
        {
            into.Clear();
            foreach (var p in _proxies.Values)
            {
                if (p.Dummy || p.Go == null) continue;
                try
                {
                    var fg = p.Go.GetComponentInChildren<FallGuysCharacterController>();
                    into.Add((p.NetId, p.Body != null ? p.Body.position : p.Go.transform.position, fg != null ? fg.gameObject : p.Go, p.Carrying != 0));
                }
                catch { }
            }
        }

        // where each real player's feet are, as their game last said (carried on by how old that is), and how fast they're
        // going up (See Saw: their weight on the planks)
        public static void RealFeet(List<(uint, Vector3, float)> into)
        {
            into.Clear();
            foreach (var p in _proxies.Values)
            {
                if (p.Dummy || !p.HasTarget) continue;
                float age = Mathf.Clamp(Time.time - p.TargetAt, 0f, 0.15f);
                into.Add((p.NetId, p.Target + p.ClientVel * age, p.ClientVel.y));
            }
        }

        public static bool TryGetPosition(uint netId, out Vector3 pos)
        {
            pos = Vector3.zero;
            if (!_proxies.TryGetValue(netId, out var p) || p.Go == null) return false;
            try { pos = p.Body != null ? p.Body.position : p.Go.transform.position; return true; } catch { return false; }
        }

        // The ragdoll bones (Chest, Arm_L, Arm_R) have solid colliders on kinematic bodies that ride along with the
        // root. Kinematic = infinitely heavy: whatever they touch gets launched (the Rock'n'Roll ball "going crazy"
        // on first contact). Only the root capsule and the triggers stay.
        private static void DisableBoneColliders(GameObject go, Rigidbody root)
        {
            int n = 0;
            foreach (var col in go.GetComponentsInChildren<Collider>(true))
            {
                if (col.isTrigger) continue;
                var body = col.attachedRigidbody;
                if (root != null && body != null && body.Pointer == root.Pointer) continue;
                col.enabled = false;
                n++;
            }
            if (n > 0) MelonLogger.Msg($"[players]   disabled {n} ragdoll bone collider(s) on '{go.name}'");
        }

        public static void Despawn(uint netId)
        {
            if (!_proxies.TryGetValue(netId, out var p)) return;
            EndBoxHold(netId, "left");
            _proxies.Remove(netId);
            try { ServerMode.NetObjects?.UnspawnNetObject(new MPGNetID(netId), MPGNetObjectManager.UnspawnGameObjectPolicy.Destroy); }
            catch { }
            try { if (p.Go != null) UnityEngine.Object.Destroy(p.Go); } catch { }
            try { if (p.PusherGo != null) UnityEngine.Object.Destroy(p.PusherGo); } catch { }
            try { if (p.Fgcc != null) _copyByFgcc.Remove(p.Fgcc.Pointer); } catch { }
        }

        public static void Clear()
        {
            _holds.Clear();
            ClearBoxHolds();
            foreach (var id in new List<uint>(_proxies.Keys)) Despawn(id);
            _spinners.Clear();
            _spinnerScene = -1;
        }

        private static void FindSpinners()
        {
            // rescanned on every spawn: cheap, and never stale after a level change
            bool log = _spinnerScene != Time.frameCount / 600;
            _spinnerScene = Time.frameCount / 600;
            _spinners.Clear();
            try
            {
                foreach (var j in UnityEngine.Object.FindObjectsOfType<HingeJoint>())
                {
                    if (j == null) continue;
                    var rb = j.GetComponent<Rigidbody>();
                    if (rb == null || rb.isKinematic || IsProxy(rb.gameObject)) continue;
                    Vector3 axis = j.transform.TransformDirection(j.axis).normalized;
                    // Fall Mountain is a slope, so its turnstile axes lean up to ~40 degrees; seesaw axes are flat
                    bool vertical = Mathf.Abs(Vector3.Dot(axis, Vector3.up)) > 0.5f;
                    if (log)
                    {
                        string extra = "";
                        try
                        {
                            extra = $" drag={rb.angularDrag} maxAngVel={rb.maxAngularVelocity} motor={j.useMotor}" +
                                    (j.useMotor ? $"(v={j.motor.targetVelocity},f={j.motor.force},free={j.motor.freeSpin})" : "") +
                                    $" spring={j.useSpring} limits={j.useLimits}" +
                                    $" connected={(j.connectedBody == null ? "world" : j.connectedBody.name)}" +
                                    $" cols={rb.GetComponentsInChildren<Collider>(true).Length}" +
                                    $" scripts={string.Join(",", System.Linq.Enumerable.Select(rb.GetComponents<MonoBehaviour>(), m => m.GetIl2CppType().Name))}";
                        }
                        catch (Exception e) { extra = " (" + e.Message + ")"; }
                        MelonLogger.Msg($"[players] hinged '{rb.name}' mass={rb.mass} axis={axis}{extra} -> {(vertical ? "spinner (push by force)" : "left alone (seesaw etc.)")}");
                    }
                    if (!vertical) continue;
                    var cols = rb.GetComponentsInChildren<Collider>(true);
                    var arr = new Collider[cols.Length];
                    for (int i = 0; i < cols.Length; i++) arr[i] = cols[i];
                    _spinners.Add(new Spinner { Body = rb, Cols = arr });
                }
            }
            catch (Exception e) { MelonLogger.Warning("[players] spinner scan failed: " + e.Message); }
        }

        // what touches the world for this bean: a real player's pusher capsule when it has one, else its own colliders
        private static IEnumerable<Collider> PhysCols(Proxy p)
        {
            if (p.PusherCol != null) { yield return p.PusherCol; yield break; }
            if (p.Go == null) yield break;
            foreach (var c in p.Go.GetComponentsInChildren<Collider>(true)) yield return c;
        }

        private static void IgnoreSpinner(Proxy p, Spinner sp)
        {
            try
            {
                foreach (var pc in PhysCols(p))
                    foreach (var c in sp.Cols)
                        if (c != null && !c.isTrigger) Physics.IgnoreCollision(pc, c, true);
            }
            catch (Exception e) { MelonLogger.Warning("[players] ignore-collision failed: " + e.Message); }
        }

        private static void IgnorePair(Proxy a, Proxy b, bool ignore)
        {
            try
            {
                if (a.Go == null || b.Go == null) return;
                foreach (var ca in PhysCols(a))
                    foreach (var cb in PhysCols(b))
                        Physics.IgnoreCollision(ca, cb, ignore);
            }
            catch { }
        }

        private static void PushSpinners(Proxy p)
        {
            if (_spinners.Count == 0 || p.Desired.sqrMagnitude < 0.04f) return;
            Vector3 center = p.Target + Vector3.up * 0.7f;
            Vector3 dir = p.Desired.normalized;
            foreach (var sp in _spinners)
            {
                if (sp.Body == null) continue;
                foreach (var c in sp.Cols)
                {
                    if (c == null || c.isTrigger) continue;
                    Vector3 cp = c.ClosestPoint(center);
                    Vector3 to = cp - center; to.y = 0f;
                    if (to.sqrMagnitude > 1.2f * 1.2f) continue;               // not touching it
                    if (to.sqrMagnitude > 0.0001f && Vector3.Dot(to.normalized, dir) < 0.2f) continue;   // not pushing toward it
                    sp.Body.AddForceAtPosition(dir * PushForce * p.Desired.magnitude, cp, ForceMode.Force);
                    if (Time.realtimeSinceStartup - _lastPushLog > 1f)
                    {
                        _lastPushLog = Time.realtimeSinceStartup;
                        MelonLogger.Msg($"[players] netId {p.NetId} pushing '{sp.Body.name}' via '{c.name}' ({c.GetIl2CppType().Name}) " +
                                        $"dist={to.magnitude:F2} spin={sp.Body.angularVelocity.magnitude:F2} rad/s sleeping={sp.Body.IsSleeping()}");
                    }
                    break;
                }
            }
        }

        /// <summary>Is this collider/body part of a bean (a character, or a real player's pusher capsule)?</summary>
        public static bool IsBean(Component c)
        {
            if (c == null) return false;
            if (c.GetComponentInParent<FallGuysCharacterController>() != null) return true;
            foreach (var p in _proxies.Values) if (p.PusherGo != null && c.gameObject.Pointer == p.PusherGo.Pointer) return true;
            return false;
        }

        public static bool IsProxy(GameObject go)
        {
            if (go == null || _proxies.Count == 0) return false;
            var net = go.GetComponentInParent<MPGNetObject>();
            return net != null && _proxies.ContainsKey(net.netID_.m_NetworkID);
        }

        public static MPGNetObject NetObjectOf(uint netId) => _proxies.TryGetValue(netId, out var p) ? p.Net : null;

        /// <summary>Latest client-reported pose; applied in FixedUpdate so the move pushes physics objects.</summary>
        public static void SetTarget(uint netId, Vector3 pos, Quaternion rot, Vector3 vel, float stamp = -1f)
        {
            if (!_proxies.TryGetValue(netId, out var p)) return;
            p.TargetStamp = stamp;
            p.Target = pos;
            p.TargetRot = rot;
            p.ClientVel = vel;
            p.HasTarget = true;
            p.TargetAt = Time.time;
        }

        public static void SetDesiredMove(uint netId, Vector3 dir)
        {
            if (!_proxies.TryGetValue(netId, out var p)) return;
            dir.y = 0f;
            if (dir.sqrMagnitude > 1f) dir = dir.normalized;
            p.Desired = dir;
            if (dir.sqrMagnitude > 0.01f && Time.realtimeSinceStartup - p.LastMoveLog > 10f)
            {
                p.LastMoveLog = Time.realtimeSinceStartup;
                MelonLogger.Msg($"[players] netId {netId} stick {dir} (client vel {p.ClientVel})");
            }
        }

        // ---- the first update of the round, right at GO ----
        // The game's update sender (MPGNetMotorAgent.Update, every LateUpdate while the game is playing) only adds a
        // snapshot when the character's state changed, and sends when it has one and 1/15 s has gone by; failing that, it
        // sends anyway once 0.5 s has gone by. "Gone by" is Unity game time since its first update, which is at GO. For the
        // first 0.5 s it found nothing worth sending, so the first update of the round went out by the 0.5 s rule: every bot
        // and the player's copy in the same frame, stamped 0.91 s (the GO frame took 0.21 s, so the first update came late
        // too). Until then your game had nothing at all for them ("frozen, then they teleport"). From that first send on it
        // sends at 15 a second. So at GO: tell each one its last send was a second ago; its next update sends.
        private static bool _goKicked, _firstAfterGoLogged;
        public static void KickAtGo()
        {
            if (!Round.Running) { _goKicked = false; _firstAfterGoLogged = false; return; }
            if (_goKicked || Time.realtimeSinceStartup < Round.GoTime) return;
            _goKicked = true;
            int n = 0, failed = 0;
            float t = Time.time;
            foreach (var p in _proxies.Values)
            {
                if (p.Fgcc == null || p.Dummy) continue;
                try
                {
                    var st = p.Fgcc._netMotorAgentState;
                    if (st == null) continue;
                    st._isFirstUpdate = false;
                    st._timeOfLastSend = t - 1f;
                    n++;
                }
                catch (Exception e) { if (failed++ == 0) MelonLogger.Warning("[sim] GO: couldn't set a character's last-send time: " + e.Message); }
            }
            MelonLogger.Msg($"[sim] GO: {n} character(s) told their last update went out a second ago, so they send now instead of 0.5-0.9 s in");
        }

        /// <summary>Server-side teleport (respawn) of a player: move the copy right away.</summary>
        public static void Teleported(uint netId, Vector3 pos, Quaternion rot)
        {
            if (!_proxies.TryGetValue(netId, out var p)) return;
            p.Target = pos; p.TargetRot = rot;
            p.HoldPos = pos; p.HoldRot = rot; p.HoldSet = true;
            try
            {
                if (p.Body != null) { p.Body.position = pos; p.Body.velocity = Vector3.zero; }
                if (p.Go != null) p.Go.transform.SetPositionAndRotation(pos, rot);
                // a simulated dummy: tell your game to jump straight there instead of sliding across the map
                if (p.Sim && p.Fgcc != null && p.Fgcc._netMotorAgentState != null) p.Fgcc._netMotorAgentState.SnapNextSnapshotOnReceipt = true;
            }
            catch { }
        }

        // ---- push diagnostics: every second, each loose heavy object near a player ----
        private static float _nextPushDiag;
        private static readonly Dictionary<IntPtr, Vector3> _lastDiagPos = new Dictionary<IntPtr, Vector3>();
        private static void PushDiagnostics()
        {
            if (Time.realtimeSinceStartup < _nextPushDiag || _proxies.Count == 0) return;
            _nextPushDiag = Time.realtimeSinceStartup + 1f;
            try
            {
                foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
                {
                    if (rb == null || rb.isKinematic || IsProxy(rb.gameObject) || rb.mass < 20f) continue;
                    foreach (var p in _proxies.Values)
                    {
                        if (p.Dummy || p.Body == null) continue;
                        float d = Vector3.Distance(p.Body.position, rb.position);
                        float dc = Vector3.Distance(p.Target, rb.position);
                        if (dc > 8f) continue;
                        _lastDiagPos.TryGetValue(rb.Pointer, out var last);
                        float moved = last == Vector3.zero ? 0f : Vector3.Distance(last, rb.position);
                        _lastDiagPos[rb.Pointer] = rb.position;
                        MelonLogger.Msg($"[push] '{rb.name}' mass={rb.mass:0} vel={rb.velocity.magnitude:0.0} moved={moved:0.00}m/s sleeping={rb.IsSleeping()} | " +
                                        $"copy {d:0.0}m away vel={p.Body.velocity.magnitude:0.0}, client {dc:0.0}m away vel={p.ClientVel.magnitude:0.0} " +
                                        $"copy-client gap={Vector3.Distance(p.Body.position, p.Target):0.00}m stick={p.Desired.magnitude:0.0}");
                    }
                }
            }
            catch { }
        }

        private static uint _flungStep;
        public static void FixedUpdate()
        {
            _flungStep++;
            PushDiagnostics();
            TickClientOwned();
            try { TickPendingCarries(); } catch (Exception e) { MelonLogger.Warning("[carry] pending: " + e.Message); }
            try { TickHolds(); } catch (Exception e) { MelonLogger.Warning("[players] holds: " + e.Message); }
            try { TickBoxHolds(); } catch (Exception e) { MelonLogger.Warning("[wallguys] box holds: " + e.Message); }
            SimDiagnostics();
            try { Bots.FixedUpdate(); } catch (Exception e) { MelonLogger.Warning("[bots] " + e.Message); }
            foreach (var p in _proxies.Values)
            {
                if (p.Mirror) { try { GuardBones(p); } catch { } }
                if (p.Pusher != null)
                {
                    try { FollowPusher(p); } catch { }
                    if (Time.time >= p.NextSeparate) { p.NextSeparate = Time.time + 1f; try { Separate(p); } catch (Exception e) { MelonLogger.Warning("[players] separate: " + e.Message); } }
                }
                // (big lobbies: every other step, half of them each step; a fling is still caught within 1/30 s)
                if (!ServerPerf.Big || ((p.NetId + _flungStep) & 1) == 0) { try { CatchFlung(p); } catch { } }
                if (p.Sim)
                {
                    // Before GO the character still simulates here (slides down slopes, gets nudged), but nothing is
                    // sent to your game until the round plays: at GO every bot jumped to wherever it had drifted. Keep
                    // them exactly where your game shows them until then.
                    // (let go a tenth of a second before GO: your game shows other beans a little behind, so the bots looked
                    // like they started late, walking a moment before they ran)
                    if (p.HoldSet && p.Body != null && !Survey.Playing && !(Round.Running && Time.realtimeSinceStartup >= Round.GoTime - Bots.EarlyGo))
                    {
                        try
                        {
                            p.Body.velocity = Vector3.zero; p.Body.angularVelocity = Vector3.zero;
                            p.Body.position = p.HoldPos; p.Body.rotation = p.HoldRot;
                        }
                        catch { }
                        continue;
                    }
                    // the character runs itself; only a drag (you holding it) is still done here, see OnGrabTask
                    try
                    {
                        if (p.Body != null && p.HeldBy != 0 && _proxies.TryGetValue(p.HeldBy, out var g) && g.HasTarget)
                        {
                            Quaternion yaw = Quaternion.Euler(0f, g.TargetRot.eulerAngles.y, 0f);
                            Vector3 d = g.Target + yaw * p.HoldOffset - p.Body.position;
                            if (d.sqrMagnitude > 9f) { p.HeldBy = 0; IgnorePair(g, p, false); }
                            else
                            {
                                Vector3 v = g.ClientVel + d / (Math.Max(Time.fixedDeltaTime, 0.005f) * 4f);
                                v.y = p.Body.velocity.y;                 // keep its own gravity / jumps
                                if (v.sqrMagnitude > 20f * 20f) v = v.normalized * 20f;
                                p.Body.velocity = v;
                            }
                        }
                        else if (p.HeldBy != 0) p.HeldBy = 0;
                    }
                    catch { }
                    continue;
                }
                if (p.Dummy)
                {
                    // stay on your feet: shoves move a dummy, they don't tip it over
                    try
                    {
                        if (p.Body != null && p.HeldBy != 0)
                        {
                            if (_proxies.TryGetValue(p.HeldBy, out var g) && g.HasTarget)
                            {
                                Quaternion yaw = Quaternion.Euler(0f, g.TargetRot.eulerAngles.y, 0f);
                                Vector3 want = g.Target + yaw * p.HoldOffset;
                                Vector3 d = want - p.Body.position;
                                if (d.sqrMagnitude > 9f) { p.HeldBy = 0; IgnorePair(g, p, false); }   // pulled apart (wall, fall): drop it
                                else
                                {
                                    float dt = Math.Max(Time.fixedDeltaTime, 0.005f);
                                    Vector3 v = g.ClientVel + d / (dt * 4f);
                                    if (v.sqrMagnitude > 20f * 20f) v = v.normalized * 20f;
                                    p.Body.velocity = v;
                                }
                            }
                            else p.HeldBy = 0;
                        }
                        if (p.Body != null)
                        {
                            Vector3 fwd = p.Body.rotation * Vector3.forward; fwd.y = 0f;
                            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
                            var up = Quaternion.LookRotation(fwd.normalized, Vector3.up);
                            if (Quaternion.Angle(up, p.Body.rotation) > 1f) p.Body.MoveRotation(up);
                            p.Body.angularVelocity = Vector3.zero;
                        }
                    }
                    catch { }
                    continue;
                }
                if (!p.HasTarget || p.Go == null) continue;
                if (p.Pusher != null && p.SteeredAt >= Time.fixedTime - 0.1f)
                {
                    try { PushSpinners(p); } catch { }
                    continue;                        // steered right after its character code instead (CopySteerPatch)
                }
                try
                {
                    if (p.Body != null && !p.Body.isKinematic)
                    {
                        // The client reports its pose ~10 times a second. Aim at where it is NOW (last pose moved on by its
                        // velocity), not where it was: chasing the stale pose while keeping the stale velocity overshot,
                        // and with the character code also running on a mirror the two fought (positions jumping back
                        // and forth, a copy flung 500 m off the map).
                        float age = Mathf.Clamp(Time.time - p.TargetAt, 0f, 0.15f);
                        Vector3 aim = p.Target + p.ClientVel * age;
                        Vector3 delta = aim - p.Body.position;
                        if (delta.sqrMagnitude > 25f)
                        {
                            // a big jump (respawn, first update) is a teleport
                            p.Body.position = aim;
                            p.Body.velocity = Vector3.zero;
                            // the other players' games jump straight there too, instead of sliding across the map
                            if (p.Mirror && p.Fgcc != null && p.Fgcc._netMotorAgentState != null) p.Fgcc._netMotorAgentState.SnapNextSnapshotOnReceipt = true;
                        }
                        else if (p.Mirror && delta.sqrMagnitude > 0.5f * 0.5f)
                        {
                            // a mirror's character code pushes the body its own way: past half a metre, put it back
                            p.Body.position = aim;
                            p.Body.velocity = p.ClientVel;
                        }
                        else
                        {
                            // Follow the client tightly: its own velocity plus a correction toward its reported position.
                            // Your game simulates pushed objects (the Rock'n'Roll ball) itself and the server's copy is
                            // corrected toward ours, so the server push has to match the client's speed, not lag behind.
                            // (Turnstiles don't collide with this copy at all, see spinners, so no need to go soft.)
                            float dt = Math.Max(Time.fixedDeltaTime, 0.005f);
                            Vector3 want = p.ClientVel + delta / (dt * 3f);
                            if (want.sqrMagnitude > 25f * 25f) want = want.normalized * 25f;
                            p.Body.velocity = want;
                        }
                        p.Body.MoveRotation(p.TargetRot);
                        PushSpinners(p);
                    }
                    else p.Go.transform.SetPositionAndRotation(p.Target, p.TargetRot);
                }
                catch { }
            }
        }

        // ---- carrying (Egg Scramble, Ball Hogs), read from the client's carry task ----
        // The client picks the object up itself (client mod: Carry.cs) and puts its net id in the carry task. Here the
        // server's copy of that object is handed to the server copy of the player, so it travels with them, ends up
        // in the nest (the level's own score zones count it) and everyone else sees it carried.
        private static readonly HashSet<ulong> _refusedLog = new HashSet<ulong>();
        public static void OnCarryTask(uint netId, uint target)
        {
            if (!_proxies.TryGetValue(netId, out var p) || target == p.Carrying) return;
            var fg = p.Go == null ? null : p.Go.GetComponent<FallGuysCharacterController>();
            if (p.Carrying != 0)
            {
                var old = CarryObjectOf(p.Carrying);
                p.PendingCarry = 0;
                if (old != null && fg != null && old.IsBeingCarried && old.CarriedByCharacter != null && old.CarriedByCharacter.Pointer == fg.Pointer)
                {
                    // what the client's own drop uses: the carrier's velocity at the moment of letting go
                    Vector3 impulse = p.ClientVel;
                    try { old.OnStopCarry(fg, impulse, false); } catch (Exception e) { MelonLogger.Warning("[carry] drop failed: " + e.Message); }
                    MelonLogger.Msg($"[carry] netId {netId} dropped '{old.name}' at {old.transform.position} with impulse {impulse} ({impulse.magnitude:0.0} m/s)");
                    MelonCoroutines.Start(WatchDrop(old, p));
                }
                if (p.Owner != null) _dropper[p.Carrying] = new Dropper { Conn = p.Owner.Pointer, At = Time.realtimeSinceStartup };
                p.Carrying = 0;
            }
            if (target == 0 || fg == null) return;
            var co = CarryObjectOf(target);
            if (co == null) { MelonLogger.Msg($"[carry] netId {netId} wants to carry netId {target}, which isn't a carry object here"); return; }
            if (co.IsBeingCarried)
            {
                // someone else has it (a bot, another player): their screen showed it loose. Tell them again who has it,
                // so their game lets go of it (CarrySync), and say so once, not every message
                CarrySync.Resend(target);
                if (_refusedLog.Add(((ulong)netId << 32) | target)) MelonLogger.Msg($"[carry] netId {netId} went for '{co.name}', which someone else is carrying: told them to let go");
                return;
            }
            if (_clientOwned.TryGetValue(target, out var owned)) { _clientOwned.Remove(target); if (owned.Rb != null) owned.Rb.isKinematic = owned.WasKinematic; }
            // a real player's server copy runs the character code: let its OWN carry state pick it up (CopyCarryState),
            // so its motor state says "carrying" and the other players' games play the carry pose (arms round the egg)
            // the way they do for bots. Before, we attached the egg to the copy directly: the copy's carry state stayed
            // "not carrying", and on the others' screens the player held their arms out with the egg floating (30 Oct).
            if (p.Mirror && p.Fgcc != null && MirrorCarry)
            {
                p.PendingCarry = target; p.PendingAt = Time.realtimeSinceStartup; p.Carrying = target;
                MelonLogger.Msg($"[carry] netId {netId} picks up '{co.name}' (through its carry state)");
                return;
            }
            try { co.OnStartCarry(fg); p.Carrying = target; MelonLogger.Msg($"[carry] netId {netId} picked up '{co.name}'"); }
            catch (Exception e) { MelonLogger.Warning("[carry] pick-up failed: " + e.Message); }
        }

        public static readonly bool MirrorCarry = Mod.ArgValue("-fgmirrorcarry") != "0";
        private static int _carryStateLogs;

        /// <summary>CopyCarryState: what (if anything) this server copy should be picking up right now.</summary>
        internal static bool PendingCarryFor(FallGuysCharacterController ch, out uint target, out float since, out uint netId)
        {
            target = 0; since = 0f; netId = 0;
            if (ch == null) return false;
            foreach (var p in _proxies.Values)
            {
                if (!p.Mirror || p.Fgcc == null || p.PendingCarry == 0 || p.Fgcc.Pointer != ch.Pointer) continue;
                target = p.PendingCarry; since = p.PendingAt; netId = p.NetId;
                return true;
            }
            return false;
        }

        internal static void CarryPendingDone(uint netId, uint target, string how, CarryObject co, FallGuysCharacterController ch)
        {
            if (!_proxies.TryGetValue(netId, out var p) || p.PendingCarry != target) return;
            p.PendingCarry = 0;
            if (how == "refused") { if (p.Carrying == target) p.Carrying = 0; CarrySync.Resend(target); }
            if (how == "fallback") { try { co.OnStartCarry(ch); } catch (Exception e) { MelonLogger.Warning("[carry] pick-up failed: " + e.Message); } }
            if (_carryStateLogs++ < 20) MelonLogger.Msg($"[carry] netId {netId} '{co?.name}': {how}");
        }

        internal static CarryObject CarryObjectById(uint id) => CarryObjectOf(id);
        internal static void SetCarrying(uint netId, uint obj) { if (_proxies.TryGetValue(netId, out var p)) p.Carrying = obj; }

        // A pick-up through the copy's carry state that hasn't happened in 0.4 s (its carry state wasn't idle: diving,
        // ragdoll, still in an old carry...): do it the old way, or tell the player someone else has it. Before this,
        // 6 of 13 pick-ups in one round never happened on the server (30 Oct): he held the egg on his screen, empty
        // handed on everyone else's.
        private static void TickPendingCarries()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var p in _proxies.Values)
            {
                if (p.PendingCarry == 0 || now - p.PendingAt < 0.4f) continue;
                uint target = p.PendingCarry;
                var co = CarryObjectOf(target);
                var fg = p.Fgcc;
                if (co == null || fg == null) { p.PendingCarry = 0; continue; }
                if (co.IsBeingCarried)
                {
                    bool ours = co.CarriedByCharacter != null && co.CarriedByCharacter.Pointer == fg.Pointer;
                    CarryPendingDone(p.NetId, target, ours ? "picked up" : "refused", co, fg);
                }
                else CarryPendingDone(p.NetId, target, "fallback", co, fg);
            }
        }

        /// <summary>Picked up: no longer a client's to simulate (its body stays as the carry left it).</summary>
        internal static void ForgetClientOwned(uint id) { if (id != 0) _clientOwned.Remove(id); }

        // where the dropped object goes in the next second, and whether the dropper's body touches it again
        private static System.Collections.IEnumerator WatchDrop(CarryObject co, Proxy p)
        {
            float start = Time.realtimeSinceStartup;
            foreach (float at in new[] { 0.1f, 0.3f, 0.6f, 1.0f })
            {
                while (Time.realtimeSinceStartup - start < at) yield return null;
                try
                {
                    if (co == null) yield break;
                    var rb = co.GetComponent<Rigidbody>() ?? co.GetComponentInParent<Rigidbody>();
                    float d = p.Body != null ? Vector3.Distance(p.Body.position, co.transform.position) : -1f;
                    MelonLogger.Msg($"[carry]   +{at:0.0}s '{co.name}' at {co.transform.position} vel={(rb == null ? 0f : rb.velocity.magnitude):0.0} " +
                                    $"kin={(rb == null ? "?" : rb.isKinematic.ToString())} mass={(rb == null ? 0f : rb.mass):0.0} carried={co.IsBeingCarried} | " +
                                    $"thrower {d:0.0}m away, vel={(p.Body == null ? 0f : p.Body.velocity.magnitude):0.0} (client {p.ClientVel.magnitude:0.0})");
                }
                catch { yield break; }
            }
        }

        // ---- carry objects a client is simulating itself (client mod: LocalObjects.cs) ----
        private class ClientOwned { public Rigidbody Rb; public bool WasKinematic; public float Last; public Vector3 Vel, AngVel; public IntPtr Owner; public uint OwnerNet; public float ToldAt = -10f; }
        private static readonly Dictionary<uint, ClientOwned> _clientOwned = new Dictionary<uint, ClientOwned>();

        /// <summary>GMT_CLIENT_OBJECT_TRANSFORM: a client reports where its own simulation has an object (only carry
        /// objects are accepted). The server's copy is held there (kinematic) until the reports stop.</summary>
        // One player's game at a time moves a loose object. Two players next to the same egg both simulated it on their
        // own screens and the server took both their positions in turn (30 Oct: you saw a hammer knock it into the
        // basket, your friend saw it somewhere else and ran the other way). The first one to report it keeps it until
        // they stop reporting; the other is told to hand it back (mod instruction 204) and follows the server like
        // everyone else.
        public const byte ModReleaseObject = 204;
        private struct Dropper { public IntPtr Conn; public float At; }
        private static readonly Dictionary<uint, Dropper> _dropper = new Dictionary<uint, Dropper>();
        private static int _ownLogs;
        private static uint BeanOf(GameConnection conn)
        {
            if (conn == null) return 0;
            foreach (var p in _proxies.Values) if (p.Owner != null && p.Owner.Pointer == conn.Pointer) return p.NetId;
            return 0;
        }

        public static void OnClientObjectTransform(GameMessageBase msg, GameConnection from = null)
        {
            try
            {
                var m = msg.TryCast<Il2CppFG.Common.GameMessageClientObjectTransform>();
                if (m == null) return;
                uint id = m.m_netObjectID.m_NetworkID;
                var co = CarryObjectOf(id);
                if (co == null || co.IsBeingCarried || PendingCarryOf(id)) return;     // (being picked up: not the client's to move)
                var rb = co.GetComponent<Rigidbody>() ?? co.GetComponentInParent<Rigidbody>();
                if (rb == null) return;
                IntPtr who = from == null ? IntPtr.Zero : from.Pointer;
                bool thrower = who != IntPtr.Zero && _dropper.TryGetValue(id, out var dr) && dr.Conn == who && Time.realtimeSinceStartup - dr.At < 2f;
                if (_clientOwned.TryGetValue(id, out var cur) && cur.Owner != IntPtr.Zero && who != IntPtr.Zero && cur.Owner != who && !thrower)
                {
                    float t = Time.realtimeSinceStartup;
                    if (t - cur.Last < 0.3f)
                    {
                        if (t - cur.ToldAt > 0.5f)
                        {
                            cur.ToldAt = t;
                            ServerMode.SendModInstruction(ModReleaseObject, (int)id, cur.OwnerNet);
                            if (_ownLogs++ < 20) MelonLogger.Msg($"[local] two games moving '{co.name}': bean {cur.OwnerNet} keeps it, the other hands it back");
                        }
                        return;
                    }
                    cur.Owner = who; cur.OwnerNet = BeanOf(from);                  // the old one went quiet: yours now
                }
                else if (cur != null && thrower && cur.Owner != who) { cur.Owner = who; cur.OwnerNet = BeanOf(from); }   // you just threw it: yours
                if (!_clientOwned.TryGetValue(id, out var c))
                {
                    c = new ClientOwned { Rb = rb, WasKinematic = rb.isKinematic, Owner = who, OwnerNet = BeanOf(from) };
                    _clientOwned[id] = c;
                    rb.isKinematic = true;
                    MelonLogger.Msg($"[local] a client is simulating '{co.name}'");
                }
                rb.position = m.m_position;
                rb.rotation = m.m_rotation;
                co.transform.SetPositionAndRotation(m.m_position, m.m_rotation);
                c.Vel = m.m_velocity; c.AngVel = m.m_angularVelocity;
                c.Last = Time.realtimeSinceStartup;
            }
            catch (Exception e) { MelonLogger.Warning("[local] object transform failed: " + e.Message); }
        }

        /// <summary>A server-run bot is picking this object up: the server's physics owns it again.</summary>
        public static void ReleaseClientOwned(uint netId)
        {
            if (!_clientOwned.TryGetValue(netId, out var c)) return;
            _clientOwned.Remove(netId);
            if (c.Rb != null && !CarriedNow(netId)) c.Rb.isKinematic = c.WasKinematic;
        }

        // in someone's arms: its body must stay kinematic (the carry keeps it there). Handing a client-simulated egg
        // "back to server physics" put a CARRIED egg on gravity (30 Oct): it fell through the floor out of the
        // player's arms and Egg Scramble put it back in the middle, so his drop came back to where it started.
        private static bool CarriedNow(uint netId)
        {
            try { var co = CarryObjectOf(netId); return co != null && co.IsBeingCarried; } catch { return false; }
        }

        private static bool PendingCarryOf(uint netId)
        {
            foreach (var p in _proxies.Values) if (p.PendingCarry == netId) return true;
            return false;
        }

        private static void TickClientOwned()
        {
            if (_clientOwned.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            foreach (var kv in new List<KeyValuePair<uint, ClientOwned>>(_clientOwned))
            {
                var c = kv.Value;
                if (c.Rb == null) { _clientOwned.Remove(kv.Key); continue; }
                if (now - c.Last < 0.3f && !CarriedNow(kv.Key)) continue;
                _clientOwned.Remove(kv.Key);
                if (CarriedNow(kv.Key)) continue;                        // picked up meanwhile: the carry owns it now
                c.Rb.isKinematic = c.WasKinematic;
                if (!c.Rb.isKinematic) { c.Rb.velocity = c.Vel; c.Rb.angularVelocity = c.AngVel; c.Rb.WakeUp(); }
                MelonLogger.Msg($"[local] '{c.Rb.name}' back to server physics at {c.Rb.position}, {c.Vel.magnitude:0.0} m/s");
            }
        }

        private static CarryObject CarryObjectOf(uint netId)
        {
            try
            {
                var net = ServerMode.NetObjects?.pGetNetObject(new MPGNetID(netId));
                if (net == null) return null;
                return net.GetComponentInChildren<CarryObject>(true) ?? net.GetComponentInParent<CarryObject>();
            }
            catch { return null; }
        }

        // ---- a real player holding someone (another player or a bot) ----
        // Being held is something the server used to push to your game; nobody did that for a player's grab, so
        // grabbing another player looked like holding your hands out on them (8-player test, 29 Oct), and you
        // couldn't knock an egg out of anyone's arms. Now, the same as a bot's hold (BotGrab.cs):
        //   held player: 201 ten times a second (slowed and pulled along), 202 when the hold ends (shove, egg drops)
        //   held bot:    the server runs it, so its own carry is "tussled" here and the egg flies the game's way
        private class PHold { public uint Target; public float Since, NextSend; public bool ToBot; }
        private static readonly Dictionary<uint, PHold> _holds = new Dictionary<uint, PHold>();
        private static int _holdLogs;

        private static void TickHolds()
        {
            if (_holds.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            List<uint> drop = null;
            foreach (var kv in _holds)
            {
                var h = kv.Value;
                if (!_proxies.TryGetValue(kv.Key, out var g) || !_proxies.TryGetValue(h.Target, out var t) || !g.HasTarget)
                { if (drop == null) drop = new List<uint>(); drop.Add(kv.Key); continue; }
                Vector3 tp = t.Body != null ? t.Body.position : (t.HasTarget ? t.Target : g.Target);
                Vector3 d = tp - g.Target; d.y = 0f;
                if (d.sqrMagnitude > 3.5f * 3.5f) { if (drop == null) drop = new List<uint>(); drop.Add(kv.Key); continue; }   // pulled apart: no shove
                if (h.ToBot || now < h.NextSend) continue;
                h.NextSend = now + 0.1f;
                ServerMode.SendModInstruction(BotGrabConfirmPatch.ModHeld, (int)h.Target, g.Target.x, g.Target.z);
            }
            if (drop != null) foreach (var k in drop) _holds.Remove(k);
        }

        /// <summary>Is this bean (a player, or a bot) holding that one right now?</summary>
        public static bool IsHoldingNow(uint grabber, uint target)
        {
            if (_holds.TryGetValue(grabber, out var h) && h.Target == target) return true;
            return BotGrabConfirmPatch.BotHolding(grabber, target);
        }

        private static void EndHold(uint grabber)
        {
            if (!_holds.TryGetValue(grabber, out var h)) return;
            _holds.Remove(grabber);
            float held = Time.realtimeSinceStartup - h.Since;
            if (held < 0.5f) return;                                             // a brush, not a hold
            // two beans holding each other (a "hug", a thing in the real game): letting go doesn't shove (30 Oct)
            if (IsHoldingNow(h.Target, grabber))
            {
                if (_holdLogs++ < 30) MelonLogger.Msg($"[players] {grabber} lets go of {h.Target}, who's holding them back (hug): no shove");
                return;
            }
            if (!_proxies.TryGetValue(grabber, out var g) || !_proxies.TryGetValue(h.Target, out var t)) return;
            Vector3 tp = t.Body != null ? t.Body.position : t.Target;
            Vector3 dir = tp - g.Target; dir.y = 0f;
            dir = dir.sqrMagnitude > 0.01f ? dir.normalized : (g.TargetRot * Vector3.forward);
            if (!h.ToBot)
            {
                ServerMode.SendModInstruction(BotGrabConfirmPatch.ModTussle, (int)h.Target, dir.x, dir.z);
                if (_holdLogs++ < 30) MelonLogger.Msg($"[players] player {grabber} shoves player {h.Target} after a {held:0.0} s hold (tussle)");
                return;
            }
            // a bot: knock what it carries out of its arms (the game's own tussle drop), and shove it
            bool dropped = false;
            try
            {
                var fg = t.Fgcc ?? t.Go?.GetComponent<FallGuysCharacterController>();
                var agent = fg == null ? null : (fg.GetComponentInChildren<MotorAgent>() ?? fg.GetComponentInParent<MotorAgent>());
                if (agent != null)
                    foreach (var f in agent.MotorFunctions)
                    {
                        var carry = f?.TryCast<MotorFunctionCarry>();
                        if (carry == null) continue;
                        if (carry.CarryObject != null)
                        {
                            dropped = true;
                            if (t.Sim) carry.Tussled = true;                       // its character code drops it the game's way
                            else carry.CarryObject.OnStopCarry(fg, dir * 5f + Vector3.up * 3f, false);   // a puppet: drop it directly
                        }
                        break;
                    }
            }
            catch (Exception e) { MelonLogger.Warning("[players] tussle on bot failed: " + e.Message); }
            try { if (t.Body != null) t.Body.velocity += dir * 5f + Vector3.up * 2.5f; } catch { }
            if (_holdLogs++ < 30) MelonLogger.Msg($"[players] player {grabber} shoves bot {h.Target} after a {held:0.0} s hold{(dropped ? ", egg knocked loose" : "")}");
        }

        // ---- grabs, read from the client's motor tasks ----
        public static void OnGrabTask(uint netId, uint targetId)
        {
            if (!_proxies.TryGetValue(netId, out var p)) return;
            if (targetId == p.LastGrabTarget) return;             // grab held over several snapshots: handle once
            EndBoxHold(netId, targetId == 0 ? "released" : "grabbed something else");   // (Wall Guys box, BoxGrab.cs)
            // let go of a dummy we were dragging
            if (p.LastGrabTarget != 0 && _proxies.TryGetValue(p.LastGrabTarget, out var was) && was.Dummy && was.HeldBy == netId)
            {
                was.HeldBy = 0;
                IgnorePair(p, was, false);
                float moved = 0f;
                try { moved = Vector3.Distance(was.HoldStart, was.Body.position); } catch { }
                MelonLogger.Msg($"[players] netId {netId} let go of dummy {was.NetId} after {Time.realtimeSinceStartup - was.HoldTime:F2} s, dragged {moved:F2} m");
            }
            EndHold(netId);
            p.LastGrabTarget = targetId;
            if (targetId == 0) return;
            if (targetId != netId && _proxies.TryGetValue(targetId, out var held))
                _holds[netId] = new PHold { Target = targetId, Since = Time.realtimeSinceStartup, ToBot = held.Dummy };

            // grabbed a dummy: the server owns its position, so the server has to drag it along
            if (_proxies.TryGetValue(targetId, out var dummy) && dummy.Dummy && dummy.Body != null)
            {
                Quaternion yaw = Quaternion.Euler(0f, p.TargetRot.eulerAngles.y, 0f);
                Vector3 off = Quaternion.Inverse(yaw) * (dummy.Body.position - p.Target);
                off.y = Mathf.Clamp(off.y, -0.5f, 0.5f);
                if (off.magnitude < 0.8f) off = off.normalized * 0.8f;
                if (off.magnitude > 1.6f) off = off.normalized * 1.6f;
                dummy.HeldBy = netId;
                dummy.HoldOffset = off;
                dummy.HoldStart = dummy.Body.position;
                dummy.HoldTime = Time.realtimeSinceStartup;
                if (!_loggedGrabData)
                {
                    _loggedGrabData = true;
                    try
                    {
                        var data = p.Go.GetComponent<FallGuysCharacterController>()?._data;
                        if (data != null)
                            MelonLogger.Msg($"[players] grab tuning: breakTime={data.playerGrabBreakTime} jumpInfluence={data.playerGrabBreakTimeJumpInfluence} " +
                                            $"grabbingMaxSpeed={data.grabbingMaxSpeed} offset={data.playerGrabOffset} grabberMaxForce={data.playerGrabberMaxForce}");
                    }
                    catch (Exception e) { MelonLogger.Msg("[players] grab tuning unreadable: " + e.Message); }
                }
                IgnorePair(p, dummy, true);          // don't let the grabber's own body shove what it carries
                MelonLogger.Msg($"[players] netId {netId} is dragging dummy {targetId} (offset {off})");
                return;
            }

            MPGNetObject target = null;
            try { target = ServerMode.NetObjects?.pGetNetObject(new MPGNetID(targetId)); } catch { }
            string what = target == null ? "?" : target.gameObject.name;
            if (target != null && IsDraggableBox(target.gameObject)) { StartBoxHold(p, target, targetId); return; }
            MelonLogger.Msg($"[players] netId {netId} grabbed netId {targetId} ('{what}')");
            if (target == null) return;

            // the crown (and anything else that qualifies you by being grabbed)
            var g2q = target.GetComponentInChildren<COMMON_GrabToQualify>(true) ?? target.GetComponentInParent<COMMON_GrabToQualify>();
            if (g2q != null && p.Net != null)
            {
                MelonLogger.Msg($"[players] netId {netId} grabbed '{g2q.gameObject.name}' -> objective");
                try { g2q.OnGrabbed(p.Net); } catch (Exception e) { MelonLogger.Warning("[players] OnGrabbed failed: " + e.Message); }
                try { g2q.ObjectiveSatisfied(p.Net); } catch (Exception e) { MelonLogger.Warning("[players] ObjectiveSatisfied failed: " + e.Message); }
            }
        }
    }

    // Our server copies of players are half-initialised characters (no motor, no controller update), and
    // FallGuysCharacterController.IgnoreCollisions dereferences something only a live character sets up. CarryObject's
    // drop calls it, crashed half-way, and the egg was never released or thrown. For a server copy we do the same job
    // directly: (un)ignore collisions between all of its colliders and the given one.
    [HarmonyPatch(typeof(FallGuysCharacterController), "IgnoreCollisions")]
    public static class ProxyIgnoreCollisionsPatch
    {
        public static bool Prefix(FallGuysCharacterController __instance, Collider collider, bool shouldIgnore)
        {
            try
            {
                if (!ServerMode.Active || __instance == null || !Players.IsProxy(__instance.gameObject) || Players.IsSimDummy(__instance.gameObject)) return true;
                if (collider != null)
                    foreach (var c in __instance.GetComponentsInChildren<Collider>(true))
                        if (c != null && c.enabled) Physics.IgnoreCollision(c, collider, shouldIgnore);
            }
            catch { }
            return false;
        }
    }
    // A dummy run by the real character code checks every nearby character to see if it's grabbing it
    // (MotorFunctionBeingGrabbed.CalculateGrabForce). The server copy of YOU is a puppet with its motor switched off, so
    // that check crashed on it every frame, and the crash cut the dummy's whole motor update short while you were near
    // (so no stumbling or falling when you ran into it). Puppets don't pull with real grab forces: skip them, the drag
    // is done in Players.FixedUpdate instead.
    [HarmonyPatch(typeof(MotorFunctionBeingGrabbed), "CalculateGrabForce")]
    public static class PuppetGrabForcePatch
    {
        private static int _skipped;
        public static bool Prefix(FallGuysCharacterController otherCharacter, ref Vector3 __result)
        {
            try
            {
                if (!ServerMode.Active || otherCharacter == null) return true;
                if (!Players.IsProxy(otherCharacter.gameObject) || Players.IsSimDummy(otherCharacter.gameObject)) return true;
                __result = Vector3.zero;
                if (_skipped++ == 0) MelonLogger.Msg("[sim] skipping grab-force checks against server puppets (your server copy)");
                return false;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(FallGuysCharacterController), "FixedUpdate")]
    public static class CopySteerPatch
    {
        public static void Postfix(FallGuysCharacterController __instance)
        {
            try { Players.AfterCharacterFixedUpdate(__instance); } catch { }
        }
    }

    // A real player's server copy picking up through its own carry state (see OnCarryTask). The state's own checks
    // (the copy's pick-up trigger, which the server's copies don't fill, like the grab triggers) would say no; the
    // player's game already decided, so when we're waiting on a pick-up, send the state on to "carrying" (the value
    // MotorFunctionCarryStateInactive.UpdateState returns for it, field +0x74, IDA). Its Begin attaches the object,
    // sets the carry pose, and the motor state the others get says carrying. If that hasn't happened within half a
    // second, attach it the old way.
    [HarmonyPatch(typeof(MotorFunctionCarryStateInactive), "UpdateState")]
    public static class CopyCarryState
    {
        public static void Postfix(MotorFunctionCarryStateInactive __instance, ref int __result)
        {
            if (!ServerMode.Active) return;
            try
            {
                var fn = __instance._motorFunction?.TryCast<MotorFunctionCarry>();
                var ch = fn?.MotorAgent?.Character;
                if (ch == null || !Players.PendingCarryFor(ch, out uint target, out float since, out uint netId)) return;
                var co = Players.CarryObjectById(target);
                if (co == null) { Players.CarryPendingDone(netId, target, "gone", null, ch); return; }
                if (co.IsBeingCarried)
                {
                    bool ours = co.CarriedByCharacter != null && co.CarriedByCharacter.Pointer == ch.Pointer;
                    Players.CarryPendingDone(netId, target, ours ? "picked up by its carry state" : "refused", co, ch);
                    return;
                }
                if (Time.realtimeSinceStartup - since > 0.5f) { Players.CarryPendingDone(netId, target, "fallback", co, ch); return; }
                // the carry state picks up whatever its task points at; the copy's task can still hold an older target
                // (30 Oct: asked for egg 20026, picked up 20016), so point it at this one first
                try
                {
                    var task = __instance._carryTask;
                    var net = co.GetComponent<MPGNetObject>() ?? co.GetComponentInParent<MPGNetObject>();
                    if (task != null && net != null)
                    {
                        if (task.carryTarget == null) task.carryTarget = new CarryTarget();
                        task.carryTarget._carryObjectMPGNetID = net.netID_;
                    }
                }
                catch { }
                int carryState = System.Runtime.InteropServices.Marshal.ReadInt32(__instance.Pointer + 0x74);
                __result = carryState;
            }
            catch (Exception e) { MelonLogger.Warning("[carry] copy carry state: " + e.Message); }
        }
    }

    // The carry state's Begin attaches the object with its own copy of OnStartCarry's code (inlined: our patch on
    // CarryObject.OnStartCarry doesn't see it), so tell the clients who carries what from here too, and stop waiting.
    [HarmonyPatch(typeof(MotorFunctionCarryStateCarry), "Begin")]
    public static class CopyCarryStateBegin
    {
        public static void Postfix(MotorFunctionCarryStateCarry __instance)
        {
            if (!ServerMode.Active) return;
            try
            {
                var co = __instance.CarryObject;
                var ch = __instance._motorFunction?.MotorAgent?.Character;
                if (co == null || ch == null || !co.IsBeingCarried) return;
                CarrySync.Started(co, ch);
                Players.ForgetClientOwned(CarrySync.NetIdOf(co));
                if (Players.PendingCarryFor(ch, out uint target, out _, out uint netId))
                {
                    uint got = CarrySync.NetIdOf(co);
                    Players.CarryPendingDone(netId, target, got == target ? "picked up by its carry state" : $"its carry state picked up {got} instead", co, ch);
                    Players.SetCarrying(netId, got);
                }
            }
            catch (Exception e) { MelonLogger.Warning("[carry] carry state begin: " + e.Message); }
        }
    }
}
