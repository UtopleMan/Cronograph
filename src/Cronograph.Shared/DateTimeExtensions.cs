namespace Cronograph.Shared;

public static class DateTimeExtensions
{
    public static long ToEpoch(this DateTimeOffset dateTime) =>
        (long)(dateTime.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
}
