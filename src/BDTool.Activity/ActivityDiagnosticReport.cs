using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Activity;

namespace BDTool.Activity;

/// <summary>
/// 把 Activity 摘要投影为固定结构的脱敏诊断 JSON。
/// 输出只包含聚合计数，不携带 ActivityId、operationId、actor、路径、时间、
/// 输入输出或 Artifact 等原始字段；状态与来源只按已知常量分类，未知值归入 other。
/// </summary>
public sealed class ActivityDiagnosticReport : IActivityDiagnosticReport
{
    /// <summary>诊断 JSON 结构版本，字段或语义变化时递增。</summary>
    public const int SchemaVersion = 1;

    /// <summary>报告最多纳入的 Activity 摘要数量。</summary>
    public const int MaxRecordCount = 100;

    // 状态键固定为 OperationStatus 的已知值加 other。未知枚举数值不会转成字符串，
    // 避免任何外部值进入 JSON 键。
    private static readonly string[] s_statusKeys =
    {
        "queued",
        "running",
        "completed",
        "partial",
        "failed",
        "cancelled",
        "unsupported",
        "uncertain",
        "other"
    };

    private static readonly string[] s_sourceKeys =
    {
        ActivitySources.Cli,
        ActivitySources.Mcp,
        ActivitySources.Desktop,
        ActivitySources.Test,
        "other"
    };

    private readonly IActivityQuery _query;

    /// <summary>通过 Activity 查询端口创建报告，不直接访问任何文件或项目路径。</summary>
    public ActivityDiagnosticReport(IActivityQuery query)
    {
        _query = query ?? throw new ArgumentNullException(nameof(query));
    }

    /// <inheritdoc />
    public async Task<string> BuildAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 固定只请求摘要和 100 条上限，不传时间、路径或原始记录条件。
        var summaries = await _query.QueryAsync(
            new ActivityQuery { Limit = MaxRecordCount },
            cancellationToken).ConfigureAwait(false);

        if (summaries is null)
        {
            // 查询端口返回 null 属于契约破坏；当作空结果会形成伪造的成功报告。
            throw new InvalidOperationException("IActivityQuery 返回了空的摘要集合引用。");
        }

        var statusCounts = new int[s_statusKeys.Length];
        var sourceCounts = new int[s_sourceKeys.Length];
        var recordCount = 0;
        var failedCount = 0;

        foreach (var summary in summaries)
        {
            // 存储实现应已按时间倒序并应用 Limit；这里再截断一次，
            // 防止不遵守查询契约的实现把更多记录带进报告。
            if (recordCount >= MaxRecordCount)
            {
                break;
            }

            if (summary is null)
            {
                throw new InvalidOperationException("IActivityQuery 返回了空的摘要项。");
            }

            recordCount++;
            statusCounts[GetStatusIndex(summary.Status)]++;
            sourceCounts[GetSourceIndex(summary.Source)]++;

            if (summary.Status == OperationStatus.Failed)
            {
                failedCount++;
            }
        }

        // 用 JsonObject 显式列字段，结构白名单不依赖反射或 DTO 序列化。
        var root = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["recordCount"] = recordCount,
            ["countsByStatus"] = ToCountObject(s_statusKeys, statusCounts),
            ["countsBySource"] = ToCountObject(s_sourceKeys, sourceCounts),
            ["failedCount"] = failedCount
        };

        return root.ToJsonString();
    }

    /// <summary>按固定键顺序生成计数字典，保证空输入也有完整结构。</summary>
    private static JsonObject ToCountObject(IReadOnlyList<string> keys, IReadOnlyList<int> counts)
    {
        var result = new JsonObject();
        for (var index = 0; index < keys.Count; index++)
        {
            result[keys[index]] = counts[index];
        }

        return result;
    }

    /// <summary>把状态映射为固定下标；未定义数值统一归入 other。</summary>
    private static int GetStatusIndex(OperationStatus status) => status switch
    {
        OperationStatus.Queued => 0,
        OperationStatus.Running => 1,
        OperationStatus.Completed => 2,
        OperationStatus.Partial => 3,
        OperationStatus.Failed => 4,
        OperationStatus.Cancelled => 5,
        OperationStatus.Unsupported => 6,
        OperationStatus.Uncertain => 7,
        _ => 8
    };

    /// <summary>把来源映射为固定下标；大小写差异忽略，未知来源统一归入 other。</summary>
    private static int GetSourceIndex(string? source)
    {
        var normalized = source?.Trim();
        for (var index = 0; index < s_sourceKeys.Length - 1; index++)
        {
            if (string.Equals(normalized, s_sourceKeys[index], StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return s_sourceKeys.Length - 1;
    }
}
