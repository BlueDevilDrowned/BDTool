using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 在单资产、导入根/组件持久标识、旧 isTrigger 和文件 SHA 同时匹配时，
    /// 修改普通 Prefab 根上唯一 BoxCollider 的 isTrigger。
    /// 服务只改隔离加载内容中的该组件；预览和已满足请求保持纯读取，
    /// 不加载临时内容、不保存、不导入、不创建 Undo。
    /// </summary>
    public sealed class PrefabComponentModifyService
    {
        private readonly PrefabInspectionPathGuard _pathGuard;

        public PrefabComponentModifyService()
        {
            _pathGuard = new PrefabInspectionPathGuard(UnityProjectLayout.ProjectRoot);
        }

        /// <summary>
        /// 核对调用方提供的资产、根/组件标识、旧 isTrigger 和 SHA，并按需保存一次受限修改。
        /// 输入错误、文件不存在以及可证明未写入的前置条件失败分别收敛为 InvalidArgument、
        /// AssetNotFound 和 PreconditionFailed；保存流程开始后无法证明结果统一抛出 WriteFailed。
        /// 预览与 no-op 返回原 SHA 和原值，saved/verified 均为 false。
        /// </summary>
        public PrefabComponentModifyResult Modify(
            string assetPath,
            string assetGuid,
            string rootLocalFileId,
            string componentLocalFileId,
            string expectedSha256,
            bool expectedIsTrigger,
            bool desiredIsTrigger,
            bool dryRun)
        {
            string canonicalAssetGuid = PrefabPatchInputValidation.ValidateAssetGuid(assetGuid, "assetGuid");
            string canonicalRootLocalFileId =
                PrefabPatchInputValidation.ValidateLocalFileId(rootLocalFileId, "rootLocalFileId");
            string canonicalComponentLocalFileId =
                PrefabPatchInputValidation.ValidateLocalFileId(componentLocalFileId, "componentLocalFileId");
            string canonicalExpectedSha256 =
                PrefabPatchInputValidation.ValidateSha256(expectedSha256, "expectedSha256");

            if (string.Equals(canonicalRootLocalFileId, canonicalComponentLocalFileId, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "componentLocalFileId 不得等于 rootLocalFileId。");
            }

            string normalizedAssetPath;
            string fullPath = _pathGuard.ResolvePrefab(assetPath, out normalizedAssetPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.AssetNotFound,
                    "要修改的 Prefab 不存在：" + normalizedAssetPath);
            }

            string previousSha256 = ComputeSha256ForPrecondition(fullPath, normalizedAssetPath);
            if (!string.Equals(previousSha256, canonicalExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 哈希已变化，拒绝修改。期望 " + canonicalExpectedSha256 +
                    "，实际 " + previousSha256 + "。路径：" + normalizedAssetPath);
            }

            ImportedEvidence initialEvidence = ReadImportedEvidence(
                normalizedAssetPath,
                fullPath,
                previousSha256,
                canonicalAssetGuid,
                canonicalRootLocalFileId,
                canonicalComponentLocalFileId,
                expectedIsTrigger);

            // 导入态对象可能滞后于磁盘（Unity 6.6 探针：磁盘结构变化后 LoadAssetAtPath 仍持旧节点）。
            // 在任何 LoadPrefabContents 之前，用磁盘规范文本兜住脚本、嵌套、旧值、meta GUID 与 delta SHA。
            PrefabRootBoxColliderDiskGuard.EnsureSupported(
                fullPath,
                normalizedAssetPath,
                canonicalAssetGuid,
                canonicalRootLocalFileId,
                canonicalComponentLocalFileId,
                expectedIsTrigger,
                previousSha256);

            bool wouldChange = initialEvidence.IsTrigger != desiredIsTrigger;
            if (dryRun || !wouldChange)
            {
                // 预览和 no-op 只再次确认同一文件与导入证据，不借助临时加载态模拟写入。
                ReadImportedEvidence(
                    normalizedAssetPath,
                    fullPath,
                    previousSha256,
                    canonicalAssetGuid,
                    canonicalRootLocalFileId,
                    canonicalComponentLocalFileId,
                    expectedIsTrigger);

                return CreateResult(
                    normalizedAssetPath,
                    canonicalAssetGuid,
                    canonicalRootLocalFileId,
                    canonicalComponentLocalFileId,
                    previousSha256,
                    previousSha256,
                    initialEvidence.IsTrigger,
                    desiredIsTrigger,
                    initialEvidence.IsTrigger,
                    wouldChange,
                    dryRun,
                    false,
                    false);
            }

            return SaveChangedComponent(
                normalizedAssetPath,
                fullPath,
                canonicalAssetGuid,
                canonicalRootLocalFileId,
                canonicalComponentLocalFileId,
                previousSha256,
                initialEvidence.IsTrigger,
                desiredIsTrigger);
        }

        /// <summary>
        /// 在隔离内容中只改根 BoxCollider.isTrigger，并只保存、同步导入目标资产。
        /// 保存前再次核对导入根/组件标识、旧值与文件 SHA；保存后必须回读到同一标识、
        /// 实际目标值和新文件指纹，否则抛出 WriteFailed，避免把不确定结果报告成成功。
        /// </summary>
        private static PrefabComponentModifyResult SaveChangedComponent(
            string assetPath,
            string fullPath,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
            string expectedComponentLocalFileId,
            string previousSha256,
            bool previousIsTrigger,
            bool desiredIsTrigger)
        {
            GameObject prefabContents = null;
            UnityCoreException failure = null;
            string expectedDeltaSha256 = null;

            try
            {
                // LoadPrefabContents 紧前再验一次磁盘：仍是不规范文本、脚本、嵌套或旧值变化时，
                // 这份隔离内容不可作为写入依据，必须在任何加载前拒绝。
                PrefabRootBoxColliderDiskGuard.EnsureSupported(
                    fullPath,
                    assetPath,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    expectedComponentLocalFileId,
                    previousIsTrigger,
                    previousSha256);

                try
                {
                    prefabContents = PrefabUtility.LoadPrefabContents(assetPath);
                }
                catch (Exception exception)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidAsset,
                        "无法隔离加载 Prefab 内容以修改组件：" + assetPath,
                        exception);
                }

                if (prefabContents == null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidAsset,
                        "Prefab 隔离加载没有返回根对象：" + assetPath);
                }

                // 加载态只做无回调的形态扫描；persistent/dirty 属于导入态，已在前一阶段核对。
                BoxCollider loadedCollider =
                    PrefabRootBoxColliderShapeGuard.EnsureSupportedLoadedContents(prefabContents, assetPath);

                // 临时根/组件的 GlobalObjectId 只作为额外同一性校验：
                // 要求 GUID 与本地 ID 等于导入态持久标识，用于识破磁盘旧 anchor 错位；类型号不参与比较。
                PrefabTemporaryIdentity.EnsureLoadedRootIdentity(
                    prefabContents,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    assetPath);
                PrefabTemporaryIdentity.EnsureLoadedComponentIdentity(
                    loadedCollider,
                    expectedAssetGuid,
                    expectedComponentLocalFileId,
                    assetPath);

                // LoadPrefabContents 后再核对一次导入态证据，防止加载期间目标被外部改写或切换。
                ImportedEvidence beforeMutation = ReadImportedEvidence(
                    assetPath,
                    fullPath,
                    previousSha256,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    expectedComponentLocalFileId,
                    previousIsTrigger);

                if (loadedCollider.isTrigger != previousIsTrigger)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.PreconditionFailed,
                        "隔离内容 BoxCollider.isTrigger 与导入态旧值不一致，拒绝修改：" + assetPath);
                }

                try
                {
                    loadedCollider.isTrigger = desiredIsTrigger;
                }
                catch (Exception exception)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "设置隔离 Prefab BoxCollider.isTrigger 失败：" + assetPath,
                        exception);
                }

                if (loadedCollider.isTrigger != desiredIsTrigger)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "隔离 Prefab BoxCollider.isTrigger 未达到目标值：" + assetPath);
                }

                // 在真正保存前最后核对磁盘与导入态。此前的组件赋值只作用于隔离内容。
                EnsureFileHashMatches(fullPath, previousSha256, assetPath);
                ReadImportedEvidence(
                    assetPath,
                    fullPath,
                    previousSha256,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    expectedComponentLocalFileId,
                    previousIsTrigger);

                // SaveAs 紧前的最终磁盘校验，其返回值表示“只翻转 m_IsTrigger”时的预期新 SHA。
                expectedDeltaSha256 = PrefabRootBoxColliderDiskGuard.EnsureSupported(
                    fullPath,
                    assetPath,
                    expectedAssetGuid,
                    expectedRootLocalFileId,
                    expectedComponentLocalFileId,
                    previousIsTrigger,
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
                        "保存 Prefab 组件 isTrigger 失败：" + assetPath,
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
                    "Prefab 组件修改执行中断：" + assetPath,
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

            return VerifySavedComponent(
                assetPath,
                fullPath,
                expectedAssetGuid,
                expectedRootLocalFileId,
                expectedComponentLocalFileId,
                previousSha256,
                previousIsTrigger,
                desiredIsTrigger,
                expectedDeltaSha256);
        }

        /// <summary>
        /// 保存后强制同步导入并回读同一导入根和同一组件。任何缺失证据都表示结果不可证明，
        /// 因而使用 WriteFailed；新 SHA 还必须精确等于单字节 m_IsTrigger delta 的预计算值，
        /// 否则同样 WriteFailed，不会返回 saved=true/verified=true。
        /// </summary>
        private static PrefabComponentModifyResult VerifySavedComponent(
            string assetPath,
            string fullPath,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
            string expectedComponentLocalFileId,
            string previousSha256,
            bool previousIsTrigger,
            bool desiredIsTrigger,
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

            try
            {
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
            }
            catch (UnityCoreException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但无法读取回读根标识：" + assetPath,
                    exception);
            }

            if (!PrefabRootBoxColliderShapeGuard.TryMatchImportedRootShape(
                    readBackRoot,
                    assetPath,
                    out BoxCollider readBackCollider))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但回读根不再符合 Transform + BoxCollider 形态：" + assetPath);
            }

            bool componentIdentityRead;
            string observedComponentGuid;
            string observedComponentLocalFileId;
            try
            {
                componentIdentityRead = PrefabImportedComponentIdentity.TryRead(
                    readBackCollider,
                    assetPath,
                    out observedComponentGuid,
                    out observedComponentLocalFileId);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但无法读取回读组件标识：" + assetPath,
                    exception);
            }

            if (!componentIdentityRead
                || !string.Equals(observedComponentGuid, expectedAssetGuid, StringComparison.Ordinal)
                || !string.Equals(observedComponentLocalFileId, expectedComponentLocalFileId, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但回读 BoxCollider 标识与写入前不一致：" + assetPath);
            }

            if (readBackCollider.isTrigger != desiredIsTrigger)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但回读 isTrigger=" +
                    PrefabPatchInputValidation.FormatBool(readBackCollider.isTrigger) +
                    "，期望=" + PrefabPatchInputValidation.FormatBool(desiredIsTrigger) +
                    "。路径：" + assetPath);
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

            if (!PrefabPatchInputValidation.IsSha256Hex(expectedDeltaSha256)
                || !PrefabPatchInputValidation.IsSha256Hex(newSha256)
                || string.Equals(newSha256, previousSha256, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(newSha256, expectedDeltaSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Prefab 已保存，但文件 SHA-256 不等于预期的 BoxCollider.isTrigger 单字节 delta 结果：" +
                    assetPath);
            }

            return CreateResult(
                assetPath,
                expectedAssetGuid,
                expectedRootLocalFileId,
                expectedComponentLocalFileId,
                previousSha256,
                newSha256,
                previousIsTrigger,
                desiredIsTrigger,
                readBackCollider.isTrigger,
                true,
                false,
                true,
                true);
        }

        /// <summary>
        /// 读取已导入的主资产根与根上唯一 BoxCollider，并同时核对路径 GUID、根/组件本地 ID、
        /// 旧 isTrigger 与文件 SHA。该方法只用于尚未进入保存流程的阶段；保存后的证据缺失
        /// 必须走 WriteFailed 路径。
        /// </summary>
        private static ImportedEvidence ReadImportedEvidence(
            string assetPath,
            string fullPath,
            string expectedSha256,
            string expectedAssetGuid,
            string expectedRootLocalFileId,
            string expectedComponentLocalFileId,
            bool expectedIsTrigger)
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
            string observedRootLocalFileId;
            bool rootIdentityRead;
            try
            {
                rootIdentityRead = PrefabImportedRootIdentity.TryRead(
                    importedRoot,
                    assetPath,
                    out observedAssetGuid,
                    out observedRootLocalFileId);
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

            if (!rootIdentityRead
                || !PrefabPatchInputValidation.IsCanonicalLowerAssetGuid(observedAssetGuid)
                || !PrefabPatchInputValidation.IsCanonicalNonZeroLocalFileId(observedRootLocalFileId))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "已导入 Prefab 根没有可用的持久资产标识：" + assetPath);
            }

            if (!string.Equals(observedAssetGuid, expectedAssetGuid, StringComparison.Ordinal)
                || !string.Equals(observedRootLocalFileId, expectedRootLocalFileId, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 导入根标识已变化，拒绝修改。期望 " + expectedAssetGuid + "/" +
                    expectedRootLocalFileId + "，实际 " + observedAssetGuid + "/" +
                    observedRootLocalFileId + "。路径：" + assetPath);
            }

            // 严格形态检查同时覆盖 Stage/脏状态；M11.4 的宽松规则不受影响。
            BoxCollider rootCollider = PrefabRootBoxColliderShapeGuard.EnsureSupported(importedRoot, assetPath);

            string observedComponentGuid;
            string observedComponentLocalFileId;
            bool componentIdentityRead;
            try
            {
                componentIdentityRead = PrefabImportedComponentIdentity.TryRead(
                    rootCollider,
                    assetPath,
                    out observedComponentGuid,
                    out observedComponentLocalFileId);
            }
            catch (UnityCoreException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "无法读取已导入 BoxCollider 标识：" + assetPath,
                    exception);
            }

            if (!componentIdentityRead
                || !string.Equals(observedComponentGuid, observedAssetGuid, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "根 BoxCollider 没有可用的持久同资产标识：" + assetPath);
            }

            if (!string.Equals(
                    observedComponentLocalFileId,
                    expectedComponentLocalFileId,
                    StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 根 BoxCollider 标识已变化，拒绝修改。期望 " +
                    expectedComponentLocalFileId + "，实际 " + observedComponentLocalFileId +
                    "。路径：" + assetPath);
            }

            if (rootCollider.isTrigger != expectedIsTrigger)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "BoxCollider.isTrigger 已变化，拒绝修改。期望 " +
                    PrefabPatchInputValidation.FormatBool(expectedIsTrigger) + "，实际 " +
                    PrefabPatchInputValidation.FormatBool(rootCollider.isTrigger) + "。路径：" + assetPath);
            }

            // 导入读取期间磁盘内容也必须保持同一指纹，避免把旧导入证据用于已变化文件。
            EnsureFileHashMatches(fullPath, expectedSha256, assetPath);

            return new ImportedEvidence
            {
                Root = importedRoot,
                Collider = rootCollider,
                AssetGuid = observedAssetGuid,
                RootLocalFileId = observedRootLocalFileId,
                ComponentLocalFileId = observedComponentLocalFileId,
                IsTrigger = rootCollider.isTrigger
            };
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
                    "Prefab 文件在修改核对期间已变化。期望 " + expectedSha256 +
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

        private static PrefabComponentModifyResult CreateResult(
            string assetPath,
            string assetGuid,
            string rootLocalFileId,
            string componentLocalFileId,
            string previousSha256,
            string newSha256,
            bool previousIsTrigger,
            bool desiredIsTrigger,
            bool observedIsTrigger,
            bool wouldChange,
            bool dryRun,
            bool saved,
            bool verified)
        {
            return new PrefabComponentModifyResult
            {
                AssetPath = assetPath,
                RootIdentity = new PrefabComponentModifyResultIdentity
                {
                    AssetGuid = assetGuid,
                    LocalFileId = rootLocalFileId
                },
                AssetGuid = assetGuid,
                RootLocalFileId = rootLocalFileId,
                ComponentLocalFileId = componentLocalFileId,
                PreviousSha256 = previousSha256,
                NewSha256 = newSha256,
                PreviousIsTrigger = previousIsTrigger,
                DesiredIsTrigger = desiredIsTrigger,
                ObservedIsTrigger = observedIsTrigger,
                WouldChange = wouldChange,
                DryRun = dryRun,
                Saved = saved,
                Verified = verified
            };
        }

        /// <summary>已导入主资产根与唯一 BoxCollider 的本次核对证据；不保存临时加载对象引用。</summary>
        private sealed class ImportedEvidence
        {
            public GameObject Root { get; set; }

            public BoxCollider Collider { get; set; }

            public string AssetGuid { get; set; }

            public string RootLocalFileId { get; set; }

            public string ComponentLocalFileId { get; set; }

            public bool IsTrigger { get; set; }
        }
    }
}
