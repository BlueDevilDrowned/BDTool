using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Unity;

namespace BDTool.Operations.Projects;

/// <summary>project.console-clear：清空 Unity Editor Console 缓冲区并可选重置增量游标。</summary>
public sealed class ProjectConsoleClearHandler : IOperationHandler
{
    public const string StableOperationId = "project.console-clear";
    private static readonly string[] s_allowed = ["resetCursor", "dryRun"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        bool resetCursor;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            resetCursor = OperationInputParser.GetBoolean(root, "resetCursor", true);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", false) || request.DryRun;
            editorInput = JsonSerializer.Serialize(new { resetCursor, dryRun }, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or BDTool.Core.Workspace.PathPolicyException)
        {
            return OperationResults.Failure<ProjectConsoleClearData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<ProjectConsoleClearData>(
            OperationId,
            projectRoot,
            editorInput,
            mutating: true,
            dryRun,
            new[] { "editor:console" },
            request,
            context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["cleared"] = data.Cleared ? "true" : "false";
                p.Evidence["beforeErrors"] = data.BeforeErrors.ToString(System.Globalization.CultureInfo.InvariantCulture);
                p.Evidence["afterErrors"] = data.AfterErrors.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return p;
            },
            _ => Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}
