using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Workspace
{
    /// <summary>
    /// Stage 23.1 C# 工作区符号索引与安全跨文件重命名服务契约。
    /// </summary>
    public interface IWorkspaceCSharpSymbolService
    {
        Task<WorkspaceSymbolsData> FindSymbolsAsync(WorkspaceSymbolsRequest request, CancellationToken cancellationToken);
        Task<WorkspaceRenameSymbolData> RenameSymbolAsync(WorkspaceRenameSymbolRequest request, CancellationToken cancellationToken);
    }

    public sealed class WorkspaceSymbolsRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Action { get; set; } = "definitions";
        public string Query { get; set; } = string.Empty;
        public string Glob { get; set; } = "**/*.cs";
        public int MaxResults { get; set; } = 200;
        public string Mode { get; set; } = "lexical";
        public string? TargetType { get; set; }
        public int? Arity { get; set; }
    }

    public sealed class WorkspaceSymbolDefinition
    {
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string ContainingType { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public int LineNumber { get; set; }
        public string Signature { get; set; } = string.Empty;
    }

    public sealed class WorkspaceSymbolReference
    {
        public string RelativePath { get; set; } = string.Empty;
        public int LineNumber { get; set; }
        public int Column { get; set; }
        public string Line { get; set; } = string.Empty;
    }

    public sealed class WorkspaceSymbolsData
    {
        public string Action { get; set; } = string.Empty;
        public string Query { get; set; } = string.Empty;
        public string ModeUsed { get; set; } = "lexical";
        public List<WorkspaceSymbolDefinition> Definitions { get; set; } = new List<WorkspaceSymbolDefinition>();
        public List<WorkspaceSymbolReference> References { get; set; } = new List<WorkspaceSymbolReference>();
        public bool Truncated { get; set; }
        public int ScannedFiles { get; set; }
    }

    public sealed class WorkspaceRenameSymbolRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string OldName { get; set; } = string.Empty;
        public string NewName { get; set; } = string.Empty;
        public string Glob { get; set; } = "**/*.cs";
        public bool DryRun { get; set; } = true;
        public string? HolderId { get; set; }
        public Dictionary<string, string>? ExpectedFileSha256s { get; set; }
        public string Mode { get; set; } = "lexical";
        public string? TargetType { get; set; }
        public int? Arity { get; set; }
    }

    public sealed class WorkspaceRenameFileDiff
    {
        public string RelativePath { get; set; } = string.Empty;
        public int Replacements { get; set; }
        public string PreviousSha256 { get; set; } = string.Empty;
        public string NewSha256 { get; set; } = string.Empty;
        public string UnifiedDiff { get; set; } = string.Empty;
    }

    public sealed class WorkspaceRenameSymbolData
    {
        public string OldName { get; set; } = string.Empty;
        public string NewName { get; set; } = string.Empty;
        public string ModeUsed { get; set; } = "lexical";
        public bool DryRun { get; set; }
        public int FilesChanged { get; set; }
        public int TotalReplacements { get; set; }
        public bool Changed { get; set; }
        public List<WorkspaceRenameFileDiff> FileDiffs { get; set; } = new List<WorkspaceRenameFileDiff>();
        public string Message { get; set; } = string.Empty;
    }
}
