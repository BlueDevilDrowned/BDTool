using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Activity
{
    /// <summary>
    /// Activity 原件中已记录的附件声明投影。声明只描述写入时的元数据，
    /// 不表示附件文件存在，也不触发附件内容读取或校验。
    /// </summary>
    public sealed class ActivityAttachmentDeclarations
    {
        public ActivityAttachmentDeclarations(
            string activityId,
            IReadOnlyList<ActivityAttachmentDeclaration> attachments)
        {
            if (activityId is null)
                throw new ArgumentNullException(nameof(activityId));
            if (attachments is null)
                throw new ArgumentNullException(nameof(attachments));

            var snapshot = new ActivityAttachmentDeclaration[attachments.Count];
            for (var i = 0; i < snapshot.Length; i++)
            {
                snapshot[i] = attachments[i]
                    ?? throw new ArgumentException("附件声明列表不能包含 null。", nameof(attachments));
            }

            ActivityId = activityId;
            Attachments = Array.AsReadOnly(snapshot);
        }

        public string ActivityId { get; }
        public IReadOnlyList<ActivityAttachmentDeclaration> Attachments { get; }
    }

    /// <summary>单个附件的脱敏声明；保持原始 Activity 中的角色顺序和重复引用。</summary>
    public sealed class ActivityAttachmentDeclaration
    {
        public ActivityAttachmentDeclaration(
            string kind,
            string artifactId,
            string contentType,
            long declaredSizeBytes,
            string declaredSha256)
        {
            if (kind is null)
                throw new ArgumentNullException(nameof(kind));
            if (artifactId is null)
                throw new ArgumentNullException(nameof(artifactId));
            if (contentType is null)
                throw new ArgumentNullException(nameof(contentType));
            if (declaredSha256 is null)
                throw new ArgumentNullException(nameof(declaredSha256));

            Kind = kind;
            ArtifactId = artifactId;
            ContentType = contentType;
            DeclaredSizeBytes = declaredSizeBytes;
            DeclaredSha256 = declaredSha256;
        }

        public string Kind { get; }
        public string ArtifactId { get; }
        public string ContentType { get; }
        public long DeclaredSizeBytes { get; }
        public string DeclaredSha256 { get; }
        public string State => "declared";
    }

    /// <summary>
    /// Desktop 组合使用的同次 Activity 读取结果。声明损坏时保留记录，
    /// 但将 Declarations 固定置为 null，避免把损坏误显示为空附件列表。
    /// </summary>
    public sealed class ActivityAttachmentLookup
    {
        public ActivityAttachmentLookup(ActivityRecord record, ActivityAttachmentDeclarations? declarations)
        {
            Record = record ?? throw new ArgumentNullException(nameof(record));
            Declarations = declarations;
        }

        public ActivityRecord Record { get; }
        public ActivityAttachmentDeclarations? Declarations { get; }
    }

    /// <summary>按显式 ActivityId 读取记录及其已记录附件声明，不枚举附件或读取附件正文。</summary>
    public interface IActivityAttachmentLookup
    {
        Task<ActivityAttachmentLookup> GetWithAttachmentsAsync(
            string activityId,
            CancellationToken cancellationToken);
    }
}