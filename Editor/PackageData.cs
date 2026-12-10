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
        public int version = 1;
        public string projectId, projectName, unityVersion;
        public List<string> buildScenes = new List<string>();
        public List<Record> assets = new List<Record>();
        public List<string> warnings = new List<string>();
    }

    [Serializable] internal class Record
    {
        public string id, kind, name, path, blob;
        public bool approximate;
        public string colorSpace;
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

        public bool CanInherit(Node original)
        {
            var inherited = (Node)original.MemberwiseClone();
            inherited.id = id; inherited.parent = parent; inherited.prefab = prefab; inherited.prefabNode = prefabNode;
            inherited.name = name; inherited.position = position; inherited.rotation = rotation; inherited.scale = scale;
            inherited.materials = materials;
            return JsonUtility.ToJson(inherited) == JsonUtility.ToJson(this);
        }
    }
    [Serializable] internal class GraphicData
    {
        public string kind, text, sprite;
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
        public float pixelsPerUnit;
    }

    internal static class Geometry
    {
        // UM01: Unity local axes in metres, Unity winding, UV origin at bottom left.
        // Each submesh retains its own index list and material slot ordinal.
        public static byte[] Encode(Mesh mesh)
        {
            using (var view = MeshUtility.AcquireReadOnlyMeshData(mesh))
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                var data = view[0];
                int n = data.vertexCount;
                if (n == 0 || data.subMeshCount == 0) throw new NotSupportedException("Empty mesh");
                using (var positions = new NativeArray<Vector3>(n, Allocator.Temp))
                using (var normals = new NativeArray<Vector3>(n, Allocator.Temp))
                using (var uv = new NativeArray<Vector2>(n, Allocator.Temp))
                {
                    data.GetVertices(positions);
                    bool hasNormals = data.HasVertexAttribute(VertexAttribute.Normal);
                    if (hasNormals) data.GetNormals(normals);
                    if (data.HasVertexAttribute(VertexAttribute.TexCoord0)) data.GetUVs(0, uv);
                    writer.Write(0x31304d55);
                    writer.Write(n);
                    writer.Write(data.subMeshCount);
                    for (int i = 0; i < n; i++)
                    {
                        var p = positions[i];
                        var v = hasNormals ? normals[i] : Vector3.up;
                        writer.Write(p.x); writer.Write(p.y); writer.Write(p.z);
                        writer.Write(v.x); writer.Write(v.y); writer.Write(v.z);
                        writer.Write(uv[i].x); writer.Write(uv[i].y);
                    }
                    for (int i = 0; i < data.subMeshCount; i++)
                    {
                        var part = data.GetSubMesh(i);
                        if (part.topology != MeshTopology.Triangles || part.indexCount == 0)
                            throw new NotSupportedException("Only nonempty triangle submeshes are supported.");
                        using (var indices = new NativeArray<int>(part.indexCount, Allocator.Temp))
                        {
                            data.GetIndices(indices, i, true);
                            writer.Write(indices.Length);
                            foreach (int index in indices) writer.Write(index);
                        }
                    }
                }
                return stream.ToArray();
            }
        }
    }
}
