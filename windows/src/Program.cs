using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LanFlashShare
{
    static class Program
    {
        public const string PipeName = "LanFlashShare_SingleInstance_Pipe";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\LanFlashShare_SingleInstance_Mutex", out createdNew))
            {
                if (!createdNew)
                {
                    ForwardToRunningInstance(args);
                    return;
                }

                if (Environment.OSVersion.Version.Major >= 6)
                {
                    try { SetProcessDPIAware(); } catch { }
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(args));
            }
        }

        private static void ForwardToRunningInstance(string[] args)
        {
            try
            {
                using (NamedPipeClientStream client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    client.Connect(1500);
                    string payload = (args != null && args.Length > 0)
                        ? string.Join("\n", args)
                        : "__ACTIVATE__";
                    byte[] bytes = Encoding.UTF8.GetBytes(payload);
                    client.Write(bytes, 0, bytes.Length);
                    client.Flush();
                }
            }
            catch
            {
            }
        }
    }
}
