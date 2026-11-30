using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore.Tests
{
    /// <summary>
    /// 验证已导入普通 Prefab 根 activeSelf patch 的只读预览、no-op、实际保存与 CAS 拒绝。
    /// 测试侧独立读取磁盘 SHA、导入根身份和直接子节点，避免只用服务返回值证明结果。
    /// </summary>
    [TestFixture]
    public sealed class PrefabRootPatchServiceTests
    {
        private const string RootObjectName = "PatchTarget";

        private TestAssetFixture _fixture;
        private PrefabRootPatchService _service;
        private string _assetPath;
        private string _assetGuid;
        private string _localFileId;
        private string _beforeSha256;
        private string[] _beforeChildren;

        [SetUp]
        public void SetUp()
        {
            _fixture = new TestAssetFixture();
            _service = new PrefabRootPatchService();
            _assetPath = _fixture.CreatePrefab("PatchTarget.prefab", RootObjectName, 2);
            ReadRootIdentity(_assetPath, out _assetGuid, out _localFileId);
            _beforeSha256 = TestAssetFixture.ComputeFileSha256(_assetPath);
            _beforeChildren = CaptureDirectChildren(_assetPath);
        }

        [TearDown]
        public void TearDown()
        {
            if (_fixture != null)
            {
                _fixture.Dispose();
            }
        }

        [Test]
        public void Patch_DryRunAndNoOpLeaveFileAndRootStateUnchanged()
        {
            PrefabRootPatchResult preview = _service.Patch(
                _assetPath,
                _assetGuid,
                _localFileId,
                _beforeSha256,
                true,
                false,
                true);

            Assert.That(preview.AssetPath, Is.EqualTo(_assetPath));
            Assert.That(preview.RootIdentity.AssetGuid, Is.EqualTo(_assetGuid));
            Assert.That(preview.RootIdentity.LocalFileId, Is.EqualTo(_localFileId));
            Assert.That(preview.PreviousSha256, Is.EqualTo(_beforeSha256));
            Assert.That(preview.NewSha256, Is.EqualTo(_beforeSha256));
            Assert.That(preview.PreviousActiveSelf, Is.True);
            Assert.That(preview.DesiredActiveSelf, Is.False);
            Assert.That(preview.ObservedActiveSelf, Is.True);
            Assert.That(preview.WouldChange, Is.True);
            Assert.That(preview.DryRun, Is.True);
            Assert.That(preview.Saved, Is.False);
            Assert.That(preview.Verified, Is.False);
            AssertUnchanged(_assetPath, _beforeSha256, true, _beforeChildren);

            PrefabRootPatchResult noOp = _service.Patch(
                _assetPath,
                _assetGuid,
                _localFileId,
                _beforeSha256,
                true,
                true,
                false);

            Assert.That(noOp.PreviousActiveSelf, Is.True);
            Assert.That(noOp.DesiredActiveSelf, Is.True);
            Assert.That(noOp.ObservedActiveSelf, Is.True);
            Assert.That(noOp.WouldChange, Is.False);
            Assert.That(noOp.DryRun, Is.False);
            Assert.That(noOp.Saved, Is.False);
            Assert.That(noOp.Verified, Is.False);
            Assert.That(noOp.PreviousSha256, Is.EqualTo(_beforeSha256));
            Assert.That(noOp.NewSha256, Is.EqualTo(_beforeSha256));
            AssertUnchanged(_assetPath, _beforeSha256, true, _beforeChildren);
        }

        [Test]
        public void Patch_WritesInactiveRootAndPreservesIdentityChildrenAndDiskFingerprint()
        {
            PrefabRootPatchResult result = _service.Patch(
                _assetPath,
                _assetGuid,
                _localFileId,
                _beforeSha256,
                true,
                false,
                false);

            string diskSha256 = TestAssetFixture.ComputeFileSha256(_assetPath);
            ReadRootIdentity(_assetPath, out string readBackGuid, out string readBackLocalFileId);

            Assert.That(result.AssetPath, Is.EqualTo(_assetPath));
            Assert.That(result.DryRun, Is.False);
            Assert.That(result.WouldChange, Is.True);
            Assert.That(result.Saved, Is.True);
            Assert.That(result.Verified, Is.True);
            Assert.That(result.PreviousActiveSelf, Is.True);
            Assert.That(result.DesiredActiveSelf, Is.False);
            Assert.That(result.ObservedActiveSelf, Is.False);
            Assert.That(result.PreviousSha256, Is.EqualTo(_beforeSha256));
            Assert.That(result.NewSha256, Is.Not.EqualTo(_beforeSha256));
            Assert.That(result.NewSha256, Is.EqualTo(diskSha256));
            Assert.That(result.RootIdentity.AssetGuid, Is.EqualTo(_assetGuid));
            Assert.That(result.RootIdentity.LocalFileId, Is.EqualTo(_localFileId));
            Assert.That(readBackGuid, Is.EqualTo(_assetGuid));
            Assert.That(readBackLocalFileId, Is.EqualTo(_localFileId));
            Assert.That(TestAssetFixture.ReadRootActiveSelf(_assetPath), Is.False);
            Assert.That(CaptureDirectChildren(_assetPath), Is.EqualTo(_beforeChildren));
        }

        [Test]
        public void Patch_WrongLocalFileIdIsRejectedWithoutChangingFile()
        {
            string wrongLocalFileId = string.Equals(_localFileId, "1", StringComparison.Ordinal)
                ? "2"
                : "1";

            UnityCoreException exception = Assert.Throws<UnityCoreException>(() => _service.Patch(
                _assetPath,
                _assetGuid,
                wrongLocalFileId,
                _beforeSha256,
                true,
                false,
                false));

            Assert.That(exception.Code, Is.EqualTo(UnityCoreErrorCode.PreconditionFailed));
            AssertUnchanged(_assetPath, _beforeSha256, true, _beforeChildren);
        }

        [Test]
        public void Patch_StaleExpectedActiveSelfIsRejectedWithoutChangingFile()
        {
            UnityCoreException exception = Assert.Throws<UnityCoreException>(() => _service.Patch(
                _assetPath,
                _assetGuid,
                _localFileId,
                _beforeSha256,
                false,
                true,
                false));

            Assert.That(exception.Code, Is.EqualTo(UnityCoreErrorCode.PreconditionFailed));
            AssertUnchanged(_assetPath, _beforeSha256, true, _beforeChildren);
        }

        [Test]
        public void Patch_NestedPrefabInstanceRootIsRejectedWithoutChangingFile()
        {
            string innerAssetPath = _fixture.CreatePrefab("NestedInner.prefab", "NestedInner", 0);
            string outerAssetPath = _fixture.AssetFolderPath + "/NestedOuter.prefab";

            GameObject outerRoot = new GameObject("NestedOuter");
            try
            {
                GameObject innerAsset = AssetDatabase.LoadAssetAtPath<GameObject>(innerAssetPath);
                Assert.That(innerAsset, Is.Not.Null, "无法加载内层测试 Prefab。");

                GameObject nestedInstance = (GameObject)PrefabUtility.InstantiatePrefab(innerAsset);
                nestedInstance.transform.SetParent(outerRoot.transform, false);

                GameObject regularChild = new GameObject("RegularChild");
                regularChild.transform.SetParent(outerRoot.transform, false);

                GameObject savedRoot = PrefabUtility.SaveAsPrefabAsset(outerRoot, outerAssetPath);
                Assert.That(savedRoot, Is.Not.Null, "无法保存含嵌套实例的测试 Prefab。");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(outerRoot);
            }

            AssetDatabase.ImportAsset(outerAssetPath, ImportAssetOptions.ForceSynchronousImport);

            ReadRootIdentity(outerAssetPath, out string assetGuid, out string localFileId);
            string beforeSha256 = TestAssetFixture.ComputeFileSha256(outerAssetPath);
            bool beforeActiveSelf = TestAssetFixture.ReadRootActiveSelf(outerAssetPath);
            string[] beforeChildren = CaptureDirectChildren(outerAssetPath);

            UnityCoreException exception = Assert.Throws<UnityCoreException>(() => _service.Patch(
                outerAssetPath,
                assetGuid,
                localFileId,
                beforeSha256,
                beforeActiveSelf,
                false,
                false));

            Assert.That(exception.Code, Is.EqualTo(UnityCoreErrorCode.InvalidAsset));
            AssertUnchanged(outerAssetPath, beforeSha256, beforeActiveSelf, beforeChildren);
        }

        [Test]
        public void Patch_DiskMonoBehaviourBehindStaleImportCacheIsRejectedWithoutTouchingEditedFile()
        {
            string fullPath = TestAssetFixture.ToAbsolutePath(_assetPath);
            byte[] originalBytes = File.ReadAllBytes(fullPath);
            bool autoRefreshDisabled = false;

            try
            {
                // 先禁止自动刷新再改盘，确保导入缓存仍是 SetUp 中创建的普通 Prefab。
                AssetDatabase.DisallowAutoRefresh();
                autoRefreshDisabled = true;

                string syntheticDocument = CreateSyntheticMonoBehaviourDocument(
                    fullPath,
                    _localFileId);
                File.AppendAllText(fullPath, syntheticDocument, new UTF8Encoding(false));
                StringAssert.Contains("--- !u!114 &", File.ReadAllText(fullPath));

                byte[] editedBytes = File.ReadAllBytes(fullPath);
                string editedSha256 = TestAssetFixture.ComputeFileSha256(_assetPath);
                Assert.That(editedSha256, Is.Not.EqualTo(_beforeSha256));

                ReadRootIdentity(_assetPath, out string cachedGuid, out string cachedLocalFileId);
                GameObject cachedRoot = AssetDatabase.LoadAssetAtPath<GameObject>(_assetPath);

                Assert.That(cachedGuid, Is.EqualTo(_assetGuid));
                Assert.That(cachedLocalFileId, Is.EqualTo(_localFileId));
                Assert.That(cachedRoot, Is.Not.Null);
                Assert.That(
                    cachedRoot.GetComponents<Component>().Length,
                    Is.EqualTo(1),
                    "导入缓存不应提前吸收磁盘新增的 114 文档。");

                // 预览和实写都应在临时内容加载前由磁盘守卫拒绝，不能覆盖手工编辑版本。
                UnityCoreException preview = Assert.Throws<UnityCoreException>(() => _service.Patch(
                    _assetPath,
                    _assetGuid,
                    _localFileId,
                    editedSha256,
                    true,
                    false,
                    true));

                Assert.That(preview.Code, Is.EqualTo(UnityCoreErrorCode.InvalidAsset));
                AssertDiskFileUnchanged(_assetPath, fullPath, editedBytes, editedSha256);

                UnityCoreException actual = Assert.Throws<UnityCoreException>(() => _service.Patch(
                    _assetPath,
                    _assetGuid,
                    _localFileId,
                    editedSha256,
                    true,
                    false,
                    false));

                Assert.That(actual.Code, Is.EqualTo(UnityCoreErrorCode.InvalidAsset));
                AssertDiskFileUnchanged(_assetPath, fullPath, editedBytes, editedSha256);
            }
            finally
            {
                try
                {
                    File.WriteAllBytes(fullPath, originalBytes);
                }
                finally
                {
                    if (autoRefreshDisabled)
                    {
                        AssetDatabase.AllowAutoRefresh();
                        AssetDatabase.ImportAsset(
                            _assetPath,
                            ImportAssetOptions.ForceSynchronousImport);
                    }
                }
            }
        }

        /// <summary>
        /// 生成额外的 Unity YAML 文档头，使用未占用的本地标识并把 MonoBehaviour 挂到根对象。
        /// 该文档只写到磁盘、不进入导入缓存；磁盘守卫必须在临时加载前按 114 类拒绝。
        /// </summary>
        private static string CreateSyntheticMonoBehaviourDocument(
            string fullPath,
            string rootLocalFileId)
        {
            string text = File.ReadAllText(fullPath);
            long anchor = 990000001L;
            string anchorText = anchor.ToString(CultureInfo.InvariantCulture);
            while (text.Contains("&" + anchorText))
            {
                anchor++;
                anchorText = anchor.ToString(CultureInfo.InvariantCulture);
            }

            string separator = text.EndsWith("\n", StringComparison.Ordinal) ? string.Empty : "\n";
            return separator +
                "--- !u!114 &" + anchorText + "\n" +
                "MonoBehaviour:\n" +
                "  m_ObjectHideFlags: 0\n" +
                "  m_CorrespondingSourceObject: {fileID: 0}\n" +
                "  m_PrefabInstance: {fileID: 0}\n" +
                "  m_PrefabAsset: {fileID: 0}\n" +
                "  m_GameObject: {fileID: " + rootLocalFileId + "}\n" +
                "  m_Enabled: 1\n" +
                "  m_Script: {fileID: 0}\n";
        }

        /// <summary>手工编辑版本必须逐字节保留；任何服务写入都会在这里失败。</summary>
        private static void AssertDiskFileUnchanged(
            string assetPath,
            string fullPath,
            byte[] expectedBytes,
            string expectedSha256)
        {
            Assert.That(File.ReadAllBytes(fullPath), Is.EqualTo(expectedBytes));
            Assert.That(TestAssetFixture.ComputeFileSha256(assetPath), Is.EqualTo(expectedSha256));
        }

        /// <summary>从目标路径的导入态主资产根读取持久 GUID 与本地文件 ID。</summary>
        private static void ReadRootIdentity(
            string assetPath,
            out string assetGuid,
            out string localFileId)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);

            bool identityRead = AssetDatabase.TryGetGUIDAndLocalFileIdentifier(
                root,
                out string guid,
                out long localId);
            Assert.That(identityRead, Is.True, "无法读取测试 Prefab 根标识：" + assetPath);
            Assert.That(localId, Is.Not.EqualTo(0), "测试 Prefab 根本地 ID 不应为零：" + assetPath);

            assetGuid = guid.ToLowerInvariant();
            localFileId = localId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>记录直接子节点的名称与 activeSelf，用于证明保存没有重建或改写层级。</summary>
        private static string[] CaptureDirectChildren(string assetPath)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);

            var children = new List<string>();
            for (int index = 0; index < root.transform.childCount; index++)
            {
                Transform child = root.transform.GetChild(index);
                children.Add(child.name + "|" + (child.gameObject.activeSelf ? "1" : "0"));
            }

            return children.ToArray();
        }

        /// <summary>文件 SHA、根 activeSelf 与直接子节点都必须保持调用前的观测值。</summary>
        private static void AssertUnchanged(
            string assetPath,
            string expectedSha256,
            bool expectedActiveSelf,
            string[] expectedChildren)
        {
            Assert.That(TestAssetFixture.ComputeFileSha256(assetPath), Is.EqualTo(expectedSha256));
            Assert.That(
                TestAssetFixture.ReadRootActiveSelf(assetPath),
                Is.EqualTo(expectedActiveSelf));
            Assert.That(CaptureDirectChildren(assetPath), Is.EqualTo(expectedChildren));
        }
    }
}
