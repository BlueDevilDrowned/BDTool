using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Official;

/// <summary>
/// 将公开的 <c>unity.tests.run</c>、<c>unity.tests.status</c>、内部 <c>unity.tests.cancel</c>
/// 与 <c>unity.screenshot.capture</c> 映射为官方 Pipeline 的 <c>test *</c> 和 <c>capture *</c> 命令。
/// </summary>
internal static class OfficialTestsAndScreenshotProtocol
{
    private const int PollIntervalMilliseconds = 250;

    private static readonly string[] TestsRunProperties =
    {
        "mode",
        "filter",
        "filterType",
        "includeExplicit",
        "waitForCompletion",
        "timeoutSeconds"
    };

    private static readonly string[] TestsStatusProperties =
    {
        "includeDetails"
    };

    private static readonly string[] ScreenshotProperties =
    {
        "view",
        "source",
        "camera",
        "width",
        "height",
        "includeUi"
    };

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static void ValidateTestsRunInput(JsonElement root) => _ = ReadTestsRunInput(root);

    public static void ValidateTestsStatusInput(JsonElement root) => _ = ReadTestsStatusInput(root);

    public static void ValidateScreenshotInput(JsonElement root) => _ = ReadScreenshotInput(root);

    public static async Task<string> RunTestsAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);

        var parsed = ReadTestsRunInput(input);
        var officialMode = parsed.Mode switch
        {
            "EditMode" => "editor",
            "PlayMode" => "playmode",
            _ => "all"
        };

        if (!parsed.WaitForCompletion && string.Equals(parsed.Mode, "All", StringComparison.Ordinal))
        {
            throw new OfficialPipelineException(
                ErrorCodes.InvalidArgument,
                "Official Provider 异步测试仅支持 EditMode 或 PlayMode 单模式；All 模式请将 waitForCompletion 设为 true。");
        }

        // PlayMode 触发域重载会中断当前 HTTP 连接，必须以 async-tests=true 发起并轮询 test status。
        var useAsyncWire = !parsed.WaitForCompletion
            || string.Equals(parsed.Mode, "PlayMode", StringComparison.Ordinal);

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["mode"] = officialMode,
            ["filter-type"] = parsed.FilterType,
            ["include-explicit"] = parsed.IncludeExplicit,
            ["async-tests"] = useAsyncWire,
            ["timeout"] = Math.Max(1d, timeoutMilliseconds / 1000d)
        };
        if (!string.IsNullOrWhiteSpace(parsed.Filter))
        {
            parameters["filter"] = parsed.Filter;
        }

        var response = await client.ExecuteAsync(
                projectPath,
                "test run",
                parameters,
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);

        if (response.ValueKind != JsonValueKind.Object)
        {
            throw new OfficialPipelineException(ErrorCodes.ExecutionFailed, "Official test run 响应不是 JSON 对象。");
        }

        if (TryGetBool(response, "success", out var innerSuccess) && !innerSuccess)
        {
            var err = GetString(response, "error") ?? GetString(response, "message") ?? "Official test run 执行失败。";
            throw MapTestError(err);
        }

        var marker = GetString(response, "result")?.Trim().ToLowerInvariant();
        if (!parsed.WaitForCompletion)
        {
            var runningData = new UnityTestsRunData
            {
                Mode = parsed.Mode,
                Filter = parsed.Filter,
                FilterType = parsed.FilterType,
                WaitForCompletion = false,
                RunState = marker is "completed" ? "completed" : "running",
                IsTerminal = marker is "completed",
                AllPassed = false,
                Message = GetString(response, "message") ?? "已发起 Unity 测试运行，请查询状态获取终态。"
            };
            if (runningData.IsTerminal)
            {
                PopulateRunMetrics(response, runningData, includeDetails: true);
            }

            return JsonSerializer.Serialize(runningData, JsonSerializerOptions.Web);
        }

        if (marker == "running")
        {
            var polled = await PollUntilTerminalAsync(
                    client,
                    projectPath,
                    parsed.Mode,
                    parsed.Filter,
                    parsed.FilterType,
                    timeoutMilliseconds,
                    cancellationToken)
                .ConfigureAwait(false);
            return JsonSerializer.Serialize(polled, JsonSerializerOptions.Web);
        }

        if (marker == "playmode_running")
        {
            var editModeData = new UnityTestsRunData
            {
                Mode = "All",
                Filter = parsed.Filter,
                FilterType = parsed.FilterType,
                WaitForCompletion = true
            };
            PopulateRunMetrics(response, editModeData, includeDetails: true);
            var playModePolled = await PollUntilTerminalAsync(
                    client,
                    projectPath,
                    "PlayMode",
                    parsed.Filter,
                    parsed.FilterType,
                    timeoutMilliseconds,
                    cancellationToken)
                .ConfigureAwait(false);
            var combined = CombineAllModes(editModeData, playModePolled, parsed.Filter, parsed.FilterType);
            return JsonSerializer.Serialize(combined, JsonSerializerOptions.Web);
        }

        var syncData = new UnityTestsRunData
        {
            Mode = parsed.Mode,
            Filter = parsed.Filter,
            FilterType = parsed.FilterType,
            WaitForCompletion = true,
            RunState = "completed",
            IsTerminal = true
        };
        PopulateRunMetrics(response, syncData, includeDetails: true);
        syncData.AllPassed = syncData.Failed == 0 && syncData.Inconclusive == 0;
        syncData.Message = GetString(response, "message")
            ?? $"Tests completed: {syncData.Passed}/{syncData.Total} passed, {syncData.Failed} failed.";
        return JsonSerializer.Serialize(syncData, JsonSerializerOptions.Web);
    }

    public static async Task<string> GetTestsStatusAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);

        var includeDetails = ReadTestsStatusInput(input);
        var response = await client.ExecuteAsync(
                projectPath,
                "test status",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);

        var statusData = ParseStatusElement(response, includeDetails);
        return JsonSerializer.Serialize(statusData, JsonSerializerOptions.Web);
    }

    public static async Task<string> CancelTestsAsync(
        IOfficialPipelineClient client,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);

        var response = await client.ExecuteAsync(
                projectPath,
                "test cancel",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);

        var status = GetString(response, "status")?.Trim().ToLowerInvariant() ?? string.Empty;
        var cancelled = status == "cancelled";
        return JsonSerializer.Serialize(
            new
            {
                cancelled,
                status,
                message = GetString(response, "message") ?? string.Empty
            },
            JsonSerializerOptions.Web);
    }

    public static async Task<string> CaptureScreenshotAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);

        var parsed = ReadScreenshotInput(input);
        var command = string.Equals(parsed.View, "scene", StringComparison.Ordinal)
            ? "capture scene_view"
            : "capture game_view";

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["width"] = parsed.Width,
            ["height"] = parsed.Height
        };
        if (parsed.Source is not null)
        {
            parameters["source"] = parsed.Source;
        }
        else if (string.Equals(parsed.View, "scene", StringComparison.Ordinal))
        {
            // 批处理模式下默认使用 camera 以稳定渲染 Scene 视图；交互式可传 source=screen。
            parameters["source"] = "camera";
        }

        if (string.Equals(parsed.View, "game", StringComparison.Ordinal))
        {
            if (parsed.Camera is not null)
            {
                parameters["camera"] = parsed.Camera;
            }

            if (!parsed.IncludeUi)
            {
                parameters["overlay"] = "false";
            }
        }

        JsonElement response;
        try
        {
            response = await client.ExecuteAsync(
                    projectPath,
                    command,
                    parameters,
                    timeoutMilliseconds,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OfficialPipelineException exception)
        {
            throw MapScreenshotException(exception);
        }

        if (response.ValueKind != JsonValueKind.Object)
        {
            throw new OfficialPipelineException(ErrorCodes.ExecutionFailed, "Official 截图响应不是 JSON 对象。");
        }

        var base64 = GetString(response, "base64");
        if (string.IsNullOrWhiteSpace(base64))
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "Official 截图响应未包含 PNG base64 图像。");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new OfficialPipelineException(ErrorCodes.ExecutionFailed, "Official 截图返回的 base64 无效。");
        }

        if (!IsValidPng(bytes))
        {
            throw new OfficialPipelineException(ErrorCodes.ExecutionFailed, "Official 截图返回的不是有效 PNG 数据。");
        }

        var payload = new UnityScreenshotCapturePayload
        {
            View = parsed.View,
            Source = GetString(response, "source") ?? parsed.Source ?? parsed.View,
            Width = GetInt(response, "width") is > 0 and var w ? w : parsed.Width,
            Height = GetInt(response, "height") is > 0 and var h ? h : parsed.Height,
            Encoding = "png",
            Base64Png = base64,
            Message = GetString(response, "message") ?? $"Captured {parsed.View} view via Official Pipeline."
        };
        return JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
    }

    private static async Task<UnityTestsRunData> PollUntilTerminalAsync(
        IOfficialPipelineClient client,
        string projectPath,
        string mode,
        string? filter,
        string filterType,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(Math.Max(1000, timeoutMilliseconds));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
            {
                return new UnityTestsRunData
                {
                    Mode = mode,
                    Filter = filter,
                    FilterType = filterType,
                    WaitForCompletion = true,
                    RunState = "timeout",
                    IsTerminal = true,
                    AllPassed = false,
                    Message = $"Unity 测试在 {timeoutMilliseconds}ms 超时窗口内未到达终态。"
                };
            }

            await Task.Delay(PollIntervalMilliseconds, cancellationToken).ConfigureAwait(false);

            JsonElement statusElement;
            try
            {
                statusElement = await client.ExecuteAsync(
                        projectPath,
                        "test status",
                        new Dictionary<string, object?>(StringComparer.Ordinal),
                        Math.Min(timeoutMilliseconds, 30_000),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OfficialPipelineException exception) when (exception.Code == ErrorCodes.EditorDisconnected
                || exception.Code == ErrorCodes.EditorNotReady)
            {
                // PlayMode 进入/退出域重载期间允许短暂重连等待，直到总超时。
                continue;
            }

            var status = ParseStatusElement(statusElement, includeDetails: true);
            if (!status.IsTerminal || string.Equals(status.RunState, "no_tests", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return new UnityTestsRunData
            {
                Mode = string.IsNullOrWhiteSpace(status.Mode) ? mode : status.Mode,
                Filter = filter,
                FilterType = filterType,
                WaitForCompletion = true,
                RunState = status.RunState,
                IsTerminal = true,
                AllPassed = status.AllPassed,
                Total = status.Total,
                Passed = status.Passed,
                Failed = status.Failed,
                Skipped = status.Skipped,
                Inconclusive = status.Inconclusive,
                DurationSeconds = status.DurationSeconds,
                Failures = status.Failures,
                Tests = status.Tests,
                Message = status.Message
            };
        }
    }

    private static UnityTestsRunData CombineAllModes(
        UnityTestsRunData editMode,
        UnityTestsRunData playMode,
        string? filter,
        string filterType)
    {
        var tests = new List<UnityTestCaseResultData>(editMode.Tests.Count + playMode.Tests.Count);
        tests.AddRange(editMode.Tests);
        tests.AddRange(playMode.Tests);

        var failures = new List<UnityTestCaseResultData>(editMode.Failures.Count + playMode.Failures.Count);
        failures.AddRange(editMode.Failures);
        failures.AddRange(playMode.Failures);

        var runState = playMode.RunState;
        var total = editMode.Total + playMode.Total;
        var passed = editMode.Passed + playMode.Passed;
        var failed = editMode.Failed + playMode.Failed;
        var skipped = editMode.Skipped + playMode.Skipped;
        var inconclusive = editMode.Inconclusive + playMode.Inconclusive;
        var allPassed = string.Equals(runState, "completed", StringComparison.OrdinalIgnoreCase)
            && failed == 0
            && inconclusive == 0;

        return new UnityTestsRunData
        {
            Mode = "All",
            Filter = filter,
            FilterType = filterType,
            WaitForCompletion = true,
            RunState = runState,
            IsTerminal = true,
            AllPassed = allPassed,
            Total = total,
            Passed = passed,
            Failed = failed,
            Skipped = skipped,
            Inconclusive = inconclusive,
            DurationSeconds = Math.Round(editMode.DurationSeconds + playMode.DurationSeconds, 3),
            Failures = failures,
            Tests = tests,
            Message = $"All modes {runState}: {passed}/{total} passed, {failed} failed."
        };
    }

    private static UnityTestsStatusData ParseStatusElement(JsonElement response, bool includeDetails)
    {
        if (response.ValueKind != JsonValueKind.Object)
        {
            throw new OfficialPipelineException(ErrorCodes.ExecutionFailed, "Official test status 响应不是 JSON 对象。");
        }

        var rawStatus = (GetString(response, "status") ?? "no_tests").Trim().ToLowerInvariant();
        var data = new UnityTestsStatusData
        {
            RunState = rawStatus,
            IsTerminal = rawStatus is "completed" or "error" or "cancelled" or "no_tests",
            DurationSeconds = GetDouble(response, "duration") ?? 0d,
            Message = GetString(response, "message") ?? string.Empty
        };

        if (rawStatus == "completed")
        {
            PopulateStatusMetrics(response, data, includeDetails);
            data.AllPassed = data.Failed == 0 && data.Inconclusive == 0;
            if (string.IsNullOrWhiteSpace(data.Message))
            {
                data.Message = $"Tests completed: {data.Passed}/{data.Total} passed, {data.Failed} failed.";
            }
        }
        else if (rawStatus == "running")
        {
            data.IsTerminal = false;
            data.AllPassed = false;
            if (string.IsNullOrWhiteSpace(data.Message))
            {
                data.Message = "Test execution in progress.";
            }
        }
        else if (rawStatus == "cancelled")
        {
            data.AllPassed = false;
        }
        else if (rawStatus == "error")
        {
            data.AllPassed = false;
        }
        else
        {
            data.RunState = "no_tests";
            data.IsTerminal = true;
            data.AllPassed = false;
        }

        return data;
    }

    private static void PopulateRunMetrics(JsonElement response, UnityTestsRunData target, bool includeDetails)
    {
        var summary = ReadSummary(response);
        target.Total = summary.Total;
        target.Passed = summary.Passed;
        target.Failed = summary.Failed;
        target.Skipped = summary.Skipped;
        target.Inconclusive = summary.Inconclusive;
        target.DurationSeconds = GetDouble(response, "duration") ?? target.DurationSeconds;

        var (tests, failures) = ReadCaseResults(response, includeDetails);
        target.Tests = tests;
        target.Failures = failures;
        if (target.Total == 0 && tests.Count > 0)
        {
            target.Total = tests.Count;
        }
    }

    private static void PopulateStatusMetrics(JsonElement response, UnityTestsStatusData target, bool includeDetails)
    {
        var summary = ReadSummary(response);
        target.Total = summary.Total;
        target.Passed = summary.Passed;
        target.Failed = summary.Failed;
        target.Skipped = summary.Skipped;
        target.Inconclusive = summary.Inconclusive;

        var (tests, failures) = ReadCaseResults(response, includeDetails);
        target.Tests = tests;
        target.Failures = failures;
        if (target.Total == 0 && tests.Count > 0)
        {
            target.Total = tests.Count;
        }
    }

    private static (int Total, int Passed, int Failed, int Skipped, int Inconclusive) ReadSummary(JsonElement root)
    {
        if (!TryGetPropertyIgnoreCase(root, "summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
        {
            return (0, 0, 0, 0, 0);
        }

        var passed = GetInt(summary, "passed") ?? 0;
        var failed = GetInt(summary, "failed") ?? 0;
        var skipped = GetInt(summary, "skipped") ?? 0;
        var inconclusive = GetInt(summary, "inconclusive") ?? 0;
        var total = GetInt(summary, "total") ?? (passed + failed + skipped + inconclusive);
        return (total, passed, failed, skipped, inconclusive);
    }

    private static (List<UnityTestCaseResultData> Tests, List<UnityTestCaseResultData> Failures) ReadCaseResults(
        JsonElement root,
        bool includeDetails)
    {
        var tests = new List<UnityTestCaseResultData>();
        var failures = new List<UnityTestCaseResultData>();
        if (!TryGetPropertyIgnoreCase(root, "results", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return (tests, failures);
        }

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var fullName = GetString(item, "fullName") ?? GetString(item, "name") ?? string.Empty;
            var status = GetString(item, "status") ?? "Unknown";
            var caseResult = new UnityTestCaseResultData
            {
                Name = GetString(item, "name") ?? ExtractShortName(fullName),
                FullName = fullName,
                Status = status,
                DurationSeconds = GetDouble(item, "duration") ?? 0d,
                Message = GetString(item, "message"),
                StackTrace = GetString(item, "stackTrace")
            };

            if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(caseResult);
            }

            if (includeDetails)
            {
                tests.Add(caseResult);
            }
        }

        return (tests, failures);
    }

    private static OfficialPipelineException MapTestError(string message)
    {
        if (message.Contains("Invalid", StringComparison.OrdinalIgnoreCase))
        {
            return new OfficialPipelineException(ErrorCodes.InvalidArgument, message);
        }

        if (message.Contains("PlayMode tests cannot run synchronously", StringComparison.OrdinalIgnoreCase)
            || message.Contains("compiling", StringComparison.OrdinalIgnoreCase))
        {
            return new OfficialPipelineException(ErrorCodes.PreconditionFailed, message);
        }

        return new OfficialPipelineException(ErrorCodes.ExecutionFailed, message);
    }

    private static OfficialPipelineException MapScreenshotException(OfficialPipelineException exception)
    {
        var combined = (exception.Message ?? string.Empty)
            + " "
            + (exception.Details.TryGetValue("errorDetails", out var details) ? details : string.Empty);

        if (combined.Contains("No Game view window", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("not drawn in batchmode", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("has not rendered a frame", StringComparison.OrdinalIgnoreCase))
        {
            var enrichedDetails = new Dictionary<string, string>(exception.Details, StringComparer.Ordinal)
            {
                ["guidance"] = "includeUi=true 需要 Unity Game View 打开并聚焦；可改传 includeUi=false 仅渲染 Camera 画面，或先聚焦 Game View 后重试。"
            };
            return new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                combined.Trim() + "（提示：可改传 includeUi=false 仅渲染 Camera 画面，或在 Unity Editor 中打开并聚焦 Game View 后重试。）",
                enrichedDetails);
        }

        if (combined.Contains("-nographics", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("No GPU available", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("No active Scene View", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("No camera found", StringComparison.OrdinalIgnoreCase))
        {
            return new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                combined.Trim(),
                exception.Details);
        }

        return exception;
    }

    private static bool IsValidPng(byte[] bytes)
    {
        if (bytes.Length < 24)
        {
            return false;
        }

        for (var i = 0; i < PngSignature.Length; i++)
        {
            if (bytes[i] != PngSignature[i])
            {
                return false;
            }
        }

        return true;
    }

    private static (string Mode, string? Filter, string FilterType, bool IncludeExplicit, bool WaitForCompletion, int TimeoutSeconds)
        ReadTestsRunInput(JsonElement root)
    {
        EnsureAllowedProperties(root, TestsRunProperties);
        var modeRaw = ReadOptionalString(root, "mode") ?? "EditMode";
        var mode = modeRaw.Trim().ToLowerInvariant() switch
        {
            "editmode" or "editor" => "EditMode",
            "playmode" or "play" => "PlayMode",
            "all" => "All",
            _ => throw new ArgumentException($"不支持的 mode：{modeRaw}")
        };

        var filter = ReadOptionalString(root, "filter")?.Trim();
        if (string.IsNullOrEmpty(filter))
        {
            filter = null;
        }

        var filterTypeRaw = ReadOptionalString(root, "filterType") ?? "testName";
        var filterType = filterTypeRaw.Trim().ToLowerInvariant() switch
        {
            "testname" => "testName",
            "assembly" => "assembly",
            "category" => "category",
            _ => throw new ArgumentException($"不支持的 filterType：{filterTypeRaw}")
        };

        var includeExplicit = ReadOptionalBool(root, "includeExplicit", false);
        var waitForCompletion = ReadOptionalBool(root, "waitForCompletion", true);
        var timeoutSeconds = ReadOptionalInt(root, "timeoutSeconds", 300);
        if (timeoutSeconds is < 1 or > 3600)
        {
            throw new ArgumentException("timeoutSeconds 必须在 1 到 3600 之间。");
        }

        return (mode, filter, filterType, includeExplicit, waitForCompletion, timeoutSeconds);
    }

    private static bool ReadTestsStatusInput(JsonElement root)
    {
        EnsureAllowedProperties(root, TestsStatusProperties);
        return ReadOptionalBool(root, "includeDetails", true);
    }

    private static (string View, string? Source, string? Camera, int Width, int Height, bool IncludeUi)
        ReadScreenshotInput(JsonElement root)
    {
        EnsureAllowedProperties(root, ScreenshotProperties);
        var viewRaw = ReadOptionalString(root, "view") ?? "game";
        var view = viewRaw.Trim().ToLowerInvariant() switch
        {
            "game" => "game",
            "scene" => "scene",
            _ => throw new ArgumentException($"不支持的 view：{viewRaw}")
        };

        var sourceRaw = ReadOptionalString(root, "source");
        string? source = null;
        if (!string.IsNullOrWhiteSpace(sourceRaw))
        {
            source = sourceRaw.Trim().ToLowerInvariant() switch
            {
                "screen" => "screen",
                "camera" => "camera",
                _ => throw new ArgumentException($"不支持的 source：{sourceRaw}")
            };
        }

        var camera = ReadOptionalString(root, "camera")?.Trim().TrimStart('/').Trim();
        if (string.IsNullOrEmpty(camera))
        {
            camera = null;
        }

        if (camera is not null && !string.Equals(view, "game", StringComparison.Ordinal))
        {
            throw new ArgumentException("camera 仅在 view=\"game\" 时受支持。");
        }

        var width = ReadOptionalInt(root, "width", 1280);
        var height = ReadOptionalInt(root, "height", 720);
        if (width is < 1 or > 4096 || height is < 1 or > 4096)
        {
            throw new ArgumentException("width 与 height 必须在 1 到 4096 之间。");
        }

        var includeUi = ReadOptionalBool(root, "includeUi", false);
        return (view, source, camera, width, height, includeUi);
    }

    private static void EnsureAllowedProperties(JsonElement root, string[] allowedProperties)
    {
        var allowed = new HashSet<string>(allowedProperties, StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw new ArgumentException("输入包含未知字段：" + property.Name);
            }
        }
    }

    private static string? ReadOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : throw new ArgumentException($"字段 {name} 必须是字符串。");
    }

    private static bool ReadOptionalBool(JsonElement root, string name, bool defaultValue)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            return defaultValue;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException($"字段 {name} 必须是布尔值。")
        };
    }

    private static int ReadOptionalInt(JsonElement root, string name, int defaultValue)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            return defaultValue;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value))
        {
            throw new ArgumentException($"字段 {name} 必须是整数。");
        }

        return value;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string propertyName)
    {
        return TryGetPropertyIgnoreCase(obj, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool TryGetBool(JsonElement obj, string propertyName, out bool result)
    {
        if (TryGetPropertyIgnoreCase(obj, propertyName, out var value))
        {
            if (value.ValueKind == JsonValueKind.True)
            {
                result = true;
                return true;
            }

            if (value.ValueKind == JsonValueKind.False)
            {
                result = false;
                return true;
            }
        }

        result = false;
        return false;
    }

    private static int? GetInt(JsonElement obj, string propertyName)
    {
        return TryGetPropertyIgnoreCase(obj, propertyName, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
                ? number
                : null;
    }

    private static double? GetDouble(JsonElement obj, string propertyName)
    {
        return TryGetPropertyIgnoreCase(obj, propertyName, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number)
                ? number
                : null;
    }

    private static string ExtractShortName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return string.Empty;
        }

        var idx = fullName.LastIndexOf('.');
        return idx >= 0 && idx + 1 < fullName.Length ? fullName[(idx + 1)..] : fullName;
    }
}
