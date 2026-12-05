using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BDTool.UnityCore.Tests
{
    [TestFixture]
    public sealed class Stage15ServicesTests
    {
        private TestAssetFixture _fixture;

        private sealed class SampleRuntimeTarget : MonoBehaviour
        {
            public int WaveCount { get; private set; }
            public string LastTag { get; private set; }

            public int ResetWave(int wave, string tag)
            {
                WaveCount = wave;
                LastTag = tag;
                return wave * 10;
            }
        }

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
        public void RuntimeInteractService_RequiresPlayMode()
        {
            var svc = new RuntimeInteractService(() => false);
            var ex = Assert.Throws<UnityCoreException>(() =>
                svc.Execute(new RuntimeInteractRequest { Action = "key", KeyCode = "Space", DryRun = true }));
            Assert.That(ex.Code, Is.EqualTo(UnityCoreErrorCode.PreconditionFailed));
        }

        [Test]
        public void RuntimeInteractService_InvokeMethodWhitelistAndBindingWorkWhenPlaying()
        {
            var go = new GameObject("Stage15Target");
            var target = go.AddComponent<SampleRuntimeTarget>();
            var svc = new RuntimeInteractService(() => true);

            var blocked = Assert.Throws<UnityCoreException>(() =>
                svc.Execute(new RuntimeInteractRequest
                {
                    Action = "invoke_method",
                    ObjectPath = "/Stage15Target",
                    ComponentType = nameof(SampleRuntimeTarget),
                    MethodName = "DestroyImmediate",
                    DryRun = false
                }));
            Assert.That(blocked.Code, Is.EqualTo(UnityCoreErrorCode.PreconditionFailed));

            RuntimeInteractResult res = svc.Execute(new RuntimeInteractRequest
            {
                Action = "invoke_method",
                ObjectPath = "/Stage15Target",
                ComponentType = nameof(SampleRuntimeTarget),
                MethodName = "ResetWave",
                Arguments = new List<RuntimeMethodArgModel>
                {
                    new RuntimeMethodArgModel { ValueKind = "int", Value = "4" },
                    new RuntimeMethodArgModel { ValueKind = "string", Value = "alpha" }
                },
                DryRun = false
            });

            Assert.That(res.Executed, Is.True);
            Assert.That(res.Verified, Is.True);
            Assert.That(res.ReturnValueText, Is.EqualTo("40"));
            Assert.That(target.WaveCount, Is.EqualTo(4));
            Assert.That(target.LastTag, Is.EqualTo("alpha"));
        }

        [Test]
        public void EditorMenuService_ListsMenusAndBlocksDestructiveSystemMenus()
        {
            var svc = new EditorMenuService();
            EditorMenuResult list = svc.Execute(new EditorMenuRequest
            {
                Action = "list",
                IncludeBuiltIn = true,
                MaxResults = 50
            });
            Assert.That(list.Verified, Is.True);
            Assert.That(list.Items.Count, Is.GreaterThan(0));

            EditorMenuResult dryBlocked = svc.Execute(new EditorMenuRequest
            {
                Action = "execute",
                MenuPath = "File/Exit",
                DryRun = true
            });
            Assert.That(dryBlocked.RiskLevel, Is.EqualTo("blocked"));
            Assert.That(dryBlocked.Executed, Is.False);
            Assert.That(dryBlocked.Verified, Is.False);

            var execBlocked = Assert.Throws<UnityCoreException>(() =>
                svc.Execute(new EditorMenuRequest
                {
                    Action = "execute",
                    MenuPath = "File/Exit",
                    DryRun = false
                }));
            Assert.That(execBlocked.Code, Is.EqualTo(UnityCoreErrorCode.PreconditionFailed));
        }
    }
}
