using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BDTool.Contracts.Activity;

namespace BDTool.Activity;

/// <summary>
/// 从已验证的 Activity 原始 JSON 投影附件声明。
/// 不使用宽松的 ActivityRecord 反序列化结果，避免缺字段、null 或类型错误
/// 被 Normalize 误当成合法空值；任何声明结构错误都拒绝整个投影。
/// </summary>
internal static class ActivityAttachmentProjection
{
    private const int MaxAttachments = 32;
    private const string DefaultContentType = "application/octet-stream";
    private static readonly string[] s_mimeTypes =
    {
        DefaultContentType,
        "application/json",
        "text/plain",
        "text/markdown",
        "text/csv",
        "application/xml",
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp",
        "application/zip"
    };

    /// <summary>严格读取附件相关 JSON 形状，并只返回脱敏后的固定字段。</summary>
    internal static ActivityAttachmentDeclarations Parse(ReadOnlyMemory<byte> payload, string activityId)
    {
        if (payload.Length is < 1 or > ActivityWriteReceipt.MaxBytes
            || !ActivityPaths.IsValidActivityId(activityId, out _))
        {
            throw InvalidDeclaration();
        }

        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryString(root, "activityId", out var actualId)
                || !string.Equals(actualId, activityId, StringComparison.Ordinal))
            {
                throw InvalidDeclaration();
            }

            var result = new List<ActivityAttachmentDeclaration>(capacity: 4);
            AddPayloadArtifact(root, "input", "input", result);
            AddPayloadArtifact(root, "output", "output", result);
            AddArtifactProperty(root, "stdoutArtifact", "stdout", result);
            AddArtifactProperty(root, "stderrArtifact", "stderr", result);

            if (!root.TryGetProperty("artifacts", out var artifacts)
                || artifacts.ValueKind != JsonValueKind.Array)
            {
                throw InvalidDeclaration();
            }

            foreach (var artifact in artifacts.EnumerateArray())
            {
                AddArtifact(artifact, "result", result);
            }

            return new ActivityAttachmentDeclarations(activityId, result.ToArray());
        }
        catch (JsonException)
        {
            throw InvalidDeclaration();
        }
        catch (InvalidOperationException)
        {
            throw InvalidDeclaration();
        }
    }

    /// <summary>input/output 必须是对象且明确带 artifact 字段；null 表示该角色没有声明。</summary>
    private static void AddPayloadArtifact(
        JsonElement root,
        string payloadName,
        string kind,
        List<ActivityAttachmentDeclaration> result)
    {
        if (!root.TryGetProperty(payloadName, out var payload)
            || payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("artifact", out var artifact))
        {
            throw InvalidDeclaration();
        }

        if (artifact.ValueKind != JsonValueKind.Null)
        {
            AddArtifact(artifact, kind, result);
        }
    }

    /// <summary>顶层 stdout/stderr 声明必须存在且只能是对象或 null。</summary>
    private static void AddArtifactProperty(
        JsonElement root,
        string propertyName,
        string kind,
        List<ActivityAttachmentDeclaration> result)
    {
        if (!root.TryGetProperty(propertyName, out var artifact))
        {
            throw InvalidDeclaration();
        }

        if (artifact.ValueKind != JsonValueKind.Null)
        {
            AddArtifact(artifact, kind, result);
        }
    }

    /// <summary>所有角色共用同一上限和引用字段约束；保留角色顺序，不按 ID 去重。</summary>
    private static void AddArtifact(
        JsonElement artifact,
        string kind,
        List<ActivityAttachmentDeclaration> result)
    {
        if (result.Count >= MaxAttachments
            || artifact.ValueKind != JsonValueKind.Object
            || !TryString(artifact, "artifactId", out var artifactId)
            || !IsArtifactId(artifactId)
            || !TryString(artifact, "contentType", out var contentType)
            || string.IsNullOrWhiteSpace(contentType)
            || !artifact.TryGetProperty("sizeBytes", out var size)
            || size.ValueKind != JsonValueKind.Number
            || !size.TryGetInt64(out var sizeBytes)
            || sizeBytes < 0
            || !TryString(artifact, "sha256", out var sha256)
            || !IsSha256(sha256))
        {
            throw InvalidDeclaration();
        }

        result.Add(new ActivityAttachmentDeclaration(
            kind,
            artifactId,
            NormalizeContentType(contentType),
            sizeBytes,
            sha256.ToLowerInvariant()));
    }

    private static bool TryString(JsonElement parent, string name, out string value)
    {
        if (parent.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool IsArtifactId(string value) =>
        value.Length == 20
            && value.StartsWith("art-", StringComparison.Ordinal)
            && IsLowerHex(value.AsSpan(4));

    /// <summary>哈希允许输入大小写，输出统一为小写；ArtifactId 则必须原始小写。</summary>
    private static bool IsSha256(string value) =>
        value.Length == 64 && IsHex(value.AsSpan());

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if ((character < '0' || character > '9')
                && (character < 'a' || character > 'f'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHex(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if ((character < '0' || character > '9')
                && (character < 'a' || character > 'f')
                && (character < 'A' || character > 'F'))
            {
                return false;
            }
        }

        return true;
    }

    // 只输出固定字面量：不解析或透传 MIME 参数，也不回显未知类型。
    private static string NormalizeContentType(string value)
    {
        foreach (var mime in s_mimeTypes)
        {
            if (string.Equals(value, mime, StringComparison.OrdinalIgnoreCase))
            {
                return mime;
            }
        }

        return DefaultContentType;
    }

    private static InvalidDataException InvalidDeclaration() =>
        new("Activity 附件声明不可用。");
}
