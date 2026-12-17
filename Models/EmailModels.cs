namespace ServiceNowAutoUpdater.Models;

/// <summary>
/// Payload สำหรับยิงเข้า Azure Logic App HTTP Trigger (ตรงตาม Schema ของ Workflow)
/// </summary>
public sealed class LogicAppEmailRequest
{
    public string Tos { get; set; } = "";
    public string Ccs { get; set; } = "";
    public string Bccs { get; set; } = "";
    public string From { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Html { get; set; } = "";
    public List<LogicAppEmailAttachment> Attachments { get; set; } = [];
}

/// <summary>
/// โครงสร้างไฟล์แนบตามมาตรฐาน Office 365 Send an email (V2)
/// </summary>
public sealed class LogicAppEmailAttachment
{
    public required string Name { get; init; }
    public required string ContentBytes { get; init; }

    public static LogicAppEmailAttachment FromBytes(string fileName, byte[] content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(content);

        return new LogicAppEmailAttachment
        {
            Name = Path.GetFileName(fileName),
            ContentBytes = Convert.ToBase64String(content)
        };
    }

    public static async Task<LogicAppEmailAttachment> FromFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"ไม่พบไฟล์แนบ: {filePath}", filePath);
        }

        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        return FromBytes(Path.GetFileName(filePath), bytes);
    }
}

public sealed class EmailSendResult
{
    public bool IsSuccess { get; init; }
    public int? StatusCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ResponseBody { get; init; }
}
