using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// The world's date and time of day, which the server sends players in message 0x00B so day and night match.
/// Measured on the original: it starts at 08:00 on day 14 of month 2 of year 1370 and runs 24 times faster than
/// real time (an in-game day is an hour). Month lengths are not known; 30 days are assumed.
/// </summary>
public sealed class GameCalendar
{
    public const int MessageSize = 508;
    private const int Speed = 24;
    private const int DaysPerMonth = 30;
    private const int MonthsPerYear = 12;
    private static readonly DateTime Origin = new(1370, 2, 14, 8, 0, 0);

    private readonly long _startTicks = Environment.TickCount64;
    private long _pausedSince = -1;
    private long _pausedFor;

    /// <summary>The clock stands still while the session is paused (0x4DC670).</summary>
    public void Pause(long? tickCount = null)
    {
        if (_pausedSince < 0)
        {
            _pausedSince = tickCount ?? Environment.TickCount64;
        }
    }

    public void Resume(long? tickCount = null)
    {
        if (_pausedSince >= 0)
        {
            _pausedFor += (tickCount ?? Environment.TickCount64) - _pausedSince;
            _pausedSince = -1;
        }
    }

    public (int Year, int Month, int Day, int Hour, int Minute, int Second) Now(long? tickCount = null)
    {
        var at = _pausedSince >= 0 ? _pausedSince : tickCount ?? Environment.TickCount64;
        var elapsed = (at - _startTicks - _pausedFor) / 1000 * Speed;
        var seconds = Origin.Hour * 3600L + elapsed;
        var days = seconds / 86400;
        seconds %= 86400;
        var day = Origin.Day - 1 + days;
        var month = Origin.Month - 1 + day / DaysPerMonth;
        var year = Origin.Year + month / MonthsPerYear;
        return ((int)year, (int)(month % MonthsPerYear) + 1, (int)(day % DaysPerMonth) + 1,
            (int)(seconds / 3600), (int)(seconds / 60 % 60), (int)(seconds % 60));
    }

    /// <summary>Body of 0x00B as the original sends it: four flag bytes, the year, then month to second.</summary>
    public byte[] ToMessageBody(long? tickCount = null)
    {
        var (year, month, day, hour, minute, second) = Now(tickCount);
        var body = new byte[MessageSize];
        body[0] = 1;
        body[3] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), year);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), (ushort)month);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(10), (ushort)day);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(12), (ushort)hour);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(14), (ushort)minute);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16), (ushort)second);
        return body;
    }
}
