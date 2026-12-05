using System;
using System.Collections.Generic;

namespace BDTool.UnityCore
{
    [Serializable]
    public sealed class RuntimeScreenPositionModel
    {
        public float X;
        public float Y;
    }

    [Serializable]
    public sealed class RuntimeMethodArgModel
    {
        public string ValueKind;
        public string Value;
    }

    [Serializable]
    public sealed class RuntimeInteractRequest
    {
        public string Action;
        public string KeyCode;
        public string KeyState = "press";
        public int MouseButton;
        public string MouseAction = "click";
        public RuntimeScreenPositionModel ScreenPosition;
        public string ScenePath;
        public string ObjectPath;
        public string ComponentType;
        public int ComponentIndex;
        public string MethodName;
        public List<RuntimeMethodArgModel> Arguments = new List<RuntimeMethodArgModel>();
        public bool DryRun = true;
    }

    [Serializable]
    public sealed class RuntimeInteractResult
    {
        public string Action;
        public bool IsPlaying;
        public bool DryRun;
        public bool Executed;
        public bool Verified;
        public string InputBackend;
        public string ObjectPath;
        public string ComponentType;
        public string MethodName;
        public string ReturnValueText;
        public string Message;
    }

    [Serializable]
    public sealed class EditorMenuRequest
    {
        public string Action;
        public string MenuPath;
        public string Filter;
        public bool IncludeBuiltIn;
        public int MaxResults = 100;
        public bool DryRun = true;
    }

    [Serializable]
    public sealed class EditorMenuItemSummaryModel
    {
        public string MenuPath;
        public string DeclaringType;
        public string MethodName;
        public string AssemblyName;
        public int Priority;
        public string RiskLevel;
        public bool HasValidator;
    }

    [Serializable]
    public sealed class EditorMenuResult
    {
        public string Action;
        public string MenuPath;
        public bool DryRun;
        public bool Executed;
        public bool Verified;
        public string RiskLevel = "safe";
        public int ConsoleNewErrors;
        public List<string> ChangedAssets = new List<string>();
        public List<EditorMenuItemSummaryModel> Items = new List<EditorMenuItemSummaryModel>();
        public string Message;
    }
}
