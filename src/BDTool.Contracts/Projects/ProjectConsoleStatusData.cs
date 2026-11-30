namespace BDTool.Contracts.Projects
{
    /// <summary>Unity Console 计数快照。计数来自 Pipeline 保留的缓冲区，不包含原始日志、路径或堆栈。</summary>
    public sealed class ProjectConsoleStatusData
    {
        public int Errors { get; set; }
        public int Warnings { get; set; }
        public int Logs { get; set; }

        /// <summary>Editor 尚未给出编译采样时为 null，不推断编译已通过。</summary>
        public bool? CompilationFailed { get; set; }
    }
}
