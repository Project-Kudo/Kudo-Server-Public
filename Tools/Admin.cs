// Admin commands from the client's admin panel (F1 in the client mod).
//
// The client sends GMT_CLIENT_REQUEST_GENERIC (type AutomationRequest, a dev hook the game already has) with the
// command in Data.StrParam1, e.g. "addtime 30" or "massmult 0.25 ball". Anything that changes the world (objects,
// scores, the timer, other players) has to happen here, because the server owns it. Movement cheats (fly, speed,
// jump, teleport) live in the client mod: your client owns your own position.
//
// Who may use them (Kudo.MayAdmin): with a backend, only accounts it says have the role "admin". WITHOUT a backend there
// is no check at all: anyone connected with a client that sends these can use them.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Messages;

namespace KudoServer
{
    public static class Admin
    {
        /// <summary>Launch options changed live (Mod.ArgValue checks these first): -fgdummies, -fgteam, -fgpushforce...</summary>
        public static readonly Dictionary<string, string> Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<IntPtr, float> _origMass = new Dictionary<IntPtr, float>();
        private static Vector3? _origGravity;

        public static void Handle(GameConnection from, GameMessageBase msg)
        {
            string cmd = "";
            try
            {
                var r = msg.TryCast<GameMessageClientRequestGeneric>();
                if (r == null) return;
                cmd = r.Data.StrParam1 ?? "";
                if (r.Type != GameMessageClientRequestGeneric.RequestType.AutomationRequest || cmd.Length == 0)
                {
                    MelonLogger.Msg($"[admin] <- request {r.Type} (ignored)");
                    return;
                }
                if (!Kudo.MayAdmin(from)) { MelonLogger.Warning($"[admin] '{cmd}' refused: {Kudo.NameOf(from) ?? "this player"} is not a Kudo admin"); return; }
                string result = Run(from, cmd.Trim());
                MelonLogger.Msg($"[admin] '{cmd}' -> {result}");
            }
            catch (Exception e) { MelonLogger.Warning($"[admin] '{cmd}' failed: {e.Message}"); }
        }

        private static float F(string[] a, int i, float def)
            => i < a.Length && float.TryParse(a[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : def;

        private static int I(string[] a, int i, int def) => i < a.Length && int.TryParse(a[i], out int v) ? v : def;

        private static string Run(GameConnection from, string line)
        {
            var a = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            switch (a[0].ToLowerInvariant())
            {
                // round
                case "qualify": return Round.AdminQualify(from);
                case "eliminate": return Round.AdminEliminate(from);
                case "qualifyteam": return Round.AdminQualifyTeam(from);
                case "endround": return Round.AdminEndRound();
                case "nextround":
                    Round.AdminQualify(from);
                    return Round.AdminEndRound();
                case "addtime": return Round.AdminAddTime(F(a, 1, 30f));
                case "settime": return Round.AdminSetTimeLeft(F(a, 1, 60f));
                case "addscore":
                    ServerMode.SetTeamScore(I(a, 1, 0), ServerMode.TeamScore(I(a, 1, 0)) + I(a, 2, 1));
                    return $"team {I(a, 1, 0)} score = {ServerMode.TeamScore(I(a, 1, 0))}";
                case "teamscore":
                    ServerMode.SetTeamScore(I(a, 1, 0), I(a, 2, 0));
                    return $"team {I(a, 1, 0)} score = {I(a, 2, 0)}";

                // physics
                case "massmult": return MassMult(F(a, 1, 1f), a.Length > 2 ? a[2] : null);
                case "massreset": return MassMult(1f, null);
                case "pushforce":
                    Overrides["-fgpushforce"] = F(a, 1, 4000f).ToString(CultureInfo.InvariantCulture);
                    return $"turnstile push force = {Overrides["-fgpushforce"]}";
                case "gravity":
                    _origGravity ??= Physics.gravity;
                    Physics.gravity = new Vector3(0f, F(a, 1, _origGravity.Value.y), 0f);
                    return $"server gravity = {Physics.gravity.y}";

                // dummies, tails, teams
                case "adddummy": return LoggingProcessor.AdminAddDummy();
                case "cleardummies": return Round.AdminRemoveDummies();
                case "setdummies":
                    Overrides["-fgdummies"] = I(a, 1, 5).ToString();
                    Show.DummyRoster = null;
                    return $"{Overrides["-fgdummies"]} dummies from the next round on";
                case "givetail": return Round.AdminGiveTail(from);
                case "taketail": return Round.AdminTakeTail(from);
                case "setteam":
                    if (I(a, 1, -1) < 0) { Overrides.Remove("-fgteam"); return "random team from the next round on"; }
                    Overrides["-fgteam"] = I(a, 1, 0).ToString();
                    return $"you'll be on team {Overrides["-fgteam"]} from the next round on";
                case "tailstart":
                    if (a.Length < 2 || a[1] == "random") { Overrides.Remove("-fgtail"); return "random tails from the next round on"; }
                    Overrides["-fgtail"] = a[1];
                    return $"-fgtail {a[1]} from the next round on";

                // bots (Stage 1: orders for the simulated dummies)
                case "bot": return Bots.Command(Round.NetIdOf(from), a);

                default: return "unknown command";
            }
        }

        // Scales the mass of every free-moving object in the level (not players, not kinematic machinery).
        // Optional name filter, e.g. "massmult 0.2 ball". Factor is always applied to the ORIGINAL mass.
        private static string MassMult(float factor, string filter)
        {
            if (factor <= 0f) return "factor must be > 0";
            int n = 0;
            var names = new HashSet<string>();
            foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
            {
                if (rb == null || rb.isKinematic || Players.IsProxy(rb.gameObject)) continue;
                if (!StartPositions.InLevel(rb)) continue;
                string name = rb.gameObject.name;
                if (filter != null && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                Balls.SetMass(rb, factor, "admin");      // also tells the clients: their copy is what you feel when pushing
                n++;
                if (names.Count < 6) names.Add(name);
            }
            return $"mass x{factor} on {n} object(s)" + (names.Count > 0 ? ": " + string.Join(", ", names) : "");
        }

        /// <summary>New level: forget the mass bookkeeping of the old one.</summary>
        public static void OnLevelChanged() => _origMass.Clear();
    }
}
