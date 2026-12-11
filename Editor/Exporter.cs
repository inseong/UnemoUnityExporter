using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
        readonly Catalog catalog = new Catalog();
        readonly Dictionary<string, Record> records = new Dictionary<string, Record>();
        readonly HashSet<string> warnings = new HashSet<string>();
        readonly Dictionary<string, Record> sources = new Dictionary<string, Record>(StringComparer.Ordinal);
        readonly Queue<(string path, Record record)> files = new Queue<(string, Record)>();
        readonly Queue<Record> scenes = new Queue<Record>();
        readonly Queue<(Record record, GameObject prefab)> trees = new Queue<(Record, GameObject)>();
        readonly PackageArchive archive;
        readonly bool withScripts;
        readonly bool bakeParticles;
        internal string CurrentPath { get; private set; }
        internal int FileCount => sources.Count;
        internal Catalog Catalog => catalog;

        internal Exporter(PackageArchive archive, bool withScripts, bool bakeParticles)
        {
            this.archive = archive;
            this.withScripts = withScripts;
            this.bakeParticles = bakeParticles;
            catalog.includesScriptSources = withScripts;
        }

        [MenuItem("Tools/Unemo/Export Project...")]
        static void ExportProject() { Choose(false); }

        [MenuItem("Tools/Unemo/Export Selected Assets...")]
        static void ExportSelected() { Choose(true); }

        static void Choose(bool selected)
        {
            if (ExportJob.Running) { Debug.LogWarning("An Unemo export is already running."); return; }
            string[] guids = selected ? Selection.assetGUIDs : null;
            if (selected && guids.Length == 0) { EditorUtility.DisplayDialog("Unemo Export", "Select files or folders under Assets.", "OK"); return; }
            int choice = EditorUtility.DisplayDialogComplex("Unemo Export", "Include C# source files for porting in Unemo?",
                "Include C# source", "Cancel", "Omit C# source");
            if (choice == 1) return;
            string dest = EditorUtility.SaveFilePanel("Export saved assets to Unemo", "", Application.productName, "unemopkg");
            if (dest.Length != 0) ExportJob.Start(dest, guids?.Select(AssetDatabase.GUIDToAssetPath), choice == 0);
        }

        public static void Batch()
        {
            var args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, "-unemoOutput");
            if (i < 0 || i + 1 >= args.Length) throw new ArgumentException("Supply -unemoOutput <package.unemopkg>");
            Export(args[i + 1], null, !args.Contains("-unemoNoScriptSources"), args.Contains("-unemoBakeParticles"));
        }

        public static bool IsExporting => ExportJob.Running;
        // Returns the Unity Progress ID for status and cancellation.
        public static int StartExport(string destination, string[] selected, bool includeScriptSources)
            => ExportJob.Start(destination, selected, includeScriptSources);
        public static int StartExport(string destination, string[] selected, bool includeScriptSources, bool bakeParticles)
            => ExportJob.Start(destination, selected, includeScriptSources, bakeParticles);

        // Keep the synchronous API for batch callers that consume the file on return.
        public static void Export(string destination, string[] selected) => Export(destination, selected, true);
        public static void Export(string destination, string[] selected, bool includeScriptSources)
            => ExportJob.RunBlocking(destination, selected, includeScriptSources);
        public static void Export(string destination, string[] selected, bool includeScriptSources, bool bakeParticles)
            => ExportJob.RunBlocking(destination, selected, includeScriptSources, bakeParticles);

        static string Id(Object obj)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long local) || local == 0)
                throw new InvalidDataException("Object has no persistent asset identity: " + obj.name);
            return guid + ":" + local.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        static string NodeId(GameObject obj) { return GlobalObjectId.GetGlobalObjectIdSlow(obj).ToString(); }
        internal static byte[] Json(object value) { return Encoding.UTF8.GetBytes(JsonUtility.ToJson(value)); }
        // Only folders need a hierarchy walk. Individual file selections are O(selection).
        IEnumerable<string> RootPaths(IEnumerable<string> selected)
        {
            var folders = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in selected ?? new[] { "Assets" })
            {
                if (string.IsNullOrEmpty(path) || (path != "Assets" && !path.StartsWith("Assets/", StringComparison.Ordinal))) yield return null;
                else if (AssetDatabase.IsValidFolder(path)) { folders.Enqueue(path); yield return null; }
                else yield return path;
            }
            while (folders.Count != 0)
            {
                string folder = folders.Dequeue();
                if (!visited.Add(folder)) { yield return null; continue; }
                foreach (string child in AssetDatabase.GetSubFolders(folder)) { folders.Enqueue(child); yield return null; }
                // Enumerate lazily. AssetPathToGUID below accepts only imported Unity assets.
                foreach (var file in Directory.EnumerateFiles(folder))
                    yield return file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ? null : file.Replace(Path.DirectorySeparatorChar, '/');
                yield return null;
            }
        }

        internal IEnumerable<int> Collect(IEnumerable<string> selected)
        {
            List<string> uiResources = null;
            catalog.projectId = PlayerSettings.productGUID.ToString("N");
            catalog.projectName = Application.productName;
            catalog.unityVersion = Application.unityVersion;
            ProjectFeatures();
            foreach (string path in RootPaths(selected))
            {
                Source(path);
                yield return 0;
            }
            while (files.Count > 0 || trees.Count > 0 || scenes.Count > 0)
            {
                if (trees.Count > 0 || files.Count == 0)
                {
                    if (trees.Count == 0) trees.Enqueue((scenes.Dequeue(), null));
                    foreach (var step in CaptureTree()) yield return step;
#if UNEMO_DIRECTOR
                    foreach (var step in BakeCameras()) yield return step;
#endif
                    continue;
                }
                var (path, record) = files.Dequeue();
                CurrentPath = path;
                if (withScripts && path.StartsWith("Assets/", StringComparison.Ordinal) &&
                    path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !path.Contains("/Editor/") &&
                    File.ReadAllText(path).Contains("Resources"))
                {
                    if (uiResources == null)
                    {
                        uiResources = new List<string>();
                        var folders = AssetDatabase.FindAssets("Resources t:DefaultAsset", new[] { "Assets" })
                            .Select(AssetDatabase.GUIDToAssetPath).Where(p => p.EndsWith("/Resources", StringComparison.Ordinal) &&
                                AssetDatabase.IsValidFolder(p) && !p.Contains("/Editor/"));
                        foreach (var assetPath in RootPaths(folders))
                        {
                            if (assetPath != null && !assetPath.Contains("/Editor/"))
                            {
                                var type = AssetDatabase.GetMainAssetTypeAtPath(assetPath);
                                if (assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || type == typeof(Font) ||
                                    type?.FullName == "TMPro.TMP_FontAsset" || type?.FullName == "UnityEngine.TextCore.Text.FontAsset" ||
                                    type == typeof(Texture2D))
                                {
                                    var resource = Source(assetPath);
                                    if (resource != null) uiResources.Add(resource.id);
                                }
                            }
                            yield return 0;
                        }
                    }
                    foreach (var resource in uiResources) record.Link(resource);
                }
                if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    SceneRecord(path);
                    record.Link(AssetDatabase.AssetPathToGUID(path));
                }
                else if (MayContainVisuals(AssetDatabase.GetMainAssetTypeAtPath(path)) || HasFeatureAssets(path))
                {
                    foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(path))
                    {
                        if (obj && Kind(obj) != null && (!(obj is GameObject) || AssetDatabase.IsMainAsset(obj)))
                            Reference(obj, record);
                        if (obj && !(obj is GameObject) && !(obj is Component))
                            foreach (var step in ExtractAsset(obj, record)) yield return step;
                        yield return 0;
                    }
                }
                foreach (var step in ExtractFile(record)) yield return step;
                foreach (var dependency in AssetDatabase.GetDependencies(path, false))
                {
                    record.Link(Source(dependency)?.id);
                    yield return 0;
                }
                archive.Source(record, Path.GetFullPath(PhysicalPath(path)));
                yield return 0;
            }
            foreach (var scene in EditorBuildSettings.scenes)
            {
                if (scene.enabled) catalog.buildScenes.Add(AssetDatabase.AssetPathToGUID(scene.path));
                yield return 0;
            }
            if (records.Count == 0) throw new InvalidDataException("No exportable assets in the selection.");
#if UNEMO_ANIMATION
            foreach (var clip in humanoidClips.Except(bakedHumanoids))
                Report(clip, "bakedPose", "unsupported", "Select a scene or prefab with this clip and its target humanoid Animator.");
#endif
            catalog.warnings.AddRange(warnings);
        }

        static bool MayContainVisuals(Type type) => type != null && (typeof(GameObject).IsAssignableFrom(type)
            || typeof(Material).IsAssignableFrom(type) || typeof(Texture2D).IsAssignableFrom(type)
            || typeof(Mesh).IsAssignableFrom(type) || typeof(Sprite).IsAssignableFrom(type)
            || typeof(ScriptableObject).IsAssignableFrom(type));

        Record Source(string path)
        {
            if (string.IsNullOrEmpty(path) || !(path.StartsWith("Assets/", StringComparison.Ordinal)
                || path.StartsWith("Packages/", StringComparison.Ordinal))) return null;
            if (sources.TryGetValue(path, out var existing)) return existing;
            var ext = Path.GetExtension(path);
            bool script = ext.Equals(".cs", StringComparison.OrdinalIgnoreCase);
            if ((!withScripts && script) || ext.Equals(".unemopkg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) || AssetDatabase.IsValidFolder(path)) return null;
            string guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (string.IsNullOrEmpty(guid)) return null;
            if (records.TryGetValue("source:" + guid, out existing)) return existing;
            var record = Add("source:" + guid, script ? "script" : "source", Path.GetFileName(path), path);
            sources.Add(path, record); // Mark before expanding direct dependencies, including cycles.
            files.Enqueue((path, record));
            return record;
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
            catalog.assets.Add(r);
            return r;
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
                    r.Link(Source(r.path)?.id);
                    if (obj is Mesh mesh) archive.Mesh(r, Geometry.Capture(mesh));
                    else if (obj is Texture2D texture)
                    {
                        r.colorSpace = texture.isDataSRGB ? "sRGB" : "linear";
                        TexturePayload(r, texture);
                    }
                    else if (obj is Material mat) archive.Payload(r, Json(MaterialData(mat, r)));
                    else if (obj is Sprite sprite)
                    {
                        if (sprite.packed && sprite.packingRotation != SpritePackingRotation.None)
                            throw new NotSupportedException("Rotated packed sprite");
                        var rect = sprite.packed ? sprite.textureRect : sprite.rect;
                        archive.Payload(r, Json(new SpriteData { texture = Reference(sprite.texture, r), rect = rect,
                            pivot = sprite.pivot - (sprite.packed ? sprite.textureRectOffset : Vector2.zero),
                            border = sprite.border, pixelsPerUnit = sprite.pixelsPerUnit }));
                    }
                    else
                    {
                        trees.Enqueue((r, (GameObject)obj));
                        owner?.Link(id);
                        return id;
                    }
                }
                owner?.Link(id);
                return id;
            }
            catch (Exception e)
            {
                if (id != null && records.TryGetValue(id, out var failed)) { records.Remove(id); catalog.assets.Remove(failed); }
                if (owner != null) owner.approximate = true;
                warnings.Add(AssetDatabase.GetAssetPath(obj) + " / " + obj.name + ": " + e.Message);
                return null;
            }
        }
        void SceneRecord(string path)
        {
            string id = AssetDatabase.AssetPathToGUID(path);
            if (records.ContainsKey(id)) return;
            var r = Add(id, "scene", Path.GetFileNameWithoutExtension(path), path);
            r.Link(Source(path)?.id);
            scenes.Enqueue(r);
        }

        IEnumerable<int> CaptureTree()
        {
            var (owner, prefab) = trees.Dequeue();
            CurrentPath = owner.path;
            UnityEngine.SceneManagement.Scene scene = default;
            try
            {
                var pending = new Stack<(GameObject go, string parent)>();
                if (owner.kind == "scene")
                {
                    scene = EditorSceneManager.OpenPreviewScene(owner.path);
                    var roots = scene.GetRootGameObjects();
                    for (int i = roots.Length - 1; i >= 0; i--)
                    {
                        pending.Push((roots[i], ""));
                        yield return 0;
                    }
                }
                else pending.Push((prefab, ""));
                var hierarchy = new Hierarchy();
                var identities = new Newtonsoft.Json.Linq.JArray();
                while (pending.Count > 0)
                {
                    var (go, parent) = pending.Pop();
                    var node = NewNode(go, parent, owner);
                    hierarchy.nodes.Add(node);
                    var components = go.GetComponents<Component>();
                    identities.Add(new Newtonsoft.Json.Linq.JObject { ["node"] = node.id, ["object"] = Identity(go),
                        ["components"] = new Newtonsoft.Json.Linq.JArray(components.Where(c => c).Select(c =>
                            new Newtonsoft.Json.Linq.JObject { ["id"] = Identity(c), ["type"] = c.GetType().FullName })) });
                    foreach (var component in components)
                    {
                        foreach (var step in ReadComponent(component, go, node, owner)) yield return step;
                        if (component is MonoBehaviour behaviour)
                            foreach (var step in CaptureScript(behaviour, node, owner)) yield return step;
                        yield return 0;
                    }
                    if (node.unsupported.Count != 0) owner.approximate = true;
                    for (int i = go.transform.childCount - 1; i >= 0; i--)
                    {
                        pending.Push((go.transform.GetChild(i).gameObject, node.id));
                        yield return 0;
                    }
                }
                var index = new Feature { sourceId = owner.id, kind = "objectBindings" };
                owner.features.Add(index);
                archive.FeaturePayload(index, new Newtonsoft.Json.Linq.JObject { ["nodes"] = identities });
                archive.HierarchyPayload(owner, hierarchy);
            }
            finally { if (scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene); }
            yield return 0;
        }

        Node NewNode(GameObject go, string parent, Record owner)
        {
            var tr = go.transform;
            var n = new Node { id = NodeId(go), parent = parent, name = go.name, active = go.activeSelf,
                tag = go.tag, layer = go.layer, position = tr.localPosition, rotation = tr.localRotation, scale = tr.localScale };
            var source = PrefabUtility.GetCorrespondingObjectFromSource(go);
            if (source)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(source));
                if (prefab && Id(prefab) != owner.id) { n.prefab = Reference(prefab, owner); n.prefabNode = NodeId(source); }
            }
            return n;
        }

        IEnumerable<int> ReadComponent(Component c, GameObject go, Node n, Record owner)
        {
            if (!c) { n.unsupported.Add("Missing script"); yield break; }
            bool captured = false;
            foreach (var step in ExtractComponent(c, n, owner, () => captured = true)) yield return step;
            if (c is Transform || c is MeshFilter) yield break;
            if (c is Renderer ren && !ren.enabled) yield break;
            if (c is MeshRenderer || c is SkinnedMeshRenderer)
            {
                var skinned = c as SkinnedMeshRenderer;
                var filter = go.GetComponent<MeshFilter>();
                var mesh = skinned ? skinned.sharedMesh : filter ? filter.sharedMesh : null;
                n.mesh = Reference(mesh, owner);
                var materials = ((Renderer)c).sharedMaterials;
                n.materials = new string[materials.Length];
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    n.materials[slot] = Reference(materials[slot], owner);
                    yield return 0;
                }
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
                    owner.Link(n.subScene);
                }
            }
            else if (!ReadGraphic(c, n, owner) && !captured)
            {
                n.unsupported.Add(c.GetType().FullName);
                Report(Identity(c), "component", "unsupported", c.GetType().FullName + " requires an engine mapping.");
            }
        }
        IEnumerable<int> CaptureScript(MonoBehaviour behaviour, Node node, Record owner)
        {
            var script = MonoScript.FromMonoBehaviour(behaviour);
            var type = behaviour.GetType();
            var binding = new ScriptBinding { id = GlobalObjectId.GetGlobalObjectIdSlow(behaviour).ToString(),
                type = type.FullName, assembly = type.Assembly.GetName().Name, enabled = behaviour.enabled,
                serialized = EditorJsonUtility.ToJson(behaviour) };
            if (script && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(script, out string guid, out long local))
            {
                binding.scriptGuid = guid;
                binding.scriptFileId = local.ToString(System.Globalization.CultureInfo.InvariantCulture);
                owner.Link(Source(AssetDatabase.GetAssetPath(script))?.id);
            }
            node.scripts.Add(binding);
            using (var serialized = new SerializedObject(behaviour))
            using (var prop = serialized.GetIterator())
            {
                var visited = new HashSet<long>();
                bool descend = true;
                while (prop.Next(descend))
                {
                    descend = prop.propertyType == SerializedPropertyType.Generic ||
                        (prop.propertyType == SerializedPropertyType.ManagedReference && visited.Add(prop.managedReferenceId));
                    if (prop.propertyType == SerializedPropertyType.ObjectReference)
                    {
                        var target = prop.objectReferenceValue;
                        var field = new FieldReference { field = prop.propertyPath };
                        if (target)
                        {
                            field.globalId = GlobalObjectId.GetGlobalObjectIdSlow(target).ToString();
                            var targetNode = target is Component c ? c.gameObject : target as GameObject;
                            if (targetNode) field.nodeId = NodeId(targetNode);
                            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string assetGuid, out long fileId))
                            {
                                field.assetGuid = assetGuid;
                                field.fileId = fileId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                                owner.Link(Source(AssetDatabase.GetAssetPath(target))?.id);
                            }
                        }
                        binding.references.Add(field);
                    }
                    yield return 0;
                }
            }
        }

        // Iterative layout also accommodates deeply nested Canvases.
        static Rect ReferenceRect(RectTransform tr, out float screenHeight)
        {
            var children = new Stack<RectTransform>();
            while (tr.parent is RectTransform parent) { children.Push(tr); tr = parent; }
            var scaler = tr.GetComponents<Component>().FirstOrDefault(c => c && c.GetType().FullName == "UnityEngine.UI.CanvasScaler");
            Vector2 size = new Vector2(1280, 720);
            if (scaler)
                using (var fields = new SerializedObject(scaler))
                    size = fields.FindProperty("m_ReferenceResolution").vector2Value;
            screenHeight = size.y;
            var rect = new Rect(Vector2.zero, size);
            while (children.Count != 0)
            {
                var child = children.Pop();
                Vector2 low = rect.min + Vector2.Scale(rect.size, child.anchorMin) + child.anchoredPosition - Vector2.Scale(child.sizeDelta, child.pivot);
                Vector2 dimensions = Vector2.Scale(rect.size, child.anchorMax - child.anchorMin) + child.sizeDelta;
                rect = new Rect(low, Vector2.Max(Vector2.zero, dimensions));
            }
            return rect;
        }
        bool ReadGraphic(Component component, Node node, Record owner)
        {
            string type = component.GetType().FullName;
            bool raw = type == "UnityEngine.UI.RawImage";
            if (!raw && type != "UnityEngine.UI.Image" && type != "UnityEngine.UI.Text" && type != "TMPro.TextMeshProUGUI")
                return false;
            if (!((Behaviour)component).enabled) return true;
            if (!(component.transform is RectTransform tr)) return false;
            var fields = new SerializedObject(component);
            var rect = ReferenceRect(tr, out float screenHeight);
            bool tmp = type == "TMPro.TextMeshProUGUI";
            var data = new GraphicData { kind = raw ? "rawImage" : type == "UnityEngine.UI.Image" ? "image" : "text",
                topLeft = new Vector2(rect.xMin, screenHeight - rect.yMax), size = rect.size,
                color = fields.FindProperty(tmp ? "m_fontColor" : "m_Color")?.colorValue ?? Color.white };
            if (raw) data.texture = Reference(fields.FindProperty("m_Texture")?.objectReferenceValue, owner);
            else if (data.kind == "image")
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
        void TexturePayload(Record record, Texture2D texture)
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
                    if (w == texture.width && h == texture.height) { archive.FilePayload(record, Path.GetFullPath(path)); return; }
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
                archive.Pixels(record, copy.GetRawTextureData<byte>().ToArray(), copy.graphicsFormat,
                    (uint)copy.width, (uint)copy.height);
            }
            finally { RenderTexture.active = previous; RenderTexture.ReleaseTemporary(target); Object.DestroyImmediate(copy); }
        }
    }
}
