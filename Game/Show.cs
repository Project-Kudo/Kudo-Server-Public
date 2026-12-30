// A show: rounds picked one at a time by the real show director from how many beans are left (see PlanRound),
// until a final comes up.
// Persists across the reconnects between rounds.
// Options: -fground <id>  practice loop on that round (qualify -> same map again, never a final; add -fgfinal to
//          play it as a one-round final instead), -fgrounds <n>  a final by round n at the latest (default 8)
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
    public static class Show
    {
        // game_rules timer_visibility_threshold: the timer shows once this many seconds are left
        private static readonly System.Collections.Generic.Dictionary<string, float> TimerShow =
            new System.Collections.Generic.Dictionary<string, float>
        {
            { "knockout_blockparty", 99999f }, { "knockout_dizzyheights_opener", 16f }, { "knockout_door_dash", 16f },
            { "knockout_fallmountain_final", 30f }, { "knockout_fruitchute", 16f }, { "knockout_gauntlet_01", 16f },
            { "knockout_jump_showdown", 30f }, { "knockout_royal_fumble", 99999f }, { "knockout_seesaw_opener", 16f },
            { "knockout_slimbclimb", 16f }, { "knockout_tail_tag", 99999f }, { "knockout_tip_toe", 16f },
            { "knockout_wallguys", 16f }, { "round_ballhogs_40_pl_vault", 99999f }, { "round_chicken_chase", 99999f },
            { "round_conveyor_arena", 99999f }, { "round_egg_grab", 99999f }, { "round_fall_ball_40_pl_vault", 99999f },
            { "round_hoops", 99999f },
        };
        public static float TimerVisibility => CurrentRound != null && TimerShow.TryGetValue(CurrentRound, out float v) ? v : 30f;

        private static readonly string[] Race = { "knockout_door_dash", "knockout_dizzyheights_opener", "knockout_fruitchute",
            "knockout_gatecrash", "knockout_gauntlet_01", "knockout_seesaw_opener", "knockout_slimbclimb", "knockout_tip_toe",
            "knockout_whirlygig_opener" };
        // Not in the pools: unfinished prototypes in this July 2020 build (released later or never):
        // knockout_wallguys (Season 2), round_chicken_chase, round_conveyor_arena.
        private static readonly string[] Survival = { "knockout_blockparty", "knockout_jump_club", "knockout_roll_out" };
        private static readonly string[] Logic = { "knockout_perfectmatch" };
        private static readonly string[] Hunt = { "knockout_tail_tag" };
        private static readonly string[] Team = { "round_ballhogs_40_pl_vault",
            "round_egg_grab", "round_fall_ball_40_pl_vault", "round_hoops", "round_jinxed", "round_rocknroll" };
        // every round a show can pick (not the finals), and what kind each is. Team Tail Tag (round_conveyor_arena) is an
        // unfinished prototype in this build but our bots play it: it counts as a team round.
        private static System.Collections.Generic.IEnumerable<string> AllShowRounds
        {
            get
            {
                foreach (var r in Race) yield return r;
                foreach (var r in Survival) yield return r;
                foreach (var r in Logic) yield return r;
                foreach (var r in Hunt) yield return r;
                foreach (var r in Team) yield return r;
                yield return "round_conveyor_arena";
            }
        }
        public static string KindOf(string r)
        {
            if (Array.IndexOf(Race, r) >= 0 || r == "knockout_wallguys") return "race";   // (Wall Guys: not in the 2020 launch pool)
            if (Array.IndexOf(Survival, r) >= 0) return "survival";
            if (Array.IndexOf(Logic, r) >= 0) return "logic";
            if (Array.IndexOf(Hunt, r) >= 0) return "hunt";
            if (Array.IndexOf(Team, r) >= 0 || r == "round_conveyor_arena") return "team";
            if (Array.IndexOf(Finals, r) >= 0) return "final";
            return "other";
        }
        private static readonly string[] Finals = { "knockout_fallmountain_final", "knockout_hex-a-gone_large",
            "knockout_jump_showdown", "knockout_royal_fumble" };

        // How many of the beans in a round get through, by kind of round. The content file on this build has
        // qualification_percentage 100 on every round (a reconstruction; Mediatonic's show "director" data that decided
        // the real numbers isn't in it), so these follow what Season 1 shows looked like: a race takes about two
        // thirds (60 -> 40), a survival or logic round ends once enough are out (about 60% stay), and team, hunt and
        // final rounds are decided by their own rules (losing team, tails, the crown). -fgqualifypct N overrides all.
        public static float QualifyPercent(string round)
        {
            if (float.TryParse(Mod.ArgValue("-fgqualifypct") ?? "", System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out float forced) && forced > 0f) return Math.Min(100f, forced);
            if (round == null) return 100f;
            if (Array.IndexOf(Race, round) >= 0 || round == "knockout_wallguys") return _stage == 0 ? 70f : 65f;   // round 1: 60 -> ~42
            if (NoLimit(round)) return 100f;     // everyone still standing at the end goes through
            if (Array.IndexOf(Survival, round) >= 0 || Array.IndexOf(Logic, round) >= 0) return 60f;
            return 100f;       // team, hunt, finals: their own rules decide
        }
        // Block Party and Perfect Match have no elimination limit in the real game: they run their whole time and
        // whoever's left qualifies
        private static bool NoLimit(string round) => round == "knockout_blockparty" || round == "knockout_perfectmatch";
        /// survival / logic rounds end as soon as only the qualifying number of beans is left (not the no-limit ones)
        public static bool EndsWhenEnoughOut(string round) => round != null && !NoLimit(round) && (Array.IndexOf(Survival, round) >= 0 || Array.IndexOf(Logic, round) >= 0);

        private static readonly System.Collections.Generic.List<string> _rounds = new System.Collections.Generic.List<string>();
        private static int _stage;
        private static bool _continuing;
        private static bool _loop;            // -fground practice loop
        private static Il2CppSystem.Guid _guid;
        private static readonly System.Random _rng = new System.Random();
        public const int Seed = 12345;

        // Real round lengths (game_rules.duration from the Fall Guys CMS archive). Rounds that had no timer at all
        // and only end on eliminations/goals get 10 minutes. -fgduration <seconds> overrides everything.
        private static readonly System.Collections.Generic.Dictionary<string, float> Durations =
            new System.Collections.Generic.Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            { "knockout_blockparty", 105 }, { "knockout_dizzyheights_opener", 180 }, { "knockout_door_dash", 180 },
            { "knockout_fallmountain_final", 180 }, { "knockout_fruitchute", 180 }, { "knockout_gatecrash", 100 },
            { "knockout_gauntlet_01", 180 }, { "knockout_hex-a-gone_large", 600 }, { "knockout_jump_club", 90 },
            { "knockout_jump_showdown", 300 }, { "knockout_perfectmatch", 87 }, { "knockout_roll_out", 150 },
            { "knockout_royal_fumble", 120 }, { "knockout_seesaw_opener", 180 }, { "knockout_slimbclimb", 140 },
            { "knockout_tail_tag", 90 }, { "knockout_tip_toe", 120 }, { "knockout_wallguys", 300 },
            { "knockout_whirlygig_opener", 190 }, { "round_ballhogs_40_pl_vault", 90 }, { "round_chicken_chase", 120 },
            { "round_conveyor_arena", 90 }, { "round_egg_grab", 120 }, { "round_fall_ball_40_pl_vault", 120 },
            { "round_hoops", 120 }, { "round_jinxed", 600 }, { "round_rocknroll", 180 },
        };

        public static float Duration
        {
            get
            {
                if (float.TryParse(Mod.ArgValue("-fgduration") ?? "", System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture, out float forced) && forced > 0) return forced;
                return Durations.TryGetValue(CurrentRound ?? "", out float d) ? d : 180f;
            }
        }     // sent to clients as NetworkGameOptions._randomSeed; level randomness keyed on it must match

        public static string CurrentRound => _rounds.Count == 0 ? (Mod.ArgValue("-fground") ?? "knockout_door_dash") : _rounds[_stage];
        public static bool IsFinalRound => !_loop && (_single || KindOf(CurrentRound) == "final");
        private static bool _single;          // -fground <id> -fgfinal: one round played as a final
        public static int RoundNumber => _stage + 1;
        public static bool Continuing => _continuing;

        public static void OnPlayerConnected(bool hasTicket)
        {
            if (_continuing && hasTicket)
            {
                _continuing = false;
                MelonLogger.Msg($"[show] continuing: round {_stage + 1}/{_rounds.Count} = {CurrentRound}");
                return;
            }
            NewShow();
        }

        // which dummies are still in the show (by index); null = all of them (new show / practice loop)
        public static System.Collections.Generic.List<int> DummyRoster;

        private static void NewShow()
        {
            DummyRoster = null;
            _rounds.Clear();
            _stage = 0;
            _continuing = false;
            _guid = Il2CppSystem.Guid.NewGuid();
            string fixedRound = Mod.ArgValue("-fground");
            if (fixedRound != null)
            {
                _rounds.Add(fixedRound);
                _loop = !Environment.GetCommandLineArgs().Any(a => a.Equals("-fgfinal", StringComparison.OrdinalIgnoreCase));
                _single = !_loop;
                MelonLogger.Msg(_loop ? $"[show] practice loop on {fixedRound}" : $"[show] single round played as a final: {fixedRound}");
                return;
            }
            _loop = false;

            _single = false;
            _maxRounds = 8;
            if (!int.TryParse(Mod.ArgValue("-fgrounds") ?? "", out _maxRounds)) _maxRounds = 8;
            _maxRounds = Math.Max(1, _maxRounds);
            _used.Clear();
            string first = PlanRound(1, 60);
            _used.Add(first);
            _rounds.Add(first);
            MelonLogger.Msg($"[show] new show{(AiOnly ? " (bot rounds only, -fgaionly)" : "")}: round 1 = {first} (the next ones are picked by how many beans are left)");
        }

        // ---- the show's rounds: the real show director of this build. FG.Common.EpisodeState.FilterOutRoundsByParticipantCount
        // and PickRandomRound, disassembled from the July 2020 GameAssembly (25 Nov), fed with the round data bundled in
        // that build (levels_round, roundpool_content_complete = the 25 launch rounds, director_simple,
        // tag_weightings_feature_complete). Every time a round is picked:
        //   1. candidates: rounds not played yet this show whose min..max participants hold the beans left
        //      (Specs below: the 60-bean races 40-60, Jinxed 40-50, Fruit Chute 21-34, Tip Toe 10-25, Fall Ball 8-20,
        //      Fall Mountain / Jump Showdown 2-20, Hex-a-gone 6-20, Royal Fumble 2-6)
        //   2. score = 100 - (max - min)                       (a round made for exactly this many scores higher)
        //            + tag bonuses and repeat penalties        (TagRules: free-for-all and team rounds +2000 up to round 4,
        //                                                       finals +2000 from round 5, Royal Fumble +20000, team /
        //                                                       survival rounds -5000 in round 1, wild eliminations -5000
        //                                                       from round 5, the same playspace twice in a row -300, a
        //                                                       team round right after one -1000 (-500 a round later),
        //                                                       one tail round and one spinning-bar round per show)
        //            + estimated eliminations x round number
        //   3. weighted random by score (0 or less = out). Nothing fits: Fall Mountain (the episode's fallback_round).
        // The show ends when a final comes up, so there's no fixed round count: mostly 5 rounds, sometimes 4 or 6.
        // Ours on top: Jinxed is super rare (Rare), -fgaionly keeps only rounds our bots can play, more beans than any
        // round takes (big lobbies) use the rounds whose range is closest, -fgrounds N forces a final by round N
        // (default 8, only a safety net). Measured with a 100k-show simulation of this picker and our qualification
        // rules: finals Fall Mountain 35%, Hex-a-gone 33%, Jump Showdown 28%, Royal Fumble 4% (always 4-6 beans).
        private static int _maxRounds = 8;
        private static readonly System.Collections.Generic.HashSet<string> _used = new System.Collections.Generic.HashSet<string>();
        private static bool AiOnly => Environment.GetCommandLineArgs().Any(a => a.Equals("-fgaionly", StringComparison.OrdinalIgnoreCase));
        private static bool Allowed(string r)
        {
            if (!AiOnly) return true;
            foreach (var b in Bots.RoundsWithBots) if (string.Equals(b, r, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // rounds our director picks far less often than the real one would (multiplies their score; -fground still plays
        // them on demand). 0.15 = Jinxed in ~1.9% of shows, about 1 in 52 (the real director alone: ~12%).
        private static readonly System.Collections.Generic.Dictionary<string, float> Rare =
            new System.Collections.Generic.Dictionary<string, float> { { "round_jinxed", 0.15f } };

        // level_tags
        private const string FreeForAll = "covenant_free_for_all", TeamTag = "covenant_team", FinalTag = "covenant_final",
            Track = "playspace_track", Gauntlet = "playspace_gauntlet", Arena = "playspace_arena", Platform = "playspace_platform",
            StealTag = "exclusive_steal_tag", SpokeJump = "exclusive_spoke_jump", WildElim = "saftey_wild_elimination",
            NonStarter = "saftey_nonstarter", Specialist = "saftey_specialist";

        // levels_round (July 2020 bundled content), under our round ids. In brackets: the 2020 id where it differs.
        // min / max participants, qualification_percentage, team_count, is_final_round, tags
        private static readonly System.Collections.Generic.Dictionary<string, (int min, int max, int q, int teams, bool final, string[] tags)> Specs =
            new System.Collections.Generic.Dictionary<string, (int, int, int, int, bool, string[])>(StringComparer.OrdinalIgnoreCase)
        {
            { "knockout_door_dash",          (40, 60,  75, 0, false, new[] { FreeForAll, Track }) },
            { "knockout_dizzyheights_opener",(40, 60,  75, 0, false, new[] { FreeForAll, Gauntlet }) },            // [round_gauntlet_02]
            { "knockout_fruitchute",         (21, 34,  60, 0, false, new[] { FreeForAll, Track }) },               // [round_dodge_fall]
            { "knockout_gatecrash",          (40, 60,  75, 0, false, new[] { FreeForAll, Track }) },               // [round_chompchomp]
            { "knockout_gauntlet_01",        (40, 60,  75, 0, false, new[] { FreeForAll, Gauntlet }) },            // Hit Parade
            { "knockout_seesaw_opener",      (40, 60,  75, 0, false, new[] { FreeForAll, Track }) },               // [round_see_saw]
            { "knockout_slimbclimb",         (21, 40, 100, 0, false, new[] { FreeForAll, Gauntlet, WildElim }) },  // [round_lava]
            { "knockout_tip_toe",            (10, 25,  60, 0, false, new[] { FreeForAll, Track }) },
            { "knockout_whirlygig_opener",   (40, 60,  75, 0, false, new[] { FreeForAll, Gauntlet }) },            // [round_gauntlet_03]
            { "knockout_blockparty",         (15, 30,   0, 0, false, new[] { FreeForAll, Platform, NonStarter, WildElim }) },
            { "knockout_jump_club",          (20, 30,  60, 0, false, new[] { FreeForAll, Platform, SpokeJump, NonStarter }) },
            { "knockout_roll_out",           (30, 60,  60, 0, false, new[] { FreeForAll, Platform, NonStarter }) }, // [round_tunnel]
            { "knockout_perfectmatch",       (21, 40,   0, 0, false, new[] { FreeForAll, Platform, NonStarter, WildElim }) }, // [round_match_fall]
            { "knockout_tail_tag",           (20, 30,  50, 0, false, new[] { FreeForAll, Arena, StealTag, NonStarter }) },
            { "round_ballhogs_40_pl_vault",  (33, 42, 100, 3, false, new[] { TeamTag, Arena, NonStarter }) },      // Hoarders [round_ballhogs]
            { "round_egg_grab",              (21, 39, 100, 3, false, new[] { TeamTag, Arena, NonStarter }) },
            { "round_fall_ball_40_pl_vault", ( 8, 20, 100, 2, false, new[] { TeamTag, Arena, NonStarter }) },      // [round_fall_ball_60_players]
            { "round_hoops",                 (15, 30, 100, 3, false, new[] { TeamTag, Arena, NonStarter }) },
            { "round_jinxed",                (40, 50, 100, 2, false, new[] { TeamTag, Arena, NonStarter }) },
            { "round_rocknroll",             (15, 30, 100, 3, false, new[] { TeamTag, Track, NonStarter }) },
            { "round_conveyor_arena",        (32, 44,  50, 4, false, new[] { TeamTag, Arena, StealTag, NonStarter }) }, // Team Tail Tag
            { "knockout_fallmountain_final", ( 2, 20,   0, 0, true,  new[] { FinalTag, Gauntlet }) },             // [round_fall_mountain_hub_complete]
            { "knockout_hex-a-gone_large",   ( 6, 20,   0, 0, true,  new[] { FinalTag, Platform, NonStarter }) }, // [round_floor_fall]
            { "knockout_jump_showdown",      ( 2, 20,   0, 0, true,  new[] { FinalTag, Platform, SpokeJump, NonStarter }) },
            { "knockout_royal_fumble",       ( 2,  6,   0, 0, true,  new[] { FinalTag, Arena, StealTag, NonStarter, Specialist }) }, // [round_royal_rumble]
        };
        private const string FallbackRound = "knockout_fallmountain_final";

        // tag_weightings_feature_complete: bonus, repeat_malus, repeat_decay, apply_bonus_when (0 always, 1 up to round
        // `stage`, 2 from round `stage` on; the game counts stages from 1)
        private static readonly System.Collections.Generic.Dictionary<string, (int bonus, int malus, int decay, int when, int stage)> TagRules =
            new System.Collections.Generic.Dictionary<string, (int, int, int, int, int)>
        {
            { FreeForAll, (2000, 0, 0, 1, 4) },      { TeamTag, (2000, 1000, 500, 1, 4) },   { FinalTag, (2000, 0, 0, 2, 5) },
            { Track, (300, 300, 300, 0, 0) },        { Gauntlet, (300, 300, 300, 0, 0) },    { Arena, (300, 300, 300, 0, 0) },
            { Platform, (300, 300, 300, 0, 0) },     { StealTag, (0, 5000, 0, 0, 0) },       { SpokeJump, (0, 5000, 0, 0, 0) },
            { WildElim, (-5000, 0, 0, 2, 5) },       { NonStarter, (-5000, 0, 0, 1, 1) },    { Specialist, (20000, 0, 0, 0, 0) },
        };

        /// <summary>EpisodeState.EstimateDisqualifiedPlayerCount (float maths like the game's)</summary>
        private static int EstimatedOut((int min, int max, int q, int teams, bool final, string[] tags) s, int n)
        {
            if (s.teams > 0) return n - (int)Math.Ceiling((double)((float)n / s.teams)) * (s.teams - 1);
            if (s.q > 0) return n - (int)Math.Ceiling((double)((float)n * (s.q / 100f)));
            return 0;     // no qualification limit: phantom_disqualification_percentage_for_survival_rounds is 0
        }

        /// <summary>PickRandomRound's score for one candidate: ideal player count + tags + disqualification</summary>
        private static int Score(string id, int stage, int n)
        {
            var s = Specs[id];
            int score = 100 - (s.max - s.min);                // CalcIdealPlayerCountScore, ideal_player_count_weighting 1
            foreach (var tag in s.tags)
            {
                if (!TagRules.TryGetValue(tag, out var t)) continue;
                if (t.when == 0 || (t.when == 1 && stage <= t.stage) || (t.when == 2 && stage >= t.stage)) score += t.bonus;
                // CalcTagMalus: the last round of this show with the tag (stage = its index + 1)
                int last = 0;
                for (int i = 0; i < _rounds.Count; i++)
                    if (Specs.TryGetValue(_rounds[i], out var p) && Array.IndexOf(p.tags, tag) >= 0) last = i + 1;
                if (last > 0) score -= Math.Max(0, t.malus - (stage - last - 1) * t.decay);
            }
            return score + EstimatedOut(s, n) * stage;        // CalIdealPlayerDisqualificationScore, disqualification_score_mul 1
        }

        private static string PlanRound(int k, int n)
        {
            bool finalsOnly = k >= _maxRounds;
            var pool = Specs.Keys.Where(r => !_used.Contains(r) && Allowed(r) && (!finalsOnly || Specs[r].final)).ToList();
            var fit = pool.Where(r => n >= Specs[r].min && n <= Specs[r].max).ToList();
            string note = "";
            if (fit.Count == 0 && n >= 2 && pool.Count > 0)
            {
                // more beans than any round takes (or, with -fgaionly / -fgrounds, nothing left that fits): the closest ranges
                int Dist(string r) => n > Specs[r].max ? n - Specs[r].max : Specs[r].min - n;
                int best = pool.Min(Dist);
                fit = pool.Where(r => Dist(r) == best).ToList();
                note = $" (no round takes {n}: the closest, {best} off)";
            }
            var c = new System.Collections.Generic.List<(string id, int score, float w)>();
            foreach (var r in fit)
            {
                int sc = Score(r, k, n);
                if (sc > 0) c.Add((r, sc, Rare.TryGetValue(r, out float m) ? sc * m : sc));
            }
            string pick = null;
            float total = 0f; foreach (var x in c) total += x.w;
            if (total > 0f)
            {
                float roll = (float)_rng.NextDouble() * total;
                foreach (var x in c) { roll -= x.w; if (roll <= 0f) { pick = x.id; break; } }
                pick ??= c[c.Count - 1].id;
            }
            if (pick == null)
            {
                pick = !_used.Contains(FallbackRound) && Allowed(FallbackRound) ? FallbackRound
                     : Finals.FirstOrDefault(f => !_used.Contains(f) && Allowed(f)) ?? FallbackRound;
                note += " (nothing scored above 0: the fallback round)";
            }
            var top = c.OrderByDescending(x => x.w).Take(8).Select(x => $"{x.id} {x.score}{(x.w != x.score ? $"x{x.w / x.score:0.##}" : "")} ({100f * x.w / total:0}%)");
            MelonLogger.Msg($"[show] director, round {k}, {n} bean(s){(finalsOnly ? ", finals only (-fgrounds)" : "")}{note}: {pick}. " +
                            $"Candidates: {(c.Count == 0 ? "none" : string.Join(", ", top) + (c.Count > 8 ? $", +{c.Count - 8} more" : ""))}");
            return pick;
        }

        /// <summary>the round just ended and `left` beans go through: the next round is picked now</summary>
        public static void Advance(int left)
        {
            if (!_loop && !_single && _stage + 1 >= _rounds.Count)
            {
                string next = PlanRound(_stage + 2, left);
                _used.Add(next);
                _rounds.Add(next);
                MelonLogger.Msg($"[show] round {_stage + 2} for {left} bean(s): {next} ({KindOf(next)})");
            }
            Advance();
        }

        // the real server gets this HMAC key from its config; ours is null, which makes both Sign() and the
        // server-side SignatureIsValid() (run while deserialising CONNECT) throw, killing the reconnect
        public static void EnsureTicketKey()
        {
            if (RoundAdmissionTicket.HMACKey == null || RoundAdmissionTicket.HMACKey.Length == 0)
            {
                var key = new byte[32];
                for (int i = 0; i < key.Length; i++) key[i] = (byte)(0x5A ^ i * 7);
                RoundAdmissionTicket.HMACKey = key;
                MelonLogger.Msg("[show] set RoundAdmissionTicket.HMACKey");
            }
        }

        public static RoundAdmissionTicket MakeTicket(bool spectator = false)
        {
            EnsureTicketKey();
            var t = new RoundAdmissionTicket();
            // (a spectator ticket: the client reconnects with "wants to spectate" (StateConnectToGame.SendLoginRequest reads
            // permission == Spectator) and watches the next round without a bean)
            t.permission = spectator ? GamePermission.Spectator : GamePermission.Player;
            t.episodesGUID = _guid;
            t.episodeStage = _stage + 2;                       // stages are 1-based; this ticket is for the next one
            t.previousRoundName = CurrentRound;
            t.expiryDate = Il2CppSystem.DateTime.UtcNow.AddMinutes(10);
            try { t.Sign(); MelonLogger.Msg("[show] ticket signed, valid=" + t.SignatureIsValid()); }
            catch (Exception e) { MelonLogger.Warning("[show] ticket Sign() failed: " + e.Message); }
            return t;
        }

        public static void Advance()
        {
            if (!_loop) _stage++;                       // the practice loop replays the same round
            else DummyRoster = null;                    // ...with everyone back
            _continuing = true;
            MelonLogger.Msg($"[show] next round {_stage + 1}/{_rounds.Count}: {CurrentRound} (waiting for the player to reconnect)");
        }

        public static void End()
        {
            _continuing = false;
            MelonLogger.Msg("[show] show over");
            // tell the games the show is over and the server is going: after the victory screen a game waits for two
            // things before its rewards screen, the results from the backend AND "the server wants me to disconnect"
            // (GlobalGameStateClient.WantsToDisconnect, set by this event). Nobody sent it, so even with the results in
            // hand it sat there until its 35 s timeout (30 Oct). Payload read off CGMDespatcher: StrParam1 = new host
            // (none), FloatParam1 = delay before it may disconnect.
            try { ServerMode.SendEvent(GameMessageServerEventGeneric.EventType.ServerDisconnecting, d => { d.StrParam1 = ""; d.FloatParam1 = 1f; }); }
            catch (Exception e) { MelonLogger.Warning("[show] server-disconnecting event failed: " + e.Message); }
            Kudo.Done();
        }
    }
}
