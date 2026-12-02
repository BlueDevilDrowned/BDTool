using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 只读检查单个已导入 Prefab 的层级与组件槽位。
    /// 服务不写文件、不调用 AssetDatabase 导入/刷新/保存、不创建 Undo，也不进入
    /// Prefab 或 Scene 编辑模式；只通过 AssetDatabase.LoadAssetAtPath 读取已经导入
    /// 的 Prefab 资产，不创建或卸载临时隔离场景，因此不会触发实例化对象的
    /// ExecuteAlways 等 Editor 回调。读取前、加载后和遍历后都会对同一磁盘文件做
    /// SHA-256 复核，期间变化时丢弃结果并返回前置条件失败。
    /// </summary>
    public sealed class PrefabInspectionService
    {
        private const int MinimumMaxDepth = 0;
        private const int MaximumMaxDepth = 32;
        private const int MinimumMaxObjects = 1;
        private const int MaximumMaxObjects = 2000;
        private const int MinimumMaxComponentSlots = 0;
        private const int MaximumMaxComponentSlots = 5000;

        /// <summary>
        /// 检查 Assets/ 下指定的 Prefab。参数和路径非法返回 INVALID_ARGUMENT 对应的
        /// <see cref="UnityCoreErrorCode.InvalidArgument"/>；合法路径不存在返回
        /// <see cref="UnityCoreErrorCode.AssetNotFound"/>；文件存在但无法加载为有效
        /// Prefab 返回 <see cref="UnityCoreErrorCode.InvalidAsset"/>；读取期间文件
        /// 指纹变化返回 <see cref="UnityCoreErrorCode.PreconditionFailed"/>。
        /// includeRootBoxColliderState 为 true 时额外要求至少两个组件槽位预算，并只在
        /// 导入根符合 M11.5 严格形态且唯一 BoxCollider 有同资产持久标识时附加只读观察。
        /// </summary>
        public PrefabInspectionResult Inspect(
            string assetPath,
            int maxDepth,
            int maxObjects,
            int maxComponentSlots,
            bool includeRootBoxColliderState = false)
        {
            ValidateBudgets(maxDepth, maxObjects, maxComponentSlots);
            if (includeRootBoxColliderState && maxComponentSlots < 2)
            {
                // 根节点固定为 Transform + BoxCollider 两个槽位；预算不足时无法同时解释
                // 根组件槽位和该观察值，直接按调用参数错误拒绝，避免返回片段级证据。
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "includeRootBoxColliderState 需要至少两个组件槽位预算。");
            }

            var pathGuard = new PrefabInspectionPathGuard(UnityProjectLayout.ProjectRoot);
            string normalizedAssetPath;
            string fullPath = pathGuard.ResolvePrefab(assetPath, out normalizedAssetPath);

            EnsureAssetFileExists(fullPath, normalizedAssetPath);
            string initialSha256 = ComputeInitialSha256(fullPath, normalizedAssetPath);

            GameObject prefabRoot = LoadImportedPrefab(normalizedAssetPath);

            // 导入内容可能来自稍旧的缓存；如果文件在加载期间变化，宁可丢弃结果。
            EnsureFileUnchanged(fullPath, initialSha256, normalizedAssetPath);

            bool hierarchyTruncated;
            bool componentsTruncated;
            List<PrefabInspectionNode> nodes = BuildNodes(
                prefabRoot,
                maxDepth,
                maxObjects,
                maxComponentSlots,
                out hierarchyTruncated,
                out componentsTruncated);

            PrefabImportedRootIdentity.TryRead(prefabRoot, normalizedAssetPath, out string rootGuid, out string rootLocalFileId);
            PrefabInspectionRootBoxCollider rootBoxCollider = ReadRootBoxColliderState(
                prefabRoot,
                normalizedAssetPath,
                rootGuid,
                includeRootBoxColliderState);
            EnsureFileUnchanged(fullPath, initialSha256, normalizedAssetPath);

            return new PrefabInspectionResult
            {
                AssetPath = normalizedAssetPath,
                Sha256 = initialSha256,
                UnityVersion = Application.unityVersion ?? string.Empty,
                RootAssetGuid = rootGuid,
                RootLocalFileId = rootLocalFileId,
                RootBoxCollider = rootBoxCollider,
                Nodes = nodes,
                HierarchyTruncated = hierarchyTruncated,
                ComponentsTruncated = componentsTruncated
            };
        }

        /// <summary>
        /// 只读提取根唯一 BoxCollider 的持久 ID 与 isTrigger。只有显式 opt-in、根身份可用、
        /// 根形态严格合格且组件具有同资产持久标识时才返回值；其余情况返回 null，
        /// 让调用方省略可选字段，而不是把不合格资产升级成检查失败。
        /// </summary>
        private static PrefabInspectionRootBoxCollider ReadRootBoxColliderState(
            GameObject prefabRoot,
            string assetPath,
            string rootAssetGuid,
            bool includeRootBoxColliderState)
        {
            if (!includeRootBoxColliderState
                || string.IsNullOrEmpty(rootAssetGuid)
                || !PrefabRootBoxColliderShapeGuard.TryMatchImportedRootShape(
                    prefabRoot,
                    assetPath,
                    out BoxCollider rootCollider)
                || !PrefabImportedComponentIdentity.TryRead(
                    rootCollider,
                    assetPath,
                    out string componentAssetGuid,
                    out string componentLocalFileId)
                || !string.Equals(componentAssetGuid, rootAssetGuid, StringComparison.Ordinal))
            {
                return null;
            }

            return new PrefabInspectionRootBoxCollider
            {
                ComponentLocalFileId = componentLocalFileId,
                IsTrigger = rootCollider.isTrigger
            };
        }

        /// <summary>
        /// 从 AssetDatabase 读取已导入的 Prefab 资产，不实例化临时场景。
        /// 文件存在也可能尚未成功导入或导入成了非 Prefab 对象，因此加载后还必须
        /// 同时校验资产类型和 Prefab 归属；任一失败都收敛为 InvalidAsset。
        /// </summary>
        private static GameObject LoadImportedPrefab(string assetPath)
        {
            GameObject prefabRoot;
            try
            {
                prefabRoot = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "无法从已导入资产加载 Prefab：" + assetPath,
                    exception);
            }

            if (prefabRoot == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "Prefab 文件存在，但无法从已导入资产加载：" + assetPath);
            }

            PrefabAssetType assetType = PrefabUtility.GetPrefabAssetType(prefabRoot);
            if (assetType == PrefabAssetType.NotAPrefab ||
                assetType == PrefabAssetType.MissingAsset ||
                !PrefabUtility.IsPartOfPrefabAsset(prefabRoot))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "已导入资产不是有效 Prefab：" + assetPath);
            }

            return prefabRoot;
        }

        /// <summary>预算越界属于调用参数错误，必须在触碰资产前拒绝。</summary>
        private static void ValidateBudgets(int maxDepth, int maxObjects, int maxComponentSlots)
        {
            if (maxDepth < MinimumMaxDepth || maxDepth > MaximumMaxDepth)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "maxDepth 必须在 " + MinimumMaxDepth + " 到 " + MaximumMaxDepth + " 之间。");
            }

            if (maxObjects < MinimumMaxObjects || maxObjects > MaximumMaxObjects)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "maxObjects 必须在 " + MinimumMaxObjects + " 到 " + MaximumMaxObjects + " 之间。");
            }

            if (maxComponentSlots < MinimumMaxComponentSlots || maxComponentSlots > MaximumMaxComponentSlots)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "maxComponentSlots 必须在 " + MinimumMaxComponentSlots + " 到 " + MaximumMaxComponentSlots + " 之间。");
            }
        }

        /// <summary>
        /// 用 File.GetAttributes 区分“不存在”和“存在但不可访问”；File.Exists 会吞掉
        /// 访问失败并误报不存在。目录即使以 .prefab 结尾也不是可检查的资产文件。
        /// </summary>
        private static void EnsureAssetFileExists(string fullPath, string assetPath)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(fullPath);
            }
            catch (FileNotFoundException)
            {
                throw AssetNotFound(assetPath);
            }
            catch (DirectoryNotFoundException)
            {
                throw AssetNotFound(assetPath);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "无法访问 Prefab 文件：" + assetPath,
                    exception);
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw AssetNotFound(assetPath);
            }
        }

        private static string ComputeInitialSha256(string fullPath, string assetPath)
        {
            try
            {
                return AssetFileFingerprint.ComputeSha256(fullPath);
            }
            catch (FileNotFoundException)
            {
                throw AssetNotFound(assetPath);
            }
            catch (DirectoryNotFoundException)
            {
                throw AssetNotFound(assetPath);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "无法读取 Prefab 文件：" + assetPath,
                    exception);
            }
            catch (IOException exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "无法读取 Prefab 文件：" + assetPath,
                    exception);
            }
        }

        /// <summary>读取期间文件被改写、删除或替换都按前置条件失败处理，不返回半旧结果。</summary>
        private static void EnsureFileUnchanged(string fullPath, string expectedSha256, string assetPath)
        {
            string currentSha256;
            try
            {
                currentSha256 = AssetFileFingerprint.ComputeSha256(fullPath);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 文件在检查期间不可读或已变化：" + assetPath,
                    exception);
            }

            if (!string.Equals(currentSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Prefab 文件在检查期间发生变化，已丢弃结果：" + assetPath);
            }
        }

        /// <summary>
        /// 按 sibling 顺序做先序遍历。对象预算由 maxObjects 限制；节点深度等于
        /// maxDepth 时不再下钻，但检测到子对象仍会标记层级截断。组件槽位预算是
        /// 整次结果共享的：预算耗尽后，后续进入结果的 GameObject 必有 Transform，
        /// 可直接判定存在未返回槽位，不再调用 GetComponents。
        /// </summary>
        private static List<PrefabInspectionNode> BuildNodes(
            GameObject root,
            int maxDepth,
            int maxObjects,
            int maxComponentSlots,
            out bool hierarchyTruncated,
            out bool componentsTruncated)
        {
            hierarchyTruncated = false;
            componentsTruncated = false;

            var nodes = new List<PrefabInspectionNode>(Math.Min(maxObjects, 256));
            int remainingComponentSlots = maxComponentSlots;
            VisitNode(
                root.transform,
                null,
                0,
                maxDepth,
                maxObjects,
                maxComponentSlots,
                ref remainingComponentSlots,
                ref hierarchyTruncated,
                ref componentsTruncated,
                nodes);

            return nodes;
        }

        /// <summary>
        /// 递归访问一个节点及其子树。maxDepth 上限为 32，因此递归栈有界；同一层
        /// 一次只保留一个正在访问的 sibling，不会为超宽 Prefab 预先压入所有子对象。
        /// 对象预算在添加节点前判断：预算恰好用尽且无后续节点时不误报截断。
        /// </summary>
        private static void VisitNode(
            Transform transform,
            int? parentIndex,
            int depth,
            int maxDepth,
            int maxObjects,
            int maxComponentSlots,
            ref int remainingComponentSlots,
            ref bool hierarchyTruncated,
            ref bool componentsTruncated,
            List<PrefabInspectionNode> nodes)
        {
            if (nodes.Count >= maxObjects)
            {
                hierarchyTruncated = true;
                return;
            }

            GameObject gameObject = transform.gameObject;
            int index = nodes.Count;
            nodes.Add(new PrefabInspectionNode
            {
                Index = index,
                ParentIndex = parentIndex,
                Name = gameObject.name,
                ActiveSelf = gameObject.activeSelf,
                Components = ReadComponents(
                    gameObject,
                    maxComponentSlots,
                    ref remainingComponentSlots,
                    ref componentsTruncated)
            });

            if (depth >= maxDepth)
            {
                if (transform.childCount > 0)
                {
                    hierarchyTruncated = true;
                }

                return;
            }

            for (int child = 0; child < transform.childCount; child++)
            {
                if (nodes.Count >= maxObjects)
                {
                    hierarchyTruncated = true;
                    return;
                }

                VisitNode(
                    transform.GetChild(child),
                    index,
                    depth + 1,
                    maxDepth,
                    maxObjects,
                    maxComponentSlots,
                    ref remainingComponentSlots,
                    ref hierarchyTruncated,
                    ref componentsTruncated,
                    nodes);
            }
        }

        /// <summary>
        /// 读取一个对象的组件槽位。maxComponentSlots 为 0 表示调用方显式不请求组件，
        /// 此时既不读取也不报告组件截断；否则只返回预算内的连续前缀，并检查同一对象
        /// 中是否还有未返回槽位。
        /// </summary>
        private static List<PrefabInspectionComponent> ReadComponents(
            GameObject gameObject,
            int maxComponentSlots,
            ref int remainingComponentSlots,
            ref bool componentsTruncated)
        {
            var components = new List<PrefabInspectionComponent>();
            if (maxComponentSlots == 0)
            {
                return components;
            }

            if (remainingComponentSlots <= 0)
            {
                // 结果中的 GameObject 一定带有 Transform，预算为零时至少有一个槽位
                // 未返回；无需为此再调用 GetComponents 分配数组。
                componentsTruncated = true;
                return components;
            }

            // GetComponents 会一次性分配该对象的全部组件，即使数量超过剩余预算；
            // 这是 Unity 读取 API 的边界，返回结果本身仍严格截断到预算内。
            Component[] slots = gameObject.GetComponents<Component>();
            int take = Math.Min(slots.Length, remainingComponentSlots);
            if (take < slots.Length)
            {
                componentsTruncated = true;
            }

            for (int slotIndex = 0; slotIndex < take; slotIndex++)
            {
                Component component = slots[slotIndex];
                if (component == null)
                {
                    components.Add(new PrefabInspectionComponent
                    {
                        SlotIndex = slotIndex,
                        MissingScript = true,
                        TypeFullName = null,
                        AssemblyName = null
                    });
                    continue;
                }

                Type type = component.GetType();
                string typeFullName = type.FullName;
                if (string.IsNullOrEmpty(typeFullName))
                {
                    // 动态类型可能没有 FullName；用 Name 兜底，保证正常组件仍有稳定标识。
                    typeFullName = type.Name;
                }

                string assemblyName = type.Assembly.GetName().Name;
                if (string.IsNullOrEmpty(assemblyName))
                {
                    assemblyName = type.Assembly.FullName ?? "UnknownAssembly";
                }

                components.Add(new PrefabInspectionComponent
                {
                    SlotIndex = slotIndex,
                    MissingScript = false,
                    TypeFullName = typeFullName,
                    AssemblyName = assemblyName
                });
            }

            remainingComponentSlots -= take;
            return components;
        }

        private static UnityCoreException AssetNotFound(string assetPath)
        {
            return new UnityCoreException(
                UnityCoreErrorCode.AssetNotFound,
                "Prefab 资产不存在：" + assetPath);
        }
    }
}
