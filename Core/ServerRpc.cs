// RPCs from level scripts to clients ("make that tile shake", "play the cannon effect", Jump Showdown's platforms...).
//
// Level scripts call InvokeMethodEverywhere / InvokeMethodRemotely on their RMI component. On a real server the game
// manager had handed every RMI component a relayer delegate + serialiser that turned the call into a
// GMT_SERVER_EXECUTE_RPC for the clients; ours never did, so every call died with "rpcSerialiser is null".
// Instead of building that delegate (its signature takes a ref parameter, which is awkward through Il2CppInterop),
// we take over the three Invoke* implementations in server mode: run the method here (for "Everywhere"), build the
// exact same message with the game's own RPCHelper, and send it to every client in the level.
using System;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.RPC;
using Il2CppFG.Common.Network;

namespace KudoServer
{
    public static class ServerRpc
    {
        private static RPCSerialiser _serialiser;
        private static FGBinaryWriter _writer;
        private static int _sent, _failed;
        private static float _lastErr;

        /// <returns>false to skip the original method (we handled it), true to let it run (server mode off).</returns>
        public static bool Handle(RMISubjectId id, IRMICallable subject, string methodName,
                                  Il2CppReferenceArray<Il2CppSystem.Object> arguments, bool alsoLocal)
        {
            if (!ServerMode.Active) return true;
            try
            {
                if (alsoLocal)
                {
                    try { RPCHelper.InvokeLocalMethod(id, subject, methodName, arguments); }
                    catch (Exception e) { Warn($"local '{methodName}' failed: {e.Message}"); }
                }
                _serialiser ??= new RPCSerialiser();
                _writer ??= new FGBinaryWriter();
                var msg = RPCHelper.CreateRPCMessage(id, subject, _serialiser, _writer, methodName, arguments);
                if (msg != null)
                {
                    ServerMode.SendToAll(msg, true);
                    _sent++;
                    ServerMode.LogCall("rpc " + methodName, $"subject={id._subjectType}:{(id._subjectType == RMISubjectId.SubjectType.MPGNetObject ? id._netID.m_NetworkID : id._sceneHash)}");
                }
            }
            catch (Exception e) { _failed++; Warn($"rpc '{methodName}' failed: {e.Message}"); }
            return false;
        }

        // Il2CppInterop emits more than one managed overload for these (hence "Ambiguous match"); take the one whose
        // second parameter is the IL2CPP object array, which is the real IL2CPP method.
        public static System.Reflection.MethodBase PickOverload(Type t, string name)
        {
            var all = AccessTools.GetDeclaredMethods(t).FindAll(m => m.Name == name);
            System.Reflection.MethodBase pick = all.Find(m =>
            {
                var ps = m.GetParameters();
                return ps.Length == 2 && ps[0].ParameterType == typeof(string) &&
                       ps[1].ParameterType == typeof(Il2CppReferenceArray<Il2CppSystem.Object>);
            }) ?? all.Find(m => m.GetParameters().Length == 2);
            MelonLogger.Msg($"[srv] rpc patch {t.Name}.{name}: {all.Count} overload(s): " +
                            string.Join(" | ", all.ConvertAll(m => string.Join(",", Array.ConvertAll(m.GetParameters(), q => q.ParameterType.Name)))) +
                            $" -> patching ({(pick == null ? "none!" : string.Join(",", Array.ConvertAll(pick.GetParameters(), q => q.ParameterType.Name)))})");
            return pick;
        }

        private static void Warn(string m)
        {
            if (Time.realtimeSinceStartup - _lastErr < 5f) return;
            _lastErr = Time.realtimeSinceStartup;
            MelonLogger.Warning("[srv] " + m);
        }
    }

    [HarmonyPatch]
    public static class Rpc_RMIFGBehaviour_Everywhere
    {
        public static System.Reflection.MethodBase TargetMethod() => ServerRpc.PickOverload(typeof(RMIFGBehaviour), "InvokeMethodEverywhere");
        public static bool Prefix(RMIFGBehaviour __instance, string methodName, Il2CppReferenceArray<Il2CppSystem.Object> arguments) =>
            ServerRpc.Handle(__instance.SubjectId, __instance.Cast<IRMICallable>(), methodName, arguments, true);
    }

    [HarmonyPatch]
    public static class Rpc_RMIFGBehaviour_Remotely
    {
        public static System.Reflection.MethodBase TargetMethod() => ServerRpc.PickOverload(typeof(RMIFGBehaviour), "InvokeMethodRemotely");
        public static bool Prefix(RMIFGBehaviour __instance, string methodName, Il2CppReferenceArray<Il2CppSystem.Object> arguments) =>
            ServerRpc.Handle(__instance.SubjectId, __instance.Cast<IRMICallable>(), methodName, arguments, false);
    }

    [HarmonyPatch]
    public static class Rpc_RMICallableBase_Everywhere
    {
        public static System.Reflection.MethodBase TargetMethod() => ServerRpc.PickOverload(typeof(RMICallableBase), "InvokeMethodEverywhere");
        public static bool Prefix(RMICallableBase __instance, string methodName, Il2CppReferenceArray<Il2CppSystem.Object> arguments) =>
            ServerRpc.Handle(__instance.SubjectId, __instance.Cast<IRMICallable>(), methodName, arguments, true);
    }

    [HarmonyPatch]
    public static class Rpc_RMICallableBase_Remotely
    {
        public static System.Reflection.MethodBase TargetMethod() => ServerRpc.PickOverload(typeof(RMICallableBase), "InvokeMethodRemotely");
        public static bool Prefix(RMICallableBase __instance, string methodName, Il2CppReferenceArray<Il2CppSystem.Object> arguments) =>
            ServerRpc.Handle(__instance.SubjectId, __instance.Cast<IRMICallable>(), methodName, arguments, false);
    }

    [HarmonyPatch]
    public static class Rpc_StaticNetworkedObject_Everywhere
    {
        public static System.Reflection.MethodBase TargetMethod() => ServerRpc.PickOverload(typeof(StaticNetworkedObject), "InvokeMethodEverywhere");
        public static bool Prefix(StaticNetworkedObject __instance, string methodName, Il2CppReferenceArray<Il2CppSystem.Object> arguments) =>
            ServerRpc.Handle(__instance.SubjectId, __instance.Cast<IRMICallable>(), methodName, arguments, true);
    }

    [HarmonyPatch]
    public static class Rpc_StaticNetworkedObject_Remotely
    {
        public static System.Reflection.MethodBase TargetMethod() => ServerRpc.PickOverload(typeof(StaticNetworkedObject), "InvokeMethodRemotely");
        public static bool Prefix(StaticNetworkedObject __instance, string methodName, Il2CppReferenceArray<Il2CppSystem.Object> arguments) =>
            ServerRpc.Handle(__instance.SubjectId, __instance.Cast<IRMICallable>(), methodName, arguments, false);
    }
}
