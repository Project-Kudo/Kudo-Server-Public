// Players who are still connected but not in the round being played: eliminated, now on their results screen.
//
// After a round, the players who got through reconnect for the next one and the server opens it with them. The ones
// who were eliminated stay on their results screen ("10 QUALIFIED!", Exit / View Names) with their old connection
// open, but nothing was sent on it any more, and after ~30 s their game gave up: "Connection to the Server timed
// out". Every 3 s each such connection now gets a NullEvent, a message the game
// reads and ignores, so it stays happy until the player presses Exit and leaves on their own. Dropped after 10 min.
using System;
using System.Collections.Generic;
using Il2CppFG.Common;
using Il2CppFG.Common.Messages;
using MelonLoader;
using UnityEngine;

namespace KudoServer
{
    public static class Lingering
    {
        private class Conn { public GameConnection C; public float Since = -1f; public bool Logged; }
        private static readonly Dictionary<IntPtr, Conn> _all = new Dictionary<IntPtr, Conn>();
        private static float _next;
        private const float Every = 3f, GiveUpAfter = 600f;

        public static void Track(GameConnection c)
        {
            if (c == null) return;
            if (_all.TryGetValue(c.Pointer, out var x)) { x.C = c; x.Since = -1f; x.Logged = false; return; }
            _all[c.Pointer] = new Conn { C = c };
        }

        public static void Forget(GameConnection c) { if (c != null) _all.Remove(c.Pointer); }

        public static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _next || _all.Count == 0) return;
            _next = now + Every;
            var drop = new List<IntPtr>();
            foreach (var kv in _all)
            {
                var x = kv.Value;
                try
                {
                    if (x.C == null || !x.C.IsConnected) { drop.Add(kv.Key); continue; }
                    // in a round that's being played: normal traffic. Once a round is over, nothing else is sent to anyone
                    // until the next one starts, so everyone still connected gets the keep-alive. (25 Oct: a player eliminated
                    // in Egg Scramble with only bots through, nobody came back for a next round, they were still "in" the
                    // finished round so got nothing, and timed out 40 s later on the qualification screen.)
                    if (Lobby.Find(x.C) != null && !Round.Ended) { x.Since = -1f; x.Logged = false; continue; }
                    if (x.Since < 0f) x.Since = now;
                    string who = Kudo.NameOf(x.C) ?? "a player";
                    if (now - x.Since > GiveUpAfter)
                    {
                        MelonLogger.Msg($"[lobby] {who} has been on the results screen for {GiveUpAfter / 60f:0} min: closing their connection");
                        try { x.C.Disconnect(EnumDisconnectReason.NotReadyToPlay); } catch { }
                        drop.Add(kv.Key);
                        continue;
                    }
                    var ev = new GameMessageServerEventGeneric(GameMessageServerEventGeneric.EventType.NullEvent);
                    ev.Data = new GameMessageGenericPayload();
                    x.C.SendUnreliable(ev);
                    if (!x.Logged) { x.Logged = true; MelonLogger.Msg($"[lobby] {who} is {(Lobby.Find(x.C) != null ? "on the end-of-round screens" : "not in this round (eliminated)")}: keeping their connection alive"); }
                }
                catch (Exception e) { drop.Add(kv.Key); MelonLogger.Warning("[lobby] keep-alive failed: " + e.Message); }
            }
            foreach (var k in drop) _all.Remove(k);
        }
    }
}
