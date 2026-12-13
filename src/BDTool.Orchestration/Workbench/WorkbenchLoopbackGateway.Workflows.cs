using System.Net;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Workflow;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    internal WorkflowRunner GetWorkflowRunner() =>
        WorkflowHostBridge.GetOrCreateRunner(this);

    /// <summary>
    /// 内部工作流 HTTP 路由分发入口（供 WorkbenchLoopbackGateway.ServeApiAsync 接线调用）：
    /// 处理 /api/v1/workflows/* 路由；若 parts 不匹配工作流路由则返回 false。
    /// </summary>
    internal async Task<bool> TryHandleWorkflowRouteAsync(
        HttpListenerContext context,
        string[] parts,
        string method,
        CancellationToken cancellationToken)
    {
        if (parts.Length == 0 || !string.Equals(parts[0], "workflows", StringComparison.Ordinal))
        {
            return false;
        }

        var pluginCtx = new PluginHttpContext
        {
            Http = context,
            Method = method,
            SubParts = parts,
            Query = context.Request.QueryString,
            Host = this,
            ReadBodyAsync = (req, ct, max) => ReadBodyAsync(req, ct, false, max),
            WriteJsonAsync = WriteJsonAsync,
            BadRequest = BadRequest,
            NotFound = NotFound,
            Conflict = Conflict
        };

        var result = await WorkflowHostBridge.TryHandleRouteAsync(pluginCtx, parts, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return false;
        }

        if (!result.ResponseAlreadyWritten)
        {
            if (result.Body is null && result.StatusCode == 204)
            {
                context.Response.StatusCode = 204;
            }
            else
            {
                await WriteJsonAsync(context.Response, result.StatusCode, result.Body!, cancellationToken).ConfigureAwait(false);
            }
        }

        return true;
    }

    internal static async Task WriteWorkflowErrorAsync(
        HttpListenerResponse response,
        Exception error,
        CancellationToken cancellationToken)
    {
        var failure = MapError(error);
        await WriteJsonAsync(response, failure.Status, new { code = failure.Code, message = failure.Message }, cancellationToken)
            .ConfigureAwait(false);
    }
}
