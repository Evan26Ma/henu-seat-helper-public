using System.Globalization;
using System.Text.Json;

namespace HenuSeatTurbo.Core;

public enum BookingStatus { Success, AlreadyReserved, Failed, Unverified, Skipped }
public enum ReservationState { Reserved, InUse, Away }
public enum ErrorKind
{
    None, InvalidConfiguration, Network, Timeout, Authentication, DeviceConflict,
    PasswordRejected, CaptchaRequired, BrowserRequired, BrowserMissing, BrowserFailed,
    DateNotOpen, TomorrowNotOpen, AreaUnavailable, TimingUnavailable, SeatUnavailable,
    ReservationConflict, Rejected, InvalidResponse, VerificationFailed, Cancelled,
    BookingTooEarly, CorridorExactOnly
}

public static class HumanizeError
{
    public static string Translate(ErrorKind kind) => kind switch
    {
        ErrorKind.None => "",
        ErrorKind.InvalidConfiguration => "请检查预约配置。",
        ErrorKind.Network => "连接学校服务失败，请检查网络。",
        ErrorKind.Timeout => "学校服务响应超时。",
        ErrorKind.Authentication => "登录已失效，请重新登录。",
        ErrorKind.DeviceConflict => "账号已在其他设备登录（学校系统同一时间仅支持单设备在线，属正常现象）；助手在每次操作前会自动重新登录，网页辅助登录请点击重新登录。",
        ErrorKind.PasswordRejected => "登录失败，请检查学号、密码和验证码。",
        ErrorKind.CaptchaRequired => "请输入图形验证码后继续登录。",
        ErrorKind.BrowserRequired => "请在弹出的窗口中完成统一身份认证。",
        ErrorKind.BrowserMissing => "找不到 Microsoft Edge，无法打开备用登录窗口。",
        ErrorKind.BrowserFailed => "备用登录窗口未能完成登录。",
        ErrorKind.DateNotOpen => "指定日期还没开放预约。",
        ErrorKind.TomorrowNotOpen => "明天座位还没开放预约",
        ErrorKind.AreaUnavailable => "没找到配置中的阅览室区域。",
        ErrorKind.TimingUnavailable => "指定日期没有可预约时段。",
        ErrorKind.SeatUnavailable => "所选座位已不可用。",
        ErrorKind.ReservationConflict => "该日期已有预约，请先查看预约记录。",
        ErrorKind.Rejected => "学校服务拒绝了本次操作。",
        ErrorKind.InvalidResponse => "学校服务返回的数据格式有变化。",
        ErrorKind.VerificationFailed => "操作结果暂未确认，请查看预约记录。",
        ErrorKind.Cancelled => "操作已停止。",
        ErrorKind.BookingTooEarly => "为规范预约秩序，最早预约时间已设为早上 07:00，07:00 前暂不支持预约。",
        ErrorKind.CorridorExactOnly => "二楼、三楼走廊座位不支持自动选择附近座位或任意空位，只能选择明确的目标座位。",
        _ => "操作暂时无法完成。"
    };
}

public sealed class HenuException(ErrorKind kind) : Exception(HumanizeError.Translate(kind))
{
    public ErrorKind Kind { get; } = kind;
}

public sealed record Campus(string Id, string Name);
public sealed record ReadingArea(string Id, string Name, string FullName, string CampusName,
    string FloorName, int TotalSeats, int FreeSeats);
public sealed record Seat(string Id, string Number, bool IsAvailable,
    double? X = null, double? Y = null, string StatusName = "");
public sealed record SpaceIndex(IReadOnlyList<DateOnly> Dates, IReadOnlyList<Campus> Campuses);
public sealed record TimeSegment(string Id, string StartTime, string EndTime);
public sealed record ReservationDay(DateOnly Day, string StartTime, string EndTime,
    IReadOnlyList<TimeSegment> Times);
public sealed record SpaceMap(int ReserveType, IReadOnlyList<ReservationDay> Days,
    IReadOnlyDictionary<string, Seat> Coordinates);
public sealed record ReservationTiming(DateOnly Day, string Segment, string StartTime, string EndTime,
    string SegmentStart = "", string SegmentEnd = "")
{
    public string DayText => Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
public sealed record Reservation(string Id, string AreaId, string AreaName, string SeatId, string SeatNumber,
    DateOnly? Day, string StartTime, string EndTime, string Segment, ReservationState State, string BackBy,
    string SeatTips, string Type, string Status, string StatusName, bool FlagIn, bool CanSignIn);
public sealed record BookingResult(BookingStatus Status, ErrorKind Error = ErrorKind.None,
    Seat? Seat = null, Reservation? Reservation = null)
{
    public string Message => Error == ErrorKind.None ? Status switch
    {
        BookingStatus.Success => "操作成功。",
        BookingStatus.AlreadyReserved => "已有符合条件的预约。",
        BookingStatus.Skipped when Seat is not null => "试运行已选定座位。",
        BookingStatus.Skipped => "本次未执行操作。",
        _ => HumanizeError.Translate(ErrorKind.VerificationFailed)
    } : HumanizeError.Translate(Error);
}
public sealed record SeatPreference
{
    public string Mode { get; init; } = "exact";
    public string[] SeatIds { get; init; } = [];
    public string[] SeatNumbers { get; init; } = [];
    public string[][] Tiers { get; init; } = [];
    public string[] BannedSeatNos { get; init; } = [];
}
public sealed record AppConfig
{
    public static readonly TimeOnly EarliestOpenAt = new(7, 0);

    public string DateChoice { get; init; } = "tomorrow";
    public string AreaId { get; init; } = "";
    public string AreaName { get; init; } = "";
    public string[] CampusIds { get; init; } = [];
    public string PreferredTimeStart { get; init; } = "08:00";
    public string PreferredTimeEnd { get; init; } = "23:00";
    public TimeOnly OpenAt { get; init; } = EarliestOpenAt;
    public TimeOnly? CheckoutAt { get; init; }
    public bool DryRun { get; init; }
    public SeatPreference SeatPreference { get; init; } = new();
}
public sealed record AccountProfile(string Id, string Name, string Username, string PasswordDpapi);
public sealed record SavedCookie(string Name, string Value, string Domain, string Path, DateTimeOffset? Expires,
    bool Secure = false, bool HttpOnly = false);
public sealed record SavedSession(string Token, List<SavedCookie> Cookies, string? UserInfo, DateTimeOffset CreatedAt);
public sealed record RunRecord(DateTimeOffset CreatedAt, BookingStatus Status, ErrorKind Error, string Message);

internal static class WireJson
{
    public static JsonElement Get(this JsonElement json, string property) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(property, out var value) ? value : default;

    public static string Text(this JsonElement json, params string[] properties)
    {
        if (properties.Length == 0)
            return json.ValueKind switch
            {
                JsonValueKind.String => json.GetString() ?? "",
                JsonValueKind.Number => json.GetRawText(),
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                _ => ""
            };
        foreach (var name in properties)
        {
            var text = json.Get(name).Text();
            if (text.Length > 0) return text;
        }
        return "";
    }

    public static IEnumerable<JsonElement> Items(this JsonElement json) =>
        json.ValueKind == JsonValueKind.Array ? json.EnumerateArray() : Enumerable.Empty<JsonElement>();

    public static int Integer(this JsonElement json, string property) =>
        int.TryParse(json.Text(property), CultureInfo.InvariantCulture, out var number) ? number : 0;

    public static double? Coordinate(this JsonElement json, params string[] names) =>
        double.TryParse(json.Text(names), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number) ? number : null;

    public static DateOnly? ParseDate(string value) =>
        value.Length >= 10 && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

    public static string TimeText(string value)
    {
        var time = value.Length > 10 && value[10] is ' ' or 'T' ? value[11..] : value;
        return time.Length >= 5 && TimeOnly.TryParseExact(time[..5], "HH:mm",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? time[..5] : "";
    }
}
