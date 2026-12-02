using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// M11.6 受限组件添加服务：只在已验证的 Unity 6000.6.0f1 上，向普通、非嵌套、
    /// 无子节点且根组件恰为 Transform 的有界文本 Prefab 添加一个默认 BoxCollider。
    /// </summary>
    /// <remarks>
    /// 预览只读取持久导入证据和磁盘字节，不加载临时内容、不添加组件、不保存、不导入。
    /// 真实写入在隔离内容中执行一次 AddComponent 与 SaveAsPrefabAsset；保存开始后任何
    /// 缺失或矛盾证据都收敛为 WriteFailed，不重试、不回滚，也不调用组件删除能力。
    /// </remarks>
    public sealed class PrefabComponentAddService
    {
        private readonly PrefabInspectionPathGuard _pathGuard;

        public PrefabComponentAddService()
        {
            _pathGuard = new PrefabInspectionPathGuard(UnityProjectLayout.ProjectRoot);
        }

        /// <summary>
        /// 核对资产、双重 SHA、导入根/Transform 身份和严格磁盘形态，并按 dryRun 决定是否执行添加。
        /// 输入错误与不支持的资产形态抛 InvalidAsset（应用层映射为 INVALID_ARGUMENT），
        /// 目标缺失抛 AssetNotFound，身份或 SHA 不匹配抛 PreconditionFailed；保存阶段开始后
        /// 无法证明结果时统一抛 WriteFailed。
        /// </summary>
        public PrefabComponentAddResult Add(
            string assetPath,
            string assetGuid,
            string rootLocalFileId,
            string componentKind,
            string expectedSha256,
            string expectedMetaSha256,
            bool dryRun)
        {
            PrefabComponentAddPlatformGuard.EnsureCurrentUnityVersion();
            PrefabComponentAddPlatformGuard.EnsureSupportedComponentKind(componentKind);

            string canonicalAssetGuid = PrefabPatchInputValidation.ValidateAssetGuid(assetGuid, "assetGuid");
            string canonicalRootLocalFileId =
                PrefabPatchInputValidation.ValidateLocalFileId(rootLocalFileId, "rootLocalFileId");
            string canonicalExpectedSha256 =
                PrefabPatchInputValidation.ValidateSha256(expectedSha256, "expectedSha256");
            string canonicalExpectedMetaSha256 =
                PrefabPatchInputValidation.ValidateSha256(expectedMetaSha256, "expectedMetaSha256");

            string normalizedAssetPath;
            string fullPath = _pathGuard.ResolvePrefab(assetPath, out normalizedAssetPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.AssetNotFound,
                    "要添加组件的 Prefab 不存在：" + normalizedAssetPath);
            }

            EnsureTargetAndMetaSha(
                fullPath,
                normalizedAssetPath,
                canonicalExpectedSha256,
                canonicalExpectedMetaSha256);

            ImportedBaselineEvidence imported = ReadImportedBaseline(
                normalizedAssetPath,
                fullPath,
                canonicalAssetGuid,
                canonicalRootLocalFileId,
                canonicalExpectedSha256,
                canonicalExpectedMetaSha256);

            PrefabComponentAddDiskEvidence disk = PrefabComponentAddDiskGuard.EnsureBaseline(
                fullPath,
                normalizedAssetPath,
                canonicalAssetGuid,
                canonicalRootLocalFileId,
                canonicalExpectedSha256);
            EnsureTransformIdentityMatches(
                imported.TransformLocalFileId,
                disk.TransformLocalFileId,
                normalizedAssetPath);

            // 写前导入态证据在磁盘检查后再确认一次，覆盖读取期间的缓存/文件切换。
            ImportedBaselineEvidence confirmed = ReadImportedBaseline(
                normalizedAssetPath,
                fullPath,
                canonicalAssetGuid,
                canonicalRootLocalFileId,
                canonicalExpectedSha256,
                canonicalExpectedMetaSha256);
            EnsureTransformIdentityMatches(
                confirmed.TransformLocalFileId,
                disk.TransformLocalFileId,
                normalizedAssetPath);

            if (dryRun)
            {
                return CreateResult(
                    normalizedAssetPath,
                    canonicalAssetGuid,
                    canonicalRootLocalFileId,
                    disk.TransformLocalFileId,
                    componentKind,
                    canonicalExpectedSha256,
                    canonicalExpectedSha256,
                    canonicalExpectedMetaSha256,
                    true,
                    true,
                    false,
                    false,
                    null);
            }

            return SaveAddedComponent(
                normalizedAssetPath,
                fullPath,
                canonicalAssetGuid,
                canonicalRootLocalFileId,
                disk.TransformLocalFileId,
                componentKind,
                canonicalExpectedSha256,
                canonicalExpectedMetaSha256);
        }

        /// <summary>
        /// 在隔离内容中只添加一次默认 BoxCollider 并保存/导入目标资产。
        /// LoadPrefabContents 前和真正 SaveAs 前重复全部身份、SHA 与形态前置条件；
        /// WritePhaseStarted 之后的所有异常都转成 WriteFailed，避免返回可被误解的部分成功。
        /// </summary>
        private PrefabComponentAddResult SaveAddedComponent(
            string assetPath,
            string fullPath,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
            string expectedTransformLocalFileId,
            string componentKind,
            string previousSha256,
            string expectedMetaSha256)
        {
            GameObject prefabContents = null;
            UnityCoreException failure = null;
            bool writePhaseStarted = false;
            byte[] previousBytes = null;

            try
            {
                PrefabComponentAddDiskGuard.EnsureBaseline(
                    fullPath,
                    assetPath,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    previousSha256);
                ReadImportedBaseline(
                    assetPath,
                    fullPath,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    previousSha256,
                    expectedMetaSha256);

                try
                {
                    prefabContents = PrefabUtility.LoadPrefabContents(assetPath);
                }
                catch (Exception exception)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidAsset,
                        "无法隔离加载 Prefab 内容以添加组件：" + assetPath,
                        exception);
                }

                if (prefabContents == null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidAsset,
                        "Prefab 隔离加载没有返回根对象：" + assetPath);
                }

                Transform loadedTransform =
                    PrefabComponentAddShapeGuard.EnsureSupportedLoadedContents(prefabContents, assetPath);
                PrefabTemporaryIdentity.EnsureLoadedRootIdentity(
                    prefabContents,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    assetPath);
                PrefabTemporaryIdentity.EnsureLoadedComponentIdentity(
                    loadedTransform,
                    expectedAssetGuid,
                    expectedTransformLocalFileId,
                    assetPath);

                // 加载隔离内容后再核对导入态和磁盘，防止加载期间文件被外部替换。
                ReadImportedBaseline(
                    assetPath,
                    fullPath,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    previousSha256,
                    expectedMetaSha256);
                PrefabComponentAddDiskEvidence finalDisk = PrefabComponentAddDiskGuard.EnsureBaseline(
                    fullPath,
                    assetPath,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    previousSha256);
                EnsureTransformIdentityMatches(
                    expectedTransformLocalFileId,
                    finalDisk.TransformLocalFileId,
                    assetPath);

                // 这份字节来自真正写盘前的最后一次独立磁盘读取，必须原样传到保存后重建校验。
                // 保存后再读文件只能证明写后内容，不能反过来充当写前基线。
                previousBytes = finalDisk.Bytes;
                writePhaseStarted = true;
                BoxCollider addedCollider;
                try
                {
                    addedCollider = prefabContents.AddComponent<BoxCollider>();
                }
                catch (Exception exception)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "在隔离 Prefab 根添加 BoxCollider 失败：" + assetPath,
                        exception);
                }

                if (addedCollider == null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "AddComponent<BoxCollider> 未返回组件：" + assetPath);
                }

                EnsureDefaultBoxCollider(addedCollider, UnityCoreErrorCode.WriteFailed, assetPath);

                BoxCollider loadedCollider =
                    PrefabRootBoxColliderShapeGuard.EnsureSupportedLoadedContents(prefabContents, assetPath);
                if (!ReferenceEquals(addedCollider, loadedCollider)
                    || prefabContents.GetComponents<BoxCollider>().Length != 1)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "隔离内容没有唯一的本次新增 BoxCollider：" + assetPath);
                }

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
                        "保存新增 BoxCollider 到 Prefab 失败：" + assetPath,
                        exception);
                }
            }
            catch (UnityCoreException exception)
            {
                failure = writePhaseStarted ? AsWriteFailed(exception, assetPath) : exception;
            }
            catch (Exception exception)
            {
                failure = new UnityCoreException(
                    writePhaseStarted ? UnityCoreErrorCode.WriteFailed : UnityCoreErrorCode.InvalidAsset,
                    writePhaseStarted
                        ? "Prefab 组件添加写入阶段中断：" + assetPath
                        : "Prefab 组件添加在写入前中断：" + assetPath,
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
                            "Prefab 写入流程结束后无法可靠卸载隔离内容：" + assetPath,
                            exception);
                    }
                }
            }

            if (failure != null)
            {
                throw failure;
            }

            // 保存已经发生；缺失写前字节时不能再读盘反推基线，只能明确报告结果不确定。
            if (previousBytes == null || previousBytes.Length == 0)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已进入保存流程，但没有保留写前磁盘字节，无法证明可逆性：" + assetPath);
            }

            try
            {
                // 只导入目标资产，避免把无关脏资产一并提交。
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但目标资产同步导入失败：" + assetPath,
                    exception);
            }

            return VerifySavedComponent(
                assetPath,
                fullPath,
                expectedAssetGuid,
                expectedRootLocalFileId,
                expectedTransformLocalFileId,
                componentKind,
                previousSha256,
                expectedMetaSha256,
                previousBytes);
        }

        /// <summary>
        /// 同步导入后以持久根、Transform、唯一新 BoxCollider 的 AssetDatabase ID 与磁盘
        /// !u!65 锚互证。磁盘守卫必须能由写后字节逐字节重建写前文件，且 meta SHA 完全不变。
        /// 该方法内任何失败都已属于保存后验证，统一输出 WriteFailed。
        /// </summary>
        private static PrefabComponentAddResult VerifySavedComponent(
            string assetPath,
            string fullPath,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
            string expectedTransformLocalFileId,
            string componentKind,
            string previousSha256,
            string expectedMetaSha256,
            byte[] previousBytes)
        {
            try
            {
                GameObject readBackRoot = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                if (readBackRoot == null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Prefab 已保存，但同步导入后无法加载根对象：" + assetPath);
                }

                if (!PrefabImportedRootIdentity.TryRead(
                        readBackRoot,
                        assetPath,
                        out string observedAssetGuid,
                        out string observedRootLocalFileId)
                    || !string.Equals(observedAssetGuid, expectedAssetGuid, StringComparison.Ordinal)
                    || !string.Equals(observedRootLocalFileId, expectedRootLocalFileId, StringComparison.Ordinal))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Prefab 已保存，但回读导入根标识与写入前不一致：" + assetPath);
                }

                // 写后形态是 Transform + BoxCollider，不能复用只接受 Transform 的写前守卫。
                // 先由 M11.5 严格形态守卫证明根、组件槽位和导入持久性，再分别核对两个身份。
                BoxCollider readBackCollider =
                    PrefabRootBoxColliderShapeGuard.EnsureSupported(readBackRoot, assetPath);
                Transform readBackTransform = readBackRoot.transform;
                if (!PrefabImportedComponentIdentity.TryRead(
                        readBackTransform,
                        assetPath,
                        out string transformGuid,
                        out string observedTransformLocalFileId)
                    || !string.Equals(transformGuid, expectedAssetGuid, StringComparison.Ordinal)
                    || !string.Equals(
                        observedTransformLocalFileId,
                        expectedTransformLocalFileId,
                        StringComparison.Ordinal))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Prefab 已保存，但回读 Transform 持久标识与写入前不一致：" + assetPath);
                }

                if (!PrefabImportedComponentIdentity.TryRead(
                        readBackCollider,
                        assetPath,
                        out string componentGuid,
                        out string observedComponentLocalFileId)
                    || !string.Equals(componentGuid, expectedAssetGuid, StringComparison.Ordinal)
                    || !PrefabPatchInputValidation.IsCanonicalNonZeroLocalFileId(
                        observedComponentLocalFileId))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Prefab 已保存，但无法读取唯一新 BoxCollider 的同资产持久标识：" + assetPath);
                }

                if (string.Equals(observedComponentLocalFileId, expectedRootLocalFileId, StringComparison.Ordinal) ||
                    string.Equals(observedComponentLocalFileId, expectedTransformLocalFileId, StringComparison.Ordinal))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Prefab 已保存，但新 BoxCollider 的本地 ID 与基线锚重复：" + assetPath);
                }

                EnsureDefaultBoxCollider(readBackCollider, UnityCoreErrorCode.WriteFailed, assetPath);

                PrefabComponentAddDiskEvidence disk = PrefabComponentAddDiskGuard.EnsureSavedAndReconstruct(
                    fullPath,
                    assetPath,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    expectedTransformLocalFileId,
                    previousSha256,
                    previousBytes);
                if (!string.Equals(
                        disk.ComponentLocalFileId,
                        observedComponentLocalFileId,
                        StringComparison.Ordinal))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Prefab 已保存，但磁盘 !u!65 锚与 AssetDatabase 组件 ID 不一致：" + assetPath);
                }

                string observedMetaSha256 = ComputeShaForWrite(
                    fullPath + ".meta",
                    assetPath + ".meta");
                if (!string.Equals(
                        observedMetaSha256,
                        expectedMetaSha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Prefab 已保存，但 .meta 的 SHA-256 发生了变化：" + assetPath);
                }

                if (string.Equals(disk.Sha256, previousSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Prefab 已保存，但新文件 SHA-256 与写前相同：" + assetPath);
                }

                return CreateResult(
                    assetPath,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    expectedTransformLocalFileId,
                    componentKind,
                    previousSha256,
                    disk.Sha256,
                    observedMetaSha256,
                    true,
                    false,
                    true,
                    true,
                    observedComponentLocalFileId);
            }
            catch (UnityCoreException exception)
            {
                throw AsWriteFailed(exception, assetPath);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但组件添加结果无法验证：" + assetPath,
                    exception);
            }
        }

        /// <summary>读取持久导入的 Transform-only 基线，并核对根/Transform 的同资产持久身份。</summary>
        private static ImportedBaselineEvidence ReadImportedBaseline(
            string assetPath,
            string fullPath,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
            string expectedSha256,
            string expectedMetaSha256)
        {
            EnsureTargetAndMetaSha(fullPath, assetPath, expectedSha256, expectedMetaSha256);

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

            if (!PrefabImportedRootIdentity.TryRead(
                    importedRoot,
                    assetPath,
                    out string observedAssetGuid,
                    out string observedRootLocalFileId)
                || !string.Equals(observedAssetGuid, expectedAssetGuid, StringComparison.Ordinal)
                || !string.Equals(
                    observedRootLocalFileId,
                    expectedRootLocalFileId,
                    StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 导入根标识已变化，拒绝添加。期望 " + expectedAssetGuid + "/" +
                    expectedRootLocalFileId + "。路径：" + assetPath);
            }

            Transform transform = PrefabComponentAddShapeGuard.EnsureSupportedImported(importedRoot, assetPath);
            if (!PrefabImportedComponentIdentity.TryRead(
                    transform,
                    assetPath,
                    out string transformGuid,
                    out string transformLocalFileId)
                || !string.Equals(transformGuid, expectedAssetGuid, StringComparison.Ordinal)
                || !PrefabPatchInputValidation.IsCanonicalNonZeroLocalFileId(transformLocalFileId))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 根 Transform 没有可用的同资产持久标识：" + assetPath);
            }

            EnsureTargetAndMetaSha(fullPath, assetPath, expectedSha256, expectedMetaSha256);
            return new ImportedBaselineEvidence(transformLocalFileId);
        }

        /// <summary>保存前目标与 .meta 必须同时保持调用方观测值；任一变化都属前置条件失败。</summary>
        private static void EnsureTargetAndMetaSha(
            string fullPath,
            string assetPath,
            string expectedSha256,
            string expectedMetaSha256)
        {
            string actualSha256 = ComputeShaForPrecondition(fullPath, assetPath);
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 哈希已变化，拒绝添加。期望 " + expectedSha256 +
                    "，实际 " + actualSha256 + "。路径：" + assetPath);
            }

            string metaPath = fullPath + ".meta";
            if (!File.Exists(metaPath))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.AssetNotFound,
                    "Prefab 的 .meta 不存在：" + assetPath + ".meta");
            }

            string actualMetaSha256 = ComputeShaForPrecondition(metaPath, assetPath + ".meta");
            if (!string.Equals(actualMetaSha256, expectedMetaSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab .meta 哈希已变化，拒绝添加。期望 " + expectedMetaSha256 +
                    "，实际 " + actualMetaSha256 + "。路径：" + assetPath);
            }
        }

        private static void EnsureTransformIdentityMatches(
            string expectedTransformLocalFileId,
            string observedTransformLocalFileId,
            string assetPath)
        {
            if (!string.Equals(
                    expectedTransformLocalFileId,
                    observedTransformLocalFileId,
                    StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 根 Transform 的导入态与磁盘 anchor 不一致。期望 " +
                    expectedTransformLocalFileId + "，实际 " + observedTransformLocalFileId +
                    "。路径：" + assetPath);
            }
        }

        /// <summary>默认状态同时核对运行时值；磁盘文档由 DiskGuard 独立做字段级严格检查。</summary>
        private static void EnsureDefaultBoxCollider(
            BoxCollider collider,
            UnityCoreErrorCode errorCode,
            string assetPath)
        {
            if (collider == null || !collider.enabled || collider.isTrigger ||
                collider.center != Vector3.zero || collider.size != Vector3.one ||
                collider.sharedMaterial != null)
            {
                throw new UnityCoreException(
                    errorCode,
                    "BoxCollider 不是首版要求的默认状态（enabled、非 Trigger、零 center、单位 size、无材质）：" +
                    assetPath);
            }
        }

        private static string ComputeShaForPrecondition(string fullPath, string label)
        {
            try
            {
                return AssetFileFingerprint.ComputeSha256(fullPath);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "无法读取文件指纹：" + label,
                    exception);
            }
        }

        private static string ComputeShaForWrite(string fullPath, string label)
        {
            try
            {
                return AssetFileFingerprint.ComputeSha256(fullPath);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但无法读取写后文件指纹：" + label,
                    exception);
            }
        }

        private static UnityCoreException AsWriteFailed(UnityCoreException exception, string assetPath)
        {
            if (exception.Code == UnityCoreErrorCode.WriteFailed)
            {
                return exception;
            }

            return new UnityCoreException(
                UnityCoreErrorCode.WriteFailed,
                "Prefab 已进入或完成保存流程，结果无法证明：" +
                exception.Message + " 路径：" + assetPath,
                exception);
        }

        private static PrefabComponentAddResult CreateResult(
            string assetPath,
            string assetGuid,
            string rootLocalFileId,
            string transformLocalFileId,
            string componentKind,
            string previousSha256,
            string newSha256,
            string metaSha256,
            bool wouldChange,
            bool dryRun,
            bool saved,
            bool verified,
            string componentLocalFileId)
        {
            return new PrefabComponentAddResult
            {
                AssetPath = assetPath,
                AssetGuid = assetGuid,
                RootLocalFileId = rootLocalFileId,
                TransformLocalFileId = transformLocalFileId,
                ComponentKind = componentKind,
                PreviousSha256 = previousSha256,
                NewSha256 = newSha256,
                MetaSha256 = metaSha256,
                WouldChange = wouldChange,
                DryRun = dryRun,
                Saved = saved,
                Verified = verified,
                ComponentLocalFileId = componentLocalFileId
            };
        }

        /// <summary>写前持久导入基线的唯一关键身份；磁盘 Transform anchor 另行交叉核对。</summary>
        private sealed class ImportedBaselineEvidence
        {
            internal ImportedBaselineEvidence(string transformLocalFileId)
            {
                TransformLocalFileId = transformLocalFileId;
            }

            internal string TransformLocalFileId { get; }
        }
    }
}
