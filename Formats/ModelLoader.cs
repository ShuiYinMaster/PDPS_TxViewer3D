using System;
using System.IO;
using TxViewer3D.Core;

namespace TxViewer3D.Formats
{
    public static class ModelLoader
    {
        /// <summary>Extensions the open dialog offers.</summary>
        public static readonly string[] Extensions =
        {
            ".cgr", ".jt", ".3dxml", ".stp", ".step", ".stl", ".obj", ".3drep", ".jtmesh"
        };

        public static string Filter =>
            "所有支持的格式|*.cgr;*.jt;*.3dxml;*.stp;*.step;*.stl;*.obj;*.3drep;*.jtmesh|" +
            "CATIA 几何缓存 (*.cgr)|*.cgr|" +
            "JT (*.jt)|*.jt|" +
            "3DXML (*.3dxml)|*.3dxml|" +
            "STEP (*.stp;*.step)|*.stp;*.step|" +
            "网格 (*.stl;*.obj)|*.stl;*.obj|" +
            "所有文件 (*.*)|*.*";

        public static bool IsSupported(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            foreach (var candidate in Extensions)
                if (candidate == ext) return true;
            return false;
        }

        public static SceneModel Load(string path)
        {
            if (!File.Exists(path))
                throw new ModelLoadException("文件不存在：" + path);

            string ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".cgr":
                case ".3drep":
                    return LegacyAdapters.LoadCgr(path);
                case ".jt":
                    return JtLoader.Load(path);
                case ".jtmesh":
                    return JtMeshFile.Load(path);
                case ".stl":
                    return StlObjDecoder.LoadStl(path);
                case ".obj":
                    return StlObjDecoder.LoadObj(path);
                case ".3dxml":
                    return LegacyAdapters.Load3DXml(path);
                case ".stp":
                case ".step":
                    return LegacyAdapters.LoadStep(path);
                default:
                    throw new ModelLoadException($"不支持的格式：{ext}");
            }
        }
    }
}
