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
    // Tail Tag / Royal Fumble (game_rules: game_manager_spawn_type "tail_tag", round_end_condition "success_quota").
    // qualification_percentage is the share of players that end up qualified, which is how many tails are in play.
    public static class Tails
    {
        private static readonly System.Collections.Generic.Dictionary<string, int> Percent =
            new System.Collections.Generic.Dictionary<string, int>
        {
            // Tail Tag: about half the players start with a tail (says the Fall Guys wiki); was
            // 65% here, a guess. Royal Fumble: a single tail.
            { "knockout_tail_tag", 50 },
            { "knockout_royal_fumble", 1 },
            { "round_conveyor_arena", 50 },      // Team Tail Tag: tails spread evenly over the teams
        };
        // Jinxed (spawn type "infected"): the accessory is the jinx. One jinxed player per team to start; a jinxed
        // player who grabs someone from another team jinxes them too (nobody loses theirs).
        public static bool IsJinxRound(string round) => round == "round_jinxed";
        public static bool UsesAccessory(string round) => IsTailRound(round) || IsJinxRound(round);
        public const float ProtectSeconds = 1.5f;
        private static readonly System.Random _rng = new System.Random();

        public static bool IsTailRound(string round) => round != null && Percent.ContainsKey(round);

        /// <summary>Which slots (0 = the real player, 1.. = dummies in spawn order) start with a tail / the jinx.</summary>
        public static System.Collections.Generic.HashSet<int> Plan(string round, int players, int[] teamOf)
        {
            var set = new System.Collections.Generic.HashSet<int>();
            if (players <= 0) return set;
            int teams = Teams.Count(round);
            if (IsJinxRound(round) || (IsTailRound(round) && teams > 0))
                return PlanPerTeam(round, players, teamOf, teams, set);
            if (!IsTailRound(round)) return set;
            int pct = Percent[round];
            int n = Math.Max(1, (int)Math.Ceiling(players * pct / 100.0));
            if (players > 1) n = Math.Min(n, players - 1);    // someone always has to chase
            string force = Mod.ArgValue("-fgtail");             // -fgtail me / -fgtail none: decide who starts with it
            var slots = new System.Collections.Generic.List<int>();
            for (int i = 0; i < players; i++) slots.Add(i);
            if (force == "me") { set.Add(0); slots.Remove(0); n--; }
            else if (force == "none") slots.Remove(0);
            while (n > 0 && slots.Count > 0) { int k = _rng.Next(slots.Count); set.Add(slots[k]); slots.RemoveAt(k); n--; }
            MelonLogger.Msg($"[tails] {round}: {set.Count} of {players} player(s) start with a tail ({pct}%)");
            return set;
        }

        // per team: Jinxed = 1 each; Team Tail Tag = the round's percentage of each team
        private static System.Collections.Generic.HashSet<int> PlanPerTeam(string round, int players, int[] teamOf, int teams,
                                                                          System.Collections.Generic.HashSet<int> set)
        {
            string force = Mod.ArgValue("-fgtail");
            for (int t = 0; t < teams; t++)
            {
                var members = new System.Collections.Generic.List<int>();
                for (int i = 0; i < players; i++) if (teamOf[i] == t) members.Add(i);
                if (members.Count == 0) continue;
                int n = IsJinxRound(round) ? 1 : Math.Max(1, (int)Math.Ceiling(members.Count * Percent[round] / 100.0));
                if (members.Contains(0) && force == "me") { set.Add(0); members.Remove(0); n--; }
                else if (members.Contains(0) && force == "none") members.Remove(0);
                while (n > 0 && members.Count > 0) { int k = _rng.Next(members.Count); set.Add(members[k]); members.RemoveAt(k); n--; }
            }
            MelonLogger.Msg($"[tails] {round}: {set.Count} of {players} player(s) start with {(IsJinxRound(round) ? "the jinx" : "a tail")} (per team)");
            return set;
        }
    }
}
