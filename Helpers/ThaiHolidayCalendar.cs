using System.Globalization;

namespace ServiceNowAutoUpdater.Helpers;

/// <summary>
/// ปฏิทินวันหยุดนักขัตฤกษ์ของประเทศไทย (อ้างอิงวันหยุดประจำปี + วันสำคัญทางศาสนา + วันหยุดชดเชยเมื่อตรงเสาร์-อาทิตย์)
/// พร้อมรองรับวันหยุดเพิ่มเติมจาก appsettings.json (AdditionalThaiHolidays)
/// </summary>
public static class ThaiHolidayCalendar
{
    private static readonly (int Month, int Day, string Name)[] FixedAnnualHolidays =
    [
        (1, 1, "วันขึ้นปีใหม่"),
        (4, 6, "วันจักรี"),
        (4, 13, "วันสงกรานต์"),
        (4, 14, "วันสงกรานต์"),
        (4, 15, "วันสงกรานต์"),
        (5, 1, "วันแรงงานแห่งชาติ"),
        (5, 4, "วันฉัตรมงคล"),
        (6, 3, "วันเฉลิมพระชนมพรรษา สมเด็จพระนางเจ้าฯ พระบรมราชินี"),
        (7, 28, "วันเฉลิมพระชนมพรรษา พระบาทสมเด็จพระเจ้าอยู่หัว"),
        (8, 12, "วันแม่แห่งชาติ"),
        (10, 13, "วันนวมินทรมหาราช"),
        (10, 23, "วันปิยมหาราช"),
        (12, 5, "วันพ่อแห่งชาติ"),
        (12, 10, "วันรัฐธรรมนูญ"),
        (12, 31, "วันสิ้นปี")
    ];

    // วันหยุดทางพุทธศาสนาตามปฏิทินจันทรคติ (มาฆบูชา, วิสาขบูชา, อาสาฬหบูชา, เข้าพรรษา)
    private static readonly Dictionary<int, (int Month, int Day, string Name)[]> LunarHolidaysByYear = new()
    {
        [2025] =
        [
            (2, 12, "วันมาฆบูชา"),
            (5, 11, "วันวิสาขบูชา"),
            (7, 10, "วันอาสาฬหบูชา"),
            (7, 11, "วันเข้าพรรษา")
        ],
        [2026] =
        [
            (3, 3, "วันมาฆบูชา"),
            (5, 31, "วันวิสาขบูชา"),
            (7, 29, "วันอาสาฬหบูชา"),
            (7, 30, "วันเข้าพรรษา")
        ],
        [2027] =
        [
            (2, 21, "วันมาฆบูชา"),
            (5, 20, "วันวิสาขบูชา"),
            (7, 18, "วันอาสาฬหบูชา"),
            (7, 19, "วันเข้าพรรษา")
        ],
        [2028] =
        [
            (2, 10, "วันมาฆบูชา"),
            (5, 8, "วันวิสาขบูชา"),
            (7, 6, "วันอาสาฬหบูชา"),
            (7, 7, "วันเข้าพรรษา")
        ],
        [2029] =
        [
            (2, 28, "วันมาฆบูชา"),
            (5, 27, "วันวิสาขบูชา"),
            (7, 25, "วันอาสาฬหบูชา"),
            (7, 26, "วันเข้าพรรษา")
        ],
        [2030] =
        [
            (2, 17, "วันมาฆบูชา"),
            (5, 16, "วันวิสาขบูชา"),
            (7, 15, "วันอาสาฬหบูชา"),
            (7, 16, "วันเข้าพรรษา")
        ]
    };

    private static readonly object CacheLock = new();
    private static readonly Dictionary<int, Dictionary<DateOnly, string>> YearHolidayCache = new();

    public static bool IsWeekend(DateOnly date) =>
        date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    public static bool TryGetHolidayName(
        DateOnly date,
        out string? holidayName,
        IEnumerable<string>? additionalHolidays = null)
    {
        var yearHolidays = GetObservedHolidaysForYear(date.Year);
        if (yearHolidays.TryGetValue(date, out holidayName))
        {
            return true;
        }

        // เผื่อกรณีวันสิ้นปี (31 ธ.ค.) ของปีก่อนตรงเสาร์-อาทิตย์ แล้ววันชดเชยล้ำมาต้นเดือน ม.ค.
        if (date.Month == 1 && date.Day <= 4)
        {
            var prevYearHolidays = GetObservedHolidaysForYear(date.Year - 1);
            if (prevYearHolidays.TryGetValue(date, out holidayName))
            {
                return true;
            }
        }

        if (additionalHolidays is not null)
        {
            foreach (var raw in additionalHolidays)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                if (DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var extraDate) &&
                    extraDate == date)
                {
                    holidayName = "วันหยุดเพิ่มเติมตามการตั้งค่า";
                    return true;
                }
            }
        }

        holidayName = null;
        return false;
    }

    public static bool IsNonWorkingDay(
        DateOnly date,
        out string? reason,
        IEnumerable<string>? additionalHolidays = null)
    {
        if (TryGetHolidayName(date, out var holidayName, additionalHolidays))
        {
            reason = holidayName;
            return true;
        }

        if (date.DayOfWeek == DayOfWeek.Saturday)
        {
            reason = "วันเสาร์";
            return true;
        }

        if (date.DayOfWeek == DayOfWeek.Sunday)
        {
            reason = "วันอาทิตย์";
            return true;
        }

        reason = null;
        return false;
    }

    /// <summary>
    /// หากวันที่ตกวันเสาร์-อาทิตย์ หรือวันหยุดนักขัตฤกษ์ไทย จะเลื่อนไปเป็นวันทำการถัดไป (คงเวลาเดิมไว้)
    /// </summary>
    public static DateTime AdjustToNextBusinessDay(
        DateTime dateTime,
        IEnumerable<string>? additionalHolidays = null)
    {
        return AdjustToNextBusinessDay(dateTime, out _, additionalHolidays);
    }

    public static DateTime AdjustToNextBusinessDay(
        DateTime dateTime,
        out List<string> skippedReasons,
        IEnumerable<string>? additionalHolidays = null)
    {
        skippedReasons = [];
        var current = dateTime;

        // ป้องกันลูปไม่รู้จบกรณีมีการตั้งค่าผิดพลาด
        for (var i = 0; i < 31; i++)
        {
            var dateOnly = DateOnly.FromDateTime(current);
            if (!IsNonWorkingDay(dateOnly, out var reason, additionalHolidays))
            {
                return current;
            }

            skippedReasons.Add($"{dateOnly:yyyy-MM-dd} ({reason})");
            current = current.AddDays(1);
        }

        return current;
    }

    private static Dictionary<DateOnly, string> GetObservedHolidaysForYear(int year)
    {
        lock (CacheLock)
        {
            if (YearHolidayCache.TryGetValue(year, out var cached))
            {
                return cached;
            }

            var rawHolidays = new List<(DateOnly Date, string Name)>();

            foreach (var (month, day, name) in FixedAnnualHolidays)
            {
                rawHolidays.Add((new DateOnly(year, month, day), name));
            }

            if (LunarHolidaysByYear.TryGetValue(year, out var lunarList))
            {
                foreach (var (month, day, name) in lunarList)
                {
                    rawHolidays.Add((new DateOnly(year, month, day), name));
                }
            }

            var observed = new Dictionary<DateOnly, string>();
            foreach (var (date, name) in rawHolidays.OrderBy(h => h.Date))
            {
                observed.TryAdd(date, name);
            }

            // คำนวณวันหยุดชดเชยอัตโนมัติเมื่อวันหยุดนักขัตฤกษ์ตรงกับวันเสาร์หรือวันอาทิตย์
            foreach (var (date, name) in rawHolidays.OrderBy(h => h.Date))
            {
                if (!IsWeekend(date))
                {
                    continue;
                }

                var sub = date.AddDays(1);
                while (IsWeekend(sub) || observed.ContainsKey(sub))
                {
                    sub = sub.AddDays(1);
                }

                observed[sub] = $"วันหยุดชดเชย{name}";
            }

            YearHolidayCache[year] = observed;
            return observed;
        }
    }
}
