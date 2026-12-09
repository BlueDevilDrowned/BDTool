using System.Security.Cryptography;
using System.Text;

namespace BDTool.Core.Formation;

public static class FormationIdentity
{
    public static string FromCreateRequestId(string requestId) =>
        "fmt-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)))[..32];
}
