using System;
using System.Collections.Generic;
using System.Text.Json;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

internal sealed record UnityTestsRunInput(
    string Mode,
    string? Filter,
    string FilterType,
    bool IncludeExplicit,
    bool WaitForCompletion,
    int TimeoutSeconds);

internal sealed record UnityTestsStatusInput(
    string? JobId,
    bool IncludeDetails);

internal static class UnityTestsInput
{
    public const int DefaultTimeoutSeconds = 300;
    public const int MaxTimeoutSeconds = 3600;

    private static readonly string[] s_runProperties =
    [
        "mode",
        "filter",
        "filterType",
        "includeExplicit",
        "waitForCompletion",
        "timeoutSeconds"
    ];

    private static readonly string[] s_statusProperties =
    [
        "jobId",
        "includeDetails"
    ];

    public static UnityTestsRunInput ParseRun(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_runProperties);
        var root = document.RootElement;

        var modeRaw = OperationInputParser.GetString(root, "mode");
        var mode = NormalizeMode(modeRaw);
        var filter = OperationInputParser.GetNullableString(root, "filter")?.Trim();
        if (string.IsNullOrEmpty(filter))
        {
            filter = null;
        }

        var filterTypeRaw = OperationInputParser.GetString(root, "filterType");
        var filterType = NormalizeFilterType(filterTypeRaw);
        var includeExplicit = OperationInputParser.GetBoolean(root, "includeExplicit", defaultValue: false);
        var waitForCompletion = OperationInputParser.GetBoolean(root, "waitForCompletion", defaultValue: true);
        var timeoutSeconds = OperationInputParser.GetInt32(root, "timeoutSeconds", DefaultTimeoutSeconds);
        if (timeoutSeconds is < 1 or > MaxTimeoutSeconds)
        {
            throw new OperationInputException($"字段 timeoutSeconds 必须在 1 到 {MaxTimeoutSeconds} 之间。");
        }

        return new UnityTestsRunInput(
            mode,
            filter,
            filterType,
            includeExplicit,
            waitForCompletion,
            timeoutSeconds);
    }

    public static UnityTestsStatusInput ParseStatus(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_statusProperties);
        var root = document.RootElement;

        var jobId = OperationInputParser.GetNullableString(root, "jobId")?.Trim();
        if (string.IsNullOrEmpty(jobId))
        {
            jobId = null;
        }

        var includeDetails = OperationInputParser.GetBoolean(root, "includeDetails", defaultValue: true);
        return new UnityTestsStatusInput(jobId, includeDetails);
    }

    public static string BuildRunEditorInput(UnityTestsRunInput input)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["mode"] = input.Mode,
            ["filterType"] = input.FilterType,
            ["includeExplicit"] = input.IncludeExplicit,
            ["waitForCompletion"] = input.WaitForCompletion,
            ["timeoutSeconds"] = input.TimeoutSeconds
        };
        if (input.Filter is not null)
        {
            payload["filter"] = input.Filter;
        }

        return JsonSerializer.Serialize(payload);
    }

    public static string BuildStatusEditorInput(UnityTestsStatusInput input)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["includeDetails"] = input.IncludeDetails
        };
        return JsonSerializer.Serialize(payload);
    }

    internal static string NormalizeMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "EditMode";
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "editmode" or "editor" => "EditMode",
            "playmode" or "play" => "PlayMode",
            "all" => "All",
            _ => throw new OperationInputException($"不支持的测试模式 mode：{raw}；仅允许 EditMode、PlayMode 或 All。")
        };
    }

    internal static string NormalizeFilterType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "testName";
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "testname" => "testName",
            "assembly" => "assembly",
            "category" => "category",
            _ => throw new OperationInputException($"不支持的 filterType：{raw}；仅允许 testName、assembly 或 category。")
        };
    }
}
