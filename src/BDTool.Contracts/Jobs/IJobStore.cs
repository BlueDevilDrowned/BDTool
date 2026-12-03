using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Jobs
{
    /// <summary>
    /// 项目级持久化 Job 存储端口。实现必须在项目 .bdtool/state/jobs/ 内使用原子替换写入。
    /// </summary>
    public interface IJobStore
    {
        Task UpsertAsync(JobRecord record, CancellationToken cancellationToken);
        Task<JobRecord?> TryGetAsync(string jobId, CancellationToken cancellationToken);
        Task<JobPage> QueryAsync(JobQuery query, CancellationToken cancellationToken);
    }
}
