using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
        void MaterialFeatures(Material m, Record owner, JObject data)
        {
            var shader = m.shader;
            data["shader"] = Target(shader, owner); data["shaderName"] = shader.name;
            data["renderQueue"] = m.renderQueue; data["renderType"] = m.GetTag("RenderType", false);
            data["keywords"] = new JArray(m.shaderKeywords.OrderBy(k => k, StringComparer.Ordinal));
            data["passes"] = new JArray(Enumerable.Range(0, m.passCount).Select(i => {
                string pass = m.GetPassName(i);
                return new JObject { ["name"] = pass, ["enabled"] = m.GetShaderPassEnabled(pass) }; }));
            var properties = new JArray(); data["properties"] = properties;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                string name = shader.GetPropertyName(i);
                var type = shader.GetPropertyType(i);
                var property = new JObject { ["name"] = name, ["type"] = type.ToString(), ["flags"] = shader.GetPropertyFlags(i).ToString() };
                switch (type)
                {
                    case ShaderPropertyType.Color: property["value"] = V(m.GetColor(name)); break;
                    case ShaderPropertyType.Vector: property["value"] = V(m.GetVector(name)); break;
                    case ShaderPropertyType.Texture:
                        var t = m.GetTexture(name);
                        property["texture"] = Target(t, owner); property["tiling"] = V(m.GetTextureScale(name));
                        property["offset"] = V(m.GetTextureOffset(name));
                        if (t) { property["wrap"] = new JArray(t.wrapModeU.ToString(), t.wrapModeV.ToString(), t.wrapModeW.ToString());
                            property["filter"] = t.filterMode.ToString(); property["aniso"] = t.anisoLevel;
                            property["colorSpace"] = t.isDataSRGB ? "sRGB" : "linear"; }
                        break;
                    case ShaderPropertyType.Int: property["value"] = m.GetInteger(name); break;
                    default: property["value"] = m.GetFloat(name); break;
                }
                properties.Add(property);
            }
            string path = AssetDatabase.GetAssetPath(shader);
            bool eligible = shader.name == "Unlit/Color" || shader.name == "Unlit/Texture";
            if (path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase))
            {
                var source = Source(path);
                if (source != null) ShaderFile(source);
                eligible = staticUnlit.TryGetValue(path, out var canBake) && canBake;
            }
            if (eligible && m.renderQueue <= (int)RenderQueue.AlphaTest)
                BakeUnlit(m, data);
        }

        readonly Dictionary<string, bool> staticUnlit = new Dictionary<string, bool>();

        void BakeUnlit(Material material, JObject data)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Report(Identity(material), "bakedColor", "unsupported", "A graphics device is required to bake the static surface.");
                return;
            }
            var shader = material.shader;
            int pass = -1;
            var lightMode = new ShaderTagId("LightMode");
            for (int i = 0; i < material.passCount; i++)
            {
                var tag = shader.FindPassTagValue(i, lightMode).name;
                if (string.IsNullOrEmpty(tag) || tag == "SRPDefaultUnlit" || tag == "UniversalForward" || tag == "UniversalForwardOnly")
                { pass = i; break; }
            }
            if (pass < 0 || !shader.isSupported)
            {
                Report(Identity(material), "bakedColor", "unsupported", "The editor has no supported unlit forward pass.");
                return;
            }
            int width = 256, height = 256;
            foreach (string slot in material.GetTexturePropertyNames())
            {
                var texture = material.GetTexture(slot);
                if (texture) { width = Math.Max(width, texture.width); height = Math.Max(height, texture.height); }
            }
            width = Math.Min(2048, width); height = Math.Min(2048, height);
            var previous = RenderTexture.active;
            var target = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            bool priorSrgb = GL.sRGBWrite;
            var pixels = new Texture2D(width, height, TextureFormat.RGBA32, false);
            try
            {
                RenderTexture.active = target;
                GL.Clear(true, true, Color.clear);
                GL.sRGBWrite = QualitySettings.activeColorSpace == ColorSpace.Linear;
                var main = material.HasProperty("_MainTex") ? material.GetTexture("_MainTex") : null;
                Graphics.Blit(main, target, material, pass);
                pixels.ReadPixels(new Rect(0,0,width,height), 0, 0);
                byte[] png = pixels.EncodeToPNG();
                data["bakedColor"] = new JObject { ["width"] = width, ["height"] = height, ["colorSpace"] = "sRGB",
                    ["uvRange"] = new JArray(0,0,1,1), ["image"] = Buffer(png, "png", png.Length) };
                Report(Identity(material), "bakedColor", "baked", $"Static unlit UV0 color sampled at {width}x{height}.");
            }
            finally
            {
                GL.sRGBWrite = priorSrgb;
                RenderTexture.active = previous; RenderTexture.ReleaseTemporary(target);
                UnityEngine.Object.DestroyImmediate(pixels);
            }
        }

        static string PhysicalPath(string path)
        {
            if (path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
                if (package != null) return Path.Combine(package.resolvedPath, path.Substring(package.assetPath.Length + 1));
            }
            return path;
        }

        static readonly HashSet<string> GraphOperations = new HashSet<string> {
            "UV", "TilingAndOffset", "Time", "SampleTexture2D", "Texture2DAsset", "SamplerState",
            "Multiply", "Add", "Subtract", "Divide", "Lerp", "Step", "Smoothstep", "Saturate", "Clamp",
            "OneMinus", "Split", "Combine", "Swizzle", "Vector1", "Vector2", "Vector3", "Vector4",
            "Color", "Property", "Block", "CustomFunction"
        };

        IEnumerable<int> ExtractFile(Record owner)
        {
            string ext = Path.GetExtension(owner.path).ToLowerInvariant();
            if (ext == ".shadergraph" || ext == ".shadersubgraph" || ext == ".shader" || ext == ".hlsl" || ext == ".cginc" || ext == ".compute")
            {
                ShaderFile(owner);
                yield return 0;
            }
        }

        void ShaderFile(Record owner)
        {
            string ext = Path.GetExtension(owner.path).ToLowerInvariant();
            bool graph = ext == ".shadergraph" || ext == ".shadersubgraph";
            if (graph && staticUnlit.ContainsKey(owner.path)) return;
            if (graph) staticUnlit[owner.path] = false;
            var data = new JObject();
            string kind = graph ? "shaderGraph" : "shaderProgram";
            int diagnostics = catalog.diagnostics.Count;
            try
            {
                if (graph) ShaderGraph(owner, data);
                else ShaderProgram(owner, ext, data);
            }
            catch (Exception e) when (e is JsonException || e is IOException || e is NotSupportedException)
            { Report(owner.id, kind, "unsupported", e.Message); return; }
            var feature = new Feature { kind = kind, sourceId = owner.id };
            if (catalog.diagnostics.Count != diagnostics) feature.status = "approximate";
            owner.features.Add(feature);
            archive.FeaturePayload(feature, data);
        }

        void ShaderGraph(Record owner, JObject data)
        {
            // Current Shader Graph files are streams of JSON objects, each keyed by m_ObjectId.
            var objects = new JObject();
            var operations = new JArray();
            using (var input = File.OpenText(PhysicalPath(owner.path)))
            using (var reader = new JsonTextReader(input) { SupportMultipleContent = true, DateParseHandling = DateParseHandling.None })
            {
                while (reader.Read())
                {
                    if (reader.TokenType == JsonToken.Comment) continue;
                    var item = JObject.Load(reader);
                    string id = (string)item["m_ObjectId"], type = (string)item["m_Type"] ?? "";
                    if (string.IsNullOrEmpty(id))
                    {
                        if (!(item["m_SerializableNodes"] is JArray)) throw new NotSupportedException("Unrecognized Shader Graph representation.");
                        LegacyGraph(owner, item, data);
                        return;
                    }
                    objects.Add(id, item);
                    if (type.EndsWith(".GraphData", StringComparison.Ordinal)) data["root"] = id;
                    if (!type.EndsWith("Node", StringComparison.Ordinal)) continue;
                    string op = type.Split('.').Last();
                    op = op.Substring(0, op.Length - 4);
                    operations.Add(new JObject { ["id"] = id, ["operation"] = op, ["supported"] = GraphOperations.Contains(op) });
                    if (!GraphOperations.Contains(op))
                        Report(owner.id, id, "unsupported", op + " requires an engine shader operation or surface bake.");
                    if (op == "CustomFunction" && (string)item["m_FunctionSource"] is string guid)
                        owner.Link(Source(AssetDatabase.GUIDToAssetPath(guid))?.id);
                }
            }
            if (data["root"] == null) throw new NotSupportedException("No GraphData root.");
            data["objects"] = objects; data["operations"] = operations;
            // The root carries edges and vertex/fragment blocks; slots and sampler settings live in the object table.
            var vertex = objects[(string)data["root"]]?["m_VertexContext"]?["m_Blocks"] as JArray;
            var root = objects[(string)data["root"]];
            var vertexIds = new HashSet<string>((vertex ?? new JArray()).Select(b => (string)b["m_Id"]));
            bool vertexConnected = ((JArray)root["m_Edges"] ?? new JArray())
                .Any(edge => vertexIds.Contains((string)edge["m_InputSlot"]?["m_Node"]?["m_Id"]));
            if (vertexConnected)
                Report(owner.id, "vertexContext", "unsupported", "Connected vertex blocks require vertex-stage support.");
            data["requiresRuntime"] = vertexConnected || operations.Any(op => (string)op["operation"] == "Time" ||
                (string)op["operation"] == "CustomFunction" || !(bool)op["supported"]);
            staticUnlit[owner.path] = !(bool)data["requiresRuntime"] && objects.Properties().Any(p =>
                ((string)p.Value["m_Type"] ?? "").EndsWith("UnlitSubTarget", StringComparison.Ordinal)) &&
                objects.Properties().All(p => ((string)p.Value["m_Type"] ?? "").Split('.').Last() != "UVNode" ||
                    ((int?)p.Value["m_OutputChannel"] ?? 0) == 0);
        }

        void LegacyGraph(Record owner, JObject root, JObject data)
        {
            // Older subgraphs serialize typed nodes, edges and slots inside JSONnodeData strings.
            JToken Expand(JToken value)
            {
                if (value is JArray array) return new JArray(array.Select(Expand));
                if (!(value is JObject obj)) return value.DeepClone();
                if (obj["JSONnodeData"]?.Type == JTokenType.String)
                {
                    var inner = (JObject)Expand(JObject.Parse((string)obj["JSONnodeData"]));
                    inner["m_Type"] = (string)obj["typeInfo"]?["fullName"];
                    return inner;
                }
                return new JObject(obj.Properties().Select(p => new JProperty(p.Name, Expand(p.Value))));
            }
            var graph = (JObject)Expand(root);
            data["legacyGraph"] = graph;
            data["root"] = owner.id;
            var operations = new JArray();
            foreach (var node in graph["m_SerializableNodes"])
            {
                string type = (string)node["m_Type"] ?? "";
                string op = type.Split('.').Last();
                if (op.EndsWith("Node", StringComparison.Ordinal)) op = op.Substring(0, op.Length - 4);
                string id = (string)node["m_GuidSerialized"];
                bool known = GraphOperations.Contains(op) || op == "SubGraphOutput";
                operations.Add(new JObject { ["id"] = id, ["operation"] = op, ["supported"] = known });
                if (!known) Report(owner.id, id, "unsupported", op + " requires an engine shader operation.");
            }
            data["operations"] = operations;
            data["requiresRuntime"] = operations.Any(op => !(bool)op["supported"] || (string)op["operation"] == "Time" ||
                (string)op["operation"] == "CustomFunction");
        }

        void ShaderProgram(Record owner, string extension, JObject data)
        {
            string program = File.ReadAllText(PhysicalPath(owner.path));
            string[] Matches(string expression) => Regex.Matches(program, expression, RegexOptions.Multiline)
                .Cast<Match>().Select(m => m.Groups[1].Value.Trim()).Distinct().ToArray();
            var includes = Matches(@"^\s*#\s*include(?:_with_pragmas)?\s*[""<]([^"">]+)");
            data["source"] = owner.id; data["includes"] = new JArray(includes);
            data["pragmas"] = new JArray(Matches(@"^\s*#\s*pragma\s+([^\r\n]+)"));
            data["signatures"] = new JArray(Matches(@"^\s*((?:void|(?:half|float|int|uint|bool)[1-4]?(?:x[1-4])?)\s+\w+\s*\([^(){};]*\))\s*(?::\s*\w+\s*)?\{"));
            data["renderState"] = new JArray(Matches(@"(?i)^\s*((?:Blend|Cull|ZWrite|ZTest|ColorMask|BlendOp)\s+[^\r\n{}]+)"));
            foreach (string inc in includes)
                if (inc.StartsWith("Packages/com.unity.", StringComparison.Ordinal) ||
                    (!Path.IsPathRooted(inc) && File.Exists(Path.Combine(EditorApplication.applicationContentsPath, "CGIncludes", inc))))
                    Report(owner.id, "include", "unsupported", inc + " requires Unity shader libraries.");
            if (Regex.IsMatch(program, @"(?:_Camera\w*Texture|GrabPass|SceneColor|SceneDepth)"))
                Report(owner.id, "cameraTexture", "unsupported", "Requires access to scene buffers.");
            if (Regex.Matches(program, @"\b(?:Pass\s*\{|UsePass\b)", RegexOptions.IgnoreCase).Count > 1)
                Report(owner.id, "passes", "unsupported", "Additional render passes require an engine implementation.");
            if (extension == ".compute") Report(owner.id, "compute", "unsupported", "Compute dispatch requires an engine implementation.");
        }
    }
}
