using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
        void Skin(SkinnedMeshRenderer skin, Record owner, JObject data)
        {
            var mesh = skin.sharedMesh;
            data["mesh"] = Target(mesh, owner);
            data["rootBone"] = Target(skin.rootBone, owner);
            data["bones"] = new JArray(skin.bones.Select(b => {
                if (!b) return null;
                return new JObject { ["id"] = Target(b, owner), ["node"] = NodeId(b.gameObject),
                    ["parent"] = Target(b.parent, owner), ["position"] = V(b.localPosition),
                    ["rotation"] = V(b.localRotation), ["scale"] = V(b.localScale) };
            }));
            if (mesh) data["blendShapeWeights"] = new JArray(Enumerable.Range(0, mesh.blendShapeCount).Select(skin.GetBlendShapeWeight));
        }

        IEnumerable<int> SkinMesh(Mesh mesh, JObject data)
        {
            var bind = mesh.bindposes;
            var matrices = new float[bind.Length, 16];
            for (int i = 0; i < bind.Length; i++)
                for (int j = 0; j < 16; j++) matrices[i, j] = bind[i][j];
            data["inverseBind"] = Numeric(matrices, "f32", bind.Length, 16);
            // These NativeArrays borrow Mesh-owned memory.
            var counts = mesh.GetBonesPerVertex();
            var weights = mesh.GetAllBoneWeights();
            var joints = new int[weights.Length];
            var influence = new float[weights.Length];
            int cursor = 0, truncated = 0;
            float maxDropped = 0;
            for (int v = 0; v < counts.Length; ++v)
            {
                float dropped = 0;
                for (int j = 0; j < counts[v]; ++j, ++cursor)
                {
                    joints[cursor] = weights[cursor].boneIndex;
                    influence[cursor] = weights[cursor].weight;
                    if (j >= 4) dropped += influence[cursor];
                }
                if (counts[v] > 4) { truncated++; maxDropped = Mathf.Max(maxDropped, dropped); }
            }
            data["counts"] = Buffer(counts.ToArray(), "u8", counts.Length);
            data["joints"] = Numeric(joints, "i32", joints.Length);
            data["weights"] = Numeric(influence, "f32", influence.Length);
            data["verticesOverFour"] = truncated;
            data["maxDiscardedWeightAtFour"] = maxDropped;
            if (truncated > 0) Report(Identity(mesh), "weights", "direct",
                $"All influences retained. A four-joint runtime must renormalize {truncated} vertices (maximum discarded mass {maxDropped:R}).");
            var shapes = new JArray();
            data["blendShapes"] = shapes;
            for (int s = 0; s < mesh.blendShapeCount; s++)
            {
                var frames = new JArray();
                shapes.Add(new JObject { ["name"] = mesh.GetBlendShapeName(s), ["frames"] = frames });
                for (int f = 0; f < mesh.GetBlendShapeFrameCount(s); f++)
                {
                    int n = mesh.vertexCount;
                    var positions = new Vector3[n]; var normals = new Vector3[n]; var tangents = new Vector3[n];
                    mesh.GetBlendShapeFrameVertices(s, f, positions, normals, tangents);
                    frames.Add(new JObject { ["weight"] = mesh.GetBlendShapeFrameWeight(s, f),
                        ["positions"] = VectorBuffer(positions), ["normals"] = VectorBuffer(normals), ["tangents"] = VectorBuffer(tangents) });
                    yield return 0;
                }
            }
        }

        JObject VectorBuffer(Vector3[] vectors)
        {
            var a = new float[vectors.Length, 3];
            for (int i = 0; i < vectors.Length; i++) { a[i, 0] = vectors[i].x; a[i, 1] = vectors[i].y; a[i, 2] = vectors[i].z; }
            return Numeric(a, "f32", vectors.Length, 3);
        }
    }
}
