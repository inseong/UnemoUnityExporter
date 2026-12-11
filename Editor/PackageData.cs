using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Unity.Collections;
using UnityEngine.Rendering;

namespace Unemo.Export
{
    [Serializable] internal class Catalog
    {
        public string format = "unemopkg";
        public int version = 2;
        public bool includesScriptSources;
        public string projectId, projectName, unityVersion;
        public List<string> buildScenes = new List<string>();
        public List<Record> assets = new List<Record>();
        public List<string> warnings = new List<string>();
        public List<Feature> projectFeatures = new List<Feature>();
        public List<Diagnostic> diagnostics = new List<Diagnostic>();
    }

    [Serializable] internal class Feature
    {
        public int version = 1;
        public bool required = false;
        public string kind, sourceId, nodeId, blob, status = "direct";
    }
    [Serializable] internal class Diagnostic
    {
        public string sourceId, property, status, reason;
    }

    [Serializable] internal class Record
    {
        public string id, kind, name, path, blob;
        public bool approximate;
        public string colorSpace, metaBlob;
        public List<Feature> features = new List<Feature>();
        [NonSerialized] HashSet<string> linked;
        public void Link(string key)
        {
            if (string.IsNullOrEmpty(key) || key == id) return;
            if (linked == null) linked = new HashSet<string>();
            if (linked.Add(key)) dependencies.Add(key);
        }
        public List<string> dependencies = new List<string>();
    }

    [Serializable] internal class Hierarchy
    {
        public List<Node> nodes = new List<Node>();
        public List<InstanceNode> instances = new List<InstanceNode>();
    }
    [Serializable] internal class InstanceNode
    {
        public int ordinal;
        public string id, parent, prefab, prefabNode, name;
        public Vector3 position, scale;
        public Quaternion rotation;
        public bool replaceMaterials;
        public string[] materials;
    }
    [Serializable] internal class ScriptBinding
    {
        public string id, type, assembly, scriptGuid, scriptFileId, serialized;
        public bool enabled;
        public List<FieldReference> references = new List<FieldReference>();
    }
    [Serializable] internal class FieldReference
    {
        public string field, globalId, nodeId, assetGuid, fileId;
    }
    [Serializable] internal class Node
    {
        public string id, parent, name, tag, mesh, prefab, prefabNode, sprite, subScene;
        public bool active, autoLoad, flipX, flipY;
        public int layer, order;
        public Vector3 position, scale;
        public Quaternion rotation;
        public string[] materials;
        public Color spriteColor;
        public bool hasCamera, ortho;
        public float fov, near, far, orthoSize;
        public int light = -1;
        public Color lightColor;
        public float intensity, range, angle;
        public List<string> unsupported = new List<string>();
        public List<GraphicData> graphics = new List<GraphicData>();

        public List<ScriptBinding> scripts = new List<ScriptBinding>();

        internal byte[] InheritedAttributes()
        {
            var shared = (Node)MemberwiseClone();
            shared.id = shared.parent = shared.prefab = shared.prefabNode = shared.name = "";
            shared.position = shared.scale = Vector3.zero;
            shared.rotation = Quaternion.identity;
            shared.materials = null;
            using (var hash = System.Security.Cryptography.SHA256.Create())
                return hash.ComputeHash(Exporter.Json(shared));
        }
    }
    [Serializable] internal class GraphicData
    {
        public string kind, text, sprite, texture;
        public Vector2 topLeft, size;
        public float fontSize;
        public Color color;
    }

    [Serializable] internal class Surface
    {
        public Color color = Color.white, emission = Color.black;
        public float metallic, roughness = .5f, cutoff;
        public bool blend, twoSided;
        public string shader, albedo, normal, emissive, metallicGloss, metallicRoughness, occlusion, mask;
        public float occlusionStrength = 1, smoothnessScale = 1;
        public Vector2 tiling = Vector2.one, offset;
    }
    [Serializable] internal class SpriteData
    {
        public string texture;
        public Rect rect;
        public Vector2 pivot;
        public Vector4 border;
        public float pixelsPerUnit;
    }

    internal sealed class Geometry
    {
        Vector3[] positions, normals;
        Vector2[] uv;
        int[][] parts;
        internal long Size { get; private set; }

        // Copy Unity-owned buffers on the editor thread. Packing UM01 runs on the zip worker.
        public static Geometry Capture(Mesh mesh)
        {
            using (var view = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = view[0];
                int n = data.vertexCount;
                if (n == 0 || data.subMeshCount == 0) throw new NotSupportedException("Empty mesh");
                var result = new Geometry { Size = 12L + 32L * n, parts = new int[data.subMeshCount][] };
                for (int i = 0; i < result.parts.Length; i++)
                {
                    var part = data.GetSubMesh(i);
                    if (part.topology != MeshTopology.Triangles || part.indexCount == 0)
                        throw new NotSupportedException("Only nonempty triangle submeshes are supported.");
                    result.Size += 4L + 4L * part.indexCount;
                }
                if (result.Size > (512L << 20)) throw new NotSupportedException("Mesh exceeds the package entry limit");
                using (var vectors = new NativeArray<Vector3>(n, Allocator.Temp))
                {
                    data.GetVertices(vectors);
                    result.positions = vectors.ToArray();
                    if (data.HasVertexAttribute(VertexAttribute.Normal))
                    {
                        data.GetNormals(vectors);
                        result.normals = vectors.ToArray();
                    }
                }
                if (data.HasVertexAttribute(VertexAttribute.TexCoord0))
                {
                    using (var coords = new NativeArray<Vector2>(n, Allocator.Temp))
                    {
                        data.GetUVs(0, coords);
                        result.uv = coords.ToArray();
                    }
                }
                for (int i = 0; i < result.parts.Length; i++)
                    using (var indices = new NativeArray<int>(data.GetSubMesh(i).indexCount, Allocator.Temp))
                    {
                        data.GetIndices(indices, i, true);
                        result.parts[i] = indices.ToArray();
                    }
                return result;
            }
        }

        internal void Encode(Stream output, System.Threading.CancellationToken token)
        {
            using (var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, true))
            {
                writer.Write(0x31304d55);
                writer.Write(positions.Length);
                writer.Write(parts.Length);
                for (int i = 0; i < positions.Length; i++)
                {
                    if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                    var p = positions[i];
                    var n = normals == null ? Vector3.up : normals[i];
                    var t = uv == null ? Vector2.zero : uv[i];
                    writer.Write(p.x); writer.Write(p.y); writer.Write(p.z);
                    writer.Write(n.x); writer.Write(n.y); writer.Write(n.z);
                    writer.Write(t.x); writer.Write(t.y);
                }
                foreach (var part in parts)
                {
                    writer.Write(part.Length);
                    for (int i = 0; i < part.Length; i++)
                    {
                        if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                        writer.Write(part[i]);
                    }
                }
            }
        }
    }
}
