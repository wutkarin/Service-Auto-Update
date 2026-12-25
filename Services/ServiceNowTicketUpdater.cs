using System.Globalization;
using System.Text.Json;
using Microsoft.Playwright;
using ServiceNowAutoUpdater.Helpers;
using ServiceNowAutoUpdater.Models;

namespace ServiceNowAutoUpdater.Services;

/// <summary>
/// บริการอัปเดตเคส (Ticket) บน ServiceNow Next Experience UI
/// รองรับ:
/// - Job 1: เปลี่ยน State (Assigned -> Work In Progress) + ตั้งวันศุกร์ที่ 2
/// - Job 2: อ่านคำสั่ง [Resolved] / [Cancel] ใน close_notes ของเคส UAT ค้างเกิน 7 วัน แล้วสั่ง resolved_incident หรือ cancel_incident_task
/// - Job 3: ขยายเวลา due_date / u_estimated_delivery ออกไป +7 วัน
/// </summary>
public sealed class ServiceNowTicketUpdater
{
    private readonly AppSettings _settings;
    private readonly ServiceNowAuthService _authService;
    private readonly CursorEmailDrafterService? _cursorDrafter;
    private bool _timesheetLoaded;
    private TimesheetSnapshot? _cachedTimesheet;

    private sealed record DateFieldInspection(
        bool IsVisible,
        string CurrentValue,
        bool IsReadOnlyAttr,
        bool HasGForm,
        bool GFormDisabled,
        bool IsDateOnlyField,
        string? UserDateTimeFormat,
        string? UserDateFormat,
        string? ActivatedTabName,
        string? HiddenParentDesc);

    private sealed record TextFieldInspection(
        bool Exists,
        bool IsVisible,
        string CurrentValue,
        bool IsReadOnlyAttr,
        bool HasGForm,
        string? ActivatedTabName,
        string? HiddenParentDesc);

    private sealed record StateTransitionPlan(
        string Mode,
        string? MatchedOptionValue,
        string? ActionButtonSelector,
        string? ActionButtonLabel,
        List<string> AvailableOptions,
        List<string> VisibleHeaderButtons);

    private sealed record ResolvedUiActionButton(
        bool Found,
        string? ButtonSelector,
        string? ButtonLabel,
        string? ButtonId,
        List<string> VisibleButtons);

    private sealed record FridayWorkNotesInspection(
        bool HasWorkNotesToday,
        string? LatestWorkNoteTimestamp,
        string? CurrentDueDate,
        string? StateReason,
        string? ShortDescription,
        string? Description);

    public ServiceNowTicketUpdater(
        AppSettings settings,
        ServiceNowAuthService authService,
        CursorEmailDrafterService? cursorDrafter = null)
    {
        _settings = settings;
        _authService = authService;
        _cursorDrafter = cursorDrafter;
    }

    /// <summary>
    /// โหมด Read-Only: เปิดหน้าเคส (sc_task / incident_task) เพื่อดึงข้อมูล State, DueDate และ NotificationContext
    /// สำหรับใช้ส่ง Acknowledgment Email แบบ Manual โดยไม่แก้ไขข้อมูลใดๆ บน ServiceNow
    /// </summary>
    public async Task<TicketUpdateResult> ExtractTicketForAcknowledgmentEmailAsync(
        IPage page,
        string ticketNumber,
        string? explicitTableName = null)
    {
        ticketNumber = ticketNumber.Trim();
        var tableName = !string.IsNullOrWhiteSpace(explicitTableName)
            ? explicitTableName.Trim()
            : ServiceNowRouteHelper.ResolveTableName(ticketNumber, _settings.TicketPrefixTableMap);
        var dateFieldName = ServiceNowRouteHelper.ResolveDateFieldName(tableName, _settings.TaskTableTargets);
        var targetUrl = ServiceNowRouteHelper.BuildTicketDirectUrl(_settings.ServiceNowBaseUrl, tableName, ticketNumber);

        string? currentState = null;
        string? currentDateValue = null;
        TicketNotificationContext? notificationContext = null;

        try
        {
            Console.WriteLine("-------------------------------------------------------------------------");
            Console.WriteLine($"[MANUAL-ACK] กำลังเปิดเคส {ticketNumber} (Table: {tableName}) เพื่อดึงข้อมูลส่ง Acknowledgment Email...");
            Console.WriteLine($"[URL]        {targetUrl}");

            var formFrame = await NavigateToTicketFormAsync(page, targetUrl);
            await VerifyTicketRecordLoadedAsync(formFrame, ticketNumber, tableName);

            currentState = await ReadCurrentStateDisplayAsync(formFrame, tableName);
            try
            {
                var (_, inspection) = await PrepareAndInspectDateFieldAsync(formFrame, tableName, dateFieldName);
                if (!string.IsNullOrWhiteSpace(inspection.CurrentValue))
                {
                    currentDateValue = inspection.CurrentValue.Trim();
                }
            }
            catch
            {
                // ไม่บังคับต้องมีค่าวันที่เดิมในโหมด Manual ส่งอีเมล
            }

            notificationContext = await TryExtractNotificationContextAsync(
                formFrame,
                tableName,
                targetUrl,
                ticketNumber);

            return new TicketUpdateResult
            {
                JobName = $"Manual_SendAckEmail ({tableName})",
                TicketNumber = ticketNumber,
                TableName = tableName,
                DateFieldName = dateFieldName,
                PreviousState = currentState,
                TargetState = string.IsNullOrWhiteSpace(currentState) ? "Work In Progress" : currentState,
                PreviousDueDate = currentDateValue,
                DueDate = currentDateValue,
                IsSuccess = true,
                NotificationContext = notificationContext
            };
        }
        catch (Exception ex)
        {
            var screenshotPath = await CaptureErrorScreenshotAsync(page, ticketNumber);
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[ERROR]  ไม่สามารถดึงข้อมูลเคส {ticketNumber} ได้: {ex.Message}");
            if (screenshotPath is not null)
            {
                Console.WriteLine($"[ERROR]  บันทึกภาพหน้าจอไว้ที่: {screenshotPath}");
            }
            Console.ResetColor();

            return new TicketUpdateResult
            {
                JobName = $"Manual_SendAckEmail ({tableName})",
                TicketNumber = ticketNumber,
                TableName = tableName,
                DateFieldName = dateFieldName,
                PreviousState = currentState,
                TargetState = currentState,
                PreviousDueDate = currentDateValue,
                DueDate = currentDateValue,
                IsSuccess = false,
                ErrorMessage = ex.Message,
                ScreenshotPath = screenshotPath,
                NotificationContext = notificationContext
            };
        }
    }

    public async Task<TicketUpdateResult> UpdateTicketAsync(IPage page, TicketUpdateItem item)
    {
        var ticketNumber = item.TicketNumber.Trim();
        var tableName = "unknown";
        var dateFieldName = "due_date";
        string? targetUrl = null;
        string? previousState = null;
        string? previousDateValue = null;
        string? appliedDateValue = item.DueDate;
        TicketNotificationContext? notificationContext = null;

        try
        {
            if (!item.ProcessCloseNotesDirective &&
                !item.ProcessFridayWorkNotesUpdate &&
                string.IsNullOrWhiteSpace(item.TargetState) &&
                string.IsNullOrWhiteSpace(item.DueDate) &&
                item.TargetDueDateTime is null &&
                item.ExtendDueDateByDays is null &&
                string.IsNullOrWhiteSpace(item.WorkNotes))
            {
                throw new InvalidOperationException(
                    $"เคส {ticketNumber} ไม่ได้ระบุค่าที่ต้องการอัปเดต");
            }

            tableName = !string.IsNullOrWhiteSpace(item.ExplicitTableName)
                ? item.ExplicitTableName.Trim()
                : ServiceNowRouteHelper.ResolveTableName(ticketNumber, _settings.TicketPrefixTableMap);

            dateFieldName = !string.IsNullOrWhiteSpace(item.DateFieldName)
                ? item.DateFieldName.Trim()
                : ServiceNowRouteHelper.ResolveDateFieldName(tableName, _settings.TaskTableTargets);

            targetUrl = ServiceNowRouteHelper.BuildTicketDirectUrl(_settings.ServiceNowBaseUrl, tableName, ticketNumber);

            Console.WriteLine("-------------------------------------------------------------------------");
            var jobPrefix = string.IsNullOrWhiteSpace(item.JobName) ? "" : $"[{item.JobName}] ";
            Console.WriteLine($"[TICKET] {jobPrefix}กำลังเปิดเคส {ticketNumber} (Table: {tableName})");
            Console.WriteLine($"[URL]    {targetUrl}");

            var formFrame = await NavigateToTicketFormAsync(page, targetUrl);
            await VerifyTicketRecordLoadedAsync(formFrame, ticketNumber, tableName);

            previousState = await ReadCurrentStateDisplayAsync(formFrame, tableName);

            if (!string.IsNullOrWhiteSpace(item.ExpectedCurrentState) &&
                !string.Equals(previousState?.Trim(), item.ExpectedCurrentState.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine(
                    $"[SKIP]   ข้ามเคส {ticketNumber}: สถานะปัจจุบันคือ '{previousState ?? "(ไม่ทราบ)"}' (ไม่ใช่ '{item.ExpectedCurrentState}')");
                Console.ResetColor();

                return new TicketUpdateResult
                {
                    JobName = item.JobName,
                    TicketNumber = ticketNumber,
                    TableName = tableName,
                    DateFieldName = dateFieldName,
                    PreviousState = previousState,
                    TargetState = previousState,
                    IsSuccess = true,
                    IsSkipped = true
                };
            }

            if (item.ExpectedCurrentStates is { Count: > 0 } &&
                (string.IsNullOrWhiteSpace(previousState) ||
                 !item.ExpectedCurrentStates.Any(s => string.Equals(previousState.Trim(), s.Trim(), StringComparison.OrdinalIgnoreCase))))
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine(
                    $"[SKIP]   ข้ามเคส {ticketNumber}: สถานะปัจจุบันคือ '{previousState ?? "(ไม่ทราบ)"}' (ไม่อยู่ใน [{string.Join(", ", item.ExpectedCurrentStates)}])");
                Console.ResetColor();

                return new TicketUpdateResult
                {
                    JobName = item.JobName,
                    TicketNumber = ticketNumber,
                    TableName = tableName,
                    DateFieldName = dateFieldName,
                    PreviousState = previousState,
                    TargetState = previousState,
                    IsSuccess = true,
                    IsSkipped = true
                };
            }

            // ดึงข้อมูลรายละเอียดเคส (สำหรับ Draft Email หรือแจ้งเตือน Error หา Assigned To)
            if (item.ExtractNotificationContext)
            {
                notificationContext = await TryExtractNotificationContextAsync(
                    formFrame,
                    tableName,
                    targetUrl,
                    ticketNumber);
            }
            else if (_settings.EmailNotification.NotifyAssignedToOnError)
            {
                notificationContext = await TryExtractAssignedToContextAsync(
                    formFrame,
                    tableName,
                    targetUrl);
            }

            // กรณีโหมดอ่านคำสั่ง [Resolved] / [Cancel] จาก close_notes (สำหรับเคส UAT ค้างเกิน 7 วัน)
            if (item.ProcessCloseNotesDirective)
            {
                return await ExecuteStaleUatCloseNotesDirectiveAsync(
                    page,
                    formFrame,
                    targetUrl,
                    item,
                    tableName,
                    ticketNumber,
                    previousState);
            }

            // กรณีโหมด Job 4 (วันศุกร์): อัปเดต Work notes ประจำสัปดาห์ด้วย Cursor CLI (ข้ามหากมี Work notes วันนี้แล้ว)
            if (item.ProcessFridayWorkNotesUpdate)
            {
                return await ExecuteFridayWorkNotesUpdateAsync(
                    page,
                    formFrame,
                    item,
                    tableName,
                    dateFieldName,
                    ticketNumber,
                    previousState,
                    notificationContext);
            }

            // 1) จัดการฟิลด์วันที่เป้าหมาย (เช่น incident_task.due_date หรือ sc_task.u_estimated_delivery)
            var dateWasModified = false;
            if (item.TargetDueDateTime.HasValue)
            {
                var outcome = await FillTargetDateTimeOnFormAsync(
                    formFrame,
                    tableName,
                    dateFieldName,
                    ticketNumber,
                    item.TargetDueDateTime.Value);

                previousDateValue = outcome.PreviousDateValue;
                appliedDateValue = outcome.NewDateValue;
                dateWasModified = true;
            }
            else if (item.ExtendDueDateByDays is > 0)
            {
                var extendOutcome = await ExtendDateFieldOnFormAsync(
                    formFrame,
                    tableName,
                    dateFieldName,
                    ticketNumber,
                    item.ExtendDueDateByDays.Value);

                previousDateValue = extendOutcome.PreviousDateValue;
                appliedDateValue = extendOutcome.NewDateValue;

                if (extendOutcome.IsSkipped)
                {
                    Console.ForegroundColor = ConsoleColor.Cyan;
                    Console.WriteLine($"[SKIP]   ข้ามเคส {ticketNumber}: {extendOutcome.SkipReason}");
                    Console.ResetColor();

                    return new TicketUpdateResult
                    {
                        JobName = item.JobName,
                        TicketNumber = ticketNumber,
                        TableName = tableName,
                        DateFieldName = dateFieldName,
                        PreviousState = previousState,
                        PreviousDueDate = previousDateValue,
                        DueDate = previousDateValue,
                        IsSuccess = true,
                        IsSkipped = true
                    };
                }

                dateWasModified = true;
            }
            else if (!string.IsNullOrWhiteSpace(item.DueDate))
            {
                previousDateValue = await FillExplicitDateFieldAsync(
                    formFrame,
                    tableName,
                    dateFieldName,
                    ticketNumber,
                    item.DueDate);
                appliedDateValue = item.DueDate.Trim();
                dateWasModified = true;
            }

            // 2) เตรียมการเปลี่ยน State (ถ้ามีระบุ TargetState เช่น "Work In Progress")
            ILocator? customSubmitButton = null;
            var submitActionLabel = "Update";

            if (!string.IsNullOrWhiteSpace(item.TargetState))
            {
                var transition = await ApplyStateOrResolveActionButtonAsync(
                    formFrame,
                    tableName,
                    ticketNumber,
                    previousState,
                    item.TargetState);

                if (transition.CustomSubmitButton is not null)
                {
                    customSubmitButton = transition.CustomSubmitButton;
                    submitActionLabel = transition.ButtonLabel!;
                }
            }

            // 3) กรอก Work notes (ใช้ข้อความที่กำหนดเอง หรือให้ Cursor CLI ช่วยคิดอัตโนมัติ)
            string? resolvedNotes = null;
            if (!string.IsNullOrWhiteSpace(item.WorkNotes))
            {
                resolvedNotes = item.WorkNotes
                    .Replace("{OldDueDate}", previousDateValue ?? "-", StringComparison.OrdinalIgnoreCase)
                    .Replace("{NewDueDate}", appliedDateValue ?? "-", StringComparison.OrdinalIgnoreCase);
            }
            else if (_settings.AutoGenerateWorkNotesWithCursor && _cursorDrafter is not null)
            {
                resolvedNotes = await _cursorDrafter.DraftWorkNotesAsync(new WorkNotesDraftRequest
                {
                    TicketNumber = ticketNumber,
                    TableName = tableName,
                    JobName = item.JobName,
                    ShortDescription = notificationContext?.ShortDescription ?? item.ShortDescription,
                    Description = notificationContext?.Description,
                    PreviousState = previousState,
                    TargetState = item.TargetState,
                    DateFieldName = dateFieldName,
                    PreviousDueDate = previousDateValue,
                    NewDueDate = appliedDateValue,
                    AppliedAction = submitActionLabel
                });
            }

            if (!string.IsNullOrWhiteSpace(resolvedNotes))
            {
                await FillWorkNotesAsync(formFrame, tableName, resolvedNotes);
            }

            // 4) กดปุ่มบันทึก
            var submitBtn = customSubmitButton ?? formFrame.Locator(ServiceNowLocators.UpdateButtonSelector).First;
            await ClickActionButtonAndVerifySuccessAsync(page, formFrame, submitBtn, submitActionLabel, ticketNumber);

            // 5) ตรวจสอบค่าจริงหลังบันทึก ([VERIFY])
            if (!string.IsNullOrWhiteSpace(item.TargetState) || (dateWasModified && !string.IsNullOrWhiteSpace(appliedDateValue)))
            {
                await VerifyAndEnsurePersistedAsync(
                    page,
                    targetUrl,
                    tableName,
                    dateFieldName,
                    ticketNumber,
                    expectedState: item.TargetState,
                    expectedDateValue: dateWasModified ? appliedDateValue : null);
            }

            var updatedSummary = BuildUpdatedFieldsSummary(item, dateFieldName, previousState, previousDateValue, appliedDateValue);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[SUCCESS] อัปเดตเคส {ticketNumber} ({updatedSummary}) สำเร็จ!");
            Console.ResetColor();

            return new TicketUpdateResult
            {
                JobName = item.JobName,
                TicketNumber = ticketNumber,
                TableName = tableName,
                DateFieldName = dateFieldName,
                PreviousState = previousState,
                TargetState = item.TargetState,
                AppliedAction = submitActionLabel,
                PreviousDueDate = previousDateValue,
                DueDate = appliedDateValue,
                WorkNotesAdded = resolvedNotes,
                NotificationContext = notificationContext,
                IsSuccess = true
            };
        }
        catch (Exception ex)
        {
            var screenshotPath = await CaptureErrorScreenshotAsync(page, ticketNumber);

            if (string.IsNullOrWhiteSpace(notificationContext?.AssignedToEmail) &&
                _settings.EmailNotification.NotifyAssignedToOnError)
            {
                var fallbackCtx = await TryResolveLoggedInUserContextAsync(page, targetUrl);
                if (fallbackCtx is not null)
                {
                    notificationContext = notificationContext is null
                        ? fallbackCtx
                        : new TicketNotificationContext
                        {
                            IsMainTask = notificationContext.IsMainTask,
                            IncidentNumber = notificationContext.IncidentNumber,
                            ShortDescription = notificationContext.ShortDescription,
                            Description = notificationContext.Description,
                            RaisedByName = notificationContext.RaisedByName,
                            RaisedByEmail = notificationContext.RaisedByEmail,
                            RaisedForName = notificationContext.RaisedForName,
                            RaisedForEmail = notificationContext.RaisedForEmail,
                            AssignedToName = notificationContext.AssignedToName ?? fallbackCtx.AssignedToName,
                            AssignedToEmail = fallbackCtx.AssignedToEmail,
                            TicketUrl = notificationContext.TicketUrl ?? targetUrl
                        };
                }
            }

            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[ERROR] อัปเดตเคส {ticketNumber} ไม่สำเร็จ: {ex.Message}");
            if (!string.IsNullOrWhiteSpace(screenshotPath))
            {
                Console.WriteLine($"[SCREENSHOT] บันทึกภาพหน้าจอไว้ที่: {screenshotPath}");
            }
            Console.ResetColor();

            return new TicketUpdateResult
            {
                JobName = item.JobName,
                TicketNumber = ticketNumber,
                TableName = tableName,
                DateFieldName = dateFieldName,
                PreviousState = previousState,
                TargetState = item.TargetState,
                PreviousDueDate = previousDateValue,
                DueDate = appliedDateValue,
                NotificationContext = notificationContext,
                IsSuccess = false,
                ErrorMessage = ex.Message,
                ScreenshotPath = screenshotPath
            };
        }
    }

    /// <summary>
    /// อ่านค่าจากฟิลด์ close_notes บนเคส UAT:
    /// - "[Resolved] ..." -> ตัดคำว่า [Resolved] ออก แล้วกดปุ่ม resolved_incident (Resolve Incident Task)
    /// - "[Cancel] ..."   -> ตัดคำว่า [Cancel] ออก แล้วกดปุ่ม cancel_incident_task (Cancel Task)
    /// - อื่นๆ / ว่างเปล่า   -> ข้ามเคส (Skip)
    /// </summary>
    private async Task<TicketUpdateResult> ExecuteStaleUatCloseNotesDirectiveAsync(
        IPage page,
        IFrameLocator formFrame,
        string targetUrl,
        TicketUpdateItem item,
        string tableName,
        string ticketNumber,
        string? previousState)
    {
        var uatCfg = _settings.AutoCloseStaleUatTasks;
        var closeNotesField = uatCfg.CloseNotesFieldName.Trim();

        var (closeNotesInput, inspection) = await PrepareAndInspectTextFieldAsync(formFrame, tableName, closeNotesField);
        if (!inspection.Exists)
        {
            throw new InvalidOperationException(
                $"ไม่พบฟิลด์ '{tableName}.{closeNotesField}' บนหน้าฟอร์มของเคส {ticketNumber}");
        }

        var rawCloseNotes = inspection.CurrentValue;
        if (string.IsNullOrWhiteSpace(rawCloseNotes))
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine(
                $"[SKIP]   ข้ามเคส {ticketNumber}: ช่อง {tableName}.{closeNotesField} ว่างเปล่า (ไม่ได้ระบุ '{uatCfg.ResolvePrefix}' หรือ '{uatCfg.CancelPrefix}')");
            Console.ResetColor();

            return new TicketUpdateResult
            {
                JobName = item.JobName,
                TicketNumber = ticketNumber,
                TableName = tableName,
                PreviousState = previousState,
                TargetState = previousState,
                IsSuccess = true,
                IsSkipped = true
            };
        }

        bool isResolve = rawCloseNotes.StartsWith(uatCfg.ResolvePrefix, StringComparison.OrdinalIgnoreCase);
        bool isCancel = !isResolve && rawCloseNotes.StartsWith(uatCfg.CancelPrefix, StringComparison.OrdinalIgnoreCase);

        if (!isResolve && !isCancel)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine(
                $"[SKIP]   ข้ามเคส {ticketNumber}: ช่อง {tableName}.{closeNotesField} ไม่ได้ขึ้นต้นด้วย '{uatCfg.ResolvePrefix}' หรือ '{uatCfg.CancelPrefix}'");
            Console.ResetColor();

            return new TicketUpdateResult
            {
                JobName = item.JobName,
                TicketNumber = ticketNumber,
                TableName = tableName,
                PreviousState = previousState,
                TargetState = previousState,
                IsSuccess = true,
                IsSkipped = true
            };
        }

        var matchedPrefix = isResolve ? uatCfg.ResolvePrefix : uatCfg.CancelPrefix;
        var cleanedCloseNotes = uatCfg.StripPrefixBeforeSave
            ? rawCloseNotes[matchedPrefix.Length..].TrimStart()
            : rawCloseNotes;

        if (string.IsNullOrWhiteSpace(cleanedCloseNotes))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine(
                $"[SKIP]   ข้ามเคส {ticketNumber}: พบคำสั่ง '{matchedPrefix}' แต่ไม่มีข้อความรายละเอียดต่อท้ายในช่อง {tableName}.{closeNotesField}");
            Console.ResetColor();

            return new TicketUpdateResult
            {
                JobName = item.JobName,
                TicketNumber = ticketNumber,
                TableName = tableName,
                PreviousState = previousState,
                TargetState = previousState,
                IsSuccess = true,
                IsSkipped = true
            };
        }

        var actionIdentifiers = isResolve
            ? uatCfg.ResolveActionIdentifiers
            : uatCfg.CancelActionIdentifiers;
        var actionGoalName = isResolve ? "resolved_incident" : "cancel_incident_task";

        Console.WriteLine($"[STEP]   ตรวจพบคำสั่ง '{matchedPrefix}' ใน {tableName}.{closeNotesField} -> เตรียมสั่ง '{actionGoalName}'");

        // ตัดคำนำหน้า [Resolved] / [Cancel] ออกจาก close_notes ก่อนกดปุ่มปิด/ยกเลิกเคส
        if (!string.Equals(rawCloseNotes, cleanedCloseNotes, StringComparison.Ordinal))
        {
            await ApplyTextFieldValueAsync(
                closeNotesInput,
                inspection,
                tableName,
                closeNotesField,
                ticketNumber,
                cleanedCloseNotes);
        }

        // กรอก Work notes สำหรับการปิด/ยกเลิกเคส UAT (ให้ Cursor CLI ช่วยคิดอัตโนมัติ)
        string? resolvedUatWorkNotes = !string.IsNullOrWhiteSpace(item.WorkNotes) ? item.WorkNotes.Trim() : null;
        if (string.IsNullOrWhiteSpace(resolvedUatWorkNotes) &&
            _settings.AutoGenerateWorkNotesWithCursor &&
            _cursorDrafter is not null)
        {
            resolvedUatWorkNotes = await _cursorDrafter.DraftWorkNotesAsync(new WorkNotesDraftRequest
            {
                TicketNumber = ticketNumber,
                TableName = tableName,
                JobName = item.JobName,
                ShortDescription = item.ShortDescription,
                PreviousState = previousState,
                TargetState = isResolve ? "Resolved" : "Cancelled",
                AppliedAction = actionGoalName,
                CloseNotes = cleanedCloseNotes
            });
        }

        if (!string.IsNullOrWhiteSpace(resolvedUatWorkNotes))
        {
            await FillWorkNotesAsync(formFrame, tableName, resolvedUatWorkNotes);
        }

        // ค้นหาปุ่ม UI Action (จับคู่ได้ทั้ง id/action_name เช่น resolved_incident, cancel_incident_task และชื่อบนปุ่ม เช่น Resolve Incident Task, Cancel Task)
        var actionButtonInfo = await ResolveUiActionButtonAsync(formFrame, actionIdentifiers);
        if (!actionButtonInfo.Found || string.IsNullOrWhiteSpace(actionButtonInfo.ButtonSelector))
        {
            throw new InvalidOperationException(
                $"ไม่พบปุ่มสำหรับคำสั่ง '{actionGoalName}' บนหน้าฟอร์มเคส {ticketNumber} | ปุ่มที่พบบนหน้าฟอร์ม: [{string.Join(", ", actionButtonInfo.VisibleButtons)}]");
        }

        var actionBtnLocator = formFrame.Locator(actionButtonInfo.ButtonSelector).First;
        var displayBtnName = !string.IsNullOrWhiteSpace(actionButtonInfo.ButtonId)
            ? $"{actionButtonInfo.ButtonLabel} (id={actionButtonInfo.ButtonId})"
            : actionButtonInfo.ButtonLabel!;

        await ClickActionButtonAndVerifySuccessAsync(page, formFrame, actionBtnLocator, displayBtnName, ticketNumber);

        // เปิดตรวจสอบหลังบันทึกว่าสถานะเปลี่ยนออกจาก "UAT" จริง (ใช้ฟอร์มปัจจุบันก่อนถ้ายังอยู่หน้าเคสเดิม)
        var verifyFrame = await GetOrNavigateToTicketFormForVerifyAsync(page, targetUrl, ticketNumber, tableName);
        var finalState = await ReadCurrentStateDisplayAsync(verifyFrame, tableName);

        if (string.Equals(finalState?.Trim(), uatCfg.UatState.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            // กรณีฟอร์มปัจจุบันยังเป็น DOM เก่าก่อน Server Commit -> บังคับโหลดหน้าเคสใหม่จากเซิร์ฟเวอร์เพื่อยืนยันอีกครั้ง
            Console.WriteLine(
                $"[VERIFY] สถานะบนหน้าฟอร์มยังแสดง '{finalState}' -> กำลังโหลดหน้าเคส {ticketNumber} ใหม่เพื่อตรวจสอบค่าล่าสุดจากระบบ...");
            await Task.Delay(1500);
            verifyFrame = await NavigateToTicketFormAsync(page, targetUrl);
            await VerifyTicketRecordLoadedAsync(verifyFrame, ticketNumber, tableName);
            finalState = await ReadCurrentStateDisplayAsync(verifyFrame, tableName);
        }

        if (string.Equals(finalState?.Trim(), uatCfg.UatState.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"กดปุ่ม '{displayBtnName}' แล้วแต่สถานะของเคส {ticketNumber} ยังคงค้างอยู่ที่ '{finalState}' (อาจมีฟิลด์บังคับอื่นที่ยังไม่ได้กรอก)");
        }

        Console.WriteLine($"[VERIFY] ยืนยันสถานะเคส {ticketNumber} เปลี่ยนจาก '{previousState}' -> '{finalState}' เรียบร้อยแล้ว");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(
            $"[SUCCESS] ดำเนินการ '{actionGoalName}' เคส {ticketNumber} (State: '{previousState}' -> '{finalState}') สำเร็จ!");
        Console.ResetColor();

        return new TicketUpdateResult
        {
            JobName = item.JobName,
            TicketNumber = ticketNumber,
            TableName = tableName,
            PreviousState = previousState,
            TargetState = finalState,
            AppliedAction = actionGoalName,
            WorkNotesAdded = resolvedUatWorkNotes,
            IsSuccess = true
        };
    }

    /// <summary>
    /// Job 4 (วันศุกร์): ตรวจสอบว่ามี Work notes ที่บันทึกในวันนี้แล้วหรือยัง
    /// หากยังไม่มี ให้ Cursor CLI ช่วยคิด Work notes ประจำสัปดาห์ (ระบุกำหนดแล้วเสร็จตาม due_date/u_estimated_delivery + เหตุผลตาม State/State reason + ขอความเห็นใจ) แล้วบันทึก
    /// </summary>
    private async Task<TicketUpdateResult> ExecuteFridayWorkNotesUpdateAsync(
        IPage page,
        IFrameLocator formFrame,
        TicketUpdateItem item,
        string tableName,
        string dateFieldName,
        string ticketNumber,
        string? previousState,
        TicketNotificationContext? notificationContext)
    {
        var fridayCfg = _settings.AutoFridayWorkNotes;
        var today = DateTime.Today;
        var todayIso = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var inspection = await InspectFridayWorkNotesContextAsync(
            formFrame,
            tableName,
            dateFieldName,
            fridayCfg.StateReasonFieldNames,
            today);

        if (fridayCfg.SkipIfWorkNotesAddedToday && inspection.HasWorkNotesToday)
        {
            var tsInfo = string.IsNullOrWhiteSpace(inspection.LatestWorkNoteTimestamp)
                ? todayIso
                : inspection.LatestWorkNoteTimestamp;
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine(
                $"[SKIP]   ข้ามเคส {ticketNumber}: มีการบันทึก Work notes ในวันศุกร์นี้ ({tsInfo}) แล้ว ไม่ดำเนินการซ้ำ");
            Console.ResetColor();

            return new TicketUpdateResult
            {
                JobName = item.JobName,
                TicketNumber = ticketNumber,
                TableName = tableName,
                DateFieldName = dateFieldName,
                PreviousState = previousState,
                TargetState = previousState,
                PreviousDueDate = inspection.CurrentDueDate,
                DueDate = inspection.CurrentDueDate,
                NotificationContext = notificationContext,
                IsSuccess = true,
                IsSkipped = true
            };
        }

        var dueInfo = string.IsNullOrWhiteSpace(inspection.CurrentDueDate) ? "(ว่าง)" : inspection.CurrentDueDate;
        var cleanStateReason = !string.IsNullOrWhiteSpace(inspection.StateReason) &&
                               !string.Equals(inspection.StateReason.Trim(), ticketNumber, StringComparison.OrdinalIgnoreCase)
            ? inspection.StateReason.Trim()
            : null;
        var reasonInfo = string.IsNullOrWhiteSpace(cleanStateReason) ? "(ไม่มี)" : cleanStateReason;
        Console.WriteLine(
            $"[INFO]   เคส {ticketNumber} | State: {previousState ?? "-"} | State reason: {reasonInfo} | {dateFieldName}: {dueInfo}");

        var timesheet = GetOrLoadLatestTimesheet();

        var draftRequest = new WorkNotesDraftRequest
        {
            TicketNumber = ticketNumber,
            TableName = tableName,
            JobName = item.JobName,
            ShortDescription = inspection.ShortDescription ?? item.ShortDescription,
            Description = inspection.Description,
            PreviousState = previousState,
            TargetState = previousState,
            DateFieldName = dateFieldName,
            CurrentDueDate = inspection.CurrentDueDate,
            NewDueDate = inspection.CurrentDueDate,
            StateReason = cleanStateReason,
            AdditionalContextNote = fridayCfg.AdditionalContextNote,
            TimesheetFileName = timesheet?.FileName,
            TimesheetSummary = timesheet?.SummaryText,
            AppliedAction = "Update",
            IsFridayWeeklyUpdate = true
        };

        string workNotes;
        if (_cursorDrafter is not null)
        {
            workNotes = await _cursorDrafter.DraftWorkNotesAsync(draftRequest);
        }
        else
        {
            var dueSuffix = string.IsNullOrWhiteSpace(inspection.CurrentDueDate)
                ? "โดยผมจะรีบดำเนินการและแจ้งกำหนดแล้วเสร็จให้ทราบอีกทีครับ"
                : $"เบื้องต้นผมประเมินว่าจะแล้วเสร็จภายในวันที่ {inspection.CurrentDueDate} ครับ";
            workNotes = $"อัปเดตความคืบหน้าประจำสัปดาห์ครับ ตอนนี้ผมกำลังเร่งดำเนินการให้อยู่อย่างต่อเนื่องครับ {dueSuffix} หากมีความคืบหน้าเพิ่มเติมจะรีบมาอัปเดตให้ทราบนะครับ ขออภัยในความไม่สะดวกด้วยครับ";
        }

        if (item.DryRun)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[DRY-RUN] ตัวอย่าง Work notes สำหรับเคส {ticketNumber} (ไม่ได้บันทึกลง ServiceNow):");
            Console.WriteLine($"          {workNotes}");
            Console.ResetColor();

            return new TicketUpdateResult
            {
                JobName = $"{item.JobName} [DRY-RUN]",
                TicketNumber = ticketNumber,
                TableName = tableName,
                DateFieldName = dateFieldName,
                PreviousState = previousState,
                TargetState = previousState,
                AppliedAction = "DryRun",
                PreviousDueDate = inspection.CurrentDueDate,
                DueDate = inspection.CurrentDueDate,
                WorkNotesAdded = workNotes,
                NotificationContext = notificationContext,
                IsSuccess = true
            };
        }

        await FillWorkNotesAsync(formFrame, tableName, workNotes);

        var updateBtn = formFrame.Locator(ServiceNowLocators.UpdateButtonSelector).First;
        await ClickActionButtonAndVerifySuccessAsync(page, formFrame, updateBtn, "Update", ticketNumber);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(
            $"[SUCCESS] อัปเดต Work notes ประจำวันศุกร์เคส {ticketNumber} (State='{previousState ?? "-"}', {dateFieldName}='{dueInfo}') สำเร็จ!");
        Console.ResetColor();

        return new TicketUpdateResult
        {
            JobName = item.JobName,
            TicketNumber = ticketNumber,
            TableName = tableName,
            DateFieldName = dateFieldName,
            PreviousState = previousState,
            TargetState = previousState,
            AppliedAction = "Update",
            PreviousDueDate = inspection.CurrentDueDate,
            DueDate = inspection.CurrentDueDate,
            WorkNotesAdded = workNotes,
            NotificationContext = notificationContext,
            IsSuccess = true
        };
    }

    private TimesheetSnapshot? GetOrLoadLatestTimesheet()
    {
        if (_timesheetLoaded)
        {
            return _cachedTimesheet;
        }

        _timesheetLoaded = true;
        var folder = _settings.AutoFridayWorkNotes.TimesheetFolderPath;
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        _cachedTimesheet = TimesheetReader.TryLoadLatestPeriodTimesheet(folder);
        if (_cachedTimesheet is not null)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine(
                $"[TIMESHEET] โหลด Timesheet รอบล่าสุด: {_cachedTimesheet.FileName} ({_cachedTimesheet.EntryCount} รายการ)");
            Console.ResetColor();
        }

        return _cachedTimesheet;
    }

    private static async Task<FridayWorkNotesInspection> InspectFridayWorkNotesContextAsync(
        IFrameLocator formFrame,
        string tableName,
        string dateFieldName,
        IReadOnlyList<string> stateReasonFieldNames,
        DateTime targetLocalDate)
    {
        var args = new
        {
            tableName,
            dateFieldName,
            stateReasonFields = stateReasonFieldNames,
            targetYear = targetLocalDate.Year,
            targetMonth = targetLocalDate.Month,
            targetDay = targetLocalDate.Day
        };

        var json = await formFrame.Locator("body").EvaluateAsync<string>(
            @"async (bodyEl, cfg) => {
                const doc = bodyEl.ownerDocument;
                const win = doc.defaultView;
                const tbl = cfg.tableName;

                const pad2 = (n) => String(n).padStart(2, '0');
                const y = String(cfg.targetYear);
                const m = pad2(cfg.targetMonth);
                const d = pad2(cfg.targetDay);
                const isoToday = `${y}-${m}-${d}`;
                const dmyDash = `${d}-${m}-${y}`;
                const dmySlash = `${d}/${m}/${y}`;
                const mdySlash = `${m}/${d}/${y}`;

                const matchesTargetDateString = (raw) => {
                    if (!raw) return false;
                    const s = String(raw).trim();
                    if (!s) return false;
                    if (s.includes(isoToday) || s.includes(dmyDash) || s.includes(dmySlash) || s.includes(mdySlash)) {
                        return true;
                    }
                    // รองรับรูปแบบ UTC จาก ServiceNow เช่น '2026-12-25 07:30:00'
                    const isoMatch = s.match(/^(\d{4})-(\d{2})-(\d{2})[ T](\d{2}):(\d{2}):(\d{2})/);
                    if (isoMatch) {
                        const dt = new Date(`${isoMatch[1]}-${isoMatch[2]}-${isoMatch[3]}T${isoMatch[4]}:${isoMatch[5]}:${isoMatch[6]}Z`);
                        if (!Number.isNaN(dt.getTime())) {
                            return dt.getFullYear() === cfg.targetYear &&
                                   (dt.getMonth() + 1) === cfg.targetMonth &&
                                   dt.getDate() === cfg.targetDay;
                        }
                    }
                    return false;
                };

                const readSelectOrText = (el) => {
                    if (!el) return '';
                    if (el.tagName === 'SELECT') {
                        const opt = el.options[el.selectedIndex];
                        const txt = (opt?.text || '').trim();
                        if (!txt || txt === '-- None --' || txt === '- None -') return '';
                        return txt;
                    }
                    const v = (el.value ?? el.textContent ?? '').trim();
                    if (!v || v === '-- None --' || v === '- None -') return '';
                    return v;
                };

                // 1) อ่าน sys_id ของเรคคอร์ดปัจจุบัน
                let sysId = (doc.getElementById('sys_uniqueValue')?.value || '').trim();
                if (!sysId && win?.g_form && typeof win.g_form.getUniqueValue === 'function') {
                    try { sysId = String(win.g_form.getUniqueValue() || '').trim(); } catch {}
                }

                // 2) ตรวจสอบว่ามี Work notes ในวันนี้แล้วหรือยัง (ผ่าน Table API -> JSONv2 -> Activity Stream DOM)
                let hasWorkNotesToday = false;
                let latestWorkNoteTimestamp = null;

                const token = win?.g_ck || win?.parent?.g_ck || '';
                const headers = { 'Accept': 'application/json' };
                if (token) headers['X-UserToken'] = token;

                if (sysId && sysId !== '-1') {
                    try {
                        const q = encodeURIComponent(`element=work_notes^element_id=${sysId}^ORDERBYDESCsys_created_on`);
                        const res = await win.fetch(
                            `/api/now/table/sys_journal_field?sysparm_query=${q}&sysparm_fields=sys_created_on&sysparm_display_value=all&sysparm_limit=5`,
                            { headers, credentials: 'same-origin' });
                        if (res.ok) {
                            const data = await res.json();
                            const records = Array.isArray(data?.result) ? data.result : [];
                            for (const rec of records) {
                                const disp = rec?.sys_created_on?.display_value || '';
                                const raw = rec?.sys_created_on?.value || (typeof rec?.sys_created_on === 'string' ? rec.sys_created_on : '');
                                if (matchesTargetDateString(disp) || matchesTargetDateString(raw)) {
                                    hasWorkNotesToday = true;
                                    latestWorkNoteTimestamp = String(disp || raw).trim();
                                    break;
                                }
                            }
                        }
                    } catch {}

                    if (!hasWorkNotesToday) {
                        try {
                            const q = encodeURIComponent(`element=work_notes^element_id=${sysId}^ORDERBYDESCsys_created_on`);
                            const res2 = await win.fetch(
                                `/sys_journal_field.do?JSONv2&sysparm_query=${q}`,
                                { headers, credentials: 'same-origin' });
                            if (res2.ok) {
                                const data2 = await res2.json();
                                const records2 = Array.isArray(data2?.records) ? data2.records : [];
                                for (const rec of records2.slice(0, 5)) {
                                    const raw = rec?.sys_created_on || '';
                                    if (matchesTargetDateString(raw)) {
                                        hasWorkNotesToday = true;
                                        latestWorkNoteTimestamp = String(raw).trim();
                                        break;
                                    }
                                }
                            }
                        } catch {}
                    }
                }

                // Fallback: ตรวจจาก Activity Stream บนหน้าฟอร์ม
                if (!hasWorkNotesToday) {
                    const cards = Array.from(doc.querySelectorAll('.activities-form li, .sn-widget-list_v2 li, li.h-card'));
                    for (const card of cards) {
                        const cardText = (card.textContent || '');
                        if (!/work\s*notes/i.test(cardText)) continue;
                        const timeEl = card.querySelector('.date-calendar, .date-timeago, time, .sn-card-component-time, [title]');
                        const timeText = [
                            timeEl?.getAttribute?.('title') || '',
                            timeEl?.getAttribute?.('datetime') || '',
                            timeEl?.textContent || '',
                            cardText
                        ].join(' ');
                        if (matchesTargetDateString(timeText)) {
                            hasWorkNotesToday = true;
                            latestWorkNoteTimestamp = (timeEl?.getAttribute?.('title') || timeEl?.textContent || isoToday).trim();
                            break;
                        }
                    }
                }

                // 3) อ่านวันที่เป้าหมาย (due_date / u_estimated_delivery)
                let currentDueDate = '';
                for (const id of [`${tbl}.${cfg.dateFieldName}`, `sys_readonly.${tbl}.${cfg.dateFieldName}`, cfg.dateFieldName]) {
                    const el = doc.getElementById(id) || doc.querySelector(`[name='${id}']`);
                    const v = readSelectOrText(el);
                    if (v) { currentDueDate = v; break; }
                }
                if (!currentDueDate && win?.g_form && typeof win.g_form.getValue === 'function') {
                    try { currentDueDate = String(win.g_form.getValue(cfg.dateFieldName) || '').trim(); } catch {}
                }

                // 4) อ่าน State reason
                let stateReason = '';
                for (const rawField of cfg.stateReasonFields || []) {
                    const f = (rawField || '').trim();
                    if (!f) continue;

                    const ids = [
                        `sys_display.${tbl}.${f}`,
                        `sys_readonly.${tbl}.${f}`,
                        `${tbl}.${f}`,
                        f
                    ];
                    for (const id of ids) {
                        const el = doc.getElementById(id) || doc.querySelector(`[name='${id}']`);
                        const v = readSelectOrText(el);
                        if (v) { stateReason = v; break; }
                    }
                    if (stateReason) break;

                    try {
                        if (win?.g_form) {
                            if (typeof win.g_form.getDisplayValue === 'function') {
                                const dv = String(win.g_form.getDisplayValue(f) || '').trim();
                                if (dv && dv !== '-- None --') { stateReason = dv; break; }
                            }
                            if (typeof win.g_form.getValue === 'function') {
                                const gv = String(win.g_form.getValue(f) || '').trim();
                                if (gv && gv !== '-- None --') { stateReason = gv; break; }
                            }
                        }
                    } catch {}
                }

                if (!stateReason) {
                    const reasonKeywords = ['state reason', 'pending reason', 'on hold reason', 'hold reason'];
                    const labels = Array.from(doc.querySelectorAll('label, .label-text'));
                    for (const kw of reasonKeywords) {
                        const matched = labels.find(l => {
                            const t = (l.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
                            return t === kw || t.endsWith(' ' + kw) || t.startsWith(kw + ' ');
                        });
                        if (!matched) continue;
                        const labelEl = matched.closest('label') || matched;
                        const forAttr = labelEl.getAttribute('for') || '';
                        if (forAttr) {
                            const target = doc.getElementById(forAttr);
                            const v = readSelectOrText(target);
                            if (v) { stateReason = v; break; }
                        }
                        const group = labelEl.closest('.form-group, tr');
                        if (group) {
                            const ctrl = group.querySelector('select, input[id^=""sys_display.""], input[type=""text""], textarea');
                            const v = readSelectOrText(ctrl);
                            if (v) { stateReason = v; break; }
                        }
                    }
                }

                // 5) อ่าน Short Description & Description
                const readTextField = (fieldNames) => {
                    for (const f of fieldNames) {
                        for (const id of [`${tbl}.${f}`, `sys_readonly.${tbl}.${f}`, f]) {
                            const el = doc.getElementById(id) || doc.querySelector(`[name='${id}']`);
                            if (el) {
                                const val = (el.value ?? el.textContent ?? '').trim();
                                if (val) return val;
                            }
                        }
                        try {
                            if (win?.g_form && typeof win.g_form.getValue === 'function') {
                                const gv = String(win.g_form.getValue(f) || '').trim();
                                if (gv) return gv;
                            }
                        } catch {}
                    }
                    return null;
                };

                const shortDescription = readTextField(['short_description', 'incident.short_description', 'request_item.short_description']);
                const description = readTextField(['description', 'incident.description', 'request_item.description']);

                return JSON.stringify({
                    HasWorkNotesToday: hasWorkNotesToday,
                    LatestWorkNoteTimestamp: latestWorkNoteTimestamp,
                    CurrentDueDate: currentDueDate || null,
                    StateReason: stateReason || null,
                    ShortDescription: shortDescription,
                    Description: description
                });
            }",
            args);

        return JsonSerializer.Deserialize<FridayWorkNotesInspection>(json)
            ?? new FridayWorkNotesInspection(false, null, null, null, null, null);
    }

    private async Task<(ILocator Input, TextFieldInspection Info)> PrepareAndInspectTextFieldAsync(
        IFrameLocator formFrame,
        string tableName,
        string fieldName)
    {
        var selector = ServiceNowLocators.GetCloseNotesFieldSelector(tableName, fieldName);
        var fieldLocator = formFrame.Locator(selector).First;

        if (await fieldLocator.CountAsync() == 0)
        {
            return (fieldLocator, new TextFieldInspection(false, false, "", false, false, null, null));
        }

        var json = await fieldLocator.EvaluateAsync<string>(
            @"(el, fName) => {
                const doc = el.ownerDocument;
                const win = doc.defaultView;
                let activatedTabName = null;

                const tabSection = el.closest('span.tabs2_section, div.tabs2_section');
                if (tabSection && el.offsetParent === null) {
                    const allSections = Array.from(doc.querySelectorAll('span.tabs2_section, div.tabs2_section'));
                    const idx = allSections.indexOf(tabSection);
                    if (idx >= 0) {
                        if (win?.g_tabs2Sections && typeof win.g_tabs2Sections.setActive === 'function') {
                            win.g_tabs2Sections.setActive(idx);
                        } else {
                            const tabHeaders = Array.from(doc.querySelectorAll('#tabs2_section .tab_header, #tabs2_section .tabs2_tab, #tabs2_section [role=""tab""]'));
                            if (tabHeaders[idx]) {
                                tabHeaders[idx].click();
                            }
                        }
                        const captions = Array.from(doc.querySelectorAll('#tabs2_section .tab_caption_text'));
                        activatedTabName = captions[idx]?.textContent?.trim() || `Tab#${idx + 1}`;
                    }
                }

                const collapsedContent = el.closest('.section-content');
                if (collapsedContent && win.getComputedStyle(collapsedContent).display === 'none') {
                    const sectionRoot = collapsedContent.closest('.section_header_content_no_scroll, .form_body, div[id^=""section.""]');
                    const toggleBtn = sectionRoot?.querySelector('button.section_toggle, .section_view');
                    if (toggleBtn) {
                        toggleBtn.click();
                    }
                }

                const isVisible = el.offsetParent !== null && win.getComputedStyle(el).visibility !== 'hidden';
                if (isVisible) {
                    el.scrollIntoView({ block: 'center' });
                }

                let hiddenParentDesc = null;
                if (!isVisible) {
                    let cur = el;
                    while (cur && cur !== doc.body) {
                        const style = win.getComputedStyle(cur);
                        if (style.display === 'none' || style.visibility === 'hidden') {
                            hiddenParentDesc = `${cur.tagName.toLowerCase()}${cur.id ? '#' + cur.id : ''}`;
                            break;
                        }
                        cur = cur.parentElement;
                    }
                }

                const hasGForm = Boolean(win?.g_form && typeof win.g_form.setValue === 'function');
                let currentVal = (el.value || '').trim();
                if (!currentVal && win?.g_form && typeof win.g_form.getValue === 'function') {
                    currentVal = String(win.g_form.getValue(fName) || '').trim();
                }

                return JSON.stringify({
                    Exists: true,
                    IsVisible: isVisible,
                    CurrentValue: currentVal,
                    IsReadOnlyAttr: Boolean(el.readOnly || el.disabled || el.getAttribute('readonly') === 'readonly'),
                    HasGForm: hasGForm,
                    ActivatedTabName: activatedTabName,
                    HiddenParentDesc: hiddenParentDesc
                });
            }",
            fieldName);

        var inspection = JsonSerializer.Deserialize<TextFieldInspection>(json)
            ?? throw new InvalidOperationException($"ไม่สามารถอ่านข้อมูลฟิลด์ {tableName}.{fieldName} ได้");

        if (!string.IsNullOrWhiteSpace(inspection.ActivatedTabName))
        {
            Console.WriteLine($"[STEP]   สลับเปิดแท็บ '{inspection.ActivatedTabName}' เพื่อเข้าถึงฟิลด์ {tableName}.{fieldName}");
        }

        return (fieldLocator, inspection);
    }

    private async Task ApplyTextFieldValueAsync(
        ILocator fieldLocator,
        TextFieldInspection inspection,
        string tableName,
        string fieldName,
        string ticketNumber,
        string newValue)
    {
        Console.WriteLine($"[STEP]   อัปเดตข้อความใน {tableName}.{fieldName} (ตัดคำนำหน้าออกก่อนบันทึก)");

        if (inspection.IsVisible && !inspection.IsReadOnlyAttr)
        {
            await fieldLocator.FillAsync(newValue, new LocatorFillOptions
            {
                Timeout = _settings.ActionTimeoutMs
            });
            await fieldLocator.DispatchEventAsync("change");
            await fieldLocator.BlurAsync();
            return;
        }

        if (inspection.HasGForm)
        {
            await fieldLocator.EvaluateAsync(
                @"(el, args) => {
                    el.ownerDocument.defaultView.g_form.setValue(args.field, args.val);
                }",
                new { field = fieldName, val = newValue });
            return;
        }

        throw new InvalidOperationException(
            $"ไม่สามารถแก้ไขช่อง {tableName}.{fieldName} ของเคส {ticketNumber} ได้เนื่องจากถูกล็อก Read-only หรือถูกซ่อนอยู่");
    }

    private static async Task<ResolvedUiActionButton> ResolveUiActionButtonAsync(
        IFrameLocator formFrame,
        IReadOnlyList<string> identifiers)
    {
        var json = await formFrame.Locator("body").EvaluateAsync<string>(
            @"(bodyEl, candidates) => {
                const doc = bodyEl.ownerDocument;
                const win = doc.defaultView;

                const buttons = Array.from(doc.querySelectorAll('button.form_action_button, button.action_context, .navbar_ui_actions button, button[id]'));
                const visibleButtons = buttons.filter(b =>
                    b.offsetParent !== null &&
                    !b.disabled &&
                    win.getComputedStyle(b).visibility !== 'hidden');

                const visibleLabels = [...new Set(
                    visibleButtons.map(b => {
                        const txt = (b.textContent || '').trim();
                        return b.id ? `${txt} (id=${b.id})` : txt;
                    }).filter(Boolean)
                )];

                // ล้างแอตทริบิวต์ชั่วคราวเดิมก่อนค้นหาใหม่
                for (const old of doc.querySelectorAll('[data-pw-close-action]')) {
                    old.removeAttribute('data-pw-close-action');
                }

                for (const candidate of candidates) {
                    const norm = candidate.trim().toLowerCase();
                    const found = visibleButtons.find(b => {
                        const idAttr = (b.id || '').trim().toLowerCase();
                        const nameAttr = (b.getAttribute('name') || '').trim().toLowerCase();
                        const gsftAction = (b.getAttribute('gsft_action_name') || '').trim().toLowerCase();
                        const textVal = (b.textContent || '').trim().toLowerCase();
                        return idAttr === norm || nameAttr === norm || gsftAction === norm || textVal === norm;
                    });

                    if (found) {
                        found.setAttribute('data-pw-close-action', 'true');
                        return JSON.stringify({
                            Found: true,
                            ButtonSelector: ""button[data-pw-close-action='true']"",
                            ButtonLabel: (found.textContent || '').trim(),
                            ButtonId: found.id || null,
                            VisibleButtons: visibleLabels
                        });
                    }
                }

                return JSON.stringify({
                    Found: false,
                    ButtonSelector: null,
                    ButtonLabel: null,
                    ButtonId: null,
                    VisibleButtons: visibleLabels
                });
            }",
            identifiers);

        return JsonSerializer.Deserialize<ResolvedUiActionButton>(json)
            ?? new ResolvedUiActionButton(false, null, null, null, []);
    }

    private async Task<IFrameLocator> NavigateToTicketFormAsync(IPage page, string targetUrl)
    {
        var navTimeout = _settings.NavigationTimeoutMs > 0
            ? _settings.NavigationTimeoutMs
            : Math.Max(_settings.ActionTimeoutMs, 60_000f);
        var maxAttempts = Math.Clamp(_settings.NavigationMaxRetries, 1, 5);

        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await page.GotoAsync(targetUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.Commit,
                    Timeout = navTimeout
                });

                if (await _authService.WaitIfLoginRequiredAsync(page))
                {
                    await page.GotoAsync(targetUrl, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.Commit,
                        Timeout = navTimeout
                    });
                }

                var iframeElement = page.Locator(ServiceNowLocators.MainFormIframeSelector);
                await iframeElement.WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = navTimeout
                });

                return page.FrameLocator(ServiceNowLocators.MainFormIframeSelector);
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientNavigationError(ex))
            {
                lastError = ex;
                Console.ForegroundColor = ConsoleColor.DarkYellow;
                Console.WriteLine(
                    $"[WARN]   โหลดหน้าเคสไม่ทันเวลา (ครั้งที่ {attempt}/{maxAttempts}): {ex.Message} -> ลองใหม่ใน 2 วินาที...");
                Console.ResetColor();
                await Task.Delay(2000);
            }
        }

        throw lastError ?? new TimeoutException($"ไม่สามารถเปิดหน้า {targetUrl} ได้ภายใน {navTimeout}ms");
    }

    private static bool IsTransientNavigationError(Exception ex)
    {
        if (ex is TimeoutException)
        {
            return true;
        }

        var msg = ex.Message ?? string.Empty;
        return msg.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("ERR_", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("Navigation", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IFrameLocator?> TryGetCurrentTicketFormFrameAsync(
        IPage page,
        string ticketNumber,
        string tableName)
    {
        try
        {
            var iframeElement = page.Locator(ServiceNowLocators.MainFormIframeSelector);
            await iframeElement.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = 3_000
            });

            var formFrame = page.FrameLocator(ServiceNowLocators.MainFormIframeSelector);
            var sysIdInput = formFrame.Locator(ServiceNowLocators.RecordSysIdInputSelector);
            await sysIdInput.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Attached,
                Timeout = 3_000
            });

            var sysId = await sysIdInput.GetAttributeAsync("value");
            if (string.IsNullOrWhiteSpace(sysId) || sysId == "-1")
            {
                return null;
            }

            var numberInput = formFrame.Locator(ServiceNowLocators.GetReadonlyNumberSelector(tableName)).First;
            if (await numberInput.CountAsync() == 0)
            {
                return null;
            }

            var loadedNumber = (await numberInput.InputValueAsync()).Trim();
            if (!loadedNumber.Equals(ticketNumber, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return formFrame;
        }
        catch
        {
            return null;
        }
    }

    private async Task<IFrameLocator> GetOrNavigateToTicketFormForVerifyAsync(
        IPage page,
        string targetUrl,
        string ticketNumber,
        string tableName)
    {
        var currentFrame = await TryGetCurrentTicketFormFrameAsync(page, ticketNumber, tableName);
        if (currentFrame is not null)
        {
            return currentFrame;
        }

        var navigatedFrame = await NavigateToTicketFormAsync(page, targetUrl);
        await VerifyTicketRecordLoadedAsync(navigatedFrame, ticketNumber, tableName);
        return navigatedFrame;
    }

    private async Task VerifyTicketRecordLoadedAsync(IFrameLocator formFrame, string ticketNumber, string tableName)
    {
        var sysIdInput = formFrame.Locator(ServiceNowLocators.RecordSysIdInputSelector);
        await sysIdInput.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Attached,
            Timeout = _settings.ActionTimeoutMs
        });

        var sysId = await sysIdInput.GetAttributeAsync("value");
        if (string.IsNullOrWhiteSpace(sysId) || sysId == "-1")
        {
            var errorBannerText = await TryReadErrorBannerTextAsync(formFrame);
            var detail = string.IsNullOrWhiteSpace(errorBannerText) ? "sys_id = -1 (Record not found)" : errorBannerText;
            throw new InvalidOperationException(
                $"ไม่พบเคสหมายเลข '{ticketNumber}' ในตาราง '{tableName}' ({detail})");
        }

        var numberInput = formFrame.Locator(ServiceNowLocators.GetReadonlyNumberSelector(tableName)).First;
        if (await numberInput.CountAsync() > 0)
        {
            var loadedNumber = (await numberInput.InputValueAsync()).Trim();
            if (!string.IsNullOrEmpty(loadedNumber) &&
                !loadedNumber.Equals(ticketNumber, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"เลขเคสที่โหลดขึ้นมา '{loadedNumber}' ไม่ตรงกับเคสที่ต้องการ '{ticketNumber}'");
            }
        }
    }

    private async Task<TicketNotificationContext?> TryExtractNotificationContextAsync(
        IFrameLocator formFrame,
        string tableName,
        string targetUrl,
        string ticketNumber)
    {
        try
        {
            var ackCfg = _settings.AutoStartAssignedTasks.AcknowledgmentEmail;
            var args = new
            {
                tableName,
                mainTaskFields = ackCfg.MainTaskFieldNames,
                raisedByFields = ackCfg.RaisedByFieldNames,
                raisedForFields = ackCfg.RaisedForFieldNames
            };

            var json = await formFrame.Locator("body").EvaluateAsync<string>(
                @"async (bodyEl, cfg) => {
                    const doc = bodyEl.ownerDocument;
                    const win = doc.defaultView;
                    const tbl = cfg.tableName;

                    const isEmail = (v) => typeof v === 'string' && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(v.trim());
                    const isSysId = (v) => typeof v === 'string' && /^[0-9a-f]{32}$/i.test(v.trim());

                    const readTextField = (fieldNames) => {
                        for (const rawName of fieldNames) {
                            const f = (rawName || '').trim();
                            if (!f) continue;

                            const candidates = [
                                `${tbl}.${f}`,
                                `sys_readonly.${tbl}.${f}`,
                                f
                            ];
                            for (const id of candidates) {
                                const el = doc.getElementById(id) || doc.querySelector(`[name='${id}']`);
                                if (el) {
                                    const val = (el.value ?? el.textContent ?? '').trim();
                                    if (val) return val;
                                }
                            }

                            try {
                                if (win?.g_form && typeof win.g_form.getValue === 'function') {
                                    const gVal = String(win.g_form.getValue(f) || '').trim();
                                    if (gVal) return gVal;
                                }
                            } catch {}
                        }
                        return null;
                    };

                    const extractPersonFromLabelElement = (targetDoc, labelEl) => {
                        if (!labelEl) return null;
                        const actualLabel = labelEl.tagName === 'LABEL'
                            ? labelEl
                            : (labelEl.querySelector?.('label') || labelEl.closest?.('label') || labelEl);
                        const forAttr = actualLabel.getAttribute?.('for') || '';
                        let displayName = '';
                        let rawVal = '';

                        if (forAttr) {
                            const target = targetDoc.getElementById(forAttr);
                            if (target) {
                                const v = (target.value ?? target.textContent ?? '').trim();
                                if (forAttr.startsWith('sys_display.')) {
                                    displayName = v;
                                    const hiddenId = forAttr.substring('sys_display.'.length);
                                    const hiddenEl = targetDoc.getElementById(hiddenId);
                                    if (hiddenEl && hiddenEl.value) rawVal = hiddenEl.value.trim();
                                } else if (forAttr.startsWith('sys_readonly.')) {
                                    displayName = v;
                                    const hiddenId = forAttr.substring('sys_readonly.'.length);
                                    const hiddenEl = targetDoc.getElementById(hiddenId);
                                    if (hiddenEl && hiddenEl.value) rawVal = hiddenEl.value.trim();
                                } else {
                                    rawVal = v;
                                    const dispEl = targetDoc.getElementById(`sys_display.${forAttr}`);
                                    if (dispEl && dispEl.value) displayName = dispEl.value.trim();
                                }
                            }
                        }

                        if (!displayName && !rawVal) {
                            const group = actualLabel.closest?.('.form-group, tr');
                            if (group) {
                                const dispInput = group.querySelector(""input[id^='sys_display.']"");
                                if (dispInput && dispInput.value) {
                                    displayName = dispInput.value.trim();
                                    const hiddenId = dispInput.id.substring('sys_display.'.length);
                                    const hiddenEl = targetDoc.getElementById(hiddenId);
                                    if (hiddenEl && hiddenEl.value) rawVal = hiddenEl.value.trim();
                                } else {
                                    const txtInput = group.querySelector(""input[type='text'], input:not([type='hidden'])"");
                                    if (txtInput && txtInput.value) displayName = txtInput.value.trim();
                                }
                            }
                        }

                        if (displayName || rawVal) {
                            return {
                                name: displayName || (isSysId(rawVal) ? null : rawVal),
                                sysId: isSysId(rawVal) ? rawVal : null,
                                email: isEmail(rawVal) ? rawVal : (isEmail(displayName) ? displayName : null)
                            };
                        }
                        return null;
                    };

                    const readPersonByFieldNames = (fieldNames, targetDoc = doc, targetTbl = tbl) => {
                        for (const rawName of fieldNames || []) {
                            const f = (rawName || '').trim();
                            if (!f) continue;

                            let displayName = '';
                            let rawVal = '';

                            const displayIds = [
                                `sys_display.${targetTbl}.${f}`,
                                `sys_display.${f}`,
                                `sys_readonly.${targetTbl}.${f}`,
                                `sys_readonly.${f}`,
                                `${targetTbl}.${f}_label`,
                                `${f}_label`
                            ];
                            for (const id of displayIds) {
                                const el = targetDoc.getElementById(id);
                                if (el) {
                                    const v = (el.value ?? el.textContent ?? '').trim();
                                    if (v) { displayName = v; break; }
                                }
                            }

                            if (!displayName && targetDoc === doc) {
                                try {
                                    if (win?.g_form && typeof win.g_form.getDisplayBox === 'function') {
                                        const box = win.g_form.getDisplayBox(f);
                                        if (box && box.value && box.value.trim()) {
                                            displayName = box.value.trim();
                                        }
                                    }
                                } catch {}
                            }

                            const valueIds = [
                                `${targetTbl}.${f}`,
                                `sys_original.${targetTbl}.${f}`,
                                `sys_original.${f}`,
                                f
                            ];
                            for (const id of valueIds) {
                                const el = targetDoc.getElementById(id) || targetDoc.querySelector(`[name='${id}']`);
                                if (el && typeof el.value === 'string' && el.value.trim()) {
                                    rawVal = el.value.trim();
                                    break;
                                }
                            }

                            if (!rawVal && targetDoc === doc) {
                                try {
                                    if (win?.g_form && typeof win.g_form.getValue === 'function') {
                                        const gVal = String(win.g_form.getValue(f) || '').trim();
                                        if (gVal) rawVal = gVal;
                                    }
                                } catch {}
                            }

                            if (displayName || rawVal) {
                                return {
                                    name: displayName || (isSysId(rawVal) ? null : rawVal),
                                    sysId: isSysId(rawVal) ? rawVal : null,
                                    email: isEmail(rawVal) ? rawVal : (isEmail(displayName) ? displayName : null)
                                };
                            }

                            // รองรับการอ่านจาก Label ID โดยตรง เช่น label.sc_req_item.request.requested_for
                            const labelIds = [`label.${targetTbl}.${f}`, `label.${f}`];
                            for (const labelId of labelIds) {
                                const labelEl = targetDoc.getElementById(labelId);
                                const fromLabel = extractPersonFromLabelElement(targetDoc, labelEl);
                                if (fromLabel) return fromLabel;
                            }
                        }
                        return null;
                    };

                    const readPersonByLabel = (labelKeywords, targetDoc = doc) => {
                        const labels = Array.from(targetDoc.querySelectorAll('label, .label-text'));
                        for (const keyword of labelKeywords) {
                            const kw = keyword.toLowerCase();
                            const matched = labels.find(l => {
                                const text = (l.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
                                return text === kw || text.endsWith(' ' + kw) || text.startsWith(kw + ' ');
                            });
                            if (!matched) continue;

                            const fromLabel = extractPersonFromLabelElement(targetDoc, matched);
                            if (fromLabel) return fromLabel;
                        }
                        return null;
                    };

                    const resolveUserEmail = async (person) => {
                        if (!person || person.email) return person;
                        const token = win?.g_ck || win?.parent?.g_ck || '';
                        const headers = { 'Accept': 'application/json' };
                        if (token) headers['X-UserToken'] = token;

                        try {
                            if (person.sysId) {
                                const res = await win.fetch(
                                    `/api/now/table/sys_user/${encodeURIComponent(person.sysId)}?sysparm_fields=name,email`,
                                    { headers, credentials: 'same-origin' });
                                if (res.ok) {
                                    const data = await res.json();
                                    const rec = data?.result;
                                    if (rec) {
                                        if (!person.name && rec.name) person.name = String(rec.name).trim();
                                        if (rec.email && isEmail(String(rec.email))) {
                                            person.email = String(rec.email).trim();
                                            return person;
                                        }
                                    }
                                }

                                const res2 = await win.fetch(
                                    `/sys_user.do?JSONv2&sysparm_query=sys_id=${encodeURIComponent(person.sysId)}`,
                                    { headers, credentials: 'same-origin' });
                                if (res2.ok) {
                                    const data2 = await res2.json();
                                    const rec2 = data2?.records?.[0];
                                    if (rec2) {
                                        if (!person.name && rec2.name) person.name = String(rec2.name).trim();
                                        if (rec2.email && isEmail(String(rec2.email))) {
                                            person.email = String(rec2.email).trim();
                                            return person;
                                        }
                                    }
                                }
                            } else if (person.name) {
                                const q = encodeURIComponent(`name=${person.name}`);
                                const res = await win.fetch(
                                    `/api/now/table/sys_user?sysparm_query=${q}&sysparm_fields=name,email&sysparm_limit=1`,
                                    { headers, credentials: 'same-origin' });
                                if (res.ok) {
                                    const data = await res.json();
                                    const rec = data?.result?.[0];
                                    if (rec?.email && isEmail(String(rec.email))) {
                                        person.email = String(rec.email).trim();
                                        return person;
                                    }
                                }
                            }
                        } catch {}

                        return person;
                    };

                    const resolveIncidentNumber = async () => {
                        const incFields = ['incident', 'parent'];
                        let incSysId = null;

                        for (const f of incFields) {
                            const dispIds = [
                                `sys_display.${tbl}.${f}`,
                                `sys_display.${f}`,
                                `sys_readonly.${tbl}.${f}`
                            ];
                            for (const id of dispIds) {
                                const el = doc.getElementById(id);
                                const v = (el?.value ?? el?.textContent ?? '').trim();
                                if (v && (f === 'incident' || /^INC\d+/i.test(v))) {
                                    return v;
                                }
                            }

                            try {
                                if (win?.g_form && typeof win.g_form.getDisplayBox === 'function') {
                                    const box = win.g_form.getDisplayBox(f);
                                    const v = (box?.value || '').trim();
                                    if (v && (f === 'incident' || /^INC\d+/i.test(v))) {
                                        return v;
                                    }
                                }
                            } catch {}

                            if (f === 'incident' && !incSysId) {
                                const valEl = doc.getElementById(`${tbl}.${f}`) || doc.getElementById(`sys_original.${tbl}.${f}`);
                                const raw = (valEl?.value || '').trim();
                                if (isSysId(raw)) incSysId = raw;
                                else if (raw && /^INC\d+/i.test(raw)) return raw;
                            }
                        }

                        // Fallback: หาจาก Label 'Incident' บนหน้าฟอร์ม
                        const labels = Array.from(doc.querySelectorAll('label, .label-text'));
                        const incLabel = labels.find(l => (l.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase() === 'incident');
                        if (incLabel) {
                            const group = (incLabel.closest('label') || incLabel).closest('.form-group, tr');
                            const disp = group?.querySelector(""input[id^='sys_display.'], input[type='text']"");
                            const v = (disp?.value || '').trim();
                            if (v) return v;
                        }

                        if (incSysId) {
                            const token = win?.g_ck || win?.parent?.g_ck || '';
                            const headers = { 'Accept': 'application/json' };
                            if (token) headers['X-UserToken'] = token;
                            try {
                                const res = await win.fetch(
                                    `/api/now/table/incident/${encodeURIComponent(incSysId)}?sysparm_fields=number`,
                                    { headers, credentials: 'same-origin' });
                                if (res.ok) {
                                    const data = await res.json();
                                    const num = data?.result?.number;
                                    if (num) return String(num).trim();
                                }
                            } catch {}
                        }

                        return null;
                    };

                    const readMainTaskCheckbox = (fieldNames) => {
                        const parseBool = (val) => {
                            if (typeof val === 'boolean') return val;
                            if (typeof val === 'string') {
                                const v = val.trim().toLowerCase();
                                if (v === 'true' || v === '1' || v === 'yes') return true;
                                if (v === 'false' || v === '0' || v === 'no') return false;
                            }
                            return null;
                        };

                        for (const rawName of fieldNames || []) {
                            const f = (rawName || '').trim();
                            if (!f) continue;

                            // ServiceNow checkbox DOM: ni.<table>.<field> (visible checkbox), <table>.<field> (hidden true/false)
                            const cbIds = [
                                `ni.${tbl}.${f}`,
                                `ni.${f}`,
                                `sys_readonly.ni.${tbl}.${f}`
                            ];
                            for (const id of cbIds) {
                                const cb = doc.getElementById(id);
                                if (cb && cb.type === 'checkbox') {
                                    return Boolean(cb.checked);
                                }
                            }

                            const valIds = [
                                `${tbl}.${f}`,
                                `sys_readonly.${tbl}.${f}`,
                                `sys_original.${tbl}.${f}`,
                                f
                            ];
                            for (const id of valIds) {
                                const el = doc.getElementById(id) || doc.querySelector(`[name='${id}']`);
                                if (!el) continue;
                                if (el.type === 'checkbox') return Boolean(el.checked);
                                const parsed = parseBool(el.value);
                                if (parsed !== null) return parsed;
                            }

                            try {
                                if (win?.g_form) {
                                    if (typeof win.g_form.getBooleanValue === 'function' && win.g_form.hasField?.(f)) {
                                        return Boolean(win.g_form.getBooleanValue(f));
                                    }
                                    if (typeof win.g_form.getValue === 'function') {
                                        const parsed = parseBool(String(win.g_form.getValue(f) || ''));
                                        if (parsed !== null) return parsed;
                                    }
                                }
                            } catch {}
                        }

                        // Fallback: ค้นหาจาก Label 'Main Task' บนหน้าฟอร์ม
                        const labels = Array.from(doc.querySelectorAll('label, .label-text'));
                        const matched = labels.find(l => {
                            const text = (l.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
                            return text === 'main task' || text.endsWith(' main task') || text.startsWith('main task ');
                        });
                        if (matched) {
                            const labelEl = matched.closest('label') || matched;
                            const forAttr = labelEl.getAttribute('for') || '';
                            if (forAttr) {
                                const target = doc.getElementById(forAttr);
                                if (target) {
                                    if (target.type === 'checkbox') return Boolean(target.checked);
                                    const parsed = parseBool(target.value);
                                    if (parsed !== null) return parsed;
                                }
                            }
                            const group = labelEl.closest('.form-group, tr');
                            if (group) {
                                const cb = group.querySelector(""input[type='checkbox']"");
                                if (cb) return Boolean(cb.checked);
                                const hidden = group.querySelector(""input[type='hidden']"");
                                if (hidden) {
                                    const parsed = parseBool(hidden.value);
                                    if (parsed !== null) return parsed;
                                }
                            }
                        }

                        return null;
                    };

                    const isMainTask = readMainTaskCheckbox(cfg.mainTaskFields);
                    const incidentNumber = await resolveIncidentNumber();
                    const shortDescription = readTextField([
                        'short_description',
                        'incident.short_description',
                        'request_item.short_description',
                        'parent.short_description'
                    ]);
                    const description = readTextField([
                        'description',
                        'incident.description',
                        'request_item.description',
                        'parent.description'
                    ]);

                    const resolveRequestedForFromRequestItem = async () => {
                        let ritmSysId = null;
                        let ritmNumber = null;

                        for (const id of [`${tbl}.request_item`, `sys_original.${tbl}.request_item`, 'request_item']) {
                            const el = doc.getElementById(id) || doc.querySelector(`[name='${id}']`);
                            const v = (el?.value || '').trim();
                            if (isSysId(v)) { ritmSysId = v; break; }
                        }
                        if (!ritmSysId) {
                            try {
                                if (win?.g_form && typeof win.g_form.getValue === 'function') {
                                    const gv = String(win.g_form.getValue('request_item') || '').trim();
                                    if (isSysId(gv)) ritmSysId = gv;
                                }
                            } catch {}
                        }

                        for (const id of [`sys_display.${tbl}.request_item`, `sys_readonly.${tbl}.request_item`, 'sys_display.request_item']) {
                            const el = doc.getElementById(id);
                            const v = (el?.value ?? el?.textContent ?? '').trim();
                            if (v) { ritmNumber = v; break; }
                        }
                        if (!ritmNumber) {
                            try {
                                if (win?.g_form && typeof win.g_form.getDisplayBox === 'function') {
                                    const box = win.g_form.getDisplayBox('request_item');
                                    const v = (box?.value || '').trim();
                                    if (v) ritmNumber = v;
                                }
                            } catch {}
                        }

                        if (!ritmSysId && !ritmNumber) return null;

                        const token = win?.g_ck || win?.parent?.g_ck || '';
                        const headers = { 'Accept': 'application/json' };
                        if (token) headers['X-UserToken'] = token;

                        const toPersonFromApiField = (fieldObj) => {
                            if (!fieldObj) return null;
                            if (typeof fieldObj === 'string') {
                                const s = fieldObj.trim();
                                if (!s) return null;
                                return {
                                    name: isSysId(s) ? null : s,
                                    sysId: isSysId(s) ? s : null,
                                    email: isEmail(s) ? s : null
                                };
                            }
                            const val = String(fieldObj.value || '').trim();
                            const disp = String(fieldObj.display_value || '').trim();
                            if (!val && !disp) return null;
                            return {
                                name: disp || (isSysId(val) ? null : val),
                                sysId: isSysId(val) ? val : null,
                                email: isEmail(val) ? val : (isEmail(disp) ? disp : null)
                            };
                        };

                        // 1) ServiceNow Table API (sc_req_item -> request.requested_for / requested_for / sc_request)
                        try {
                            const ritmUrl = ritmSysId
                                ? `/api/now/table/sc_req_item/${encodeURIComponent(ritmSysId)}?sysparm_fields=number,request,request.requested_for,requested_for,u_raised_for&sysparm_display_value=all`
                                : `/api/now/table/sc_req_item?sysparm_query=${encodeURIComponent(`number=${ritmNumber}`)}&sysparm_fields=sys_id,number,request,request.requested_for,requested_for,u_raised_for&sysparm_display_value=all&sysparm_limit=1`;
                            const res = await win.fetch(ritmUrl, { headers, credentials: 'same-origin' });
                            if (res.ok) {
                                const data = await res.json();
                                const rec = Array.isArray(data?.result) ? data.result[0] : data?.result;
                                if (rec) {
                                    const direct = toPersonFromApiField(rec['request.requested_for'])
                                        || toPersonFromApiField(rec.requested_for)
                                        || toPersonFromApiField(rec.u_raised_for);
                                    if (direct) return direct;

                                    const reqSysId = String(rec.request?.value || rec.request || '').trim();
                                    if (isSysId(reqSysId)) {
                                        const reqRes = await win.fetch(
                                            `/api/now/table/sc_request/${encodeURIComponent(reqSysId)}?sysparm_fields=requested_for&sysparm_display_value=all`,
                                            { headers, credentials: 'same-origin' });
                                        if (reqRes.ok) {
                                            const reqData = await reqRes.json();
                                            const reqPerson = toPersonFromApiField(reqData?.result?.requested_for);
                                            if (reqPerson) return reqPerson;
                                        }
                                    }
                                }
                            }
                        } catch {}

                        // 2) Fallback: JSONv2 (sc_req_item -> sc_request.requested_for)
                        try {
                            const q = ritmSysId ? `sys_id=${ritmSysId}` : `number=${ritmNumber}`;
                            const res2 = await win.fetch(
                                `/sc_req_item.do?JSONv2&sysparm_query=${encodeURIComponent(q)}`,
                                { headers, credentials: 'same-origin' });
                            if (res2.ok) {
                                const data2 = await res2.json();
                                const rec2 = data2?.records?.[0];
                                if (rec2) {
                                    const direct2 = toPersonFromApiField(rec2.requested_for)
                                        || toPersonFromApiField(rec2.u_raised_for);
                                    if (direct2) return direct2;

                                    const reqSysId = String(rec2.request || '').trim();
                                    if (isSysId(reqSysId)) {
                                        const reqRes2 = await win.fetch(
                                            `/sc_request.do?JSONv2&sysparm_query=${encodeURIComponent(`sys_id=${reqSysId}`)}`,
                                            { headers, credentials: 'same-origin' });
                                        if (reqRes2.ok) {
                                            const reqData2 = await reqRes2.json();
                                            const reqPerson2 = toPersonFromApiField(reqData2?.records?.[0]?.requested_for);
                                            if (reqPerson2) return reqPerson2;
                                        }
                                    }
                                }
                            }
                        } catch {}

                        // 3) Fallback: โหลด HTML ของหน้า sc_req_item แล้วอ่านจาก label.sc_req_item.request.requested_for โดยตรง
                        try {
                            const formUrl = ritmSysId
                                ? `/sc_req_item.do?sys_id=${encodeURIComponent(ritmSysId)}`
                                : `/sc_req_item.do?sysparm_query=${encodeURIComponent(`number=${ritmNumber}`)}`;
                            const htmlRes = await win.fetch(formUrl, { credentials: 'same-origin' });
                            if (htmlRes.ok) {
                                const htmlText = await htmlRes.text();
                                const parsedDoc = new DOMParser().parseFromString(htmlText, 'text/html');
                                const fromRitmForm =
                                    extractPersonFromLabelElement(parsedDoc, parsedDoc.getElementById('label.sc_req_item.request.requested_for'))
                                    || readPersonByFieldNames(
                                        ['request.requested_for', 'sc_req_item.request.requested_for', 'requested_for', 'u_raised_for'],
                                        parsedDoc,
                                        'sc_req_item')
                                    || readPersonByLabel(['requested for', 'raised for'], parsedDoc);
                                if (fromRitmForm) return fromRitmForm;
                            }
                        } catch {}

                        return null;
                    };

                    // ให้ความสำคัญกับ Label 'Raised By' / 'Raised For' บนหน้าฟอร์มก่อน เพื่อไม่ให้ไปดึง opened_by ของ Task มาผิด
                    let raisedBy = readPersonByLabel(['raised by'])
                        || readPersonByFieldNames(cfg.raisedByFields)
                        || readPersonByLabel(['opened by']);
                    let raisedFor = readPersonByLabel(['raised for'])
                        || readPersonByFieldNames(cfg.raisedForFields)
                        || readPersonByLabel(['requested for', 'caller']);
                    if (!raisedFor && tbl === 'sc_task') {
                        raisedFor = await resolveRequestedForFromRequestItem();
                    }
                    let assignedTo = readPersonByFieldNames(['assigned_to'])
                        || readPersonByLabel(['assigned to']);

                    raisedBy = await resolveUserEmail(raisedBy);
                    raisedFor = await resolveUserEmail(raisedFor);
                    assignedTo = await resolveUserEmail(assignedTo);

                    return JSON.stringify({
                        IsMainTask: isMainTask,
                        IncidentNumber: incidentNumber,
                        ShortDescription: shortDescription,
                        Description: description,
                        RaisedByName: raisedBy?.name || null,
                        RaisedByEmail: raisedBy?.email || null,
                        RaisedForName: raisedFor?.name || null,
                        RaisedForEmail: raisedFor?.email || null,
                        AssignedToName: assignedTo?.name || null,
                        AssignedToEmail: assignedTo?.email || null
                    });
                }",
                args);

            var parsed = JsonSerializer.Deserialize<TicketNotificationContext>(json);
            if (parsed is null)
            {
                return null;
            }

            var resolvedTicketUrl = !string.IsNullOrWhiteSpace(parsed.IncidentNumber)
                ? ServiceNowRouteHelper.BuildTicketDirectUrl(
                    _settings.ServiceNowBaseUrl,
                    "incident",
                    parsed.IncidentNumber.Trim())
                : targetUrl;

            var context = new TicketNotificationContext
            {
                IsMainTask = parsed.IsMainTask,
                IncidentNumber = parsed.IncidentNumber?.Trim(),
                ShortDescription = parsed.ShortDescription,
                Description = parsed.Description,
                RaisedByName = parsed.RaisedByName,
                RaisedByEmail = parsed.RaisedByEmail,
                RaisedForName = parsed.RaisedForName,
                RaisedForEmail = parsed.RaisedForEmail,
                AssignedToName = parsed.AssignedToName,
                AssignedToEmail = parsed.AssignedToEmail,
                TicketUrl = resolvedTicketUrl
            };

            var incInfo = string.IsNullOrWhiteSpace(context.IncidentNumber)
                ? ""
                : $" | Incident: {context.IncidentNumber}";
            var mainTaskInfo = context.IsMainTask switch
            {
                true => " | Main Task: ใช่",
                false => " | Main Task: ไม่ใช่",
                null => " | Main Task: ไม่พบฟิลด์"
            };

            Console.WriteLine(
                $"[DETAIL] ข้อมูลเคส {ticketNumber}{incInfo}{mainTaskInfo} | Raised By: {FormatPersonLog(context.RaisedByName, context.RaisedByEmail)} | Raised For: {FormatPersonLog(context.RaisedForName, context.RaisedForEmail)} | Assigned To: {FormatPersonLog(context.AssignedToName, context.AssignedToEmail)}");

            return context;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[WARN]   ไม่สามารถดึงข้อมูล Raised By / Raised For ของเคส {ticketNumber}: {ex.Message}");
            Console.ResetColor();
            return null;
        }
    }

    private static async Task<TicketNotificationContext?> TryExtractAssignedToContextAsync(
        IFrameLocator formFrame,
        string tableName,
        string? ticketUrl)
    {
        try
        {
            var json = await formFrame.Locator("body").EvaluateAsync<string>(
                @"async (bodyEl, tbl) => {
                    const doc = bodyEl.ownerDocument;
                    const win = doc.defaultView;
                    const isEmail = (v) => typeof v === 'string' && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(v.trim());
                    const isSysId = (v) => typeof v === 'string' && /^[0-9a-f]{32}$/i.test(v.trim());

                    let displayName = '';
                    let rawVal = '';

                    for (const id of [`sys_display.${tbl}.assigned_to`, 'sys_display.assigned_to', `sys_readonly.${tbl}.assigned_to`]) {
                        const el = doc.getElementById(id);
                        const v = (el?.value ?? el?.textContent ?? '').trim();
                        if (v) { displayName = v; break; }
                    }

                    for (const id of [`${tbl}.assigned_to`, `sys_original.${tbl}.assigned_to`, 'assigned_to']) {
                        const el = doc.getElementById(id) || doc.querySelector(`[name='${id}']`);
                        const v = (el?.value ?? '').trim();
                        if (v) { rawVal = v; break; }
                    }

                    if (!rawVal && win?.g_form && typeof win.g_form.getValue === 'function') {
                        try { rawVal = String(win.g_form.getValue('assigned_to') || '').trim(); } catch {}
                    }

                    let email = isEmail(rawVal) ? rawVal : (isEmail(displayName) ? displayName : null);
                    const sysId = isSysId(rawVal) ? rawVal : null;
                    let name = displayName || (isSysId(rawVal) ? null : rawVal) || null;

                    if (!email && (sysId || name)) {
                        const token = win?.g_ck || win?.parent?.g_ck || '';
                        const headers = { 'Accept': 'application/json' };
                        if (token) headers['X-UserToken'] = token;

                        try {
                            if (sysId) {
                                const res = await win.fetch(
                                    `/api/now/table/sys_user/${encodeURIComponent(sysId)}?sysparm_fields=name,email`,
                                    { headers, credentials: 'same-origin' });
                                if (res.ok) {
                                    const data = await res.json();
                                    const rec = data?.result;
                                    if (rec) {
                                        if (!name && rec.name) name = String(rec.name).trim();
                                        if (rec.email && isEmail(String(rec.email))) email = String(rec.email).trim();
                                    }
                                }
                            } else if (name) {
                                const q = encodeURIComponent(`name=${name}`);
                                const res = await win.fetch(
                                    `/api/now/table/sys_user?sysparm_query=${q}&sysparm_fields=name,email&sysparm_limit=1`,
                                    { headers, credentials: 'same-origin' });
                                if (res.ok) {
                                    const data = await res.json();
                                    const rec = data?.result?.[0];
                                    if (rec?.email && isEmail(String(rec.email))) email = String(rec.email).trim();
                                }
                            }
                        } catch {}
                    }

                    return JSON.stringify({
                        AssignedToName: name,
                        AssignedToEmail: email
                    });
                }",
                tableName);

            var parsed = JsonSerializer.Deserialize<TicketNotificationContext>(json);
            if (parsed is null || (string.IsNullOrWhiteSpace(parsed.AssignedToName) && string.IsNullOrWhiteSpace(parsed.AssignedToEmail)))
            {
                return null;
            }

            return new TicketNotificationContext
            {
                AssignedToName = parsed.AssignedToName,
                AssignedToEmail = parsed.AssignedToEmail,
                TicketUrl = ticketUrl
            };
        }
        catch
        {
            return null;
        }
    }

    private static async Task<TicketNotificationContext?> TryResolveLoggedInUserContextAsync(
        IPage page,
        string? ticketUrl)
    {
        try
        {
            var json = await page.EvaluateAsync<string>(
                @"async () => {
                    const isEmail = (v) => typeof v === 'string' && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(v.trim());
                    const headers = { 'Accept': 'application/json' };
                    if (window.g_ck) headers['X-UserToken'] = window.g_ck;

                    try {
                        const res = await fetch(
                            '/api/now/table/sys_user?sysparm_query=sys_id=javascript:gs.getUserID()&sysparm_fields=name,email&sysparm_limit=1',
                            { headers, credentials: 'same-origin' });
                        if (res.ok) {
                            const data = await res.json();
                            const rec = data?.result?.[0];
                            if (rec && rec.email && isEmail(String(rec.email))) {
                                return JSON.stringify({
                                    AssignedToName: rec.name ? String(rec.name).trim() : null,
                                    AssignedToEmail: String(rec.email).trim()
                                });
                            }
                        }
                    } catch {}

                    return '';
                }");

            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var parsed = JsonSerializer.Deserialize<TicketNotificationContext>(json);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.AssignedToEmail))
            {
                return null;
            }

            return new TicketNotificationContext
            {
                AssignedToName = parsed.AssignedToName,
                AssignedToEmail = parsed.AssignedToEmail,
                TicketUrl = ticketUrl
            };
        }
        catch
        {
            return null;
        }
    }

    private static string FormatPersonLog(string? name, string? email)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(email))
        {
            return "(ไม่พบข้อมูล)";
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            return name!.Trim();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return email.Trim();
        }

        return $"{name.Trim()} <{email.Trim()}>";
    }

    private static async Task<string?> ReadCurrentStateDisplayAsync(IFrameLocator formFrame, string tableName)
    {
        var body = formFrame.Locator("body");
        return await body.EvaluateAsync<string?>(
            @"(bodyEl, tbl) => {
                const doc = bodyEl.ownerDocument;
                const roInput = doc.getElementById(`sys_readonly.${tbl}.state`);
                if (roInput) {
                    if (roInput.tagName === 'SELECT') {
                        const opt = roInput.options[roInput.selectedIndex];
                        if (opt && opt.text) return opt.text.trim();
                    }
                    if (typeof roInput.value === 'string' && roInput.value.trim()) {
                        return roInput.value.trim();
                    }
                }
                const sel = doc.getElementById(`${tbl}.state`);
                if (sel && sel.tagName === 'SELECT') {
                    const opt = sel.options[sel.selectedIndex];
                    if (opt && opt.text) return opt.text.trim();
                }
                return null;
            }",
            tableName);
    }

    private async Task<(string PreviousDateValue, string NewDateValue)> FillTargetDateTimeOnFormAsync(
        IFrameLocator formFrame,
        string tableName,
        string dateFieldName,
        string ticketNumber,
        DateTime targetDateTime)
    {
        var (dateInput, inspection) = await PrepareAndInspectDateFieldAsync(formFrame, tableName, dateFieldName);

        var preferredSnFormat = inspection.IsDateOnlyField
            ? (inspection.UserDateFormat ?? "yyyy-MM-dd")
            : (inspection.UserDateTimeFormat ?? "yyyy-MM-dd HH:mm:ss");

        string formattedTarget;
        if (!string.IsNullOrWhiteSpace(inspection.CurrentValue) &&
            ServiceNowDateHelper.TryParseServiceNowDateTime(
                inspection.CurrentValue,
                preferredSnFormat,
                out _,
                out var matchedFormat))
        {
            formattedTarget = ServiceNowDateHelper.FormatForServiceNow(
                inspection.IsDateOnlyField ? targetDateTime.Date : targetDateTime,
                matchedFormat);
        }
        else
        {
            formattedTarget = ServiceNowDateHelper.FormatForServiceNow(
                inspection.IsDateOnlyField ? targetDateTime.Date : targetDateTime,
                preferredSnFormat);
        }

        await ApplyAndValidateDateFieldValueAsync(
            formFrame,
            dateInput,
            inspection,
            tableName,
            dateFieldName,
            ticketNumber,
            formattedTarget);

        return (inspection.CurrentValue, formattedTarget);
    }

    private async Task<(string PreviousDateValue, string NewDateValue, bool IsSkipped, string? SkipReason)> ExtendDateFieldOnFormAsync(
        IFrameLocator formFrame,
        string tableName,
        string dateFieldName,
        string ticketNumber,
        int extendByDays)
    {
        var (dateInput, inspection) = await PrepareAndInspectDateFieldAsync(formFrame, tableName, dateFieldName);

        if (string.IsNullOrWhiteSpace(inspection.CurrentValue))
        {
            throw new InvalidOperationException(
                $"ฟิลด์ '{tableName}.{dateFieldName}' ของเคส {ticketNumber} ไม่มีค่าวันที่เดิมอยู่บนฟอร์ม");
        }

        var preferredSnFormat = inspection.IsDateOnlyField
            ? inspection.UserDateFormat
            : inspection.UserDateTimeFormat;

        if (!ServiceNowDateHelper.TryParseServiceNowDateTime(
            inspection.CurrentValue,
            preferredSnFormat,
            out var currentDateValue,
            out var matchedDotNetFormat))
        {
            throw new InvalidOperationException(
                $"ไม่สามารถแปลรูปแบบวันที่เดิม '{inspection.CurrentValue}' ของฟิลด์ {tableName}.{dateFieldName}");
        }

        var now = DateTime.Now;
        var maxDueWindow = now.AddDays(_settings.AutoExtendDueSoon.DueWithinDays).AddHours(1);

        if (currentDateValue > maxDueWindow)
        {
            return (
                inspection.CurrentValue,
                inspection.CurrentValue,
                true,
                $"ค่า {dateFieldName} ปัจจุบัน ({inspection.CurrentValue}) อยู่ห่างเกิน {_settings.AutoExtendDueSoon.DueWithinDays} วันแล้ว");
        }

        var referenceNow = inspection.IsDateOnlyField ? now.Date : now;
        var newDateTime = ServiceNowDateHelper.CalculateExtendedDueDate(
            currentDateValue,
            extendByDays,
            referenceNow,
            _settings.AdditionalThaiHolidays);
        var formattedNewDate = ServiceNowDateHelper.FormatForServiceNow(newDateTime, matchedDotNetFormat);

        await ApplyAndValidateDateFieldValueAsync(
            formFrame,
            dateInput,
            inspection,
            tableName,
            dateFieldName,
            ticketNumber,
            formattedNewDate);

        return (inspection.CurrentValue, formattedNewDate, false, null);
    }

    private async Task<string> FillExplicitDateFieldAsync(
        IFrameLocator formFrame,
        string tableName,
        string dateFieldName,
        string ticketNumber,
        string explicitDateValue)
    {
        var (dateInput, inspection) = await PrepareAndInspectDateFieldAsync(formFrame, tableName, dateFieldName);
        var cleanNewValue = explicitDateValue.Trim();

        await ApplyAndValidateDateFieldValueAsync(
            formFrame,
            dateInput,
            inspection,
            tableName,
            dateFieldName,
            ticketNumber,
            cleanNewValue);

        return inspection.CurrentValue;
    }

    private async Task<(ILocator Input, DateFieldInspection Info)> PrepareAndInspectDateFieldAsync(
        IFrameLocator formFrame,
        string tableName,
        string dateFieldName)
    {
        var selector = ServiceNowLocators.GetDateFieldInputSelector(tableName, dateFieldName);
        var dateInput = formFrame.Locator(selector).First;

        await dateInput.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Attached,
            Timeout = _settings.ActionTimeoutMs
        });

        var json = await dateInput.EvaluateAsync<string>(
            @"(el, fieldName) => {
                const doc = el.ownerDocument;
                const win = doc.defaultView;
                let activatedTabName = null;

                const tabSection = el.closest('span.tabs2_section, div.tabs2_section');
                if (tabSection && el.offsetParent === null) {
                    const allSections = Array.from(doc.querySelectorAll('span.tabs2_section, div.tabs2_section'));
                    const idx = allSections.indexOf(tabSection);
                    if (idx >= 0) {
                        if (win?.g_tabs2Sections && typeof win.g_tabs2Sections.setActive === 'function') {
                            win.g_tabs2Sections.setActive(idx);
                        } else {
                            const tabHeaders = Array.from(doc.querySelectorAll('#tabs2_section .tab_header, #tabs2_section .tabs2_tab, #tabs2_section [role=""tab""]'));
                            if (tabHeaders[idx]) {
                                tabHeaders[idx].click();
                            }
                        }
                        const captions = Array.from(doc.querySelectorAll('#tabs2_section .tab_caption_text'));
                        activatedTabName = captions[idx]?.textContent?.trim() || `Tab#${idx + 1}`;
                    }
                }

                const collapsedContent = el.closest('.section-content');
                if (collapsedContent && win.getComputedStyle(collapsedContent).display === 'none') {
                    const sectionRoot = collapsedContent.closest('.section_header_content_no_scroll, .form_body, div[id^=""section.""]');
                    const toggleBtn = sectionRoot?.querySelector('button.section_toggle, .section_view');
                    if (toggleBtn) {
                        toggleBtn.click();
                    }
                }

                const isVisible = el.offsetParent !== null && win.getComputedStyle(el).visibility !== 'hidden';
                if (isVisible) {
                    el.scrollIntoView({ block: 'center' });
                }

                let hiddenParentDesc = null;
                if (!isVisible) {
                    let cur = el;
                    while (cur && cur !== doc.body) {
                        const style = win.getComputedStyle(cur);
                        if (style.display === 'none' || style.visibility === 'hidden') {
                            hiddenParentDesc = `${cur.tagName.toLowerCase()}${cur.id ? '#' + cur.id : ''}${cur.className ? '.' + String(cur.className).trim().replace(/\s+/g, '.') : ''}`;
                            break;
                        }
                        cur = cur.parentElement;
                    }
                }

                const currentVal = (el.value || '').trim();
                const dataType = (el.getAttribute('data-type') || '').toLowerCase();
                const isDateOnlyField =
                    dataType === 'glide_element_date' ||
                    (Boolean(currentVal) && !currentVal.includes(':'));

                const hasGForm = Boolean(win?.g_form && typeof win.g_form.setValue === 'function');
                const gFormDisabled = Boolean(
                    win?.g_form &&
                    typeof win.g_form.isDisabled === 'function' &&
                    win.g_form.isDisabled(fieldName));

                return JSON.stringify({
                    IsVisible: isVisible,
                    CurrentValue: currentVal,
                    IsReadOnlyAttr: Boolean(el.readOnly || el.disabled || el.getAttribute('readonly') === 'readonly'),
                    HasGForm: hasGForm,
                    GFormDisabled: gFormDisabled,
                    IsDateOnlyField: isDateOnlyField,
                    UserDateTimeFormat: win?.g_user_date_time_format || null,
                    UserDateFormat: win?.g_user_date_format || null,
                    ActivatedTabName: activatedTabName,
                    HiddenParentDesc: hiddenParentDesc
                });
            }",
            dateFieldName);

        var inspection = JsonSerializer.Deserialize<DateFieldInspection>(json)
            ?? throw new InvalidOperationException($"ไม่สามารถอ่านข้อมูลฟิลด์ {tableName}.{dateFieldName} ได้");

        if (!string.IsNullOrWhiteSpace(inspection.ActivatedTabName))
        {
            Console.WriteLine($"[STEP]   สลับเปิดแท็บ '{inspection.ActivatedTabName}' เพื่อเข้าถึงฟิลด์ {tableName}.{dateFieldName}");
        }

        return (dateInput, inspection);
    }

    private async Task ApplyAndValidateDateFieldValueAsync(
        IFrameLocator formFrame,
        ILocator dateInput,
        DateFieldInspection inspection,
        string tableName,
        string dateFieldName,
        string ticketNumber,
        string newDateValue)
    {
        if (inspection.IsReadOnlyAttr)
        {
            throw new InvalidOperationException(
                $"ฟิลด์ '{tableName}.{dateFieldName}' ของเคส {ticketNumber} ถูกล็อกเป็น Read-only บนหน้าฟอร์ม ไม่สามารถแก้ไขได้");
        }

        var oldDisplay = string.IsNullOrEmpty(inspection.CurrentValue) ? "(ว่าง)" : inspection.CurrentValue;
        Console.WriteLine($"[STEP]   ตั้งค่า {tableName}.{dateFieldName}: '{oldDisplay}' -> '{newDateValue}'");

        if (inspection.IsVisible)
        {
            await dateInput.FillAsync(newDateValue, new LocatorFillOptions
            {
                Timeout = _settings.ActionTimeoutMs
            });
            await dateInput.DispatchEventAsync("change");
            await dateInput.BlurAsync();
        }
        else if (inspection.HasGForm)
        {
            Console.WriteLine(
                $"[INFO]   ฟิลด์ {tableName}.{dateFieldName} ถูกซ่อนบน UI ({inspection.HiddenParentDesc ?? "UI Policy"}) -> อัปเดตผ่าน g_form.setValue('{dateFieldName}', ...)");

            var updatedViaGForm = await dateInput.EvaluateAsync<string>(
                @"(el, args) => {
                    const win = el.ownerDocument.defaultView;
                    win.g_form.setValue(args.field, args.val);
                    return (el.value || '').trim();
                }",
                new { field = dateFieldName, val = newDateValue });

            if (!string.Equals(updatedViaGForm, newDateValue, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"สั่ง g_form.setValue('{dateFieldName}', '{newDateValue}') แล้วแต่ค่าในฟิลด์ยังคงเป็น '{updatedViaGForm}'");
            }
        }
        else
        {
            throw new InvalidOperationException(
                $"ฟิลด์ {tableName}.{dateFieldName} ถูกซ่อนอยู่ ({inspection.HiddenParentDesc}) และไม่พบตัวแปร g_form บนหน้าฟอร์ม");
        }

        var fieldError = formFrame.Locator(".fieldmsg.notification-error").First;
        if (await fieldError.IsVisibleAsync())
        {
            var errText = (await fieldError.InnerTextAsync()).Trim();
            throw new InvalidOperationException(
                $"รูปแบบวันที่ใน {tableName}.{dateFieldName} ('{newDateValue}') ไม่ถูกต้องตามตั้งค่าผู้ใช้ใน ServiceNow: {errText}");
        }
    }

    private async Task<(ILocator? CustomSubmitButton, string? ButtonLabel)> ApplyStateOrResolveActionButtonAsync(
        IFrameLocator formFrame,
        string tableName,
        string ticketNumber,
        string? previousState,
        string targetState)
    {
        var candidateButtonTexts = new List<string> { targetState };
        foreach (var candidate in _settings.AutoStartAssignedTasks.StartWorkActionButtonTexts)
        {
            if (!candidateButtonTexts.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                candidateButtonTexts.Add(candidate);
            }
        }

        var planJson = await formFrame.Locator("body").EvaluateAsync<string>(
            @"(bodyEl, args) => {
                const { tbl, target, buttonCandidates } = args;
                const doc = bodyEl.ownerDocument;
                const win = doc.defaultView;
                const normalizedTarget = target.trim().toLowerCase();

                const selectEl = doc.getElementById(`${tbl}.state`);
                let matchedOptionValue = null;
                let availableOptions = [];
                let selectEditableAndVisible = false;

                if (selectEl && selectEl.tagName === 'SELECT') {
                    const opts = Array.from(selectEl.options);
                    availableOptions = opts.map(o => `${o.text.trim()} (value=${o.value})`).filter(Boolean);
                    const byLabel = opts.find(o =>
                        o.label.trim().toLowerCase() === normalizedTarget ||
                        o.text.trim().toLowerCase() === normalizedTarget);
                    const byVal = opts.find(o => o.value.trim().toLowerCase() === normalizedTarget);
                    matchedOptionValue = (byLabel || byVal)?.value ?? null;

                    const isVisible = selectEl.offsetParent !== null && win.getComputedStyle(selectEl).visibility !== 'hidden';
                    const isDisabled = selectEl.disabled || selectEl.getAttribute('readonly') === 'readonly';
                    selectEditableAndVisible = isVisible && !isDisabled;
                }

                if (selectEditableAndVisible && matchedOptionValue !== null) {
                    return JSON.stringify({
                        Mode: 'SelectDropdown',
                        MatchedOptionValue: matchedOptionValue,
                        ActionButtonSelector: null,
                        ActionButtonLabel: null,
                        AvailableOptions: availableOptions,
                        VisibleHeaderButtons: []
                    });
                }

                const buttons = Array.from(doc.querySelectorAll('button.form_action_button, button.action_context, .navbar_ui_actions button'));
                const visibleButtons = buttons.filter(b =>
                    b.offsetParent !== null &&
                    !b.disabled &&
                    win.getComputedStyle(b).visibility !== 'hidden');

                const visibleHeaderLabels = [...new Set(
                    visibleButtons.map(b => (b.textContent || '').trim()).filter(Boolean)
                )];

                for (const candidate of buttonCandidates) {
                    const normCandidate = candidate.trim().toLowerCase();
                    const foundBtn = visibleButtons.find(b => (b.textContent || '').trim().toLowerCase() === normCandidate);
                    if (foundBtn) {
                        let selector = null;
                        if (foundBtn.id) {
                            selector = `button[id='${foundBtn.id.replace(/'/g, ""\\'"")}']`;
                        } else {
                            foundBtn.setAttribute('data-pw-target-action', 'true');
                            selector = ""button[data-pw-target-action='true']"";
                        }
                        return JSON.stringify({
                            Mode: 'UiActionButton',
                            MatchedOptionValue: null,
                            ActionButtonSelector: selector,
                            ActionButtonLabel: (foundBtn.textContent || '').trim(),
                            AvailableOptions: availableOptions,
                            VisibleHeaderButtons: visibleHeaderLabels
                        });
                    }
                }

                if (matchedOptionValue !== null && win?.g_form && typeof win.g_form.setValue === 'function') {
                    return JSON.stringify({
                        Mode: 'GFormSetValue',
                        MatchedOptionValue: matchedOptionValue,
                        ActionButtonSelector: null,
                        ActionButtonLabel: null,
                        AvailableOptions: availableOptions,
                        VisibleHeaderButtons: visibleHeaderLabels
                    });
                }

                return JSON.stringify({
                    Mode: 'Unsupported',
                    MatchedOptionValue: null,
                    ActionButtonSelector: null,
                    ActionButtonLabel: null,
                    AvailableOptions: availableOptions,
                    VisibleHeaderButtons: visibleHeaderLabels
                });
            }",
            new
            {
                tbl = tableName,
                target = targetState,
                buttonCandidates = candidateButtonTexts
            });

        var plan = JsonSerializer.Deserialize<StateTransitionPlan>(planJson)
            ?? throw new InvalidOperationException($"ไม่สามารถตรวจสอบวิธีเปลี่ยน State ของเคส {ticketNumber} ได้");

        switch (plan.Mode)
        {
            case "SelectDropdown":
            {
                var stateDropdown = formFrame.Locator(ServiceNowLocators.GetStateDropdownSelector(tableName)).First;
                Console.WriteLine(
                    $"[STEP]   เปลี่ยน {tableName}.state: '{previousState ?? "-"}' -> '{targetState}' (value={plan.MatchedOptionValue})");
                await stateDropdown.SelectOptionAsync(
                    new SelectOptionValue { Value = plan.MatchedOptionValue! },
                    new LocatorSelectOptionOptions { Timeout = _settings.ActionTimeoutMs });
                return (null, null);
            }

            case "UiActionButton":
            {
                Console.WriteLine(
                    $"[STEP]   ฟิลด์ State เป็น Read-only -> ใช้ปุ่ม UI Action '{plan.ActionButtonLabel}' เพื่อเปลี่ยนสถานะเป็น '{targetState}'");
                var actionBtn = formFrame.Locator(plan.ActionButtonSelector!).First;
                return (actionBtn, plan.ActionButtonLabel);
            }

            case "GFormSetValue":
            {
                Console.WriteLine(
                    $"[STEP]   ตั้งค่า {tableName}.state: '{previousState ?? "-"}' -> '{targetState}' ผ่าน g_form.setValue('state', '{plan.MatchedOptionValue}')");
                await formFrame.Locator("body").EvaluateAsync(
                    @"(bodyEl, val) => {
                        bodyEl.ownerDocument.defaultView.g_form.setValue('state', val);
                    }",
                    plan.MatchedOptionValue!);
                return (null, null);
            }

            default:
                throw new InvalidOperationException(
                    $"ไม่สามารถเปลี่ยน State ของเคส {ticketNumber} เป็น '{targetState}' ได้ (ฟิลด์ State เป็น Read-only และไม่พบปุ่ม UI Action ที่ตรงกัน | ปุ่มที่พบบนหน้าฟอร์ม: [{string.Join(", ", plan.VisibleHeaderButtons)}])");
        }
    }

    private async Task VerifyAndEnsurePersistedAsync(
        IPage page,
        string targetUrl,
        string tableName,
        string dateFieldName,
        string ticketNumber,
        string? expectedState,
        string? expectedDateValue)
    {
        var formFrame = await GetOrNavigateToTicketFormForVerifyAsync(page, targetUrl, ticketNumber, tableName);

        if (!string.IsNullOrWhiteSpace(expectedState))
        {
            var actualState = await ReadCurrentStateDisplayAsync(formFrame, tableName);

            // หากค่าที่อ่านได้ยังไม่ตรงกับ expectedState อาจเกิดจากฟอร์มปัจจุบันยังเป็น DOM เดิมก่อน Server Commit
            // หรือยังโหลดซ้ำไม่เสร็จ -> บังคับโหลดหน้าเคสใหม่จากเซิร์ฟเวอร์เพื่อยืนยันค่าจริงอีกครั้ง (สูงสุด 2 รอบ)
            const int maxVerifyReloads = 2;
            for (var attempt = 1;
                 attempt <= maxVerifyReloads &&
                 !string.Equals(actualState?.Trim(), expectedState.Trim(), StringComparison.OrdinalIgnoreCase);
                 attempt++)
            {
                Console.WriteLine(
                    $"[VERIFY] ค่า {tableName}.state บนหน้าฟอร์มยังเป็น '{actualState ?? "(ว่าง)"}' -> โหลดหน้าเคส {ticketNumber} ใหม่จากเซิร์ฟเวอร์เพื่อยืนยันอีกครั้ง ({attempt}/{maxVerifyReloads})...");
                await Task.Delay(1500);
                formFrame = await NavigateToTicketFormAsync(page, targetUrl);
                await VerifyTicketRecordLoadedAsync(formFrame, ticketNumber, tableName);
                actualState = await ReadCurrentStateDisplayAsync(formFrame, tableName);
            }

            if (!string.Equals(actualState?.Trim(), expectedState.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"บันทึกแล้วแต่สถานะ {tableName}.state ในระบบยังเป็น '{actualState ?? "(ว่าง)"}' (ไม่เปลี่ยนเป็น '{expectedState}')");
            }
            Console.WriteLine($"[VERIFY] ยืนยันค่า {tableName}.state เปลี่ยนเป็น '{actualState}' เรียบร้อยแล้ว");
        }

        if (!string.IsNullOrWhiteSpace(expectedDateValue))
        {
            var dateInput = formFrame.Locator(ServiceNowLocators.GetDateFieldInputSelector(tableName, dateFieldName)).First;
            await dateInput.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Attached,
                Timeout = _settings.ActionTimeoutMs
            });

            var persistedValue = (await dateInput.InputValueAsync()).Trim();

            if (!string.Equals(persistedValue, expectedDateValue, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(
                    $"[INFO]   หลังเปลี่ยนสถานะ ค่า {tableName}.{dateFieldName} ยังเป็น '{persistedValue}' -> กำลังบันทึกค่า '{expectedDateValue}' ซ้ำด้วยปุ่ม Update...");

                var (reInput, reInspection) = await PrepareAndInspectDateFieldAsync(formFrame, tableName, dateFieldName);
                await ApplyAndValidateDateFieldValueAsync(
                    formFrame,
                    reInput,
                    reInspection,
                    tableName,
                    dateFieldName,
                    ticketNumber,
                    expectedDateValue);

                var updateBtn = formFrame.Locator(ServiceNowLocators.UpdateButtonSelector).First;
                await ClickActionButtonAndVerifySuccessAsync(page, formFrame, updateBtn, "Update", ticketNumber);

                formFrame = await GetOrNavigateToTicketFormForVerifyAsync(page, targetUrl, ticketNumber, tableName);
                dateInput = formFrame.Locator(ServiceNowLocators.GetDateFieldInputSelector(tableName, dateFieldName)).First;
                await dateInput.WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Attached,
                    Timeout = _settings.ActionTimeoutMs
                });
                persistedValue = (await dateInput.InputValueAsync()).Trim();

                if (!string.Equals(persistedValue, expectedDateValue, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"บันทึกฟอร์มแล้วแต่ค่า {tableName}.{dateFieldName} ในระบบยังเป็น '{persistedValue}' (ไม่เปลี่ยนเป็น '{expectedDateValue}')");
                }
            }

            Console.WriteLine($"[VERIFY] ยืนยันค่า {tableName}.{dateFieldName} ในระบบเป็น '{persistedValue}' เรียบร้อยแล้ว");
        }
    }

    private async Task FillWorkNotesAsync(IFrameLocator formFrame, string tableName, string workNotes)
    {
        var splitSelector = ServiceNowLocators.GetWorkNotesTextareaSelector(tableName);
        var anyJournalSelector = $"{splitSelector}, {ServiceNowLocators.CombinedJournalTextareaSelector}";

        var anyJournalLocator = formFrame.Locator(anyJournalSelector).First;
        await anyJournalLocator.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Attached,
            Timeout = _settings.ActionTimeoutMs
        });

        // หาก Work notes อยู่ในแท็บที่ถูกซ่อน (เช่น หลังสลับแท็บไปกรอก due_date) ให้สลับกลับมาเปิดแท็บนั้นก่อน
        var activatedTab = await anyJournalLocator.EvaluateAsync<string?>(
            @"(el) => {
                const doc = el.ownerDocument;
                const win = doc.defaultView;
                let activatedTabName = null;

                const tabSection = el.closest('span.tabs2_section, div.tabs2_section');
                if (tabSection && el.offsetParent === null) {
                    const allSections = Array.from(doc.querySelectorAll('span.tabs2_section, div.tabs2_section'));
                    const idx = allSections.indexOf(tabSection);
                    if (idx >= 0) {
                        if (win?.g_tabs2Sections && typeof win.g_tabs2Sections.setActive === 'function') {
                            win.g_tabs2Sections.setActive(idx);
                        } else {
                            const tabHeaders = Array.from(doc.querySelectorAll('#tabs2_section .tab_header, #tabs2_section .tabs2_tab, #tabs2_section [role=""tab""]'));
                            if (tabHeaders[idx]) {
                                tabHeaders[idx].click();
                            }
                        }
                        const captions = Array.from(doc.querySelectorAll('#tabs2_section .tab_caption_text'));
                        activatedTabName = captions[idx]?.textContent?.trim() || `Tab#${idx + 1}`;
                    }
                }

                const collapsedContent = el.closest('.section-content');
                if (collapsedContent && win.getComputedStyle(collapsedContent).display === 'none') {
                    const toggleBtn = collapsedContent.parentElement?.querySelector('.section_toggle, .section-toggle, button[aria-expanded=""false""]');
                    if (toggleBtn) toggleBtn.click();
                }

                return activatedTabName;
            }");

        if (!string.IsNullOrWhiteSpace(activatedTab))
        {
            Console.WriteLine($"[STEP]   สลับเปิดแท็บ '{activatedTab}' เพื่อเข้าถึงช่อง Work notes");
            await Task.Delay(300);
        }

        var splitWorkNotes = formFrame.Locator(splitSelector).First;
        if (await splitWorkNotes.IsVisibleAsync())
        {
            Console.WriteLine("[STEP]   กรอกข้อความลงช่อง Work notes");
            await splitWorkNotes.FillAsync(workNotes, new LocatorFillOptions
            {
                Timeout = _settings.ActionTimeoutMs
            });
            return;
        }

        var combinedTextarea = formFrame.Locator(ServiceNowLocators.CombinedJournalTextareaSelector).First;
        if (await combinedTextarea.IsVisibleAsync())
        {
            var workNotesCheckbox = formFrame.Locator(ServiceNowLocators.CombinedWorkNotesCheckboxSelector).First;
            if (await workNotesCheckbox.CountAsync() > 0 && !await workNotesCheckbox.IsCheckedAsync())
            {
                await workNotesCheckbox.CheckAsync(new LocatorCheckOptions
                {
                    Force = true,
                    Timeout = _settings.ActionTimeoutMs
                });
            }

            Console.WriteLine("[STEP]   กรอกข้อความลงช่อง Work notes (โหมด Combined Activity Stream)");
            await combinedTextarea.FillAsync(workNotes, new LocatorFillOptions
            {
                Timeout = _settings.ActionTimeoutMs
            });
            return;
        }

        // Fallback: หากช่อง Work notes ยังถูกซ่อนบน UI ให้ตั้งค่าผ่าน g_form.setValue('work_notes', ...)
        var setViaGForm = await anyJournalLocator.EvaluateAsync<bool>(
            @"(el, text) => {
                const win = el.ownerDocument.defaultView;
                if (win?.g_form && typeof win.g_form.setValue === 'function') {
                    win.g_form.setValue('work_notes', text);
                    return true;
                }
                el.value = text;
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
                return false;
            }",
            workNotes);

        Console.WriteLine(setViaGForm
            ? "[STEP]   ช่อง Work notes ถูกซ่อนบน UI -> อัปเดตผ่าน g_form.setValue('work_notes', ...)"
            : "[STEP]   กรอกข้อความลงช่อง Work notes ผ่าน DOM Event");
    }

    private async Task ClickActionButtonAndVerifySuccessAsync(
        IPage page,
        IFrameLocator formFrame,
        ILocator actionButton,
        string buttonLabel,
        string ticketNumber)
    {
        await actionButton.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = _settings.ActionTimeoutMs
        });

        var errorBanner = formFrame.Locator(ServiceNowLocators.FormErrorBannerSelector);

        // ฝัง Marker ลงใน window ของฟอร์มปัจจุบัน เพื่อแยกแยะการ Reload เอกสารจริงหลัง Submit
        // ออกจาก Same-Document Navigation (เช่น history.replaceState / hash change บน Next Experience)
        var submitMarker = Guid.NewGuid().ToString("N");
        var markerStamped = false;
        try
        {
            await formFrame.Locator("body").EvaluateAsync(
                @"(bodyEl, marker) => { bodyEl.ownerDocument.defaultView.__pwSubmitMarker = marker; }",
                submitMarker);
            markerStamped = true;
        }
        catch
        {
            // หากไม่สามารถฝัง Marker ได้ ให้ใช้พฤติกรรมรอ FrameNavigated ตามปกติ
        }

        var gsftFrame = page.Frames.FirstOrDefault(f =>
            string.Equals(f.Name, "gsft_main", StringComparison.OrdinalIgnoreCase));
        var frameNavigatedTcs = new TaskCompletionSource<IFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnFrameNavigated(object? sender, IFrame frame)
        {
            if (ReferenceEquals(frame, gsftFrame) ||
                string.Equals(frame.Name, "gsft_main", StringComparison.OrdinalIgnoreCase))
            {
                frameNavigatedTcs.TrySetResult(frame);
            }
        }

        // รองรับกรณีปุ่ม UI Action (เช่น Cancel Task) เด้ง Browser confirm("Are you sure...") ขึ้นมาถามยืนยัน
        async void OnDialog(object? sender, IDialog dialog)
        {
            try
            {
                Console.WriteLine($"[DIALOG] ตอบตกลง Popup ยืนยันอัตโนมัติ: '{dialog.Message}'");
                await dialog.AcceptAsync();
            }
            catch
            {
                // เพิกเฉยหาก Dialog ถูกปิดไปแล้ว
            }
        }

        page.FrameNavigated += OnFrameNavigated;
        page.Dialog += OnDialog;

        try
        {
            Console.WriteLine($"[STEP]   กดปุ่ม '{buttonLabel}' และรอผลการบันทึก...");
            await actionButton.ClickAsync(new LocatorClickOptions
            {
                Timeout = _settings.ActionTimeoutMs
            });

            var errorBannerVisibleTask = errorBanner.First.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = _settings.ActionTimeoutMs
            });
            _ = errorBannerVisibleTask.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);

            var deadline = DateTime.UtcNow.AddMilliseconds(_settings.ActionTimeoutMs);

            while (true)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException(
                        $"หมดเวลารอผลการบันทึกหลังกดปุ่ม '{buttonLabel}' สำหรับเคส {ticketNumber}");
                }

                var completedTask = await Task
                    .WhenAny(frameNavigatedTcs.Task, errorBannerVisibleTask)
                    .WaitAsync(remaining);

                if (completedTask == errorBannerVisibleTask && errorBannerVisibleTask.IsCompletedSuccessfully)
                {
                    var clientError = await TryReadErrorBannerTextAsync(formFrame);
                    throw new InvalidOperationException(
                        $"ไม่สามารถบันทึกเคส {ticketNumber} ได้เนื่องจากพบ Error: {clientError}");
                }

                var navigatedFrame = await frameNavigatedTcs.Task;
                await navigatedFrame.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new FrameWaitForLoadStateOptions
                {
                    Timeout = _settings.ActionTimeoutMs
                });
                await navigatedFrame.WaitForLoadStateAsync(LoadState.Load, new FrameWaitForLoadStateOptions
                {
                    Timeout = _settings.ActionTimeoutMs
                });

                // ตรวจสอบว่าเป็นการ Reload เอกสารใหม่จริงหรือไม่ (ถ้า Marker เดิมยังอยู่แสดงว่าเป็น Same-Document Navigation)
                var isStaleSameDocument = false;
                if (markerStamped)
                {
                    try
                    {
                        var currentMarker = await navigatedFrame.EvaluateAsync<string?>(
                            "() => window.__pwSubmitMarker || null");
                        isStaleSameDocument = string.Equals(currentMarker, submitMarker, StringComparison.Ordinal);
                    }
                    catch
                    {
                        // Execution context ถูกทำลายระหว่างกำลัง Reload จริง -> ถือว่ากำลังเปลี่ยนเอกสารแล้ว
                        isStaleSameDocument = false;
                    }
                }

                if (isStaleSameDocument)
                {
                    // รีเซ็ต TCS เพื่อรอการ Reload จริงจาก Server POST ต่อ
                    frameNavigatedTcs = new TaskCompletionSource<IFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

                    // ป้องกัน Race Condition หากเอกสารจริง Reload เสร็จในจังหวะก่อนรีเซ็ต TCS
                    var stillStale = false;
                    try
                    {
                        var markerAfterReset = await navigatedFrame.EvaluateAsync<string?>(
                            "() => window.__pwSubmitMarker || null");
                        stillStale = string.Equals(markerAfterReset, submitMarker, StringComparison.Ordinal);
                    }
                    catch
                    {
                        stillStale = false;
                    }

                    if (stillStale)
                    {
                        continue;
                    }

                    await navigatedFrame.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new FrameWaitForLoadStateOptions
                    {
                        Timeout = _settings.ActionTimeoutMs
                    });
                    await navigatedFrame.WaitForLoadStateAsync(LoadState.Load, new FrameWaitForLoadStateOptions
                    {
                        Timeout = _settings.ActionTimeoutMs
                    });
                }

                if (await errorBanner.First.IsVisibleAsync())
                {
                    var serverError = await TryReadErrorBannerTextAsync(formFrame);
                    throw new InvalidOperationException(
                        $"การบันทึกเคส {ticketNumber} ถูกปฏิเสธจากฝั่งเซิร์ฟเวอร์: {serverError}");
                }

                break;
            }
        }
        finally
        {
            page.FrameNavigated -= OnFrameNavigated;
            page.Dialog -= OnDialog;
        }
    }

    private static string BuildUpdatedFieldsSummary(
        TicketUpdateItem item,
        string dateFieldName,
        string? previousState,
        string? previousDateValue,
        string? appliedDateValue)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.TargetState))
        {
            parts.Add(string.IsNullOrWhiteSpace(previousState)
                ? $"State='{item.TargetState.Trim()}'"
                : $"State='{previousState}' -> '{item.TargetState.Trim()}'");
        }
        if (!string.IsNullOrWhiteSpace(appliedDateValue))
        {
            parts.Add(string.IsNullOrWhiteSpace(previousDateValue)
                ? $"{dateFieldName}='{appliedDateValue}'"
                : $"{dateFieldName}='{previousDateValue}' -> '{appliedDateValue}'");
        }
        if (!string.IsNullOrWhiteSpace(item.WorkNotes))
        {
            parts.Add("WorkNotes");
        }
        return string.Join(", ", parts);
    }

    private static async Task<string> TryReadErrorBannerTextAsync(IFrameLocator formFrame)
    {
        try
        {
            var banners = formFrame.Locator(ServiceNowLocators.FormErrorBannerSelector);
            var count = await banners.CountAsync();
            if (count == 0)
            {
                return string.Empty;
            }

            var messages = new List<string>();
            for (var i = 0; i < count; i++)
            {
                var item = banners.Nth(i);
                if (await item.IsVisibleAsync())
                {
                    var text = (await item.InnerTextAsync()).Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        messages.Add(text.ReplaceLineEndings(" "));
                    }
                }
            }

            return string.Join(" | ", messages);
        }
        catch
        {
            return "ตรวจพบแถบแจ้งเตือนข้อผิดพลาดบนหน้าฟอร์ม";
        }
    }

    private async Task<string?> CaptureErrorScreenshotAsync(IPage page, string ticketNumber)
    {
        try
        {
            var fullLogDir = Path.GetFullPath(_settings.LogDirectory);
            Directory.CreateDirectory(fullLogDir);

            var safeTicket = string.Concat(
                ticketNumber.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var fileName = $"error_{safeTicket}_{timestamp}.png";
            var fullPath = Path.Combine(fullLogDir, fileName);

            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = fullPath,
                FullPage = true
            });

            return fullPath;
        }
        catch (Exception screenshotEx)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"[WARN] ไม่สามารถบันทึก Screenshot ได้: {screenshotEx.Message}");
            Console.ResetColor();
            return null;
        }
    }
}
