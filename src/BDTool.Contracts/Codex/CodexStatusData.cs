using System;
using System.Collections.Generic;

namespace BDTool.Contracts.Codex
{
    /// <summary>
    /// 宿主实际加载状态。Phase A 只读取项目文件态，无法证明 Codex 进程已加载 Skill、
    /// Agent Profile 或 MCP 配置，因此查询结果固定为 <see cref="Unverified"/>。
    /// </summary>
    public static class CodexHostLoadStates
    {
        public const string Unverified = "Unverified";
    }

    /// <summary>诊断级别。页面只按级别着色，不解析具体错误码。</summary>
    public static class CodexDiagnosticSeverities
    {
        public const string Info = "Info";
        public const string Warning = "Warning";
        public const string Error = "Error";
    }

    /// <summary>
    /// MCP 配置读取状态。<see cref="Parsed"/> 仅表示已按支持的结构完成扫描，
    /// 不等于完整语法校验或宿主已接受该配置。
    /// </summary>
    public static class CodexMcpConfigurationStates
    {
        public const string Missing = "Missing";
        public const string Parsed = "Parsed";
        public const string Invalid = "Invalid";
        public const string TooLarge = "TooLarge";
        public const string Unreadable = "Unreadable";
    }

    /// <summary>支持的 MCP 配置格式。与 MCP 生成器保持同一组格式名称。</summary>
    public static class CodexMcpConfigurationFormats
    {
        public const string CodexToml = "CodexToml";
        public const string Json = "Json";
    }

    /// <summary>
    /// 项目 Codex 文件态快照。只包含配置结构和诊断，不包含凭据、Token 或会话内容。
    /// 所有路径均为规范化绝对路径；页面如需展示应自行缩短，不能反推私有数据。
    /// </summary>
    public sealed class CodexStatusData
    {
        public string ProjectPath { get; set; } = string.Empty;

        /// <summary>项目内 Codex 根目录，即 &lt;project&gt;/.codex。</summary>
        public string CodexRootPath { get; set; } = string.Empty;

        /// <summary>项目级 Skill 根目录，即 &lt;project&gt;/.agents/skills。</summary>
        public string SkillsRootPath { get; set; } = string.Empty;

        /// <summary>项目级 Agent Profile 根目录，即 &lt;project&gt;/.codex/agents。</summary>
        public string AgentsRootPath { get; set; } = string.Empty;

        /// <summary>宿主加载状态；Phase A 固定为 Unverified。</summary>
        public string HostLoadState { get; set; } = CodexHostLoadStates.Unverified;

        public DateTimeOffset ScannedAt { get; set; }

        public List<CodexSkillStatus> Skills { get; set; } = new List<CodexSkillStatus>();

        public List<CodexAgentProfileStatus> AgentProfiles { get; set; } =
            new List<CodexAgentProfileStatus>();

        public List<CodexMcpConfigurationStatus> McpConfigurations { get; set; } =
            new List<CodexMcpConfigurationStatus>();

        public List<CodexDiagnostic> Diagnostics { get; set; } = new List<CodexDiagnostic>();
    }

    /// <summary>单个项目级 Skill 的文件态。ManagedByBdtool 只验证标记格式，不重新计算目录校验和。</summary>
    public sealed class CodexSkillStatus
    {
        public string Name { get; set; } = string.Empty;
        public string DirectoryPath { get; set; } = string.Empty;
        public bool HasSkillFile { get; set; }
        public bool ManagedByBdtool { get; set; }

        /// <summary>管理标记中记录的校验和；未受管或标记无效时为空。</summary>
        public string ManagedChecksum { get; set; } = string.Empty;
    }

    /// <summary>单个项目级 Agent Profile 的 TOML 结构摘要，仅检测必需字段是否存在。</summary>
    public sealed class CodexAgentProfileStatus
    {
        public string Name { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public bool ManagedByBdtool { get; set; }
        public bool HasName { get; set; }
        public bool HasDescription { get; set; }
        public bool HasDeveloperInstructions { get; set; }
    }

    /// <summary>一个候选 MCP 配置文件的读取结果。项目级扫描不读取全局 Codex 配置。</summary>
    public sealed class CodexMcpConfigurationStatus
    {
        public string RelativePath { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public string Format { get; set; } = string.Empty;
        public bool Exists { get; set; }
        public string ParseState { get; set; } = CodexMcpConfigurationStates.Missing;
        public List<string> ServerIds { get; set; } = new List<string>();
        public bool ContainsBdtoolServer { get; set; }
    }

    /// <summary>一条结构化诊断。Message 不含文件内容，只描述路径和原因。</summary>
    public sealed class CodexDiagnostic
    {
        public string Severity { get; set; } = CodexDiagnosticSeverities.Info;
        public string Code { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
    }
}
