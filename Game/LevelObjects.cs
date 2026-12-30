// Networked level objects (MPGNetObjectPossessable: Door Dash door rows, rotators, conveyors...).
// The real server sends each one to the client as a SPAWN_OBJECT in "Possess" mode, identified by its scene hash,
// with the serialised state of all its networked components (e.g. COMMON_FakeDoorRandomiser = which doors break).
// Our server instance has the same level loaded, so we run the components' server-side setup and let the game's own
// SerialiseSpawnData() produce the bytes.
using System;
using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using Il2Cpp;                // global-namespace game types (CustomisationManager, ColourOption...) live here in MelonLoader 0.7
using Il2CppFG.Common;       // generated namespaces carry an Il2Cpp prefix in MelonLoader 0.7 (original: FG.Common)
using Il2CppFG.Common.Messages;   // GameMessageServerEventGeneric

namespace KudoServer
{
    public static class LevelObjects
    {
        private static uint _nextId = 5000;
        private static bool _prepared;

        // Runs the server-side setup that a real server would have done in Awake (it was skipped: this instance is not "the server").
        private static void PrepareServerState()
        {
            if (ServerMode.Active) return;      // the level's own Awake/Start did this as a server
            if (_prepared) return;
            _prepared = true;
            int n = 0;
            foreach (var r in UnityEngine.Object.FindObjectsOfType<COMMON_FakeDoorRandomiser>())
            {
                if (!StartPositions.InLevel(r)) continue;
                try
                {
                    AccessTools.Method(typeof(COMMON_FakeDoorRandomiser), "InitializeServerSideData").Invoke(r, null);
                    n++;
                }
                catch (Exception e) { MelonLogger.Warning("[level] door randomiser setup failed: " + (e.InnerException ?? e).Message); }
            }
            MelonLogger.Msg($"[level] randomised {n} fake door row(s)");

            int g = 0;
            foreach (var r in UnityEngine.Object.FindObjectsOfType<COMMON_GridPathRandomiser>())
            {
                if (!StartPositions.InLevel(r)) continue;
                try
                {
                    AccessTools.Method(typeof(COMMON_GridPathRandomiser), "GeneratePath").Invoke(r, null);
                    g++;
                }
                catch (Exception e) { MelonLogger.Warning("[level] tile path generation failed: " + (e.InnerException ?? e).Message); }
            }
            if (g > 0) MelonLogger.Msg($"[level] generated {g} tile path(s)");
        }

        public static void SendPossessables(GameConnection to)
        {
            if (ServerMode.Active)
            {
                ServerMode.AddClient(to);
                ServerMode.SendWorldTo(to);
                return;
            }
            PrepareServerState();
            var objs = UnityEngine.Object.FindObjectsOfType<MPGNetObjectPossessable>();
            int sent = 0;
            foreach (var p in objs)
            {
                if (!StartPositions.InLevel(p)) continue;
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
                    data._playoutBufferModifier = 1f;
                    data._syncTransform = false;
                    data._spawnData = p.SerialiseSpawnData();
                    data._creationMode = NetObjectSpawnData.EnumCreationMode.Possess;

                    var msg = new GameMessageServerSpawnObject();
                    msg.Init(data, false);
                    ServerMode.SendReliableSafe(to, msg);
                    sent++;
                    MelonLogger.Msg($"[level] -> possess '{p.gameObject.name}' hash={p.SceneHash} netId={_nextId - 1} " +
                                    $"type={data._spawnObjectType} state={(data._spawnData == null ? 0 : data._spawnData.Length)} bytes");
                }
                catch (Exception e) { MelonLogger.Warning($"[level] could not send '{(p == null ? "?" : p.gameObject.name)}': {e.Message}"); }
            }
            MelonLogger.Msg($"[level] sent {sent} networked level object(s)");
        }

        public static void Reset() { _nextId = 5000; _prepared = false; }
    }
}
