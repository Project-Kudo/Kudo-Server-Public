// The server's console window: no QuickEdit (with it, the server freezes when you click on the window).
//
// Windows consoles have QuickEdit on by default: a click starts selecting text, and while a selection is up anything
// that writes to the console waits. MelonLoader logs to it from the game's main thread, so one stray click froze the
// whole server (bots, round timer, players) until Esc or a right-click. With QuickEdit off a click does nothing.
// (The backend's own window has the same fix in start.bat / noquickedit.ps1.)
using System;
using System.Runtime.InteropServices;
using MelonLoader;

namespace KudoServer
{
    internal static class NoQuickEdit
    {
        private const uint ENABLE_QUICK_EDIT_MODE = 0x0040, ENABLE_EXTENDED_FLAGS = 0x0080, ENABLE_INSERT_MODE = 0x0020;
        private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetConsoleWindow();
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetConsoleMode(IntPtr h, out uint mode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleMode(IntPtr h, uint mode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);

        public static void Apply()
        {
            try
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || GetConsoleWindow() == IntPtr.Zero) return;   // no window: nothing to click
                // the console's own input buffer (not stdin: that can be redirected)
                IntPtr h = CreateFileW("CONIN$", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) { MelonLogger.Warning("[console] couldn't open the console to turn QuickEdit off (error " + Marshal.GetLastWin32Error() + ")"); return; }
                try
                {
                    if (!GetConsoleMode(h, out uint mode)) { MelonLogger.Warning("[console] couldn't read the console mode (error " + Marshal.GetLastWin32Error() + ")"); return; }
                    uint want = (mode | ENABLE_EXTENDED_FLAGS) & ~(ENABLE_QUICK_EDIT_MODE | ENABLE_INSERT_MODE);
                    if (want == mode) return;
                    if (SetConsoleMode(h, want)) MelonLogger.Msg("[console] QuickEdit off: clicking this window no longer freezes the server");
                    else MelonLogger.Warning("[console] couldn't turn QuickEdit off (error " + Marshal.GetLastWin32Error() + ")");
                }
                finally { CloseHandle(h); }
            }
            catch (Exception e) { MelonLogger.Warning("[console] QuickEdit: " + e.Message); }
        }
    }
}
