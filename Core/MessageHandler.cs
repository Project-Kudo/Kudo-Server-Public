using System;
using System.Linq;
using System.Collections.Generic;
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
    // Implements the client's two-method message processor interface.
    // INetworkMessageProcessor is generated as a CLASS here, so it cannot be listed as a base type.
    // The interface is attached through RegisterTypeOptions.Interfaces; the methods below just have to match its names.
    public class LoggingProcessor : Il2CppSystem.Object
    {
        public LoggingProcessor(IntPtr ptr) : base(ptr) { }

        public LoggingProcessor() : base(ClassInjector.DerivedConstructorPointer<LoggingProcessor>())
        {
            ClassInjector.DerivedConstructorBody(this);
        }

        private static int _pings;

        public void processMessage(GameConnection pFrom, GameMessageBase msg)
        {
            // getGameMessageType() is the real message kind; compare by name so we do not depend on enum member access
            string kind = msg.getGameMessageType().ToString();
            try { var heard = Lobby.Find(pFrom); if (heard != null) heard.LastHeard = Time.realtimeSinceStartup; } catch { }
            try
            {
                switch (kind)
                {
                    case "GMT_CLIENT_CONNECT_CLIENT": HandleConnect(pFrom, msg); return;
                    case "GMT_PING": HandlePing(pFrom, msg); return;
                    case "GMT_CLIENT_MOTORTASKS": Round.OnMotorTasks(pFrom, msg); return;
                    case "GMT_CLIENT_REQUEST_SPAWN_PLAYER": HandleSpawnRequest(pFrom, msg); return;
                    case "GMT_CLIENT_REQUEST_GENERIC": Admin.Handle(pFrom, msg); return;
                    case "GMT_CLIENT_OBJECT_TRANSFORM": Players.OnClientObjectTransform(msg, pFrom); return;
                    case "GMT_CLIENT_SET_READY":
                    {
                        var r = msg.TryCast<GameMessageClientSetReady>();
                        string state = r == null ? "?" : r.readinessState.ToString();
                        MelonLogger.Msg($"[server] <- CLIENT_SET_READY state={state}");
                        OnReadiness(pFrom, state);
                        return;
                    }
                    default:
                        MelonLogger.Msg($"[server] <- {kind} (not handled yet)");
                        return;
                }
            }
            catch (Exception e)
            {
                MelonLogger.Error($"[server] error while handling {kind}: {e}");
            }
        }

        private static void HandleConnect(GameConnection from, GameMessageBase msg)
        {
            var c = msg.TryCast<GameMessageClientConnectClient>();
            if (c == null) { MelonLogger.Warning("[server] CONNECT_CLIENT could not be cast"); return; }
            Lingering.Track(from);
            MelonLogger.Msg($"[server] <- CONNECT name='{c.playerName}' netId={c.playerNetworkID.m_NetworkID} " +
                            $"protocol={c.NetworkProtocolVersion()} spectate={c.wantsToSpectate} locals={c.numLocalPlayers} " +
                            $"type={c.clientType} commit='{c.commitHash}' tokenLen={(c.entryToken == null ? 0 : c.entryToken.Length)}");

            // A new round starts with the first player who connects after the last round (or show) ended. The
            // players of a round connect one after another; they all join that round.
            bool newRound = Lobby.Clients.Count == 0 || Round.Ended || (Lobby.StartSent && !Round.Running);
            // Spectators: players eliminated earlier in the show, sent back with a spectator ticket (Round.EndRound).
            // They watch: no bean, nobody waits for them, and they can come in while a round is playing.
            bool spectate = c.wantsToSpectate;
            if (spectate && newRound && !Show.Continuing)
            {
                // nothing to watch: the show is over (or never started)
                MelonLogger.Warning($"[lobby] {c.playerName} wants to spectate but there's no show going on: refused");
                try { from.Disconnect(EnumDisconnectReason.TooManyPlayersInLobby); } catch { }
                return;
            }
            if (!newRound && Lobby.StartSent && !spectate)
            {
                // the round is already playing: no joining halfway through
                MelonLogger.Warning($"[lobby] {c.playerName} connected while the round is playing: refused");
                Kudo.Refused(c.entryToken, "came while a round was playing");
                try { from.Disconnect(EnumDisconnectReason.TooManyPlayersInLobby); } catch { }
                return;
            }
            // The show is waiting for the players who got through (Show.Continuing) and this game has no admission
            // ticket: it isn't one of them (a relaunched game, a fresh queue join). It used to open the next round as
            // the start of a NEW show: round 1, every bot back, and the players coming back with their tickets landed
            // in it (1 Nov: Pickle97x, out after Jinxed, relaunched and connected 0.5 s after Fruit Chute ended, so the
            // Jump Showdown final turned into a new show's knockout_gauntlet_01 with 54 bots). Refused; the show ends on its own if nobody comes back.
            if (newRound && Show.Continuing && !spectate && c.roundAdmissionTicket == null)
            {
                MelonLogger.Warning($"[lobby] {c.playerName} connected without a ticket while the show waits for its players: refused");
                Kudo.Refused(c.entryToken, "no ticket for the next round");
                try { from.Disconnect(EnumDisconnectReason.TooManyPlayersInLobby); } catch { }
                return;
            }
            if (newRound)
            {
                ResetRoundState();
                Lobby.Reset();
                Show.OnPlayerConnected(c.roundAdmissionTicket != null);
                StartPositions.LoadLevelFor(Show.CurrentRound);
                MelonLogger.Msg($"[lobby] round {Show.RoundNumber} ({Show.CurrentRound}) opens, expecting {Lobby.Expected} player(s)");
            }
            var cl = Lobby.Add(from, c.playerName, spectate);
            if (spectate) MelonLogger.Msg($"[lobby] {c.playerName} is back to watch ({Lobby.Describe()})");

            var reply = new GameMessageServerConnectedClient();
            reply.m_responseCode = spectate ? GameMessageServerConnectedClient.EnumConnectionResponse.ECT_SUCCESSFUL_SPECTATOR
                                            : GameMessageServerConnectedClient.EnumConnectionResponse.ECT_SUCCESSFUL_PARTICIPANT;
            reply.m_serverId = 1;
            reply.m_playerIDs = new Il2CppStructArray<uint>(new[] { cl.PlayerId });
            reply.m_episodeGuid = Il2CppSystem.Guid.NewGuid();
            ServerMode.SendReliableSafe(from, reply);
            MelonLogger.Msg($"[server] -> SERVER_CONNECTED_CLIENT {c.playerName} is player {cl.PlayerId} ({Lobby.Describe()})");

            _activeConn = from;
            Kudo.OnConnect(from, c.entryToken);
            if (Mod.ArgValue("-fgsend") != "0") SendGameData(from);
        }

        // Tells the client which round to load. The round id must exist in the client's content (levels_round).
        private static void SendGameData(GameConnection to)
        {
            string roundId = Show.CurrentRound;

            var dur = new GameDurationSettings();
            dur._initialGameDuration = Show.Duration;
            dur._gameTimerVisibility = Show.TimerVisibility;    // seconds left when the timer appears (99999 = always shown)
            dur._lobbyTimeoutRemaining = 10f;

            var opts = new NetworkGameOptions();
            opts._gameDuration = dur;
            opts._roundID = roundId;
            opts._gameLevelSceneVariants = new Il2CppStructArray<byte>(new byte[0]);
            opts._randomSeed = Show.Seed;
            opts._loadingScreenAssetName = "";
            opts._minParticipantsToStart = 1;
            int dummies = Show.DummyRoster != null ? Math.Min(Show.DummyRoster.Count, DummyCount) : DummyCount;
            dummies = Math.Max(0, Math.Min(dummies, LobbySize - Lobby.Expected));
            opts._maxParticipantsToStart = Lobby.Expected + dummies;
            opts._currentParticipantCount = Lobby.Expected + dummies;
            opts.TeamCount = Teams.Count(roundId);
            opts.QualificationPercentage = 100;
            opts.EndRoundIfEnoughTeamsQuit = false;

            var gdo = new GameMessageServerGameDataOptions.GameDataOptions();
            gdo.FromNetworkGameOptions(opts);
            ServerMode.SendReliableSafe(to, new GameMessageServerGameDataOptions(gdo));
            MelonLogger.Msg($"[server] -> SERVER_GAME_DATA_OPTIONS round='{roundId}'");

            ServerMode.SendReliableSafe(to, new GameMessageServerGetReadyForGame());
            MelonLogger.Msg("[server] -> SERVER_GET_READY_FOR_GAME");
        }

        private static uint _nextNetId = 1000;      // server-assigned ids for dynamic objects (scene objects use hashes)

        // The client asks for its player to be created. Nothing is sent yet: the round's roster is made once every
        // expected player has asked (or Lobby.WaitSeconds after the first did), see Lobby.cs.
        private static void HandleSpawnRequest(GameConnection from, GameMessageBase msg)
        {
            var r = msg.TryCast<GameMessageClientRequestSpawnPlayer>();
            if (r == null) { MelonLogger.Warning("[server] REQUEST_SPAWN_PLAYER could not be cast"); return; }
            var cl = Lobby.Find(from);
            if (cl == null) { MelonLogger.Warning($"[server] REQUEST_SPAWN_PLAYER from a connection that isn't in this round ({r._playerName}): ignored"); return; }
            if (cl.Spectator) { MelonLogger.Msg($"[server] REQUEST_SPAWN_PLAYER from {cl.Name}, who is spectating: no bean for them"); return; }
            cl.SpawnRequested = true;
            cl.FgNetId = r._networkID;
            cl.Name = Kudo.NameOf(from) ?? r._playerName;      // Kudo: the account name, not the Steam one
            if (Lobby.FirstSpawnAskAt < 0f) Lobby.FirstSpawnAskAt = Time.realtimeSinceStartup;
            MelonLogger.Msg($"[server] <- REQUEST_SPAWN_PLAYER {cl.Name} (player {cl.PlayerId}) netId={r._networkID.m_NetworkID} ({Lobby.Describe()})");
            if (Lobby.RosterSent) SpawnLate(cl);
            else if (Lobby.RosterDue()) SpawnRoster();
        }

        // Called every frame from Mod.OnUpdate: roster and start when their time has come (waiting for slow players).
        public static void TickPending()
        {
            if (Lobby.RosterDue())
            {
                MelonLogger.Msg($"[lobby] not everyone asked for their spawn after {Lobby.WaitSeconds:0} s: going with {Lobby.CountSpawnAsks()} ({Lobby.Describe()})");
                SpawnRoster();
            }
            if (Lobby.StartDue()) StartRound();
        }

        private struct Slot { public Lobby.Client Owner; public NetObjectSpawnData Data; public string Name; }
        private static readonly System.Collections.Generic.List<Slot> _roster = new System.Collections.Generic.List<Slot>();

        /// every real player who asked and every bot still in the show: made once, sent to every client
        private static void SpawnRoster()
        {
            Lobby.RosterSent = true;
            Lobby.RosterAt = Time.realtimeSinceStartup;
            _roster.Clear();
            string prefab = PrefabInfo.PlayerPrefab;
            int hash = prefab == null ? 0 : PrefabInfo.Candidates(prefab)[0].Item2;
            var reals = new System.Collections.Generic.List<Lobby.Client>();
            foreach (var cl in Lobby.Clients) if (cl.SpawnRequested) reals.Add(cl);
            // a lobby is 60 beans: the real players, then bots up to 60 (-fgdummies is the most bots there can be;
            // 60 or more of them: that many, the lobby grows to fit, see LobbySize). The real players counted are
            // everyone expected to play, not only those whose game has loaded: one that misses the wait comes in late
            // (SpawnLate) into the bean kept for it (25 Nov: 59 bots, 2 players, a slow load, and the round had 61).
            int playing = 0;
            foreach (var cl in Lobby.Clients) if (!cl.Spectator) playing++;
            int players = Math.Max(reals.Count, Math.Max(playing, Lobby.Expected));
            int maxBots = Math.Max(0, Math.Min(DummyCount, LobbySize - players));
            if (players > reals.Count) MelonLogger.Msg($"[lobby] keeping {players - reals.Count} bean(s) for player(s) still loading");
            var dummies = new System.Collections.Generic.List<int>();
            for (int i = 0; i < DummyCount && dummies.Count < maxBots && ServerMode.Active; i++)
                if (Show.DummyRoster == null || Show.DummyRoster.Contains(i)) dummies.Add(i);
            int total = reals.Count + dummies.Count;
            Hoops.Prepare();                              // Hoopsie Daisy: hoops go out with the rest of the world
            var teams = Teams.Plan(Show.CurrentRound, total);
            var tails = Tails.Plan(Show.CurrentRound, total, teams);
            int slot = 0;
            foreach (var cl in reals)
            {
                var data = CreatePlayer(cl.Conn, hash, cl.FgNetId, cl.PlayerId, cl.Name, false, tails.Contains(slot), teams[slot]);
                cl.NetId = data._netID.m_NetworkID;
                _roster.Add(new Slot { Owner = cl, Data = data, Name = cl.Name });
                slot++;
            }
            _dummiesThisRound = 0;
            foreach (int i in dummies)
            {
                string name = BotNames.For(i);
                var data = CreatePlayer(null, hash, new FG_NetworkID((ulong)(900000 + i)), 100u + (uint)i, name, true, tails.Contains(slot), teams[slot]);
                _roster.Add(new Slot { Owner = null, Data = data, Name = name });
                slot++;
                _dummiesThisRound++;
            }
            MelonLogger.Msg($"[lobby] roster: {reals.Count} real player(s) + {_dummiesThisRound} bot(s)");
            foreach (var cl in reals) SendRosterTo(cl);
            // spectators whose level has loaded already: everyone to watch
            foreach (var sp in Lobby.Clients) if (sp.Spectator && sp.Loaded && !sp.Spawned) SendRosterTo(sp);
        }

        /// a client that asked for its spawn after the roster went out (slow loading): spawn it, tell everyone
        private static void SpawnLate(Lobby.Client cl)
        {
            if (cl.Spawned) return;
            string prefab = PrefabInfo.PlayerPrefab;
            int hash = prefab == null ? 0 : PrefabInfo.Candidates(prefab)[0].Item2;
            int teams = Teams.Count(Show.CurrentRound);
            var data = CreatePlayer(cl.Conn, hash, cl.FgNetId, cl.PlayerId, cl.Name, false, false, teams > 0 ? Round.SmallestTeam(teams) : 0);
            cl.NetId = data._netID.m_NetworkID;
            var s = new Slot { Owner = cl, Data = data, Name = cl.Name };
            _roster.Add(s);
            foreach (var other in Lobby.Clients) if (other.Spawned && other != cl) SendSpawn(other.Conn, s.Data, false, s.Name);
            MelonLogger.Msg($"[lobby] {cl.Name} was late: added to the round");
            SendRosterTo(cl);
        }

        private static void SendRosterTo(Lobby.Client cl)
        {
            foreach (var s in _roster) SendSpawn(cl.Conn, s.Data, s.Owner == cl, s.Name);
            cl.Spawned = true;
            // The client's loading state waits for BOTH of these before it reports ObjectsSpawned
            // (StateGameLoading.OnQueuedObjectsSpawned / OnAllParticipantsSpawned, flags +84 / +85).
            LevelObjects.SendPossessables(cl.Conn);               // doors and other networked level objects, with their state
            SendEvent(cl.Conn, 7, "QueuedObjectsSpawned");
            SendEvent(cl.Conn, 1, "AllPlayersSpawned");
            if (Lobby.StartSent)                                  // joined late, the round already started
                ServerMode.SendReliableSafe(cl.Conn, Round.MakeStartGame(0f, Math.Max(1f, Round.EndTime - Time.realtimeSinceStartup)));
        }

        private static void StartRound()
        {
            Lobby.StartSent = true;
            foreach (var cl in Lobby.Clients) if (cl.Spawned) ServerMode.SendReliableSafe(cl.Conn, Round.MakeStartGame(3f, Show.Duration));   // one message object per client
            Round.Start(3f, Show.Duration);
            MelonLogger.Msg($"[server] -> SERVER_START_GAME (countdown 3 s, {Show.Duration} s round): {Lobby.Describe()}, {_dummiesThisRound} bot(s)");
        }

        // -fgdummies N: extra server-made players that stand around (no client). Each round gets a fresh set.
        private static int _dummiesThisRound;
        /// beans in a round, real players + bots (-fglobby N, default 60). Asking for more bots than a lobby holds
        /// (-fgdummies 60 and up; the real game never had more than 60) lifts it to
        /// the game's own network limit (FG_NetworkManager.MaxPlayers = 200): that many bots on top of the real players
        public static int LobbySize => int.TryParse(Mod.ArgValue("-fglobby") ?? "", out int n) && n > 0 ? Math.Min(n, MaxBeans) : DummyCount >= 60 ? MaxBeans : 60;
        public const int MaxBeans = 200;
        public static int DummiesThisRound => _dummiesThisRound;
        public static int DummyCount
        {
            get { int.TryParse(Mod.ArgValue("-fgdummies") ?? "0", out int n); return Math.Max(0, Math.Min(n, MaxBeans - 1)); }
        }

        private static readonly string[] DummyNames =
        {
            "Dummy Jellybean", "Dummy Wobbles", "Dummy Tumble", "Dummy Bonk", "Dummy Splat", "Dummy Noodle", "Dummy Flop",
            "Dummy Pudding", "Dummy Gumdrop", "Dummy Biscuit", "Dummy Sprout", "Dummy Pickle", "Dummy Marshmallow",
        };


        private static void SendEvent(GameConnection to, byte type, string label)
        {
            var ev = new GameMessageServerEventGeneric((GameMessageServerEventGeneric.EventType)type);
            ServerMode.SendReliableSafe(to, ev);
            MelonLogger.Msg($"[server] -> SERVER_EVENT_GENERIC {label} ({type})");
        }

        private static bool _outfitListed;

        // Pick an id that really exists in this build's option lists (CommonConfig): the wanted one if present, else the first.
        private static string Choose<T>(Il2CppSystem.Collections.Generic.List<T> list, string wanted, string label) where T : ItemDefinitionSO
        {
            if (list == null || list.Count == 0) { MelonLogger.Warning($"[server] outfit list '{label}' is empty"); return ""; }
            if (!_outfitListed)
            {
                var ids = new System.Text.StringBuilder();
                for (int i = 0; i < list.Count && i < 8; i++) { var o = list[i]; if (o != null) ids.Append(o.ItemId).Append(", "); }
                MelonLogger.Msg($"[server] {label}: {list.Count} options, first ids: {ids}");
            }
            for (int i = 0; i < list.Count; i++) { var o = list[i]; if (o != null && o.ItemId == wanted) return wanted; }
            for (int i = 0; i < list.Count; i++) { var o = list[i]; if (o != null) return o.ItemId; }
            return "";
        }

        private static string[] PickOutfit()
        {
            var cfgs = Resources.FindObjectsOfTypeAll<CommonConfig>();
            if (cfgs == null || cfgs.Length == 0) return new[] { "ch_fallguy_colour01", "pattern_generic_023", "", "", "", "" };
            var cfg = cfgs[0];
            var outfit = new[]
            {
                Choose(cfg.colourOptions, "ch_fallguy_colour01", "colours"),
                Choose(cfg.patternOptions, "pattern_generic_023", "patterns"),
                Choose(cfg.topCostumes, "top_none_01", "top costumes"),
                Choose(cfg.bottomCostumes, "bottom_none_01", "bottom costumes"),
                "",
                Choose(cfg.faceplateOptions, "face_generic_001", "faceplates"),
            };
            _outfitListed = true;
            return outfit;
        }

        private static readonly System.Random _dummyRng = new System.Random();
        private static string RandomId<T>(Il2CppSystem.Collections.Generic.List<T> list, string fallback) where T : ItemDefinitionSO
        {
            if (list == null || list.Count == 0) return fallback;
            for (int tries = 0; tries < 10; tries++) { var o = list[_dummyRng.Next(list.Count)]; if (o != null) return o.ItemId; }
            return fallback;
        }

        // Bots dress like a lobby of real players (29 Oct): most wear a full costume (matching top + bottom of one set),
        // some only half of one, some a mix of two sets, a few none at all, and rarely the untouched starting look
        // (Bubblegum, plain "Full Body" pattern, no costume, default face). A bot keeps its outfit for the whole show.
        private const string DefaultColour = "colour_generic_001", PlainPattern = "pattern_generic_023", DefaultFace = "face_generic_001";
        private static readonly Dictionary<string, string[]> _botOutfits = new Dictionary<string, string[]>();
        private static int _botOutfitLogs;

        private static List<string> Ids<T>(Il2CppSystem.Collections.Generic.List<T> list, string skipPrefix = null) where T : ItemDefinitionSO
        {
            var r = new List<string>();
            if (list == null) return r;
            // (16 Nov: a bot in top_gatoroboto_01 + bottom_gordon_02 had no legs. A costume piece hides the part of the
            // bean it covers and draws its own; one with nothing to draw in this build (no prefab, not equippable, or a prefab
            // with no mesh: unfinished or unreleased in July 2020) leaves a hole. Bots only wear pieces that are really there.)
            var keep = new List<(string id, int meshes, string why, bool cms)>();
            int withPrefab = 0, noMesh = 0, withCms = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var o = list[i];
                if (o == null || string.IsNullOrEmpty(o.ItemId)) continue;
                if (o.ItemId.Contains("_none_")) continue;
                var co = o.TryCast<CostumeOption>();
                if (co == null) { r.Add(o.ItemId); continue; }
                string why = null; int meshes = -1; bool cms = false; string cmsName = null;
                // (16 Nov: bottom_gordon_02 has a prefab and a mesh on the server, yet the bean had no legs. Maybe it was never
                // put out in the game: is there store data (CMS) for it? Read by reflection: its type lives in an assembly
                // this mod doesn't reference.)
                try
                {
                    var d = typeof(ItemDefinitionSO).GetProperty("CMSData")?.GetValue(co);
                    if (d != null) { cms = true; cmsName = d.GetType().GetProperty("Name")?.GetValue(d) as string; }
                }
                catch { }
                if (cms) withCms++;
                try
                {
                    var pf = co.CostumePrefab;
                    if (pf == null) why = "no prefab";
                    else if (!co.IsEquippable) why = "not equippable";
                    else
                    {
                        withPrefab++;
                        meshes = 0;
                        foreach (var rr in pf.GetComponentsInChildren<Renderer>(true))
                        {
                            var sk = rr.TryCast<SkinnedMeshRenderer>(); var mf = rr.GetComponent<MeshFilter>();
                            if ((sk != null && sk.sharedMesh != null) || (mf != null && mf.sharedMesh != null)) meshes++;
                        }
                        if (meshes == 0) noMesh++;
                        if ((o.ItemId.Contains("gordon") || o.ItemId.Contains("gatoroboto")) && _skippedPieces.Add("?" + o.ItemId))
                        {
                            var sb = new System.Text.StringBuilder($"[bots] outfit piece {o.ItemId}: prefab '{pf.name}' {(pf.activeSelf ? "" : "(inactive) ")}, {meshes} mesh(es), " +
                                                                    $"mask {(co.CostumeMask == null ? "none" : co.CostumeMask.name)}, type {co.CostumeType}, store data {(cms ? $"'{cmsName}'" : "none")}; ");
                            foreach (var rr in pf.GetComponentsInChildren<Renderer>(true))
                            {
                                sb.Append($"'{rr.name}' {rr.GetIl2CppType().Name} {(rr.enabled ? "on" : "OFF")} {(rr.gameObject.activeSelf ? "" : "(inactive) ")}");
                                var sk = rr.TryCast<SkinnedMeshRenderer>();
                                if (sk != null) sb.Append($"mesh '{(sk.sharedMesh == null ? "none" : sk.sharedMesh.name)}' {(sk.sharedMesh == null ? 0 : sk.sharedMesh.vertexCount)} verts, {(sk.bones == null ? -1 : sk.bones.Length)} bones, root '{(sk.rootBone == null ? "none" : sk.rootBone.name)}' ");
                                var mats = rr.sharedMaterials;
                                sb.Append($"{(mats == null ? 0 : mats.Length)} material(s):");
                                if (mats != null) foreach (var mt in mats) sb.Append($" '{(mt == null ? "MISSING" : mt.name)}'{(mt != null && mt.shader != null ? "/" + mt.shader.name : "")}");
                                sb.Append("; ");
                            }
                            MelonLogger.Msg(sb.ToString());
                        }
                    }
                }
                catch (Exception e) { why = e.Message; }
                keep.Add((o.ItemId, meshes, why, cms));
            }
            // (a server with no graphics might not have meshes at all: then "no mesh" says nothing, and isn't held against anyone)
            bool meshesKnown = withPrefab > 0 && noMesh * 2 < withPrefab;
            // and no store data where nearly everything else has it: never put out (only when that tells the two apart)
            bool cmsKnown = keep.Count > 0 && withCms * 10 >= keep.Count * 7;
            if (!_cmsLogged && keep.Count > 0) { _cmsLogged = true; MelonLogger.Msg($"[bots] outfit pieces with store data: {withCms} of {keep.Count}{(cmsKnown ? "" : " (too few to go by)")}"); }
            foreach (var (id, meshes, why, cms) in keep)
            {
                string w = why ?? (meshesKnown && meshes == 0 ? "its prefab has nothing to draw" : null);
                if (w != null) { if (_skippedPieces.Add(id)) MelonLogger.Msg($"[bots] outfit piece {id} left out: {w}"); continue; }
                r.Add(id);
            }
            return r;
        }
        private static readonly HashSet<string> _skippedPieces = new HashSet<string>();

        // Costume pieces that were out in the game before the Season 1 mid-season update (1.07, 15 Sep 2020). This July 2020
        // build also has Season 2 pieces in it (knights, wizards, dragons...) and pieces that were never items at all: with
        // bottom_gordon_02 (there's only a Gordon Headcrab top) a bot had no legs, 16 Nov. Sources: the content file's names,
        // gamerch's Season 1 list, and the dates the collab costumes came out:
        //   at launch (4 Aug): the shop, season rewards, the Big Bad/Pickles launch gifts, the Collector's Pack (Astronaut,
        //   Ecto Pirate, Fairycorn), the Fast Food pack, the Gordon Freeman pre-order costume (+ Headcrab top);
        //   Hotline Miami Jacket 7 Aug, TF2 Scout 13 Aug, Alyx by 20 Aug, Enter the Gungeon, Chell 3 Sep, P-Body,
        //   My Friend Pedro 6 Sep, Gato Roboto 14 Sep.
        // Left out: Gris (27 Sep), Twinklycorn (a later gift), Pirate and Star Guy (Discord gifts, 2021), the 02 food
        // variants and Veggie Dog, Season 2's, The Messenger, and Crash Tester (beta testers only).
        private static readonly HashSet<string> S1Costumes = new HashSet<string>(S1Parts());
        private static IEnumerable<string> S1Parts()
        {
            string[] both =
            {
                "chicken_01", "chicken_02", "caveman_01", "caveman_02", "hotdog_01", "pigeon_01", "dove_01", "sports_01", "sports_02",
                "wolf_01", "wolf_02", "cactus_01", "cactus_02", "pirate_02", "astronaut_01", "unicorn_01",
                "burger_01", "frenchfries_01", "slushie_01",
                "bananawater_01", "bananawater_02", "boxer_01", "boxer_02", "mammoth_01", "mammoth_02", "eggshell_01", "eggshell_02",
                "superhero_01", "superhero_02", "baseball_01", "baseball_02", "duck_01", "duck_02", "ninja_01", "ninja_02",
                "parrot_01", "parrot_02", "pineapple_01", "dino_01", "dino_02", "triceratops_01", "triceratops_02",
                "tucan_01", "tucan_02", "owl_01", "owl_02",
                "underwater_01", "underwater_02", "flowerpot_01", "horse_01", "hmjacket_01", "monkey_01", "tomato_01",
                "hlalyx_01", "bulletkin_01", "portalchell_01", "portalturret_01", "gatoroboto_01", "gordon_01", "pedro_01", "tf2scout_01",
            };
            foreach (var b in both) { yield return "top_" + b; yield return "bottom_" + b; }
            yield return "top_gordon_02";                                          // Gordon Headcrab: a top only
        }
        private static bool _cmsLogged;

        private static string Any(List<string> ids, string fallback) => ids.Count == 0 ? fallback : ids[_dummyRng.Next(ids.Count)];

        private static string[] PickDummyOutfit(string botName = null)
        {
            if (botName != null && _botOutfits.TryGetValue(botName, out var kept)) return (string[])kept.Clone();
            var o = PickOutfit();     // [colour, pattern, top, bottom, full, faceplate]; top/bottom start at "none"
            var cfgs = Resources.FindObjectsOfTypeAll<CommonConfig>();
            if (cfgs == null || cfgs.Length == 0) return o;
            var cfg = cfgs[0];
            // (only items released before the S1 mid-season update)
            var tops = Ids(cfg.topCostumes).Where(S1Costumes.Contains).ToList();
            var bottoms = new HashSet<string>(Ids(cfg.bottomCostumes).Where(S1Costumes.Contains));
            var bottomList = new List<string>(bottoms);
            // a "set" = top_X_NN with its bottom_X_NN
            var sets = new List<string>();
            foreach (var t in tops) if (t.StartsWith("top_") && bottoms.Contains("bottom_" + t.Substring(4))) sets.Add(t.Substring(4));

            string kind;
            int roll = _dummyRng.Next(100);
            if (roll < 4)
            {
                kind = "default";
                o[0] = Choose(cfg.colourOptions, DefaultColour, "colours");
                o[1] = Choose(cfg.patternOptions, PlainPattern, "patterns");
                o[5] = Choose(cfg.faceplateOptions, DefaultFace, "faceplates");
            }
            else
            {
                o[0] = RandomId(cfg.colourOptions, o[0]);
                o[1] = _dummyRng.Next(100) < 20 ? Choose(cfg.patternOptions, PlainPattern, "patterns") : RandomId(cfg.patternOptions, o[1]);
                o[5] = _dummyRng.Next(100) < 70 ? Choose(cfg.faceplateOptions, DefaultFace, "faceplates") : RandomId(cfg.faceplateOptions, o[5]);
                if (roll < 12) kind = "no costume";
                else if (roll < 52 && sets.Count > 0)
                {
                    kind = "full";
                    string set = Any(sets, null);
                    o[2] = "top_" + set; o[3] = "bottom_" + set;
                }
                else if (roll < 76)
                {
                    kind = "one part";
                    if (_dummyRng.Next(2) == 0) o[2] = Any(tops, o[2]); else o[3] = Any(bottomList, o[3]);
                }
                else
                {
                    kind = "mixed";
                    o[2] = Any(tops, o[2]);
                    string b = Any(bottomList, o[3]);
                    for (int tries = 0; tries < 5 && o[2].Length > 4 && b == "bottom_" + o[2].Substring(4); tries++) b = Any(bottomList, o[3]);
                    o[3] = b;
                }
            }
            if (_botOutfitLogs++ < 12) MelonLogger.Msg($"[bots] outfit for {botName ?? "a bot"}: {kind} ({o[2]} / {o[3]}, {o[0]}, {o[1]}, {o[5]})");
            if (botName != null) { if (_botOutfits.Count > 500) _botOutfits.Clear(); _botOutfits[botName] = (string[])o.Clone(); }
            return o;
        }

        // NetworkAwarePlayer.encodeSpawnData is the real encoder the server used; the client's DeserialiseSpawnData reads it back.
        // a real player's own outfit, from their Kudo account (what they picked in the game's customise menu); anything the
        // account doesn't have, or this build doesn't know, stays at the default
        private static string[] PlayerOutfit(GameConnection owner)
        {
            var o = PickOutfit();
            var acc = owner == null ? null : Kudo.Of(owner);
            if (acc == null || acc.Loadout.Count == 0) return o;
            var cfgs = Resources.FindObjectsOfTypeAll<CommonConfig>();
            if (cfgs == null || cfgs.Length == 0) return o;
            var cfg = cfgs[0];
            string Use<T>(Il2CppSystem.Collections.Generic.List<T> list, string field, string cur) where T : ItemDefinitionSO
            {
                if (!acc.Loadout.TryGetValue(field, out var id) || string.IsNullOrEmpty(id) || list == null) return cur;
                // older saves keep the group in front ("costumes_colour_schemes.colour_generic_001"): the build lists bare ids
                int dot = id.LastIndexOf('.');
                if (dot >= 0) id = id.Substring(dot + 1);
                for (int i = 0; i < list.Count; i++) { var x = list[i]; if (x != null && x.ItemId == id) return id; }
                MelonLogger.Msg($"[server] {acc.Name}'s {id} isn't in this build's list: default kept");
                return cur;
            }
            o[0] = Use(cfg.colourOptions, "4", o[0]);
            o[1] = Use(cfg.patternOptions, "5", o[1]);
            o[2] = Use(cfg.topCostumes, "1", o[2]);
            o[3] = Use(cfg.bottomCostumes, "2", o[3]);
            o[5] = Use(cfg.faceplateOptions, "3", o[5]);
            return o;
        }

        // A real player's celebration and emote wheel (25 Nov: celebrations didn't show when you win, and emotes did
        // nothing in a match). The game takes both from the bean's spawn data, not from the account:
        //   - emotes: CustomisationManager.ApplyCustomisationsToFallGuy copies the selections' 4 emote options (EmoteTop/
        //     Right/Bottom/Left) into the bean's MotorFunctionEmote, which plays "FG_Emote_" + the option's animation;
        //     an empty option = the key does nothing (for the player and everyone watching them).
        //   - celebration: ClientGameManager.HandlePlayerBeingSpawned keeps the spawn data's selections (PlayerMetadata);
        //     DisplayVictoryScreen hands the winner's to the VictoryScene, which plays its VictoryPoseOption.
        // We sent "" for all five, so nobody could emote in a round and every winner got the default celebration.
        // Returns victory, emote up, right, down, left (bare item ids this build knows, else "").
        private static string[] PlayerExtras(GameConnection owner)
        {
            var x = new[] { "", "", "", "", "" };
            var acc = owner == null ? null : Kudo.Of(owner);
            if (acc == null) return x;
            var cfgs = Resources.FindObjectsOfTypeAll<CommonConfig>();
            if (cfgs == null || cfgs.Length == 0) return x;
            var cfg = cfgs[0];
            string Find<T>(Il2CppSystem.Collections.Generic.List<T> list, string id, string what) where T : ItemDefinitionSO
            {
                if (string.IsNullOrEmpty(id) || list == null) return "";
                int dot = id.LastIndexOf('.');
                if (dot >= 0) id = id.Substring(dot + 1);
                for (int i = 0; i < list.Count; i++) { var o = list[i]; if (o != null && o.ItemId == id) return id; }
                MelonLogger.Msg($"[server] {acc.Name}'s {what} {id} isn't in this build's list: none");
                return "";
            }
            acc.Loadout.TryGetValue("6", out var victory);                 // LoadoutDto field 6 = punchline (celebration)
            x[0] = Find(cfg.victoryOptions, victory, "celebration");
            for (int slot = 0; slot < 4; slot++)
                x[1 + slot] = acc.Emotes.TryGetValue(slot.ToString(), out var e) ? Find(cfg.emoteOptions, e, "emote") : "";
            return x;
        }

        private static Il2CppStructArray<byte> BuildPlayerSpawnData(FG_NetworkID netId, uint playerId, string playerName, bool dummy = false, bool tail = false, int team = 0, GameConnection owner = null)
        {
            try
            {
                var o = dummy ? PickDummyOutfit(playerName) : PlayerOutfit(owner);
                var x = dummy ? new[] { "", "", "", "", "" } : PlayerExtras(owner);
                MelonLogger.Msg($"[server] outfit: colour='{o[0]}' pattern='{o[1]}' top='{o[2]}' bottom='{o[3]}' faceplate='{o[5]}'" +
                                (dummy ? "" : $" celebration='{x[0]}' emotes='{x[1]}','{x[2]}','{x[3]}','{x[4]}'"));
                int spawnTeam = Teams.IsTeamRound(Show.CurrentRound) ? team : -1;
                var cs = new CustomisationSelections(o[0], o[1], o[2], o[3], o[4], o[5], x[0], "", x[1], x[2], x[3], x[4], spawnTeam);
                MelonLogger.Msg($"[server] resolved options null? colour={cs.ColourOption == null} pattern={cs.PatternOption == null} " +
                                $"top={cs.CostumeTopOption == null} bottom={cs.CostumeBottomOption == null} faceplate={cs.FaceplateOption == null}" +
                                (dummy ? "" : $" celebration={cs.VictoryPoseOption == null} emotes={cs.EmoteTopOption == null}/{cs.EmoteRightOption == null}/" +
                                              $"{cs.EmoteBottomOption == null}/{cs.EmoteLeftOption == null}"));
                // (spawnTeam, worked out above, goes in the spawn data too)
                // the team decides the colour on the client (CustomisationSelections.Deserialise -> colour lookup, IDA 29 Oct):
                // -1 = "no team: use the bean's own colour", 0..n = "team n's colour". We always sent 0, so every bean
                // got team 0's colour: everyone yellow, whatever their loadout (patterns were fine, they don't care).
                var bytes = NetworkAware_Player_NoEditor.NetworkAwarePlayer.encodeSpawnData(
                    netId, playerId, playerName, spawnTeam, "", tail, cs);     // the bool is "accessory enabled" = has a tail
                MelonLogger.Msg($"[server] player spawn data: {bytes.Length} bytes");
                return bytes;
            }
            catch (Exception e)
            {
                MelonLogger.Error("[server] encodeSpawnData failed, sending empty spawn data: " + e);
                return new Il2CppStructArray<byte>(0);
            }
        }

        /// a player in this round: its net id, start spot, spawn data, and its body on the server (made once)
        private static NetObjectSpawnData CreatePlayer(GameConnection owner, int hash, FG_NetworkID netId, uint playerId, string playerName,
                                                      bool dummy, bool tail, int team)
        {
            var data = new NetObjectSpawnData();
            data._netID = new MPGNetID(_nextNetId++);
            data._subNetIDs = new Il2CppStructArray<MPGNetID>(0);
            data._subObjectHashes = new Il2CppSystem.Collections.Generic.List<int>();
            data._spawnObjectType = EnumSpawnObjectType.PLAYER;
            data._hash = hash;                                // hash of the prefab NAME
            var (pos, rot) = StartPositions.Next(Teams.IsTeamRound(Show.CurrentRound) ? team : -1);   // the level's start markers (own team's in team rounds)
            if (tail && Tails.IsJinxRound(Show.CurrentRound) && StartPositions.JinxSpawn(team, out var jp, out var jr)) { pos = jp; rot = jr; }
            data._position = pos;
            data._rotation = rot;
            data._scale = Vector3.one;
            data._playoutBufferModifier = 1f;
            data._syncTransform = true;
            data._spawnData = BuildPlayerSpawnData(netId, playerId, playerName, dummy, tail, team, owner);  // the game's own encoder: network id, player id, name, team, customisation
            data._creationMode = NetObjectSpawnData.EnumCreationMode.Spawn;

            uint id = _nextNetId - 1;
            Round.AddPlayer(owner, id, playerId, playerName, dummy, tail, team);
            if (Teams.IsTeamRound(Show.CurrentRound)) MelonLogger.Msg($"[teams] {playerName} is on team {team}");
            if (tail) MelonLogger.Msg($"[tails] {playerName} starts with {(Tails.IsJinxRound(Show.CurrentRound) ? "the jinx" : "a tail")}");
            if (dummy) Players.SpawnDummy(data, playerName);   // a real physics body the server owns and streams
            else Players.Spawn(data, playerName, owner);       // the server's copy of a real player (followed, and shown to the others)
            return data;
        }

        /// one player's spawn to one client: its own player ("yours", isAuth) or someone else's
        private static void SendSpawn(GameConnection to, NetObjectSpawnData data, bool own, string name)
        {
            var spawn = new GameMessageServerSpawnObject();
            spawn.Init(data, own);
            ServerMode.SendReliableSafe(to, spawn);
            MelonLogger.Msg($"[server] -> SERVER_SPAWN_OBJECT PLAYER netId={data._netID.m_NetworkID} '{name}'{(own ? " (theirs)" : "")}");
        }

        private static void OnReadiness(GameConnection from, string state)
        {
            // Real flow (from the readiness enum): LevelLoaded, ObjectsSpawned, IntroPlaying, IntroComplete, ReadyToPlay.
            var cl = Lobby.Find(from);
            if (cl == null) return;
            // a spectator's level is loaded: send them everyone in it (now, or with everyone else once the roster's made)
            if (cl.Spectator && state == "LevelLoaded" && !cl.Loaded)
            {
                cl.Loaded = true;
                if (Lobby.RosterSent && !cl.Spawned) { SendRosterTo(cl); MelonLogger.Msg($"[lobby] {cl.Name} (spectating) gets everyone in the round"); }
            }
            if (state == "ObjectsSpawned" && !cl.IntroSent)
            {
                cl.IntroSent = true;
                SendEvent(from, 14, "StartIntroCameras");
            }
            if (state == "ReadyToPlay" || state == "IntroComplete")
            {
                cl.Ready = true;
                if (Lobby.StartDue()) StartRound();
                else if (!Lobby.StartSent) MelonLogger.Msg($"[lobby] {cl.Name} is ready, waiting for the others ({Lobby.Describe()})");
            }
        }

        private static void HandlePing(GameConnection from, GameMessageBase msg)
        {
            var ping = msg.TryCast<GameMessagePing>();
            if (ping == null) return;
            if (_pings++ % 30 == 0) MelonLogger.Msg($"[server] <-> PING/PONG (#{_pings})");
            from.SendUnreliable(new GameMessagePong(ping));
        }

        private static GameConnection _activeConn;

        /// <summary>Admin: one more dummy, right now, for everyone in the level.</summary>
        public static string AdminAddDummy()
        {
            if (!Lobby.RosterSent || !ServerMode.Active) return "no game running";
            string prefab = PrefabInfo.PlayerPrefab;
            if (prefab == null) return "player prefab unknown";
            int i = Round.NextDummyIndex();
            string name = BotNames.For(i);
            int teams = Teams.Count(Show.CurrentRound);
            int team = teams > 0 ? Round.SmallestTeam(teams) : 0;
            var data = CreatePlayer(null, PrefabInfo.Candidates(prefab)[0].Item2, new FG_NetworkID((ulong)(900000 + i)), 100u + (uint)i, name, true, false, team);
            _roster.Add(new Slot { Owner = null, Data = data, Name = name });
            foreach (var cl in Lobby.Clients) if (cl.Spawned) SendSpawn(cl.Conn, data, false, name);
            return $"spawned {name}" + (teams > 0 ? $" on team {team}" : "");
        }

        // per-round state; must be cleared on every (re)connect, because the old connection of a between-rounds
        // reconnect doesn't reliably produce a handleDisconnection before the new one arrives
        private static void ResetRoundState()
        {
            ServerMode.ClearClients();
            Directors.Stop();
            Players.Clear();
            CarrySync.Clear();
            ServerMode.ClearRoundObjects();       // same level replayed: drop last round's spawns; a new level resets everything anyway
            StartPositions.Reset();
            LevelObjects.Reset();
            _nextNetId = 1000;
            _roster.Clear();
            Round.Reset();
        }

        public void handleDisconnection(GameConnection netConn)
        {
            Lingering.Forget(netConn);
            var cl = Lobby.Find(netConn);
            if (cl == null)
            {
                // a connection from an earlier round (between rounds the old connection often closes after the new one
                // has already arrived), or one we refused
                MelonLogger.Msg("[server] a connection that isn't in this round closed, ignoring");
                return;
            }
            Lobby.Clients.Remove(cl);
            bool through = cl.Spectator || Round.IsQualifiedNetId(cl.NetId);     // (spectators come back between rounds too)
            MelonLogger.Msg($"[server] {cl.Name} disconnected ({Lobby.Clients.Count} left in the round)");
            Kudo.OnDisconnect(netConn, Show.Continuing && through);     // between rounds they come back with their ticket
            if (Round.Running && cl.NetId != 0 && Round.IsPlayingNetId(cl.NetId)) Round.EliminateByNetId(cl.NetId, "left the game");
            if (_activeConn != null && netConn != null && _activeConn.Pointer == netConn.Pointer)
                _activeConn = Lobby.Clients.Count > 0 ? Lobby.Clients[0].Conn : null;
            if (Lobby.Clients.Count == 0)
            {
                MelonLogger.Msg("[server] nobody left: round reset");
                ResetRoundState();
                Lobby.Reset();
            }
        }
    }
}
