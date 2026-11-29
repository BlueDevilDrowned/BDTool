using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace BDTool.PrefabReview
{
    /// <summary>隔离模板的两个批处理入口。只操作本次运行的固定副本，不加载来源工程。</summary>
    public static class ReviewBatch
    {
        private const string AssetPath = "Assets/target.prefab";
        // 与模板的严格准入范围一致；远小于主机暂存层允许的通用 Prefab 上限。
        private const int MaxBytes = 4096;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex DefaultMeta = new Regex(
            @"\AfileFormatVersion: 2(?<nl>\r?\n)guid: (?<guid>(?!0{32})[0-9a-f]{32})\k<nl>" +
            @"PrefabImporter:\k<nl>  externalObjects: \{\}\k<nl>" +
            @"  userData: ?\k<nl>  assetBundleName: ?\k<nl>  assetBundleVariant: ?\k<nl>\z",
            RegexOptions.CultureInvariant);

        /// <summary>准入成功才复制；初次同步导入确认身份后，只替换刚核对过前像的副本。</summary>
        public static void Apply()
        {
            var run = new ReviewRun();
            RequireAbsent(run.ApplyMarker);
            RequireAbsent(run.ReadBackMarker);
            RequireAbsent(run.Target);
            RequireAbsent(run.Target + ".meta");
            Require(string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(run.Guid)), "目标 GUID 已被模板资产占用。");

            WriteNew(run.Target + ".meta", run.Meta);
            WriteNew(run.Target, run.Source);
            ImportTarget(run);
            CheckImported(run, true);

            // 保持前像检查和覆盖使用同一个独占文件句柄；中途失败保留现场，不生成成功标记。
            using (var target = OpenFile(run.Target, FileMode.Open, FileAccess.ReadWrite))
            {
                EqualBytes(run.Source, ReadBounded(target), "导入后的副本与准入前像不同。");
                EqualBytes(run.Meta, ReadFile(run.Target + ".meta"), "覆盖前副本 meta 已变化。");
                target.Position = 0;
                target.Write(run.Candidate, 0, run.Candidate.Length);
                target.SetLength(run.Candidate.Length);
            }
            ImportTarget(run);
            CheckResult(run);
            WriteNew(run.ApplyMarker, Utf8.GetBytes(ProcessStamp() + "\n" + Hash(run.Candidate)));
        }

        /// <summary>新进程从 incoming 重新认证并计算候选，不沿用 Apply 的对象、候选或导入缓存引用。</summary>
        public static void ReadBack()
        {
            var run = new ReviewRun();
            RequireAbsent(run.ReadBackMarker);
            string[] receipt = Utf8.GetString(ReadFile(run.ApplyMarker)).Split('\n');
            Require(receipt.Length == 2 && Regex.IsMatch(receipt[0], @"\A[0-9]+:[0-9]+\z") &&
                receipt[0] != ProcessStamp() && receipt[1] == Hash(run.Candidate),
                "回读需要另一个进程对同一候选产生的 apply.ok。");
            CheckResult(run);
            WriteNew(run.ReadBackMarker, Utf8.GetBytes(Hash(run.Candidate)));
        }

        /// <summary>阶段私有快照。所有文件路径从当前 Editor 的 Assets 反推，不用环境变量拼接目标。</summary>
        private sealed class ReviewRun
        {
            internal readonly string Target, ApplyMarker, ReadBackMarker, Guid, RootId, TransformId, ColliderId;
            internal readonly byte[] Source, Meta, Candidate;

            internal ReviewRun()
            {
                Require(Application.isBatchMode && Application.unityVersion == "6000.6.0f1",
                    "本模板只允许 Unity 6000.6.0f1 批处理模式。");
                var assets = new DirectoryInfo(Application.dataPath);
                var project = assets.Parent;
                Require(assets.Name == "Assets" && project != null && project.Name == "UnityProject" &&
                    project.Parent != null && project.Parent.Parent != null, "当前项目不是运行根下的 UnityProject。");
                string actual = project.Parent.FullName;
                string supplied = Env("RUN").Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
                bool windows = Path.DirectorySeparatorChar == '\\';
                // Windows 的盘符相对路径、当前卷根相对路径和设备路径都不是主机传入的普通绝对路径。
                Require(Path.IsPathRooted(supplied) && (!windows ||
                    (Regex.IsMatch(supplied, @"\A[A-Za-z]:\\") || (supplied.StartsWith(@"\\", StringComparison.Ordinal) &&
                    !supplied.StartsWith(@"\\?\", StringComparison.Ordinal) && !supplied.StartsWith(@"\\.\", StringComparison.Ordinal)))),
                    "配置的运行根不是普通绝对路径。");
                Require(Array.IndexOf(supplied.Split(Path.DirectorySeparatorChar), "..") < 0 &&
                    string.Equals(Path.GetFullPath(supplied).TrimEnd(Path.DirectorySeparatorChar), actual,
                        windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "运行根与当前项目不符。");

                CheckDirectories(assets);
                string incoming = Path.Combine(actual, "incoming");
                string evidence = Path.Combine(actual, "evidence");
                CheckDirectories(new DirectoryInfo(incoming));
                CheckDirectories(new DirectoryInfo(evidence));
                Target = Path.Combine(assets.FullName, "target.prefab");
                ApplyMarker = Path.Combine(evidence, "apply.ok");
                ReadBackMarker = Path.Combine(evidence, "readback.ok");
                RootId = Env("ROOT_ID");
                TransformId = Env("TRANSFORM_ID");
                ColliderId = Env("COLLIDER_ID");
                string input = Path.Combine(incoming, "target.prefab");
                Source = ReadFile(input);
                Meta = ReadFile(input + ".meta");
                Require(string.Equals(Hash(Source), Env("PREFAB_SHA"), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Hash(Meta), Env("META_SHA"), StringComparison.OrdinalIgnoreCase), "incoming 快照摘要不匹配。");
                Match match = DefaultMeta.Match(Utf8.GetString(Meta));
                Require(match.Success, "meta 不是默认的七行 PrefabImporter 元数据。");
                Guid = match.Groups["guid"].Value;
                Candidate = ReviewPrefabAdmission.Candidate(Source, RootId, TransformId, ColliderId);
            }
        }

        /// <summary>定向同步导入前再次拒绝重解析路径，不刷新或保存整个项目。</summary>
        private static void ImportTarget(ReviewRun run)
        {
            CheckFile(run.Target);
            CheckFile(run.Target + ".meta");
            AssetDatabase.ImportAsset(AssetPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
        }

        /// <summary>使用独立的对象身份与磁盘字节两条证据；缺任意一项不能写成功标记。</summary>
        private static void CheckResult(ReviewRun run)
        {
            EqualBytes(run.Candidate, ReadFile(run.Target), "副本与重新准入的候选不一致。");
            EqualBytes(run.Meta, ReadFile(run.Target + ".meta"), "副本 meta 未保持原字节。");
            CheckImported(run, false);
        }

        /// <summary>以导入后的持久资产核对 GUID、根与组件 ID、层级、槽位和默认碰撞体属性。</summary>
        private static void CheckImported(ReviewRun run, bool withCollider)
        {
            Require(AssetDatabase.AssetPathToGUID(AssetPath) == run.Guid && AssetDatabase.GUIDToAssetPath(run.Guid) == AssetPath,
                "目标路径与 meta GUID 不对应。");
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(AssetPath);
            Require(root != null && root.transform.parent == null && root.transform.childCount == 0, "目标不是无子物体的根。");
            CheckId(root, run.Guid, run.RootId);
            CheckId(root.transform, run.Guid, run.TransformId);
            Component[] slots = root.GetComponents<Component>();
            Require(slots.Length == (withCollider ? 2 : 1) && slots[0] == root.transform &&
                slots[0].GetType() == typeof(Transform), "根组件槽位不匹配。");
            if (!withCollider) return;
            var box = slots[1] as BoxCollider;
            Require(box != null && box.enabled && !box.isTrigger && box.sharedMaterial == null &&
                box.center.Equals(Vector3.zero) && box.size.Equals(Vector3.one) && box.includeLayers.value == 0 &&
                box.excludeLayers.value == 0 && box.layerOverridePriority == 0 && !box.providesContacts,
                "导入对象未保留唯一的默认 BoxCollider。");
            CheckId(box, run.Guid, run.ColliderId);
        }

        /// <summary>每个 ID 均从导入对象读取，同时绑定同一份 meta 的 GUID。</summary>
        private static void CheckId(UnityEngine.Object obj, string guid, string id)
        {
            Require(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string actualGuid, out long actualId) &&
                actualGuid == guid && actualId.ToString(CultureInfo.InvariantCulture) == id, "导入对象的持久身份不符：" + id);
        }

        /// <summary>拒绝缺失目录及任一层重解析点；运行根须由主机独占，不抵御外部进程并发换链。</summary>
        private static void CheckDirectories(DirectoryInfo leaf)
        {
            for (var dir = leaf; dir != null; dir = dir.Parent)
                Require((File.GetAttributes(dir.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
                    FileAttributes.Directory, "不是普通目录：" + dir.FullName);
        }

        /// <summary>已有输入与副本必须是普通文件，不能沿链接读取、写入或导入。</summary>
        private static void CheckFile(string path)
        {
            CheckDirectories(new FileInfo(path).Directory);
            Require((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0,
                "不是普通文件：" + path);
        }

        /// <summary>仅文件不存在时放行；权限错误或已有目录、链接等一律失败。</summary>
        private static void RequireAbsent(string path)
        {
            CheckDirectories(new FileInfo(path).Directory);
            try { File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            throw new IOException("拒绝覆盖已有工件：" + path);
        }

        /// <summary>已存在的文件先验路径，新文件仅用排他创建；不创建目录。</summary>
        private static FileStream OpenFile(string path, FileMode mode, FileAccess access)
        {
            if (mode == FileMode.CreateNew) RequireAbsent(path); else CheckFile(path);
            return new FileStream(path, mode, access, access == FileAccess.Read ? FileShare.Read : FileShare.None);
        }

        /// <summary>验证打开句柄的长度后才分配，短读或增长都不能作为成功快照。</summary>
        private static byte[] ReadBounded(FileStream stream)
        {
            long length = stream.Length;
            Require(length > 0 && length <= MaxBytes, "工件为空或超过模板的字节上限。");
            byte[] bytes = new byte[(int)length];
            for (int offset = 0; offset < bytes.Length;)
            {
                int count = stream.Read(bytes, offset, bytes.Length - offset);
                if (count == 0) throw new EndOfStreamException("工件在读取期间缩短。");
                offset += count;
            }
            Require(stream.ReadByte() == -1, "工件在读取期间增长。");
            return bytes;
        }

        /// <summary>只读打开固定路径并返回本阶段私有的有界快照。</summary>
        private static byte[] ReadFile(string path)
        {
            using (var stream = OpenFile(path, FileMode.Open, FileAccess.Read)) return ReadBounded(stream);
        }

        /// <summary>来源副本和成功凭据都只新建，不追写旧工件。</summary>
        private static void WriteNew(string path, byte[] bytes)
        {
            using (var stream = OpenFile(path, FileMode.CreateNew, FileAccess.Write)) stream.Write(bytes, 0, bytes.Length);
        }

        /// <summary>逐字节核对，不将摘要相同当成字节比较。</summary>
        private static void EqualBytes(byte[] expected, byte[] actual, string message)
        {
            Require(expected.AsSpan().SequenceEqual(actual), message);
        }

        /// <summary>SHA-256 取原始字节，包括 meta 的换行和尾空格。</summary>
        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>绑定实际进程生命周期而非脚本域；PID 复用不等同于同一进程。</summary>
        private static string ProcessStamp()
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                return process.Id.ToString(CultureInfo.InvariantCulture) + ":" +
                    process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>只读固定前缀的必填环境变量，不解析命令行或配置文件。</summary>
        private static string Env(string suffix)
        {
            string value = Environment.GetEnvironmentVariable("BDTOOL_REVIEW_" + suffix);
            Require(!string.IsNullOrWhiteSpace(value), "缺少 BDTOOL_REVIEW_" + suffix);
            return value;
        }

        /// <summary>断言失败直接抛出，交给 executeMethod 使批处理失败。</summary>
        private static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }
    }
}
