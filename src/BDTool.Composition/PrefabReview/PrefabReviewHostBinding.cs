using System;
using System.Collections.Generic;
using System.Linq;
using BDTool.Contracts.Operations;
using BDTool.Operations.Catalog;

namespace BDTool.Composition.PrefabReview;

/// <summary>
/// 把可信宿主配置解析成一次运行时专用的命令与路由。这里只负责准入和目录投影，
/// 执行仍由 <see cref="IsolatedPrefabRemovalRoute"/> 完成，不伪造普通 Handler。
/// </summary>
internal sealed class PrefabReviewHostBinding
{
    /// <summary>仅在本次运行时目录中出现的隔离移除命令。</summary>
    internal const string OperationId = "unity.component.remove";

    /// <summary>与四项选项一一对应的宿主环境变量；只在选项全部留空时整体读取。</summary>
    private const string ProjectEnvironment = "BDTOOL_PREFAB_REVIEW_PROJECT";
    private const string RootEnvironment = "BDTOOL_PREFAB_REVIEW_ROOT";
    private const string EditorEnvironment = "BDTOOL_PREFAB_REVIEW_EDITOR";
    private const string EditorSha256Environment = "BDTOOL_PREFAB_REVIEW_EDITOR_SHA256";

    private const string InputSchemaJson = """
        {
          "type": "object",
          "oneOf": [
            {
              "properties": {
                "phase": { "const": "preview" },
                "assetPath": { "type": "string", "pattern": "^Assets/.+\\.prefab$" },
                "guid": { "type": "string", "pattern": "^[0-9a-f]{32}$" },
                "rootId": { "type": "string" },
                "transformId": { "type": "string" },
                "colliderId": { "type": "string" }
              },
              "required": ["phase", "assetPath", "guid", "rootId", "transformId", "colliderId"],
              "additionalProperties": false
            },
            {
              "properties": {
                "phase": { "const": "confirm" },
                "receiptId": { "type": "string", "pattern": "^[0-9a-f]{64}$" }
              },
              "required": ["phase", "receiptId"],
              "additionalProperties": false
            }
          ]
        }
        """;

    // 结果按 CLI/MCP 共用的 OperationResult 信封描述：成功携带审查数据，
    // 失败时 data 为空对象、错误进入 errors，因此 data 字段本身不设 required。
    private const string ResultSchemaJson = """
        {
          "type": "object",
          "required": ["status", "data"],
          "additionalProperties": true,
          "properties": {
            "status": { "type": "string", "enum": ["completed", "failed", "cancelled", "uncertain"] },
            "data": {
              "type": "object",
              "properties": {
                "phase": { "type": "string" },
                "auditId": { "type": "string" },
                "auditDirectory": { "type": "string" },
                "candidateSha256": { "type": "string" },
                "summary": { "type": "string" },
                "receiptId": { "type": ["string", "null"] },
                "expiresAt": { "type": ["string", "null"] },
                "diffPath": { "type": ["string", "null"] }
              }
            },
            "changedAssets": { "type": "array" },
            "warnings": { "type": "array" },
            "errors": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["code", "message", "stage", "retryable"],
                "properties": {
                  "code": { "type": "string" },
                  "message": { "type": "string" },
                  "stage": { "type": "string" },
                  "retryable": { "type": "boolean" },
                  "details": { "type": "object" }
                }
              }
            },
            "artifacts": { "type": "array" },
            "proof": { "type": "object" },
            "next": { "type": ["object", "null"] }
          }
        }
        """;

    private PrefabReviewHostBinding(IsolatedPrefabRemovalRoute route, IOperationCatalog catalog)
    {
        Route = route;
        Catalog = catalog;
    }

    /// <summary>专用网关入口；与动态目录描述符来自同一次成功绑定。</summary>
    internal IsolatedPrefabRemovalRoute Route { get; }

    /// <summary>包含固定移除描述符的本次运行时目录视图。</summary>
    internal IOperationCatalog Catalog { get; }

    /// <summary>
    /// 未完整配置时返回空，保持原目录和网关装配不变。四项选项与四个环境变量互不混搭：
    /// 任一选项非空时只认选项，全部选项为空时才整体读取环境变量；任何一组缺项都只关闭
    /// 该能力。保留 ID 的冲突检查先于配置解析，避免自定义目录与本绑定语义重叠。
    /// </summary>
    internal static PrefabReviewHostBinding? TryCreate(
        BDToolCompositionOptions options,
        string runtimeProjectPath,
        OperationCatalog baseCatalog)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(baseCatalog);

        // 保留 ID 由本绑定独占：先于任何配置判断拒绝，防止自定义目录被静默覆盖。
        if (baseCatalog.Find(OperationId) is not null)
        {
            throw new InvalidOperationException(
                $"自定义操作目录已声明 {OperationId}，拒绝由隔离审查宿主配置覆盖。");
        }

        var binding = ResolveBinding(options);
        if (binding is null) return null;
        if (!MatchesRuntimeProject(binding.ProjectPath, runtimeProjectPath)) return null;

        IsolatedPrefabRemovalRoute route;
        try
        {
            route = new IsolatedPrefabRemovalRoute(
                binding.ProjectPath,
                binding.RootPath,
                binding.EditorPath,
                binding.EditorSha256);
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            // 配置来自宿主启动环境；无效绑定只关闭该可选能力，不能让其他命令无法启动。
            return null;
        }

        // 复用既有目录类型校验描述符并保持只读快照，不自定义一次性的包装实现。
        var catalog = new OperationCatalog(
            baseCatalog.Version,
            baseCatalog.GetAll().Append(CreateDescriptor()));
        return new PrefabReviewHostBinding(route, catalog);
    }

    /// <summary>选项与环境变量是两条互斥来源；返回空表示未完整配置或存在缺项。</summary>
    private static PrefabBinding? ResolveBinding(BDToolCompositionOptions options)
    {
        string? project, root, editor, sha256;
        if (HasAnyOption(options))
        {
            project = options.PrefabReviewProjectPath;
            root = options.PrefabReviewRootPath;
            editor = options.PrefabReviewEditorPath;
            sha256 = options.PrefabReviewEditorSha256;
        }
        else
        {
            project = ReadEnvironment(ProjectEnvironment);
            root = ReadEnvironment(RootEnvironment);
            editor = ReadEnvironment(EditorEnvironment);
            sha256 = ReadEnvironment(EditorSha256Environment);
        }

        if (!AllPresent(project, root, editor, sha256)) return null;
        return new PrefabBinding(project!.Trim(), root!.Trim(), editor!.Trim(), sha256!.Trim());
    }

    private static bool HasAnyOption(BDToolCompositionOptions options) =>
        !string.IsNullOrWhiteSpace(options.PrefabReviewProjectPath)
        || !string.IsNullOrWhiteSpace(options.PrefabReviewRootPath)
        || !string.IsNullOrWhiteSpace(options.PrefabReviewEditorPath)
        || !string.IsNullOrWhiteSpace(options.PrefabReviewEditorSha256);

    private static string? ReadEnvironment(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool AllPresent(params string?[] values) =>
        values.All(value => !string.IsNullOrWhiteSpace(value));

    /// <summary>只比较规范绝对路径；工程绑定不能借用当前目录或大小写别名绕过运行时项目。</summary>
    private static bool MatchesRuntimeProject(string configuredProjectPath, string runtimeProjectPath)
    {
        try
        {
            if (!Path.IsPathFullyQualified(configuredProjectPath) || !Path.IsPathFullyQualified(runtimeProjectPath))
                return false;

            var configured = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredProjectPath));
            var runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeProjectPath));
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(configured, runtime, comparison);
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            return false;
        }
    }

    /// <summary>公开两阶段输入与 OperationResult 信封结果，但不把主机路径或票据写入目录。</summary>
    private static OperationDescriptor CreateDescriptor() => new()
    {
        Id = OperationId,
        Description = "在隔离副本中预览并移除 Prefab 根节点的默认 BoxCollider；不修改来源工程。",
        Effect = OperationEffects.Destructive,
        Environment = new List<string> { OperationEnvironments.Editor },
        RequiredCapabilities = new List<string>(),
        InputSchemaJson = InputSchemaJson,
        ResultSchemaJson = ResultSchemaJson,
        TimeoutSeconds = 60,
        Artifacts = new List<string>(),
        Implemented = true,
        Milestone = "M11",
        Availability = OperationAvailability.Available,
        Notes = "仅由可信宿主完整配置（四项选项或四个 BDTOOL_PREFAB_REVIEW_* 环境变量）并成功绑定固定审查根和 Unity Editor 时启用；确认结果写入项目外审计目录。"
    };

    private static bool Recoverable(Exception ex) =>
        ex is not (OutOfMemoryException or AccessViolationException or StackOverflowException);

    /// <summary>一次完整解析结果；来源已确定，不再与另一来源混合。</summary>
    private sealed record PrefabBinding(string ProjectPath, string RootPath, string EditorPath, string EditorSha256);
}
