using System.Globalization;

namespace ServiceNowAutoUpdater.Helpers;

/// <summary>
/// ตัวช่วยแปลงและคำนวณวันที่ของ ServiceNow โดยใช้ CultureInfo.InvariantCulture เสมอ
/// เพื่อป้องกันปัญหาปี พ.ศ. (2569) กับ ค.ศ. (2026) บนเครื่อง Windows ภาษาไทย
/// </summary>
public static class ServiceNowDateHelper
{
    private static readonly string[] FallbackDateTimeFormats =
    [
        "yyyy-MM-dd HH:mm:ss",
        "dd-MM-yyyy HH:mm:ss",
        "dd/MM/yyyy HH:mm:ss",
        "MM/dd/yyyy HH:mm:ss",
        "MM-dd-yyyy HH:mm:ss",
        "dd.MM.yyyy HH:mm:ss",
        "yyyy/MM/dd HH:mm:ss",
        "yyyy-MM-dd HH:mm",
        "dd-MM-yyyy HH:mm",
        "dd/MM/yyyy HH:mm",
        "MM/dd/yyyy HH:mm",
        "yyyy-MM-dd hh:mm:ss tt",
        "dd/MM/yyyy hh:mm:ss tt",
        "MM/dd/yyyy hh:mm:ss tt",
        "yyyy-MM-dd",
        "dd-MM-yyyy",
        "dd/MM/yyyy"
    ];

    public static string? ConvertServiceNowFormatToDotNet(string? serviceNowFormat)
    {
        if (string.IsNullOrWhiteSpace(serviceNowFormat))
        {
            return null;
        }

        return serviceNowFormat.Trim().Replace("a", "tt", StringComparison.Ordinal);
    }

    public static bool TryParseServiceNowDateTime(
        string rawValue,
        string? serviceNowUserFormat,
        out DateTime parsedDateTime,
        out string matchedDotNetFormat)
    {
        var cleanValue = rawValue.Trim();
        var preferredFormat = ConvertServiceNowFormatToDotNet(serviceNowUserFormat);

        if (!string.IsNullOrWhiteSpace(preferredFormat) &&
            DateTime.TryParseExact(
                cleanValue,
                preferredFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out parsedDateTime))
        {
            matchedDotNetFormat = preferredFormat;
            return true;
        }

        foreach (var format in FallbackDateTimeFormats)
        {
            if (DateTime.TryParseExact(
                cleanValue,
                format,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out parsedDateTime))
            {
                matchedDotNetFormat = format;
                return true;
            }
        }

        parsedDateTime = default;
        matchedDotNetFormat = preferredFormat ?? "yyyy-MM-dd HH:mm:ss";
        return false;
    }

    /// <summary>
    /// คำนวณวันครบกำหนดใหม่สำหรับการต่ออายุ:
    /// บวก extendByDays ต่อจาก Due Date เดิม (แต่ถ้าเวลาเดิมเลยกำหนดไปแล้ว ให้บวก extendByDays นับจากเวลาปัจจุบัน)
    /// </summary>
    public static DateTime CalculateExtendedDueDate(DateTime currentDueDate, int extendByDays, DateTime now)
    {
        var baseTime = currentDueDate < now ? now : currentDueDate;
        return baseTime.AddDays(extendByDays);
    }

    /// <summary>
    /// คำนวณ "วันศุกร์ที่ N ที่จะถึงนับจากวันปัจจุบัน" พร้อมกำหนดเวลา (เช่น 17:00:00)
    /// ตัวอย่าง:
    /// - วันเสาร์ 2026-12-05 -> ศุกร์ที่ 1 = 2026-12-11, ศุกร์ที่ 2 = 2026-12-18
    /// - วันพฤหัส 2026-12-10 -> ศุกร์ที่ 1 = 2026-12-11, ศุกร์ที่ 2 = 2026-12-18
    /// - วันศุกร์ 2026-12-11 -> ศุกร์ที่ 1 ที่จะถึง = 2026-12-18, ศุกร์ที่ 2 ที่จะถึง = 2026-12-25
    /// </summary>
    public static DateTime CalculateNthUpcomingFriday(DateTime referenceDate, int occurrence, string timeOfDay = "17:00:00")
    {
        var n = Math.Max(1, occurrence);
        var daysUntilFirstFriday = ((int)DayOfWeek.Friday - (int)referenceDate.DayOfWeek + 7) % 7;
        if (daysUntilFirstFriday == 0)
        {
            daysUntilFirstFriday = 7;
        }

        var totalDaysToAdd = daysUntilFirstFriday + ((n - 1) * 7);
        var targetDate = referenceDate.Date.AddDays(totalDaysToAdd);

        if (!TimeSpan.TryParseExact(timeOfDay.Trim(), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var parsedTime) &&
            !TimeSpan.TryParse(timeOfDay.Trim(), CultureInfo.InvariantCulture, out parsedTime))
        {
            parsedTime = new TimeSpan(17, 0, 0);
        }

        return targetDate.Add(parsedTime);
    }

    public static string FormatForServiceNow(DateTime dateTime, string? serviceNowOrDotNetFormat)
    {
        var dotNetFormat = ConvertServiceNowFormatToDotNet(serviceNowOrDotNetFormat) ?? "yyyy-MM-dd HH:mm:ss";
        return dateTime.ToString(dotNetFormat, CultureInfo.InvariantCulture);
    }
}
