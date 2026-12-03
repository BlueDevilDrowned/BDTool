using System;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// M12 实机验收前置夹具：仅在隔离空白项目调用，
/// 生成含 Main Camera 与 Cube 的 Assets/Scenes/SceneA.unity 以便测试与截图验证，
/// 并为 Akio GPU GUI 截图会话提供与 P1AkioGuard 同等的隔离门禁与安全退出通道。
/// </summary>
public static class M12VerifySetup
{
    public static void Create()
    {
        var project = Path.GetDirectoryName(Application.dataPath)?.Replace('\\', '/') ?? string.Empty;
        if (!Application.isBatchMode || Application.unityVersion != "6000.6.0f1" ||
            !Regex.IsMatch(project, @"\AE:/AI/BDTools/unity-verification/[0-9a-f]{32}/UnityProject\z", RegexOptions.CultureInvariant))
        {
            throw new InvalidOperationException("M12VerifySetup project or launch mode not verified.");
        }

        if (!AssetDatabase.IsValidFolder("Assets/Scenes"))
        {
            AssetDatabase.CreateFolder("Assets", "Scenes");
        }

        var sceneA = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        cube.name = "M12VerifyCube";
        cube.transform.position = new Vector3(0f, 0f, 5f);

        if (!EditorSceneManager.SaveScene(sceneA, "Assets/Scenes/SceneA.unity"))
        {
            throw new InvalidOperationException("Failed to save Assets/Scenes/SceneA.unity.");
        }

        var sceneB = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        _ = new GameObject("Stage5SceneBMarker");
        if (!EditorSceneManager.SaveScene(sceneB, "Assets/Scenes/SceneB.unity"))
        {
            throw new InvalidOperationException("Failed to save Assets/Scenes/SceneB.unity.");
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        _ = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
    }

    public static void BeginAkioGui()
    {
        var project = Path.GetDirectoryName(Application.dataPath)?.Replace('\\', '/') ?? string.Empty;
        if (Application.unityVersion != "6000.6.0f1" ||
            !Regex.IsMatch(project, @"\AE:/AI/BDTools/unity-verification/[0-9a-f]{32}/UnityProject\z", RegexOptions.CultureInvariant))
        {
            throw new InvalidOperationException("Unexpected project binding");
        }

        for (var d = new DirectoryInfo(Application.dataPath); d != null; d = d.Parent)
        {
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Unexpected reparse point");
            }
        }

        var run = Directory.GetParent(project).FullName;
        var getter = typeof(Lightmapping).GetProperty("diskCachePath", BindingFlags.Static | BindingFlags.NonPublic);
        var selected = getter?.GetValue(null) as string;
        if (string.IsNullOrEmpty(selected) || !string.Equals(Path.GetFullPath(selected).TrimEnd('\\', '/'),
            Path.GetFullPath(Path.Combine(run, "gi")), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Effective GI path not confirmed");
        }

        var quit = Path.Combine(run, "end-test");
        Debug.Log("P1_AKIO_BOUND gi=verified");
        EditorApplication.update += () =>
        {
            if (File.Exists(quit))
            {
                EditorApplication.Exit(0);
            }
        };
    }
}
