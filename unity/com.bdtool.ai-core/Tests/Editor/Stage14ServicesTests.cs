using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BDTool.UnityCore.Tests
{
    [TestFixture]
    public sealed class Stage14ServicesTests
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
        public void InputActionsManageService_CreatesAddsMapActionAndBinding()
        {
            string inputPath = _fixture.AssetFolderPath + "/Stage14Controls.inputactions";
            var svc = new InputActionsManageService();

            InputManageResult created = svc.Execute(new InputManageRequest
            {
                Action = "create",
                AssetPath = inputPath,
                MapName = "Player",
                ActionName = "Jump",
                ActionType = "Button",
                BindingPath = "<Keyboard>/space",
                DryRun = false
            });

            Assert.That(created.Saved, Is.True);
            Assert.That(created.ActionMaps.Count, Is.EqualTo(1));
            Assert.That(created.ActionMaps[0].Name, Is.EqualTo("Player"));
            Assert.That(created.ActionMaps[0].Actions.Any(a => a.Name == "Jump" && a.Bindings.Contains("<Keyboard>/space")), Is.True);

            InputManageResult added = svc.Execute(new InputManageRequest
            {
                Action = "add_action",
                AssetPath = inputPath,
                MapName = "Player",
                ActionName = "Move",
                ActionType = "Value",
                ExpectedControlType = "Vector2",
                DryRun = false
            });
            Assert.That(added.ActionMaps[0].ActionsCount, Is.EqualTo(2));
        }

        [Test]
        public void SceneModifyService_BatchTransformsAlignDistributeAndValidateDirty()
        {
            var a = new GameObject("NodeA");
            var b = new GameObject("NodeB");
            var c = new GameObject("NodeC");
            a.transform.position = new Vector3(0f, 5f, 0f);
            b.transform.position = new Vector3(3f, 2f, 0f);
            c.transform.position = new Vector3(10f, 8f, 0f);

            var svc = new SceneModifyService();
            SceneModifyResult aligned = svc.Execute(new SceneModifyRequest
            {
                Action = "align",
                Targets = new List<string> { "/NodeA", "/NodeB", "/NodeC" },
                Axis = "y",
                AlignMode = "first",
                DryRun = false
            });
            Assert.That(aligned.ModifiedObjectsCount, Is.EqualTo(3));
            Assert.That(b.transform.position.y, Is.EqualTo(5f).Within(0.01f));
            Assert.That(c.transform.position.y, Is.EqualTo(5f).Within(0.01f));

            SceneModifyResult dist = svc.Execute(new SceneModifyRequest
            {
                Action = "distribute",
                Targets = new List<string> { "/NodeA", "/NodeB", "/NodeC" },
                Axis = "x",
                DryRun = false
            });
            Assert.That(dist.ModifiedObjectsCount, Is.EqualTo(3));
            Assert.That(b.transform.position.x, Is.EqualTo(5f).Within(0.01f));

            SceneModifyResult dirty = svc.Execute(new SceneModifyRequest { Action = "validate_dirty" });
            Assert.That(dirty.IsDirty, Is.True);
        }

        [Test]
        public void OptionalPackages_ThrowCapabilityUnsupportedWhenAbsent()
        {
            if (System.AppDomain.CurrentDomain.GetAssemblies().All(a => a.GetName().Name != "Unity.Addressables.Editor"))
            {
                var ex = Assert.Throws<UnityCoreException>(() =>
                    new AddressablesManageService().Execute(new AddressablesBuildRequest { Action = "status" }));
                Assert.That(ex.Code, Is.EqualTo(UnityCoreErrorCode.CapabilityUnsupported));
            }

            if (System.AppDomain.CurrentDomain.GetAssemblies().All(a => a.GetName().Name != "Unity.Timeline"))
            {
                var ex = Assert.Throws<UnityCoreException>(() =>
                    new TimelineManageService().Execute(new TimelineManageRequest { Action = "inspect", AssetPath = _fixture.AssetFolderPath + "/T.playable" }));
                Assert.That(ex.Code, Is.EqualTo(UnityCoreErrorCode.CapabilityUnsupported));
            }

            if (System.AppDomain.CurrentDomain.GetAssemblies().All(a => a.GetName().Name != "Unity.VisualEffectGraph.Runtime"))
            {
                var ex = Assert.Throws<UnityCoreException>(() =>
                    new VfxManageService().Execute(new VfxManageRequest { Action = "inspect_asset", AssetPath = _fixture.AssetFolderPath + "/V.vfx" }));
                Assert.That(ex.Code, Is.EqualTo(UnityCoreErrorCode.CapabilityUnsupported));
            }
        }
    }
}
