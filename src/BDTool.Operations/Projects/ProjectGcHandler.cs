using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Core.Projects;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Projects;

/// <summary>
/// project.gc：安全清理项目本地 <c>.bdtool/</c> 下的过期产物、备份、Job，
/// 归档僵尸 Formation 与超大 Agent 会话。默认 <c>dryRun=true</c>。
/// </summary>
public sealed class ProjectGcHandler : IOperationHandler
{
    public const string StableOperationId = "project.gc";

    private static readonly string[] s_allowedProperties =
    [
        "dryRun",
        "artifactRetentionDays",
        "backupRetentionDays",
        "jobRetentionDays",
        "archiveZombieFormations",
        "maxAgentSessionBytes"
    ];

    private readonly IProjectGcService _gcService;

    public ProjectGcHandler(IProjectGcService? gcService = null)
    {
        _gcService = gcService ?? new ProjectGcService();
    }

    public string OperationId => StableOperationId;

    public Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        ProjectGcRequest gcRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;

            var artifactDays = OperationInputParser.GetInt32(root, "artifactRetentionDays", 30);
            var backupDays = OperationInputParser.GetInt32(root, "backupRetentionDays", 30);
            var jobDays = OperationInputParser.GetInt32(root, "jobRetentionDays", 30);
            var maxSessionBytes = GetInt64(root, "maxAgentSessionBytes", 262144);

            if (artifactDays < 0 || backupDays < 0 || jobDays < 0)
            {
                throw new OperationInputException("保留天数（artifactRetentionDays / backupRetentionDays / jobRetentionDays）不能小于 0。");
            }

            if (maxSessionBytes <= 0)
            {
                throw new OperationInputException("字段 maxAgentSessionBytes 必须大于 0。");
            }

            gcRequest = new ProjectGcRequest
            {
                ProjectPath = request.ProjectPath,
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun,
                ArtifactRetentionDays = artifactDays,
                BackupRetentionDays = backupDays,
                JobRetentionDays = jobDays,
                ArchiveZombieFormations = OperationInputParser.GetBoolean(root, "archiveZombieFormations", true),
                MaxAgentSessionBytes = maxSessionBytes
            };
        }
        catch (OperationInputException ex)
        {
            return Task.FromResult<OperationResult>(
                OperationResults.Failure<ProjectGcData>(ErrorCodes.InvalidArgument, "input", ex.Message));
        }

        return ExecuteCoreAsync(gcRequest, cancellationToken);
    }

    private async Task<OperationResult> ExecuteCoreAsync(
        ProjectGcRequest gcRequest,
        CancellationToken cancellationToken)
    {
        return await _gcService.RunAsync(gcRequest, cancellationToken).ConfigureAwait(false);
    }

    private static long GetInt64(JsonElement root, string propertyName, long defaultValue)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return defaultValue;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
        {
            throw new OperationInputException($"字段 {propertyName} 必须是 64 位整数。");
        }

        return number;
    }
}
