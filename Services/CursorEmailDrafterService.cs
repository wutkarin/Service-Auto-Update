using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServiceNowAutoUpdater.Helpers;
using ServiceNowAutoUpdater.Models;

namespace ServiceNowAutoUpdater.Services;

public sealed class CursorEmailDraftResult
{
    public bool IsSuccess { get; init; }
    public bool UsedFallbackTemplate { get; init; }
    public string Subject { get; init; } = "";
    public string HtmlBody { get; init; } = "";
    public string? DraftFilePath { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class WorkNotesDraftRequest
{
    public required string TicketNumber { get; init; }
    public required string TableName { get; init; }
    public string? JobName { get; init; }
    public string? ShortDescription { get; init; }
    public string? Description { get; init; }
    public string? PreviousState { get; init; }
    public string? TargetState { get; init; }
    public string? DateFieldName { get; init; }
    public string? PreviousDueDate { get; init; }
    public string? NewDueDate { get; init; }
    public string? AppliedAction { get; init; }
    public string? CloseNotes { get; init; }
    public bool IsFridayWeeklyUpdate { get; init; }
    public string? StateReason { get; init; }
    public string? CurrentDueDate { get; init; }
    public string? AdditionalContextNote { get; init; }
    public string? TimesheetFileName { get; init; }
    public string? TimesheetSummary { get; init; }
}

/// <summary>
/// บริการเรียก AI เพื่อช่วย Draft Email ภาษาไทยสุภาพเป็นทางการ
/// สำหรับแจ้ง Raised By / Raised For ใน Job 1 (Assigned -> Work In Progress)
/// </summary>
public sealed class CursorEmailDrafterService
{
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly Job1AcknowledgmentEmailSettings _settings;
    private readonly string _logDirectory;
    private readonly IReadOnlyList<string> _additionalThaiHolidays;
    private bool _cursorCircuitBreakerTripped;
    private string? _cursorCircuitBreakerReason;
    private bool _openAiCircuitBreakerTripped;
    private string? _openAiCircuitBreakerReason;
    private string? _cachedOpenAiModel;

    private sealed class DraftJsonPayload
    {
        public string? Subject { get; set; }
        public string? Html { get; set; }
    }

    private sealed class WorkNotesJsonPayload
    {
        public string? Work_Notes { get; set; }
        public string? WorkNotes { get; set; }
    }

    public CursorEmailDrafterService(
        Job1AcknowledgmentEmailSettings settings,
        string logDirectory,
        IReadOnlyList<string>? additionalThaiHolidays = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logDirectory = string.IsNullOrWhiteSpace(logDirectory) ? "./logs" : logDirectory;
        _additionalThaiHolidays = additionalThaiHolidays ?? [];
    }

    public async Task<CursorEmailDraftResult> DraftAcknowledgmentEmailAsync(
        TicketUpdateResult ticketResult,
        string? discoveredShortDescription = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticketResult);

        var ctx = ticketResult.NotificationContext;
        var displayCaseNumber = ResolveDisplayCaseNumber(ticketResult);
        var shortDesc = !string.IsNullOrWhiteSpace(ctx?.ShortDescription)
            ? ctx.ShortDescription.Trim()
            : discoveredShortDescription?.Trim();
        var description = ctx?.Description?.Trim();

        var prompt = BuildPrompt(ticketResult, displayCaseNumber, shortDesc, description);

        string? cliError = null;
        try
        {
            var (success, providerLabel, rawOutput, errorDetail) = await InvokeConfiguredAiAsync(
                prompt,
                $"Draft Email แจ้งรับทราบเคส {displayCaseNumber} (Task: {ticketResult.TicketNumber})",
                cancellationToken);

            if (success && TryExtractDraftJson(rawOutput, out var parsed) &&
                !string.IsNullOrWhiteSpace(parsed.Subject) &&
                !string.IsNullOrWhiteSpace(parsed.Html))
            {
                var normalizedHtml = EnforceTahoma10PtHtml(parsed.Html.Trim());
                var draftPath = await TrySaveDraftCopyAsync(
                    displayCaseNumber,
                    parsed.Subject.Trim(),
                    normalizedHtml,
                    usedFallback: false,
                    cancellationToken);

                return new CursorEmailDraftResult
                {
                    IsSuccess = true,
                    UsedFallbackTemplate = false,
                    Subject = parsed.Subject.Trim(),
                    HtmlBody = normalizedHtml,
                    DraftFilePath = draftPath
                };
            }

            cliError = !string.IsNullOrWhiteSpace(errorDetail)
                ? errorDetail
                : $"{providerLabel} ไม่สามารถสร้าง JSON Draft Email ที่สมบูรณ์ได้: {Truncate(rawOutput.Trim(), 400)}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var timeoutSeconds = _settings.AiProvider?.Trim().Equals("CopilotCli", StringComparison.OrdinalIgnoreCase) == true
                ? _settings.CopilotTimeoutSeconds
                : _settings.CursorTimeoutSeconds;
            cliError = $"AI Provider ใช้เวลาเกินกำหนด (Timeout {Math.Clamp(timeoutSeconds, 15, 300)} วินาที)";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            cliError = $"ไม่สามารถเรียกใช้งาน AI Provider ได้: {ex.Message}";
        }

        if (_settings.FallbackToTemplateOnError)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[AI] {cliError}");
            Console.WriteLine($"[AI] ใช้เทมเพลตอีเมลภาษาไทยมาตรฐานแทนสำหรับเคส {displayCaseNumber}");
            Console.ResetColor();

            var (fallbackSubject, fallbackHtml) = BuildFallbackTemplate(ticketResult, displayCaseNumber, shortDesc, description);
            var draftPath = await TrySaveDraftCopyAsync(
                displayCaseNumber,
                fallbackSubject,
                fallbackHtml,
                usedFallback: true,
                cancellationToken);

            return new CursorEmailDraftResult
            {
                IsSuccess = true,
                UsedFallbackTemplate = true,
                Subject = fallbackSubject,
                HtmlBody = fallbackHtml,
                DraftFilePath = draftPath,
                ErrorMessage = cliError
            };
        }

        return new CursorEmailDraftResult
        {
            IsSuccess = false,
            ErrorMessage = cliError
        };
    }

    /// <summary>
    /// ให้ AI ช่วยคิดข้อความ Work notes ภาษาไทยที่กระชับ ชัดเจน เหมาะสำหรับบันทึกลง Task ใน ServiceNow
    /// </summary>
    public async Task<string> DraftWorkNotesAsync(
        WorkNotesDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var prompt = BuildWorkNotesPrompt(request);
        try
        {
            var (success, providerLabel, rawOutput, errorDetail) = await InvokeConfiguredAiAsync(
                prompt,
                $"คิด Work notes สำหรับเคส {request.TicketNumber}",
                cancellationToken);

            if (success && TryExtractWorkNotesText(rawOutput, out var noteText) &&
                !string.IsNullOrWhiteSpace(noteText))
            {
                if (!IsFridayRanking(request) || !ContainsCompletionEstimate(noteText))
                {
                    Console.WriteLine($"[AI]     สร้าง Work notes สำหรับเคส {request.TicketNumber} ({providerLabel}) สำเร็จ: {Truncate(noteText, 140)}");
                    return noteText.Trim();
                }

                errorDetail = "State reason เป็น Ranking แต่ข้อความมีกำหนดแล้วเสร็จ";
            }

            var detail = !string.IsNullOrWhiteSpace(errorDetail)
                ? errorDetail
                : Truncate(rawOutput.Trim(), 250);

            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[AI]     ไม่สามารถสร้าง Work notes จาก {providerLabel} ได้ ({detail}) -> ใช้ข้อความมาตรฐานแทน");
            Console.ResetColor();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[AI]     AI Provider ใช้เวลาเกินกำหนดขณะคิด Work notes สำหรับ {request.TicketNumber} -> ใช้ข้อความมาตรฐานแทน");
            Console.ResetColor();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[AI]     เรียก AI Provider เพื่อคิด Work notes ไม่สำเร็จ: {ex.Message} -> ใช้ข้อความมาตรฐานแทน");
            Console.ResetColor();
        }

        return BuildFallbackWorkNotes(request);
    }

    private async Task<(bool Success, string ProviderLabel, string Output, string? ErrorDetail)> InvokeConfiguredAiAsync(
        string prompt,
        string taskDescription,
        CancellationToken cancellationToken)
    {
        var provider = (_settings.AiProvider ?? "CursorCli").Trim();

        if (provider.Equals("OpenAiApi", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            return await TryInvokeOpenAiApiAsync(prompt, taskDescription, cancellationToken);
        }

        if (provider.Equals("CopilotCli", StringComparison.OrdinalIgnoreCase))
        {
            return await TryInvokeCopilotCliAsync(prompt, taskDescription, cancellationToken);
        }

        if (provider.Equals("CursorCliWithOpenAiFallback", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            var cursorResult = await TryInvokeCursorCliAsync(prompt, taskDescription, cancellationToken);
            if (cursorResult.Success)
            {
                return cursorResult;
            }

            if (IsOpenAiConfigured())
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine($"[AI]     Cursor CLI ไม่พร้อมใช้งาน ({cursorResult.ErrorDetail}) -> สลับไปใช้ OpenAI API แทน...");
                Console.ResetColor();
                return await TryInvokeOpenAiApiAsync(prompt, taskDescription, cancellationToken);
            }

            return cursorResult;
        }

        return await TryInvokeCursorCliAsync(prompt, taskDescription, cancellationToken);
    }

    private bool IsOpenAiConfigured() =>
        !string.IsNullOrWhiteSpace(_settings.OpenAiBaseUrl) &&
        !string.IsNullOrWhiteSpace(_settings.OpenAiApiKey);

    private async Task<(bool Success, string ProviderLabel, string Output, string? ErrorDetail)> TryInvokeCopilotCliAsync(
        string prompt,
        string taskDescription,
        CancellationToken cancellationToken)
    {
        const string label = "Copilot CLI";
        var executablePath = ResolveCliExecutable(_settings.CopilotCliPath, "copilot");
        Console.WriteLine($"[COPILOT] กำลังให้ Copilot CLI ช่วย{taskDescription}...");

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--silent");
        startInfo.ArgumentList.Add("--no-custom-instructions");
        startInfo.ArgumentList.Add("--disable-builtin-mcps");
        startInfo.ArgumentList.Add("--no-ask-user");
        startInfo.ArgumentList.Add("--available-tools=none");
        if (!string.IsNullOrWhiteSpace(_settings.CopilotModel))
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(_settings.CopilotModel.Trim());
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"ไม่สามารถเริ่มโปรเซส '{executablePath}' ได้");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.CopilotTimeoutSeconds, 15, 300)));
        var stdOutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.StandardInput.WriteAsync(prompt.AsMemory(), timeoutCts.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeoutCts.Token);
            var stdOut = await stdOutTask;
            var stdErr = await stdErrTask;
            if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdOut))
            {
                return (true, label, stdOut, null);
            }

            var detail = !string.IsNullOrWhiteSpace(stdErr)
                ? stdErr.Trim()
                : string.IsNullOrWhiteSpace(stdOut)
                    ? "(ไม่มีผลลัพธ์จาก Copilot CLI)"
                    : Truncate(stdOut.Trim(), 300);
            return (false, label, stdOut, $"Copilot CLI (exit code {process.ExitCode}): {detail}");
        }
        catch
        {
            TryKillProcess(process);
            throw;
        }
    }

    private async Task<(bool Success, string ProviderLabel, string Output, string? ErrorDetail)> TryInvokeCursorCliAsync(
        string prompt,
        string taskDescription,
        CancellationToken cancellationToken)
    {
        const string label = "Cursor CLI";
        if (_cursorCircuitBreakerTripped)
        {
            return (false, label, "", $"Circuit Breaker ทำงานเนื่องจากชน Usage/Rate Limit ก่อนหน้านี้ ({_cursorCircuitBreakerReason})");
        }

        var executablePath = ResolveCliExecutable(_settings.CursorCliPath, "agent");
        Console.WriteLine($"[CURSOR] กำลังให้ Cursor CLI ช่วย{taskDescription}...");

        var (exitCode, stdOut, stdErr) = await RunCursorCliAsync(executablePath, prompt, cancellationToken);
        if (exitCode == 0 && !string.IsNullOrWhiteSpace(stdOut))
        {
            return (true, label, stdOut, null);
        }

        var detail = !string.IsNullOrWhiteSpace(stdErr)
            ? stdErr.Trim()
            : string.IsNullOrWhiteSpace(stdOut)
                ? "(ไม่มีผลลัพธ์จาก Cursor CLI)"
                : Truncate(stdOut.Trim(), 300);

        if (IsUsageOrRateLimitError(stdErr) || IsUsageOrRateLimitError(stdOut))
        {
            TripCursorCircuitBreaker(detail);
        }

        return (false, label, stdOut, $"Cursor CLI (exit code {exitCode}): {detail}");
    }

    private async Task<(bool Success, string ProviderLabel, string Output, string? ErrorDetail)> TryInvokeOpenAiApiAsync(
        string prompt,
        string taskDescription,
        CancellationToken cancellationToken)
    {
        const string label = "OpenAI API";
        if (!IsOpenAiConfigured())
        {
            return (false, label, "", "ยังไม่ได้ตั้งค่า OpenAiBaseUrl หรือ OpenAiApiKey ใน appsettings.json");
        }

        if (_openAiCircuitBreakerTripped)
        {
            return (false, label, "", $"Circuit Breaker ทำงานเนื่องจาก OpenAI API ชน Limit ก่อนหน้านี้ ({_openAiCircuitBreakerReason})");
        }

        var baseUrl = _settings.OpenAiBaseUrl!.Trim().TrimEnd('/');
        var apiKey = _settings.OpenAiApiKey!.Trim();
        var model = await ResolveOpenAiModelAsync(baseUrl, apiKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(model))
        {
            return (false, label, "", $"ไม่สามารถระบุชื่อโมเดลได้ (OpenAiModel ว่างและเรียก {baseUrl}/models ไม่สำเร็จ)");
        }

        Console.WriteLine($"[OPENAI] กำลังเรียก {baseUrl}/chat/completions (model={model}) เพื่อช่วย{taskDescription}...");

        var timeoutSeconds = Math.Clamp(_settings.CursorTimeoutSeconds, 15, 300);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var payload = new
        {
            model,
            messages = new[]
            {
                new { role = "user", content = prompt }
            },
            temperature = 0.4
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new StringContent(
            JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json");

        using var res = await SharedHttpClient.SendAsync(req, timeoutCts.Token);
        var body = await res.Content.ReadAsStringAsync(timeoutCts.Token);

        if (!res.IsSuccessStatusCode)
        {
            var errDetail = $"HTTP {(int)res.StatusCode}: {Truncate(body.Trim(), 300)}";
            if ((int)res.StatusCode == 429 || IsUsageOrRateLimitError(body))
            {
                TripOpenAiCircuitBreaker(errDetail);
            }
            return (false, label, "", errDetail);
        }

        var content = TryExtractOpenAiChoiceContent(body);
        if (string.IsNullOrWhiteSpace(content))
        {
            return (false, label, "", $"ไม่พบข้อความตอบกลับจาก OpenAI API: {Truncate(body.Trim(), 300)}");
        }

        return (true, $"{label}/{model}", content, null);
    }

    private async Task<string?> ResolveOpenAiModelAsync(string baseUrl, string apiKey, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_settings.OpenAiModel))
        {
            return _settings.OpenAiModel.Trim();
        }

        if (!string.IsNullOrWhiteSpace(_cachedOpenAiModel))
        {
            return _cachedOpenAiModel;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var res = await SharedHttpClient.SendAsync(req, timeoutCts.Token);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await res.Content.ReadAsStringAsync(timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var dataEl) &&
                dataEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataEl.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        var id = idEl.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            _cachedOpenAiModel = id;
                            Console.WriteLine($"[OPENAI] เลือกโมเดลเริ่มต้นอัตโนมัติจาก /models: {_cachedOpenAiModel}");
                            return _cachedOpenAiModel;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"[OPENAI] ไม่สามารถดึงรายชื่อโมเดลจาก {baseUrl}/models ได้: {ex.Message}");
            Console.ResetColor();
        }

        return null;
    }

    private static string? TryExtractOpenAiChoiceContent(string responseJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return null;
            }

            var first = choices[0];
            if (!first.TryGetProperty("message", out var msg) ||
                !msg.TryGetProperty("content", out var contentEl))
            {
                return null;
            }

            if (contentEl.ValueKind == JsonValueKind.String)
            {
                return contentEl.GetString()?.Trim();
            }

            if (contentEl.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in contentEl.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(textEl.GetString());
                    }
                }
                return sb.ToString().Trim();
            }
        }
        catch
        {
            // ignore parse errors
        }

        return null;
    }

    private void TripCursorCircuitBreaker(string reason)
    {
        if (_cursorCircuitBreakerTripped)
        {
            return;
        }

        _cursorCircuitBreakerTripped = true;
        _cursorCircuitBreakerReason = Truncate(reason, 200);
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(
            "[CURSOR] ตรวจพบ Usage/Rate Limit -> เปิด Circuit Breaker หยุดเรียก Cursor CLI ตลอดรอบการทำงานนี้");
        Console.ResetColor();
    }

    private void TripOpenAiCircuitBreaker(string reason)
    {
        if (_openAiCircuitBreakerTripped)
        {
            return;
        }

        _openAiCircuitBreakerTripped = true;
        _openAiCircuitBreakerReason = Truncate(reason, 200);
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(
            "[OPENAI] ตรวจพบ Usage/Rate Limit -> เปิด Circuit Breaker หยุดเรียก OpenAI API ตลอดรอบการทำงานนี้");
        Console.ResetColor();
    }

    private static bool IsUsageOrRateLimitError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("usage limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("quota limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("hit your limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("credit limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("out of credits", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("http 429", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("status 429", StringComparison.OrdinalIgnoreCase);
    }

    private string BuildWorkNotesPrompt(WorkNotesDraftRequest request)
    {
        var isServiceRequest = request.TableName.Equals("sc_task", StringComparison.OrdinalIgnoreCase) ||
                               request.TableName.Equals("sc_req_item", StringComparison.OrdinalIgnoreCase) ||
                               request.TableName.Equals("sc_request", StringComparison.OrdinalIgnoreCase);
        var taskTypeLabel = isServiceRequest
            ? "Service Request / Catalog Task (งานคำขอที่ลูกค้าส่งมาให้ทาง IT ONE ดำเนินการ ไม่ใช่การแจ้งปัญหา)"
            : "Incident Task (งานตรวจสอบและแก้ไขปัญหา)";

        var safeShortDesc = string.IsNullOrWhiteSpace(request.ShortDescription) ? "(ไม่ระบุ)" : Truncate(request.ShortDescription.Trim(), 300);
        var safeDesc = string.IsNullOrWhiteSpace(request.Description) ? "(ไม่มี)" : Truncate(request.Description.Trim(), 1000);

        if (request.IsFridayWeeklyUpdate)
        {
            var isRanking = IsFridayRanking(request);
            var currentDueDate = isRanking
                ? null
                : ResolveBusinessDueDateDisplay(request.CurrentDueDate ?? request.NewDueDate, "(ยังไม่ระบุวันที่)");
            var dueDateInfo = isRanking
                ? "- กำหนดแล้วเสร็จ: ไม่ต้องระบุ เนื่องจาก State reason เป็น Ranking"
                : $"- กำหนดแล้วเสร็จ ({request.DateFieldName ?? "due_date"}): {currentDueDate}";
            var dueDateInstruction = isRanking
                ? "State reason เป็น Ranking: ห้ามระบุหรือคาดการณ์วันกำหนดแล้วเสร็จหรือวันส่งมอบ แม้จะมีวันที่อยู่ในข้อมูลอื่น"
                : $"ระบุให้ชัดเจนว่าคาดว่าจะแล้วเสร็จภายในวันไหน โดยอ้างอิงจาก \"กำหนดแล้วเสร็จ\" ({currentDueDate}) ให้แสดงเฉพาะวันที่ (yyyy-MM-dd) ไม่ต้องระบุเวลา (หากยังไม่ระบุวันที่ ให้แจ้งว่ากำลังเร่งดำเนินการและจะแจ้งกำหนดแล้วเสร็จให้ทราบโดยเร็ว)";
            var currentState = string.IsNullOrWhiteSpace(request.PreviousState) ? "Work In Progress" : request.PreviousState.Trim();
            var stateReason = string.IsNullOrWhiteSpace(request.StateReason) ? "(ไม่มี)" : request.StateReason.Trim();
            var additionalContext = string.IsNullOrWhiteSpace(request.AdditionalContextNote)
                ? "(ไม่มี)"
                : Truncate(request.AdditionalContextNote.Trim(), 500);
            var timesheetContext = string.IsNullOrWhiteSpace(request.TimesheetSummary)
                ? "(ไม่มี)"
                : Truncate(request.TimesheetSummary.Trim(), 2500);

            return $$"""
                คุณคือผู้ช่วยเขียน Work notes ประจำสัปดาห์ (วันศุกร์) บนระบบ ServiceNow ในมุมมองของผู้รับผิดชอบเคสโดยตรง (แทนตัวเองว่า "ผม")
                กรุณาเขียนข้อความ Work notes ภาษาไทยที่สุภาพ เป็นกันเอง อ่านง่าย จริงใจ และเป็นธรรมชาติ ความยาว 2-3 ประโยค ประมาณ 180-250 ตัวอักษร เพื่ออัปเดตความคืบหน้าประจำวันศุกร์ลงใน Task

                ข้อมูลเคสปัจจุบัน:
                - ประเภทงาน: {{taskTypeLabel}}
                - หมายเลข Task: {{request.TicketNumber}}
                - สถานะปัจจุบัน (State): {{currentState}}
                - เหตุผลสถานะ (State reason): {{stateReason}}
                {{dueDateInfo}}
                - หัวข้อ (Short Description): {{safeShortDesc}}
                - รายละเอียด (Description): {{safeDesc}}
                - สถานการณ์/หมายเหตุเพิ่มเติมจากผู้รับผิดชอบ: {{additionalContext}}

                ข้อมูลงานที่ผู้รับผิดชอบกำลังดำเนินการอยู่ใน Timesheet รอบล่าสุด:
                {{timesheetContext}}

                ข้อกำหนดสำคัญ:
                1. เป็นข้อความธรรมดา (Plain Text) เท่านั้น ห้ามใช้ HTML, ห้ามใช้ Markdown (** หรือ #), ห้ามใส่คำทักทายหรือคำลงท้ายแบบอีเมล
                2. ใช้สรรพนามแทนตัวเองว่า "ผม" เท่านั้น (ห้ามใช้คำว่า "ทีม" หรือ "ทางทีม") เพราะเคสนี้ Assign มาที่ผมโดยตรง
                3. ใช้ภาษาที่สุภาพและเป็นกันเอง เหมือนผมพิมพ์อัปเดตเอง ไม่แข็งหรือเป็นทางการเกินไป เขียน 2-3 ประโยค ประมาณ 180-250 ตัวอักษร โดยไม่เพิ่มข้อความเพื่อให้ครบความยาว
                4. ห้ามทวนหรือระบุชื่อสถานะ (เช่น ห้ามเขียนว่า "ขณะนี้อยู่ในสถานะ Pending" หรือ "อยู่ในสถานะ Work In Progress") ให้สื่อเป็นเหตุผลหรือความคืบหน้าโดยตรงแทน
                5. {{dueDateInstruction}}
                6. อธิบายเหตุผลหรือความคืบหน้าสั้นๆ ให้สอดคล้องกับข้อมูลเคสและบริบทงานปัจจุบัน:
                   - หากมี State reason ให้สื่อเหตุผลสั้นๆ ตาม State reason นั้นอย่างสุภาพและเป็นธรรมชาติ
                   - หากหมายเลข {{request.TicketNumber}} ปรากฏอยู่ใน Timesheet รอบล่าสุด ให้อ้างอิงความคืบหน้าของเคสนี้ให้สอดคล้องกัน
                   - หากงานด่วนหรือ "สถานการณ์/หมายเหตุเพิ่มเติมจากผู้รับผิดชอบ" เกี่ยวข้องกับความคืบหน้าของเคสนี้ ให้กล่าวถึงอย่างสั้นๆ เท่านั้น และห้ามระบุหมายเลขเคสของงานอื่นที่ไม่เกี่ยวข้อง
                   - ห้ามแต่งเติมข้อเท็จจริงทางเทคนิคที่ไม่มีอยู่ในข้อมูล
                7. ห้ามใช้คำว่า "ขอความเห็นใจ" และไม่ต้องเพิ่มคำขอโทษหรือข้อความว่าจะอัปเดตความคืบหน้าที่ซ้ำซ้อน
                8. หากเป็น Service Request / Catalog Task (sc_task) ห้ามใช้คำว่า "ปัญหา" หรือ "แก้ไขปัญหา" ให้ใช้คำว่า "คำขอ" หรือ "ดำเนินการตามคำขอ" แทน

                รูปแบบคำตอบ:
                ตอบกลับเป็น JSON Object เพียงอย่างเดียวเท่านั้น ห้ามมีข้อความอื่นหรือ Markdown Code Fence ครอบ:
                {
                  "work_notes": "ข้อความ Work notes ภาษาไทย 2-3 ประโยค ประมาณ 180-250 ตัวอักษร"
                }
                """;
        }

        var oldDueDate = ResolveBusinessDueDateDisplay(request.PreviousDueDate, "-");
        var newDueDate = ResolveBusinessDueDateDisplay(request.NewDueDate, "-");
        var safeCloseNotes = string.IsNullOrWhiteSpace(request.CloseNotes) ? "(ไม่มี)" : Truncate(request.CloseNotes.Trim(), 500);

        return $$"""
            คุณคือผู้ช่วยเขียน Work notes ภายในระบบ ServiceNow สำหรับทีม IT Support (IT ONE)
            กรุณาเขียนข้อความ Work notes ภาษาไทยที่สุภาพ กระชับ ชัดเจน และเป็นมืออาชีพ (ความยาว 1-2 ประโยค) เพื่อบันทึกการดำเนินการลงใน Task

            ข้อมูลการดำเนินการ:
            - ประเภทงาน: {{taskTypeLabel}}
            - หมายเลข Task: {{request.TicketNumber}}
            - Job / การดำเนินการ: {{request.JobName ?? "-"}} | Action: {{request.AppliedAction ?? "-"}}
            - สถานะเดิม -> สถานะใหม่: {{request.PreviousState ?? "-"}} -> {{request.TargetState ?? request.PreviousState ?? "-"}}
            - กำหนดแล้วเสร็จเดิม -> ใหม่: {{oldDueDate}} -> {{newDueDate}}
            - หัวข้อ (Short Description): {{safeShortDesc}}
            - รายละเอียด (Description): {{safeDesc}}
            - Close Notes (ถ้ามี): {{safeCloseNotes}}

            ข้อกำหนดสำคัญ:
            1. เป็นข้อความธรรมดา (Plain Text) เท่านั้น ห้ามใช้ HTML, ห้ามใช้ Markdown (** หรือ #), ห้ามใส่หัวข้อหรือคำลงท้ายอีเมล
            2. หากเป็น Service Request / Catalog Task (sc_task) ห้ามใช้คำว่า "ปัญหา" หรือ "แก้ไขปัญหา" ให้ใช้คำว่า "คำขอ" หรือ "ดำเนินการตามคำขอ" แทน
            3. หากกล่าวถึงวันที่กำหนดแล้วเสร็จ ให้ระบุเฉพาะวันที่ (yyyy-MM-dd) ไม่ต้องระบุเวลา
            4. อ้างอิงเฉพาะข้อเท็จจริงจากข้อมูลที่ให้ ห้ามแต่งเติมข้อมูลเพิ่ม

            รูปแบบคำตอบ:
            ตอบกลับเป็น JSON Object เพียงอย่างเดียวเท่านั้น ห้ามมีข้อความอื่นหรือ Markdown Code Fence ครอบ:
            {
              "work_notes": "ข้อความ Work notes ภาษาไทย 1-2 ประโยค"
            }
            """;
    }

    private string BuildFallbackWorkNotes(WorkNotesDraftRequest request)
    {
        var isServiceRequest = request.TableName.Equals("sc_task", StringComparison.OrdinalIgnoreCase) ||
                               request.TableName.Equals("sc_req_item", StringComparison.OrdinalIgnoreCase) ||
                               request.TableName.Equals("sc_request", StringComparison.OrdinalIgnoreCase);

        if (request.IsFridayWeeklyUpdate)
        {
            if (IsFridayRanking(request))
            {
                var rankingPhrase = isServiceRequest
                    ? "ขณะนี้คำขออยู่ระหว่างการจัดลำดับความสำคัญครับ"
                    : "ขณะนี้งานอยู่ระหว่างการจัดลำดับความสำคัญครับ";
                var context = request.AdditionalContextNote?.Trim();
                return string.IsNullOrWhiteSpace(context) || ContainsCompletionEstimate(context)
                    ? rankingPhrase
                    : $"{rankingPhrase} {context}";
            }

            var dueStr = ResolveBusinessDueDateDisplay(request.CurrentDueDate ?? request.NewDueDate, "");
            var duePhrase = string.IsNullOrWhiteSpace(dueStr)
                ? "ผมจะแจ้งกำหนดแล้วเสร็จให้ทราบอีกครั้งครับ"
                : $"คาดว่าจะแล้วเสร็จภายในวันที่ {dueStr} ครับ";
            var extraContextPhrase = string.IsNullOrWhiteSpace(request.AdditionalContextNote)
                ? ""
                : $" {request.AdditionalContextNote.Trim()}";
            var state = request.PreviousState?.Trim() ?? "Work In Progress";

            if (state.Equals("Pending", StringComparison.OrdinalIgnoreCase))
            {
                var reasonPart = string.IsNullOrWhiteSpace(request.StateReason)
                    ? "ตอนนี้ผมยังอยู่ระหว่างติดตามงานครับ"
                    : $"ตอนนี้ผมยังติดขั้นตอน {request.StateReason.Trim()} ครับ";
                return $"{reasonPart} {duePhrase}{extraContextPhrase}";
            }

            var workPhrase = isServiceRequest
                ? "ตอนนี้ผมกำลังดำเนินการตามคำขอครับ"
                : "ตอนนี้ผมกำลังตรวจสอบและแก้ไขครับ";
            return $"{workPhrase} {duePhrase}{extraContextPhrase}";
        }

        var oldDueDate = ResolveBusinessDueDateDisplay(request.PreviousDueDate, "");
        var newDueDate = ResolveBusinessDueDateDisplay(request.NewDueDate, "");

        if (string.Equals(request.AppliedAction, "resolved_incident", StringComparison.OrdinalIgnoreCase))
        {
            var detail = string.IsNullOrWhiteSpace(request.CloseNotes) ? "" : $": {Truncate(request.CloseNotes.Trim(), 300)}";
            return $"ดำเนินการปิดเคส (Resolved) เนื่องจากอยู่ในสถานะ UAT เกินกำหนด{detail}";
        }

        if (string.Equals(request.AppliedAction, "cancel_incident_task", StringComparison.OrdinalIgnoreCase))
        {
            var detail = string.IsNullOrWhiteSpace(request.CloseNotes) ? "" : $": {Truncate(request.CloseNotes.Trim(), 300)}";
            return $"ดำเนินการยกเลิกเคส (Cancel) เนื่องจากอยู่ในสถานะ UAT เกินกำหนด{detail}";
        }

        if (!string.IsNullOrWhiteSpace(request.JobName) &&
            request.JobName.StartsWith("Job3_", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(oldDueDate) && !string.IsNullOrWhiteSpace(newDueDate)
                ? $"ขยายกำหนดแล้วเสร็จจาก {oldDueDate} เป็น {newDueDate} เนื่องจากอยู่ระหว่างดำเนินการ"
                : $"อัปเดตขยายกำหนดแล้วเสร็จเป็น {newDueDate} เนื่องจากอยู่ระหว่างดำเนินการ";
        }

        if (!string.IsNullOrWhiteSpace(request.TargetState) &&
            request.TargetState.Equals("Work In Progress", StringComparison.OrdinalIgnoreCase))
        {
            var dueSuffix = string.IsNullOrWhiteSpace(newDueDate) ? "" : $" กำหนดแล้วเสร็จโดยประมาณ {newDueDate}";
            return isServiceRequest
                ? $"รับคำขอและเริ่มดำเนินการตามรายละเอียดคำขอแล้ว{dueSuffix}"
                : $"รับทราบปัญหาและเริ่มดำเนินการตรวจสอบและแก้ไขแล้ว{dueSuffix}";
        }

        if (!string.IsNullOrWhiteSpace(newDueDate))
        {
            return $"อัปเดตกำหนดแล้วเสร็จของรายการ {request.TicketNumber} เป็น {newDueDate}";
        }

        return $"อัปเดตข้อมูลรายการ {request.TicketNumber} เรียบร้อยแล้ว";
    }

    private static bool IsFridayRanking(WorkNotesDraftRequest request) =>
        request.IsFridayWeeklyUpdate &&
        string.Equals(request.StateReason?.Trim(), "Ranking", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsCompletionEstimate(string text) =>
        Regex.IsMatch(text,
            @"(?:คาด|ประมาณ|น่าจะ|ตั้งเป้า|วางแผน).{0,100}?(?:เสร็จ|ส่งมอบ)|(?:เสร็จ|ส่งมอบ).{0,60}?(?:ภายใน|ไม่เกิน|วันที่)|(?:กำหนด(?:วัน)?(?:แล้วเสร็จ|ส่งมอบ|ส่ง)|ครบกำหนด|ภายในวันที่)|\b(?:deadline|due\s*date|estimated\s+completion)\b",
            RegexOptions.IgnoreCase | RegexOptions.Singleline,
            TimeSpan.FromSeconds(1));

    private static bool TryExtractWorkNotesText(string rawOutput, out string workNotes)
    {
        workNotes = "";
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return false;
        }

        var trimmed = rawOutput.Trim();
        var fenceMatch = Regex.Match(trimmed, @"```(?:json)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase);
        var jsonCandidate = fenceMatch.Success ? fenceMatch.Groups[1].Value : trimmed;

        if (!jsonCandidate.StartsWith('{'))
        {
            var firstBrace = jsonCandidate.IndexOf('{');
            var lastBrace = jsonCandidate.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                jsonCandidate = jsonCandidate[firstBrace..(lastBrace + 1)];
            }
        }

        if (jsonCandidate.StartsWith('{'))
        {
            try
            {
                var payload = JsonSerializer.Deserialize<WorkNotesJsonPayload>(jsonCandidate, CaseInsensitiveJsonOptions);
                var extracted = payload?.Work_Notes ?? payload?.WorkNotes;
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    workNotes = extracted.Trim();
                    return true;
                }
            }
            catch
            {
                // fallback ด้านล่าง
            }
        }

        // กรณีโมเดลตอบกลับมาเป็น plain text ตรงๆ โดยไม่ห่อ JSON
        if (!trimmed.StartsWith('{') && !trimmed.Contains("```", StringComparison.Ordinal) && trimmed.Length <= 1000)
        {
            workNotes = trimmed;
            return true;
        }

        return false;
    }

    private static bool IsServiceRequestTask(TicketUpdateResult result) =>
        result.TableName.Equals("sc_task", StringComparison.OrdinalIgnoreCase) ||
        result.TableName.Equals("sc_req_item", StringComparison.OrdinalIgnoreCase) ||
        result.TableName.Equals("sc_request", StringComparison.OrdinalIgnoreCase);

    private static string ResolveDisplayCaseNumber(TicketUpdateResult result) =>
        !string.IsNullOrWhiteSpace(result.NotificationContext?.IncidentNumber)
            ? result.NotificationContext.IncidentNumber.Trim()
            : result.TicketNumber.Trim();

    private string ResolveBusinessDueDateDisplay(string? rawDueDate, string fallbackText)
    {
        if (string.IsNullOrWhiteSpace(rawDueDate))
        {
            return fallbackText;
        }

        var trimmed = rawDueDate.Trim();
        if (!ServiceNowDateHelper.TryParseServiceNowDateTime(trimmed, null, out var parsed, out var matchedFormat))
        {
            return trimmed;
        }

        var adjusted = ThaiHolidayCalendar.AdjustToNextBusinessDay(parsed, out var skippedReasons, _additionalThaiHolidays);
        var dateOnlyStr = adjusted.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (adjusted != parsed)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine(
                $"[DATE]   กำหนดแล้วเสร็จเดิม '{trimmed}' ตรงกับวันหยุด ({string.Join(", ", skippedReasons)}) -> ปรับเป็นวันทำการถัดไป: '{dateOnlyStr}'");
            Console.ResetColor();
        }

        return dateOnlyStr;
    }

    private string BuildPrompt(TicketUpdateResult result, string displayCaseNumber, string? shortDescription, string? description)
    {
        var isServiceRequest = IsServiceRequestTask(result);
        var ctx = result.NotificationContext;
        var raisedBy = FormatPersonForPrompt(ctx?.RaisedByName, ctx?.RaisedByEmail);
        var raisedFor = FormatPersonForPrompt(ctx?.RaisedForName, ctx?.RaisedForEmail);
        var dueDate = ResolveBusinessDueDateDisplay(result.DueDate, "(ตามกำหนดการของทีม)");
        var safeDesc = string.IsNullOrWhiteSpace(description)
            ? "(ไม่มีรายละเอียดเพิ่มเติม)"
            : Truncate(description, 2500);
        var safeShortDesc = string.IsNullOrWhiteSpace(shortDescription)
            ? "(ไม่ระบุหัวข้อ)"
            : shortDescription;
        var signatureName = ResolveSignatureName(ctx);

        if (isServiceRequest)
        {
            return $$"""
                คุณคือผู้ช่วยเขียนอีเมลภาษาไทยในมุมมองของผู้รับผิดชอบเคสโดยตรง (แทนตัวเองว่า "ผม")
                กรุณา Draft อีเมลแจ้งรับคำขอ (Service Request Acknowledgment Email) ถึงผู้ขอรับบริการ (Requested For) และผู้เปิดคำขอ (Opened By) ด้วยภาษาพูดที่สุภาพ เป็นกันเอง อ่านง่าย เป็นธรรมชาติ เหมือนคนพิมพ์ส่งเอง ไม่ใช้ภาษาทางการแข็งๆ

                ข้อควรระวังสำคัญ:
                - รายการนี้เป็น Service Request / Catalog Task (งานคำขอที่ลูกค้าส่งมาให้ดำเนินการ ไม่ใช่การแจ้งปัญหาหรือ Incident)
                - ห้ามใช้คำว่า "ปัญหา", "ประเด็นปัญหา", "แก้ไขปัญหา" หรือ "ตรวจสอบและแก้ไข" ให้ใช้คำว่า "คำขอ", "รายละเอียดคำขอ" และ "ดำเนินการตามคำขอ" แทน
                - ห้ามกล่าวถึงการปรับสถานะหรือระบุชื่อสถานะเคสใดๆ ทั้งสิ้น (เช่น ห้ามเขียนว่า "ปรับสถานะเป็น Work In Progress", "เปลี่ยนสถานะ", "Assigned", "Work In Progress") ให้ใช้ภาษาพูดธรรมชาติแทน เช่น "ผมได้รับคำขอไว้เรียบร้อยแล้วครับ ตอนนี้กำลังเริ่มดำเนินการให้ครับ"
                - ใช้คำว่า "ผม" แทนตัวเองอย่างเป็นธรรมชาติ (ไม่ใช้ภาษาราชการแข็งๆ อย่าง "ทางทีมสนับสนุนระบบขอเรียนแจ้งว่า..." หรือ "จึงเรียนมาเพื่อโปรดทราบ")

                ข้อมูลคำขอจาก ServiceNow:
                - ประเภทงาน: Service Request / Catalog Task (งานคำขอให้ดำเนินการ)
                - หมายเลขคำขอ: {{displayCaseNumber}}
                - กำหนดแล้วเสร็จโดยประมาณ: {{dueDate}}
                - Opened By (ผู้เปิดคำขอ): {{raisedBy}}
                - Requested For (ผู้ขอรับบริการ): {{raisedFor}}
                - Assigned To (ผู้รับผิดชอบดำเนินการ): {{signatureName}}
                - หัวข้อคำขอ (Short Description): {{safeShortDesc}}
                - รายละเอียดคำขอ (Description):
                {{safeDesc}}

                ข้อกำหนดของอีเมล:
                1. ขึ้นต้นคำทักทายอย่างสุภาพเป็นกันเองโดยอ้างอิงชื่อ Requested For / Opened By (หากมีชื่อ) เช่น "สวัสดีครับ คุณ..." หรือ "เรียน คุณ..." (ถ้าชื่อซ้ำกันให้ระบุเพียงครั้งเดียว ถ้าไม่มีชื่อให้ใช้ "สวัสดีครับ")
                2. แจ้งด้วยภาษาพูดสุภาพว่าผมได้รับคำขอหมายเลข {{displayCaseNumber}} ไว้เรียบร้อยแล้ว และกำลังเริ่มดำเนินการให้ตามคำขอโดยเร็วที่สุด (ใช้หมายเลข {{displayCaseNumber}} เสมอ และห้ามพูดถึงชื่อสถานะหรือการปรับสถานะเด็ดขาด)
                3. สรุปรายละเอียดคำขอจาก Short Description และ Description อย่างกระชับ เป็นธรรมชาติ ถูกต้องตามข้อเท็จจริง ห้ามแต่งเติมข้อมูลที่ไม่มีอยู่ในข้อมูลเคส
                4. ระบุกำหนดแล้วเสร็จโดยประมาณ ({{dueDate}}) โดยแสดงเฉพาะวันที่ไม่ต้องระบุเวลา พร้อมแจ้งว่าจะรีบอัปเดตหรือแจ้งให้ทราบอีกครั้งเมื่อดำเนินการเรียบร้อยแล้ว (ไม่ต้องเขียนวันที่ซ้ำซ้อนหลายย่อหน้าหากแสดงไว้ในกล่องสรุปแล้ว)
                5. ลงท้ายอีเมลทุกครั้งด้วยรูปแบบนี้เท่านั้น (ขึ้นบรรทัดใหม่ระหว่างคำลงท้ายและชื่อ):
                   ขอบคุณครับ
                   {{signatureName}}
                6. การจัดรูปแบบ HTML (สำคัญมาก — ต้องสวยงาม อ่านง่าย และใช้ใน Outlook ได้ดี):
                   - บังคับฟอนต์ทุกส่วนเป็น font-family: Tahoma, sans-serif; และขนาด font-size: 10pt; เท่านั้น (ห้ามใช้ฟอนต์อื่นหรือขนาดอื่น และไม่ต้องมี <html> หรือ <body> tag)
                   - ต้องใช้ตัวหนา (<strong>) และสีเน้นแบบสุภาพ (เช่น #0f6cbd) เพื่อเน้นข้อมูลสำคัญให้ชัดเจน ได้แก่ หมายเลขคำขอ ({{displayCaseNumber}}), หัวข้อรายการต่างๆ และกำหนดแล้วเสร็จโดยประมาณ
                   - จัดส่วนสรุปรายละเอียดคำขอให้อยู่ในกล่องเน้นข้อความ (เช่น <div style="background-color: #f8f9fa; border-left: 4px solid #0f6cbd; padding: 10px 14px; margin: 12px 0;">) แสดง หมายเลขคำขอ, รายละเอียดคำขอ และกำหนดแล้วเสร็จโดยประมาณ อย่างเป็นระเบียบ (ไม่ต้องแสดงลิงก์เคสหรือ URL ใดๆ ในอีเมล)
                   - ใช้แท็ก <p> แบ่งย่อหน้าให้ชัดเจน ไม่เขียนติดกันเป็นข้อความธรรมดาด้วย <br> อย่างเดียว

                รูปแบบคำตอบ (สำคัญมาก):
                ให้ตอบกลับเป็น JSON Object เพียงอย่างเดียวเท่านั้น ห้ามมีข้อความอธิบายอื่นหรือ Markdown Code Fence ครอบ:
                {
                  "subject": "หัวข้ออีเมลภาษาไทยที่สุภาพเกี่ยวกับการรับคำขอดำเนินการและมีหมายเลข {{displayCaseNumber}}",
                  "html": "<div style=\"font-family: Tahoma, sans-serif; font-size: 10pt; color: #222; line-height: 1.6;\"><p>...</p><div style=\"background-color: #f8f9fa; border-left: 4px solid #0f6cbd; padding: 10px 14px; margin: 12px 0;\">...</div><p>ขอบคุณครับ<br/>{{signatureName}}</p></div>"
                }
                """;
        }

        return $$"""
            คุณคือผู้ช่วยเขียนอีเมลภาษาไทยในมุมมองของผู้รับผิดชอบเคสโดยตรง (แทนตัวเองว่า "ผม")
            กรุณา Draft อีเมลแจ้งรับทราบปัญหา (Acknowledgment Email) ถึงผู้แจ้ง (Raised By) และผู้ใช้งาน/ผู้ได้รับผลกระทบ (Raised For) ด้วยภาษาพูดที่สุภาพ เป็นกันเอง อ่านง่าย เป็นธรรมชาติ เหมือนคนพิมพ์ส่งเอง ไม่ใช้ภาษาทางการแข็งๆ

            ข้อควรระวังสำคัญ:
            - ห้ามกล่าวถึงการปรับสถานะหรือระบุชื่อสถานะเคสใดๆ ทั้งสิ้น (เช่น ห้ามเขียนว่า "ปรับสถานะเป็น Work In Progress", "เปลี่ยนสถานะ", "Assigned", "Work In Progress") ให้ใช้ภาษาพูดธรรมชาติแทน เช่น "ผมได้รับเรื่องไว้เรียบร้อยแล้วครับ ตอนนี้กำลังรีบตรวจสอบและแก้ไขให้ครับ"
            - ใช้คำว่า "ผม" แทนตัวเองอย่างเป็นธรรมชาติ (ไม่ใช้ภาษาราชการแข็งๆ อย่าง "ทางทีมสนับสนุนระบบขอเรียนแจ้งว่า..." หรือ "จึงเรียนมาเพื่อโปรดทราบ")

            ข้อมูลเคสจาก ServiceNow:
            - หมายเลขเคส (Incident): {{displayCaseNumber}}
            - กำหนดแล้วเสร็จโดยประมาณ: {{dueDate}}
            - Raised By (ผู้แจ้ง): {{raisedBy}}
            - Raised For (ผู้ใช้งาน/ผู้เกี่ยวข้อง): {{raisedFor}}
            - Assigned To (ผู้รับผิดชอบเคส): {{signatureName}}
            - หัวข้อปัญหา (Short Description): {{safeShortDesc}}
            - รายละเอียดปัญหา (Description):
            {{safeDesc}}

            ข้อกำหนดของอีเมล:
            1. ขึ้นต้นคำทักทายอย่างสุภาพเป็นกันเองโดยอ้างอิงชื่อ Raised For / Raised By (หากมีชื่อ) เช่น "สวัสดีครับ คุณ..." หรือ "เรียน คุณ..." (ถ้าชื่อซ้ำกันให้ระบุเพียงครั้งเดียว ถ้าไม่มีชื่อให้ใช้ "สวัสดีครับ")
            2. แจ้งด้วยภาษาพูดสุภาพว่าผมได้รับเรื่องเคสหมายเลข {{displayCaseNumber}} ไว้เรียบร้อยแล้ว และกำลังรีบตรวจสอบและแก้ไขให้อย่างเต็มที่ (ใช้หมายเลข {{displayCaseNumber}} เสมอ และห้ามพูดถึงชื่อสถานะหรือการปรับสถานะเด็ดขาด)
            3. สรุปประเด็นปัญหาจาก Short Description และ Description อย่างกระชับ เป็นธรรมชาติ ถูกต้องตามข้อเท็จจริง ห้ามแต่งเติมข้อมูลที่ไม่มีอยู่ในข้อมูลเคส
            4. ระบุกำหนดแล้วเสร็จโดยประมาณ ({{dueDate}}) โดยแสดงเฉพาะวันที่ไม่ต้องระบุเวลา พร้อมแจ้งว่าจะรีบอัปเดตความคืบหน้าให้ทราบเพิ่มเติมหากมีข้อมูลหรือดำเนินการเรียบร้อยแล้ว (ไม่ต้องเขียนวันที่ซ้ำซ้อนหลายย่อหน้าหากแสดงไว้ในกล่องสรุปแล้ว)
            5. ลงท้ายอีเมลทุกครั้งด้วยรูปแบบนี้เท่านั้น (ขึ้นบรรทัดใหม่ระหว่างคำลงท้ายและชื่อ):
               ขอบคุณครับ
               {{signatureName}}
            6. การจัดรูปแบบ HTML (สำคัญมาก — ต้องสวยงาม อ่านง่าย และใช้ใน Outlook ได้ดี):
               - บังคับฟอนต์ทุกส่วนเป็น font-family: Tahoma, sans-serif; และขนาด font-size: 10pt; เท่านั้น (ห้ามใช้ฟอนต์อื่นหรือขนาดอื่น และไม่ต้องมี <html> หรือ <body> tag)
               - ต้องใช้ตัวหนา (<strong>) และสีเน้นแบบสุภาพ (เช่น #0f6cbd) เพื่อเน้นข้อมูลสำคัญให้ชัดเจน ได้แก่ หมายเลขเคส ({{displayCaseNumber}}), หัวข้อรายการต่างๆ และกำหนดแล้วเสร็จโดยประมาณ
               - จัดส่วนสรุปรายละเอียดเคสให้อยู่ในกล่องเน้นข้อความ (เช่น <div style="background-color: #f8f9fa; border-left: 4px solid #0f6cbd; padding: 10px 14px; margin: 12px 0;">) แสดง หมายเลขเคส, สรุปประเด็นปัญหา และกำหนดแล้วเสร็จโดยประมาณ อย่างเป็นระเบียบ (ไม่ต้องแสดงลิงก์เคสหรือ URL ใดๆ ในอีเมล)
               - ใช้แท็ก <p> แบ่งย่อหน้าให้ชัดเจน ไม่เขียนติดกันเป็นข้อความธรรมดาด้วย <br> อย่างเดียว

            รูปแบบคำตอบ (สำคัญมาก):
            ให้ตอบกลับเป็น JSON Object เพียงอย่างเดียวเท่านั้น ห้ามมีข้อความอธิบายอื่นหรือ Markdown Code Fence ครอบ:
            {
              "subject": "หัวข้ออีเมลภาษาไทยที่สุภาพและมีหมายเลขเคส {{displayCaseNumber}}",
              "html": "<div style=\"font-family: Tahoma, sans-serif; font-size: 10pt; color: #222; line-height: 1.6;\"><p>...</p><div style=\"background-color: #f8f9fa; border-left: 4px solid #0f6cbd; padding: 10px 14px; margin: 12px 0;\">...</div><p>ขอบคุณครับ<br/>{{signatureName}}</p></div>"
            }
            """;
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunCursorCliAsync(
        string executablePath,
        string prompt,
        CancellationToken cancellationToken)
    {
        var tempPromptFile = Path.Combine(
            Path.GetTempPath(),
            $"cursor_email_prompt_{Guid.NewGuid():N}.txt");

        await File.WriteAllTextAsync(tempPromptFile, prompt, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            startInfo.ArgumentList.Add("--prompt-file");
            startInfo.ArgumentList.Add(tempPromptFile);
            startInfo.ArgumentList.Add("--output-format");
            startInfo.ArgumentList.Add("plain");
            startInfo.ArgumentList.Add("--no-memory");
            startInfo.ArgumentList.Add("--no-subagents");
            startInfo.ArgumentList.Add("--disable-web-search");

            if (!string.IsNullOrWhiteSpace(_settings.Model))
            {
                startInfo.ArgumentList.Add("--model");
                startInfo.ArgumentList.Add(_settings.Model.Trim());
            }

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                throw new InvalidOperationException($"ไม่สามารถเริ่มโปรเซส '{executablePath}' ได้");
            }

            var timeoutSeconds = Math.Clamp(_settings.CursorTimeoutSeconds, 15, 300);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var stdOutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                throw;
            }

            var stdOut = await stdOutTask;
            var stdErr = await stdErrTask;

            return (process.ExitCode, stdOut, stdErr);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPromptFile))
                {
                    File.Delete(tempPromptFile);
                }
            }
            catch
            {
                // Ignore temp file cleanup errors
            }
        }
    }

    private static string ResolveCliExecutable(string configuredPath, string defaultCommand)
    {
        var candidate = string.IsNullOrWhiteSpace(configuredPath) ? defaultCommand : configuredPath.Trim();

        if (File.Exists(candidate))
        {
            return candidate;
        }

        // ค้นหาจาก PATH ปัจจุบัน + User/Machine PATH บน Windows
        var searchPaths = new List<string>();
        var currentPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            searchPaths.AddRange(currentPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        }

        if (OperatingSystem.IsWindows())
        {
            var userPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User);
            if (!string.IsNullOrWhiteSpace(userPath))
            {
                searchPaths.AddRange(userPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                searchPaths.Add(Path.Combine(userProfile, ".grok", "bin"));
                searchPaths.Add(Path.Combine(userProfile, ".local", "bin"));
            }
        }

        var fileNames = OperatingSystem.IsWindows() && !Path.HasExtension(candidate)
            ? new[] { $"{candidate}.exe", $"{candidate}.cmd", candidate }
            : new[] { candidate };

        foreach (var dir in searchPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var name in fileNames)
            {
                var fullPath = Path.Combine(dir.Trim(), name);
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
        }

        return candidate;
    }

    private static bool TryExtractDraftJson(string rawOutput, out DraftJsonPayload payload)
    {
        payload = new DraftJsonPayload();
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return false;
        }

        var trimmed = rawOutput.Trim();

        // 1) ลอง Parse ตรงๆ ก่อน
        if (TryDeserializeDraft(trimmed, out payload))
        {
            return true;
        }

        // 2) ลองดึงจาก ```json ... ``` หากโมเดลใส่ code fence มา
        var fenceStart = trimmed.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            var afterFence = trimmed.IndexOf('\n', fenceStart);
            var fenceEnd = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (afterFence > fenceStart && fenceEnd > afterFence)
            {
                var inner = trimmed[(afterFence + 1)..fenceEnd].Trim();
                if (TryDeserializeDraft(inner, out payload))
                {
                    return true;
                }
            }
        }

        // 3) สแกนหา JSON Object ที่สมบูรณ์จากข้อความ (รองรับกรณี CLI พิมพ์ status line นำหน้า)
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] != '{')
            {
                continue;
            }

            var endIdx = FindMatchingBrace(trimmed, i);
            if (endIdx <= i)
            {
                continue;
            }

            var slice = trimmed[i..(endIdx + 1)];
            if (TryDeserializeDraft(slice, out payload))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryDeserializeDraft(string candidateJson, out DraftJsonPayload payload)
    {
        payload = new DraftJsonPayload();
        try
        {
            var parsed = JsonSerializer.Deserialize<DraftJsonPayload>(candidateJson, CaseInsensitiveJsonOptions);
            if (parsed is not null &&
                !string.IsNullOrWhiteSpace(parsed.Subject) &&
                !string.IsNullOrWhiteSpace(parsed.Html))
            {
                payload = parsed;
                return true;
            }
        }
        catch
        {
            // Ignore and try other extraction strategies
        }

        return false;
    }

    private static int FindMatchingBrace(string text, int openIndex)
    {
        var depth = 0;
        var inString = false;
        var escape = false;

        for (var i = openIndex; i < text.Length; i++)
        {
            var ch = text[i];

            if (inString)
            {
                if (escape)
                {
                    escape = false;
                }
                else if (ch == '\\')
                {
                    escape = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private (string Subject, string Html) BuildFallbackTemplate(
        TicketUpdateResult result,
        string displayCaseNumber,
        string? shortDescription,
        string? description)
    {
        var isServiceRequest = IsServiceRequestTask(result);
        var ctx = result.NotificationContext;
        var greetingNames = new[] { ctx?.RaisedForName, ctx?.RaisedByName }
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var greeting = greetingNames.Count > 0
            ? $"สวัสดีครับ คุณ{string.Join(" และ คุณ", greetingNames)}"
            : "สวัสดีครับ";

        var subjectTitle = string.IsNullOrWhiteSpace(shortDescription)
            ? (isServiceRequest ? "รับคำขอและกำลังเริ่มดำเนินการให้ครับ" : "รับเรื่องและกำลังเริ่มตรวจสอบให้ครับ")
            : Truncate(shortDescription, 120);

        var subject = isServiceRequest
            ? $"[{displayCaseNumber}] รับคำขอและกำลังดำเนินการให้ครับ - {subjectTitle}"
            : $"[{displayCaseNumber}] รับเรื่องและกำลังตรวจสอบให้ครับ - {subjectTitle}";
        var dueDate = ResolveBusinessDueDateDisplay(result.DueDate, "-");
        var signatureName = ResolveSignatureName(ctx);

        var detailHtml = string.IsNullOrWhiteSpace(description)
            ? ""
            : $"<p style=\"margin: 8px 0 0 0; font-family: Tahoma, sans-serif; font-size: 10pt;\"><strong>รายละเอียดเพิ่มเติม:</strong><br/>{WebUtility.HtmlEncode(Truncate(description, 1500)).Replace("\n", "<br/>")}</p>";

        var openingText = isServiceRequest
            ? $"ผมได้รับคำขอหมายเลข <strong>{WebUtility.HtmlEncode(displayCaseNumber)}</strong> ไว้เรียบร้อยแล้วครับ ตอนนี้กำลังเริ่มดำเนินการให้ตามรายละเอียดที่แจ้งมาครับ"
            : $"ผมได้รับเรื่องเคสหมายเลข <strong>{WebUtility.HtmlEncode(displayCaseNumber)}</strong> ไว้เรียบร้อยแล้วครับ ตอนนี้กำลังรีบตรวจสอบและแก้ไขให้อยู่นะครับ";

        var caseNumberLabel = isServiceRequest ? "หมายเลขคำขอ" : "หมายเลขเคส";
        var titleLabel = isServiceRequest ? "หัวข้อคำขอ" : "หัวข้อปัญหา";
        var closingText = isServiceRequest
            ? "หากมีความคืบหน้าหรือดำเนินการเรียบร้อยแล้ว ผมจะรีบมาอัปเดตให้ทราบนะครับ"
            : "หากมีความคืบหน้าหรือตรวจสอบเรียบร้อยแล้ว ผมจะรีบมาอัปเดตให้ทราบนะครับ";

        var html = $"""
            <div style="font-family: Tahoma, sans-serif; font-size: 10pt; color: #222; line-height: 1.6;">
              <p style="font-family: Tahoma, sans-serif; font-size: 10pt;">{WebUtility.HtmlEncode(greeting)}</p>
              <p style="font-family: Tahoma, sans-serif; font-size: 10pt;">{openingText}</p>
              <div style="background-color: #f8f9fa; border-left: 4px solid #0f6cbd; padding: 12px 16px; margin: 14px 0; font-family: Tahoma, sans-serif; font-size: 10pt;">
                <p style="margin: 0; font-family: Tahoma, sans-serif; font-size: 10pt;"><strong>{caseNumberLabel}:</strong> {WebUtility.HtmlEncode(displayCaseNumber)}</p>
                <p style="margin: 6px 0 0 0; font-family: Tahoma, sans-serif; font-size: 10pt;"><strong>{titleLabel}:</strong> {WebUtility.HtmlEncode(shortDescription ?? "-")}</p>
                <p style="margin: 6px 0 0 0; font-family: Tahoma, sans-serif; font-size: 10pt;"><strong>กำหนดแล้วเสร็จโดยประมาณ:</strong> {WebUtility.HtmlEncode(dueDate)}</p>
                {detailHtml}
              </div>
              <p style="font-family: Tahoma, sans-serif; font-size: 10pt;">{closingText}</p>
              <p style="margin-top: 16px; font-family: Tahoma, sans-serif; font-size: 10pt;">ขอบคุณครับ<br/>{WebUtility.HtmlEncode(signatureName)}</p>
            </div>
            """;

        return (subject, html);
    }

    private string ResolveSignatureName(TicketNotificationContext? ctx)
    {
        if (!string.IsNullOrWhiteSpace(ctx?.AssignedToName))
        {
            return ctx.AssignedToName.Trim();
        }

        return string.IsNullOrWhiteSpace(_settings.TeamSignature)
            ? "ทีมสนับสนุนระบบ (IT Support Team)"
            : _settings.TeamSignature.Trim();
    }

    private static string EnforceTahoma10PtHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return html;
        }

        // บังคับแทนที่ font-family และ font-size ที่โมเดลอาจใส่มาให้เป็น Tahoma 10pt ทั้งหมด
        var normalized = Regex.Replace(
            html,
            @"font-family\s*:\s*[^;""']+;",
            "font-family: Tahoma, sans-serif;",
            RegexOptions.IgnoreCase);

        normalized = Regex.Replace(
            normalized,
            @"font-size\s*:\s*[^;""']+;",
            "font-size: 10pt;",
            RegexOptions.IgnoreCase);

        if (normalized.StartsWith("<div", StringComparison.OrdinalIgnoreCase) &&
            normalized.Contains("font-family: Tahoma", StringComparison.OrdinalIgnoreCase) &&
            normalized.Contains("font-size: 10pt", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        return $"<div style=\"font-family: Tahoma, sans-serif; font-size: 10pt; color: #222; line-height: 1.6;\">{normalized}</div>";
    }

    private async Task<string?> TrySaveDraftCopyAsync(
        string ticketNumber,
        string subject,
        string htmlBody,
        bool usedFallback,
        CancellationToken cancellationToken)
    {
        if (!_settings.SaveDraftCopy)
        {
            return null;
        }

        try
        {
            var draftsDir = Path.Combine(_logDirectory, "email-drafts");
            Directory.CreateDirectory(draftsDir);

            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var safeTicket = string.Concat(ticketNumber.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (string.IsNullOrWhiteSpace(safeTicket))
            {
                safeTicket = "ticket";
            }

            var filePath = Path.GetFullPath(Path.Combine(draftsDir, $"{safeTicket}_{timestamp}.html"));
            var fullHtml = $"""
                <!DOCTYPE html>
                <html lang="th">
                <head>
                  <meta charset="utf-8" />
                  <title>{WebUtility.HtmlEncode(subject)}</title>
                </head>
                <body style="max-width: 780px; margin: 24px auto; padding: 0 16px;">
                  <div style="font-family: 'Segoe UI', Tahoma, sans-serif; font-size: 12px; color: #666; border-bottom: 1px solid #ddd; padding-bottom: 8px; margin-bottom: 16px;">
                    <strong>Subject:</strong> {WebUtility.HtmlEncode(subject)}<br/>
                    <strong>Source:</strong> {(usedFallback ? "Fallback Template" : "Cursor CLI")}
                  </div>
                  {htmlBody}
                </body>
                </html>
                """;

            await File.WriteAllTextAsync(filePath, fullHtml, Encoding.UTF8, cancellationToken);
            return filePath;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatPersonForPrompt(string? name, string? email)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(email))
        {
            return "(ไม่ระบุ)";
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            return name!.Trim();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return email.Trim();
        }

        return $"{name.Trim()} ({email.Trim()})";
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text;
        }

        return text[..maxLength] + "...";
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore kill errors
        }
    }
}
