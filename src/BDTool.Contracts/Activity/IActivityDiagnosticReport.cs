using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Activity
{
    /// <summary>
    /// 脱敏诊断报告端口。实现只通过查询端口读取 Activity 摘要，返回可直接用于
    /// 预览与输出的完整 JSON；不接受调用方提供的路径或原始记录。
    /// </summary>
    public interface IActivityDiagnosticReport
    {
        /// <summary>
        /// 生成最近 100 条 Activity 的聚合诊断 JSON。读取失败或取消会原样抛出，
        /// 不返回伪造的成功结果。
        /// </summary>
        Task<string> BuildAsync(CancellationToken cancellationToken);
    }
}
