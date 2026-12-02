using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Operations;

namespace BDTool.Contracts.Settings
{
    /// <summary>
    /// 项目 Settings 的 typed 端口。实现只能访问项目内固定白名单文件，
    /// 不接触 Codex 宿主配置、用户级设置或其他任意路径。
    /// </summary>
    public interface IProjectSettingsStore
    {
        /// <summary>读取项目设置；文件缺失时返回默认值，不创建目录或文件。</summary>
        Task<OperationResult<ProjectSettingsData>> ReadAsync(
            CancellationToken cancellationToken = default);

        /// <summary>
        /// 以 ExpectedSha256 做乐观并发校验后原子写入设置。请求没有路径字段，
        /// 目标始终为 <see cref="ProjectSettingsPaths.RelativePath"/>。
        /// </summary>
        Task<OperationResult<ProjectSettingsWriteData>> WriteAsync(
            UpdateProjectSettingsRequest request,
            CancellationToken cancellationToken = default);
    }
}
