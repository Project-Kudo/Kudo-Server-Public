// Talking to the Project Kudo backend (when this server was started by it: -kudobackend <url> -kudoserverid <id>
// -kudosecret <secret>). Without those arguments none of this runs and the server behaves like before.
//
//   ready      hosting started, the backend can send players here
//   heartbeat  every 15 s (the backend stops servers that go quiet)
//   ticket     a client connected with an entry token: which account is it? (unknown tickets are disconnected)
//   round      round over: who got through / won (stats, crowns)
//   left       a player left for good
//   done       the show is over (or nobody came back): the backend stops this server
//
// HTTP calls run on the thread pool; anything that touches the game is queued back to the main thread.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Il2CppFG.Common;
using MelonLoader;
using UnityEngine;

namespace KudoServer
{
    public static class Kudo
    {
        public static readonly string Base = Mod.ArgValue("-kudobackend");
        private static readonly string ServerId = Mod.ArgValue("-kudoserverid") ?? "";
        private static readonly string Secret = Mod.ArgValue("-kudosecret") ?? "";
        public static bool Enabled => !string.IsNullOrEmpty(Base);
        /// real players the backend seated on this server (from the ticket answers)
        public static int ExpectedPlayers;

        public class Account
        {
            public string Id, Name, Role;
            public Dictionary<string, string> Loadout = new Dictionary<string, string>();   // LoadoutDto field -> item id
            public Dictionary<string, string> Emotes = new Dictionary<string, string>();    // emote slot 0-3 -> item id
        }

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        private static readonly ConcurrentQueue<Action> _main = new ConcurrentQueue<Action>();
        private static readonly Dictionary<IntPtr, Account> _byConn = new Dictionary<IntPtr, Account>();
        private static readonly HashSet<IntPtr> _connected = new HashSet<IntPtr>();
        private static float _nextBeat, _emptySince = -1f;
        private static bool _done, _everConnected;

        private static async Task<JsonElement?> Post(string path, object body)
        {
            try
            {
                var payload = new Dictionary<string, object> { ["serverId"] = ServerId };
                foreach (var p in body.GetType().GetProperties()) payload[p.Name] = p.GetValue(body);
                var req = new HttpRequestMessage(HttpMethod.Post, Base.TrimEnd('/') + "/api/gs" + path)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                };
                req.Headers.Add("x-kudo-secret", Secret);
                var res = await Http.SendAsync(req).ConfigureAwait(false);
                string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) { MelonLogger.Warning($"[kudo] {path}: backend said {(int)res.StatusCode} {text}"); return null; }
                return JsonDocument.Parse(text).RootElement.Clone();
            }
            catch (Exception e) { MelonLogger.Warning($"[kudo] {path} failed: {e.Message}"); return null; }
        }

        private static void Fire(string path, object body) { if (Enabled) _ = Post(path, body); }

        public static void Ready()
        {
            if (!Enabled) return;
            MelonLogger.Msg($"[kudo] run by the backend at {Base} as server {ServerId}");
            Fire("/ready", new { });
        }

        /// called every frame from Mod.OnUpdate
        public static void Tick()
        {
            while (_main.TryDequeue(out var a)) { try { a(); } catch (Exception e) { MelonLogger.Warning("[kudo] " + e.Message); } }
            if (!Enabled || _done) return;
            float now = Time.realtimeSinceStartup;
            if (now >= _nextBeat) { _nextBeat = now + 15f; Fire("/heartbeat", new { round = Show.CurrentRound }); }
            // players disconnect between rounds and come back; nobody back within 90 s = the show is over
            if (_everConnected && _connected.Count == 0)
            {
                if (_emptySince < 0f) _emptySince = now;
                else if (now - _emptySince > 90f) { MelonLogger.Msg("[kudo] nobody has come back for 90 s: telling the backend we're done"); Done(); }
            }
            else _emptySince = -1f;
        }

        public static void OnConnect(GameConnection conn, string ticket)
        {
            if (conn == null) return;
            _connected.Add(conn.Pointer);
            _everConnected = true;
            if (!Enabled) return;
            IntPtr key = conn.Pointer;
            _ = Task.Run(async () =>
            {
                var r = await Post("/ticket", new { ticket = ticket ?? "" });
                _main.Enqueue(() =>
                {
                    if (r is JsonElement j && j.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                    {
                        var a = new Account { Id = j.GetProperty("accountId").GetString(), Name = j.GetProperty("username").GetString(), Role = j.GetProperty("role").GetString() };
                        if (j.TryGetProperty("expected", out var ex) && ex.TryGetInt32(out int n) && n > 0) ExpectedPlayers = n;
                        // their outfit (LoadoutDto field number -> item id: 1 top, 2 bottom, 3 faceplate, 4 colour, 5 pattern)
                        if (j.TryGetProperty("loadout", out var lo) && lo.ValueKind == JsonValueKind.Object)
                            foreach (var kv in lo.EnumerateObject()) if (kv.Value.ValueKind == JsonValueKind.String) a.Loadout[kv.Name] = kv.Value.GetString();
                        // their emote wheel (slot 0-3 = up, right, down, left -> item id)
                        if (j.TryGetProperty("emotes", out var em) && em.ValueKind == JsonValueKind.Object)
                            foreach (var kv in em.EnumerateObject()) if (kv.Value.ValueKind == JsonValueKind.String) a.Emotes[kv.Name] = kv.Value.GetString();
                        _byConn[key] = a;
                        // (the lobby had the name the game sent: the account's from here on)
                        var lc = Lobby.Find(conn); if (lc != null) lc.Name = a.Name;
                        MelonLogger.Msg($"[kudo] connection is {a.Name} ({a.Role})");
                    }
                    else
                    {
                        MelonLogger.Warning("[kudo] a client connected with a ticket the backend doesn't know: disconnecting it");
                        try { conn.Disconnect(EnumDisconnectReason.Cheating); } catch { }
                    }
                });
            });
        }

        /// a game this server turned away: the backend takes it out of the show (its next Play goes to the normal queue)
        public static void Refused(string ticket, string why)
        {
            if (string.IsNullOrEmpty(ticket)) return;
            Fire("/refused", new { ticket, why });
        }

        public static void OnDisconnect(GameConnection conn, bool comingBack)
        {
            if (conn == null) return;
            _connected.Remove(conn.Pointer);
            if (_byConn.TryGetValue(conn.Pointer, out var a))
            {
                _byConn.Remove(conn.Pointer);
                if (!comingBack) Fire("/left", new { accountId = a.Id });
            }
        }

        public static Account Of(GameConnection conn) => conn != null && _byConn.TryGetValue(conn.Pointer, out var a) ? a : null;
        public static string NameOf(GameConnection conn) => Of(conn)?.Name;
        public static string AccountIdOf(GameConnection conn) => Of(conn)?.Id;

        /// admin commands (F1 panel) only from Kudo admins when the backend runs this server
        public static bool MayAdmin(GameConnection conn) => !Enabled || Of(conn)?.Role == "admin";

        public struct Result { public string AccountId; public bool Qualified, Won; public int Position, Players, TeamPosition, TeamScore; public float TailPercent; }

        public static void RoundOver(string round, int roundNumber, List<Result> results)
        {
            if (!Enabled) return;
            var list = new List<Dictionary<string, object>>();
            foreach (var r in results)
                if (!string.IsNullOrEmpty(r.AccountId))
                    list.Add(new Dictionary<string, object> { ["accountId"] = r.AccountId, ["qualified"] = r.Qualified, ["won"] = r.Won,
                                                              ["position"] = r.Position, ["players"] = r.Players, ["teamPosition"] = r.TeamPosition,
                                                              ["teamScore"] = r.TeamScore, ["tailPercent"] = r.TailPercent });
            Fire("/round", new { round, roundNumber, results = list });
        }

        /// <summary>The anti-cheat caught someone (AntiCheat.cs): the backend logs it and posts it to the Discord log channel.</summary>
        public static void Cheat(string accountId, string name, string round, string what, bool acted)
        {
            if (!Enabled) return;
            Fire("/cheat", new { accountId = accountId ?? "", name = name ?? "", round = round ?? "", what, acted });
        }

        public static void Done()
        {
            if (!Enabled || _done) return;
            _done = true;
            Fire("/done", new { });
        }
    }
}
