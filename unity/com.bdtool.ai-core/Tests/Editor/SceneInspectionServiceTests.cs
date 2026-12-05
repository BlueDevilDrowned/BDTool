using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore.Tests
{
    [TestFixture]
    public sealed class SceneInspectionServiceTests
    {
        private Scene _testScene;

        [SetUp]
        public void SetUp()
        {
            _testScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        [Test]
        public void Inspect_ActiveScene_ReturnsHierarchyAndReferences()
        {
            var root = new GameObject("TestRoot");
            root.AddComponent<BoxCollider>();
            var child = new GameObject("TestChild");
            child.transform.SetParent(root.transform, false);

            var service = new SceneInspectionService();
            SceneInspectionResult result = service.Inspect(maxDepth: 4, maxObjects: 50);

            Assert.That(result.ObjectCount, Is.GreaterThanOrEqualTo(2));
            Assert.That(result.Hierarchy.Count, Is.EqualTo(1));
            Assert.That(result.Hierarchy[0].Name, Is.EqualTo("TestRoot"));
            Assert.That(result.Hierarchy[0].HierarchyPath, Is.EqualTo("/TestRoot"));
            Assert.That(result.Hierarchy[0].Components, Does.Contain("BoxCollider"));
            Assert.That(result.Hierarchy[0].Reference, Is.Not.Null);
            Assert.That(result.Hierarchy[0].Reference.InstanceId, Is.Not.Empty);
            Assert.That(result.Hierarchy[0].Children.Count, Is.EqualTo(1));
            Assert.That(result.Hierarchy[0].Children[0].HierarchyPath, Is.EqualTo("/TestRoot/TestChild"));
        }

        [Test]
        public void Inspect_ByHierarchyPath_ReturnsSingleTargetNode()
        {
            var root = new GameObject("TargetRoot");
            var child = new GameObject("ChildNode");
            child.transform.SetParent(root.transform, false);

            var service = new SceneInspectionService();
            SceneInspectionResult result = service.Inspect(maxDepth: 0, maxObjects: 1, targetHierarchyPath: "/TargetRoot/ChildNode");

            Assert.That(result.ObjectCount, Is.EqualTo(1));
            Assert.That(result.Hierarchy.Count, Is.EqualTo(1));
            Assert.That(result.Hierarchy[0].HierarchyPath, Is.EqualTo("/TargetRoot/ChildNode"));
            Assert.That(result.Hierarchy[0].Children.Count, Is.Zero);
        }
    }
}
