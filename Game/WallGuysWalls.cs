// Wall Guys' sinking walls.
//
// Each of the 4 walls has a middle section (Prefab_WallGuys_Wall_N/MovingSection, a COMMON_MovingPlatform) that slides
// down once, at 0.05 m/s: 2.6 m, 3.8 m, 7.8 m and 4.9 m, first wall to last (so shorter blocks get to the top too, says
// the wiki; added by Mediatonic's designer so griefers can't stop a whole lobby). The
// level gives them waits of 10, 20, 40 and 60 s (the further the wall, the later it starts), but puts them in startDelay,
// which COMMON_MovingPlatform only reads before a repeat: HandleState's state 0 waits _initialDelay (0 here), state 4
// waits startDelay, and state 1 ends in state 5 (done) when _shouldRepeat is off, which it is (IDA, 25 Nov: jump table at
// 0x4F6FB8). So in this build all four walls started sinking at GO, too fast and too low (25 Nov). The wait
// goes where the game reads it: _initialDelay. The client does the same (Kudo-Client
// Gameplay/WallGuysWalls.cs), so the walls your game shows and the ones the server's boxes lean on stay together.
using System;
using MelonLoader;
using UnityEngine;
using Il2Cpp;

namespace KudoServer
{
    internal static class WallGuysWalls
    {
        public static void Apply()
        {
            foreach (var pl in UnityEngine.Object.FindObjectsOfType<COMMON_MovingPlatform>())
            {
                try
                {
                    var par = pl.transform.parent;
                    if (par == null || !par.name.StartsWith("Prefab_WallGuys_Wall", StringComparison.OrdinalIgnoreCase)) continue;
                    float drop = pl.relativeEndpoint.magnitude;
                    if (pl._shouldRepeat || pl._initialDelay > 0f || pl.startDelay <= 0f)
                    {
                        MelonLogger.Msg($"[wallguys] {par.name}: left as it is (repeat={pl._shouldRepeat}, wait {pl._initialDelay} s, startDelay {pl.startDelay} s)");
                        continue;
                    }
                    pl._initialDelay = pl.startDelay;
                    MelonLogger.Msg($"[wallguys] {par.name}: sinks {drop:0.0} m at {pl.speed} m/s ({drop / Math.Max(0.001f, pl.speed):0} s) " +
                                    $"after a {pl._initialDelay:0} s wait from GO (the level's startDelay)");
                }
                catch (Exception e) { MelonLogger.Warning("[wallguys] a wall: " + e.Message); }
            }
        }
    }
}
