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
    /// M11.6 组件添加服务的 EditMode 契约测试。
    /// 覆盖预览零副作用、真实写入后的双形态互证与逐字节可逆重建、meta 不变、
    /// 二次同步导入 ID 稳定，以及 stale、身份、形态和输入错误全部拒绝且无副作用。
    /// 测试侧独立读取磁盘原始字节、SHA、导入持久 ID 与 YAML 文档锚，不复用被测服务
    /// 的哈希、身份或重建结果，避免用同一实现自证。
    /// </summary>
    [TestFixture]
    public sealed class PrefabComponentAddServiceTests
    {
        private const string SupportedUnityVersion = "6000.6.0f1";
        private const string ComponentKind = "boxCollider";
        private const string AssetFileName = "AddTarget.prefab";
        private const string RootObjectName = "AddTarget";
        private const string ColliderDocumentPrefix = "--- !u!65 &";
        private const string ComponentEntryPrefix = "  - component: {fileID: ";

        private TestAssetFixture _fixture;
        private bool _retainManualRollbackFixture;
        private PrefabComponentAddService _service;
        private string _assetPath;
        private string _assetGuid;
        private string _rootLocalFileId;
        private string _transformLocalFileId;
        private string _beforeSha256;
        private byte[] _beforeBytes;
        private string _beforeMetaSha256;
        private byte[] _beforeMetaBytes;

        /// <summary>
        /// 冻结的默认 BoxCollider 文本只在 Unity 6000.6.0f1 上取得过实测证据。
        /// 其他 Editor 上整套用例标记为 Inconclusive，避免把平台能力不符误报成实现失败。
        /// </summary>
        [OneTimeSetUp]
        public void RequireVerifiedEditorVersion()
        {
            Assume.That(
                Application.unityVersion,
                Is.EqualTo(SupportedUnityVersion),
                "M11.6 服务测试只在已冻结默认序列化文本的 Unity 6000.6.0f1 上执行。");
        }

        [SetUp]
        public void SetUp()
        {
            _retainManualRollbackFixture = false;
            _fixture = new TestAssetFixture();
            _service = new PrefabComponentAddService();
            _assetPath = _fixture.CreatePrefab(AssetFileName, RootObjectName, 0);

            ReadRootIdentity(_assetPath, out _assetGuid, out _rootLocalFileId);
            ReadTransformIdentity(_assetPath, out string transformGuid, out _transformLocalFileId);
            Assert.That(transformGuid, Is.EqualTo(_assetGuid), "Transform 必须属于同一资产。");
            Assert.That(
                _transformLocalFileId,
                Is.Not.EqualTo(_rootLocalFileId),
                "夹具的根与 Transform 持久 ID 必须可区分。");

            _beforeBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath));
            _beforeSha256 = TestAssetFixture.ComputeSha256(_beforeBytes);
            Assert.That(
                TestAssetFixture.ComputeFileSha256(_assetPath),
                Is.EqualTo(_beforeSha256),
                "测试侧字节哈希必须与磁盘文件一致。");

            _beforeMetaBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath) + ".meta");
            _beforeMetaSha256 = TestAssetFixture.ComputeSha256(_beforeMetaBytes);
            Assert.That(
                TestAssetFixture.ComputeFileSha256(_assetPath + ".meta"),
                Is.EqualTo(_beforeMetaSha256),
                "测试侧 meta 哈希必须与磁盘文件一致。");
        }

        [TearDown]
        public void TearDown()
        {
            // 人工回滚用例只有在全部验证并记录证据后才放行常规清理；中途失败则保留现场。
            if (_fixture != null && !_retainManualRollbackFixture)
            {
                _fixture.Dispose();
            }
        }

        [Test]
        public void Add_DryRunReportsWouldChangeAndLeavesPrefabAndMetaByteIdentical()
        {
            PrefabComponentAddResult preview = _service.Add(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                ComponentKind,
                _beforeSha256,
                _beforeMetaSha256,
                true);

            Assert.That(preview, Is.Not.Null, "预览必须返回可核对结果。");
            Assert.That(preview.AssetPath, Is.EqualTo(_assetPath));
            Assert.That(preview.AssetGuid, Is.EqualTo(_assetGuid));
            Assert.That(preview.RootLocalFileId, Is.EqualTo(_rootLocalFileId));
            Assert.That(preview.TransformLocalFileId, Is.EqualTo(_transformLocalFileId));
            Assert.That(preview.ComponentKind, Is.EqualTo(ComponentKind));
            Assert.That(preview.PreviousSha256, Is.EqualTo(_beforeSha256));
            Assert.That(preview.NewSha256, Is.EqualTo(_beforeSha256), "预览不得预猜写后 SHA。");
            Assert.That(preview.MetaSha256, Is.EqualTo(_beforeMetaSha256));
            Assert.That(preview.WouldChange, Is.True);
            Assert.That(preview.DryRun, Is.True);
            Assert.That(preview.Saved, Is.False);
            Assert.That(preview.Verified, Is.False);
            Assert.That(preview.ComponentLocalFileId, Is.Null, "预览不得返回组件持久 ID。");

            AssertPrefabAndMetaUnchanged();
            Assert.That(
                ReadBoxColliderCount(_assetPath),
                Is.EqualTo(0),
                "预览后导入态根仍不得出现 BoxCollider。");
        }

        [Test]
        public void Add_WritesUniqueDefaultBoxColliderWithProvenIdentityAndByteReversibleDelta()
        {
            AddAndAssertVerifiedPostimage();
        }

        /// <summary>执行真实 Add，用独立磁盘差分、导入身份和二次同步导入核实成功结果；本身不回滚。</summary>
        private PrefabComponentAddResult AddAndAssertVerifiedPostimage()
        {
            PrefabComponentAddResult result = _service.Add(
                _assetPath,
                _assetGuid,
                _rootLocalFileId,
                ComponentKind,
                _beforeSha256,
                _beforeMetaSha256,
                false);

            byte[] afterBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath));
            string afterSha256 = TestAssetFixture.ComputeSha256(afterBytes);

            Assert.That(result, Is.Not.Null, "真实写入必须返回可核对结果。");
            Assert.That(result.AssetPath, Is.EqualTo(_assetPath));
            Assert.That(result.AssetGuid, Is.EqualTo(_assetGuid));
            Assert.That(result.RootLocalFileId, Is.EqualTo(_rootLocalFileId));
            Assert.That(result.TransformLocalFileId, Is.EqualTo(_transformLocalFileId));
            Assert.That(result.ComponentKind, Is.EqualTo(ComponentKind));
            Assert.That(result.PreviousSha256, Is.EqualTo(_beforeSha256));
            Assert.That(result.NewSha256, Is.EqualTo(afterSha256), "结果新 SHA 必须等于独立计算的磁盘 SHA。");
            Assert.That(afterSha256, Is.Not.EqualTo(_beforeSha256), "真实写入必须改变 Prefab 指纹。");
            Assert.That(result.MetaSha256, Is.EqualTo(_beforeMetaSha256));
            Assert.That(result.WouldChange, Is.True);
            Assert.That(result.DryRun, Is.False);
            Assert.That(result.Saved, Is.True);
            Assert.That(result.Verified, Is.True);
            Assert.That(result.ComponentLocalFileId, Is.Not.Null.And.Not.Empty);

            // meta 必须逐字节不变；这是冻结契约里“单资产写范围”的硬条件。
            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath) + ".meta"),
                Is.EqualTo(_beforeMetaBytes),
                "写入后 .meta 字节必须完全不变。");
            Assert.That(
                TestAssetFixture.ComputeFileSha256(_assetPath + ".meta"),
                Is.EqualTo(_beforeMetaSha256),
                "写入后 .meta SHA 必须完全不变。");

            string text = new UTF8Encoding(false, true).GetString(afterBytes);
            string colliderLocalFileId = ReadUniqueBoxColliderAnchor(text, out int colliderDocumentStart);
            Assert.That(
                result.ComponentLocalFileId,
                Is.EqualTo(colliderLocalFileId),
                "结果组件 ID 必须等于磁盘 !u!65 锚。");
            Assert.That(IsCanonicalNonZeroLocalFileId(colliderLocalFileId), Is.True);
            Assert.That(colliderLocalFileId, Is.Not.EqualTo(_rootLocalFileId), "新组件 ID 不得复用根锚。");
            Assert.That(
                colliderLocalFileId,
                Is.Not.EqualTo(_transformLocalFileId),
                "新组件 ID 不得复用 Transform 锚。");

            string expectedColliderDocument = BuildDefaultBoxColliderDocument(
                colliderLocalFileId,
                _rootLocalFileId);
            Assert.That(
                text.Substring(colliderDocumentStart),
                Is.EqualTo(expectedColliderDocument + "\n"),
                "末尾必须是唯一的默认 BoxCollider 文档，且字段顺序与取值完全匹配冻结文本。");

            AssertRootComponentSlots(text, _transformLocalFileId, colliderLocalFileId);
            Assert.That(CountOccurrences(text, "--- !u!65 &"), Is.EqualTo(1), "写后必须恰有一个 BoxCollider 文档。");
            Assert.That(CountOccurrences(text, "--- !u!1 &"), Is.EqualTo(1), "写后必须恰有一个 GameObject 文档。");
            Assert.That(CountOccurrences(text, "--- !u!4 &"), Is.EqualTo(1), "写后必须恰有一个 Transform 文档。");

            // 测试侧独立删除新增槽位行与末尾文档，必须逐字节还原写前文件。
            byte[] reconstructed = RemoveAddedSegments(afterBytes, colliderLocalFileId);
            Assert.That(reconstructed, Is.EqualTo(_beforeBytes), "删除新增区段后必须逐字节还原写前 Prefab。");
            Assert.That(TestAssetFixture.ComputeSha256(reconstructed), Is.EqualTo(_beforeSha256));

            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(_assetPath);
            Assert.That(root, Is.Not.Null, "同步导入后必须能加载写入后的 Prefab。");
            Component[] components = root.GetComponents<Component>();
            Assert.That(components.Length, Is.EqualTo(2), "写后根必须只有 Transform 与 BoxCollider 两个槽位。");
            BoxCollider collider = root.GetComponent<BoxCollider>();
            Assert.That(collider, Is.Not.Null);
            Assert.That(collider.enabled, Is.True);
            Assert.That(collider.isTrigger, Is.False);
            Assert.That(collider.center, Is.EqualTo(Vector3.zero));
            Assert.That(collider.size, Is.EqualTo(Vector3.one));
            Assert.That(collider.sharedMaterial, Is.Null);

            // 同一根、同一 Transform、唯一新组件的持久标识必须与写前一致或彼此可区分。
            ReadRootIdentity(_assetPath, out string readBackGuid, out string readBackRootId);
            Assert.That(readBackGuid, Is.EqualTo(_assetGuid));
            Assert.That(readBackRootId, Is.EqualTo(_rootLocalFileId));
            ReadTransformIdentity(_assetPath, out string readBackTransformGuid, out string readBackTransformId);
            Assert.That(readBackTransformGuid, Is.EqualTo(_assetGuid));
            Assert.That(readBackTransformId, Is.EqualTo(_transformLocalFileId));
            Assert.That(
                ReadSingleBoxColliderIdentity(_assetPath, _assetGuid),
                Is.EqualTo(colliderLocalFileId));

            // 再同步导入一次，确认持久 ID 不会在第二次导入时被重排。
            AssetDatabase.ImportAsset(_assetPath, ImportAssetOptions.ForceSynchronousImport);
            ReadRootIdentity(_assetPath, out string stableGuid, out string stableRootId);
            Assert.That(stableGuid, Is.EqualTo(_assetGuid));
            Assert.That(stableRootId, Is.EqualTo(_rootLocalFileId));
            ReadTransformIdentity(_assetPath, out string stableTransformGuid, out string stableTransformId);
            Assert.That(stableTransformGuid, Is.EqualTo(_assetGuid));
            Assert.That(stableTransformId, Is.EqualTo(_transformLocalFileId));
            Assert.That(
                ReadSingleBoxColliderIdentity(_assetPath, _assetGuid),
                Is.EqualTo(colliderLocalFileId));

            // 复用 M11.5 只读检查独立回读同一组件 ID 与默认 Trigger 值。
            PrefabInspectionResult inspection = new PrefabInspectionService().Inspect(
                _assetPath,
                8,
                500,
                1500,
                true);
            Assert.That(inspection.RootBoxCollider, Is.Not.Null);
            Assert.That(inspection.RootBoxCollider.ComponentLocalFileId, Is.EqualTo(colliderLocalFileId));
            Assert.That(inspection.RootBoxCollider.IsTrigger, Is.False);
            return result;
        }

        /// <summary>
        /// 仅在本次新建的合成 Case 内演练人工回滚：用已确认的写后双摘要把关，只写回该 Prefab 的真实前像。
        /// 不改 meta、不调用删除接口；若 Add、写后证明或摘要核对失败，立即停止并保留现场，不重试、不兜底恢复。
        /// </summary>
        [Test]
        public void Add_ManuallyRestoresExactPreimageOnlyAfterVerifiedPostimage()
        {
            _retainManualRollbackFixture = true;
            _fixture.CreatePrefab("Untouched.prefab", "Untouched", 1);
            Dictionary<string, string> neighbours = SnapshotNonTargetEntries();
            AssertPrefabAndMetaUnchanged();
            Assert.That(ReadBoxColliderCount(_assetPath), Is.Zero);

            PrefabComponentAddResult result = AddAndAssertVerifiedPostimage();
            Assert.That(SnapshotNonTargetEntries(), Is.EqualTo(neighbours), "Add 不得影响同一 Case 内的非目标条目。");
            RestoreFixturePreimage(result);
            AssetDatabase.ImportAsset(_assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);

            // 导入后重新加载主资产及其组件，不用写后缓存对象或服务的 result 证明恢复后的身份。
            ReadRootIdentity(_assetPath, out string rootGuid, out string rootId);
            ReadTransformIdentity(_assetPath, out string transformGuid, out string transformId);
            Assert.That(rootGuid, Is.EqualTo(_assetGuid));
            Assert.That(rootId, Is.EqualTo(_rootLocalFileId));
            Assert.That(transformGuid, Is.EqualTo(_assetGuid));
            Assert.That(transformId, Is.EqualTo(_transformLocalFileId));
            GameObject restored = AssetDatabase.LoadAssetAtPath<GameObject>(_assetPath);
            Assert.That(restored, Is.Not.Null);
            Assert.That(restored.GetComponents<Component>(), Is.EqualTo(new Component[] { restored.transform }));
            Assert.That(restored.GetComponentsInChildren<BoxCollider>(true), Is.Empty);
            string restoredSha256 = AssertPrefabAndMetaUnchanged();
            Assert.That(SnapshotNonTargetEntries(), Is.EqualTo(neighbours), "恢复并导入后，非目标条目必须保持原样。");

            // 仅将已核实的摘要和身份匹配结论交给 NUnit；不输出路径、原始身份或资产内容。
            TestContext.Out.WriteLine($"beforeSha256={_beforeSha256} postSha256={result.NewSha256} " +
                $"restoredSha256={restoredSha256} metaSha256={_beforeMetaSha256} " +
                "rootIdentityMatched=true transformIdentityMatched=true");
            _retainManualRollbackFixture = false;
        }

        /// <summary>记录本用例目录本身的 meta、所有子目录名及非目标文件的路径和 SHA；目标 meta 与旁证资产均在比较内。</summary>
        private Dictionary<string, string> SnapshotNonTargetEntries()
        {
            string folder = TestAssetFixture.ToAbsolutePath(_fixture.AssetFolderPath);
            string target = TestAssetFixture.ToAbsolutePath(_assetPath);
            var entries = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [folder + ".meta"] = TestAssetFixture.ComputeFileSha256(_fixture.AssetFolderPath + ".meta")
            };
            foreach (string path in Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories))
            {
                if (string.Equals(path, target, StringComparison.Ordinal)) continue;
                entries.Add(path, Directory.Exists(path) ? "directory" : TestAssetFixture.ComputeSha256(File.ReadAllBytes(path)));
            }
            return entries;
        }

        /// <summary>只开既有测试文件；从同一独占目标句柄复验 post SHA 后才覆写，meta 只读并在整个覆写窗口禁止写入。</summary>
        private void RestoreFixturePreimage(PrefabComponentAddResult result)
        {
            string target = TestAssetFixture.ToAbsolutePath(_assetPath);
            Assert.That(result.PreviousSha256, Is.EqualTo(TestAssetFixture.ComputeSha256(_beforeBytes)));
            Assert.That(result.MetaSha256, Is.EqualTo(_beforeMetaSha256));
            using (var meta = new FileStream(target + ".meta", FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var prefab = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.That(HashOpenFixtureFile(meta), Is.EqualTo(result.MetaSha256), "meta 已偏离已确认结果；禁止回写。");
                Assert.That(HashOpenFixtureFile(prefab), Is.EqualTo(result.NewSha256), "目标已偏离已确认后像；禁止回写。");
                prefab.Position = 0;
                prefab.Write(_beforeBytes, 0, _beforeBytes.Length);
                prefab.SetLength(_beforeBytes.Length);
                prefab.Flush();
            }
        }

        /// <summary>从刚打开的夹具句柄读取字节计算摘要，不另按路径打开文件，保留核验至写入之间的共享约束。</summary>
        private static string HashOpenFixtureFile(FileStream file)
        {
            using (var bytes = new MemoryStream())
            {
                file.CopyTo(bytes);
                return TestAssetFixture.ComputeSha256(bytes.ToArray());
            }
        }

        [Test]
        public void Add_StaleTargetOrMetaShaIsRejectedWithoutChangingFile()
        {
            AssertRejected(
                UnityCoreErrorCode.PreconditionFailed,
                () => _service.Add(
                    _assetPath,
                    _assetGuid,
                    _rootLocalFileId,
                    ComponentKind,
                    ShiftLowerHexCharacter(_beforeSha256),
                    _beforeMetaSha256,
                    false),
                "stale 目标 SHA 必须拒绝。");
            AssertPrefabAndMetaUnchanged();

            AssertRejected(
                UnityCoreErrorCode.PreconditionFailed,
                () => _service.Add(
                    _assetPath,
                    _assetGuid,
                    _rootLocalFileId,
                    ComponentKind,
                    _beforeSha256,
                    ShiftLowerHexCharacter(_beforeMetaSha256),
                    false),
                "stale meta SHA 必须拒绝。");
            AssertPrefabAndMetaUnchanged();
        }

        [Test]
        public void Add_WrongGuidOrRootIdentityIsRejectedWithoutChangingFile()
        {
            AssertRejected(
                UnityCoreErrorCode.PreconditionFailed,
                () => _service.Add(
                    _assetPath,
                    ShiftLowerHexCharacter(_assetGuid),
                    _rootLocalFileId,
                    ComponentKind,
                    _beforeSha256,
                    _beforeMetaSha256,
                    false),
                "错误 GUID 必须拒绝。");
            AssertPrefabAndMetaUnchanged();

            AssertRejected(
                UnityCoreErrorCode.PreconditionFailed,
                () => _service.Add(
                    _assetPath,
                    _assetGuid,
                    ShiftLocalFileId(_rootLocalFileId),
                    ComponentKind,
                    _beforeSha256,
                    _beforeMetaSha256,
                    false),
                "错误根本地 ID 必须拒绝。");
            AssertPrefabAndMetaUnchanged();

            // 用同资产、格式合法的 Transform ID 冒充根 ID，也必须被导入态身份核对拒绝。
            AssertRejected(
                UnityCoreErrorCode.PreconditionFailed,
                () => _service.Add(
                    _assetPath,
                    _assetGuid,
                    _transformLocalFileId,
                    ComponentKind,
                    _beforeSha256,
                    _beforeMetaSha256,
                    false),
                "Transform ID 不能冒充当根 ID。");
            AssertPrefabAndMetaUnchanged();
        }

        [Test]
        public void Add_InvalidTextInputsAreRejectedBeforeTouchingAsset()
        {
            AssertRejected(
                UnityCoreErrorCode.InvalidArgument,
                () => _service.Add(
                    _assetPath,
                    "g" + _assetGuid.Substring(1),
                    _rootLocalFileId,
                    ComponentKind,
                    _beforeSha256,
                    _beforeMetaSha256,
                    true),
                "非十六进制 GUID 必须拒绝。");

            AssertRejected(
                UnityCoreErrorCode.InvalidArgument,
                () => _service.Add(
                    _assetPath,
                    _assetGuid,
                    "0",
                    ComponentKind,
                    _beforeSha256,
                    _beforeMetaSha256,
                    true),
                "零本地 ID 必须拒绝。");

            AssertRejected(
                UnityCoreErrorCode.InvalidArgument,
                () => _service.Add(
                    _assetPath,
                    _assetGuid,
                    _rootLocalFileId,
                    ComponentKind,
                    _beforeSha256.Substring(1),
                    _beforeMetaSha256,
                    true),
                "长度错误的 SHA 必须拒绝。");

            AssertRejected(
                UnityCoreErrorCode.InvalidArgument,
                () => _service.Add(
                    _assetPath,
                    _assetGuid,
                    _rootLocalFileId,
                    ComponentKind,
                    _beforeSha256,
                    _beforeMetaSha256.Substring(1),
                    true),
                "长度错误的 meta SHA 必须拒绝。");

            AssertRejected(
                UnityCoreErrorCode.InvalidArgument,
                () => _service.Add(
                    "Assets/../Escape.prefab",
                    _assetGuid,
                    _rootLocalFileId,
                    ComponentKind,
                    _beforeSha256,
                    _beforeMetaSha256,
                    true),
                "越出 Assets 的路径必须拒绝。");

            AssertPrefabAndMetaUnchanged();
        }

        [Test]
        public void Add_UnsupportedComponentKindIsRejectedWithoutTouchingFile()
        {
            string[] unsupportedKinds =
            {
                null,
                string.Empty,
                "BoxCollider",
                "boxcollider",
                "sphereCollider",
                "UnityEngine.BoxCollider"
            };

            for (int index = 0; index < unsupportedKinds.Length; index++)
            {
                string kind = unsupportedKinds[index];
                AssertRejected(
                    UnityCoreErrorCode.InvalidArgument,
                    () => _service.Add(
                        _assetPath,
                        _assetGuid,
                        _rootLocalFileId,
                        kind,
                        _beforeSha256,
                        _beforeMetaSha256,
                        false),
                    "非规范组件种类必须拒绝：<" + (kind ?? "null") + ">");
                AssertPrefabAndMetaUnchanged();
            }
        }

        [Test]
        public void Add_MissingAssetIsRejectedWithoutChangingValidFixture()
        {
            AssertRejected(
                UnityCoreErrorCode.AssetNotFound,
                () => _service.Add(
                    _fixture.AssetFolderPath + "/Missing.prefab",
                    _assetGuid,
                    _rootLocalFileId,
                    ComponentKind,
                    _beforeSha256,
                    _beforeMetaSha256,
                    false),
                "缺失资产必须报 AssetNotFound。");
            AssertPrefabAndMetaUnchanged();
        }

        [TestCase("child")]
        [TestCase("existing-box-collider")]
        [TestCase("extra-sphere-collider")]
        [TestCase("nested-prefab")]
        [TestCase("variant")]
        public void Add_UnsupportedShapeIsRejectedWithoutTouchingFile(string shape)
        {
            string assetPath = CreateUnsupportedFixture(shape);
            ReadRootIdentity(assetPath, out string assetGuid, out string rootLocalFileId);
            string sha256 = TestAssetFixture.ComputeFileSha256(assetPath);
            byte[] beforeBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(assetPath));
            byte[] metaBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(assetPath) + ".meta");
            string metaSha256 = TestAssetFixture.ComputeSha256(metaBytes);

            AssertRejected(
                UnityCoreErrorCode.InvalidAsset,
                () => _service.Add(
                    assetPath,
                    assetGuid,
                    rootLocalFileId,
                    ComponentKind,
                    sha256,
                    metaSha256,
                    false),
                "不支持形态必须报 InvalidAsset：" + shape);

            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(assetPath)),
                Is.EqualTo(beforeBytes),
                "拒绝路径不得改变 Prefab 字节：" + shape);
            Assert.That(
                TestAssetFixture.ComputeFileSha256(assetPath),
                Is.EqualTo(sha256),
                "拒绝路径不得改变 Prefab SHA：" + shape);
            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(assetPath) + ".meta"),
                Is.EqualTo(metaBytes),
                "拒绝路径不得改变 meta 字节：" + shape);
            Assert.That(
                TestAssetFixture.ComputeFileSha256(assetPath + ".meta"),
                Is.EqualTo(metaSha256),
                "拒绝路径不得改变 meta SHA：" + shape);
        }

        /// <summary>
        /// 构造各反例的最外层 Prefab。Variant 夹具会先自证类型确为 Variant，
        /// 避免测试因夹具退化成普通 Prefab 而失去覆盖意义。
        /// </summary>
        private string CreateUnsupportedFixture(string shape)
        {
            if (string.Equals(shape, "child", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab("ChildShape.prefab", "ChildShape", 1);
            }

            if (string.Equals(shape, "existing-box-collider", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "ExistingCollider.prefab",
                    "ExistingCollider",
                    0,
                    true,
                    root => root.AddComponent<BoxCollider>());
            }

            if (string.Equals(shape, "extra-sphere-collider", StringComparison.Ordinal))
            {
                return _fixture.CreatePrefab(
                    "ExtraSphereCollider.prefab",
                    "ExtraSphereCollider",
                    0,
                    true,
                    root => root.AddComponent<SphereCollider>());
            }

            if (string.Equals(shape, "nested-prefab", StringComparison.Ordinal))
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
                    Assert.That(
                        PrefabUtility.SaveAsPrefabAsset(outerRoot, outerAssetPath),
                        Is.Not.Null,
                        "无法保存含嵌套实例的测试 Prefab。");
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(outerRoot);
                }

                AssetDatabase.ImportAsset(outerAssetPath, ImportAssetOptions.ForceSynchronousImport);
                return outerAssetPath;
            }

            if (string.Equals(shape, "variant", StringComparison.Ordinal))
            {
                string baseAssetPath = _fixture.CreatePrefab("VariantBase.prefab", "VariantBase", 0);
                string variantAssetPath = _fixture.AssetFolderPath + "/VariantTarget.prefab";
                GameObject baseAsset = AssetDatabase.LoadAssetAtPath<GameObject>(baseAssetPath);
                Assert.That(baseAsset, Is.Not.Null, "无法加载 Variant 基 Prefab。");
                GameObject instance = (GameObject)PrefabUtility.InstantiatePrefab(baseAsset);
                try
                {
                    Assert.That(
                        PrefabUtility.SaveAsPrefabAsset(instance, variantAssetPath),
                        Is.Not.Null,
                        "无法保存 Variant 测试 Prefab。");
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(instance);
                }

                AssetDatabase.ImportAsset(variantAssetPath, ImportAssetOptions.ForceSynchronousImport);
                GameObject variantRoot = AssetDatabase.LoadAssetAtPath<GameObject>(variantAssetPath);
                Assert.That(variantRoot, Is.Not.Null);
                Assert.That(
                    PrefabUtility.GetPrefabAssetType(variantRoot),
                    Is.EqualTo(PrefabAssetType.Variant),
                    "Variant 反例夹具必须真的是 Variant。");
                return variantAssetPath;
            }

            throw new ArgumentOutOfRangeException(nameof(shape), shape, "未知的不支持形态测试夹具。");
        }

        /// <summary>独立核对 Prefab 与 meta 的字节及摘要，返回刚从磁盘核实的 Prefab SHA 供收据使用。</summary>
        private string AssertPrefabAndMetaUnchanged()
        {
            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath)),
                Is.EqualTo(_beforeBytes),
                "Prefab 字节必须保持写前原样。");
            string actualSha256 = TestAssetFixture.ComputeFileSha256(_assetPath);
            Assert.That(
                actualSha256,
                Is.EqualTo(_beforeSha256),
                "Prefab SHA 必须保持写前原样。");
            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath) + ".meta"),
                Is.EqualTo(_beforeMetaBytes),
                "meta 字节必须保持写前原样。");
            Assert.That(
                TestAssetFixture.ComputeFileSha256(_assetPath + ".meta"),
                Is.EqualTo(_beforeMetaSha256),
                "meta SHA 必须保持写前原样。");
            return actualSha256;
        }

        private static void AssertRejected(
            UnityCoreErrorCode expectedCode,
            Action action,
            string because)
        {
            UnityCoreException exception = Assert.Throws<UnityCoreException>(() => action(), because);
            Assert.That(exception.Code, Is.EqualTo(expectedCode), because);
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

        /// <summary>读取根 Transform 的持久 ID；它必须与根属于同一资产但是不同锚。</summary>
        private static void ReadTransformIdentity(
            string assetPath,
            out string assetGuid,
            out string localFileId)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);
            Transform transform = root.transform;
            Assert.That(
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(
                    transform,
                    out string guid,
                    out long localId),
                Is.True,
                "无法读取测试 Prefab 的 Transform 标识：" + assetPath);
            Assert.That(localId, Is.Not.EqualTo(0), "Transform 本地 ID 不应为零：" + assetPath);

            assetGuid = guid.ToLowerInvariant();
            localFileId = localId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>要求根上恰有一个 BoxCollider，并返回其同资产持久本地 ID。</summary>
        private static string ReadSingleBoxColliderIdentity(string assetPath, string expectedAssetGuid)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);
            BoxCollider[] colliders = root.GetComponents<BoxCollider>();
            Assert.That(colliders.Length, Is.EqualTo(1), "根上必须恰有一个 BoxCollider：" + assetPath);
            Assert.That(
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(
                    colliders[0],
                    out string guid,
                    out long localId),
                Is.True,
                "无法读取 BoxCollider 标识：" + assetPath);
            Assert.That(guid.ToLowerInvariant(), Is.EqualTo(expectedAssetGuid));
            Assert.That(localId, Is.Not.EqualTo(0));
            return localId.ToString(CultureInfo.InvariantCulture);
        }

        private static int ReadBoxColliderCount(string assetPath)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);
            return root.GetComponents<BoxCollider>().Length;
        }

        /// <summary>定位写后唯一的 !u!65 文档锚，并输出文档起始字符下标。</summary>
        private static string ReadUniqueBoxColliderAnchor(string text, out int documentStart)
        {
            int first = text.IndexOf(ColliderDocumentPrefix, StringComparison.Ordinal);
            Assert.That(first, Is.GreaterThanOrEqualTo(0), "写后磁盘文本没有 BoxCollider 文档。");
            Assert.That(
                text.IndexOf(
                    ColliderDocumentPrefix,
                    first + ColliderDocumentPrefix.Length,
                    StringComparison.Ordinal),
                Is.EqualTo(-1),
                "写后磁盘文本包含多个 BoxCollider 文档。");

            int lineEnd = text.IndexOf('\n', first);
            Assert.That(lineEnd, Is.GreaterThan(first), "BoxCollider 文档头缺少换行。");
            documentStart = first;
            return text.Substring(
                first + ColliderDocumentPrefix.Length,
                lineEnd - first - ColliderDocumentPrefix.Length).TrimEnd('\r');
        }

        /// <summary>
        /// 独立的默认 BoxCollider 文本黄金样本；字段顺序和取值来自冻结探针，
        /// 不读取生产守卫的期望数组。
        /// </summary>
        private static string BuildDefaultBoxColliderDocument(string colliderLocalFileId, string rootLocalFileId)
        {
            return string.Join(
                "\n",
                ColliderDocumentPrefix + colliderLocalFileId,
                "BoxCollider:",
                "  m_ObjectHideFlags: 0",
                "  m_CorrespondingSourceObject: {fileID: 0}",
                "  m_PrefabInstance: {fileID: 0}",
                "  m_PrefabAsset: {fileID: 0}",
                "  m_GameObject: {fileID: " + rootLocalFileId + "}",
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
                "  m_Center: {x: 0, y: 0, z: 0}");
        }

        /// <summary>
        /// 独立核对根 GameObject 的组件槽位：恰好两个，顺序为既有 Transform 在前、新增
        /// BoxCollider 在后。不能只数新增槽位存在，否则漏掉旧槽位被重排或重复也仍会通过。
        /// </summary>
        private static void AssertRootComponentSlots(
            string text,
            string transformLocalFileId,
            string colliderLocalFileId)
        {
            Assert.That(IsCanonicalNonZeroLocalFileId(transformLocalFileId), Is.True);
            Assert.That(IsCanonicalNonZeroLocalFileId(colliderLocalFileId), Is.True);
            Assert.That(
                CountOccurrences(text, "  m_Component:\n"),
                Is.EqualTo(1),
                "写后必须恰有一个 GameObject 组件槽位列表。");
            Assert.That(
                CountOccurrences(text, ComponentEntryPrefix),
                Is.EqualTo(2),
                "写后根对象必须恰有两个组件槽位。");

            string transformSlot =
                "  - component: {fileID: " + transformLocalFileId + "}";
            string colliderSlot =
                "  - component: {fileID: " + colliderLocalFileId + "}";
            Assert.That(
                CountOccurrences(text, transformSlot),
                Is.EqualTo(1),
                "既有 Transform 槽位必须唯一保留。");
            Assert.That(
                CountOccurrences(text, colliderSlot),
                Is.EqualTo(1),
                "新增 BoxCollider 槽位必须唯一。");

            int componentsIndex = text.IndexOf("  m_Component:\n", StringComparison.Ordinal);
            Assert.That(componentsIndex, Is.GreaterThanOrEqualTo(0));
            string expectedSlotBlock =
                "  m_Component:\n" + transformSlot + "\n" + colliderSlot + "\n";
            Assert.That(
                text.Substring(componentsIndex, expectedSlotBlock.Length),
                Is.EqualTo(expectedSlotBlock),
                "根槽位必须按既有 Transform、新增 BoxCollider 的顺序紧邻排列。");
        }

        /// <summary>
        /// 测试侧独立删除唯一新增的根槽位整行和文件末尾唯一 BoxCollider 文档。
        /// 先以严格 UTF-8 解码取得字符边界，再把边界换算回原文件字节偏移，最后只复制
        /// 未被删除的原始字节区间；不从行数组重新拼 YAML，也不调用生产重建逻辑。
        /// </summary>
        private static byte[] RemoveAddedSegments(byte[] afterBytes, string colliderLocalFileId)
        {
            Assert.That(afterBytes, Is.Not.Null.And.Not.Empty);
            UTF8Encoding strictUtf8 = new UTF8Encoding(false, true);
            string text = strictUtf8.GetString(afterBytes);
            Assert.That(
                strictUtf8.GetByteCount(text),
                Is.EqualTo(afterBytes.Length),
                "重建前必须确认文本与原始字节是无 BOM、无额外编码差异的一一对应。");

            string colliderSlot =
                "  - component: {fileID: " + colliderLocalFileId + "}";
            Assert.That(
                CountOccurrences(text, colliderSlot),
                Is.EqualTo(1),
                "待删除的新增根槽位必须唯一。");

            int slotCharacterStart = text.IndexOf(colliderSlot, StringComparison.Ordinal);
            Assert.That(slotCharacterStart, Is.GreaterThanOrEqualTo(0));
            int slotLineStart = slotCharacterStart == 0
                ? 0
                : text.LastIndexOf('\n', slotCharacterStart - 1) + 1;
            Assert.That(
                slotLineStart,
                Is.EqualTo(slotCharacterStart),
                "新增槽位必须从整行起始处开始，不能删除既有行的片段。");

            int slotLineBreak = text.IndexOf(
                '\n',
                slotCharacterStart + colliderSlot.Length);
            Assert.That(slotLineBreak, Is.GreaterThan(slotCharacterStart));
            string observedSlotLine = text.Substring(
                slotCharacterStart,
                slotLineBreak - slotCharacterStart).TrimEnd('\r');
            Assert.That(
                observedSlotLine,
                Is.EqualTo(colliderSlot),
                "新增槽位整行不得夹带其他内容。");

            string observedColliderId = ReadUniqueBoxColliderAnchor(
                text,
                out int colliderDocumentStart);
            Assert.That(
                observedColliderId,
                Is.EqualTo(colliderLocalFileId),
                "待删除文档锚必须与新增根槽位指向同一组件。");
            Assert.That(
                colliderDocumentStart,
                Is.GreaterThan(slotLineBreak),
                "新增 BoxCollider 文档必须位于根槽位之后。");
            Assert.That(
                colliderDocumentStart == 0 || text[colliderDocumentStart - 1] == '\n',
                Is.True,
                "新增 BoxCollider 文档必须从独立行开始。");
            Assert.That(
                text.IndexOf(
                    "\n--- ",
                    colliderDocumentStart + ColliderDocumentPrefix.Length,
                    StringComparison.Ordinal),
                Is.EqualTo(-1),
                "新增 BoxCollider 必须是文件末尾唯一追加的 YAML 文档。");
            Assert.That(
                text.EndsWith(
                    "  m_Center: {x: 0, y: 0, z: 0}\n",
                    StringComparison.Ordinal),
                Is.True,
                "新增 BoxCollider 文档必须完整终止于冻结默认字段。");

            int slotCharacterEnd = slotLineBreak + 1;
            int slotByteStart = strictUtf8.GetByteCount(text.Substring(0, slotCharacterStart));
            int slotByteEnd = strictUtf8.GetByteCount(text.Substring(0, slotCharacterEnd));
            int documentByteStart =
                strictUtf8.GetByteCount(text.Substring(0, colliderDocumentStart));
            Assert.That(documentByteStart, Is.GreaterThan(slotByteEnd));

            int prefixLength = slotByteStart;
            int middleLength = documentByteStart - slotByteEnd;
            byte[] reconstructed = new byte[prefixLength + middleLength];
            Buffer.BlockCopy(afterBytes, 0, reconstructed, 0, prefixLength);
            Buffer.BlockCopy(
                afterBytes,
                slotByteEnd,
                reconstructed,
                prefixLength,
                middleLength);
            return reconstructed;
        }

        /// <summary>按序统计非重叠文本出现次数，用于证明文档、槽位和字段的唯一性。</summary>
        private static int CountOccurrences(string text, string needle)
        {
            if (text == null)
            {
                throw new ArgumentNullException(nameof(text));
            }

            if (string.IsNullOrEmpty(needle))
            {
                throw new ArgumentException("待统计文本不能为空。", nameof(needle));
            }

            int count = 0;
            int searchStart = 0;
            while (searchStart <= text.Length - needle.Length)
            {
                int found = text.IndexOf(needle, searchStart, StringComparison.Ordinal);
                if (found < 0)
                {
                    break;
                }

                count++;
                searchStart = found + needle.Length;
            }

            return count;
        }

        /// <summary>测试侧独立判断十进制 long 的规范非零形式，不调用生产输入校验器。</summary>
        private static bool IsCanonicalNonZeroLocalFileId(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                !long.TryParse(
                    value,
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out long parsed) ||
                parsed == 0)
            {
                return false;
            }

            return string.Equals(
                value,
                parsed.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        }

        /// <summary>生成同格式但不同的非零本地 ID，用于错误根身份的前置条件测试。</summary>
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
