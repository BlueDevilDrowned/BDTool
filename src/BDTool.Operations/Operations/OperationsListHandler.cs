using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Operations;

/// <summary>
/// operations.list：返回当前目录的 typed 摘要列表。输入只允许空对象，
/// 未知字段属于参数错误，便于脚本尽早发现拼写问题。
/// </summary>
public sealed class OperationsListHandler : IOperationHandler
{
    public const string StableOperationId = "operations.list";

    private readonly IOperationCatalog _catalog;

    public OperationsListHandler(IOperationCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var input = OperationInputParser.ParseObject(request.InputJson);
            _ = input;

            CapabilitySnapshot? snapshot = null;
            var editorAssembled = false;
            try
            {
                if (context is not null)
                {
                    snapshot = await context.Capabilities.GetAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var editorDesc = await context.Editor.DescribeAsync(cancellationToken).ConfigureAwait(false);
                        editorAssembled = editorDesc is not null && !string.IsNullOrWhiteSpace(editorDesc.Id);
                    }
                    catch (NotSupportedException)
                    {
                        editorAssembled = false;
                    }
                }
            }
            catch (NotSupportedException)
            {
                snapshot = null;
            }

            var capabilities = snapshot?.Capabilities;
            var data = new OperationsListData();
            foreach (var descriptor in _catalog.GetAll())
            {
                var summary = OperationViewMapper.ToSummary(descriptor);
                ApplyRuntimeAvailability(summary, descriptor, capabilities, editorAssembled);
                data.Operations.Add(summary);
            }

            return new OperationResult<OperationsListData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<OperationsListData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }
    }

    private static void ApplyRuntimeAvailability(
        OperationSummary summary,
        OperationDescriptor descriptor,
        Dictionary<string, bool>? capabilities,
        bool editorAssembled)
    {
        if (!descriptor.Implemented
            || !string.Equals(descriptor.Availability, OperationAvailability.Available, StringComparison.Ordinal))
        {
            summary.RuntimeAvailability = descriptor.Availability;
            return;
        }

        if (descriptor.RequiredCapabilities.Count == 0)
        {
            summary.RuntimeAvailability = OperationAvailability.Available;
            return;
        }

        var missing = new List<string>();
        foreach (var required in descriptor.RequiredCapabilities)
        {
            if (capabilities is null || !capabilities.TryGetValue(required, out var enabled) || !enabled)
            {
                missing.Add(required);
            }
        }

        if (missing.Count == 0)
        {
            summary.RuntimeAvailability = OperationAvailability.Available;
            return;
        }

        var missingEditorCapability = missing.Any(capability =>
            string.Equals(capability, CapabilityIds.EditorStatus, StringComparison.Ordinal)
            || capability.StartsWith("editor.", StringComparison.Ordinal)
            || capability.StartsWith("unity.", StringComparison.Ordinal));

        if (missingEditorCapability
            && (!editorAssembled || capabilities is null || !capabilities.ContainsKey(CapabilityIds.EditorStatus)))
        {
            summary.RuntimeAvailability = "provider_not_assembled";
            summary.RuntimeReason = "当前进程尚未装配 Editor Provider，请调用 unity.editor.connect 或检查 --editor-provider 配置。";
            return;
        }

        if (missingEditorCapability
            && capabilities is not null
            && capabilities.TryGetValue(CapabilityIds.EditorStatus, out var editorConnected)
            && !editorConnected)
        {
            summary.RuntimeAvailability = "editor_disconnected";
            summary.RuntimeReason = "Unity Editor 当前未连接或未就绪，请先连接或启动 Editor。";
            return;
        }

        summary.RuntimeAvailability = "unsupported";
        summary.RuntimeReason = "缺少能力：" + string.Join(", ", missing);
    }
}
