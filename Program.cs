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
// - `dotnet run`                          -> รันครบทั้ง 4 Job ตามลำดับ (Job 1 -> Job 2 UAT -> Job 3 Extend -> Job 4 Friday Work Notes)
// - `dotnet run -- --headless`            -> รันแบบซ่อนหน้าต่าง Chrome เบื้องหลัง
// - `dotnet run -- --visible`             -> บังคับแสดงหน้าต่าง Chrome
// - `dotnet run -- --job1`                -> รันเฉพาะ Job 1 (Assigned -> Work In Progress + วันศุกร์ที่ 2)
// - `dotnet run -- --job2` หรือ `--uat`    -> รันเฉพาะ Job 2 (ปิด/ยกเลิกเคส UAT ค้างเกิน 7 วัน ตาม close_notes)
// - `dotnet run -- --job3` หรือ `--extend` -> รันเฉพาะ Job 3 (ขยายเวลาเคสใกล้ครบกำหนด +7 วัน)
// - `dotnet run -- --job4` หรือ `--friday` -> รันเฉพาะ Job 4 (อัปเดต Work notes ประจำวันศุกร์ด้วย Cursor CLI สำหรับ WIP / Pending)
// - `dotnet run -- --table sc_task`       -> กรองเฉพาะตารางที่ระบุ
// - `dotnet run -- --test-email`          -> ทดสอบส่งอีเมลผ่าน Azure Logic App (ไม่เปิด Chrome)
// - `dotnet run -- --retry-email TASK...` -> ส่งอีเมลซ้ำแบบ Manual จากผลลัพธ์ล่าสุดใน logs/summary_*.json (ไม่เปิด Chrome)
// - `dotnet run -- --send-ack TASK...`    -> ดึงข้อมูลจริงจาก ServiceNow (sc_task / incident_task) แล้ว Draft & ส่ง Acknowledgment Email แบบ Manual (ไม่แก้ข้อมูลบนฟอร์ม)
// - `dotnet run -- --test-cursor-draft`   -> ทดสอบ AI ที่ตั้งค่าไว้ช่วย Draft Email (ไม่เปิด Chrome และไม่ส่งอีเมลจริง)
// - `dotnet run -- .\tickets.json`        -> รันโหมดอ่านเคสจากไฟล์ JSON/CSV
if (args.Any(a => a.Equals("--test-cursor-draft", StringComparison.OrdinalIgnoreCase)))
{
    var aiLogPrefix = (settings.AutoStartAssignedTasks.AcknowledgmentEmail.AiProvider ?? "CursorCli")
        .Trim().ToUpperInvariant() switch
        {
            "CURSORCLI" => "CURSOR",
            "COPILOTCLI" => "COPILOT",
            "OPENAIAPI" or "OPENAI" => "OPENAI",
            _ => "AI"
        };
    var drafter = new CursorEmailDrafterService(
        settings.AutoStartAssignedTasks.AcknowledgmentEmail,
        settings.LogDirectory,
        settings.AdditionalThaiHolidays);
    var sampleFriday = ServiceNowDateHelper.CalculateNthUpcomingFriday(
        DateTime.Now,
        settings.AutoStartAssignedTasks.UpcomingFridayOccurrence,
        settings.AutoStartAssignedTasks.DefaultDueTime,
        settings.AdditionalThaiHolidays);

    var sampleResult = new TicketUpdateResult
    {
        JobName = "Job1_AssignedToWIP (incident_task)",
        TicketNumber = "ITASK0099999",
        TableName = "incident_task",
        DateFieldName = "due_date",
        PreviousState = "Assigned",
        TargetState = "Work In Progress",
        DueDate = ServiceNowDateHelper.FormatForServiceNow(sampleFriday, "yyyy-MM-dd HH:mm:ss"),
        IsSuccess = true,
        NotificationContext = new TicketNotificationContext
        {
            IsMainTask = true,
            IncidentNumber = "INC0099999",
            ShortDescription = "ไม่สามารถเข้าใช้งานระบบรายงานยอดขายประจำเดือนได้",
            Description = "ผู้ใช้งานแจ้งว่าเมื่อกด Export รายงานยอดขายประจำเดือน ระบบแสดงข้อความ Error 500 Internal Server Error ตั้งแต่ช่วงเช้าวันนี้",
            RaisedByName = "สมชาย ใจดี",
            RaisedByEmail = "somchai@example.com",
            RaisedForName = "สมหญิง รักงาน",
            RaisedForEmail = "somying@example.com",
            AssignedToName = "Karin Pakkeeree",
            AssignedToEmail = "karin.pakkeeree@itone.co.th",
            TicketUrl = $"{settings.ServiceNowBaseUrl.TrimEnd('/')}/nav_to.do?uri=incident.do?sysparm_query=number=INC0099999"
        }
    };

    var draft = await drafter.DraftAcknowledgmentEmailAsync(sampleResult);
    if (draft.IsSuccess)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[{aiLogPrefix}] ทดสอบ Draft Email สำเร็จ (Fallback: {draft.UsedFallbackTemplate})");
        Console.WriteLine($"[SUBJECT] {draft.Subject}");
        if (!string.IsNullOrWhiteSpace(draft.DraftFilePath))
        {
            Console.WriteLine($"[DRAFT]   บันทึกไฟล์ตัวอย่างไว้ที่: {draft.DraftFilePath}");
        }
        Console.ResetColor();
        return 0;
    }

    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"[{aiLogPrefix}] ทดสอบ Draft Email ล้มเหลว: {draft.ErrorMessage}");
    Console.ResetColor();
    return 1;
}

if (args.Any(a => a.Equals("--test-email", StringComparison.OrdinalIgnoreCase)))
{
    string? testToOverride = null;
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (args[i].Equals("--to", StringComparison.OrdinalIgnoreCase))
        {
            testToOverride = args[i + 1].Trim();
            break;
        }
    }

    using var emailService = new LogicAppEmailService(settings.EmailNotification);
    Console.WriteLine($"[EMAIL] กำลังทดสอบส่งอีเมลผ่าน Azure Logic App{(string.IsNullOrWhiteSpace(testToOverride) ? "" : $" ไปยัง {testToOverride}")}...");
    var testResult = await emailService.SendTestEmailAsync(testToOverride);

    if (testResult.IsSuccess)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[EMAIL] ส่งอีเมลทดสอบสำเร็จ (HTTP {testResult.StatusCode})");
        Console.ResetColor();
        return 0;
    }

    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"[EMAIL] ส่งอีเมลทดสอบล้มเหลว: {testResult.ErrorMessage}");
    if (!string.IsNullOrWhiteSpace(testResult.ResponseBody))
    {
        Console.WriteLine($"[EMAIL] Response: {testResult.ResponseBody}");
    }
    Console.ResetColor();
    return 1;
}

if (TryGetCliOptionValue(args, "--retry-email", out var retryTicketArg))
{
    var ticketNumbers = (retryTicketArg ?? "")
        .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    if (ticketNumbers.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[RETRY-EMAIL] กรุณาระบุ TicketNumber หลัง --retry-email");
        Console.WriteLine("ตัวอย่าง: dotnet run -- --retry-email TASK1766641");
        Console.WriteLine("         dotnet run -- --retry-email TASK1766641,ITASK0797013");
        Console.WriteLine("         dotnet run -- --retry-email TASK1766641 --type error --to someone@example.com --force");
        Console.ResetColor();
        return 1;
    }

    TryGetCliOptionValue(args, "--to", out var retryToOverride);
    TryGetCliOptionValue(args, "--type", out var retryTypeArg);
    TryGetCliOptionValue(args, "--summary", out var summaryFileOverride);
    var forceResend = args.Any(a => a.Equals("--force", StringComparison.OrdinalIgnoreCase));

    var retryType = string.IsNullOrWhiteSpace(retryTypeArg) ? "auto" : retryTypeArg.Trim().ToLowerInvariant();
    if (retryType is not ("auto" or "error" or "ack"))
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[RETRY-EMAIL] ค่า --type '{retryTypeArg}' ไม่ถูกต้อง (รองรับเฉพาะ: auto, error, ack)");
        Console.ResetColor();
        return 1;
    }

    using var retryEmailService = new LogicAppEmailService(settings.EmailNotification);
    if (!retryEmailService.IsConfigured)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[RETRY-EMAIL] ยังไม่ได้ตั้งค่า 'EmailNotification.LogicAppUrl' ใน appsettings.json");
        Console.ResetColor();
        return 1;
    }

    return await RunManualRetryEmailAsync(
        ticketNumbers,
        retryType,
        retryToOverride,
        summaryFileOverride,
        forceResend,
        settings,
        retryEmailService);
}

if (TryGetCliOptionValue(args, "--send-ack", out var sendAckTicketArg) ||
    TryGetCliOptionValue(args, "--ack-email", out sendAckTicketArg))
{
    var ticketNumbers = (sendAckTicketArg ?? "")
        .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    if (ticketNumbers.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[SEND-ACK] กรุณาระบุ TicketNumber หลัง --send-ack (รองรับทั้ง sc_task และ incident_task)");
        Console.WriteLine("ตัวอย่าง: dotnet run -- --send-ack TASK1766641");
        Console.WriteLine("         dotnet run -- --send-ack ITASK0797013");
        Console.WriteLine("         dotnet run -- --send-ack TASK1766641,ITASK0797013 --headless");
        Console.WriteLine("         dotnet run -- --send-ack TASK1766641 --to someone@example.com --dry-run");
        Console.ResetColor();
        return 1;
    }

    TryGetCliOptionValue(args, "--to", out var sendAckToOverride);
    TryGetCliOptionValue(args, "--table", out var sendAckTableOverride);
    var sendAckDryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
    bool? sendAckHeadlessOverride = args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase))
        ? true
        : args.Any(a => a.Equals("--visible", StringComparison.OrdinalIgnoreCase))
            ? false
            : null;

    using var sendAckEmailService = new LogicAppEmailService(settings.EmailNotification);
    if (!sendAckDryRun && !sendAckEmailService.IsConfigured)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[SEND-ACK] ยังไม่ได้ตั้งค่า 'EmailNotification.LogicAppUrl' ใน appsettings.json");
        Console.ResetColor();
        return 1;
    }

    var ackCfg = settings.AutoStartAssignedTasks.AcknowledgmentEmail;
    var cursorDrafter = new CursorEmailDrafterService(
        ackCfg,
        settings.LogDirectory,
        settings.AdditionalThaiHolidays);
    var manualAckResults = new List<TicketUpdateResult>();

    await using (var browserManager = new PlaywrightBrowserManager(settings))
    {
        var page = await browserManager.LaunchAndGetPageAsync(sendAckHeadlessOverride);
        var authService = new ServiceNowAuthService(settings, browserManager);
        var updater = new ServiceNowTicketUpdater(settings, authService);

        page = await authService.EnsureAuthenticatedAsync(page);

        foreach (var ticketNumber in ticketNumbers)
        {
            var extractResult = await updater.ExtractTicketForAcknowledgmentEmailAsync(
                page,
                ticketNumber,
                sendAckTableOverride);
            manualAckResults.Add(extractResult);

            if (!extractResult.IsSuccess)
            {
                continue;
            }

            await DraftAndSendJob1AcknowledgmentEmailAsync(
                extractResult,
                extractResult.NotificationContext?.ShortDescription,
                ackCfg,
                cursorDrafter,
                sendAckEmailService,
                recipientOverride: sendAckToOverride,
                ignoreMainTaskCheck: true,
                dryRun: sendAckDryRun);
        }
    }

    if (manualAckResults.Count > 0)
    {
        await WriteExecutionSummaryAsync(settings.LogDirectory, manualAckResults);
    }

    var allManualAckOk = sendAckDryRun
        ? manualAckResults.All(r => r.IsSuccess && string.IsNullOrWhiteSpace(r.AcknowledgmentEmailError))
        : manualAckResults.All(r => r.IsSuccess && r.AcknowledgmentEmailSent);

    return allManualAckOk ? 0 : 1;
}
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
var hasJob4Flag = args.Any(a => a.Equals("--job4", StringComparison.OrdinalIgnoreCase) ||
                                a.Equals("--friday", StringComparison.OrdinalIgnoreCase) ||
                                a.Equals("--friday-notes", StringComparison.OrdinalIgnoreCase));
var isDryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
var hasAnySpecificJobFlag = hasJob1Flag || hasJob2Flag || hasJob3Flag || hasJob4Flag;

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

var fridayTargetDay = Enum.TryParse<DayOfWeek>(
    settings.AutoFridayWorkNotes.TargetDayOfWeek,
    ignoreCase: true,
    out var parsedFridayDay)
    ? parsedFridayDay
    : DayOfWeek.Friday;

var isFridayScheduleDay = DateTime.Now.DayOfWeek == fridayTargetDay;
var runJob4FridayNotes = !isFileMode && (hasJob4Flag || (!hasAnySpecificJobFlag &&
    settings.ExecutionMode.Equals("AutomatedJobs", StringComparison.OrdinalIgnoreCase) &&
    settings.AutoFridayWorkNotes.Enabled &&
    isFridayScheduleDay));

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
    var sharedCursorDrafter = new CursorEmailDrafterService(
        settings.AutoStartAssignedTasks.AcknowledgmentEmail,
        settings.LogDirectory,
        settings.AdditionalThaiHolidays);
    var updater = new ServiceNowTicketUpdater(settings, authService, sharedCursorDrafter);
    using LogicAppEmailService? errorEmailService =
        settings.EmailNotification.NotifyAssignedToOnError &&
        !string.IsNullOrWhiteSpace(settings.EmailNotification.LogicAppUrl)
            ? new LogicAppEmailService(settings.EmailNotification)
            : null;

    page = await authService.EnsureAuthenticatedAsync(page);

    if (isFileMode)
    {
        var inputPath = fileArg ?? settings.DefaultInputFile;
        var fileTickets = await TicketInputLoader.LoadAsync(inputPath);
        Console.WriteLine($"[FILE MODE] โหลดรายการเคสทั้งหมด {fileTickets.Count} รายการ จาก '{inputPath}'");

        foreach (var ticket in fileTickets)
        {
            var updateResult = await updater.UpdateTicketAsync(page, ticket);
            results.Add(updateResult);

            if (!updateResult.IsSuccess && errorEmailService is not null)
            {
                await NotifyAssignedToOnTicketErrorAsync(updateResult, settings, errorEmailService);
            }
        }
    }
    else
    {
        // =====================================================================
        // JOB 1: State "Assigned" -> "Work In Progress" + วันศุกร์ที่ 2 ที่จะถึง
        //        + ให้ Cursor CLI ช่วย Draft Email และส่งแจ้ง Raised By / Raised For
        // =====================================================================
        if (runJob1)
        {
            var job1Cfg = settings.AutoStartAssignedTasks;
            var ackEmailCfg = job1Cfg.AcknowledgmentEmail;
            var targetFriday = ServiceNowDateHelper.CalculateNthUpcomingFriday(
                DateTime.Now,
                job1Cfg.UpcomingFridayOccurrence,
                job1Cfg.DefaultDueTime,
                settings.AdditionalThaiHolidays);
            var previewFridayStr = ServiceNowDateHelper.FormatForServiceNow(targetFriday, "yyyy-MM-dd HH:mm:ss");

            CursorEmailDrafterService? cursorDrafter = ackEmailCfg.Enabled
                ? sharedCursorDrafter
                : null;
            using LogicAppEmailService? job1EmailService = ackEmailCfg.Enabled
                ? new LogicAppEmailService(settings.EmailNotification)
                : null;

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
                if (ackEmailCfg.Enabled)
                {
                    Console.WriteLine(
                        "         + ให้ Cursor CLI ช่วย Draft Email และส่งแจ้ง Raised By / Raised For อัตโนมัติ");
                }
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
                        ShortDescription = discovered.ShortDescription,
                        WorkNotes = string.IsNullOrWhiteSpace(job1Cfg.WorkNotesTemplate)
                            ? null
                            : job1Cfg.WorkNotesTemplate,
                        ExtractNotificationContext = ackEmailCfg.Enabled
                    };

                    var updateResult = await updater.UpdateTicketAsync(page, updateItem);
                    results.Add(updateResult);

                    if (!updateResult.IsSuccess && errorEmailService is not null)
                    {
                        await NotifyAssignedToOnTicketErrorAsync(updateResult, settings, errorEmailService);
                    }
                    else if (ackEmailCfg.Enabled &&
                        cursorDrafter is not null &&
                        job1EmailService is not null &&
                        updateResult.IsSuccess &&
                        !updateResult.IsSkipped)
                    {
                        await DraftAndSendJob1AcknowledgmentEmailAsync(
                            updateResult,
                            discovered.ShortDescription,
                            ackEmailCfg,
                            cursorDrafter,
                            job1EmailService);
                    }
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
                        ShortDescription = discovered.ShortDescription,
                        ProcessCloseNotesDirective = true
                    };

                    var uatResult = await updater.UpdateTicketAsync(page, uatItem);
                    results.Add(uatResult);

                    if (!uatResult.IsSuccess && errorEmailService is not null)
                    {
                        await NotifyAssignedToOnTicketErrorAsync(uatResult, settings, errorEmailService);
                    }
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
                            ShortDescription = discovered.ShortDescription,
                            WorkNotes = string.IsNullOrWhiteSpace(job3Cfg.WorkNotesTemplate)
                                ? null
                                : job3Cfg.WorkNotesTemplate
                        };

                        var extendResult = await updater.UpdateTicketAsync(page, updateItem);
                        results.Add(extendResult);

                        if (!extendResult.IsSuccess && errorEmailService is not null)
                        {
                            await NotifyAssignedToOnTicketErrorAsync(extendResult, settings, errorEmailService);
                        }
                    }
                }
                else
                {
                    Console.WriteLine($"[JOB 3 | {tableName}] ยกเลิกการอัปเดตตามคำสั่งผู้ใช้");
                }
            }
        }

        // =====================================================================
        // JOB 4 (เฉพาะวันศุกร์ หรือสั่ง --job4/--friday): อัปเดต Work notes ประจำสัปดาห์ด้วย Cursor CLI
        //        สำหรับเคส incident_task / sc_task ที่ State = Work In Progress หรือ Pending
        //        (หากมี Work notes ในวันศุกร์นี้แล้วจะข้ามอัตโนมัติ)
        // =====================================================================
        if (runJob4FridayNotes)
        {
            var job4Cfg = settings.AutoFridayWorkNotes;
            var targetStates = job4Cfg.TargetStates
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (targetStates.Count == 0)
            {
                targetStates = ["Work In Progress", "Pending"];
            }

            foreach (var target in activeTargets)
            {
                var tableName = target.TableName.Trim();
                var dateFieldName = target.DateFieldName.Trim();

                Console.WriteLine();
                Console.WriteLine("=========================================================================");
                Console.WriteLine(
                    $" [JOB 4 | {tableName}] อัปเดต Work notes ประจำวันศุกร์ ({DateTime.Today:yyyy-MM-dd}) ด้วย Cursor CLI{(isDryRun ? " [DRY-RUN]" : "")}");
                Console.WriteLine(
                    $"         เงื่อนไข: State IN ({string.Join(" / ", targetStates)}) | ข้ามหากมี Work notes วันนี้แล้ว");
                Console.WriteLine("=========================================================================");

                var fridayTickets = await discoveryService.DiscoverMyFridayWorkNotesTicketsAsync(
                    page,
                    tableName,
                    dateFieldName,
                    targetStates);

                if (fridayTickets.Count == 0)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine(
                        $"[JOB 4 | {tableName}] ไม่พบเคสของคุณที่อยู่ในสถานะ {string.Join(" / ", targetStates)}");
                    Console.ResetColor();
                    continue;
                }

                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine(
                    $"[JOB 4 | {tableName}] พบเคสสถานะ {string.Join(" / ", targetStates)} จำนวน {fridayTickets.Count} รายการ:");
                foreach (var t in fridayTickets)
                {
                    var stateInfo = string.IsNullOrWhiteSpace(t.ListDisplayedState) ? "" : $" | State: {t.ListDisplayedState}";
                    var dueInfo = string.IsNullOrWhiteSpace(t.ListDisplayedDateValue) ? "" : $" | {dateFieldName}: {t.ListDisplayedDateValue}";
                    var descInfo = string.IsNullOrWhiteSpace(t.ShortDescription) ? "" : $" | {t.ShortDescription}";
                    Console.WriteLine($"  - {t.TicketNumber}{stateInfo}{dueInfo}{descInfo}");
                }
                Console.ResetColor();

                foreach (var discovered in fridayTickets)
                {
                    var fridayItem = new TicketUpdateItem
                    {
                        JobName = $"Job4_FridayWorkNotes ({tableName})",
                        TicketNumber = discovered.TicketNumber,
                        ExplicitTableName = tableName,
                        DateFieldName = dateFieldName,
                        ExpectedCurrentStates = targetStates,
                        ShortDescription = discovered.ShortDescription,
                        ProcessFridayWorkNotesUpdate = true,
                        DryRun = isDryRun
                    };

                    var fridayResult = await updater.UpdateTicketAsync(page, fridayItem);
                    results.Add(fridayResult);

                    if (!fridayResult.IsSuccess && errorEmailService is not null)
                    {
                        await NotifyAssignedToOnTicketErrorAsync(fridayResult, settings, errorEmailService);
                    }
                }
            }
        }
    }
}

string? summaryPath = null;
if (results.Count > 0)
{
    summaryPath = await WriteExecutionSummaryAsync(settings.LogDirectory, results);
}
else
{
    Console.WriteLine();
    Console.WriteLine("=========================================================================");
    Console.WriteLine(" เสร็จสิ้นการทำงาน (ไม่มีรายการเคสที่ต้องอัปเดตในรอบนี้)");
    Console.WriteLine($" [LOG] ไฟล์บันทึกการทำงาน: {dualLogger.LogFilePath}");
    Console.WriteLine("=========================================================================");
}

if (settings.EmailNotification.Enabled &&
    (results.Count > 0 || settings.EmailNotification.SendWhenNoTicketsUpdated))
{
    using var emailService = new LogicAppEmailService(settings.EmailNotification);
    Console.WriteLine("[EMAIL] กำลังส่งอีเมลสรุปผลผ่าน Azure Logic App...");
    var emailResult = await emailService.SendExecutionSummaryAsync(results, summaryPath);

    if (emailResult.IsSuccess)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[EMAIL] ส่งอีเมลสรุปผลสำเร็จ (HTTP {emailResult.StatusCode})");
        Console.ResetColor();
    }
    else
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"[EMAIL] ส่งอีเมลสรุปผลไม่สำเร็จ: {emailResult.ErrorMessage}");
        if (!string.IsNullOrWhiteSpace(emailResult.ResponseBody))
        {
            Console.WriteLine($"[EMAIL] Response: {emailResult.ResponseBody}");
        }
        Console.ResetColor();
    }
}

return results.All(r => r.IsSuccess) ? 0 : 1;

static async Task NotifyAssignedToOnTicketErrorAsync(
    TicketUpdateResult failedResult,
    AppSettings settings,
    LogicAppEmailService emailService,
    string? recipientOverride = null)
{
    var recipient = !string.IsNullOrWhiteSpace(recipientOverride)
        ? recipientOverride.Trim()
        : !string.IsNullOrWhiteSpace(failedResult.NotificationContext?.AssignedToEmail)
            ? failedResult.NotificationContext.AssignedToEmail.Trim()
            : settings.EmailNotification.Tos?.Trim();

    failedResult.ErrorNotificationEmailTo = string.IsNullOrWhiteSpace(recipient) ? null : recipient;

    if (string.IsNullOrWhiteSpace(recipient))
    {
        failedResult.ErrorNotificationEmailError =
            "ไม่พบอีเมลของ Assigned To และไม่ได้ตั้งค่า EmailNotification.Tos สำรองไว้";
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine(
            $"[EMAIL]  ข้ามการส่งอีเมลแจ้งเตือน Error เคส {failedResult.TicketNumber}: {failedResult.ErrorNotificationEmailError}");
        Console.ResetColor();
        return;
    }

    var ticketUrl = !string.IsNullOrWhiteSpace(failedResult.NotificationContext?.TicketUrl)
        ? failedResult.NotificationContext.TicketUrl
        : !string.IsNullOrWhiteSpace(failedResult.TableName) && failedResult.TableName != "unknown"
            ? ServiceNowRouteHelper.BuildTicketDirectUrl(
                settings.ServiceNowBaseUrl,
                failedResult.TableName,
                failedResult.TicketNumber)
            : null;

    Console.WriteLine(
        $"[EMAIL]  กำลังส่งอีเมลแจ้งเตือนดำเนินการไม่สำเร็จ เคส {failedResult.TicketNumber} ไปยัง Assigned To: {recipient}...");

    var sendResult = await emailService.SendTicketErrorNotificationAsync(
        failedResult,
        recipientEmail: recipient,
        ticketUrl: ticketUrl,
        attachScreenshot: settings.EmailNotification.AttachErrorScreenshot);

    if (sendResult.IsSuccess)
    {
        failedResult.ErrorNotificationEmailSent = true;
        failedResult.ErrorNotificationEmailError = null;
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(
            $"[EMAIL]  ส่งอีเมลแจ้งเตือน Error เคส {failedResult.TicketNumber} ไปยัง {recipient} สำเร็จ! (HTTP {sendResult.StatusCode})");
        Console.ResetColor();
    }
    else
    {
        failedResult.ErrorNotificationEmailError = sendResult.ErrorMessage;
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine(
            $"[EMAIL]  ส่งอีเมลแจ้งเตือน Error เคส {failedResult.TicketNumber} ไม่สำเร็จ: {sendResult.ErrorMessage}");
        if (!string.IsNullOrWhiteSpace(sendResult.ResponseBody))
        {
            Console.WriteLine($"[EMAIL]  Response: {sendResult.ResponseBody}");
        }
        Console.ResetColor();
    }
}

static async Task DraftAndSendJob1AcknowledgmentEmailAsync(
    TicketUpdateResult updateResult,
    string? discoveredShortDescription,
    Job1AcknowledgmentEmailSettings ackCfg,
    CursorEmailDrafterService cursorDrafter,
    LogicAppEmailService emailService,
    string? recipientOverride = null,
    bool ignoreMainTaskCheck = false,
    bool dryRun = false)
{
    if (ackCfg.RequireMainTask && updateResult.NotificationContext?.IsMainTask != true)
    {
        var reason = updateResult.NotificationContext?.IsMainTask == false
            ? "Main Task = false"
            : "ไม่พบฟิลด์ Main Task บนหน้าฟอร์ม";
        if (!ignoreMainTaskCheck)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"[EMAIL]  ข้ามการ Draft/ส่งอีเมลเคส {updateResult.TicketNumber}: เฉพาะ Main Task เท่านั้น ({reason})");
            Console.ResetColor();
            return;
        }

        Console.ForegroundColor = ConsoleColor.DarkYellow;
        Console.WriteLine($"[EMAIL]  หมายเหตุ: เคส {updateResult.TicketNumber} ({reason}) แต่รันโหมด Manual จึงดำเนินการส่งต่อ");
        Console.ResetColor();
    }

    var draft = await cursorDrafter.DraftAcknowledgmentEmailAsync(updateResult, discoveredShortDescription);
    updateResult.AcknowledgmentEmailDraftPath = draft.DraftFilePath;

    if (!draft.IsSuccess)
    {
        updateResult.AcknowledgmentEmailError = draft.ErrorMessage;
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"[EMAIL]  ไม่สามารถสร้าง Draft Email สำหรับเคส {updateResult.TicketNumber}: {draft.ErrorMessage}");
        Console.ResetColor();
        return;
    }

    updateResult.AcknowledgmentEmailSubject = draft.Subject;
    if (!string.IsNullOrWhiteSpace(draft.DraftFilePath))
    {
        Console.WriteLine($"[DRAFT]  บันทึกสำเนา Draft Email ไว้ที่: {draft.DraftFilePath}");
    }

    string resolvedTos;
    string recipientNote;
    if (!string.IsNullOrWhiteSpace(recipientOverride))
    {
        resolvedTos = recipientOverride.Trim();
        recipientNote = " (--to override)";
    }
    else
    {
        resolvedTos = ResolveJob1Recipients(updateResult.NotificationContext, ackCfg, out recipientNote);
    }

    var resolvedBccs = ResolveJob1Bccs(updateResult.NotificationContext, ackCfg);
    updateResult.AcknowledgmentEmailTo = resolvedTos;
    updateResult.AcknowledgmentEmailBcc = string.IsNullOrWhiteSpace(resolvedBccs) ? null : resolvedBccs;

    if (string.IsNullOrWhiteSpace(resolvedTos))
    {
        updateResult.AcknowledgmentEmailError =
            "ไม่พบอีเมลของ Raised By / Raised For และไม่ได้ตั้งค่า OverrideTos หรือ FallbackTos";
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"[EMAIL]  ข้ามการส่งอีเมลเคส {updateResult.TicketNumber}: {updateResult.AcknowledgmentEmailError}");
        Console.ResetColor();
        return;
    }

    var bccLog = string.IsNullOrWhiteSpace(resolvedBccs) ? "" : $" | BCC: {resolvedBccs}";
    if (dryRun)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"[DRY-RUN] เตรียมส่งอีเมลแจ้งรับทราบเคส {updateResult.TicketNumber} ไปยัง: {resolvedTos}{recipientNote}{bccLog}");
        Console.WriteLine($"[DRY-RUN] Subject: {draft.Subject}");
        Console.WriteLine("[DRY-RUN] ข้ามการยิง Azure Logic App (ไม่ได้ส่งอีเมลจริง)");
        Console.ResetColor();
        return;
    }

    Console.WriteLine($"[EMAIL]  กำลังส่งอีเมลแจ้งรับทราบเคส {updateResult.TicketNumber} ไปยัง: {resolvedTos}{recipientNote}{bccLog}");
    Console.WriteLine($"[EMAIL]  Subject: {draft.Subject}");

    var sendResult = await emailService.SendEmailAsync(
        subject: draft.Subject,
        htmlBody: draft.HtmlBody,
        tos: resolvedTos,
        ccs: string.IsNullOrWhiteSpace(ackCfg.Ccs) ? null : ackCfg.Ccs,
        bccs: string.IsNullOrWhiteSpace(resolvedBccs) ? null : resolvedBccs);

    if (sendResult.IsSuccess)
    {
        updateResult.AcknowledgmentEmailSent = true;
        updateResult.AcknowledgmentEmailError = null;
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[EMAIL]  ส่งอีเมลแจ้งรับทราบเคส {updateResult.TicketNumber} สำเร็จ! (HTTP {sendResult.StatusCode})");
        Console.ResetColor();
    }
    else
    {
        updateResult.AcknowledgmentEmailError = sendResult.ErrorMessage;
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"[EMAIL]  ส่งอีเมลแจ้งรับทราบเคส {updateResult.TicketNumber} ไม่สำเร็จ: {sendResult.ErrorMessage}");
        if (!string.IsNullOrWhiteSpace(sendResult.ResponseBody))
        {
            Console.WriteLine($"[EMAIL]  Response: {sendResult.ResponseBody}");
        }
        Console.ResetColor();
    }
}

static string ResolveJob1Recipients(
    TicketNotificationContext? ctx,
    Job1AcknowledgmentEmailSettings ackCfg,
    out string note)
{
    if (!string.IsNullOrWhiteSpace(ackCfg.OverrideTos))
    {
        note = " (OverrideTos)";
        return ackCfg.OverrideTos.Trim();
    }

    var emails = new[] { ctx?.RaisedForEmail, ctx?.RaisedByEmail }
        .Where(e => !string.IsNullOrWhiteSpace(e))
        .Select(e => e!.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    if (emails.Count > 0)
    {
        note = "";
        return string.Join(";", emails);
    }

    if (!string.IsNullOrWhiteSpace(ackCfg.FallbackTos))
    {
        note = " (FallbackTos)";
        return ackCfg.FallbackTos.Trim();
    }

    note = "";
    return "";
}

static string ResolveJob1Bccs(
    TicketNotificationContext? ctx,
    Job1AcknowledgmentEmailSettings ackCfg)
{
    var bccList = new List<string>();

    if (ackCfg.BccAssignedTo && !string.IsNullOrWhiteSpace(ctx?.AssignedToEmail))
    {
        bccList.Add(ctx.AssignedToEmail.Trim());
    }

    if (!string.IsNullOrWhiteSpace(ackCfg.Bccs))
    {
        var configured = ackCfg.Bccs
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bccList.AddRange(configured);
    }

    return string.Join(
        ";",
        bccList
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase));
}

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

static async Task<string> WriteExecutionSummaryAsync(string logDirectory, IReadOnlyList<TicketUpdateResult> results)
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
    return summaryPath;
}

static bool TryGetCliOptionValue(string[] args, string optionName, out string? value)
{
    var prefix = optionName + "=";
    for (var i = 0; i < args.Length; i++)
    {
        var arg = args[i];
        if (arg.Equals(optionName, StringComparison.OrdinalIgnoreCase))
        {
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[i + 1].Trim();
            }
            else
            {
                value = null;
            }
            return true;
        }

        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = arg[prefix.Length..].Trim();
            return true;
        }
    }

    value = null;
    return false;
}

static async Task<int> RunManualRetryEmailAsync(
    IReadOnlyList<string> ticketNumbers,
    string retryType,
    string? recipientOverride,
    string? summaryFileOverride,
    bool forceResend,
    AppSettings settings,
    LogicAppEmailService emailService)
{
    var summaryFiles = new List<string>();
    if (!string.IsNullOrWhiteSpace(summaryFileOverride))
    {
        var fullOverridePath = Path.GetFullPath(summaryFileOverride);
        if (!File.Exists(fullOverridePath))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[RETRY-EMAIL] ไม่พบไฟล์ Summary ที่ระบุ: {fullOverridePath}");
            Console.ResetColor();
            return 1;
        }

        summaryFiles.Add(fullOverridePath);
    }
    else
    {
        var logDir = Path.GetFullPath(string.IsNullOrWhiteSpace(settings.LogDirectory) ? "./logs" : settings.LogDirectory);
        if (!Directory.Exists(logDir))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[RETRY-EMAIL] ไม่พบโฟลเดอร์ Log: {logDir}");
            Console.ResetColor();
            return 1;
        }

        summaryFiles.AddRange(
            Directory.GetFiles(logDir, "summary_*.json", SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase));

        if (summaryFiles.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[RETRY-EMAIL] ไม่พบไฟล์ summary_*.json ใน {logDir}");
            Console.ResetColor();
            return 1;
        }
    }

    var readOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    var writeOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    var loadedSummaries = new Dictionary<string, List<TicketUpdateResult>>(StringComparer.OrdinalIgnoreCase);
    var modifiedSummaryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    async Task<List<TicketUpdateResult>?> LoadSummaryListAsync(string path)
    {
        if (loadedSummaries.TryGetValue(path, out var cached))
        {
            return cached;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<TicketUpdateResult>>(json, readOptions);
            if (list is not null)
            {
                loadedSummaries[path] = list;
            }
            return list;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"[RETRY-EMAIL][WARN] อ่านไฟล์ {Path.GetFileName(path)} ไม่ได้: {ex.Message}");
            Console.ResetColor();
            return null;
        }
    }

    var cursorDrafter = new CursorEmailDrafterService(
        settings.AutoStartAssignedTasks.AcknowledgmentEmail,
        settings.LogDirectory,
        settings.AdditionalThaiHolidays);

    var allSucceeded = true;

    foreach (var ticketNumber in ticketNumbers)
    {
        Console.WriteLine();
        Console.WriteLine($"[RETRY-EMAIL] ค้นหาข้อมูลล่าสุดของเคส '{ticketNumber}' จากไฟล์ summary_*.json...");

        string? matchedPath = null;
        TicketUpdateResult? matchedRecord = null;

        foreach (var summaryPath in summaryFiles)
        {
            var list = await LoadSummaryListAsync(summaryPath);
            if (list is null || list.Count == 0)
            {
                continue;
            }

            var candidate = list.LastOrDefault(r =>
                r.TicketNumber.Equals(ticketNumber, StringComparison.OrdinalIgnoreCase))
                ?? list.LastOrDefault(r =>
                    !string.IsNullOrWhiteSpace(r.NotificationContext?.IncidentNumber) &&
                    r.NotificationContext.IncidentNumber.Equals(ticketNumber, StringComparison.OrdinalIgnoreCase));

            if (candidate is not null)
            {
                matchedPath = summaryPath;
                matchedRecord = candidate;
                break;
            }
        }

        if (matchedRecord is null || matchedPath is null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[RETRY-EMAIL] ไม่พบข้อมูลเคส '{ticketNumber}' ในไฟล์ summary_*.json");
            Console.ResetColor();
            allSucceeded = false;
            continue;
        }

        Console.WriteLine(
            $"[RETRY-EMAIL] พบเคส {matchedRecord.TicketNumber} (Job: {matchedRecord.JobName ?? "-"}, IsSuccess: {matchedRecord.IsSuccess}) ในไฟล์: {Path.GetFileName(matchedPath)}");

        var resolvedType = retryType;
        if (resolvedType == "auto")
        {
            if (!matchedRecord.IsSuccess || !string.IsNullOrWhiteSpace(matchedRecord.ErrorNotificationEmailError))
            {
                resolvedType = "error";
            }
            else if (matchedRecord.IsSuccess && !matchedRecord.IsSkipped)
            {
                resolvedType = "ack";
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(
                    $"[RETRY-EMAIL] เคส {matchedRecord.TicketNumber} อยู่ในสถานะ Skipped จึงไม่มีอีเมลที่ต้องส่งซ้ำ (หากต้องการบังคับส่งให้ระบุ --type error หรือ --type ack)");
                Console.ResetColor();
                continue;
            }
        }

        if (resolvedType == "error")
        {
            if (matchedRecord.ErrorNotificationEmailSent && !forceResend)
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine(
                    $"[RETRY-EMAIL] ข้ามเคส {matchedRecord.TicketNumber}: ส่งอีเมลแจ้งเตือน Error สำเร็จไปแล้วก่อนหน้านี้ (หากต้องการส่งซ้ำให้เพิ่ม --force)");
                Console.ResetColor();
                continue;
            }

            matchedRecord.ErrorNotificationEmailSent = false;
            await NotifyAssignedToOnTicketErrorAsync(
                matchedRecord,
                settings,
                emailService,
                recipientOverride);

            modifiedSummaryPaths.Add(matchedPath);
            if (!matchedRecord.ErrorNotificationEmailSent)
            {
                allSucceeded = false;
            }
        }
        else if (resolvedType == "ack")
        {
            if (matchedRecord.AcknowledgmentEmailSent && !forceResend)
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine(
                    $"[RETRY-EMAIL] ข้ามเคส {matchedRecord.TicketNumber}: ส่งอีเมลแจ้งรับทราบเคสสำเร็จไปแล้วก่อนหน้านี้ (หากต้องการส่งซ้ำให้เพิ่ม --force)");
                Console.ResetColor();
                continue;
            }

            matchedRecord.AcknowledgmentEmailSent = false;
            await DraftAndSendJob1AcknowledgmentEmailAsync(
                matchedRecord,
                matchedRecord.NotificationContext?.ShortDescription,
                settings.AutoStartAssignedTasks.AcknowledgmentEmail,
                cursorDrafter,
                emailService,
                recipientOverride);

            modifiedSummaryPaths.Add(matchedPath);
            if (!matchedRecord.AcknowledgmentEmailSent)
            {
                allSucceeded = false;
            }
        }
    }

    foreach (var modifiedPath in modifiedSummaryPaths)
    {
        if (loadedSummaries.TryGetValue(modifiedPath, out var updatedList))
        {
            var updatedJson = JsonSerializer.Serialize(updatedList, writeOptions);
            await File.WriteAllTextAsync(modifiedPath, updatedJson, Encoding.UTF8);
            Console.WriteLine($"[RETRY-EMAIL] อัปเดตสถานะการส่งอีเมลลงไฟล์แล้ว: {modifiedPath}");
        }
    }

    return allSucceeded ? 0 : 1;
}
