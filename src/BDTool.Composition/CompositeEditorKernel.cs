using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;

namespace BDTool.Composition;

/// <summary>
/// Stage 24.1 复合 Editor Provider 路由器：同时持有主/次 Editor 内核（如 official + akio），
/// 按操作能力合并暴露并自动将操作路由到最匹配的可用内核，支持单边不支持或未就绪时透明回退。
/// </summary>
internal sealed class CompositeEditorKernel : IEditorKernel, IDisposable
{
    private readonly IEditorKernel _primary;
    private readonly ProviderDescriptor _primaryDescriptor;
    private readonly IEditorKernel _secondary;
    private readonly ProviderDescriptor _secondaryDescriptor;
    private readonly ConcurrentDictionary<string, IEditorKernel> _jobRoutes = new(StringComparer.Ordinal);
    private int _disposed;

    public CompositeEditorKernel(
        IEditorKernel primary,
        ProviderDescriptor primaryDescriptor,
        IEditorKernel secondary,
        ProviderDescriptor secondaryDescriptor)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _primaryDescriptor = primaryDescriptor ?? throw new ArgumentNullException(nameof(primaryDescriptor));
        _secondary = secondary ?? throw new ArgumentNullException(nameof(secondary));
        _secondaryDescriptor = secondaryDescriptor ?? throw new ArgumentNullException(nameof(secondaryDescriptor));
    }

    public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var mergedCaps = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (key, value) in _secondaryDescriptor.Capabilities)
        {
            mergedCaps[key] = value;
        }

        foreach (var (key, value) in _primaryDescriptor.Capabilities)
        {
            if (mergedCaps.TryGetValue(key, out var existing))
            {
                mergedCaps[key] = existing || value;
            }
            else
            {
                mergedCaps[key] = value;
            }
        }

        return Task.FromResult(new ProviderDescriptor
        {
            Id = "composite",
            DisplayName = $"{_primaryDescriptor.DisplayName} + {_secondaryDescriptor.DisplayName}",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = $"{_primaryDescriptor.ImplementationVersion}+{_secondaryDescriptor.ImplementationVersion}",
            Capabilities = mergedCaps,
            Limits = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["primaryProvider"] = _primaryDescriptor.Id,
                ["secondaryProvider"] = _secondaryDescriptor.Id
            }
        });
    }

    public async Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var (primaryStatus, primaryError) = await TryProbeKernelStatusAsync(_primary, request, cancellationToken)
            .ConfigureAwait(false);
        var (secondaryStatus, secondaryError) = await TryProbeKernelStatusAsync(_secondary, request, cancellationToken)
            .ConfigureAwait(false);

        var shouldRetryPrimary = primaryError is not null || !string.Equals(primaryStatus?.State, "ready", StringComparison.Ordinal);
        var shouldRetrySecondary = secondaryError is not null || !string.Equals(secondaryStatus?.State, "ready", StringComparison.Ordinal);
        if (shouldRetryPrimary || shouldRetrySecondary)
        {
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            if (shouldRetryPrimary)
            {
                (primaryStatus, primaryError) = await TryProbeKernelStatusAsync(_primary, request, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (shouldRetrySecondary)
            {
                (secondaryStatus, secondaryError) = await TryProbeKernelStatusAsync(_secondary, request, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (primaryStatus is null && secondaryStatus is null)
        {
            if (primaryError is not null)
            {
                throw primaryError;
            }

            if (secondaryError is not null)
            {
                throw secondaryError;
            }
        }

        return MergeStatuses(primaryStatus, secondaryStatus);
    }

    internal EditorStatus MergeStatuses(EditorStatus? primaryStatus, EditorStatus? secondaryStatus)
    {
        var primaryReady = string.Equals(primaryStatus?.State, "ready", StringComparison.Ordinal);
        var secondaryReady = string.Equals(secondaryStatus?.State, "ready", StringComparison.Ordinal);
        var summaryPrefix = $"[composite: {_primaryDescriptor.Id}={primaryStatus?.State ?? "error"}, {_secondaryDescriptor.Id}={secondaryStatus?.State ?? "error"}]";

        var chosen = primaryReady
            ? primaryStatus!
            : secondaryReady
                ? secondaryStatus!
                : primaryStatus ?? secondaryStatus!;

        return new EditorStatus
        {
            State = chosen.State,
            ProjectPath = chosen.ProjectPath,
            UnityVersion = chosen.UnityVersion,
            ProcessId = chosen.ProcessId,
            IsCompiling = chosen.IsCompiling,
            IsDomainReloading = chosen.IsDomainReloading,
            SampledAtUtc = chosen.SampledAtUtc,
            Message = string.IsNullOrWhiteSpace(chosen.Message)
                ? summaryPrefix
                : $"{summaryPrefix} {chosen.Message}"
        };
    }

    private static async Task<(EditorStatus? Status, Exception? Error)> TryProbeKernelStatusAsync(
        IEditorKernel kernel,
        EditorStatusRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var status = await kernel.GetStatusAsync(request, cancellationToken).ConfigureAwait(false);
            return (status, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    public async Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var candidates = SelectCandidates(request.OperationId ?? string.Empty);
        Exception? lastFailure = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            try
            {
                var handle = await candidate.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(handle.JobId))
                {
                    if (_jobRoutes.Count > 2048)
                    {
                        _jobRoutes.Clear();
                    }

                    _jobRoutes[handle.JobId] = candidate;
                }

                return handle;
            }
            catch (EditorException ex) when (i + 1 < candidates.Count
                && (!request.Mutating
                    || ex.Code is ErrorCodes.CapabilityUnsupported or ErrorCodes.EditorNotFound or ErrorCodes.EditorNotReady))
            {
                lastFailure = ex;
            }
            catch (TimeoutException ex) when (i + 1 < candidates.Count && !request.Mutating)
            {
                lastFailure = ex;
            }
        }

        throw lastFailure ?? new EditorException(
            ErrorCodes.CapabilityUnsupported,
            $"复合 Provider 中没有支持操作 {request.OperationId} 的可用内核。");
    }

    public async Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(handle);
        var target = ResolveRoute(handle);
        var result = await target.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
        if (result.Status is not (OperationStatus.Queued or OperationStatus.Running))
        {
            if (!string.IsNullOrWhiteSpace(handle.JobId))
            {
                _jobRoutes.TryRemove(handle.JobId, out _);
            }
        }

        return result;
    }

    public async Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(handle);
        var target = ResolveRoute(handle);
        await target.CancelAsync(handle, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(handle.JobId))
        {
            _jobRoutes.TryRemove(handle.JobId, out _);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_primary is IDisposable p)
        {
            p.Dispose();
        }

        if (_secondary is IDisposable s && !ReferenceEquals(_secondary, _primary))
        {
            s.Dispose();
        }
    }

    private List<IEditorKernel> SelectCandidates(string operationId)
    {
        var primarySupports = SupportsOperation(_primaryDescriptor, operationId);
        var secondarySupports = SupportsOperation(_secondaryDescriptor, operationId);

        if (operationId is "project.console-status" or "project.console-get" or "project.console-clear" or CapabilityIds.EditorConsoleClear)
        {
            var primarySupportsClear = HasCapability(_primaryDescriptor, CapabilityIds.EditorConsoleClear);
            var secondarySupportsClear = HasCapability(_secondaryDescriptor, CapabilityIds.EditorConsoleClear);
            if (secondarySupportsClear && !primarySupportsClear)
            {
                if (primarySupports && secondarySupports)
                {
                    return [_secondary, _primary];
                }

                if (secondarySupports)
                {
                    return [_secondary];
                }
            }
        }

        if (primarySupports && !secondarySupports)
        {
            return [_primary];
        }

        if (!primarySupports && secondarySupports)
        {
            return [_secondary];
        }

        return [_primary, _secondary];
    }

    private IEditorKernel ResolveRoute(OperationHandle handle)
    {
        if (!string.IsNullOrWhiteSpace(handle.JobId) && _jobRoutes.TryGetValue(handle.JobId, out var routed))
        {
            return routed;
        }

        return _primary;
    }

    internal static bool SupportsOperation(ProviderDescriptor descriptor, string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return false;
        }

        switch (operationId)
        {
            case "project.console-status":
                return HasCapability(descriptor, CapabilityIds.EditorConsoleStatus);
            case "project.console-get":
                return HasCapability(descriptor, CapabilityIds.EditorConsoleGet);
            case "project.console-clear":
            case CapabilityIds.EditorConsoleClear:
                return HasCapability(descriptor, CapabilityIds.EditorConsoleClear);
            case "project.inspect":
            case "unity.gameobject.inspect":
                return HasCapability(descriptor, CapabilityIds.UnitySceneInspect);
            case "project.probe":
                return string.Equals(descriptor.Id, "akio", StringComparison.Ordinal);
            case "project.asset-snapshot":
                return HasCapability(descriptor, CapabilityIds.EditorToolRead);
            case "project.prefab-set-active":
                return HasCapability(descriptor, CapabilityIds.EditorToolWrite);
            case "unity.project.settings.get":
                return HasCapability(descriptor, CapabilityIds.UnityProjectSettings);
            case "unity.tests.cancel":
                return HasCapability(descriptor, CapabilityIds.EditorCancel)
                    || HasCapability(descriptor, CapabilityIds.UnityTestsRun);
            default:
                return HasCapability(descriptor, operationId);
        }
    }

    private static bool HasCapability(ProviderDescriptor descriptor, string capabilityId) =>
        descriptor.Capabilities.TryGetValue(capabilityId, out var enabled) && enabled;

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(CompositeEditorKernel));
        }
    }
}
