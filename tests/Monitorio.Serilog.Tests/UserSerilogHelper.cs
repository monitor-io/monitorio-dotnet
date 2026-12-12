using System.Runtime.CompilerServices;

namespace Serilog.UserExtensions;

internal static class UserSerilogHelper
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void LogUnthrownError(ILogger logger)
    {
        logger.Error(new InvalidOperationException("user serilog namespace"), "Failed");
    }
}
