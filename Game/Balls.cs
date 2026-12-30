// Rock'n'Roll balls scaled to how many people can actually push them.
//
// The balls (COMMON_TeamQualificationObject, 240 kg) are tuned for a full team: the round is 15-30 players in 3 teams.
// Dummies don't push, so a team of you + dummies would be stuck. At round start each team's ball gets
//     mass = original * clamp(pushers on the team / BallTeamSize, 1/BallTeamSize, 1)
// (pushers: real players, and since 22 Nov our Rock'n'Roll bots too: they push like anyone)
// on the server AND on every client: your game simulates the ball you push itself, so its copy has to be just as
// light or it still feels heavy. (-fgballteam N sets the full-team size.)
// OFF by default since 22 Nov: our bots push now; -fgballteam 6 would bring the old scaling
// back. (3x heavier was tried and taken out: the game's push ignores weight.)
using System;
using System.Collections.Generic;
using System.Globalization;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Messages;

namespace KudoServer
{
    public static class Balls
    {
        private static readonly Dictionary<IntPtr, float> _orig = new Dictionary<IntPtr, float>();

        private static int TeamSize
        {
            get { int.TryParse(Mod.ArgValue("-fgballteam") ?? "0", out int n); return n; }
        }

        // 22 Nov: tried 3x the level's 240 kg (the ball felt much too light), but the game's own push doesn't
        // care about weight (bracePushForce 8.5 in ForceMode.Acceleration: measured, Rock'n'Roll probe): it went just as fast.
        // Back to the level's own weight (it has to be 1:1 with the real game).
        private const float Heavier = 1f;

        public static void OnRoundStart(Func<int, int> realPlayersOnTeam)
        {
            _orig.Clear();
            int full = TeamSize;
            try
            {
                foreach (var q in UnityEngine.Object.FindObjectsOfType<COMMON_TeamQualificationObject>())
                {
                    if (q == null || !StartPositions.InLevel(q)) continue;
                    var rb = q.GetComponent<Rigidbody>() ?? q.GetComponentInParent<Rigidbody>();
                    if (rb == null) continue;
                    int real = realPlayersOnTeam(q.TeamId);
                    float factor = Heavier * (full > 0 ? Mathf.Clamp((float)real / full, 1f / full, 1f) : 1f);
                    if (Math.Abs(factor - 1f) < 0.001f) continue;                 // (the level's own weight: nothing to do)
                    SetMass(rb, factor, full > 0 ? $"team {q.TeamId}: {real} pusher(s)" : $"team {q.TeamId}");
                }
            }
            catch (Exception e) { MelonLogger.Warning("[balls] scaling failed: " + e.Message); }
        }

        /// <summary>Mass = original * factor, on the server and on every client's copy.</summary>
        public static void SetMass(Rigidbody rb, float factor, string why)
        {
            if (!_orig.TryGetValue(rb.Pointer, out float orig)) _orig[rb.Pointer] = orig = rb.mass;
            float mass = orig * factor;
            rb.mass = mass;
            rb.WakeUp();
            var net = rb.GetComponentInParent<MPGNetObject>();
            if (net != null)
                ServerMode.SendModInstruction(ServerMode.ModSetMass, (int)net.netID_.m_NetworkID, mass);
            MelonLogger.Msg($"[balls] '{rb.name}' {why} -> mass {orig:0} x{factor:0.##} = {mass:0}" + (net == null ? " (not networked, server only)" : ""));
        }
    }
}
