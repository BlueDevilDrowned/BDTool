using System;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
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

        return await _diagnosticService.DiagnoseAsync(diagnoseReq, cancellationToken).ConfigureAwait(false);
    }
}
