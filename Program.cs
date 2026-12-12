using System;
using System.IO;
using System.Windows.Forms;

namespace TxViewer3D
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            ApplicationConfiguration.Initialize();
            AppDomain.CurrentDomain.UnhandledException += (s, e) => WriteCrash(e.ExceptionObject as Exception);
            Application.ThreadException += (s, e) => WriteCrash(e.Exception);

            try
            {
                string initial = args != null && args.Length > 0 ? args[0] : null;
                Application.Run(new MainForm(initial));
            }
            catch (Exception e)
            {
                WriteCrash(e);
                throw;
            }
        }

        static void WriteCrash(Exception error)
        {
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "txviewer3d_crash.txt"),
                    DateTime.Now + Environment.NewLine + (error?.ToString() ?? "unknown"));
            }
            catch { }
        }
    }
}
