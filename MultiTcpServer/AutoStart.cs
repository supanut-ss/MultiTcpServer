using System;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MultiTcpServer
{
    /// <summary>
    /// Starts the program when the current user logs in to Windows (HKCU Run key; no admin rights needed).
    /// </summary>
    internal static class AutoStart
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "TCP Server Monitor";
        private const string AppKeyPath = @"Software\MultiTcpServer";
        private const string InitializedValueName = "AutoStartInitialized";

        private static string Command
        {
            get { return "\"" + Application.ExecutablePath + "\""; }
        }

        public static bool IsEnabled()
        {
            using (RegistryKey run = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                return run != null && run.GetValue(RunValueName) != null;
        }

        public static void SetEnabled(bool enabled)
        {
            using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (enabled)
                    run.SetValue(RunValueName, Command);
                else
                    run.DeleteValue(RunValueName, false);
            }
        }

        /// <summary>
        /// Turns auto start on the first time the program ever runs for this user, so it works
        /// without any setup. After that the user's choice (the checkbox) is respected, and an
        /// existing entry is repointed if the program was moved.
        /// </summary>
        public static void Initialize()
        {
            using (RegistryKey app = Registry.CurrentUser.CreateSubKey(AppKeyPath))
            {
                if (app.GetValue(InitializedValueName) == null)
                {
                    SetEnabled(true);
                    app.SetValue(InitializedValueName, 1, RegistryValueKind.DWord);
                    return;
                }
            }

            if (IsEnabled())
                SetEnabled(true); // refresh the path
        }
    }
}
