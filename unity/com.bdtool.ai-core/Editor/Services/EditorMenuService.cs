using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S15.2 Editor [MenuItem] 枚举与安全执行服务：
    /// 使用 TypeCache 发现注册菜单，拦截高危系统菜单，并在执行后自动统计 Console 错误增量与资产变更。
    /// </summary>
    public sealed class EditorMenuService
    {
        private static readonly HashSet<string> BlockedExactMenus = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "File/Exit",
            "File/Quit",
            "Unity/Quit",
            "File/New Project...",
            "File/Open Project...",
            "Edit/Clear All PlayerPrefs",
            "Assets/Delete",
            "Assets/Reimport All"
        };

        private static readonly Regex BlockedPattern = new Regex(
            @"\b(quit|exit|shutdown|wipe|erase|format|delete\s*all|clear\s*all|reimport\s*all)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        public EditorMenuResult Execute(EditorMenuRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "list").Trim().ToLowerInvariant();
            if (action is not ("list" or "execute"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 list 或 execute：" + request.Action);
            }

            var catalog = DiscoverMenuItems();
            if (action == "list")
            {
                return ListMenuItems(request, catalog);
            }

            return ExecuteMenuItem(request, catalog);
        }

        private static EditorMenuResult ListMenuItems(EditorMenuRequest request, Dictionary<string, DiscoveredMenuEntry> catalog)
        {
            int max = request.MaxResults <= 0 ? 100 : Math.Min(request.MaxResults, 500);
            string filter = request.Filter?.Trim() ?? string.Empty;

            var items = new List<EditorMenuItemSummaryModel>();
            foreach (DiscoveredMenuEntry entry in catalog.Values.OrderBy(e => e.MenuPath, StringComparer.OrdinalIgnoreCase))
            {
                if (!request.IncludeBuiltIn && IsBuiltInAssembly(entry.AssemblyName))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(filter) &&
                    entry.MenuPath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                items.Add(new EditorMenuItemSummaryModel
                {
                    MenuPath = entry.MenuPath,
                    DeclaringType = entry.DeclaringType,
                    MethodName = entry.MethodName,
                    AssemblyName = entry.AssemblyName,
                    Priority = entry.Priority,
                    RiskLevel = entry.RiskLevel,
                    HasValidator = entry.Validator != null
                });

                if (items.Count >= max)
                {
                    break;
                }
            }

            return new EditorMenuResult
            {
                Action = "list",
                DryRun = request.DryRun,
                Executed = false,
                Verified = true,
                RiskLevel = "safe",
                Items = items,
                Message = "已枚举 [MenuItem] 项：" + items.Count
            };
        }

        private static EditorMenuResult ExecuteMenuItem(EditorMenuRequest request, Dictionary<string, DiscoveredMenuEntry> catalog)
        {
            if (string.IsNullOrWhiteSpace(request.MenuPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "execute 必须提供 menuPath。");
            }

            string menuPath = request.MenuPath.Trim();
            string risk = ClassifyRisk(menuPath, null);
            if (string.Equals(risk, "blocked", StringComparison.Ordinal))
            {
                if (request.DryRun)
                {
                    return new EditorMenuResult
                    {
                        Action = "execute",
                        MenuPath = menuPath,
                        DryRun = true,
                        Executed = false,
                        Verified = false,
                        RiskLevel = "blocked",
                        Message = "安全策略禁止执行高危系统菜单：" + menuPath
                    };
                }

                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "安全策略禁止执行高危系统菜单：" + menuPath);
            }

            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "Editor 正在编译或刷新资产，暂不可执行 MenuItem。");
            }

            if (!catalog.TryGetValue(menuPath, out DiscoveredMenuEntry entry))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到已注册的 [MenuItem]：" + menuPath);
            }

            if (entry.Validator != null)
            {
                ParameterInfo[] vParams = entry.Validator.GetParameters();
                if (vParams.Length == 0 && entry.Validator.ReturnType == typeof(bool))
                {
                    bool valid = (bool)entry.Validator.Invoke(null, null);
                    if (!valid)
                    {
                        throw new UnityCoreException(
                            UnityCoreErrorCode.PreconditionFailed,
                            "MenuItem 验证函数返回 false，当前不可执行：" + menuPath);
                    }
                }
            }

            if (request.DryRun)
            {
                return new EditorMenuResult
                {
                    Action = "execute",
                    MenuPath = menuPath,
                    DryRun = true,
                    Executed = false,
                    Verified = true,
                    RiskLevel = entry.RiskLevel,
                    Message = "MenuItem dry-run 存在性与风险核验通过：" + entry.RiskLevel
                };
            }

            var consoleService = new ConsoleDiagnosticService();
            int beforeErrors = consoleService.GetStatus().Errors;
            Dictionary<string, FileStamp> beforeFiles = SnapshotAssets();

            bool ok = EditorApplication.ExecuteMenuItem(menuPath);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            int afterErrors = consoleService.GetStatus().Errors;
            int newErrors = Math.Max(0, afterErrors - beforeErrors);
            List<string> changedAssets = DiffAssets(beforeFiles, SnapshotAssets());

            return new EditorMenuResult
            {
                Action = "execute",
                MenuPath = menuPath,
                DryRun = false,
                Executed = ok,
                Verified = ok && newErrors == 0,
                RiskLevel = entry.RiskLevel,
                ConsoleNewErrors = newErrors,
                ChangedAssets = changedAssets,
                Message = ok
                    ? "已执行 MenuItem：" + menuPath + "（新增错误=" + newErrors + "，资产变更=" + changedAssets.Count + "）"
                    : "EditorApplication.ExecuteMenuItem 返回 false：" + menuPath
            };
        }

        internal static string ClassifyRisk(string menuPath, string assemblyName)
        {
            if (BlockedExactMenus.Contains(menuPath) || BlockedPattern.IsMatch(menuPath))
            {
                return "blocked";
            }

            if (IsBuiltInAssembly(assemblyName) ||
                menuPath.StartsWith("File/", StringComparison.OrdinalIgnoreCase) ||
                menuPath.StartsWith("Edit/", StringComparison.OrdinalIgnoreCase) ||
                menuPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                return "caution";
            }

            return "safe";
        }

        private static bool IsBuiltInAssembly(string assemblyName)
        {
            if (string.IsNullOrEmpty(assemblyName))
            {
                return false;
            }

            return assemblyName.StartsWith("UnityEditor", StringComparison.Ordinal) ||
                   assemblyName.StartsWith("UnityEngine", StringComparison.Ordinal) ||
                   assemblyName.StartsWith("Unity.", StringComparison.Ordinal);
        }

        private static Dictionary<string, DiscoveredMenuEntry> DiscoverMenuItems()
        {
            var entries = new Dictionary<string, DiscoveredMenuEntry>(StringComparer.Ordinal);
            var validators = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);

            foreach (MethodInfo method in TypeCache.GetMethodsWithAttribute<MenuItem>())
            {
                if (!method.IsStatic)
                {
                    continue;
                }

                foreach (MenuItem attr in method.GetCustomAttributes<MenuItem>(false))
                {
                    if (string.IsNullOrWhiteSpace(attr.menuItem))
                    {
                        continue;
                    }

                    string path = attr.menuItem.Trim();
                    if (attr.validate)
                    {
                        validators[path] = method;
                        continue;
                    }

                    string asmName = method.DeclaringType?.Assembly.GetName().Name ?? string.Empty;
                    entries[path] = new DiscoveredMenuEntry
                    {
                        MenuPath = path,
                        DeclaringType = method.DeclaringType?.FullName ?? string.Empty,
                        MethodName = method.Name,
                        AssemblyName = asmName,
                        Priority = attr.priority,
                        RiskLevel = ClassifyRisk(path, asmName)
                    };
                }
            }

            foreach (KeyValuePair<string, MethodInfo> kv in validators)
            {
                if (entries.TryGetValue(kv.Key, out DiscoveredMenuEntry entry))
                {
                    entry.Validator = kv.Value;
                }
            }

            return entries;
        }

        private static Dictionary<string, FileStamp> SnapshotAssets()
        {
            var result = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
            string projectRoot = UnityProjectLayout.ProjectRoot;
            string assetsRoot = Path.Combine(projectRoot, "Assets");
            if (!Directory.Exists(assetsRoot))
            {
                return result;
            }

            foreach (string file in Directory.EnumerateFiles(assetsRoot, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new FileInfo(file);
                string rel = Path.GetRelativePath(projectRoot, file).Replace('\\', '/');
                result[rel] = new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
            }

            return result;
        }

        private static List<string> DiffAssets(Dictionary<string, FileStamp> before, Dictionary<string, FileStamp> after)
        {
            var changed = new List<string>();
            foreach (KeyValuePair<string, FileStamp> kv in after)
            {
                if (!before.TryGetValue(kv.Key, out FileStamp prev) ||
                    prev.Length != kv.Value.Length ||
                    prev.LastWriteTicks != kv.Value.LastWriteTicks)
                {
                    changed.Add(kv.Key);
                }
            }

            changed.Sort(StringComparer.Ordinal);
            return changed;
        }

        private readonly struct FileStamp
        {
            public readonly long Length;
            public readonly long LastWriteTicks;

            public FileStamp(long length, long lastWriteTicks)
            {
                Length = length;
                LastWriteTicks = lastWriteTicks;
            }
        }

        private sealed class DiscoveredMenuEntry
        {
            public string MenuPath;
            public string DeclaringType;
            public string MethodName;
            public string AssemblyName;
            public int Priority;
            public string RiskLevel;
            public MethodInfo Validator;
        }
    }
}
