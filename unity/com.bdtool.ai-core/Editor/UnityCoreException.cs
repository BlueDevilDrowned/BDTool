using System;

namespace BDTool.UnityCore
{
    /// <summary>
    /// Unity Core 对同步调用方暴露的错误分类。调用方可以只依赖错误码，
    /// 不需要解析异常文本或了解 Unity Editor 内部异常类型。
    /// </summary>
    public enum UnityCoreErrorCode
    {
        InvalidArgument,
        AssetNotFound,
        NotPrefab,
        PreconditionFailed,
        InvalidAsset,
        WriteFailed,
        CapabilityUnsupported,
        Unsupported,
        AssetAlreadyExists,
        ExecutionFailed
    }

    /// <summary>
    /// 服务边界上的统一异常。消息用于诊断，稳定的程序化判断应读取 <see cref="Code"/>。
    /// </summary>
    public sealed class UnityCoreException : Exception
    {
        public UnityCoreException(UnityCoreErrorCode code, string message)
            : base(message)
        {
            Code = code;
        }

        public UnityCoreException(UnityCoreErrorCode code, string message, Exception innerException)
            : base(message, innerException)
        {
            Code = code;
        }

        public UnityCoreErrorCode Code { get; }

        public static UnityCoreException InvalidArgument(string message) =>
            new UnityCoreException(UnityCoreErrorCode.InvalidArgument, message);

        public static UnityCoreException InvalidArgument(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.InvalidArgument, message, innerException);

        public static UnityCoreException AssetNotFound(string message) =>
            new UnityCoreException(UnityCoreErrorCode.AssetNotFound, message);

        public static UnityCoreException AssetNotFound(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.AssetNotFound, message, innerException);

        public static UnityCoreException NotPrefab(string message) =>
            new UnityCoreException(UnityCoreErrorCode.NotPrefab, message);

        public static UnityCoreException NotPrefab(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.NotPrefab, message, innerException);

        public static UnityCoreException PreconditionFailed(string message) =>
            new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, message);

        public static UnityCoreException PreconditionFailed(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, message, innerException);

        public static UnityCoreException InvalidAsset(string message) =>
            new UnityCoreException(UnityCoreErrorCode.InvalidAsset, message);

        public static UnityCoreException InvalidAsset(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.InvalidAsset, message, innerException);

        public static UnityCoreException WriteFailed(string message) =>
            new UnityCoreException(UnityCoreErrorCode.WriteFailed, message);

        public static UnityCoreException WriteFailed(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.WriteFailed, message, innerException);

        public static UnityCoreException CapabilityUnsupported(string message) =>
            new UnityCoreException(UnityCoreErrorCode.CapabilityUnsupported, message);

        public static UnityCoreException CapabilityUnsupported(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.CapabilityUnsupported, message, innerException);

        public static UnityCoreException Unsupported(string message) =>
            new UnityCoreException(UnityCoreErrorCode.Unsupported, message);

        public static UnityCoreException Unsupported(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.Unsupported, message, innerException);

        public static UnityCoreException AssetAlreadyExists(string message) =>
            new UnityCoreException(UnityCoreErrorCode.AssetAlreadyExists, message);

        public static UnityCoreException AssetAlreadyExists(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.AssetAlreadyExists, message, innerException);

        public static UnityCoreException ExecutionFailed(string message) =>
            new UnityCoreException(UnityCoreErrorCode.ExecutionFailed, message);

        public static UnityCoreException ExecutionFailed(string message, Exception innerException) =>
            new UnityCoreException(UnityCoreErrorCode.ExecutionFailed, message, innerException);
    }
}
