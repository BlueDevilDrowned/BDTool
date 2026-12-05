using System.Linq;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BDTool.UnityCore.Tests
{
    [TestFixture]
    public sealed class ComponentSerializationInspectionServiceTests
    {
        private TestAssetFixture _fixture;

        [SetUp]
        public void SetUp()
        {
            _fixture = new TestAssetFixture();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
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
        public void Inspect_SceneBoxCollider_ReadsSerializedProperties()
        {
            var go = new GameObject("ColliderNode");
            var box = go.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.size = new Vector3(2f, 3f, 4f);

            var service = new ComponentSerializationInspectionService();
            ComponentInspectionResult result = service.Inspect(new ComponentInspectionRequest
            {
                ObjectPath = "/ColliderNode",
                ComponentType = "BoxCollider"
            });

            Assert.That(result.TargetKind, Is.EqualTo("scene"));
            Assert.That(result.ComponentShortName, Is.EqualTo("BoxCollider"));
            Assert.That(result.Properties.Any(p => p.PropertyPath == "m_IsTrigger" && p.ValueText == "true"), Is.True);
            Assert.That(result.Properties.Any(p => p.PropertyPath == "m_Size" && p.PropertyType == "Vector3"), Is.True);
        }

        [Test]
        public void Inspect_PrefabRoot_ReadsTransformWithoutModifyingDisk()
        {
            string prefabPath = _fixture.CreatePrefab("InspectComp.prefab", "InspectCompRoot", 0);
            string beforeSha = TestAssetFixture.ComputeFileSha256(prefabPath);

            var service = new ComponentSerializationInspectionService();
            ComponentInspectionResult result = service.Inspect(new ComponentInspectionRequest
            {
                PrefabPath = prefabPath,
                ComponentType = "Transform"
            });

            string afterSha = TestAssetFixture.ComputeFileSha256(prefabPath);
            Assert.That(afterSha, Is.EqualTo(beforeSha));
            Assert.That(result.TargetKind, Is.EqualTo("prefab"));
            Assert.That(result.ComponentShortName, Is.EqualTo("Transform"));
            Assert.That(result.Properties.Any(p => p.PropertyPath == "m_LocalPosition"), Is.True);
        }
    }
}
