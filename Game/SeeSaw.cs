// See Saw (knockout_seesaw_opener, level FallGuy_SeeSaw_variant2).
//
// The level (read off the level file, 20 Nov): 19 planks (PB_SeeSaw_01/02/03), each a 46 x 2 x 21 m box, a Rigidbody of
// 500 kg with no gravity and no drag, on a HingeJoint about the world z axis (the way the course runs) through its middle,
// 0.5 m below its top: so they tip left/right, and the course is crossed along the hinge line. The hinge has a spring back
// to level (70000 or 80000, damper 1) and stops at +-40/45/55 deg. Gravity in this game is 30 m/s2 (PhysicsManager), so
// a bean (64 kg) weighs ~1900 N.
//
// 20 Nov: with real players on them the planks only tilted very slightly. What tilts them is weight. The
// bots run the real character code on the server, so their weight is real physics. A real player isn't there at all:
// the server has their pusher (a capsule that follows where their game says they are, no gravity) and a copy of their
// character that ignores loose physics objects (Players.Separate), so the planks never felt a player's weight. Here, each
// physics step, a player standing on a plank pushes it down at their feet with a bean's weight, like the bots do.
//
// Also logged (UserData/SeeSawAI.log, it outlives the round): the planks as the server has them, and every 3 s each plank
// that has anyone on it: its tilt, who's on it and how far out, the turning force their weight makes and the spring that
// tilt works out to. That shows whether the bots' weight really gets through and how stiff the planks really are.
using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using Il2Cpp;

namespace KudoServer
{
    public static class SeeSaw
    {
        public static bool IsRound => Show.CurrentRound == "knockout_seesaw_opener";
        public const float BeanMass = 64f;          // a bean's Rigidbody (as Players' pusher)
        // The planks' springs, 4x the level's (21 Nov: the planks were too soft: they all jumped on the second seesaw,
        // which you can only get on from one side, it tilted and everyone fell; the log:
        // ~30 bots landed on the second plank, all ~6 m out on the one side you can get on from, 346 kN m against a spring
        // of 70000 per radian: pinned at its 40 deg stop). At 4x a bean 10 m out tips a plank ~4 deg instead of ~16, ten of
        // them ~40: a crowd on one side still tips it, but there's time to spread out before it goes over.
        public const float Stiffer = 4f;            // (5x tried 21 Nov, 4x is better)
        // ...and the first set (from the start to the first checkpoint, where the whole field is at once) another 4x, 16x the
        // level's (22 Nov: a run that went perfectly, except that real players wouldn't wait like that: so a stiffer
        // first set instead). That run had the bots reach the first plank spread over 10 s
        // (some walking at 15%). Simulated (59 bots, three planks, each bot up to ~1.5 m off its line, sliding on slopes):
        // with them spread over ~2 s, at 4x the second plank goes over every time, at 12x one run in four, at 16x none
        // (9-11 deg at most), at 20x 7-9; bunched tighter than 1.5 s even 20x isn't enough. A lone bean 10 m out tips a
        // 16x plank ~1 deg. So 7x the level's (1.75 x the 4x). (Simulated, the second
        // plank goes over at 7x unless they get on spread over ~6 s; but they should all be able to go at once. No spread
        // since.)
        public const float FirstSetStiffer = 7f / 4f;
        private static readonly Dictionary<int, float> _springWas = new Dictionary<int, float>();

        public class Plank
        {
            public string Name; public Rigidbody Rb; public HingeJoint Hinge; public BoxCollider Col; public Transform T;
            public float SpringWas; public bool FirstSet;
            public Matrix4x4 Rest;                  // its transform when level (read before anyone stepped on)
            public Vector3 LocalPivot;              // the hinge point, in its own space
            public float HalfLen, HalfWid, LocalTop, RestAngle;
            public float Cx, Cz, Top;               // level: middle and top, world
            public float HingeX, Rx;                // level: the hinge line's world x, and which way its own +x runs in world x (+1/-1)
            // where its far edge can be crossed (worked out once by the bots, level): x from (x) to (y), landing on a plank
            // whose hinge line is at x (z), or on solid ground (z NaN)
            public readonly List<Vector3> Exits = new List<Vector3>(); public readonly List<Plank> ExitTo = new List<Plank>(); public readonly List<float> ExitY = new List<float>(); public bool ExitsDone;   // (ExitTo: that plank, or null; ExitY: how high the ground there is)
            // this log window
            public int BotSteps, PlayerSteps; public float BotTorque, PlayerTorque, MaxAbsAngle; public int Samples; public float AngleSum;
            public int BotsNow, PlayersNow; public float BotTorqueNow, PlayerTorqueNow;
        }
        public static readonly List<Plank> Planks = new List<Plank>();
        private static int _loadId = -1;
        private static float _logAt, _gatherTry;
        private static bool _header, _paramsLogged;
        private static readonly List<(uint id, Vector3 pos, float vy)> _feet = new List<(uint, Vector3, float)>();
        private static readonly List<Vector3> _botFeet = new List<Vector3>();

        private static string LogFile => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "SeeSawAI.log");
        public static void Log(string msg)
        {
            MelonLogger.Msg(msg);
            try
            {
                if (!_header) { _header = true; System.IO.File.AppendAllText(LogFile, $"\n==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {Show.CurrentRound} ====\n"); }
                System.IO.File.AppendAllText(LogFile, $"{DateTime.Now:HH:mm:ss.fff} {msg}\n");
            }
            catch { }
        }

        // the planks, once per level load (asked for while the bots' map is being built, before GO: nobody on them yet)
        public static void Gather()
        {
            if (!IsRound) return;
            if (_loadId == StartPositions.LoadId && Planks.Count > 0) return;
            float now = Time.realtimeSinceStartup;
            if (now < _gatherTry) return;
            _gatherTry = now + 1f;
            Planks.Clear(); _header = false; _paramsLogged = false;
            try
            {
                foreach (var ss in UnityEngine.Object.FindObjectsOfType<COMMON_SeeSaw>())
                {
                    if (ss == null || !StartPositions.InLevel(ss)) continue;
                    var rb = ss.GetComponent<Rigidbody>() ?? ss.GetComponentInParent<Rigidbody>();
                    var hj = rb != null ? rb.GetComponent<HingeJoint>() : null;
                    var col = rb != null ? rb.GetComponent<BoxCollider>() : null;
                    if (rb == null || hj == null || col == null) continue;
                    var t = rb.transform;
                    float springWas = 0f;
                    try
                    {
                        int id = hj.GetInstanceID();
                        if (!_springWas.TryGetValue(id, out float was)) { was = hj.spring.spring; _springWas[id] = was; }
                        var sp = hj.spring; sp.spring = was * Stiffer; hj.spring = sp; springWas = was;
                    }
                    catch { }
                    var pl = new Plank
                    {
                        Name = rb.gameObject.name, Rb = rb, Hinge = hj, Col = col, T = t, Rest = t.localToWorldMatrix,
                        LocalPivot = hj.anchor, HalfLen = col.size.x * 0.5f, HalfWid = col.size.z * 0.5f,
                        LocalTop = col.center.y + col.size.y * 0.5f, RestAngle = hj.angle, SpringWas = springWas,
                    };
                    Vector3 c = t.TransformPoint(col.center); var b = col.bounds;
                    pl.Cx = c.x; pl.Cz = c.z; pl.Top = b.max.y;
                    pl.HingeX = t.TransformPoint(pl.LocalPivot).x; pl.Rx = t.right.x >= 0f ? 1f : -1f;
                    Planks.Add(pl);
                }
                if (Planks.Count > 0) _loadId = StartPositions.LoadId;
                // the first set: the rows from the start (the course runs +z here) for as long as each is within 3 m of the
                // one before (the first checkpoint is ~40 m on)
                var byZ = new List<Plank>(Planks);
                byZ.Sort((u, v) => u.Cz.CompareTo(v.Cz));
                float reach = byZ.Count > 0 ? byZ[0].Cz - byZ[0].HalfWid : 0f;
                var first = new System.Text.StringBuilder();
                foreach (var pl in byZ)
                {
                    if (pl.Cz - pl.HalfWid > reach + 3f) break;
                    reach = Math.Max(reach, pl.Cz + pl.HalfWid);
                    pl.FirstSet = true;
                    try { if (pl.SpringWas > 0f) { var sp = pl.Hinge.spring; sp.spring = pl.SpringWas * Stiffer * FirstSetStiffer; pl.Hinge.spring = sp; } } catch { }
                    first.Append(first.Length > 0 ? ", " : "").Append($"'{pl.Name}' (z {pl.Cz:0})");
                }
                Log($"[seesaw] {Planks.Count} plank(s) found, springs made {Stiffer:0}x the level's, the first set {Stiffer * FirstSetStiffer:0.#}x: {first}; gravity {Physics.gravity.y:0.0}, physics step {Time.fixedDeltaTime * 1000f:0.0} ms");
            }
            catch (Exception e) { Log("[seesaw] looking for the planks: " + e.Message); }
        }

        // the plank under a point (standing on it or just above), with the point in the plank's own space
        public static Plank PlankUnder(Vector3 p, out Vector3 local)
        {
            local = Vector3.zero;
            foreach (var pl in Planks)
            {
                if (pl.T == null) continue;
                if (Math.Abs(p.x - pl.Cx) > pl.HalfLen + 3f || Math.Abs(p.z - pl.Cz) > pl.HalfWid + 1f) continue;
                Vector3 lp = pl.T.InverseTransformPoint(p);
                if (Math.Abs(lp.x - pl.Col.center.x) > pl.HalfLen + 0.3f || Math.Abs(lp.z - pl.Col.center.z) > pl.HalfWid + 0.3f) continue;
                float above = lp.y - pl.LocalTop;
                if (above < -0.6f || above > 2.5f) continue;
                local = lp;
                return pl;
            }
            return null;
        }

        // where a point on a tilted plank would be with the plank level (the bots' map was made with the planks level)
        public static Vector3 Flatten(Vector3 p)
        {
            var pl = PlankUnder(p, out var lp);
            return pl == null ? p : pl.Rest.MultiplyPoint3x4(lp);
        }

        // how far out from the hinge line a point on the plank is (m, signed along the plank), and how far that side is
        // tipped down (deg; negative: tipped up)
        // how high its top is at world (x, z), the way it's tipped right now
        public static float SurfaceY(Plank pl, float x, float z)
        {
            Vector3 p0 = pl.T.TransformPoint(new Vector3(pl.LocalPivot.x, pl.LocalTop, pl.LocalPivot.z)), n = pl.T.up;
            if (n.y < 0.2f) return p0.y;
            return p0.y - (n.x * (x - p0.x) + n.z * (z - p0.z)) / n.y;
        }

        public static bool OnPlank(Vector3 p, out Plank pl, out float outM, out float downDeg)
        {
            outM = 0f; downDeg = 0f;
            pl = PlankUnder(p, out var lp);
            if (pl == null) return false;
            outM = lp.x - pl.LocalPivot.x;
            float s = outM >= 0f ? 1f : -1f;
            Vector3 piv = pl.T.TransformPoint(new Vector3(pl.LocalPivot.x, pl.LocalTop, lp.z));
            Vector3 edge = pl.T.TransformPoint(new Vector3(pl.LocalPivot.x + s * 5f, pl.LocalTop, lp.z));
            downDeg = Mathf.Asin(Mathf.Clamp((piv.y - edge.y) / 5f, -1f, 1f)) * Mathf.Rad2Deg;
            return true;
        }

        // the next plank along the course from p (its near edge within `within` m ahead; of a row of them, the one whose
        // hinge line is nearest across), not the one p is on
        public static Plank PlankAhead(Vector3 p, float fz, float within, Plank notThis, out float dist)
        {
            Plank best = null; dist = 0f; float bestX = float.MaxValue;
            foreach (var pl in Planks)
            {
                if (pl == notThis || pl.T == null) continue;
                float d = (pl.Cz - fz * pl.HalfWid - p.z) * fz;
                if (d <= 0f || d > within) continue;
                float dx = Math.Abs(pl.Cx - p.x);
                if (dx > pl.HalfLen + 6f) continue;
                if (dx < bestX) { bestX = dx; best = pl; dist = d; }
            }
            return best;
        }

        // how far the plank's own +x side is tipped down (deg), and how fast that's changing (deg/s)
        public static float DownPlus(Plank pl)
        {
            Vector3 r = pl.T.right;
            return -Mathf.Asin(Mathf.Clamp(r.y, -1f, 1f)) * Mathf.Rad2Deg;
        }
        public static float DownPlusRate(Plank pl)
        {
            // (turning about its own z, the hinge: +z turns its +x side up)
            try { return -pl.T.InverseTransformDirection(pl.Rb.angularVelocity).z * Mathf.Rad2Deg; } catch { return 0f; }
        }

        // each physics step: real players' weight on the planks, and the numbers for the log
        public static void FixedUpdate()
        {
            if (!IsRound || !Round.Running) return;
            Gather();
            if (Planks.Count == 0) return;
            if (!_paramsLogged) LogParams();
            Vector3 gForce = Physics.gravity * BeanMass;
            foreach (var pl in Planks) { pl.BotsNow = pl.PlayersNow = 0; pl.BotTorqueNow = pl.PlayerTorqueNow = 0f; }

            // real players: their weight, where their game says their feet are
            Players.RealFeet(_feet);
            foreach (var (id, pos, vy) in _feet)
            {
                if (vy > 2f) continue;                          // (on the way up off a jump)
                foreach (var pl in Planks)
                {
                    if (pl.Col == null) continue;
                    if (Math.Abs(pos.x - pl.Cx) > pl.HalfLen + 3f || Math.Abs(pos.z - pl.Cz) > pl.HalfWid + 1f) continue;
                    if (!pl.Col.Raycast(new Ray(pos + Vector3.up * 0.6f, Vector3.down), out var hit, 1.4f)) continue;
                    pl.Rb.AddForceAtPosition(gForce, hit.point, ForceMode.Force);
                    float arm = Vector3.Dot(hit.point - pl.T.TransformPoint(pl.LocalPivot), Flat(pl.T.right));
                    pl.PlayersNow++; pl.PlayerTorqueNow += arm * gForce.magnitude;
                    break;
                }
            }
            // bots: their weight is the physics' own; counted here for the log
            Bots.BotFeet(_botFeet);
            foreach (var pos in _botFeet)
                foreach (var pl in Planks)
                {
                    if (pl.Col == null) continue;
                    if (Math.Abs(pos.x - pl.Cx) > pl.HalfLen + 3f || Math.Abs(pos.z - pl.Cz) > pl.HalfWid + 1f) continue;
                    if (!pl.Col.Raycast(new Ray(pos + Vector3.up * 0.6f, Vector3.down), out var hit, 1.4f)) continue;
                    float arm = Vector3.Dot(hit.point - pl.T.TransformPoint(pl.LocalPivot), Flat(pl.T.right));
                    pl.BotsNow++; pl.BotTorqueNow += arm * gForce.magnitude;
                    break;
                }
            foreach (var pl in Planks)
            {
                float ang = 0f; try { ang = pl.Hinge.angle; } catch { }
                pl.Samples++; pl.AngleSum += ang; pl.MaxAbsAngle = Math.Max(pl.MaxAbsAngle, Math.Abs(ang));
                pl.BotSteps += pl.BotsNow; pl.PlayerSteps += pl.PlayersNow; pl.BotTorque += pl.BotTorqueNow; pl.PlayerTorque += pl.PlayerTorqueNow;
            }
            float now = Time.realtimeSinceStartup;
            if (now >= _logAt) { _logAt = now + 3f; LogWindow(); }
        }

        private static Vector3 Flat(Vector3 v) { v.y = 0f; return v.sqrMagnitude > 1e-6f ? v.normalized : Vector3.right; }

        private static void LogParams()
        {
            _paramsLogged = true;
            try
            {
                var pl = Planks[0];
                var sp = pl.Hinge.spring; var lim = pl.Hinge.limits;
                Log($"[seesaw] e.g. '{pl.Name}' at x {pl.Cx:0.0} z {pl.Cz:0.0}: {pl.Rb.mass:0} kg, inertia {pl.Rb.inertiaTensor}, max spin {pl.Rb.maxAngularVelocity:0.0} rad/s, " +
                    $"spring {sp.spring:0} damper {sp.damper:0.0} (on: {pl.Hinge.useSpring}), stops {lim.min:0}..{lim.max:0} (on: {pl.Hinge.useLimits}), " +
                    $"{pl.HalfLen * 2f:0} m long, level angle {pl.RestAngle:0.0}; a bean 10 m out turns it with {BeanMass * Math.Abs(Physics.gravity.y) * 10f:0} N m " +
                    $"(that's {BeanMass * Math.Abs(Physics.gravity.y) * 10f / Math.Max(1f, sp.spring) * Mathf.Rad2Deg:0.0} deg if the spring is per radian, " +
                    $"{BeanMass * Math.Abs(Physics.gravity.y) * 10f / Math.Max(1f, sp.spring):0.00} deg if per degree)");
            }
            catch (Exception e) { Log("[seesaw] plank settings: " + e.Message); }
        }

        private static void LogWindow()
        {
            var sb = new System.Text.StringBuilder();
            int shown = 0;
            foreach (var pl in Planks)
            {
                if (pl.Samples == 0) continue;
                float avgAng = pl.AngleSum / pl.Samples, bots = (float)pl.BotSteps / pl.Samples, players = (float)pl.PlayerSteps / pl.Samples;
                float bt = pl.BotTorque / pl.Samples, pt = pl.PlayerTorque / pl.Samples;
                if (bots > 0.05f || players > 0.05f || pl.MaxAbsAngle > 1.5f)
                {
                    float tq = bt + pt, rad = Math.Abs(avgAng) * Mathf.Deg2Rad;
                    string k = rad > 0.02f && Math.Abs(tq) > 500f ? $", works out to {Math.Abs(tq) / rad:0} N m/rad" : "";
                    sb.Append($"\n   '{pl.Name}' x {pl.Cx:0} z {pl.Cz:0}: tilt avg {avgAng:+0.0;-0.0} deg (max {pl.MaxAbsAngle:0.0}), on it {bots:0.0} bot(s) " +
                              $"turning it {bt / 1000f:+0.0;-0.0} kN m, {players:0.0} player(s) {pt / 1000f:+0.0;-0.0} kN m{k}");
                    shown++;
                }
                pl.Samples = 0; pl.AngleSum = 0f; pl.MaxAbsAngle = 0f; pl.BotSteps = pl.PlayerSteps = 0; pl.BotTorque = pl.PlayerTorque = 0f;
            }
            if (shown > 0) Log($"[seesaw] {Time.realtimeSinceStartup - Round.GoTime:0} s:{sb}");
        }

        public static void Reset() { _logAt = 0f; _header = false; _paramsLogged = false; }
    }
}
