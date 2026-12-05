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
