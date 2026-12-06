using Stampeded.Interop;

namespace Stampeded;

/// <summary>How a recurring schedule behaves across daylight-saving changes.</summary>
public enum DstPolicy
{
    /// <summary>Fire at fixed instants; suggested when the hour field is a wildcard or step.</summary>
    Instant,
    /// <summary>Fire at local wall-clock times; suggested when the expression names explicit hours.</summary>
    WallClock
}

/// <summary>Validates cron schedules exactly as the upstream daemon reads them.</summary>
public static class StampededCron
{
    /// <summary>
    /// Check an expression and IANA time zone. Returns the DST policy the daemon uses when the
    /// schedule names none, or throws <see cref="StampededException"/> with the upstream reason.
    /// </summary>
    public static DstPolicy Check(string expression, string timeZone = "UTC")
    {
        NativeCall.ValidateString(expression, nameof(expression));
        NativeCall.ValidateString(timeZone, nameof(timeZone));
        if (!NativeCall.Succeeded(NativeMethods.CronCheck(expression, timeZone, out var pointer), "cron_check"))
            throw new InvalidOperationException("cron_check returned no result.");
        return NativeCall.String(pointer) switch
        {
            "instant" => DstPolicy.Instant,
            "wall_clock" => DstPolicy.WallClock,
            var other => throw new InvalidOperationException($"The native library returned unknown DST policy '{other}'.")
        };
    }
}
