using System.IO;
using NUnit.Framework;

namespace BDTool.UnityCore.Tests
{
    [TestFixture]
    public sealed class ConsoleDiagnosticServiceTests
    {
        [Test]
        public void SanitizeProjectPath_ConvertsProjectAbsolutePathToAssetsRelative()
        {
            string projectRoot = Path.GetFullPath(@"E:\FakeProject\MyGame");
            string rawPath = Path.Combine(projectRoot, "Assets", "Scripts", "Player.cs");

            string sanitized = ConsoleDiagnosticService.SanitizeProjectPath(rawPath, projectRoot);

            Assert.That(sanitized, Is.EqualTo("Assets/Scripts/Player.cs"));
        }

        [Test]
        public void SanitizeProjectPath_RedactsExternalAbsolutePath()
        {
            string projectRoot = Path.GetFullPath(@"E:\FakeProject\MyGame");
            string externalPath = @"C:\Users\Secret\Documents\Evil.cs";

            string sanitized = ConsoleDiagnosticService.SanitizeProjectPath(externalPath, projectRoot);

            Assert.That(sanitized, Is.EqualTo("<external>/Evil.cs"));
        }

        [Test]
        public void SanitizeMessageText_StripsProjectRootAndExternalDrivePaths()
        {
            string projectRoot = Path.GetFullPath(@"E:\FakeProject\MyGame");
            string msg = @"E:\FakeProject\MyGame\Assets\Scripts\Broken.cs(12,5): error CS0103: The name 'foo' does not exist (see C:\Users\Secret\AppData\log.txt)";

            string sanitized = ConsoleDiagnosticService.SanitizeMessageText(msg, projectRoot);

            Assert.That(sanitized, Does.StartWith("Assets/Scripts/Broken.cs(12,5): error CS0103:"));
            Assert.That(sanitized, Does.Not.Contain("FakeProject"));
            Assert.That(sanitized, Does.Not.Contain("Secret"));
        }
    }
}
