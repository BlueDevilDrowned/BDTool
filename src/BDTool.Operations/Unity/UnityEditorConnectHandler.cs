using System;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.editor.connect：在运行时动态探测并装配/切换 Unity Editor Provider（auto | akio | official）。
/// </summary>
public sealed class UnityEditorConnectHandler : IOperationHandler
{
    public const string StableOperationId = "unity.editor.connect";

    private static readonly string[] s_allowedProperties = ["provider"];
    private readonly IRuntimeEditorProviderSlot _editorSlot;

    public UnityEditorConnectHandler(IRuntimeEditorProviderSlot editorSlot)
    {
        _editorSlot = editorSlot ?? throw new ArgumentNullException(nameof(editorSlot));
    }

    /// <inheritdoc />
    public string OperationId => StableOperationId;

    /// <inheritdoc />
    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string? provider;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            provider = OperationInputParser.GetNullableString(doc.RootElement, "provider")?.Trim();
            if (!string.IsNullOrEmpty(provider))
            {
                provider = provider.ToLowerInvariant();
                if (provider is not ("auto" or "akio" or "official" or "both"))
                {
                    return OperationResults.Failure<UnityEditorConnectData>(
                        ErrorCodes.InvalidArgument,
                        "input",
                        "字段 provider 只支持 auto、akio、official 或 both。");
                }
            }
            else
            {
                provider = "auto";
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityEditorConnectData>(
                ErrorCodes.InvalidArgument,
                "input",
                ex.Message);
        }

        return await _editorSlot.ConnectAsync(provider, request.ProjectPath, cancellationToken)
            .ConfigureAwait(false);
    }
}
