// Measurement for the "desync after a client freeze" (pairs with SyncDiag.cs in the client mod).
// While a round plays, every 0.25 s: the PC's wall clock, the server's clock that every snapshot is stamped with
// (SimTime), Unity's clocks, where the first few spinning things are in their turn, and where the bot with the lowest
// net id is. The client logs the same things at the same moments, so lining the two logs up by wall clock shows what
// your screen shows late and by how much. Changes nothing.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Il2Cpp;
using MelonLoader;
using UnityEngine;

namespace KudoServer
{
    public static class SyncDiag
    {
        private static readonly List<COMMON_Rotator> _rots = new List<COMMON_Rotator>();
        private static bool _inPlay;
        private static float _next, _nextFind;
        private static int _rotsLogged;

        public static void OnUpdate()
        {
            if (Mod.ArgValue("-fgsyncdiag") == "0") return;
            float real = Time.realtimeSinceStartup;
            bool playing;
            try { playing = Round.Running && real >= Round.GoTime; } catch { playing = false; }
            if (!playing) { if (_inPlay) { _inPlay = false; _rots.Clear(); } return; }
            if (!_inPlay) { _inPlay = true; _next = 0f; _nextFind = 0f; _rotsLogged = 0; _rots.Clear(); }
            if (real < _next) return;
            _next = real + (ServerPerf.Big ? 1f : 0.25f);     // (big lobbies: 200 positions a line, 4 lines a second to the console was up to 70 ms of every second)
            if (_rots.Count == 0 && real >= _nextFind) { _nextFind = real + 2f; Find(); }
            Log();
        }

        private static void Find()
        {
            try
            {
                var all = new List<COMMON_Rotator>();
                foreach (var r in UnityEngine.Object.FindObjectsOfType<COMMON_Rotator>())
                    if (r != null && r._rotationSpeed.sqrMagnitude > 0.01f) all.Add(r);
                all.Sort(Order);
                for (int i = 0; i < all.Count && i < 4; i++) _rots.Add(all[i]);
                if (_rots.Count > 0 && _rotsLogged++ == 0)
                {
                    var sb = new StringBuilder($"[sync] {all.Count} spinning thing(s); following:");
                    foreach (var r in _rots)
                    {
                        var p = r.transform.position; var s = r._rotationSpeed;
                        sb.Append($" ({p.x:0.0},{p.y:0.0},{p.z:0.0}) {r.gameObject.name} speed=({s.x:0},{s.y:0},{s.z:0}) syncToServer={r._syncToServer} waitForStart={r._waitForRoundStart};");
                    }
                    MelonLogger.Msg(sb.ToString());
                }
            }
            catch (Exception e) { MelonLogger.Warning("[sync] find failed: " + e.Message); }
        }

        private static int Order(COMMON_Rotator a, COMMON_Rotator b)
        {
            Vector3 p = a.transform.position, q = b.transform.position;
            int c = Mathf.RoundToInt(p.x * 10f).CompareTo(Mathf.RoundToInt(q.x * 10f));
            if (c == 0) c = Mathf.RoundToInt(p.z * 10f).CompareTo(Mathf.RoundToInt(q.z * 10f));
            if (c == 0) c = Mathf.RoundToInt(p.y * 10f).CompareTo(Mathf.RoundToInt(q.y * 10f));
            return c;
        }

        private static float Phase(Transform t)
        {
            Vector3 up = t.up, f = Vector3.ProjectOnPlane(t.forward, up);
            if (f.sqrMagnitude < 1e-4f) f = Vector3.ProjectOnPlane(t.right, up);
            Vector3 refv = Vector3.ProjectOnPlane(Mathf.Abs(up.x) < 0.9f ? Vector3.right : Vector3.forward, up);
            return Vector3.SignedAngle(refv, f, up);
        }

        private static void Log()
        {
            try
            {
                var inv = CultureInfo.InvariantCulture;
                var sb = new StringBuilder("[sync] wall=").Append(DateTime.Now.ToString("HH:mm:ss.fff", inv));
                sb.Append(" sim=").Append(ServerMode.SimTime.ToString("0.000", inv));
                sb.Append(" utime=").Append(Time.time.ToString("0.000", inv));
                sb.Append(" ufixed=").Append(Time.fixedTime.ToString("0.000", inv));
                for (int i = 0; i < _rots.Count; i++)
                    if (_rots[i] != null) sb.Append(" rot").Append(i).Append('=').Append(Phase(_rots[i].transform).ToString("0.0", inv));
                uint best = uint.MaxValue; GameObject bot = null;
                foreach (var (id, go) in Players.SimDummies()) if (id < best && go != null) { best = id; bot = go; }
                if (bot != null)
                {
                    var p = bot.transform.position;
                    sb.Append($" bot{best}=({p.x.ToString("0.00", inv)},{p.y.ToString("0.00", inv)},{p.z.ToString("0.00", inv)})");
                }
                MelonLogger.Msg(sb.ToString());

                var all = new StringBuilder("[syncbots] wall=").Append(DateTime.Now.ToString("HH:mm:ss.fff", inv));
                foreach (var (id, go) in Players.SimDummies())
                {
                    if (go == null) continue;
                    var q = go.transform.position;
                    all.Append(' ').Append(id).Append(':').Append(q.x.ToString("0.00", inv)).Append(',').Append(q.y.ToString("0.00", inv)).Append(',').Append(q.z.ToString("0.00", inv));
                }
                MelonLogger.Msg(all.ToString());
                var st = new StringBuilder("[syncstamps] wall=").Append(DateTime.Now.ToString("HH:mm:ss.fff", inv)).Append(" sim=").Append(ServerMode.SimTime.ToString("0.000", inv));
                foreach (var kv in Players.LastSent)
                {
                    var q = kv.Value.Item2;
                    st.Append(' ').Append(kv.Key).Append(':').Append(kv.Value.Item1.ToString("0.000", inv)).Append(',').Append(q.x.ToString("0.00", inv)).Append(',').Append(q.y.ToString("0.00", inv)).Append(',').Append(q.z.ToString("0.00", inv));
                }
                MelonLogger.Msg(st.ToString());
            }
            catch (Exception e) { MelonLogger.Warning("[sync] log failed: " + e.Message); }
        }
    }
}
