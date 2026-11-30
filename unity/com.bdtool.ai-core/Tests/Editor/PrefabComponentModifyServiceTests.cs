using System;
using System.Globalization;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore.Tests
{
    /// <summary>
    /// 验证 M11.5 受限组件修改的只读预览、no-op、真实单字节写入、可逆恢复与 CAS 拒绝。
    /// 测试侧独立读取磁盘原始字节、导入根/组件持久 ID 和 BoxCollider 值，
    /// 不复用被测服务的哈希或身份实现，避免用服务返回值自证。
    /// </summary>
    [TestFixture]
    public sealed class PrefabComponentModifyServiceTests
    {
        private const string AssetFileName = "ComponentTarget.prefab";
        private const string RootObjectName = "ComponentTarget";
        private const string TriggerPrefix = "  m_IsTrigger: ";

        private TestAssetFixture _fixture;
        private PrefabComponentModifyService _service;
        private string _assetPath;
        private string _assetGuid;
        private string _rootLocalFileId;
        private string _componentLocalFileId;
        private string _beforeSha256;
        private byte[] _beforeBytes;

        [SetUp]
        public void SetUp()
        {
            _fixture = new TestAssetFixture();
            _service = new PrefabComponentModifyService();
            _assetPath = _fixture.CreatePrefab(
                AssetFileName,
                RootObjectName,
                0,
                true,
                root => root.AddComponent<BoxCollider>());

            ReadRootIdentity(_assetPath, out _assetGuid, out _rootLocalFileId);
            _componentLocalFileId = ReadBoxColliderIdentity(_assetPath, _assetGuid);
            _beforeBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath));
            _beforeSha256 = TestAssetFixture.ComputeSha256(_beforeBytes);

            Assert.That(
                _beforeSha256,
                Is.EqualTo(TestAssetFixture.ComputeFileSha256(_assetPath)),
                "测试侧字节哈希必须与磁盘文件一致。");
            Assert.That(ReadBoxColliderIsTrigger(_assetPath), Is.False, "夹具旧值必须为 false。");
            Assert.That(
                FindUniqueTriggerValueIndex(_beforeBytes, '0'),
                Is.GreaterThanOrEqualTo(0),
                "严格夹具必须恰好包含一处 m_IsTrigger: 0。");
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
        public void Modify_DryRunAndNoOpLeaveFileByteIdentical()
        {
            PrefabComponentModifyResult preview = _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                _beforeSha256,
                false,
                true,
                true);

            Assert.That(preview.AssetPath, Is.EqualTo(_assetPath));
            Assert.That(preview.AssetGuid, Is.EqualTo(_assetGuid));
            Assert.That(preview.RootLocalFileId, Is.EqualTo(_rootLocalFileId));
            Assert.That(preview.RootIdentity, Is.Not.Null);
            Assert.That(preview.RootIdentity.AssetGuid, Is.EqualTo(_assetGuid));
            Assert.That(preview.RootIdentity.LocalFileId, Is.EqualTo(_rootLocalFileId));
            Assert.That(preview.ComponentLocalFileId, Is.EqualTo(_componentLocalFileId));
            Assert.That(preview.PreviousSha256, Is.EqualTo(_beforeSha256));
            Assert.That(preview.NewSha256, Is.EqualTo(_beforeSha256));
            Assert.That(preview.PreviousIsTrigger, Is.False);
            Assert.That(preview.DesiredIsTrigger, Is.True);
            Assert.That(preview.ObservedIsTrigger, Is.False);
            Assert.That(preview.WouldChange, Is.True);
            Assert.That(preview.DryRun, Is.True);
            Assert.That(preview.Saved, Is.False);
            Assert.That(preview.Verified, Is.False);
            AssertFileUnchanged();

            PrefabComponentModifyResult noOp = _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                _beforeSha256,
                false,
                false,
                false);

            Assert.That(noOp.PreviousIsTrigger, Is.False);
            Assert.That(noOp.DesiredIsTrigger, Is.False);
            Assert.That(noOp.ObservedIsTrigger, Is.False);
            Assert.That(noOp.WouldChange, Is.False);
            Assert.That(noOp.DryRun, Is.False);
            Assert.That(noOp.Saved, Is.False);
            Assert.That(noOp.Verified, Is.False);
            Assert.That(noOp.PreviousSha256, Is.EqualTo(_beforeSha256));
            Assert.That(noOp.NewSha256, Is.EqualTo(_beforeSha256));
            AssertFileUnchanged();
        }

        [Test]
        public void Modify_TogglesIsTriggerWithExactlyOneByteDeltaAndRestoresOriginalBytes()
        {
            // 测试侧只翻转磁盘原文中 m_IsTrigger 的值字符，独立预计算期望的新 SHA。
            int triggerValueIndex = FindUniqueTriggerValueIndex(_beforeBytes, '0');
            byte[] expectedBytes = (byte[])_beforeBytes.Clone();
            expectedBytes[triggerValueIndex] = (byte)'1';
            string expectedSha256 = TestAssetFixture.ComputeSha256(expectedBytes);

            PrefabComponentModifyResult forward = _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                _beforeSha256,
                false,
                true,
                false);

            Assert.That(forward.WouldChange, Is.True);
            Assert.That(forward.PreviousIsTrigger, Is.False);
            Assert.That(forward.DesiredIsTrigger, Is.True);
            Assert.That(forward.ObservedIsTrigger, Is.True);
            Assert.That(forward.PreviousSha256, Is.EqualTo(_beforeSha256));
            Assert.That(forward.NewSha256, Is.EqualTo(expectedSha256));
            Assert.That(forward.Saved, Is.True);
            Assert.That(forward.Verified, Is.True);

            byte[] writtenBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath));
            Assert.That(writtenBytes.Length, Is.EqualTo(_beforeBytes.Length), "写入不应改变文件长度。");
            Assert.That(CountByteDifferences(_beforeBytes, writtenBytes), Is.EqualTo(1), "只允许一个字节变化。");
            Assert.That(writtenBytes, Is.EqualTo(expectedBytes), "写入结果必须等于单字节 delta 的预计算值。");
            Assert.That(TestAssetFixture.ComputeFileSha256(_assetPath), Is.EqualTo(expectedSha256));
            Assert.That(ReadBoxColliderIsTrigger(_assetPath), Is.True);

            // 目标资产再同步导入一次，确认持久标识不会在第二次导入时被重排。
            AssetDatabase.ImportAsset(_assetPath, ImportAssetOptions.ForceSynchronousImport);

            // 根与组件的持久标识必须保持原值，第二次同步导入也不能换 ID。
            ReadRootIdentity(_assetPath, out string readBackGuid, out string readBackRootId);
            Assert.That(readBackGuid, Is.EqualTo(_assetGuid));
            Assert.That(readBackRootId, Is.EqualTo(_rootLocalFileId));
            Assert.That(ReadBoxColliderIdentity(_assetPath, readBackGuid), Is.EqualTo(_componentLocalFileId));

            // opt-in inspection 独立回读同一组件 ID 与新值。
            PrefabInspectionResult inspection = new PrefabInspectionService().Inspect(
                _assetPath,
                8,
                500,
                1500,
                true);
            Assert.That(inspection.RootBoxCollider, Is.Not.Null);
            Assert.That(
                inspection.RootBoxCollider.ComponentLocalFileId,
                Is.EqualTo(_componentLocalFileId));
            Assert.That(inspection.RootBoxCollider.IsTrigger, Is.True);

            PrefabComponentModifyResult backward = _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                expectedSha256,
                true,
                false,
                false);

            Assert.That(backward.PreviousSha256, Is.EqualTo(expectedSha256));
            Assert.That(backward.NewSha256, Is.EqualTo(_beforeSha256));
            Assert.That(backward.ObservedIsTrigger, Is.False);
            Assert.That(backward.Saved, Is.True);
            Assert.That(backward.Verified, Is.True);
            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath)),
                Is.EqualTo(_beforeBytes),
                "逆写必须逐字节恢复原始文件。");
            Assert.That(TestAssetFixture.ComputeFileSha256(_assetPath), Is.EqualTo(_beforeSha256));
            Assert.That(ReadBoxColliderIsTrigger(_assetPath), Is.False);
        }

        [Test]
        public void Modify_StaleRootOrComponentIdentityIsRejectedWithoutChangingFile()
        {
            string staleRootId = ShiftLocalFileId(_rootLocalFileId);
            AssertPreconditionFailed(() => _service.Modify(
                _assetPath,
                _assetGuid,
                staleRootId,
                _componentLocalFileId,
                _beforeSha256,
                false,
                true,
                false));
            AssertFileUnchanged();

            string staleComponentId = ShiftLocalFileId(_componentLocalFileId);
            AssertPreconditionFailed(() => _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                staleComponentId,
                _beforeSha256,
                false,
                true,
                false));
            AssertFileUnchanged();

            string staleGuid = ShiftLowerHexCharacter(_assetGuid);
            AssertPreconditionFailed(() => _service.Modify(
                _assetPath,
                staleGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                _beforeSha256,
                false,
                true,
                false));
            AssertFileUnchanged();
        }

        [Test]
        public void Modify_StaleShaOrExpectedIsTriggerIsRejectedWithoutChangingFile()
        {
            string staleSha256 = ShiftLowerHexCharacter(_beforeSha256);
            AssertPreconditionFailed(() => _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                staleSha256,
                false,
                true,
                false));
            AssertFileUnchanged();

            // 导入态和磁盘旧值都是 false；调用方声称 true 时不得进入临时加载或保存。
            AssertPreconditionFailed(() => _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                _beforeSha256,
                true,
                false,
                false));
            AssertFileUnchanged();
        }

        [Test]
        public void Modify_InvalidTextInputsAreRejectedBeforeTouchingAsset()
        {
            AssertInvalidArgument(() => _service.Modify(
                _assetPath,
                "g" + _assetGuid.Substring(1),
                _rootLocalFileId,
                _componentLocalFileId,
                _beforeSha256,
                false,
                true,
                false));

            AssertInvalidArgument(() => _service.Modify(
                _assetPath,
                _assetGuid,
                "0",
                _componentLocalFileId,
                _beforeSha256,
                false,
                true,
                false));

            AssertInvalidArgument(() => _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                _beforeSha256.Substring(1),
                false,
                true,
                false));

            AssertInvalidArgument(() => _service.Modify(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                _rootLocalFileId,
                _beforeSha256,
                false,
                true,
                false));

            AssertFileUnchanged();
        }

        [Test]
        public void Modify_MissingAssetIsRejectedWithoutChangingValidFixture()
        {
            string missingAssetPath = _fixture.AssetFolderPath + "/Missing.prefab";
            UnityCoreException exception = Assert.Throws<UnityCoreException>(() => _service.Modify(
                missingAssetPath,
                _assetGuid,
                _rootLocalFileId,
                _componentLocalFileId,
                _beforeSha256,
                false,
                true,
                false));

            Assert.That(exception.Code, Is.EqualTo(UnityCoreErrorCode.AssetNotFound));
            AssertFileUnchanged();
        }

        [TestCase("child")]
        [TestCase("missing-collider")]
        [TestCase("duplicate-collider")]
        [TestCase("extra-sphere-collider")]
        [TestCase("nested-prefab")]
        public void Modify_UnsupportedRootShapeIsRejectedWithoutTouchingFile(string shape)
        {
            string assetPath = CreateUnsupportedFixture(shape);
            ReadRootIdentity(assetPath, out string assetGuid, out string rootLocalFileId);
            string componentLocalFileId;
            if (string.Equals(shape, "missing-collider", StringComparison.Ordinal))
            {
                componentLocalFileId = ShiftLocalFileId(rootLocalFileId);
            }
            else
            {
                componentLocalFileId = ReadBoxColliderIdentity(assetPath, assetGuid);
            }

            string sha256 = TestAssetFixture.ComputeFileSha256(assetPath);
            byte[] beforeBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(assetPath));

            AssertUnsupportedShape(() => _service.Modify(
                assetPath,
                assetGuid,
                rootLocalFileId,
                componentLocalFileId,
                sha256,
                false,
                true,
                false));

            AssertDiskFileUnchanged(assetPath, beforeBytes, sha256);
        }

        [Test]
        public void Modify_DiskIsTriggerAheadOfStaleImportCacheIsRejectedBeforeLoading()
        {
            string fullPath = TestAssetFixture.ToAbsolutePath(_assetPath);
            byte[] originalBytes = File.ReadAllBytes(fullPath);
            bool autoRefreshDisabled = false;

            try
            {
                // 禁止自动刷新后手工改盘，让导入态仍报告 false，而磁盘规范文本已是 true。
                AssetDatabase.DisallowAutoRefresh();
                autoRefreshDisabled = true;

                int triggerValueIndex = FindUniqueTriggerValueIndex(originalBytes, '0');
                byte[] editedBytes = (byte[])originalBytes.Clone();
                editedBytes[triggerValueIndex] = (byte)'1';
                File.WriteAllBytes(fullPath, editedBytes);
                string editedSha256 = TestAssetFixture.ComputeSha256(editedBytes);

                Assert.That(editedSha256, Is.Not.EqualTo(_beforeSha256));
                Assert.That(
                    ReadBoxColliderIsTrigger(_assetPath),
                    Is.False,
                    "导入缓存必须仍保留手工编辑前的旧值。");

                // 预览和实写都应在 LoadPrefabContents 前由磁盘守卫拒绝，不能覆盖手工编辑。
                AssertPreconditionFailed(() => _service.Modify(
                    _assetPath,
                    _assetGuid,
                    _rootLocalFileId,
                    _componentLocalFileId,
                    editedSha256,
                    false,
                    true,
                    true));
                AssertDiskFileUnchanged(_assetPath, editedBytes, editedSha256);

                AssertPreconditionFailed(() => _service.Modify(
                    _assetPath,
                    _assetGuid,
                    _rootLocalFileId,
                    _componentLocalFileId,
                    editedSha256,
                    false,
                    true,
                    false));
                AssertDiskFileUnchanged(_assetPath, editedBytes, editedSha256);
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

        /// <summary>构造各反例的最外层 Prefab；它们都应在导入态严格形态检查处失败。</summary>
        private string CreateUnsupportedFixture(string shape)
        {
            if (string.Equals(shape, "child", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "ChildShape.prefab",
                    "ChildShape",
                    1,
                    true,
                    root => root.AddComponent<BoxCollider>());
            }

            if (string.Equals(shape, "missing-collider", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "MissingCollider.prefab",
                    "MissingCollider",
                    0,
                    true,
                    null);
            }

            if (string.Equals(shape, "duplicate-collider", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "DuplicateCollider.prefab",
                    "DuplicateCollider",
                    0,
                    true,
                    root =>
                    {
                        root.AddComponent<BoxCollider>();
                        root.AddComponent<BoxCollider>();
                    });
            }

            if (string.Equals(shape, "extra-sphere-collider", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "ExtraSphereCollider.prefab",
                    "ExtraSphereCollider",
                    0,
                    true,
                    root =>
                    {
                        root.AddComponent<BoxCollider>();
                        root.AddComponent<SphereCollider>();
                    });
            }

            if (string.Equals(shape, "nested-prefab", StringComparison.Ordinal))
            {
                string innerAssetPath = _fixture.CreatePrefab("NestedInner.prefab", "NestedInner", 0);
                string outerAssetPath = _fixture.AssetFolderPath + "/NestedOuter.prefab";
                GameObject outerRoot = new GameObject("NestedOuter");
                try
                {
                    outerRoot.AddComponent<BoxCollider>();
                    GameObject innerAsset = AssetDatabase.LoadAssetAtPath<GameObject>(innerAssetPath);
                    Assert.That(innerAsset, Is.Not.Null, "无法加载内层测试 Prefab。");
                    GameObject nestedInstance = (GameObject)PrefabUtility.InstantiatePrefab(innerAsset);
                    nestedInstance.transform.SetParent(outerRoot.transform, false);
                    Assert.That(
                        PrefabUtility.SaveAsPrefabAsset(outerRoot, outerAssetPath),
                        Is.Not.Null,
                        "无法保存含嵌套实例的测试 Prefab。");
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(outerRoot);
                }

                AssetDatabase.ImportAsset(
                    outerAssetPath,
                    ImportAssetOptions.ForceSynchronousImport);
                return outerAssetPath;
            }

            throw new ArgumentOutOfRangeException(nameof(shape), shape, "未知的不支持形态测试夹具。");
        }

        private static void AssertPreconditionFailed(Action action)
        {
            UnityCoreException exception = Assert.Throws<UnityCoreException>(() => action());
            Assert.That(exception.Code, Is.EqualTo(UnityCoreErrorCode.PreconditionFailed));
        }

        private static void AssertInvalidArgument(Action action)
        {
            UnityCoreException exception = Assert.Throws<UnityCoreException>(() => action());
            Assert.That(exception.Code, Is.EqualTo(UnityCoreErrorCode.InvalidArgument));
        }

        private static void AssertUnsupportedShape(Action action)
        {
            UnityCoreException exception = Assert.Throws<UnityCoreException>(() => action());
            Assert.That(exception.Code, Is.EqualTo(UnityCoreErrorCode.InvalidAsset));
        }

        /// <summary>只使用测试侧保存的原始字节、SHA 与导入值，证明拒绝路径没有副作用。</summary>
        private void AssertFileUnchanged()
        {
            AssertDiskFileUnchanged(_assetPath, _beforeBytes, _beforeSha256);
            Assert.That(ReadBoxColliderIsTrigger(_assetPath), Is.False);
        }

        private static void AssertDiskFileUnchanged(
            string assetPath,
            byte[] expectedBytes,
            string expectedSha256)
        {
            Assert.That(File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(assetPath)), Is.EqualTo(expectedBytes));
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
            Assert.That(
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(root, out string guid, out long localId),
                Is.True,
                "无法读取测试 Prefab 根标识：" + assetPath);
            Assert.That(localId, Is.Not.EqualTo(0), "测试 Prefab 根本地 ID 不应为零：" + assetPath);

            assetGuid = guid.ToLowerInvariant();
            localFileId = localId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>读取根上第一个 BoxCollider 的持久本地 ID，不经过被测服务。</summary>
        private static string ReadBoxColliderIdentity(string assetPath, string expectedAssetGuid)
        {
            BoxCollider collider = ReadBoxCollider(assetPath);
            Assert.That(
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(
                    collider,
                    out string guid,
                    out long localId),
                Is.True,
                "无法读取 BoxCollider 标识：" + assetPath);
            Assert.That(guid.ToLowerInvariant(), Is.EqualTo(expectedAssetGuid));
            Assert.That(localId, Is.Not.EqualTo(0));
            return localId.ToString(CultureInfo.InvariantCulture);
        }

        private static bool ReadBoxColliderIsTrigger(string assetPath)
        {
            return ReadBoxCollider(assetPath).isTrigger;
        }

        private static BoxCollider ReadBoxCollider(string assetPath)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);
            BoxCollider[] colliders = root.GetComponents<BoxCollider>();
            Assert.That(colliders.Length, Is.GreaterThan(0), "测试 Prefab 根没有 BoxCollider：" + assetPath);
            return colliders[0];
        }

        /// <summary>定位唯一规范 m_IsTrigger 值字符的原始字节下标；BOM 与换行形式均按原文计算。</summary>
        private static int FindUniqueTriggerValueIndex(byte[] bytes, char expectedValue)
        {
            string text = Encoding.UTF8.GetString(bytes);
            string needle = TriggerPrefix + expectedValue;
            int characterIndex = text.IndexOf(needle, StringComparison.Ordinal);
            Assert.That(
                characterIndex,
                Is.GreaterThanOrEqualTo(0),
                "磁盘文本没有唯一预期的 " + needle.Trim() + "。");
            Assert.That(
                text.IndexOf(
                    needle,
                    characterIndex + needle.Length,
                    StringComparison.Ordinal),
                Is.EqualTo(-1),
                "磁盘文本包含多个 " + needle.Trim() + "，夹具不满足唯一字段前提。");

            return Encoding.UTF8.GetByteCount(text.Substring(0, characterIndex + TriggerPrefix.Length));
        }

        private static int CountByteDifferences(byte[] expected, byte[] actual)
        {
            Assert.That(actual.Length, Is.EqualTo(expected.Length), "字节比较要求长度一致。");
            int differences = 0;
            for (int index = 0; index < expected.Length; index++)
            {
                if (expected[index] != actual[index])
                {
                    differences++;
                }
            }

            return differences;
        }

        private static string ShiftLocalFileId(string localFileId)
        {
            long value = long.Parse(localFileId, CultureInfo.InvariantCulture);
            long shifted = value == long.MaxValue ? value - 1 : value + 1;
            if (shifted == 0)
            {
                shifted = -1;
            }

            return shifted.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>改一个十六进制字符，生成同格式但必然不同的 GUID 或 SHA。</summary>
        private static string ShiftLowerHexCharacter(string value)
        {
            char replacement = value[0] == '0' ? '1' : '0';
            return replacement + value.Substring(1);
        }
    }
}
