// Bots grabbing real players. A server-run bot hands the game its grab target itself (see Bots.TickGrab), and the
// game then checks the target can be grabbed. For a real player that check runs against the server's copy of them,
// which is only half a character (its motor isn't simulated here), so it always said no: the bot's grab never got
// past "reaching for it", the button was effectively re-pressed every frame and you saw grab spam instead of a hold.
// For a bot grabbing a real player's copy, within reach, skip that check: the grab goes through and is held.
using System;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using Il2Cpp;
using Il2CppFG.Common;
using Il2CppFG.Common.Character;
using Il2CppFG.Common.Character.MotorSystem;

namespace KudoServer
{
    [HarmonyPatch(typeof(MotorFunctionPlayerGrab), "IsValidTarget")]
    public static class BotGrabsPlayerPatch
    {
        private static int _allowed, _crownAllowed, _mirrorAllowed;
        public static void Postfix(MotorFunctionPlayerGrab __instance, GrabTarget grabTarget, ref bool __result)
        {
            if (__result || !ServerMode.Active) return;
            try
            {
                var grabber = __instance.MotorAgent?.Character;
                if (grabber == null) return;
                // a real player's server copy (30 Oct: your friend never saw you grab him: the copy's grab never got past
                // this check, so the others' games never heard "grabbing"). Their own game already decided they're
                // grabbing someone: let the copy grab any bean (bot or player) roughly within reach.
                if (Players.IsMirrorCopy(grabber.gameObject))
                {
                    var tgo = grabTarget?.TargetGameObject;
                    var tch = tgo == null ? null : tgo.GetComponentInParent<FallGuysCharacterController>();
                    if (tch == null || tch.Pointer == grabber.Pointer || !Players.IsProxy(tch.gameObject)) return;
                    // (reach measured flat, plus up to 2.5 m of height: a bean in the middle of a jump can be grabbed and pulled down)
                    Vector3 gd = tch.transform.position - grabber.transform.position;
                    float dy = Math.Abs(gd.y); gd.y = 0f;
                    if (gd.magnitude > Bots.GrabReach + 1.2f || dy > 2.5f) return;
                    __result = true;
                    if (_mirrorAllowed++ == 0) MelonLogger.Msg("[players] letting real players' server copies grab (so the others see the grab)");
                    return;
                }
                if (!Players.IsSimDummy(grabber.gameObject)) return;          // only our bots
                var go = grabTarget?.TargetGameObject;
                if (go == null) return;
                // the crown (Fall Mountain): a bot reaching for it really grabs (arms up, like a player's)
                if (go.GetComponentInParent<COMMON_GrabToQualify>() != null)
                {
                    __result = true;
                    if (_crownAllowed++ == 0) MelonLogger.Msg("[bots] letting bots grab the crown");
                    return;
                }
                var target = go.GetComponentInParent<FallGuysCharacterController>();
                if (target == null || target.Pointer == grabber.Pointer) return;
                if (!Players.IsProxy(target.gameObject) || Players.IsSimDummy(target.gameObject)) return;   // a real player's copy
                if (Vector3.Distance(grabber.transform.position, target.transform.position) > Bots.ReachNow + 0.4f) return;   // arm's length (plus slack to keep a hold)
                __result = true;
                if (_allowed++ == 0) MelonLogger.Msg("[bots] letting bots grab real players (their server copy can't answer the game's 'can be grabbed' check)");
            }
            catch { }
        }
    }

    // A real player grabbing one of our bots in mid-air: the game's own "can this one be grabbed" said no for a bean in
    // a jump, so on the server the grab never took, your game got "grab broken" and showed the shove instead (1 Nov).
    // The player's game already decided it's a grab: let the copy have it.
    [HarmonyPatch(typeof(MotorFunctionPlayerGrab), "CanBeGrabbed")]
    public static class MirrorGrabsAirborneBotPatch
    {
        private static int _n;
        public static void Postfix(MotorFunctionPlayerGrab __instance, FallGuysCharacterController __0, ref bool __result)
        {
            if (__result || !ServerMode.Active || __0 == null) return;
            try
            {
                var grabber = __instance.MotorAgent?.Character;
                if (grabber == null || !Players.IsMirrorCopy(grabber.gameObject) || !Players.IsSimDummy(__0.gameObject)) return;
                Vector3 gd = __0.transform.position - grabber.transform.position;
                float dy = Math.Abs(gd.y); gd.y = 0f;
                if (gd.magnitude > Bots.GrabReach + 1.2f || dy > 2.5f) return;
                __result = true;
                if (_n++ < 3) MelonLogger.Msg($"[players] a player grabs a bot the game said can't be grabbed ({dy:0.0} m above/below them, {gd.magnitude:0.0} m away): letting it");
            }
            catch { }
        }
    }

    // The real reason bot grabs looked like button mashing: a held player grab only stays on once the SERVER confirms
    // it (MotorFunctionPlayerGrab.GrabConfirmed). Nothing confirmed our bots' grabs, so each one timed out after a
    // moment, the still-held button started a new one, and so on. We are the server: confirm our bots' grabs as soon
    // as they're active (the same thing the client mod does for your own grabs). They now hold until the grab ends
    // with the shove, like a player's.
    [HarmonyPatch(typeof(MotorFunctionPlayerGrabStateActive), "UpdateState")]
    public static class BotGrabConfirmPatch
    {
        private static int _confirmed;
        // bots whose grab is in its held (active) state right now, by their GameObject, with when we last saw it
        private static readonly System.Collections.Generic.Dictionary<IntPtr, float> _activeAt = new System.Collections.Generic.Dictionary<IntPtr, float>();
        public static bool Holding(GameObject bot)
        {
            if (bot == null) return false;
            return _activeAt.TryGetValue(bot.Pointer, out float t) && Time.realtimeSinceStartup - t < 0.15f;
        }

        public static void Prefix(MotorFunctionPlayerGrabStateActive __instance)
        {
            if (!ServerMode.Active) return;
            try
            {
                var grab = __instance._motorFunction?.TryCast<MotorFunctionPlayerGrab>();
                if (grab == null) return;
                var who = grab.MotorAgent?.Character;
                if (who == null || !(Players.IsSimDummy(who.gameObject) || Players.IsMirrorCopy(who.gameObject))) return;   // bots and real players' copies
                if (_activeAt.Count > 500) _activeAt.Clear();
                _activeAt[who.gameObject.Pointer] = Time.realtimeSinceStartup;
                if (grab.GrabConfirmed) return;
                grab.GrabConfirmed = true;
                if (_confirmed++ == 0) MelonLogger.Msg("[bots] confirming bot grabs server-side (they hold now instead of re-grabbing)");
            }
            catch { }
        }

        // A bot holding a REAL player: your game doesn't simulate "being grabbed" from what it sees (the real server
        // used to drive that), so tell the client mod: while the hold lasts, 10 times a second "you're held, the
        // grabber is here" (it slows you and pulls you along), and when the grab ends after a proper hold, "tussle":
        // the shove that knocks the egg out of your arms.
        private class Hold { public uint Target, Grabber; public float Since, NextSend; public Vector3 GrabberPos, TargetPos; }
        private static readonly System.Collections.Generic.Dictionary<IntPtr, Hold> _holds = new System.Collections.Generic.Dictionary<IntPtr, Hold>();
        public const byte ModHeld = 201, ModTussle = 202;

        /// <summary>Is this bot holding that player right now?</summary>
        public static bool BotHolding(uint bot, uint target)
        {
            float now = Time.realtimeSinceStartup;
            foreach (var h in _holds.Values) if (h.Grabber == bot && h.Target == target && now - h.NextSend < 0.5f) return true;
            return false;
        }

        public static void Postfix(MotorFunctionPlayerGrabStateActive __instance, int __result)
        {
            if (!ServerMode.Active) return;
            try
            {
                var grab = __instance._motorFunction?.TryCast<MotorFunctionPlayerGrab>();
                var who = grab?.MotorAgent?.Character;
                if (who == null || !Players.IsSimDummy(who.gameObject)) return;
                float now = Time.realtimeSinceStartup;
                bool leaving = __result != -1 && __result != grab.CurrentID;
                _holds.TryGetValue(grab.Pointer, out var h);
                if (!leaving)
                {
                    GameObject go = null;
                    try { go = grab.grabTarget?.TargetGameObject; } catch { }
                    var net = go == null ? null : go.GetComponentInParent<MPGNetObject>();
                    if (net == null || !Players.IsProxy(net.gameObject) || Players.IsSimDummy(net.gameObject)) return;
                    uint id = net.netID_.m_NetworkID;
                    uint me = 0; try { me = who.GetComponentInParent<MPGNetObject>()?.netID_.m_NetworkID ?? 0u; } catch { }
                    if (h == null || h.Target != id) _holds[grab.Pointer] = h = new Hold { Target = id, Grabber = me, Since = now };
                    h.GrabberPos = who.transform.position; h.TargetPos = net.transform.position;
                    if (now >= h.NextSend) { h.NextSend = now + 0.1f; ServerMode.SendModInstruction(ModHeld, (int)id, h.GrabberPos.x, h.GrabberPos.z); }
                    return;
                }
                if (h == null) return;
                _holds.Remove(grab.Pointer);
                if (now - h.Since < 0.6f) return;                                  // a brush, not a hold
                if (Players.IsHoldingNow(h.Target, h.Grabber)) { MelonLogger.Msg($"[bots] bot {h.Grabber} lets go of player {h.Target}, who's holding it back (hug): no shove"); return; }
                Vector3 dir = h.TargetPos - h.GrabberPos; dir.y = 0f;
                dir = dir.sqrMagnitude > 0.01f ? dir.normalized : who.transform.forward;
                ServerMode.SendModInstruction(ModTussle, (int)h.Target, dir.x, dir.z);
                MelonLogger.Msg($"[bots] bot shoves player {h.Target} after a {now - h.Since:0.0} s hold (tussle)");
            }
            catch { }
        }
    }

    // Before a grab can even start, the game asks the grabber's "someone's right in front of me" trigger
    // (CloseCharacterTracker) whether it's touching a character. On the server those triggers never fill up for our
    // bots (the diagnostics showed every bot grab stuck at "reaching", never active), so the bot reached forever.
    // For a bot whose grab target is within arm's length, answer yes ourselves.
    [HarmonyPatch(typeof(CharacterTriggerTracker), "get_HasCharacters")]
    public static class BotGrabReachPatch
    {
        private static readonly System.Collections.Generic.Dictionary<IntPtr, FallGuysCharacterController> _owner =
            new System.Collections.Generic.Dictionary<IntPtr, FallGuysCharacterController>();
        private static int _helped;

        public static void Postfix(CharacterTriggerTracker __instance, ref bool __result)
        {
            if (__result || !ServerMode.Active || __instance == null) return;
            try
            {
                if (!_owner.TryGetValue(__instance.Pointer, out var fg))
                {
                    fg = __instance.GetComponentInParent<FallGuysCharacterController>();
                    if (_owner.Count > 500) _owner.Clear();
                    _owner[__instance.Pointer] = fg;
                }
                bool mirror = fg != null && Players.IsMirrorCopy(fg.gameObject);
                if (fg == null || !(mirror || Players.IsSimDummy(fg.gameObject))) return;
                var agent = fg.GetComponentInChildren<MotorAgent>() ?? fg.GetComponentInParent<MotorAgent>();
                var task = agent?.MotorTasks?.GetTask<MotorTaskGrab>();
                var go = task?.playerGrabTarget?.TargetGameObject;
                if (task == null || !task.isRequested || go == null) return;
                Vector3 d = go.transform.position - fg.transform.position; d.y = 0f;
                // To START a grab they must be right there. But the game also asks this every frame of a HOLD and drops the
                // grab the moment it says no, and your game only hears "you're held" (and slows you) a beat later: in
                // that beat you'd run out of reach and the first grab became a tap. So a hold gets a leash, the way a
                // held player can't just walk off in the real game.
                float reach = BotGrabConfirmPatch.Holding(fg.gameObject) ? Math.Max(Bots.HoldLeash, Bots.ReachNow + 0.2f) : Bots.ReachNow + (mirror ? 1.2f : 0.1f);
                if (d.magnitude > reach) return;
                __result = true;
                if (_helped++ == 0) MelonLogger.Msg("[bots] bot grabs: answering the 'someone in front of me' check for bots (it never fills on the server)");
            }
            catch { }
        }
    }

    // A real player's grab on their server copy: the grab task copied in from their game names the target by net id
    // only; the server-side object it points at (TargetGameObject) is filled in on the grabbing player's own game, not
    // here. With it empty the copy's "attempt grab" state never found a valid target, so the copy never grabbed and the
    // others never saw the grab animation (30 Oct). Fill it in from the net id, like the bots' grabs get it.
    [HarmonyPatch(typeof(MotorFunctionPlayerGrabStateAttemptGrab), "UpdateState")]
    public static class MirrorGrabTargetPatch
    {
        private static int _filled;
        public static void Prefix(MotorFunctionPlayerGrabStateAttemptGrab __instance)
        {
            if (!ServerMode.Active) return;
            try
            {
                var ch = __instance.Character;
                if (ch == null || !Players.IsMirrorCopy(ch.gameObject)) return;
                var task = __instance._grabTask;
                var gt = task?.playerGrabTarget;
                if (task == null || !task.isRequested || gt == null || !gt.IsValid) return;
                if (gt.TargetGameObject != null) return;
                uint id = gt._jtd.objectIdentifier.m_NetworkID;
                var net = ServerMode.NetObjects?.pGetNetObject(new MPGNetID(id));
                if (net == null) return;
                var tch = net.GetComponentInChildren<FallGuysCharacterController>() ?? net.GetComponentInParent<FallGuysCharacterController>();
                var go = tch != null ? tch.gameObject : net.gameObject;
                gt.TargetGameObject = go;
                gt.GrabPoint = go.transform.position + Vector3.up * 0.8f;
                if (_filled++ < 5) MelonLogger.Msg($"[players] {ch.name}'s grab: target {id} ('{go.name}') filled in on the server copy");
            }
            catch (Exception e) { if (_filled++ < 5) MelonLogger.Warning("[players] mirror grab target: " + e.Message); }
        }
    }

    // ...and once it holds, it has to keep holding as long as the player's own game does. On the server the copy's
    // hold kept dropping on its own a moment in (its checks against a copy that's dragged onto positions a ping late:
    // "is the target still right here", the every-10th-frame "nothing in between" ray), then grabbed again: your
    // friend saw you tap, tap, then shove while you were holding him the whole time on your screen (30 Oct).
    // The player's game decides when its grab ends (letting go of the button, or its own grab break), and the copy
    // follows its grab task: while that's still held, stay holding. The break and tag endings still go through.
    [HarmonyPatch(typeof(MotorFunctionPlayerGrabStateActive), "UpdateState")]
    public static class MirrorGrabHoldPatch
    {
        private static int _kept;
        [HarmonyPriority(Priority.Last)]
        public static void Postfix(MotorFunctionPlayerGrabStateActive __instance, ref int __result)
        {
            if (!ServerMode.Active) return;
            try
            {
                var grab = __instance._motorFunction?.TryCast<MotorFunctionPlayerGrab>();
                if (grab == null) return;
                bool leaving = __result != -1 && __result != grab.CurrentID;
                if (!leaving) return;
                var ch = grab.MotorAgent?.Character;
                bool hug = false;
                try
                {
                    var t0 = __instance._grabbedCharacter;
                    uint a = ch?.GetComponentInParent<MPGNetObject>()?.netID_.m_NetworkID ?? 0u, b = t0?.GetComponentInParent<MPGNetObject>()?.netID_.m_NetworkID ?? 0u;
                    hug = a != 0 && b != 0 && Players.IsHoldingNow(b, a);       // they're holding us back: nobody breaks free
                }
                catch { }
                if (__result == __instance._tagGrabStateId) return;
                if (__result == __instance._grabBreakStateId && !hug) return;
                if (ch == null || !Players.IsMirrorCopy(ch.gameObject)) return;
                var task = __instance._grabTask;
                if (task == null || !task.isRequested) return;              // the player let go: end it
                var target = __instance._grabbedCharacter;
                if (target == null) return;
                // and only while their own game says it's holding THIS bean right now (its grab messages): a stale
                // "requested" on the copy's task must not keep the copy grabbing (it walks slowly while it does)
                uint meId = ch.GetComponentInParent<MPGNetObject>()?.netID_.m_NetworkID ?? 0u;
                uint tId = target.GetComponentInParent<MPGNetObject>()?.netID_.m_NetworkID ?? 0u;
                if (!Players.IsHoldingNow(meId, tId)) return;
                if (Vector3.Distance(ch.transform.position, target.transform.position) > Bots.HoldLeash + 1.5f) return;   // really pulled apart
                __result = -1;
                if (_kept++ < 3) MelonLogger.Msg($"[players] {ch.name}'s hold on {target.name}: kept on (their game still holds)");
            }
            catch { }
        }
    }
}
