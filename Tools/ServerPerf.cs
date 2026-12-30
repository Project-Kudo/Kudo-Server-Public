// Where a server frame goes (24 Nov, for 200-bean lobbies: 199 bots on Fall Mountain ran ~23 physics steps a
// second, ~43 ms a step, and the bots' brains were only ~12 ms of it; the rest wasn't measured anywhere).
//
// Every 5 s while a round runs, one [perf] line: our own code by part, and the gaps between our hooks, which are the
// game's and the engine's share. Unity's frame: every physics step (FixedUpdate scripts, ours among them, then the
// physics simulation), then Update scripts (ours among them), animation, LateUpdate scripts (ours), the rest.
//   between two of our FixedUpdates in one frame, and from the last one to our Update: the physics simulation plus
//     the game's own FixedUpdate scripts ("physics+game fixed")
//   from our Update to our LateUpdate: the game's Update scripts and the animators ("game update+anim")
//   from our LateUpdate to the next frame: LateUpdate scripts, the engine, and idle time when it's keeping up ("late+idle")
// Only with more than 65 beans: a normal lobby isn't measured at all. And once a round, 20 s after GO, the characters' own code is timed for 5 s (FallGuysCharacterController's
// FixedUpdate/Update/LateUpdate, MotorAgent.Update) so physics can be told apart from the game's character code.
using System;
using System.Diagnostics;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;
using Il2CppFG.Common.Character.MotorSystem;

namespace KudoServer
{
    public static class ServerPerf
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        public static double Now => Clock.Elapsed.TotalMilliseconds;

        // our own parts
        public const int SFixedNet = 0, SFixedPlayers = 1, SFixedSeeSaw = 2, SUpdClock = 3, SUpdUnet = 4, SUpdInbound = 5, SUpdRound = 6,
                         SUpdReplicate = 7, SUpdFlush = 8, SUpdOther = 9, SLate = 10, SCount = 11;
        private static readonly string[] SName = { "net objects (fixed)", "players+bots (fixed)", "see-saw", "clock", "UNet receive", "inbound",
                                                    "round", "replication", "send", "backend/logs", "late (motor states+send)" };
        private static readonly double[] _sect = new double[SCount];
        public static void Add(int s, double t0) { if (On) _sect[s] += Now - t0; }

        // (only for the big lobbies, more than 65 beans. Below that nothing here is measured or logged, and
        // nothing that trades bot quality for speed may switch on: a normal 60-bean round stays as it was)
        public const int BigLobby = 65;
        public static bool On { get; private set; }
        public static bool Big => On;
        private static void Restart()
        {
            _periodStart = -1; _lastFixedFrame = -1; _lastFixedEnd = _lastUpdEnd = _lastLateEnd = -1;
            _frames = _steps = 0; _ours = _fixedGap = _preUpd = _updToLate = _lateToNext = 0; Array.Clear(_sect, 0, SCount);
            if (_patched) { try { _h.UnpatchSelf(); } catch { } _patched = false; }      // (the round ended mid-sample)
        }

        private static int _frames, _steps, _lastFixedFrame = -1;
        private static double _ours, _fixedGap, _preUpd, _updToLate, _lateToNext;
        private static double _lastFixedEnd = -1, _lastUpdEnd = -1, _lastLateEnd = -1, _fixedStart, _updStart, _lateStart;
        private static double _periodStart = -1;
        private static int _gcIl0 = -1, _gcNet0;

        public static void FixedBegin()
        {
            if (!On) return;
            double t = Now; int f = Time.frameCount;
            if (_lastFixedFrame == f && _lastFixedEnd >= 0) _fixedGap += t - _lastFixedEnd;          // physics of the last step + game fixed scripts
            else if (_lastLateEnd >= 0) _lateToNext += t - _lastLateEnd;                             // a new frame
            _lastFixedFrame = f; _fixedStart = t; _steps++;
        }
        public static void FixedEnd() { if (!On) return; double t = Now; _ours += t - _fixedStart; _lastFixedEnd = t; }
        public static void UpdateBegin()
        {
            bool on = false;
            try { on = Round.Running && Round.PlayerCount > BigLobby; } catch { }
            if (on != On) { On = on; Restart(); if (on) MelonLogger.Msg($"[perf] more than {BigLobby} beans: timing the server ([perf] lines every 5 s)"); }
            if (!On) return;
            double t = Now; int f = Time.frameCount;
            if (_lastFixedFrame == f && _lastFixedEnd >= 0) _preUpd += t - _lastFixedEnd;            // the last step's physics + early Update scripts
            else if (_lastLateEnd >= 0) _lateToNext += t - _lastLateEnd;
            _updStart = t; _frames++;
        }
        public static void UpdateEnd() { if (!On) return; double t = Now; _ours += t - _updStart; _lastUpdEnd = t; }
        public static void LateBegin() { if (!On) return; double t = Now; if (_lastUpdEnd >= 0) _updToLate += t - _lastUpdEnd; _lateStart = t; }
        public static void LateEnd()
        {
            if (!On) return;
            double t = Now; _ours += t - _lateStart; _lastLateEnd = t;
            if (_periodStart < 0) { _periodStart = t; return; }
            if (t - _periodStart < 5000.0) return;
            double span = (t - _periodStart) / 1000.0;
            if (Round.Running && _steps > 0)
            {
                int beans = 0; try { beans = Round.PlayerCount; } catch { }
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < SCount; i++) if (_sect[i] / span >= 1.0) sb.Append($", {SName[i]} {_sect[i] / span:0}");
                // (garbage collections: the game's own heap fills with every boxed value an interop call hands back)
                int gcIl = -1, gcNet = GC.CollectionCount(0);
                try { gcIl = Il2CppSystem.GC.CollectionCount(0); } catch { }
                MelonLogger.Msg($"[perf] {span:0.0} s, {beans} bean(s): {_frames / span:0} frames/s, {_steps / span:0} physics steps/s. Per second of real time, in ms: " +
                                $"physics+game fixed {(_fixedGap + _preUpd) / span:0}, game update+anim {_updToLate / span:0}, late+idle {_lateToNext / span:0}, " +
                                $"ours {_ours / span:0} ({sb.ToString().TrimStart(',', ' ')}). Per physics step: physics+game fixed {(_fixedGap + _preUpd) / _steps:0.0} ms. " +
                                $"Garbage collections: game {(gcIl >= 0 && _gcIl0 >= 0 ? (gcIl - _gcIl0).ToString() : "?")}, ours {gcNet - _gcNet0}");
                _gcIl0 = gcIl; _gcNet0 = gcNet;
                SampleTick(beans);
            }
            _periodStart = t; _frames = _steps = 0; _ours = _fixedGap = _preUpd = _updToLate = _lateToNext = 0;
            Array.Clear(_sect, 0, SCount);
        }

        // ---- the characters' own code, timed for 5 s once a round (100+ beans) ----
        private static HarmonyLib.Harmony _h;
        private static bool _patched; private static int _sampleLoad = -1; private static double _sampleEnd;
        private static readonly double[] _cc = new double[4]; private static readonly int[] _ccN = new int[4];
        private static readonly string[] CcName = { "FallGuysCharacterController.FixedUpdate", "FallGuysCharacterController.Update", "FallGuysCharacterController.LateUpdate", "MotorAgent.Update" };
        private static double _ccT0; private static int _ccIdx = -1; private static double _sampleStart;

        private static void SampleTick(int beans)
        {
            if (_patched)
            {
                if (Now < _sampleEnd) return;
                double span = (Now - _sampleStart) / 1000.0;
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < 4; i++) sb.Append($"{(i > 0 ? ", " : "")}{CcName[i]} {_cc[i] / span:0} ms/s ({_ccN[i] / span:0} calls/s)");
                MelonLogger.Msg($"[perf] the characters' own code over {span:0.0} s, {beans} bean(s): {sb}");
                try { _h.UnpatchSelf(); MelonLogger.Msg("[perf] (timing hooks taken off)"); } catch (Exception e) { MelonLogger.Warning("[perf] couldn't take the timing hooks off: " + e.Message); }
                _patched = false;
                return;
            }
            if (beans <= BigLobby || _sampleLoad == StartPositions.LoadId || Time.realtimeSinceStartup < Round.GoTime + 20f) return;
            _sampleLoad = StartPositions.LoadId;
            try
            {
                _h ??= new HarmonyLib.Harmony("kudo.perf");
                var pre = typeof(ServerPerf).GetMethod(nameof(Pre0));
                void P(Type t, string m, string pre, string post)
                {
                    var mi = AccessTools.Method(t, m);
                    if (mi != null) _h.Patch(mi, prefix: new HarmonyMethod(typeof(ServerPerf).GetMethod(pre)), postfix: new HarmonyMethod(typeof(ServerPerf).GetMethod(post)));
                }
                P(typeof(FallGuysCharacterController), "FixedUpdate", nameof(Pre0), nameof(Post0));
                P(typeof(FallGuysCharacterController), "Update", nameof(Pre1), nameof(Post1));
                P(typeof(FallGuysCharacterController), "LateUpdate", nameof(Pre2), nameof(Post2));
                P(typeof(MotorAgent), "Update", nameof(Pre3), nameof(Post3));
                Array.Clear(_cc, 0, 4); Array.Clear(_ccN, 0, 4);
                _patched = true; _sampleStart = Now; _sampleEnd = Now + 5000.0;
                MelonLogger.Msg("[perf] timing the characters' own code for 5 s");
            }
            catch (Exception e) { MelonLogger.Warning("[perf] couldn't time the characters' code: " + e.Message); }
        }
        private static void Begin(int i) { _ccIdx = i; _ccT0 = Now; }
        private static void End(int i) { if (_ccIdx == i) { _cc[i] += Now - _ccT0; _ccN[i]++; _ccIdx = -1; } }
        public static void Pre0() => Begin(0); public static void Post0() => End(0);
        public static void Pre1() => Begin(1); public static void Post1() => End(1);
        public static void Pre2() => Begin(2); public static void Post2() => End(2);
        public static void Pre3() => Begin(3); public static void Post3() => End(3);
    }
}
