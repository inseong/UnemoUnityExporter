#if UNEMO_PARTICLES
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Unemo.Export
{
    public sealed partial class Exporter
    {
        IEnumerable<int> ParticleFlipbook(ParticleSystem source, JObject data)
        {
            var cameras = source.gameObject.scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<Camera>())
                .Where(c => c.enabled && c.CompareTag("MainCamera")).ToArray();
            if (cameras.Length != 1 || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new NotSupportedException("A single enabled MainCamera and a graphics device are required for a fixed-view flipbook.");

            var original = cameras[0];
            float aspect = Mathf.Clamp(original.aspect, 0.1f, 10f);
            int w = Mathf.RoundToInt(256 * Mathf.Min(aspect, 1)), h = Mathf.RoundToInt(256 / Mathf.Max(aspect, 1));
            const int rows = 4, cols = 4;
            var preview = new PreviewRenderUtility();
            var target = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);
            var sheet = new Texture2D(w * cols, h * rows, TextureFormat.RGBA32, false);
            try
            {
                var camera = preview.camera;
                var go = (GameObject)Object.Instantiate(source.gameObject, camera.gameObject.scene);
                go.transform.SetPositionAndRotation(source.transform.position, source.transform.rotation);
                go.transform.localScale = source.transform.lossyScale;
                foreach (var behaviour in go.GetComponentsInChildren<MonoBehaviour>(true)) if (behaviour) behaviour.enabled = false;
                foreach (var renderer in go.GetComponentsInChildren<Renderer>(true))
                    if (!(renderer is ParticleSystemRenderer)) renderer.enabled = false;
                var system = go.GetComponent<ParticleSystem>();
                // This record represents one emitter. Children get their own records.
                foreach (var child in go.GetComponentsInChildren<ParticleSystem>(true))
                {
                    child.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                    if (child != system) child.gameObject.SetActive(false);
                }
                uint seed = source.useAutoRandomSeed ? 1u : source.randomSeed;
                system.useAutoRandomSeed = false; system.randomSeed = seed;
                camera.transform.SetPositionAndRotation(original.transform.position, original.transform.rotation);
                camera.orthographic = original.orthographic; camera.orthographicSize = original.orthographicSize;
                camera.nearClipPlane = original.nearClipPlane; camera.farClipPlane = original.farClipPlane;
                camera.cullingMask = original.cullingMask;
                var main = system.main;
                float duration = Mathf.Max(0.01f, main.duration);
                data["camera"] = Identity(original); data["view"] = Matrix(original.worldToCameraMatrix);
                data["projection"] = Matrix(original.projectionMatrix); data["seed"] = seed; data["loop"] = main.loop;
                data["grid"] = new JArray(cols, rows); data["frameSize"] = new JArray(w,h);
                data["duration"] = duration; data["firstFrame"] = "bottom-left";
                for (int i = 0; i < rows * cols; i++)
                {
                    system.Simulate(i == 0 ? 0 : duration / (rows * cols - 1), false, i == 0, false);
                    var previous = RenderTexture.active;
                    try
                    {
                        preview.BeginPreview(new Rect(0,0,w,h), null);
                        try
                        {
                            camera.projectionMatrix = original.projectionMatrix;
                            camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.clear;
                            preview.Render(true, false);
                            Graphics.Blit(camera.targetTexture, target);
                        }
                        finally { preview.EndPreview(); }
                        RenderTexture.active = target;
                        sheet.ReadPixels(new Rect(0,0,w,h), (i % cols) * w, (i / cols) * h, false);
                    }
                    finally { RenderTexture.active = previous; }
                    yield return 0;
                }
                var bytes = sheet.EncodeToPNG();
                data["image"] = Buffer(bytes, "png", bytes.Length);
                Report(Identity(source), "particleFlipbook", "baked", "16 fixed-view samples over one emitter duration.");
            }
            finally
            {
                preview.Cleanup(); RenderTexture.ReleaseTemporary(target); Object.DestroyImmediate(sheet);
            }
        }
    }
}
#endif
