using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Core;
using BDTool.Core.Activity;
using BDTool.Core.Capabilities;
using BDTool.Core.Workspace;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Projects;

/// <summary>
/// project.context：返回项目事实与可用的 Editor Provider 状态。项目目录缺失返回
/// PROJECT_NOT_FOUND；Editor 未连接不是失败。Provider 异常只降级为未连接，
/// 不用推测状态覆盖真实失败。
/// </summary>
public sealed class ProjectContextHandler : IOperationHandler
{
    public const string StableOperationId = "project.context";

    private const string ProjectVersionRelativePath = "ProjectSettings/ProjectVersion.txt";

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        bool compact;
        try
        {
            using var input = OperationInputParser.ParseObject(request.InputJson, "compact");
            compact = OperationInputParser.GetBoolean(input.RootElement, "compact", false);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<ProjectContextData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var projectPath = request.ProjectPath ?? string.Empty;
        if (!Directory.Exists(projectPath))
        {
            return OperationResults.Failure<ProjectContextData>(
                ErrorCodes.ProjectNotFound,
                "project",
                "项目目录不存在：" + projectPath + "。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["projectPath"] = projectPath
                });
        }

        var unityVersion = await TryReadUnityVersionAsync(projectPath, cancellationToken).ConfigureAwait(false);
        var data = new ProjectContextData
        {
            ProjectPath = Path.GetFullPath(projectPath),
            ProjectExists = true,
            UnityVersion = unityVersion,
            Editor = new ProjectEditorContext
            {
                Connected = false,
                Status = "not-connected",
                Message = "当前未连接 Unity Editor。"
            },
            ActivityLimits = new ProjectActivityLimits
            {
                LargeContentThresholdBytes = ActivityPolicy.LargeContentThresholdBytes,
                RetentionDays = ActivityPolicy.DefaultRetentionDays
            },
            WorkflowGuidance = compact ? null : CreateStandardWorkflowGuidance(),
            Collaboration = await BuildCollaborationContextAsync(projectPath, cancellationToken).ConfigureAwait(false),
            AuthorizedExternalRoots = ExternalReadRootsStore.LoadAuthorizedRoots(projectPath).ToList()
        };

        try
        {
            data.Providers.Add(await context.Workspace.DescribeAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WorkspaceException exception)
        {
            return OperationResults.FromWorkspaceException<ProjectContextData>(exception);
        }
        catch (NotSupportedException)
        {
            // Workspace 未装配时仍允许查看项目事实，但不能伪造 Provider。
        }

        try
        {
            var editorProvider = await context.Editor.DescribeAsync(cancellationToken).ConfigureAwait(false);
            data.Providers.Add(editorProvider);
            data.Editor.ProviderId = editorProvider.Id;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NotSupportedException)
        {
            // 没有可用 Editor Provider 时仍返回离线项目上下文。
        }
        catch (EditorException exception)
        {
            // Provider 描述自身失败时仍返回项目事实，但 Editor 状态必须显式标成 error，
            // 不能继续显示 not-connected 让调用方误以为只是没启动编辑器。
            data.Editor.Connected = false;
            data.Editor.Status = "error";
            data.Editor.Message = exception.Code + ": " + exception.Message;
        }

        try
        {
            data.Capabilities = await context.Capabilities.GetAsync(cancellationToken).ConfigureAwait(false);
            if (compact)
            {
                ApplyCompactCapabilities(data);
            }
            else
            {
                PopulateHonestCapabilityStatuses(data);
            }
        }
        catch (NotSupportedException)
        {
            data.Capabilities = new Contracts.Capabilities.CapabilitySnapshot();
        }

        // 只有真实 Provider 报告 ready 才可置为已连接；其他状态保留给调用方诊断。
        try
        {
            var status = await context.Editor.GetStatusAsync(
                new EditorStatusRequest { ProjectPath = data.ProjectPath },
                cancellationToken).ConfigureAwait(false);
            if (status is not null)
            {
                // ready 但项目不一致时不能算已连接，否则多开 Editor 会返回错误项目的事实。
                var projectMatches = EditorProjectMatch.Matches(data.ProjectPath, status.ProjectPath);
                var connected = string.Equals(status.State, "ready", StringComparison.Ordinal)
                    && projectMatches;
                var consoleStatus = connected
                    ? await EditorConsoleStatusProbe.TryReadConsoleStatusAsync(
                        context.Editor, data.ProjectPath, cancellationToken).ConfigureAwait(false)
                    : null;
                var compilationFailed = consoleStatus?.CompilationFailed == true;

                data.Editor.Connected = connected;
                data.Editor.Status = compilationFailed ? "degraded" : status.State;
                data.Editor.Message = compilationFailed
                    ? BuildDegradedEditorMessage(status, consoleStatus!)
                    : BuildEditorMessage(status, data.ProjectPath, projectMatches);
                data.Editor.UnityVersion = string.IsNullOrWhiteSpace(status.UnityVersion)
                    ? data.UnityVersion
                    : status.UnityVersion;
                data.Editor.ProcessId = status.ProcessId;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NotSupportedException)
        {
            // 未装配 Editor Provider 时保持 not-connected。
        }
        catch (TimeoutException exception)
        {
            // 超时是稳定的可诊断状态；外层上下文查询仍成功，避免把项目事实一起丢掉。
            data.Editor.Connected = false;
            data.Editor.Status = "timeout";
            data.Editor.Message = "Editor 状态查询超时：" + exception.Message;
        }
        catch (EditorException exception)
        {
            data.Editor.Connected = false;
            // 只根据结构化错误区分超时与未证实的工程身份；其他失败仍然不是离线。
            data.Editor.Status = exception.Code switch
            {
                ErrorCodes.Timeout => "timeout",
                ErrorCodes.PreconditionFailed when exception.Details.TryGetValue("reason", out var reason)
                    && reason is "project_mismatch" or "project_identity_missing" => "unverified-project",
                _ => "error"
            };
            data.Editor.Message = exception.Code + ": " + exception.Message;
        }

        return new OperationResult<ProjectContextData>
        {
            Status = OperationStatus.Completed,
            Data = data
        };
    }

    /// <summary>
    /// 状态消息优先保留 Provider 原话，并在项目不一致时明确原因；空路径表示
    /// Provider 无法证明连接归属，同样不能显示成“已连接当前项目”。
    /// </summary>
    private static string BuildEditorMessage(
        EditorStatus status,
        string requestedProjectPath,
        bool projectMatches)
    {
        if (projectMatches)
        {
            return status.Message ?? string.Empty;
        }

        var mismatch = string.IsNullOrWhiteSpace(status.ProjectPath)
            ? "Editor 未报告项目路径，无法确认连接属于当前项目。"
            : "Editor 报告的项目 " + status.ProjectPath + " 与请求项目 " + requestedProjectPath + " 不一致。";
        return string.IsNullOrWhiteSpace(status.Message)
            ? mismatch
            : mismatch + " " + status.Message;
    }

    private static string BuildDegradedEditorMessage(
        EditorStatus status,
        ProjectConsoleStatusData consoleStatus)
    {
        var baseMsg = string.IsNullOrWhiteSpace(status.Message) ? string.Empty : status.Message + " ";
        return baseMsg + $"旧域内存运行中，代码未重新加载（compilationFailed=true, errors={consoleStatus.Errors}, warnings={consoleStatus.Warnings}）。";
    }

    /// <summary>
    /// 从 ProjectVersion.txt 的首个 m_EditorVersion 行读取版本。文件缺失、编码错误或
    /// 内容不符合 Unity 格式都保持 null，不阻断上下文查询。
    /// </summary>
    private static async Task<string?> TryReadUnityVersionAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        var versionPath = Path.Combine(
            projectPath,
            ProjectVersionRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(versionPath))
        {
            return null;
        }

        try
        {
            var lines = await File.ReadAllLinesAsync(versionPath, cancellationToken).ConfigureAwait(false);
            foreach (var line in lines)
            {
                const string prefix = "m_EditorVersion:";
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    var value = line.Substring(prefix.Length).Trim();
                    return value.Length == 0 ? null : value;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static ProjectWorkflowGuidance CreateStandardWorkflowGuidance() => new()
    {
        StandardVersion = "bdtool-workflow-v1",
        Phases = new List<WorkflowPhaseGuidance>
        {
            new()
            {
                Order = 1,
                Id = "explore-align",
                Title = "探查对齐",
                Summary = "先核对环境健康度、项目上下文、工作区文件与 Git 状态，再决定修改范围。",
                RecommendedOperations = new List<string>
                {
                    "system.doctor",
                    "project.context",
                    "workspace.list",
                    "workspace.search",
                    "workspace.read",
                    "git.status"
                }
            },
            new()
            {
                Order = 2,
                Id = "local-implement",
                Title = "局部实现",
                Summary = "代码修改优先使用 workspace.patch-batch（跨文件原子 CAS + Unified Diff）或 workspace.patch；Unity 资产与场景使用对应 unity.* / workflow.*。",
                RecommendedOperations = new List<string>
                {
                    "workspace.patch-batch",
                    "workspace.patch",
                    "workspace.apply",
                    "git.checkpoint",
                    "unity.serialized.write",
                    "unity.scene.modify"
                }
            },
            new()
            {
                Order = 3,
                Id = "compile-verify",
                Title = "编译与真实验证",
                Summary = "优先使用 workflow.verify-code-change 一键完成清日志、编译、诊断与测试，再补充截图或 PlayMode 交互验收。",
                RecommendedOperations = new List<string>
                {
                    "workflow.verify-code-change",
                    "workflow.verify-playmode",
                    "project.console-status",
                    "project.console-get",
                    "unity.tests.run",
                    "unity.screenshot.capture",
                    "unity.runtime.interact",
                    "workflow.validate-build"
                }
            },
            new()
            {
                Order = 4,
                Id = "review-deliver",
                Title = "审查交付",
                Summary = "汇总 git.diff 与 Activity/Proof 审计证据，交付人工审批或 Reviewer 席位验收。",
                RecommendedOperations = new List<string>
                {
                    "git.diff",
                    "git.commit-inspect",
                    "git.restore"
                }
            }
        },
        SafetyRules = new List<string>
        {
            "默认由主对话 AI 直接主导迭代式探查、代码改动与性能/验证闭环（优先使用 workspace.patch-batch 与 workflow.verify-code-change，按需通过 subagent__dispatch 派发并行子任务或独立审查）。",
            "仅在显式需要多步骤确定性流水线时使用 workflow__*；已有明确方案时优先使用 execute-gate-review 跳过重复规划，等待后台运行使用 workflow__wait(notifyOnCompletion=true) 避免盲目轮询，需要接管时调用 workflow__handoff 无损暂停并取回已改文件与进度。",
            "写入前优先 dryRun=true 预检并持有最新 SHA-256（CAS）。",
            "存在活跃 Formation 任务时，workspace 写入必须携带 holderId（如 seatId）并遵守 writePaths 与写租约规则。",
            "宿主不支持子智能体派发时立即降级为单协调者顺序推进（single-coordinator-sequential），禁止阻塞或伪造 agentId/sessionId。",
            "未通过真实编译/测试/回读验证的结果不得报告为成功。",
            "发现 integration.drift 告警时调用 project.bootstrap 同步接入配置与 Skills/Agents。"
        }
    };

    private static async Task<ProjectCollaborationContext> BuildCollaborationContextAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        var caps = FormationWorkspaceScopeGuard.GetHostDispatchCapabilities();
        var hostSubagentSupported = caps.CanDispatchDirectly;

        var activeFormations = FormationWorkspaceScopeGuard.LoadInProgressFormations(projectPath);
        var activeFormationIds = activeFormations
            .Select(f => f.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        var recommendedHolders = FormationWorkspaceScopeGuard.BuildRecommendedHolders(activeFormations);

        var activeLeaseCount = await CountActiveLeasesAsync(projectPath, cancellationToken).ConfigureAwait(false);
        var editorWriteLockActive = IsEditorWriteLockActive(projectPath);
        var (hasProjectWorkflowRuns, hasAppDataWorkflowRuns) = DetectWorkflowRunLocations(projectPath);

        var workflowStateNote = hasProjectWorkflowRuns
            ? " 当前项目 .bdtool/state/workflows/ 中存在工作流记录，可通过 workflow__list / workflow__status 只读检查。"
            : (hasAppDataWorkflowRuns
                ? " 工作台 AppData 存储目录中存在该项目的历史工作流记录，可通过离线 AppData 回退读取。"
                : string.Empty);

        var guidance = hostSubagentSupported
            ? $"宿主支持工作台 subagent__* 子智能体派发：默认由主对话 AI 主导迭代式探索、修改与基准/编译验证（协调者使用 workspace.patch-batch 与 workflow.verify-code-change），并按需通过 formation.* + subagent__dispatch/status/wait/cancel 派发并行叶子席位或独立审查（受限 taskCard 写子代理仅开放 workspace.apply），回填真实 agentId/sessionId；独立的持久化多步骤工作流状态机由 workflow__*（通过 bdtool-mcp 通道或离线磁盘/AppData 回退）提供，仅在显式需要确定性多步骤流水线时使用（已有明确方案优先选 execute-gate-review，等待优先用 workflow__wait(notifyOnCompletion=true)，中途接管用 workflow__handoff 无损暂停）。{workflowStateNote}"
            : $"当前宿主未启用工作台 subagent__* 子智能体派发（fallbackMode=single-coordinator-sequential）：formation 席位仅代表逻辑角色分区（Logical Role Scope），无法为席位独立切换模型；请直接由主对话单协调者按 4 阶段顺序主导迭代探索、修改与验证，优先使用 workspace.patch-batch 与单步闭环 workflow.verify-code-change，并用 formation.task-progress 持久化断点检查点。workflow__* 工具独立于 hostSubagentDispatchSupported，仅在显式需要多步骤确定性流水线时使用（已有明确方案优先选 execute-gate-review，等待使用 workflow__wait(notifyOnCompletion=true)，中途接管使用 workflow__handoff，只读检查可用 workflow__catalog / workflow__list / workflow__status）。{workflowStateNote}";

        return new ProjectCollaborationContext
        {
            HostSubagentDispatchSupported = caps.CanDispatchDirectly,
            CanDispatchDirectly = caps.CanDispatchDirectly,
            CanBindFormationTasks = caps.CanBindFormationTasks,
            CanAutoSchedule = caps.CanAutoSchedule,
            FallbackMode = "single-coordinator-sequential",
            ActiveFormationCount = activeFormationIds.Count,
            ActiveFormationIds = activeFormationIds,
            ActiveLeaseCount = activeLeaseCount,
            EditorWriteLockActive = editorWriteLockActive,
            AvailableMcpProfiles = OperationProfilePolicy.SupportedProfiles.ToList(),
            RecommendedHolders = recommendedHolders,
            Guidance = guidance
        };
    }

    private static void ApplyCompactCapabilities(ProjectContextData data)
    {
        foreach (var provider in data.Providers)
        {
            provider.Capabilities.Clear();
            provider.Limits.Clear();
        }

        var totalDeclared = data.Capabilities.Capabilities.Count;
        data.Capabilities.Capabilities.Clear();
        data.Capabilities.CapabilityStatuses.Clear();
        data.Capabilities.UnverifiedCapabilities.Clear();
        data.Capabilities.Limits.Clear();
        data.Capabilities.Limits["compact"] = "true";
        data.Capabilities.Limits["declaredCapabilitiesCount"] = totalDeclared.ToString();
        data.Capabilities.Limits["capabilities.note"] = "compact=true：已省略全量能力映射表，如需核对具体能力请调用 capabilities.list(compact: true) 或 capabilities.describe。";
    }

    private static void PopulateHonestCapabilityStatuses(ProjectContextData data)
    {
        if (data.Providers.Count == 0)
        {
            return;
        }

        var verified = ProjectVerifiedCapabilitiesStore.LoadSnapshot(data.ProjectPath);
        var registry = CapabilityRegistryFactory.Create(data.Providers, verified);
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        var unverifiedList = new List<string>();
        foreach (var item in registry.List(new Contracts.Capabilities.CapabilityQuery()))
        {
            statuses[item.Id] = item.Status;
            if (string.Equals(item.Status, Contracts.Capabilities.CapabilityStatuses.Unverified, StringComparison.Ordinal))
            {
                unverifiedList.Add(item.Id);
            }
        }

        data.Capabilities.CapabilityStatuses = statuses;
        data.Capabilities.UnverifiedCapabilities = unverifiedList;
        data.Capabilities.Limits["capabilities.note"] = unverifiedList.Count > 0
            ? $"capabilities.capabilities[id]=true 仅表示 Provider 已声明；capabilityStatuses 区分了 available 与 unverified（当前 {unverifiedList.Count} 项尚未在本项目完成运行时核验，请先 capabilities.describe 或实测）。"
            : "所有已声明能力均已通过运行时核验或属于本地 Workspace 确定性能力。";
    }

    private static async Task<int> CountActiveLeasesAsync(string projectPath, CancellationToken cancellationToken)
    {
        try
        {
            var leaseService = new FileWorkspaceLeaseService();
            var list = await leaseService.ExecuteAsync(new WorkspaceLeaseRequest
            {
                ProjectPath = projectPath,
                Action = "list",
                DryRun = true
            }, cancellationToken).ConfigureAwait(false);
            return list.Leases.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
    }

    private static bool IsEditorWriteLockActive(string projectPath)
    {
        try
        {
            var normalizedRoot = PathPolicy.NormalizeProjectRoot(projectPath);
            var lockPath = Path.Combine(normalizedRoot, ".bdtool", "locks", "editor-write.lock");
            if (!File.Exists(lockPath))
            {
                return false;
            }

            using var stream = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static (bool HasProjectRuns, bool HasAppDataRuns) DetectWorkflowRunLocations(string projectPath)
    {
        var hasProjectRuns = false;
        var hasAppDataRuns = false;
        try
        {
            var normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
            var projectWorkflowsDir = Path.Combine(normalizedProject, ".bdtool", "state", "workflows");
            hasProjectRuns = Directory.Exists(projectWorkflowsDir)
                && Directory.EnumerateFiles(projectWorkflowsDir, "*.json", SearchOption.TopDirectoryOnly).Any();

            var workbenchDir = BDToolDataPaths.ResolveWorkbenchDirectory();
            var storageWorkflowsDir = Path.Combine(Path.GetFullPath(workbenchDir), "workflows");
            if (Directory.Exists(storageWorkflowsDir))
            {
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                foreach (var file in Directory.EnumerateFiles(storageWorkflowsDir, "*.json", SearchOption.TopDirectoryOnly))
                {
                    if (MatchesWorkflowRunProject(file, normalizedProject, comparison))
                    {
                        hasAppDataRuns = true;
                        break;
                    }
                }
            }
        }
        catch
        {
        }

        return (hasProjectRuns, hasAppDataRuns);
    }

    private static bool MatchesWorkflowRunProject(string filePath, string normalizedProject, StringComparison comparison)
    {
        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16384,
                FileOptions.SequentialScan);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!doc.RootElement.TryGetProperty("projectPath", out var prop)
                && !doc.RootElement.TryGetProperty("ProjectPath", out prop))
            {
                return false;
            }

            if (prop.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var runProject = prop.GetString();
            if (string.IsNullOrWhiteSpace(runProject))
            {
                return false;
            }

            var normalizedRunProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runProject));
            return string.Equals(normalizedRunProject, normalizedProject, comparison);
        }
        catch
        {
            return false;
        }
    }
}
