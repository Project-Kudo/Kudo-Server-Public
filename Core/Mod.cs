// KudoServerLS1: turns a second copy of the July 2020 Fall Guys client into the game server.
//
// Started with -fgserver (see README.md), the game hosts on the UDP
// port given by -fgport instead of playing: it loads each round's level itself, runs the level's server-side code, the
// players' server copies and the bots, and sends every client what the real server used to send.
// This file: the MelonLoader entry point (start-up, per-frame pumping, hosting). The messages from clients are handled
// in Core/MessageHandler.cs (LoggingProcessor).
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

[assembly: MelonInfo(typeof(KudoServer.Mod), "KudoServerLS1", "1.0.0", "ByZN")]
[assembly: MelonGame]

namespace KudoServer
{
    public class Mod : MelonMod
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        /// <summary>Value after a command line switch, e.g. -fground round_door_dash</summary>
        public static string ArgValue(string name)
        {
            if (Admin.Overrides.TryGetValue(name, out var o)) return o;     // set live from the admin panel
            var a = Environment.GetCommandLineArgs();
            for (int i = 0; i < a.Length; i++)
                if (a[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                    return i + 1 < a.Length ? a[i + 1] : "";   // a bare flag at the very end still counts as present
            return null;
        }

        /// <summary>Opt-in only (-fghide): note this can hide the MelonLoader console too, so it is off by default.</summary>
        private static void HideWindow()
        {
            if (!Environment.GetCommandLineArgs().Any(x => x.Equals("-fghide", StringComparison.OrdinalIgnoreCase))) return;
            try
            {
                var h = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
                if (h != IntPtr.Zero) ShowWindow(h, 0);       // SW_HIDE
            }
            catch { }
        }

        private const string BindAddress = "0.0.0.0";
        // FG_NetworkManager.DefaultPortNumber; -fgport N when the Kudo backend runs several servers
        private static int Port => int.TryParse(ArgValue("-fgport") ?? "", out int p) && p > 0 && p < 65536 ? p : 15099;
        private const float StartAfterSeconds = 20f;   // let the game finish its own startup first (real time:
                                                    // a -batchmode instance runs frames much faster than a window)

        private bool _isServer;
        private bool _started;
        private object _request;                        // FG_NetworkManager.NetworkRequest
        private FG_UnityInternetNetworkManager _manager;
        private LoggingProcessor _processor;

        public override void OnInitializeMelon()
        {
            _isServer = Environment.GetCommandLineArgs()
                .Any(a => a.Equals("-fgserver", StringComparison.OrdinalIgnoreCase));
            LoggerInstance.Msg(_isServer ? "[server] server mode" : "[server] normal client, doing nothing");
            if (!_isServer) return;
            NoQuickEdit.Apply();

            ClassInjector.RegisterTypeInIl2Cpp<LoggingProcessor>(
                new RegisterTypeOptions { Interfaces = new[] { typeof(INetworkMessageProcessor) } });
            try { ServerMode.Register(); }
            catch (Exception e) { LoggerInstance.Error("[srv] could not register server-mode types: " + e); }
        }

        public override void OnUpdate()
        {
            if (!_isServer) return;
            ServerPerf.UpdateBegin();                       // [perf] lines: where a server frame goes (Tools/ServerPerf.cs)
            try { UpdateInner(); } finally { ServerPerf.UpdateEnd(); }
        }

        private void UpdateInner()
        {
            double t0 = ServerPerf.Now;
            ServerClock.OnUpdate();                         // round playing: hitches get caught up, not dropped
            ServerPerf.Add(ServerPerf.SUpdClock, t0); t0 = ServerPerf.Now;
            SyncDiag.OnUpdate();                            // [sync] lines: clocks, spinners, a bot (compare with the client log)
            Kudo.Tick();                                    // backend: heartbeat, replies from it
            Lingering.Tick();                               // eliminated players on their results screen: keep them connected
            KeepLogs.Tick();                                // a few seconds after a round ends: its log to UserData/RoundLogs
            ServerPerf.Add(ServerPerf.SUpdOther, t0);
            // keep the server instance running when its window loses focus (otherwise Unity pauses it
            // as soon as you click over to the client window); re-assert now and then in case the game resets it
            if (Time.frameCount % 120 == 0)
            {
                Application.runInBackground = true;
                Application.targetFrameRate = 60;      // headless instances would otherwise spin at 100% CPU
                AudioListener.volume = 0f;             // best effort: mutes Unity audio (Wwise/FMOD may ignore this)
                AudioListener.pause = true;
                HideWindow();
            }
            if (!_started && Time.realtimeSinceStartup > StartAfterSeconds)
            {
                _started = true;
                if (ArgValue("-fgsurvey") != null)
                {
                    // survey mode: no networking, just walk every level as a server and log what it needs
                    Show.EnsureTicketKey();
                    ServerMode.Install();
                    Survey.Start();
                }
                else StartHosting();
            }
            if (_manager != null)
            {
                t0 = ServerPerf.Now;
                _manager.PerformManualUNetStaticUpdate();   // UNet receive/transport update
                ServerPerf.Add(ServerPerf.SUpdUnet, t0); t0 = ServerPerf.Now;
                _manager.ProcessDueInboundMessages();       // deliver inbound messages that are due
                ServerPerf.Add(ServerPerf.SUpdInbound, t0); t0 = ServerPerf.Now;
                LoggingProcessor.TickPending();             // delayed spawns (-fgspawndelay)
                Round.Tick();                               // round timer
                Lobby.CheckStuckLoading();                  // connected, never finished loading the round: dropped after 90 s
                Lobby.CheckSilent();                        // a game that went silent mid-round: dropped before it stalls everyone
                ServerPerf.Add(ServerPerf.SUpdRound, t0); t0 = ServerPerf.Now;
                ServerMode.Update();                        // server-owned objects: transform replication
                ServerPerf.Add(ServerPerf.SUpdReplicate, t0); t0 = ServerPerf.Now;
                ServerMode.DrainBacklog();                  // reliable messages that waited for room (ServerMode.SendReliableSafe)
                _manager.FlushOneFrameOfBufferedOutgoingMessages();   // actually send what SendReliable/SendUnreliable queued
                ServerPerf.Add(ServerPerf.SUpdFlush, t0);
            }
        }

        public override void OnFixedUpdate()
        {
            if (!_isServer) return;
            ServerPerf.FixedBegin();
            try
            {
                double t0 = ServerPerf.Now;
                ServerMode.FixedUpdate();
                ServerPerf.Add(ServerPerf.SFixedNet, t0); t0 = ServerPerf.Now;
                Players.FixedUpdate();
                ServerPerf.Add(ServerPerf.SFixedPlayers, t0); t0 = ServerPerf.Now;
                try { SeeSaw.FixedUpdate(); } catch (Exception e) { MelonLogger.Warning("[seesaw] " + e.Message); }
                ServerPerf.Add(ServerPerf.SFixedSeeSaw, t0);
            }
            finally { ServerPerf.FixedEnd(); }
        }

        public override void OnLateUpdate()
        {
            // flush again at the end of the frame so replies queued during this frame leave immediately
            if (!_isServer) return;
            ServerPerf.LateBegin();
            double t0 = ServerPerf.Now;
            if (_manager != null)
            {
                try { Players.LateUpdate(); } catch (Exception e) { MelonLogger.Warning("[players] " + e.Message); }
                ServerMode.DrainBacklog();
                _manager.FlushOneFrameOfBufferedOutgoingMessages();
            }
            ServerPerf.Add(ServerPerf.SLate, t0);
            ServerPerf.LateEnd();
        }

        private void StartHosting()
        {
            try
            {
                Show.EnsureTicketKey();
                ServerMode.Install();                   // before any level loads, so level Awake/Start see a server
                _processor = new LoggingProcessor();
                var request = FG_UnityInternetNetworkManager.HostServer(BindAddress, Port, _processor.Cast<INetworkMessageProcessor>());
                _request = request;
                _manager = request.NetworkManager.TryCast<FG_UnityInternetNetworkManager>();
                LoggerInstance.Msg($"[server] hosting on {BindAddress}:{Port}, manager={(_manager != null)}");
                if (_manager != null) Kudo.Ready();
                PrefabInfo.Dump();
            }
            catch (Exception e)
            {
                LoggerInstance.Error("[server] HostServer failed: " + e);
            }
        }
    }
}
