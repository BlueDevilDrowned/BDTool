using System;
using System.Reflection;
using NUnit.Framework;

namespace BDTool.UnityCore.Tests
{
    /// <summary>
    /// 验证 M11.6 的封闭平台门禁。测试程序集没有 InternalsVisibleTo，因此通过反射调用
    /// internal 守卫，既不改全局 Application.unityVersion，也不为测试放宽生产可见性。
    /// </summary>
    [TestFixture]
    public sealed class PrefabComponentAddGuardTests
    {
        private const string PlatformGuardTypeName = "BDTool.UnityCore.PrefabComponentAddPlatformGuard";

        [Test]
        public void PlatformGuard_AcceptsOnlyExactVerifiedUnityVersion()
        {
            MethodInfo ensureUnityVersion = GetPlatformMethod("EnsureUnityVersion");
            Assert.That(
                ensureUnityVersion.Invoke(null, new object[] { "6000.6.0f1" }),
                Is.Null,
                "精确支持的版本文本应直接通过。");

            string[] unsupportedVersions =
            {
                null,
                string.Empty,
                "6000.6.0",
                "6000.6.0f1 ",
                " 6000.6.0f1",
                "6000.6.0F1",
                "6000.6.0f2",
                "6000.7.0f1"
            };

            for (int index = 0; index < unsupportedVersions.Length; index++)
            {
                TargetInvocationException exception = Assert.Throws<TargetInvocationException>(
                    () => ensureUnityVersion.Invoke(null, new object[] { unsupportedVersions[index] }),
                    "非精确版本应被拒绝：<" + (unsupportedVersions[index] ?? "null") + ">");
                Assert.That(exception.InnerException, Is.TypeOf<UnityCoreException>());
                Assert.That(
                    ((UnityCoreException)exception.InnerException).Code,
                    Is.EqualTo(UnityCoreErrorCode.CapabilityUnsupported));
            }
        }

        [Test]
        public void PlatformGuard_RejectsEveryComponentKindExceptCanonicalBoxCollider()
        {
            MethodInfo ensureKind = GetPlatformMethod("EnsureSupportedComponentKind");
            Assert.That(
                ensureKind.Invoke(null, new object[] { "boxCollider" }),
                Is.Null,
                "唯一冻结的组件种类应直接通过。");

            string[] unsupportedKinds =
            {
                null,
                string.Empty,
                "BoxCollider",
                "boxcollider",
                "boxCollider ",
                "UnityEngine.BoxCollider",
                "sphereCollider",
                "65"
            };

            for (int index = 0; index < unsupportedKinds.Length; index++)
            {
                TargetInvocationException exception = Assert.Throws<TargetInvocationException>(
                    () => ensureKind.Invoke(null, new object[] { unsupportedKinds[index] }),
                    "非规范组件种类应被拒绝：<" + (unsupportedKinds[index] ?? "null") + ">");
                Assert.That(exception.InnerException, Is.TypeOf<UnityCoreException>());
                Assert.That(
                    ((UnityCoreException)exception.InnerException).Code,
                    Is.EqualTo(UnityCoreErrorCode.InvalidArgument));
            }
        }

        [Test]
        public void UnityCoreErrorCode_ContainsCapabilityUnsupportedAtStableEnumSurface()
        {
            Assert.That(
                Enum.IsDefined(typeof(UnityCoreErrorCode), UnityCoreErrorCode.CapabilityUnsupported),
                Is.True);
        }

        private static MethodInfo GetPlatformMethod(string methodName)
        {
            Type guardType = typeof(PrefabComponentAddService).Assembly.GetType(
                PlatformGuardTypeName,
                false);
            Assert.That(guardType, Is.Not.Null, "未找到 M11.6 平台守卫类型：" + PlatformGuardTypeName);

            MethodInfo method = guardType.GetMethod(
                methodName,
                BindingFlags.Static | BindingFlags.NonPublic,
                null,
                new[] { typeof(string) },
                null);
            Assert.That(method, Is.Not.Null, "未找到 M11.6 平台守卫方法：" + methodName);
            return method;
        }
    }
}
