// Server-side checks for cheats no lag can explain (only the very obvious ones, like flying: nothing a lagging client
// could cause). Everything is measured on the client's own clock (the stamp on each movement sample), so a
// client that freezes or stutters also stops its own clock: lag bunches samples up, it never makes a bean cover more
// ground per second of its own time, or hang in the air.
//
//  - teleport : 120+ m between two samples at over 150 m/s, not after a respawn / server teleport and not landing on one
//  - speed    : over 3+ s of its own time, an average of more than 60 m/s across the ground (running is ~9.5, flung
//               off a spinner ~20 for a moment)
//  - fly      : in the air (nothing under the feet for 5 m) for 10+ s and not lower than where it left the ground
//               (any real jump or launch comes back down well inside that)
//
// Caught: eliminated from the round, logged, and reported to the backend (Discord log channel).
// -fganticheat 0 turns it off, -fganticheat log only logs.
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;

namespace KudoServer
{
    public static class AntiCheat
    {
        private static readonly string Mode = (Mod.ArgValue("-fganticheat") ?? "on").ToLowerInvariant();
        public static bool On => Mode != "0" && Mode != "off";
        public static bool LogOnly => Mode == "log";

        // (31 Oct: all 5 flags so far were false: respawns the server didn't make (Door Dash 26 m / 55 m back, Fruit
        // Chute 26 m), a Whirlygig fling at 30.5 m/s over 3 s, 4.5 s up on something in Jinxed. Loosened so only the
        // blatant is left: a jump across most of a course, 3 s at twice any fling, 10 s hanging in the air.)
        private const float TeleportDist = 120f, TeleportSpeed = 150f;
        private const float SpeedWindow = 3f, SpeedMax = 60f;
        private const float FlyTime = 10f, FlyDrop = 1f, GroundRay = 5f;
        private const float AfterTeleport = 4f, NearTeleport = 8f;

        private class State
        {
            public bool Has; public float T; public Vector3 P;
            public readonly List<(float t, Vector3 p)> Trail = new List<(float, Vector3)>();
            public float AirSince = -1f, AirY;
            public float TeleportAt = -99f; public Vector3 TeleportTo; public bool HasTeleportTo;
            public bool Caught;
        }
        private static readonly Dictionary<uint, State> _s = new Dictionary<uint, State>();

        public static void Reset() => _s.Clear();
        private static State Of(uint id) { if (!_s.TryGetValue(id, out var s)) _s[id] = s = new State(); return s; }

        /// <summary>The server moved this bean (respawn, level teleport): the jump that follows is ours, not theirs.</summary>
        public static void ServerTeleported(uint id, Vector3? to)
        {
            var s = Of(id);
            s.TeleportAt = Time.realtimeSinceStartup;
            if (to.HasValue) { s.TeleportTo = to.Value; s.HasTeleportTo = true; }
            s.Has = false; s.Trail.Clear(); s.AirSince = -1f;
        }

        /// <summary>One movement sample from a real player's game. Returns what it caught them doing, or null.</summary>
        public static string Check(uint id, float stamp, Vector3 pos, Func<Vector3, bool> nearRespawn)
        {
            if (!On) return null;
            var s = Of(id);
            if (s.Caught) return null;
            float real = Time.realtimeSinceStartup;
            // their clock way off ours: use ours (a cheat can't buy time by stamping its samples far apart: see dt below)
            float now = ServerMode.SimTime;
            if (Math.Abs(stamp - now) > 2f) stamp = now;
            bool justTeleported = real - s.TeleportAt < AfterTeleport;

            if (!s.Has) { s.Has = true; s.T = stamp; s.P = pos; s.Trail.Clear(); s.Trail.Add((stamp, pos)); return null; }
            if (stamp <= s.T) return null;                         // out of order / repeated
            float dt = Math.Max(stamp - s.T, 0.02f);

            // 1. teleport
            float d = Vector3.Distance(pos, s.P);
            if (d > TeleportDist && d / dt > TeleportSpeed)
            {
                bool ours = justTeleported || (s.HasTeleportTo && Vector3.Distance(pos, s.TeleportTo) < NearTeleport) || nearRespawn(pos);
                if (!ours) return Catch(s, $"teleport: {d:0.0} m in {dt:0.00} s ({d / dt:0} m/s) from {s.P} to {pos}");
                s.Trail.Clear(); s.AirSince = -1f;                 // a respawn: start over from here
            }
            s.T = stamp; s.P = pos;

            // 2. speed, over a few seconds of their own time
            s.Trail.Add((stamp, pos));
            while (s.Trail.Count > 2 && stamp - s.Trail[1].t >= SpeedWindow) s.Trail.RemoveAt(0);
            if (!justTeleported && s.Trail.Count >= 2)
            {
                var (t0, p0) = s.Trail[0];
                float span = stamp - t0;
                Vector3 flat = pos - p0; flat.y = 0f;
                if (span >= SpeedWindow && span < SpeedWindow * 3f && flat.magnitude / span > SpeedMax)
                    return Catch(s, $"speed: {flat.magnitude:0} m across the ground in {span:0.0} s ({flat.magnitude / span:0.0} m/s)");
            }

            // 3. fly: nothing under the feet, and not coming down
            bool ground = Physics.SphereCast(pos + Vector3.up * 0.6f, 0.35f, Vector3.down, out RaycastHit _, 0.6f + GroundRay, ~0, QueryTriggerInteraction.Ignore);
            if (ground || justTeleported) s.AirSince = -1f;
            else if (s.AirSince < 0f) { s.AirSince = stamp; s.AirY = pos.y; }
            else if (stamp - s.AirSince >= FlyTime && pos.y >= s.AirY - FlyDrop)
                return Catch(s, $"fly: {stamp - s.AirSince:0.0} s in the air with nothing under it, at {pos.y:0.0} m (left the ground at {s.AirY:0.0} m)");
            return null;
        }

        private static string Catch(State s, string what)
        {
            if (!LogOnly) s.Caught = true;
            else { s.Has = false; s.Trail.Clear(); s.AirSince = -1f; }    // (log only: carry on watching, from scratch)
            return what;
        }
    }
}
