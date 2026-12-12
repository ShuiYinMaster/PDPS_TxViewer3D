using System;
using System.Collections.Generic;
using TxViewer3D.Core;

namespace TxViewer3D.Formats
{
    /// <summary>
    /// Tolerant geometry-only CGR decoder, used when the precise native reader
    /// refuses a cache (e.g. "scene branches require matrix expansion").
    ///
    /// It walks the verified 0x95FF leaf records directly and decodes the
    /// prefix-reuse XYZ + 0x01 4x primitive packets, skipping whatever it cannot
    /// read. Assembly transforms are NOT evaluated, so a multi-instance cache
    /// shows every leaf in its local coordinates.
    /// </summary>
    public static class CgrDecoder
    {
        static readonly byte[] Marker = { 0xFF, 0xFF, 0x02, 0x00, 0x01 };
        static readonly byte[][] Transitions =
        {
            new byte[] { 0x00, 0x03, 0x02, 0x0A },
            new byte[] { 0x00, 0x02, 0x02, 0x0A },
            new byte[] { 0x00, 0x04, 0x02, 0x0A },
        };

        const int MaxTriangles = 6_000_000;
        const int MaxVertices = 4_000_000;
        const int Neutral = 0xA8ACB4;

        public static SceneModel Load(string path)
        {
            return SceneModel.Timed(path, "CGR", model =>
            {
                byte[] data = System.IO.File.ReadAllBytes(path);
                if (data.Length > 512 * 1024 * 1024)
                    throw new ModelLoadException("文件超过 512 MB，超出预览上限");

                var part = new MeshPart
                {
                    Name = System.IO.Path.GetFileNameWithoutExtension(path),
                    Kind = "CGR",
                };
                model.Parts.Add(part);

                var leaves = FindLeafBounds(data);
                if (leaves.Count == 0)
                    throw new ModelLoadException("没有找到原生网格标记（ff ff 02 00 01）");

                int dropped = 0, okLeaves = 0, packets = 0;
                for (int leafIndex = 0; leafIndex < leaves.Count; leafIndex++)
                {
                    int start = leaves[leafIndex].Item1, end = leaves[leafIndex].Item2;
                    if (!TryReadVertices(data, start, end, out var local, out int coordEnd, out string reason))
                    {
                        model.Warnings.Add($"叶 {leafIndex}：坐标块无法解析（{reason}）");
                        continue;
                    }
                    if (local.Count == 0) continue;
                    if (part.Vertices.Count + local.Count > MaxVertices)
                    {
                        model.Warnings.Add("达到顶点上限，后续几何叶已跳过");
                        break;
                    }

                    int transition = FindTransition(data, coordEnd, end);
                    if (transition < 0)
                    {
                        model.Warnings.Add($"叶 {leafIndex}：找不到图元起始标记");
                        continue;
                    }
                    int cursor = transition + 4;
                    int declared;
                    try { declared = ReadCount(data, ref cursor, end); }
                    catch (Exception e) { model.Warnings.Add($"叶 {leafIndex}：图元数量不可读（{e.Message}）"); continue; }
                    if (declared <= 0 || declared > 1_000_000) continue;

                    int baseIndex = part.Vertices.Count;
                    part.Vertices.AddRange(local);

                    int colourCursor = -1, read = 0;
                    bool budget = false;
                    for (int p = 0; p < declared; p++)
                    {
                        if (!TryReadPacket(data, ref cursor, end, local.Count,
                                out int[] ids, out int[] lengths, out int triList, out int strips, out string error))
                        {
                            model.Warnings.Add($"叶 {leafIndex}：第 {p} 个图元包无法解析（{error}）");
                            break;
                        }
                        if (colourCursor < 0) colourCursor = cursor;
                        read++;
                        int colour = ReadColour(data, colourCursor + 8 * p) ?? Neutral;
                        AppendTriangles(part, ids, lengths, triList, strips, baseIndex, colour, ref dropped);
                        if (part.Indices.Count / 3 > MaxTriangles) { budget = true; break; }
                    }
                    packets += read;
                    if (read > 0) okLeaves++;
                    if (budget) { model.Warnings.Add("达到三角形上限"); break; }
                }

                if (part.Indices.Count == 0)
                    throw new ModelLoadException(model.Warnings.Count > 0
                        ? string.Join("；", model.Warnings.GetRange(0, Math.Min(3, model.Warnings.Count)))
                        : "没有解出任何三角形");

                if (dropped > 0) model.Warnings.Add($"已丢弃 {dropped} 个退化或越界三角形");
                model.Notices.Add($"宽容解码：几何叶 {okLeaves}/{leaves.Count}，图元包 {packets}");
                model.Notices.Add("未求值装配变换，多实例缓存会重叠在本地坐标");
            });
        }

        // ------------------------------------------------------------ //

        static List<(int, int)> FindLeafBounds(byte[] data)
        {
            var starts = new List<int>();
            int p = 0;
            while (true)
            {
                p = IndexOf(data, Marker, p);
                if (p < 0) break;
                starts.Add(p);
                p += 5;
            }
            var bounds = new List<(int, int)>(starts.Count);
            for (int i = 0; i < starts.Count; i++)
            {
                int start = starts[i];
                int end = (i + 1 < starts.Count) ? starts[i + 1] - 41 : data.Length;
                int envelope = start - 41;
                if (envelope >= 0 && envelope + 6 <= data.Length && data[envelope] == 0x95 && data[envelope + 1] == 0xFF)
                {
                    uint declared = BitConverter.ToUInt32(data, envelope + 2);
                    long candidate = (long)envelope + 1 + declared;
                    if (candidate > start && candidate <= data.Length) end = (int)candidate;
                }
                if (end <= start) end = data.Length;
                bounds.Add((start, Math.Min(end, data.Length)));
            }
            return bounds;
        }

        static bool TryReadVertices(byte[] d, int start, int end, out List<Vec3> vertices, out int coordEnd, out string reason)
        {
            vertices = new List<Vec3>();
            coordEnd = start;
            reason = "";
            try
            {
                int p = start + 5;
                int nv = ReadCount(d, ref p, end);
                int secondary = ReadCount(d, ref p, end);
                if (nv <= 0 || nv > MaxVertices) { reason = $"顶点数异常 {nv}"; return false; }
                if (secondary < 0 || secondary > MaxVertices) { reason = $"次级计数异常 {secondary}"; return false; }
                if (p + 4 > end) { reason = "坐标前缀截断"; return false; }
                p += 4;

                int bitmapBytes = (nv + 3) / 4;
                if (p + bitmapBytes > end) { reason = "坐标位图截断"; return false; }
                int bitmapStart = p;
                p += bitmapBytes;

                int valueCount = ReadCount(d, ref p, end);
                long valuesEnd = (long)p + (long)valueCount * 4;
                if (valueCount < 0 || valuesEnd > end) { reason = "坐标数组越界"; return false; }
                coordEnd = (int)valuesEnd;

                var values = new float[valueCount];
                Buffer.BlockCopy(d, p, values, 0, valueCount * 4);

                int[] weights = { 3, 0, 1, 2 };
                int expected = 0;
                for (int i = 0; i < nv; i++)
                    expected += weights[(d[bitmapStart + i / 4] >> (2 * (i % 4))) & 3];
                if (expected != valueCount) { reason = $"坐标编码计数不符（{expected} != {valueCount}）"; return false; }

                var previous = new float[3];
                int cursor = 0;
                vertices.Capacity = nv;
                for (int i = 0; i < nv; i++)
                {
                    int code = (d[bitmapStart + i / 4] >> (2 * (i % 4))) & 3;
                    int n = weights[code];
                    if (n > 0)
                    {
                        for (int k = 0; k < n; k++) previous[3 - n + k] = values[cursor + k];
                        cursor += n;
                    }
                    var v = new Vec3(previous[0], previous[1], previous[2]);
                    if (float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsNaN(v.Z) ||
                        float.IsInfinity(v.X) || float.IsInfinity(v.Y) || float.IsInfinity(v.Z))
                    { reason = "坐标含非有限值"; return false; }
                    vertices.Add(v);
                }
                return true;
            }
            catch (Exception e)
            {
                reason = e.Message;
                return false;
            }
        }

        static int FindTransition(byte[] d, int from, int end)
        {
            int best = -1;
            foreach (var tag in Transitions)
            {
                int at = IndexOf(d, tag, from, end);
                if (at >= 0 && (best < 0 || at < best)) best = at;
            }
            return best;
        }

        static int ReadCount(byte[] d, ref int p, int limit)
        {
            if (p >= limit) throw new ModelLoadException("计数字段截断");
            if (d[p] != 0xFF) return d[p++];
            if (p + 5 > limit) throw new ModelLoadException("宽计数字段截断");
            int value = BitConverter.ToInt32(d, p + 1);
            p += 5;
            return value;
        }

        static bool TryReadPacket(byte[] d, ref int p, int limit, int vertexCount,
                                  out int[] indices, out int[] lengths, out int triListCount,
                                  out int stripCount, out string reason)
        {
            indices = Array.Empty<int>();
            lengths = Array.Empty<int>();
            triListCount = 0;
            stripCount = 0;
            reason = "";
            try
            {
                if (p + 2 > limit || d[p] != 0x01 || d[p + 1] < 0x41 || d[p + 1] > 0x4F)
                { reason = $"不是图元头（{d[p]:X2} {d[p + 1]:X2}）"; return false; }

                int flags = d[p + 1] & 15;
                p += 2;
                int[] counts = new int[3];
                for (int bit = 0; bit < 3; bit++)
                    if ((flags & (1 << bit)) != 0) counts[bit] = ReadCount(d, ref p, limit);

                int indexCount = ReadCount(d, ref p, limit);
                if (indexCount < 0 || indexCount > 10_000_000) { reason = "索引数量异常"; return false; }
                if (counts[0] + counts[1] + counts[2] > 1_000_000) { reason = "面数异常"; return false; }
                if ((flags & 8) != 0) p += 12;

                int runs = counts[1] + counts[2];
                var lens = new int[runs];
                int sum = 0;
                for (int i = 0; i < runs; i++) { lens[i] = ReadCount(d, ref p, limit); sum += lens[i]; }
                if (counts[0] * 3 + sum != indexCount) { reason = "索引计数不自洽"; return false; }

                int width = vertexCount <= 255 ? 1 : 2;
                long bytes = (long)indexCount * width;
                if (p + bytes > limit) { reason = "索引数据截断"; return false; }

                var ids = new int[indexCount];
                if (width == 1)
                    for (int i = 0; i < indexCount; i++) ids[i] = d[p + i];
                else
                    for (int i = 0; i < indexCount; i++) ids[i] = (d[p + 2 * i] << 8) | d[p + 2 * i + 1];
                p += (int)bytes;

                foreach (int id in ids)
                    if (id < 0 || id >= vertexCount) { reason = $"索引越界 {id}/{vertexCount}"; return false; }

                indices = ids; lengths = lens; triListCount = counts[0]; stripCount = counts[1];
                return true;
            }
            catch (Exception e)
            {
                reason = e.Message;
                return false;
            }
        }

        static void AppendTriangles(MeshPart part, int[] ids, int[] lengths, int triListCount,
                                    int stripCount, int baseIndex, int colour, ref int dropped)
        {
            int cursor = 0;
            for (int i = 0; i < triListCount; i++)
            {
                if (cursor + 3 > ids.Length) break;
                AddTriangle(part, ids[cursor], ids[cursor + 1], ids[cursor + 2], baseIndex, colour, ref dropped);
                cursor += 3;
            }
            for (int group = 0; group < lengths.Length; group++)
            {
                int n = lengths[group];
                if (cursor + n > ids.Length) break;
                bool isStrip = group < stripCount;
                for (int j = 2; j < n; j++)
                {
                    int a = ids[cursor + j - 2], b = ids[cursor + j - 1], c = ids[cursor + j];
                    if (isStrip)
                    {
                        if ((j % 2) == 1) { int tmp = a; a = b; b = tmp; }
                        AddTriangle(part, a, b, c, baseIndex, colour, ref dropped);
                    }
                    else
                    {
                        AddTriangle(part, ids[cursor], b, c, baseIndex, colour, ref dropped);
                    }
                }
                cursor += n;
            }
        }

        static void AddTriangle(MeshPart part, int a, int b, int c, int baseIndex, int colour, ref int dropped)
        {
            if (a == b || b == c || a == c) { dropped++; return; }
            part.Indices.Add(baseIndex + a);
            part.Indices.Add(baseIndex + b);
            part.Indices.Add(baseIndex + c);
            part.Colors.Add(colour);
        }

        static int? ReadColour(byte[] d, int offset)
        {
            if (offset < 0 || offset + 8 > d.Length) return null;
            if (d[offset + 1] != 0x04 || d[offset + 2] != 0x04 || d[offset + 3] != 0xFF || d[offset + 4] != 0xFF)
                return null;
            if (d[offset] != 0x20 && d[offset] != 0x30) return null;
            return (d[offset + 7] << 16) | (d[offset + 6] << 8) | d[offset + 5];
        }

        static int IndexOf(byte[] haystack, byte[] needle, int from, int to = -1)
        {
            if (to < 0) to = haystack.Length;
            int last = to - needle.Length;
            for (int i = Math.Max(0, from); i <= last; i++)
            {
                int k = 0;
                while (k < needle.Length && haystack[i + k] == needle[k]) k++;
                if (k == needle.Length) return i;
            }
            return -1;
        }
    }
}
