using System.IO;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.UI;
using UnityEngine.Playables;
using UnityEngine.Tilemaps;
using UnityEngine.Timeline;
using Unemo.Export;

public static class FeatureProbe
{
    const string Folder = "Assets/Fixture/";
    public static void Run()
    {
        Directory.CreateDirectory(Folder);
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
        typeof(FeatureProbe).Assembly.GetType("OptionalProbe")?.GetMethod("Create").Invoke(null, new object[] { Folder });
        var a = ScriptableObject.CreateInstance<FeatureFixture>();
        var b = ScriptableObject.CreateInstance<FeatureFixture>();
        AssetDatabase.CreateAsset(a, Folder + "A.asset");
        AssetDatabase.CreateAsset(b, Folder + "B.asset");
        a.other = b; b.other = a; a.ordered = new[] { 3, 1, 4 };
        a.first = a.shared = new FeatureFixture.Entry { text = "한글" };
        a.first.next = a.first;
        EditorUtility.SetDirty(a); EditorUtility.SetDirty(b);

        var root = new GameObject("Character");
        var joint = new GameObject("Joint");
        joint.transform.SetParent(root.transform, false);
        var mesh = new Mesh { name = "Rig" };
        mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
        mesh.triangles = new[] { 0, 1, 2 };
        mesh.bindposes = new[] { Matrix4x4.identity };
        var weight = new BoneWeight { boneIndex0 = 0, weight0 = 1 };
        mesh.boneWeights = new[] { weight, weight, weight };
        mesh.AddBlendShapeFrame("Smile", 100, new[] { Vector3.forward, Vector3.zero, Vector3.zero }, null, null);
        AssetDatabase.CreateAsset(mesh, Folder + "Rig.asset");
        var skin = root.AddComponent<SkinnedMeshRenderer>();
        skin.sharedMesh = mesh; skin.bones = new[] { joint.transform }; skin.rootBone = joint.transform;
        skin.SetBlendShapeWeight(0, 25);
        var clip = new AnimationClip { name = "Motions", frameRate = 12 };
        AssetDatabase.CreateAsset(clip, Folder + "Motions.asset");
        var other = new AnimationClip { name = clip.name };
        AssetDatabase.AddObjectToAsset(other, clip);
        var property = EditorCurveBinding.FloatCurve("Joint", typeof(Transform), "m_LocalPosition.x");
        AnimationUtility.SetEditorCurve(clip, property, AnimationCurve.Linear(0, 0, 1, 2));
        AnimationUtility.SetEditorCurve(other, property, AnimationCurve.Linear(0, 2, 1, 0));
        AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { time = 0.5f, functionName = "Notify", intParameter = 7 } });
        var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "Character.controller");
        controller.AddParameter("Speed", AnimatorControllerParameterType.Float);
        var state = controller.CreateBlendTreeInController("Move", out var tree);
        state.iKOnFeet = true;
        tree.blendParameter = "Speed"; tree.useAutomaticThresholds = false;
        tree.AddChild(clip, 0); tree.AddChild(other, 1);
        var end = controller.layers[0].stateMachine.AddState("End");
        var transition = state.AddTransition(end);
        transition.hasExitTime = true; transition.exitTime = 0.8f;
        transition.hasFixedDuration = true; transition.duration = 0.1f;
        transition.AddCondition(AnimatorConditionMode.Greater, 0.75f, "Speed");
        root.AddComponent<Animator>().runtimeAnimatorController = controller;
        root.AddComponent<BoxCollider>().isTrigger = true;
        root.AddComponent<AudioSource>().pitch = 1.25f;
        var prefab = PrefabUtility.SaveAsPrefabAsset(root, Folder + "Character.prefab");
        Object.DestroyImmediate(root);
        PrefabUtility.InstantiatePrefab(prefab);
        ((GameObject)PrefabUtility.InstantiatePrefab(prefab)).transform.position = Vector3.right * 5;

        var terrain = new TerrainData { heightmapResolution = 33, size = new Vector3(32, 8, 32) };
        var heights = new float[33,33]; heights[3,7] = 0.5f; terrain.SetHeights(0,0,heights);
        var holes = terrain.GetHoles(0,0,32,32); holes[7,3] = false; terrain.SetHoles(0,0,holes);
        AssetDatabase.CreateAsset(terrain, Folder + "Terrain.asset");
        var green = new TerrainLayer();
        var red = new TerrainLayer();
        AssetDatabase.CreateAsset(green, Folder + "Green.terrainlayer");
        AssetDatabase.CreateAsset(red, Folder + "Red.terrainlayer");
        terrain.terrainLayers = new[] { green, red }; terrain.alphamapResolution = 64;
        var alpha = new float[64,64,2];
        for (int z = 0; z < 64; z++)
        for (int x = 0; x < 64; x++) alpha[z,x,0] = 1;
        alpha[45,6,0] = 0; alpha[45,6,1] = 1;
        terrain.SetAlphamaps(0,0,alpha);
        Terrain.CreateTerrainGameObject(terrain).transform.position = new Vector3(10,0,4);

        var grid = new GameObject("Grid", typeof(Grid));
        var map = new GameObject("Map", typeof(Tilemap), typeof(TilemapRenderer)).GetComponent<Tilemap>();
        map.transform.SetParent(grid.transform, false);
        var tile = ScriptableObject.CreateInstance<Tile>();
        AssetDatabase.CreateAsset(tile, Folder + "Tile.asset");
        tile.colliderType = Tile.ColliderType.Grid; EditorUtility.SetDirty(tile);
        map.SetTile(new Vector3Int(-3,4,0), tile); map.SetTile(new Vector3Int(11,0,0), tile);

        var color = new Material(Shader.Find("Unlit/Color")) { color = Color.green };
        AssetDatabase.CreateAsset(color, Folder + "Static.mat");

        var camera = new GameObject("Camera", typeof(Camera), typeof(Animator));
        camera.tag = "MainCamera";
        camera.transform.position = new Vector3(0,0,-10);
        var effect = new GameObject("Effect", typeof(ParticleSystem)).GetComponent<ParticleSystem>();
        var main = effect.main; main.startSpeed = 0; main.startSize = 2; main.startLifetime = 5;
        effect.GetComponent<ParticleSystemRenderer>().sharedMaterial = color;

        var canvas = new GameObject("Canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        var group = canvas.AddComponent<CanvasGroup>();
        group.alpha = .375f;
        group.interactable = false;
        group.blocksRaycasts = false;
        group.ignoreParentGroups = true;
        var button = new GameObject("Button", typeof(RectTransform), typeof(Button));
        button.transform.SetParent(canvas.transform, false);
        UnityEditor.Events.UnityEventTools.AddPersistentListener(button.GetComponent<Button>().onClick, effect.Play);
        var rect = (RectTransform)button.transform;
        rect.anchorMin = new Vector2(.1f,.2f); rect.anchorMax = new Vector2(.8f,.75f);
        var sources = new System.Collections.Generic.List<NavMeshBuildSource> {
            new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Box, size = new Vector3(10,1,10),
                transform = Matrix4x4.identity, area = 0 } };
        var nav = UnityEngine.AI.NavMeshBuilder.BuildNavMeshData(NavMesh.GetSettingsByIndex(0), sources,
            new Bounds(Vector3.zero, new Vector3(20,10,20)), Vector3.zero, Quaternion.identity);
        AssetDatabase.CreateAsset(nav, Folder + "Nav.asset");
        var director = new GameObject("Cutscene", typeof(PlayableDirector)).GetComponent<PlayableDirector>();
        var timeline = ScriptableObject.CreateInstance<TimelineAsset>();
        AssetDatabase.CreateAsset(timeline, Folder + "Cut.playable");
        var track = timeline.CreateTrack<AnimationTrack>(null, "Camera track");
        var pan = new AnimationClip { name = "Pan" };
        AssetDatabase.AddObjectToAsset(pan, timeline);
        AnimationUtility.SetEditorCurve(pan, EditorCurveBinding.FloatCurve("", typeof(Camera), "field of view"),
            AnimationCurve.Linear(0, 40, 1, 80));
        var shot = track.CreateClip(pan); shot.start = 0; shot.duration = 0.5;
        var hardCut = track.CreateClip(pan); hardCut.start = 0.5; hardCut.duration = 0.5;
        hardCut.clipIn = 0.1;
        director.playableAsset = timeline; director.SetGenericBinding(track, camera.GetComponent<Animator>());
        EditorSceneManager.SaveScene(scene, Folder + "Main.unity");
        typeof(FeatureProbe).Assembly.GetType("OptionalProbe")?.GetMethod("Shots").Invoke(null, new object[] { Folder });
        AssetDatabase.SaveAssets();
        Exporter.Export(Path.GetFullPath(Path.Combine(Application.dataPath, "../fixture.unemopkg")), new[] { Folder.TrimEnd('/') }, false, true);
    }
}
