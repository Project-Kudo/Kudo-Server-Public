// Who carries what (Egg Scramble, Ball Hogs), told to every client.
//
// A client never learns from us who is carrying an egg: on everyone else's screen an egg a bot or another player holds
// is just a loose egg. So their client mod treated it as loose: walked up to it and "picked it up" (only on their own
// screen: the server said "already carried", 130 times in a row in one round, 28 Oct), or, standing next to it,
// simulated it itself and stopped taking the server's position for it, so it sat on the ground while someone ran off
// with it. Now every pick-up and drop on the server (bots and players alike) goes out as mod instruction 203:
//   iParam1 = the object's net id, fParam1 = the carrier's net id, fParam2 = 1 picked up / 0 dropped
// (net ids here are small: 1000s for beans, 20000s for objects, exact in a float). The client mod (CarrySync.cs) keeps
// its hands off what someone else holds, and drops what it picked up if the server gave it to someone else.
using System;
using System.Collections.Generic;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;

namespace KudoServer
{
    public static class CarrySync
    {
        public const byte ModCarry = 203;
        private static readonly Dictionary<uint, uint> _carrier = new Dictionary<uint, uint>();
        private static readonly Dictionary<uint, float> _resentAt = new Dictionary<uint, float>();

        public static uint NetIdOf(Component c)
        {
            try
            {
                var net = c == null ? null : (c.GetComponent<MPGNetObject>() ?? c.GetComponentInParent<MPGNetObject>());
                return net == null ? 0u : net.netID_.m_NetworkID;
            }
            catch { return 0u; }
        }

        public static void Started(CarryObject co, FallGuysCharacterController by)
        {
            uint obj = NetIdOf(co), who = NetIdOf(by);
            if (obj == 0 || who == 0) return;
            _carrier[obj] = who;
            ServerMode.SendModInstruction(ModCarry, (int)obj, who, 1f);
        }

        public static void Stopped(CarryObject co, FallGuysCharacterController by)
        {
            uint obj = NetIdOf(co);
            if (obj == 0) return;
            uint who = NetIdOf(by);
            if (who == 0) _carrier.TryGetValue(obj, out who);
            _carrier.Remove(obj);
            ServerMode.SendModInstruction(ModCarry, (int)obj, who, 0f);
        }

        /// <summary>A client is holding something the server says someone else has: tell it again who (at most twice a
        /// second per object), so that client lets go.</summary>
        public static void Resend(uint obj)
        {
            if (!_carrier.TryGetValue(obj, out uint who)) return;
            float now = Time.realtimeSinceStartup;
            if (_resentAt.TryGetValue(obj, out float at) && now - at < 0.5f) return;
            _resentAt[obj] = now;
            ServerMode.SendModInstruction(ModCarry, (int)obj, who, 1f);
        }

        public static void Clear() { _carrier.Clear(); _resentAt.Clear(); }
    }

    [HarmonyPatch(typeof(CarryObject), nameof(CarryObject.OnStartCarry))]
    public static class CarrySyncStartPatch
    {
        public static void Postfix(CarryObject __instance, FallGuysCharacterController carriedBy)
        {
            if (!ServerMode.Active) return;
            try { CarrySync.Started(__instance, carriedBy); } catch (Exception e) { MelonLogger.Warning("[carry] sync: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(CarryObject), nameof(CarryObject.OnStopCarry))]
    public static class CarrySyncStopPatch
    {
        public static void Postfix(CarryObject __instance, FallGuysCharacterController droppedBy)
        {
            if (!ServerMode.Active) return;
            try { CarrySync.Stopped(__instance, droppedBy); } catch (Exception e) { MelonLogger.Warning("[carry] sync: " + e.Message); }
        }
    }
}
