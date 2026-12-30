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
    // Team rounds (game_rules team_mode "teams"). Teams are 0-based. At the end the lowest-scoring team(s) go out
    // (required_team_eliminations), unless the level marks teams as successful first (Rock'n'Roll's finish zone...).
    public static class Teams
    {
        private static readonly System.Collections.Generic.Dictionary<string, int> TeamCount =
            new System.Collections.Generic.Dictionary<string, int>
        {
            { "round_ballhogs_40_pl_vault", 3 }, { "round_chicken_chase", 3 }, { "round_conveyor_arena", 4 },
            { "round_egg_grab", 3 }, { "round_fall_ball_40_pl_vault", 2 }, { "round_hoops", 3 },
            { "round_jinxed", 2 }, { "round_rocknroll", 3 },
        };
        public const int Eliminated = 1;          // required_team_eliminations is 1 for all of them
        private static readonly System.Random _rng = new System.Random();

        public static bool IsTeamRound(string round) => round != null && TeamCount.ContainsKey(round);
        public static int Count(string round) => IsTeamRound(round) ? TeamCount[round] : 0;

        /// <summary>Team per slot (0 = the real player, 1.. = dummies), as even as possible, shuffled.</summary>
        public static int[] Plan(string round, int players)
        {
            var result = new int[players];
            int n = Count(round);
            if (n == 0) return result;
            var order = new System.Collections.Generic.List<int>();
            for (int i = 0; i < players; i++) order.Add(i);
            for (int i = order.Count - 1; i > 0; i--) { int k = _rng.Next(i + 1); (order[i], order[k]) = (order[k], order[i]); }
            int start = _rng.Next(n);
            for (int i = 0; i < order.Count; i++) result[order[i]] = (start + i) % n;
            if (int.TryParse(Mod.ArgValue("-fgteam") ?? "", out int mine) && mine >= 0 && mine < n)
            {
                // -fgteam N: put me on team N (swap with whoever had it)
                for (int i = 1; i < players; i++) if (result[i] == mine) { result[i] = result[0]; break; }
                result[0] = mine;
            }
            var sizes = new int[n];
            foreach (var t in result) sizes[t]++;
            MelonLogger.Msg($"[teams] {round}: {players} player(s) in {n} teams ({string.Join("/", sizes)}), you are on team {result[0]}");
            return result;
        }
    }
}
