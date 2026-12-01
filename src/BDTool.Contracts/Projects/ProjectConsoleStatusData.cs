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

        // Console 日志页也复用此计数 DTO；省略无样本字段，保持日志页的计数结构不变。
        /// <summary>官方 Console 上一次采样是否正在编译；未知为 null，不代表实时状态。</summary>
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public bool? Compiling { get; set; }

        /// <summary>由官方 Console 响应给出的样本年龄（毫秒）；未知为 null，不使用本地时钟补算。</summary>
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public long? SampleAgeMs { get; set; }
    }
}
