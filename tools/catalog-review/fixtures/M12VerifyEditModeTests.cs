using NUnit.Framework;

namespace BDTool.M12VerifyTests
{
    public sealed class VerifyEditModeTests
    {
        [Test]
        public void PassingSample()
        {
            Assert.Pass("M12 verification pass sample.");
        }

        [Test]
        [Category("VerifyFail")]
        public void FailingSample()
        {
            Assert.Fail("M12 verification intentional failure sample.");
        }
    }
}
