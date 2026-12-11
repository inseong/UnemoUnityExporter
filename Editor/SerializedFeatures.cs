using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
        static readonly HashSet<string> Infrastructure = new HashSet<string> {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset",
            "m_GameObject", "m_EditorClassIdentifier", "m_EditorHideFlags"
        };

        IEnumerable<int> AssetFields(Object obj, Record owner, string kind, JObject data)
        {
#if UNEMO_TILEMAP
            if (obj is UnityEngine.Tilemaps.TileBase tile) TileRules(tile, owner, data);
#endif
            if (obj.GetType().FullName == "UnityEngine.Localization.Tables.StringTable")
            {
                var shared = Member(obj, "SharedData") as Object;
                data["sharedKeys"] = Target(shared, owner);
                data["locale"] = (string)Member(Member(obj, "LocaleIdentifier"), "Code");
                var entries = new JArray();
                data["entries"] = entries;
                var chars = new SortedSet<int>();
                foreach (var e in (IEnumerable)Member(obj, "Values"))
                {
                    var text = (string)Member(e, "LocalizedValue") ?? "";
                    entries.Add(new JObject { ["id"] = Convert.ToString(Member(e, "KeyId"), CultureInfo.InvariantCulture),
                        ["key"] = (string)Member(e, "Key"), ["text"] = text, ["smart"] = (bool?)Member(e, "IsSmart") });
                    for (int i = 0; i < text.Length; i++)
                    {
                        if (char.IsSurrogatePair(text, i)) { chars.Add(char.ConvertToUtf32(text, i)); i++; }
                        else chars.Add(text[i]);
                    }
                    if (entries.Count % 128 == 0) yield return 0;
                }
                data["codePoints"] = new JArray(chars);
                // Metadata, format arguments and their persistent references are captured below.
            }
#if UNEMO_AI
            if (obj is UnityEngine.AI.NavMeshData nav) { NavGeometry(nav, data); yield break; }
#endif
#if UNEMO_DIRECTOR
            if (obj.GetType().FullName == "UnityEngine.Timeline.TimelineAsset")
            {
                data["duration"] = (double)Member(obj, "duration");
                foreach (var step in Timeline(obj, null, owner, data)) yield return step;
                yield break;
            }
#endif
            if (kind == "font")
            {
                if (obj is Font font)
                {
                    data["fontFile"] = owner.id;
                    data["fontNames"] = new JArray(font.fontNames);
                    yield break;
                }
                using (var so = new SerializedObject(obj))
                {
                    var source = so.FindProperty("m_SourceFontFile")?.objectReferenceValue ??
                        so.FindProperty("m_SourceFontFile_EditorRef")?.objectReferenceValue;
                    if (!source)
                    {
                        var guid = so.FindProperty("m_SourceFontFileGUID")?.stringValue;
                        if (!string.IsNullOrEmpty(guid))
                            source = AssetDatabase.LoadAssetAtPath<Font>(AssetDatabase.GUIDToAssetPath(guid));
                    }
                    data["sourceFont"] = Target(source, owner);
                    var fallback = so.FindProperty("m_FallbackFontAssetTable");
                    var chain = new JArray();
                    if (fallback != null)
                        for (int i = 0; i < fallback.arraySize; i++)
                            chain.Add(Target(fallback.GetArrayElementAtIndex(i).objectReferenceValue, owner));
                    data["fallbacks"] = chain;
                    if (!source) Report(Identity(obj), "sourceFont", "approximate", "Atlas only. A fallback font is required for new glyphs.");
                }
            }
            foreach (var step in Fields(obj, owner, data)) yield return step;
        }

        IEnumerable<int> ComponentFields(Component obj, Record owner, string kind, JObject data)
        {
            if (obj is Canvas canvas)
            {
                data["renderMode"] = (int)canvas.renderMode;
                data["sortingOrder"] = canvas.sortingOrder;
                data["overrideSorting"] = canvas.overrideSorting;
            }
            if (kind == "terrain") data["worldOrigin"] = V(obj.transform.position);
            if (kind == "particles") data["representation"] = "emitter";
            if (obj is Renderer renderer)
            {
                data["sortingLayer"] = renderer.sortingLayerID;
                data["sortingOrder"] = renderer.sortingOrder;
                data["materials"] = new JArray(renderer.sharedMaterials.Select(m => Target(m, owner)));
            }
            foreach (var step in Fields(obj, owner, data)) yield return step;
#if UNEMO_PARTICLES
            if (bakeParticles && owner.kind == "scene" && obj is ParticleSystem ps)
                foreach (var step in Capture("particleFlipbook", ps, owner, NodeId(ps.gameObject),
                    image => ParticleFlipbook(ps, image))) yield return step;
#endif
        }

        // Paths are relative to the owning Unity object. Array indices and Array.size
        // preserve order; the first occurrence of a managed ID owns its children.
        IEnumerable<int> Fields(Object obj, Record owner, JObject data)
        {
            var fields = new JArray();
            data["fields"] = fields;
            var visited = new HashSet<long>();
            using (var serialized = new SerializedObject(obj))
            using (var p = serialized.GetIterator())
            {
                bool descend = true;
                while (p.Next(descend))
                {
                    descend = false;
                    if (Infrastructure.Contains(p.propertyPath)) continue;
                    var f = new JObject { ["path"] = p.propertyPath, ["type"] = p.type, ["kind"] = p.propertyType.ToString() };
                    switch (p.propertyType)
                    {
                        case SerializedPropertyType.Generic:
                            descend = true;
                            if (p.isArray) f["length"] = p.arraySize;
                            break;
                        case SerializedPropertyType.ManagedReference:
                            long id = p.managedReferenceId;
                            f["id"] = id.ToString(CultureInfo.InvariantCulture);
                            f["derivedType"] = p.managedReferenceFullTypename;
                            descend = id >= 0 && visited.Add(id);
                            break;
                        case SerializedPropertyType.ObjectReference:
                            f["value"] = Target(p.objectReferenceValue, owner);
                            break;
                        case SerializedPropertyType.ExposedReference:
                            f["value"] = Target(p.exposedReferenceValue, owner);
                            break;
                        case SerializedPropertyType.Integer:
                            f["value"] = p.numericType == SerializedPropertyNumericType.UInt64 ?
                                new JValue(p.ulongValue) : new JValue(p.longValue); break;
                        case SerializedPropertyType.Boolean: f["value"] = p.boolValue; break;
                        case SerializedPropertyType.ArraySize:
                        case SerializedPropertyType.Character:
                        case SerializedPropertyType.FixedBufferSize:
                        case SerializedPropertyType.LayerMask: f["value"] = p.intValue; break;
                        case SerializedPropertyType.Enum:
                            f["value"] = p.intValue;
                            int index = p.enumValueIndex;
                            if (index >= 0 && index < p.enumNames.Length) f["label"] = p.enumNames[index];
                            break;
                        case SerializedPropertyType.Float: f["value"] = p.doubleValue; break;
                        case SerializedPropertyType.String: f["value"] = p.stringValue; break;
                        case SerializedPropertyType.Vector2: f["value"] = V(p.vector2Value); break;
                        case SerializedPropertyType.Vector3: f["value"] = V(p.vector3Value); break;
                        case SerializedPropertyType.Vector4: f["value"] = V(p.vector4Value); break;
                        case SerializedPropertyType.Vector2Int: f["value"] = new JArray(p.vector2IntValue.x, p.vector2IntValue.y); break;
                        case SerializedPropertyType.Vector3Int: f["value"] = V(p.vector3IntValue); break;
                        case SerializedPropertyType.Quaternion: f["value"] = V(p.quaternionValue); break;
                        case SerializedPropertyType.Color: f["value"] = V(p.colorValue); break;
                        case SerializedPropertyType.Rect: f["value"] = V(p.rectValue); break;
                        case SerializedPropertyType.RectInt:
                            var r = p.rectIntValue; f["value"] = new JArray(r.x, r.y, r.width, r.height); break;
                        case SerializedPropertyType.Bounds:
                            var b = p.boundsValue; f["value"] = new JArray { V(b.center), V(b.size) }; break;
                        case SerializedPropertyType.BoundsInt:
                            var bi = p.boundsIntValue; f["value"] = new JArray { V(bi.position), V(bi.size) }; break;
                        case SerializedPropertyType.Hash128: f["value"] = p.hash128Value.ToString(); break;
                        case SerializedPropertyType.AnimationCurve: f["value"] = Curve(p.animationCurveValue); break;
                        case SerializedPropertyType.Gradient:
                            var g = p.gradientValue;
                            f["value"] = new JObject { ["mode"] = g.mode.ToString(), ["colorSpace"] = g.colorSpace.ToString(),
                                ["rgb"] = new JArray(g.colorKeys.Select(k => new JArray { k.time, V(k.color) })),
                                ["alpha"] = new JArray(g.alphaKeys.Select(k => new JArray(k.time, k.alpha))) };
                            break;
                        default:
                            if (p.propertyType.ToString() == "RenderingLayerMask") f["value"] = p.uintValue;
                            else Report(Identity(obj), p.propertyPath, "unsupported", p.propertyType.ToString());
                            break;
                    }
                    fields.Add(f);
                    if ((fields.Count & 127) == 0) yield return 0;
                }
            }
        }

        JObject Curve(AnimationCurve curve)
        {
            var keys = curve.keys;
            var values = new float[keys.Length, 7];
            for (int i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                values[i, 0] = k.time; values[i, 1] = k.value;
                values[i, 2] = k.inTangent; values[i, 3] = k.outTangent;
                values[i, 4] = k.inWeight; values[i, 5] = k.outWeight; values[i, 6] = (int)k.weightedMode;
            }
            return new JObject { ["preWrap"] = curve.preWrapMode.ToString(), ["postWrap"] = curve.postWrapMode.ToString(),
                ["keys"] = Numeric(values, "f32", keys.Length, 7) };
        }

        // Package adapters inspect the public API only after matching a loaded package type.
        static object Member(object target, string name)
        {
            if (target == null) return null;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            var type = target.GetType();
            var property = type.GetProperty(name, flags);
            return property != null ? property.GetValue(target) : type.GetField(name, flags)?.GetValue(target);
        }
    }
}
