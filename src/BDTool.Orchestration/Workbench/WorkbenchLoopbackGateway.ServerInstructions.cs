using System.Net;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Settings;
using BDTool.Core.Settings;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    internal sealed record WorkbenchServerInstructionsDto(
        string WorkspaceId,
        string ProjectPath,
        string RelativePath,
        bool Exists,
        string Sha256,
        string TeamInstructions,
        string PersonalInstructions,
        string MergedInstructions)
    {
        public string Path => RelativePath;
        public string Content => TeamInstructions;
    }

    internal async Task<bool> TryHandleServerInstructionsRouteAsync(
        HttpListenerContext context,
        string[] parts,
        string method,
        CancellationToken cancellationToken)
    {
        if (parts is not ["workspaces", var workspaceId, "server-instructions"])
        {
            return false;
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            var dto = await GetServerInstructionsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(context.Response, 200, dto, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase))
        {
            var body = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var dto = await UpdateServerInstructionsAsync(workspaceId, body, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(context.Response, 200, dto, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    internal async Task<WorkbenchServerInstructionsDto> GetServerInstructionsAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        var workspace = RequireWorkspace(workspaceId);
        var store = new FileServerInstructionsStore(workspace.RootPath);
        var readResult = await store.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (readResult.Status != OperationStatus.Completed)
        {
            var err = readResult.Errors.FirstOrDefault();
            throw BadRequest(err?.Message ?? "读取团队 ServerInstructions 失败");
        }

        var team = readResult.Data;
        var personal = _store.ReadPreferences().ServerInstructions ?? string.Empty;
        return new WorkbenchServerInstructionsDto(
            workspace.Id,
            team.ProjectPath,
            team.RelativePath,
            team.Exists,
            team.Sha256,
            team.Content,
            personal,
            FileServerInstructionsStore.Merge(team.Content, personal));
    }

    internal async Task<WorkbenchServerInstructionsDto> UpdateServerInstructionsAsync(
        string workspaceId,
        JsonElement body,
        CancellationToken cancellationToken = default)
    {
        var workspace = RequireWorkspace(workspaceId);
        var hasTeam = body.TryGetProperty("teamInstructions", out var teamProp)
            || body.TryGetProperty("content", out teamProp);
        var hasPersonal = body.TryGetProperty("personalInstructions", out var personalProp);

        if (!hasTeam && !hasPersonal)
        {
            throw BadRequest("缺少 teamInstructions 或 personalInstructions 字段");
        }

        if (hasTeam)
        {
            var teamText = teamProp.ValueKind switch
            {
                JsonValueKind.String => teamProp.GetString() ?? string.Empty,
                JsonValueKind.Null => string.Empty,
                _ => throw BadRequest("teamInstructions 必须是字符串")
            };
            var expectedSha256 = OptionalText(body, "expectedSha256");
            var store = new FileServerInstructionsStore(workspace.RootPath);
            var writeResult = await store.WriteAsync(teamText, expectedSha256, cancellationToken).ConfigureAwait(false);
            if (writeResult.Status != OperationStatus.Completed)
            {
                var err = writeResult.Errors.FirstOrDefault();
                if (string.Equals(err?.Code, SettingsErrorCodes.Conflict, StringComparison.Ordinal))
                {
                    throw Conflict(err?.Message ?? "server-instructions.md 版本冲突");
                }

                throw BadRequest(err?.Message ?? "保存团队 ServerInstructions 失败");
            }
        }

        if (hasPersonal)
        {
            var personalText = personalProp.ValueKind switch
            {
                JsonValueKind.String => personalProp.GetString() ?? string.Empty,
                JsonValueKind.Null => string.Empty,
                _ => throw BadRequest("personalInstructions 必须是字符串")
            };
            var patch = JsonSerializer.SerializeToElement(new { serverInstructions = personalText }, WorkbenchJson.Options);
            _store.UpdatePreferences(patch);
        }

        return await GetServerInstructionsAsync(workspaceId, cancellationToken).ConfigureAwait(false);
    }
}
