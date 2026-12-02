using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BDTool.UnityCore
{
    /// <summary>
    /// M11.5 组件写入前的磁盘规范文本守卫。
    /// 导入缓存可能落后于磁盘（Unity 6.6 探针：磁盘改动后 LoadAssetAtPath 仍持旧节点，
    /// 而 LoadPrefabContents 会读取新磁盘内容），因此任何临时加载前都要按磁盘原文确认
    /// 目标仍是“根 GameObject + Transform + 唯一 BoxCollider”的普通 Prefab 子集。
    /// 守卫只读文件与 meta，不写盘、不导入、不创建 Undo，并返回“只翻转 m_IsTrigger
    /// 一个 ASCII 位”时的预期新 SHA-256，供保存后逐字节核对。
    /// </summary>
    internal static class PrefabRootBoxColliderDiskGuard
    {
        private const string TriggerKey = "  m_IsTrigger: ";
        private const string ComponentHeaderKey = "  m_Component:";
        private const string ComponentEntryPrefix = "  - component: {fileID: ";
        private const string GameObjectRefPrefix = "  m_GameObject: {fileID: ";
        private const string FatherKey = "  m_Father: {fileID: 0}";
        private const string EmptyChildrenKey = "  m_Children: []";

        /// <summary>
        /// 校验磁盘 SHA、meta GUID、三个文档的 anchor/类号/反向所有权与唯一 m_IsTrigger。
        /// 根或组件 anchor 与期望不一致、旧值与期望不一致属于前置条件失败；
        /// 非规范文本、脚本、嵌套、额外文档属于不支持的资产形态。
        /// </summary>
        internal static string EnsureSupported(
            string fullPath,
            string assetPath,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
            string expectedComponentLocalFileId,
            bool expectedIsTrigger,
            string expectedSha256)
        {
            try
            {
                byte[] bytes = PrefabRootPatchDiskGuard.ReadBoundedFile(
                    fullPath,
                    PrefabRootPatchDiskGuard.MaxPrefabBytes,
                    assetPath);
                if (!string.Equals(
                        PrefabRootPatchDiskGuard.Hash(bytes),
                        expectedSha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw PrefabRootPatchDiskGuard.Conflict("磁盘 Prefab 指纹已变化。", assetPath);
                }

                PrefabRootPatchDiskGuard.EnsureMetaMatches(
                    fullPath + ".meta",
                    assetPath,
                    expectedAssetGuid);

                string text = PrefabRootPatchDiskGuard.s_utf8.GetString(bytes);
                int triggerIndex = RequireSupportedLayout(
                    text,
                    assetPath,
                    expectedRootLocalFileId,
                    expectedComponentLocalFileId,
                    expectedIsTrigger);

                // UTF-8 校验已通过；前缀字节数包含可能存在的 BOM，只改原始缓冲区的一个 ASCII 位。
                int byteIndex = PrefabRootPatchDiskGuard.s_utf8.GetByteCount(text.AsSpan(0, triggerIndex));
                bytes[byteIndex] = expectedIsTrigger ? (byte)'0' : (byte)'1';
                return PrefabRootPatchDiskGuard.Hash(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "首版只支持 UTF-8 文本 Prefab：" + assetPath,
                    exception);
            }
            catch (IOException exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "无法稳定读取 Prefab 或其 meta：" + assetPath,
                    exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "无法访问 Prefab 或其 meta：" + assetPath,
                    exception);
            }
        }

        /// <summary>分段解析有界 Unity 文本，返回 m_IsTrigger 值字符在原文中的位置。</summary>
        private static int RequireSupportedLayout(
            string text,
            string assetPath,
            string expectedRootLocalFileId,
            string expectedComponentLocalFileId,
            bool expectedIsTrigger)
        {
            int cursor = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;
            if (!PrefabRootPatchDiskGuard.ReadLine(text, ref cursor, out _, out string version) ||
                version != "%YAML 1.1" ||
                !PrefabRootPatchDiskGuard.ReadLine(text, ref cursor, out _, out string tag) ||
                tag != "%TAG !u! tag:unity3d.com,2011:")
            {
                throw PrefabRootPatchDiskGuard.Invalid("只支持规范的 Unity YAML 文本 Prefab。", assetPath);
            }

            var anchors = new HashSet<string>(StringComparer.Ordinal);
            DocumentInfo rootDocument = null;
            DocumentInfo transformDocument = null;
            DocumentInfo colliderDocument = null;
            DocumentInfo current = null;

            while (PrefabRootPatchDiskGuard.ReadLine(text, ref cursor, out int lineStart, out string line))
            {
                if (line.StartsWith("---", StringComparison.Ordinal))
                {
                    MatchHeader(line, assetPath, anchors, out string classId, out string anchor);
                    if (!PrefabRootPatchDiskGuard.ReadLine(text, ref cursor, out _, out string type))
                    {
                        throw PrefabRootPatchDiskGuard.Invalid("Prefab 文档缺少类型行。", assetPath);
                    }

                    current = CreateDocument(classId, type, anchor, assetPath);
                    if (current.Kind == DocumentKind.GameObject)
                    {
                        if (rootDocument != null)
                        {
                            throw PrefabRootPatchDiskGuard.Invalid("磁盘 Prefab 含多个 GameObject 文档。", assetPath);
                        }

                        rootDocument = current;
                    }
                    else if (current.Kind == DocumentKind.Transform)
                    {
                        if (transformDocument != null)
                        {
                            throw PrefabRootPatchDiskGuard.Invalid("磁盘 Prefab 含多个 Transform 文档。", assetPath);
                        }

                        transformDocument = current;
                    }
                    else
                    {
                        if (colliderDocument != null)
                        {
                            throw PrefabRootPatchDiskGuard.Invalid("磁盘 Prefab 含多个 BoxCollider 文档。", assetPath);
                        }

                        colliderDocument = current;
                    }

                    continue;
                }

                if (current == null)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("Prefab 在首个文档头之前包含数据。", assetPath);
                }

                if (line.Length == 0)
                {
                    current.InComponentBlock = false;
                    continue;
                }

                if (line[0] != ' ' || line.IndexOf('\r') >= 0)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("Prefab 含有非规范的顶级数据或换行。", assetPath);
                }

                ReadDocumentLine(current, line, lineStart, assetPath);
            }

            if (rootDocument == null || transformDocument == null || colliderDocument == null || anchors.Count != 3)
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "磁盘 Prefab 必须恰好包含 GameObject、Transform 和 BoxCollider 三个文档。",
                    assetPath);
            }

            if (!string.Equals(rootDocument.Anchor, expectedRootLocalFileId, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Conflict("磁盘根 anchor 与期望根部 ID 不一致。", assetPath);
            }

            if (!string.Equals(colliderDocument.Anchor, expectedComponentLocalFileId, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Conflict("磁盘 BoxCollider anchor 与期望组件 ID 不一致。", assetPath);
            }

            EnsureRootRelationships(rootDocument, transformDocument, colliderDocument, assetPath);

            if (colliderDocument.TriggerIndex < 0)
            {
                throw PrefabRootPatchDiskGuard.Conflict("磁盘中找不到预期 BoxCollider 的 m_IsTrigger。", assetPath);
            }

            if (colliderDocument.TriggerValue != expectedIsTrigger)
            {
                throw PrefabRootPatchDiskGuard.Conflict("磁盘 BoxCollider.isTrigger 与期望旧值不一致。", assetPath);
            }

            return colliderDocument.TriggerIndex;
        }

        /// <summary>只接受 M11.4 的规范文档头，并把类号严格映射到三个允许的类型。</summary>
        private static void MatchHeader(
            string line,
            string assetPath,
            HashSet<string> anchors,
            out string classId,
            out string anchor)
        {
            System.Text.RegularExpressions.Match header = PrefabRootPatchDiskGuard.s_document.Match(line);
            if (!header.Success)
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "Prefab 含有非规范文档标头、stripped 对象或重复本地标识。",
                    assetPath);
            }

            classId = header.Groups[1].Value;
            anchor = header.Groups[2].Value;
            if (classId != "1" && classId != "4" && classId != "65")
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "首版只支持 GameObject、Transform 和 BoxCollider 三个文档。",
                    assetPath);
            }

            if (!anchors.Add(anchor))
            {
                throw PrefabRootPatchDiskGuard.Invalid("Prefab 含有重复本地标识。", assetPath);
            }
        }

        private static DocumentInfo CreateDocument(string classId, string type, string anchor, string assetPath)
        {
            DocumentKind kind;
            if (classId == "1" && type == "GameObject:")
            {
                kind = DocumentKind.GameObject;
            }
            else if (classId == "4" && type == "Transform:")
            {
                kind = DocumentKind.Transform;
            }
            else if (classId == "65" && type == "BoxCollider:")
            {
                kind = DocumentKind.BoxCollider;
            }
            else
            {
                throw PrefabRootPatchDiskGuard.Invalid("Prefab 含有不支持的对象段。", assetPath);
            }

            return new DocumentInfo
            {
                Kind = kind,
                Anchor = anchor
            };
        }

        /// <summary>逐行读取已知键；未知键保持原样，但禁止出现脚本或 Prefab 引用残留。</summary>
        private static void ReadDocumentLine(DocumentInfo current, string line, int lineStart, string assetPath)
        {
            if (line.StartsWith("  m_Script:", StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid("磁盘 Prefab 含脚本，不能加载临时内容。", assetPath);
            }

            EnsureReferenceIsZero(line, "  m_CorrespondingSourceObject: ", assetPath);
            EnsureReferenceIsZero(line, "  m_PrefabInstance: ", assetPath);
            EnsureReferenceIsZero(line, "  m_PrefabAsset: ", assetPath);

            if (line == ComponentHeaderKey)
            {
                if (current.Kind != DocumentKind.GameObject || current.HasComponentHeader)
                {
                    throw PrefabRootPatchDiskGuard.Invalid(
                        "m_Component 只允许在根 GameObject 上出现一次。",
                        assetPath);
                }

                current.HasComponentHeader = true;
                current.InComponentBlock = true;
                return;
            }

            if (line.StartsWith("  - ", StringComparison.Ordinal))
            {
                if (!current.InComponentBlock)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("Prefab 含非组件列表的嵌套条目。", assetPath);
                }

                current.ComponentRefs.Add(ParseComponentEntry(line, assetPath));
                if (current.ComponentRefs.Count > 2)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("根 GameObject 的 m_Component 多于两个槽位。", assetPath);
                }

                return;
            }

            current.InComponentBlock = false;

            if (line.StartsWith(GameObjectRefPrefix, StringComparison.Ordinal))
            {
                if (current.Kind == DocumentKind.GameObject || current.GameObjectRef != null)
                {
                    throw PrefabRootPatchDiskGuard.Invalid(
                        "m_GameObject 归属字段不在允许位置或重复。",
                        assetPath);
                }

                current.GameObjectRef = ParseFileId(line, GameObjectRefPrefix, assetPath);
                return;
            }

            if (line.StartsWith("  m_Father:", StringComparison.Ordinal))
            {
                if (current.Kind != DocumentKind.Transform || current.FatherSeen || line != FatherKey)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("Transform.m_Father 不是唯一的根引用。", assetPath);
                }

                current.FatherSeen = true;
                return;
            }

            if (line.StartsWith("  m_Children:", StringComparison.Ordinal))
            {
                if (current.Kind != DocumentKind.Transform || current.ChildrenSeen || line != EmptyChildrenKey)
                {
                    throw PrefabRootPatchDiskGuard.Invalid(
                        "Transform.m_Children 必须是无子节点的规范空列表。",
                        assetPath);
                }

                current.ChildrenSeen = true;
                return;
            }

            if (line.StartsWith(TriggerKey, StringComparison.Ordinal))
            {
                if (current.Kind != DocumentKind.BoxCollider || current.TriggerIndex >= 0
                    || line.Length != TriggerKey.Length + 1
                    || (line[TriggerKey.Length] != '0' && line[TriggerKey.Length] != '1'))
                {
                    throw PrefabRootPatchDiskGuard.Invalid("m_IsTrigger 不唯一或不是规范布尔位。", assetPath);
                }

                current.TriggerIndex = lineStart + TriggerKey.Length;
                current.TriggerValue = line[TriggerKey.Length] == '1';
            }
        }

        /// <summary>三个文档的根槽位引用、反向所有权和父子关系必须互相吻合。</summary>
        private static void EnsureRootRelationships(
            DocumentInfo rootDocument,
            DocumentInfo transformDocument,
            DocumentInfo colliderDocument,
            string assetPath)
        {
            if (!rootDocument.HasComponentHeader || rootDocument.ComponentRefs.Count != 2)
            {
                throw PrefabRootPatchDiskGuard.Invalid("根 GameObject 必须恰有两个组件槽位。", assetPath);
            }

            string transformAnchor = transformDocument.Anchor;
            string colliderAnchor = colliderDocument.Anchor;
            bool firstIsTransform =
                string.Equals(rootDocument.ComponentRefs[0], transformAnchor, StringComparison.Ordinal);
            bool secondIsCollider =
                string.Equals(rootDocument.ComponentRefs[1], colliderAnchor, StringComparison.Ordinal);
            if (!firstIsTransform || !secondIsCollider
                || string.Equals(transformAnchor, colliderAnchor, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "根组件槽位没有按顺序引用 Transform 和 BoxCollider。",
                    assetPath);
            }

            if (!string.Equals(transformDocument.GameObjectRef, rootDocument.Anchor, StringComparison.Ordinal)
                || !transformDocument.FatherSeen
                || !transformDocument.ChildrenSeen)
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "Transform 的归属、父级或子节点关系不符合无子节点根形态。",
                    assetPath);
            }

            if (!string.Equals(colliderDocument.GameObjectRef, rootDocument.Anchor, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "BoxCollider 的 m_GameObject 未指回根 GameObject。",
                    assetPath);
            }
        }

        private static string ParseComponentEntry(string line, string assetPath)
        {
            const string suffix = "}";
            if (!line.StartsWith(ComponentEntryPrefix, StringComparison.Ordinal)
                || !line.EndsWith(suffix, StringComparison.Ordinal)
                || line.Length <= ComponentEntryPrefix.Length + suffix.Length)
            {
                throw PrefabRootPatchDiskGuard.Invalid("m_Component 条目不是规范的组件引用。", assetPath);
            }

            string digits = line.Substring(
                ComponentEntryPrefix.Length,
                line.Length - ComponentEntryPrefix.Length - suffix.Length);
            if (!PrefabPatchInputValidation.IsCanonicalNonZeroLocalFileId(digits))
            {
                throw PrefabRootPatchDiskGuard.Invalid("m_Component 条目的本地 ID 非规范。", assetPath);
            }

            return digits;
        }

        private static string ParseFileId(string line, string prefix, string assetPath)
        {
            const string suffix = "}";
            if (!line.EndsWith(suffix, StringComparison.Ordinal)
                || line.Length <= prefix.Length + suffix.Length)
            {
                throw PrefabRootPatchDiskGuard.Invalid("对象归属引用不是规范格式。", assetPath);
            }

            string digits = line.Substring(prefix.Length, line.Length - prefix.Length - suffix.Length);
            if (!PrefabPatchInputValidation.IsCanonicalNonZeroLocalFileId(digits))
            {
                throw PrefabRootPatchDiskGuard.Invalid("对象归属引用的本地 ID 非规范。", assetPath);
            }

            return digits;
        }

        private static void EnsureReferenceIsZero(string line, string prefix, string assetPath)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return;
            }

            string expected = prefix + "{fileID: 0}";
            if (!string.Equals(line, expected, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "Prefab 含有跨资产或 Prefab 实例引用残留。",
                    assetPath);
            }
        }

        private enum DocumentKind
        {
            GameObject,
            Transform,
            BoxCollider
        }

        /// <summary>单个文档的解析中间状态；只在本次磁盘守卫内使用。</summary>
        private sealed class DocumentInfo
        {
            public DocumentKind Kind { get; set; }

            public string Anchor { get; set; }

            public bool HasComponentHeader { get; set; }

            public bool InComponentBlock { get; set; }

            public List<string> ComponentRefs { get; } = new List<string>(2);

            public string GameObjectRef { get; set; }

            public bool FatherSeen { get; set; }

            public bool ChildrenSeen { get; set; }

            public int TriggerIndex { get; set; } = -1;

            public bool TriggerValue { get; set; }
        }
    }
}
