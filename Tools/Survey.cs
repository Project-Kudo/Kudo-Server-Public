// -fgsurvey: load every level as a server, with no client, fake a short round on each and log what it does.
// Gives a per-map to-do list without anyone having to play them. Output lines start with [survey]; the
// matching Unity errors are in server.log between the "[survey] >>> scene" / "<<< scene" markers.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.AI;

namespace KudoServer
{
    public static class Survey
    {
        public static bool Running { get; private set; }
        public static bool Playing { get; private set; }     // ServerStateView reports IsGamePlaying while this is set
        public static bool CountingDown { get; private set; }

        private static int _errors, _exceptions;
        private static readonly List<string> _firstErrors = new List<string>();

        public static void Start()
        {
            if (Running) return;
            Running = true;
            try
            {
                Application.add_logMessageReceived(
                    Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Application.LogCallback>(
                        new Action<string, string, LogType>(OnLog)));
            }
            catch (Exception e) { MelonLogger.Warning("[survey] could not hook the Unity log: " + e.Message); }
            MelonCoroutines.Start(Run());
        }

        private static void OnLog(string msg, string stack, LogType type)
        {
            if (!Running) return;
            if (type == LogType.Exception) _exceptions++;
            else if (type == LogType.Error || type == LogType.Assert) _errors++;
            else return;
            if (_firstErrors.Count < 6)
            {
                string first = (msg ?? "").Split('\n')[0];
                string where = (stack ?? "").Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "";
                _firstErrors.Add($"{type}: {Trim(first, 160)}  @ {Trim(where.Trim(), 120)}");
            }
        }

        private static string Trim(string s, int n) => s.Length <= n ? s : s.Substring(0, n) + "...";

        private static IEnumerator Wait(float seconds)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < until) yield return null;
        }

        private static IEnumerator Run()
        {
            float playTime = 20f;
            float.TryParse(Mod.ArgValue("-fgsurveytime") ?? "20", System.Globalization.NumberStyles.Float,
                           System.Globalization.CultureInfo.InvariantCulture, out playTime);
            string only = Mod.ArgValue("-fgsurveyonly");     // comma-separated scene or round names

            // one pass per scene (several rounds share a scene)
            var byScene = new Dictionary<string, List<string>>();
            foreach (var kv in StartPositions.RoundScenes)
            {
                if (!byScene.TryGetValue(kv.Value, out var l)) byScene[kv.Value] = l = new List<string>();
                l.Add(kv.Key);
            }
            var scenes = byScene.Keys.OrderBy(s => s).ToList();
            if (only != null)
            {
                var want = only.Split(',').Select(x => x.Trim()).ToList();
                scenes = scenes.Where(s => want.Contains(s, StringComparer.OrdinalIgnoreCase) ||
                                           byScene[s].Any(r => want.Contains(r, StringComparer.OrdinalIgnoreCase))).ToList();
            }
            MelonLogger.Msg($"[survey] {scenes.Count} scene(s), {playTime} s of play each");

            foreach (var scene in scenes)
            {
                string round = byScene[scene][0];
                _errors = _exceptions = 0;
                _firstErrors.Clear();
                Debug.Log($"[survey] >>> scene {scene}");
                MelonLogger.Msg($"[survey] ===== {scene} (rounds: {string.Join(", ", byScene[scene])}) =====");

                try { StartPositions.LoadLevelFor(round); }
                catch (Exception e) { MelonLogger.Warning($"[survey] load failed: {e.Message}"); continue; }
                yield return Wait(6f);                       // level Awake/Start, bootstraps and possessions happen here
                int loadErrors = _errors + _exceptions;

                Inventory(scene);
                AiInventory(scene);

                ServerMode.StartSession(3f);
                CountingDown = true;
                Directors.OnRoundStart();
                yield return Wait(3f);
                CountingDown = false;
                Playing = true;
                yield return Wait(playTime);
                Playing = false;
                Directors.Stop();

                MelonLogger.Msg($"[survey] {scene}: {ServerMode.WorldCount} server object(s) alive, {ServerMode.LiveCount} spawned during play");
                ServerMode.DumpCalls("[survey]   server calls: ");
                MelonLogger.Msg($"[survey] {scene}: Unity errors {_errors}, exceptions {_exceptions} ({loadErrors} during load)");
                foreach (var e in _firstErrors) MelonLogger.Msg("[survey]   " + e);
                Debug.Log($"[survey] <<< scene {scene}");
            }
            MelonLogger.Msg("[survey] done");
            Running = false;
        }

        // Which gameplay scripts the level has. Unity/UI/visual-only types are left out to keep it readable.
        private static readonly string[] Boring =
        {
            "TMP", "Text", "Image", "Canvas", "Layout", "Light", "Reflection", "Camera", "Audio", "Particle", "Renderer", "LOD",
            "Animator", "Animation", "Decal", "Fog", "Wind", "Water", "Sky", "Post", "Volume", "Billboard", "Shadow", "Material",
            "Probe", "Mesh", "Lens", "Flare", "Shader", "Cloth", "Graphic", "VFX", "Vfx", "Fx",
        };

        // Stage 2 groundwork: what this level gives a bot to navigate with. The build still has Mediatonic's own test
        // bots (BotAI, DoorRushBotAI, BlockPartyBotAI, EggGrabBotAI) and they steer by Unity NavMesh and/or waypoint
        // objects placed in the level. If the levels kept those, bots can use the game's own routes.
        private static bool _loggedBotPrefabs;
        private static void AiInventory(string scene)
        {
            try
            {
                // (NavMesh.CalculateTriangulation was stripped from this build: probe with SamplePosition instead.)
                // Is there walkable navmesh near the players' start markers?
                int marks = 0, onMesh = 0; float worst = 0f;
                Vector3 first = Vector3.zero;
                foreach (var mk in UnityEngine.Object.FindObjectsOfType<MultiplayerStartingPosition>())
                {
                    if (!StartPositions.InLevel(mk)) continue;
                    marks++;
                    if (UnityEngine.AI.NavMesh.SamplePosition(mk.transform.position, out var hit, 6f, -1))
                    {
                        onMesh++;
                        worst = Math.Max(worst, Vector3.Distance(hit.position, mk.transform.position));
                        if (onMesh == 1) first = hit.position;
                    }
                }
                // and how far does it reach? path from the first start marker to points far ahead in each direction
                string reach = "";
                if (onMesh > 0)
                {
                    var path = new UnityEngine.AI.NavMeshPath();
                    float best = 0f; Vector3 bestEnd = first;
                    foreach (var dir in new[] { Vector3.forward, Vector3.back, Vector3.left, Vector3.right })
                        for (float d = 20f; d <= 300f; d += 20f)
                        {
                            if (!UnityEngine.AI.NavMesh.SamplePosition(first + dir * d, out var h2, 15f, -1)) continue;
                            if (!UnityEngine.AI.NavMesh.CalculatePath(first, h2.position, -1, path)) continue;
                            if (path.status != UnityEngine.AI.NavMeshPathStatus.PathComplete) continue;
                            float far = Vector3.Distance(first, h2.position);
                            if (far > best) { best = far; bestEnd = h2.position; }
                        }
                    reach = $", reachable up to {best:0} m from the start (to {bestEnd})";
                }
                int links = 0;
                try { links = UnityEngine.Object.FindObjectsOfType<UnityEngine.AI.OffMeshLink>().Length; } catch { }
                MelonLogger.Msg($"[survey-ai] {scene}: navmesh under {onMesh} of {marks} start marker(s)" +
                                (onMesh > 0 ? $" (within {worst:0.0} m){reach}" : "") + $", {links} off-mesh link(s)");

                foreach (var w in UnityEngine.Object.FindObjectsOfType<BotAIWaypoints>())
                {
                    if (!StartPositions.InLevel(w)) continue;
                    int groups = w.OrderedWaypoints == null ? 0 : w.OrderedWaypoints.Length;
                    MelonLogger.Msg($"[survey-ai] {scene}: BotAIWaypoints '{w.name}' at {w.transform.position}, {groups} ordered group(s)");
                }
                int zones = 0, zoneWps = 0;
                foreach (var z in UnityEngine.Object.FindObjectsOfType<NavigationZone>())
                {
                    if (!StartPositions.InLevel(z)) continue;
                    zones++; zoneWps += z.Waypoints == null ? 0 : z.Waypoints.Count;
                }
                if (zones > 0) MelonLogger.Msg($"[survey-ai] {scene}: {zones} NavigationZone(s), {zoneWps} waypoint(s)");
                int paths = 0;
                foreach (var ap in UnityEngine.Object.FindObjectsOfType<AIPath>()) if (StartPositions.InLevel(ap)) paths++;
                if (paths > 0) MelonLogger.Msg($"[survey-ai] {scene}: {paths} AIPath(s)");
                foreach (var sp in UnityEngine.Object.FindObjectsOfType<BotAISpawner>())
                    if (StartPositions.InLevel(sp))
                        MelonLogger.Msg($"[survey-ai] {scene}: BotAISpawner '{sp.name}' x{sp._numberBots} prefab '{(sp._prefab == null ? "none" : sp._prefab.name)}'");
                foreach (var bc in UnityEngine.Object.FindObjectsOfType<BotController>())
                    if (StartPositions.InLevel(bc))
                        MelonLogger.Msg($"[survey-ai] {scene}: bot script {bc.GetIl2CppType().Name} on '{bc.name}'");

                if (!_loggedBotPrefabs)
                {
                    _loggedBotPrefabs = true;
                    var names = new SortedSet<string>();
                    foreach (var bc in Resources.FindObjectsOfTypeAll<BotController>())
                        if (bc != null) names.Add($"{bc.GetIl2CppType().Name} on '{bc.gameObject.name}'");
                    MelonLogger.Msg($"[survey-ai] bot scripts loaded anywhere (prefabs too): {(names.Count == 0 ? "none" : string.Join(", ", names))}");
                }
            }
            catch (Exception e) { MelonLogger.Warning($"[survey-ai] {scene}: {e.Message}"); }
        }

        private static void Inventory(string scene)
        {
            try
            {
                var counts = new SortedDictionary<string, int>();
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null || !StartPositions.InLevel(mb)) continue;
                    string n;
                    try { n = mb.GetIl2CppType().Name; } catch { continue; }
                    if (Boring.Any(b => n.Contains(b))) continue;
                    counts.TryGetValue(n, out int c);
                    counts[n] = c + 1;
                }
                MelonLogger.Msg($"[survey] {scene}: {counts.Count} script type(s): " +
                                string.Join(", ", counts.Select(kv => kv.Value > 1 ? $"{kv.Key} x{kv.Value}" : kv.Key)));
            }
            catch (Exception e) { MelonLogger.Warning("[survey] inventory failed: " + e.Message); }
        }
    }
}
