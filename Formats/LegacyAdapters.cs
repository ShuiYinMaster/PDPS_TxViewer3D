using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using TxViewer3D.Core;
using TxTools.CatiaPartTree.Conversion;

namespace TxViewer3D.Formats
{
    /// <summary>
    /// Adapters over the decoders that already ship with TxTools:
    ///   CGR    -> NativeCadReader (CFV2 native grammar)
    ///   3DXML  -> Cfv3MeshReader  (CFV3 Skeleton stream inside the zip)
    ///   STEP   -> TxTools.StepReader.exe (OpenCascade) + StepMeshReader
    /// </summary>
    public static class LegacyAdapters
    {
        static string Sha256(byte[] data)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        // ------------------------------------------------------------ CGR //
        public static SceneModel LoadCgr(string path)
        {
            try
            {
                return SceneModel.Timed(path, "CGR", model =>
                {
                    byte[] data = File.ReadAllBytes(path);
                    string name = Path.GetFileNameWithoutExtension(path);
                    MeshShape shape = NativeCadReader.Mesh(data, name, name, path, Sha256(data), out string warning);
                    if (!string.IsNullOrEmpty(warning)) model.Warnings.Add(warning);
                    if (shape == null) throw new ModelLoadException("CGR 中没有可用的网格");

                    var part = ToPart(shape, name, "CGR");
                    if (part.Indices.Count == 0) throw new ModelLoadException("CGR 解码结果为空");
                    model.Parts.Add(part);
                });
            }
            catch (Exception precise)
            {
                // Caches with scene branches need matrix expansion, which the
                // precise reader refuses. Fall back to geometry-only decoding so
                // the user still sees the shape, with an explicit warning.
                var fallback = CgrDecoder.Load(path);
                fallback.Warnings.Insert(0, "精确解码不可用（" + precise.Message + "），已改用宽容几何解码");
                return fallback;
            }
        }

        // ---------------------------------------------------------- 3DXML //
        public static SceneModel Load3DXml(string path)
        {
            return SceneModel.Timed(path, "3DXML", model =>
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    var entries = zip.Entries.ToDictionary(e => e.FullName, e => e, StringComparer.OrdinalIgnoreCase);

                    string rootDocument = null;
                    if (entries.TryGetValue("Manifest.xml", out var manifest))
                    {
                        using (var stream = manifest.Open())
                        {
                            var doc = XDocument.Load(stream);
                            var node = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Root");
                            if (node != null) rootDocument = node.Value.Trim();
                        }
                    }
                    if (rootDocument == null || !entries.ContainsKey(rootDocument))
                        rootDocument = entries.Keys.FirstOrDefault(k => k.EndsWith(".3dxml", StringComparison.OrdinalIgnoreCase));
                    if (rootDocument == null || !entries.ContainsKey(rootDocument))
                        throw new ModelLoadException("3DXML 缺少产品结构文件");

                    string rootId = null;
                    var names = new Dictionary<string, string>();                                   // Reference3D id -> name
                    var childInstances = new Dictionary<string, List<(string target, double[] matrix)>>();  // ref3d -> Instance3D
                    var childReps = new Dictionary<string, List<(string rep, double[] matrix)>>();          // ref3d -> InstanceRep
                    var repFiles = new Dictionary<string, (string file, string name)>();                    // ReferenceRep id -> 3DRep

                    using (var stream = entries[rootDocument].Open())
                    {
                        var doc = XDocument.Load(stream);
                        var structure = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ProductStructure");
                        if (structure != null) rootId = (string)structure.Attribute("root");

                        foreach (var element in doc.Descendants())
                        {
                            switch (element.Name.LocalName)
                            {
                                case "Reference3D":
                                {
                                    string id = (string)element.Attribute("id");
                                    if (!string.IsNullOrEmpty(id))
                                        names[id] = (string)element.Attribute("name") ?? id;
                                    break;
                                }
                                case "ReferenceRep":
                                {
                                    string id = (string)element.Attribute("id");
                                    string file = (string)element.Attribute("associatedFile");
                                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(file)) break;
                                    int colon = file.LastIndexOf(':');
                                    if (colon >= 0) file = file.Substring(colon + 1);
                                    repFiles[id] = (file, (string)element.Attribute("name"));
                                    break;
                                }
                                case "Instance3D":
                                {
                                    string parent = ChildText(element, "IsAggregatedBy");
                                    string target = ChildText(element, "IsInstanceOf");
                                    if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(target)) break;
                                    if (!childInstances.TryGetValue(parent, out var list))
                                        childInstances[parent] = list = new List<(string, double[])>();
                                    list.Add((target, ParseMatrix(ChildText(element, "RelativeMatrix"))));
                                    break;
                                }
                                case "InstanceRep":
                                {
                                    string parent = ChildText(element, "IsAggregatedBy");
                                    string target = ChildText(element, "IsInstanceOf");
                                    if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(target)) break;
                                    if (!childReps.TryGetValue(parent, out var list))
                                        childReps[parent] = list = new List<(string, double[])>();
                                    list.Add((target, ParseMatrix(ChildText(element, "RelativeMatrix"))));
                                    break;
                                }
                            }
                        }
                    }

                    if (rootId == null || !names.ContainsKey(rootId))
                        rootId = names.Keys.FirstOrDefault();
                    if (rootId == null) throw new ModelLoadException("3DXML 中没有产品节点");

                    var cache = new Dictionary<string, MeshShape>(StringComparer.OrdinalIgnoreCase);
                    var root = new SceneNode(model.FileName);
                    int placed = 0, missing = 0, visited = 0;

                    MeshPart LoadRep(string repId, string nodeName)
                    {
                        if (!repFiles.TryGetValue(repId, out var info)) return null;
                        if (!entries.TryGetValue(info.file, out var entry)) { missing++; return null; }
                        if (!cache.TryGetValue(info.file, out var shape))
                        {
                            try
                            {
                                using (var stream = entry.Open())
                                using (var memory = new MemoryStream())
                                {
                                    stream.CopyTo(memory);
                                    byte[] bytes = memory.ToArray();
                                    shape = Cfv3MeshReader.Read(bytes, info.name ?? info.file, entry.FullName,
                                        Sha256(bytes), out string warning);
                                    if (!string.IsNullOrEmpty(warning))
                                        model.Warnings.Add(entry.Name + "：" + warning);
                                }
                            }
                            catch (Exception e)
                            {
                                model.Warnings.Add(entry.Name + " 解码失败：" + e.Message);
                                shape = null;
                            }
                            cache[info.file] = shape;
                        }
                        if (shape == null) return null;
                        var part = ToPart(shape, nodeName, "3DXML");
                        return part.Indices.Count > 0 ? part : null;
                    }

                    // Depth-first walk accumulating every ancestor transform: an
                    // InstanceRep alone carries only its own local frame.
                    void Walk(string refId, double[] matrix, SceneNode parent, int depth)
                    {
                        if (depth > 64 || ++visited > 50000)
                        {
                            model.Warnings.Add("装配层级过深或实例过多，已截断");
                            return;
                        }
                        string name = names.TryGetValue(refId, out var known) ? known : refId;
                        var node = parent.Add(name);

                        if (childReps.TryGetValue(refId, out var reps))
                        {
                            foreach (var rep in reps)
                            {
                                var part = LoadRep(rep.rep, name);
                                if (part == null) continue;
                                ApplyMatrix(part, Multiply(matrix, rep.matrix));
                                model.Parts.Add(part);
                                node.Add("几何").Part = part;
                                placed++;
                            }
                        }

                        if (childInstances.TryGetValue(refId, out var kids))
                        {
                            foreach (var kid in kids)
                                Walk(kid.target, Multiply(matrix, kid.matrix), node, depth + 1);
                        }
                    }

                    Walk(rootId, Identity(), root, 0);

                    if (placed == 0)
                        throw new ModelLoadException(model.Warnings.Count > 0
                            ? "3DXML 中的 3DRep 无法解码：" + model.Warnings[0]
                            : "3DXML 中没有可解码的 3DRep 几何");

                    model.Root = root;
                    model.Notices.Add($"装配 {placed} 个几何实例" + (missing > 0 ? $"，{missing} 个引用缺失" : ""));
                    if (cache.Count > 0) model.Notices.Add($"共 {cache.Count} 个独立 3DRep");
                }
            });
        }

        // ----------------------------------------------------------- STEP //
        public static SceneModel LoadStep(string path)
        {
            return SceneModel.Timed(path, "STEP", model =>
            {
                string reader = FindStepReader();
                if (reader == null)
                    throw new ModelLoadException(
                        "缺少 STEP 读取器 TxTools.StepReader.exe。请把它和 OpenCascade 运行库一起放到程序的 Step 目录下。");

                string staging = Workspace.NewDirectory("step");
                try
                {
                    string treePath = Path.Combine(staging, "tree.xml");
                    RunReader(reader, "tree", path, treePath);
                    var definitions = ParseStepTree(treePath, model);
                    if (definitions.Count == 0) throw new ModelLoadException("STEP 文件没有可显示的产品");

                    string selection = Path.Combine(staging, "selection.txt");
                    File.WriteAllLines(selection, definitions.Select(d => d.id));
                    string meshFolder = Path.Combine(staging, "meshes");
                    Directory.CreateDirectory(meshFolder);
                    RunReader(reader, "mesh", path, selection, meshFolder);

                    int ok = 0;
                    foreach (var definition in definitions)
                    {
                        string meshFile = Path.Combine(meshFolder, definition.id + ".mesh");
                        if (!File.Exists(meshFile))
                        {
                            string error = Path.Combine(meshFolder, definition.id + ".error");
                            model.Warnings.Add(definition.name + "：" +
                                (File.Exists(error) ? File.ReadAllText(error).Trim() : "未生成网格"));
                            continue;
                        }
                        var scene = StepMeshReader.Read(meshFile, definition.name, path, Sha256(File.ReadAllBytes(path)), out int skipped);
                        if (skipped > 0) model.Warnings.Add($"{definition.name}：跳过 {skipped} 个退化三角面");
                        foreach (var shape in scene.shapes)
                        {
                            var part = ToPart(shape, shape.name ?? definition.name, "STEP");
                            if (part.Indices.Count == 0) continue;
                            ApplyMatrix(part, definition.frame);
                            model.Parts.Add(part);
                            ok++;
                        }
                    }
                    if (ok == 0) throw new ModelLoadException("STEP 三角化没有产生任何几何");
                    model.Notices.Add($"解出 {ok} 个实体" + (definitions.Count > ok ? $"（{definitions.Count} 个产品中部分失败）" : ""));
                }
                finally
                {
                    Workspace.TryDeleteDirectory(staging);
                }
            });
        }

        static string FindStepReader()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new List<string>
            {
                Path.Combine(baseDir, "Step", "TxTools.StepReader.exe"),
                Path.Combine(baseDir, "TxTools.StepReader.exe"),
            };
            string known = @"E:\ProcessSimulatePlugin\Process Simulate\TxTools.Local\build\bin\StepReader\Release\TxTools.StepReader.exe";
            candidates.Add(known);
            return candidates.FirstOrDefault(File.Exists);
        }

        static void RunReader(string exe, params string[] args)
        {
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);

            using (var process = Process.Start(info))
            {
                if (process == null) throw new ModelLoadException("无法启动 STEP 读取器");
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();
                if (!process.WaitForExit(180000))
                {
                    try { process.Kill(); } catch { }
                    throw new ModelLoadException("STEP 读取超时（180 秒）");
                }
                if (process.ExitCode != 0)
                {
                    string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    throw new ModelLoadException($"STEP 读取失败（退出码 {process.ExitCode}）：{detail.Trim()}");
                }
            }
        }

        static List<(string id, string name, double[] frame)> ParseStepTree(string treePath, SceneModel model)
        {
            var list = new List<(string, string, double[])>();
            var doc = XDocument.Load(treePath);
            var root = doc.Root;
            if (root == null || root.Name.LocalName != "step") throw new ModelLoadException("STEP 产品树格式无效");
            foreach (var element in root.Descendants())
            {
                if (element.Name.LocalName != "part") continue;
                string id = (string)element.Attribute("definition");
                if (string.IsNullOrEmpty(id)) continue;
                string name = (string)element.Attribute("name") ?? (string)element.Attribute("definitionName") ?? id;
                list.Add((id, name, ParseMatrix((string)element.Attribute("frame"))));
            }
            return list;
        }

        // ------------------------------------------------------- helpers //
        static MeshPart ToPart(MeshShape shape, string name, string kind)
        {
            var part = new MeshPart { Name = string.IsNullOrWhiteSpace(shape.name) ? name : shape.name, Kind = kind };
            if (shape.vertices != null)
            {
                part.Vertices.Capacity = shape.vertices.Length;
                foreach (var v in shape.vertices)
                    part.Vertices.Add(new Vec3((float)v[0], (float)v[1], (float)v[2]));
            }
            if (shape.triangles != null)
            {
                for (int i = 0; i < shape.triangles.Length; i++)
                {
                    var t = shape.triangles[i];
                    if (t == null || t.Length != 3) continue;
                    if (t[0] < 0 || t[1] < 0 || t[2] < 0) continue;
                    if (t[0] >= part.Vertices.Count || t[1] >= part.Vertices.Count || t[2] >= part.Vertices.Count) continue;
                    part.Indices.Add(t[0]); part.Indices.Add(t[1]); part.Indices.Add(t[2]);
                    var colour = shape.rgb != null && i < shape.rgb.Length ? shape.rgb[i] : null;
                    part.Colors.Add(colour == null ? 0xA8ACB4 : (colour[0] << 16) | (colour[1] << 8) | colour[2]);
                }
            }
            return part;
        }

        static string ChildText(XElement parent, string name)
        {
            var child = parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);
            return child?.Value.Trim();
        }

        static double[] Identity() => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };

        /// <summary>3DXML RelativeMatrix: 3x3 rotation then translation, 12 values.</summary>
        static double[] ParseMatrix(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Identity();
            var parts = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 12) return Identity();
            var m = new double[12];
            for (int i = 0; i < 12; i++)
                double.TryParse(parts[i], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out m[i]);
            return m;
        }

        /// <summary>
        /// 3DXML RelativeMatrix is a 3x4 affine stored column-major: three
        /// rotation columns followed by the translation column.
        /// </summary>
        static double[] Multiply(double[] a, double[] b)
        {
            var r = new double[12];
            for (int column = 0; column < 3; column++)
                for (int row = 0; row < 3; row++)
                {
                    double sum = 0;
                    for (int k = 0; k < 3; k++)
                        sum += a[k * 3 + row] * b[column * 3 + k];
                    r[column * 3 + row] = sum;
                }
            for (int row = 0; row < 3; row++)
            {
                double t = a[9 + row];
                for (int k = 0; k < 3; k++)
                    t += a[k * 3 + row] * b[9 + k];
                r[9 + row] = t;
            }
            return r;
        }

        static void ApplyMatrix(MeshPart part, double[] m)
        {
            if (m == null || IsIdentity(m)) return;
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                var v = part.Vertices[i];
                part.Vertices[i] = new Vec3(
                    (float)(v.X * m[0] + v.Y * m[3] + v.Z * m[6] + m[9]),
                    (float)(v.X * m[1] + v.Y * m[4] + v.Z * m[7] + m[10]),
                    (float)(v.X * m[2] + v.Y * m[5] + v.Z * m[8] + m[11]));
            }
        }

        static bool IsIdentity(double[] m)
        {
            if (m == null) return true;
            // diagonal of the 3x3 rotation part is m[0], m[4], m[8]
            for (int i = 0; i < 12; i++)
            {
                double expected = (i == 0 || i == 4 || i == 8) ? 1 : 0;
                if (Math.Abs(m[i] - expected) > 1e-9) return false;
            }
            return true;
        }
    }
}
