using System;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 在单资产、已导入根标识、旧值和文件 SHA 同时匹配时，修改普通 Prefab 根对象的 activeSelf。
    /// 服务只改隔离加载内容的根对象；预览和已满足请求保持纯读取，不保存、不导入、不创建 Undo。
    /// </summary>
    public sealed class PrefabRootPatchService
    {
#if UNITY_EDITOR_WIN
        private const StringComparison AssetPathComparison = StringComparison.OrdinalIgnoreCase;
#else
        private const StringComparison AssetPathComparison = StringComparison.Ordinal;
#endif

        private readonly PrefabInspectionPathGuard _pathGuard;

        public PrefabRootPatchService()
        {
            _pathGuard = new PrefabInspectionPathGuard(UnityProjectLayout.ProjectRoot);
        }

        /// <summary>
        /// 核对调用方提供的资产、导入根标识、旧 activeSelf 和 SHA，并按需保存一次受限 patch。
        /// 输入错误、文件不存在以及可明确证明未写入的前置条件失败分别收敛为 InvalidArgument、
        /// AssetNotFound 和 PreconditionFailed；保存流程开始后无法证明结果统一抛出 WriteFailed。
        /// </summary>
        public PrefabRootPatchResult Patch(
            string assetPath,
            string assetGuid,
            string localFileId,
            string expectedSha256,
            bool expectedActiveSelf,
            bool desiredActiveSelf,
            bool dryRun)
        {
            string canonicalExpectedGuid = ValidateExpectedAssetGuid(assetGuid);
            string canonicalExpectedLocalFileId = ValidateExpectedLocalFileId(localFileId);
            string canonicalExpectedSha256 = ValidateExpectedSha256(expectedSha256);

            string normalizedAssetPath;
            string fullPath = _pathGuard.ResolvePrefab(assetPath, out normalizedAssetPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.AssetNotFound,
                    "要 patch 的 Prefab 不存在：" + normalizedAssetPath);
            }

            string previousSha256 = ComputeSha256ForPrecondition(fullPath, normalizedAssetPath);
            if (!string.Equals(previousSha256, canonicalExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 哈希已变化，拒绝 patch。期望 " + canonicalExpectedSha256 +
                    "，实际 " + previousSha256 + "。路径：" + normalizedAssetPath);
            }

            ImportedEvidence initialEvidence = ReadImportedEvidence(
                normalizedAssetPath,
                fullPath,
                previousSha256,
                canonicalExpectedGuid,
                canonicalExpectedLocalFileId,
                expectedActiveSelf);

            // ShapeGuard 只接收已经核实过的导入态主资产根；临时加载态根不能作为持久标识来源。
            PrefabRootPatchShapeGuard.EnsureSupported(initialEvidence.Root, normalizedAssetPath);
            EnsureTargetIsNotBeingEdited(initialEvidence.Root, normalizedAssetPath);

            // 导入态对象可能滞后于磁盘（Unity 6.6 探针：磁盘结构变化后 LoadAssetAtPath 仍持旧节点）。
            // 在任何 LoadPrefabContents 之前，用磁盘规范文本校验兜住脚本、嵌套、旧值、meta GUID 与 delta SHA。
            PrefabRootPatchDiskGuard.EnsureSupported(
                fullPath,
                normalizedAssetPath,
                canonicalExpectedGuid,
                canonicalExpectedLocalFileId,
                expectedActiveSelf,
                previousSha256);

            bool wouldChange = initialEvidence.ActiveSelf != desiredActiveSelf;
            if (dryRun || !wouldChange)
            {
                // 预览和 no-op 只允许再次确认同一文件与导入根证据，不能借助临时加载态模拟写入。
                ReadImportedEvidence(
                    normalizedAssetPath,
                    fullPath,
                    previousSha256,
                    canonicalExpectedGuid,
                    canonicalExpectedLocalFileId,
                    expectedActiveSelf);

                return CreateResult(
                    normalizedAssetPath,
                    canonicalExpectedGuid,
                    canonicalExpectedLocalFileId,
                    previousSha256,
                    previousSha256,
                    initialEvidence.ActiveSelf,
                    desiredActiveSelf,
                    initialEvidence.ActiveSelf,
                    wouldChange,
                    dryRun,
                    false,
                    false);
            }

            return SaveChangedRoot(
                normalizedAssetPath,
                fullPath,
                canonicalExpectedGuid,
                canonicalExpectedLocalFileId,
                previousSha256,
                initialEvidence.ActiveSelf,
                desiredActiveSelf);
        }

        /// <summary>
        /// 在隔离内容中只改根 activeSelf，并只保存、同步导入目标资产。
        /// 保存前再次核对导入根标识、旧值与文件 SHA；保存后必须回读到同一标识、
        /// 实际目标值和新文件指纹，否则抛出 WriteFailed，避免把不确定结果报告成成功。
        /// </summary>
        private static PrefabRootPatchResult SaveChangedRoot(
            string assetPath,
            string fullPath,
            string expectedAssetGuid,
            string expectedLocalFileId,
            string previousSha256,
            bool previousActiveSelf,
            bool desiredActiveSelf)
        {
            GameObject prefabContents = null;
            UnityCoreException failure = null;
            string expectedDeltaSha256 = null;

            try
            {
                // LoadPrefabContents 紧前再验一次磁盘：仍是不规范文本、脚本、嵌套或旧值变化时，
                // 这份隔离内容不可作为写入依据，必须在任何加载前拒绝。
                PrefabRootPatchDiskGuard.EnsureSupported(
                    fullPath,
                    assetPath,
                    expectedAssetGuid,
                    expectedLocalFileId,
                    previousActiveSelf,
                    previousSha256);

                try
                {
                    prefabContents = PrefabUtility.LoadPrefabContents(assetPath);
                }
                catch (Exception exception)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidAsset,
                        "无法隔离加载 Prefab 内容以 patch 根状态：" + assetPath,
                        exception);
                }

                if (prefabContents == null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidAsset,
                        "Prefab 隔离加载没有返回根对象：" + assetPath);
                }

                // 加载态只做无回调的形态扫描；persistent/dirty 属于导入态，已在前一阶段核对。
                PrefabRootPatchShapeGuard.EnsureSupportedLoadedContents(prefabContents, assetPath);

                // 临时加载根的 GlobalObjectId 只作为额外同一性校验：要求 GUID 与本地 ID 等于导入根，
                // 用于识破磁盘旧根 anchor 在外部结构变化后变成子节点的情形；类型号差异不参与比较。
                EnsureLoadedRootIdentity(
                    prefabContents,
                    expectedAssetGuid,
                    expectedLocalFileId,
                    assetPath);

                // LoadPrefabContents 后再核对一次导入态证据，防止加载期间目标被外部改写或切换。
                ImportedEvidence beforeMutation = ReadImportedEvidence(
                    assetPath,
                    fullPath,
                    previousSha256,
                    expectedAssetGuid,
                    expectedLocalFileId,
                    previousActiveSelf);
                EnsureTargetIsNotBeingEdited(beforeMutation.Root, assetPath);

                if (prefabContents.activeSelf != previousActiveSelf)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.PreconditionFailed,
                        "隔离内容根 activeSelf 与导入态旧值不一致，拒绝 patch：" + assetPath);
                }

                try
                {
                    prefabContents.SetActive(desiredActiveSelf);
                }
                catch (Exception exception)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "设置隔离 Prefab 根 activeSelf 失败：" + assetPath,
                        exception);
                }

                if (prefabContents.activeSelf != desiredActiveSelf)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "隔离 Prefab 根 activeSelf 未达到目标值：" + assetPath);
                }

                // 在真正保存前最后核对磁盘与导入态。此前的 SetActive 只作用于隔离内容。
                EnsureFileHashMatches(fullPath, previousSha256, assetPath);
                ReadImportedEvidence(
                    assetPath,
                    fullPath,
                    previousSha256,
                    expectedAssetGuid,
                    expectedLocalFileId,
                    previousActiveSelf);

                // SaveAs 紧前的最终磁盘校验，其返回值表示“只替换根 m_IsActive”时的预期新 SHA。
                expectedDeltaSha256 = PrefabRootPatchDiskGuard.EnsureSupported(
                    fullPath,
                    assetPath,
                    expectedAssetGuid,
                    expectedLocalFileId,
                    previousActiveSelf,
                    previousSha256);

                try
                {
                    GameObject savedRoot = PrefabUtility.SaveAsPrefabAsset(prefabContents, assetPath);
                    if (savedRoot == null)
                    {
                        throw new UnityCoreException(
                            UnityCoreErrorCode.WriteFailed,
                            "SaveAsPrefabAsset 未返回保存后的根对象：" + assetPath);
                    }
                }
                catch (UnityCoreException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "保存 Prefab 根 activeSelf 失败：" + assetPath,
                        exception);
                }
            }
            catch (UnityCoreException exception)
            {
                failure = exception;
            }
            catch (Exception exception)
            {
                // 进入隔离加载和保存流程后，未预期异常不再具有可证明的“无副作用”性质。
                failure = new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 根 patch 执行中断：" + assetPath,
                    exception);
            }
            finally
            {
                if (prefabContents != null)
                {
                    try
                    {
                        PrefabUtility.UnloadPrefabContents(prefabContents);
                    }
                    catch (Exception exception)
                    {
                        failure = new UnityCoreException(
                            UnityCoreErrorCode.WriteFailed,
                            "Prefab 保存流程结束后无法可靠卸载隔离内容：" + assetPath,
                            exception);
                    }
                }
            }

            if (failure != null)
            {
                throw failure;
            }

            try
            {
                // 只导入目标资产，避免全局 SaveAssets 把无关脏资产一并提交。
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但目标资产同步导入失败：" + assetPath,
                    exception);
            }

            return VerifySavedRoot(
                assetPath,
                fullPath,
                expectedAssetGuid,
                expectedLocalFileId,
                previousSha256,
                previousActiveSelf,
                desiredActiveSelf,
                expectedDeltaSha256);
        }

        /// <summary>
        /// 保存后强制同步导入并回读同一个导入根。任何缺失证据都表示结果不可证明，
        /// 因而使用 WriteFailed；回读新 SHA 还必须精确等于预期的根 m_IsActive delta，
        /// 否则同样 WriteFailed，不会返回 saved=true/verified=true。
        /// </summary>
        private static PrefabRootPatchResult VerifySavedRoot(
            string assetPath,
            string fullPath,
            string expectedAssetGuid,
            string expectedLocalFileId,
            string previousSha256,
            bool previousActiveSelf,
            bool desiredActiveSelf,
            string expectedDeltaSha256)
        {
            GameObject readBackRoot;
            try
            {
                readBackRoot = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但无法重新加载导入根：" + assetPath,
                    exception);
            }

            if (readBackRoot == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但同步导入后无法加载根对象：" + assetPath);
            }

            string observedAssetGuid;
            string observedLocalFileId;
            bool identityRead;
            try
            {
                identityRead = PrefabImportedRootIdentity.TryRead(
                    readBackRoot,
                    assetPath,
                    out observedAssetGuid,
                    out observedLocalFileId);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但无法读取回读根标识：" + assetPath,
                    exception);
            }

            if (!identityRead ||
                !IsCanonicalLowerAssetGuid(observedAssetGuid) ||
                !IsCanonicalNonZeroLocalFileId(observedLocalFileId) ||
                !string.Equals(observedAssetGuid, expectedAssetGuid, StringComparison.Ordinal) ||
                !string.Equals(observedLocalFileId, expectedLocalFileId, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但回读导入根标识与写入前不一致：" + assetPath);
            }

            if (readBackRoot.activeSelf != desiredActiveSelf)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但回读根 activeSelf=" + FormatBool(readBackRoot.activeSelf) +
                    "，期望=" + FormatBool(desiredActiveSelf) + "。路径：" + assetPath);
            }

            string newSha256;
            try
            {
                newSha256 = AssetFileFingerprint.ComputeSha256(fullPath);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但无法计算保存后的文件 SHA-256：" + assetPath,
                    exception);
            }

            if (!IsSha256Hex(expectedDeltaSha256) ||
                !IsSha256Hex(newSha256) ||
                string.Equals(newSha256, previousSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(newSha256, expectedDeltaSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但文件 SHA-256 不等于预期的根 m_IsActive delta 结果：" +
                    assetPath);
            }

            return CreateResult(
                assetPath,
                expectedAssetGuid,
                expectedLocalFileId,
                previousSha256,
                newSha256,
                previousActiveSelf,
                desiredActiveSelf,
                readBackRoot.activeSelf,
                true,
                false,
                true,
                true);
        }

        /// <summary>
        /// 读取已导入的主资产根，并同时核对路径 GUID、根本地 ID、旧 activeSelf 与文件 SHA。
        /// 该方法只用于尚未进入保存流程的阶段；保存后的证据缺失必须走 WriteFailed 路径。
        /// </summary>
        private static ImportedEvidence ReadImportedEvidence(
            string assetPath,
            string fullPath,
            string expectedSha256,
            string expectedAssetGuid,
            string expectedLocalFileId,
            bool expectedActiveSelf)
        {
            EnsureFileHashMatches(fullPath, expectedSha256, assetPath);

            GameObject importedRoot;
            try
            {
                importedRoot = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "无法从已导入资产加载 Prefab 根：" + assetPath,
                    exception);
            }

            if (importedRoot == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "Prefab 文件存在，但无法加载已导入根对象：" + assetPath);
            }

            string observedAssetGuid;
            string observedLocalFileId;
            bool identityRead;
            try
            {
                identityRead = PrefabImportedRootIdentity.TryRead(
                    importedRoot,
                    assetPath,
                    out observedAssetGuid,
                    out observedLocalFileId);
            }
            catch (UnityCoreException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "无法读取已导入 Prefab 根标识：" + assetPath,
                    exception);
            }

            if (!identityRead ||
                !IsCanonicalLowerAssetGuid(observedAssetGuid) ||
                !IsCanonicalNonZeroLocalFileId(observedLocalFileId))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "已导入 Prefab 根没有可用的持久资产标识：" + assetPath);
            }

            if (!string.Equals(observedAssetGuid, expectedAssetGuid, StringComparison.Ordinal) ||
                !string.Equals(observedLocalFileId, expectedLocalFileId, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 导入根标识已变化，拒绝 patch。期望 " + expectedAssetGuid + "/" +
                    expectedLocalFileId + "，实际 " + observedAssetGuid + "/" +
                    observedLocalFileId + "。路径：" + assetPath);
            }

            if (importedRoot.activeSelf != expectedActiveSelf)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 根 activeSelf 已变化，拒绝 patch。期望 " +
                    FormatBool(expectedActiveSelf) + "，实际 " +
                    FormatBool(importedRoot.activeSelf) + "。路径：" + assetPath);
            }

            // 导入读取期间磁盘内容也必须保持同一指纹，避免把旧导入证据用于已变化文件。
            EnsureFileHashMatches(fullPath, expectedSha256, assetPath);

            return new ImportedEvidence
            {
                Root = importedRoot,
                AssetGuid = observedAssetGuid,
                LocalFileId = observedLocalFileId,
                ActiveSelf = importedRoot.activeSelf
            };
        }

        /// <summary>拒绝目标 Prefab 当前处于 Prefab Stage，或导入根已被 Editor 标记为脏。</summary>
        private static void EnsureTargetIsNotBeingEdited(GameObject importedRoot, string assetPath)
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && AreSameAssetPath(stage.assetPath, assetPath))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "目标 Prefab 正在 Prefab Stage 中打开，首版拒绝 patch：" + assetPath);
            }

            if (EditorUtility.IsDirty(importedRoot))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "目标 Prefab 导入根存在未保存修改，首版拒绝 patch：" + assetPath);
            }
        }

        /// <summary>只在 Prefab Stage 路径比较中统一分隔符与平台大小写语义。</summary>
        private static bool AreSameAssetPath(string left, string right)
        {
            if (left == null || right == null)
            {
                return false;
            }

            return string.Equals(
                left.Replace('\\', '/'),
                right.Replace('\\', '/'),
                AssetPathComparison);
        }

        /// <summary>
        /// 用隔离加载根的临时 GlobalObjectId 再做一次同一性校验。
        /// Unity 6.6 探针显示临时根的 assetGUID 与 targetObjectId 数值与导入根一致，
        /// 但 GlobalObjectId 类型号不同，因此只比对 GUID 与本地 ID，不参与公开输出。
        /// 磁盘旧根 anchor 在外部结构变化后可能变成子节点，本校验要求加载根仍是该导入根。
        /// </summary>
        private static void EnsureLoadedRootIdentity(
            GameObject loadedRoot,
            string expectedAssetGuid,
            string expectedLocalFileId,
            string assetPath)
        {
            GlobalObjectId globalObjectId = default;
            try
            {
                globalObjectId = GlobalObjectId.GetGlobalObjectIdSlow(loadedRoot);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "无法读取隔离加载根的临时 GlobalObjectId：" + assetPath,
                    exception);
            }

            string loadedAssetGuid = globalObjectId.assetGUID.ToString();
            string loadedLocalFileId =
                unchecked((long)globalObjectId.targetObjectId).ToString(CultureInfo.InvariantCulture);

            if (!IsSameCanonicalAssetGuid(loadedAssetGuid, expectedAssetGuid) ||
                !string.Equals(loadedLocalFileId, expectedLocalFileId, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "隔离加载根的临时标识与期望导入根不一致。期望 " + expectedAssetGuid + "/" +
                    expectedLocalFileId + "，临时标识未通过同一性核对。路径：" + assetPath);
            }
        }

        /// <summary>
        /// 把 GlobalObjectId 的 GUID 文本归一化为 32 位十六进制后与规范 GUID 比较；
        /// 仅用于额外同一性校验，不改变对外契约里的 GUID 形式。
        /// </summary>
        private static bool IsSameCanonicalAssetGuid(string candidate, string canonicalLower32)
        {
            if (candidate == null || canonicalLower32 == null)
            {
                return false;
            }

            string normalized = candidate.Replace("-", string.Empty);
            return normalized.Length == 32 &&
                string.Equals(normalized, canonicalLower32, StringComparison.OrdinalIgnoreCase);
        }

        private static void EnsureFileHashMatches(
            string fullPath,
            string expectedSha256,
            string assetPath)
        {
            string actualSha256 = ComputeSha256ForPrecondition(fullPath, assetPath);
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 文件在 patch 核对期间已变化。期望 " + expectedSha256 +
                    "，实际 " + actualSha256 + "。路径：" + assetPath);
            }
        }

        private static string ComputeSha256ForPrecondition(string fullPath, string assetPath)
        {
            try
            {
                return AssetFileFingerprint.ComputeSha256(fullPath);
            }
            catch (Exception exception)
            {
                // 尚未保存时无法读取目标文件不具备写入证据，按前置条件失败处理。
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "无法读取 Prefab 文件指纹：" + assetPath,
                    exception);
            }
        }

        private static string ValidateExpectedAssetGuid(string assetGuid)
        {
            if (!IsCanonicalLowerAssetGuid(assetGuid))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "assetGuid 必须是 32 位小写十六进制非零 GUID。");
            }

            return assetGuid;
        }

        private static string ValidateExpectedLocalFileId(string localFileId)
        {
            if (!IsCanonicalNonZeroLocalFileId(localFileId))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "localFileId 必须是非零 signed long 的规范十进制字符串。");
            }

            return localFileId;
        }

        private static string ValidateExpectedSha256(string expectedSha256)
        {
            if (!IsSha256Hex(expectedSha256))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "expectedSha256 必须是 64 位十六进制 SHA-256。");
            }

            return expectedSha256.ToLowerInvariant();
        }

        private static bool IsCanonicalLowerAssetGuid(string value)
        {
            if (value == null || value.Length != 32)
            {
                return false;
            }

            bool hasNonZero = false;
            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (!IsLowerHex(character))
                {
                    return false;
                }

                if (character != '0')
                {
                    hasNonZero = true;
                }
            }

            return hasNonZero;
        }

        private static bool IsCanonicalNonZeroLocalFileId(string value)
        {
            long parsed;
            if (value == null ||
                !long.TryParse(
                    value,
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out parsed) ||
                parsed == 0)
            {
                return false;
            }

            return string.Equals(
                value,
                parsed.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        }

        private static bool IsSha256Hex(string value)
        {
            if (value == null || value.Length != 64)
            {
                return false;
            }

            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (!IsLowerHex(character) && !(character >= 'A' && character <= 'F'))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsLowerHex(char character)
        {
            return (character >= '0' && character <= '9') ||
                (character >= 'a' && character <= 'f');
        }

        private static string FormatBool(bool value)
        {
            return value ? "true" : "false";
        }

        private static PrefabRootPatchResult CreateResult(
            string assetPath,
            string assetGuid,
            string localFileId,
            string previousSha256,
            string newSha256,
            bool previousActiveSelf,
            bool desiredActiveSelf,
            bool observedActiveSelf,
            bool wouldChange,
            bool dryRun,
            bool saved,
            bool verified)
        {
            return new PrefabRootPatchResult
            {
                AssetPath = assetPath,
                RootIdentity = new PrefabRootPatchResultIdentity
                {
                    AssetGuid = assetGuid,
                    LocalFileId = localFileId
                },
                PreviousSha256 = previousSha256,
                NewSha256 = newSha256,
                PreviousActiveSelf = previousActiveSelf,
                DesiredActiveSelf = desiredActiveSelf,
                ObservedActiveSelf = observedActiveSelf,
                WouldChange = wouldChange,
                DryRun = dryRun,
                Saved = saved,
                Verified = verified
            };
        }

        /// <summary>已导入主资产根的本次核对证据；不保存临时加载对象的运行时引用。</summary>
        private sealed class ImportedEvidence
        {
            public GameObject Root { get; set; }

            public string AssetGuid { get; set; }

            public string LocalFileId { get; set; }

            public bool ActiveSelf { get; set; }
        }
    }
}
