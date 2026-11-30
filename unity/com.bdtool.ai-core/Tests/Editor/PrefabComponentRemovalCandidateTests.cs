using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore.Tests
{
    /// <summary>
    /// M11.7 默认 BoxCollider 删除候选的 EditMode 有界契约测试。
    /// 测试先用 Unity 保存仅含 Transform 的真实 Prefab 并捕获原始字节，再通过隔离内容
    /// 添加默认 BoxCollider；候选必须从添加后的字节逐字节还原前者。所有调用还须核对
    /// 源文件与 meta 字节、输入数组及已加载组件状态未改变；这些观察不单独证明实现没有读取文件。
    /// </summary>
    /// <remarks>
    /// 测试程序集没有 InternalsVisibleTo，因此像现有 AddGuardTests 一样通过精确反射签名
    /// 调用 internal 方法，不为测试放宽生产可见性。测试侧只使用字符串定位与 AssetDatabase
    /// 持久身份读取，不复制生产 YAML 布局解析器。
    /// </remarks>
    [TestFixture]
    public sealed class PrefabComponentRemovalCandidateTests
    {
        private const string SupportedUnityVersion = "6000.6.0f1";
        private const string GuardTypeName = "BDTool.UnityCore.PrefabComponentAddDiskGuard";
        private const string CandidateMethodName = "BuildDefaultBoxColliderRemovalCandidate";
        private const string AssetFileName = "RemovalCandidate.prefab";
        private const string RootObjectName = "RemovalCandidate_中文";
        private const string LiteralChineseRootName = "根对象_中文多字节";
        private const string GameObjectDocumentPrefix = "--- !u!1 &";
        private const string TransformDocumentPrefix = "--- !u!4 &";
        private const string ColliderDocumentPrefix = "--- !u!65 &";
        private const int MaxCandidateBytes = 16 * 1024 * 1024;

        private static readonly UTF8Encoding s_strictUtf8 = new UTF8Encoding(false, true);

        private TestAssetFixture _fixture;
        private MethodInfo _candidateMethod;
        private string _assetPath;
        private string _assetGuid;
        private string _rootLocalFileId;
        private string _transformLocalFileId;
        private string _colliderLocalFileId;
        private byte[] _transformOnlyBytes;
        private byte[] _withColliderBytes;
        private byte[] _sourceFileSnapshot;
        private byte[] _metaSnapshot;
        private GameObject _loadedRoot;
        private Transform _loadedTransform;
        private BoxCollider _loadedCollider;

        /// <summary>
        /// 默认 BoxCollider 的冻结文本和重建字节证据只在 Unity 6000.6.0f1 上取得。
        /// 其他 Editor 标记 Inconclusive，避免把未验证的平台序列化差异误报为实现失败。
        /// </summary>
        [OneTimeSetUp]
        public void RequireVerifiedEditorAndCandidateMethod()
        {
            Assume.That(
                Application.unityVersion,
                Is.EqualTo(SupportedUnityVersion),
                "M11.7 删除候选测试只在已冻结默认序列化文本的 Unity 6000.6.0f1 上执行。");
            _candidateMethod = GetCandidateMethod();
        }

        [SetUp]
        public void SetUp()
        {
            _fixture = new TestAssetFixture();
            _assetPath = _fixture.CreatePrefab(AssetFileName, RootObjectName, 0);
            _transformOnlyBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath));
            ReadRootIdentity(_assetPath, out _assetGuid, out string transformOnlyRootId);
            ReadTransformIdentity(_assetPath, out string transformOnlyGuid, out string transformOnlyTransformId);
            Assert.That(transformOnlyGuid, Is.EqualTo(_assetGuid), "Transform 必须与根属于同一资产。");

            AddDefaultBoxColliderWithUnity(_assetPath);
            AssetDatabase.ImportAsset(_assetPath, ImportAssetOptions.ForceSynchronousImport);

            _withColliderBytes = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath));
            _sourceFileSnapshot = (byte[]) _withColliderBytes.Clone();
            _metaSnapshot = File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath) + ".meta");

            ReadRootIdentity(_assetPath, out string savedGuid, out _rootLocalFileId);
            ReadTransformIdentity(_assetPath, out string savedTransformGuid, out _transformLocalFileId);
            _colliderLocalFileId = ReadSingleBoxColliderIdentity(_assetPath, savedGuid);

            Assert.That(savedGuid, Is.EqualTo(_assetGuid), "添加组件不得改变资产 GUID。");
            Assert.That(savedTransformGuid, Is.EqualTo(_assetGuid), "Transform 必须与根属于同一资产。");
            Assert.That(_rootLocalFileId, Is.EqualTo(transformOnlyRootId), "添加组件不得改变根持久 ID。");
            Assert.That(
                _transformLocalFileId,
                Is.EqualTo(transformOnlyTransformId),
                "添加组件不得改变 Transform 持久 ID。");
            Assert.That(_rootLocalFileId, Is.Not.EqualTo(_transformLocalFileId));
            Assert.That(_colliderLocalFileId, Is.Not.EqualTo(_rootLocalFileId));
            Assert.That(_colliderLocalFileId, Is.Not.EqualTo(_transformLocalFileId));
            Assert.That(_withColliderBytes, Is.Not.EqualTo(_transformOnlyBytes));

            // 持久 ID 与磁盘文档锚独立互证，避免只验证 AssetDatabase 缓存。
            string sourceText = s_strictUtf8.GetString(_withColliderBytes);
            Assert.That(
                ReadUniqueDocumentAnchor(sourceText, GameObjectDocumentPrefix),
                Is.EqualTo(_rootLocalFileId));
            Assert.That(
                ReadUniqueDocumentAnchor(sourceText, TransformDocumentPrefix),
                Is.EqualTo(_transformLocalFileId));
            Assert.That(
                ReadUniqueDocumentAnchor(sourceText, ColliderDocumentPrefix),
                Is.EqualTo(_colliderLocalFileId));

            _loadedRoot = AssetDatabase.LoadAssetAtPath<GameObject>(_assetPath);
            Assert.That(_loadedRoot, Is.Not.Null, "无法加载用于副作用核对的 Prefab。");
            _loadedTransform = _loadedRoot.transform;
            _loadedCollider = _loadedRoot.GetComponent<BoxCollider>();
            Assert.That(_loadedRoot.GetComponents<Component>().Length, Is.EqualTo(2));
            AssertDefaultCollider(_loadedCollider, "夹具必须由 Unity 添加默认 BoxCollider。");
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
        public void Candidate_RealPrefabReconstructsTransformOnlyBytesWithoutSideEffects()
        {
            byte[] candidate = InvokeCandidate(
                _withColliderBytes,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId);

            Assert.That(
                candidate,
                Is.EqualTo(_transformOnlyBytes),
                "删除唯一根槽位和末尾默认 BoxCollider 后必须逐字节还原 Transform-only 基线。");
            Assert.That(
                TestAssetFixture.ComputeSha256(candidate),
                Is.EqualTo(TestAssetFixture.ComputeSha256(_transformOnlyBytes)),
                "候选 SHA 必须与创建时的原始 Prefab SHA 一致。");
            AssertSourceAndLoadedStateUnchanged();
        }

        /// <summary>
        /// 三个持久 ID 分别失配时都必须归入前置条件失败，而不是把畸形输入或身份冲突
        /// 混成同一错误码。每个 TestCase 都使用新的真实 Prefab，避免失败状态串联。
        /// </summary>
        [TestCase("root")]
        [TestCase("transform")]
        [TestCase("collider")]
        public void Candidate_WrongExpectedIdIsRejectedAsPreconditionFailure(string identity)
        {
            string rootLocalFileId = _rootLocalFileId;
            string transformLocalFileId = _transformLocalFileId;
            string colliderLocalFileId = _colliderLocalFileId;
            if (string.Equals(identity, "root", StringComparison.Ordinal))
            {
                rootLocalFileId = ShiftLocalFileId(
                    _rootLocalFileId,
                    _transformLocalFileId,
                    _colliderLocalFileId);
            }
            else if (string.Equals(identity, "transform", StringComparison.Ordinal))
            {
                transformLocalFileId = ShiftLocalFileId(
                    _transformLocalFileId,
                    _rootLocalFileId,
                    _colliderLocalFileId);
            }
            else
            {
                colliderLocalFileId = ShiftLocalFileId(
                    _colliderLocalFileId,
                    _rootLocalFileId,
                    _transformLocalFileId);
            }

            AssertCandidateRejected(
                UnityCoreErrorCode.PreconditionFailed,
                _withColliderBytes,
                _assetPath,
                rootLocalFileId,
                transformLocalFileId,
                colliderLocalFileId,
                "错误 " + identity + " 持久 ID 必须报 PreconditionFailed。");
            AssertSourceAndLoadedStateUnchanged();
        }

        [Test]
        public void Candidate_NonDefaultColliderIsRejectedAsInvalidAssetWithoutSideEffects()
        {
            // 只改内存副本，磁盘仍是默认值；若实现偷读磁盘，这条会错误地成功。
            byte[] nonDefault = ReplaceExactlyOnce(
                _withColliderBytes,
                "  m_Size: {x: 1, y: 1, z: 1}",
                "  m_Size: {x: 2, y: 1, z: 1}");

            AssertCandidateRejected(
                UnityCoreErrorCode.InvalidAsset,
                nonDefault,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId,
                "非默认 BoxCollider 字段必须报 InvalidAsset。");
            AssertSourceAndLoadedStateUnchanged();
        }

        [Test]
        public void Candidate_MissingOrUnknownShapeIsRejectedAsInvalidAssetWithoutSideEffects()
        {
            // Transform-only 字节缺少待删除组件，不能作为删除候选输入。
            AssertCandidateRejected(
                UnityCoreErrorCode.InvalidAsset,
                _transformOnlyBytes,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId,
                "缺少 BoxCollider 的形态必须报 InvalidAsset。");

            // 类号仍为 65，但类型行改成未知组件，验证守卫不能只凭文档头放行。
            byte[] unknownType = ReplaceExactlyOnce(
                _withColliderBytes,
                "BoxCollider:",
                "SphereCollider:");
            AssertCandidateRejected(
                UnityCoreErrorCode.InvalidAsset,
                unknownType,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId,
                "未知组件文档类型必须报 InvalidAsset。");
            AssertSourceAndLoadedStateUnchanged();
        }

        [Test]
        public void Candidate_NonYamlBinaryIsRejectedAsInvalidAssetWithoutSideEffects()
        {
            // 这些字节本身是合法 UTF-8，但不是 Unity YAML，覆盖编码通过后的形态拒绝。
            byte[] binary = { 0x42, 0x49, 0x4E, 0x00, 0x01, 0x02, 0x03 };
            AssertCandidateRejected(
                UnityCoreErrorCode.InvalidAsset,
                binary,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId,
                "非 YAML 二进制内容必须报 InvalidAsset。");
            AssertSourceAndLoadedStateUnchanged();
        }

        [Test]
        public void Candidate_InvalidUtf8IsRejectedAsInvalidAssetWithoutSideEffects()
        {
            // 0xC3 后必须跟 0x80-0xBF，0x28 构成非法双字节序列。
            byte[] invalidUtf8 =
            {
                (byte) '%', (byte) 'Y', (byte) 'A', (byte) 'M', (byte) 'L', (byte) ' ',
                (byte) '1', (byte) '.', (byte) '1', (byte) '\n', 0xC3, 0x28
            };
            AssertCandidateRejected(
                UnityCoreErrorCode.InvalidAsset,
                invalidUtf8,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId,
                "无效 UTF-8 必须报 InvalidAsset。");
            AssertSourceAndLoadedStateUnchanged();
        }

        [Test]
        public void Candidate_NullEmptyOrOversizedInputIsRejectedAsInvalidAssetWithoutSideEffects()
        {
            AssertCandidateRejected(
                UnityCoreErrorCode.InvalidAsset,
                null,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId,
                "null 输入必须报 InvalidAsset。");
            AssertCandidateRejected(
                UnityCoreErrorCode.InvalidAsset,
                new byte[0],
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId,
                "空输入必须报 InvalidAsset。");

            // 超限字节在解码或解析前就应被有界检查拒绝，不把 16 MiB 文本交给解析器。
            byte[] oversized = new byte[MaxCandidateBytes + 1];
            AssertCandidateRejected(
                UnityCoreErrorCode.InvalidAsset,
                oversized,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId,
                "超限输入必须报 InvalidAsset。");
            AssertSourceAndLoadedStateUnchanged();
        }

        [Test]
        public void Candidate_PreservesLiteralChineseAndCrLfByteOffsetsWithoutSideEffects()
        {
            // Unity 可能转义序列化对象名；这里不依赖其输出，分别替换两份内存快照的
            // 唯一根 m_Name 行，再统一转为 CRLF，确保字面中文真实位于被删除尾文档之前。
            byte[] crLfSource = InsertLiteralChineseRootNameAndConvertToCrLf(_withColliderBytes);
            byte[] crLfBaseline = InsertLiteralChineseRootNameAndConvertToCrLf(_transformOnlyBytes);

            AssertLiteralChineseCrLfLayout(crLfSource, "删除候选输入");
            AssertLiteralChineseCrLfLayout(crLfBaseline, "Transform-only 基线");
            AssertLiteralChinesePrecedesRemovedCollider(crLfSource);

            byte[] candidate = InvokeCandidate(
                crLfSource,
                _assetPath,
                _rootLocalFileId,
                _transformLocalFileId,
                _colliderLocalFileId);
            Assert.That(
                candidate,
                Is.EqualTo(crLfBaseline),
                "字面中文与 CRLF 输入必须逐字节还原对应基线，不能按字符偏移删除尾文档。");
            AssertSourceAndLoadedStateUnchanged();
        }

        /// <summary>用真实 Unity Prefab 流程添加组件，不手工拼 YAML。</summary>
        private static void AddDefaultBoxColliderWithUnity(string assetPath)
        {
            GameObject prefabContents = null;
            try
            {
                prefabContents = PrefabUtility.LoadPrefabContents(assetPath);
                Assert.That(prefabContents, Is.Not.Null, "LoadPrefabContents 必须返回根对象。");
                Assert.That(
                    prefabContents.GetComponents<Component>().Length,
                    Is.EqualTo(1),
                    "添加前隔离内容必须只有 Transform。");

                BoxCollider added = prefabContents.AddComponent<BoxCollider>();
                AssertDefaultCollider(added, "Unity 添加的组件必须是默认 BoxCollider。");
                Assert.That(
                    PrefabUtility.SaveAsPrefabAsset(prefabContents, assetPath),
                    Is.Not.Null,
                    "保存含默认 BoxCollider 的 Prefab 必须成功。");
            }
            finally
            {
                if (prefabContents != null)
                {
                    PrefabUtility.UnloadPrefabContents(prefabContents);
                }
            }
        }

        /// <summary>按精确冻结签名定位 internal 静态方法，避免放宽生产程序集可见性。</summary>
        private static MethodInfo GetCandidateMethod()
        {
            Type guardType = typeof(PrefabComponentAddService).Assembly.GetType(
                GuardTypeName,
                false);
            Assert.That(guardType, Is.Not.Null, "未找到 M11.7 磁盘守卫类型：" + GuardTypeName);

            MethodInfo method = guardType.GetMethod(
                CandidateMethodName,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[]
                {
                    typeof(byte[]),
                    typeof(string),
                    typeof(string),
                    typeof(string),
                    typeof(string)
                },
                null);
            Assert.That(method, Is.Not.Null, "未找到冻结的删除候选方法：" + CandidateMethodName);
            Assert.That(method.ReturnType, Is.EqualTo(typeof(byte[])));
            return method;
        }

        private byte[] InvokeCandidate(
            byte[] sourceBytes,
            string assetPath,
            string rootLocalFileId,
            string transformLocalFileId,
            string colliderLocalFileId)
        {
            byte[] inputSnapshot = sourceBytes == null ? null : (byte[]) sourceBytes.Clone();
            try
            {
                object result = _candidateMethod.Invoke(
                    null,
                    new object[]
                    {
                        sourceBytes,
                        assetPath,
                        rootLocalFileId,
                        transformLocalFileId,
                        colliderLocalFileId
                    });
                Assert.That(result, Is.TypeOf<byte[]>(), "删除候选必须返回 byte[]。");
                return (byte[]) result;
            }
            finally
            {
                if (inputSnapshot != null)
                {
                    Assert.That(
                        sourceBytes,
                        Is.EqualTo(inputSnapshot),
                        "删除候选不得改写调用方传入的字节数组。");
                }
            }
        }

        private void AssertCandidateRejected(
            UnityCoreErrorCode expectedCode,
            byte[] sourceBytes,
            string assetPath,
            string rootLocalFileId,
            string transformLocalFileId,
            string colliderLocalFileId,
            string because)
        {
            TargetInvocationException exception = Assert.Throws<TargetInvocationException>(
                () => InvokeCandidate(
                    sourceBytes,
                    assetPath,
                    rootLocalFileId,
                    transformLocalFileId,
                    colliderLocalFileId),
                because);
            Assert.That(exception.InnerException, Is.TypeOf<UnityCoreException>(), because);
            Assert.That(
                ((UnityCoreException) exception.InnerException).Code,
                Is.EqualTo(expectedCode),
                because);
        }

        /// <summary>核对候选调用前后的磁盘、meta、输入数组与已加载组件均保持原样。</summary>
        private void AssertSourceAndLoadedStateUnchanged()
        {
            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath)),
                Is.EqualTo(_sourceFileSnapshot),
                "候选调用不得改变源 Prefab 字节。");
            Assert.That(
                File.ReadAllBytes(TestAssetFixture.ToAbsolutePath(_assetPath) + ".meta"),
                Is.EqualTo(_metaSnapshot),
                "候选调用不得改变 .meta 字节。");

            GameObject currentRoot = AssetDatabase.LoadAssetAtPath<GameObject>(_assetPath);
            Assert.That(currentRoot, Is.SameAs(_loadedRoot), "已加载根对象不应被重新导入或替换。");
            Assert.That(currentRoot.transform, Is.SameAs(_loadedTransform));
            Component[] components = currentRoot.GetComponents<Component>();
            Assert.That(components.Length, Is.EqualTo(2), "已加载组件数量不应变化。");
            Assert.That(Array.IndexOf(components, _loadedCollider), Is.GreaterThanOrEqualTo(0));

            BoxCollider[] colliders = currentRoot.GetComponents<BoxCollider>();
            Assert.That(colliders.Length, Is.EqualTo(1), "已加载 BoxCollider 不应被移除或复制。");
            Assert.That(colliders[0], Is.SameAs(_loadedCollider));
            AssertDefaultCollider(colliders[0], "已加载 BoxCollider 的默认值不应变化。");
        }

        /// <summary>从目标路径的已导入根读取持久 GUID 与本地文件 ID。</summary>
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

        /// <summary>读取根 Transform 的持久 ID，要求与根属于同一资产但锚不同。</summary>
        private static void ReadTransformIdentity(
            string assetPath,
            out string assetGuid,
            out string localFileId)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);
            Assert.That(
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(
                    root.transform,
                    out string guid,
                    out long localId),
                Is.True,
                "无法读取 Transform 标识：" + assetPath);
            Assert.That(localId, Is.Not.EqualTo(0));

            assetGuid = guid.ToLowerInvariant();
            localFileId = localId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>要求根上恰有一个 BoxCollider，并返回其同资产持久本地 ID。</summary>
        private static string ReadSingleBoxColliderIdentity(string assetPath, string expectedAssetGuid)
        {
            GameObject root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            Assert.That(root, Is.Not.Null, "无法加载测试 Prefab：" + assetPath);
            BoxCollider[] colliders = root.GetComponents<BoxCollider>();
            Assert.That(colliders.Length, Is.EqualTo(1), "根上必须恰有一个 BoxCollider。");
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

        /// <summary>按唯一文档前缀读取磁盘锚，独立核对 AssetDatabase 持久 ID。</summary>
        private static string ReadUniqueDocumentAnchor(string text, string prefix)
        {
            Assert.That(
                CountOccurrences(text, prefix),
                Is.EqualTo(1),
                "测试 Prefab 必须恰有一个文档前缀：" + prefix);
            int start = text.IndexOf(prefix, StringComparison.Ordinal);
            int lineEnd = text.IndexOf('\n', start);
            Assert.That(start, Is.GreaterThanOrEqualTo(0));
            Assert.That(lineEnd, Is.GreaterThan(start));
            return text.Substring(start + prefix.Length, lineEnd - start - prefix.Length).TrimEnd('\r');
        }

        private static void AssertDefaultCollider(BoxCollider collider, string because)
        {
            Assert.That(collider, Is.Not.Null, because);
            Assert.That(collider.enabled, Is.True, because);
            Assert.That(collider.isTrigger, Is.False, because);
            Assert.That(collider.center, Is.EqualTo(Vector3.zero), because);
            Assert.That(collider.size, Is.EqualTo(Vector3.one), because);
            Assert.That(collider.sharedMaterial, Is.Null, because);
        }

        /// <summary>在严格 UTF-8 文本中替换唯一片段，再编码回字节；不解析 YAML。</summary>
        private static byte[] ReplaceExactlyOnce(byte[] source, string oldText, string newText)
        {
            Assert.That(source, Is.Not.Null.And.Not.Empty);
            string text = s_strictUtf8.GetString(source);
            Assert.That(
                CountOccurrences(text, oldText),
                Is.EqualTo(1),
                "待替换文本必须唯一：" + oldText);
            int start = text.IndexOf(oldText, StringComparison.Ordinal);
            string replaced = text.Substring(0, start) + newText + text.Substring(start + oldText.Length);
            byte[] result = s_strictUtf8.GetBytes(replaced);
            Assert.That(result, Is.Not.EqualTo(source), "反例替换必须实际改变输入。");
            return result;
        }

        /// <summary>仅把 LF 转成 CRLF，并先要求输入没有混用已有 CRLF。</summary>
        private static byte[] ConvertLfToCrLf(byte[] source)
        {
            string text = s_strictUtf8.GetString(source);
            Assert.That(text.IndexOf("\r\n", StringComparison.Ordinal), Is.EqualTo(-1));
            return s_strictUtf8.GetBytes(text.Replace("\n", "\r\n"));
        }

        /// <summary>替换唯一根 m_Name 行为字面中文，再把整份 LF 快照转为 CRLF。</summary>
        private static byte[] InsertLiteralChineseRootNameAndConvertToCrLf(byte[] source)
        {
            Assert.That(source, Is.Not.Null.And.Not.Empty);
            string text = s_strictUtf8.GetString(source);
            Assert.That(text.IndexOf("\r\n", StringComparison.Ordinal), Is.EqualTo(-1));

            const string namePrefix = "  m_Name: ";
            Assert.That(
                CountOccurrences(text, namePrefix),
                Is.EqualTo(1),
                "测试 Prefab 必须恰有一个根 m_Name 行。");
            int nameLineStart = text.IndexOf(namePrefix, StringComparison.Ordinal);
            int nameValueStart = nameLineStart + namePrefix.Length;
            int lineEnd = text.IndexOf('\n', nameValueStart);
            Assert.That(lineEnd, Is.GreaterThan(nameValueStart));

            int gameObjectStart = text.IndexOf(GameObjectDocumentPrefix, StringComparison.Ordinal);
            int transformStart = text.IndexOf(TransformDocumentPrefix, StringComparison.Ordinal);
            Assert.That(gameObjectStart, Is.GreaterThanOrEqualTo(0));
            Assert.That(nameLineStart, Is.GreaterThan(gameObjectStart));
            Assert.That(transformStart, Is.GreaterThan(nameLineStart));

            string replaced = text.Substring(0, nameValueStart) +
                LiteralChineseRootName +
                text.Substring(lineEnd);
            return ConvertLfToCrLf(s_strictUtf8.GetBytes(replaced));
        }

        /// <summary>要求快照确实含字面中文根名和 CRLF，而不是依赖 Unity 的转义写法。</summary>
        private static void AssertLiteralChineseCrLfLayout(byte[] source, string because)
        {
            string text = s_strictUtf8.GetString(source);
            Assert.That(
                text,
                Does.Contain("  m_Name: " + LiteralChineseRootName + "\r\n"),
                because);
            Assert.That(
                CountOccurrences(text, LiteralChineseRootName),
                Is.EqualTo(1),
                because);
            Assert.That(text, Does.Contain("\r\n"), because);
        }

        /// <summary>
        /// 直接核对中文前、中、后的 UTF-8 字节偏移：中文前与中文后到尾文档之间必须仍为
        /// ASCII，多字节只来自根名；尾文档的字节起点必须比其字符起点更靠后，且中文位于该文档前。
        /// </summary>
        private static void AssertLiteralChinesePrecedesRemovedCollider(byte[] source)
        {
            string text = s_strictUtf8.GetString(source);
            int nameStart = text.IndexOf(LiteralChineseRootName, StringComparison.Ordinal);
            int nameEnd = nameStart + LiteralChineseRootName.Length;
            int colliderStart = text.IndexOf(ColliderDocumentPrefix, StringComparison.Ordinal);
            Assert.That(nameStart, Is.GreaterThanOrEqualTo(0));
            Assert.That(colliderStart, Is.GreaterThan(nameEnd), "字面中文必须位于待移除尾文档之前。");

            string beforeName = text.Substring(0, nameStart);
            string betweenNameAndCollider = text.Substring(nameEnd, colliderStart - nameEnd);
            int nameByteCount = s_strictUtf8.GetByteCount(LiteralChineseRootName);
            int beforeNameByteCount = s_strictUtf8.GetByteCount(beforeName);
            int betweenByteCount = s_strictUtf8.GetByteCount(betweenNameAndCollider);
            int colliderByteStart = s_strictUtf8.GetByteCount(text.AsSpan(0, colliderStart));

            Assert.That(
                nameByteCount,
                Is.GreaterThan(LiteralChineseRootName.Length),
                "字面中文必须产生多字节 UTF-8。");
            Assert.That(
                beforeNameByteCount,
                Is.EqualTo(beforeName.Length),
                "中文之前的根文档前缀应保持 ASCII 单字节偏移。");
            Assert.That(
                betweenByteCount,
                Is.EqualTo(betweenNameAndCollider.Length),
                "中文之后到尾文档之间应保持 ASCII 单字节偏移。");
            Assert.That(
                colliderByteStart,
                Is.EqualTo(beforeNameByteCount + nameByteCount + betweenByteCount),
                "尾文档字节偏移必须按中文 UTF-8 字节数累计。");
            Assert.That(
                colliderByteStart,
                Is.GreaterThan(colliderStart),
                "多字节中文之后，尾文档字节偏移必须大于对应字符偏移。");
        }

        private static int CountOccurrences(string text, string needle)
        {
            Assert.That(text, Is.Not.Null);
            Assert.That(needle, Is.Not.Null.And.Not.Empty);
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

        /// <summary>生成同格式且不与其余身份重复的非零 ID，用于三项身份失配。</summary>
        private static string ShiftLocalFileId(string localFileId, params string[] excludedLocalFileIds)
        {
            long value = long.Parse(localFileId, CultureInfo.InvariantCulture);
            for (int delta = 1; delta <= 4; delta++)
            {
                long shifted = value > long.MaxValue - delta ? value - delta : value + delta;
                if (shifted == 0)
                {
                    continue;
                }

                string candidate = shifted.ToString(CultureInfo.InvariantCulture);
                if (!string.Equals(candidate, localFileId, StringComparison.Ordinal) &&
                    Array.IndexOf(excludedLocalFileIds, candidate) < 0)
                {
                    return candidate;
                }
            }

            Assert.Fail("无法为持久 ID 生成唯一的替换值：" + localFileId);
            return null;
        }
    }
}
