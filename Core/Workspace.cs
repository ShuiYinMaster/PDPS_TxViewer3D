using System;
using System.IO;

namespace TxViewer3D.Core
{
    /// <summary>
    /// One writable scratch location for the whole app. %TEMP% is blocked for
    /// this process by policy in some environments, so everything goes under
    /// %LOCALAPPDATA%\TxViewer3D instead.
    /// </summary>
    public static class Workspace
    {
        public static string Root
        {
            get
            {
                string root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TxViewer3D");
                Directory.CreateDirectory(root);
                return root;
            }
        }

        public static string NewDirectory(string prefix)
        {
            string path = Path.Combine(Root, prefix + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(path);
            return path;
        }

        public static string NewFile(string prefix, string extension)
        {
            string dir = Path.Combine(Root, "tmp");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, prefix + "_" + Guid.NewGuid().ToString("N") + extension);
        }

        public static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        public static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }
    }
}
