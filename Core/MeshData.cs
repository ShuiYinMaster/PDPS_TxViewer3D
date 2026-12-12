using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace TxViewer3D.Core
{
    public struct Vec3
    {
        public float X, Y, Z;
        public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }
        public static Vec3 operator +(Vec3 a, Vec3 b) => new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3 operator *(Vec3 a, float s) => new Vec3(a.X * s, a.Y * s, a.Z * s);
        public double Length => Math.Sqrt((double)X * X + (double)Y * Y + (double)Z * Z);
        public static Vec3 Cross(Vec3 a, Vec3 b) =>
            new Vec3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        public Vec3 Normalized()
        {
            double l = Length;
            return l > 1e-12 ? new Vec3((float)(X / l), (float)(Y / l), (float)(Z / l)) : new Vec3(0, 0, 0);
        }
        public override string ToString() => $"{X:0.###},{Y:0.###},{Z:0.###}";
    }

    /// <summary>One drawable body. Parts are kept separate so the tree can toggle them.</summary>
    public sealed class MeshPart
    {
        public string Name = "";
        public string Kind = "";
        public readonly List<Vec3> Vertices = new List<Vec3>();
        /// <summary>Flat triangle list: 3 indices per triangle.</summary>
        public readonly List<int> Indices = new List<int>();
        /// <summary>Per-triangle RGB, packed 0xRRGGBB. Empty when the source has no colour.</summary>
        public readonly List<int> Colors = new List<int>();
        public bool Visible = true;

        public int TriangleCount => Indices.Count / 3;
    }

    /// <summary>
    /// Assembly hierarchy node. Parts hang off leaves; toggling a node hides
    /// everything underneath it, which is what a CAD tree is expected to do.
    /// </summary>
    public sealed class SceneNode
    {
        public string Name = "";
        public readonly List<SceneNode> Children = new List<SceneNode>();
        public MeshPart Part;
        public bool Visible = true;

        public SceneNode(string name = "") { Name = name; }

        public SceneNode Add(SceneNode child)
        {
            if (child != null) Children.Add(child);
            return child;
        }

        public SceneNode Add(string name)
        {
            var child = new SceneNode(name);
            Children.Add(child);
            return child;
        }

        public int CountParts()
        {
            int n = Part != null ? 1 : 0;
            foreach (var child in Children) n += child.CountParts();
            return n;
        }

        public IEnumerable<MeshPart> AllParts()
        {
            if (Part != null) yield return Part;
            foreach (var child in Children)
                foreach (var part in child.AllParts())
                    yield return part;
        }
    }

    public sealed class SceneModel
    {
        public string SourcePath = "";
        public string Format = "";
        public string FileName = "";
        public readonly List<MeshPart> Parts = new List<MeshPart>();
        public readonly List<string> Warnings = new List<string>();
        /// <summary>Assembly tree; null when the source has no hierarchy.</summary>
        public SceneNode Root;
        public Vec3 Min, Max;
        public bool HasBounds;
        public long DecodeMilliseconds;
        public long FileSize;
        /// <summary>Anything the user must know before trusting the picture.</summary>
        public readonly List<string> Notices = new List<string>();

        public int TriangleCount
        {
            get { int n = 0; foreach (var p in Parts) n += p.TriangleCount; return n; }
        }

        public int VertexCount
        {
            get { int n = 0; foreach (var p in Parts) n += p.Vertices.Count; return n; }
        }

        public Vec3 Extent => Max - Min;
        public double Diagonal => (Max - Min).Length;

        public void ComputeBounds()
        {
            bool first = true;
            Vec3 lo = default, hi = default;
            foreach (var part in Parts)
            {
                foreach (var v in part.Vertices)
                {
                    if (first) { lo = hi = v; first = false; continue; }
                    if (v.X < lo.X) lo.X = v.X;
                    if (v.Y < lo.Y) lo.Y = v.Y;
                    if (v.Z < lo.Z) lo.Z = v.Z;
                    if (v.X > hi.X) hi.X = v.X;
                    if (v.Y > hi.Y) hi.Y = v.Y;
                    if (v.Z > hi.Z) hi.Z = v.Z;
                }
            }
            Min = lo; Max = hi; HasBounds = !first;
        }

        public static SceneModel Timed(string path, string format, Action<SceneModel> build)
        {
            var model = new SceneModel
            {
                SourcePath = path,
                FileName = System.IO.Path.GetFileName(path),
                Format = format,
            };
            var watch = Stopwatch.StartNew();
            build(model);
            watch.Stop();
            model.DecodeMilliseconds = watch.ElapsedMilliseconds;
            try { model.FileSize = new System.IO.FileInfo(path).Length; } catch { }
            model.ComputeBounds();
            return model;
        }
    }

    public sealed class ModelLoadException : Exception
    {
        public ModelLoadException(string message) : base(message) { }
        public ModelLoadException(string message, Exception inner) : base(message, inner) { }
    }
}
