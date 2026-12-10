using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BDTool.Orchestration.Workbench;

// Only follows the root/GlobalSettings/Properties70/P path. Geometry and arrays are never decoded.
internal sealed class FbxGlobalSettings(byte[] bytes, bool wide)
{
    internal const string Capability = "fbx.global-settings.units";
    internal const string Tool = "context__fbx_units";
    internal const int MaxBytes = 64 * 1024 * 1024;
    private int position = 27;
    private int nodes;
    private double? unit, original;

    internal sealed record Result(double UnitScaleFactor, double OriginalUnitScaleFactor, string Sha256);

    internal static Result Read(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxBytes) throw new InvalidDataException("FBX_SIZE_LIMIT: 文件超过 64 MiB 限制。");
        if (stream.Length < 27) throw Invalid();
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw Invalid();
        if (!data.AsSpan(0, 23).SequenceEqual("Kaydara FBX Binary  \0\x1a\0"u8))
            throw new InvalidDataException("FBX_UNSUPPORTED_FORMAT: 缺少二进制 FBX 文件签名。");
        var version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(23));
        if (version is < 7000 or >= 8000) throw new InvalidDataException($"FBX_UNSUPPORTED_VERSION: 不支持 FBX {version}。");
        var reader = new FbxGlobalSettings(data, version >= 7500);
        reader.Scan(data.Length, 0);
        var missing = new List<string>(2);
        if (!reader.unit.HasValue) missing.Add("UnitScaleFactor");
        if (!reader.original.HasValue) missing.Add("OriginalUnitScaleFactor");
        if (missing.Count > 0) throw new InvalidDataException("FBX_MISSING_FIELDS: GlobalSettings/Properties70 缺少 " + string.Join(", ", missing));
        return new(reader.unit!.Value, reader.original!.Value, Convert.ToHexStringLower(SHA256.HashData(data)));
    }

    private static InvalidDataException Invalid() => new("FBX_INVALID_STRUCTURE: FBX 结构损坏或单位字段有歧义。");

    private ReadOnlySpan<byte> Take(int count, int limit)
    {
        if (count < 0 || count > limit - position) throw Invalid();
        var span = bytes.AsSpan(position, count);
        position += count;
        return span;
    }

    private int Size(int limit, bool large)
    {
        ulong n = large ? BinaryPrimitives.ReadUInt64LittleEndian(Take(8, limit)) : BinaryPrimitives.ReadUInt32LittleEndian(Take(4, limit));
        return n <= MaxBytes ? (int)n : throw Invalid();
    }

    private void Scan(int limit, int depth)
    {
        bool found = false;
        while (position < limit)
        {
            if (++nodes > 100_000) throw new InvalidDataException("FBX_NODE_LIMIT: 检查的节点数超过 100000。");
            int end = Size(limit, wide), count = Size(limit, wide), length = Size(limit, wide);
            int nameLength = Take(1, limit)[0];
            if (end == 0)
            {
                if (count != 0 || length != 0 || nameLength != 0 || (depth != 0 && position != limit)) throw Invalid();
                return; // At root the remaining bytes are the optional footer.
            }
            if (end > limit || end < position || nameLength == 0 || count > length) throw Invalid();
            var name = Take(nameLength, end);
            if (length > end - position) throw Invalid();
            var propsEnd = position + length;
            if ((depth == 0 && name.SequenceEqual("GlobalSettings"u8)) || (depth == 1 && name.SequenceEqual("Properties70"u8)))
            {
                if (found || length != 0 || propsEnd >= end) throw Invalid();
                found = true;
                Scan(end, depth + 1);
            }
            else if (depth == 2 && name.SequenceEqual("P"u8)) ReadProperty(count, propsEnd, end);
            position = end;
        }
        throw Invalid(); // A traversed list must have a null record.
    }

    private ReadOnlySpan<byte> String(int limit)
    {
        if (Take(1, limit)[0] != 'S') throw Invalid();
        return Take(Size(limit, false), limit);
    }

    private void ReadProperty(int count, int limit, int end)
    {
        var key = String(limit);
        bool current = key.SequenceEqual("UnitScaleFactor"u8);
        if (!current && !key.SequenceEqual("OriginalUnitScaleFactor"u8)) return;
        if (count != 5 || limit != end) throw Invalid();
        String(limit); String(limit); String(limit);
        if (Take(1, limit)[0] != 'D') throw Invalid();
        double value = BinaryPrimitives.ReadDoubleLittleEndian(Take(8, limit));
        ref double? slot = ref (current ? ref unit : ref original);
        if (position != limit || slot.HasValue || !double.IsFinite(value)) throw Invalid();
        slot = value;
    }
}
