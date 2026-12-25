using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ServiceNowAutoUpdater.Helpers;

public sealed record TimesheetSnapshot(
    string FilePath,
    string FileName,
    DateTime? PeriodDate,
    int EntryCount,
    string SummaryText);

/// <summary>
/// อ่านไฟล์ Timesheet (.xlsx) ของ Period ล่าสุดจากโฟลเดอร์ที่กำหนด (เช่น Timesheet_16Dec2026.xlsx)
/// ใช้ OpenXML (ZipArchive + XDocument) โดยตรง ไม่ต้องพึ่ง NuGet เพิ่มเติม และเปิดแบบ FileShare.ReadWrite
/// เพื่อให้อ่านได้แม้ไฟล์ถูกเปิดค้างอยู่ใน Excel
/// </summary>
public static partial class TimesheetReader
{
    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";

    [GeneratedRegex(@"^Timesheet_(\d{1,2}[A-Za-z]{3}\d{4})\.xlsx$", RegexOptions.IgnoreCase)]
    private static partial Regex PeriodFileNameRegex();

    [GeneratedRegex(@"^([A-Z]+)\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex CellColumnRegex();

    public static TimesheetSnapshot? TryLoadLatestPeriodTimesheet(string? folderPath, int maxSummaryChars = 2500)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return null;
        }

        var trimmedFolder = folderPath.Trim();
        if (!Directory.Exists(trimmedFolder))
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"[TIMESHEET] ไม่พบโฟลเดอร์ Timesheet: {trimmedFolder}");
            Console.ResetColor();
            return null;
        }

        var selected = FindLatestPeriodFile(trimmedFolder);
        if (selected is null)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"[TIMESHEET] ไม่พบไฟล์ Timesheet_*.xlsx ในโฟลเดอร์: {trimmedFolder}");
            Console.ResetColor();
            return null;
        }

        try
        {
            var rows = ReadFirstWorksheetRows(selected.Value.FilePath);
            if (rows.Count == 0)
            {
                return null;
            }

            var (entryCount, summaryText) = FormatTimesheetSummary(
                selected.Value.FileName,
                selected.Value.PeriodDate,
                rows,
                maxSummaryChars);

            if (entryCount == 0 || string.IsNullOrWhiteSpace(summaryText))
            {
                return null;
            }

            return new TimesheetSnapshot(
                selected.Value.FilePath,
                selected.Value.FileName,
                selected.Value.PeriodDate,
                entryCount,
                summaryText);
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"[TIMESHEET] ไม่สามารถอ่านไฟล์ '{selected.Value.FileName}' ได้: {ex.Message}");
            Console.ResetColor();
            return null;
        }
    }

    private static (string FilePath, string FileName, DateTime? PeriodDate)? FindLatestPeriodFile(string folderPath)
    {
        var xlsxFiles = Directory.EnumerateFiles(folderPath, "*.xlsx", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .Where(fi => !fi.Name.StartsWith("~$", StringComparison.Ordinal))
            .ToList();

        if (xlsxFiles.Count == 0)
        {
            return null;
        }

        // 1) เลือกไฟล์ที่ตรงรูปแบบ Timesheet_{ddMMMyyyy}.xlsx ที่มีวันที่ Period ล่าสุด
        var periodMatches = new List<(FileInfo File, DateTime PeriodDate)>();
        foreach (var fi in xlsxFiles)
        {
            var match = PeriodFileNameRegex().Match(fi.Name);
            if (!match.Success)
            {
                continue;
            }

            if (DateTime.TryParseExact(
                match.Groups[1].Value,
                ["ddMMMyyyy", "dMMMyyyy"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var periodDate))
            {
                periodMatches.Add((fi, periodDate));
            }
        }

        if (periodMatches.Count > 0)
        {
            var best = periodMatches
                .OrderByDescending(x => x.PeriodDate)
                .ThenByDescending(x => x.File.LastWriteTimeUtc)
                .First();
            return (best.File.FullName, best.File.Name, best.PeriodDate);
        }

        // 2) Fallback: ไฟล์ Timesheet*.xlsx ที่แก้ไขล่าสุด
        var fallback = xlsxFiles
            .Where(fi => fi.Name.StartsWith("Timesheet", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .FirstOrDefault();

        return fallback is not null
            ? (fallback.FullName, fallback.Name, null)
            : null;
    }

    private static List<Dictionary<int, string>> ReadFirstWorksheetRows(string xlsxPath)
    {
        using var fs = new FileStream(xlsxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        var sharedStrings = ReadSharedStrings(zip);
        var sheetEntryPath = ResolveFirstWorksheetPath(zip);
        var sheetEntry = zip.GetEntry(sheetEntryPath)
            ?? throw new InvalidOperationException($"ไม่พบ Worksheet '{sheetEntryPath}' ในไฟล์ Excel");

        using var sheetStream = sheetEntry.Open();
        var doc = XDocument.Load(sheetStream);
        var sheetData = doc.Root?.Element(MainNs + "sheetData");
        if (sheetData is null)
        {
            return [];
        }

        var result = new List<Dictionary<int, string>>();
        foreach (var rowEl in sheetData.Elements(MainNs + "row"))
        {
            var rowCells = new Dictionary<int, string>();
            var fallbackColIndex = 0;

            foreach (var cellEl in rowEl.Elements(MainNs + "c"))
            {
                var cellRef = cellEl.Attribute("r")?.Value;
                var colIndex = !string.IsNullOrWhiteSpace(cellRef)
                    ? ParseColumnIndex(cellRef)
                    : fallbackColIndex;
                fallbackColIndex = colIndex + 1;

                var value = ReadCellValue(cellEl, sharedStrings);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    rowCells[colIndex] = value.Trim();
                }
            }

            if (rowCells.Count > 0)
            {
                result.Add(rowCells);
            }
        }

        return result;
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null)
        {
            return [];
        }

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        var list = new List<string>();
        foreach (var si in doc.Root?.Elements(MainNs + "si") ?? [])
        {
            var sb = new StringBuilder();
            foreach (var t in si.Descendants(MainNs + "t"))
            {
                sb.Append(t.Value);
            }
            list.Add(sb.ToString());
        }
        return list;
    }

    private static string ResolveFirstWorksheetPath(ZipArchive zip)
    {
        try
        {
            var wbEntry = zip.GetEntry("xl/workbook.xml");
            var relsEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
            if (wbEntry is not null && relsEntry is not null)
            {
                using var wbStream = wbEntry.Open();
                var wbDoc = XDocument.Load(wbStream);
                var firstSheet = wbDoc.Root?
                    .Element(MainNs + "sheets")?
                    .Elements(MainNs + "sheet")
                    .FirstOrDefault();
                var relId = firstSheet?.Attribute(RelNs + "id")?.Value;

                if (!string.IsNullOrWhiteSpace(relId))
                {
                    using var relsStream = relsEntry.Open();
                    var relsDoc = XDocument.Load(relsStream);
                    var rel = relsDoc.Root?
                        .Elements(PkgRelNs + "Relationship")
                        .FirstOrDefault(r => string.Equals(r.Attribute("Id")?.Value, relId, StringComparison.Ordinal));
                    var target = rel?.Attribute("Target")?.Value?.TrimStart('/');
                    if (!string.IsNullOrWhiteSpace(target))
                    {
                        return target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)
                            ? target
                            : $"xl/{target}";
                    }
                }
            }
        }
        catch
        {
            // fallback ด้านล่าง
        }

        return "xl/worksheets/sheet1.xml";
    }

    private static string ReadCellValue(XElement cellEl, IReadOnlyList<string> sharedStrings)
    {
        var cellType = cellEl.Attribute("t")?.Value;

        if (string.Equals(cellType, "inlineStr", StringComparison.Ordinal))
        {
            var isEl = cellEl.Element(MainNs + "is");
            if (isEl is null) return "";
            var sb = new StringBuilder();
            foreach (var t in isEl.Descendants(MainNs + "t"))
            {
                sb.Append(t.Value);
            }
            return sb.ToString();
        }

        var rawValue = cellEl.Element(MainNs + "v")?.Value;
        if (string.IsNullOrEmpty(rawValue))
        {
            return "";
        }

        if (string.Equals(cellType, "s", StringComparison.Ordinal) &&
            int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) &&
            idx >= 0 && idx < sharedStrings.Count)
        {
            return sharedStrings[idx];
        }

        if (string.Equals(cellType, "b", StringComparison.Ordinal))
        {
            return rawValue == "1" ? "TRUE" : "FALSE";
        }

        return rawValue;
    }

    private static int ParseColumnIndex(string cellRef)
    {
        var match = CellColumnRegex().Match(cellRef);
        if (!match.Success)
        {
            return 0;
        }

        var colLetters = match.Groups[1].Value.ToUpperInvariant();
        var index = 0;
        foreach (var ch in colLetters)
        {
            index = index * 26 + (ch - 'A' + 1);
        }
        return index - 1;
    }

    private static (int EntryCount, string SummaryText) FormatTimesheetSummary(
        string fileName,
        DateTime? periodDate,
        List<Dictionary<int, string>> rows,
        int maxSummaryChars)
    {
        var headerRow = rows[0];
        var taskNoCol = -1;
        var descCol = -1;
        var dayColumns = new List<(int ColIdx, string DayLabel)>();

        foreach (var (colIdx, headerText) in headerRow.OrderBy(kv => kv.Key))
        {
            var norm = headerText.Trim().ToLowerInvariant();
            if (taskNoCol < 0 && (norm.Contains("task no") || norm == "task" || norm == "ticket" || norm == "number"))
            {
                taskNoCol = colIdx;
            }
            else if (descCol < 0 && (norm.Contains("description") || norm.Contains("item/task") || norm.Contains("detail")))
            {
                descCol = colIdx;
            }
            else if (int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dayNum) &&
                     dayNum is >= 1 and <= 31)
            {
                dayColumns.Add((colIdx, dayNum.ToString(CultureInfo.InvariantCulture)));
            }
        }

        // Fallback ตำแหน่งคอลัมน์มาตรฐานของไฟล์ Timesheet (A = Task No, D = Item/Task Description)
        if (taskNoCol < 0) taskNoCol = 0;
        if (descCol < 0) descCol = 3;

        var periodMonthYear = periodDate.HasValue
            ? periodDate.Value.ToString("MMM yyyy", CultureInfo.InvariantCulture)
            : "";

        var lines = new List<string>();
        var entryCount = 0;

        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            row.TryGetValue(taskNoCol, out var taskNo);
            row.TryGetValue(descCol, out var desc);

            taskNo = (taskNo ?? "").Trim();
            desc = Regex.Replace((desc ?? "").Trim(), @"\s+", " ");

            if (string.IsNullOrWhiteSpace(taskNo) && string.IsNullOrWhiteSpace(desc))
            {
                continue;
            }

            // ข้ามแถวสรุปยอดรวมท้ายตาราง (ถ้ามี)
            if (taskNo.Equals("Total", StringComparison.OrdinalIgnoreCase) ||
                desc.Equals("Total", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var loggedDays = new List<string>();
            foreach (var (colIdx, dayLabel) in dayColumns)
            {
                if (row.TryGetValue(colIdx, out var hrsStr) &&
                    double.TryParse(hrsStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var hrs) &&
                    hrs > 0)
                {
                    var dayPrefix = string.IsNullOrEmpty(periodMonthYear)
                        ? $"วันที่ {dayLabel}"
                        : $"{dayLabel} {periodMonthYear}";
                    loggedDays.Add($"{dayPrefix}: {hrs:0.##} ชม.");
                }
            }

            var shortDesc = desc.Length > 180 ? desc[..180] + "..." : desc;
            var daySuffix = loggedDays.Count > 0 ? $" ({string.Join(", ", loggedDays)})" : "";
            var label = !string.IsNullOrWhiteSpace(taskNo) && !string.IsNullOrWhiteSpace(shortDesc)
                ? $"{taskNo} | {shortDesc}"
                : !string.IsNullOrWhiteSpace(taskNo) ? taskNo : shortDesc;

            lines.Add($"- {label}{daySuffix}");
            entryCount++;
        }

        if (lines.Count == 0)
        {
            return (0, "");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"ไฟล์ Timesheet รอบล่าสุด: {fileName}");
        foreach (var line in lines)
        {
            if (sb.Length + line.Length + 2 > maxSummaryChars)
            {
                sb.AppendLine("... (ยังมีรายการเพิ่มเติมใน Timesheet)");
                break;
            }
            sb.AppendLine(line);
        }

        return (entryCount, sb.ToString().TrimEnd());
    }
}
