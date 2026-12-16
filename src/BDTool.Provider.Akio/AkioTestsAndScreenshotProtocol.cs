using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Akio;

/// <summary>
/// <c>unity.tests.run</c>、<c>unity.tests.status</c> 与 <c>unity.screenshot.capture</c> 的 Akio 协议适配。
/// </summary>
internal static class AkioTestsAndScreenshotProtocol
{
    internal const string RunTestsToolName = "run_tests";
    internal const string GetTestStatusToolName = "get_test_status";
    internal const string CaptureScreenshotToolName = "capture_screenshot";
    internal const int PollIntervalMilliseconds = 250;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    internal sealed record TestsRunRequest(
        string Mode,
        string? Filter,
        string FilterType,
        bool IncludeExplicit,
        bool WaitForCompletion,
        int TimeoutSeconds);

    internal sealed record TestsStatusRequest(bool IncludeDetails);

    internal sealed record ScreenshotCaptureRequest(
        string View,
        string? Source,
        string? Camera,
        int Width,
        int Height,
        bool IncludeUi);

    internal static TestsRunRequest ParseTestsRunRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityTestsRun,
            static name => name is "mode" or "filter" or "filterType" or "includeExplicit" or "waitForCompletion" or "timeoutSeconds");

        var modeRaw = GetOptionalString(fields, "mode", CapabilityIds.UnityTestsRun) ?? "EditMode";
        var mode = modeRaw.Trim().ToLowerInvariant() switch
        {
            "editmode" or "editor" => "EditMode",
            "playmode" or "play" => "PlayMode",
            "all" => "All",
            _ => throw CreateInvalidInput(CapabilityIds.UnityTestsRun, "mode_invalid")
        };

        var filter = GetOptionalString(fields, "filter", CapabilityIds.UnityTestsRun)?.Trim();
        if (string.IsNullOrEmpty(filter))
        {
            filter = null;
        }

        var filterTypeRaw = GetOptionalString(fields, "filterType", CapabilityIds.UnityTestsRun) ?? "testName";
        var filterType = filterTypeRaw.Trim().ToLowerInvariant() switch
        {
            "testname" => "testName",
            "assembly" => "assembly",
            "category" => "category",
            _ => throw CreateInvalidInput(CapabilityIds.UnityTestsRun, "filter_type_invalid")
        };

        var includeExplicit = GetOptionalBoolean(fields, "includeExplicit", false, CapabilityIds.UnityTestsRun);
        var waitForCompletion = GetOptionalBoolean(fields, "waitForCompletion", true, CapabilityIds.UnityTestsRun);
        var timeoutSeconds = GetOptionalInt32(fields, "timeoutSeconds", 300, CapabilityIds.UnityTestsRun);
        if (timeoutSeconds is < 1 or > 3600)
        {
            throw CreateInvalidInput(CapabilityIds.UnityTestsRun, "timeout_out_of_range");
        }

        return new TestsRunRequest(mode, filter, filterType, includeExplicit, waitForCompletion, timeoutSeconds);
    }

    internal static TestsStatusRequest ParseTestsStatusRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityTestsStatus,
            static name => name is "includeDetails");
        var includeDetails = GetOptionalBoolean(fields, "includeDetails", true, CapabilityIds.UnityTestsStatus);
        return new TestsStatusRequest(includeDetails);
    }

    internal static ScreenshotCaptureRequest ParseScreenshotRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityScreenshotCapture,
            static name => name is "view" or "source" or "camera" or "width" or "height" or "includeUi");

        var viewRaw = GetOptionalString(fields, "view", CapabilityIds.UnityScreenshotCapture) ?? "game";
        var view = viewRaw.Trim().ToLowerInvariant() switch
        {
            "game" => "game",
            "scene" => "scene",
            _ => throw CreateInvalidInput(CapabilityIds.UnityScreenshotCapture, "view_invalid")
        };

        var sourceRaw = GetOptionalString(fields, "source", CapabilityIds.UnityScreenshotCapture);
        string? source = null;
        if (!string.IsNullOrWhiteSpace(sourceRaw))
        {
            source = sourceRaw.Trim().ToLowerInvariant() switch
            {
                "screen" => "screen",
                "camera" => "camera",
                _ => throw CreateInvalidInput(CapabilityIds.UnityScreenshotCapture, "source_invalid")
            };
        }

        var camera = GetOptionalString(fields, "camera", CapabilityIds.UnityScreenshotCapture)?.Trim().TrimStart('/').Trim();
        if (string.IsNullOrEmpty(camera))
        {
            camera = null;
        }

        if (camera is not null && !string.Equals(view, "game", StringComparison.Ordinal))
        {
            throw CreateInvalidInput(CapabilityIds.UnityScreenshotCapture, "camera_only_supported_for_game");
        }

        var width = GetOptionalInt32(fields, "width", 1280, CapabilityIds.UnityScreenshotCapture);
        var height = GetOptionalInt32(fields, "height", 720, CapabilityIds.UnityScreenshotCapture);
        if (width is < 1 or > 4096 || height is < 1 or > 4096)
        {
            throw CreateInvalidInput(CapabilityIds.UnityScreenshotCapture, "dimensions_out_of_range");
        }

        var includeUi = GetOptionalBoolean(fields, "includeUi", false, CapabilityIds.UnityScreenshotCapture);
        return new ScreenshotCaptureRequest(view, source, camera, width, height, includeUi);
    }

    internal static string CreateRunTestsToolInput(TestsRunRequest request)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["testMode"] = request.Mode,
            ["includeDetails"] = true
        };
        if (!string.IsNullOrWhiteSpace(request.Filter))
        {
            switch (request.FilterType)
            {
                case "category":
                    payload["category"] = request.Filter;
                    break;
                case "assembly":
                    payload["namespace"] = request.Filter;
                    break;
                default:
                    payload["filter"] = request.Filter;
                    break;
            }
        }

        return JsonSerializer.Serialize(payload);
    }

    internal static string CreateGetTestStatusToolInput(bool includeDetails) =>
        JsonSerializer.Serialize(new
        {
            includeTestResults = includeDetails,
            includeFileContent = false
        });

    internal static string CreateCaptureScreenshotToolInput(ScreenshotCaptureRequest request) =>
        JsonSerializer.Serialize(new
        {
            captureMode = request.View,
            width = request.Width,
            height = request.Height,
            includeUI = request.IncludeUi,
            encodeAsBase64 = true
        });

    internal static string? ExtractRemoteRunId(UnityCliProcessResult result, string stage)
    {
        using var document = ParseSuccessOrThrowToolError(result, stage, RunTestsToolName, isScreenshot: false);
        var data = RequireDataObject(document.RootElement, stage, RunTestsToolName);
        ThrowIfToolError(data, stage, RunTestsToolName, isScreenshot: false);

        var runId = GetString(data, "runId");
        return string.IsNullOrWhiteSpace(runId) ? null : runId;
    }

    internal static UnityTestsStatusData ParseTestStatus(
        UnityCliProcessResult result,
        string stage,
        bool includeDetails)
    {
        using var document = ParseSuccessOrThrowToolError(result, stage, GetTestStatusToolName, isScreenshot: false);
        var data = RequireDataObject(document.RootElement, stage, GetTestStatusToolName);
        ThrowIfToolError(data, stage, GetTestStatusToolName, isScreenshot: false);

        var rawStatus = (GetString(data, "status") ?? "idle").Trim().ToLowerInvariant();
        if (rawStatus is "idle" or "no_tests")
        {
            return new UnityTestsStatusData
            {
                RunState = "no_tests",
                IsTerminal = true,
                AllPassed = false,
                Message = GetString(data, "message") ?? "No test run in progress."
            };
        }

        if (rawStatus == "running")
        {
            return new UnityTestsStatusData
            {
                RemoteRunId = GetString(data, "runId"),
                Mode = GetString(data, "testMode") ?? string.Empty,
                RunState = "running",
                IsTerminal = false,
                AllPassed = false,
                DurationSeconds = GetDouble(data, "elapsedSeconds") ?? 0d,
                Message = GetString(data, "message") ?? "Test execution in progress."
            };
        }

        if (rawStatus == "error")
        {
            var code = GetString(data, "code") ?? string.Empty;
            var isTimeout = string.Equals(code, "RUNNER_TIMEOUT", StringComparison.OrdinalIgnoreCase);
            return new UnityTestsStatusData
            {
                RemoteRunId = GetString(data, "runId"),
                Mode = GetString(data, "testMode") ?? string.Empty,
                RunState = isTimeout ? "timeout" : "error",
                IsTerminal = true,
                AllPassed = false,
                DurationSeconds = GetDouble(data, "elapsedSeconds") ?? 0d,
                Message = GetString(data, "message") ?? GetString(data, "error") ?? "Test runner error."
            };
        }

        if (rawStatus == "completed")
        {
            var total = GetInt(data, "totalTests") ?? 0;
            var passed = GetInt(data, "passedTests") ?? 0;
            var failed = GetInt(data, "failedTests") ?? 0;
            var skipped = GetInt(data, "skippedTests") ?? 0;
            var inconclusive = GetInt(data, "inconclusiveTests") ?? 0;

            var failures = ReadFailures(data);
            var tests = includeDetails ? ReadTests(data) : new List<UnityTestCaseResultData>();
            if (total == 0 && tests.Count > 0)
            {
                total = tests.Count;
            }

            var durationSeconds = tests.Count > 0
                ? Math.Round(tests.Sum(t => t.DurationSeconds), 3)
                : 0d;

            return new UnityTestsStatusData
            {
                RemoteRunId = GetString(data, "runId"),
                Mode = GetString(data, "testMode") ?? string.Empty,
                RunState = "completed",
                IsTerminal = true,
                AllPassed = failed == 0 && inconclusive == 0,
                Total = total,
                Passed = passed,
                Failed = failed,
                Skipped = skipped,
                Inconclusive = inconclusive,
                DurationSeconds = durationSeconds,
                Failures = failures,
                Tests = tests,
                Message = $"Tests completed: {passed}/{total} passed, {failed} failed."
            };
        }

        return new UnityTestsStatusData
        {
            RemoteRunId = GetString(data, "runId"),
            Mode = GetString(data, "testMode") ?? string.Empty,
            RunState = rawStatus,
            IsTerminal = true,
            AllPassed = false,
            Message = GetString(data, "message") ?? $"Unknown test status: {rawStatus}"
        };
    }

    internal static string SerializeTestsRunData(UnityTestsRunData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    internal static string SerializeTestsStatusData(UnityTestsStatusData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    internal static string ParseAndSerializeScreenshotPayload(
        UnityCliProcessResult result,
        ScreenshotCaptureRequest request,
        string stage)
    {
        using var document = ParseSuccessOrThrowToolError(result, stage, CaptureScreenshotToolName, isScreenshot: true);
        var data = RequireDataObject(document.RootElement, stage, CaptureScreenshotToolName);
        ThrowIfToolError(data, stage, CaptureScreenshotToolName, isScreenshot: true);

        var base64 = GetString(data, "base64Data");
        if (string.IsNullOrWhiteSpace(base64))
        {
            throw new EditorException(
                ErrorCodes.PreconditionFailed,
                "Akio capture_screenshot 未返回 PNG base64Data。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = stage,
                    ["toolName"] = CaptureScreenshotToolName
                });
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new EditorException(
                ErrorCodes.ExecutionFailed,
                "Akio capture_screenshot 返回的 base64Data 格式无效。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = stage,
                    ["toolName"] = CaptureScreenshotToolName
                });
        }

        if (!IsValidPng(bytes))
        {
            throw new EditorException(
                ErrorCodes.ExecutionFailed,
                "Akio capture_screenshot 返回的图像不是合法 PNG。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = stage,
                    ["toolName"] = CaptureScreenshotToolName
                });
        }

        var payload = new UnityScreenshotCapturePayload
        {
            View = GetString(data, "captureMode") ?? request.View,
            Source = request.Source ?? request.View,
            Width = GetInt(data, "width") is > 0 and var w ? w : request.Width,
            Height = GetInt(data, "height") is > 0 and var h ? h : request.Height,
            Encoding = "png",
            Base64Png = base64,
            Message = GetString(data, "message") ?? $"Captured {request.View} view via Akio Bridge."
        };
        return JsonSerializer.Serialize(payload, SerializerOptions);
    }

    private static List<UnityTestCaseResultData> ReadFailures(JsonElement data)
    {
        var list = new List<UnityTestCaseResultData>();
        if (!data.TryGetProperty("failures", out var failures) || failures.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in failures.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var testName = GetString(item, "testName") ?? string.Empty;
            list.Add(new UnityTestCaseResultData
            {
                Name = ExtractShortName(testName),
                FullName = testName,
                Status = "Failed",
                Message = GetString(item, "message"),
                StackTrace = GetString(item, "stackTrace")
            });
        }

        return list;
    }

    private static List<UnityTestCaseResultData> ReadTests(JsonElement data)
    {
        var list = new List<UnityTestCaseResultData>();
        if (!data.TryGetProperty("tests", out var tests) || tests.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in tests.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var fullName = GetString(item, "fullName") ?? GetString(item, "name") ?? string.Empty;
            list.Add(new UnityTestCaseResultData
            {
                Name = GetString(item, "name") ?? ExtractShortName(fullName),
                FullName = fullName,
                Status = GetString(item, "status") ?? "Unknown",
                DurationSeconds = GetDouble(item, "duration") ?? 0d,
                Message = GetString(item, "message"),
                Output = GetString(item, "output")
            });
        }

        return list;
    }

    private static JsonDocument ParseSuccessOrThrowToolError(
        UnityCliProcessResult result,
        string stage,
        string toolName,
        bool isScreenshot)
    {
        try
        {
            return AkioCliProtocol.ParseSuccess(result, stage);
        }
        catch (EditorException exception) when (exception.Code == ErrorCodes.ExecutionFailed)
        {
            if (string.Equals(toolName, GetTestStatusToolName, StringComparison.Ordinal)
                && TryExtractCompletedOrErrorTestStatusDocument(result, out var testStatusDoc))
            {
                return testStatusDoc;
            }

            if (TryExtractToolErrorJson(result.Stdout, out var errorPayload))
            {
                using (errorPayload)
                {
                    ThrowIfToolError(errorPayload.RootElement, stage, toolName, isScreenshot);
                }
            }

            throw;
        }
    }

    private static bool TryExtractCompletedOrErrorTestStatusDocument(
        UnityCliProcessResult result,
        out JsonDocument document)
    {
        document = null!;
        if (string.IsNullOrWhiteSpace(result.Stdout))
        {
            return false;
        }

        var trimmed = result.Stdout.Trim();
        if (trimmed.StartsWith('\uFEFF'))
        {
            trimmed = trimmed[1..].TrimStart();
        }

        try
        {
            var parsed = JsonDocument.Parse(trimmed);
            var root = parsed.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && string.IsNullOrWhiteSpace(GetString(data, "error")))
            {
                var status = GetString(data, "status");
                if ((string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
                     && data.TryGetProperty("totalTests", out _))
                    || string.Equals(status, "error", StringComparison.OrdinalIgnoreCase))
                {
                    document = parsed;
                    return true;
                }
            }

            parsed.Dispose();
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryExtractToolErrorJson(string? stdout, out JsonDocument payload)
    {
        payload = null!;
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return false;
        }

        var trimmed = stdout.Trim();
        if (trimmed.StartsWith('\uFEFF'))
        {
            trimmed = trimmed[1..].TrimStart();
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && !string.IsNullOrWhiteSpace(GetString(data, "error")))
            {
                payload = JsonDocument.Parse(data.GetRawText());
                return true;
            }

            if (root.TryGetProperty("error", out var rootErr))
            {
                if (rootErr.ValueKind == JsonValueKind.Object
                    && !string.IsNullOrWhiteSpace(GetString(rootErr, "message")))
                {
                    var obj = new
                    {
                        error = GetString(rootErr, "message"),
                        code = GetString(rootErr, "code") ?? string.Empty
                    };
                    payload = JsonDocument.Parse(JsonSerializer.Serialize(obj));
                    return true;
                }

                if (rootErr.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(rootErr.GetString()))
                {
                    var obj = new { error = rootErr.GetString(), code = string.Empty };
                    payload = JsonDocument.Parse(JsonSerializer.Serialize(obj));
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonElement RequireDataObject(JsonElement root, string stage, string toolName)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.ExecutionFailed,
                $"unity-cli 工具 {toolName} 未返回有效的 data 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = stage,
                    ["toolName"] = toolName
                });
        }

        return data;
    }

    private static void ThrowIfToolError(JsonElement data, string stage, string toolName, bool isScreenshot)
    {
        var error = GetString(data, "error");
        if (string.IsNullOrWhiteSpace(error))
        {
            return;
        }

        var code = GetString(data, "code") ?? string.Empty;
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = stage,
            ["toolName"] = toolName,
            ["upstreamCode"] = code
        };

        if (isScreenshot)
        {
            var isFocusIssue = string.Equals(code, "GAME_VIEW_NOT_FOCUSED", StringComparison.OrdinalIgnoreCase)
                || error.Contains("Focus the Game View", StringComparison.OrdinalIgnoreCase);
            if (isFocusIssue)
            {
                details["guidance"] = "includeUi=true 需要 Unity Game View 打开并聚焦；可改传 includeUi=false 仅渲染 Camera 画面，或先聚焦 Game View 后重试。";
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    error + "（提示：可改传 includeUi=false 仅渲染 Camera 画面，或在 Unity Editor 中打开并聚焦 Game View 后重试。）",
                    details);
            }

            if (code is "GAME_CAPTURE_UNAVAILABLE" or "GAME_CAPTURE_BUSY"
                || error.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || error.Contains("graphics", StringComparison.OrdinalIgnoreCase)
                || error.Contains("batchmode", StringComparison.OrdinalIgnoreCase))
            {
                throw new EditorException(ErrorCodes.PreconditionFailed, error, details);
            }

            if (code == "GAME_CAPTURE_TIMEOUT")
            {
                throw new EditorException(ErrorCodes.Timeout, error, details);
            }

            if (error.Contains("Invalid", StringComparison.OrdinalIgnoreCase)
                || error.Contains("required", StringComparison.OrdinalIgnoreCase))
            {
                throw new EditorException(ErrorCodes.InvalidArgument, error, details);
            }

            throw new EditorException(ErrorCodes.ExecutionFailed, error, details);
        }

        if (code is "COMPILING" or "COMPILATION_ERRORS"
            || error.Contains("Play Mode is active", StringComparison.OrdinalIgnoreCase)
            || error.Contains("unsaved scene", StringComparison.OrdinalIgnoreCase)
            || error.Contains("compilation", StringComparison.OrdinalIgnoreCase))
        {
            throw new EditorException(ErrorCodes.PreconditionFailed, error, details);
        }

        if (error.Contains("Invalid testMode", StringComparison.OrdinalIgnoreCase))
        {
            throw new EditorException(ErrorCodes.InvalidArgument, error, details);
        }

        throw new EditorException(ErrorCodes.ExecutionFailed, error, details);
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

    private static Dictionary<string, JsonElement> ParseObjectFields(
        string inputJson,
        string operationId,
        Func<string, bool> isAllowedField)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        }
        catch (JsonException)
        {
            throw CreateInvalidInput(operationId, "invalid_json");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw CreateInvalidInput(operationId, "input_not_object");
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!isAllowedField(property.Name) || fields.ContainsKey(property.Name))
                {
                    throw CreateInvalidInput(operationId, "unexpected_or_duplicate_field");
                }

                fields[property.Name] = property.Value.Clone();
            }

            return fields;
        }
    }

    private static string? GetOptionalString(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        string operationId)
    {
        if (!fields.TryGetValue(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, name + "_not_string");
        }

        return element.GetString();
    }

    private static bool GetOptionalBoolean(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        bool defaultValue,
        string operationId)
    {
        if (!fields.TryGetValue(name, out var element))
        {
            return defaultValue;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw CreateInvalidInput(operationId, name + "_not_boolean")
        };
    }

    private static int GetOptionalInt32(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        int defaultValue,
        string operationId)
    {
        if (!fields.TryGetValue(name, out var element))
        {
            return defaultValue;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value))
        {
            throw CreateInvalidInput(operationId, name + "_not_integer");
        }

        return value;
    }

    private static EditorException CreateInvalidInput(string operationId, string reason) =>
        new(
            ErrorCodes.InvalidArgument,
            $"操作 {operationId} 输入无效（{reason}）。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = "input",
                ["operationId"] = operationId,
                ["reason"] = reason
            });

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static int? GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var element)
        && element.ValueKind == JsonValueKind.Number
        && element.TryGetInt32(out var number)
            ? number
            : null;

    private static double? GetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var element)
        && element.ValueKind == JsonValueKind.Number
        && element.TryGetDouble(out var number)
            ? number
            : null;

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
