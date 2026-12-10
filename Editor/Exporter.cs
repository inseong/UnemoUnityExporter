using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unemo.Export
{
    public sealed class Exporter
    {
        readonly Catalog catalog = new Catalog();
        readonly Dictionary<string, Record> records = new Dictionary<string, Record>();
        readonly Dictionary<string, Dictionary<string, Node>> prefabNodes = new Dictionary<string, Dictionary<string, Node>>();
        readonly HashSet<string> blobs = new HashSet<string>();
        readonly HashSet<string> warnings = new HashSet<string>();
        readonly ZipArchive archive;
        Exporter(ZipArchive archive) { this.archive = archive; }

        [MenuItem("Tools/Unemo/Export Project...")]
        static void ExportProject() { Choose(false); }

        [MenuItem("Tools/Unemo/Export Selected Assets...")]
        static void ExportSelected() { Choose(true); }

        static void Choose(bool selected)
        {
            string[] paths = selected ? Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath).ToArray() : null;
            if (selected && paths.Length == 0) { EditorUtility.DisplayDialog("Unemo Export", "Select a scene, prefab or asset in the Project window.", "OK"); return; }
            string dest = EditorUtility.SaveFilePanel("Export saved assets to Unemo", "", Application.productName, "unemopkg");
            if (dest.Length != 0) Export(dest, paths);
        }

        public static void Batch()
        {
            var args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, "-unemoOutput");
            if (i < 0 || i + 1 >= args.Length) throw new ArgumentException("Supply -unemoOutput <package.unemopkg>");
            Export(args[i + 1], null);
        }

        public static void Export(string destination, string[] selected)
        {
            destination = Path.GetFullPath(destination);
            if (!destination.EndsWith(".unemopkg", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a .unemopkg output file.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Open(temp, FileMode.CreateNew))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    var writer = new Exporter(zip);
                    writer.Run(selected);
                }
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
                Debug.Log("Unemo export complete: " + destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        static string Id(Object obj)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long local) || local == 0)
                throw new InvalidDataException("Object has no persistent asset identity: " + obj.name);
            return guid + ":" + local.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        static string NodeId(GameObject obj) { return GlobalObjectId.GetGlobalObjectIdSlow(obj).ToString(); }
        internal static byte[] Json(object value) { return Encoding.UTF8.GetBytes(JsonUtility.ToJson(value)); }
        void Write(string path, byte[] bytes)
        {
            using (var output = archive.CreateEntry(path, System.IO.Compression.CompressionLevel.Fastest).Open())
                output.Write(bytes, 0, bytes.Length);
        }
        string Blob(byte[] bytes)
        {
            string key;
            using (var sha = SHA256.Create()) key = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            if (blobs.Add(key)) Write("blobs/" + key, bytes);
            return key;
        }
        void Run(string[] selection)
        {
            catalog.projectId = PlayerSettings.productGUID.ToString("N");
            catalog.projectName = Application.productName;
            catalog.unityVersion = Application.unityVersion;
            var paths = AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith("Assets/", StringComparison.Ordinal) && !AssetDatabase.IsValidFolder(p));
            if (selection != null)
                paths = paths.Where(p => selection.Any(s => p == s || p.StartsWith(s + "/", StringComparison.Ordinal)));
            foreach (var path in paths.OrderBy(p => p, StringComparer.Ordinal))
            {
                try
                {
                    if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) { SceneRecord(path); continue; }
                    var objects = AssetDatabase.LoadAllAssetsAtPath(path);
                    bool found = false;
                    foreach (var obj in objects)
                    {
                        if (obj == null || Kind(obj) == null) continue;
                        if (obj is GameObject && !AssetDatabase.IsMainAsset(obj)) continue;
                        found = true;
                        Reference(obj, null);
                    }
                    if (!found) warnings.Add(path + ": unsupported asset type");
                }
                catch (Exception e) { warnings.Add(path + ": " + e.Message); }
            }
            foreach (var scene in EditorBuildSettings.scenes)
                if (scene.enabled) catalog.buildScenes.Add(AssetDatabase.AssetPathToGUID(scene.path));
            catalog.assets = records.Values.OrderBy(r => r.id, StringComparer.Ordinal).ToList();
            catalog.warnings = warnings.OrderBy(w => w, StringComparer.Ordinal).ToList();
            if (catalog.assets.Count == 0) throw new InvalidDataException("No supported saved assets were exported.");
            Write("manifest.json", Json(catalog));
        }
        static string Kind(Object obj)
        {
            if (obj is GameObject) return "prefab";
            if (obj is Mesh) return "mesh";
            if (obj is Material) return "material";
            if (obj is Texture2D) return "texture";
            if (obj is Sprite) return "sprite";
            return null;
        }
        Record Add(string id, string kind, string name, string path)
        {
            var r = new Record { id = id, kind = kind, name = name, path = path };
            records.Add(id, r);
            return r;
        }
        static void Link(Record owner, string id)
        {
            if (owner != null && !string.IsNullOrEmpty(id) && owner.id != id && !owner.dependencies.Contains(id))
                owner.dependencies.Add(id);
        }
        string Reference(Object obj, Record owner)
        {
            if (!obj) return null;
            string id = null;
            try
            {
                id = Id(obj);
                if (!records.ContainsKey(id))
                {
                    string kind = Kind(obj);
                    if (kind == null) throw new NotSupportedException(obj.GetType().Name);
                    var r = Add(id, kind, obj.name, AssetDatabase.GetAssetPath(obj));
                    byte[] bytes;
                    if (obj is Mesh mesh) bytes = Geometry.Encode(mesh);
                    else if (obj is Texture2D texture)
                    {
                        r.colorSpace = texture.isDataSRGB ? "sRGB" : "linear";
                        bytes = TextureBytes(texture);
                    }
                    else if (obj is Material mat) bytes = Json(MaterialData(mat, r));
                    else if (obj is Sprite sprite)
                    {
                        if (sprite.packed && sprite.packingRotation != SpritePackingRotation.None)
                            throw new NotSupportedException("Rotated packed sprite");
                        var rect = sprite.packed ? sprite.textureRect : sprite.rect;
                        bytes = Json(new SpriteData { texture = Reference(sprite.texture, r), rect = rect,
                            pivot = sprite.pivot - (sprite.packed ? sprite.textureRectOffset : Vector2.zero), pixelsPerUnit = sprite.pixelsPerUnit });
                    }
                    else bytes = Json(Tree(new[] {(GameObject)obj}, r));
                    r.blob = Blob(bytes);
                }
                Link(owner, id);
                return id;
            }
            catch (Exception e)
            {
                if (id != null) records.Remove(id);
                if (owner != null) owner.approximate = true;
                warnings.Add(AssetDatabase.GetAssetPath(obj) + " / " + obj.name + ": " + e.Message);
                return null;
            }
        }
        void SceneRecord(string path)
        {
            string id = AssetDatabase.AssetPathToGUID(path);
            if (records.ContainsKey(id)) return;
            var scene = EditorSceneManager.OpenPreviewScene(path);
            try
            {
                var r = Add(id, "scene", scene.name, path);
                r.blob = Blob(Json(Tree(scene.GetRootGameObjects(), r)));
            }
            catch { records.Remove(id); throw; }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }
        Hierarchy Tree(IEnumerable<GameObject> roots, Record owner)
        {
            var hierarchy = new Hierarchy();
            foreach (var root in roots) Visit(root, "", hierarchy, owner);
            if (owner.kind == "prefab") prefabNodes[owner.id] = hierarchy.nodes.ToDictionary(n => n.id);
            var concrete = new List<Node>();
            for (int i = 0; i < hierarchy.nodes.Count; i++)
            {
                var n = hierarchy.nodes[i];
                if (n.unsupported.Count > 0) owner.approximate = true;
                if (string.IsNullOrEmpty(n.prefab) || !prefabNodes.TryGetValue(n.prefab, out var source) ||
                    !source.TryGetValue(n.prefabNode, out var original) || !n.CanInherit(original))
                {
                    concrete.Add(n);
                    continue;
                }
                bool replace = !(n.materials ?? Array.Empty<string>()).SequenceEqual(original.materials ?? Array.Empty<string>());
                hierarchy.instances.Add(new InstanceNode { ordinal = i, id = n.id, parent = n.parent, prefab = n.prefab,
                    prefabNode = n.prefabNode, name = n.name, position = n.position, rotation = n.rotation, scale = n.scale,
                    replaceMaterials = replace, materials = replace ? n.materials : null });
            }
            hierarchy.nodes = concrete;
            return hierarchy;
        }
        void Visit(GameObject go, string parent, Hierarchy hierarchy, Record owner)
        {
            var tr = go.transform;
            var n = new Node { id = NodeId(go), parent = parent, name = go.name, active = go.activeSelf,
                tag = go.tag, layer = go.layer, position = tr.localPosition, rotation = tr.localRotation, scale = tr.localScale };
            hierarchy.nodes.Add(n);
            var source = PrefabUtility.GetCorrespondingObjectFromSource(go);
            if (source)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(source));
                if (prefab && Id(prefab) != owner.id) { n.prefab = Reference(prefab, owner); n.prefabNode = NodeId(source); }
            }
            foreach (var c in go.GetComponents<Component>())
            {
                if (!c) { n.unsupported.Add("Missing script"); continue; }
                if (c is Transform || c is MeshFilter) continue;
                if (c is Renderer ren && !ren.enabled) continue;
                if (c is MeshRenderer || c is SkinnedMeshRenderer)
                {
                    var skinned = c as SkinnedMeshRenderer;
                    var filter = go.GetComponent<MeshFilter>();
                    var mesh = skinned ? skinned.sharedMesh : filter ? filter.sharedMesh : null;
                    n.mesh = Reference(mesh, owner);
                    n.materials = ((Renderer)c).sharedMaterials.Select(m => Reference(m, owner)).ToArray();
                    if (skinned) n.unsupported.Add("Skin deformation and animation");
                }
                else if (c is SpriteRenderer sprite)
                {
                    n.sprite = Reference(sprite.sprite, owner); n.spriteColor = sprite.color;
                    n.flipX = sprite.flipX; n.flipY = sprite.flipY; n.order = sprite.sortingOrder;
                }
                else if (c is Camera cam && cam.enabled)
                {
                    n.hasCamera = true; n.ortho = cam.orthographic; n.orthoSize = cam.orthographicSize;
                    n.fov = cam.fieldOfView; n.near = cam.nearClipPlane; n.far = cam.farClipPlane;
                }
                else if (c is Light light && light.enabled && (light.type == LightType.Directional || light.type == LightType.Point || light.type == LightType.Spot))
                {
                    n.light = light.type == LightType.Directional ? 0 : light.type == LightType.Point ? 1 : 2;
                    n.lightColor = light.color; n.intensity = light.intensity; n.range = light.range; n.angle = light.spotAngle;
                }
                else if (c.GetType().FullName == "Unity.Scenes.SubScene")
                {
                    var so = new SerializedObject(c);
                    var target = so.FindProperty("_SceneAsset")?.objectReferenceValue;
                    if (target)
                    {
                        string path = AssetDatabase.GetAssetPath(target);
                        SceneRecord(path);
                        n.subScene = AssetDatabase.AssetPathToGUID(path);
                        n.autoLoad = ((Behaviour)c).enabled && go.activeInHierarchy && (so.FindProperty("AutoLoadScene")?.boolValue ?? true);
                        Link(owner, n.subScene);
                    }
                }
                else if (!ReadGraphic(c, n, owner)) n.unsupported.Add(c.GetType().FullName);
            }
            foreach (Transform child in tr) Visit(child.gameObject, n.id, hierarchy, owner);
        }
        // Resolve basic screen-space layout at the authored CanvasScaler reference resolution.
        // Reading the typed serialized fields keeps UGUI and TMP optional package dependencies.
        static Rect ReferenceRect(RectTransform tr, out float screenHeight)
        {
            if (!(tr.parent is RectTransform parent))
            {
                var scaler = tr.GetComponents<Component>().FirstOrDefault(c => c && c.GetType().FullName == "UnityEngine.UI.CanvasScaler");
                Vector2 size = scaler ? new SerializedObject(scaler).FindProperty("m_ReferenceResolution").vector2Value : new Vector2(1280, 720);
                screenHeight = size.y;
                return new Rect(Vector2.zero, size);
            }
            var p = ReferenceRect(parent, out screenHeight);
            Vector2 low = p.min + Vector2.Scale(p.size, tr.anchorMin) + tr.anchoredPosition - Vector2.Scale(tr.sizeDelta, tr.pivot);
            Vector2 dimensions = Vector2.Scale(p.size, tr.anchorMax - tr.anchorMin) + tr.sizeDelta;
            return new Rect(low, Vector2.Max(Vector2.zero, dimensions));
        }
        bool ReadGraphic(Component component, Node node, Record owner)
        {
            string type = component.GetType().FullName;
            if (type != "UnityEngine.UI.Image" && type != "UnityEngine.UI.Text" && type != "TMPro.TextMeshProUGUI")
                return false;
            if (!((Behaviour)component).enabled) return true;
            if (!(component.transform is RectTransform tr)) return false;
            var fields = new SerializedObject(component);
            var rect = ReferenceRect(tr, out float screenHeight);
            bool tmp = type == "TMPro.TextMeshProUGUI";
            var data = new GraphicData { kind = type == "UnityEngine.UI.Image" ? "image" : "text",
                topLeft = new Vector2(rect.xMin, screenHeight - rect.yMax), size = rect.size,
                color = fields.FindProperty(tmp ? "m_fontColor" : "m_Color")?.colorValue ?? Color.white };
            if (data.kind == "image")
                data.sprite = Reference(fields.FindProperty("m_Sprite")?.objectReferenceValue, owner);
            else
            {
                data.text = fields.FindProperty(tmp ? "m_text" : "m_Text")?.stringValue ?? "";
                data.fontSize = tmp ? fields.FindProperty("m_fontSize")?.floatValue ?? 16 :
                    fields.FindProperty("m_FontData")?.FindPropertyRelative("m_FontSize")?.intValue ?? 16;
            }
            node.graphics.Add(data);
            return true;
        }
        Surface MaterialData(Material mat, Record owner)
        {
            string Prop(params string[] names) { return names.FirstOrDefault(mat.HasProperty); }
            float Number(float fallback, params string[] names)
            {
                string p = Prop(names); return p == null ? fallback : mat.GetFloat(p);
            }
            string Map(params string[] names)
            {
                foreach (string p in names) if (mat.HasProperty(p) && mat.GetTexture(p)) return Reference(mat.GetTexture(p), owner);
                return null;
            }
            var data = new Surface { shader = mat.shader ? mat.shader.name : "", metallic = Number(0, "metallicFactor", "_Metallic"),
                roughness = Number(1 - Number(.5f, "_Smoothness", "_Glossiness"), "roughnessFactor"),
                albedo = Map("baseColorTexture", "_BaseMap", "_BaseColorMap", "_MainTex"),
                normal = Map("normalTexture", "_BumpMap", "_NormalMap"), emissive = Map("emissiveTexture", "_EmissionMap", "_EmissiveColorMap"),
                metallicGloss = Map("_MetallicGlossMap"), metallicRoughness = Map("metallicRoughnessTexture"),
                occlusion = Map("occlusionTexture", "_OcclusionMap"), mask = Map("_MaskMap"),
                smoothnessScale = Number(1, "_GlossMapScale", "_Smoothness"), occlusionStrength = Number(1, "occlusionStrength", "_OcclusionStrength"),
                blend = Number(0, "_Surface", "_SurfaceType") > 0 || Number(0, "_Mode") >= 2,
                twoSided = Number(2, "_Cull", "_CullMode") == 0 || Number(0, "_DoubleSidedEnable") > 0 };
            if (mat.GetTag("RenderType", false) == "Transparent") data.blend = true;
            if (mat.GetTag("RenderType", false) == "TransparentCutout" || Number(0, "_AlphaClip", "_AlphaCutoffEnable") > 0 || Number(0, "_Mode") == 1)
                data.cutoff = Number(.5f, "alphaCutoff", "_Cutoff", "_AlphaCutoff");
            string color = Prop("baseColorFactor", "_BaseColor", "_Color"), emission = Prop("emissiveFactor", "_EmissionColor", "_EmissiveColor");
            if (color != null) data.color = mat.GetColor(color);
            if (emission != null) data.emission = mat.GetColor(emission);
            string uv = Prop("baseColorTexture", "_BaseMap", "_BaseColorMap", "_MainTex");
            if (uv != null) { data.tiling = mat.GetTextureScale(uv); data.offset = mat.GetTextureOffset(uv); }
            return data;
        }
        static byte[] TextureBytes(Texture2D texture)
        {
            if (texture.width <= 0 || texture.height <= 0)
                throw new NotSupportedException("Empty texture has no exportable pixels.");
            string path = AssetDatabase.GetAssetPath(texture);
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if ((ext == ".png" || ext == ".jpg" || ext == ".jpeg") && File.Exists(path) && AssetDatabase.IsMainAsset(texture))
            {
                var importer = AssetImporter.GetAtPath(path) as TextureImporter;
                if (importer != null)
                {
                    importer.GetSourceTextureWidthAndHeight(out int w, out int h);
                    if (w == texture.width && h == texture.height) return File.ReadAllBytes(path);
                }
            }
            var previous = RenderTexture.active;
            var target = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGB32,
                texture.isDataSRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
            var copy = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false, !texture.isDataSRGB);
            try
            {
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                copy.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
                copy.Apply();
                return copy.EncodeToPNG();
            }
            finally { RenderTexture.active = previous; RenderTexture.ReleaseTemporary(target); Object.DestroyImmediate(copy); }
        }
    }
}
