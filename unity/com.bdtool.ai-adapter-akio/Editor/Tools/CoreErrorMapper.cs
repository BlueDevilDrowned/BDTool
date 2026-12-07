using System;
using System.Reflection;
using BDTool.UnityCore;

namespace BDTool.UnityAdapter.Akio
{
    internal static class CoreErrorMapper
    {
        public static object ToEnvelope(UnityCoreException exception)
        {
            return new
            {
                ok = false,
                errorCode = MapCode(exception.Code),
                errorMessage = exception.Message
            };
        }

        public static object ToUnexpectedEnvelope(Exception ex)
        {
            Exception effective = ex ?? new Exception("Unknown error");
            while (effective is TargetInvocationException tie && tie.InnerException != null)
            {
                effective = tie.InnerException;
            }

            return new
            {
                ok = false,
                errorCode = "EXECUTION_FAILED",
                errorMessage = effective.GetType().Name + ": " + effective.Message
            };
        }

        private static string MapCode(UnityCoreErrorCode code)
        {
            switch (code)
            {
                case UnityCoreErrorCode.InvalidArgument:
                    return "INVALID_ARGUMENT";
                case UnityCoreErrorCode.AssetNotFound:
                    return "NOT_FOUND";
                case UnityCoreErrorCode.NotPrefab:
                    return "INVALID_ARGUMENT";
                case UnityCoreErrorCode.PreconditionFailed:
                    return "PRECONDITION_FAILED";
                case UnityCoreErrorCode.CapabilityUnsupported:
                    return "CAPABILITY_UNSUPPORTED";
                default:
                    return "EXECUTION_FAILED";
            }
        }
    }
}
