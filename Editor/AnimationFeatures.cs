#if UNEMO_ANIMATION
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
        readonly HashSet<string> humanoidClips = new HashSet<string>();
        readonly HashSet<string> bakedHumanoids = new HashSet<string>();
        static JObject Binding(EditorCurveBinding b) => new JObject { ["path"] = b.path,
            ["type"] = b.type.FullName, ["property"] = b.propertyName, ["discrete"] = b.isDiscreteCurve };

        IEnumerable<int> Clip(AnimationClip clip, Record owner, JObject data)
        {
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            data["length"] = clip.length; data["frameRate"] = clip.frameRate; data["loop"] = clip.isLooping;
            data["humanMotion"] = clip.humanMotion; data["hasRootCurves"] = clip.hasRootCurves;
            if (clip.humanMotion) humanoidClips.Add(Identity(clip));
            data["root"] = new JObject { ["keepOriginalY"] = settings.keepOriginalPositionY,
                ["keepOriginalXZ"] = settings.keepOriginalPositionXZ, ["keepOriginalOrientation"] = settings.keepOriginalOrientation,
                ["bakeY"] = settings.loopBlendPositionY, ["bakeXZ"] = settings.loopBlendPositionXZ,
                ["bakeOrientation"] = settings.loopBlendOrientation, ["heightFromFeet"] = settings.heightFromFeet,
                ["level"] = settings.level, ["orientationOffsetY"] = settings.orientationOffsetY, ["cycleOffset"] = settings.cycleOffset };
            var curves = new JArray();
            data["curves"] = curves;
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
            {
                var entry = Binding(b);
                entry["curve"] = Curve(AnimationUtility.GetEditorCurve(clip, b));
                curves.Add(entry);
                yield return 0;
            }
            var objects = new JArray(); data["objectCurves"] = objects;
            foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                var entry = Binding(b);
                entry["keys"] = new JArray(AnimationUtility.GetObjectReferenceCurve(clip, b)
                    .Select(k => new JObject { ["time"] = k.time, ["value"] = Target(k.value, owner) }));
                objects.Add(entry);
                yield return 0;
            }
            data["events"] = new JArray(AnimationUtility.GetAnimationEvents(clip).Select(e => new JObject {
                ["time"] = e.time, ["method"] = e.functionName, ["string"] = e.stringParameter,
                ["float"] = e.floatParameter, ["int"] = e.intParameter, ["object"] = Target(e.objectReferenceParameter, owner) }));
        }

        void OverrideClips(AnimatorOverrideController controller, Record owner, JObject data)
        {
            var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
            controller.GetOverrides(pairs);
            data["baseController"] = Target(controller.runtimeAnimatorController, owner);
            data["overrides"] = new JArray(pairs.Select(p => new JObject { ["original"] = Target(p.Key, owner),
                ["replacement"] = Target(p.Value, owner) }));
        }

        IEnumerable<int> Controller(AnimatorController controller, Record owner, JObject data)
        {
            string Ref(Object o) => Target(o, owner);
            var trees = new JObject();
            string MotionId(Motion motion)
            {
                string id = Ref(motion);
                if (!(motion is BlendTree tree) || trees[id] != null) return id;
                var value = new JObject();
                trees[id] = value;
                value["type"] = tree.blendType.ToString(); value["x"] = tree.blendParameter; value["y"] = tree.blendParameterY;
                value["children"] = new JArray(tree.children.Select(c => new JObject { ["motion"] = MotionId(c.motion),
                    ["threshold"] = c.threshold, ["position"] = V(c.position), ["directParameter"] = c.directBlendParameter,
                    ["speed"] = c.timeScale, ["cycleOffset"] = c.cycleOffset, ["mirror"] = c.mirror }));
                return id;
            }
            JObject Transition(AnimatorTransitionBase t)
            {
                var value = new JObject { ["id"] = Ref(t), ["toState"] = Ref(t.destinationState),
                    ["toMachine"] = Ref(t.destinationStateMachine), ["exit"] = t.isExit, ["mute"] = t.mute, ["solo"] = t.solo,
                    ["conditions"] = new JArray(t.conditions.Select(c => new JObject { ["parameter"] = c.parameter,
                        ["mode"] = c.mode.ToString(), ["threshold"] = c.threshold })) };
                if (t is AnimatorStateTransition s)
                {
                    value["duration"] = s.duration; value["durationUnit"] = s.hasFixedDuration ? "seconds" : "normalized";
                    value["hasExitTime"] = s.hasExitTime; value["exitTime"] = s.exitTime; value["offset"] = s.offset;
                    value["interrupt"] = s.interruptionSource.ToString(); value["orderedInterruption"] = s.orderedInterruption;
                    value["canTransitionToSelf"] = s.canTransitionToSelf;
                }
                return value;
            }
            JArray Behaviours(StateMachineBehaviour[] behaviours)
            {
                foreach (var b in behaviours.Where(b => b)) Report(Ref(b), "StateMachineBehaviour", "unsupported", b.GetType().FullName + " requires a ported handler.");
                return new JArray(behaviours.Select(b => Ref(b)));
            }
            data["parameters"] = new JArray(controller.parameters.Select(p => new JObject { ["name"] = p.name,
                ["type"] = p.type.ToString(), ["float"] = p.defaultFloat, ["int"] = p.defaultInt, ["bool"] = p.defaultBool }));
            var machines = new JObject();
            var layers = new JArray();
            data["layers"] = layers; data["machines"] = machines; data["blendTrees"] = trees;
            foreach (var layer in controller.layers)
            {
                layers.Add(new JObject { ["name"] = layer.name, ["machine"] = Ref(layer.stateMachine),
                    ["mask"] = Ref(layer.avatarMask), ["mode"] = layer.blendingMode.ToString(), ["weight"] = layer.defaultWeight,
                    ["ikPass"] = layer.iKPass, ["syncedLayer"] = layer.syncedLayerIndex });
                if (layer.syncedLayerIndex >= 0) Report(Ref(controller), layer.name, "approximate", "Synced layer motion/timing overrides require evaluation.");
                var pending = new Stack<AnimatorStateMachine>();
                if (layer.stateMachine) pending.Push(layer.stateMachine);
                while (pending.Count > 0)
                {
                    var m = pending.Pop();
                    if (machines[Ref(m)] != null) continue;
                    var states = new JArray();
                    var children = new JArray();
                    machines[Ref(m)] = new JObject { ["name"] = m.name, ["default"] = Ref(m.defaultState),
                        ["entry"] = new JArray(m.entryTransitions.Select(Transition)),
                        ["any"] = new JArray(m.anyStateTransitions.Select(Transition)), ["states"] = states,
                        ["children"] = children, ["behaviours"] = Behaviours(m.behaviours) };
                    foreach (var child in m.stateMachines)
                    {
                        pending.Push(child.stateMachine);
                        children.Add(new JObject { ["id"] = Ref(child.stateMachine),
                            ["transitions"] = new JArray(m.GetStateMachineTransitions(child.stateMachine).Select(Transition)) });
                    }
                    foreach (var child in m.states)
                    {
                        var s = child.state;
                        states.Add(new JObject { ["id"] = Ref(s), ["name"] = s.name, ["motion"] = MotionId(s.motion),
                            ["speed"] = s.speed, ["speedParameter"] = s.speedParameterActive ? s.speedParameter : null,
                            ["cycleOffset"] = s.cycleOffset, ["mirror"] = s.mirror, ["footIK"] = s.iKOnFeet,
                            ["writeDefaults"] = s.writeDefaultValues, ["tag"] = s.tag, ["behaviours"] = Behaviours(s.behaviours),
                            ["transitions"] = new JArray(s.transitions.Select(Transition)) });
                        yield return 0;
                    }
                }
            }
        }

        IEnumerable<int> AnimatorData(Animator animator, Record owner, JObject data)
        {
            var controller = animator.runtimeAnimatorController;
            data["controller"] = Target(controller, owner); data["avatar"] = Target(animator.avatar, owner);
            data["applyRootMotion"] = animator.applyRootMotion;
            if (!controller) yield break;
            var poses = new JArray(); data["bakedClips"] = poses;
            var bindings = new JArray(); data["bindings"] = bindings;
            var baseController = controller;
            while (baseController is AnimatorOverrideController oc) baseController = oc.runtimeAnimatorController;
            bool ik = baseController is AnimatorController ac && ac.layers.Any(l => l.iKPass || HasFootIK(l.stateMachine));
            if (ik) Report(Identity(animator), "ikPass", "approximate", "Bakes Unity clip foot IK. Script-driven IK targets require a ported handler.");
            foreach (var clip in controller.animationClips.Where(c => c).Distinct())
            {
                string id = Target(clip, owner);
                var targets = new JArray();
                foreach (var b in AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)))
                {
                    var target = AnimationUtility.GetAnimatedObject(animator.gameObject, b);
                    var entry = Binding(b); entry["target"] = Target(target, owner); targets.Add(entry);
                }
                bindings.Add(new JObject { ["clip"] = id, ["targets"] = targets });
                if (!clip.humanMotion && !ik) continue;
                if (clip.humanMotion && (!animator.avatar || !animator.avatar.isHuman))
                {
                    Report(id, "bakedPose", "unsupported", "A target Animator with a humanoid avatar is required."); continue;
                }
                var pose = new JObject { ["clip"] = id, ["footIK"] = ik };
                foreach (var step in BakePose(animator, clip, ik, pose)) yield return step;
                if (clip.humanMotion) bakedHumanoids.Add(id);
                poses.Add(pose);
                Report(Identity(animator), id, "baked", "Target-local TRS and root motion sampled at clip frame rate.");
            }
        }

        static bool HasFootIK(AnimatorStateMachine m) => m && (m.states.Any(s => s.state.iKOnFeet) ||
            m.stateMachines.Any(c => HasFootIK(c.stateMachine)));

        IEnumerable<int> BakePose(Animator original, AnimationClip clip, bool ik, JObject data)
        {
            var preview = EditorSceneManager.NewPreviewScene();
            var graph = default(PlayableGraph);
            try
            {
                var clone = (GameObject)Object.Instantiate(original.gameObject, preview);
                clone.hideFlags = HideFlags.HideAndDontSave;
                // Preserve the animator's local basis and its world root-motion basis,
                // including rotated or nonuniformly scaled parents outside the animated rig.
                var ancestors = new Stack<Transform>();
                for (var t = original.transform.parent; t; t = t.parent) ancestors.Push(t);
                Transform parent = null;
                while (ancestors.Count > 0)
                {
                    var sourceParent = ancestors.Pop();
                    var copy = new GameObject(sourceParent.name) { hideFlags = HideFlags.HideAndDontSave };
                    SceneManager.MoveGameObjectToScene(copy, preview);
                    copy.transform.SetParent(parent, false);
                    copy.transform.SetLocalPositionAndRotation(sourceParent.localPosition, sourceParent.localRotation);
                    copy.transform.localScale = sourceParent.localScale;
                    parent = copy.transform;
                }
                clone.transform.SetParent(parent, false);
                clone.transform.SetLocalPositionAndRotation(original.transform.localPosition, original.transform.localRotation);
                clone.transform.localScale = original.transform.localScale;
                clone.SetActive(true);
                var animator = clone.GetComponent<Animator>();
                animator.enabled = true; animator.runtimeAnimatorController = null; animator.fireEvents = false;
                animator.applyRootMotion = true; animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                var source = original.GetComponentsInChildren<Transform>(true);
                var bones = clone.GetComponentsInChildren<Transform>(true);
                data["nodes"] = new JArray(source.Select(t => NodeId(t.gameObject)));
                graph = PlayableGraph.Create("Unemo pose bake");
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                var playable = AnimationClipPlayable.Create(graph, clip);
                playable.SetApplyFootIK(ik);
                AnimationPlayableOutput.Create(graph, "pose", animator).SetSourcePlayable(playable);
                graph.Play();
                float fps = Mathf.Max(1, clip.frameRate);
                int count = checked(Mathf.CeilToInt(clip.length * fps) + 1);
                var chunks = new JArray(); data["chunks"] = chunks; data["fps"] = fps;
                float previous = 0;
                for (int start = 0; start < count; start += 32)
                {
                    int length = Math.Min(32, count - start);
                    var samples = new float[length, bones.Length, 10];
                    var root = new float[length, 7];
                    for (int i = 0; i < length; i++)
                    {
                        float time = Mathf.Min(clip.length, (start + i) / fps);
                        graph.Evaluate(time - previous); previous = time;
                        for (int j = 0; j < bones.Length; j++)
                        {
                            var b = bones[j]; var p = b.localPosition; var q = b.localRotation; var s = b.localScale;
                            samples[i,j,0]=p.x; samples[i,j,1]=p.y; samples[i,j,2]=p.z;
                            samples[i,j,3]=q.x; samples[i,j,4]=q.y; samples[i,j,5]=q.z; samples[i,j,6]=q.w;
                            samples[i,j,7]=s.x; samples[i,j,8]=s.y; samples[i,j,9]=s.z;
                        }
                        var dp = animator.deltaPosition; var dq = animator.deltaRotation;
                        root[i,0]=dp.x; root[i,1]=dp.y; root[i,2]=dp.z;
                        root[i,3]=dq.x; root[i,4]=dq.y; root[i,5]=dq.z; root[i,6]=dq.w;
                    }
                    chunks.Add(new JObject { ["firstFrame"] = start, ["localTRS"] = Numeric(samples, "f32", length, bones.Length, 10),
                        ["rootDelta"] = Numeric(root, "f32", length, 7) });
                    yield return 0;
                }
            }
            finally { if (graph.IsValid()) graph.Destroy(); EditorSceneManager.ClosePreviewScene(preview); }
        }
    }
}
#endif
