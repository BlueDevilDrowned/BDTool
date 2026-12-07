using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.gameobject.inspect：支持单目标检查，以及 targets[]/paths[] + componentTypes[] 批量节点快照读取；
/// Provider 操作仍是 unity.scene.inspect，避免另建一套对象查询协议。
/// </summary>
public sealed class UnityGameObjectInspectHandler : IOperationHandler
{
    public const string StableOperationId = "unity.gameobject.inspect";

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        UnityGameObjectInspectRequest parsed;
        try
        {
            parsed = UnityInspectionInput.ParseGameObjectRequest(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnitySceneInspectionData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        if (!parsed.IsBatch)
        {
            var singleResult = await UnitySceneInspectionRunner.InspectAsync(
                request,
                context,
                parsed.Queries[0],
                cancellationToken).ConfigureAwait(false);
            if (singleResult.Status == OperationStatus.Completed && parsed.ComponentTypes is not null)
            {
                FilterHierarchyComponents(singleResult.Data.Hierarchy, parsed.ComponentTypes);
            }

            return singleResult;
        }

        UnitySceneInspectionData? combined = null;
        var warnings = new List<KernelWarning>();
        KernelError? firstError = null;
        var succeeded = 0;
        var failed = 0;

        foreach (var query in parsed.Queries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemResult = await UnitySceneInspectionRunner.InspectAsync(
                request,
                context,
                query,
                cancellationToken).ConfigureAwait(false);

            if (itemResult.Status == OperationStatus.Completed)
            {
                succeeded++;
                if (parsed.ComponentTypes is not null)
                {
                    FilterHierarchyComponents(itemResult.Data.Hierarchy, parsed.ComponentTypes);
                }

                if (combined is null)
                {
                    combined = new UnitySceneInspectionData
                    {
                        SceneName = itemResult.Data.SceneName,
                        ScenePath = itemResult.Data.ScenePath,
                        IsDirty = itemResult.Data.IsDirty,
                        Truncated = itemResult.Data.Truncated,
                        Hierarchy = new List<UnityInspectedObject>(itemResult.Data.Hierarchy)
                    };
                }
                else
                {
                    combined.Truncated |= itemResult.Data.Truncated;
                    combined.Hierarchy.AddRange(itemResult.Data.Hierarchy);
                }
            }
            else
            {
                failed++;
                var err = itemResult.Errors.Count > 0
                    ? itemResult.Errors[0]
                    : new KernelError { Code = ErrorCodes.ExecutionFailed, Stage = "editor", Message = "GameObject 检查失败。" };
                firstError ??= err;
                var targetLabel = query.Target?.HierarchyPath ?? query.Target?.InstanceId ?? "(unknown)";
                warnings.Add(new KernelWarning
                {
                    Code = "BATCH_ITEM_FAILED",
                    Message = $"目标 {targetLabel} 检查失败（{err.Code}）：{err.Message}"
                });
                if (!parsed.ContinueOnError)
                {
                    break;
                }
            }
        }

        if (combined is null)
        {
            var failure = new OperationResult<UnitySceneInspectionData>
            {
                Status = OperationStatus.Failed,
                Data = new UnitySceneInspectionData(),
                Warnings = warnings
            };
            if (firstError is not null)
            {
                failure.Errors.Add(firstError);
            }

            return failure;
        }

        combined.ObjectCount = combined.Hierarchy.Count;
        return new OperationResult<UnitySceneInspectionData>
        {
            Status = OperationStatus.Completed,
            Data = combined,
            Warnings = warnings
        };
    }

    private static void FilterHierarchyComponents(
        List<UnityInspectedObject> nodes,
        IReadOnlyList<string> componentTypes)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Components.Count > 0)
            {
                var filtered = new List<string>(node.Components.Count);
                for (var c = 0; c < node.Components.Count; c++)
                {
                    var comp = node.Components[c];
                    if (MatchesComponentType(comp, componentTypes))
                    {
                        filtered.Add(comp);
                    }
                }

                node.Components = filtered;
            }

            if (node.Children.Count > 0)
            {
                FilterHierarchyComponents(node.Children, componentTypes);
            }
        }
    }

    private static bool MatchesComponentType(string componentName, IReadOnlyList<string> componentTypes)
    {
        var lastDot = componentName.LastIndexOf('.');
        var shortName = lastDot >= 0 && lastDot + 1 < componentName.Length
            ? componentName[(lastDot + 1)..]
            : componentName;

        for (var i = 0; i < componentTypes.Count; i++)
        {
            var filter = componentTypes[i];
            if (string.Equals(componentName, filter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(shortName, filter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
