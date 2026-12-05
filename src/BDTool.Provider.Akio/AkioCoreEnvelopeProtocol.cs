using System;
using System.Collections.Generic;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;

namespace BDTool.Provider.Akio;

/// <summary>
/// 共享的 BDTool Unity Core / Akio Adapter 自定义工具信封解析与未知工具检测辅助类。
/// 统一解析 { ok: true, data } / { ok: false, errorCode, errorMessage }。
/// </summary>
internal static class AkioCoreEnvelopeProtocol
{
    public static bool IsUnknownTool(UnityCliProcessResult result, string toolName)
    {
        if (result.ExitCode == 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(result.Stdout.Trim().TrimStart('\uFEFF'));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("success", out var success)
                && success.ValueKind == JsonValueKind.False
                && root.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array
                && errors.GetArrayLength() == 1
                && errors[0].ValueKind == JsonValueKind.Object
                && GetString(errors[0], "code") == ErrorCodes.InvalidArgument
                && GetString(errors[0], "message")?.StartsWith(
                    $"INVALID_ARGUMENT: Unknown tool `{toolName}`.", StringComparison.Ordinal) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static JsonElement UnwrapDataElement(JsonElement root, string stage, string operationLabel)
    {
        if (root.TryGetProperty("data", out var envelope)
            && envelope.ValueKind == JsonValueKind.Object
            && envelope.TryGetProperty("ok", out var ok))
        {
            if (ok.ValueKind == JsonValueKind.True
                && envelope.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object)
            {
                return data;
            }

            if (ok.ValueKind == JsonValueKind.False)
            {
                var errorCode = GetString(envelope, "errorCode");
                var errorMessage = GetString(envelope, "errorMessage");
                throw MapCoreFailure(errorCode, errorMessage, stage, operationLabel);
            }
        }

        throw AkioCliProtocol.CreateProtocolFailure(stage, $"invalid_{operationLabel}_envelope");
    }

    public static string UnwrapDataRawText(JsonElement root, string stage, string operationLabel) =>
        UnwrapDataElement(root, stage, operationLabel).GetRawText();

    private static EditorException MapCoreFailure(
        string? code,
        string? message,
        string stage,
        string operationLabel)
    {
        var mappedCode = code switch
        {
            ErrorCodes.InvalidArgument => ErrorCodes.InvalidArgument,
            ErrorCodes.NotFound => ErrorCodes.NotFound,
            ErrorCodes.PreconditionFailed => ErrorCodes.PreconditionFailed,
            ErrorCodes.CapabilityUnsupported => ErrorCodes.CapabilityUnsupported,
            _ => ErrorCodes.ExecutionFailed
        };

        return new EditorException(
            mappedCode,
            string.IsNullOrWhiteSpace(message) ? $"Akio {operationLabel} 执行失败。" : message,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = stage,
                ["operation"] = operationLabel,
                ["coreErrorCode"] = code ?? string.Empty
            });
    }

    internal static string? GetString(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
