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

    public ServiceNowTicketUpdater(AppSettings settings, ServiceNowAuthService authService)
    {
        _settings = settings;
        _authService = authService;
    }

    public async Task<TicketUpdateResult> UpdateTicketAsync(IPage page, TicketUpdateItem item)
    {
        var ticketNumber = item.TicketNumber.Trim();
        var tableName = "unknown";
        var dateFieldName = "due_date";
        string? previousState = null;
        string? previousDateValue = null;
        string? appliedDateValue = item.DueDate;

        try
        {
            if (!item.ProcessCloseNotesDirective &&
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

            var targetUrl = ServiceNowRouteHelper.BuildTicketDirectUrl(_settings.ServiceNowBaseUrl, tableName, ticketNumber);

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

            // ดึงข้อมูลรายละเอียดเคส (Short Description, Description, Raised By, Raised For และอีเมล) ก่อนกดบันทึก
            TicketNotificationContext? notificationContext = null;
            if (item.ExtractNotificationContext)
            {
                notificationContext = await TryExtractNotificationContextAsync(
                    formFrame,
                    tableName,
                    targetUrl,
                    ticketNumber);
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

            // 3) กรอก Work notes (ถ้ามี)
            if (!string.IsNullOrWhiteSpace(item.WorkNotes))
            {
                var resolvedNotes = item.WorkNotes
                    .Replace("{OldDueDate}", previousDateValue ?? "-", StringComparison.OrdinalIgnoreCase)
                    .Replace("{NewDueDate}", appliedDateValue ?? "-", StringComparison.OrdinalIgnoreCase);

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
                NotificationContext = notificationContext,
                IsSuccess = true
            };
        }
        catch (Exception ex)
        {
            var screenshotPath = await CaptureErrorScreenshotAsync(page, ticketNumber);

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

        // เปิดตรวจสอบหลังบันทึกว่าสถานะเปลี่ยนออกจาก "UAT" จริง
        var verifyFrame = await NavigateToTicketFormAsync(page, targetUrl);
        await VerifyTicketRecordLoadedAsync(verifyFrame, ticketNumber, tableName);
        var finalState = await ReadCurrentStateDisplayAsync(verifyFrame, tableName);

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
            IsSuccess = true
        };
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
        await page.GotoAsync(targetUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = _settings.ActionTimeoutMs
        });

        if (await _authService.WaitIfLoginRequiredAsync(page))
        {
            await page.GotoAsync(targetUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = _settings.ActionTimeoutMs
            });
        }

        var iframeElement = page.Locator(ServiceNowLocators.MainFormIframeSelector);
        await iframeElement.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = _settings.ActionTimeoutMs
        });

        return page.FrameLocator(ServiceNowLocators.MainFormIframeSelector);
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

                    const readPersonByFieldNames = (fieldNames) => {
                        for (const rawName of fieldNames || []) {
                            const f = (rawName || '').trim();
                            if (!f) continue;

                            let displayName = '';
                            let rawVal = '';

                            const displayIds = [
                                `sys_display.${tbl}.${f}`,
                                `sys_display.${f}`,
                                `sys_readonly.${tbl}.${f}`,
                                `${tbl}.${f}_label`
                            ];
                            for (const id of displayIds) {
                                const el = doc.getElementById(id);
                                if (el) {
                                    const v = (el.value ?? el.textContent ?? '').trim();
                                    if (v) { displayName = v; break; }
                                }
                            }

                            if (!displayName) {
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
                                `${tbl}.${f}`,
                                `sys_original.${tbl}.${f}`,
                                f
                            ];
                            for (const id of valueIds) {
                                const el = doc.getElementById(id) || doc.querySelector(`[name='${id}']`);
                                if (el && typeof el.value === 'string' && el.value.trim()) {
                                    rawVal = el.value.trim();
                                    break;
                                }
                            }

                            if (!rawVal) {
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
                        }
                        return null;
                    };

                    const readPersonByLabel = (labelKeywords) => {
                        const labels = Array.from(doc.querySelectorAll('label, .label-text'));
                        for (const keyword of labelKeywords) {
                            const kw = keyword.toLowerCase();
                            const matched = labels.find(l => {
                                const text = (l.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
                                return text === kw || text.endsWith(' ' + kw) || text.startsWith(kw + ' ');
                            });
                            if (!matched) continue;

                            const labelEl = matched.closest('label') || matched;
                            const forAttr = labelEl.getAttribute('for') || '';
                            let displayName = '';
                            let rawVal = '';

                            if (forAttr) {
                                const target = doc.getElementById(forAttr);
                                if (target) {
                                    const v = (target.value ?? target.textContent ?? '').trim();
                                    if (forAttr.startsWith('sys_display.')) {
                                        displayName = v;
                                        const hiddenId = forAttr.substring('sys_display.'.length);
                                        const hiddenEl = doc.getElementById(hiddenId);
                                        if (hiddenEl && hiddenEl.value) rawVal = hiddenEl.value.trim();
                                    } else if (forAttr.startsWith('sys_readonly.')) {
                                        displayName = v;
                                        const hiddenId = forAttr.substring('sys_readonly.'.length);
                                        const hiddenEl = doc.getElementById(hiddenId);
                                        if (hiddenEl && hiddenEl.value) rawVal = hiddenEl.value.trim();
                                    } else {
                                        rawVal = v;
                                        const dispEl = doc.getElementById(`sys_display.${forAttr}`);
                                        if (dispEl && dispEl.value) displayName = dispEl.value.trim();
                                    }
                                }
                            }

                            if (!displayName && !rawVal) {
                                const group = labelEl.closest('.form-group, tr');
                                if (group) {
                                    const dispInput = group.querySelector(""input[id^='sys_display.']"");
                                    if (dispInput && dispInput.value) {
                                        displayName = dispInput.value.trim();
                                        const hiddenId = dispInput.id.substring('sys_display.'.length);
                                        const hiddenEl = doc.getElementById(hiddenId);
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

                    // ให้ความสำคัญกับ Label 'Raised By' / 'Raised For' บนหน้าฟอร์มก่อน เพื่อไม่ให้ไปดึง opened_by ของ Task มาผิด
                    let raisedBy = readPersonByLabel(['raised by'])
                        || readPersonByFieldNames(cfg.raisedByFields)
                        || readPersonByLabel(['opened by']);
                    let raisedFor = readPersonByLabel(['raised for'])
                        || readPersonByFieldNames(cfg.raisedForFields)
                        || readPersonByLabel(['requested for', 'caller']);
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
        var newDateTime = ServiceNowDateHelper.CalculateExtendedDueDate(currentDateValue, extendByDays, referenceNow);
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
        var formFrame = await NavigateToTicketFormAsync(page, targetUrl);
        await VerifyTicketRecordLoadedAsync(formFrame, ticketNumber, tableName);

        if (!string.IsNullOrWhiteSpace(expectedState))
        {
            var actualState = await ReadCurrentStateDisplayAsync(formFrame, tableName);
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

                formFrame = await NavigateToTicketFormAsync(page, targetUrl);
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
            State = WaitForSelectorState.Visible,
            Timeout = _settings.ActionTimeoutMs
        });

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

        var workNotesCheckbox = formFrame.Locator(ServiceNowLocators.CombinedWorkNotesCheckboxSelector).First;
        if (await workNotesCheckbox.CountAsync() > 0 && !await workNotesCheckbox.IsCheckedAsync())
        {
            await workNotesCheckbox.CheckAsync(new LocatorCheckOptions
            {
                Force = true,
                Timeout = _settings.ActionTimeoutMs
            });
        }

        var combinedTextarea = formFrame.Locator(ServiceNowLocators.CombinedJournalTextareaSelector).First;
        Console.WriteLine("[STEP]   กรอกข้อความลงช่อง Work notes (โหมด Combined Activity Stream)");
        await combinedTextarea.FillAsync(workNotes, new LocatorFillOptions
        {
            Timeout = _settings.ActionTimeoutMs
        });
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

            var completedTask = await Task
                .WhenAny(frameNavigatedTcs.Task, errorBannerVisibleTask)
                .WaitAsync(TimeSpan.FromMilliseconds(_settings.ActionTimeoutMs));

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

            if (await errorBanner.First.IsVisibleAsync())
            {
                var serverError = await TryReadErrorBannerTextAsync(formFrame);
                throw new InvalidOperationException(
                    $"การบันทึกเคส {ticketNumber} ถูกปฏิเสธจากฝั่งเซิร์ฟเวอร์: {serverError}");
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
