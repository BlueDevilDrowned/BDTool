using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S14.1 Addressables 管理服务（通过反射访问 com.unity.addressables，未安装时返回明确 CAPABILITY_UNSUPPORTED）。
    /// </summary>
    public sealed class AddressablesManageService
    {
        public AddressablesBuildResult Execute(AddressablesBuildRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "status").Trim().ToLowerInvariant();
            if (action is not ("status" or "assign_asset" or "build"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 status、assign_asset 或 build：" + request.Action);
            }

            Type defaultObjType = FindType("UnityEditor.AddressableAssets.AddressableAssetSettingsDefaultObject");
            Type settingsType = FindType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings");
            if (defaultObjType == null || settingsType == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "当前 Unity 工程未安装 com.unity.addressables 包，无法执行 unity.addressables.build。");
            }

            object settings = defaultObjType.GetProperty("Settings", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (settings == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "Addressables 已安装但尚未初始化 AddressableAssetSettings（请先创建 Settings）。");
            }

            string buildTarget = EditorUserBuildSettings.activeBuildTarget.ToString();
            List<AddressableGroupSummaryModel> groups = ReadGroups(settings, settingsType);

            if (action == "status")
            {
                return new AddressablesBuildResult
                {
                    Action = "status",
                    Installed = true,
                    BuildTarget = buildTarget,
                    DryRun = request.DryRun,
                    Executed = false,
                    Verified = true,
                    Groups = groups,
                    Message = "已读取 Addressables Settings 与 Group 状态（groups=" + groups.Count + "）。"
                };
            }

            if (action == "assign_asset")
            {
                string normPath;
                string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(request.AssetPath, null, out normPath);
                if (!File.Exists(fullPath))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "目标资产不存在：" + normPath);
                }

                string guid = AssetDatabase.AssetPathToGUID(normPath);
                if (string.IsNullOrEmpty(guid))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "无法获取资产 GUID：" + normPath);
                }

                object targetGroup = ResolveGroup(settings, settingsType, request.GroupName);
                if (request.DryRun)
                {
                    return new AddressablesBuildResult
                    {
                        Action = "assign_asset",
                        Installed = true,
                        AssetPath = normPath,
                        GroupName = targetGroup.GetType().GetProperty("Name")?.GetValue(targetGroup) as string ?? request.GroupName,
                        Address = string.IsNullOrWhiteSpace(request.Address) ? normPath : request.Address.Trim(),
                        BuildTarget = buildTarget,
                        DryRun = true,
                        Executed = false,
                        Verified = true,
                        Groups = groups,
                        Message = "Addressables assign_asset dry-run 预检通过。"
                    };
                }

                MethodInfo createOrMove = settingsType.GetMethod(
                    "CreateOrMoveEntry",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(string), targetGroup.GetType(), typeof(bool), typeof(bool) },
                    null);
                object entry = createOrMove != null
                    ? createOrMove.Invoke(settings, new object[] { guid, targetGroup, false, true })
                    : settingsType.GetMethod("CreateOrMoveEntry", new[] { typeof(string), targetGroup.GetType() })
                        ?.Invoke(settings, new object[] { guid, targetGroup });

                if (entry == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "CreateOrMoveEntry 返回空：" + normPath);
                }

                string desiredAddr = string.IsNullOrWhiteSpace(request.Address) ? normPath : request.Address.Trim();
                entry.GetType().GetProperty("address")?.SetValue(entry, desiredAddr);
                EditorUtility.SetDirty((UnityEngine.Object)settings);
                AssetDatabase.SaveAssets();

                return new AddressablesBuildResult
                {
                    Action = "assign_asset",
                    Installed = true,
                    AssetPath = normPath,
                    GroupName = targetGroup.GetType().GetProperty("Name")?.GetValue(targetGroup) as string,
                    Address = desiredAddr,
                    BuildTarget = buildTarget,
                    DryRun = false,
                    Executed = true,
                    Verified = true,
                    Groups = ReadGroups(settings, settingsType),
                    Message = "已标记资产 Addressable：" + desiredAddr
                };
            }

            // build
            if (request.DryRun)
            {
                return new AddressablesBuildResult
                {
                    Action = "build",
                    Installed = true,
                    BuildTarget = buildTarget,
                    DryRun = true,
                    Executed = false,
                    Verified = true,
                    Groups = groups,
                    Message = "Addressables build dry-run 校验通过（groups=" + groups.Count + "）。"
                };
            }

            if (request.CleanBuild)
            {
                MethodInfo cleanMethod = settingsType.GetMethod("CleanPlayerContent", BindingFlags.Public | BindingFlags.Static);
                cleanMethod?.Invoke(null, new object[] { null });
            }

            Type buildResultType = FindType("UnityEditor.AddressableAssets.Build.AddressablesPlayerBuildResult");
            MethodInfo buildMethod = (buildResultType != null
                    ? settingsType.GetMethod("BuildPlayerContent", new[] { buildResultType.MakeByRefType() })
                    : null)
                ?? settingsType.GetMethod("BuildPlayerContent", Type.EmptyTypes);
            if (buildMethod == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.CapabilityUnsupported, "未找到 AddressableAssetSettings.BuildPlayerContent 方法。");
            }

            object buildResultObj = null;
            if (buildMethod.GetParameters().Length == 1)
            {
                object[] invokeArgs = new object[] { null };
                buildMethod.Invoke(null, invokeArgs);
                buildResultObj = invokeArgs[0];
            }
            else
            {
                buildMethod.Invoke(null, null);
            }

            string err = buildResultObj?.GetType().GetProperty("Error")?.GetValue(buildResultObj) as string;
            if (!string.IsNullOrEmpty(err))
            {
                throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "Addressables Build 失败：" + err);
            }

            double duration = 0;
            object durObj = buildResultObj?.GetType().GetProperty("Duration")?.GetValue(buildResultObj);
            if (durObj is double d) duration = d;
            string outPath = buildResultObj?.GetType().GetProperty("OutputPath")?.GetValue(buildResultObj) as string;

            return new AddressablesBuildResult
            {
                Action = "build",
                Installed = true,
                BuildTarget = buildTarget,
                DryRun = false,
                Executed = true,
                Verified = true,
                OutputPath = outPath,
                DurationSeconds = duration,
                Groups = ReadGroups(settings, settingsType),
                Message = "Addressables Build Content 完成。"
            };
        }

        private static object ResolveGroup(object settings, Type settingsType, string groupName)
        {
            if (string.IsNullOrWhiteSpace(groupName))
            {
                object def = settingsType.GetProperty("DefaultGroup")?.GetValue(settings);
                if (def != null) return def;
            }
            else
            {
                MethodInfo findGroup = settingsType.GetMethod("FindGroup", new[] { typeof(string) });
                object found = findGroup?.Invoke(settings, new object[] { groupName.Trim() });
                if (found != null) return found;
            }

            throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到 Addressables Group：" + (groupName ?? "Default"));
        }

        private static List<AddressableGroupSummaryModel> ReadGroups(object settings, Type settingsType)
        {
            var list = new List<AddressableGroupSummaryModel>();
            if (settingsType.GetProperty("groups")?.GetValue(settings) is IEnumerable groupsEnum)
            {
                foreach (object g in groupsEnum)
                {
                    if (g == null) continue;
                    Type gt = g.GetType();
                    string name = gt.GetProperty("Name")?.GetValue(g) as string ?? string.Empty;
                    bool readOnly = gt.GetProperty("ReadOnly")?.GetValue(g) is bool ro && ro;
                    int entryCount = 0;
                    if (gt.GetProperty("entries")?.GetValue(g) is ICollection entries)
                    {
                        entryCount = entries.Count;
                    }
                    list.Add(new AddressableGroupSummaryModel
                    {
                        Name = name,
                        EntryCount = entryCount,
                        ReadOnly = readOnly
                    });
                }
            }
            return list;
        }

        private static Type FindType(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type t = assemblies[i].GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }
    }
}
