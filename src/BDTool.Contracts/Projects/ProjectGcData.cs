using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Operations;

namespace BDTool.Contracts.Projects
{
    public sealed class ProjectGcRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public bool DryRun { get; set; } = true;
        public int ArtifactRetentionDays { get; set; } = 30;
        public int BackupRetentionDays { get; set; } = 30;
        public int JobRetentionDays { get; set; } = 30;
        public bool ArchiveZombieFormations { get; set; } = true;
        public long MaxAgentSessionBytes { get; set; } = 262144;
    }

    public sealed class ProjectGcData
    {
        public bool DryRun { get; set; }
        public int ArtifactsRemoved { get; set; }
        public int BackupsRemoved { get; set; }
        public int JobsRemoved { get; set; }
        public int ZombieFormationsArchived { get; set; }
        public int SessionsArchived { get; set; }
        public long BytesReclaimed { get; set; }
        public List<string> RemovedPaths { get; set; } = new List<string>();
        public List<string> ArchivedFormationIds { get; set; } = new List<string>();
        public string Summary { get; set; } = string.Empty;
    }

    public interface IProjectGcService
    {
        Task<OperationResult<ProjectGcData>> RunAsync(
            ProjectGcRequest request,
            CancellationToken cancellationToken = default);
    }
}
