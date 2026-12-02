using System;
using System.Globalization;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore.Tests
{
    /// <summary>
    /// 验证 M11.5 inspection opt-in 的只读边界：默认不暴露根 BoxCollider 状态，
    /// 合格严格形态才返回持久组件 ID 与 isTrigger，不合格形态保持 null 而不是检查失败。
    /// </summary>
    [TestFixture]
    public sealed class PrefabInspectionRootBoxColliderStateTests
    {
        private TestAssetFixture _fixture;
        private PrefabInspectionService _service;

        [SetUp]
        public void SetUp()
        {
            _fixture = new TestAssetFixture();
            _service = new PrefabInspectionService();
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
        public void Inspect_DefaultOmitsRootBoxColliderState()
        {
            string assetPath = CreateSupportedFixture("DefaultInspection.prefab");
            string beforeSha256 = TestAssetFixture.ComputeFileSha256(assetPath);

            PrefabInspectionResult result = _service.Inspect(assetPath, 8, 500, 8);

            Assert.That(result.RootBoxCollider, Is.Null);
            Assert.That(result.RootAssetGuid, Is.Not.Null.And.Not.Empty);
            Assert.That(result.RootLocalFileId, Is.Not.Null.And.Not.Empty);
            Assert.That(TestAssetFixture.ComputeFileSha256(assetPath), Is.EqualTo(beforeSha256));
        }

        [Test]
        public void Inspect_OptInReturnsSamePersistentBoxColliderIdentityAndValue()
        {
            string assetPath = CreateSupportedFixture("OptInInspection.prefab");
            ReadRootIdentity(assetPath, out string assetGuid, out string rootLocalFileId);
            string componentLocalFileId = ReadBoxColliderIdentity(assetPath, assetGuid);
            string beforeSha256 = TestAssetFixture.ComputeFileSha256(assetPath);

            // 恰好两个组件槽位应足够解释根 Transform 与 BoxCollider，并附加只读观察。
            PrefabInspectionResult result = _service.Inspect(assetPath, 8, 500, 2, true);

            Assert.That(result.RootAssetGuid, Is.EqualTo(assetGuid));
            Assert.That(result.RootLocalFileId, Is.EqualTo(rootLocalFileId));
            Assert.That(result.RootBoxCollider, Is.Not.Null);
            Assert.That(
                result.RootBoxCollider.ComponentLocalFileId,
                Is.EqualTo(componentLocalFileId));
            Assert.That(result.RootBoxCollider.IsTrigger, Is.True);
            Assert.That(result.ComponentsTruncated, Is.False);
            Assert.That(TestAssetFixture.ComputeFileSha256(assetPath), Is.EqualTo(beforeSha256));
        }

        [Test]
        public void Inspect_OptInWithInsufficientComponentBudgetIsInvalidArgument()
        {
            string assetPath = CreateSupportedFixture("BudgetInspection.prefab");
            string beforeSha256 = TestAssetFixture.ComputeFileSha256(assetPath);

            UnityCoreException exception = Assert.Throws<UnityCoreException>(() =>
                _service.Inspect(assetPath, 8, 500, 1, true));

            Assert.That(exception.Code, Is.EqualTo(UnityCoreErrorCode.InvalidArgument));
            Assert.That(TestAssetFixture.ComputeFileSha256(assetPath), Is.EqualTo(beforeSha256));
        }

        [TestCase("child")]
        [TestCase("missing-collider")]
        [TestCase("extra-sphere-collider")]
        public void Inspect_OptInOnUnsupportedShapeOmitsStateWithoutFailing(string shape)
        {
            string assetPath = CreateUnsupportedFixture(shape);
            string beforeSha256 = TestAssetFixture.ComputeFileSha256(assetPath);
            byte[] beforeBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(assetPath));

            PrefabInspectionResult result = _service.Inspect(assetPath, 8, 500, 8, true);

            Assert.That(result.RootBoxCollider, Is.Null);
            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(assetPath)),
                Is.EqualTo(beforeBytes));
            Assert.That(TestAssetFixture.ComputeFileSha256(assetPath), Is.EqualTo(beforeSha256));
        }

        private string CreateSupportedFixture(string fileName)
        {
            return _fixture.CreatePrefab(
                fileName,
                "SupportedInspection",
                0,
                true,
                root => root.AddComponent<BoxCollider>().isTrigger = true);
        }

        private string CreateUnsupportedFixture(string shape)
        {
            if (string.Equals(shape, "child", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "ChildInspection.prefab",
                    "ChildInspection",
                    1,
                    true,
                    root => root.AddComponent<BoxCollider>());
            }

            if (string.Equals(shape, "missing-collider", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "MissingColliderInspection.prefab",
                    "MissingColliderInspection",
                    0,
                    true,
                    null);
            }

            if (string.Equals(shape, "extra-sphere-collider", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "ExtraSphereInspection.prefab",
                    "ExtraSphereInspection",
                    0,
                    true,
                    root =>
                    {
                        root.AddComponent<BoxCollider>();
                        root.AddComponent<SphereCollider>();
                    });
            }

            throw new ArgumentOutOfRangeException(nameof(shape), shape, "未知的 inspection 形态测试夹具。");
        }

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
            Assert.That(localId, Is.Not.EqualTo(0));

            assetGuid = guid.ToLowerInvariant();
            localFileId = localId.ToString(CultureInfo.InvariantCulture);
        }

        private static string ReadBoxColliderIdentity(string assetPath, string expectedAssetGuid)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);
            BoxCollider collider = root.GetComponent<BoxCollider>();
            Assert.That(collider, Is.Not.Null, "测试 Prefab 根没有 BoxCollider：" + assetPath);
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
    }
}
