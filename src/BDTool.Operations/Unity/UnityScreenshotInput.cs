using System;
using System.Collections.Generic;
using System.Text.Json;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

internal sealed record UnityScreenshotCaptureInput(
    string View,
    string? Source,
    string? Camera,
    int Width,
    int Height,
    bool IncludeUi);

internal static class UnityScreenshotInput
{
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 720;
    public const int MaxDimension = 4096;

    private static readonly string[] s_allowedProperties =
    [
        "view",
        "source",
        "camera",
        "width",
        "height",
        "includeUi"
    ];

    public static UnityScreenshotCaptureInput Parse(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_allowedProperties);
        var root = document.RootElement;

        var viewRaw = OperationInputParser.GetString(root, "view");
        var view = NormalizeView(viewRaw);

        var sourceRaw = OperationInputParser.GetNullableString(root, "source");
        var source = NormalizeSource(sourceRaw);

        var camera = OperationInputParser.GetNullableString(root, "camera")?.Trim();
        if (string.IsNullOrEmpty(camera))
        {
            camera = null;
        }

        if (camera is not null && !string.Equals(view, "game", StringComparison.Ordinal))
        {
            throw new OperationInputException("字段 camera 仅在 view=\"game\" 时受支持。");
        }

        var width = OperationInputParser.GetInt32(root, "width", DefaultWidth);
        var height = OperationInputParser.GetInt32(root, "height", DefaultHeight);
        if (width is < 1 or > MaxDimension)
        {
            throw new OperationInputException($"字段 width 必须在 1 到 {MaxDimension} 之间。");
        }

        if (height is < 1 or > MaxDimension)
        {
            throw new OperationInputException($"字段 height 必须在 1 到 {MaxDimension} 之间。");
        }

        var includeUi = OperationInputParser.GetBoolean(root, "includeUi", defaultValue: false);
        return new UnityScreenshotCaptureInput(view, source, camera, width, height, includeUi);
    }

    public static string BuildEditorInput(UnityScreenshotCaptureInput input)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["view"] = input.View,
            ["width"] = input.Width,
            ["height"] = input.Height,
            ["includeUi"] = input.IncludeUi
        };
        if (input.Source is not null)
        {
            payload["source"] = input.Source;
        }

        if (input.Camera is not null)
        {
            payload["camera"] = input.Camera;
        }

        return JsonSerializer.Serialize(payload);
    }

    internal static string NormalizeView(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "game";
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "game" => "game",
            "scene" => "scene",
            _ => throw new OperationInputException($"不支持的截图视图 view：{raw}；仅允许 game 或 scene。")
        };
    }

    internal static string? NormalizeSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "screen" => "screen",
            "camera" => "camera",
            _ => throw new OperationInputException($"不支持的截图来源 source：{raw}；仅允许 screen 或 camera。")
        };
    }
}
