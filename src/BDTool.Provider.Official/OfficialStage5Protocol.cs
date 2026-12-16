using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Official;

/// <summary>
/// Stage 5 (M13/M15) 公开操作在 Official Pipeline Provider 上的协议适配：
/// <c>unity.build.validate</c>、<c>unity.build.status</c>、
/// <c>unity.animator.controller</c>、<c>unity.profiler.snapshot</c> 与 <c>unity.runtime.playmode</c>。
/// </summary>
internal static class OfficialStage5Protocol
{
    private const int PollIntervalMilliseconds = 400;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public static void ValidateBuildValidateInput(JsonElement root) => _ = ReadBuildValidateInput(root);

    public static void ValidateBuildStatusInput(JsonElement root) => _ = ReadBuildStatusInput(root);

    public static void ValidateAnimatorControllerInput(JsonElement root) => _ = ReadAnimatorInput(root);

    public static void ValidateProfilerSnapshotInput(JsonElement root) => _ = ReadProfilerInput(root);

    public static void ValidateRuntimePlayModeInput(JsonElement root) => _ = ReadPlayModeInput(root);

    public static async Task<string> ValidateBuildAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var parsed = ReadBuildValidateInput(input);
        var settingsDoc = await client.ExecuteAsync(projectPath, "build get_settings", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        var platformsDoc = await client.ExecuteAsync(projectPath, "build.target list", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);

        var activeTarget = ReadString(settingsDoc, "active-build-target") ?? parsed.Target ?? "StandaloneWindows64";
        var target = string.IsNullOrWhiteSpace(parsed.Target) ? activeTarget : parsed.Target!;
        var configuredScenes = ReadBuildScenes(settingsDoc);
        var effectiveScenes = parsed.Scenes.Count > 0 ? parsed.Scenes : configuredScenes;

        var localIssues = ValidateLocalBuildInputs(projectPath, target, effectiveScenes, parsed.OutputPath, parsed.DryRun, platformsDoc);
        if (localIssues.Count > 0)
        {
            return JsonSerializer.Serialize(new UnityBuildValidateData
            {
                Target = target,
                Scenes = effectiveScenes,
                OutputPath = parsed.OutputPath ?? string.Empty,
                Development = parsed.Development,
                DryRun = parsed.DryRun,
                Valid = false,
                BuildState = "invalid",
                IsTerminal = true,
                TotalErrors = localIssues.Count,
                ValidationErrors = localIssues,
                Errors = localIssues.Select(i => i.Field + ": " + i.Message).ToList(),
                Message = "Build 配置预检失败。"
            }, SerializerOptions);
        }

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["target"] = target,
            ["dry-run"] = parsed.DryRun,
            ["confirm"] = !parsed.DryRun,
            ["timeout"] = Math.Max(1d, timeoutMilliseconds / 1000d)
        };
        if (effectiveScenes.Count > 0)
        {
            parameters["scenes"] = effectiveScenes.ToArray();
        }
        if (!string.IsNullOrWhiteSpace(parsed.OutputPath))
        {
            parameters["output-path"] = parsed.OutputPath;
        }
        if (parsed.Development)
        {
            parameters["options"] = new[] { "Development", "DetailedBuildReport" };
        }

        var response = await client.ExecuteAsync(projectPath, "build run", parameters, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        if (parsed.DryRun)
        {
            var valid = !response.TryGetProperty("valid", out var vEl) || vEl.ValueKind != JsonValueKind.False;
            var issues = ReadValidationErrors(response);
            return JsonSerializer.Serialize(new UnityBuildValidateData
            {
                Target = target,
                Scenes = effectiveScenes,
                OutputPath = parsed.OutputPath ?? string.Empty,
                Development = parsed.Development,
                DryRun = true,
                Valid = valid && issues.Count == 0,
                BuildState = valid && issues.Count == 0 ? "validated" : "invalid",
                IsTerminal = true,
                TotalErrors = issues.Count,
                ValidationErrors = issues,
                Errors = issues.Select(i => i.Field + ": " + i.Message).ToList(),
                Message = valid ? "Build dry-run 校验通过（未触发实际构建）。" : "Build dry-run 发现配置错误。"
            }, SerializerOptions);
        }

        var status = ReadString(response, "status")?.ToLowerInvariant() ?? string.Empty;
        var buildId = ReadString(response, "buildId");
        if (status == "busy")
        {
            throw new OfficialPipelineException(ErrorCodes.EditorNotReady, ReadString(response, "message") ?? "已有 Build 正在执行中。");
        }
        if (status == "error" || response.TryGetProperty("success", out var succEl) && succEl.ValueKind == JsonValueKind.False)
        {
            var issues = ReadValidationErrors(response);
            var message = ReadString(response, "message") ?? "Build 校验或入队失败。";
            return JsonSerializer.Serialize(new UnityBuildValidateData
            {
                RemoteBuildId = buildId,
                Target = target,
                Scenes = effectiveScenes,
                OutputPath = parsed.OutputPath ?? string.Empty,
                Development = parsed.Development,
                DryRun = false,
                Valid = false,
                BuildState = "failed",
                IsTerminal = true,
                ReportResult = "Failed",
                TotalErrors = Math.Max(1, issues.Count),
                ValidationErrors = issues,
                Errors = issues.Count > 0 ? issues.Select(i => i.Field + ": " + i.Message).ToList() : new List<string> { message },
                Message = message
            }, SerializerOptions);
        }

        if (!parsed.WaitForCompletion)
        {
            return JsonSerializer.Serialize(new UnityBuildValidateData
            {
                RemoteBuildId = buildId,
                Target = target,
                Scenes = effectiveScenes,
                OutputPath = parsed.OutputPath ?? string.Empty,
                Development = parsed.Development,
                DryRun = false,
                Valid = true,
                BuildState = "queued",
                IsTerminal = false,
                Message = "Player Build 已入队，可通过 unity.build.status 或 job.status 轮询终态。"
            }, SerializerOptions);
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(parsed.TimeoutSeconds);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var statusJson = await client.ExecuteAsync(projectPath, "build status", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            var mapped = MapBuildStatus(statusJson, target, parsed.OutputPath);
            if (mapped.IsTerminal)
            {
                return JsonSerializer.Serialize(new UnityBuildValidateData
                {
                    RemoteBuildId = mapped.RemoteBuildId ?? buildId,
                    Target = string.IsNullOrWhiteSpace(mapped.Target) ? target : mapped.Target,
                    Scenes = effectiveScenes,
                    OutputPath = string.IsNullOrWhiteSpace(mapped.OutputPath) ? (parsed.OutputPath ?? string.Empty) : mapped.OutputPath,
                    Development = parsed.Development,
                    DryRun = false,
                    Valid = mapped.BuildState == "succeeded",
                    BuildState = mapped.BuildState,
                    IsTerminal = true,
                    ReportResult = mapped.ReportResult,
                    TotalErrors = mapped.TotalErrors,
                    TotalWarnings = mapped.TotalWarnings,
                    DurationSeconds = mapped.DurationSeconds,
                    OutputVerified = mapped.OutputVerified,
                    RuntimeQualityVerified = false,
                    Errors = mapped.Errors,
                    Warnings = mapped.Warnings,
                    Artifacts = mapped.Artifacts,
                    Message = mapped.Message
                }, SerializerOptions);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return JsonSerializer.Serialize(new UnityBuildValidateData
                {
                    RemoteBuildId = mapped.RemoteBuildId ?? buildId,
                    Target = target,
                    Scenes = effectiveScenes,
                    OutputPath = parsed.OutputPath ?? string.Empty,
                    Development = parsed.Development,
                    DryRun = false,
                    Valid = false,
                    BuildState = "building",
                    IsTerminal = false,
                    Errors = new List<string> { "等待 Player Build 超时。" },
                    Message = "Player Build 在超时窗口内尚未到达终态。"
                }, SerializerOptions);
            }

            await Task.Delay(PollIntervalMilliseconds, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<string> GetBuildStatusAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        _ = ReadBuildStatusInput(input);
        var response = await client.ExecuteAsync(projectPath, "build status", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(MapBuildStatus(response, string.Empty, null), SerializerOptions);
    }

    public static async Task<string> ManageAnimatorControllerAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var parsed = ReadAnimatorInput(input);
        var fullAssetPath = ResolveProjectAssetPath(projectPath, parsed.AssetPath);
        var existedBefore = File.Exists(fullAssetPath);
        var previousSha = existedBefore ? ComputeFileSha256(fullAssetPath) : null;

        if (parsed.Action == "create")
        {
            if (existedBefore && !parsed.Overwrite)
            {
                throw new OfficialPipelineException(ErrorCodes.PreconditionFailed, "目标 AnimatorController 已存在且 overwrite=false：" + parsed.AssetPath);
            }

            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["path"] = parsed.AssetPath,
                ["confirm"] = parsed.Overwrite,
                ["dry-run"] = parsed.DryRun
            };
            var created = await client.ExecuteAsync(projectPath, "animation.animator create_controller", parameters, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            if (!parsed.DryRun && !string.IsNullOrWhiteSpace(parsed.ParameterName))
            {
                await client.ExecuteAsync(projectPath, "animation.animator add_parameter", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["controller"] = parsed.AssetPath,
                    ["name"] = parsed.ParameterName,
                    ["type"] = parsed.ParameterType ?? "Bool",
                    ["dry-run"] = false
                }, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            }
            if (!parsed.DryRun && !string.IsNullOrWhiteSpace(parsed.StateName))
            {
                await client.ExecuteAsync(projectPath, "animation.animator add_state", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["controller"] = parsed.AssetPath,
                    ["name"] = parsed.StateName,
                    ["is-default"] = true,
                    ["dry-run"] = false
                }, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            }

            var newSha = !parsed.DryRun && File.Exists(fullAssetPath) ? ComputeFileSha256(fullAssetPath) : previousSha;
            return JsonSerializer.Serialize(new UnityAnimatorControllerData
            {
                AssetPath = parsed.AssetPath,
                Action = parsed.Action,
                DryRun = parsed.DryRun,
                Saved = !parsed.DryRun && File.Exists(fullAssetPath),
                Verified = !parsed.DryRun && File.Exists(fullAssetPath) && !string.IsNullOrWhiteSpace(newSha),
                PreviousSha256 = previousSha,
                NewSha256 = newSha,
                ParameterName = parsed.ParameterName,
                ParameterType = parsed.ParameterType,
                StateName = parsed.StateName,
                ParametersCount = string.IsNullOrWhiteSpace(parsed.ParameterName) ? 0 : 1,
                StatesCount = string.IsNullOrWhiteSpace(parsed.StateName) ? 0 : 1,
                Message = parsed.DryRun ? "AnimatorController 创建预览通过。" : "AnimatorController 已创建并核验磁盘 SHA-256。"
            }, SerializerOptions);
        }

        if (!existedBefore)
        {
            throw new OfficialPipelineException(ErrorCodes.NotFound, "目标 AnimatorController 不存在：" + parsed.AssetPath);
        }

        if (parsed.Action == "inspect")
        {
            return JsonSerializer.Serialize(new UnityAnimatorControllerData
            {
                AssetPath = parsed.AssetPath,
                Action = parsed.Action,
                DryRun = parsed.DryRun,
                Saved = false,
                Verified = true,
                PreviousSha256 = previousSha,
                NewSha256 = previousSha,
                ParameterName = parsed.ParameterName,
                ParameterType = parsed.ParameterType,
                StateName = parsed.StateName,
                Message = "AnimatorController 盘面存在。"
            }, SerializerOptions);
        }

        if (parsed.Action == "add_parameter")
        {
            await client.ExecuteAsync(projectPath, "animation.animator add_parameter", new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["controller"] = parsed.AssetPath,
                ["name"] = parsed.ParameterName!,
                ["type"] = parsed.ParameterType ?? "Bool",
                ["dry-run"] = parsed.DryRun
            }, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        }
        else if (parsed.Action == "add_state")
        {
            await client.ExecuteAsync(projectPath, "animation.animator add_state", new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["controller"] = parsed.AssetPath,
                ["name"] = parsed.StateName!,
                ["dry-run"] = parsed.DryRun
            }, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new OfficialPipelineException(
                ErrorCodes.CapabilityUnsupported,
                $"Official Provider 当前不支持 unity.animator.controller 的 action：{parsed.Action}。仅支持 create、inspect、add_parameter 与 add_state。");
        }

        var currentSha = File.Exists(fullAssetPath) ? ComputeFileSha256(fullAssetPath) : null;
        return JsonSerializer.Serialize(new UnityAnimatorControllerData
        {
            AssetPath = parsed.AssetPath,
            Action = parsed.Action,
            DryRun = parsed.DryRun,
            Saved = !parsed.DryRun && currentSha is not null,
            Verified = currentSha is not null,
            PreviousSha256 = previousSha,
            NewSha256 = currentSha,
            ParameterName = parsed.ParameterName,
            ParameterType = parsed.ParameterType,
            StateName = parsed.StateName,
            Message = parsed.DryRun ? "AnimatorController 变更预览通过。" : "AnimatorController 已更新并完成盘面核验。"
        }, SerializerOptions);
    }

    public static async Task<string> CaptureProfilerSnapshotAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        _ = ReadProfilerInput(input);
        var status = await client.GetStatusAsync(projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        var perf = await client.ExecuteAsync(projectPath, "diagnostics get_performance", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);

        var render = perf.TryGetProperty("render", out var rEl) && rEl.ValueKind == JsonValueKind.Object ? rEl : default;
        var memory = perf.TryGetProperty("memory", out var mEl) && mEl.ValueKind == JsonValueKind.Object ? mEl : default;
        var timing = perf.TryGetProperty("frameTiming", out var tEl) && tEl.ValueKind == JsonValueKind.Object ? tEl : default;

        var isPlaying = status.State == "ready" && ReadBool(perf, "isPlaying", false);
        var drawCalls = ReadInt(render, "drawCalls");
        var batches = ReadInt(render, "batches");
        var setPassCalls = ReadInt(render, "setPassCalls");
        var triangles = ReadInt(render, "triangles");
        var vertices = ReadInt(render, "vertices");
        var totalAllocatedBytes = ReadLong(memory, "totalAllocatedBytes");
        var totalReservedBytes = ReadLong(memory, "totalReservedBytes");
        var monoUsedBytes = ReadLong(memory, "monoUsedBytes");
        var monoHeapBytes = ReadLong(memory, "monoHeapBytes");
        var frameTimingAvailable = ReadBool(timing, "available", false);

        var noRenderCounters = drawCalls == 0 && batches == 0 && setPassCalls == 0 && triangles == 0 && vertices == 0;
        var allCountersZero = noRenderCounters && totalAllocatedBytes <= 0 && totalReservedBytes <= 0 && monoUsedBytes <= 0 && monoHeapBytes <= 0;
        var verified = memory.ValueKind == JsonValueKind.Object
            && (isPlaying ? !allCountersZero : !(noRenderCounters && !frameTimingAvailable));
        var message = !isPlaying && !frameTimingAvailable && noRenderCounters
            ? "当前处于 EditMode（isPlaying=false），无有效渲染与帧时间采样（frameTimingAvailable=false），verified=false。"
            : "已采集 Official Editor 渲染与内存性能快照。";

        var data = new UnityProfilerSnapshotData
        {
            SampleSource = "official:diagnostics.get_performance",
            IsPlaying = isPlaying,
            DrawCalls = drawCalls,
            Batches = batches,
            SetPassCalls = setPassCalls,
            Triangles = triangles,
            Vertices = vertices,
            TotalAllocatedBytes = totalAllocatedBytes,
            TotalReservedBytes = totalReservedBytes,
            MonoUsedBytes = monoUsedBytes,
            MonoHeapBytes = monoHeapBytes,
            FrameTimingAvailable = frameTimingAvailable,
            CpuFrameTimeMs = ReadDouble(timing, "cpuFrameTimeMs"),
            GpuFrameTimeMs = ReadDouble(timing, "gpuFrameTimeMs"),
            CpuMainThreadFrameTimeMs = ReadDouble(timing, "cpuMainThreadFrameTimeMs"),
            Verified = verified,
            Message = message
        };
        return JsonSerializer.Serialize(data, SerializerOptions);
    }

    public static async Task<string> ControlPlayModeAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var action = ReadPlayModeInput(input);
        var status = await client.GetStatusAsync(projectPath, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        if (action == "start" && status.IsCompiling == true)
        {
            throw new OfficialPipelineException(ErrorCodes.PreconditionFailed, "Unity 正在编译脚本，禁止进入 PlayMode。");
        }

        if (action == "status")
        {
            var rt = await client.ExecuteAsync(projectPath, "runtime status", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            var isPlaying = ReadBool(rt, "isPlaying", false) || ReadBool(rt, "isInPlayMode", false);
            var isPaused = ReadBool(rt, "isPaused", false);
            return JsonSerializer.Serialize(new UnityRuntimePlayModeData
            {
                Action = action,
                IsPlaying = isPlaying,
                IsPaused = isPaused,
                IsCompiling = status.IsCompiling == true,
                HasCompilationErrors = false,
                Changed = false,
                Verified = true,
                Message = isPlaying ? "当前处于 PlayMode。" : "当前处于 EditMode。"
            }, SerializerOptions);
        }

        var commandName = action switch
        {
            "start" => "editor.playmode start",
            "stop" => "editor.playmode stop",
            "pause" => "editor.playmode pause",
            _ => throw new OfficialPipelineException(ErrorCodes.InvalidArgument, "不支持的 PlayMode 动作：" + action)
        };

        var msg = await client.ExecuteAsync(projectPath, commandName, new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        var playingAfter = action == "start";
        var pausedAfter = false;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (true)
        {
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            try
            {
                var after = await client.ExecuteAsync(projectPath, "runtime status", new Dictionary<string, object?>(), timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                playingAfter = ReadBool(after, "isPlaying", action == "start");
                pausedAfter = ReadBool(after, "isPaused", false);
                var converged = action switch
                {
                    "start" => playingAfter,
                    "stop" => !playingAfter,
                    _ => true
                };
                if (converged || DateTimeOffset.UtcNow >= deadline)
                {
                    break;
                }
            }
            catch (OfficialPipelineException) when (DateTimeOffset.UtcNow < deadline)
            {
                // PlayMode 切换可能伴随短暂域重载或 settling，继续短暂轮询直到就绪或超时。
            }
        }

        return JsonSerializer.Serialize(new UnityRuntimePlayModeData
        {
            Action = action,
            IsPlaying = playingAfter,
            IsPaused = pausedAfter,
            IsCompiling = status.IsCompiling == true,
            HasCompilationErrors = false,
            Changed = true,
            Verified = action switch
            {
                "start" => playingAfter,
                "stop" => !playingAfter,
                _ => true
            },
            Message = msg.ValueKind == JsonValueKind.String ? msg.GetString() ?? action : "已执行 PlayMode 指令：" + action
        }, SerializerOptions);
    }

    private static UnityBuildStatusData MapBuildStatus(JsonElement doc, string fallbackTarget, string? fallbackOutput)
    {
        var rawStatus = ReadString(doc, "status")?.ToLowerInvariant() ?? "idle";
        var result = ReadString(doc, "result");
        var buildId = ReadString(doc, "buildId");
        var platform = ReadString(doc, "platform") ?? fallbackTarget;
        var outputPath = ReadString(doc, "outputPath") ?? fallbackOutput ?? string.Empty;
        var totalErrors = ReadInt(doc, "totalErrors");
        var totalWarnings = ReadInt(doc, "totalWarnings");
        var durationSeconds = ReadDouble(doc, "buildTimeMs") / 1000d;

        var errors = new List<string>();
        if (doc.TryGetProperty("errors", out var errArr) && errArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errArr.EnumerateArray())
            {
                var msg = item.ValueKind == JsonValueKind.String ? item.GetString() : ReadString(item, "message");
                if (!string.IsNullOrWhiteSpace(msg)) errors.Add(msg!);
            }
        }
        var warnings = new List<string>();
        if (doc.TryGetProperty("warnings", out var warnArr) && warnArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in warnArr.EnumerateArray())
            {
                var msg = item.ValueKind == JsonValueKind.String ? item.GetString() : ReadString(item, "message");
                if (!string.IsNullOrWhiteSpace(msg)) warnings.Add(msg!);
            }
        }
        var artifacts = new List<string>();
        if (doc.TryGetProperty("files", out var filesArr) && filesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in filesArr.EnumerateArray())
            {
                var p = ReadString(item, "path");
                if (!string.IsNullOrWhiteSpace(p)) artifacts.Add(p!);
            }
        }

        var isTerminal = rawStatus is "completed" or "failed" or "interrupted";
        var succeeded = rawStatus == "completed" && string.Equals(result, "Succeeded", StringComparison.OrdinalIgnoreCase) && totalErrors == 0;
        var outputVerified = succeeded && !string.IsNullOrWhiteSpace(outputPath) && (File.Exists(outputPath) || Directory.Exists(outputPath));
        var buildState = rawStatus switch
        {
            "queued" => "queued",
            "building" => "building",
            "completed" => succeeded ? "succeeded" : "failed",
            "failed" => "failed",
            "interrupted" => "interrupted",
            _ => "none"
        };
        if (buildState == "none")
        {
            isTerminal = true;
        }

        return new UnityBuildStatusData
        {
            RemoteBuildId = buildId,
            Target = platform,
            OutputPath = outputPath,
            BuildState = buildState,
            IsTerminal = isTerminal,
            ReportResult = result,
            TotalErrors = totalErrors,
            TotalWarnings = totalWarnings,
            DurationSeconds = Math.Round(durationSeconds, 3),
            OutputVerified = outputVerified,
            RuntimeQualityVerified = false,
            Artifacts = artifacts,
            Errors = errors,
            Warnings = warnings,
            Message = buildState switch
            {
                "succeeded" => "Player Build 成功完成。",
                "failed" => "Player Build 失败。",
                "queued" or "building" => "Player Build 正在进行中。",
                _ => "当前无 Player Build 历史或进行中的构建。"
            }
        };
    }

    private sealed record BuildValidateParsed(string? Target, List<string> Scenes, string? OutputPath, bool Development, bool DryRun, bool WaitForCompletion, int TimeoutSeconds);

    private static BuildValidateParsed ReadBuildValidateInput(JsonElement root)
    {
        EnsureNoUnknownProperties(root, "target", "scenes", "outputPath", "development", "dryRun", "waitForCompletion", "timeoutSeconds");
        var target = GetOptionalString(root, "target");
        var outputPath = GetOptionalString(root, "outputPath");
        var development = GetOptionalBoolean(root, "development", false);
        var dryRun = GetOptionalBoolean(root, "dryRun", true);
        var waitForCompletion = GetOptionalBoolean(root, "waitForCompletion", true);
        var timeoutSeconds = GetOptionalInt(root, "timeoutSeconds", 600);
        if (timeoutSeconds is < 1 or > 3600)
        {
            throw new ArgumentException("timeoutSeconds 必须在 1 到 3600 之间。");
        }

        var scenes = new List<string>();
        if (root.TryGetProperty("scenes", out var scenesEl) && scenesEl.ValueKind != JsonValueKind.Null)
        {
            if (scenesEl.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("scenes 必须是字符串数组。");
            }
            foreach (var item in scenesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    throw new ArgumentException("scenes 元素必须是非空字符串。");
                }
                scenes.Add(item.GetString()!.Replace('\\', '/'));
            }
        }

        if (!dryRun && string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("dryRun=false 时必须显式提供 outputPath。");
        }

        return new BuildValidateParsed(target, scenes, outputPath, development, dryRun, waitForCompletion, timeoutSeconds);
    }

    private static string? ReadBuildStatusInput(JsonElement root)
    {
        EnsureNoUnknownProperties(root, "buildId", "jobId");
        return GetOptionalString(root, "buildId");
    }

    private sealed record AnimatorParsed(string Action, string AssetPath, bool Overwrite, bool DryRun, string? ParameterName, string? ParameterType, string? StateName);

    private static AnimatorParsed ReadAnimatorInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("输入必须是 JSON 对象。");
        }

        var action = (GetOptionalString(root, "action") ?? "create").Trim().ToLowerInvariant();
        if (action is "add_layer" or "set_state_motion" or "add_transition" or "remove_transition" or "add_condition" or "add_blend_tree")
        {
            throw new OfficialPipelineException(
                ErrorCodes.CapabilityUnsupported,
                $"Official Provider 当前不支持 unity.animator.controller 的 action：{action}。仅支持 create、inspect、add_parameter 与 add_state。");
        }

        EnsureNoUnknownProperties(root, "action", "assetPath", "overwrite", "dryRun", "parameterName", "parameterType", "stateName");
        var assetPath = RequireNonEmptyString(root, "assetPath").Replace('\\', '/');
        if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal) || !assetPath.EndsWith(".controller", StringComparison.OrdinalIgnoreCase) || assetPath.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("assetPath 必须是项目 Assets/ 下的 .controller 路径。");
        }
        if (action is not ("create" or "add_parameter" or "add_state" or "inspect"))
        {
            throw new ArgumentException("action 仅支持 create、add_parameter、add_state 或 inspect。");
        }
        var overwrite = GetOptionalBoolean(root, "overwrite", false);
        var dryRun = GetOptionalBoolean(root, "dryRun", true);
        var parameterName = GetOptionalString(root, "parameterName");
        var parameterType = GetOptionalString(root, "parameterType");
        var stateName = GetOptionalString(root, "stateName");
        if (action == "add_parameter" && string.IsNullOrWhiteSpace(parameterName))
        {
            throw new ArgumentException("add_parameter 需要提供 parameterName。");
        }
        if (action == "add_state" && string.IsNullOrWhiteSpace(stateName))
        {
            throw new ArgumentException("add_state 需要提供 stateName。");
        }
        return new AnimatorParsed(action, assetPath, overwrite, dryRun, parameterName, parameterType, stateName);
    }

    private static bool ReadProfilerInput(JsonElement root)
    {
        EnsureNoUnknownProperties(root, "includeFrameTiming");
        return GetOptionalBoolean(root, "includeFrameTiming", true);
    }

    private static string ReadPlayModeInput(JsonElement root)
    {
        EnsureNoUnknownProperties(root, "action");
        var action = (GetOptionalString(root, "action") ?? "status").Trim().ToLowerInvariant();
        if (action is not ("status" or "start" or "stop" or "pause"))
        {
            throw new ArgumentException("action 仅支持 status、start、stop 或 pause。");
        }
        return action;
    }

    private static List<UnityBuildValidationIssue> ValidateLocalBuildInputs(
        string projectPath,
        string target,
        List<string> scenes,
        string? outputPath,
        bool dryRun,
        JsonElement platformsDoc)
    {
        var issues = new List<UnityBuildValidationIssue>();
        if (platformsDoc.ValueKind == JsonValueKind.Array)
        {
            var matched = false;
            var installed = false;
            foreach (var p in platformsDoc.EnumerateArray())
            {
                if (string.Equals(ReadString(p, "name"), target, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    installed = ReadBool(p, "isInstalled", false);
                    break;
                }
            }
            if (!matched || !installed)
            {
                issues.Add(new UnityBuildValidationIssue { Field = "target", Message = $"构建目标 '{target}' 未安装或不受支持。" });
            }
        }

        if (scenes.Count == 0)
        {
            issues.Add(new UnityBuildValidationIssue { Field = "scenes", Message = "没有可用的构建场景，请在 BuildSettings 或 scenes 参数中至少指定一个 .unity 场景。" });
        }
        else
        {
            foreach (var s in scenes)
            {
                if (!s.StartsWith("Assets/", StringComparison.Ordinal) || !s.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) || s.Contains("..", StringComparison.Ordinal))
                {
                    issues.Add(new UnityBuildValidationIssue { Field = "scenes", Message = $"非法场景路径：{s}" });
                    continue;
                }
                var full = Path.GetFullPath(Path.Combine(projectPath, s));
                if (!File.Exists(full))
                {
                    issues.Add(new UnityBuildValidationIssue { Field = "scenes", Message = $"场景文件不存在：{s}" });
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            try
            {
                var fullOutput = Path.IsPathRooted(outputPath)
                    ? Path.GetFullPath(outputPath)
                    : Path.GetFullPath(Path.Combine(projectPath, outputPath));
                var projectFull = Path.GetFullPath(projectPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (var protectedFolder in new[] { "Assets", "Packages", "ProjectSettings", "Library", ".bdtool" })
                {
                    if (fullOutput.StartsWith(projectFull + protectedFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new UnityBuildValidationIssue { Field = "outputPath", Message = $"outputPath 不能位于受保护目录 {protectedFolder} 内。" });
                    }
                }
                if (!dryRun && (File.Exists(fullOutput) || Directory.Exists(fullOutput)))
                {
                    issues.Add(new UnityBuildValidationIssue { Field = "outputPath", Message = "outputPath 已存在，禁止覆盖既有构建输出。" });
                }
            }
            catch (Exception ex)
            {
                issues.Add(new UnityBuildValidationIssue { Field = "outputPath", Message = "outputPath 无效：" + ex.Message });
            }
        }

        return issues;
    }

    private static List<string> ReadBuildScenes(JsonElement settingsDoc)
    {
        var list = new List<string>();
        if (settingsDoc.ValueKind == JsonValueKind.Object && settingsDoc.TryGetProperty("scenes", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var enabled = !item.TryGetProperty("enabled", out var enEl) || enEl.ValueKind != JsonValueKind.False;
                var path = ReadString(item, "path");
                if (enabled && !string.IsNullOrWhiteSpace(path))
                {
                    list.Add(path!);
                }
            }
        }
        return list;
    }

    private static List<UnityBuildValidationIssue> ReadValidationErrors(JsonElement response)
    {
        var issues = new List<UnityBuildValidationIssue>();
        if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("validationErrors", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                issues.Add(new UnityBuildValidationIssue
                {
                    Field = ReadString(item, "field") ?? "build",
                    Message = ReadString(item, "message") ?? item.ToString()
                });
            }
        }
        return issues;
    }

    private static string ResolveProjectAssetPath(string projectPath, string assetPath)
    {
        var full = Path.GetFullPath(Path.Combine(projectPath, assetPath));
        var root = Path.GetFullPath(projectPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new OfficialPipelineException(ErrorCodes.InvalidArgument, "资产路径越出项目边界。");
        }
        return full;
    }

    private static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void EnsureNoUnknownProperties(JsonElement root, params string[] allowed)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("输入必须是 JSON 对象。");
        }
        foreach (var prop in root.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name, StringComparer.Ordinal))
            {
                throw new ArgumentException("不支持的输入字段：" + prop.Name);
            }
        }
    }

    private static string RequireNonEmptyString(JsonElement root, string name)
    {
        var value = GetOptionalString(root, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"字段 {name} 不能为空。");
        }
        return value;
    }

    private static string? GetOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String) throw new ArgumentException($"字段 {name} 必须是字符串。");
        return el.GetString();
    }

    private static bool GetOptionalBoolean(JsonElement root, string name, bool defaultValue)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return defaultValue;
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException($"字段 {name} 必须是布尔值。");
        return el.GetBoolean();
    }

    private static int GetOptionalInt(JsonElement root, string name, int defaultValue)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return defaultValue;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var val)) throw new ArgumentException($"字段 {name} 必须是整数。");
        return val;
    }

    private static bool TryGetProp(JsonElement el, string prop, out JsonElement value)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }
        if (el.TryGetProperty(prop, out value))
        {
            return true;
        }
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, prop, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement el, string prop) =>
        TryGetProp(el, prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool ReadBool(JsonElement el, string prop, bool fallback) =>
        TryGetProp(el, prop, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : fallback;

    private static int ReadInt(JsonElement el, string prop) =>
        TryGetProp(el, prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : 0;

    private static long ReadLong(JsonElement el, string prop) =>
        TryGetProp(el, prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)
            ? l
            : 0;

    private static double ReadDouble(JsonElement el, string prop) =>
        TryGetProp(el, prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d
            : 0d;
}
