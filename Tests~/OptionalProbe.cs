using UnityEditor;
using UnityEditor.SceneManagement;
using Unity.Cinemachine;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.Localization.Tables;
using UnityEngine.Tilemaps;
using UnityEngine.Playables;
using UnityEngine.Timeline;

public static class OptionalProbe
{
    public static void Create(string folder)
    {
        var keys = ScriptableObject.CreateInstance<SharedTableData>();
        keys.TableCollectionName = "Dialogue";
        AssetDatabase.CreateAsset(keys, folder + "Keys.asset");
        var ko = ScriptableObject.CreateInstance<StringTable>();
        ko.SharedData = keys; ko.LocaleIdentifier = new LocaleIdentifier("ko");
        AssetDatabase.CreateAsset(ko, folder + "Korean.asset");
        ko.AddEntry("welcome", "반가워요 {player}").IsSmart = true;
        EditorUtility.SetDirty(ko); EditorUtility.SetDirty(keys);
        var rule = ScriptableObject.CreateInstance<RuleTile>();
        var edge = new RuleTile.TilingRule();
        edge.m_Neighbors.Add(1);
        edge.m_NeighborPositions.Add(new Vector3Int(-1,0,0));
        rule.m_TilingRules.Add(edge);
        AssetDatabase.CreateAsset(rule, folder + "Neighbor.asset");
        var animated = ScriptableObject.CreateInstance<AnimatedTile>();
        animated.m_AnimatedSprites = new Sprite[2];
        animated.m_MinSpeed = 3; animated.m_MaxSpeed = 5;
        AssetDatabase.CreateAsset(animated, folder + "Animated.asset");
    }

    public static void Shots(string folder)
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
        var brain = new GameObject("Output", typeof(Camera), typeof(CinemachineBrain)).GetComponent<CinemachineBrain>();
        var director = new GameObject("Director", typeof(PlayableDirector)).GetComponent<PlayableDirector>();
        var timeline = ScriptableObject.CreateInstance<TimelineAsset>();
        AssetDatabase.CreateAsset(timeline, folder + "Shots.playable");
        var track = timeline.CreateTrack<CinemachineTrack>(null, "Shots");
        director.playableAsset = timeline; director.SetGenericBinding(track, brain);
        for (int i = 0; i < 2; i++)
        {
            var vc = new GameObject("Shot" + i, typeof(CinemachineCamera)).GetComponent<CinemachineCamera>();
            vc.transform.position = new Vector3(2 + 4 * i, 0, -8);
            vc.Lens.FieldOfView = 40 + 20 * i;
            var clip = track.CreateClip<CinemachineShot>();
            clip.start = i * .5; clip.duration = .5;
            var shot = (CinemachineShot)clip.asset;
            shot.VirtualCamera.exposedName = new PropertyName("Camera" + i);
            director.SetReferenceValue(shot.VirtualCamera.exposedName, vc);
            EditorUtility.SetDirty(shot);
        }
        EditorSceneManager.SaveScene(scene, folder + "Shots.unity");
    }
}
