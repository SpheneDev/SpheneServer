using SpheneServer.Hubs;
using System.Runtime.CompilerServices;

namespace SpheneServer.Utils;

public class SpheneHubLogger
{
    private readonly SpheneHub _hub;
    private readonly ILogger<SpheneHub> _logger;

    public SpheneHubLogger(SpheneHub hub, ILogger<SpheneHub> logger)
    {
        _hub = hub;
        _logger = logger;
    }

    public static object[] Args(params object[] args)
    {
        return args;
    }

    /// <summary>Per-invocation call trace. Routine traffic - Debug level only.</summary>
    public void LogCall(object[] args = null, [CallerMemberName] string methodName = "")
    {
        if (!_logger.IsEnabled(LogLevel.Debug)) return;
        _logger.LogDebug("{uid}:{method}{args}", _hub.UserUID, methodName, FormatArgs(args));
    }

    /// <summary>Meaningful lifecycle/state events (connect, disconnect, group lifecycle).</summary>
    public void LogInfo(string message, params object[] args)
    {
        var allArgs = new object[(args?.Length ?? 0) + 1];
        allArgs[0] = _hub.UserUID;
        if (args != null) Array.Copy(args, 0, allArgs, 1, args.Length);
        _logger.LogInformation("{uid}|" + message, allArgs);
    }

    /// <summary>Rejected or anomalous hub calls - always visible at Warning.</summary>
    public void LogCallWarning(object[] args = null, [CallerMemberName] string methodName = "")
    {
        _logger.LogWarning("{uid}:{method}{args}", _hub.UserUID, methodName, FormatArgs(args));
    }

    /// <summary>Exception-path events - always visible at Warning with the exception attached.</summary>
    public void LogWarning(Exception ex, string message, params object[] args)
    {
        var allArgs = new object[(args?.Length ?? 0) + 1];
        allArgs[0] = _hub.UserUID;
        if (args != null) Array.Copy(args, 0, allArgs, 1, args.Length);
        _logger.LogWarning(ex, "{uid}|" + message, allArgs);
    }

    public void LogDebug(string message, params object[] args)
    {
        _logger.LogDebug(message, args);
    }

    private static string FormatArgs(object[] args)
    {
        return args != null && args.Length != 0 ? "|" + string.Join(":", args) : string.Empty;
    }
}
