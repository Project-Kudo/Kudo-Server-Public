// Round rules, "quick" version: the server checks the players' reported positions against the level's own
// finish-zone and elimination-volume colliders (the level is loaded in this instance) and sends the results.
//  - race rounds (the level has a COMMON_ObjectiveReachEndZone): reaching it qualifies; the round ends when the
//    qualification spots are filled or the timer runs out; whoever hasn't finished is eliminated.
//  - rounds without an end zone: touching a COMMON_PlayerEliminationVolume eliminates (survival), the rest qualify at time-out.
// Options: -fgqualifypct <n> (default: by round type, see Show.QualifyPercent), -fgnounspawn (keep qualified and eliminated players in the level),
//          -fgwinstatus complete|next (episode status sent to qualified players, default complete).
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
    public static class Round
    {
        private enum PState { Playing, Qualified, Eliminated }

        private class Player
        {
            public GameConnection Conn;
            public uint NetId, PlayerId;
            public string Name;
            public PState State = PState.Playing;
            public float FinishTime;
            public Vector3 LastPos;
            public bool HasSpawnPos;
            public Vector3 SpawnPos;
            public int CheckpointIdx = -1;
            public CheckpointZone Checkpoint;
            public float NextRespawnAllowed;
            public bool Dummy;              // server-made player with no client (testing teams/tails alone)
            public bool HasTail;            // tail rounds: holding a tail at the end = qualified
            public float TailSafeUntil;     // just got a tail: can't lose it again straight away
            public uint LastGrab;
            public int Team;
            // tail rounds: someone grabbed us while our tail was protected and is still holding on: they get it when the
            // protection ends (first come, first served)
            public uint Waiter; public float WaiterSeen;
            public uint WaitingOn;          // (as the grabber) whose protected tail we're holding on to
            public float TailTime;          // tail rounds: seconds spent holding a tail (Tail Tag medals: % of the round)
        }

        private class CheckpointShape { public CheckpointZone Zone; public int Index; public System.Collections.Generic.List<Bounds> Bounds = new System.Collections.Generic.List<Bounds>(); }
        private static readonly System.Collections.Generic.List<Bounds> _respawnVolumes = new System.Collections.Generic.List<Bounds>();
        private static readonly System.Collections.Generic.List<CheckpointShape> _checkpoints = new System.Collections.Generic.List<CheckpointShape>();
        private class TeleportShape { public Bounds B; public Collider C; public COMMON_TeleportTarget Target; }
        private static readonly System.Collections.Generic.List<TeleportShape> _teleports = new System.Collections.Generic.List<TeleportShape>();
        private const float FallbackFallDepth = 60f;   // levels with no fall volume at all: this far under your spawn = fell off

        private static readonly System.Collections.Generic.Dictionary<uint, Player> _players =
            new System.Collections.Generic.Dictionary<uint, Player>();
        private static readonly System.Collections.Generic.List<Bounds> _endZones = new System.Collections.Generic.List<Bounds>();
        public static System.Collections.Generic.List<Bounds> FinishZones => _endZones;
        private static readonly System.Collections.Generic.List<Bounds> _elimVolumes = new System.Collections.Generic.List<Bounds>();
        private static bool _shapesLoaded, _running, _ended;
        private static bool _crownRound;      // Fall Mountain: a crown to grab, one winner, everyone else out
        public static bool Running => _running && !_ended;
        public static bool Ended => _ended;
        public static int PlayerCount => _players.Count;
        public static float GoTime => _goTime;
        public static float EndTime => _endTime;
        private static float _goTime, _endTime, _lastPosLog;
        private static int _target;

        public static void AddPlayer(GameConnection conn, uint netId, uint playerId, string name, bool dummy = false, bool tail = false, int team = 0)
        {
            _players[netId] = new Player { Conn = conn, NetId = netId, PlayerId = playerId, Name = name, Dummy = dummy, HasTail = tail, Team = team };
        }

        // ---- admin panel ----
        public static uint NetIdOf(GameConnection c) => PlayerOf(c)?.NetId ?? 0;
        private static Player PlayerOf(GameConnection c)
        {
            foreach (var p in _players.Values)
                if (!p.Dummy && p.Conn != null && c != null && p.Conn.Pointer == c.Pointer) return p;
            foreach (var p in _players.Values) if (!p.Dummy) return p;       // single player: it's you
            return null;
        }

        public static int NextDummyIndex()
        {
            int max = -1;
            foreach (var p in _players.Values) if (p.Dummy) max = Math.Max(max, (int)p.PlayerId - 100);
            return max + 1;
        }

        public static int SmallestTeam(int teams)
        {
            var sizes = new int[teams];
            foreach (var p in _players.Values) if (p.Team >= 0 && p.Team < teams) sizes[p.Team]++;
            int best = 0;
            for (int t = 1; t < teams; t++) if (sizes[t] < sizes[best]) best = t;
            return best;
        }

        public static string AdminQualify(GameConnection c)
        {
            var p = PlayerOf(c);
            if (p == null || !_running || _ended) return "no round running";
            if (p.State != PState.Playing) return "you're not playing";
            Qualify(p);
            return "qualified you";
        }

        public static string AdminEliminate(GameConnection c)
        {
            var p = PlayerOf(c);
            if (p == null || !_running || _ended) return "no round running";
            if (p.State != PState.Playing) return "you're not playing";
            Eliminate(p, "admin");
            return "eliminated you";
        }

        public static string AdminQualifyTeam(GameConnection c)
        {
            var p = PlayerOf(c);
            if (p == null || !_running || _ended) return "no round running";
            if (!Teams.IsTeamRound(Show.CurrentRound)) return "not a team round";
            QualifyTeam(p.Team, true);
            return $"qualified team {p.Team}";
        }

        public static string AdminEndRound()
        {
            if (!_running || _ended) return "no round running";
            EndRound("ended from the admin panel");
            return "round ended";
        }

        public static string AdminSetTimeLeft(float seconds)
        {
            if (!_running || _ended) return "no round running";
            float now = Time.realtimeSinceStartup;
            _endTime = Math.Max(now, _goTime) + Math.Max(1f, seconds);
            SyncClientTimer();
            return $"time left: {_endTime - Math.Max(now, _goTime):0} s";
        }

        public static string AdminAddTime(float seconds)
        {
            if (!_running || _ended) return "no round running";
            float now = Time.realtimeSinceStartup;
            return AdminSetTimeLeft(_endTime - Math.Max(now, _goTime) + seconds);
        }

        // GMT_SERVER_EVENT_GENERIC GameTimeSynchronisation -> ClientGameManager.HandleGameTimeSynchronise(countdown, gameTime)
        private static void SyncClientTimer()
        {
            float now = Time.realtimeSinceStartup;
            float countdown = Math.Max(0f, _goTime - now);
            float left = Math.Max(0f, _endTime - Math.Max(now, _goTime));
            ServerMode.SendEvent(GameMessageServerEventGeneric.EventType.GameTimeSynchronisation,
                                 d => { d.FloatParam1 = countdown; d.FloatParam2 = left; });
        }

        public static string AdminGiveTail(GameConnection c)
        {
            var p = PlayerOf(c);
            if (p == null) return "no round running";
            if (p.HasTail) return "you already have a tail";
            p.HasTail = true;
            p.TailSafeUntil = Time.realtimeSinceStartup + Tails.ProtectSeconds;
            Broadcast(new GameMessageServerEnableTagAccessory(new MPGNetID(p.NetId)));
            return "gave you a tail";
        }

        public static string AdminTakeTail(GameConnection c)
        {
            var p = PlayerOf(c);
            if (p == null) return "no round running";
            if (!p.HasTail) return "you have no tail";
            foreach (var o in _players.Values)
                if (o != p && !o.HasTail && o.State == PState.Playing)
                {
                    p.HasTail = false; o.HasTail = true;
                    Broadcast(new GameMessageServerTagPlayer(new MPGNetID(p.NetId), new MPGNetID(o.NetId)));
                    return $"your tail went to {o.Name}";
                }
            return "nobody without a tail to hand it to";
        }

        public static string AdminRemoveDummies()
        {
            int n = 0;
            foreach (var p in new System.Collections.Generic.List<Player>(_players.Values))
            {
                if (!p.Dummy) continue;
                Broadcast(new GameMessageServerUnspawnObject(new MPGNetID(p.NetId)));
                Players.Despawn(p.NetId);
                _players.Remove(p.NetId);
                n++;
            }
            return $"removed {n} dummy player(s)";
        }

        // ---- teams ----
        private static readonly System.Collections.Generic.HashSet<int> _teamsDone = new System.Collections.Generic.HashSet<int>();

        /// <summary>START_GAME with the team setup: how many teams, who's in which, starting scores.</summary>
        public static GameMessageServerStartGame MakeStartGame(float countdown, float duration)
        {
            int teams = Teams.Count(Show.CurrentRound);
            var msg = new GameMessageServerStartGame(countdown, duration, teams, _players.Count);
            if (teams > 0)
            {
                var scores = new Il2CppSystem.Collections.Generic.List<int>();
                for (int t = 0; t < teams; t++) scores.Add(0);
                msg.InitialTeamScores = scores;
                var assign = new Il2CppSystem.Collections.Generic.Dictionary<MPGNetID, int>();
                foreach (var p in _players.Values) assign[new MPGNetID(p.NetId)] = p.Team;
                msg.TeamAssignments = assign;
            }
            return msg;
        }

        private static bool TeamHasPlayers(int team) { foreach (var p in _players.Values) if (p.Team == team) return true; return false; }

        /// <summary>The level says a team made it (ServerActions.MarkTeamAsSuccessful).</summary>
        public static void QualifyTeam(int team, bool despawn = true)
        {
            if (!_running || _ended || !Teams.IsTeamRound(Show.CurrentRound) || !_teamsDone.Add(team)) return;
            MelonLogger.Msg($"[teams] team {team} made it");
            foreach (var p in _players.Values)
                if (p.Team == team && p.State == PState.Playing)
                {
                    p.State = PState.Qualified;
                    p.FinishTime = Time.realtimeSinceStartup - _goTime;
                    Broadcast(Progress(p.PlayerId, true));
                    if (despawn)
                    {
                        // like finishing a race: the bean leaves the level and you spectate the others
                        Broadcast(new GameMessageServerUnspawnObject(new MPGNetID(p.NetId)));
                        Players.Despawn(p.NetId);
                    }
                }
            BroadcastCounts();
            int teams = 0;
            for (int t = 0; t < Teams.Count(Show.CurrentRound); t++) if (TeamHasPlayers(t)) teams++;
            if (_teamsDone.Count >= teams - Teams.Eliminated) EndRound("enough teams made it");
        }

        // ---- overtime ----
        // 19 Nov: there was no overtime on a tie, it just picked a team to eliminate. There should be 30 seconds of
        // overtime. The game has it: each level's GameRules say whether a tie at the end goes to overtime, for how
        // long and whether it's sudden death (Fall Ball's: yes, 30 s, sudden death, text "level_overtime_fall_ball"), and
        // the server tells your game with GMT_SERVER_EVENT_GENERIC GameTimeAddOvertime (FloatParam1 = the time on the
        // clock from now: ClientGameManager.HandleGameTimeAddOvertime sets the timer to it, marks the session as in
        // overtime and your game shows the overtime message). Sudden death: the round ends as soon as the tie is broken.
        // Still tied when overtime runs out: another one, up to 10 (5 minutes on top); only still tied after all that
        // is a team picked at random.
        private static bool _overtime, _suddenDeath;
        private static int _overtimes;
        private const int MaxOvertimes = 10;
        public static bool InOvertime => _overtime;

        // the teams still in it, lowest score first, and how many of them go out (as SettleTeams does it)
        private static System.Collections.Generic.List<int> TeamsByScore(out int outCount)
        {
            int n = Teams.Count(Show.CurrentRound);
            var left = new System.Collections.Generic.List<int>();
            for (int t = 0; t < n; t++) if (TeamHasPlayers(t) && !_teamsDone.Contains(t)) left.Add(t);
            left = left.OrderBy(t => ServerMode.TeamScore(t)).ToList();
            outCount = Math.Min(Teams.Eliminated, Math.Max(0, left.Count - (_teamsDone.Count == 0 ? 1 : 0)));
            return left;
        }

        // is who goes out down to a tie? (the last team out and the first team through on the same score)
        private static bool TieAtTheCut()
        {
            if (!Teams.IsTeamRound(Show.CurrentRound)) return false;
            var left = TeamsByScore(out int outCount);
            return outCount > 0 && outCount < left.Count && ServerMode.TeamScore(left[outCount - 1]) == ServerMode.TeamScore(left[outCount]);
        }

        // 19 Nov: overtime for all the other modes too. The levels' own rules (read off the level files) have
        // overtime on for every team mode, but 15 s and not sudden death (Egg Scramble, Rock'n'Roll, Team Tail Tag,
        // Hoarders, Jinxed, Hoopsie Legends); only Fall Ball has 30 s, sudden death. Ours: every team round tied at the end
        // gets 30 s, sudden death only where the level says so (a goal ends Fall Ball; in the others the scores change all
        // the time, so they play the 30 s out). A level without rules (Chicken Chase in this build) gets the same.
        private const float OvertimeSeconds = 30f;
        private static bool StartOvertime()
        {
            if (_overtimes >= MaxOvertimes || !Teams.IsTeamRound(Show.CurrentRound) || !TieAtTheCut()) return false;
            _overtimes++;
            GameRules rules = null;
            try { foreach (var r in UnityEngine.Object.FindObjectsOfType<GameRules>()) if (r != null && StartPositions.InLevel(r)) { rules = r; break; } } catch { }
            bool allow = false, sudden = false; float amount = 0f;
            if (rules != null) try { allow = rules.AllowOvertime; sudden = rules.SuddenDeathOvertime; amount = rules.OvertimeAmount; } catch { }
            _overtime = true; _suddenDeath = sudden;
            float now = Time.realtimeSinceStartup;
            _endTime = now + OvertimeSeconds;
            ServerMode.SendEvent(GameMessageServerEventGeneric.EventType.GameTimeAddOvertime, d => d.FloatParam1 = OvertimeSeconds);
            var sb = new System.Text.StringBuilder();
            for (int t = 0; t < Teams.Count(Show.CurrentRound); t++) if (TeamHasPlayers(t)) sb.Append(sb.Length == 0 ? "" : "-").Append(ServerMode.TeamScore(t));
            string level = rules == null ? "the level has no rules" : $"the level says overtime {(allow ? "on" : "off")}, {amount:0} s{(sudden ? ", sudden death" : "")}";
            RoundLog($"[round] tied ({sb}) when time ran out: {(_overtimes > 1 ? $"overtime {_overtimes}, another " : "")}{OvertimeSeconds:0} s of overtime{(sudden ? ", sudden death (the first score that breaks the tie ends it)" : "")} ({level})");
            return true;
        }

        // time up in a team round: the lowest-scoring team(s) that haven't already made it go out
        private static void SettleTeams()
        {
            int n = Teams.Count(Show.CurrentRound);
            var left = new System.Collections.Generic.List<int>();
            for (int t = 0; t < n; t++) if (TeamHasPlayers(t) && !_teamsDone.Contains(t)) left.Add(t);
            // lowest score first; ties broken at random (a tie at the end goes to overtime first when the level's rules
            // allow it: StartOvertime; this is for one still tied after it)
            var rng = new System.Random();
            for (int i = left.Count - 1; i > 0; i--) { int k = rng.Next(i + 1); (left[i], left[k]) = (left[k], left[i]); }
            left = left.OrderBy(t => ServerMode.TeamScore(t)).ToList();
            int outCount = Math.Min(Teams.Eliminated, Math.Max(0, left.Count - (_teamsDone.Count == 0 ? 1 : 0)));
            for (int i = 0; i < left.Count; i++)
            {
                int t = left[i];
                bool lost = i < outCount;
                RoundLog($"[teams] team {t}: {ServerMode.TeamScore(t)} point(s) -> {(lost ? "eliminated" : "qualified")}");
                foreach (var p in _players.Values)
                {
                    if (p.Team != t || p.State != PState.Playing) continue;
                    if (lost) Eliminate(p, $"team {t} lost");
                    else { p.State = PState.Qualified; Broadcast(Progress(p.PlayerId, true)); }
                }
            }
        }

        // Tail rounds: grabbing someone who has a tail while you don't steals it (GMT_SERVER_TAG_PLAYER: the client
        // moves the tail from the "tagged" player to the "tagging" one, with the effects and the on-screen text).
        public static void OnPlayerGrab(uint grabberId, uint targetId)
        {
            string round = Show.CurrentRound;
            if (!Tails.UsesAccessory(round) || !_running || _ended || Time.realtimeSinceStartup < _goTime) return;
            if (!_players.TryGetValue(grabberId, out var g)) return;
            float now = Time.realtimeSinceStartup;
            // still holding the one whose tail was protected: keep our place in the queue (the steal happens in Tick)
            if (targetId != 0 && targetId == g.LastGrab && g.WaitingOn == targetId)
            {
                if (_players.TryGetValue(targetId, out var held) && held.Waiter == g.NetId) held.WaiterSeen = now;
                return;
            }
            if (targetId == g.LastGrab) return;
            g.LastGrab = targetId; g.WaitingOn = 0;
            if (targetId == 0 || !_players.TryGetValue(targetId, out var v)) return;
            if (g.State != PState.Playing || v.State != PState.Playing) return;
            bool teamRound = Teams.IsTeamRound(round);
            // no jinxing your own team. Tails: a player can take a teammate's tail, as in the real game; our
            // bots don't (TailTag.cs never goes for one, and leaves teammates out of its fumbled grabs)
            if (teamRound && g.Team == v.Team && Tails.IsJinxRound(round)) return;
            if (Tails.IsJinxRound(round)) { Jinx(g, v); return; }
            if (g.HasTail) { MelonLogger.Msg($"[tails] {g.Name} grabbed {v.Name} but already has a tail"); return; }
            if (!v.HasTail) { MelonLogger.Msg($"[tails] {g.Name} grabbed {v.Name}, who has no tail"); return; }
            if (now < v.TailSafeUntil)
            {
                // protected for now: whoever grabbed first and keeps holding gets it when the protection runs out
                // (25 Oct: holding on all through the protection got you nothing, and someone grabbing later won)
                if (v.Waiter == 0 || now - v.WaiterSeen > 0.3f) { v.Waiter = g.NetId; v.WaiterSeen = now; MelonLogger.Msg($"[tails] {g.Name} grabbed {v.Name} while the tail is protected: holding on for it"); }
                if (v.Waiter == g.NetId) g.WaitingOn = v.NetId;
                return;
            }
            if (v.Waiter != 0 && v.Waiter != g.NetId && now - v.WaiterSeen < 0.3f && _players.TryGetValue(v.Waiter, out var first) && first.State == PState.Playing && !first.HasTail)
            {
                MelonLogger.Msg($"[tails] {g.Name} grabbed {v.Name}, but {first.Name} was holding on first");
                g.LastGrab = 0;                          // (look again if they're still holding once it's settled)
                return;
            }
            Steal(g, v);
        }

        private static void Steal(Player g, Player v)
        {
            v.HasTail = false; v.Waiter = 0;
            g.HasTail = true; g.WaitingOn = 0;
            g.TailSafeUntil = Time.realtimeSinceStartup + Tails.ProtectSeconds;
            Broadcast(new GameMessageServerTagPlayer(new MPGNetID(v.NetId), new MPGNetID(g.NetId)));
            MelonLogger.Msg($"[tails] {g.Name} stole {v.Name}'s tail ({CountTails()} tail(s) in play)");
            if (Teams.IsTeamRound(Show.CurrentRound)) UpdateAccessoryScores();
        }

        // the protection just ran out on someone who's being held: the one holding on gets the tail now
        private static void TickTailWaiters()
        {
            if (!_running || _ended || !Tails.IsTailRound(Show.CurrentRound)) return;
            float now = Time.realtimeSinceStartup;
            foreach (var v in _players.Values)
            {
                if (v.Waiter == 0) continue;
                if (!v.HasTail || v.State != PState.Playing) { v.Waiter = 0; continue; }
                if (now - v.WaiterSeen > 0.3f) { v.Waiter = 0; continue; }       // they let go
                if (now < v.TailSafeUntil) continue;
                if (_players.TryGetValue(v.Waiter, out var g) && g.State == PState.Playing && !g.HasTail && g.WaitingOn == v.NetId) Steal(g, v);
                else v.Waiter = 0;
            }
        }

        private static void ReassignTail(Player from)
        {
            var pool = new System.Collections.Generic.List<Player>();
            bool team = Teams.IsTeamRound(Show.CurrentRound);
            foreach (var o in _players.Values)
                if (o != from && o.State == PState.Playing && !o.HasTail && (!team || o.Team == from.Team)) pool.Add(o);
            if (pool.Count == 0 && team)
                foreach (var o in _players.Values) if (o != from && o.State == PState.Playing && !o.HasTail) pool.Add(o);
            if (pool.Count == 0) { MelonLogger.Msg($"[tails] {from.Name} left with a tail and nobody's left to give it to"); return; }
            var to = pool[new System.Random().Next(pool.Count)];
            from.HasTail = false;
            to.HasTail = true;
            to.TailSafeUntil = Time.realtimeSinceStartup + Tails.ProtectSeconds;
            Broadcast(new GameMessageServerTagPlayer(new MPGNetID(from.NetId), new MPGNetID(to.NetId)));
            MelonLogger.Msg($"[tails] {from.Name} left with a tail: it goes to {to.Name} ({CountTails()} tail(s) in play)");
            if (team) UpdateAccessoryScores();
        }

        // Jinxed: a jinxed grabber jinxes an un-jinxed opponent (the infected manager turns the grabbed one's jinx on)
        private static void Jinx(Player g, Player v)
        {
            if (!g.HasTail || v.HasTail) return;
            if (Time.realtimeSinceStartup < v.TailSafeUntil) return;
            v.HasTail = true;
            Broadcast(new GameMessageServerTagPlayer(new MPGNetID(v.NetId), new MPGNetID(g.NetId)));
            MelonLogger.Msg($"[jinx] {g.Name} (team {g.Team}) jinxed {v.Name} (team {v.Team})");
            UpdateAccessoryScores();
            // a team that's completely jinxed is out
            int n = Teams.Count(Show.CurrentRound), alive = 0, populated = 0;
            for (int t = 0; t < n; t++)
            {
                if (!TeamHasPlayers(t)) continue;
                populated++;
                foreach (var p in _players.Values) if (p.Team == t && p.State == PState.Playing && !p.HasTail) { alive++; break; }
            }
            if (populated > 1 && alive <= populated - Teams.Eliminated) EndRound("a team is fully jinxed");
        }

        /// <summary>Team score for tail/jinx team rounds: tails held (Team Tail Tag) or players NOT jinxed (Jinxed).</summary>
        public static void UpdateAccessoryScores()
        {
            string round = Show.CurrentRound;
            int n = Teams.Count(round);
            if (n == 0 || !Tails.UsesAccessory(round)) return;
            bool jinx = Tails.IsJinxRound(round);
            for (int t = 0; t < n; t++)
            {
                int s = 0;
                foreach (var p in _players.Values)
                    if (p.Team == t && p.State == PState.Playing && (jinx ? !p.HasTail : p.HasTail)) s++;
                ServerMode.SetTeamScore(t, s);
            }
        }

        private static int CountTails() { int n = 0; foreach (var p in _players.Values) if (p.HasTail && p.State == PState.Playing) n++; return n; }

        private static int CountReal(PState s) { int n = 0; foreach (var p in _players.Values) if (!p.Dummy && p.State == s) n++; return n; }

        // Dummies stand where physics leaves them. Same fall rules as players, read from their server body.
        private static float _nextDummyCheck;
        private static void TickDummies()
        {
            if (!_running || _ended || Time.realtimeSinceStartup < _goTime || Time.realtimeSinceStartup < _nextDummyCheck) return;
            _nextDummyCheck = Time.realtimeSinceStartup + 0.25f;
            foreach (var p in new System.Collections.Generic.List<Player>(_players.Values))
            {
                if (!p.Dummy || p.State != PState.Playing) continue;
                if (!Players.TryGetPosition(p.NetId, out Vector3 pos)) continue;
                if (!p.HasSpawnPos) { p.HasSpawnPos = true; p.SpawnPos = pos + Vector3.up; }
                p.LastPos = pos;
                if (_endZones.Count == 0)
                    foreach (var b in _elimVolumes)
                        if (b.Contains(pos)) { Eliminate(p, "fell into an elimination volume"); goto next; }
                bool fell = (_respawnVolumes.Count > 0 && InRespawnVolume(pos)) ||
                            (_elimVolumes.Count == 0 && pos.y < p.SpawnPos.y - FallbackFallDepth) || pos.y < -150f;
                if (fell && _respawnVolumes.Count == 0 && _elimVolumes.Count > 0)
                {
                    Eliminate(p, "flung out of the arena");          // a survival level: falling out is losing
                    goto next;
                }
                // Back to the last checkpoint it reached, like a player (it used to be the start line every time: a bot
                // that missed Gate Crash's last jump ran the whole course again)
                UpdateCheckpoint(p, pos, quiet: true);
                if (fell && Time.realtimeSinceStartup >= p.NextRespawnAllowed)
                {
                    p.NextRespawnAllowed = Time.realtimeSinceStartup + 2f;
                    Vector3 to = p.SpawnPos; Quaternion rot = Quaternion.identity;
                    if (p.Checkpoint != null)
                        try { to = p.Checkpoint.GetNextPlayerPosition(); rot = p.Checkpoint.GetNextRotation(); } catch { to = p.SpawnPos; }
                    MelonLogger.Msg($"[round] dummy {p.Name} fell off at {pos}, back to {(p.Checkpoint != null ? $"checkpoint {p.CheckpointIdx}" : "its spawn")}");
                    Players.Teleported(p.NetId, to, rot);
                }
                next:;
            }
        }

        private static void LoadShapes()
        {
            if (_shapesLoaded) return;
            _shapesLoaded = true;
            try
            {
                foreach (var ez in UnityEngine.Object.FindObjectsOfType<COMMON_ObjectiveReachEndZone>())
                    if (StartPositions.InLevel(ez))
                    foreach (var c in ez.GetComponentsInChildren<Collider>(true)) _endZones.Add(c.bounds);
                foreach (var g in UnityEngine.Object.FindObjectsOfType<COMMON_GrabToQualify>())
                    if (StartPositions.InLevel(g)) _crownRound = true;
                foreach (var ev in UnityEngine.Object.FindObjectsOfType<COMMON_PlayerEliminationVolume>())
                    if (StartPositions.InLevel(ev))
                    foreach (var c in ev.GetComponentsInChildren<Collider>(true)) _elimVolumes.Add(c.bounds);
            }
            catch (Exception e) { MelonLogger.Warning("[round] reading level zones failed: " + e.Message); }
            LoadCheckpoints();
            try { WallGuysWalls.Apply(); } catch (Exception e) { MelonLogger.Warning("[wallguys] walls: " + e.Message); }
            MelonLogger.Msg($"[round] level has {_endZones.Count} finish zone collider(s) and {_elimVolumes.Count} elimination volume(s) -> " +
                            (_crownRound ? "a crown to grab: one winner" : _endZones.Count > 0 ? "race rules" : "survival rules"));
            foreach (var b in _endZones) MelonLogger.Msg($"[round]   finish zone center {b.center} size {b.size}");
        }

        // CheckpointManager = the "fell off the map" volume; its zones are the respawn checkpoints, in course order
        private static void LoadCheckpoints()
        {
            try
            {
                foreach (var cm in UnityEngine.Object.FindObjectsOfType<CheckpointManager>())
                {
                    if (!StartPositions.InLevel(cm)) continue;
                    var vol = cm._collisionVolume;
                    if (vol != null) _respawnVolumes.Add(vol.bounds);
                    else foreach (var c in cm.GetComponents<Collider>()) _respawnVolumes.Add(c.bounds);
                    var zones = cm._checkpointZones;
                    if (zones == null) continue;
                    for (int i = 0; i < zones.Length; i++)
                    {
                        var z = zones[i];
                        if (z == null) continue;
                        var cs = new CheckpointShape { Zone = z, Index = i };
                        foreach (var c in z.GetComponentsInChildren<Collider>(true)) cs.Bounds.Add(c.bounds);
                        _checkpoints.Add(cs);
                    }
                }
            }
            catch (Exception e) { MelonLogger.Warning("[round] reading checkpoints failed: " + e.Message); }
            try
            {
                foreach (var tv in UnityEngine.Object.FindObjectsOfType<COMMON_TeleportVolume>())
                {
                    if (!StartPositions.InLevel(tv)) continue;
                    var target = tv._teleportTarget;
                    foreach (var c in tv.GetComponentsInChildren<Collider>(true))
                    {
                        _teleports.Add(new TeleportShape { B = c.bounds, C = c, Target = target });
                        MelonLogger.Msg($"[round]   teleport volume '{tv.gameObject.name}' center {c.bounds.center} size {c.bounds.size} -> " +
                                        (target == null ? "no target" : $"'{target.gameObject.name}' at {target.transform.position}"));
                    }
                }
            }
            catch (Exception e) { MelonLogger.Warning("[round] reading teleport volumes failed: " + e.Message); }
            MelonLogger.Msg($"[round] {_respawnVolumes.Count} respawn volume(s), {_checkpoints.Count} checkpoint(s), {_teleports.Count} teleport volume(s)" +
                            (_respawnVolumes.Count + _teleports.Count == 0 && _elimVolumes.Count == 0 ? $" -> fallback: respawn when {FallbackFallDepth} m under spawn" : ""));
            foreach (var b in _elimVolumes) MelonLogger.Msg($"[round]   elimination volume center {b.center} size {b.size}");
            foreach (var b in _respawnVolumes) MelonLogger.Msg($"[round]   respawn volume center {b.center} size {b.size}");
        }

        private static void UpdateCheckpoint(Player p, Vector3 pos, bool quiet = false)
        {
            foreach (var cs in _checkpoints)
            {
                if (cs.Index <= p.CheckpointIdx) continue;   // only move forward
                foreach (var b in cs.Bounds)
                    if (b.Contains(pos))
                    {
                        p.CheckpointIdx = cs.Index;
                        p.Checkpoint = cs.Zone;
                        if (!quiet) MelonLogger.Msg($"[round] {p.Name} reached checkpoint {cs.Index} ('{cs.Zone.gameObject.name}')");
                        break;
                    }
            }
        }

        private static bool InsideCollider(Collider c, Vector3 pos)
        {
            if (c == null) return true;
            try
            {
                var mc = c.TryCast<MeshCollider>();                         // (C# 'is' doesn't see IL2CPP subtypes)
                if (mc != null && !mc.convex) return true;                  // ClosestPoint needs a convex shape; bounds already matched
                return (c.ClosestPoint(pos) - pos).sqrMagnitude < 0.0001f;
            }
            catch { return true; }
        }

        /// <summary>Would standing here get you sent back or knocked out (a respawn or elimination volume)?</summary>
        public static bool IsDeadly(Vector3 pos)
        {
            if (_respawnVolumes.Count > 0 && InRespawnVolume(pos)) return true;
            foreach (var b in _elimVolumes) if (b.Contains(pos)) return true;
            return false;
        }

        private static bool InRespawnVolume(Vector3 pos)
        {
            // anything below the volume's top counts: a fast fall can skip the 15 m slab between two snapshots
            foreach (var b in _respawnVolumes)
                if (pos.y <= b.max.y && pos.x >= b.min.x && pos.x <= b.max.x && pos.z >= b.min.z && pos.z <= b.max.z) return true;
            return false;
        }

        // what the real server's IGameStateServerActions.TeleportNetObject does: a server transform flagged IsTeleport
        // every sample in this message through the anti-cheat (AntiCheat.cs); caught = out of the round and reported
        private static bool CheatCheck(Player p, Il2CppSystem.Collections.Generic.List<NetMotorTasksSnapshot> snaps, int n)
        {
            if (!AntiCheat.On) return false;
            string why = null;
            try
            {
                for (int i = 0; i < n && why == null; i++)
                {
                    var c = snaps[i];
                    if (c == null) continue;
                    why = AntiCheat.Check(p.NetId, c.Timestamp._timestamp, c.TransformData.position, NearRespawn(p));
                }
            }
            catch (Exception e) { if (Time.frameCount % 600 == 0) MelonLogger.Warning("[anticheat] check failed: " + e.Message); return false; }
            if (why == null) return false;
            string acc = Kudo.AccountIdOf(p.Conn);
            MelonLogger.Warning($"[anticheat] {p.Name} ({acc ?? "no account"}) {(AntiCheat.LogOnly ? "WOULD BE caught" : "CAUGHT")}: {why}");
            Kudo.Cheat(acc, p.Name, Show.CurrentRound, why, !AntiCheat.LogOnly);
            if (AntiCheat.LogOnly) return false;
            Eliminate(p, "anti-cheat: " + why.Split(':')[0]);
            return true;
        }
        // a spot the server itself puts beans (spawn, a checkpoint, a level teleport's target): a jump there is a respawn
        private static Func<Vector3, bool> NearRespawn(Player p) => pos =>
        {
            if (p.HasSpawnPos && Vector3.Distance(pos, p.SpawnPos) < 8f) return true;
            foreach (var c in _checkpoints) foreach (var b in c.Bounds) if (Vector3.Distance(b.ClosestPoint(pos), pos) < 8f) return true;
            foreach (var t in _teleports) try { if (t.Target != null && Vector3.Distance(t.Target.transform.position, pos) < 10f) return true; } catch { }
            return false;
        };

        private static void Respawn(Player p, float clientTimestamp, COMMON_TeleportTarget target = null)
        {
            p.NextRespawnAllowed = Time.realtimeSinceStartup + 2f;
            Vector3 pos; Quaternion rot = Quaternion.identity;
            if (target != null)
            {
                pos = target.GetNextPlayerPosition();
                try { rot = target.GetNextRotation(); } catch { }
            }
            else if (p.Checkpoint != null)
            {
                pos = p.Checkpoint.GetNextPlayerPosition();
                try { rot = p.Checkpoint.GetNextRotation(); } catch { }
            }
            else pos = p.HasSpawnPos ? p.SpawnPos : p.LastPos + Vector3.up * 30f;
            AntiCheat.ServerTeleported(p.NetId, pos);

            var msg = new GameMessageServerObjectTransform();
            msg.Init(clientTimestamp + 0.05f, new MPGNetID(p.NetId), pos, rot, Vector3.zero, Vector3.zero, TransformFlags.IsTeleport);
            try { ServerMode.SendReliableSafe(p.Conn, msg); } catch (Exception e) { MelonLogger.Warning("[round] respawn send failed: " + e.Message); }
            MelonLogger.Msg($"[round] {p.Name} fell off at {p.LastPos} -> respawn at {pos} (checkpoint {p.CheckpointIdx})");
        }

        public static void Start(float countdown, float duration)
        {
            ServerMode.StartSession(countdown);   // the client's game session clock reads 0 at GO
            Bots.OnNewRound();
            LoadShapes();
            _goTime = Time.realtimeSinceStartup + countdown;
            _endTime = _goTime + duration;
            _overtime = _suddenDeath = false; _overtimes = 0;
            Players.FallBallReset(); ServerMode.FallBallReset();
            _running = true;
            _ended = false;
            float pct = Show.QualifyPercent(Show.CurrentRound);
            _target = Math.Max(1, (int)Math.Ceiling(_players.Count * pct / 100f));
            MelonLogger.Msg($"[round] started: {_players.Count} player(s), {_target} qualification spot(s) ({pct:0}%), {duration} s");
            _requiredSent = -1;
            SendRequired(true);
            UpdateAccessoryScores();              // Team Tail Tag / Jinxed: starting scores
            // (who pushes: real players, and our bots where they push the ball: Rock'n'Roll)
            bool botsPush = Bots.BotsPushBalls(Show.CurrentRound);
            Balls.OnRoundStart(team => { int n = 0; foreach (var p in _players.Values) if ((!p.Dummy || botsPush) && p.Team == team) n++; return n; });
            Directors.OnRoundStart();             // last: the timelines check that the round is running (Perfect Match...)
        }

        public static void OnMotorTasks(GameConnection from, GameMessageBase msg)
        {
            if (!_running || _ended) return;
            var mt = msg.TryCast<GameMessageClientMotorTasks>();
            if (mt == null) return;
            Player p = null;
            var id = mt._netObjectID;
            foreach (var cand in _players.Values) if (id.Equals(cand.NetId)) { p = cand; break; }   // MPGNetID.Equals(uint)
            if (p == null || p.State != PState.Playing) return;
            var snaps = mt._snapShots;
            if (snaps == null || snaps.Count == 0) return;
            // the snapshot list is pooled: only the first NumSnapshots entries are from this message, the rest are stale
            int n = mt.NumSnapshots;
            if (n <= 0 || n > snaps.Count) n = snaps.Count;
            var last = snaps[n - 1];
            if (last == null) return;
            Vector3 pos = last.TransformData.position;
            p.LastPos = pos;
            float stamp = -1f;
            try { stamp = last.Timestamp._timestamp; } catch { }
            Players.SetTarget(p.NetId, pos, last.TransformData.rotation, last.TransformData.velocity, stamp);
            Players.OnClientTasks(p.NetId, snaps, n);        // their inputs into their server copy (what the others see)
            ScanGrabs(p, snaps, n);
            ScanMove(p, snaps, n);
            if (!p.HasSpawnPos) { p.HasSpawnPos = true; p.SpawnPos = pos + Vector3.up * 1f; }

            if (Time.realtimeSinceStartup - _lastPosLog > 3f)
            {
                _lastPosLog = Time.realtimeSinceStartup;
                MelonLogger.Msg($"[round] {p.Name} at {pos}");
            }
            if (Time.realtimeSinceStartup < _goTime) return;   // still in the countdown
            if (!p.Dummy && CheatCheck(p, snaps, n)) return;

            if (_endZones.Count > 0)
            {
                foreach (var b in _endZones)
                    if (b.Contains(pos)) { Qualify(p); return; }
            }
            else
            {
                foreach (var b in _elimVolumes)
                    if (b.Contains(pos)) { Eliminate(p, "fell into an elimination volume"); return; }
            }

            UpdateCheckpoint(p, pos);
            if (Time.realtimeSinceStartup < p.NextRespawnAllowed) return;
            float ts = 0f;
            try { ts = last.Timestamp._timestamp; } catch { }

            if (_respawnVolumes.Count > 0 && InRespawnVolume(pos)) { Respawn(p, ts); return; }

            foreach (var t in _teleports)
            {
                var b = t.B;
                bool inXZ = pos.x >= b.min.x && pos.x <= b.max.x && pos.z >= b.min.z && pos.z <= b.max.z;
                // Fall catchers can have their top flush with the floor you run on (Fruit Chute), and our position
                // is the player's feet. Require being clearly inside: 2 m under the top, inside the real collider
                // shape, or fallen right through it.
                bool inside = inXZ && pos.y < b.max.y - 2f && pos.y >= b.min.y && InsideCollider(t.C, pos);
                bool through = inXZ && pos.y < b.min.y;
                if (inside || through) { Respawn(p, ts, t.Target); return; }
            }

            // levels that eliminate on falling (Hex-a-gone, Jump Club...) drop you through several floors on purpose:
            // only their elimination volume counts, no made-up fall respawn
            if (_respawnVolumes.Count == 0 && _teleports.Count == 0 && _elimVolumes.Count == 0 &&
                p.HasSpawnPos && pos.y < p.SpawnPos.y - FallbackFallDepth)
                Respawn(p, ts);
        }

        // the move task carries the stick direction: lets the server copy keep pushing into things the client is
        // blocked by (a swing, a ball), since the client's own position stops at the surface
        private static void ScanMove(Player p, Il2CppSystem.Collections.Generic.List<NetMotorTasksSnapshot> snaps, int n)
        {
            if (!Players.Enabled) return;
            try
            {
                for (int s = n - 1; s >= 0; s--)
                {
                    var tasks = snaps[s]?._motorTasks;
                    if (tasks == null) continue;
                    foreach (var t in tasks)
                    {
                        var mv = t?.TryCast<Il2CppFG.Common.Character.MotorTaskMove>();
                        if (mv == null) continue;
                        Players.SetDesiredMove(p.NetId, mv.ShouldMove ? mv.DesiredMove : Vector3.zero);
                        return;
                    }
                }
            }
            catch (Exception e) { if (Time.frameCount % 300 == 0) MelonLogger.Warning("[players] move scan failed: " + e.Message); }
        }

        // grab tasks name what is being grabbed by net id (the crown, another player's tail...)
        private static void ScanGrabs(Player p, Il2CppSystem.Collections.Generic.List<NetMotorTasksSnapshot> snaps, int n)
        {
            if (!Players.Enabled) return;
            try
            {
                for (int s = 0; s < n; s++)
                {
                    var tasks = snaps[s]?._motorTasks;
                    if (tasks == null) continue;
                    foreach (var t in tasks)
                    {
                        var carry = t?.TryCast<Il2CppFG.Common.Character.MotorTaskCarry>();
                        if (carry != null)
                        {
                            uint ct = 0;
                            try { if (carry.isRequested && carry.carryTarget != null && carry.carryTarget.IsValid()) ct = carry.carryTarget._carryObjectMPGNetID.m_NetworkID; } catch { }
                            Players.OnCarryTask(p.NetId, ct);
                            continue;
                        }
                        var g = t?.TryCast<Il2CppFG.Common.Character.MotorTaskGrab>();
                        if (g == null) continue;
                        uint target = 0;
                        if (g.isRequested)
                        {
                            if (g.grabTarget != null && g.grabTarget.IsValid) target = g.grabTarget._jtd.objectIdentifier.m_NetworkID;
                            else if (g.playerGrabTarget != null && g.playerGrabTarget.IsValid) target = g.playerGrabTarget._jtd.objectIdentifier.m_NetworkID;
                        }
                        // a ledge to hang on / climb (mantle): named in the same task (Wall Guys boxes: BoxGrab.cs)
                        try
                        {
                            var mg = g.mantleGrabTarget;
                            if (mg != null && mg.IsValid)
                                Players.OnMantleTask(p.NetId, mg._jtd.objectType == Il2CppFG.Common.JointTargetObjectType.Dynamic ? mg._jtd.objectIdentifier.m_NetworkID : 0u);
                        }
                        catch { }
                        OnPlayerGrab(p.NetId, target);          // tail steals (tail rounds only)
                        Players.OnGrabTask(p.NetId, target);
                    }
                }
            }
            catch (Exception e) { if (Time.frameCount % 300 == 0) MelonLogger.Warning("[players] grab scan failed: " + e.Message); }
        }

        // the level's own server code reports results through ServerActions -> here
        public static void QualifyByNetId(uint netId, string why)
        {
            if (!_running || _ended || !_players.TryGetValue(netId, out var p) || p.State != PState.Playing) return;
            MelonLogger.Msg($"[round] level says {p.Name} succeeded ({why})");
            Qualify(p);
            // Fall Mountain: whoever grabs the crown wins, and that's the round (it was counting crown grabs towards every
            // player qualifying, so bot after bot "won" and nothing happened)
            if (!_ended && why != null && why.IndexOf("crown", StringComparison.OrdinalIgnoreCase) >= 0) EndRound($"{p.Name} grabbed the crown");
        }

        public static void EliminateByNetId(uint netId, string why)
        {
            if (!_running || _ended || !_players.TryGetValue(netId, out var p) || p.State != PState.Playing) return;
            Eliminate(p, why);
        }

        public static bool IsPlayingNetId(uint netId) => _players.TryGetValue(netId, out var p) && p.State == PState.Playing;
        /// tail rounds: this bean is playing and holds a tail
        public static bool HasTailNetId(uint netId) => _players.TryGetValue(netId, out var p) && p.State == PState.Playing && p.HasTail;
        /// tail rounds: just got its tail, can't lose it yet
        public static bool TailProtectedNetId(uint netId) => _players.TryGetValue(netId, out var p) && Time.realtimeSinceStartup < p.TailSafeUntil;
        public static bool IsQualifiedNetId(uint netId) => _players.TryGetValue(netId, out var p) && p.State == PState.Qualified;

        /// <summary>Team of a player still in the round, or -1.</summary>
        public static int TeamOfPlaying(uint netId) => _players.TryGetValue(netId, out var p) && p.State == PState.Playing ? p.Team : -1;

        /// <summary>The server teleported this player (level respawn volume): hold off our own fall detection.</summary>
        public static void OnServerTeleport(uint netId, Vector3? to = null)
        {
            if (_players.TryGetValue(netId, out var p)) p.NextRespawnAllowed = Time.realtimeSinceStartup + 2f;
            AntiCheat.ServerTeleported(netId, to);
        }

        private static void Qualify(Player p)
        {
            if (p.State != PState.Playing) return;
            p.State = PState.Qualified;
            p.FinishTime = Time.realtimeSinceStartup - _goTime;
            MelonLogger.Msg($"[round] {p.Name} QUALIFIED in {p.FinishTime:0.00} s");
            Broadcast(Progress(p.PlayerId, true));
            BroadcastCounts();
            if (_endZones.Count > 0 && !HasFlag("-fgnounspawn"))
            {
                Broadcast(new GameMessageServerUnspawnObject(new MPGNetID(p.NetId)));
                Players.Despawn(p.NetId);
            }
            // the round goes on until its spots are filled (bots too) or time runs out, like the real game: players who
            // are through (or out) watch the rest. It used to end the moment every real player was through.
            if (Count(PState.Qualified) >= Required) EndRound("qualification spots filled");
        }

        private static void Eliminate(Player p, string why, bool quiet = false)
        {
            // someone leaving with a tail: it goes to someone still playing who has none (a teammate first in team rounds),
            // like the real game ("Tail reassigned from quitting player!"). Without this the tail just vanished, and in
            // Royal Fumble nobody could win any more.
            if (!_ended && p.HasTail && Tails.IsTailRound(Show.CurrentRound) && p.State == PState.Playing) ReassignTail(p);
            p.State = PState.Eliminated;
            MelonLogger.Msg($"[round] {p.Name} ELIMINATED ({why})");
            try { Bots.OnEliminated(p.NetId, why); } catch { }
            if (quiet) return;              // (a bot at the end of the round: the results say it, see EndRound)
            Broadcast(Progress(p.PlayerId, false));
            BroadcastCounts();
            // Out while the round goes on (slime, falling out of a survival level): the bean leaves the level, like in the
            // real game, instead of lying in the slime. (At the end of a round there's no need: the level goes anyway.)
            if (!_ended && !HasFlag("-fgnounspawn"))
            {
                Broadcast(new GameMessageServerUnspawnObject(new MPGNetID(p.NetId)));
                Players.Despawn(p.NetId);
            }
            if (Count(PState.Playing) == 0) EndRound("no players left");
            else if (Count(PState.Qualified) >= Required) EndRound("qualification spots filled");
            else if (Show.IsFinalRound && !_crownRound && _endZones.Count == 0 && Count(PState.Playing) <= 1)
                EndRound("last one standing");                 // Hex-A-Gone, Jump Showdown: the last bean left wins
            else if (!_ended && Show.EndsWhenEnoughOut(Show.CurrentRound) && Count(PState.Playing) <= _target)
                EndRound($"only {Count(PState.Playing)} left: the {_target} qualification spot(s) are theirs");
        }

        public static void Tick()
        {
            if (_reconnectAt > 0f && Time.realtimeSinceStartup >= _reconnectAt)
            {
                _reconnectAt = -1f;
                SendReconnectInstructions();
            }
            if (_running && !_ended)
            {
                if (_overtime && _suddenDeath && !TieAtTheCut()) EndRound("overtime: the tie is broken (sudden death)");
                else if (Time.realtimeSinceStartup > _endTime && !StartOvertime())
                    EndRound(_overtime ? (TieAtTheCut() ? $"time up after {_overtimes} overtimes, still tied" : "time up after overtime") : "time up");
            }
            ClockHeartbeat();
            TickDummies();
            TickTailWaiters();
            // tail time for Tail Tag's medals (held a tail 80/60/30 % of the round)
            float tnow = Time.realtimeSinceStartup;
            if (_running && !_ended && tnow > _goTime && _lastTailTick > 0f)
            {
                float dt = Math.Min(tnow - _lastTailTick, 0.5f);
                foreach (var p in _players.Values) if (p.HasTail && p.State == PState.Playing) p.TailTime += dt;
            }
            _lastTailTick = tnow;
        }
        private static float _lastTailTick = -1f;

        // The client's game clock (NetworkTimeManager) only corrects itself from timestamps on server transforms.
        // On a level where the server streams nothing (Perfect Match) it free-runs and drifts by seconds, so screen
        // countdowns (which are "ends at game time X") disagree with the server. Every 0.5 s, send each player a
        // timestamped transform for their own character: the client ignores the position for its locally
        // controlled player, but still registers the timestamp.
        private static float _nextHeartbeat;
        private static void ClockHeartbeat()
        {
            if (!_running || _ended || !ServerMode.Active || Time.realtimeSinceStartup < _nextHeartbeat) return;
            if (Time.realtimeSinceStartup < _goTime) return;                 // the client's game clock starts at GO
            _nextHeartbeat = Time.realtimeSinceStartup + 0.5f;
            float t = ServerMode.SimTime;
            foreach (var p in _players.Values)
            {
                if (p.Conn == null || p.State != PState.Playing || p.LastPos == Vector3.zero) continue;
                try
                {
                    var msg = new GameMessageServerObjectTransform();
                    msg.Init(t, new MPGNetID(p.NetId), p.LastPos, Quaternion.identity, Vector3.zero, Vector3.zero, TransformFlags.None);
                    p.Conn.SendUnreliable(msg);
                }
                catch { }
            }
        }

        // (Fall Ball: also into UserData/FallBallAI.log, which outlives the server's own log)
        private static void RoundLog(string msg) { if (Bots.IsFallBallRound) Bots.FbLog(msg); else MelonLogger.Msg(msg); }

        private static void EndRound(string why)
        {
            if (_ended) return;
            _ended = true;
            RoundLog($"[round] round over: {why}");
            KeepLogs.RoundEnded(Show.CurrentRound);

            // (a crown round is like a race: whoever didn't get it is out; it went by survival rules, "still here = through",
            // and you were shown as the winner when a bot grabbed it)
            bool race = _endZones.Count > 0 || _crownRound;
            bool tails = Tails.IsTailRound(Show.CurrentRound) && !Teams.IsTeamRound(Show.CurrentRound);
            if (Teams.IsTeamRound(Show.CurrentRound)) SettleTeams();
            // (24 Nov, 200 beans: everyone still playing settled here, each with its own progress message and the counter, was
            // ~400 reliable messages in one frame, past the game's 400 per connection, and the winner was dropped. The bots'
            // go quiet: the results that follow list every bean anyway, and the counter goes once at the end. Real players
            // still get theirs.)
            int quietN = 0;
            foreach (var p in new System.Collections.Generic.List<Player>(_players.Values))
                if (p.State == PState.Playing)
                {
                    bool quiet = p.Dummy && _players.Count > ServerPerf.BigLobby;     // (only the big lobbies: a normal round as it was)
                    if (quiet) quietN++;
                    if (tails)
                    {
                        if (p.HasTail) { p.State = PState.Qualified; if (!quiet) Broadcast(Progress(p.PlayerId, true)); MelonLogger.Msg($"[tails] {p.Name} kept a tail: qualified"); }
                        else Eliminate(p, "no tail when time ran out", quiet);
                    }
                    else if (race) Eliminate(p, _crownRound ? "someone else got the crown" : "did not finish in time", quiet);
                    else { p.State = PState.Qualified; if (!quiet) Broadcast(Progress(p.PlayerId, true)); }
                }
            if (quietN > 0) { BroadcastCounts(); MelonLogger.Msg($"[round] {quietN} bot(s) settled at the end without a message each (the results carry them)"); }

            // UNet's limit for one reliable message is 924 bytes: with 40 players one results message was 1028 and the
            // server dropped your connection at the end of the round. Until 25 Oct the rest were simply left out, so the
            // qualification screen showed ~20 beans out of 60. The game's message has a "more are coming" flag
            // (that's how the real server sent 60): the results now go out in as many parts as needed, all but the last
            // flagged, and your game puts them together.
            // (Your game takes the FIRST result as the winner of a final: with real players listed first, you were shown
            // as the winner of Fall Mountain when a bot grabbed the crown. Whoever got through goes first now, fastest
            // first, then everyone else, real players before bots within each group.)
            var ordered = new System.Collections.Generic.List<Player>();
            var through = new System.Collections.Generic.List<Player>();
            foreach (var p in _players.Values) if (p.State == PState.Qualified) through.Add(p);
            through.Sort((x, y) => x.Dummy != y.Dummy ? (x.Dummy ? 1 : -1) : x.FinishTime.CompareTo(y.FinishTime));
            if (Show.IsFinalRound) through.Sort((x, y) => x.FinishTime.CompareTo(y.FinishTime));
            ordered.AddRange(through);
            foreach (var p in _players.Values) if (!p.Dummy && p.State != PState.Qualified) ordered.Add(p);
            foreach (var p in _players.Values) if (p.Dummy && p.State != PState.Qualified) ordered.Add(p);
            bool final = Show.IsFinalRound;
            const int budget = 820;
            var parts = new System.Collections.Generic.List<GameMessageServerRoundResults>();
            GameMessageServerRoundResults results = null;
            int used = 0;
            foreach (var p in ordered)
            {
                int cost = 30 + System.Text.Encoding.UTF8.GetByteCount(p.Name ?? "") + (p.Dummy ? 0 : System.Text.Encoding.UTF8.GetByteCount(p.Name ?? ""));
                if (results == null || used + cost > budget)
                {
                    results = new GameMessageServerRoundResults();
                    results.SetWasFinalRound(final);
                    parts.Add(results);
                    used = 16;
                }
                used += cost;
                var r = new RoundResult();
                r.netObjectID = p.NetId;
                r.playerID = p.PlayerId;
                r.displayName = p.Name;
                r.teamId = p.Team;
                r.teamScore = ServerMode.TeamScore(p.Team);
                r.wasSuccessful = p.State == PState.Qualified;
                r.extraDisplayInfo = p.State == PState.Qualified && race ? RoundResult.FormatDisplayInfo(p.FinishTime) : "";
                r.comparisonScore = p.State == PState.Qualified ? -p.FinishTime : float.MinValue;
                r.accountID = p.Dummy ? "" : (Kudo.AccountIdOf(p.Conn) ?? p.Name);
                results.AddResult(r);
            }
            if (parts.Count == 0) { var empty = new GameMessageServerRoundResults(); empty.SetWasFinalRound(final); parts.Add(empty); }
            for (int i = 0; i < parts.Count; i++)
            {
                if (i < parts.Count - 1) parts[i].SetMoreComing();
                Broadcast(parts[i]);
            }
            MelonLogger.Msg($"[round] results: {ordered.Count} bean(s) sent in {parts.Count} message(s)");

            // for the medals (gold/silver/bronze on the rewards screen, and their kudos): where each real player finished
            // among everyone (race rounds: by finish time), how their team ranked, its score, how long they held a tail
            var finishers = new System.Collections.Generic.List<Player>();
            foreach (var p in _players.Values) if (p.State == PState.Qualified) finishers.Add(p);
            finishers.Sort((x, y) => x.FinishTime.CompareTo(y.FinishTime));
            bool teamRound = Teams.IsTeamRound(Show.CurrentRound);
            float roundLen = Math.Max(1f, Time.realtimeSinceStartup - _goTime);
            var report = new System.Collections.Generic.List<Kudo.Result>();
            foreach (var p in _players.Values)
                if (!p.Dummy && p.Conn != null)
                {
                    int pos = p.State == PState.Qualified ? finishers.IndexOf(p) + 1 : 0;
                    int teamPos = 0;
                    if (teamRound)
                    {
                        int mine = ServerMode.TeamScore(p.Team);
                        var seen = new System.Collections.Generic.HashSet<int>();
                        foreach (var q in _players.Values) seen.Add(q.Team);
                        teamPos = 1; foreach (int t in seen) if (t != p.Team && ServerMode.TeamScore(t) > mine) teamPos++;
                    }
                    report.Add(new Kudo.Result { AccountId = Kudo.AccountIdOf(p.Conn), Qualified = p.State == PState.Qualified,
                                                 Won = final && p.State == PState.Qualified,
                                                 Position = race ? pos : 0, Players = _players.Count,
                                                 TeamPosition = teamPos, TeamScore = teamRound ? ServerMode.TeamScore(p.Team) : 0,
                                                 TailPercent = tails ? Mathf.Clamp(p.TailTime / roundLen * 100f, 0f, 100f) : 0f });
                }
            // Real players who were in this round's lobby but never got a bean (their game never finished loading, 60 s
            // spawn wait and the whole round): out of the show, like the real game. They weren't in the report, so the
            // backend still had them "in the show" and kept sending their relaunched game back here "for the next
            // round"; that ticketless connect then restarted the show with every bot back (1 Nov, Pickle97x after Jinxed).
            foreach (var cl in Lobby.Clients)
            {
                if (cl.Spectator || cl.Spawned || cl.Conn == null) continue;
                string acc = Kudo.AccountIdOf(cl.Conn);
                if (string.IsNullOrEmpty(acc)) continue;
                bool had = false; foreach (var r in report) if (r.AccountId == acc) { had = true; break; }
                if (had) continue;
                report.Add(new Kudo.Result { AccountId = acc, Qualified = false, Players = _players.Count });
                MelonLogger.Msg($"[round] {cl.Name} never got into the round (their game didn't finish loading): out of the show");
            }
            Kudo.RoundOver(Show.CurrentRound, Show.RoundNumber, report);

            bool anyContinue = false;
            // Is the show going on with real players? Then everyone out of it (eliminated now, or watching already) gets a
            // spectator ticket and comes back to watch the next round (their game shows "Eliminated", Spectate takes them
            // to the qualification screen, the reconnect instruction below brings them back). Before, an eliminated
            // player got nothing to go on, waited 25 s on the qualification screen ("the server is probably down") and
            // was sent to the main menu (28 Oct).
            bool showGoesOn = false;
            if (!final) foreach (var p in _players.Values) if (!p.Dummy && p.Conn != null && p.State == PState.Qualified) showGoesOn = true;
            var watchers = new System.Collections.Generic.List<GameConnection>();
            foreach (var p in _players.Values)
            {
                bool ok = p.State == PState.Qualified;
                GameMessageServerEndRound end;
                if (ok && !final)
                {
                    // qualified, more rounds to come: the client keeps this ticket, re-matchmakes and reconnects to us
                    end = new GameMessageServerEndRound(EpisodeProgressStatus.ProgressToNextStage, PlayerProgressState.Succeeded);
                    end.roundAdmissionTicket = Show.MakeTicket();
                    end.shouldReconnect = true;
                    anyContinue = true;
                }
                else if (!ok && showGoesOn && p.Conn != null)
                {
                    end = new GameMessageServerEndRound(EpisodeProgressStatus.Fail, PlayerProgressState.Failed);
                    end.roundAdmissionTicket = Show.MakeTicket(true);
                    end.shouldReconnect = true;
                    watchers.Add(p.Conn);
                }
                else
                {
                    end = new GameMessageServerEndRound(ok ? EpisodeProgressStatus.Complete : EpisodeProgressStatus.Fail,
                                                        ok ? PlayerProgressState.Succeeded : PlayerProgressState.Failed);
                }
                if (p.Conn == null) continue;       // dummies have no client
                ServerMode.SendReliableSafe(p.Conn, end);
                MelonLogger.Msg($"[round] -> END_ROUND to {p.Name}: {(ok ? (final ? "won the show" : "qualified, next round") : showGoesOn ? "eliminated, can watch the next round" : "eliminated")}");
            }
            // the ones who were watching this round: the next one too, or the show's over for them as well
            foreach (var sp in Lobby.Clients)
            {
                if (!sp.Spectator || sp.Conn == null) continue;
                var end = new GameMessageServerEndRound(EpisodeProgressStatus.Fail, PlayerProgressState.Failed);
                if (showGoesOn) { end.roundAdmissionTicket = Show.MakeTicket(true); end.shouldReconnect = true; watchers.Add(sp.Conn); }
                ServerMode.SendReliableSafe(sp.Conn, end);
                MelonLogger.Msg($"[round] -> END_ROUND to {sp.Name} (spectating): {(showGoesOn ? "watching the next round too" : "show over")}");
            }
            if (anyContinue)
            {
                // dummies that got through stay in the show, the rest are gone like real eliminated players
                Show.DummyRoster = new System.Collections.Generic.List<int>();
                foreach (var p in _players.Values)
                    if (p.Dummy && p.State == PState.Qualified) Show.DummyRoster.Add((int)p.PlayerId - 100);
                MelonLogger.Msg($"[show] {Show.DummyRoster.Count} dummy player(s) go through to the next round");
                Show.Advance(Count(PState.Qualified));       // (the next round is picked by how many are left)
                Lobby.NextRoundExpected = 0;
                foreach (var p in _players.Values) if (!p.Dummy && p.Conn != null && p.State == PState.Qualified) Lobby.NextRoundExpected++;
                MelonLogger.Msg($"[lobby] {Lobby.NextRoundExpected} real player(s) go through to the next round");
                // Your game needs ~5.5 s to get to the qualification screen, and starts loading the next round ~3 s after
                // this. At 8 s the plinko was on screen for only 5 to 8 s and you never saw the beans fall (25 Oct).
                // -fgresultstime <s> to change.
                _reconnectAt = Time.realtimeSinceStartup + ResultsTime;
                foreach (var p in _players.Values) if (p.State == PState.Qualified && p.Conn != null) _toReconnect.Add(p.Conn);
                foreach (var w in watchers) _toReconnect.Add(w);                                   // (the spectators come back too)
                if (watchers.Count > 0) MelonLogger.Msg($"[show] {watchers.Count} player(s) out of the show come back to watch");
            }
            else Show.End();
        }

        // Real servers tell qualified clients "server disconnecting, reconnect no sooner than N s" (generic event 11,
        // FloatParam1 = delay). The client then drops the connection itself, waits on the qualification screen,
        // re-matchmakes with its admission ticket and comes back to us for the next round.
        private static readonly System.Collections.Generic.List<GameConnection> _toReconnect =
            new System.Collections.Generic.List<GameConnection>();
        private static float _reconnectAt = -1f;
        private static float ResultsTime
        {
            get
            {
                if (float.TryParse(Mod.ArgValue("-fgresultstime") ?? "", System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture, out float t) && t >= 3f && t <= 60f) return t;
                return 16f;
            }
        }

        private static void SendReconnectInstructions()
        {
            foreach (var conn in _toReconnect)
            {
                try
                {
                    var ev = new GameMessageServerEventGeneric((GameMessageServerEventGeneric.EventType)11);
                    var data = new GameMessageGenericPayload();
                    data.StrParam1 = "";
                    data.FloatParam1 = 3f;
                    ev.Data = data;
                    ServerMode.SendReliableSafe(conn, ev);
                    MelonLogger.Msg("[show] -> SERVER_EVENT_GENERIC ServerDisconnecting (reconnect in 3 s)");
                }
                catch (Exception e) { MelonLogger.Warning("[show] reconnect instruction failed: " + e.Message); }
            }
            _toReconnect.Clear();
        }

        private static GameMessageServerPlayerProgress Progress(uint playerId, bool succeeded)
        {
            var m = new GameMessageServerPlayerProgress();
            m.playerId = playerId;
            m.succeeded = succeeded;
            m.isFinal = false;
            m.progressCause = GameMessageServerPlayerProgress.ProgressCause.Individual;
            return m;
        }

        private static void BroadcastCounts()
        {
            Broadcast(new GameMessageServerQualificationProgressUpdated((uint)Count(PState.Qualified), (uint)Count(PState.Eliminated)));
            SendRequired(false);
        }

        // The "QUALIFIED x / y" counter: x comes from the progress message above (bots included), y is set by its own
        // event (RequiredQualifierCountUpdate, 9, IntParam1) which we never sent, so every game showed its default, 1.
        // y = the round's qualification spots, but never more than the beans still able to get one (qualified so far +
        // still playing): when beans are eliminated it comes down, like the real game.
        private static int _requiredSent = -1;
        // (finals have one winner: the game shows "ELIMINATED x / (players - this)", so a final says 1. It said everyone,
        // and the counter read 0/0, then 1/1, 2/2... as beans fell, 31 Oct.)
        public static int Required => Show.KindOf(Show.CurrentRound) == "final" && !Teams.IsTeamRound(Show.CurrentRound) ? 1
                                      : Math.Max(0, Math.Min(_target, Count(PState.Qualified) + Count(PState.Playing)));
        public static void SendRequired(bool force)
        {
            int r = Required;
            if (!force && r == _requiredSent) return;
            _requiredSent = r;
            ServerMode.SendEvent((GameMessageServerEventGeneric.EventType)9, d => d.IntParam1 = r);
            MelonLogger.Msg($"[round] -> qualification spots on screen: {r} ({Count(PState.Qualified)} qualified, {Count(PState.Playing)} still playing)");
        }

        private static int Count(PState s) { int n = 0; foreach (var p in _players.Values) if (p.State == s) n++; return n; }

        private static bool HasFlag(string f) =>
            Environment.GetCommandLineArgs().Any(a => a.Equals(f, StringComparison.OrdinalIgnoreCase));

        private static void Broadcast(GameMessageBase msg)
        {
            var sent = new System.Collections.Generic.HashSet<IntPtr>();
            var to = new System.Collections.Generic.List<GameConnection>();
            foreach (var p in _players.Values)
                if (p.Conn != null && sent.Add(p.Conn.Pointer)) to.Add(p.Conn);   // dummies have none; one per client
            foreach (var sp in Lobby.Clients)                                     // and the spectators (counters, results)
                if (sp.Spectator && sp.Conn != null && sent.Add(sp.Conn.Pointer)) to.Add(sp.Conn);
            ServerMode.SendEach(to, msg, true);                                 // each client its own copy
        }

        public static void Reset()
        {
            _teamsDone.Clear();
            AntiCheat.Reset();
            _players.Clear(); _endZones.Clear(); _elimVolumes.Clear(); _respawnVolumes.Clear(); _checkpoints.Clear(); _teleports.Clear();
            _shapesLoaded = _running = _ended = _crownRound = false;
            _overtime = _suddenDeath = false; _overtimes = 0;
        }
    }
}
