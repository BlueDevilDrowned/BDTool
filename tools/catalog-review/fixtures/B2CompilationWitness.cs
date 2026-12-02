using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

/// <summary>仅装入新建的 B2 合成工程。以 Unity 编译事件作判据，不从产品响应反推编译结果。</summary>
[InitializeOnLoad]
internal static class B2CompilationWitness
{
    private static readonly string Root = Path.GetDirectoryName(Application.dataPath);
    private static readonly string Events = Path.Combine(Root, "Temp", "b2-events");

    static B2CompilationWitness()
    {
        if (!string.Equals(Root, Environment.GetEnvironmentVariable("BDTOOL_B2_WITNESS_ROOT"), StringComparison.OrdinalIgnoreCase))
            return;
        // 新鲜度验收的独立工程还要求实测生效的 GI 缓存，不以进程启动参数代替。
        if (Environment.GetEnvironmentVariable("BDTOOL_P1_SAMPLE_RUN") == "1")
        {
            var run = Directory.GetParent(Root).FullName;
            var property = typeof(Lightmapping).GetProperty("diskCachePath",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var selected = property?.GetValue(null) as string;
            if (!Application.isBatchMode || Application.unityVersion != "6000.6.0f1" || string.IsNullOrEmpty(selected) ||
                !string.Equals(Path.GetFullPath(selected).TrimEnd('\\', '/'), Path.Combine(run, "gi"), StringComparison.OrdinalIgnoreCase))
                return;
            EditorApplication.update += () => { if (File.Exists(Path.Combine(run, "end-test"))) EditorApplication.Exit(0); };
            Record("gi-verified");
        }
        CompilationPipeline.compilationStarted += OnBegin;
        CompilationPipeline.assemblyCompilationFinished += (_, messages) =>
        {
            if (messages.Any(m => m.type == CompilerMessageType.Error && m.message.Contains("B2_EXPECTED_FAILURE")))
                Record("expected-compiler-error");
        };
        CompilationPipeline.compilationFinished += _ => Record("end");
        EditorApplication.update += Update;
        Record("loaded");
    }

    /// <summary>仅在失败夹具中限时保留真实 compilationStarted 窗口；超时自动放行，不伪造编译状态。</summary>
    private static void OnBegin(object context)
    {
        Record("begin:" + EditorApplication.isCompiling);
        var hold = Path.Combine(Root, "Temp", "b2-hold");
        var until = System.Diagnostics.Stopwatch.StartNew();
        while (File.Exists(hold) && until.Elapsed < TimeSpan.FromSeconds(40))
            System.Threading.Thread.Sleep(25);
    }

    /// <summary>只写时间和固定事件，不记录日志正文、源码路径或堆栈。</summary>
    private static void Record(string fact) => File.AppendAllText(Events, DateTime.UtcNow.ToString("O") + " " + fact + "\n");

    /// <summary>外部验明绑定后才投递一次性指令；修复阶段恢复原始脚本文字。</summary>
    private static void Update()
    {
        var flag = Path.Combine(Root, "Temp", "b2-request");
        if (!File.Exists(flag)) return;
        var command = File.ReadAllText(flag).Trim();
        File.Delete(flag);
        if (command != "fail" && command != "fix") return;
        Record(command);
        File.WriteAllText(Path.Combine(Application.dataPath, "B2Subject.cs"), command == "fail"
            ? "#error B2_EXPECTED_FAILURE\n" : "internal class B2Subject {}\n");
        AssetDatabase.Refresh();
    }
}
