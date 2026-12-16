using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Akio;

/// <summary>
/// Stage 5 (M13/M15) 公开操作在 Akio unity-cli Provider 上的协议适配。
/// </summary>
internal static class AkioStage5Protocol
{
    internal const string BuildPlayerToolName = "build_player";
    internal const string GetBuildStatusToolName = "get_build_status";
    internal const string CreateAnimatorControllerToolName = "create_animator_controller";
    internal const string ProfilerGetMetricsToolName = "profiler_get_metrics";
    internal const string PlayGameToolName = "play_game";
    internal const string StopGameToolName = "stop_game";
    internal const string PauseGameToolName = "pause_game";
    internal const string GetEditorStateToolName = "get_editor_state";
    internal const int PollIntervalMilliseconds = 400;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    internal sealed record BuildValidateRequest(
        string? Target,
        List<string> Scenes,
        string? OutputPath,
        bool Development,
        bool DryRun,
        bool WaitForCompletion,
        int TimeoutSeconds);

    internal sealed record BuildStatusRequest(string? BuildId);

    internal sealed record AnimatorRequest(
        string Action,
        string AssetPath,
        bool Overwrite,
        bool DryRun,
        string? ParameterName,
        string? ParameterType,
        string? StateName);

    internal sealed record ProfilerRequest(bool IncludeFrameTiming);

    internal sealed record PlayModeRequest(string Action);

    internal static BuildValidateRequest ParseBuildValidateRequest(string inputJson)
    {
        using var doc = ParseObject(inputJson, CapabilityIds.UnityBuildValidate,
            static name => name is "target" or "scenes" or "outputPath" or "development" or "dryRun" or "waitForCompletion" or "timeoutSeconds");
        var root = doc.RootElement;
        var target = GetOptionalString(root, "target");
        var outputPath = GetOptionalString(root, "outputPath");
        var development = GetOptionalBoolean(root, "development", false);
        var dryRun = GetOptionalBoolean(root, "dryRun", true);
        var waitForCompletion = GetOptionalBoolean(root, "waitForCompletion", true);
        var timeoutSeconds = GetOptionalInt(root, "timeoutSeconds", 600);
        if (timeoutSeconds is < 1 or > 3600)
        {
            throw InvalidInput(CapabilityIds.UnityBuildValidate, "timeout_out_of_range");
        }

        var scenes = new List<string>();
        if (root.TryGetProperty("scenes", out var scenesEl) && scenesEl.ValueKind != JsonValueKind.Null)
        {
            if (scenesEl.ValueKind != JsonValueKind.Array)
            {
                throw InvalidInput(CapabilityIds.UnityBuildValidate, "scenes_invalid");
            }
            foreach (var item in scenesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    throw InvalidInput(CapabilityIds.UnityBuildValidate, "scenes_element_invalid");
                }
                scenes.Add(item.GetString()!.Replace('\\', '/'));
            }
        }

        if (!dryRun && (string.IsNullOrWhiteSpace(outputPath) || scenes.Count == 0))
        {
            throw InvalidInput(CapabilityIds.UnityBuildValidate, "build_requires_output_and_scenes");
        }

        return new BuildValidateRequest(target, scenes, outputPath, development, dryRun, waitForCompletion, timeoutSeconds);
    }

    internal static BuildStatusRequest ParseBuildStatusRequest(string inputJson)
    {
        using var doc = ParseObject(inputJson, CapabilityIds.UnityBuildStatus, static name => name is "buildId" or "jobId");
        var buildId = GetOptionalString(doc.RootElement, "buildId");
        return new BuildStatusRequest(buildId);
    }

    internal static AnimatorRequest ParseAnimatorRequest(string inputJson)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        }
        catch (JsonException)
        {
            throw InvalidInput(CapabilityIds.UnityAnimatorController, "invalid_json");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw InvalidInput(CapabilityIds.UnityAnimatorController, "expected_object");
            }

            var action = (GetOptionalString(root, "action") ?? "create").Trim().ToLowerInvariant();
            if (action is "add_layer" or "set_state_motion" or "add_transition" or "remove_transition" or "add_condition" or "add_blend_tree")
            {
                throw new EditorException(
                    ErrorCodes.CapabilityUnsupported,
                    $"Akio Stage5 协议当前不支持 unity.animator.controller 的 action：{action}。仅支持 create 与 inspect。");
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name is not ("action" or "assetPath" or "overwrite" or "dryRun" or "parameterName" or "parameterType" or "stateName"))
                {
                    throw InvalidInput(CapabilityIds.UnityAnimatorController, "unknown_field:" + prop.Name);
                }
            }

            var assetPath = RequireString(root, "assetPath").Replace('\\', '/');
            if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal) || !assetPath.EndsWith(".controller", StringComparison.OrdinalIgnoreCase) || assetPath.Contains("..", StringComparison.Ordinal))
            {
                throw InvalidInput(CapabilityIds.UnityAnimatorController, "asset_path_invalid");
            }

            if (action is not ("create" or "add_parameter" or "add_state" or "inspect"))
            {
                throw InvalidInput(CapabilityIds.UnityAnimatorController, "action_invalid");
            }

            var overwrite = GetOptionalBoolean(root, "overwrite", false);
            var dryRun = GetOptionalBoolean(root, "dryRun", true);
            var parameterName = GetOptionalString(root, "parameterName");
            var parameterType = GetOptionalString(root, "parameterType");
            var stateName = GetOptionalString(root, "stateName");
            if (action == "add_parameter" && string.IsNullOrWhiteSpace(parameterName))
            {
                throw InvalidInput(CapabilityIds.UnityAnimatorController, "parameter_name_required");
            }
            if (action == "add_state" && string.IsNullOrWhiteSpace(stateName))
            {
                throw InvalidInput(CapabilityIds.UnityAnimatorController, "state_name_required");
            }

            return new AnimatorRequest(action, assetPath, overwrite, dryRun, parameterName, parameterType, stateName);
        }
    }

    internal static ProfilerRequest ParseProfilerRequest(string inputJson)
    {
        using var doc = ParseObject(inputJson, CapabilityIds.UnityProfilerSnapshot, static name => name is "includeFrameTiming");
        return new ProfilerRequest(GetOptionalBoolean(doc.RootElement, "includeFrameTiming", true));
    }

    internal static PlayModeRequest ParsePlayModeRequest(string inputJson)
    {
        using var doc = ParseObject(inputJson, CapabilityIds.UnityRuntimePlayMode, static name => name is "action");
        var action = (GetOptionalString(doc.RootElement, "action") ?? "status").Trim().ToLowerInvariant();
        if (action is not ("status" or "start" or "stop" or "pause"))
        {
            throw InvalidInput(CapabilityIds.UnityRuntimePlayMode, "action_invalid");
        }
        return new PlayModeRequest(action);
    }

    internal static async Task<EditorOperationResult> ExecuteBuildValidateAsync(
        Func<string, string, int, CancellationToken, Task<string>> invokeTool,
        OperationHandle handle,
        string projectPath,
        BuildValidateRequest request,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var compJson = await invokeTool("get_compilation_state", "{}", timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        using var compDoc = JsonDocument.Parse(compJson);
        var compRoot = UnwrapResult(compDoc.RootElement);
        var isCompiling = ReadBool(compRoot, "isCompiling", false);
        var compErrors = ReadInt(compRoot, "errorCount");

        var target = string.IsNullOrWhiteSpace(request.Target)
            ? (OperatingSystem.IsMacOS() ? "StandaloneOSX" : "StandaloneWindows64")
            : request.Target!;

        var scenes = request.Scenes.Count > 0 ? request.Scenes : DiscoverSceneAssets(projectPath);
        var issues = ValidateLocalBuildInputs(projectPath, target, scenes, request.OutputPath, request.DryRun, isCompiling, compErrors);
        if (issues.Count > 0)
        {
            return Completed(handle, new UnityBuildValidateData
            {
                Target = target,
                Scenes = scenes,
                OutputPath = request.OutputPath ?? string.Empty,
                Development = request.Development,
                DryRun = request.DryRun,
                Valid = false,
                BuildState = "invalid",
                IsTerminal = true,
                TotalErrors = issues.Count,
                ValidationErrors = issues,
                Errors = issues.Select(i => i.Field + ": " + i.Message).ToList(),
                Message = "Build 配置校验未通过。"
            });
        }

        if (request.DryRun)
        {
            return Completed(handle, new UnityBuildValidateData
            {
                Target = target,
                Scenes = scenes,
                OutputPath = request.OutputPath ?? string.Empty,
                Development = request.Development,
                DryRun = true,
                Valid = true,
                BuildState = "validated",
                IsTerminal = true,
                Message = "Akio Build dry-run 校验通过（未触发 build_player）。"
            });
        }

        var wireParams = JsonSerializer.Serialize(new
        {
            target,
            scenes = scenes.ToArray(),
            outputPath = request.OutputPath,
            development = request.Development
        }, SerializerOptions);

        var startRaw = await invokeTool(BuildPlayerToolName, wireParams, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        using var startDoc = JsonDocument.Parse(startRaw);
        var startRoot = UnwrapResult(startDoc.RootElement);
        var buildId = ReadString(startRoot, "buildId");

        if (!request.WaitForCompletion)
        {
            return Completed(handle, new UnityBuildValidateData
            {
                RemoteBuildId = buildId,
                Target = target,
                Scenes = scenes,
                OutputPath = request.OutputPath!,
                Development = request.Development,
                DryRun = false,
                Valid = true,
                BuildState = "queued",
                IsTerminal = false,
                Message = "Player Build 已入队。"
            });
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(request.TimeoutSeconds);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var statusRaw = await invokeTool(GetBuildStatusToolName, JsonSerializer.Serialize(new { buildId }, SerializerOptions), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            var status = MapBuildStatus(statusRaw, target, request.OutputPath!);
            if (status.IsTerminal)
            {
                return Completed(handle, new UnityBuildValidateData
                {
                    RemoteBuildId = status.RemoteBuildId ?? buildId,
                    Target = string.IsNullOrWhiteSpace(status.Target) ? target : status.Target,
                    Scenes = scenes,
                    OutputPath = string.IsNullOrWhiteSpace(status.OutputPath) ? request.OutputPath! : status.OutputPath,
                    Development = request.Development,
                    DryRun = false,
                    Valid = status.BuildState == "succeeded",
                    BuildState = status.BuildState,
                    IsTerminal = true,
                    ReportResult = status.ReportResult,
                    TotalErrors = status.TotalErrors,
                    TotalWarnings = status.TotalWarnings,
                    DurationSeconds = status.DurationSeconds,
                    OutputVerified = status.OutputVerified,
                    RuntimeQualityVerified = false,
                    Errors = status.Errors,
                    Warnings = status.Warnings,
                    Artifacts = status.Artifacts,
                    ChangedProjectSettings = status.ChangedProjectSettings,
                    Message = status.Message
                });
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return Completed(handle, new UnityBuildValidateData
                {
                    RemoteBuildId = status.RemoteBuildId ?? buildId,
                    Target = target,
                    Scenes = scenes,
                    OutputPath = request.OutputPath!,
                    Development = request.Development,
                    DryRun = false,
                    Valid = false,
                    BuildState = "running",
                    IsTerminal = false,
                    Errors = new List<string> { "等待 Akio Player Build 超时。" },
                    Message = "Player Build 超时尚未完成。"
                });
            }

            await Task.Delay(PollIntervalMilliseconds, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<EditorOperationResult> ExecuteBuildStatusAsync(
        Func<string, string, int, CancellationToken, Task<string>> invokeTool,
        OperationHandle handle,
        BuildStatusRequest request,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.BuildId))
        {
            return Completed(handle, new UnityBuildStatusData
            {
                BuildState = "none",
                IsTerminal = true,
                OutputVerified = false,
                RuntimeQualityVerified = false,
                Message = "当前无 Player Build 历史或进行中的构建。"
            });
        }

        var raw = await invokeTool(GetBuildStatusToolName, JsonSerializer.Serialize(new { buildId = request.BuildId }, SerializerOptions), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        return Completed(handle, MapBuildStatus(raw, string.Empty, string.Empty));
    }

    internal static async Task<EditorOperationResult> ExecuteAnimatorAsync(
        Func<string, string, int, CancellationToken, Task<string>> invokeTool,
        OperationHandle handle,
        string projectPath,
        AnimatorRequest request,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        if (request.Action is not ("create" or "inspect"))
        {
            throw new EditorException(
                ErrorCodes.CapabilityUnsupported,
                $"Akio 当前仅支持通过 create_animator_controller 创建控制器（含参数/状态）或 inspect，不支持动作：{request.Action}。");
        }

        var fullPath = Path.GetFullPath(Path.Combine(projectPath, request.AssetPath));
        var existed = File.Exists(fullPath);
        var prevSha = existed ? ComputeFileSha256(fullPath) : null;

        if (request.Action == "inspect")
        {
            if (!existed)
            {
                throw new EditorException(ErrorCodes.NotFound, "目标 AnimatorController 不存在：" + request.AssetPath);
            }

            return Completed(handle, new UnityAnimatorControllerData
            {
                AssetPath = request.AssetPath,
                Action = request.Action,
                DryRun = request.DryRun,
                Saved = false,
                Verified = true,
                PreviousSha256 = prevSha,
                NewSha256 = prevSha,
                ParameterName = request.ParameterName,
                ParameterType = request.ParameterType,
                StateName = request.StateName,
                Message = "AnimatorController 盘面存在。"
            });
        }

        if (existed && !request.Overwrite)
        {
            throw new EditorException(ErrorCodes.PreconditionFailed, "目标 AnimatorController 已存在且 overwrite=false：" + request.AssetPath);
        }

        if (request.DryRun)
        {
            return Completed(handle, new UnityAnimatorControllerData
            {
                AssetPath = request.AssetPath,
                Action = request.Action,
                DryRun = true,
                Saved = false,
                Verified = true,
                PreviousSha256 = prevSha,
                NewSha256 = prevSha,
                ParameterName = request.ParameterName,
                ParameterType = request.ParameterType,
                StateName = request.StateName,
                Message = "Akio AnimatorController 预览通过。"
            });
        }

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["controllerPath"] = request.AssetPath,
            ["overwrite"] = request.Overwrite
        };
        if (!string.IsNullOrWhiteSpace(request.ParameterName))
        {
            payload["parameters"] = new[]
            {
                new
                {
                    name = request.ParameterName,
                    type = string.IsNullOrWhiteSpace(request.ParameterType) ? "Bool" : request.ParameterType
                }
            };
        }
        if (!string.IsNullOrWhiteSpace(request.StateName))
        {
            payload["states"] = new[] { new { name = request.StateName } };
            payload["defaultState"] = request.StateName;
        }

        await invokeTool(CreateAnimatorControllerToolName, JsonSerializer.Serialize(payload, SerializerOptions), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        var newSha = File.Exists(fullPath) ? ComputeFileSha256(fullPath) : null;
        return Completed(handle, new UnityAnimatorControllerData
        {
            AssetPath = request.AssetPath,
            Action = request.Action,
            DryRun = false,
            Saved = newSha is not null,
            Verified = newSha is not null,
            PreviousSha256 = prevSha,
            NewSha256 = newSha,
            ParameterName = request.ParameterName,
            ParameterType = request.ParameterType,
            StateName = request.StateName,
            ParametersCount = string.IsNullOrWhiteSpace(request.ParameterName) ? 0 : 1,
            StatesCount = string.IsNullOrWhiteSpace(request.StateName) ? 0 : 1,
            Message = "Akio AnimatorController 已创建并完成磁盘 SHA-256 校验。"
        });
    }

    internal static async Task<EditorOperationResult> ExecuteProfilerAsync(
        Func<string, string, int, CancellationToken, Task<string>> invokeTool,
        OperationHandle handle,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var raw = await invokeTool(
            ProfilerGetMetricsToolName,
            JsonSerializer.Serialize(new
            {
                listAvailable = false,
                metrics = new[]
                {
                    "Draw Calls Count",
                    "Batches Count",
                    "SetPass Calls Count",
                    "Triangles Count",
                    "Vertices Count",
                    "Total Allocated Memory",
                    "Total Reserved Memory",
                    "GC Reserved Memory",
                    "System Used Memory"
                }
            }, SerializerOptions),
            timeoutMilliseconds,
            cancellationToken).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(raw);
        var root = UnwrapResult(doc.RootElement);
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("metrics", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var name = ReadString(item, "name");
                var val = ReadDouble(item, "value");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    map[name!] = val;
                }
            }
        }

        var stateRaw = await invokeTool(GetEditorStateToolName, "{}", timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        using var stateDoc = JsonDocument.Parse(stateRaw);
        var stateRoot = UnwrapResult(stateDoc.RootElement);
        var isPlaying = ReadBool(stateRoot, "isPlaying", false);

        var drawCalls = (int)Math.Round(map.GetValueOrDefault("Draw Calls Count"));
        var batches = (int)Math.Round(map.GetValueOrDefault("Batches Count"));
        var setPassCalls = (int)Math.Round(map.GetValueOrDefault("SetPass Calls Count"));
        var triangles = (int)Math.Round(map.GetValueOrDefault("Triangles Count"));
        var vertices = (int)Math.Round(map.GetValueOrDefault("Vertices Count"));
        var totalAllocatedBytes = (long)Math.Round(map.GetValueOrDefault("Total Allocated Memory"));
        var totalReservedBytes = (long)Math.Round(map.GetValueOrDefault("Total Reserved Memory"));
        var monoHeapBytes = (long)Math.Round(map.GetValueOrDefault("GC Reserved Memory"));

        var noRenderCounters = drawCalls == 0 && batches == 0 && setPassCalls == 0 && triangles == 0 && vertices == 0;
        var allCountersZero = noRenderCounters && totalAllocatedBytes <= 0 && totalReservedBytes <= 0 && monoHeapBytes <= 0;
        var verified = isPlaying ? !allCountersZero : !noRenderCounters;
        var message = !isPlaying && (allCountersZero || noRenderCounters)
            ? "当前处于 EditMode（isPlaying=false），未采集到有效渲染与帧时间采样（frameTimingAvailable=false），verified=false。"
            : !isPlaying
                ? "已通过 Akio profiler_get_metrics 采集 EditMode 快照（frameTimingAvailable=false）。"
                : "已通过 Akio profiler_get_metrics 采集性能快照（frameTimingAvailable=false）。";

        return Completed(handle, new UnityProfilerSnapshotData
        {
            SampleSource = "akio:profiler_get_metrics",
            IsPlaying = isPlaying,
            DrawCalls = drawCalls,
            Batches = batches,
            SetPassCalls = setPassCalls,
            Triangles = triangles,
            Vertices = vertices,
            TotalAllocatedBytes = totalAllocatedBytes,
            TotalReservedBytes = totalReservedBytes,
            MonoHeapBytes = monoHeapBytes,
            FrameTimingAvailable = false,
            Verified = verified,
            Message = message
        });
    }

    internal static async Task<EditorOperationResult> ExecutePlayModeAsync(
        Func<string, string, int, CancellationToken, Task<string>> invokeTool,
        OperationHandle handle,
        PlayModeRequest request,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var compRaw = await invokeTool("get_compilation_state", "{}", timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        using var compDoc = JsonDocument.Parse(compRaw);
        var compRoot = UnwrapResult(compDoc.RootElement);
        var isCompiling = ReadBool(compRoot, "isCompiling", false);
        var hasErrors = ReadInt(compRoot, "errorCount") > 0;

        if (request.Action == "start" && (isCompiling || hasErrors))
        {
            throw new EditorException(ErrorCodes.PreconditionFailed, "Editor 正在编译或存在编译错误，无法进入 PlayMode。");
        }

        if (request.Action != "status")
        {
            var tool = request.Action switch
            {
                "start" => PlayGameToolName,
                "stop" => StopGameToolName,
                "pause" => PauseGameToolName,
                _ => throw InvalidInput(CapabilityIds.UnityRuntimePlayMode, "action_invalid")
            };
            var payload = request.Action == "start" ? "{\"delayMs\":150}" : "{}";
            await invokeTool(tool, payload, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        }

        var isPlaying = false;
        var isPaused = false;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(request.Action == "status" ? 0 : 8);
        while (true)
        {
            if (request.Action != "status")
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                var stateRaw = await invokeTool(GetEditorStateToolName, "{}", timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                using var stateDoc = JsonDocument.Parse(stateRaw);
                var stateRoot = UnwrapResult(stateDoc.RootElement);
                var stateObj = stateRoot.TryGetProperty("state", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : stateRoot;
                isPlaying = ReadBool(stateObj, "isPlaying", false);
                isPaused = ReadBool(stateObj, "isPaused", false);
                var converged = request.Action switch
                {
                    "start" => isPlaying,
                    "stop" => !isPlaying,
                    _ => true
                };
                if (converged || DateTimeOffset.UtcNow >= deadline)
                {
                    break;
                }
            }
            catch (EditorException) when (request.Action != "status" && DateTimeOffset.UtcNow < deadline)
            {
                // PlayMode 切换触发短暂域重载与连接重建时继续等待收敛。
            }
        }

        return Completed(handle, new UnityRuntimePlayModeData
        {
            Action = request.Action,
            IsPlaying = isPlaying,
            IsPaused = isPaused,
            IsCompiling = isCompiling,
            HasCompilationErrors = hasErrors,
            Changed = request.Action != "status",
            Verified = request.Action switch
            {
                "start" => isPlaying,
                "stop" => !isPlaying,
                _ => true
            },
            Message = request.Action == "status"
                ? (isPlaying ? "当前处于 PlayMode。" : "当前处于 EditMode。")
                : "已执行 Akio PlayMode 指令：" + request.Action
        });
    }

    private static UnityBuildStatusData MapBuildStatus(string rawJson, string fallbackTarget, string fallbackOutput)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = UnwrapResult(doc.RootElement);
        var details = root.TryGetProperty("details", out var dEl) && dEl.ValueKind == JsonValueKind.Object ? dEl : root;
        var state = ReadString(details, "state")?.ToLowerInvariant() ?? "idle";
        var isTerminal = state is "succeeded" or "failed" or "interrupted";
        var outputPath = ReadString(details, "outputPath") ?? fallbackOutput;
        var totalErrors = ReadInt(details, "totalErrors");
        var totalWarnings = ReadInt(details, "totalWarnings");
        var durationSeconds = ReadDouble(details, "durationSeconds");
        var reportResult = ReadString(details, "reportResult");
        var errors = ReadStringArray(details, "errors");
        var warnings = ReadStringArray(details, "warnings");
        var artifacts = ReadStringArray(details, "artifacts");
        var changedSettings = ReadStringArray(details, "changedProjectSettings");
        var succeeded = state == "succeeded" && totalErrors == 0;
        var outputVerified = succeeded && !string.IsNullOrWhiteSpace(outputPath) && (File.Exists(outputPath) || Directory.Exists(outputPath));

        return new UnityBuildStatusData
        {
            RemoteBuildId = ReadString(details, "buildId"),
            Target = ReadString(details, "target") ?? fallbackTarget,
            OutputPath = outputPath,
            BuildState = state,
            IsTerminal = isTerminal,
            ReportResult = reportResult,
            TotalErrors = totalErrors,
            TotalWarnings = totalWarnings,
            DurationSeconds = Math.Round(durationSeconds, 3),
            OutputVerified = outputVerified,
            RuntimeQualityVerified = false,
            Artifacts = artifacts,
            Errors = errors,
            Warnings = warnings,
            ChangedProjectSettings = changedSettings,
            Message = succeeded ? "Player Build 成功完成。" : (state == "failed" ? "Player Build 失败。" : "Player Build 状态：" + state)
        };
    }

    private static List<UnityBuildValidationIssue> ValidateLocalBuildInputs(
        string projectPath,
        string target,
        List<string> scenes,
        string? outputPath,
        bool dryRun,
        bool isCompiling,
        int compErrors)
    {
        var issues = new List<UnityBuildValidationIssue>();
        if (isCompiling || compErrors > 0)
        {
            issues.Add(new UnityBuildValidationIssue { Field = "compilation", Message = "Editor 正在编译或存在编译错误。" });
        }
        if (target is not ("StandaloneWindows64" or "StandaloneOSX"))
        {
            issues.Add(new UnityBuildValidationIssue { Field = "target", Message = $"Akio 仅支持 StandaloneWindows64 或 StandaloneOSX，收到：{target}" });
        }
        if (scenes.Count == 0)
        {
            issues.Add(new UnityBuildValidationIssue { Field = "scenes", Message = "项目中未找到任何 Assets/*.unity 场景。" });
        }
        else
        {
            foreach (var s in scenes)
            {
                if (!s.StartsWith("Assets/", StringComparison.Ordinal) || !s.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) || s.Contains("..", StringComparison.Ordinal))
                {
                    issues.Add(new UnityBuildValidationIssue { Field = "scenes", Message = "非法场景路径：" + s });
                    continue;
                }
                if (!File.Exists(Path.GetFullPath(Path.Combine(projectPath, s))))
                {
                    issues.Add(new UnityBuildValidationIssue { Field = "scenes", Message = "场景不存在：" + s });
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            var fullOutput = Path.IsPathRooted(outputPath)
                ? Path.GetFullPath(outputPath)
                : Path.GetFullPath(Path.Combine(projectPath, outputPath));
            var projectFull = Path.GetFullPath(projectPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var protectedFolder in new[] { "Assets", "Packages", "ProjectSettings", "Library", ".bdtool" })
            {
                if (fullOutput.StartsWith(projectFull + protectedFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new UnityBuildValidationIssue { Field = "outputPath", Message = $"outputPath 不能位于 {protectedFolder} 目录内。" });
                }
            }
            if (!dryRun && (File.Exists(fullOutput) || Directory.Exists(fullOutput)))
            {
                issues.Add(new UnityBuildValidationIssue { Field = "outputPath", Message = "outputPath 已存在，禁止覆盖既有输出。" });
            }
        }
        return issues;
    }

    private static List<string> DiscoverSceneAssets(string projectPath)
    {
        var assetsDir = Path.Combine(projectPath, "Assets");
        if (!Directory.Exists(assetsDir)) return new List<string>();
        return Directory.EnumerateFiles(assetsDir, "*.unity", SearchOption.AllDirectories)
            .Select(p => "Assets/" + Path.GetRelativePath(assetsDir, p).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .Take(8)
            .ToList();
    }

    private static EditorOperationResult Completed<T>(OperationHandle handle, T payload) => new()
    {
        Handle = new OperationHandle
        {
            JobId = handle.JobId,
            OperationId = handle.OperationId,
            Status = BDTool.Contracts.OperationStatus.Completed
        },
        Status = BDTool.Contracts.OperationStatus.Completed,
        OutputJson = JsonSerializer.Serialize(payload, SerializerOptions)
    };

    private static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static JsonDocument ParseObject(string inputJson, string operationId, Func<string, bool> allowed)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        }
        catch (JsonException)
        {
            throw InvalidInput(operationId, "invalid_json");
        }

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            throw InvalidInput(operationId, "expected_object");
        }
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (!allowed(prop.Name))
            {
                doc.Dispose();
                throw InvalidInput(operationId, "unknown_field:" + prop.Name);
            }
        }
        return doc;
    }

    private static EditorException InvalidInput(string operationId, string reason) =>
        new(ErrorCodes.InvalidArgument, $"{operationId} 输入无效：{reason}", new Dictionary<string, string>(StringComparer.Ordinal) { ["reason"] = reason });

    private static JsonElement UnwrapResult(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object
            ? res
            : root;

    private static string RequireString(JsonElement root, string name) =>
        GetOptionalString(root, name) ?? throw InvalidInput(CapabilityIds.UnityAnimatorController, "missing_" + name);

    private static string? GetOptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool GetOptionalBoolean(JsonElement root, string name, bool fallback) =>
        root.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : fallback;

    private static int GetOptionalInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : fallback;

    private static string? ReadString(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool ReadBool(JsonElement el, string prop, bool fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

    private static int ReadInt(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private static double ReadDouble(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : 0d;

    private static List<string> ReadStringArray(JsonElement el, string prop)
    {
        var list = new List<string>();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    list.Add(item.GetString()!);
                }
            }
        }
        return list;
    }
}
