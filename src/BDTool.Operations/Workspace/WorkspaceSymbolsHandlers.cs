using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Workspace;

/// <summary>workspace.symbols：基于词法扫描的 C# 符号定义、成员与引用检索。</summary>
public sealed class WorkspaceSymbolsHandler(IWorkspaceCSharpSymbolService? symbolService = null) : IOperationHandler
{
    public const string StableOperationId = "workspace.symbols";
    private static readonly string[] s_allowed = ["action", "query", "glob", "maxResults", "mode", "targetType", "arity"];
    private readonly IWorkspaceCSharpSymbolService _symbolService = symbolService ?? new CSharpSymbolService();

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        WorkspaceSymbolsRequest symbolsRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;

            var actionRaw = OperationInputParser.GetNullableString(root, "action")?.Trim();
            var action = string.IsNullOrEmpty(actionRaw) ? "definitions" : actionRaw.ToLowerInvariant();
            if (action is not ("definitions" or "references" or "members"))
            {
                throw new OperationInputException("action 仅支持 definitions、references 或 members。");
            }

            var query = OperationInputParser.RequireString(root, "query");
            var glob = OperationInputParser.GetNullableString(root, "glob") ?? "**/*.cs";
            var maxResults = OperationInputParser.GetInt32(root, "maxResults", 200);
            if (maxResults < 1 || maxResults > 2000)
            {
                throw new OperationInputException("maxResults 必须在 1 到 2000 之间。");
            }

            var modeRaw = OperationInputParser.GetNullableString(root, "mode")?.Trim();
            var mode = string.IsNullOrEmpty(modeRaw) ? "lexical" : modeRaw.ToLowerInvariant();
            if (mode is not ("lexical" or "semantic"))
            {
                throw new OperationInputException("mode 仅支持 lexical 或 semantic。");
            }

            var targetType = OperationInputParser.GetNullableString(root, "targetType")?.Trim();
            int? arity = null;
            if (root.TryGetProperty("arity", out var arityEl) && arityEl.ValueKind != JsonValueKind.Null)
            {
                if (arityEl.ValueKind != JsonValueKind.Number || !arityEl.TryGetInt32(out var arityVal) || arityVal < 0)
                {
                    throw new OperationInputException("arity 必须是非负整数。");
                }

                arity = arityVal;
            }

            symbolsRequest = new WorkspaceSymbolsRequest
            {
                ProjectPath = request.ProjectPath,
                Action = action,
                Query = query,
                Glob = glob,
                MaxResults = maxResults,
                Mode = mode,
                TargetType = string.IsNullOrWhiteSpace(targetType) ? null : targetType,
                Arity = arity
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkspaceSymbolsData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var data = await _symbolService.FindSymbolsAsync(symbolsRequest, cancellationToken).ConfigureAwait(false);
            return new OperationResult<WorkspaceSymbolsData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<WorkspaceSymbolsData>(
                ErrorCodes.Cancelled,
                "workspace",
                "调用已取消。",
                OperationStatus.Cancelled);
        }
        catch (WorkspaceException ex)
        {
            return OperationResults.FromWorkspaceException<WorkspaceSymbolsData>(ex);
        }
    }
}

/// <summary>workspace.rename-symbol：安全的 C# 词法边界跨文件重命名（支持 dry-run、SHA-256 前置校验与租约冲突检查）。</summary>
public sealed class WorkspaceRenameSymbolHandler(
    IWorkspaceCSharpSymbolService? symbolService = null,
    IWorkspaceLeaseService? leaseService = null) : IOperationHandler
{
    public const string StableOperationId = "workspace.rename-symbol";
    private static readonly string[] s_allowed =
    [
        "oldName",
        "newName",
        "glob",
        "holderId",
        "expectedFileSha256s",
        "dryRun",
        "mode",
        "targetType",
        "arity"
    ];

    private readonly IWorkspaceCSharpSymbolService _symbolService = symbolService ?? new CSharpSymbolService();
    private readonly IWorkspaceLeaseService? _leaseService = leaseService;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        WorkspaceRenameSymbolRequest renameRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;

            var oldName = OperationInputParser.RequireString(root, "oldName");
            var newName = OperationInputParser.RequireString(root, "newName");
            var glob = OperationInputParser.GetNullableString(root, "glob") ?? "**/*.cs";
            var holderId = WorkspaceLeaseGuard.NormalizeHolderId(
                OperationInputParser.GetNullableString(root, "holderId"));
            var expectedShaMap = ParseExpectedShaMap(root);
            var dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var modeRaw = OperationInputParser.GetNullableString(root, "mode")?.Trim();
            var mode = string.IsNullOrEmpty(modeRaw) ? "lexical" : modeRaw.ToLowerInvariant();
            if (mode is not ("lexical" or "semantic"))
            {
                throw new OperationInputException("mode 仅支持 lexical 或 semantic。");
            }

            var targetType = OperationInputParser.GetNullableString(root, "targetType")?.Trim();
            int? arity = null;
            if (root.TryGetProperty("arity", out var arityEl) && arityEl.ValueKind != JsonValueKind.Null)
            {
                if (arityEl.ValueKind != JsonValueKind.Number || !arityEl.TryGetInt32(out var arityVal) || arityVal < 0)
                {
                    throw new OperationInputException("arity 必须是非负整数。");
                }

                arity = arityVal;
            }

            renameRequest = new WorkspaceRenameSymbolRequest
            {
                ProjectPath = request.ProjectPath,
                OldName = oldName,
                NewName = newName,
                Glob = glob,
                DryRun = dryRun,
                HolderId = holderId,
                ExpectedFileSha256s = expectedShaMap,
                Mode = mode,
                TargetType = string.IsNullOrWhiteSpace(targetType) ? null : targetType,
                Arity = arity
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkspaceRenameSymbolData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            WorkspaceRenameSymbolData data;
            if (_leaseService is not null)
            {
                var previewRequest = renameRequest.DryRun
                    ? renameRequest
                    : new WorkspaceRenameSymbolRequest
                    {
                        ProjectPath = renameRequest.ProjectPath,
                        OldName = renameRequest.OldName,
                        NewName = renameRequest.NewName,
                        Glob = renameRequest.Glob,
                        DryRun = true,
                        HolderId = renameRequest.HolderId,
                        ExpectedFileSha256s = renameRequest.ExpectedFileSha256s,
                        Mode = renameRequest.Mode,
                        TargetType = renameRequest.TargetType,
                        Arity = renameRequest.Arity
                    };

                var preview = await _symbolService.RenameSymbolAsync(previewRequest, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var diff in preview.FileDiffs)
                {
                    var conflict = await WorkspaceLeaseGuard.CheckAsync<WorkspaceRenameSymbolData>(
                        _leaseService,
                        renameRequest.ProjectPath,
                        diff.RelativePath,
                        renameRequest.HolderId,
                        cancellationToken).ConfigureAwait(false);
                    if (conflict is not null)
                    {
                        return conflict;
                    }
                }

                data = renameRequest.DryRun
                    ? preview
                    : await _symbolService.RenameSymbolAsync(renameRequest, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                data = await _symbolService.RenameSymbolAsync(renameRequest, cancellationToken).ConfigureAwait(false);
            }

            var proof = new ProofData { Algorithm = "sha256" };
            proof.Evidence["oldName"] = data.OldName;
            proof.Evidence["newName"] = data.NewName;
            proof.Evidence["filesChanged"] = data.FilesChanged.ToString(CultureInfo.InvariantCulture);
            proof.Evidence["totalReplacements"] = data.TotalReplacements.ToString(CultureInfo.InvariantCulture);

            return new OperationResult<WorkspaceRenameSymbolData>
            {
                Status = OperationStatus.Completed,
                Data = data,
                ChangedAssets = !data.DryRun && data.Changed
                    ? data.FileDiffs.Select(d => d.RelativePath).ToList()
                    : new List<string>(),
                Proof = proof
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<WorkspaceRenameSymbolData>(
                ErrorCodes.Cancelled,
                "workspace",
                "调用已取消。",
                OperationStatus.Cancelled);
        }
        catch (WorkspaceException ex)
        {
            return OperationResults.FromWorkspaceException<WorkspaceRenameSymbolData>(ex);
        }
    }

    private static Dictionary<string, string>? ParseExpectedShaMap(JsonElement root)
    {
        if (!root.TryGetProperty("expectedFileSha256s", out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            throw new OperationInputException("expectedFileSha256s 必须是 JSON 对象。");
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.Value.GetString()))
            {
                throw new OperationInputException($"expectedFileSha256s 中路径 {prop.Name} 的值必须是非空字符串。");
            }

            map[prop.Name] = prop.Value.GetString()!;
        }

        return map;
    }
}
