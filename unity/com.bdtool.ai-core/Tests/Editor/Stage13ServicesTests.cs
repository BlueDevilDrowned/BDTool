using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BDTool.UnityCore.Tests
{
    [TestFixture]
    public sealed class Stage13ServicesTests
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
        public void GenericComponentAdd_And_SerializedWrite_WorksOnSceneAndPrefab()
        {
            var go = new GameObject("Stage13Go");
            var addService = new GenericComponentAddService();
            GenericComponentAddResult addRes = addService.Add(new GenericComponentAddRequest
            {
                ObjectPath = "/Stage13Go",
                ComponentType = "Rigidbody",
                DryRun = false
            });

            Assert.That(addRes.Added, Is.True);
            Assert.That(addRes.ComponentShortName, Is.EqualTo("Rigidbody"));
            Assert.That(go.GetComponent<Rigidbody>(), Is.Not.Null);

            var writeService = new SerializedPropertyWriteService();
            SerializedWriteResult writeRes = writeService.Write(new SerializedWriteRequest
            {
                ObjectPath = "/Stage13Go",
                ComponentType = "Rigidbody",
                DryRun = false,
                Patches = new List<SerializedPatchEntryModel>
                {
                    new SerializedPatchEntryModel { PropertyPath = "m_Mass", ValueKind = "float", Value = "12.5" },
                    new SerializedPatchEntryModel { PropertyPath = "m_UseGravity", ValueKind = "bool", Value = "false" }
                }
            });

            Assert.That(writeRes.Saved, Is.True);
            Assert.That(writeRes.AppliedCount, Is.EqualTo(2));
            Assert.That(go.GetComponent<Rigidbody>().mass, Is.EqualTo(12.5f).Within(0.01f));
            Assert.That(go.GetComponent<Rigidbody>().useGravity, Is.False);
        }

        [Test]
        public void MaterialManage_CreateModifyAndReverseUsages_WorkEndToEnd()
        {
            string matPath = _fixture.AssetFolderPath + "/Stage13TestMat.mat";
            var matService = new MaterialManageService();
            MaterialManageResult created = matService.Execute(new MaterialManageRequest
            {
                Action = "create",
                AssetPath = matPath,
                ShaderName = "Standard",
                DryRun = false,
                Properties = new List<MaterialPropertyPatchModel>
                {
                    new MaterialPropertyPatchModel { Name = "_Color", PropertyType = "Color", Value = "#336699FF" }
                }
            });

            Assert.That(created.Saved, Is.True);
            Assert.That(created.ShaderName, Is.EqualTo("Standard"));

            // Prefab referencing the material should show up in unity.asset.usages
            string prefabPath = _fixture.CreatePrefab("MatRefPrefab.prefab", "MatRefRoot", 0);
            GameObject contents = PrefabUtility.LoadPrefabContents(prefabPath);
            try
            {
                MeshRenderer mr = contents.AddComponent<MeshRenderer>();
                mr.sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(matPath);
                PrefabUtility.SaveAsPrefabAsset(contents, prefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }

            AssetUsagesResult usages = new AssetPipelineService().FindUsages(new AssetUsagesRequest
            {
                AssetPath = matPath,
                Limit = 50,
                IncludeScenes = true
            });

            Assert.That(usages.TotalReferencers, Is.GreaterThanOrEqualTo(1));
            Assert.That(usages.Usages.Any(u => u.ReferencerPath == prefabPath), Is.True);
        }

        [Test]
        public void AnimatorControllerService_CreatesAddsStatesTransitionsAndConditions()
        {
            string ctrlPath = _fixture.AssetFolderPath + "/Stage13Ctrl.controller";
            var svc = new AnimatorControllerService();

            AnimatorControllerManageResult created = svc.Execute(new AnimatorControllerManageRequest
            {
                Action = "create",
                AssetPath = ctrlPath,
                ParameterName = "Speed",
                ParameterType = "Float",
                StateName = "Idle",
                DryRun = false
            });
            Assert.That(created.Saved, Is.True);
            Assert.That(created.ParametersCount, Is.EqualTo(1));
            Assert.That(created.StatesCount, Is.EqualTo(1));

            svc.Execute(new AnimatorControllerManageRequest
            {
                Action = "add_state",
                AssetPath = ctrlPath,
                StateName = "Run",
                DryRun = false
            });

            svc.Execute(new AnimatorControllerManageRequest
            {
                Action = "add_transition",
                AssetPath = ctrlPath,
                SourceState = "Idle",
                DestinationState = "Run",
                HasExitTime = false,
                TransitionDuration = 0.15f,
                DryRun = false
            });

            AnimatorControllerManageResult cond = svc.Execute(new AnimatorControllerManageRequest
            {
                Action = "add_condition",
                AssetPath = ctrlPath,
                SourceState = "Idle",
                DestinationState = "Run",
                ParameterName = "Speed",
                ConditionMode = "Greater",
                ConditionThreshold = 0.5f,
                DryRun = false
            });

            Assert.That(cond.TransitionsCount, Is.EqualTo(1));
            Assert.That(cond.Transitions[0].ConditionsCount, Is.EqualTo(1));
            Assert.That(cond.Transitions[0].HasExitTime, Is.False);
        }

        [Test]
        public void UiManage_CreatesCanvasAndConfiguresRectTransform()
        {
            var ui = new UiManageService();
            UiManageResult canvas = ui.Execute(new UiManageRequest
            {
                Action = "create_canvas",
                CanvasName = "Stage13Canvas",
                DryRun = false
            });

            Assert.That(canvas.Saved, Is.True);
            Assert.That(canvas.ObjectPath, Is.EqualTo("/Stage13Canvas"));

            UiManageResult rect = ui.Execute(new UiManageRequest
            {
                Action = "configure_rect",
                ObjectPath = "/Stage13Canvas",
                AnchorPreset = "stretch",
                DryRun = false
            });
            Assert.That(rect.RectAnchorMin, Is.EqualTo("0,0"));
            Assert.That(rect.RectAnchorMax, Is.EqualTo("1,1"));
        }
    }
}
