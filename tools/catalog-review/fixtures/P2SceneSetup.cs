using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// P2 实机验收前置夹具：仅在隔离空白项目离线批处理中由 -executeMethod P2SceneSetup.Create 调用，
/// 在 Assets/Scenes 下生成两个有效空白场景，并在退出前切回未命名空场景。
/// </summary>
public static class P2SceneSetup
{
    public static void Create()
    {
        var project = Path.GetDirectoryName(Application.dataPath)?.Replace('\\', '/') ?? string.Empty;
        if (!Application.isBatchMode || Application.unityVersion != "6000.6.0f1" ||
            !Regex.IsMatch(project, @"\AE:/AI/BDTools/unity-verification/[0-9a-f]{32}/UnityProject\z", RegexOptions.CultureInvariant))
        {
            throw new InvalidOperationException("P2SceneSetup project or launch mode not verified.");
        }

        if (!AssetDatabase.IsValidFolder("Assets/Scenes"))
        {
            AssetDatabase.CreateFolder("Assets", "Scenes");
        }

        var sceneA = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        _ = new GameObject("SceneAMarker");
        if (!EditorSceneManager.SaveScene(sceneA, "Assets/Scenes/SceneA.unity"))
        {
            throw new InvalidOperationException("Failed to save Assets/Scenes/SceneA.unity.");
        }

        var sceneB = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        _ = new GameObject("SceneBMarker");
        if (!EditorSceneManager.SaveScene(sceneB, "Assets/Scenes/SceneB.unity"))
        {
            throw new InvalidOperationException("Failed to save Assets/Scenes/SceneB.unity.");
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        _ = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
    }
}
