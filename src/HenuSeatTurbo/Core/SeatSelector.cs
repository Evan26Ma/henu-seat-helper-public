using System.Globalization;

namespace HenuSeatTurbo.Core;

public static class SeatSelector
{
    public static DateOnly TargetDate(string choice, DateTimeOffset schoolNow)
    {
        var today = DateOnly.FromDateTime(schoolNow.ToOffset(HenuCrypto.BeijingOffset).DateTime);
        return choice switch
        {
            "today" => today,
            "tomorrow" => today.AddDays(1),
            _ => WireJson.ParseDate(choice) is { } date && choice.Length == 10
                ? date : throw new HenuException(ErrorKind.InvalidConfiguration)
        };
    }

    public static DateOnly ResolveDate(string choice, IReadOnlyList<DateOnly> openDates, DateTimeOffset schoolNow)
    {
        var target = TargetDate(choice, schoolNow);
        if (!openDates.Contains(target))
            throw new HenuException(choice == "tomorrow" ? ErrorKind.TomorrowNotOpen : ErrorKind.DateNotOpen);
        return target;
    }

    public static ReservationTiming ResolveTiming(SpaceMap map, DateOnly day, DateTimeOffset schoolNow,
        string preferredStart = "", string preferredEnd = "")
    {
        var row = map.Days.FirstOrDefault(item => item.Day == day)
            ?? throw new HenuException(ErrorKind.TimingUnavailable);
        if (map.ReserveType == 1 && row.Times.FirstOrDefault() is { Id.Length: > 0 } segment)
            return new(day, segment.Id, "", "", segment.StartTime, segment.EndTime);

        if (map.ReserveType != 3)
            throw new HenuException(ErrorKind.TimingUnavailable);

        var start = Time(row.StartTime);
        var end = Time(row.EndTime);
        if (preferredStart.Length > 0) start = Max(start, Time(preferredStart));
        if (preferredEnd.Length > 0) end = Min(end, Time(preferredEnd));

        var beijing = schoolNow.ToOffset(HenuCrypto.BeijingOffset);
        if (day == DateOnly.FromDateTime(beijing.DateTime) && beijing.TimeOfDay > start.ToTimeSpan())
        {
            var minute = Math.Ceiling(beijing.TimeOfDay.TotalMinutes);
            if (minute >= 1440) throw new HenuException(ErrorKind.TimingUnavailable);
            start = Max(start, TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(minute)));
        }

        if (end <= start) throw new HenuException(ErrorKind.TimingUnavailable);
        return new(day, "", start.ToString("HH:mm", CultureInfo.InvariantCulture),
            end.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    public static bool IsCorridorExactOnlyArea(string? areaName, string? floorName = null)
    {
        var text = string.Concat(floorName, " ", areaName);
        if (!text.Contains("走廊", StringComparison.Ordinal)) return false;
        return text.Contains("二楼", StringComparison.Ordinal) || text.Contains("2楼", StringComparison.Ordinal)
            || text.Contains("二层", StringComparison.Ordinal) || text.Contains("2层", StringComparison.Ordinal)
            || text.Contains("2F", StringComparison.OrdinalIgnoreCase)
            || text.Contains("三楼", StringComparison.Ordinal) || text.Contains("3楼", StringComparison.Ordinal)
            || text.Contains("三层", StringComparison.Ordinal) || text.Contains("3层", StringComparison.Ordinal)
            || text.Contains("3F", StringComparison.OrdinalIgnoreCase);
    }

    public static SeatPreference EnforceAreaRules(SeatPreference preference, string? areaName, string? floorName = null) =>
        IsCorridorExactOnlyArea(areaName, floorName) && preference.Mode is "nearby" or "any"
            ? preference with { Mode = "exact" }
            : preference;

    public static Seat? Select(IReadOnlyList<Seat> seats, SeatPreference preference)
    {
        var banned = new HashSet<string>(preference.BannedSeatNos, StringComparer.Ordinal);
        var available = seats.Where(seat => seat.IsAvailable && !banned.Contains(seat.Number)).ToArray();
        return preference.Mode switch
        {
            "exact" => Find(available, preference.SeatIds, preference.SeatNumbers),
            "nearby" => Find(available, preference.SeatIds, preference.SeatNumbers)
                ?? FindNearby(seats, available, preference),
            "tiered" => preference.Tiers.SelectMany(group => group)
                .Select(key => available.FirstOrDefault(seat => seat.Id == key || seat.Number == key))
                .FirstOrDefault(seat => seat is not null),
            "any" => available.FirstOrDefault(),
            _ => throw new HenuException(ErrorKind.InvalidConfiguration)
        };
    }

    private static Seat? Find(IReadOnlyList<Seat> seats, string[] ids, string[] numbers) =>
        ids.Select(id => seats.FirstOrDefault(seat => seat.Id == id))
            .Concat(numbers.Select(no => seats.FirstOrDefault(seat => seat.Number == no)))
            .FirstOrDefault(seat => seat is not null);

    private static Seat? FindNearby(IReadOnlyList<Seat> seats, IReadOnlyList<Seat> available,
        SeatPreference preference)
    {
        var reference = Find(seats, preference.SeatIds, preference.SeatNumbers);
        if (reference is { X: double x, Y: double y })
        {
            var closest = available.Where(seat => seat.X.HasValue && seat.Y.HasValue)
                .MinBy(seat => Square(seat.X!.Value - x) + Square(seat.Y!.Value - y));
            if (closest is not null) return closest;
        }

        var number = reference?.Number ?? preference.SeatNumbers.FirstOrDefault();
        if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var target))
            return null;

        Seat? best = null;
        var distance = long.MaxValue;
        foreach (var seat in available)
        {
            if (!long.TryParse(seat.Number, NumberStyles.None, CultureInfo.InvariantCulture, out var candidate))
                continue;
            var gap = Math.Abs(candidate - target);
            if (best is null || gap < distance)
            {
                best = seat;
                distance = gap;
            }
        }
        return best;
    }

    private static double Square(double value) => value * value;
    private static TimeOnly Max(TimeOnly a, TimeOnly b) => a > b ? a : b;
    private static TimeOnly Min(TimeOnly a, TimeOnly b) => a < b ? a : b;
    private static TimeOnly Time(string text) =>
        TimeOnly.TryParseExact(WireJson.TimeText(text), "HH:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var time) ? time : throw new HenuException(ErrorKind.TimingUnavailable);
}
