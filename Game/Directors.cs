// Round "directors": game-mode logic that lived in the dedicated-server build and isn't in this client build at all.
// The level scripts provide the pieces (data, effects, screens); the director runs the timeline that used to call them.
//
// Perfect Match (MatchFallManager): per sub-round: start sub-round -> reveal fruit on the tiles -> hide -> show the
// target fruit on the screens -> countdown -> vanish every wrong tile -> reset -> next. Timings come from the level's
// MatchFallRound assets.
using System;
using System.Collections;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Messages;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace KudoServer
{
    public static class Directors
    {
        private static object _token;
        private static readonly System.Random _rng = new System.Random();
        private static int _generation;

        private static bool Alive => Round.Running || Survey.Playing || Survey.CountingDown;

        public static void OnRoundStart()
        {
            Stop();
            if (!ServerMode.Active) return;
            try
            {
                foreach (var m in UnityEngine.Object.FindObjectsOfType<MatchFallManager>())
                {
                    if (!StartPositions.InLevel(m)) continue;
                    MelonLogger.Msg("[director] Perfect Match: running the round timeline");
                    _token = MelonCoroutines.Start(PerfectMatch(m, ++_generation));
                    return;
                }
            }
            catch (Exception e) { MelonLogger.Warning("[director] start failed: " + e.Message); }
        }

        public static void Stop()
        {
            _generation++;
            if (_token != null) { try { MelonCoroutines.Stop(_token); } catch { } _token = null; }
            PerfectMatchInfo.Stop();
        }

        private static IEnumerator WaitSeconds(float s, int gen)
        {
            float until = Time.realtimeSinceStartup + Math.Max(0f, s);
            while (Time.realtimeSinceStartup < until && gen == _generation && Alive) yield return null;
        }

        private static bool PlayingNow =>
            Survey.Playing || (Round.Running && Time.realtimeSinceStartup >= Round.GoTime);

        // ---- RPC helpers: InvokeMethodEverywhere goes through ServerRpc (runs here + tells every client) ----
        private static Il2CppReferenceArray<Il2CppSystem.Object> NoArgs() => new Il2CppReferenceArray<Il2CppSystem.Object>(0);
        private static Il2CppReferenceArray<Il2CppSystem.Object> BoolArg(bool v)
        {
            var b = new Il2CppSystem.Boolean { m_value = v };
            var arr = new Il2CppReferenceArray<Il2CppSystem.Object>(1);
            arr[0] = b.BoxIl2CppObject();
            return arr;
        }

        private static void SetFloor(MatchFallManager mgr, bool on)
        {
            try
            {
                var floor = mgr.FloorCollider;
                if (floor == null) { MelonLogger.Warning("[director] Perfect Match: no floor collider"); return; }
                floor.InvokeMethodEverywhere("SetActive", BoolArg(on));
                MelonLogger.Msg($"[director] floor collider {(on ? "on" : "off")}");
            }
            catch (Exception e) { MelonLogger.Warning("[director] floor collider failed: " + e.Message); }
        }

        private static void TileRpc(MatchFallTile t, string method, Il2CppReferenceArray<Il2CppSystem.Object> args)
        {
            try { t.InvokeMethodEverywhere(method, args); }
            catch (Exception e) { MelonLogger.Warning($"[director] tile {method} failed: {e.Message}"); }
        }

        private static IEnumerator PerfectMatch(MatchFallManager mgr, int gen)
        {
            while (!PlayingNow && gen == _generation && Alive) yield return null;   // wait for GO

            var tiles = mgr.Tiles;
            var rounds = mgr.Rounds;
            int count = rounds == null ? 0 : rounds.Count;
            if (tiles == null || count == 0) { MelonLogger.Warning("[director] Perfect Match: no tiles or rounds"); yield break; }
            MelonLogger.Msg($"[director] Perfect Match: {tiles.Count} tile(s), {count} round(s)");
            try { PerfectMatchInfo.Setup(tiles); } catch (Exception e) { MelonLogger.Warning("[director] bot info: " + e.Message); }   // for the bots (PerfectMatch.cs)

            for (int i = 0; gen == _generation && Alive; i++)
            {
                int idx = Math.Min(i, count - 1);                       // after the last round, keep replaying it
                var r = rounds[idx];

                // 1. sub-round: clients load this round's layout from the data they got with the manager; we do it here too
                ServerMode.SendEvent(GameMessageServerEventGeneric.EventType.StartSubRound, d => d.IntParam1 = idx);
                try { mgr.SetRoundData(idx); } catch (Exception e) { MelonLogger.Warning("[director] SetRoundData failed: " + e.Message); }
                try { PerfectMatchInfo.NewRound(idx, mgr.CorrectAnswerIndexes, r.NumberOfDifferentChoices); } catch (Exception e) { MelonLogger.Warning("[director] bot info: " + e.Message); }
                foreach (var t in tiles) TileRpc(t, "ResetTile", NoArgs());
                MelonLogger.Msg($"[director] round {i + 1}: memorise {r.TilesRevealedDuration}s (screen countdown), blank {r.CorrectAnswerRevealDelay}s, target fruit on screen for {r.LockInAnswerTime}s, then drop");

                // 2. memorise phase (wiki: the tiles "flash on and off" showing their fruit while the screens count
                //    down): RevealPhaseCycles flashes, all tiles together, mostly on with a short off gap
                float reveal = Math.Max(1, r.TilesRevealedDuration);
                try { mgr.StartJumbotronCountdown(reveal); } catch (Exception e) { MelonLogger.Warning("[director] countdown failed: " + e.Message); }
                int cycles = Math.Max(1, r.RevealPhaseCycles);
                int splits = Math.Max(1, r.RevealPhaseSplits);
                MelonLogger.Msg($"[director] round {i + 1}: memorise {reveal}s in {cycles} flash(es), {splits} group(s) (one stays dark per flash), reshuffle={r.RandomiseTilesPerCycle}");
                // Memorise schedule, timed against what the screens SHOW (they display ceil(time left) - 1, i.e. "0"
                // during the whole last second):
                //  * each "shuffle" = all tiles dark for a moment, then a new pattern of lit tiles
                //  * patterns = RevealPhaseCycles + 2 (the first two cycles get one extra shuffle each)
                //  * the last pattern lights up when the screen shows 2 and goes dark as it reaches 0
                //  * in each pattern one group of tiles (out of RevealPhaseSplits) stays dark, minus a few
                const float darkGap = 1.0f;     // long enough to actually see the tiles go dark
                // the last pattern lights up when the screen shows 2 (rounds 1-2) or 3 (round 3); the screen shows
                // N while N+1 seconds or less are left
                float lastStart = (idx >= 2 ? 3f : 2f) + 1f;
                const float lastEnd = 1.15f;    // tiles go dark as the screen reaches 0 (small margin for delivery delay)
                int patterns = cycles + 1;
                float earlyTime = Math.Max(0f, reveal - lastStart - darkGap);
                float earlyEach = patterns > 1 ? earlyTime / (patterns - 1) : 0f;
                var order = new List<int>();
                for (int k = 0; k < tiles.Count; k++) order.Add(k);
                float phaseStart = Time.realtimeSinceStartup;
                for (int pIdx = 0; pIdx < patterns && gen == _generation && Alive; pIdx++)
                {
                    bool last = pIdx == patterns - 1;
                    // dark gap between patterns (not before the first one)
                    if (pIdx > 0)
                    {
                        foreach (var t in tiles) TileRpc(t, "SetTileImageActive", BoolArg(false));
                        yield return WaitSeconds(darkGap, gen);
                    }
                    for (int k = order.Count - 1; k > 0; k--) { int j = _rng.Next(k + 1); (order[k], order[j]) = (order[j], order[k]); }
                    var dark = new HashSet<int>();
                    if (splits > 1)
                    {
                        int skip = 4;                                        // four more lit tiles than a full group
                        for (int k = pIdx % splits; k < order.Count; k += splits)
                            if (skip > 0) skip--; else dark.Add(order[k]);
                    }
                    for (int k = 0; k < tiles.Count; k++) TileRpc(tiles[k], "SetTileImageActive", BoolArg(!dark.Contains(k)));
                    var lit = new HashSet<int>(); for (int k = 0; k < tiles.Count; k++) if (!dark.Contains(k)) lit.Add(k);
                    PerfectMatchInfo.Flash(lit);                                         // the bots see it too
                    // hold until this pattern's end, measured from the start of the countdown
                    float end = last ? reveal - lastEnd : earlyEach * (pIdx + 1);
                    float left = end - (Time.realtimeSinceStartup - phaseStart);
                    MelonLogger.Msg($"[director]   pattern {pIdx + 1}/{patterns}: {tiles.Count - dark.Count} lit, {dark.Count} dark, {left:0.0}s");
                    yield return WaitSeconds(left, gen);
                }
                foreach (var t in tiles) TileRpc(t, "SetTileImageActive", BoolArg(false));
                yield return WaitSeconds(reveal - (Time.realtimeSinceStartup - phaseStart), gen);   // the screen's "0" second

                // 3. tiles go blank; after a short pause the screens show the fruit to stand on, and players get
                //    LockInAnswerTime to get there (the screens hold one thing at a time: default, countdown or image)
                foreach (var t in tiles) TileRpc(t, "SetTileImageActive", BoolArg(false));
                try { mgr.ShowJumbotronsDefault(); } catch { }
                yield return WaitSeconds(r.CorrectAnswerRevealDelay, gen);
                try { mgr.ShowJumbotronsWinningImage(); } catch (Exception e) { MelonLogger.Warning("[director] winning image failed: " + e.Message); }
                PerfectMatchInfo.TargetShown(Math.Max(1, r.LockInAnswerTime));            // the bots see the fruit now
                yield return WaitSeconds(Math.Max(1, r.LockInAnswerTime), gen);
                if (gen != _generation || !Alive) yield break;

                // 4. show everything again and drop every tile that isn't the target fruit
                var keep = mgr.CorrectAnswerIndexes;
                int dropped = 0;
                foreach (var t in tiles) TileRpc(t, "SetTileImageActive", BoolArg(true));
                for (int k = 0; k < tiles.Count; k++)
                    if (keep == null || !keep.Contains(k)) { TileRpc(tiles[k], "VanishTile", NoArgs()); dropped++; }
                // the grid has one invisible floor under every tile (and the gaps); only with it gone do you fall
                // through where a tile vanished
                SetFloor(mgr, false);
                MelonLogger.Msg($"[director] round {i + 1}: dropped {dropped} tile(s), kept {tiles.Count - dropped}");

                // 5. bring them back and pause before the next round
                // (the next countdown starts 3s sooner than the level's own timings would have it)
                float back = Math.Max(3f, mgr.TileFadeTime + mgr.TileRespawnTime);
                float pause = Math.Max(2f, mgr.RoundIntermissionTime);
                float cut = 3f;
                float fromPause = Math.Min(cut, pause - 0.5f); pause -= fromPause; cut -= fromPause;
                back = Math.Max(2f, back - cut);
                yield return WaitSeconds(back, gen);
                foreach (var t in tiles) TileRpc(t, "ResetTile", NoArgs());
                SetFloor(mgr, true);
                try { mgr.ShowJumbotronsDefault(); } catch { }
                yield return WaitSeconds(pause, gen);
            }
        }
    }
    /// <summary>Server-side level setup that the dedicated server did before the level's data went to clients.</summary>
    public static class LevelPrep
    {
        private static readonly System.Random _rng = new System.Random();

        /// <summary>Called right before a possessed object's spawn data is serialised.</summary>
        public static void BeforePossess(MPGNetObjectPossessable p)
        {
            try
            {
                var rm = p.GetComponent<RolloutManager>() ?? p.GetComponentInChildren<RolloutManager>(true);
                if (rm != null) PrepareRollout(rm);
            }
            catch (Exception e) { MelonLogger.Warning("[prep] " + e.Message); }
        }

        // Roll Out: one entry per ring slot = which ring design to build there (index into the slot's PrefabPool),
        // -1 = no ring. The server picked these; with nothing set, serialising the manager crashed and no ring spawned.
        internal static void PrepareRollout(RolloutManager rm)
        {
            if (rm._selectedPrefabIndexes != null && rm._selectedPrefabIndexes.Count > 0) return;
            var schemas = rm.GetRingSegmentSchemas;
            if (schemas == null) return;
            bool dupes = rm.AllowDuplicates;
            bool useThreshold = Mod.ArgValue("-fgrolloutthreshold") != null;   // real behaviour: small lobbies get fewer rings
            int players = Math.Max(1, Round.PlayerCount);
            var used = new HashSet<int>();
            var list = new Il2CppSystem.Collections.Generic.List<int>();
            var desc = new List<string>();
            for (int i = 0; i < schemas.Length; i++)
            {
                var sc = schemas[i];
                int pool = sc?.PrefabPool == null ? 0 : sc.PrefabPool.Length;
                if (pool == 0 || (useThreshold && sc.PlayerMinThreshold > players)) { list.Add(-1); desc.Add("-"); continue; }
                int pick = _rng.Next(pool);
                if (!dupes)
                    for (int tries = 0; tries < pool && used.Contains(pick); tries++) pick = (pick + 1) % pool;
                used.Add(pick);
                list.Add(pick);
                desc.Add(pick.ToString());
            }
            rm.SetSelectedPrefabIndexes(list);
            MelonLogger.Msg($"[prep] Roll Out rings: [{string.Join(", ", desc)}] (duplicates {(dupes ? "allowed" : "avoided")})");
        }
    }
}
