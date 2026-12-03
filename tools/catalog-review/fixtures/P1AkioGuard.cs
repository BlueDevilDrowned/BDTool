using System;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

/// <summary>仅在新建 Akio 验收工程显式启动，确认实际缓存并为本次批处理提供正常退出通道。</summary>
[InitializeOnLoad]
public static class P1AkioGuard
{
    private const string QuitSessionKey = "P1AkioGuard_QuitFile";

    static P1AkioGuard()
    {
        var quit = SessionState.GetString(QuitSessionKey, string.Empty);
        if (!string.IsNullOrEmpty(quit))
        {
            AttachQuitWatcher(quit);
        }
    }

    private static void AttachQuitWatcher(string quit)
    {
        EditorApplication.update += () => { if (File.Exists(quit)) EditorApplication.Exit(0); };
    }

    /// <summary>显式验证工程与实际缓存后，仅监听本轮退出文件。</summary>
    public static void Begin()
    {
        string project = Path.GetDirectoryName(Application.dataPath).Replace('\\', '/');
        if (!Application.isBatchMode || Application.unityVersion != "6000.6.0f1" ||
            !Regex.IsMatch(project, @"\AE:/AI/BDTools/unity-verification/[0-9a-f]{32}/UnityProject\z"))
            throw new InvalidOperationException("Unexpected project binding");
        for (var d = new DirectoryInfo(Application.dataPath); d != null; d = d.Parent)
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected reparse point");
        var run = Directory.GetParent(project).FullName;
        var getter = typeof(Lightmapping).GetProperty("diskCachePath", BindingFlags.Static | BindingFlags.NonPublic);
        var selected = getter?.GetValue(null) as string;
        if (string.IsNullOrEmpty(selected) || !string.Equals(Path.GetFullPath(selected).TrimEnd('\\', '/'),
            Path.GetFullPath(Path.Combine(run, "gi")), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Effective GI path not confirmed");
        string quit = Path.Combine(run, "end-test");
        SessionState.SetString(QuitSessionKey, quit);
        Debug.Log("P1_AKIO_BOUND gi=verified");
        AttachQuitWatcher(quit);
    }
}
