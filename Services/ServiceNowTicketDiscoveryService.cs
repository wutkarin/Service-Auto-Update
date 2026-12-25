using System.Text.Json;
using Microsoft.Playwright;
using ServiceNowAutoUpdater.Helpers;
using ServiceNowAutoUpdater.Models;

namespace ServiceNowAutoUpdater.Services;

/// <summary>
/// บริการค้นหาและดึงรายการเคสจากหน้า List ของ ServiceNow
/// รองรับทั้ง:
/// - Job 1: เคสที่ State = Assigned
/// - Job 2: เคสที่ State = UAT และไม่มีการอัปเดตเกิน N วัน (sys_updated_on)
/// - Job 3: เคสที่ใกล้ครบกำหนดตามฟิลด์วันที่ของตารางนั้น (due_date / u_estimated_delivery)
/// </summary>
public sealed class ServiceNowTicketDiscoveryService
{
    private readonly AppSettings _settings;
    private readonly ServiceNowAuthService _authService;

    public ServiceNowTicketDiscoveryService(AppSettings settings, ServiceNowAuthService authService)
    {
        _settings = settings;
        _authService = authService;
    }

    public async Task<IReadOnlyList<DiscoveredTicketSummary>> DiscoverMyAssignedStateTicketsAsync(
        IPage page,
        string tableName,
        string dateFieldName,
        string sourceState)
    {
        var cleanTable = tableName.Trim();
        var cleanDateField = dateFieldName.Trim();
        var encodedQuery = ServiceNowRouteHelper.BuildMyActiveTasksEncodedQuery(_settings.AutoStartAssignedTasks);

        Console.WriteLine("-------------------------------------------------------------------------");
        Console.WriteLine($"[JOB 1 - DISCOVER] กำลังค้นหาเคส '{cleanTable}' ที่มีสถานะ '{sourceState}'");
        Console.WriteLine($"[FILTER]           Active = true | Assigned to = Me | State = '{sourceState}'");

        var allActiveRows = await FetchTicketsFromListQueryAsync(page, cleanTable, cleanDateField, encodedQuery);
        if (allActiveRows.Count == 0)
        {
            return [];
        }

        var hasStateColumnInList = allActiveRows.Any(r => !string.IsNullOrWhiteSpace(r.ListDisplayedState));
        if (hasStateColumnInList)
        {
            return allActiveRows
                .Where(r => string.Equals(
                    r.ListDisplayedState?.Trim(),
                    sourceState.Trim(),
                    StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        Console.WriteLine($"[INFO] ไม่พบคอลัมน์ State บนหน้าตาราง '{cleanTable}_list' ระบบจะตรวจสถานะบนหน้าฟอร์มรายเคสแทน");
        return allActiveRows;
    }

    /// <summary>
    /// ค้นหาเคสที่ Active = true, Assigned to = Me, ไม่มีการอัปเดตเกิน InactiveForDays วัน และมี State = "UAT"
    /// </summary>
    public async Task<IReadOnlyList<DiscoveredTicketSummary>> DiscoverMyStaleUatTasksAsync(IPage page)
    {
        var options = _settings.AutoCloseStaleUatTasks;
        var cleanTable = options.TableName.Trim();
        var encodedQuery = ServiceNowRouteHelper.BuildStaleTasksEncodedQuery(options);

        Console.WriteLine("-------------------------------------------------------------------------");
        Console.WriteLine($"[JOB 2 - DISCOVER] กำลังค้นหาเคส '{cleanTable}' สถานะ '{options.UatState}' ที่ไม่มีการอัปเดตเกิน {options.InactiveForDays} วัน");
        Console.WriteLine($"[FILTER]           Active = true | Assigned to = Me | Updated > {options.InactiveForDays} วันก่อน | State = '{options.UatState}'");

        var staleRows = await FetchTicketsFromListQueryAsync(page, cleanTable, "due_date", encodedQuery);
        if (staleRows.Count == 0)
        {
            return [];
        }

        var hasStateColumnInList = staleRows.Any(r => !string.IsNullOrWhiteSpace(r.ListDisplayedState));
        if (hasStateColumnInList)
        {
            return staleRows
                .Where(r => string.Equals(
                    r.ListDisplayedState?.Trim(),
                    options.UatState.Trim(),
                    StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        Console.WriteLine($"[INFO] ไม่พบคอลัมน์ State บนหน้าตาราง '{cleanTable}_list' ระบบจะตรวจสถานะ '{options.UatState}' บนหน้าฟอร์มรายเคสแทน");
        return staleRows;
    }

    public async Task<IReadOnlyList<DiscoveredTicketSummary>> DiscoverMyDueSoonTicketsAsync(
        IPage page,
        string tableName,
        string dateFieldName)
    {
        var options = _settings.AutoExtendDueSoon;
        var cleanTable = tableName.Trim();
        var cleanDateField = dateFieldName.Trim();
        var encodedQuery = ServiceNowRouteHelper.BuildDueSoonEncodedQuery(options, cleanDateField);

        Console.WriteLine("-------------------------------------------------------------------------");
        Console.WriteLine($"[JOB 3 - DISCOVER] กำลังค้นหาเคส '{cleanTable}' ที่ฟิลด์ '{cleanDateField}' ใกล้ครบกำหนด");
        Console.WriteLine(
            $"[FILTER]           Active = true | Assigned to = Me | {cleanDateField} ครบภายใน {options.DueWithinDays} วันข้างหน้า (รวมที่เลยกำหนดแล้ว: {(options.IncludeOverdue ? "ใช่" : "ไม่")})");

        return await FetchTicketsFromListQueryAsync(page, cleanTable, cleanDateField, encodedQuery);
    }

    /// <summary>
    /// ค้นหาเคสที่ Active = true, Assigned to = Me และมี State ตรงกับรายการสถานะที่กำหนด (เช่น Work In Progress หรือ Pending)
    /// สำหรับ Job 4 อัปเดต Work notes ประจำวันศุกร์
    /// </summary>
    public async Task<IReadOnlyList<DiscoveredTicketSummary>> DiscoverMyFridayWorkNotesTicketsAsync(
        IPage page,
        string tableName,
        string dateFieldName,
        IReadOnlyList<string> targetStates)
    {
        var cleanTable = tableName.Trim();
        var cleanDateField = dateFieldName.Trim();
        var encodedQuery = ServiceNowRouteHelper.BuildFridayWorkNotesEncodedQuery(_settings.AutoFridayWorkNotes);
        var stateLabel = string.Join(" / ", targetStates);

        Console.WriteLine("-------------------------------------------------------------------------");
        Console.WriteLine($"[JOB 4 - DISCOVER] กำลังค้นหาเคส '{cleanTable}' ที่มีสถานะ '{stateLabel}'");
        Console.WriteLine($"[FILTER]           Active = true | Assigned to = Me | State IN ({stateLabel})");

        var allActiveRows = await FetchTicketsFromListQueryAsync(page, cleanTable, cleanDateField, encodedQuery);
        if (allActiveRows.Count == 0)
        {
            return [];
        }

        var hasStateColumnInList = allActiveRows.Any(r => !string.IsNullOrWhiteSpace(r.ListDisplayedState));
        if (hasStateColumnInList)
        {
            return allActiveRows
                .Where(r => !string.IsNullOrWhiteSpace(r.ListDisplayedState) &&
                            targetStates.Any(s => string.Equals(
                                r.ListDisplayedState.Trim(),
                                s.Trim(),
                                StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        Console.WriteLine($"[INFO] ไม่พบคอลัมน์ State บนหน้าตาราง '{cleanTable}_list' ระบบจะตรวจสถานะบนหน้าฟอร์มรายเคสแทน");
        return allActiveRows;
    }

    private async Task<IReadOnlyList<DiscoveredTicketSummary>> FetchTicketsFromListQueryAsync(
        IPage page,
        string tableName,
        string dateFieldName,
        string encodedQuery)
    {
        var listUrl = ServiceNowRouteHelper.BuildTicketListUrl(_settings.ServiceNowBaseUrl, tableName, encodedQuery);
        Console.WriteLine($"[QUERY]            {encodedQuery}");

        await page.GotoAsync(listUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = _settings.ActionTimeoutMs
        });

        if (await _authService.WaitIfLoginRequiredAsync(page))
        {
            await page.GotoAsync(listUrl, new PageGotoOptions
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

        var formFrame = page.FrameLocator(ServiceNowLocators.MainFormIframeSelector);
        var listReadyLocator = formFrame.Locator(ServiceNowLocators.GetListContainerReadySelector(tableName)).First;
        await listReadyLocator.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = _settings.ActionTimeoutMs
        });

        var discovered = new List<DiscoveredTicketSummary>();
        var seenTickets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int maxPages = 20;

        for (var pageNumber = 1; pageNumber <= maxPages; pageNumber++)
        {
            var pageItems = await ExtractRowsFromCurrentListPageAsync(formFrame, tableName, dateFieldName);
            foreach (var item in pageItems)
            {
                if (seenTickets.Add(item.TicketNumber))
                {
                    discovered.Add(item);
                }
            }

            if (!await TryNavigateToNextListPageAsync(page, formFrame, tableName))
            {
                break;
            }
        }

        return discovered;
    }

    private async Task<List<DiscoveredTicketSummary>> ExtractRowsFromCurrentListPageAsync(
        IFrameLocator formFrame,
        string tableName,
        string dateFieldName)
    {
        var tableLocator = formFrame.Locator($"table[id='{tableName}_table'], table.data_list_table").First;
        if (await tableLocator.CountAsync() == 0)
        {
            return [];
        }

        var rowsJson = await tableLocator.EvaluateAsync<string>(
            @"(tableEl, targetDateField) => {
                if (tableEl.querySelector('.list2_no_records')) {
                    return '[]';
                }

                const headers = Array.from(tableEl.querySelectorAll('thead th'));
                const findColIndex = (fieldSuffix) => headers.findIndex(th => {
                    const nameAttr = (th.getAttribute('name') || '').toLowerCase();
                    const glideField = (th.getAttribute('glide_field') || '').toLowerCase();
                    return nameAttr === fieldSuffix || glideField.endsWith('.' + fieldSuffix);
                });

                const numberColIdx = findColIndex('number');
                const stateColIdx = findColIndex('state');
                const dateColIdx = findColIndex(targetDateField.toLowerCase());
                const updatedColIdx = findColIndex('sys_updated_on');
                const shortDescColIdx = findColIndex('short_description');

                const rows = Array.from(tableEl.querySelectorAll('tbody.list2_body tr.list_row, tbody tr.list_row'));
                const extracted = [];

                for (const tr of rows) {
                    const cells = Array.from(tr.children);
                    let numberText = '';

                    if (numberColIdx >= 0 && numberColIdx < cells.length) {
                        const link = cells[numberColIdx].querySelector('a.linked, a.formlink') || cells[numberColIdx];
                        numberText = (link.textContent || '').trim();
                    }

                    if (!numberText) {
                        const fallbackLink = Array.from(tr.querySelectorAll('a.linked, a.formlink'))
                            .map(a => (a.textContent || '').trim())
                            .find(txt => /^[A-Za-z]{2,10}\d{4,}$/.test(txt));
                        numberText = fallbackLink || '';
                    }

                    if (!numberText) {
                        continue;
                    }

                    const readCellText = (idx) => (idx >= 0 && idx < cells.length)
                        ? (cells[idx].textContent || '').trim() || null
                        : null;

                    extracted.push({
                        TicketNumber: numberText,
                        ListDisplayedState: readCellText(stateColIdx),
                        ListDisplayedDateValue: readCellText(dateColIdx),
                        ListDisplayedUpdatedOn: readCellText(updatedColIdx),
                        ShortDescription: readCellText(shortDescColIdx)
                    });
                }

                return JSON.stringify(extracted);
            }",
            dateFieldName);

        return JsonSerializer.Deserialize<List<DiscoveredTicketSummary>>(rowsJson) ?? [];
    }

    private async Task<bool> TryNavigateToNextListPageAsync(
        IPage page,
        IFrameLocator formFrame,
        string tableName)
    {
        var nextBtn = formFrame.Locator(ServiceNowLocators.ListNextPageButtonSelector).First;
        if (await nextBtn.CountAsync() == 0 || !await nextBtn.IsVisibleAsync())
        {
            return false;
        }

        var hasMorePages = await nextBtn.EvaluateAsync<bool>(
            @"(btn) => {
                if (btn.disabled || btn.getAttribute('disabled') !== null || btn.classList.contains('disabled')) {
                    return false;
                }
                const doc = btn.ownerDocument;
                const lastRowEl = doc.querySelector(""span[id$='_last_row']"");
                const totalRowsEl = doc.querySelector(""span[id$='_total_rows']"");
                if (lastRowEl && totalRowsEl) {
                    const last = parseInt((lastRowEl.textContent || '').replace(/,/g, ''), 10);
                    const total = parseInt((totalRowsEl.textContent || '').replace(/,/g, ''), 10);
                    if (!Number.isNaN(last) && !Number.isNaN(total)) {
                        return last < total;
                    }
                }
                return false;
            }");

        if (!hasMorePages)
        {
            return false;
        }

        var gsftFrame = page.Frames.FirstOrDefault(f =>
            string.Equals(f.Name, "gsft_main", StringComparison.OrdinalIgnoreCase));
        var navTcs = new TaskCompletionSource<IFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnFrameNavigated(object? sender, IFrame frame)
        {
            if (ReferenceEquals(frame, gsftFrame) ||
                string.Equals(frame.Name, "gsft_main", StringComparison.OrdinalIgnoreCase))
            {
                navTcs.TrySetResult(frame);
            }
        }

        page.FrameNavigated += OnFrameNavigated;
        try
        {
            await nextBtn.ClickAsync(new LocatorClickOptions { Timeout = _settings.ActionTimeoutMs });
            var navigatedFrame = await navTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(_settings.ActionTimeoutMs));
            await navigatedFrame.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new FrameWaitForLoadStateOptions
            {
                Timeout = _settings.ActionTimeoutMs
            });

            var listReadyLocator = formFrame.Locator(ServiceNowLocators.GetListContainerReadySelector(tableName)).First;
            await listReadyLocator.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = _settings.ActionTimeoutMs
            });

            return true;
        }
        finally
        {
            page.FrameNavigated -= OnFrameNavigated;
        }
    }
}
