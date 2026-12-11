using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
        static JArray V(Vector2 v) => new JArray(v.x, v.y);
        static JArray V(Vector3 v) => new JArray(v.x, v.y, v.z);
        static JArray V(Vector4 v) => new JArray(v.x, v.y, v.z, v.w);
        static JArray V(Quaternion q) => new JArray(q.x, q.y, q.z, q.w);
        static JArray V(Color c) => new JArray(c.r, c.g, c.b, c.a);
        static JArray V(Rect r) => new JArray(r.x, r.y, r.width, r.height);
        static JArray V(Vector3Int v) => new JArray(v.x, v.y, v.z);
        static JArray Matrix(Matrix4x4 m)
        {
            var values = new JArray();
            for (int i = 0; i < 16; ++i) values.Add(m[i]);
            return values;
        }

        static string Identity(Object obj) => EditorUtility.IsPersistent(obj) ? Id(obj)
            : GlobalObjectId.GetGlobalObjectIdSlow(obj).ToString();

        string Target(Object obj, Record owner)
        {
            if (!obj) return null;
            string path = AssetDatabase.GetAssetPath(obj);
            if (!string.IsNullOrEmpty(path)) owner?.Link(Source(path)?.id);
            return Identity(obj);
        }

        void Report(string id, string property, string status, string reason)
        {
            catalog.diagnostics.Add(new Diagnostic { sourceId = id, property = property, status = status, reason = reason });
        }

        JObject Buffer(byte[] bytes, string format, params int[] shape)
        {
            var descriptor = new JObject { ["format"] = format, ["shape"] = new JArray(shape), ["byteLength"] = bytes.Length };
            archive.Data(bytes, hash => descriptor["blob"] = hash);
            return descriptor;
        }

        JObject Numeric(Array values, string format, params int[] dimensions)
        {
            var bytes = new byte[System.Buffer.ByteLength(values)];
            System.Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            return Buffer(bytes, format, dimensions);
        }

        static IEnumerable<int> Once(Action action) { action(); yield break; }

        IEnumerable<int> Capture(string kind, Object obj, Record owner, string node,
                                 Func<JObject, IEnumerable<int>> fill)
        {
            string id = Identity(obj);
            int diagnosticStart = catalog.diagnostics.Count;
            var data = new JObject { ["type"] = obj.GetType().FullName, ["name"] = obj.name };
            if (obj is Behaviour b) data["enabled"] = b.enabled;
            else if (obj is Renderer r) data["enabled"] = r.enabled;
            using (var steps = fill(data).GetEnumerator())
            {
                while (true)
                {
                    bool advanced;
                    try { advanced = steps.MoveNext(); }
                    catch (Exception e) when (!(e is OperationCanceledException || e is OutOfMemoryException))
                    {
                        Report(id, kind, "unsupported", e.GetBaseException().Message);
                        yield break;
                    }
                    if (!advanced) break;
                    yield return 0;
                }
            }
            var feature = new Feature { sourceId = id, nodeId = node, kind = kind };
            if (catalog.diagnostics.Skip(diagnosticStart).Any(d => d.status == "unsupported" || d.status == "approximate"))
                feature.status = "approximate";
            owner.features.Add(feature);
            archive.FeaturePayload(feature, data);
            yield return 0;
        }

        void ProjectFeatures()
        {
            var data = new JObject { ["colorSpace"] = PlayerSettings.colorSpace.ToString(),
                ["coordinates"] = "Unity left-handed, +Y up, +Z forward", ["lengthUnit"] = "metre",
                ["timeUnit"] = "second", ["quaternion"] = "xyzw", ["matrixOrder"] = "column-major",
                ["byteOrder"] = "little-endian" };
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Little-endian editor required");
#if UNEMO_PHYSICS
            var masks = new JArray();
            for (int a = 0; a < 32; a++)
            {
                uint mask = 0;
                for (int b = 0; b < 32; b++) if (!Physics.GetIgnoreLayerCollision(a, b)) mask |= 1u << b;
                masks.Add(mask);
            }
            data["collisionMasks"] = masks;
            data["gravity"] = V(Physics.gravity);
            data["layers"] = new JArray(Enumerable.Range(0, 32).Select(LayerMask.LayerToName));
#endif
#if UNEMO_AI
            var agents = new JArray();
            for (int i = 0; i < UnityEngine.AI.NavMesh.GetSettingsCount(); i++)
            {
                var settings = UnityEngine.AI.NavMesh.GetSettingsByIndex(i);
                agents.Add(new JObject { ["id"] = settings.agentTypeID, ["radius"] = settings.agentRadius,
                    ["height"] = settings.agentHeight, ["climb"] = settings.agentClimb, ["slope"] = settings.agentSlope,
                    ["voxelSize"] = settings.voxelSize, ["tileSize"] = settings.tileSize });
            }
            data["navAgents"] = agents;
            data["navAreas"] = new JArray(UnityEngine.AI.NavMesh.GetAreaNames().Select(name =>
                new JObject { ["name"] = name, ["index"] = UnityEngine.AI.NavMesh.GetAreaFromName(name) }));
#endif
            var feature = new Feature { sourceId = catalog.projectId, kind = "project" };
            catalog.projectFeatures.Add(feature);
            archive.FeaturePayload(feature, data);
        }

        static bool HasFeatureAssets(string path)
        {
            var t = AssetDatabase.GetMainAssetTypeAtPath(path);
            return t != null && (t == typeof(Font) || t == typeof(Shader) ||
                t.Namespace == "UnityEditor.Animations" || t.FullName == "UnityEngine.AnimatorOverrideController" ||
                t.FullName == "UnityEngine.AnimationClip" || t.FullName == "UnityEngine.AudioClip" ||
                t.FullName == "UnityEngine.TerrainData" || t.FullName == "UnityEngine.TerrainLayer" ||
                t.FullName == "UnityEngine.PhysicsMaterial" || t.FullName == "UnityEngine.PhysicMaterial" ||
                t.FullName == "UnityEngine.AI.NavMeshData" || t.FullName == "UnityEngine.Audio.AudioMixer");
        }

        IEnumerable<int> ExtractAsset(Object obj, Record owner)
        {
            string type = obj.GetType().FullName;
            string kind;
            Func<JObject, IEnumerable<int>> read;
            if (obj is Mesh mesh && (mesh.bindposeCount > 0 || mesh.blendShapeCount > 0))
                { kind = "skinMesh"; read = data => SkinMesh(mesh, data); }
            else if (obj is Material material)
                { kind = "material"; read = data => Once(() => MaterialFeatures(material, owner, data)); }
#if UNEMO_ANIMATION
            else if (obj is AnimationClip clip) { kind = "clip"; read = data => Clip(clip, owner, data); }
            else if (obj is UnityEditor.Animations.AnimatorController controller)
                { kind = "controller"; read = data => Controller(controller, owner, data); }
            else if (obj is AnimatorOverrideController overrides)
                { kind = "controllerOverrides"; read = data => Once(() => OverrideClips(overrides, owner, data)); }
#endif
#if UNEMO_TERRAIN
            else if (obj is TerrainData terrain) { kind = "terrainData"; read = data => TerrainAsset(terrain, owner, data); }
#endif
#if UNEMO_AUDIO
            else if (obj is AudioClip audio)
            {
                kind = "audioClip";
                read = data => Once(() => {
                    data["source"] = owner.id; data["channels"] = audio.channels; data["frequency"] = audio.frequency;
                    data["samplesPerChannel"] = audio.samples; data["loadType"] = audio.loadType.ToString();
                    data["length"] = audio.length;
                });
            }
#endif
            else if (type == "UnityEngine.InputSystem.InputActionAsset")
            {
                kind = "inputActions";
                read = data => Once(() => data["actions"] = JObject.Parse((string)obj.GetType()
                    .GetMethod("ToJson", Type.EmptyTypes).Invoke(obj, null)));
            }
            else if (obj is Font || obj is ScriptableObject || HasFeatureAssets(owner.path) &&
                     (type == "UnityEngine.TerrainLayer" || type.Contains("Physic") || type.Contains("NavMeshData") || type.Contains("AudioMixer")))
            {
                kind = AssetKind(type, obj);
                read = data => AssetFields(obj, owner, kind, data);
            }
            else yield break;
            foreach (var step in Capture(kind, obj, owner, null, read)) yield return step;
        }

        static string AssetKind(string type, Object obj)
        {
#if UNEMO_TILEMAP
            if (obj is UnityEngine.Tilemaps.TileBase) return "tile";
#endif
            if (obj is Font || type.Contains("TMP_FontAsset") || type == "UnityEngine.TextCore.Text.FontAsset") return "font";
            if (type.StartsWith("UnityEngine.Localization.", StringComparison.Ordinal)) return "localization";
            if (type.StartsWith("UnityEngine.Timeline.", StringComparison.Ordinal)) return "timelineAsset";
            if (type == "UnityEngine.TerrainLayer") return "terrainLayer";
            if (type.Contains("PhysicsMaterial") || type.Contains("PhysicMaterial")) return "physicsMaterial";
            if (type.Contains("AudioMixer")) return "audioMixer";
            if (type.Contains("NavMeshData")) return "navMeshData";
            return "data";
        }

        IEnumerable<int> ExtractComponent(Component obj, Node node, Record owner, Action captured)
        {
            var type = obj.GetType();
            string ns = type.Namespace ?? "";
            string kind;
            Func<JObject, IEnumerable<int>> read;
            if (obj is SkinnedMeshRenderer skin) { kind = "skin"; read = data => Once(() => Skin(skin, owner, data)); }
#if UNEMO_ANIMATION
            else if (obj is Animator animator) { kind = "animator"; read = data => AnimatorData(animator, owner, data); }
#endif
#if UNEMO_TILEMAP
            else if (obj is UnityEngine.Tilemaps.Tilemap map) { kind = "tilemap"; read = data => TilemapData(map, owner, data); }
#endif
#if UNEMO_DIRECTOR
            else if (obj is UnityEngine.Playables.PlayableDirector director)
                { kind = "director"; read = data => Director(director, owner, data); }
#endif
            else if (obj is RectTransform rect)
            {
                kind = "rectTransform";
                read = data => Once(() => {
                    data["anchorMin"] = V(rect.anchorMin); data["anchorMax"] = V(rect.anchorMax);
                    data["pivot"] = V(rect.pivot); data["offsetMin"] = V(rect.offsetMin); data["offsetMax"] = V(rect.offsetMax);
                    data["rectAtReferenceResolution"] = V(ReferenceRect(rect, out float height)); data["referenceHeight"] = height;
                    data["parent"] = Target(rect.parent, owner);
                    var root = rect;
                    while (root.parent is RectTransform p) root = p;
                    var reference = ReferenceRect(root, out _);
                    var corners = new Vector3[4];
                    rect.GetWorldCorners(corners);
                    if (root.rect.width > 0 && root.rect.height > 0)
                    {
                        var measured = new JArray();
                        foreach (var corner in corners)
                        {
                            Vector2 local = (Vector2)root.InverseTransformPoint(corner) - root.rect.min;
                            measured.Add(V(new Vector2(local.x * reference.width / root.rect.width,
                                local.y * reference.height / root.rect.height)));
                        }
                        data["referenceCorners"] = measured;
                    }
                });
            }
            else
            {
                if (ns.StartsWith("Unity.Cinemachine", StringComparison.Ordinal) || ns.StartsWith("Cinemachine", StringComparison.Ordinal)) kind = "cameraRule";
                else if (ns == "TMPro" || ns.StartsWith("UnityEngine.UI", StringComparison.Ordinal) || obj is Canvas || obj is CanvasGroup) kind = "ui";
                else if (ns.StartsWith("Unity.AI.Navigation", StringComparison.Ordinal) || ns == "UnityEngine.AI") kind = "navigation";
                else if (ns.StartsWith("UnityEngine.Localization", StringComparison.Ordinal)) kind = "localizedBinding";
                else if (ns.StartsWith("UnityEngine.InputSystem", StringComparison.Ordinal)) kind = "inputBinding";
                else if (type.Name == "Terrain") kind = "terrain";
                else if (type.Name == "Grid" || type.Name == "TilemapRenderer") kind = "grid";
                else if (type.Name == "AudioSource" || type.Name == "AudioListener") kind = "audio";
                else if (type.Name == "ParticleSystem" || type.Name == "ParticleSystemRenderer") kind = "particles";
                else if (ns == "UnityEngine" && (type.Name.Contains("Collider") || type.Name.StartsWith("Rigidbody") ||
                    type.Name.EndsWith("Joint") || type.Name == "CharacterController")) kind = "physics";
                else yield break;
                read = data => ComponentFields(obj, owner, kind, data);
            }
            foreach (var step in Capture(kind, obj, owner, node.id, read)) yield return step;
            captured();
        }
    }
}
