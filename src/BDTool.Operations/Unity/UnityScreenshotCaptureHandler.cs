using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.screenshot.capture：采集 Unity Editor Game/Scene 视图的真实 PNG 截图，
/// 校验 PNG 魔数并由 Operations 将字节写入项目 .bdtool/artifacts/ 与 Proof。
/// </summary>
public sealed class UnityScreenshotCaptureHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityScreenshotCapture;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityScreenshotCaptureInput input;
        try
        {
            input = UnityScreenshotInput.Parse(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var normalizedCamera = NormalizeCameraPath(input.Camera);
        if (!string.Equals(normalizedCamera, input.Camera, StringComparison.Ordinal))
        {
            input = input with { Camera = normalizedCamera };
        }

        var explicitDimensionsRequested = HasExplicitWidthOrHeight(request.InputJson);

        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.Cancelled,
                "editor",
                "unity.screenshot.capture 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        EditorOperationResult editorResult;
        try
        {
            var handle = await context.Editor.SubmitAsync(
                    new EditorOperationRequest
                    {
                        ProjectPath = projectRoot,
                        OperationId = StableOperationId,
                        InputJson = UnityScreenshotInput.BuildEditorInput(input),
                        TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60,
                        DryRun = false,
                        Mutating = false
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            editorResult = await UnityTestsRunHandler
                .WaitForEditorResultAsync(context.Editor, handle, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.Cancelled,
                "editor",
                "unity.screenshot.capture 已取消。",
                OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            var cancelled = string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal);
            var failure = OperationResults.Failure<UnityScreenshotCaptureData>(
                exception.Code,
                "editor",
                exception.Message,
                cancelled ? OperationStatus.Cancelled : OperationStatus.Failed,
                exception.Details);
            AttachGameViewFocusNextIfApplicable(failure, exception.Code, exception.Message, exception.Details);
            return failure;
        }

        if (editorResult.Status != OperationStatus.Completed)
        {
            var err = editorResult.Errors.Count > 0 ? editorResult.Errors[0] : null;
            var code = err?.Code ?? ErrorCodes.ExecutionFailed;
            var message = err?.Message ?? "截图采集失败。";
            var failure = OperationResults.Failure<UnityScreenshotCaptureData>(code, "editor", message, editorResult.Status, err?.Details);
            AttachGameViewFocusNextIfApplicable(failure, code, message, err?.Details);
            return failure;
        }

        UnityScreenshotCapturePayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<UnityScreenshotCapturePayload>(editorResult.OutputJson, JsonSerializerOptions.Web)
                ?? throw new JsonException("空响应。");
        }
        catch (JsonException exception)
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.ExecutionFailed,
                "editor",
                "Editor 返回的截图响应 JSON 无效：" + exception.Message);
        }

        if (string.IsNullOrWhiteSpace(payload.Base64Png))
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.PreconditionFailed,
                "screenshot",
                "Editor 未返回有效 PNG 图像数据。");
        }

        byte[] pngBytes;
        try
        {
            pngBytes = Convert.FromBase64String(payload.Base64Png);
        }
        catch (FormatException)
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.ExecutionFailed,
                "screenshot",
                "Editor 返回的 PNG base64 格式无效。");
        }

        if (!IsValidPng(pngBytes))
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.ExecutionFailed,
                "screenshot",
                "采集到的图像不是合法 PNG 文件（签名校验失败）。");
        }

        var expectedSha256 = Convert.ToHexString(SHA256.HashData(pngBytes)).ToLowerInvariant();
        var view = string.IsNullOrWhiteSpace(payload.View) ? input.View : payload.View;
        var fileName = $"screenshot-{view}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.png";

        ArtifactReference artifact;
        try
        {
            artifact = await context.Artifacts.WriteAsync(
                    new ArtifactWriteRequest
                    {
                        ProjectPath = projectRoot,
                        FileName = fileName,
                        ContentType = "image/png",
                        Content = pngBytes
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.Cancelled,
                "artifact",
                "截图落盘已取消。",
                OperationStatus.Cancelled);
        }
        catch (Exception exception)
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.ExecutionFailed,
                "artifact",
                "截图 Artifact 写入失败：" + exception.Message);
        }

        if (artifact.SizeBytes != pngBytes.LongLength
            || !string.Equals(artifact.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return OperationResults.Failure<UnityScreenshotCaptureData>(
                ErrorCodes.ExecutionUncertain,
                "artifact",
                "截图 Artifact 落盘校验失败：大小或 SHA-256 与内存图像不一致。",
                OperationStatus.Uncertain);
        }

        var data = new UnityScreenshotCaptureData
        {
            View = view,
            Source = string.IsNullOrWhiteSpace(payload.Source) ? (input.Source ?? view) : payload.Source,
            Width = payload.Width > 0 ? payload.Width : input.Width,
            Height = payload.Height > 0 ? payload.Height : input.Height,
            Encoding = "png",
            Sha256 = artifact.Sha256,
            SizeBytes = artifact.SizeBytes,
            Artifact = artifact,
            Verified = true,
            Message = string.IsNullOrWhiteSpace(payload.Message)
                ? $"Captured {view} screenshot ({artifact.SizeBytes} bytes)."
                : payload.Message
        };

        var result = new OperationResult<UnityScreenshotCaptureData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                OutputFingerprint = artifact.Sha256,
                Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["view"] = data.View,
                    ["source"] = data.Source,
                    ["width"] = data.Width.ToString(CultureInfo.InvariantCulture),
                    ["height"] = data.Height.ToString(CultureInfo.InvariantCulture),
                    ["sizeBytes"] = data.SizeBytes.ToString(CultureInfo.InvariantCulture),
                    ["sha256"] = artifact.Sha256,
                    ["artifactId"] = artifact.ArtifactId,
                    ["relativePath"] = artifact.RelativePath,
                    ["pngSignature"] = "valid",
                    ["verified"] = "true"
                }
            }
        };
        result.Artifacts.Add(artifact);
        if (string.Equals(input.Source, "screen", StringComparison.Ordinal)
            && explicitDimensionsRequested
            && (data.Width != input.Width || data.Height != input.Height))
        {
            result.Warnings.Add(new KernelWarning
            {
                Code = "SCREEN_DIMENSIONS_IGNORED",
                Message = "source=screen 按当前窗口实际分辨率截图，已忽略传入的 width/height 参数；如需指定分辨率请使用 source=camera。",
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["requestedWidth"] = input.Width.ToString(CultureInfo.InvariantCulture),
                    ["requestedHeight"] = input.Height.ToString(CultureInfo.InvariantCulture),
                    ["actualWidth"] = data.Width.ToString(CultureInfo.InvariantCulture),
                    ["actualHeight"] = data.Height.ToString(CultureInfo.InvariantCulture)
                }
            });
        }

        return result;
    }

    internal static string? NormalizeCameraPath(string? camera)
    {
        if (string.IsNullOrWhiteSpace(camera))
        {
            return null;
        }

        var normalized = camera.Trim().TrimStart('/');
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    private static bool HasExplicitWidthOrHeight(string? inputJson)
    {
        if (string.IsNullOrWhiteSpace(inputJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(inputJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return (document.RootElement.TryGetProperty("width", out var widthProp) && widthProp.ValueKind != JsonValueKind.Null)
                || (document.RootElement.TryGetProperty("height", out var heightProp) && heightProp.ValueKind != JsonValueKind.Null);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsValidPng(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 24)
        {
            return false;
        }

        for (var i = 0; i < PngSignature.Length; i++)
        {
            if (bytes[i] != PngSignature[i])
            {
                return false;
            }
        }

        return true;
    }

    private static void AttachGameViewFocusNextIfApplicable(
        OperationResult<UnityScreenshotCaptureData> failure,
        string code,
        string message,
        IReadOnlyDictionary<string, string>? details)
    {
        if (failure.Status != OperationStatus.Failed
            || !string.Equals(code, ErrorCodes.PreconditionFailed, StringComparison.Ordinal))
        {
            return;
        }

        var upstreamCode = details is not null && details.TryGetValue("upstreamCode", out var upCode)
            ? upCode
            : null;
        if (message.Contains("Game View", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Game view", StringComparison.OrdinalIgnoreCase)
            || string.Equals(upstreamCode, "GAME_VIEW_NOT_FOCUSED", StringComparison.OrdinalIgnoreCase))
        {
            failure.Next = new NextAction
            {
                Command = "unity.screenshot.capture",
                Description = "includeUi=true 需要 Unity Game View 打开并聚焦；可改传 includeUi=false 仅渲染 Camera 画面，或先聚焦 Game View 后重试。"
            };
        }
    }
}
