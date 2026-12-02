using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>将审查凭据绑定到当前程序集内嵌的整套隔离工程模板，不依赖检出目录。</summary>
internal static class PrefabReviewAdmission
{
    internal static string TemplateFingerprint { get; } = ComputeTemplateFingerprint();

    /// <summary>按序号排序资源全名；名称和原始内容各自带八字节大端长度，避免拼接边界歧义。</summary>
    private static string ComputeTemplateFingerprint()
    {
        var assembly = typeof(PrefabReviewAdmission).Assembly;
        string[] names = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("BDTool.Review.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        if (names.Length == 0) throw new InvalidDataException("主机未嵌入审查模板。");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(long)];
        byte[] buffer = new byte[8192];
        foreach (string name in names)
        {
            byte[] label = Encoding.UTF8.GetBytes(name);
            BinaryPrimitives.WriteInt64BigEndian(length, label.Length);
            hash.AppendData(length);
            hash.AppendData(label);

            using Stream resource = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidDataException($"主机缺少内置模板资源：{name}");
            BinaryPrimitives.WriteInt64BigEndian(length, resource.Length);
            hash.AppendData(length);
            int read;
            while ((read = resource.Read(buffer)) != 0) hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
