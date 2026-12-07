using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.Unity;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.compile.diagnose：离线诊断 Unity C# 编译错误（解析 Editor.log 或只读运行 dotnet build）。
/// </summary>
public sealed class UnityCompileDiagnoseHandler : IOperationHandler
{
    public const string StableOperationId = "unity.compile.diagnose";

    private static readonly string[] s_allowedProperties =
    [
        "mode",
        "editorLogPath",
        "maxDiagnostics"
    ];

    private readonly IUnityOfflineCompileDiagnosticService _diagnosticService;

    public UnityCompileDiagnoseHandler(IUnityOfflineCompileDiagnosticService diagnosticService)
    {
        _diagnosticService = diagnosticService ?? throw new ArgumentNullException(nameof(diagnosticService));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityCompileDiagnoseRequest diagnoseReq;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;

            var modeRaw = OperationInputParser.GetNullableString(root, "mode")?.Trim();
            var mode = string.IsNullOrEmpty(modeRaw) ? "auto" : modeRaw.ToLowerInvariant();
            if (mode is not ("auto" or "editor-log" or "dotnet"))
            {
                throw new OperationInputException("mode 仅支持 auto、editor-log 或 dotnet。");
            }

            var editorLogPath = OperationInputParser.GetNullableString(root, "editorLogPath")?.Trim();
            var maxDiagnostics = OperationInputParser.GetInt32(root, "maxDiagnostics", 50);
            if (maxDiagnostics is < 1 or > 500)
            {
                throw new OperationInputException("字段 maxDiagnostics 必须在 1 到 500 之间。");
            }

            diagnoseReq = new UnityCompileDiagnoseRequest
            {
                ProjectPath = request.ProjectPath,
                Mode = mode,
                EditorLogPath = string.IsNullOrWhiteSpace(editorLogPath) ? null : editorLogPath,
                MaxDiagnostics = maxDiagnostics
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityCompileDiagnoseData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        if (diagnoseReq.Mode == "auto")
        {
            await TryPopulateLiveConsoleContextAsync(diagnoseReq, context, cancellationToken).ConfigureAwait(false);
        }

        return await _diagnosticService.DiagnoseAsync(diagnoseReq, cancellationToken).ConfigureAwait(false);
    }

    private static async Task TryPopulateLiveConsoleContextAsync(
        UnityCompileDiagnoseRequest diagnoseReq,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        IEditorKernel? editor;
        try
        {
            editor = context.Editor;
        }
        catch (NotSupportedException)
        {
            return;
        }

        if (editor is null)
        {
            return;
        }

        EditorStatus? status;
        try
        {
            status = await editor.GetStatusAsync(
                new EditorStatusRequest { ProjectPath = diagnoseReq.ProjectPath },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is NotSupportedException or TimeoutException or EditorException)
        {
            return;
        }

        if (status is null
            || status.State is not ("ready" or "degraded")
            || !EditorProjectMatch.Matches(diagnoseReq.ProjectPath, status.ProjectPath))
        {
            return;
        }

        var isDegradedState = string.Equals(status.State, "degraded", StringComparison.OrdinalIgnoreCase);

        var consoleStatus = await EditorConsoleStatusProbe.TryReadConsoleStatusAsync(
            editor,
            diagnoseReq.ProjectPath,
            cancellationToken).ConfigureAwait(false);
        if (consoleStatus is null)
        {
            if (isDegradedState)
            {
                diagnoseReq.LiveCompilationFailed = true;
            }

            return;
        }

        diagnoseReq.LiveCompilationFailed = consoleStatus.CompilationFailed
            ?? (consoleStatus.Errors > 0 || isDegradedState ? true : null);
        if (diagnoseReq.LiveCompilationFailed == true || consoleStatus.Errors > 0)
        {
            var consoleLogs = await EditorConsoleStatusProbe.TryReadConsoleErrorsAsync(
                editor,
                diagnoseReq.ProjectPath,
                cancellationToken).ConfigureAwait(false);
            if (consoleLogs is not null && consoleLogs.Entries.Count > 0)
            {
                var items = new List<UnityCompileDiagnosticItem>(consoleLogs.Entries.Count);
                foreach (var entry in consoleLogs.Entries)
                {
                    if (!string.Equals(entry.Level, "error", StringComparison.OrdinalIgnoreCase)
                        && string.IsNullOrWhiteSpace(entry.ErrorCode))
                    {
                        continue;
                    }

                    var file = entry.File ?? string.Empty;
                    items.Add(new UnityCompileDiagnosticItem
                    {
                        Severity = string.Equals(entry.Level, "warn", StringComparison.OrdinalIgnoreCase) ? "warning" : "error",
                        Code = entry.ErrorCode ?? string.Empty,
                        File = file,
                        Line = entry.Line ?? 0,
                        Column = entry.Column ?? 0,
                        Message = entry.Message ?? string.Empty,
                        Source = "console-get",
                        Category = UnityOfflineCompileDiagnosticService.ClassifyDiagnosticScope(file)
                    });
                }

                if (items.Count > 0)
                {
                    diagnoseReq.LiveConsoleDiagnostics = items;
                }
            }
        }
    }
}
