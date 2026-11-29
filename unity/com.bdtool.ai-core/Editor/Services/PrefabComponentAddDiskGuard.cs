using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace BDTool.UnityCore
{
    /// <summary>
    /// M11.6 添加 BoxCollider 的磁盘规范文本守卫。
    /// 写前只接受 GameObject + Transform 两个普通文档；写后只接受在同一文件末尾追加
    /// 唯一 BoxCollider 文档并在根组件列表追加一条引用。M11.7 还从同一写后结构生成
    /// 删除目标候选。磁盘校验直接读取文件字节，候选生成只处理调用方给定的字节；
    /// 两者都不把可能滞后的导入缓存当作结构证据，也不写盘、不导入、不创建 Undo。
    /// </summary>
    internal static class PrefabComponentAddDiskGuard
    {
        private const string ComponentHeaderKey = "  m_Component:";
        private const string ComponentEntryPrefix = "  - component: {fileID: ";
        private const string GameObjectRefPrefix = "  m_GameObject: {fileID: ";
        private const string FatherKey = "  m_Father: {fileID: 0}";
        private const string EmptyChildrenKey = "  m_Children: []";

        private static readonly Regex s_fileId = new Regex(
            @"\{fileID: (-?[0-9]+)\}",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// 验证写前 Prefab、meta GUID 与 SHA，并返回磁盘上的根/Transform 锚。
        /// 根或 Transform 锚与调用方预期不一致属于前置条件失败；额外文档、子节点、
        /// 嵌套、脚本或任何外部对象引用属于不支持的形态。
        /// </summary>
        internal static PrefabComponentAddDiskEvidence EnsureBaseline(
            string fullPath,
            string assetPath,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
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
                Layout layout = ParseLayout(text, assetPath);
                if (layout.Documents.Count != 2 ||
                    layout.Documents[0].Kind != DocumentKind.GameObject ||
                    layout.Documents[1].Kind != DocumentKind.Transform ||
                    layout.Collider != null)
                {
                    throw PrefabRootPatchDiskGuard.Invalid(
                        "添加前 Prefab 必须恰好包含 GameObject 和 Transform 两个普通文档。",
                        assetPath);
                }

                DocumentInfo root = layout.Documents[0];
                DocumentInfo transform = layout.Documents[1];
                if (!string.Equals(root.Anchor, expectedRootLocalFileId, StringComparison.Ordinal))
                {
                    throw PrefabRootPatchDiskGuard.Conflict("磁盘根 anchor 与期望根部 ID 不一致。", assetPath);
                }

                EnsureTwoDocumentRelationships(root, transform, assetPath);
                return new PrefabComponentAddDiskEvidence(
                    root.Anchor,
                    transform.Anchor,
                    null,
                    PrefabRootPatchDiskGuard.Hash(bytes),
                    bytes);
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

        /// <summary>
        /// 校验写后三文档形态、默认 BoxCollider 文档、根引用与反向所有权，并从写后原始字节
        /// 删除唯一新增的根槽位行和末尾文档；重建结果必须与写前字节完全一致。
        /// </summary>
        internal static PrefabComponentAddDiskEvidence EnsureSavedAndReconstruct(
            string fullPath,
            string assetPath,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
            string expectedTransformLocalFileId,
            string previousSha256,
            byte[] previousBytes)
        {
            try
            {
                byte[] bytes = PrefabRootPatchDiskGuard.ReadBoundedFile(
                    fullPath,
                    PrefabRootPatchDiskGuard.MaxPrefabBytes,
                    assetPath);
                string newSha256 = PrefabRootPatchDiskGuard.Hash(bytes);
                if (string.Equals(newSha256, previousSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw PrefabRootPatchDiskGuard.Conflict("保存后 Prefab 指纹没有变化。", assetPath);
                }

                PrefabRootPatchDiskGuard.EnsureMetaMatches(
                    fullPath + ".meta",
                    assetPath,
                    expectedAssetGuid);

                string text = PrefabRootPatchDiskGuard.s_utf8.GetString(bytes);
                Layout layout = ParseAndValidateSavedLayout(
                    text,
                    assetPath,
                    expectedRootLocalFileId,
                    expectedTransformLocalFileId,
                    null,
                    false);
                DocumentInfo root = layout.Documents[0];
                DocumentInfo transform = layout.Documents[1];
                DocumentInfo collider = layout.Documents[2];

                byte[] reconstructed = ReconstructBaseline(bytes, text, layout, assetPath);
                if (previousBytes == null || previousBytes.Length == 0 || !BytesEqual(previousBytes, reconstructed))
                {
                    throw PrefabRootPatchDiskGuard.Invalid(
                        "移除新增根槽位行和末尾 BoxCollider 文档后不能逐字节还原写前 Prefab。",
                        assetPath);
                }

                if (!string.Equals(
                        PrefabRootPatchDiskGuard.Hash(reconstructed),
                        previousSha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw PrefabRootPatchDiskGuard.Invalid(
                        "重建的写前字节 SHA 与 previousSha256 不一致。",
                        assetPath);
                }

                return new PrefabComponentAddDiskEvidence(
                    root.Anchor,
                    transform.Anchor,
                    collider.Anchor,
                    newSha256,
                    bytes);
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
                    "无法稳定读取写后 Prefab 或其 meta：" + assetPath,
                    exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "无法访问写后 Prefab 或其 meta：" + assetPath,
                    exception);
            }
        }

        /// <summary>
        /// 从 M11.6 已验证的三文档字节生成默认 BoxCollider 删除目标候选。
        /// 这里只证明给定输入中可删除唯一根槽位行与末尾默认文档，并原样保留其余字节；
        /// 不证明使用者未引用源 Prefab，也不证明调用方拥有保存、导入或替换文件的执行边界。
        /// 函数不读写文件、不调用 Unity，且不修改输入字节。
        /// </summary>
        internal static byte[] BuildDefaultBoxColliderRemovalCandidate(
            byte[] sourceBytes,
            string assetPath,
            string expectedRootLocalFileId,
            string expectedTransformLocalFileId,
            string expectedColliderLocalFileId)
        {
            if (sourceBytes == null ||
                sourceBytes.Length == 0 ||
                sourceBytes.Length > PrefabRootPatchDiskGuard.MaxPrefabBytes)
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "组件删除候选只接受非空且不超过上限的 Prefab 字节。",
                    assetPath);
            }

            string text;
            try
            {
                text = PrefabRootPatchDiskGuard.s_utf8.GetString(sourceBytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "首版只支持 UTF-8 文本 Prefab：" + assetPath,
                    exception);
            }

            Layout layout = ParseAndValidateSavedLayout(
                text,
                assetPath,
                expectedRootLocalFileId,
                expectedTransformLocalFileId,
                expectedColliderLocalFileId,
                true);
            return ReconstructBaseline(sourceBytes, text, layout, assetPath);
        }

        /// <summary>
        /// 解析并检查 M11.6 写后三文档形态。写后保存校验与删除候选共用同一套结构、
        /// 根/Transform 关系、组件反向所有权和默认 BoxCollider 字段约束；候选路径还以
        /// enforceExpectedCollider 强制绑定调用方声明的唯一组件 anchor。
        /// </summary>
        private static Layout ParseAndValidateSavedLayout(
            string text,
            string assetPath,
            string expectedRootLocalFileId,
            string expectedTransformLocalFileId,
            string expectedColliderLocalFileId,
            bool enforceExpectedCollider)
        {
            Layout layout = ParseLayout(text, assetPath);
            if (layout.Documents.Count != 3 ||
                layout.Documents[0].Kind != DocumentKind.GameObject ||
                layout.Documents[1].Kind != DocumentKind.Transform ||
                layout.Documents[2].Kind != DocumentKind.BoxCollider ||
                layout.Collider == null)
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "写后 Prefab 必须恰好新增一个末尾 BoxCollider 文档。",
                    assetPath);
            }

            DocumentInfo root = layout.Documents[0];
            DocumentInfo transform = layout.Documents[1];
            DocumentInfo collider = layout.Documents[2];
            if (!string.Equals(root.Anchor, expectedRootLocalFileId, StringComparison.Ordinal) ||
                !string.Equals(transform.Anchor, expectedTransformLocalFileId, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Conflict("写后根或 Transform anchor 与写前不一致。", assetPath);
            }

            if (enforceExpectedCollider &&
                !string.Equals(collider.Anchor, expectedColliderLocalFileId, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Conflict("写后 BoxCollider anchor 与期望组件 ID 不一致。", assetPath);
            }

            if (string.Equals(collider.Anchor, root.Anchor, StringComparison.Ordinal) ||
                string.Equals(collider.Anchor, transform.Anchor, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid("新 BoxCollider anchor 与基线对象 anchor 重复。", assetPath);
            }

            EnsureSavedRelationships(root, transform, collider, layout, assetPath);
            return layout;
        }

        /// <summary>
        /// 分段解析规范 Unity YAML。只允许 GameObject、Transform、BoxCollider 三个类号；
        /// 除根组件列表和 m_GameObject 归属外，任何非零 fileID 都视为外部引用并拒绝。
        /// </summary>
        private static Layout ParseLayout(string text, string assetPath)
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
            var layout = new Layout();
            DocumentInfo current = null;

            while (PrefabRootPatchDiskGuard.ReadLine(text, ref cursor, out int lineStart, out string line))
            {
                if (line.StartsWith("---", StringComparison.Ordinal))
                {
                    if (!PrefabRootPatchDiskGuard.s_document.IsMatch(line))
                    {
                        throw PrefabRootPatchDiskGuard.Invalid(
                            "Prefab 含有非规范文档标头、stripped 对象或重复本地标识。",
                            assetPath);
                    }

                    Match header = PrefabRootPatchDiskGuard.s_document.Match(line);
                    string classId = header.Groups[1].Value;
                    string anchor = header.Groups[2].Value;
                    if (!anchors.Add(anchor))
                    {
                        throw PrefabRootPatchDiskGuard.Invalid("Prefab 含有重复本地标识。", assetPath);
                    }

                    if (!PrefabRootPatchDiskGuard.ReadLine(text, ref cursor, out _, out string type))
                    {
                        throw PrefabRootPatchDiskGuard.Invalid("Prefab 文档缺少类型行。", assetPath);
                    }

                    current = CreateDocument(classId, type, anchor, lineStart, assetPath);
                    current.Lines.Add(type);
                    layout.Documents.Add(current);
                    if (current.Kind == DocumentKind.BoxCollider)
                    {
                        if (layout.Collider != null)
                        {
                            throw PrefabRootPatchDiskGuard.Invalid("Prefab 含多个 BoxCollider 文档。", assetPath);
                        }

                        layout.Collider = current;
                    }

                    continue;
                }

                if (current == null)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("Prefab 在首个文档头之前包含数据。", assetPath);
                }

                if (line.Length == 0 || line[0] != ' ' || line.IndexOf('\r') >= 0)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("Prefab 含有空行、非规范顶级数据或换行。", assetPath);
                }

                current.Lines.Add(line);
                ReadDocumentLine(text, current, cursor, lineStart, line, assetPath);
            }

            if (layout.Documents.Count == 0)
            {
                throw PrefabRootPatchDiskGuard.Invalid("Prefab 不包含任何对象文档。", assetPath);
            }

            return layout;
        }

        private static DocumentInfo CreateDocument(
            string classId,
            string type,
            string anchor,
            int documentStart,
            string assetPath)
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
                Anchor = anchor,
                DocumentStart = documentStart
            };
        }

        /// <summary>记录结构关系并拒绝歧义字段；未知普通字段保留但不作为身份证据。</summary>
        private static void ReadDocumentLine(
            string text,
            DocumentInfo current,
            int cursorAfterLine,
            int lineStart,
            string line,
            string assetPath)
        {
            if (line.StartsWith("  m_Script:", StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid("磁盘 Prefab 含脚本，不能进入添加流程。", assetPath);
            }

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

            if (line.StartsWith(ComponentEntryPrefix, StringComparison.Ordinal))
            {
                if (!current.InComponentBlock)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("组件引用不在根 m_Component 列表中。", assetPath);
                }

                string anchor = ParseFileId(line, ComponentEntryPrefix, assetPath);
                current.ComponentRefs.Add(new ComponentReference
                {
                    Anchor = anchor,
                    LineStart = lineStart,
                    CursorAfterLine = cursorAfterLine
                });
                return;
            }

            if (line.StartsWith(GameObjectRefPrefix, StringComparison.Ordinal))
            {
                if (current.Kind == DocumentKind.GameObject || current.GameObjectRef != null)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("m_GameObject 归属字段重复或位置错误。", assetPath);
                }

                current.GameObjectRef = ParseFileId(line, GameObjectRefPrefix, assetPath);
                return;
            }

            if (line == FatherKey)
            {
                if (current.Kind != DocumentKind.Transform || current.FatherSeen)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("Transform m_Father 字段重复或位置错误。", assetPath);
                }

                current.FatherSeen = true;
            }
            else if (line == EmptyChildrenKey)
            {
                if (current.Kind != DocumentKind.Transform || current.ChildrenSeen)
                {
                    throw PrefabRootPatchDiskGuard.Invalid("Transform m_Children 字段重复或位置错误。", assetPath);
                }

                current.ChildrenSeen = true;
            }

            EnsureOtherFileIdsAreZero(line, null, assetPath);
        }

        /// <summary>除已明确解析的组件列表和 m_GameObject 外，仅允许 fileID: 0。</summary>
        private static void EnsureOtherFileIdsAreZero(string line, string ignoredPrefix, string assetPath)
        {
            string candidate = line;
            if (ignoredPrefix != null && candidate.StartsWith(ignoredPrefix, StringComparison.Ordinal))
            {
                candidate = candidate.Substring(ignoredPrefix.Length);
            }

            MatchCollection matches = s_fileId.Matches(candidate);
            for (int index = 0; index < matches.Count; index++)
            {
                if (!string.Equals(matches[index].Groups[1].Value, "0", StringComparison.Ordinal))
                {
                    throw PrefabRootPatchDiskGuard.Invalid(
                        "Prefab 含有未允许的非零对象引用：" + line,
                        assetPath);
                }
            }
        }

        private static string ParseFileId(string line, string prefix, string assetPath)
        {
            const string suffix = "}";
            if (!line.StartsWith(prefix, StringComparison.Ordinal) ||
                !line.EndsWith(suffix, StringComparison.Ordinal) ||
                line.Length <= prefix.Length + suffix.Length)
            {
                throw PrefabRootPatchDiskGuard.Invalid("对象引用不是规范格式。", assetPath);
            }

            string digits = line.Substring(prefix.Length, line.Length - prefix.Length - suffix.Length);
            if (!PrefabPatchInputValidation.IsCanonicalNonZeroLocalFileId(digits))
            {
                throw PrefabRootPatchDiskGuard.Invalid("对象引用的本地 ID 非规范。", assetPath);
            }

            return digits;
        }

        private static void EnsureTwoDocumentRelationships(
            DocumentInfo root,
            DocumentInfo transform,
            string assetPath)
        {
            EnsureRootAndTransformRelationships(root, transform, assetPath);
            if (!root.HasComponentHeader || root.ComponentRefs.Count != 1)
            {
                throw PrefabRootPatchDiskGuard.Invalid("根 GameObject 必须恰有一个 Transform 组件槽位。", assetPath);
            }

            if (!string.Equals(root.ComponentRefs[0].Anchor, transform.Anchor, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid("根组件槽位没有唯一引用该 Transform。", assetPath);
            }
        }

        private static void EnsureRootAndTransformRelationships(
            DocumentInfo root,
            DocumentInfo transform,
            string assetPath)
        {
            if (!root.HasComponentHeader || root.ComponentRefs.Count == 0 ||
                !string.Equals(root.ComponentRefs[0].Anchor, transform.Anchor, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid("根组件列表没有首先引用该 Transform。", assetPath);
            }

            if (!string.Equals(transform.GameObjectRef, root.Anchor, StringComparison.Ordinal) ||
                !transform.FatherSeen ||
                !transform.ChildrenSeen)
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "Transform 的归属、父级或子节点关系不符合无子节点根形态。",
                    assetPath);
            }
        }

        private static void EnsureSavedRelationships(
            DocumentInfo root,
            DocumentInfo transform,
            DocumentInfo collider,
            Layout layout,
            string assetPath)
        {
            EnsureRootAndTransformRelationships(root, transform, assetPath);
            if (!root.HasComponentHeader || root.ComponentRefs.Count != 2)
            {
                throw PrefabRootPatchDiskGuard.Invalid("写后根 GameObject 必须恰有两个组件槽位。", assetPath);
            }

            ComponentReference newReference = root.ComponentRefs[1];
            if (!string.Equals(newReference.Anchor, collider.Anchor, StringComparison.Ordinal) ||
                !string.Equals(collider.GameObjectRef, root.Anchor, StringComparison.Ordinal))
            {
                throw PrefabRootPatchDiskGuard.Invalid(
                    "新 BoxCollider 的根槽位引用与 m_GameObject 反向所有权不一致。",
                    assetPath);
            }

            int matchingReferences = 0;
            for (int index = 0; index < root.ComponentRefs.Count; index++)
            {
                if (string.Equals(root.ComponentRefs[index].Anchor, collider.Anchor, StringComparison.Ordinal))
                {
                    matchingReferences++;
                }
            }

            if (matchingReferences != 1)
            {
                throw PrefabRootPatchDiskGuard.Invalid("根组件列表没有唯一新增 BoxCollider 引用。", assetPath);
            }

            EnsureExactDefaultBoxCollider(collider, root.Anchor, assetPath);

            if (collider.DocumentStart <= transform.DocumentStart)
            {
                throw PrefabRootPatchDiskGuard.Invalid("BoxCollider 文档不是写在文件末尾的新增文档。", assetPath);
            }

            DocumentInfo lastDocument = layout.Documents[layout.Documents.Count - 1];
            if (lastDocument != collider)
            {
                throw PrefabRootPatchDiskGuard.Invalid("BoxCollider 不是最后一个文档。", assetPath);
            }
        }

        /// <summary>
        /// 固定 Unity 6000.6.0f1 的默认 BoxCollider 字段顺序与值。该严格列表拒绝自定义值、
        /// 外部材质、额外序列化字段，也避免仅凭运行时默认值把不同磁盘内容误认成默认组件。
        /// </summary>
        private static void EnsureExactDefaultBoxCollider(
            DocumentInfo collider,
            string rootAnchor,
            string assetPath)
        {
            string[] expected =
            {
                "BoxCollider:",
                "  m_ObjectHideFlags: 0",
                "  m_CorrespondingSourceObject: {fileID: 0}",
                "  m_PrefabInstance: {fileID: 0}",
                "  m_PrefabAsset: {fileID: 0}",
                "  m_GameObject: {fileID: " + rootAnchor + "}",
                "  m_Material: {fileID: 0}",
                "  m_IncludeLayers:",
                "    serializedVersion: 2",
                "    m_Bits: 0",
                "  m_ExcludeLayers:",
                "    serializedVersion: 2",
                "    m_Bits: 0",
                "  m_LayerOverridePriority: 0",
                "  m_IsTrigger: 0",
                "  m_ProvidesContacts: 0",
                "  m_Enabled: 1",
                "  serializedVersion: 3",
                "  m_Size: {x: 1, y: 1, z: 1}",
                "  m_Center: {x: 0, y: 0, z: 0}"
            };

            if (collider.Lines.Count != expected.Length)
            {
                throw PrefabRootPatchDiskGuard.Invalid("BoxCollider 文档不是受限默认字段集合。", assetPath);
            }

            for (int index = 0; index < expected.Length; index++)
            {
                if (!string.Equals(collider.Lines[index], expected[index], StringComparison.Ordinal))
                {
                    throw PrefabRootPatchDiskGuard.Invalid(
                        "BoxCollider 文档不是默认序列化值：" + collider.Lines[index],
                        assetPath);
                }
            }
        }

        /// <summary>
        /// 从写后字节中删除新增槽位行和末尾文档，两个区段均使用原始 UTF-8 字节偏移。
        /// 写后保存校验和删除候选都复用此路径，确保只移除这两个区段。
        /// </summary>
        private static byte[] ReconstructBaseline(
            byte[] savedBytes,
            string text,
            Layout layout,
            string assetPath)
        {
            DocumentInfo root = layout.Documents[0];
            DocumentInfo collider = layout.Collider;
            if (collider == null || root.ComponentRefs.Count != 2)
            {
                throw PrefabRootPatchDiskGuard.Invalid("缺少可重建的根槽位或末尾文档。", assetPath);
            }

            ComponentReference entry = root.ComponentRefs[1];
            int entryStart = ByteOffset(text, entry.LineStart);
            int entryEnd = ByteOffset(text, entry.CursorAfterLine);
            int documentStart = ByteOffset(text, collider.DocumentStart);
            if (entryStart < 0 || entryEnd <= entryStart || documentStart < entryEnd || documentStart > savedBytes.Length)
            {
                throw PrefabRootPatchDiskGuard.Invalid("写后新增区段的字节边界无效。", assetPath);
            }

            int removed = (entryEnd - entryStart) + (savedBytes.Length - documentStart);
            byte[] reconstructed = new byte[savedBytes.Length - removed];
            Array.Copy(savedBytes, 0, reconstructed, 0, entryStart);
            Array.Copy(savedBytes, entryEnd, reconstructed, entryStart, documentStart - entryEnd);
            return reconstructed;
        }

        private static int ByteOffset(string text, int characterIndex)
        {
            return PrefabRootPatchDiskGuard.s_utf8.GetByteCount(text.AsSpan(0, characterIndex));
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left.Length != right.Length)
            {
                return false;
            }

            for (int index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                {
                    return false;
                }
            }

            return true;
        }

        private enum DocumentKind
        {
            GameObject,
            Transform,
            BoxCollider
        }

        private sealed class Layout
        {
            public List<DocumentInfo> Documents { get; } = new List<DocumentInfo>(3);

            public DocumentInfo Collider { get; set; }
        }

        private sealed class ComponentReference
        {
            public string Anchor { get; set; }

            public int LineStart { get; set; }

            public int CursorAfterLine { get; set; }
        }

        private sealed class DocumentInfo
        {
            public DocumentKind Kind { get; set; }

            public string Anchor { get; set; }

            public int DocumentStart { get; set; }

            public List<string> Lines { get; } = new List<string>(24);

            public bool HasComponentHeader { get; set; }

            public bool InComponentBlock { get; set; }

            public List<ComponentReference> ComponentRefs { get; } = new List<ComponentReference>(2);

            public string GameObjectRef { get; set; }

            public bool FatherSeen { get; set; }

            public bool ChildrenSeen { get; set; }
        }
    }

    /// <summary>磁盘守卫返回的只读证据；ComponentLocalFileId 在写前为空。</summary>
    internal sealed class PrefabComponentAddDiskEvidence
    {
        internal PrefabComponentAddDiskEvidence(
            string rootLocalFileId,
            string transformLocalFileId,
            string componentLocalFileId,
            string sha256,
            byte[] bytes)
        {
            RootLocalFileId = rootLocalFileId;
            TransformLocalFileId = transformLocalFileId;
            ComponentLocalFileId = componentLocalFileId;
            Sha256 = sha256;
            Bytes = bytes;
        }

        internal string RootLocalFileId { get; }

        internal string TransformLocalFileId { get; }

        internal string ComponentLocalFileId { get; }

        internal string Sha256 { get; }

        internal byte[] Bytes { get; }
    }
}
