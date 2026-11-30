using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Operations;

namespace BDTool.Contracts.Codex
{
    /// <summary>
    /// 项目级 Codex MCP 注册端口。实现只处理固定目标
    /// &lt;project&gt;/.codex/config.toml，不接受任意路径、任意 TOML 内容或凭据。
    /// Preview 只生成受控 bootstrap 计划；Apply 必须携带 Preview 返回的修订值，
    /// 并在提交前重新检查文件状态。实现只修改固定
    /// [mcp_servers.bdtool] section 的 command、args、cwd 三个字段，
    /// 其它 section、未知字段和原始文本必须保留。写入前创建同目录备份，
    /// 通过原子替换提交并回读验证；重复 section、重复 key 或模糊结构固定失败。
    /// </summary>
    public interface ICodexMcpRegistration
    {
        Task<OperationResult<CodexMcpRegistrationPreview>> PreviewAsync(
            CancellationToken cancellationToken = default);

        Task<OperationResult<CodexMcpRegistrationPreview>> ApplyAsync(
            string expectedRevision,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 受控注册预览。Revision 是当前 config.toml 的 SHA-256，文件不存在时为
    /// <see cref="CodexMcpRegistrationRevisions.Missing"/>；Changes 只包含固定字段，
    /// 不携带未经白名单识别的原始配置或非托管值。
    /// </summary>
    public sealed record CodexMcpRegistrationPreview(
        string Revision,
        bool HasChanges,
        IReadOnlyList<CodexMcpFieldChange> Changes);

    /// <summary>一个固定注册字段的变更。Before 只使用固定占位值或受控字段值。</summary>
    public sealed record CodexMcpFieldChange(string Field, string Before, string After);

    /// <summary>项目 Codex 配置的修订哨兵值。</summary>
    public static class CodexMcpRegistrationRevisions
    {
        public const string Missing = "missing";
    }
}

#if NETSTANDARD2_1
namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// netstandard2.1 不提供编译器生成 record 所需的 init 标记类型；
    /// 这里仅为 BDTool.Contracts 内部编译补齐，不影响 net10.0 目标。
    /// </summary>
    internal static class IsExternalInit
    {
    }
}
#endif
