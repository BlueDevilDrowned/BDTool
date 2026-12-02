using System.Globalization;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Operations;
using BDTool.Core.Workspace;

namespace BDTool.Composition.PrefabReview;

/// <summary>请求只描述预览目标或确认凭据；工程、隔离目录和 Editor 配置由主机持有。</summary>
internal sealed record RemovalRequest(string Phase, string? AssetPath, string? Guid, string? RootId,
    string? TransformId, string? ColliderId, string? ReceiptId)
{
    private const int MaxInputBytes = 8192;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions FlatObject = new() { MaxDepth = 1, AllowDuplicateProperties = false };

    /// <summary>只做有界的输入语法检查，不打开文件，也不把解析器或路径策略的诊断交给请求方。</summary>
    internal static RemovalRequest Parse(OperationRequest request)
    {
        if (request is null || request.ExpectedFingerprint is not null || request.WriteScope is not { Count: 0 } ||
            request.TimeoutSeconds is < 1 or > 600 || request.InputJson is not { Length: > 0 and <= MaxInputBytes } json)
            throw Invalid();

        try
        {
            if (StrictUtf8.GetByteCount(json) > MaxInputBytes) throw Invalid();
            using var doc = JsonDocument.Parse(StrictUtf8.GetBytes(json), FlatObject);
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object) throw Invalid();
            // 属性名按序数精确匹配。禁止重复后，必填键全部存在且总数相等，就没有额外选项可夹带。
            string phase = Required(obj, "phase");
            if (phase == "confirm" && obj.GetPropertyCount() == 2 && !request.DryRun)
            {
                string receipt = Required(obj, "receiptId");
                if (!LowerHex(receipt, 64)) throw Invalid();
                return new(phase, null, null, null, null, null, receipt);
            }
            if (phase != "preview" || obj.GetPropertyCount() != 6) throw Invalid();

            string asset = Required(obj, "assetPath"), guid = Required(obj, "guid");
            string root = Required(obj, "rootId"), transform = Required(obj, "transformId"), collider = Required(obj, "colliderId");
            if (asset.Length > 512 || !asset.StartsWith("Assets/", StringComparison.Ordinal) ||
                !asset.EndsWith(".prefab", StringComparison.Ordinal) || Path.GetFileName(asset).Length <= 7 ||
                asset.Contains('~') || PathPolicy.NormalizeRelativePath(asset) != asset ||
                !LowerHex(guid, 32) || guid.All(c => c == '0') ||
                !LocalId(root) || !LocalId(transform) || !LocalId(collider) ||
                root == transform || root == collider || transform == collider) throw Invalid();
            return new(phase, asset, guid, root, transform, collider, null);
        }
        catch (Exception ex) when (ex is JsonException or EncoderFallbackException or InvalidOperationException or PathPolicyException)
        {
            throw Invalid();
        }
    }

    /// <summary>只取非空字符串；不修剪、不把数值或其他 JSON 类型转换为文本。</summary>
    private static string Required(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text ? text : throw Invalid();

    /// <summary>不接受大写、分隔符或 Unicode 数字别名。</summary>
    private static bool LowerHex(string value, int length) => value.Length == length && value.All(char.IsAsciiHexDigitLower);

    /// <summary>与 Provider 前置检查一致：包括 long.MinValue，但不接受零、显式加号或前导零。</summary>
    private static bool LocalId(string text) => text.Length <= 20 &&
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long id) &&
        id != 0 && text == id.ToString(CultureInfo.InvariantCulture);

    /// <summary>所有输入错误共用不含请求数据、也不携带内部异常的消息。</summary>
    private static InvalidDataException Invalid() => new("隔离移除请求无效。");
}
