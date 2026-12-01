using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

/// <summary>只在独占的 P1 合成工程中见证一次真实脚本编译，不修改 Assets 或控制进程。</summary>
// 请求：验明 Editor 绑定后，同目录 CreateNew + 不覆盖 Move 发布 ASCII compile\n。
// 事件：UTC O<TAB>32hex<TAB>requested|begin|end<LF>；读取方须允许写共享。
// 独占目录是前提：逐级拒绝重解析点，不承诺抵御同权进程在检查和打开之间主动换路径。
[InitializeOnLoad]
internal static class P1DirectCompilationWitness
{
    private const string SpentKey = "BDTool.P1.DirectCompilationWitness.Spent";
    private const string RequestText = "compile\n";
    private static string temp, requestPath, eventsPath, expectedGi, round;
    private static DateTime armedUtc;
    private static double nextPoll;
    private static FileStream evidence;
    private static object compilationContext;

    /// <summary>锚定工程、模式和实际 GI；两个固定叶子均不存在才布防。</summary>
    static P1DirectCompilationWitness()
    {
        if (Environment.GetEnvironmentVariable("BDTOOL_P1_DIRECT_RUN") != "1" ||
            Environment.GetEnvironmentVariable("BDTOOL_OFFICIAL_PREIMPORT_PROJECT") != null ||
            Application.platform != RuntimePlatform.WindowsEditor || !Application.isBatchMode ||
            Application.unityVersion != "6000.6.0f1" || AssetDatabase.IsAssetImportWorkerProcess() ||
            Array.Exists(Environment.GetCommandLineArgs(), arg =>
                string.Equals(arg, "-quit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-executeMethod", StringComparison.OrdinalIgnoreCase)) || SessionState.GetBool(SpentKey, false))
            return;

        string assets = SlashPath(Application.dataPath);
        if (!assets.EndsWith("/Assets", StringComparison.Ordinal)) return;
        string project = assets.Substring(0, assets.Length - "/Assets".Length);
        if (!Regex.IsMatch(project, @"\AE:/AI/BDTools/M7TestArea/p1-console-sample/[0-9a-f]{32}/UnityProject\z",
                RegexOptions.CultureInvariant) ||
            !string.Equals(project, SlashPath(Environment.GetEnvironmentVariable("BDTOOL_B2_WITNESS_ROOT")), StringComparison.Ordinal))
            return;

        temp = Path.Combine(project, "Temp");
        requestPath = Path.Combine(temp, "p1-direct-request");
        eventsPath = Path.Combine(temp, "p1-direct-events");
        expectedGi = Path.Combine(Path.GetDirectoryName(project), "gi");
        try
        {
            AssertPlainDirectory(new DirectoryInfo(assets));
            VerifyGi();
            AssertPlainDirectory(new DirectoryInfo(temp));
            if (TryGetAttributes(requestPath, out _) || TryGetAttributes(eventsPath, out _))
                throw new IOException("P1 direct requires fresh request and evidence paths");
            armedUtc = DateTime.UtcNow;
            EditorApplication.update += PollRequest;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
        }
        catch (Exception ex) when (IsGateFailure(ex)) { FailClosed(); }
    }

    /// <summary>仅在空闲更新检查固定请求，消费后不允许重试；投递编译后立即交还主线程。</summary>
    private static void PollRequest()
    {
        if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.timeSinceStartup < nextPoll) return;
        nextPoll = EditorApplication.timeSinceStartup + 0.1;
        bool consuming = false, submitted = false;
        try
        {
            AssertPlainDirectory(new DirectoryInfo(temp));
            if (!TryGetAttributes(requestPath, out var attributes)) return;
            consuming = true;
            SessionState.SetBool(SpentKey, true); // 只跨域保留消费位，不恢复回调上下文。
            EditorApplication.update -= PollRequest;
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                File.GetLastWriteTimeUtc(requestPath) <= armedUtc || !HasFixedRequest()) return;
            VerifyGi();
            round = Guid.NewGuid().ToString("N");
            evidence = new FileStream(eventsPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            Record("requested");
            CompilationPipeline.compilationStarted += OnBegin;
            CompilationPipeline.compilationFinished += OnEnd;
            CompilationPipeline.RequestScriptCompilation(RequestScriptCompilationOptions.CleanBuildCache);
            submitted = true;
        }
        catch (Exception ex) when (IsGateFailure(ex))
        {
            consuming = true;
            SessionState.SetBool(SpentKey, true);
        }
        finally { if (consuming && !submitted) Stop(); }
    }

    /// <summary>只接受无 BOM 的固定 ASCII 字节及 LF；不消费或改写磁盘请求文件。</summary>
    private static bool HasFixedRequest()
    {
        using (var input = new FileStream(requestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (input.Length != RequestText.Length) return false;
            foreach (char value in RequestText) if (input.ReadByte() != value) return false;
            return input.ReadByte() == -1;
        }
    }

    /// <summary>首个非空开始上下文才可建立窗口；重叠开始则拒绝给出完整证据。</summary>
    private static void OnBegin(object context)
    {
        if (context == null || compilationContext != null) { Stop(); return; }
        compilationContext = context;
        try { Record("begin"); }
        catch (IOException) { Stop(); }
    }

    /// <summary>同域且同一个 Unity 回调上下文才闭合本轮；结束事件不是编译成功判据。</summary>
    private static void OnEnd(object context)
    {
        try { if (compilationContext != null && ReferenceEquals(compilationContext, context)) Record("end"); }
        catch (IOException) { /* 不补写失败事件。 */ }
        finally { Stop(); }
    }

    /// <summary>每行刷新供外部轮询；始终写入首次 CreateNew 得到的句柄，不重新打开路径。</summary>
    private static void Record(string fact)
    {
        var line = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) + "\t" + round + "\t" + fact + "\n";
        var bytes = Encoding.ASCII.GetBytes(line);
        evidence.Write(bytes, 0, bytes.Length);
        evidence.Flush();
    }

    /// <summary>出错、完成、域重载或退出都释放句柄；永不补写缺失的证据。</summary>
    private static void Stop()
    {
        EditorApplication.update -= PollRequest;
        AssemblyReloadEvents.beforeAssemblyReload -= Stop;
        EditorApplication.quitting -= Stop;
        CompilationPipeline.compilationStarted -= OnBegin;
        CompilationPipeline.compilationFinished -= OnEnd;
        compilationContext = null;
        var stream = evidence;
        evidence = null;
        try { stream?.Dispose(); }
        catch (IOException) { /* 写入失败保持缺证，不能重开路径。 */ }
    }

    private static void FailClosed() { SessionState.SetBool(SpentKey, true); Stop(); }

    /// <summary>对照 Editor 实际生效的 GI 目录；启动参数不能作为证据。</summary>
    private static void VerifyGi()
    {
        var property = typeof(Lightmapping).GetProperty("diskCachePath", BindingFlags.Static | BindingFlags.NonPublic);
        if (!string.Equals(SlashPath(property?.GetValue(null) as string).TrimEnd('/'), SlashPath(expectedGi), StringComparison.OrdinalIgnoreCase))
            throw new IOException("P1 direct effective GI path not verified");
        AssertPlainDirectory(new DirectoryInfo(expectedGi));
    }

    /// <summary>先从盘根验证父组件，不遍历检测到的重解析点。</summary>
    private static void AssertPlainDirectory(DirectoryInfo directory)
    {
        if (directory.Parent != null) AssertPlainDirectory(directory.Parent);
        var kind = File.GetAttributes(directory.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint);
        if (kind != FileAttributes.Directory) throw new IOException("P1 direct path is not a plain directory");
    }

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try { attributes = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { attributes = default; return false; }
    }

    private static string SlashPath(string path) => (path ?? string.Empty).Replace('\\', '/');
    private static bool IsGateFailure(Exception ex) => ex is IOException || ex is UnauthorizedAccessException ||
        ex is TargetInvocationException || ex is ArgumentException || ex is InvalidOperationException;
}
