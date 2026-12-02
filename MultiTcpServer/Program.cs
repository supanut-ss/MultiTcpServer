using System;
using System.Threading;
using System.Windows.Forms;

namespace MultiTcpServer
{
    internal static class Program
    {
        // Global\ so a second copy is refused even from another Windows session (e.g. RDP)
        private const string SingleInstanceMutexName = @"Global\MultiTcpServer.TcpServerMonitor";

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            bool createdNew;
            using (var mutex = new Mutex(true, SingleInstanceMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show(
                        "TCP Server Monitor is already running.",
                        "TCP Server Monitor",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new frm_Main());
                GC.KeepAlive(mutex);
            }
        }
    }
}
