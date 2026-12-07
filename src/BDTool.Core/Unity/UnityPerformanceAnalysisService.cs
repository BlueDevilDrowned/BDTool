using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;

namespace BDTool.Core.Unity;

/// <summary>
/// Stage 26 离线性能剖析与测试指标统计服务：
/// 1. 解析本地 Profiler JSON/CSV 快照，计算帧时均值、P50/P95/P99 分位数、GC 与热点 Marker；
/// 2. 解析 Unity Test Runner NUnit XML / Performance Testing 报告并执行基线回归对比。
/// </summary>
public sealed class UnityPerformanceAnalysisService
{
    public async Task<OperationResult<UnityProfilerAnalyzeData>> AnalyzeFileAsync(
        string projectPath,
        string? sourcePath,
        double? maxP95FrameMs,
        double? maxGcAllocKb,
        CancellationToken cancellationToken)
    {
        string projectRoot;
        string targetPath;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
            if (!Directory.Exists(projectRoot))
            {
                return Fail<UnityProfilerAnalyzeData>(ErrorCodes.ProjectNotFound, "项目目录不存在：" + projectRoot);
            }

            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                var candidate = FindDefaultProfilerArtifact(projectRoot);
                if (candidate is null)
                {
                    return Fail<UnityProfilerAnalyzeData>(
                        ErrorCodes.PreconditionFailed,
                        "未指定 sourcePath 且项目中未找到 .bdtool/artifacts 或 Logs 下的 Profiler 快照文件。");
                }

                targetPath = candidate;
            }
            else
            {
                var rel = PathPolicy.NormalizeRelativePath(sourcePath);
                targetPath = PathPolicy.ResolveRelativePath(projectRoot, rel);
            }

            PathPolicy.EnsureNoReparsePoint(projectRoot, targetPath);
        }
        catch (PathPolicyException ex)
        {
            return Fail<UnityProfilerAnalyzeData>(ErrorCodes.InvalidArgument, ex.Message);
        }

        if (!File.Exists(targetPath))
        {
            return Fail<UnityProfilerAnalyzeData>(ErrorCodes.NotFound, "Profiler 数据文件不存在：" + sourcePath);
        }

        var text = await File.ReadAllTextAsync(targetPath, cancellationToken).ConfigureAwait(false);
        var relPath = Path.GetRelativePath(projectRoot, targetPath).Replace('\\', '/');

        UnityProfilerAnalyzeData data;
        try
        {
            data = targetPath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                ? ParseCsvProfiler(text, relPath)
                : ParseJsonProfiler(text, relPath);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return Fail<UnityProfilerAnalyzeData>(ErrorCodes.InvalidArgument, "解析 Profiler 数据失败：" + ex.Message);
        }

        ApplyThresholds(data, maxP95FrameMs, maxGcAllocKb);
        var result = new OperationResult<UnityProfilerAnalyzeData>
        {
            Status = OperationStatus.Completed,
            Data = data
        };

        if (data.SampleCount == 0 && data.TopMarkers.Count == 0)
        {
            const string emptyProfilerMsg = "未从文件解析到任何有效 Profiler 帧样本或 Marker（sampleCount=0）。";
            data.ThresholdPassed = false;
            if (!data.ThresholdViolations.Contains(emptyProfilerMsg, StringComparer.Ordinal))
            {
                data.ThresholdViolations.Add(emptyProfilerMsg);
            }

            data.Message = emptyProfilerMsg;
            result.Warnings.Add(new KernelWarning
            {
                Code = "EMPTY_PROFILER_SAMPLES",
                Message = emptyProfilerMsg
            });
        }

        return result;
    }

    public Task<OperationResult<UnityTestsParsePerformanceData>> ParsePerformanceTestsAsync(
        string projectPath,
        string? resultsXmlPath,
        string? baselinePath,
        double regressionThresholdPercent,
        CancellationToken cancellationToken) =>
        ParsePerformanceTestsAsync(projectPath, resultsXmlPath, baselinePath, regressionThresholdPercent, thresholds: null, cancellationToken);

    public async Task<OperationResult<UnityTestsParsePerformanceData>> ParsePerformanceTestsAsync(
        string projectPath,
        string? resultsXmlPath,
        string? baselinePath,
        double regressionThresholdPercent,
        IReadOnlyList<UnityBenchmarkThresholdRule>? thresholds,
        CancellationToken cancellationToken)
    {
        string projectRoot;
        string resolvedResultsPath;
        string? resolvedBaselinePath = null;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
            if (!Directory.Exists(projectRoot))
            {
                return Fail<UnityTestsParsePerformanceData>(ErrorCodes.ProjectNotFound, "项目目录不存在：" + projectRoot);
            }

            if (string.IsNullOrWhiteSpace(resultsXmlPath))
            {
                var found = FindDefaultTestResultsFile(projectRoot);
                if (found is null)
                {
                    return Fail<UnityTestsParsePerformanceData>(
                        ErrorCodes.PreconditionFailed,
                        "未指定 resultsXmlPath 且未找到 TestResults*.xml / PerformanceTestResults*.json。");
                }

                resolvedResultsPath = found;
            }
            else
            {
                var rel = PathPolicy.NormalizeRelativePath(resultsXmlPath);
                resolvedResultsPath = PathPolicy.ResolveRelativePath(projectRoot, rel);
            }

            PathPolicy.EnsureNoReparsePoint(projectRoot, resolvedResultsPath);

            if (!string.IsNullOrWhiteSpace(baselinePath))
            {
                var baseRel = PathPolicy.NormalizeRelativePath(baselinePath);
                resolvedBaselinePath = PathPolicy.ResolveRelativePath(projectRoot, baseRel);
                PathPolicy.EnsureNoReparsePoint(projectRoot, resolvedBaselinePath);
            }
        }
        catch (PathPolicyException ex)
        {
            return Fail<UnityTestsParsePerformanceData>(ErrorCodes.InvalidArgument, ex.Message);
        }

        if (!File.Exists(resolvedResultsPath))
        {
            return Fail<UnityTestsParsePerformanceData>(ErrorCodes.NotFound, "测试结果文件不存在：" + resultsXmlPath);
        }

        if (resolvedBaselinePath is not null && !File.Exists(resolvedBaselinePath))
        {
            return Fail<UnityTestsParsePerformanceData>(ErrorCodes.NotFound, "基线文件不存在：" + baselinePath);
        }

        try
        {
            var rawText = await File.ReadAllTextAsync(resolvedResultsPath, cancellationToken).ConfigureAwait(false);
            var relResults = Path.GetRelativePath(projectRoot, resolvedResultsPath).Replace('\\', '/');
            var data = ParseAnyPerformanceFormat(rawText, resolvedResultsPath, relResults);

            if (resolvedBaselinePath is not null)
            {
                var baseText = await File.ReadAllTextAsync(resolvedBaselinePath, cancellationToken).ConfigureAwait(false);
                var baseRel = Path.GetRelativePath(projectRoot, resolvedBaselinePath).Replace('\\', '/');
                data.BaselinePath = baseRel;

                var baselineData = ParseAnyPerformanceFormat(baseText, resolvedBaselinePath, baseRel);
                CompareBaseline(data, baselineData, regressionThresholdPercent);
            }

            if (thresholds is { Count: > 0 })
            {
                ApplyCustomBenchmarkThresholds(data, thresholds);
            }

            data.SampleGroupCount = data.Metrics.Count;
            var result = new OperationResult<UnityTestsParsePerformanceData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };

            if (data.SampleGroupCount == 0)
            {
                const string emptyPerfMsg = "未从文件解析到任何性能测试样本组（sampleGroupCount=0）。";
                data.ThresholdPassed = false;
                if (!data.ThresholdViolations.Contains(emptyPerfMsg, StringComparer.Ordinal))
                {
                    data.ThresholdViolations.Add(emptyPerfMsg);
                }

                data.Message = emptyPerfMsg;
                result.Warnings.Add(new KernelWarning
                {
                    Code = "EMPTY_PERFORMANCE_SAMPLES",
                    Message = emptyPerfMsg
                });
            }
            else
            {
                data.Message = $"已解析 {data.TotalTests} 个测试（通过={data.PassedTests}，失败={data.FailedTests}），提取 {data.SampleGroupCount} 组性能样本"
                    + (!data.ThresholdPassed
                        ? $"（未通过自定义阈值门禁：{data.ThresholdViolations.Count} 项）"
                        : data.HasRegression ? "（检测到性能回归）" : "。");
            }

            return result;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or JsonException or FormatException or InvalidOperationException)
        {
            return Fail<UnityTestsParsePerformanceData>(ErrorCodes.InvalidArgument, "解析性能测试结果失败：" + ex.Message);
        }
    }

    public static void ApplyThresholds(
        UnityProfilerAnalyzeData data,
        double? maxP95FrameMs,
        double? maxGcAllocKb)
    {
        data.ThresholdViolations.Clear();
        if (maxP95FrameMs.HasValue && data.P95FrameMs > maxP95FrameMs.Value)
        {
            data.ThresholdViolations.Add(
                $"P95 帧时 {data.P95FrameMs:F2} ms 超过阈值 {maxP95FrameMs.Value:F2} ms。");
        }

        if (maxGcAllocKb.HasValue && data.TotalGcAllocKb > maxGcAllocKb.Value)
        {
            data.ThresholdViolations.Add(
                $"GC 分配 {data.TotalGcAllocKb:F2} KB 超过阈值 {maxGcAllocKb.Value:F2} KB。");
        }

        data.ThresholdPassed = data.ThresholdViolations.Count == 0;
    }

    private static UnityProfilerAnalyzeData ParseCsvProfiler(string text, string relPath)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var frames = new List<double>();
        double totalGcKb = 0;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("frame", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cols = line.Split(',');
            if (cols.Length >= 2 && double.TryParse(cols[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
            {
                frames.Add(ms);
                if (cols.Length >= 3 && double.TryParse(cols[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var gc))
                {
                    totalGcKb += gc;
                }
            }
            else if (cols.Length == 1 && double.TryParse(cols[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var singleMs))
            {
                frames.Add(singleMs);
            }
        }

        if (frames.Count == 0)
        {
            throw new FormatException("CSV 中未找到有效帧时数据列。");
        }

        var stats = ComputeStats(frames);
        return new UnityProfilerAnalyzeData
        {
            ModeUsed = "file",
            SourcePath = relPath,
            SampleCount = frames.Count,
            MeanFrameMs = stats.Mean,
            MinFrameMs = stats.Min,
            MaxFrameMs = stats.Max,
            P50FrameMs = stats.P50,
            P95FrameMs = stats.P95,
            P99FrameMs = stats.P99,
            AverageFps = stats.Mean > 0 ? Math.Round(1000.0 / stats.Mean, 2) : 0,
            TotalGcAllocKb = Math.Round(totalGcKb, 3),
            Message = $"已从 {relPath} 解析 {frames.Count} 帧 CSV Profiler 样本（P95={stats.P95:F2}ms）。"
        };
    }

    private static UnityProfilerAnalyzeData ParseJsonProfiler(string text, string relPath)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var frames = new List<double>();
        var markers = new List<UnityProfilerMarkerSummary>();
        double totalGcKb = 0;

        if (root.TryGetProperty("frameTimesMs", out var ftArr) && ftArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ftArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var v))
                {
                    frames.Add(v);
                }
            }
        }
        else if (root.TryGetProperty("frames", out var framesArr) && framesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in framesArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var num))
                {
                    frames.Add(num);
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    if (TryReadDouble(item, "frameTimeMs", out var ms)
                        || TryReadDouble(item, "mainThreadMs", out ms)
                        || TryReadDouble(item, "ms", out ms))
                    {
                        frames.Add(ms);
                    }

                    if (TryReadDouble(item, "gcAllocKb", out var gcKb))
                    {
                        totalGcKb += gcKb;
                    }
                    else if (TryReadDouble(item, "gcAllocBytes", out var gcBytes))
                    {
                        totalGcKb += gcBytes / 1024.0;
                    }
                }
            }
        }
        else if (TryReadDouble(root, "frameTimeMs", out var singleMs))
        {
            frames.Add(singleMs);
        }

        if (TryReadDouble(root, "totalGcAllocKb", out var rootGc))
        {
            totalGcKb = rootGc;
        }
        else if (totalGcKb == 0 && TryReadDouble(root, "gcAllocBytes", out var rootGcBytes))
        {
            totalGcKb = rootGcBytes / 1024.0;
        }

        if (root.TryGetProperty("markers", out var markersArr) && markersArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in markersArr.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var name = m.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;
                TryReadDouble(m, "totalMs", out var totalMs);
                TryReadDouble(m, "selfMs", out var selfMs);
                TryReadDouble(m, "gcAllocKb", out var gcKb);
                var calls = m.TryGetProperty("calls", out var cEl) && cEl.TryGetInt32(out var c) ? c : 1;
                markers.Add(new UnityProfilerMarkerSummary
                {
                    Name = name,
                    TotalMs = Math.Round(totalMs, 4),
                    SelfMs = Math.Round(selfMs, 4),
                    Calls = calls,
                    GcAllocKb = Math.Round(gcKb, 3)
                });
            }
        }

        markers = markers.OrderByDescending(m => m.TotalMs).Take(20).ToList();
        var stats = frames.Count > 0 ? ComputeStats(frames) : default;
        var fps = stats.Mean > 0
            ? Math.Round(1000.0 / stats.Mean, 2)
            : (TryReadDouble(root, "fps", out var rootFps) ? Math.Round(rootFps, 2) : 0);

        return new UnityProfilerAnalyzeData
        {
            ModeUsed = "file",
            SourcePath = relPath,
            SampleCount = frames.Count,
            MeanFrameMs = stats.Mean,
            MinFrameMs = stats.Min,
            MaxFrameMs = stats.Max,
            P50FrameMs = stats.P50,
            P95FrameMs = stats.P95,
            P99FrameMs = stats.P99,
            AverageFps = fps,
            TotalGcAllocKb = Math.Round(totalGcKb, 3),
            TopMarkers = markers,
            Message = $"已从 {relPath} 解析 {frames.Count} 帧 JSON Profiler 数据（Mean={stats.Mean:F2}ms, P95={stats.P95:F2}ms）。"
        };
    }

    private static UnityTestsParsePerformanceData ParseAnyPerformanceFormat(string rawText, string fullPath, string relPath)
    {
        if (fullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return ParseJsonPerformanceResults(rawText, relPath);
        }

        if (fullPath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            return ParseCsvBenchmarkResults(rawText, relPath);
        }

        if (fullPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || fullPath.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
        {
            return ParseMarkdownBenchmarkResults(rawText, relPath);
        }

        return ParseNUnitXmlPerformanceResults(rawText, relPath);
    }

    private static readonly Regex StrictMetadataKeyRegex = new(
        @"(?:^|[\s_\-./(])(generated|timestamp|date|utc|unity|version|branch|commit|author|seed|preset|driver|os|platform|device|machine|hardware|resolution|note)(?:$|[\s_\-./)])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex ConditionalMetadataKeyRegex = new(
        @"(?:^|[\s_\-./(])(time|gpu|cpu|ram|memory_spec|scene|project|env|environment|summary|status)(?:$|[\s_\-./)])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex MetricIndicatorRegex = new(
        @"(frame\s*time|frametime|fps|latency|duration|alloc|gc|draw\s*calls|batches|tris|throughput|ops/s|p50|p95|p99|\(ms\)|\(s\)|\(kb\)|\(mb\)|\(gb\)|\(fps\)|timems|time_ms)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex NonMetricMetadataValueRegex = new(
        @"(\d{4}-\d{2}-\d{2}|\d{4}\.\d+\.\d+|\b(?:RTX|GTX|RX|Intel|AMD|NVIDIA|Ryzen|Core)\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex StrictMetricValueRegex = new(
        @"^\s*(-?\d+(?:\.\d+)?)\s*(ms|s|fps|kb|mb|gb|%|ops/s|calls|count|batches|tris)?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));

    private static UnityTestsParsePerformanceData ParseJsonPerformanceResults(string rawText, string relPath)
    {
        using var doc = JsonDocument.Parse(rawText);
        var root = doc.RootElement;
        var data = new UnityTestsParsePerformanceData { ResultsPath = relPath };

        if (TryGetPropertyIgnoreCase(root, "results", out var resultsArr) && resultsArr.ValueKind == JsonValueKind.Array)
        {
            ParseJsonTestContainerArray(resultsArr, data);
        }
        else if (TryGetPropertyIgnoreCase(root, "tests", out var testsArr) && testsArr.ValueKind == JsonValueKind.Array)
        {
            ParseJsonTestContainerArray(testsArr, data);
        }
        else if (TryGetPropertyIgnoreCase(root, "suites", out var suitesArr) && suitesArr.ValueKind == JsonValueKind.Array)
        {
            ParseJsonTestContainerArray(suitesArr, data);
        }
        else if (TryGetPropertyIgnoreCase(root, "benchmarks", out var benchmarksArr) && benchmarksArr.ValueKind == JsonValueKind.Array)
        {
            var hasNestedGroups = benchmarksArr.EnumerateArray().Any(el =>
                el.ValueKind == JsonValueKind.Object
                && (TryGetSampleGroupsArray(el, out _) || (TryGetPropertyIgnoreCase(el, "tests", out var nestedTests) && nestedTests.ValueKind == JsonValueKind.Array)));
            if (hasNestedGroups)
            {
                ParseJsonTestContainerArray(benchmarksArr, data);
            }
            else
            {
                data.TotalTests = 1;
                data.PassedTests = 1;
                AddJsonSampleGroups("CustomBenchmark", benchmarksArr, data.Metrics);
            }
        }
        else if (TryGetPropertyIgnoreCase(root, "sampleGroups", out var topSg) && topSg.ValueKind == JsonValueKind.Array)
        {
            data.TotalTests = 1;
            data.PassedTests = 1;
            AddJsonSampleGroups("PerformanceSuite", topSg, data.Metrics);
        }
        else if (TryGetPropertyIgnoreCase(root, "metrics", out var metricsArr) && metricsArr.ValueKind == JsonValueKind.Array)
        {
            data.TotalTests = 1;
            data.PassedTests = 1;
            AddJsonSampleGroups("CustomBenchmark", metricsArr, data.Metrics);
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
            {
                if (IsMetadataKey(prop.Name))
                {
                    continue;
                }

                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out var num))
                {
                    data.Metrics.Add(CreateSingleMetric("CustomBenchmark", prop.Name, InferUnitFromName(prop.Name), num, num, num, num));
                }
            }
            if (data.Metrics.Count > 0)
            {
                data.TotalTests = 1;
                data.PassedTests = 1;
            }
        }

        return data;
    }

    private static void ParseJsonTestContainerArray(JsonElement arr, UnityTestsParsePerformanceData data)
    {
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (TryGetPropertyIgnoreCase(item, "tests", out var nestedTests) && nestedTests.ValueKind == JsonValueKind.Array)
            {
                ParseJsonTestContainerArray(nestedTests, data);
                continue;
            }

            data.TotalTests++;
            if (IsJsonTestPassed(item))
            {
                data.PassedTests++;
            }
            else
            {
                data.FailedTests++;
            }

            var testName = GetJsonTestName(item);
            if (TryGetSampleGroupsArray(item, out var sgArr))
            {
                AddJsonSampleGroups(testName, sgArr, data.Metrics);
            }
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
            {
                return true;
            }

            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetSampleGroupsArray(JsonElement obj, out JsonElement sgArr)
    {
        if ((TryGetPropertyIgnoreCase(obj, "sampleGroups", out sgArr) || TryGetPropertyIgnoreCase(obj, "metrics", out sgArr))
            && sgArr.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        sgArr = default;
        return false;
    }

    private static string GetJsonTestName(JsonElement test)
    {
        foreach (var propName in new[] { "Name", "name", "testName", "fullName", "fullname" })
        {
            if (TryGetPropertyIgnoreCase(test, propName, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var val = el.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val!;
                }
            }
        }

        return "UnknownTest";
    }

    private static bool IsJsonTestPassed(JsonElement test)
    {
        if (TryGetPropertyIgnoreCase(test, "passed", out var passedEl))
        {
            if (passedEl.ValueKind == JsonValueKind.True) return true;
            if (passedEl.ValueKind == JsonValueKind.False) return false;
        }

        foreach (var key in new[] { "status", "result" })
        {
            if (TryGetPropertyIgnoreCase(test, key, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var text = el.GetString()?.Trim();
                if (string.Equals(text, "failed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(text, "fail", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(text, "error", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.Equals(text, "passed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(text, "pass", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(text, "ok", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(text, "success", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return true;
    }

    private static UnityTestsParsePerformanceData ParseCsvBenchmarkResults(string rawText, string relPath)
    {
        var data = new UnityTestsParsePerformanceData { ResultsPath = relPath };
        var lines = rawText.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('#'))
            .ToArray();
        if (lines.Length < 2) return data;

        var headers = lines[0].Split(',').Select(h => h.Trim().ToLowerInvariant()).ToArray();
        var nameIdx = Array.FindIndex(headers, h => h is "metric" or "samplegroup" or "group" or "name");
        var testIdx = Array.FindIndex(headers, h => h is "test" or "testname" or "scenario");
        var valIdx = Array.FindIndex(headers, h => h is "mean" or "avg" or "average" or "value" or "frametimems" or "fps");
        var p95Idx = Array.FindIndex(headers, h => h is "p95" or "p95ms");
        var maxIdx = Array.FindIndex(headers, h => h is "max" or "maxms");
        var minIdx = Array.FindIndex(headers, h => h is "min" or "minms");
        var unitIdx = Array.FindIndex(headers, h => h is "unit");

        if (nameIdx < 0) nameIdx = 0;
        if (valIdx < 0) valIdx = Math.Min(1, headers.Length - 1);

        for (var i = 1; i < lines.Length; i++)
        {
            var cols = lines[i].Split(',').Select(c => c.Trim()).ToArray();
            if (cols.Length <= Math.Max(nameIdx, valIdx)) continue;
            var metricName = cols[nameIdx];
            if (string.IsNullOrWhiteSpace(metricName)) continue;
            if (!double.TryParse(cols[valIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out var mean)) continue;
            var testName = testIdx >= 0 && testIdx < cols.Length && !string.IsNullOrWhiteSpace(cols[testIdx]) ? cols[testIdx] : "CustomBenchmark";
            var min = minIdx >= 0 && minIdx < cols.Length && double.TryParse(cols[minIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedMin) ? parsedMin : mean;
            var max = maxIdx >= 0 && maxIdx < cols.Length && double.TryParse(cols[maxIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedMax) ? parsedMax : mean;
            var p95 = p95Idx >= 0 && p95Idx < cols.Length && double.TryParse(cols[p95Idx], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedP95) ? parsedP95 : max;
            var unit = unitIdx >= 0 && unitIdx < cols.Length && !string.IsNullOrWhiteSpace(cols[unitIdx]) ? cols[unitIdx] : InferUnitFromName(metricName);
            data.Metrics.Add(CreateSingleMetric(testName, metricName, unit, mean, min, max, p95));
        }

        if (data.Metrics.Count > 0)
        {
            data.TotalTests = 1;
            data.PassedTests = 1;
        }
        return data;
    }

    private static UnityTestsParsePerformanceData ParseMarkdownBenchmarkResults(string rawText, string relPath)
    {
        var data = new UnityTestsParsePerformanceData { ResultsPath = relPath };
        var lines = rawText.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.None);
        int nameIdx = 0, valIdx = 1, minIdx = -1, p50Idx = -1, p95Idx = 2, p99Idx = -1, maxIdx = 3, stdDevIdx = -1, sampleCountIdx = -1, unitIdx = -1;
        var skipCurrentTable = false;
        var currentSection = "MarkdownBenchmark";

        void ResetTableState()
        {
            skipCurrentTable = false;
            nameIdx = 0;
            valIdx = 1;
            minIdx = -1;
            p50Idx = -1;
            p95Idx = 2;
            p99Idx = -1;
            maxIdx = 3;
            stdDevIdx = -1;
            sampleCountIdx = -1;
            unitIdx = -1;
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                ResetTableState();
                continue;
            }

            if (line.StartsWith('|') && line.EndsWith('|'))
            {
                var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                if (cells.All(c => c.All(ch => ch is '-' or ':' or ' ')))
                {
                    continue;
                }

                var lower = cells.Select(c => c.Trim('*', '`', ' ').ToLowerInvariant()).ToArray();
                var compact = lower.Select(h => h.Replace(" ", string.Empty, StringComparison.Ordinal)
                    .Replace("(", string.Empty, StringComparison.Ordinal)
                    .Replace(")", string.Empty, StringComparison.Ordinal)).ToArray();
                var hasMetricValueHeader = compact.Any(h => h is "mean" or "meanms" or "avg" or "avgms" or "average" or "averagems" or "frametimems" or "fps" or "p50" or "median" or "medianp50" or "p50ms" or "p95" or "p95ms" or "p99" or "p99ms" or "min" or "minms" or "max" or "maxms" or "stddev" or "std" or "sd" or "unit");
                var hasMetadataHeaderKey = compact.Any(h => h is "key" or "property" or "field" or "item" or "setting" or "environment" or "param" or "parameter" or "info");
                if (hasMetadataHeaderKey && !hasMetricValueHeader)
                {
                    skipCurrentTable = true;
                    continue;
                }

                var hdrNameIdx = Array.FindIndex(compact, h => h is "metric" or "samplegroup" or "group" or "name" or "test" or "benchmark");
                var hdrValIdx = Array.FindIndex(compact, h => h is "value" or "mean" or "meanms" or "avg" or "avgms" or "average" or "averagems" or "frametimems" or "fps");
                var hdrMinIdx = Array.FindIndex(compact, h => h is "min" or "minms");
                var hdrP50Idx = Array.FindIndex(compact, h => h is "p50" or "median" or "medianp50" or "p50ms");
                var hdrP95Idx = Array.FindIndex(compact, h => h is "p95" or "p95ms");
                var hdrP99Idx = Array.FindIndex(compact, h => h is "p99" or "p99ms");
                var hdrMaxIdx = Array.FindIndex(compact, h => h is "max" or "maxms");
                if (hdrNameIdx >= 0 && (hdrValIdx >= 0 || hdrP50Idx >= 0 || hdrP95Idx >= 0 || hdrMinIdx >= 0 || hdrMaxIdx >= 0))
                {
                    skipCurrentTable = false;
                    nameIdx = hdrNameIdx;
                    valIdx = hdrValIdx >= 0
                        ? hdrValIdx
                        : hdrP50Idx >= 0
                            ? hdrP50Idx
                            : hdrP95Idx >= 0
                                ? hdrP95Idx
                                : hdrMinIdx >= 0
                                    ? hdrMinIdx
                                    : hdrMaxIdx;
                    minIdx = hdrMinIdx;
                    p50Idx = hdrP50Idx;
                    p95Idx = hdrP95Idx;
                    p99Idx = hdrP99Idx;
                    maxIdx = hdrMaxIdx;
                    stdDevIdx = Array.FindIndex(compact, h => h is "stddev" or "std" or "sd");
                    sampleCountIdx = Array.FindIndex(compact, h => h is "samples" or "samplecount" or "count" or "n");
                    unitIdx = Array.FindIndex(compact, h => h is "unit");
                    continue;
                }

                if (skipCurrentTable)
                {
                    continue;
                }

                if (nameIdx >= 0 && valIdx >= 0 && cells.Length > Math.Max(nameIdx, valIdx))
                {
                    var metricName = cells[nameIdx].Trim('*', '`', ' ');
                    var rawValCell = cells[valIdx];
                    if (!string.IsNullOrWhiteSpace(metricName)
                        && !IsMetadataKey(metricName)
                        && !IsNonMetricMetadataValue(rawValCell)
                        && TryParseStrictMetricValue(rawValCell, out var val, out var unit))
                    {
                        if (unitIdx >= 0 && unitIdx < cells.Length && !string.IsNullOrWhiteSpace(cells[unitIdx]))
                        {
                            unit = cells[unitIdx].Trim();
                        }

                        var min = minIdx >= 0 && minIdx < cells.Length && TryParseStrictMetricValue(cells[minIdx], out var parsedMin, out _)
                            ? parsedMin
                            : val;
                        var p50 = p50Idx >= 0 && p50Idx < cells.Length && TryParseStrictMetricValue(cells[p50Idx], out var parsedP50, out _)
                            ? parsedP50
                            : val;
                        var p95 = p95Idx >= 0 && p95Idx < cells.Length && TryParseStrictMetricValue(cells[p95Idx], out var parsedP95, out _)
                            ? parsedP95
                            : val;
                        var max = maxIdx >= 0 && maxIdx < cells.Length && TryParseStrictMetricValue(cells[maxIdx], out var parsedMax, out _)
                            ? parsedMax
                            : Math.Max(val, p95);
                        var p99 = p99Idx >= 0 && p99Idx < cells.Length && TryParseStrictMetricValue(cells[p99Idx], out var parsedP99, out _)
                            ? parsedP99
                            : Math.Max(p95, max);
                        var stdDev = stdDevIdx >= 0 && stdDevIdx < cells.Length && TryParseStrictMetricValue(cells[stdDevIdx], out var parsedStdDev, out _)
                            ? parsedStdDev
                            : 0.0;
                        var sampleCount = sampleCountIdx >= 0
                            && sampleCountIdx < cells.Length
                            && int.TryParse(cells[sampleCountIdx].Trim('*', '`', ' '), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSamples)
                            && parsedSamples > 0
                            ? parsedSamples
                            : 1;

                        data.Metrics.Add(new UnityPerformanceSampleGroupMetric
                        {
                            TestName = currentSection,
                            SampleGroup = metricName,
                            Unit = unit ?? InferUnitFromName(metricName),
                            SampleCount = sampleCount,
                            Min = Math.Round(min, 4),
                            Max = Math.Round(max, 4),
                            Mean = Math.Round(val, 4),
                            MedianP50 = Math.Round(p50, 4),
                            P95 = Math.Round(p95, 4),
                            P99 = Math.Round(p99, 4),
                            StdDev = Math.Round(stdDev, 4)
                        });
                    }
                }
                continue;
            }

            ResetTableState();

            if (line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("### ", StringComparison.Ordinal))
            {
                var heading = line.Trim('#', '*', '`', ' ', '\t');
                if (!string.IsNullOrWhiteSpace(heading))
                {
                    currentSection = heading;
                }
                continue;
            }

            if (line.StartsWith('#') || line.StartsWith('>') || line.StartsWith('`'))
            {
                continue;
            }

            if (!(line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal)))
            {
                continue;
            }

            var cleaned = line.TrimStart('-', '*', ' ');
            var colon = cleaned.IndexOf(':');
            if (colon > 0 && colon < cleaned.Length - 1)
            {
                var key = cleaned[..colon].Trim('*', '`', ' ');
                var valStr = cleaned[(colon + 1)..].Trim();
                if (!string.IsNullOrWhiteSpace(key)
                    && !IsMetadataKey(key)
                    && !IsNonMetricMetadataValue(valStr)
                    && TryParseStrictMetricValue(valStr, out var val, out var unit))
                {
                    data.Metrics.Add(CreateSingleMetric(currentSection, key, unit ?? InferUnitFromName(key), val, val, val, val));
                }
            }
        }

        if (data.Metrics.Count > 0)
        {
            var distinctTests = data.Metrics.Select(m => m.TestName).Distinct(StringComparer.Ordinal).Count();
            data.TotalTests = distinctTests;
            data.PassedTests = distinctTests;
        }
        return data;
    }

    private static bool IsMetadataKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return true;
        }

        try
        {
            if (StrictMetadataKeyRegex.IsMatch(key))
            {
                return true;
            }

            if (ConditionalMetadataKeyRegex.IsMatch(key) && !MetricIndicatorRegex.IsMatch(key))
            {
                return true;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }

        return false;
    }

    private static bool IsNonMetricMetadataValue(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        try
        {
            return NonMetricMetadataValueRegex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static bool TryParseStrictMetricValue(string text, out double value, out string? unit)
    {
        value = 0;
        unit = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalized = text.Trim('*', '`', ' ');
        try
        {
            var match = StrictMetricValueRegex.Match(normalized);
            if (!match.Success) return false;
            if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
            unit = match.Groups[2].Success && !string.IsNullOrWhiteSpace(match.Groups[2].Value) ? match.Groups[2].Value : null;
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string InferUnitFromName(string metricName) =>
        metricName.Contains("fps", StringComparison.OrdinalIgnoreCase) ? "fps"
        : metricName.Contains("kb", StringComparison.OrdinalIgnoreCase) ? "KB"
        : metricName.Contains("mb", StringComparison.OrdinalIgnoreCase) ? "MB"
        : "ms";

    private static UnityPerformanceSampleGroupMetric CreateSingleMetric(
        string testName, string sampleGroup, string unit, double mean, double min, double max, double p95) => new()
    {
        TestName = testName,
        SampleGroup = sampleGroup,
        Unit = unit,
        SampleCount = 1,
        Min = Math.Round(min, 4),
        Max = Math.Round(max, 4),
        Mean = Math.Round(mean, 4),
        MedianP50 = Math.Round(mean, 4),
        P95 = Math.Round(p95, 4),
        P99 = Math.Round(max, 4),
        StdDev = 0
    };

    private static void ApplyCustomBenchmarkThresholds(
        UnityTestsParsePerformanceData data,
        IReadOnlyList<UnityBenchmarkThresholdRule> rules)
    {
        data.ThresholdViolations.Clear();
        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Metric)) continue;
            var matched = data.Metrics.Where(m =>
                m.SampleGroup.Contains(rule.Metric, StringComparison.OrdinalIgnoreCase)
                || m.TestName.Contains(rule.Metric, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matched.Count == 0)
            {
                data.ThresholdViolations.Add($"未找到匹配指标 '{rule.Metric}' 的样本数据。");
                continue;
            }

            foreach (var m in matched)
            {
                if (rule.MaxMean.HasValue && m.Mean > rule.MaxMean.Value)
                {
                    data.ThresholdViolations.Add($"{m.SampleGroup} Mean={m.Mean:F2}{m.Unit} 超过 MaxMean={rule.MaxMean.Value:F2}");
                }
                if (rule.MaxP95.HasValue && m.P95 > rule.MaxP95.Value)
                {
                    data.ThresholdViolations.Add($"{m.SampleGroup} P95={m.P95:F2}{m.Unit} 超过 MaxP95={rule.MaxP95.Value:F2}");
                }
                if (rule.MaxValue.HasValue && m.Max > rule.MaxValue.Value)
                {
                    data.ThresholdViolations.Add($"{m.SampleGroup} Max={m.Max:F2}{m.Unit} 超过 MaxValue={rule.MaxValue.Value:F2}");
                }
                if (rule.MinMean.HasValue && m.Mean < rule.MinMean.Value)
                {
                    data.ThresholdViolations.Add($"{m.SampleGroup} Mean={m.Mean:F2}{m.Unit} 低于 MinMean={rule.MinMean.Value:F2}");
                }
            }
        }

        data.ThresholdPassed = data.ThresholdViolations.Count == 0;
        if (!data.ThresholdPassed)
        {
            data.HasRegression = true;
        }
    }

    private static UnityTestsParsePerformanceData ParseNUnitXmlPerformanceResults(string rawText, string relPath)
    {
        var xdoc = XDocument.Parse(rawText);
        var data = new UnityTestsParsePerformanceData { ResultsPath = relPath };

        foreach (var tc in xdoc.Descendants("test-case"))
        {
            data.TotalTests++;
            var result = tc.Attribute("result")?.Value ?? string.Empty;
            if (string.Equals(result, "Passed", StringComparison.OrdinalIgnoreCase))
            {
                data.PassedTests++;
            }
            else if (string.Equals(result, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                data.FailedTests++;
            }

            var testName = tc.Attribute("fullname")?.Value ?? tc.Attribute("name")?.Value ?? "UnknownTest";

            // 1. NUnit XML <output> 内的 ##performancetestresult2: JSON 块
            var outputText = tc.Element("output")?.Value;
            if (!string.IsNullOrWhiteSpace(outputText))
            {
                foreach (var line in outputText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    const string marker = "##performancetestresult2:";
                    var idx = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) continue;
                    var jsonPayload = line[(idx + marker.Length)..].Trim();
                    try
                    {
                        using var perfDoc = JsonDocument.Parse(jsonPayload);
                        if (perfDoc.RootElement.TryGetProperty("SampleGroups", out var sgArr) && sgArr.ValueKind == JsonValueKind.Array)
                        {
                            AddJsonSampleGroups(testName, sgArr, data.Metrics);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            // 2. <properties><property name="Perf:..." value="..."/> 或 duration 回退
            var propSamples = new List<double>();
            foreach (var prop in tc.Descendants("property"))
            {
                var propName = prop.Attribute("name")?.Value ?? string.Empty;
                var propVal = prop.Attribute("value")?.Value ?? string.Empty;
                if (propName.StartsWith("Perf:", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(propVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                {
                    var stats = ComputeStats([val]);
                    data.Metrics.Add(new UnityPerformanceSampleGroupMetric
                    {
                        TestName = testName,
                        SampleGroup = propName["Perf:".Length..].Trim(),
                        Unit = "ms",
                        SampleCount = 1,
                        Min = stats.Min,
                        Max = stats.Max,
                        Mean = stats.Mean,
                        MedianP50 = stats.P50,
                        P95 = stats.P95,
                        P99 = stats.P99,
                        StdDev = 0
                    });
                }
                else if (string.Equals(propName, "Sample", StringComparison.OrdinalIgnoreCase)
                         && double.TryParse(propVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var sampleVal))
                {
                    propSamples.Add(sampleVal);
                }
            }

            if (propSamples.Count > 0)
            {
                var stats = ComputeStats(propSamples);
                data.Metrics.Add(new UnityPerformanceSampleGroupMetric
                {
                    TestName = testName,
                    SampleGroup = "Samples",
                    Unit = "ms",
                    SampleCount = propSamples.Count,
                    Min = stats.Min,
                    Max = stats.Max,
                    Mean = stats.Mean,
                    MedianP50 = stats.P50,
                    P95 = stats.P95,
                    P99 = stats.P99,
                    StdDev = stats.StdDev
                });
            }
        }

        return data;
    }

    private static void AddJsonSampleGroups(string testName, JsonElement sgArr, List<UnityPerformanceSampleGroupMetric> metrics)
    {
        foreach (var sg in sgArr.EnumerateArray())
        {
            if (sg.ValueKind != JsonValueKind.Object) continue;
            var groupName = TryGetPropertyIgnoreCase(sg, "name", out var gEl) && gEl.ValueKind == JsonValueKind.String
                ? gEl.GetString()
                : TryGetPropertyIgnoreCase(sg, "sampleGroup", out var sgNameEl) && sgNameEl.ValueKind == JsonValueKind.String
                    ? sgNameEl.GetString()
                    : TryGetPropertyIgnoreCase(sg, "metric", out var mNameEl) && mNameEl.ValueKind == JsonValueKind.String
                        ? mNameEl.GetString()
                        : "FrameTime";
            var unit = TryGetPropertyIgnoreCase(sg, "unit", out var uEl) && uEl.ValueKind == JsonValueKind.String
                ? uEl.GetString()
                : "ms";

            var samples = new List<double>();
            if (TryGetPropertyIgnoreCase(sg, "samples", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in sArr.EnumerateArray())
                {
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d))
                    {
                        samples.Add(d);
                    }
                }
            }

            if (samples.Count > 0)
            {
                var stats = ComputeStats(samples);
                metrics.Add(new UnityPerformanceSampleGroupMetric
                {
                    TestName = testName,
                    SampleGroup = string.IsNullOrWhiteSpace(groupName) ? "FrameTime" : groupName!,
                    Unit = string.IsNullOrWhiteSpace(unit) ? "ms" : unit!,
                    SampleCount = samples.Count,
                    Min = stats.Min,
                    Max = stats.Max,
                    Mean = stats.Mean,
                    MedianP50 = stats.P50,
                    P95 = stats.P95,
                    P99 = stats.P99,
                    StdDev = stats.StdDev
                });
            }
            else if (TryReadDoubleIgnoreCase(sg, out var avg, "Average", "mean", "value"))
            {
                var hasMed = TryReadDoubleIgnoreCase(sg, out var med, "Median", "medianP50", "p50");
                var hasMin = TryReadDoubleIgnoreCase(sg, out var min, "Min");
                var hasMax = TryReadDoubleIgnoreCase(sg, out var max, "Max");
                var hasP95 = TryReadDoubleIgnoreCase(sg, out var p95, "P95");
                var hasP99 = TryReadDoubleIgnoreCase(sg, out var p99, "P99");
                TryReadDoubleIgnoreCase(sg, out var sd, "StandardDeviation", "stdDev");
                var sampleCount = TryReadIntIgnoreCase(sg, out var sc, "SampleCount", "SamplesCount", "count") && sc > 0 ? sc : 1;

                var resolvedMin = hasMin ? Math.Round(min, 4) : Math.Round(avg, 4);
                var resolvedMax = hasMax ? Math.Round(max, 4) : Math.Round(avg, 4);
                var resolvedMed = hasMed ? Math.Round(med, 4) : Math.Round(avg, 4);
                var resolvedP95 = hasP95 ? Math.Round(p95, 4) : resolvedMax;
                var resolvedP99 = hasP99 ? Math.Round(p99, 4) : (hasMax ? resolvedMax : resolvedP95);

                metrics.Add(new UnityPerformanceSampleGroupMetric
                {
                    TestName = testName,
                    SampleGroup = string.IsNullOrWhiteSpace(groupName) ? "FrameTime" : groupName!,
                    Unit = string.IsNullOrWhiteSpace(unit) ? "ms" : unit!,
                    SampleCount = sampleCount,
                    Min = resolvedMin,
                    Max = resolvedMax,
                    Mean = Math.Round(avg, 4),
                    MedianP50 = resolvedMed,
                    P95 = resolvedP95,
                    P99 = resolvedP99,
                    StdDev = Math.Round(sd, 4)
                });
            }
        }
    }

    private static bool TryReadDoubleIgnoreCase(JsonElement el, out double value, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(el, name, out var prop)
                && prop.ValueKind == JsonValueKind.Number
                && prop.TryGetDouble(out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryReadIntIgnoreCase(JsonElement el, out int value, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(el, name, out var prop)
                && prop.ValueKind == JsonValueKind.Number
                && prop.TryGetInt32(out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static void CompareBaseline(
        UnityTestsParsePerformanceData current,
        UnityTestsParsePerformanceData baseline,
        double thresholdPercent)
    {
        var baseMap = baseline.Metrics
            .GroupBy(m => m.TestName + "|" + m.SampleGroup, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var metric in current.Metrics)
        {
            var key = metric.TestName + "|" + metric.SampleGroup;
            if (!baseMap.TryGetValue(key, out var baseMetric) || baseMetric.Mean <= 0)
            {
                continue;
            }

            metric.BaselineMean = baseMetric.Mean;
            var deltaPct = ((metric.Mean - baseMetric.Mean) / baseMetric.Mean) * 100.0;
            metric.DeltaPercent = Math.Round(deltaPct, 2);
            if (deltaPct > thresholdPercent)
            {
                metric.RegressionDetected = true;
                current.HasRegression = true;
            }
        }
    }

    private static (double Mean, double Min, double Max, double P50, double P95, double P99, double StdDev) ComputeStats(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        var mean = sorted.Average();
        var min = sorted[0];
        var max = sorted[^1];
        var p50 = Percentile(sorted, 0.50);
        var p95 = Percentile(sorted, 0.95);
        var p99 = Percentile(sorted, 0.99);
        var variance = sorted.Length > 1
            ? sorted.Sum(v => (v - mean) * (v - mean)) / (sorted.Length - 1)
            : 0.0;
        var stdDev = Math.Sqrt(variance);
        return (
            Math.Round(mean, 4),
            Math.Round(min, 4),
            Math.Round(max, 4),
            Math.Round(p50, 4),
            Math.Round(p95, 4),
            Math.Round(p99, 4),
            Math.Round(stdDev, 4));
    }

    private static double Percentile(double[] sorted, double q)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        var pos = q * (sorted.Length - 1);
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    private static bool TryReadDouble(JsonElement el, string propName, out double value)
    {
        if (el.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static string? FindDefaultProfilerArtifact(string projectRoot)
    {
        var artifactsDir = Path.Combine(projectRoot, ".bdtool", "artifacts");
        if (Directory.Exists(artifactsDir))
        {
            var match = Directory.EnumerateFiles(artifactsDir, "*profiler*.json", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFiles(artifactsDir, "*profiler*.csv", SearchOption.TopDirectoryOnly))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (match is not null) return match;
        }

        return null;
    }

    private static string? FindDefaultTestResultsFile(string projectRoot)
    {
        foreach (var dir in new[]
        {
            Path.Combine(projectRoot, ".bdtool", "artifacts"),
            Path.Combine(projectRoot, ".bdtool", "artifacts", "benchmarks"),
            Path.Combine(projectRoot, "Logs"),
            projectRoot
        })
        {
            if (!Directory.Exists(dir)) continue;
            var match = Directory.EnumerateFiles(dir, "*TestResults*.xml", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFiles(dir, "PerformanceTestResults*.json", SearchOption.TopDirectoryOnly))
                .Concat(dir.EndsWith("benchmarks", StringComparison.OrdinalIgnoreCase)
                    ? Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                        .Concat(Directory.EnumerateFiles(dir, "*.csv", SearchOption.TopDirectoryOnly))
                        .Concat(Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
                    : Array.Empty<string>())
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (match is not null) return match;
        }

        return null;
    }

    private static OperationResult<T> Fail<T>(string code, string message) where T : class, new()
    {
        var result = new OperationResult<T>
        {
            Status = OperationStatus.Failed,
            Data = new T()
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "unity.performance",
            Message = message,
            Retryable = false
        });
        return result;
    }
}
