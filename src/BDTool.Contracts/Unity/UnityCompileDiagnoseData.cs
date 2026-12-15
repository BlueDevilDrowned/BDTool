using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Operations;

namespace BDTool.Contracts.Unity
{
    public sealed class UnityCompileDiagnoseRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Mode { get; set; } = "auto";
        public string? EditorLogPath { get; set; }
        public int MaxDiagnostics { get; set; } = 50;
        public bool? LiveCompilationFailed { get; set; }
        public List<UnityCompileDiagnosticItem>? LiveConsoleDiagnostics { get; set; }
    }

    public sealed class UnityCompileDiagnosticItem
    {
        public string Severity { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string File { get; set; } = string.Empty;
        public int Line { get; set; }
        public int Column { get; set; }
        public string Message { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
    }

    public sealed class UnityCompileDiagnoseData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string ModeUsed { get; set; } = string.Empty;
        public bool HasErrors { get; set; }
        public bool? EditorCompilationFailed { get; set; }
        public int ErrorCount { get; set; }
        public int WarningCount { get; set; }
        public int AssetsErrorCount { get; set; }
        public int PackagesErrorCount { get; set; }
        public int OtherErrorCount { get; set; }
        public Dictionary<string, int> ErrorCountsByScope { get; set; } = new Dictionary<string, int>();
        public string EditorLogPath { get; set; } = string.Empty;
        public string BuildCommandRan { get; set; } = string.Empty;
        public int? ExitCode { get; set; }
        public List<UnityCompileDiagnosticItem> Diagnostics { get; set; } = new List<UnityCompileDiagnosticItem>();
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public List<string>? UntrackedAssetScripts { get; set; }
        public string Summary { get; set; } = string.Empty;
    }

    public interface IUnityOfflineCompileDiagnosticService
    {
        Task<OperationResult<UnityCompileDiagnoseData>> DiagnoseAsync(
            UnityCompileDiagnoseRequest request,
            CancellationToken cancellationToken = default);
    }
}
