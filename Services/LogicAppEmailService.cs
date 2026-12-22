using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ServiceNowAutoUpdater.Models;

namespace ServiceNowAutoUpdater.Services;

/// <summary>
/// Service สำหรับส่งอีเมลผ่าน Azure Logic App (HTTP Request Trigger -> Office 365 Send an email V2)
/// </summary>
public sealed class LogicAppEmailService : IDisposable
{
    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly EmailNotificationSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public LogicAppEmailService(EmailNotificationSettings settings, HttpClient? httpClient = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var timeoutSeconds = Math.Clamp(_settings.TimeoutSeconds, 5, 300);
            var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls12
                },
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                DefaultRequestVersion = HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            _ownsHttpClient = true;
        }
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_settings.LogicAppUrl) &&
        Uri.TryCreate(_settings.LogicAppUrl.Trim(), UriKind.Absolute, out _);

    /// <summary>
    /// ส่งอีเมลด้วย Payload เต็มรูปแบบตรงตาม Schema ของ Azure Logic App
    /// </summary>
    public async Task<EmailSendResult> SendEmailAsync(
        LogicAppEmailRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var logicAppUrl = _settings.LogicAppUrl?.Trim();
        if (string.IsNullOrWhiteSpace(logicAppUrl) ||
            !Uri.TryCreate(logicAppUrl, UriKind.Absolute, out var endpointUri))
        {
            return new EmailSendResult
            {
                IsSuccess = false,
                ErrorMessage = "ยังไม่ได้ตั้งค่า 'EmailNotification.LogicAppUrl' หรือรูปแบบ URL ไม่ถูกต้องใน appsettings.json"
            };
        }

        var normalizedPayload = new LogicAppEmailRequest
        {
            Tos = ResolveValue(request.Tos, _settings.Tos),
            Ccs = ResolveValue(request.Ccs, _settings.Ccs),
            Bccs = ResolveValue(request.Bccs, _settings.Bccs),
            From = ResolveValue(request.From, _settings.From),
            Subject = request.Subject?.Trim() ?? "",
            Html = request.Html ?? "",
            Attachments = request.Attachments ?? []
        };

        if (string.IsNullOrWhiteSpace(normalizedPayload.Tos))
        {
            return new EmailSendResult
            {
                IsSuccess = false,
                ErrorMessage = "ไม่ได้ระบุผู้รับอีเมล ('Tos') ทั้งใน Request และใน appsettings.json"
            };
        }

        if (string.IsNullOrWhiteSpace(normalizedPayload.Subject))
        {
            return new EmailSendResult
            {
                IsSuccess = false,
                ErrorMessage = "ไม่ได้ระบุหัวข้ออีเมล ('Subject')"
            };
        }

        var jsonPayload = JsonSerializer.Serialize(normalizedPayload, PayloadJsonOptions);
        var maxAttempts = Math.Clamp(_settings.MaxRetries, 1, 10);
        var baseRetryDelayMs = Math.Clamp(_settings.RetryDelayMs, 200, 60_000);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var retryDelayMs = baseRetryDelayMs * attempt;

            try
            {
                using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                using var response = await _httpClient.PostAsync(endpointUri, content, cancellationToken);
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    return new EmailSendResult
                    {
                        IsSuccess = true,
                        StatusCode = (int)response.StatusCode,
                        ResponseBody = responseBody
                    };
                }

                if (attempt < maxAttempts && IsTransientStatusCode(response.StatusCode))
                {
                    LogRetryWarning(
                        attempt,
                        maxAttempts,
                        retryDelayMs,
                        $"Azure Logic App ตอบกลับสถานะ {(int)response.StatusCode} ({response.ReasonPhrase})");
                    await Task.Delay(retryDelayMs, cancellationToken);
                    continue;
                }

                return new EmailSendResult
                {
                    IsSuccess = false,
                    StatusCode = (int)response.StatusCode,
                    ErrorMessage = $"Azure Logic App ตอบกลับสถานะ {(int)response.StatusCode} ({response.ReasonPhrase})",
                    ResponseBody = responseBody
                };
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt < maxAttempts)
                {
                    LogRetryWarning(
                        attempt,
                        maxAttempts,
                        retryDelayMs,
                        $"เชื่อมต่อ Azure Logic App หมดเวลา (Timeout {_settings.TimeoutSeconds} วินาที): {ex.Message}");
                    await Task.Delay(retryDelayMs, cancellationToken);
                    continue;
                }

                return new EmailSendResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"เชื่อมต่อ Azure Logic App หมดเวลา (Timeout {_settings.TimeoutSeconds} วินาที หลังลอง {attempt}/{maxAttempts} ครั้ง): {ex.Message}"
                };
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientException(ex, cancellationToken))
            {
                LogRetryWarning(
                    attempt,
                    maxAttempts,
                    retryDelayMs,
                    FormatExceptionChain(ex));
                await Task.Delay(retryDelayMs, cancellationToken);
            }
            catch (Exception ex)
            {
                var attemptNote = maxAttempts > 1 && IsTransientException(ex, cancellationToken)
                    ? $" (หลังลอง {attempt}/{maxAttempts} ครั้ง)"
                    : "";

                return new EmailSendResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"เกิดข้อผิดพลาดขณะส่งอีเมลผ่าน Azure Logic App{attemptNote}: {FormatExceptionChain(ex)}"
                };
            }
        }

        return new EmailSendResult
        {
            IsSuccess = false,
            ErrorMessage = $"ส่งอีเมลผ่าน Azure Logic App ไม่สำเร็จหลังลองครบ {maxAttempts} ครั้ง"
        };
    }

    /// <summary>
    /// Overload แบบเรียกใช้ง่าย พร้อมรองรับการแนบไฟล์จาก path บนเครื่อง
    /// </summary>
    public async Task<EmailSendResult> SendEmailAsync(
        string subject,
        string htmlBody,
        string? tos = null,
        string? ccs = null,
        string? bccs = null,
        string? from = null,
        IEnumerable<string>? attachmentFilePaths = null,
        CancellationToken cancellationToken = default)
    {
        var attachments = new List<LogicAppEmailAttachment>();
        if (attachmentFilePaths is not null)
        {
            foreach (var filePath in attachmentFilePaths)
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    continue;
                }

                attachments.Add(await LogicAppEmailAttachment.FromFileAsync(filePath, cancellationToken));
            }
        }

        var request = new LogicAppEmailRequest
        {
            Tos = tos ?? "",
            Ccs = ccs ?? "",
            Bccs = bccs ?? "",
            From = from ?? "",
            Subject = subject,
            Html = htmlBody,
            Attachments = attachments
        };

        return await SendEmailAsync(request, cancellationToken);
    }

    /// <summary>
    /// ส่งอีเมลทดสอบการเชื่อมต่อ Azure Logic App
    /// </summary>
    public Task<EmailSendResult> SendTestEmailAsync(
        string? toOverride = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var prefix = string.IsNullOrWhiteSpace(_settings.SubjectPrefix)
            ? "[ServiceNow Auto-Updater]"
            : _settings.SubjectPrefix.Trim();

        var subject = $"{prefix} Test Email ({now})";
        var html = $"""
            <div style="font-family: 'Segoe UI', Tahoma, sans-serif; font-size: 14px; color: #222;">
                <h3 style="margin-bottom: 8px; color: #0f6cbd;">ทดสอบการส่งอีเมลผ่าน Azure Logic App</h3>
                <p>ข้อความนี้ส่งมาจาก <strong>ServiceNow Auto-Updater</strong> บนเครื่อง <code>{WebUtility.HtmlEncode(Environment.MachineName)}</code></p>
                <p>เวลาที่ส่ง: <strong>{WebUtility.HtmlEncode(now)}</strong></p>
            </div>
            """;

        return SendEmailAsync(subject, html, tos: toOverride, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// สร้างและส่งอีเมลรายงานสรุปผลการอัปเดตเคส ServiceNow
    /// </summary>
    public async Task<EmailSendResult> SendExecutionSummaryAsync(
        IReadOnlyList<TicketUpdateResult> results,
        string? summaryJsonPath = null,
        CancellationToken cancellationToken = default)
    {
        var succeeded = results.Count(r => r.IsSuccess && !r.IsSkipped);
        var skipped = results.Count(r => r.IsSkipped);
        var failed = results.Count(r => !r.IsSuccess);
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        var prefix = string.IsNullOrWhiteSpace(_settings.SubjectPrefix)
            ? "[ServiceNow Auto-Updater]"
            : _settings.SubjectPrefix.Trim();

        var subject = results.Count == 0
            ? $"{prefix} สรุปการทำงาน ({now}) - ไม่มีเคสที่ต้องอัปเดต"
            : $"{prefix} สรุปการทำงาน ({now}) - สำเร็จ {succeeded}, ข้าม {skipped}, ล้มเหลว {failed}";

        var html = BuildExecutionSummaryHtml(results, succeeded, skipped, failed, now);

        var attachments = new List<string>();
        if (_settings.AttachSummaryJson &&
            !string.IsNullOrWhiteSpace(summaryJsonPath) &&
            File.Exists(summaryJsonPath))
        {
            attachments.Add(summaryJsonPath);
        }

        return await SendEmailAsync(
            subject: subject,
            htmlBody: html,
            attachmentFilePaths: attachments,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// ส่งอีเมลแจ้งเตือนไปยัง Assigned To เมื่อการดำเนินการอัปเดตเคสไม่สำเร็จ พร้อมรายละเอียด Error และแนบ Screenshot (ถ้ามี)
    /// </summary>
    public async Task<EmailSendResult> SendTicketErrorNotificationAsync(
        TicketUpdateResult failedResult,
        string recipientEmail,
        string? ticketUrl = null,
        bool attachScreenshot = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(failedResult);

        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var prefix = string.IsNullOrWhiteSpace(_settings.SubjectPrefix)
            ? "[ServiceNow Auto-Updater]"
            : _settings.SubjectPrefix.Trim();

        var jobPart = string.IsNullOrWhiteSpace(failedResult.JobName)
            ? ""
            : $" ({failedResult.JobName})";
        var subject = $"{prefix} แจ้งเตือนดำเนินการไม่สำเร็จ: {failedResult.TicketNumber}{jobPart}";

        var attachments = new List<string>();
        var hasScreenshotAttachment = false;
        if (attachScreenshot &&
            !string.IsNullOrWhiteSpace(failedResult.ScreenshotPath) &&
            File.Exists(failedResult.ScreenshotPath))
        {
            attachments.Add(failedResult.ScreenshotPath);
            hasScreenshotAttachment = true;
        }

        var html = BuildTicketErrorHtml(failedResult, ticketUrl, now, hasScreenshotAttachment);

        return await SendEmailAsync(
            subject: subject,
            htmlBody: html,
            tos: recipientEmail,
            attachmentFilePaths: attachments,
            cancellationToken: cancellationToken);
    }

    private static string BuildTicketErrorHtml(
        TicketUpdateResult item,
        string? ticketUrl,
        string timestamp,
        bool hasScreenshotAttachment)
    {
        var stateChange = FormatTransition(item.PreviousState, item.TargetState);
        var dateChange = FormatTransition(item.PreviousDueDate, item.DueDate);
        var assignedToName = item.NotificationContext?.AssignedToName;
        var assignedToEmail = item.NotificationContext?.AssignedToEmail;
        var assignedToDisplay = string.IsNullOrWhiteSpace(assignedToName)
            ? (assignedToEmail ?? "-")
            : string.IsNullOrWhiteSpace(assignedToEmail)
                ? assignedToName
                : $"{assignedToName} ({assignedToEmail})";

        var ticketLinkHtml = !string.IsNullOrWhiteSpace(ticketUrl)
            ? $"<a href=\"{WebUtility.HtmlEncode(ticketUrl)}\" style=\"color: #0f6cbd; font-weight: 600;\">{WebUtility.HtmlEncode(item.TicketNumber)}</a>"
            : $"<strong>{WebUtility.HtmlEncode(item.TicketNumber)}</strong>";

        var errorText = string.IsNullOrWhiteSpace(item.ErrorMessage)
            ? "ไม่ทราบสาเหตุข้อผิดพลาด"
            : item.ErrorMessage;

        var screenshotNote = hasScreenshotAttachment
            ? $"<p style=\"margin: 12px 0 0 0; color: #555;\">แนบภาพหน้าจอขณะเกิดข้อผิดพลาดมาพร้อมอีเมลนี้แล้ว (<code>{WebUtility.HtmlEncode(Path.GetFileName(item.ScreenshotPath))}</code>)</p>"
            : "";

        return $"""
            <div style="font-family: 'Segoe UI', Tahoma, sans-serif; font-size: 14px; color: #222; line-height: 1.5;">
              <h2 style="margin: 0 0 8px 0; color: #a4262c;">แจ้งเตือน: ดำเนินการอัปเดตเคสอัตโนมัติไม่สำเร็จ</h2>
              <p style="margin: 0 0 12px 0; color: #555;">เวลา: {WebUtility.HtmlEncode(timestamp)} | เครื่อง: {WebUtility.HtmlEncode(Environment.MachineName)}</p>
              <table style="border-collapse: collapse; width: 100%; max-width: 720px; font-size: 13px; margin-bottom: 14px;">
                <tbody>
                  <tr>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px; background: #f3f2f1; width: 160px;"><strong>Ticket</strong></td>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px;">{ticketLinkHtml} (Table: <code>{WebUtility.HtmlEncode(item.TableName)}</code>)</td>
                  </tr>
                  <tr>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px; background: #f3f2f1;"><strong>Job</strong></td>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px;">{WebUtility.HtmlEncode(item.JobName ?? "-")}</td>
                  </tr>
                  <tr>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px; background: #f3f2f1;"><strong>Assigned To</strong></td>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px;">{WebUtility.HtmlEncode(assignedToDisplay)}</td>
                  </tr>
                  <tr>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px; background: #f3f2f1;"><strong>State</strong></td>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px;">{WebUtility.HtmlEncode(stateChange)}</td>
                  </tr>
                  <tr>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px; background: #f3f2f1;"><strong>Date ({WebUtility.HtmlEncode(item.DateFieldName ?? "due_date")})</strong></td>
                    <td style="border: 1px solid #d1d1d1; padding: 6px 10px;">{WebUtility.HtmlEncode(dateChange)}</td>
                  </tr>
                </tbody>
              </table>
              <div style="border-left: 4px solid #a4262c; background: #fdf3f4; padding: 10px 12px; margin: 0 0 12px 0; max-width: 700px;">
                <strong style="color: #a4262c;">รายละเอียดข้อผิดพลาด:</strong>
                <pre style="margin: 6px 0 0 0; white-space: pre-wrap; word-break: break-word; font-family: Consolas, monospace; font-size: 12px; color: #333;">{WebUtility.HtmlEncode(errorText)}</pre>
              </div>
              <p style="margin: 0; color: #444;">กรุณาตรวจสอบสถานะและฟิลด์วันที่ของเคสนี้บน ServiceNow ด้วยตนเองอีกครั้ง (บางขั้นตอนอาจถูกบันทึกไปแล้วก่อนเกิดข้อผิดพลาด)</p>
              {screenshotNote}
            </div>
            """;
    }

    private static string BuildExecutionSummaryHtml(
        IReadOnlyList<TicketUpdateResult> results,
        int succeeded,
        int skipped,
        int failed,
        string timestamp)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <div style="font-family: 'Segoe UI', Tahoma, sans-serif; font-size: 14px; color: #222;">
              <h2 style="margin: 0 0 8px 0; color: #0f6cbd;">สรุปผลการอัปเดตเคส ServiceNow</h2>
            """);

        sb.Append($"<p style=\"margin: 0 0 12px 0; color: #555;\">เวลา: {WebUtility.HtmlEncode(timestamp)} | เครื่อง: {WebUtility.HtmlEncode(Environment.MachineName)}</p>");

        if (results.Count == 0)
        {
            sb.Append("<p>เสร็จสิ้นการทำงาน — ไม่มีรายการเคสที่ต้องอัปเดตในรอบนี้</p>");
            sb.Append("</div>");
            return sb.ToString();
        }

        sb.Append($"""
              <p style="margin: 0 0 12px 0;">
                <strong>ทั้งหมด:</strong> {results.Count} รายการ |
                <strong style="color: #107c10;">สำเร็จ:</strong> {succeeded} |
                <strong style="color: #8a6d3b;">ข้าม:</strong> {skipped} |
                <strong style="color: #a4262c;">ล้มเหลว:</strong> {failed}
              </p>
              <table style="border-collapse: collapse; width: 100%; font-size: 13px;">
                <thead>
                  <tr style="background-color: #f3f2f1; text-align: left;">
                    <th style="border: 1px solid #d1d1d1; padding: 8px;">Job</th>
                    <th style="border: 1px solid #d1d1d1; padding: 8px;">Ticket</th>
                    <th style="border: 1px solid #d1d1d1; padding: 8px;">Table</th>
                    <th style="border: 1px solid #d1d1d1; padding: 8px;">State</th>
                    <th style="border: 1px solid #d1d1d1; padding: 8px;">Date Change</th>
                    <th style="border: 1px solid #d1d1d1; padding: 8px;">Status / Detail</th>
                  </tr>
                </thead>
                <tbody>
            """);

        foreach (var item in results)
        {
            var statusLabel = !item.IsSuccess
                ? "ล้มเหลว"
                : item.IsSkipped
                    ? "ข้าม"
                    : "สำเร็จ";

            var statusColor = !item.IsSuccess
                ? "#a4262c"
                : item.IsSkipped
                    ? "#8a6d3b"
                    : "#107c10";

            var stateChange = FormatTransition(item.PreviousState, item.TargetState);
            var dateChange = FormatTransition(item.PreviousDueDate, item.DueDate);
            var detail = !string.IsNullOrWhiteSpace(item.ErrorMessage)
                ? item.ErrorMessage
                : item.AppliedAction ?? "";

            sb.Append("<tr>");
            sb.Append($"<td style=\"border: 1px solid #d1d1d1; padding: 6px 8px;\">{WebUtility.HtmlEncode(item.JobName ?? "-")}</td>");
            sb.Append($"<td style=\"border: 1px solid #d1d1d1; padding: 6px 8px;\"><strong>{WebUtility.HtmlEncode(item.TicketNumber)}</strong></td>");
            sb.Append($"<td style=\"border: 1px solid #d1d1d1; padding: 6px 8px;\">{WebUtility.HtmlEncode(item.TableName)}</td>");
            sb.Append($"<td style=\"border: 1px solid #d1d1d1; padding: 6px 8px;\">{WebUtility.HtmlEncode(stateChange)}</td>");
            sb.Append($"<td style=\"border: 1px solid #d1d1d1; padding: 6px 8px;\">{WebUtility.HtmlEncode(dateChange)}</td>");
            sb.Append($"<td style=\"border: 1px solid #d1d1d1; padding: 6px 8px;\"><span style=\"color: {statusColor}; font-weight: 600;\">{statusLabel}</span>");
            if (!string.IsNullOrWhiteSpace(detail))
            {
                sb.Append($"<br/><span style=\"color: #555;\">{WebUtility.HtmlEncode(detail)}</span>");
            }
            sb.Append("</td></tr>");
        }

        sb.Append("""
                </tbody>
              </table>
            </div>
            """);

        return sb.ToString();
    }

    private static string FormatTransition(string? before, string? after)
    {
        if (string.IsNullOrWhiteSpace(before) && string.IsNullOrWhiteSpace(after))
        {
            return "-";
        }

        if (string.IsNullOrWhiteSpace(before))
        {
            return after!.Trim();
        }

        if (string.IsNullOrWhiteSpace(after) ||
            string.Equals(before.Trim(), after.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return before.Trim();
        }

        return $"{before.Trim()} -> {after.Trim()}";
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return statusCode == HttpStatusCode.RequestTimeout ||
               statusCode == HttpStatusCode.TooManyRequests ||
               (code >= 500 && code < 600);
    }

    private static bool IsTransientException(Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        Exception? current = ex;
        while (current is not null)
        {
            if (current is HttpRequestException or IOException or SocketException or AuthenticationException)
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    private static void LogRetryWarning(int attempt, int maxAttempts, int retryDelayMs, string reason)
    {
        Console.ForegroundColor = ConsoleColor.DarkYellow;
        Console.WriteLine(
            $"[EMAIL][WARN] ส่งอีเมลผ่าน Azure Logic App ไม่สำเร็จ (ครั้งที่ {attempt}/{maxAttempts}): {reason} -> ลองใหม่ใน {retryDelayMs / 1000.0:0.#} วินาที...");
        Console.ResetColor();
    }

    private static string FormatExceptionChain(Exception ex)
    {
        var messages = new List<string>();
        Exception? current = ex;
        while (current is not null)
        {
            if (!string.IsNullOrWhiteSpace(current.Message))
            {
                messages.Add($"{current.GetType().Name}: {current.Message}");
            }
            current = current.InnerException;
        }

        return string.Join(" -> ", messages);
    }

    private static string ResolveValue(string? preferred, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            return preferred.Trim();
        }

        return fallback?.Trim() ?? "";
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
