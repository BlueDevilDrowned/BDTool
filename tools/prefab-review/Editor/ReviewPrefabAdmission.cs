using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace BDTool.PrefabReview
{
    /// <summary>隔离 Editor 导入前的输入白名单，只证明目标字节形态，不证明来源工程没有使用者。</summary>
    internal static class ReviewPrefabAdmission
    {
        // 三份固定布局的真实样本约 1.5 KiB；仅为有界名称、数值、ID 和 CRLF 留余量。
        private const int MaxBytes = 4096;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly Regex SimpleName = new Regex(
            @"\A[A-Za-z_\u4e00-\u9fff][A-Za-z0-9_ \u4e00-\u9fff-]{0,63}\z", RegexOptions.CultureInvariant);
        private static readonly Regex DecimalNumber = new Regex(
            @"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);

        /// <summary>在私有快照上按顺序耗尽白名单，再把同一份原始字节交给现有守卫生成候选。</summary>
        internal static byte[] Candidate(byte[] source, string rootId, string transformId, string colliderId)
        {
            if (source == null || source.Length == 0 || source.Length > MaxBytes ||
                !ValidId(rootId) || !ValidId(transformId) || !ValidId(colliderId) ||
                rootId == transformId || rootId == colliderId || transformId == colliderId)
                throw new InvalidDataException("Prefab 长度或三个本地 ID 无效。");

            source = (byte[])source.Clone();
            string text;
            try { text = StrictUtf8.GetString(source); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Prefab 不是严格 UTF-8 文本。", ex); }

            // 按整份文件的换行符拆分；混用换行、裸 CR、BOM、额外空行都会与精确模板不符。
            string eol = text.IndexOf('\r') >= 0 ? "\r\n" : "\n";
            string[] lines = text.Split(new[] { eol }, StringSplitOptions.None);
            int index = 0;
            string Next()
            {
                if (index >= lines.Length) throw new InvalidDataException("Prefab 提前结束。");
                return lines[index++];
            }
            void Exact(string expected)
            {
                if (Next() != expected) throw new InvalidDataException("Prefab 第 " + index + " 行不符合白名单。");
            }
            void Document(string header, string type)
            {
                Exact(header);
                Exact(type);
                Exact("  m_ObjectHideFlags: 0");
                Exact("  m_CorrespondingSourceObject: {fileID: 0}");
                Exact("  m_PrefabInstance: {fileID: 0}");
                Exact("  m_PrefabAsset: {fileID: 0}");
            }

            Exact("%YAML 1.1");
            Exact("%TAG !u! tag:unity3d.com,2011:");
            Document("--- !u!1 &" + rootId, "GameObject:");
            Exact("  serializedVersion: 6");
            Exact("  m_Component:");
            Exact("  - component: {fileID: " + transformId + "}");
            Exact("  - component: {fileID: " + colliderId + "}");
            Exact("  m_Layer: 0");
            CheckName(Next());
            Exact("  m_TagString: Untagged");
            Exact("  m_Icon: {fileID: 0}");
            Exact("  m_NavMeshLayer: 0");
            Exact("  m_StaticEditorFlags: 0");
            string active = Next();
            if (active != "  m_IsActive: 0" && active != "  m_IsActive: 1")
                throw new InvalidDataException("根活动位必须为 0 或 1。");

            string owner = "  m_GameObject: {fileID: " + rootId + "}";
            Document("--- !u!4 &" + transformId, "Transform:");
            Exact(owner);
            Exact("  serializedVersion: 2");
            CheckVector(Next(), "  m_LocalRotation: {", "xyzw");
            CheckVector(Next(), "  m_LocalPosition: {", "xyz");
            CheckVector(Next(), "  m_LocalScale: {", "xyz");
            Exact("  m_ConstrainProportionsScale: 0");
            Exact("  m_Children: []");
            Exact("  m_Father: {fileID: 0}");
            CheckVector(Next(), "  m_LocalEulerAnglesHint: {", "xyz");

            Document("--- !u!65 &" + colliderId, "BoxCollider:");
            Exact(owner);
            Exact("  m_Material: {fileID: 0}");
            Exact("  m_IncludeLayers:");
            Exact("    serializedVersion: 2");
            Exact("    m_Bits: 0");
            Exact("  m_ExcludeLayers:");
            Exact("    serializedVersion: 2");
            Exact("    m_Bits: 0");
            Exact("  m_LayerOverridePriority: 0");
            Exact("  m_IsTrigger: 0");
            Exact("  m_ProvidesContacts: 0");
            Exact("  m_Enabled: 1");
            Exact("  serializedVersion: 3");
            Exact("  m_Size: {x: 1, y: 1, z: 1}");
            Exact("  m_Center: {x: 0, y: 0, z: 0}");
            Exact(""); // 样本末行有换行，因此 Split 应恰好留下一个空尾段。
            if (index != lines.Length) throw new InvalidDataException("默认碰撞体文档后还有数据。");

            return BDTool.UnityCore.PrefabComponentAddDiskGuard.BuildDefaultBoxColliderRemovalCandidate(
                source, "Assets/target.prefab", rootId, transformId, colliderId);
        }

        /// <summary>有符号非零 Int64 必须能原样往返，避免同一锚点的前导零、加号等别名。</summary>
        private static bool ValidId(string id)
        {
            return id != null && id.Length <= 20 &&
                long.TryParse(id, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value) &&
                value != 0 && id == value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>只接受无引号的简名子集，排除 YAML 1.1 会解释为布尔或空值的单词。</summary>
        private static void CheckName(string line)
        {
            const string prefix = "  m_Name: ";
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("缺少根名称。");
            string name = line.Substring(prefix.Length);
            if (!SimpleName.IsMatch(name) || name.EndsWith(" ", StringComparison.Ordinal))
                throw new InvalidDataException("根名称不是受支持的简名。");
            switch (name.ToLowerInvariant())
            {
                case "y": case "n": case "yes": case "no": case "true": case "false":
                case "on": case "off": case "null": throw new InvalidDataException("根名称存在 YAML 标量歧义。");
            }
        }

        /// <summary>固定轴名、顺序和分隔符；仅接受有界十进制标量，并检查 Unity 单精度结果有限。</summary>
        private static void CheckVector(string line, string prefix, string axes)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith("}", StringComparison.Ordinal))
                throw new InvalidDataException("Transform 向量格式不符。");
            string[] parts = line.Substring(prefix.Length, line.Length - prefix.Length - 1)
                .Split(new[] { ", " }, StringSplitOptions.None);
            if (parts.Length != axes.Length) throw new InvalidDataException("Transform 向量维数不符。");
            for (int i = 0; i < axes.Length; i++)
            {
                if (!parts[i].StartsWith(axes[i] + ": ", StringComparison.Ordinal))
                    throw new InvalidDataException("Transform 向量轴不符。");
                string number = parts[i].Substring(3);
                if (number.Length > 32 || !DecimalNumber.IsMatch(number) ||
                    !float.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                    float.IsNaN(value) || float.IsInfinity(value))
                    throw new InvalidDataException("Transform 数值不是受支持的有限单精度数。");
            }
        }
    }
}
