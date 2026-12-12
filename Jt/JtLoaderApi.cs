using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TxViewer3D.Core;

namespace TxViewer3D.Formats
{
    internal static class JtLog
    {
        public static readonly List<string> Messages = new List<string>();
        public static void Reset() => Messages.Clear();
        public static void Info(string message) => Messages.Add(message ?? "");
        public static void Error(object error) => Messages.Add("ERROR " + error);
    }

    /// <summary>
    /// Thin adapter around the project's verified JT decoder (JT 8.0 / 9.5 /
    /// 10.0 / 10.6). The decoder writes its JTMESH intermediate; we read it back
    /// and group triangles by JT Shape identity so the tree can toggle parts.
    /// </summary>
    static partial class JtLoader
    {
        public static SceneModel Load(string path)
        {
            return SceneModel.Timed(path, "JT", model =>
            {
                ResetState();
                JtLog.Reset();
                string temp = Workspace.NewFile("jt", ".jtmesh");
                try
                {
                    Run(Path.GetFullPath(path), temp);
                    ParseJtMesh(temp, model);
                }
                catch (NotSupportedException e)
                {
                    throw new ModelLoadException("该 JT 的版本或顶点绑定超出解码器支持范围：" + e.Message, e);
                }
                catch (InvalidDataException e)
                {
                    throw new ModelLoadException("JT 数据结构异常：" + e.Message, e);
                }
                finally
                {
                    Workspace.TryDelete(temp);
                }

                foreach (var message in JtLog.Messages)
                {
                    if (message.StartsWith("COMPAT_REQUIRED", StringComparison.Ordinal)) continue;
                    if (message.StartsWith("ERROR", StringComparison.Ordinal)) model.Warnings.Add(message);
                }
                var pass = JtLog.Messages.LastOrDefault(m => m.StartsWith("PASS ", StringComparison.Ordinal));
                if (pass != null) model.Notices.Add(pass.Substring(5));
                var header = JtLog.Messages.FirstOrDefault(m => m.StartsWith("JT_HEADER=", StringComparison.Ordinal));
                if (header != null) model.Notices.Insert(0, header.Substring(10));
            });
        }

        static void ResetState()
        {
            sourceMajor = 0; sourceMinor = 0; defaultMaterialShapes = 0;
            nodes.Clear();
            segments.Clear();
            bindings.Clear();
            vertices.Clear();
            faces.Clear();
        }

        static void ParseJtMesh(string file, SceneModel model) => JtMeshFile.Parse(file, model);
    }
}
