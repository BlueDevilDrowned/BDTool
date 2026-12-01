using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

/// <summary>仅供 Official 预导入进程显式调用；在线重开时不会自动执行。</summary>
public static class OfficialPreimportWitness
{
    /// <summary>查证本轮实际项目、版本、GI 和已编译的夹具后，写一个仓外固定标志。</summary>
    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        var project = Normalize(Environment.GetEnvironmentVariable("BDTOOL_OFFICIAL_PREIMPORT_PROJECT"));
        if (!Application.isBatchMode || Application.unityVersion != "6000.6.0f1" ||
            Array.FindAll(args, arg => string.Equals(arg, "-quit", StringComparison.OrdinalIgnoreCase)).Length != 1 ||
            ReadArgument(args, "-executeMethod") != "OfficialPreimportWitness.Run" ||
            !Regex.IsMatch(project, @"\AE:/AI/BDTools/M7TestArea/p1-console-sample/[0-9a-f]{32}/UnityProject\z", RegexOptions.CultureInvariant) ||
            !SamePath(Normalize(ReadArgument(args, "-projectPath")), project) ||
            !SamePath(Normalize(Application.dataPath), project + "/Assets"))
        {
            throw new InvalidOperationException("Official preimport project, version, or launch mode not verified");
        }

        var run = Path.GetDirectoryName(project);
        var expectedGi = Path.Combine(run, "gi");
        var phase = Path.Combine(run, "preimport");
        AssertPlainDirectoryChain(Path.Combine(project, "Assets"));
        AssertPlainDirectoryChain(expectedGi);
        AssertPlainDirectoryChain(phase);

        var giProperty = typeof(Lightmapping).GetProperty("diskCachePath", BindingFlags.NonPublic | BindingFlags.Static);
        var actualGi = Normalize(giProperty?.GetValue(null) as string).TrimEnd('/');
        if (!SamePath(actualGi, Normalize(expectedGi)))
            throw new InvalidOperationException("Official preimport effective GI path not verified");
        if (EditorApplication.isCompiling || EditorApplication.isUpdating ||
            AssetDatabase.LoadAssetAtPath<MonoScript>("Assets/B2Subject.cs") == null ||
            !HasCompiledSubject())
            throw new InvalidOperationException("Official preimport asset or compile readiness not verified");

        var content = Encoding.ASCII.GetBytes("P1_OFFICIAL_PREIMPORT_OK\n");
        using (var witness = new FileStream(Path.Combine(phase, "ready"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            witness.Write(content, 0, content.Length);
    }

    /// <summary>只接受本域已加载的项目程序集中的编译类型；导入 MonoScript 资产本身不是编译证据。</summary>
    private static bool HasCompiledSubject()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!assembly.IsDynamic && assembly.GetName().Name == "Assembly-CSharp" &&
                assembly.GetType("B2Subject", throwOnError: false, ignoreCase: false) != null)
                return true;
        }
        return false;
    }

    /// <summary>只接受恰好出现一次的标准参数，不推断重复参数的优先级。</summary>
    private static string ReadArgument(string[] args, string name)
    {
        int index = -1;
        for (int i = 1; i < args.Length; i++)
        {
            if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) continue;
            if (index != -1 || i + 1 == args.Length) throw new InvalidOperationException("Invalid Official preimport option");
            index = i;
        }
        if (index == -1) throw new InvalidOperationException("Missing Official preimport option");
        return args[index + 1];
    }

    /// <summary>先从盘根逐级验证，不访问重解析目录下的子项。</summary>
    private static void AssertPlainDirectoryChain(string path)
    {
        var chain = new Stack<string>();
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            chain.Push(dir.FullName);
        foreach (var segment in chain)
        {
            var kind = File.GetAttributes(segment) & (FileAttributes.Directory | FileAttributes.ReparsePoint);
            if (kind != FileAttributes.Directory) throw new IOException("Official preimport directory is not a plain directory");
        }
    }

    private static string Normalize(string path) => (path ?? string.Empty).Replace('\\', '/');
    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
