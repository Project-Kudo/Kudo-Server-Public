// The client finds the prefab for a spawned object by the HASH OF THE PREFAB NAME in CommonConfig.networkedObjectPrefabs
// ("Couldn't find 0 in networked prefabs"). The exact hash function is not known yet, so a few candidates are logged
// and selectable with  -fghashmode anim|fnv|java  (default anim = Animator.StringToHash).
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
    public static class PrefabInfo
    {
        public static string PlayerPrefab;

        public static int Fnv1a(string s)
        {
            uint h = 2166136261;
            foreach (byte b in System.Text.Encoding.UTF8.GetBytes(s)) { h ^= b; h = unchecked(h * 16777619); }
            return unchecked((int)h);
        }

        public static int JavaHash(string s)
        {
            int h = 0;
            foreach (char c in s) h = unchecked(31 * h + c);
            return h;
        }

        // The client compares  prefab.name.GetHashCode() == hash  (virtual call on the string, see GetPrefabNameFromHash).
        // So ask the game's IL2CPP runtime for the hash instead of re-implementing it: wrap an IL2CPP string in an
        // Il2CppSystem.Object and call GetHashCode(), which dispatches to the real String.GetHashCode.
        public static int Il2CppHash(string s)
        {
            IntPtr p = IL2CPP.ManagedStringToIl2Cpp(s);
            var o = new Il2CppSystem.Object(p);
            return o.GetHashCode();
        }

        public static System.Collections.Generic.List<(string, int)> Candidates(string n)
        {
            string mode = (Mod.ArgValue("-fghashmode") ?? "il2cpp").ToLowerInvariant();
            var all = new System.Collections.Generic.List<(string, int)>();
            try { all.Add(("il2cpp(GetHashCode)", Il2CppHash(n))); }
            catch (Exception e) { MelonLogger.Warning("[prefab] il2cpp GetHashCode failed: " + e.Message + " (falling back to all candidates)"); mode = "all"; }
            all.AddRange(new System.Collections.Generic.List<(string, int)>
            {
                ("java(string.GetHashCode)", JavaHash(n)),
                ("fnv1a", Fnv1a(n)),
                ("anim(StringToHash)", Animator.StringToHash(n)),
                ("java-lower", JavaHash(n.ToLowerInvariant())),
                ("fnv1a-lower", Fnv1a(n.ToLowerInvariant())),
            });
            if (mode == "all") return all;
            return all.FindAll(c => c.Item1.StartsWith(mode, StringComparison.OrdinalIgnoreCase));
        }

        public static int HashOf(string n)
        {
            switch ((Mod.ArgValue("-fghashmode") ?? "anim").ToLowerInvariant())
            {
                case "fnv": return Fnv1a(n);
                case "java": return JavaHash(n);
                default: return Animator.StringToHash(n);
            }
        }

        public static void Dump()
        {
            try
            {
                var configs = Resources.FindObjectsOfTypeAll<CommonConfig>();
                if (configs == null || configs.Length == 0) { MelonLogger.Warning("[prefab] no CommonConfig found"); return; }
                var list = configs[0].networkedObjectPrefabs;
                MelonLogger.Msg($"[prefab] CommonConfig.networkedObjectPrefabs has {list.Count} entries");
                string forced = Mod.ArgValue("-fgplayerprefab") ?? "FallGuy";   // FallGuy is the complete player; Prefab_Network_Player is an empty shell
                for (int i = 0; i < list.Count; i++)
                {
                    var go = list[i];
                    if (go == null) continue;
                    string n = go.name;
                    string il2 = "?"; try { il2 = Il2CppHash(n).ToString(); } catch { }
                    MelonLogger.Msg($"[prefab] {i,3}: '{n}'  il2cpp={il2} anim={Animator.StringToHash(n)} fnv={Fnv1a(n)} java={JavaHash(n)}");
                    if (PlayerPrefab == null)
                    {
                        if (forced != null ? n.Equals(forced, StringComparison.OrdinalIgnoreCase)
                                           : n.IndexOf("player", StringComparison.OrdinalIgnoreCase) >= 0)
                            PlayerPrefab = n;
                    }
                }
                MelonLogger.Msg($"[prefab] player prefab chosen: {(PlayerPrefab ?? "(none, using hash 0)")}");
            }
            catch (Exception e) { MelonLogger.Error("[prefab] dump failed: " + e); }
        }
    }
}
