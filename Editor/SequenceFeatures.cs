#if UNEMO_DIRECTOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Playables;
using Object = UnityEngine.Object;

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
        static IEnumerable<object> Items(object target, string method)
        {
            var api = target?.GetType().GetMethod(method, Type.EmptyTypes);
            if (api?.Invoke(target, null) is IEnumerable list)
                foreach (var item in list) yield return item;
        }

        IEnumerable<int> Timeline(Object asset, PlayableDirector director, Record owner, JObject data)
        {
            var tracks = new JArray(); data["tracks"] = tracks;
            var pending = new Stack<object>(Items(asset, "GetRootTracks").Reverse());
            while (pending.Count > 0)
            {
                var track = (Object)pending.Pop();
                var clips = new JArray(); var markers = new JArray();
                var target = director ? director.GetGenericBinding(track) : null;
                tracks.Add(new JObject { ["id"] = Target(track, owner), ["name"] = track.name,
                    ["type"] = track.GetType().FullName, ["muted"] = (bool?)Member(track, "mutedInHierarchy"),
                    ["parent"] = Target(Member(track, "parent") as Object, owner),
                    ["target"] = Target(target, owner), ["clips"] = clips, ["markers"] = markers });
                foreach (var clip in Items(track, "GetClips"))
                {
                    var playable = Member(clip, "asset") as Object;
                    var entry = new JObject { ["asset"] = Target(playable, owner), ["name"] = (string)Member(clip, "displayName") };
                    foreach (string key in new[] { "start", "end", "clipIn", "timeScale", "duration", "blendInDuration",
                        "blendOutDuration", "easeInDuration", "easeOutDuration", "preExtrapolationMode", "postExtrapolationMode" })
                    {
                        object v = Member(clip, key);
                        if (v != null) entry[key] = v.GetType().IsEnum ? new JValue(v.ToString()) : new JValue(v);
                    }
                    if (Member(clip, "mixInCurve") is AnimationCurve cin) entry["mixIn"] = Curve(cin);
                    if (Member(clip, "mixOutCurve") is AnimationCurve cout) entry["mixOut"] = Curve(cout);
                    entry["media"] = Target(Member(playable, "clip") as Object, owner);
                    var exposed = Member(playable, "VirtualCamera");
                    if (director && exposed != null)
                        entry["camera"] = Target(exposed.GetType().GetMethod("Resolve")?.Invoke(exposed, new object[] { director }) as Object, owner);
                    clips.Add(entry); yield return 0;
                }
                foreach (var marker in Items(track, "GetMarkers"))
                    markers.Add(new JObject { ["id"] = Target(marker as Object, owner), ["type"] = marker.GetType().FullName,
                        ["time"] = (double?)Member(marker, "time"), ["signal"] = Target(Member(marker, "asset") as Object, owner) });
                foreach (var child in Items(track, "GetChildTracks").Reverse()) pending.Push(child);
                yield return 0;
            }
        }

        sealed class CameraBake
        {
            public Record owner;
            public string source, node;
            public int[] hierarchy;
            public int component;
            public string[] cameras;
            public double[] boundaries;
        }
        readonly Queue<CameraBake> cameraBakes = new Queue<CameraBake>();

        IEnumerable<int> Director(PlayableDirector director, Record owner, JObject data)
        {
            var asset = director.playableAsset;
            data["asset"] = Target(asset, owner); data["initialTime"] = director.initialTime;
            data["wrap"] = director.extrapolationMode.ToString(); data["clock"] = director.timeUpdateMode.ToString();
            if (!asset) yield break;
            data["duration"] = director.duration;
            data["bindings"] = new JArray(asset.outputs.Select(b => new JObject { ["stream"] = b.streamName,
                ["key"] = Target(b.sourceObject, owner), ["target"] = Target(director.GetGenericBinding(b.sourceObject), owner) }));
            foreach (var step in Timeline(asset, director, owner, data)) yield return step;
            var cameras = BoundCameras(director).Select(Identity).ToArray();
            if (cameras.Length == 0) yield break;
            var path = new Stack<int>();
            for (var t = director.transform; t; t = t.parent) path.Push(t.GetSiblingIndex());
            // Root prefab siblings have no meaning outside this prefab.
            var indices = path.ToArray();
            if (owner.kind == "prefab") indices[0] = 0;
            cameraBakes.Enqueue(new CameraBake { owner = owner, source = Identity(director), node = NodeId(director.gameObject),
                hierarchy = indices, cameras = cameras, component = Array.IndexOf(director.GetComponents<PlayableDirector>(), director),
                boundaries = data["tracks"].SelectMany(t => (JArray)t["clips"]).SelectMany(c =>
                    new[] { (double)c["start"], (double)c["end"] }).Distinct().OrderBy(t => t).ToArray() });
        }

        static IEnumerable<Camera> BoundCameras(PlayableDirector director)
        {
            return director.playableAsset.outputs.Select(b => director.GetGenericBinding(b.sourceObject))
                .Select(o => o is Component c ? c.gameObject : o as GameObject)
                .Where(go => go).Select(go => go.GetComponent<Camera>()).Where(c => c).Distinct();
        }

        IEnumerable<int> BakeCameras()
        {
            while (cameraBakes.Count != 0)
            {
                var request = cameraBakes.Dequeue();
                // Reopen a private copy per director after collecting the original hierarchy.
                // Evaluation can move objects, change active state and invoke animation tracks.
                var scene = default(UnityEngine.SceneManagement.Scene);
                GameObject prefab = null;
                try
                {
                    if (request.owner.kind == "scene") scene = EditorSceneManager.OpenPreviewScene(request.owner.path);
                    else { prefab = PrefabUtility.LoadPrefabContents(request.owner.path); scene = prefab.scene; }
                    var roots = scene.GetRootGameObjects();
                    var tr = roots[request.hierarchy[0]].transform;
                    foreach (int index in request.hierarchy.Skip(1)) tr = tr.GetChild(index);
                    var director = tr.GetComponents<PlayableDirector>()[request.component];
                    var data = new JObject { ["space"] = "world", ["blendApplied"] = true, ["sampleRate"] = 60 };
                    using (var samples = CameraSamples(director, request, data).GetEnumerator())
                    {
                        while (true)
                        {
                            bool next;
                            try { next = samples.MoveNext(); }
                            catch (Exception e) when (!(e is OutOfMemoryException || e is OperationCanceledException))
                            { Report(request.source, "cameraSamples", "unsupported", e.GetBaseException().Message); break; }
                            if (next) yield return 0;
                            else
                            {
                                var feature = new Feature { kind = "cameraSamples", status = "baked", sourceId = request.source, nodeId = request.node };
                                request.owner.features.Add(feature); archive.FeaturePayload(feature, data);
                                Report(request.source, "cameraSamples", "baked", "Final bound camera after director evaluation.");
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    if (prefab) PrefabUtility.UnloadPrefabContents(prefab);
                    else if (scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene);
                }
            }
        }

        IEnumerable<int> CameraSamples(PlayableDirector director, CameraBake request, JObject data)
        {
            double duration = director.duration;
            if (duration < 0 || double.IsNaN(duration) || double.IsInfinity(duration) || duration * 60 >= int.MaxValue)
                throw new NotSupportedException("A finite sequence duration is required.");
            var cameras = BoundCameras(director).ToArray();
            if (cameras.Length != request.cameras.Length) throw new NotSupportedException("Camera bindings changed while opening the preview copy.");
            var outputs = new JArray();
            data["outputs"] = outputs;
            var blocks = new JArray[cameras.Length];
            var brain = new Component[cameras.Length];
            var manual = new MethodInfo[cameras.Length];
            for (int i = 0; i < cameras.Length; i++)
            {
                var camera = cameras[i];
                brain[i] = camera.GetComponents<Component>().FirstOrDefault(c => c && c.GetType().Name == "CinemachineBrain");
                if (brain[i])
                {
                    var type = brain[i].GetType();
                    var mode = type.GetField("UpdateMethod") ?? type.GetField("m_UpdateMethod");
                    if (mode != null && mode.FieldType.IsEnum && Enum.IsDefined(mode.FieldType, "ManualUpdate"))
                        mode.SetValue(brain[i], Enum.Parse(mode.FieldType, "ManualUpdate"));
                    manual[i] = type.GetMethod("ManualUpdate", new[] { typeof(int), typeof(float) }) ??
                        type.GetMethod("ManualUpdate", Type.EmptyTypes);
                    if (manual[i]?.GetParameters().Length != 2)
                        Report(request.source, "brainClock", "approximate", "This brain has no explicit frame/delta sampling API.");
                }
                blocks[i] = new JArray();
                outputs.Add(new JObject { ["camera"] = request.cameras[i], ["chunks"] = blocks[i] });
            }
            var limits = new SortedSet<double> { 0, duration };
            // Timeline's playable duration may finish one discrete tick before the last clip end.
            foreach (double edge in request.boundaries.Where(t => t > 0 && t <= duration + 1e-9))
            {
                limits.Add(Math.Max(0, edge - 0.000001)); limits.Add(Math.Min(edge, duration));
            }
            data["boundaries"] = new JArray(request.boundaries);
            var extra = new Queue<double>(limits);
            var times = new List<double>(64);
            var frames = cameras.Select(c => new List<float>(64 * 12)).ToArray();
            double previous = 0;
            int regular = 0, index = 0;
            while (extra.Count > 0 || regular / 60.0 <= duration)
            {
                double grid = regular / 60.0;
                double t = extra.Count > 0 ? Math.Min(extra.Peek(), grid) : grid;
                if (grid == t) regular++;
                if (extra.Count > 0 && extra.Peek() == t) extra.Dequeue();
                director.time = t; director.Evaluate(); times.Add(t);
                for (int i = 0; i < cameras.Length; i++)
                {
                    if (manual[i] != null) manual[i].Invoke(brain[i], manual[i].GetParameters().Length == 2
                        ? new object[] { index, index == 0 ? -1f : (float)(t - previous) } : null);
                    var c = cameras[i]; var p = c.transform.position; var q = c.transform.rotation;
                    frames[i].AddRange(new[] { p.x,p.y,p.z,q.x,q.y,q.z,q.w,c.fieldOfView,c.orthographicSize,
                        c.nearClipPlane,c.farClipPlane,c.orthographic ? 1f : 0f });
                }
                previous = t; index++;
                if (times.Count == 64 || t == duration)
                {
                    var clock = Numeric(times.ToArray(), "f64", times.Count);
                    for (int i = 0; i < cameras.Length; i++)
                    {
                        // Each descriptor owns its hash callback; store a shared time table by chunk ordinal.
                        blocks[i].Add(Numeric(frames[i].ToArray(), "f32", times.Count, 12)); frames[i].Clear();
                    }
                    if (!(data["timeChunks"] is JArray chunks)) { chunks = new JArray(); data["timeChunks"] = chunks; }
                    chunks.Add(clock); times.Clear();
                    yield return 0;
                }
            }
        }
    }
}
#endif
