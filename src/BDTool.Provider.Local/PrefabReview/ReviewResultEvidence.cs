using System.Security.Cryptography;
using System.Text;
using BDTool.Core.Workspace;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>主机独立核对磁盘输入/输出字节，生成可应用到前像的实际差异。</summary>
internal static class ReviewResultEvidence
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>从实际前后像生成单个统一差异块；仅允许移除指定根槽与末尾 BoxCollider 文档。</summary>
    internal static string WriteDiff(string run, PrefabRemovalClaim claim)
    {
        byte[] original = ReadChecked("incoming/target.prefab", claim.Source.PrefabSha256);
        byte[] actual = ReadChecked("UnityProject/Assets/target.prefab", claim.CandidateSha256);
        ReadChecked("incoming/target.prefab.meta", claim.Source.MetaSha256);
        ReadChecked("UnityProject/Assets/target.prefab.meta", claim.Source.MetaSha256);
        string before = Utf8.GetString(original);
        string eol = before.Contains('\r') ? "\r\n" : "\n";
        string[] lines = before.Split(eol, StringSplitOptions.None);
        int end = lines.Length - 1;
        int slot = Array.IndexOf(lines, "  - component: {fileID: " + claim.ColliderId + "}");
        int doc = Array.IndexOf(lines, "--- !u!65 &" + claim.ColliderId);
        if (slot < 0 || doc <= slot || doc >= end || lines[end] != "") throw new InvalidDataException("不符合可解释的根槽/组件删除差异。");
        var result = new StringBuilder();
        var diff = new StringBuilder($"--- a/target.prefab\n+++ b/target.prefab\n@@ -1,{end} +1,{doc - 1} @@\n");
        for (int i = 0; i < end; ++i)
        {
            bool removed = i == slot || i >= doc;
            if (!removed) result.Append(lines[i]).Append(eol);
            diff.Append(removed ? '-' : ' ').Append(lines[i]).Append(eol);
        }
        if (!actual.AsSpan().SequenceEqual(Utf8.GetBytes(result.ToString()))) throw new InvalidDataException("实际结果含预期删除以外的字节差异。");
        using var output = new FileStream(Path.Combine(run, "evidence/isolated-only.diff"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        byte[] payload = Utf8.GetBytes(diff.ToString());
        output.Write(payload);
        return Convert.ToHexStringLower(SHA256.HashData(payload));

        byte[] ReadChecked(string path, string expected)
        {
            byte[] bytes = Read(run, path);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != expected) throw new InvalidDataException($"磁盘摘要与确认不符：{path}");
            return bytes;
        }
    }

    /// <summary>从固定运行根读小型普通文件；拒绝重解析、缺失或失控长度，不读不相关的文件。</summary>
    private static byte[] Read(string run, string relative)
    {
        string path = Path.Combine(run, relative);
        PathPolicy.EnsureNoReparsePoint(run, path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("隔离证据不是普通文件。");
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > 4096) throw new InvalidDataException("隔离证据长度异常。");
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("读取隔离证据时长度变化。");
        return bytes;
    }
}
