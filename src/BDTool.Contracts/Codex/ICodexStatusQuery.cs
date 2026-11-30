using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Operations;

namespace BDTool.Contracts.Codex
{
    /// <summary>
    /// Codex 文件态查询端口。实现只读取项目内 Skill、Agent Profile 与 MCP 配置的存在、
    /// 结构和诊断，不读取认证 Token、会话历史，也不修改宿主配置。
    /// 查询成功仅表示文件态已读取，不能据此断言宿主已加载这些配置。
    /// </summary>
    public interface ICodexStatusQuery
    {
        Task<OperationResult<CodexStatusData>> GetStatusAsync(
            CancellationToken cancellationToken = default);
    }
}
