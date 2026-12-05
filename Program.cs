using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ServiceNowAutoUpdater.Helpers;
using ServiceNowAutoUpdater.Models;
using ServiceNowAutoUpdater.Services;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

var settings = await LoadAppSettingsAsync("appsettings.json");
using var dualLogger = new DualConsoleFileWriter(Console.Out, settings.LogDirectory);
Console.SetOut(dualLogger);

Console.WriteLine("=========================================================================");
Console.WriteLine(" ServiceNow Ticket Auto-Updater (.NET 10 + Microsoft.Playwright)");
Console.WriteLine("=========================================================================");

if (settings.ServiceNowBaseUrl.Contains("YOUR_INSTANCE", StringComparison.OrdinalIgnoreCase))
{
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine("[WARN] กรุณาแก้ไขค่า 'ServiceNowBaseUrl' ในไฟล์ appsettings.json ให้เป็น Instance จริงขององค์กรก่อนใช้งานจริง");
    Console.ResetColor();
}

// รองรับ CLI Options:
// - `dotnet run`                          -> รันครบทั้ง 3 Job ตามลำดับ (Job 1 -> Job 2 UAT -> Job 3 Extend)
// - `dotnet run -- --headless`            -> รันแบบซ่อนหน้าต่าง Chrome เบื้องหลัง
// - `dotnet run -- --visible`             -> บังคับแสดงหน้าต่าง Chrome
// - `dotnet run -- --job1`                -> รันเฉพาะ Job 1 (Assigned -> Work In Progress + วันศุกร์ที่ 2)
// - `dotnet run -- --job2` หรือ `--uat`    -> รันเฉพาะ Job 2 (ปิด/ยกเลิกเคส UAT ค้างเกิน 7 วัน ตาม close_notes)
// - `dotnet run -- --job3` หรือ `--extend` -> รันเฉพาะ Job 3 (ขยายเวลาเคสใกล้ครบกำหนด +7 วัน)
// - `dotnet run -- --table sc_task`       -> กรองเฉพาะตารางที่ระบุ
// - `dotnet run -- .\tickets.json`        -> รันโหมดอ่านเคสจากไฟล์ JSON/CSV
var fileArg = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && File.Exists(a));
var isFileMode = fileArg is not null ||
                 (args.Length == 0 && settings.ExecutionMode.Equals("FromFile", StringComparison.OrdinalIgnoreCase));

bool? headlessOverride = args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase))
    ? true
    : args.Any(a => a.Equals("--visible", StringComparison.OrdinalIgnoreCase))
        ? false
        : null;

var hasJob1Flag = args.Any(a => a.Equals("--job1", StringComparison.OrdinalIgnoreCase) ||
                                a.Equals("--start-assigned", StringComparison.OrdinalIgnoreCase));
var hasJob2Flag = args.Any(a => a.Equals("--job2", StringComparison.OrdinalIgnoreCase) ||
                                a.Equals("--uat", StringComparison.OrdinalIgnoreCase));
var hasJob3Flag = args.Any(a => a.Equals("--job3", StringComparison.OrdinalIgnoreCase) ||
                                a.Equals("--extend", StringComparison.OrdinalIgnoreCase));
var hasAnySpecificJobFlag = hasJob1Flag || hasJob2Flag || hasJob3Flag;

string? tableFilter = null;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i].Equals("--table", StringComparison.OrdinalIgnoreCase))
    {
        tableFilter = args[i + 1].Trim();
        break;
    }
}

var runJob1 = !isFileMode && (hasJob1Flag || (!hasAnySpecificJobFlag &&
    settings.ExecutionMode.Equals("AutomatedJobs", StringComparison.OrdinalIgnoreCase) &&
    settings.AutoStartAssignedTasks.Enabled));

var runJob2Uat = !isFileMode && (hasJob2Flag || (!hasAnySpecificJobFlag &&
    settings.ExecutionMode.Equals("AutomatedJobs", StringComparison.OrdinalIgnoreCase) &&
    settings.AutoCloseStaleUatTasks.Enabled));

var runJob3Extend = !isFileMode && (hasJob3Flag || (!hasAnySpecificJobFlag &&
    (settings.ExecutionMode.Equals("AutomatedJobs", StringComparison.OrdinalIgnoreCase) ||
     settings.ExecutionMode.Equals("ExtendMyDueSoonTasks", StringComparison.OrdinalIgnoreCase)) &&
    settings.AutoExtendDueSoon.Enabled));

var activeTargets = settings.TaskTableTargets
    .Where(t => t.Enabled && !string.IsNullOrWhiteSpace(t.TableName))
    .Where(t => string.IsNullOrWhiteSpace(tableFilter) ||
                t.TableName.Trim().Equals(tableFilter, StringComparison.OrdinalIgnoreCase))
    .ToList();

var results = new List<TicketUpdateResult>();

await using (var browserManager = new PlaywrightBrowserManager(settings))
{
    var page = await browserManager.LaunchAndGetPageAsync(headlessOverride);
    var authService = new ServiceNowAuthService(settings, browserManager);
    var discoveryService = new ServiceNowTicketDiscoveryService(settings, authService);
    var updater = new ServiceNowTicketUpdater(settings, authService);

    page = await authService.EnsureAuthenticatedAsync(page);

    if (isFileMode)
    {
        var inputPath = fileArg ?? settings.DefaultInputFile;
        var fileTickets = await TicketInputLoader.LoadAsync(inputPath);
        Console.WriteLine($"[FILE MODE] โหลดรายการเคสทั้งหมด {fileTickets.Count} รายการ จาก '{inputPath}'");

        foreach (var ticket in fileTickets)
        {
            results.Add(await updater.UpdateTicketAsync(page, ticket));
        }
    }
    else
    {
        // =====================================================================
        // JOB 1: State "Assigned" -> "Work In Progress" + วันศุกร์ที่ 2 ที่จะถึง
        // =====================================================================
        if (runJob1)
        {
            var job1Cfg = settings.AutoStartAssignedTasks;
            var targetFriday = ServiceNowDateHelper.CalculateNthUpcomingFriday(
                DateTime.Now,
                job1Cfg.UpcomingFridayOccurrence,
                job1Cfg.DefaultDueTime);
            var previewFridayStr = ServiceNowDateHelper.FormatForServiceNow(targetFriday, "yyyy-MM-dd HH:mm:ss");

            foreach (var target in activeTargets)
            {
                var tableName = target.TableName.Trim();
                var dateFieldName = target.DateFieldName.Trim();
                var sourceState = string.IsNullOrWhiteSpace(target.SourceStateOverride)
                    ? job1Cfg.SourceState
                    : target.SourceStateOverride.Trim();
                var targetState = string.IsNullOrWhiteSpace(target.TargetStateOverride)
                    ? job1Cfg.TargetState
                    : target.TargetStateOverride.Trim();

                Console.WriteLine();
                Console.WriteLine("=========================================================================");
                Console.WriteLine(
                    $" [JOB 1 | {tableName}] ตรวจสอบ state = '{sourceState}' -> '{targetState}'");
                Console.WriteLine(
                    $"         พร้อมตั้ง {tableName}.{dateFieldName} เป็นวันศุกร์ที่ {job1Cfg.UpcomingFridayOccurrence} ที่จะถึง ({previewFridayStr})");
                Console.WriteLine("=========================================================================");

                var assignedTickets = await discoveryService.DiscoverMyAssignedStateTicketsAsync(
                    page,
                    tableName,
                    dateFieldName,
                    sourceState);

                if (assignedTickets.Count == 0)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[JOB 1 | {tableName}] ไม่พบเคสของคุณที่อยู่ในสถานะ '{sourceState}'");
                    Console.ResetColor();
                    continue;
                }

                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine(
                    $"[JOB 1 | {tableName}] พบเคสสถานะ '{sourceState}' จำนวน {assignedTickets.Count} รายการ:");
                foreach (var t in assignedTickets)
                {
                    var stateInfo = string.IsNullOrWhiteSpace(t.ListDisplayedState) ? "" : $" | State: {t.ListDisplayedState}";
                    var descInfo = string.IsNullOrWhiteSpace(t.ShortDescription) ? "" : $" | {t.ShortDescription}";
                    Console.WriteLine($"  - {t.TicketNumber}{stateInfo}{descInfo}");
                }
                Console.ResetColor();

                foreach (var discovered in assignedTickets)
                {
                    var updateItem = new TicketUpdateItem
                    {
                        JobName = $"Job1_AssignedToWIP ({tableName})",
                        TicketNumber = discovered.TicketNumber,
                        ExplicitTableName = tableName,
                        DateFieldName = dateFieldName,
                        ExpectedCurrentState = sourceState,
                        TargetState = targetState,
                        TargetDueDateTime = targetFriday,
                        WorkNotes = string.IsNullOrWhiteSpace(job1Cfg.WorkNotesTemplate)
                            ? null
                            : job1Cfg.WorkNotesTemplate
                    };

                    results.Add(await updater.UpdateTicketAsync(page, updateItem));
                }
            }
        }

        // =====================================================================
        // JOB 2 (รันก่อนต่อเวลา): เคส UAT ที่ไม่มีการอัปเดตเกิน 7 วัน -> อ่าน close_notes ([Resolved] / [Cancel])
        // =====================================================================
        var uatCfg = settings.AutoCloseStaleUatTasks;
        var shouldRunUatForFilter = string.IsNullOrWhiteSpace(tableFilter) ||
                                    uatCfg.TableName.Trim().Equals(tableFilter, StringComparison.OrdinalIgnoreCase);

        if (runJob2Uat && shouldRunUatForFilter)
        {
            var uatTable = uatCfg.TableName.Trim();

            Console.WriteLine();
            Console.WriteLine("=========================================================================");
            Console.WriteLine(
                $" [JOB 2 | {uatTable}] ตรวจสอบเคส state = '{uatCfg.UatState}' ที่ไม่มีการอัปเดตเกิน {uatCfg.InactiveForDays} วัน");
            Console.WriteLine(
                $"         เงื่อนไข {uatTable}.{uatCfg.CloseNotesFieldName}: '{uatCfg.ResolvePrefix}' -> resolved_incident | '{uatCfg.CancelPrefix}' -> cancel_incident_task");
            Console.WriteLine("=========================================================================");

            var staleUatTickets = await discoveryService.DiscoverMyStaleUatTasksAsync(page);

            if (staleUatTickets.Count == 0)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine(
                    $"[JOB 2 | {uatTable}] ไม่พบเคสสถานะ '{uatCfg.UatState}' ของคุณที่ค้างเกิน {uatCfg.InactiveForDays} วัน");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine(
                    $"[JOB 2 | {uatTable}] พบเคสสถานะ '{uatCfg.UatState}' ที่ค้างเกิน {uatCfg.InactiveForDays} วัน จำนวน {staleUatTickets.Count} รายการ:");
                foreach (var t in staleUatTickets)
                {
                    var updatedInfo = string.IsNullOrWhiteSpace(t.ListDisplayedUpdatedOn)
                        ? ""
                        : $" | Updated ล่าสุด: {t.ListDisplayedUpdatedOn}";
                    var descInfo = string.IsNullOrWhiteSpace(t.ShortDescription) ? "" : $" | {t.ShortDescription}";
                    Console.WriteLine($"  - {t.TicketNumber}{updatedInfo}{descInfo}");
                }
                Console.ResetColor();

                foreach (var discovered in staleUatTickets)
                {
                    var uatItem = new TicketUpdateItem
                    {
                        JobName = $"Job2_CloseStaleUAT ({uatTable})",
                        TicketNumber = discovered.TicketNumber,
                        ExplicitTableName = uatTable,
                        ExpectedCurrentState = uatCfg.UatState,
                        ProcessCloseNotesDirective = true
                    };

                    results.Add(await updater.UpdateTicketAsync(page, uatItem));
                }
            }
        }

        // =====================================================================
        // JOB 3: เคสที่ยัง Active ที่ใกล้ครบกำหนดใน 3 วัน -> ขยายเวลา +7 วัน
        // =====================================================================
        if (runJob3Extend)
        {
            var job3Cfg = settings.AutoExtendDueSoon;

            foreach (var target in activeTargets)
            {
                var tableName = target.TableName.Trim();
                var dateFieldName = target.DateFieldName.Trim();

                Console.WriteLine();
                Console.WriteLine("=========================================================================");
                Console.WriteLine(
                    $" [JOB 3 | {tableName}] ตรวจสอบ {tableName}.{dateFieldName} ที่จะครบภายใน {job3Cfg.DueWithinDays} วัน -> ขยายเวลา +{job3Cfg.ExtendByDays} วัน");
                Console.WriteLine("=========================================================================");

                var dueSoonTickets = await discoveryService.DiscoverMyDueSoonTicketsAsync(
                    page,
                    tableName,
                    dateFieldName);

                if (dueSoonTickets.Count == 0)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine(
                        $"[JOB 3 | {tableName}] ไม่พบเคสของคุณที่ {dateFieldName} จะครบกำหนดภายใน {job3Cfg.DueWithinDays} วันข้างหน้า");
                    Console.ResetColor();
                    continue;
                }

                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine(
                    $"[JOB 3 | {tableName}] พบเคสที่กำลังจะถึงกำหนดจำนวน {dueSoonTickets.Count} รายการ (จะขยาย {dateFieldName} ออกไปอีก +{job3Cfg.ExtendByDays} วัน):");
                foreach (var t in dueSoonTickets)
                {
                    var dueInfo = string.IsNullOrWhiteSpace(t.ListDisplayedDateValue)
                        ? ""
                        : $" | {dateFieldName} ปัจจุบัน: {t.ListDisplayedDateValue}";
                    var descInfo = string.IsNullOrWhiteSpace(t.ShortDescription) ? "" : $" | {t.ShortDescription}";
                    Console.WriteLine($"  - {t.TicketNumber}{dueInfo}{descInfo}");
                }
                Console.ResetColor();

                var proceedJob3 = true;
                if (job3Cfg.RequireConfirmation && !browserManager.IsCurrentlyHeadless)
                {
                    Console.Write(
                        $"ยืนยันการขยาย {tableName}.{dateFieldName} (+{job3Cfg.ExtendByDays} วัน) ทั้งหมด {dueSoonTickets.Count} รายการหรือไม่? (Y/N): ");
                    var answer = Console.ReadLine()?.Trim();
                    proceedJob3 = string.Equals(answer, "Y", StringComparison.OrdinalIgnoreCase);
                }

                if (proceedJob3)
                {
                    foreach (var discovered in dueSoonTickets)
                    {
                        var updateItem = new TicketUpdateItem
                        {
                            JobName = $"Job3_ExtendDate ({tableName})",
                            TicketNumber = discovered.TicketNumber,
                            ExplicitTableName = tableName,
                            DateFieldName = dateFieldName,
                            ExtendDueDateByDays = job3Cfg.ExtendByDays,
                            WorkNotes = string.IsNullOrWhiteSpace(job3Cfg.WorkNotesTemplate)
                                ? null
                                : job3Cfg.WorkNotesTemplate
                        };

                        results.Add(await updater.UpdateTicketAsync(page, updateItem));
                    }
                }
                else
                {
                    Console.WriteLine($"[JOB 3 | {tableName}] ยกเลิกการอัปเดตตามคำสั่งผู้ใช้");
                }
            }
        }
    }
}

if (results.Count > 0)
{
    await WriteExecutionSummaryAsync(settings.LogDirectory, results);
}
else
{
    Console.WriteLine();
    Console.WriteLine("=========================================================================");
    Console.WriteLine(" เสร็จสิ้นการทำงาน (ไม่มีรายการเคสที่ต้องอัปเดตในรอบนี้)");
    Console.WriteLine($" [LOG] ไฟล์บันทึกการทำงาน: {dualLogger.LogFilePath}");
    Console.WriteLine("=========================================================================");
}

return results.All(r => r.IsSuccess) ? 0 : 1;

static async Task<AppSettings> LoadAppSettingsAsync(string configPath)
{
    if (!File.Exists(configPath))
    {
        Console.WriteLine($"[WARN] ไม่พบไฟล์ {configPath} ใช้ค่าเริ่มต้นแทน");
        return new AppSettings();
    }

    await using var stream = File.OpenRead(configPath);
    var loaded = await JsonSerializer.DeserializeAsync<AppSettings>(stream, new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    });

    if (loaded is null)
    {
        return new AppSettings();
    }

    loaded.TicketPrefixTableMap = new Dictionary<string, string>(
        loaded.TicketPrefixTableMap,
        StringComparer.OrdinalIgnoreCase);

    return loaded;
}

static async Task WriteExecutionSummaryAsync(string logDirectory, IReadOnlyList<TicketUpdateResult> results)
{
    var succeeded = results.Count(r => r.IsSuccess && !r.IsSkipped);
    var skipped = results.Count(r => r.IsSkipped);
    var failed = results.Count(r => !r.IsSuccess);

    Console.WriteLine();
    Console.WriteLine("=========================================================================");
    Console.WriteLine(
        $" สรุปผลการอัปเดตเคสรวมทุก Job: สำเร็จ {succeeded} รายการ | ข้าม {skipped} รายการ | ล้มเหลว {failed} รายการ (รวม {results.Count} รายการ)");
    Console.WriteLine("=========================================================================");

    Directory.CreateDirectory(logDirectory);
    var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
    var summaryPath = Path.GetFullPath(Path.Combine(logDirectory, $"summary_{timestamp}.json"));

    var summaryJson = JsonSerializer.Serialize(results, new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    await File.WriteAllTextAsync(summaryPath, summaryJson, Encoding.UTF8);
    Console.WriteLine($"[LOG] บันทึกรายงานสรุปผลไว้ที่: {summaryPath}");
}
