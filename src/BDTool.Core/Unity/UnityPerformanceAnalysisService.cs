using System.Globalization;
using System.Text.Json;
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
        return new OperationResult<UnityProfilerAnalyzeData>
        {
            Status = OperationStatus.Completed,
            Data = data
        };
    }

    public async Task<OperationResult<UnityTestsParsePerformanceData>> ParsePerformanceTestsAsync(
        string projectPath,
        string? resultsXmlPath,
        string? baselinePath,
        double regressionThresholdPercent,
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
            var data = resolvedResultsPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? ParseJsonPerformanceResults(rawText, relResults)
                : ParseNUnitXmlPerformanceResults(rawText, relResults);

            if (resolvedBaselinePath is not null)
            {
                var baseText = await File.ReadAllTextAsync(resolvedBaselinePath, cancellationToken).ConfigureAwait(false);
                var baseRel = Path.GetRelativePath(projectRoot, resolvedBaselinePath).Replace('\\', '/');
                data.BaselinePath = baseRel;

                var baselineData = resolvedBaselinePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? ParseJsonPerformanceResults(baseText, baseRel)
                    : ParseNUnitXmlPerformanceResults(baseText, baseRel);

                CompareBaseline(data, baselineData, regressionThresholdPercent);
            }

            data.SampleGroupCount = data.Metrics.Count;
            data.Message = $"已解析 {data.TotalTests} 个测试（通过={data.PassedTests}，失败={data.FailedTests}），提取 {data.SampleGroupCount} 组性能样本"
                + (data.HasRegression ? "（检测到性能回归）" : "。") ;

            return new OperationResult<UnityTestsParsePerformanceData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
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
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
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

    private static UnityTestsParsePerformanceData ParseJsonPerformanceResults(string rawText, string relPath)
    {
        using var doc = JsonDocument.Parse(rawText);
        var root = doc.RootElement;
        var data = new UnityTestsParsePerformanceData { ResultsPath = relPath };

        if (root.TryGetProperty("results", out var resultsArr) && resultsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var test in resultsArr.EnumerateArray())
            {
                data.TotalTests++;
                data.PassedTests++;
                var testName = test.TryGetProperty("Name", out var n1) ? n1.GetString()
                    : (test.TryGetProperty("name", out var n2) ? n2.GetString() : "UnknownTest");
                if (test.TryGetProperty("SampleGroups", out var sgArr) && sgArr.ValueKind == JsonValueKind.Array)
                {
                    AddJsonSampleGroups(testName ?? "UnknownTest", sgArr, data.Metrics);
                }
                else if (test.TryGetProperty("sampleGroups", out var sgArrLower) && sgArrLower.ValueKind == JsonValueKind.Array)
                {
                    AddJsonSampleGroups(testName ?? "UnknownTest", sgArrLower, data.Metrics);
                }
            }
        }
        else if (root.TryGetProperty("sampleGroups", out var topSg) && topSg.ValueKind == JsonValueKind.Array)
        {
            data.TotalTests = 1;
            data.PassedTests = 1;
            AddJsonSampleGroups("PerformanceSuite", topSg, data.Metrics);
        }

        return data;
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
            var groupName = sg.TryGetProperty("Name", out var g1) ? g1.GetString()
                : (sg.TryGetProperty("name", out var g2) ? g2.GetString() : "FrameTime");
            var unit = sg.TryGetProperty("Unit", out var u1) ? u1.GetString()
                : (sg.TryGetProperty("unit", out var u2) ? u2.GetString() : "ms");

            var samples = new List<double>();
            if ((sg.TryGetProperty("Samples", out var sArr) || sg.TryGetProperty("samples", out sArr))
                && sArr.ValueKind == JsonValueKind.Array)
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
                    SampleGroup = groupName ?? "FrameTime",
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
            else if (TryReadDouble(sg, "Average", out var avg) || TryReadDouble(sg, "mean", out avg))
            {
                TryReadDouble(sg, "Median", out var med);
                TryReadDouble(sg, "Min", out var min);
                TryReadDouble(sg, "Max", out var max);
                TryReadDouble(sg, "StandardDeviation", out var sd);
                metrics.Add(new UnityPerformanceSampleGroupMetric
                {
                    TestName = testName,
                    SampleGroup = groupName ?? "FrameTime",
                    Unit = string.IsNullOrWhiteSpace(unit) ? "ms" : unit!,
                    SampleCount = 1,
                    Min = min > 0 ? min : avg,
                    Max = max > 0 ? max : avg,
                    Mean = Math.Round(avg, 4),
                    MedianP50 = med > 0 ? Math.Round(med, 4) : Math.Round(avg, 4),
                    P95 = max > 0 ? Math.Round(max, 4) : Math.Round(avg, 4),
                    P99 = max > 0 ? Math.Round(max, 4) : Math.Round(avg, 4),
                    StdDev = Math.Round(sd, 4)
                });
            }
        }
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
        foreach (var dir in new[] { Path.Combine(projectRoot, ".bdtool", "artifacts"), Path.Combine(projectRoot, "Logs"), projectRoot })
        {
            if (!Directory.Exists(dir)) continue;
            var match = Directory.EnumerateFiles(dir, "*TestResults*.xml", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFiles(dir, "PerformanceTestResults*.json", SearchOption.TopDirectoryOnly))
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
