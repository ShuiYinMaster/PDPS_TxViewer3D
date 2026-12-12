using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TxViewer3D.Core;

namespace TxViewer3D.Formats
{
    /// <summary>Reader for the JTMESH01/02 intermediate written by the JT decoder.</summary>
    public static class JtMeshFile
    {
        public static SceneModel Load(string path)
        {
            return SceneModel.Timed(path, "JT", model => Parse(path, model));
        }

        public static void Parse(string path, SceneModel model)
        {
            byte[] raw = File.ReadAllBytes(path);
            Parse(raw, model);
        }

        public static void Parse(byte[] raw, SceneModel model)
        {
            if (raw.Length < 52) throw new ModelLoadException("JTMESH 数据被截断");
            string magic = System.Text.Encoding.ASCII.GetString(raw, 0, 8);
            int version = BitConverter.ToInt32(raw, 8);
            bool rgba = magic == "JTMESH02" && version == 2;
            if (!rgba && !(magic == "JTMESH01" && version == 1))
                throw new ModelLoadException("未知的 JTMESH 协议");

            int nv = BitConverter.ToInt32(raw, 44);
            int nf = BitConverter.ToInt32(raw, 48);
            int width = rgba ? 32 : 31;
            if (nv <= 0 || nf <= 0 || raw.Length != 52 + 12L * nv + (long)width * nf)
                throw new ModelLoadException("JTMESH 计数与文件长度不一致");

            var positions = new Vec3[nv];
            for (int i = 0; i < nv; i++)
            {
                int o = 52 + i * 12;
                positions[i] = new Vec3(BitConverter.ToSingle(raw, o),
                                        BitConverter.ToSingle(raw, o + 4),
                                        BitConverter.ToSingle(raw, o + 8));
            }

            var groups = new Dictionary<int, List<int>>();
            var triIds = new int[nf][];
            var triColor = new int[nf];
            for (int i = 0; i < nf; i++)
            {
                int o = 52 + 12 * nv + width * i;
                triIds[i] = new[] { BitConverter.ToInt32(raw, o), BitConverter.ToInt32(raw, o + 4), BitConverter.ToInt32(raw, o + 8) };
                triColor[i] = (raw[o + 12] << 16) | (raw[o + 13] << 8) | raw[o + 14];
                int surface = BitConverter.ToInt32(raw, o + (rgba ? 16 : 15));
                if (!groups.TryGetValue(surface, out var list)) groups[surface] = list = new List<int>();
                list.Add(i);
            }

            foreach (var entry in groups.OrderBy(g => g.Key))
            {
                var part = new MeshPart { Name = "Shape " + entry.Key, Kind = "JT" };
                var remap = new Dictionary<int, int>();
                foreach (int ordinal in entry.Value)
                {
                    var ids = triIds[ordinal];
                    var tri = new int[3];
                    for (int k = 0; k < 3; k++)
                    {
                        int original = ids[k];
                        if (original < 0 || original >= nv) { tri[k] = 0; continue; }
                        if (!remap.TryGetValue(original, out int local))
                        {
                            local = part.Vertices.Count;
                            remap[original] = local;
                            part.Vertices.Add(positions[original]);
                        }
                        tri[k] = local;
                    }
                    part.Indices.Add(tri[0]);
                    part.Indices.Add(tri[1]);
                    part.Indices.Add(tri[2]);
                    part.Colors.Add(triColor[ordinal]);
                }
                if (part.Indices.Count > 0) model.Parts.Add(part);
            }

            if (model.Parts.Count == 0) throw new ModelLoadException("JT 中没有可用三角形");
            if (model.Parts.Count > 1) model.Notices.Add($"按 JT Shape 拆分为 {model.Parts.Count} 个部件");
        }
    }
}
