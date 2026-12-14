using System;
using System.Collections.Generic;
using BDTool.Contracts.Providers;

namespace BDTool.Contracts.Operations
{
    /// <summary>
    /// Stage 25 按 Agent Profile / 角色裁剪可用操作目录的统一策略。
    /// 同时服务于 MCP tools/list（以及 CallTool 运行时门禁）与桌面工作台 GatewayToolBridge。
    /// </summary>
    public static class OperationProfilePolicy
    {
        public static readonly IReadOnlyList<string> SupportedProfiles = new[]
        {
            "full",
            "coding",
            "readonly",
            "unity-authoring",
            "reviewer",
            "implementer",
            "coordinator"
        };

        private static readonly HashSet<string> ReadOnlyAllowedIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "system.doctor",
            "operations.list",
            "operations.describe",
            "capabilities.list",
            "capabilities.describe",
            "project.context",
            "unity.editor.discover",
            "unity.compile.diagnose",
            "formation.status",
            "formation.review-bundle"
        };

        private static readonly HashSet<string> CodingAllowedIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "system.doctor",
            "operations.list",
            "operations.describe",
            "capabilities.list",
            "capabilities.describe",
            "project.context",
            "project.gc",
            "unity.compile.diagnose",
            "unity.editor.discover",
            "unity.editor.connect",
            "unity.burst.inspect",
            "unity.ecs.inspect",
            "unity.profiler.analyze",
            "unity.tests.parse-performance",
            "workflow.validate-build",
            "workflow.verify-code-change",
            "workflow.verify-playmode"
        };

        private static readonly HashSet<string> ImplementerAllowedIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "system.doctor",
            "operations.list",
            "operations.describe",
            "capabilities.list",
            "capabilities.describe",
            "project.context",
            "project.console-status",
            "project.console-get",
            "project.inspect",
            "project.probe",
            "project.asset-snapshot",
            "unity.compile.diagnose",
            "unity.editor.discover",
            "unity.editor.connect",
            "unity.burst.inspect",
            "unity.ecs.inspect",
            "unity.profiler.analyze",
            "workflow.verify-code-change",
            "workflow.verify-playmode",
            "job.list",
            "job.status",
            "formation.status",
            "formation.task-claim",
            CapabilityIds.FormationTaskRelease,
            "formation.task-progress",
            "formation.task-submit",
            "git.status",
            "git.diff",
            "git.graph",
            "git.commit-inspect",
            "git.checkpoint"
        };

        public static bool IsSupportedProfile(string? profile)
        {
            if (string.IsNullOrWhiteSpace(profile))
            {
                return true;
            }

            var normalized = profile.Trim().ToLowerInvariant();
            for (var i = 0; i < SupportedProfiles.Count; i++)
            {
                if (string.Equals(SupportedProfiles[i], normalized, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public static string NormalizeProfile(string? profile)
        {
            return string.IsNullOrWhiteSpace(profile)
                ? "full"
                : profile.Trim().ToLowerInvariant();
        }

        public static bool MatchesProfile(
            OperationDescriptor descriptor,
            string? profile,
            IReadOnlyCollection<string>? domains = null)
        {
            if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Id))
            {
                return false;
            }

            var normalized = NormalizeProfile(profile);
            var allowedByProfile = normalized switch
            {
                "full" or "coordinator" => true,
                "readonly" => MatchesReadOnly(descriptor),
                "reviewer" => MatchesReadOnly(descriptor)
                    || string.Equals(descriptor.Id, "formation.task-review", StringComparison.Ordinal),
                "coding" => MatchesCoding(descriptor),
                "implementer" => MatchesImplementer(descriptor),
                "unity-authoring" => MatchesCoding(descriptor)
                    || descriptor.Id.StartsWith("unity.", StringComparison.Ordinal)
                    || descriptor.Id.StartsWith("project.", StringComparison.Ordinal)
                    || descriptor.Id.StartsWith("workflow.", StringComparison.Ordinal),
                _ => false
            };

            if (!allowedByProfile)
            {
                return false;
            }

            if (domains is { Count: > 0 })
            {
                var prefix = GetDomainPrefix(descriptor.Id);
                foreach (var domain in domains)
                {
                    if (string.Equals(domain, prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }

            return true;
        }

        public static string GetDomainPrefix(string operationId)
        {
            var dotIndex = operationId.IndexOf('.');
            return dotIndex >= 0 ? operationId.Substring(0, dotIndex) : operationId;
        }

        private static bool MatchesReadOnly(OperationDescriptor descriptor)
        {
            return string.Equals(descriptor.Effect, OperationEffects.Read, StringComparison.Ordinal)
                || ReadOnlyAllowedIds.Contains(descriptor.Id);
        }

        private static bool MatchesCoding(OperationDescriptor descriptor)
        {
            var id = descriptor.Id;
            return id.StartsWith("workspace.", StringComparison.Ordinal)
                || id.StartsWith("git.", StringComparison.Ordinal)
                || id.StartsWith("formation.", StringComparison.Ordinal)
                || id.StartsWith("unity.script.", StringComparison.Ordinal)
                || id.StartsWith("unity.tests.", StringComparison.Ordinal)
                || CodingAllowedIds.Contains(id);
        }

        private static bool MatchesImplementer(OperationDescriptor descriptor)
        {
            var id = descriptor.Id;
            return id.StartsWith("workspace.", StringComparison.Ordinal)
                || id.StartsWith("unity.script.", StringComparison.Ordinal)
                || id.StartsWith("unity.tests.", StringComparison.Ordinal)
                || ImplementerAllowedIds.Contains(id);
        }
    }
}
