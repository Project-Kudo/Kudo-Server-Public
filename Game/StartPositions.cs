// Start points: the server instance loads the round's level (additively, it is the same game) and reads its
// MultiplayerStartingPosition markers, sorted by Ranking, like the real server spreads players over them.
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
    public static class StartPositions
    {
        // round id -> scene, from this build's content (levels_round.scene_name); -fgscene <SceneName> overrides
        public static readonly System.Collections.Generic.Dictionary<string, string> RoundScenes =
            new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "knockout_blockparty", "FallGuy_Block_Party" },
            { "knockout_dizzyheights_opener", "FallGuy_Gauntlet_02_01" },
            { "knockout_door_dash", "FallGuy_DoorDash" },
            { "knockout_fallmountain_final", "FallGuy_FallMountain_Hub_Complete" },
            { "knockout_fruitchute", "FallGuy_DodgeFall" },
            { "knockout_gatecrash", "FallGuy_ChompChomp_01" },
            { "knockout_gauntlet_01", "FallGuy_Gauntlet_01" },
            { "knockout_hex-a-gone_large", "FallGuy_FloorFall" },
            { "knockout_jump_club", "FallGuy_JumpClub_01" },
            { "knockout_jump_showdown", "FallGuy_JumpShowdown_01" },
            { "knockout_perfectmatch", "FallGuy_MatchFall" },
            { "knockout_roll_out", "FallGuy_Tunnel_01" },
            { "knockout_royal_fumble", "FallGuy_Arena_01" },
            { "knockout_seesaw_opener", "FallGuy_SeeSaw_variant2" },
            { "knockout_slimbclimb", "FallGuy_Lava_02" },
            { "knockout_tail_tag", "FallGuy_TailTag_2" },
            { "knockout_tip_toe", "FallGuy_TipToe" },
            { "knockout_wallguys", "FallGuy_WallGuys" },
            { "knockout_whirlygig_opener", "FallGuy_Gauntlet_03" },
            { "round_ballhogs_40_pl_vault", "FallGuy_BallHogs_01" },
            { "round_chicken_chase", "FallGuy_ChickenChase_01" },
            { "round_conveyor_arena", "FallGuy_ConveyorArena_01" },
            { "round_egg_grab", "FallGuy_EggGrab" },
            { "round_fall_ball_40_pl_vault", "FallGuy_FallBall_5" },
            { "round_hoops", "FallGuy_Hoops_01" },
            { "round_jinxed", "FallGuy_TeamInfected" },
            { "round_rocknroll", "FallGuy_RocknRoll" },
        };

        private static readonly System.Collections.Generic.List<(Vector3, Quaternion)> _points =
            new System.Collections.Generic.List<(Vector3, Quaternion)>();
        private static readonly System.Collections.Generic.List<int> _pointTeams = new System.Collections.Generic.List<int>();
        private static readonly System.Collections.Generic.HashSet<int> _used = new System.Collections.Generic.HashSet<int>();
        private static int _next;
        private static string _scene;
        public static string CurrentScene => _scene;
        public static int LoadId;                                    // +1 every time a level is loaded
        public static bool HasPoints => _points.Count > 0;
        public static bool InLevel(Component c) => c != null && (_scene == null || c.gameObject.scene.name == _scene);

        // Loads the round's level into this server instance (additively, its own menu stays), unloading the previous one.
        public static void LoadLevelFor(string round)
        {
            string scene = Mod.ArgValue("-fgscene");
            if (scene == null && !RoundScenes.TryGetValue(round, out scene))
            {
                MelonLogger.Warning($"[spawn] no scene known for round '{round}', pass -fgscene <SceneName>; using (0,3,0)");
                return;
            }
            // Always a fresh copy, even for the same level (practice loop, replays): a played level is dirty
            // (Rock'n'Roll balls at the finish and handed over to... nobody, fallen Hex-a-gone tiles, ...).
            try
            {
                if (_scene != null)
                {
                    ServerMode.ResetWorld();                 // drop the old level's server objects first
                    Admin.OnLevelChanged();
                    Hoops.OnLevelChanged();
                    var op = UnityEngine.SceneManagement.SceneManager.UnloadSceneAsync(_scene);
                    MelonLogger.Msg($"[spawn] unloading previous level '{_scene}'");
                    string next = scene;
                    _scene = null;
                    _points.Clear(); _pointTeams.Clear(); _used.Clear(); _next = 0;
                    _loading = next;
                    MelonCoroutines.Start(LoadWhenUnloaded(op, next, round));   // same scene name: wait for the old copy to go
                    return;
                }
                Load(scene, round);
            }
            catch (Exception e) { MelonLogger.Error("[spawn] scene load failed: " + e.Message); }
        }

        private static string _loading;
        public static bool Loading => _loading != null;

        private static System.Collections.IEnumerator LoadWhenUnloaded(AsyncOperation op, string scene, string round)
        {
            float until = Time.realtimeSinceStartup + 10f;
            while (op != null && !op.isDone && Time.realtimeSinceStartup < until) yield return null;
            if (_loading == scene) Load(scene, round);
        }

        private static void Load(string scene, string round)
        {
            _loading = null;
            _scene = scene; LoadId++;
            _points.Clear(); _pointTeams.Clear(); _used.Clear(); _next = 0; _jinxUsed.Clear();
            UnityEngine.SceneManagement.SceneManager.LoadScene(_scene, UnityEngine.SceneManagement.LoadSceneMode.Additive);
            MelonLogger.Msg($"[spawn] loading level '{_scene}' for round '{round}'");
        }

        // reads the markers once the scene is in (called lazily when a spawn is needed)
        private static void Collect()
        {
            if (_points.Count > 0) return;
            try
            {
                var marks = UnityEngine.Object.FindObjectsOfType<MultiplayerStartingPosition>();
                var list = new System.Collections.Generic.List<MultiplayerStartingPosition>();
                foreach (var mk in marks) if (mk != null && mk.gameObject.scene.name == _scene) list.Add(mk);
                list.Sort((a, b) => a.Ranking.CompareTo(b.Ranking));
                _pointTeams.Clear();
                foreach (var mk in list) { _points.Add((mk.transform.position, mk.transform.rotation)); _pointTeams.Add(mk.TeamId); }
                var perTeam = new System.Collections.Generic.SortedDictionary<int, int>();
                foreach (var t in _pointTeams) { perTeam.TryGetValue(t, out int c); perTeam[t] = c + 1; }
                MelonLogger.Msg($"[spawn] found {_points.Count} start positions in '{_scene}'" +
                                (_points.Count > 0 ? $", first at {_points[0].Item1}" : "") +
                                ", per team id: " + string.Join(" ", perTeam.Select(kv => $"{kv.Key}:{kv.Value}")));
            }
            catch (Exception e) { MelonLogger.Error("[spawn] reading start positions failed: " + e.Message); }
        }

        public static (Vector3, Quaternion) Next() => Next(-1);

        /// <summary>A start position; in team rounds one of that team's own (MultiplayerStartingPosition.TeamId).</summary>
        public static (Vector3, Quaternion) Next(int team)
        {
            Collect();
            if (_points.Count == 0) return (new Vector3(0f, 3f, 0f), Quaternion.identity);
            if (team >= 0 && _pointTeams.Contains(team))
            {
                for (int i = 0; i < _points.Count; i++)
                    if (_pointTeams[i] == team && _used.Add(i)) return _points[i];
                // team's spots all taken: reuse one of them
                for (int i = 0; i < _points.Count; i++) if (_pointTeams[i] == team) return _points[i];
            }
            for (int k = 0; k < _points.Count; k++)
            {
                int i = (_next + k) % _points.Count;
                if (_used.Add(i)) { _next = i + 1; return _points[i]; }
            }
            // more players than markers: put the extras in a ring around the markers (stacked beans explode at GO)
            int round = _next / _points.Count, idx = _next % _points.Count;
            var p = _points[idx];
            _next++;
            float ang = idx * 2.39996f + round * 1.1f, r = 1.3f * round;
            return (p.Item1 + new Vector3(Mathf.Cos(ang) * r, 0.3f, Mathf.Sin(ang) * r), p.Item2);
        }

        public static void Reset() { _next = 0; _used.Clear(); _jinxUsed.Clear(); }

        /// <summary>Box around the level's start markers (where players stand), for bots that wander "somewhere around here".</summary>
        public static (Vector3, Vector3) Bounds()
        {
            Collect();
            if (_points.Count == 0) return (Vector3.zero, Vector3.zero);
            Vector3 min = _points[0].Item1, max = _points[0].Item1;
            foreach (var (p, _) in _points) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
            return (min, max);
        }

        // Jinxed: the starting jinxed player of each team spawns at the far end (InfectedManager.teamSpawnPositions[team]),
        // not with the rest of the team. A second one on the same team is nudged sideways so they don't overlap.
        private static readonly System.Collections.Generic.Dictionary<int, int> _jinxUsed = new System.Collections.Generic.Dictionary<int, int>();
        public static bool JinxSpawn(int team, out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero; rot = Quaternion.identity;
            try
            {
                InfectedManager mgr = null;
                foreach (var m in UnityEngine.Object.FindObjectsOfType<InfectedManager>()) if (InLevel(m)) { mgr = m; break; }
                var list = mgr?.teamSpawnPositions;
                if (list == null || list.Count == 0) { MelonLogger.Warning("[jinx] no InfectedManager team spawn positions in this level"); return false; }
                var t = list[Math.Min(Math.Max(team, 0), list.Count - 1)];
                if (t == null) return false;
                _jinxUsed.TryGetValue(team, out int n);
                _jinxUsed[team] = n + 1;
                pos = t.position + t.right * (1.5f * n);
                rot = t.rotation;
                MelonLogger.Msg($"[jinx] team {team} jinxed spawn at '{t.name}' {pos} ({list.Count} team spawn(s) in the level)");
                return true;
            }
            catch (Exception e) { MelonLogger.Warning("[jinx] jinxed spawn failed: " + e.Message); return false; }
        }
    }
}
