// "Be the server": the level scripts in this build only run their server half when GameStateView.Instance says
// IsGameServer, and they talk back through ServerGameStateActions.Instance (whose real implementation lived in the
// dedicated-server build and isn't in this client build). This file gives the server instance both, plus a
// server-mode MPGNetObjectManager that owns the networked objects and streams their transforms to clients.
//
// What this makes work: scene bootstrappers (objects the client deactivates and waits for the server to spawn),
// spawners (fruit cannons, boulders...), physics obstacles pushed by the server (pendulums...), possessed scene
// objects, and anything else the level asks the server to do. Every request is logged with a [srv] prefix.
using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Messages;
using Il2CppFG.Common.Network;

namespace KudoServer
{
    public static class ServerMode
    {
        public static bool Active { get; private set; }

        // The client's NetworkTimeManager starts its estimate of server time at 0 for the round's game session, so
        // our simulation time (which MPGNetTransform stamps every snapshot with) counts from when we start the round.
        // Using process uptime instead put us ~65 s ahead and made the client try to catch up and choke.
        public static float SessionStart = -1f;
        public static float SimTime => SessionStart < 0f ? 0f : Time.realtimeSinceStartup - SessionStart;
        // the client's session clock reads 0 at GO (end of the countdown), measured: error == countdown length
        public static void StartSession(float countdown) { SessionStart = Time.realtimeSinceStartup + countdown; }
        public static void EndSession() { SessionStart = -1f; }
        private static bool SessionRunning => SessionStart >= 0f && Time.realtimeSinceStartup >= SessionStart;
        public static MPGNetObjectManager NetObjects { get; private set; }

        private static ServerStateView _view;
        private static ServerActions _actions;
        private static Il2CppSystem.Collections.Generic.List<GameObject> _prefabs;

        // spawn/possess messages for everything that currently exists, replayed to each client when it is ready
        private static readonly List<GameMessageServerSpawnObject> _world = new List<GameMessageServerSpawnObject>();
        private static readonly Dictionary<uint, GameMessageServerSpawnObject> _worldById = new Dictionary<uint, GameMessageServerSpawnObject>();
        private static readonly List<GameConnection> _clients = new List<GameConnection>();
        // possessed scene objects: their state can change after we possess them (level Start() code filling in data),
        // so their spawn data is re-serialised each time we send them
        private static readonly Dictionary<uint, MPGNetObjectPossessable> _possessed = new Dictionary<uint, MPGNetObjectPossessable>();
        private static uint _nextId = 20000;
        private static readonly Dictionary<string, int> _callCounts = new Dictionary<string, int>();

        // objects spawned while the round runs (fruit, boulders...): watched for clean-up, dropped between rounds
        private class Live { public uint Id; public GameObject Go; public MPGNetObject Net; public string Name; }
        private static readonly Dictionary<uint, Live> _live = new Dictionary<uint, Live>();
        private static readonly List<Bounds> _destroyBounds = new List<Bounds>();
        private static bool _destroyLoaded;
        private static float _nextSweep, _nextDiag;
        private const float KillFloorY = -150f;

        public static void Register()
        {
            ClassInjector.RegisterTypeInIl2Cpp<ServerStateView>(new RegisterTypeOptions { Interfaces = new[] { typeof(IGameStateView) } });
            ClassInjector.RegisterTypeInIl2Cpp<ServerActions>(new RegisterTypeOptions { Interfaces = new[] { typeof(IGameStateServerActions) } });
        }

        public static void Install()
        {
            if (Mod.ArgValue("-fgnoservermode") != null) { MelonLogger.Msg("[srv] server mode disabled (-fgnoservermode)"); return; }
            try
            {
                _view = new ServerStateView();
                _actions = new ServerActions();
                GameStateView.Instance = _view.Cast<IGameStateView>();
                ServerGameStateActions.Instance = _actions.Cast<IGameStateServerActions>();

                NetObjects = new MPGNetObjectManager(MPGNetObjectManager.NetworkMode.StandaloneServer);
                var cfgs = Resources.FindObjectsOfTypeAll<CommonConfig>();
                if (cfgs != null && cfgs.Length > 0)
                {
                    _prefabs = cfgs[0].networkedObjectPrefabs;
                    NetObjects._networkedObjectPrefabs = _prefabs;
                }
                NetObjects.AssignTransformSenders(
                    DelegateSupport.ConvertDelegate<MPGNetTransform.SendTransformSnapshot>(new Action<MPGNetTransformSnapshot>(RelayTransform)),
                    DelegateSupport.ConvertDelegate<MPGNetTransform.SendFullTransformSnapshot>(new Action<MPGNetTransformSnapshot, TransformFlags>(RelayFullTransform)));
                // objectives (finish lines, the crown...) report through this static server-only event; the real
                // server's game manager listened to it
                try
                {
                    COMMON_ObjectiveBase.add_m_OnObjectiveSatisfied_SERVERONLY(
                        DelegateSupport.ConvertDelegate<COMMON_ObjectiveBase.HandleObjectiveSatisfied>(
                            new Action<MPGNetID, COMMON_ObjectiveBase>(OnObjectiveSatisfied)));
                }
                catch (Exception e) { MelonLogger.Warning("[srv] could not listen for objectives: " + e.Message); }
                Active = true;
                MelonLogger.Msg($"[srv] server mode ON: game state says IsGameServer, server actions installed, {(_prefabs == null ? 0 : _prefabs.Count)} networked prefab(s)");
            }
            catch (Exception e)
            {
                Active = false;
                MelonLogger.Error("[srv] could not enable server mode: " + e);
            }
        }

        private static void OnObjectiveSatisfied(MPGNetID player, COMMON_ObjectiveBase objective)
        {
            string what = "?";
            try { what = objective == null ? "?" : objective.gameObject.name; } catch { }
            LogCall("objective satisfied", $"netId={player.m_NetworkID} by '{what}'");
            Round.QualifyByNetId(player.m_NetworkID, "objective '" + what + "'");
        }

        // ---- per frame ----
        public static void Update()
        {
            if (!Active || NetObjects == null) return;
            try { NetObjects.UpdateAllDuringPlay(); } catch (Exception e) { Throttled("update", e); }
            if (Time.realtimeSinceStartup >= _nextSweep) { _nextSweep = Time.realtimeSinceStartup + 0.2f; Sweep(); }
        }

        private static void LoadDestroyVolumes()
        {
            if (_destroyLoaded) return;
            _destroyLoaded = true;
            _destroyBounds.Clear();
            try
            {
                foreach (var dv in UnityEngine.Object.FindObjectsOfType<COMMON_DestroyVolume>())
                {
                    if (!StartPositions.InLevel(dv)) continue;
                    var col = dv.CollisionVolume;
                    if (col == null) col = dv.GetComponent<Collider>();
                    if (col == null) { MelonLogger.Msg($"[srv] destroy volume '{dv.name}' has no collider"); continue; }
                    _destroyBounds.Add(col.bounds);
                    MelonLogger.Msg($"[srv] destroy volume '{dv.name}' center {col.bounds.center} size {col.bounds.size} " +
                                    $"trigger={col.isTrigger} enabled={col.enabled}/{dv.enabled} mask={dv.detectedLayerMask.value}");
                }
            }
            catch (Exception e) { MelonLogger.Warning("[srv] reading destroy volumes failed: " + e.Message); }
            MelonLogger.Msg($"[srv] {_destroyBounds.Count} destroy volume(s) in the level");
        }

        // Backstop for COMMON_DestroyVolume: if the level's own trigger doesn't remove an object (spawners stop at
        // their max instance count when nothing is ever removed), remove it when it is inside a destroy volume or
        // has fallen far out of the level.
        private static void Sweep()
        {
            if (_live.Count == 0) return;
            LoadDestroyVolumes();
            List<Live> dead = null;
            foreach (var l in _live.Values)
            {
                if (l.Go == null) { (dead ??= new List<Live>()).Add(l); continue; }
                Vector3 p = l.Go.transform.position;
                bool kill = p.y < KillFloorY || float.IsNaN(p.y);
                if (!kill) foreach (var b in _destroyBounds) if (b.Contains(p)) { kill = true; break; }
                if (kill) (dead ??= new List<Live>()).Add(l);
            }
            if (dead != null)
                foreach (var l in dead)
                {
                    if (l.Go != null && l.Net != null) { LogCall("swept " + l.Name, $"netId={l.Id} at {l.Go.transform.position}"); Destroy(l.Net); }
                    else { _live.Remove(l.Id); if (_worldById.TryGetValue(l.Id, out var m)) { _world.Remove(m); _worldById.Remove(l.Id); } }
                }

            if (Time.realtimeSinceStartup >= _nextDiag)
            {
                _nextDiag = Time.realtimeSinceStartup + 5f;
                var sb = new System.Text.StringBuilder();
                int shown = 0;
                foreach (var l in _live.Values)
                {
                    if (l.Go == null || shown >= 4) continue;
                    var rb = l.Go.GetComponent<Rigidbody>();
                    sb.Append($" {l.Name}#{l.Id}@{l.Go.transform.position}" + (rb == null ? "" : $"(kin={rb.isKinematic},sleep={rb.IsSleeping()})"));
                    shown++;
                }
                MelonLogger.Msg($"[srv] {_live.Count} live spawned object(s):{sb}");
            }
        }

        public static void FixedUpdate()
        {
            if (!Active || NetObjects == null) return;
            try { NetObjects.FixedUpdateAll(); } catch (Exception e) { Throttled("fixed", e); }
        }

        private static float _lastErr;
        private static void Throttled(string what, Exception e)
        {
            if (Time.realtimeSinceStartup - _lastErr < 5f) return;
            _lastErr = Time.realtimeSinceStartup;
            MelonLogger.Warning($"[srv] {what} failed: {e.Message}");
        }

        // ---- clients ----
        public static void AddClient(GameConnection c)
        {
            if (c == null) return;
            foreach (var x in _clients) if (x.Pointer == c.Pointer) return;
            _clients.Add(c);
        }

        public static void ClearClients() => _clients.Clear();

        public static void SendToAll(GameMessageBase msg, bool reliable) => Broadcast(msg, reliable);
        /// <summary>
        /// Send to every client (but one). Every client gets its OWN message object: a connection writes a message out
        /// when it flushes (not when it's queued) and right after that hands it back to the game's message pool, which
        /// wipes it ("Refurbish"). Queued on two connections, the second one sends the wiped message. With one player
        /// that never showed; with two, the second client got junk for nearly everything sent to both: bots' motor
        /// states (bots running in place, falling forever, teleporting when a good one got through), level RPCs
        /// (Door Dash doors that broke for one client stayed shut for the other, so bots ran into them), spawns,
        /// eliminations. The game does the same thing itself (GameMessageFactory.AllocateMessageCopy per client).
        /// keepOriginal: msg is kept by the caller (the spawn list, resent to late joiners), so nobody gets msg itself.
        /// </summary>
        public static void SendToAllExcept(GameMessageBase msg, GameConnection except, bool reliable, bool keepOriginal = false)
        {
            bool first = !keepOriginal;
            foreach (var c in _clients)
            {
                if (except != null && c.Pointer == except.Pointer) continue;
                try
                {
                    var m = first ? msg : CopyOf(msg);
                    first = false;
                    if (reliable) SendReliableSafe(c, m); else c.SendUnreliable(m);
                }
                catch (Exception e) { Throttled("send", e); }
            }
        }

        /// <summary>The same message sent to several connections (see SendToAllExcept): first one gets msg, the rest copies.</summary>
        public static void SendEach(IEnumerable<GameConnection> to, GameMessageBase msg, bool reliable)
        {
            bool first = true;
            foreach (var c in to)
            {
                if (c == null) continue;
                try
                {
                    var m = first ? msg : CopyOf(msg);
                    first = false;
                    if (reliable) SendReliableSafe(c, m); else c.SendUnreliable(m);
                }
                catch (Exception e) { Throttled("send", e); }
            }
        }

        // ---- reliable sends with room to spare ----
        // (24 Nov, 200-bean Fall Mountain: the crown went, the other 199 were eliminated in the same frame, each with its
        // progress message and the counter update, then the results in 12 parts and END_ROUND: ~410 reliable messages for
        // one client in one frame. The game's queue for a connection holds 400 ("ReliableMessageQueueOverflow ... limit is
        // 400"), and past that the send throws and you were dropped instead of shown the crown. Now, with that queue nearly
        // full, what's sent waits here, in order, and goes out over the next frames as the game flushes it.)
        private const int ReliableSoftCap = 300;
        private static readonly Dictionary<IntPtr, (GameConnection c, Queue<GameMessageBase> q)> _backlog = new Dictionary<IntPtr, (GameConnection, Queue<GameMessageBase>)>();
        private static int _backlogged, _backlogMost;
        public static void SendReliableSafe(GameConnection c, GameMessageBase m)
        {
            if (c == null || m == null) return;
            IntPtr k = c.Pointer;
            if (_backlog.TryGetValue(k, out var e) && e.q.Count > 0) { e.q.Enqueue(m); _backlogged++; _backlogMost = Math.Max(_backlogMost, e.q.Count); return; }   // (keep the order)
            int queued = 0;
            try { queued = c.ReliableMessagesQueued; } catch { }
            if (queued < ReliableSoftCap) { c.SendReliable(m); return; }
            if (!_backlog.TryGetValue(k, out e)) { e = (c, new Queue<GameMessageBase>()); _backlog[k] = e; }
            e.q.Enqueue(m); _backlogged++; _backlogMost = Math.Max(_backlogMost, e.q.Count);
        }
        /// <summary>Before each flush: what waited goes out while the game's queue has room.</summary>
        public static void DrainBacklog()
        {
            if (_backlog.Count == 0) return;
            List<IntPtr> done = null;
            foreach (var kv in _backlog)
            {
                var (c, q) = kv.Value;
                try
                {
                    if (!c.IsConnected) { q.Clear(); }
                    else while (q.Count > 0 && c.ReliableMessagesQueued < ReliableSoftCap) c.SendReliable(q.Dequeue());
                }
                catch (Exception e) { Throttled("backlog send", e); q.Clear(); }
                if (q.Count == 0) (done ??= new List<IntPtr>()).Add(kv.Key);
            }
            if (done != null) foreach (var k in done) _backlog.Remove(k);
            if (_backlog.Count == 0 && _backlogged > 0)
            {
                MelonLogger.Msg($"[srv] {_backlogged} reliable message(s) waited for room in a client's send queue (up to {_backlogMost} at once), all sent now");
                _backlogged = 0; _backlogMost = 0;
            }
        }

        private static int _copyFails, _copyVia;
        private static readonly HashSet<string> _copyLogged = new HashSet<string>();
        /// <summary>A separate copy of a message for one more client: the type's own CopyFrom where we know it, else the
        /// game's per-client copier, else written out and read back (exactly what the client would get).</summary>
        public static GameMessageBase CopyOf(GameMessageBase msg)
        {
            if (msg == null) return null;
            string type = "?";
            try { type = msg.GetIl2CppType().Name; } catch { }
            try
            {
                var ms = msg.TryCast<GameMessageServerMotorAgentState>();
                if (ms != null) { var c = new GameMessageServerMotorAgentState(); c.CopyFrom(ms); return c; }
                var ot = msg.TryCast<GameMessageServerObjectTransform>();
                if (ot != null) { var c = new GameMessageServerObjectTransform(); c.CopyFrom(ot); return c; }
                var so = msg.TryCast<GameMessageServerSpawnObject>();
                if (so != null) { var c = new GameMessageServerSpawnObject(); c.CopyFrom(so); return c; }
            }
            catch (Exception e) { if (_copyFails++ < 10) MelonLogger.Warning($"[srv] copying {type} failed: {e.Message}"); }
            try
            {
                var c = GameMessageFactory.AllocateMessageCopy(msg);
                if (c != null && c.Pointer != msg.Pointer && c.GetIl2CppType().Name == type)
                {
                    if (_copyLogged.Add("f" + type)) MelonLogger.Msg($"[srv] per-client copies of {type}: the game's own copier");
                    return c;
                }
            }
            catch { }
            try
            {
                var obj = Il2CppSystem.Activator.CreateInstance(msg.GetIl2CppType());
                var c = obj.Cast<GameMessageBase>();
                var w = new UnityEngine.Networking.NetworkWriter();
                msg.Serialize(w);
                var r = new UnityEngine.Networking.NetworkReader(w.ToArray());
                c.Deserialize(r);
                if (_copyLogged.Add("s" + type)) MelonLogger.Msg($"[srv] per-client copies of {type}: written out and read back");
                return c;
            }
            catch (Exception e) { if (_copyFails++ < 10) MelonLogger.Warning($"[srv] no per-client copy of {type} ({e.Message}): the other client(s) may get it wiped"); }
            return msg;
        }

        // ---- generic events (GMT_SERVER_EVENT_GENERIC); payload layout read off CGMDespatcher.process ----
        internal static void SendEvent(GameMessageServerEventGeneric.EventType type, Action<GameMessageGenericPayload> fill)
        {
            try
            {
                var ev = new GameMessageServerEventGeneric(type);
                var data = new GameMessageGenericPayload();
                fill?.Invoke(data);
                ev.Data = data;
                Broadcast(ev, true);
            }
            catch (Exception e) { Throttled("event " + type, e); }
        }

        /// <summary>Server -> client mod channel: a NullEvent whose StrParam1 starts with "fgmod:" (the game ignores
        /// NullEvent; our client mod picks these up, see ModChannel.cs on the client).</summary>
        internal static void SendModCommand(string cmd) =>
            SendEvent(GameMessageServerEventGeneric.EventType.NullEvent, d => d.StrParam1 = "fgmod:" + cmd);

        // Server -> client mod, numeric: GMT_SERVER_DEBUG_INSTRUCTION with an instruction number the game doesn't have
        // (it only knows 0-3). The client mod intercepts these before the game sees them. (NullEvent above never
        // reached the client mod, so this is what's used.)
        public const byte ModSetMass = 200;
        internal static void SendModInstruction(byte instruction, int i, float f1, float f2 = 0f)
        {
            try
            {
                var m = new GameMessageServerDebugInstruction();
                m._instruction = (GameMessageServerDebugInstruction.Instruction)instruction;
                m._iParam1 = i; m._fParam1 = f1; m._fParam2 = f2;
                Broadcast(m, true);
            }
            catch (Exception e) { Throttled("mod instruction", e); }
        }

        internal static void SendPackaged(GameMessageServerEventGeneric.EventType type, Action<GameMessageServerEventGeneric> package)
        {
            try
            {
                var ev = new GameMessageServerEventGeneric(type);
                package(ev);
                Broadcast(ev, true);
            }
            catch (Exception e) { Throttled("event " + type, e); }
        }

        private static readonly Dictionary<int, int> _teamScores = new Dictionary<int, int>();
        public static int TeamScore(int team) => _teamScores.TryGetValue(team, out int v) ? v : 0;
        internal static void SetTeamScore(int team, int score)
        {
            if (_teamScores.TryGetValue(team, out int old) && old == score) return;
            _teamScores[team] = score;
            SendEvent(GameMessageServerEventGeneric.EventType.ScoreUpdate, d => { d.IntParam1 = team; d.IntParam2 = score; });
        }

        private static void Broadcast(GameMessageBase msg, bool reliable) => SendToAllExcept(msg, null, reliable);

        /// <summary>Send everything the server has spawned/possessed so far. Returns how many objects were sent.</summary>
        public static int SendWorldTo(GameConnection to)
        {
            int n = 0;
            foreach (var m in _world)
            {
                try
                {
                    GameMessageBase send = CopyOf(m);  // m stays in the list (see SendToAllExcept)
                    uint id = m._netObjectSpawnData._netID.m_NetworkID;
                    if (_possessed.TryGetValue(id, out var p) && p != null)
                    {
                        var d = m._netObjectSpawnData;
                        d._spawnData = p.SerialiseSpawnData();
                        var fresh = new GameMessageServerSpawnObject();
                        fresh.Init(d, false);
                        send = fresh;
                    }
                    SendReliableSafe(to, send); n++;
                }
                catch (Exception e) { Throttled("world send", e); }
            }
            MelonLogger.Msg($"[srv] sent {n} server object(s) to the client");
            return n;
        }

        public static int WorldCount => _world.Count;
        public static int LiveCount => _live.Count;

        public static void DumpCalls(string prefix)
        {
            if (_callCounts.Count == 0) { MelonLogger.Msg(prefix + "(none)"); return; }
            // spawns are logged per prefab name; keep the list readable
            MelonLogger.Msg(prefix + string.Join(", ", _callCounts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} x{kv.Value}")));
        }

        /// <summary>Called before the level is unloaded: forget and destroy every server object.</summary>
        public static void ResetWorld()
        {
            if (!Active) return;
            try { NetObjects?.ResetAll(MPGNetObjectManager.UnspawnGameObjectPolicy.Destroy); } catch (Exception e) { Throttled("reset", e); }
            _world.Clear();
            _worldById.Clear();
            _possessed.Clear();
            _callCounts.Clear();
            _nextId = 20000;
            SessionStart = -1f;
            _live.Clear();
            _destroyBounds.Clear();
            _destroyLoaded = false;
            _teamScores.Clear();
        }

        /// <summary>New round on the SAME level (practice loop): remove what the last round spawned, keep the level's own objects.</summary>
        public static void ClearRoundObjects()
        {
            if (!Active) return;
            int n = 0;
            foreach (var l in new List<Live>(_live.Values))
            {
                if (l.Net != null && l.Go != null) { try { Destroy(l.Net); n++; } catch { } }
                else { _live.Remove(l.Id); if (_worldById.TryGetValue(l.Id, out var m)) { _world.Remove(m); _worldById.Remove(l.Id); } }
            }
            _live.Clear();
            _teamScores.Clear();
            SessionStart = -1f;
            if (n > 0) MelonLogger.Msg($"[srv] cleared {n} object(s) left over from the previous round");
        }

        // ---- transform relay (MPGNetTransform calls these for every replicated object) ----
        private static void RelayTransform(MPGNetTransformSnapshot snap)
        {
            if (_clients.Count == 0 || !SessionRunning) return;   // no game session clock on the client yet
            var msg = new GameMessageServerObjectTransform();
            msg.Init(snap, snap._flags);
            Broadcast(msg, false);
        }

        private static void RelayFullTransform(MPGNetTransformSnapshot snap, TransformFlags flags)
        {
            if (_clients.Count == 0 || !SessionRunning) return;
            var msg = new GameMessageServerObjectTransform();
            msg.Init(snap, flags);
            Broadcast(msg, (flags & TransformFlags.IsTeleport) != 0);
        }

        // ---- helpers used by ServerActions ----
        internal static void LogCall(string what, string detail = "")
        {
            _callCounts.TryGetValue(what, out int n);
            _callCounts[what] = n + 1;
            if (n < 5) MelonLogger.Msg($"[srv] {what} {detail}");
            else if (n == 5) MelonLogger.Msg($"[srv] {what} (further calls not logged)");
        }

        private static MPGNetID[] NewIds(int count)
        {
            var ids = new MPGNetID[count];
            for (int i = 0; i < count; i++) ids[i] = new MPGNetID(_nextId++);
            return ids;
        }

        internal static GameObject Bootstrap(MPGNetObjectBootstrapper b, bool usePose, Vector3 pos, Quaternion rot, Vector3 scale,
                                             Il2CppSystem.Action<GameObject> fixup)
        {
            if (b == null) return null;
            if (Mod.ArgValue("-fgnobootstrap") != null) { LogCall("bootstrap skipped (-fgnobootstrap)", b.name); return null; }
            string prefabName = null;
            try
            {
                prefabName = b.SpawnObjectName();
                if (!usePose)
                {
                    pos = b.transform.position;
                    rot = b.transform.rotation;
                    scale = b.transform.localScale;
                }
                var subHashes = b.GetSubObjectHashes() ?? new Il2CppSystem.Collections.Generic.List<int>();
                var data = new NetObjectSpawnData();
                data._netID = new MPGNetID(_nextId++);
                data._subNetIDs = new Il2CppStructArray<MPGNetID>(NewIds(subHashes.Count));
                data._subObjectHashes = subHashes;
                data._spawnObjectType = b.SpawnObjectType();
                data._hash = PrefabInfo.Il2CppHash(prefabName);
                data._position = pos;
                data._rotation = rot;
                data._scale = scale;
                data._playoutBufferModifier = b.PlayoutBufferMultiplier;
                data._syncTransform = b.SyncTransform;
                data._extrapolationPolicy = b.ExtrapolationPolicy;
                data._objectPositioningPolicy = b.ObjectPositioningPolicy;
                PushableOverride(prefabName, data);
                FallBallBuffer(prefabName, b, data);
                data._spawnData = b.SerialiseSpawnData();
                data._creationMode = NetObjectSpawnData.EnumCreationMode.Spawn;

                // server copy (authoritative), then let the level fix it up (velocities, targets...)
                var serverMsg = new GameMessageServerSpawnObject();
                serverMsg.Init(data, true);
                GameObject go = NetObjects.SpawnNetObject(serverMsg);
                if (go != null && fixup != null)
                {
                    try { fixup.Invoke(go); } catch (Exception e) { Throttled("fixup " + prefabName, e); }
                    // the fixup may have changed the object (e.g. cannonball target), so re-serialise its state
                    try { data._spawnData = b.SerialiseGameObject(go); } catch { }
                    if (go.transform != null) { data._position = go.transform.position; data._rotation = go.transform.rotation; }
                }

                FallBallSendRate(prefabName, go);

                var clientMsg = new GameMessageServerSpawnObject();
                clientMsg.Init(data, false);
                _world.Add(clientMsg);
                _worldById[data._netID.m_NetworkID] = clientMsg;
                if (go != null && (Round.Running || Survey.Playing))
                    _live[data._netID.m_NetworkID] = new Live { Id = data._netID.m_NetworkID, Go = go, Net = go.GetComponent<MPGNetObject>(), Name = prefabName };
                SendToAllExcept(clientMsg, null, true, keepOriginal: true);
                LogCall("spawn " + prefabName, $"netId={data._netID.m_NetworkID} type={data._spawnObjectType} at {pos} " +
                                                $"server copy={(go == null ? "FAILED" : "ok")}, {_clients.Count} client(s)");
                return go;
            }
            catch (Exception e) { MelonLogger.Warning($"[srv] bootstrap '{prefabName ?? b.name}' failed: {e.Message}"); return null; }
        }

        // Fall Ball (19 Nov: you sink a little into the ball before it goes, without really hitting it: ~0.3 s
        // from your bean going into the ball to the ball moving). Your game draws every object the
        // server streams at (its clock - playout buffer x the object's buffer modifier): 0.15 s x 1 with the client mod,
        // and its clock runs ~0.025 s behind the server's ([sync] lines, same PC). So the ball you run into is where the
        // server had it ~0.18 s ago, and the server only hears you touched it a few hundredths later. Two parts here:
        //   - the balls are spawned with a smaller buffer modifier (0.4: 0.06 s instead of 0.15 s). The server sends a
        //     moving ball every frame (below), so on the same PC there's still ~0.07 s of updates in hand; if one is
        //     late your game carries the ball on from the last ones (its extrapolation), which for a rolling ball is fine;
        //   - the ball's transform goes out every server frame (60/s) instead of at the game's own rate.
        // The other part (the server's copy of you running a bit ahead) is in Players.FollowPusher.
        private const float FallBallBufferModifier = 0.4f;
        private static bool _fbBufLogged, _fbRateLogged;
        private static bool IsFallBallBall(string prefabName) =>
            prefabName != null && prefabName.StartsWith("PB_FallBall", StringComparison.OrdinalIgnoreCase) && Bots.IsFallBallRound;
        private static void FallBallBuffer(string prefabName, MPGNetObjectBootstrapper b, NetObjectSpawnData data)
        {
            if (!IsFallBallBall(prefabName)) return;
            float was = data._playoutBufferModifier;
            data._playoutBufferModifier = Math.Min(was <= 0f ? 1f : was, FallBallBufferModifier);
            if (!_fbBufLogged)
            {
                _fbBufLogged = true;
                Bots.FbLog($"[srv] Fall Ball ball '{prefabName}': the prefab says playout buffer x{was:0.00}, extrapolation {data._extrapolationPolicy}, " +
                                $"positioning {data._objectPositioningPolicy}, synced {data._syncTransform}; spawned with x{data._playoutBufferModifier:0.00} " +
                                $"(your game draws it {0.15f * data._playoutBufferModifier:0.000} s behind instead of {0.15f * (was <= 0f ? 1f : was):0.000} s, at the client's 0.15 s)");
            }
        }
        private static void FallBallSendRate(string prefabName, GameObject go)
        {
            if (go == null || !IsFallBallBall(prefabName)) return;
            try
            {
                var net = go.GetComponent<MPGNetObject>();
                var tx = net != null ? net.pNetTX_ : null;
                if (tx == null) { if (!_fbRateLogged) { _fbRateLogged = true; Bots.FbLog($"[srv] Fall Ball ball '{prefabName}': no transform sender to speed up"); } return; }
                float period = tx._sendPeriod; int minFrames = tx._minFramesBetweenTransformSends;
                tx.setSendFreqPerSec(60);
                tx._minFramesBetweenTransformSends = 1;
                if (!_fbRateLogged)
                {
                    _fbRateLogged = true;
                    Bots.FbLog($"[srv] Fall Ball ball '{prefabName}': transform went out every {period:0.000} s / at most every {minFrames} frame(s); now 60/s, every frame it moves");
                }
            }
            catch (Exception e) { if (!_fbRateLogged) { _fbRateLogged = true; Bots.FbLog($"[srv] Fall Ball ball send rate: {e.Message}"); } }
        }
        internal static void FallBallReset() { _fbBufLogged = false; _fbRateLogged = false; }

        // Experiment (off by default, -fglocalballs): make clients simulate spawned balls themselves (like the
        // Rock'n'Roll balls) instead of being placed where the server says. Tried for Fall Ball: solid, but the balls
        // glitched and flew off, since the prefab isn't built for it. Kept for reference.
        private static void PushableOverride(string prefabName, NetObjectSpawnData data)
        {
            if (Mod.ArgValue("-fglocalballs") == null || prefabName == null) return;
            if (prefabName.IndexOf("ball", StringComparison.OrdinalIgnoreCase) < 0) return;
            var wasE = data._extrapolationPolicy; var wasP = data._objectPositioningPolicy;
            data._extrapolationPolicy = MPGNetObject.TransformExtrapolationPolicy.ApplyLocalPhysics;
            if (data._objectPositioningPolicy == MPGNetObject.ObjectPositioningPolicy.DirectPositioning)
                data._objectPositioningPolicy = MPGNetObject.ObjectPositioningPolicy.ChangeVelocity;
            if (wasE != data._extrapolationPolicy || wasP != data._objectPositioningPolicy)
                LogCall("local physics for " + prefabName, $"extrapolation {wasE} -> {data._extrapolationPolicy}, positioning {wasP} -> {data._objectPositioningPolicy}");
            else LogCall("already local physics: " + prefabName, $"extrapolation={wasE} positioning={wasP}");
        }

        internal static void Possess(MPGNetObjectPossessable p)
        {
            if (p == null) return;
            LevelPrep.BeforePossess(p);          // e.g. Roll Out's ring choice, which the dedicated server made
            try
            {
                var data = new NetObjectSpawnData();
                data._netID = new MPGNetID(_nextId++);
                data._subNetIDs = new Il2CppStructArray<MPGNetID>(0);
                data._subObjectHashes = new Il2CppSystem.Collections.Generic.List<int>();
                data._spawnObjectType = p.SpawnObjectType();
                data._hash = unchecked((int)p.SceneHash);
                data._position = p.transform.position;
                data._rotation = p.transform.rotation;
                data._scale = p.transform.localScale;
                data._playoutBufferModifier = p.PlayoutBufferMultiplier;
                data._syncTransform = p.SyncTransform;
                data._extrapolationPolicy = p.ExtrapolationPolicy;
                data._objectPositioningPolicy = p.ObjectPositioningPolicy;
                data._spawnData = p.SerialiseSpawnData();
                data._creationMode = NetObjectSpawnData.EnumCreationMode.Possess;

                var serverMsg = new GameMessageServerSpawnObject();
                serverMsg.Init(data, true);
                try { NetObjects.PossessGameObject(p.gameObject, serverMsg); } catch (Exception e) { Throttled("possess server copy", e); }

                var clientMsg = new GameMessageServerSpawnObject();
                clientMsg.Init(data, false);
                _world.Add(clientMsg);
                _worldById[data._netID.m_NetworkID] = clientMsg;
                _possessed[data._netID.m_NetworkID] = p;
                SendToAllExcept(clientMsg, null, true, keepOriginal: true);
                LogCall("possess", $"'{p.gameObject.name}' netId={data._netID.m_NetworkID} sync={p.SyncTransform} " +
                                   $"extrapolation={data._extrapolationPolicy} positioning={data._objectPositioningPolicy}");
            }
            catch (Exception e) { MelonLogger.Warning($"[srv] possess '{(p == null ? "?" : p.name)}' failed: {e.Message}"); }
        }

        internal static void Destroy(MPGNetObject o)
        {
            if (o == null) return;
            try
            {
                var id = o.netID_;
                uint raw = id.m_NetworkID;
                if (_worldById.TryGetValue(raw, out var m)) { _world.Remove(m); _worldById.Remove(raw); }
                _live.Remove(raw);
                Broadcast(new GameMessageServerUnspawnObject(id), true);
                NetObjects.UnspawnNetObject(id, MPGNetObjectManager.UnspawnGameObjectPolicy.Destroy);
                LogCall("destroy", $"netId={raw}");
            }
            catch (Exception e) { Throttled("destroy", e); }
        }

        internal static void Teleport(MPGNetObject o, Vector3 pos, Quaternion rot)
        {
            if (o == null) return;
            // A bot run by the real character code reaches your game only through its motor state. Sending it a server
            // transform as well (the teleport message) made your game draw that bot ~0.15 s later than every other bot
            // for the rest of the round (measured with the [sync] logs: every bot that respawned at the end of
            // Whirlygig went from 0.13 s to 0.28 s behind). Its motor state is told to snap there instead
            // (Players.Teleported). -fgteleportxform 1 sends the transform again.
            bool simBot = Players.IsSimDummy(o.netID_.m_NetworkID) && Mod.ArgValue("-fgteleportxform") != "1";
            if (!simBot)
            {
                var msg = new GameMessageServerObjectTransform();
                msg.Init(SimTime, o.netID_, pos, rot, Vector3.zero, Vector3.zero, TransformFlags.IsTeleport);
                Broadcast(msg, true);
            }
            try { o.transform.SetPositionAndRotation(pos, rot); } catch { }
            Players.Teleported(o.netID_.m_NetworkID, pos, rot);
            Round.OnServerTeleport(o.netID_.m_NetworkID, pos);
            LogCall("teleport", $"netId={o.netID_.m_NetworkID} -> {pos}");
        }
    }

    /// <summary>IGameStateView for the server instance: "I'm a standalone server", with the round timing from Round.</summary>
    public class ServerStateView : Il2CppSystem.Object
    {
        public ServerStateView(IntPtr ptr) : base(ptr) { }
        public ServerStateView() : base(ClassInjector.DerivedConstructorPointer<ServerStateView>()) { ClassInjector.DerivedConstructorBody(this); }

        private static float Now => Time.realtimeSinceStartup;

        public bool get_IsNetworkedGame() => true;
        public bool get_IsGameServer() => true;
        public bool get_IsLocalGameClient() => false;
        public bool get_HasGameClient() => false;
        public bool get_IsComboServer() => false;
        public bool get_IsStandaloneServer() => true;
        public bool get_IsGameCountingDown() => Survey.CountingDown || (Round.Running && Now < Round.GoTime);
        public bool get_IsGamePlaying() => Survey.Playing || (Round.Running && Now >= Round.GoTime && Now < Round.EndTime);
        public bool get_IsGameEnded() => Round.Ended;
        public bool get_IsGameAlive() => Survey.Running || Round.Running;
        public bool get_IsGameLevelLoaded() => StartPositions.CurrentScene != null;
        public string get_GameLevelName() => StartPositions.CurrentScene ?? "";
        public float get_CountdownTimeRemaining() => Round.Running ? Math.Max(0f, Round.GoTime - Now) : 0f;
        public float get_GameplayTimeRemaining() => Round.Running ? Math.Max(0f, Round.EndTime - Math.Max(Now, Round.GoTime)) : 0f;
        public bool get_ShouldDisplayTimeRemainingNow() => false;
        public float get_GameplayTimeElapsed() => Round.Running ? Math.Max(0f, Now - Round.GoTime) : 0f;
        public float get_RoundProportionElapsed()
        {
            if (!Round.Running) return 0f;
            float len = Round.EndTime - Round.GoTime;
            return len <= 0f ? 0f : Mathf.Clamp01((Now - Round.GoTime) / len);
        }
        // (31 Oct, Jump Showdown: the beams' speed-up (COMMON_RoundProgressValueScaler) reads this. The game's own is the
        // gameplay time so far, counted in whole physics steps, over the round's length: smooth, not tenths. Ours went up
        // in 10% steps, so the server's beams sped up in jumps every 30 s while everyone's game sped up smoothly.)
        public float get_DiscreteRoundProportionElapsed()
        {
            if (!Round.Running) return 0f;
            float len = Round.EndTime - Round.GoTime, step = Math.Max(Time.fixedDeltaTime, 0.001f);
            float t = Mathf.Floor(Math.Max(0f, Now - Round.GoTime) / step) * step;
            return len <= 0f ? 0f : Mathf.Clamp01(t / len);
        }
        public float get_SimulationTime() => ServerMode.SimTime;
        public float get_SimulationDeltaTime() => Time.deltaTime;
        // (31 Oct: spinning things (COMMON_Rotator) turn by this every physics step. Players' games give 0 until GO, so
        // their beams start the round where the level puts them; ours turned from the moment the level loaded, and the
        // server's beams were somewhere else entirely (Jump Showdown: 220 degrees off at GO). Bots jumped the server's.)
        public float get_SimulationFixedDeltaTime() => Round.Running && Now >= Round.GoTime && !Round.Ended ? Time.fixedDeltaTime : 0f;
        public float get_PlayoutBufferLength() => 0.1f;
        public float get_CurrentEstimatedLatency() => 0.05f;
        public Canvas get_Canvas() => null;
        public int get_RoundRandomSeed() => Show.Seed;
        public bool IsPlayer(GameObject potentialPlayer) => Players.IsProxy(potentialPlayer);
        public MPGNetObject GetNetObjectByID(MPGNetID mpgNetID)
        {
            try { return ServerMode.NetObjects?.pGetNetObject(mpgNetID); } catch { return null; }
        }
        public bool CanCompleteObjectives(MPGNetObject otherNetObject) =>
            otherNetObject != null && Round.IsPlayingNetId(otherNetObject.netID_.m_NetworkID);
        public int CurrentTeamScore(int teamId) => ServerMode.TeamScore(teamId);
        public float GetCurrentEstimatedLatencyFor(MPGNetObject netObject) => 0.05f;
    }

    /// <summary>IGameStateServerActions: what level scripts ask "the server" to do.</summary>
    public class ServerActions : Il2CppSystem.Object
    {
        public ServerActions(IntPtr ptr) : base(ptr) { }
        public ServerActions() : base(ClassInjector.DerivedConstructorPointer<ServerActions>()) { ClassInjector.DerivedConstructorBody(this); }

        public void MarkPlayerAsSuccessful(MPGNetObject playerNetObject, bool shouldDespawn)
        {
            if (playerNetObject == null) return;
            uint id = playerNetObject.netID_.m_NetworkID;
            ServerMode.LogCall("MarkPlayerAsSuccessful", $"netId={id} despawn={shouldDespawn}");
            Round.QualifyByNetId(id, "level objective");
        }
        public void MarkTeamAsSuccessful(int teamId, bool shouldDespawn)
        {
            ServerMode.LogCall("MarkTeamAsSuccessful", $"team={teamId} despawn={shouldDespawn}");
            Round.QualifyTeam(teamId, true);   // out of the level either way, like finishing a race (flag is logged above)
        }
        public void EliminateParticipant(MPGNetObject playerNetObject, bool isCheater)
        {
            if (playerNetObject == null) return;
            uint id = playerNetObject.netID_.m_NetworkID;
            ServerMode.LogCall("EliminateParticipant", $"netId={id}");
            Round.EliminateByNetId(id, "eliminated by the level");
        }
        public void RequestDestroy(MPGNetObject go) => ServerMode.Destroy(go);

        public void BootstrapNetworkObject(MPGNetObjectBootstrapper bootstrapper, Il2CppSystem.Action<GameObject> fixupNewObject) =>
            ServerMode.Bootstrap(bootstrapper, false, Vector3.zero, Quaternion.identity, Vector3.one, fixupNewObject);
        public void BootstrapNetworkObject(MPGNetObjectBootstrapper bootstrapper, Vector3 spawnPosition, Quaternion spawnRotation, Vector3 spawnScale,
                                           Il2CppSystem.Action<GameObject> fixupNewObject) =>
            ServerMode.Bootstrap(bootstrapper, true, spawnPosition, spawnRotation, spawnScale, fixupNewObject);

        public void PossessNetworkObject(MPGNetObjectPossessable possessable) => ServerMode.Possess(possessable);

        public void PlayNamedActionOnObject(ISceneHashedComponent component, int actionIndex)
        {
            if (component == null) return;
            int hash = unchecked((int)component.SceneHash);
            ServerMode.SendEvent(GameMessageServerEventGeneric.EventType.SimpleNetworkedActionStatic, d => { d.IntParam1 = hash; d.IntParam2 = actionIndex; });
            ServerMode.LogCall("PlayNamedActionOnObject(scene)", $"hash={hash} action={actionIndex}");
        }
        public void PlayNamedActionOnObject(MPGNetObject mpgNetObject, int actionIndex)
        {
            if (mpgNetObject == null) return;
            var id = mpgNetObject.netID_;
            ServerMode.SendEvent(GameMessageServerEventGeneric.EventType.SimpleNetworkedActionMPGNetObject, d => { d.MpgNetId = id; d.IntParam2 = actionIndex; });
            ServerMode.LogCall("PlayNamedActionOnObject(net)", $"netId={id.m_NetworkID} action={actionIndex}");
        }

        public void AttachRopeToTargets(COMMON_Rope rope) => ServerMode.LogCall("AttachRopeToTargets");
        public void AwardTeamPoints(int teamId, int amount)
        {
            ServerMode.SetTeamScore(teamId, ServerMode.TeamScore(teamId) + amount);
            ServerMode.LogCall("AwardTeamPoints", $"team={teamId} +{amount} -> {ServerMode.TeamScore(teamId)}");
        }
        public void AwardAllTeamsPoints(int amount)
        {
            for (int t = 0; t < 4; t++) ServerMode.SetTeamScore(t, ServerMode.TeamScore(t) + amount);
            ServerMode.LogCall("AwardAllTeamsPoints", $"+{amount}");
        }
        public void SetTeamScore(int teamId, int newScore)
        {
            ServerMode.SetTeamScore(teamId, newScore);
            ServerMode.LogCall("SetTeamScore", $"team={teamId} = {newScore}");
        }
        public void TeleportNetObject(MPGNetObject netObject, Vector3 targetPosition, Quaternion targetRotation) =>
            ServerMode.Teleport(netObject, targetPosition, targetRotation);
        public void IncreasePlayingTime(float amountInSeconds) => ServerMode.LogCall("IncreasePlayingTime", $"+{amountInSeconds}");
        public void DecreasePlayingTime(float amountInSeconds) => ServerMode.LogCall("DecreasePlayingTime", $"-{amountInSeconds}");
        public void SetPlayingTimeRemaining(float newTimeRemaining) => ServerMode.LogCall("SetPlayingTimeRemaining", $"{newTimeRemaining}");
        public void SetJumbotronDisplay(JumbotronDisplayNetworkData displaydata)
        {
            ServerMode.SendPackaged(GameMessageServerEventGeneric.EventType.JumbotronDisplay, ev => displaydata.PackageData(ev));
            ServerMode.LogCall("SetJumbotronDisplay", $"hash={displaydata.HashId} mode={displaydata.DisplayMode} end={displaydata.CountdownSimulationTimeEnd:0.0}");
        }
        public void StartSubRound(int subRoundIndex)
        {
            ServerMode.SendEvent(GameMessageServerEventGeneric.EventType.StartSubRound, d => d.IntParam1 = subRoundIndex);
            ServerMode.LogCall("StartSubRound", $"{subRoundIndex}");
        }
        public void SendClientUIAlert(UIOverlayAlertMessageNetworkData networkData)
        {
            ServerMode.SendPackaged(GameMessageServerEventGeneric.EventType.UIOverlayAlertMessage, ev => networkData.PackageData(ev));
            ServerMode.LogCall("SendClientUIAlert", networkData.AlertMessage);
        }
        public void SendClientUICountdown(UICountdownMessageNetworkData networkData)
        {
            ServerMode.SendPackaged(GameMessageServerEventGeneric.EventType.UICountdownMessage, ev => networkData.PackageData(ev));
            ServerMode.LogCall("SendClientUICountdown", $"{networkData.ExpectedCountdownDuration:0.0} s");
        }
    }
}
