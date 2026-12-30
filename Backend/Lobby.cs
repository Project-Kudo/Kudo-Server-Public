// Several real players in one round.
//
// Before, the server had one client: every CONNECT reset the round, and the player spawns were sent to that one
// connection. Now each round gathers its players first:
//
//   1. The first CONNECT of a round starts it (new show or the next round of the show). Later CONNECTs join it.
//      Every client gets its own player id and the round's game data.
//   2. When every expected player has asked for its spawn (or WaitSeconds after the first one asked), the roster is
//      made ONCE: every real player and every bot gets a net id, a start spot and a server-side body, and every client
//      is sent every spawn (its own player as "yours", everybody else's as someone else's).
//      A player who asks after that (slow loading) is added on the spot: everyone gets their spawn, they get everyone's.
//   3. The round starts when everyone in the roster is ready to play (or WaitSeconds after the roster went out).
//
// How many players to expect: the Kudo backend says how many seats the match has (Kudo.ExpectedPlayers); for the
// next round of a show, the real players who got through; without a backend, -fgplayers N (default 1).
using System;
using System.Collections.Generic;
using Il2CppFG.Common;
using MelonLoader;
using UnityEngine;

namespace KudoServer
{
    public static class Lobby
    {
        public class Client
        {
            public GameConnection Conn;
            public uint PlayerId;
            public string Name = "";
            public FG_NetworkID FgNetId;
            public bool SpawnRequested, Spawned, IntroSent, Ready;
            public bool Spectator, Loaded;     // watching (eliminated earlier in the show): no bean, not waited for; level loaded
            public uint NetId;                 // its player object, once spawned
            public float LastHeard;            // when its game last sent anything (see Lobby.CheckSilent)
            public float JoinedAt;             // when it connected for this round (see Lobby.CheckStuckLoading)
            public bool SilentWarned;
        }

        public static readonly List<Client> Clients = new List<Client>();
        public static bool RosterSent, StartSent;
        public static float FirstConnectAt = -1f, FirstSpawnAskAt = -1f, RosterAt = -1f;
        public static int NextRoundExpected = -1;          // real players who got through last round
        private static uint _nextPlayerId = 1;

        public static float WaitSeconds
        {
            get
            {
                float.TryParse(Mod.ArgValue("-fgwait") ?? "", System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out float w);
                // 60 s (was 25): one player's game froze ~30 s on its loading screen and took a minute to load
                // Egg Scramble (30 Oct); after 25 s the round started without them and they joined 20 s into it.
                // Everyone else waits on their loading screen meanwhile; -fgwait N to change it.
                return w > 0f ? w : 60f;
            }
        }

        public static int Expected
        {
            get
            {
                // a later round of the show: the real players who got through (not Show.Continuing: that flag is
                // already cleared by the time the round opens, so it used to wait for everyone who started the show)
                if (Show.RoundNumber > 1 && NextRoundExpected > 0) return NextRoundExpected;
                if (Kudo.Enabled && Kudo.ExpectedPlayers > 0) return Kudo.ExpectedPlayers;
                int.TryParse(Mod.ArgValue("-fgplayers") ?? "1", out int n);
                return Math.Max(1, n);
            }
        }

        // A player whose game sends NOTHING any more (frozen, crashed, lost its network) while the round plays. Its
        // connection stays up until the network times it out (~30 s), and everything sent to it piles up unacked in
        // the server's one outgoing queue; past 500 messages the game's own send code (UnityNetworkingGameConnection.
        // CheckTransportQueueOk, host-wide) stops sending to EVERYONE until that connection is gone. 1 Nov, Perfect
        // Match: FrutigerRabbit's game went silent at 15:25:40, the server went quiet for every player from 15:26:08
        // to his timeout at 15:26:15.7, and the "stand on this fruit" screen reached everyone after the tiles dropped.
        // A working game always talks (pings every few seconds, movement): 10 s of silence while playing = gone.
        private static float _silentAt;
        public static void CheckSilent()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _silentAt) return;
            _silentAt = now + 0.5f;
            if (!Round.Running) return;
            foreach (var cl in Clients.ToArray())
            {
                if (cl.Conn == null || cl.LastHeard <= 0f) continue;
                if (!cl.Ready && !(cl.Spectator && cl.Loaded)) continue;
                float quiet = now - cl.LastHeard;
                if (quiet < 5f) { cl.SilentWarned = false; continue; }
                if (!cl.SilentWarned) { cl.SilentWarned = true; MelonLogger.Msg($"[net] {cl.Name}{(cl.Spectator ? " (spectating)" : "")}: nothing from their game for {quiet:0.0} s"); }
                // (spectators: logged only for now, not known yet whether a watching game keeps talking)
                if (cl.Spectator || quiet < 10f) continue;
                MelonLogger.Warning($"[net] {cl.Name}: nothing from their game for {quiet:0.0} s (frozen or gone): disconnected, so what's queued for them can't stall the server for everyone");
                try { cl.Conn.Disconnect(EnumDisconnectReason.TimeoutDueToInactivity); } catch (System.Exception e) { MelonLogger.Warning("[net] disconnect failed: " + e.Message); }
                cl.LastHeard = now + 30f;                                    // (once: the disconnect comes back through handleDisconnection)
            }
        }

        // A game that connected for a round and never finished loading it (never asked for its bean). 1 Nov, six times in
        // rounds 2+, always a different player (mostly Jinxed / Egg Scramble): the game keeps pinging but sits on the
        // round's intro screen forever, through the whole round, and alone in a show nothing ever starts (Pickle97x,
        // 3 min on Egg Scramble's "waiting" screen). After 90 s (slow loaders still get in late before that) it's
        // disconnected: its game drops back to the menu with a message instead of hanging, and the backend lets it queue.
        private static float _stuckAt;
        public static void CheckStuckLoading()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _stuckAt) return;
            _stuckAt = now + 1f;
            foreach (var cl in Clients.ToArray())
            {
                if (cl.Spectator || cl.SpawnRequested || cl.Conn == null || cl.JoinedAt <= 0f || now - cl.JoinedAt < 90f) continue;
                MelonLogger.Warning($"[lobby] {cl.Name}: connected {now - cl.JoinedAt:0} s ago and their game never finished loading the round (heard from them {now - cl.LastHeard:0.0} s ago): disconnected");
                cl.JoinedAt = -1f;                                           // (once)
                try { cl.Conn.Disconnect(EnumDisconnectReason.NotReadyToPlay); } catch (System.Exception e) { MelonLogger.Warning("[lobby] disconnect failed: " + e.Message); }
            }
        }

        public static void Reset()
        {
            Clients.Clear();
            RosterSent = StartSent = false;
            FirstConnectAt = FirstSpawnAskAt = RosterAt = -1f;
            _nextPlayerId = 1;
        }

        public static Client Find(GameConnection c)
        {
            if (c == null) return null;
            foreach (var x in Clients) if (x.Conn != null && x.Conn.Pointer == c.Pointer) return x;
            return null;
        }

        public static Client Add(GameConnection c, string name, bool spectator = false)
        {
            var x = Find(c);
            if (x != null) return x;
            x = new Client { Conn = c, PlayerId = _nextPlayerId++, Name = name ?? "", Spectator = spectator, LastHeard = Time.realtimeSinceStartup, JoinedAt = Time.realtimeSinceStartup };
            Clients.Add(x);
            if (FirstConnectAt < 0f) FirstConnectAt = Time.realtimeSinceStartup;
            return x;
        }

        public static int CountSpawnAsks() { int n = 0; foreach (var x in Clients) if (x.SpawnRequested) n++; return n; }

        /// time to make the roster: everyone expected asked, or we've waited long enough for the rest
        public static bool RosterDue()
        {
            if (RosterSent || FirstSpawnAskAt < 0f) return false;
            int asked = CountSpawnAsks(), players = 0;
            foreach (var x in Clients) if (!x.Spectator) players++;
            if (asked >= Expected && asked == players) return true;
            return Time.realtimeSinceStartup - FirstSpawnAskAt >= WaitSeconds;
        }

        public static bool StartDue()
        {
            if (!RosterSent || StartSent) return false;
            bool all = true; int n = 0;
            foreach (var x in Clients) { if (!x.Spawned || x.Spectator) continue; n++; if (!x.Ready) all = false; }   // (spectators aren't waited for)
            if (n > 0 && all) return true;
            return RosterAt > 0f && Time.realtimeSinceStartup - RosterAt >= WaitSeconds;
        }

        public static string Describe()
        {
            var parts = new List<string>();
            foreach (var x in Clients) parts.Add($"{x.Name}#{x.PlayerId}{(x.Spectator ? " spectating" : "")}{(x.SpawnRequested ? " asked" : "")}{(x.Spawned ? " spawned" : "")}{(x.Ready ? " ready" : "")}");
            return $"{Clients.Count}/{Expected} player(s): {string.Join(", ", parts)}";
        }
    }
}

namespace KudoServer
{
    // Evidence for the stall above: the game's send code checks the server's one outgoing queue before every flush and
    // sends nothing to anyone while it's over its limit (500). Logged (at most once a second) with who's gone quiet.
    [HarmonyLib.HarmonyPatch(typeof(Il2CppFG.Common.UnityNetworkingGameConnection), "CheckTransportQueueOk")]
    public static class SendGateLog
    {
        private static float _at; private static int _logs;
        public static void Postfix(bool __result)
        {
            if (__result) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _at || _logs >= 60) return;
            _at = now + 1f; _logs++;
            var quiet = new System.Collections.Generic.List<string>();
            foreach (var cl in Lobby.Clients) { float q = now - cl.LastHeard; if (q >= 2f) quiet.Add($"{cl.Name} {q:0}s"); }
            MelonLoader.MelonLogger.Warning("[net] the server's outgoing queue is over the game's limit: NOTHING is being sent to anyone" +
                                            (quiet.Count > 0 ? $" (quiet games: {string.Join(", ", quiet)})" : ""));
        }
    }
}
