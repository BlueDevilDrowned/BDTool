using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.IO;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>unity.script.create：在 Assets/ 下预览或创建规范化 C# 脚本。</summary>
public sealed class UnityScriptCreateHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityScriptCreate;

    private static readonly Regex IdentifierRegex = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] s_allowedProperties =
    [
        "assetPath",
        "name",
        "folder",
        "namespaceName",
        "baseClass",
        "sourceCode",
        "overwrite",
        "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string assetPath;
        string className;
        string namespaceName;
        string baseClass;
        string? customSource;
        bool overwrite;
        bool dryRun;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            var rawPath = OperationInputParser.GetNullableString(root, "assetPath")?.Trim().Replace('\\', '/');
            var rawName = OperationInputParser.GetNullableString(root, "name")?.Trim();
            var rawFolder = OperationInputParser.GetNullableString(root, "folder")?.Trim().Replace('\\', '/');
            namespaceName = OperationInputParser.GetNullableString(root, "namespaceName")?.Trim() ?? string.Empty;
            baseClass = OperationInputParser.GetNullableString(root, "baseClass")?.Trim() ?? "MonoBehaviour";
            customSource = OperationInputParser.GetNullableString(root, "sourceCode");
            overwrite = OperationInputParser.GetBoolean(root, "overwrite", false);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;

            if (!string.IsNullOrWhiteSpace(rawPath))
            {
                assetPath = rawPath;
                className = !string.IsNullOrWhiteSpace(rawName)
                    ? rawName
                    : Path.GetFileNameWithoutExtension(assetPath);
            }
            else if (!string.IsNullOrWhiteSpace(rawName))
            {
                className = rawName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    ? rawName[..^3]
                    : rawName;
                var folder = string.IsNullOrWhiteSpace(rawFolder) ? "Assets/Scripts" : rawFolder.TrimEnd('/');
                if (!folder.StartsWith("Assets", StringComparison.Ordinal))
                {
                    folder = "Assets/" + folder.TrimStart('/');
                }

                assetPath = folder + "/" + className + ".cs";
            }
            else
            {
                throw new OperationInputException("必须提供 assetPath 或 name。");
            }

            if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal)
                || !assetPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || assetPath.Contains("..", StringComparison.Ordinal))
            {
                throw new OperationInputException("assetPath 必须是 Assets/ 下的 .cs 文件路径。");
            }

            if (className.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                className = className[..^3];
            }

            if (!IdentifierRegex.IsMatch(className))
            {
                throw new OperationInputException($"'{className}' 不是合法的 C# 类标识符。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityScriptCreateData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var content = !string.IsNullOrWhiteSpace(customSource)
            ? customSource
            : BuildScriptTemplate(className, namespaceName, baseClass);

        var fpResult = await context.Workspace.FingerprintAsync(
            new WorkspaceFingerprintRequest
            {
                ProjectPath = request.ProjectPath,
                RelativePaths = new List<string> { assetPath }
            },
            cancellationToken).ConfigureAwait(false);
        var existing = fpResult.Files.FirstOrDefault();
        var alreadyExists = existing is { Exists: true };
        if (alreadyExists && !overwrite)
        {
            return OperationResults.Failure<UnityScriptCreateData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                $"脚本已存在且未允许 overwrite：{assetPath}");
        }

        if (alreadyExists && overwrite && !dryRun)
        {
            var existingContent = await context.Workspace.ReadAsync(
                new WorkspaceReadRequest
                {
                    ProjectPath = request.ProjectPath,
                    RelativePath = assetPath
                },
                cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(existing!.Sha256)
                && !string.Equals(existingContent.Sha256, existing.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return OperationResults.Failure<UnityScriptCreateData>(
                    ErrorCodes.PreconditionFailed,
                    "workspace",
                    $"脚本在备份前已被外部修改：{assetPath}");
            }

            try
            {
                var projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
                var safeFileName = Path.GetFileName(assetPath);
                var backupRel = string.Create(
                    CultureInfo.InvariantCulture,
                    $".bdtool/backups/scripts/{safeFileName}.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.bak");
                var backupAbs = PathPolicy.ResolveRelativePath(projectRoot, backupRel);
                PathPolicy.EnsureNoReparsePoint(projectRoot, backupAbs);
                await AtomicFile.WriteAsync(
                    backupAbs,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(existingContent.Content),
                    overwrite: true,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PathPolicyException ex)
            {
                return OperationResults.Failure<UnityScriptCreateData>(ErrorCodes.InvalidArgument, "workspace", ex.Message);
            }
        }

        var writeResult = await context.Workspace.ApplyAsync(
            new WorkspaceChangeRequest
            {
                ProjectPath = request.ProjectPath,
                RelativePath = assetPath,
                Content = content,
                ExpectedSha256 = alreadyExists ? existing!.Sha256 : null,
                CreateIfMissing = !alreadyExists,
                DryRun = dryRun
            },
            cancellationToken).ConfigureAwait(false);

        if (!dryRun)
        {
            var verifyFp = await context.Workspace.FingerprintAsync(
                new WorkspaceFingerprintRequest
                {
                    ProjectPath = request.ProjectPath,
                    RelativePaths = new List<string> { assetPath }
                },
                cancellationToken).ConfigureAwait(false);
            var verifiedFile = verifyFp.Files.FirstOrDefault();
            if (verifiedFile is not { Exists: true }
                || !string.Equals(verifiedFile.Sha256, writeResult.NewSha256, StringComparison.OrdinalIgnoreCase))
            {
                return OperationResults.Failure<UnityScriptCreateData>(
                    ErrorCodes.ExecutionFailed,
                    "workspace",
                    $"脚本写入后回读校验失败：{assetPath}");
            }
        }

        var data = new UnityScriptCreateData
        {
            AssetPath = assetPath,
            ClassName = className,
            NamespaceName = namespaceName,
            BaseClass = baseClass,
            Sha256 = writeResult.NewSha256,
            DryRun = dryRun,
            Created = !dryRun && !alreadyExists,
            Overwrote = !dryRun && alreadyExists,
            RequiresRecompile = !dryRun,
            Message = dryRun
                ? $"Dry-run 预览：将在 {assetPath} 生成类 {className}。"
                : $"已写入脚本 {assetPath}，请执行 unity.script.recompile 使类型生效。",
            ChangedAssets = !dryRun ? new List<string> { assetPath } : new List<string>()
        };

        var result = new OperationResult<UnityScriptCreateData>
        {
            Status = OperationStatus.Completed,
            Data = data
        };
        if (!dryRun)
        {
            result.ChangedAssets.Add(assetPath);
        }

        return result;
    }

    private static string BuildScriptTemplate(string className, string namespaceName, string baseClass)
    {
        var sb = new StringBuilder();
        sb.AppendLine("using UnityEngine;");
        sb.AppendLine();
        var indent = string.Empty;
        if (!string.IsNullOrWhiteSpace(namespaceName))
        {
            sb.AppendLine("namespace " + namespaceName);
            sb.AppendLine("{");
            indent = "    ";
        }

        var inheritance = string.IsNullOrWhiteSpace(baseClass) || string.Equals(baseClass, "Plain", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : " : " + baseClass;
        sb.AppendLine($"{indent}public class {className}{inheritance}");
        sb.AppendLine($"{indent}{{");
        if (string.Equals(baseClass, "MonoBehaviour", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"{indent}    private void Start()");
            sb.AppendLine($"{indent}    {{");
            sb.AppendLine($"{indent}    }}");
        }
        sb.AppendLine($"{indent}}}");

        if (!string.IsNullOrWhiteSpace(namespaceName))
        {
            sb.AppendLine("}");
        }

        return sb.ToString();
    }
}

/// <summary>unity.script.recompile：触发 Unity 资产刷新与脚本编译，等待完成或报告编译错误。</summary>
public sealed class UnityScriptRecompileHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityScriptRecompile;
    private static readonly string[] s_allowedProperties = ["focus", "timeoutSeconds"];
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly IRuntimeEditorProviderSlot? _editorSlot;

    public UnityScriptRecompileHandler(IRuntimeEditorProviderSlot? editorSlot = null)
    {
        _editorSlot = editorSlot;
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        bool focus;
        int timeoutSeconds;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            focus = OperationInputParser.GetBoolean(doc.RootElement, "focus", false);
            timeoutSeconds = OperationInputParser.GetInt32(doc.RootElement, "timeoutSeconds", 120);
            if (timeoutSeconds is < 5 or > 600)
            {
                throw new OperationInputException("timeoutSeconds 必须在 5 到 600 之间。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityScriptRecompileData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    OperationId = StableOperationId,
                    ProjectPath = request.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { focus, timeoutSeconds }, SerializerOptions),
                    DryRun = false,
                    Mutating = true,
                    WriteScope = new List<string> { "Temp/recompile" },
                    TimeoutSeconds = timeoutSeconds
                },
                cancellationToken).ConfigureAwait(false);
            var editorResult = await Stage67EditorHelpers.WaitEditorCompletionAsync(context.Editor, handle, timeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (editorResult.Status != OperationStatus.Completed || string.IsNullOrWhiteSpace(editorResult.OutputJson))
            {
                return Stage67EditorHelpers.BuildEditorFailure<UnityScriptRecompileData>(editorResult, "editor.recompile");
            }

            var data = JsonSerializer.Deserialize<UnityScriptRecompileData>(editorResult.OutputJson, SerializerOptions)
                       ?? new UnityScriptRecompileData { Status = "completed", Compiled = true };
            var res = new OperationResult<UnityScriptRecompileData>
            {
                Status = data.Failed || data.CompilationFailed ? OperationStatus.Failed : OperationStatus.Completed,
                Data = data
            };
            if (res.Status == OperationStatus.Failed)
            {
                res.Errors.Add(new KernelError
                {
                    Code = ErrorCodes.ExecutionFailed,
                    Stage = "unity.script.recompile",
                    Message = data.Message,
                    Retryable = false
                });
            }
            else
            {
                await Stage67EditorHelpers.TryRefreshEditorSlotAsync(_editorSlot, request.ProjectPath, cancellationToken)
                    .ConfigureAwait(false);
            }

            return res;
        }
        catch (EditorException ex)
        {
            return OperationResults.Failure<UnityScriptRecompileData>(ex.Code, "editor.recompile", ex.Message);
        }
    }
}

/// <summary>unity.script.attach：将已编译 MonoBehaviour 脚本挂载到目标场景 GameObject。</summary>
public sealed class UnityScriptAttachHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityScriptAttach;
    private static readonly string[] s_allowedProperties = ["target", "scriptPath", "typeName", "dryRun"];
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string target;
        string? scriptPath;
        string? typeName;
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            target = OperationInputParser.RequireString(root, "target").Trim();
            scriptPath = OperationInputParser.GetNullableString(root, "scriptPath")?.Trim().Replace('\\', '/');
            typeName = OperationInputParser.GetNullableString(root, "typeName")?.Trim();
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;

            if (string.IsNullOrWhiteSpace(scriptPath) && string.IsNullOrWhiteSpace(typeName))
            {
                throw new OperationInputException("必须提供 scriptPath 或 typeName 之一。");
            }
            if (!string.IsNullOrWhiteSpace(scriptPath) && !string.IsNullOrWhiteSpace(typeName))
            {
                throw new OperationInputException("scriptPath 与 typeName 只能二选一。");
            }
            if (!string.IsNullOrWhiteSpace(scriptPath)
                && (!scriptPath.StartsWith("Assets/", StringComparison.Ordinal)
                    || !scriptPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    || scriptPath.Contains("..", StringComparison.Ordinal)))
            {
                throw new OperationInputException("scriptPath 必须是 Assets/ 下的 .cs 文件。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityScriptAttachData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    OperationId = StableOperationId,
                    ProjectPath = request.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { target, scriptPath, typeName, dryRun }, SerializerOptions),
                    DryRun = dryRun,
                    Mutating = true,
                    WriteScope = new List<string> { "scene:" + target },
                    TimeoutSeconds = 30
                },
                cancellationToken).ConfigureAwait(false);
            var editorResult = await Stage67EditorHelpers.WaitEditorCompletionAsync(context.Editor, handle, 30, cancellationToken)
                .ConfigureAwait(false);
            if (editorResult.Status != OperationStatus.Completed || string.IsNullOrWhiteSpace(editorResult.OutputJson))
            {
                return Stage67EditorHelpers.BuildEditorFailure<UnityScriptAttachData>(editorResult, "editor.script.attach");
            }

            var data = JsonSerializer.Deserialize<UnityScriptAttachData>(editorResult.OutputJson, SerializerOptions)
                       ?? new UnityScriptAttachData { Target = target, DryRun = dryRun };
            return new OperationResult<UnityScriptAttachData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }
        catch (EditorException ex)
        {
            return OperationResults.Failure<UnityScriptAttachData>(ex.Code, "editor.script.attach", ex.Message);
        }
    }
}

/// <summary>workflow.author-script：闭环创建 C# 脚本 → 触发编译 → 可选挂载到目标 → 写验证报告。</summary>
public sealed class AuthorScriptWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.author-script";
    private static readonly string[] s_allowedProperties =
    [
        "assetPath",
        "name",
        "folder",
        "namespaceName",
        "baseClass",
        "sourceCode",
        "overwrite",
        "target",
        "dryRun"
    ];
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? target;
        bool dryRun;
        Dictionary<string, object?> createPayload;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            target = OperationInputParser.GetNullableString(root, "target")?.Trim();
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            createPayload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["dryRun"] = dryRun
            };
            foreach (var key in new[] { "assetPath", "name", "folder", "namespaceName", "baseClass", "sourceCode" })
            {
                var v = OperationInputParser.GetNullableString(root, key);
                if (v is not null) createPayload[key] = v;
            }
            createPayload["overwrite"] = OperationInputParser.GetBoolean(root, "overwrite", false);
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityAuthorScriptWorkflowData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        // Step 1: Create script
        var createRes = await new UnityScriptCreateHandler().ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScriptCreate,
                ProjectPath = request.ProjectPath,
                InputJson = JsonSerializer.Serialize(createPayload, SerializerOptions),
                DryRun = dryRun
            },
            context,
            cancellationToken).ConfigureAwait(false);
        if (createRes is not OperationResult<UnityScriptCreateData> created || created.Status != OperationStatus.Completed)
        {
            var err = createRes.Errors.FirstOrDefault();
            return OperationResults.Failure<UnityAuthorScriptWorkflowData>(
                err?.Code ?? ErrorCodes.ExecutionFailed,
                "create",
                err?.Message ?? "创建脚本失败。");
        }

        var data = new UnityAuthorScriptWorkflowData
        {
            AssetPath = created.Data.AssetPath,
            ClassName = created.Data.ClassName,
            Target = target ?? string.Empty,
            DryRun = dryRun
        };

        if (dryRun)
        {
            data.Message = $"Dry-run 预览：将创建 {data.AssetPath}、触发编译" +
                           (string.IsNullOrWhiteSpace(target) ? "。" : $"并挂载到 {target}。");
            return new OperationResult<UnityAuthorScriptWorkflowData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }

        // Step 2: Recompile
        var compileRes = await new UnityScriptRecompileHandler().ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScriptRecompile,
                ProjectPath = request.ProjectPath,
                InputJson = "{\"timeoutSeconds\":180}",
                DryRun = false,
                TimeoutSeconds = 180
            },
            context,
            cancellationToken).ConfigureAwait(false);
        if (compileRes is not OperationResult<UnityScriptRecompileData> compiled || compiled.Status != OperationStatus.Completed)
        {
            data.FailedStage = "recompile";
            data.Errors = (compileRes as OperationResult<UnityScriptRecompileData>)?.Data.Errors ?? compileRes.Errors.Select(e => e.Message).ToList();
            data.Message = "脚本创建成功，但 Unity 编译未通过。";
            var fail = OperationResults.Failure<UnityAuthorScriptWorkflowData>(ErrorCodes.ExecutionFailed, "recompile", data.Message);
            fail.Data = data;
            fail.ChangedAssets.Add(data.AssetPath);
            return fail;
        }

        data.Compiled = true;

        // Step 3: Optional Attach
        if (!string.IsNullOrWhiteSpace(target))
        {
            var attachRes = await new UnityScriptAttachHandler().ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.UnityScriptAttach,
                    ProjectPath = request.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { target, scriptPath = data.AssetPath, dryRun = false }, SerializerOptions),
                    DryRun = false
                },
                context,
                cancellationToken).ConfigureAwait(false);
            if (attachRes.Status != OperationStatus.Completed)
            {
                data.FailedStage = "attach";
                data.Errors = attachRes.Errors.Select(e => e.Message).ToList();
                data.Message = "脚本已创建并编译，但挂载失败。";
                var fail = OperationResults.Failure<UnityAuthorScriptWorkflowData>(
                    attachRes.Errors.FirstOrDefault()?.Code ?? ErrorCodes.ExecutionFailed,
                    "attach",
                    data.Message);
                fail.Data = data;
                fail.ChangedAssets.Add(data.AssetPath);
                return fail;
            }

            data.Attached = true;
        }

        data.Verified = true;
        data.Message = $"闭环完成：已创建 {data.AssetPath} 并编译通过" +
                       (data.Attached ? $"，已挂载到 {data.Target}。" : "。");

        var final = new OperationResult<UnityAuthorScriptWorkflowData>
        {
            Status = OperationStatus.Completed,
            Data = data
        };
        final.ChangedAssets.Add(data.AssetPath);
        if (context.Artifacts is not null)
        {
            var artifact = await Stage67EditorHelpers.TryWriteJsonArtifactAsync(
                context.Artifacts,
                "author-script-report.json",
                data,
                cancellationToken).ConfigureAwait(false);
            if (artifact is not null)
            {
                data.ReportArtifact = artifact;
                final.Artifacts.Add(artifact);
            }
        }

        return final;
    }
}

/// <summary>unity.asset.find：检索项目资产（Editor 在线优先走 AssetDatabase，离线回退磁盘 Assets 扫描）。</summary>
public sealed class UnityAssetFindHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAssetFind;
    private static readonly string[] s_allowedProperties = ["query", "assetType", "folder", "limit"];
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string query;
        string assetType;
        string folder;
        int limit;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            query = OperationInputParser.GetNullableString(root, "query")?.Trim() ?? string.Empty;
            assetType = OperationInputParser.GetNullableString(root, "assetType")?.Trim() ?? string.Empty;
            folder = (OperationInputParser.GetNullableString(root, "folder")?.Trim() ?? "Assets").Replace('\\', '/');
            limit = OperationInputParser.GetInt32(doc.RootElement, "limit", 50);
            if (limit is < 1 or > 500)
            {
                throw new OperationInputException("limit 必须在 1 到 500 之间。");
            }
            if (!folder.StartsWith("Assets", StringComparison.Ordinal) || folder.Contains("..", StringComparison.Ordinal))
            {
                throw new OperationInputException("folder 必须位于 Assets 下。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityAssetFindData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        // 在线 Editor 优先
        try
        {
            var status = await context.Editor.GetStatusAsync(
                new EditorStatusRequest { ProjectPath = request.ProjectPath },
                cancellationToken).ConfigureAwait(false);
            if (string.Equals(status.State, "ready", StringComparison.OrdinalIgnoreCase))
            {
                var handle = await context.Editor.SubmitAsync(
                    new EditorOperationRequest
                    {
                        OperationId = StableOperationId,
                        ProjectPath = request.ProjectPath,
                        InputJson = JsonSerializer.Serialize(new { query, assetType, folder, limit }, SerializerOptions),
                        DryRun = false,
                        Mutating = false,
                        TimeoutSeconds = 30
                    },
                    cancellationToken).ConfigureAwait(false);
                var editorRes = await Stage67EditorHelpers.WaitEditorCompletionAsync(context.Editor, handle, 30, cancellationToken)
                    .ConfigureAwait(false);
                if (editorRes.Status == OperationStatus.Completed && !string.IsNullOrWhiteSpace(editorRes.OutputJson))
                {
                    var data = JsonSerializer.Deserialize<UnityAssetFindData>(editorRes.OutputJson, SerializerOptions);
                    if (data is not null)
                    {
                        PopulateMissingFileSizes(request.ProjectPath, data);
                        return new OperationResult<UnityAssetFindData>
                        {
                            Status = OperationStatus.Completed,
                            Data = data
                        };
                    }
                }
            }
        }
        catch (EditorException)
        {
            // 离线或单方不支持时回退到本地 Assets/ 扫描
        }

        return ScanAssetsLocally(request.ProjectPath, query, assetType, folder, limit);
    }

    private static void PopulateMissingFileSizes(string projectPath, UnityAssetFindData data)
    {
        if (data.Items is null || data.Items.Count == 0 || string.IsNullOrWhiteSpace(projectPath))
        {
            return;
        }

        string projectRoot;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        }
        catch (PathPolicyException)
        {
            return;
        }

        foreach (var item in data.Items)
        {
            if (item is null || item.SizeBytes > 0 || string.IsNullOrWhiteSpace(item.AssetPath))
            {
                continue;
            }

            try
            {
                var abs = PathPolicy.ResolveRelativePath(projectRoot, item.AssetPath);
                if (File.Exists(abs))
                {
                    item.SizeBytes = new FileInfo(abs).Length;
                }
            }
            catch (Exception ex) when (ex is PathPolicyException or IOException or UnauthorizedAccessException)
            {
                // 忽略外部虚拟路径（如 Packages/）或瞬态文件访问异常，保留原始 SizeBytes。
            }
        }
    }

    private static OperationResult<UnityAssetFindData> ScanAssetsLocally(
        string projectPath,
        string query,
        string assetType,
        string folder,
        int limit)
    {
        var data = new UnityAssetFindData
        {
            Source = "workspace",
            Query = query,
            AssetType = assetType,
            Folder = folder
        };

        try
        {
            var projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
            var folderAbs = PathPolicy.ResolveRelativePath(projectRoot, folder);
            if (!Directory.Exists(folderAbs))
            {
                return new OperationResult<UnityAssetFindData> { Status = OperationStatus.Completed, Data = data };
            }

            foreach (var file in Directory.EnumerateFiles(folderAbs, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetRelativePath(projectRoot, file).Replace('\\', '/');
                var fileName = Path.GetFileNameWithoutExtension(file);
                var inferredType = InferAssetTypeFromExtension(Path.GetExtension(file));
                if (!string.IsNullOrWhiteSpace(query) && !rel.Contains(query, StringComparison.OrdinalIgnoreCase) && !fileName.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var normalizedRequestedType = assetType.Trim().ToLowerInvariant() switch
                {
                    "script" => "MonoScript",
                    "scene" => "SceneAsset",
                    "animator" => "AnimatorController",
                    _ => assetType.Trim()
                };
                if (!string.IsNullOrWhiteSpace(normalizedRequestedType) && !string.Equals(inferredType, normalizedRequestedType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fi = new FileInfo(file);
                data.Items.Add(new UnityAssetFindItem
                {
                    AssetPath = rel,
                    Name = fileName,
                    AssetType = inferredType,
                    SizeBytes = fi.Length
                });
                if (data.Items.Count >= limit) break;
            }

            data.TotalCount = data.Items.Count;
            return new OperationResult<UnityAssetFindData> { Status = OperationStatus.Completed, Data = data };
        }
        catch (PathPolicyException ex)
        {
            return OperationResults.Failure<UnityAssetFindData>(ErrorCodes.InvalidArgument, "workspace", ex.Message);
        }
    }

    private static string InferAssetTypeFromExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".cs" => "MonoScript",
        ".prefab" => "Prefab",
        ".unity" => "SceneAsset",
        ".mat" => "Material",
        ".controller" => "AnimatorController",
        ".anim" => "AnimationClip",
        ".shader" => "Shader",
        ".asset" => "ScriptableObject",
        ".png" or ".jpg" or ".jpeg" or ".tga" => "Texture2D",
        _ => "Object"
    };
}

/// <summary>unity.gameobject.component-remove：从场景 GameObject 安全移除非 Transform 组件并回读验证。</summary>
public sealed class UnityGameObjectComponentRemoveHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityGameObjectComponentRemove;
    private static readonly string[] s_allowedProperties = ["target", "componentType", "dryRun"];
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string target;
        string componentType;
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            target = OperationInputParser.RequireString(root, "target").Trim();
            componentType = OperationInputParser.RequireString(root, "componentType").Trim();
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;

            if (string.Equals(componentType, "Transform", StringComparison.OrdinalIgnoreCase)
                || string.Equals(componentType, "UnityEngine.Transform", StringComparison.OrdinalIgnoreCase)
                || string.Equals(componentType, "RectTransform", StringComparison.OrdinalIgnoreCase))
            {
                throw new OperationInputException("禁止移除 Transform / RectTransform 核心组件。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityComponentRemoveData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    OperationId = StableOperationId,
                    ProjectPath = request.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { target, componentType, dryRun }, SerializerOptions),
                    DryRun = dryRun,
                    Mutating = true,
                    WriteScope = new List<string> { "scene:" + target },
                    TimeoutSeconds = 30
                },
                cancellationToken).ConfigureAwait(false);
            var editorRes = await Stage67EditorHelpers.WaitEditorCompletionAsync(context.Editor, handle, 30, cancellationToken)
                .ConfigureAwait(false);
            if (editorRes.Status != OperationStatus.Completed || string.IsNullOrWhiteSpace(editorRes.OutputJson))
            {
                return Stage67EditorHelpers.BuildEditorFailure<UnityComponentRemoveData>(editorRes, "editor.component.remove");
            }

            var data = JsonSerializer.Deserialize<UnityComponentRemoveData>(editorRes.OutputJson, SerializerOptions)
                       ?? new UnityComponentRemoveData { Target = target, ComponentType = componentType, DryRun = dryRun };
            return new OperationResult<UnityComponentRemoveData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }
        catch (EditorException ex)
        {
            return OperationResults.Failure<UnityComponentRemoveData>(ex.Code, "editor.component.remove", ex.Message);
        }
    }
}

internal static class Stage67EditorHelpers
{
    public static async Task<EditorOperationResult> WaitEditorCompletionAsync(
        IEditorKernel editor,
        OperationHandle handle,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(timeoutSeconds, 5, 600));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await editor.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
            if (result.Status is not (OperationStatus.Queued or OperationStatus.Running))
            {
                return result;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return new EditorOperationResult
                {
                    Handle = new OperationHandle { JobId = handle.JobId, Status = OperationStatus.Uncertain },
                    Status = OperationStatus.Uncertain,
                    Errors = new List<KernelError>
                    {
                        new()
                        {
                            Code = ErrorCodes.Timeout,
                            Stage = "editor",
                            Message = "等待 Editor 执行超时。",
                            Retryable = false
                        }
                    }
                };
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
    }

    public static OperationResult<T> BuildEditorFailure<T>(EditorOperationResult editorResult, string stage)
        where T : new()
    {
        var first = editorResult.Errors.FirstOrDefault();
        var code = first?.Code ?? ErrorCodes.ExecutionFailed;
        var message = first?.Message ?? "Editor 执行失败。";
        var status = editorResult.Status == OperationStatus.Cancelled
            ? OperationStatus.Cancelled
            : editorResult.Status == OperationStatus.Uncertain
                ? OperationStatus.Uncertain
                : OperationStatus.Failed;
        return OperationResults.Failure<T>(code, stage, message, status);
    }

    public static async Task<ArtifactReference?> TryWriteJsonArtifactAsync<T>(
        IArtifactStore artifacts,
        string fileName,
        T payload,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            return await artifacts.WriteAsync(
                new ArtifactWriteRequest
                {
                    FileName = fileName,
                    ContentType = "application/json",
                    Content = Encoding.UTF8.GetBytes(json)
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public static async Task TryRefreshEditorSlotAsync(
        IRuntimeEditorProviderSlot? editorSlot,
        string? projectPath,
        CancellationToken cancellationToken)
    {
        if (editorSlot is null)
        {
            return;
        }

        try
        {
            await editorSlot.RefreshAsync(projectPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Provider 热刷新失败不阻断已成功完成的包/编译操作。
        }
    }
}
