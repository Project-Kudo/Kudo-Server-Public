// Keeps the server's game clock on real time during a round.
//
// Unity simulates at most "Maximum Allowed Timestep" of game time per frame (0.1 s in this build's settings) and throws
// the rest away. Every server frame that took longer than that (a garbage-collection pause, a burst of work) left the
// server's doors and walls a bit further behind real time, for the rest of the round: after one Gate Crash round the
// server had simulated 0.93 s less than really passed. Your game's doors follow the server's clock stamps, which are
// real time, so on your screen the bots walked into doors that were still open on the server, ~1 s in the past.
// Block Party's walls run on Unity's physics clock on both sides, so they drift apart the same way.
//
// Fix: while a round is playing, raise the cap so Unity runs the missed physics steps after a hitch instead of dropping
// them. If the server is genuinely overloaded (several slow frames in a row) the cap goes back to the game's 0.1 s for
// a while, so a slow server stays responsive instead of spiralling into huge catch-up frames.
// The setter for Time.maximumDeltaTime was stripped from this build's managed code, so it's called through the engine.
using System;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;

namespace KudoServer
{
    public static class ServerClock
    {
        private const float PlayCap = 0.5f;      // most game time one frame may catch up while a round plays
        private const float GameCap = 0.1f;      // the build's own setting (loading, menus, overloaded server)
        private const float SlowFrame = 0.2f;    // a frame this long counts towards "overloaded"
        private const int SlowRunLimit = 4;      // this many slow frames in a row: back to the game's cap
        private const float CalmNeeded = 5f;     // seconds of normal frames before raising the cap again

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SetFloat(float value);
        private static SetFloat _setMax;
        private static bool _resolved, _broken;

        private static float _lastReal = -1f;
        private static float _applied = -1f;
        private static bool _overloaded;
        private static int _slowRun;
        private static float _calmSince;

        // this round: real time and game time when play started
        private static bool _inPlay;
        private static float _real0, _game0, _lastBehind;
        private static int _hitches;
        private static float _worst, _nextLog;

        public static void OnUpdate()
        {
            float real = Time.realtimeSinceStartup;
            float frame = _lastReal < 0f ? 0f : real - _lastReal;
            _lastReal = real;

            bool playing;
            try { playing = Round.Running && real >= Round.GoTime; } catch { playing = false; }

            if (playing && !_inPlay)
            {
                _inPlay = true; _real0 = real; _game0 = Time.time; _lastBehind = 0f; _hitches = 0; _worst = 0f; _nextLog = 0f;
                _slowRun = 0; _overloaded = false; _calmSince = real;
            }
            else if (!playing && _inPlay)
            {
                _inPlay = false;
                float behind = Behind(real);
                MelonLogger.Msg($"[clock] round over: {real - _real0:0.0} s real, server simulated {Time.time - _game0:0.0} s " +
                                $"({Describe(behind)}), {_hitches} slow frame(s), worst {_worst:0.00} s");
            }

            if (_inPlay)
            {
                if (frame > SlowFrame) { _slowRun++; _calmSince = real; }
                else
                {
                    _slowRun = 0;
                    if (frame > 0.05f) _calmSince = real;
                }
                if (!_overloaded && _slowRun >= SlowRunLimit)
                {
                    _overloaded = true;
                    MelonLogger.Msg($"[clock] server can't keep up ({SlowRunLimit} frames over {SlowFrame:0.0} s in a row): back to the game's " +
                                    $"{GameCap:0.0} s cap so it stays responsive (doors/walls will drift until it calms down)");
                }
                else if (_overloaded && real - _calmSince >= CalmNeeded)
                {
                    _overloaded = false;
                    MelonLogger.Msg($"[clock] server is keeping up again: catching up after hitches again ({PlayCap:0.0} s cap)");
                }

                if (frame > GameCap)
                {
                    _hitches++;
                    _worst = Math.Max(_worst, frame);
                    if (real >= _nextLog)          // at most one line a second (an overloaded server has lots of these)
                    {
                        _nextLog = real + 1f;
                        float behind = Behind(real);
                        bool lost = behind - _lastBehind > 0.05f;
                        MelonLogger.Msg($"[clock] server frame took {frame:0.00} s: " +
                                        (lost ? $"{behind - _lastBehind:0.00} s dropped since the last report" : "physics steps caught up") +
                                        $" ({Describe(behind)} this round)");
                        _lastBehind = behind;
                    }
                }
            }

            // (big lobbies, more than 65 beans: no catching up at all. The server can't do 60 steps a second there anyway, and
            // with the 0.5 s cap it ran 30 steps in one frame after the start's hitch: frames of 2-7 s with nothing sent in
            // between, your game got the bots' moves in bursts and they jumped back and forth for ~10 s, until 4 slow frames
            // in a row put the cap back (24 Nov, 100 bots). Doors/walls drift instead, as they do once overloaded.)
            bool big = _inPlay && ServerPerf.Big;
            float want = _inPlay && !_overloaded && !big ? PlayCap : GameCap;
            if (want != _applied || Time.frameCount % 300 == 0) Apply(want);
        }

        // how far the server's game clock (doors, walls, physics) is behind real time since GO
        private static float Behind(float real) => (real - _real0) - (Time.time - _game0);

        private static string Describe(float behind) =>
            Math.Abs(behind) < 0.03f ? "server clock on real time" : $"server clock {behind:0.00} s behind real time";

        private static void Apply(float cap)
        {
            _applied = cap;
            if (_broken) return;
            try
            {
                if (!_resolved)
                {
                    _resolved = true;
                    _setMax = IL2CPP.ResolveICall<SetFloat>("UnityEngine.Time::set_maximumDeltaTime");
                }
                if (Math.Abs(Time.maximumDeltaTime - cap) < 0.0001f) return;
                _setMax(cap);
                float now = Time.maximumDeltaTime;
                if (Math.Abs(now - cap) > 0.0001f) throw new Exception($"it still reads {now:0.000} s");
                MelonLogger.Msg($"[clock] Unity's max game time per frame set to {cap:0.0} s" +
                                (cap > GameCap ? " (round playing: hitches get caught up, not dropped)" : ""));
            }
            catch (Exception e)
            {
                _broken = true;
                MelonLogger.Warning("[clock] could not change Unity's max time per frame, hitches will still drop time: " + e.Message);
            }
        }
    }
}
