using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;

namespace BDTool.Contracts.Editor
{
    /// <summary>
    /// unity.editor.connect 的强类型结果数据。
    /// </summary>
    public sealed class UnityEditorConnectData
    {
        public bool Connected { get; set; }
        public bool Assembled { get; set; }
        public string ProviderId { get; set; } = string.Empty;
        public string PreviousProviderId { get; set; } = string.Empty;
        public string ProjectPath { get; set; } = string.Empty;
        public string UnityVersion { get; set; } = string.Empty;
        public int? ProcessId { get; set; }
        public string EditorStatus { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string ModeUsed { get; set; } = string.Empty;
    }

    /// <summary>
    /// 运行时动态 Editor Provider 槽位：支持在宿主启动后按项目特征热探测、装配或切换 Editor Provider，
    /// 而无需重启 MCP / Workbench 进程。
    /// </summary>
    public interface IRuntimeEditorProviderSlot
    {
        IEditorKernel? CurrentEditor { get; }
        IReadOnlyList<ProviderDescriptor> CurrentProviders { get; }
        string ActiveProviderId { get; }

        Task<OperationResult<UnityEditorConnectData>> ConnectAsync(
            string? preferredProvider,
            string? projectPath,
            CancellationToken cancellationToken);

        Task RefreshAsync(
            string? projectPath,
            CancellationToken cancellationToken);
    }
}
