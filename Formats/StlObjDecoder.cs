using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using TxViewer3D.Core;

namespace TxViewer3D.Formats
{
    public static class StlObjDecoder
    {
        public static SceneModel LoadStl(string path)
        {
            return SceneModel.Timed(path, "STL", model =>
            {
                byte[] data = File.ReadAllBytes(path);
                var part = new MeshPart { Name = Path.GetFileNameWithoutExtension(path), Kind = "STL" };
                model.Parts.Add(part);

                if (data.Length >= 84)
                {
                    int declared = BitConverter.ToInt32(data, 80);
                    if (declared > 0 && 84L + 50L * declared == data.Length)
                    {
                        part.Vertices.Capacity = declared * 3;
                        part.Indices.Capacity = declared * 3;
                        for (int i = 0; i < declared; i++)
                        {
                            int o = 84 + i * 50 + 12; // skip the per-facet normal
                            int baseIndex = part.Vertices.Count;
                            for (int k = 0; k < 3; k++)
                            {
                                int q = o + k * 12;
                                part.Vertices.Add(new Vec3(
                                    BitConverter.ToSingle(data, q),
                                    BitConverter.ToSingle(data, q + 4),
                                    BitConverter.ToSingle(data, q + 8)));
                            }
                            part.Indices.Add(baseIndex);
                            part.Indices.Add(baseIndex + 1);
                            part.Indices.Add(baseIndex + 2);
                            part.Colors.Add(0xA8ACB4);
                        }
                        return;
                    }
                }

                // ASCII fallback
                string text = Encoding.UTF8.GetString(data);
                var verts = part.Vertices;
                foreach (var raw in text.Split('\n'))
                {
                    var line = raw.Trim();
                    if (!line.StartsWith("vertex ", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 4) continue;
                    if (!TryFloat(parts[1], out float x) || !TryFloat(parts[2], out float y) || !TryFloat(parts[3], out float z)) continue;
                    verts.Add(new Vec3(x, y, z));
                }
                for (int i = 0; i + 2 < verts.Count; i += 3)
                {
                    part.Indices.Add(i); part.Indices.Add(i + 1); part.Indices.Add(i + 2);
                    part.Colors.Add(0xA8ACB4);
                }
                if (part.Indices.Count == 0) throw new ModelLoadException("STL 中没有三角形");
            });
        }

        public static SceneModel LoadObj(string path)
        {
            return SceneModel.Timed(path, "OBJ", model =>
            {
                var part = new MeshPart { Name = Path.GetFileNameWithoutExtension(path), Kind = "OBJ" };
                model.Parts.Add(part);

                int lineNo = 0;
                foreach (var raw in File.ReadLines(path))
                {
                    lineNo++;
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;

                    if (line.StartsWith("v ", StringComparison.Ordinal))
                    {
                        var p = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length < 4) continue;
                        if (TryFloat(p[1], out float x) && TryFloat(p[2], out float y) && TryFloat(p[3], out float z))
                            part.Vertices.Add(new Vec3(x, y, z));
                    }
                    else if (line.StartsWith("f ", StringComparison.Ordinal))
                    {
                        var p = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length < 4) continue;
                        var ids = new List<int>(p.Length - 1);
                        bool bad = false;
                        for (int i = 1; i < p.Length; i++)
                        {
                            var token = p[i].Split('/')[0];
                            if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id == 0) { bad = true; break; }
                            ids.Add(id > 0 ? id - 1 : part.Vertices.Count + id);
                        }
                        if (bad) continue;
                        for (int k = 1; k + 1 < ids.Count; k++)
                        {
                            part.Indices.Add(ids[0]);
                            part.Indices.Add(ids[k]);
                            part.Indices.Add(ids[k + 1]);
                            part.Colors.Add(0xA8ACB4);
                        }
                    }
                }
                if (part.Indices.Count == 0) throw new ModelLoadException("OBJ 中没有面数据");
            });
        }

        static bool TryFloat(string text, out float value) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
