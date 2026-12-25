namespace ServiceNowAutoUpdater.Models;

public sealed class TicketUpdateItem
{
    public required string TicketNumber { get; init; }
    public string? JobName { get; init; }
    public string? ExplicitTableName { get; init; }
    public string? DateFieldName { get; init; }
    public string? ExpectedCurrentState { get; init; }
    public IReadOnlyList<string>? ExpectedCurrentStates { get; init; }
    public string? TargetState { get; init; }
    public string? DueDate { get; init; }
    public DateTime? TargetDueDateTime { get; init; }
    public int? ExtendDueDateByDays { get; init; }
    public string? WorkNotes { get; init; }
    public string? ShortDescription { get; init; }

    /// <summary>
    /// เปิดโหมดอ่านคำสั่ง [Resolved] / [Cancel] จากฟิลด์ close_notes เพื่อกดปุ่มปิดหรือยกเลิกเคสอัตโนมัติ
    /// </summary>
    public bool ProcessCloseNotesDirective { get; init; }

    /// <summary>
    /// เปิดโหมด Job 4 (วันศุกร์): ตรวจสอบว่ามี Work notes วันนี้แล้วหรือยัง ถ้ายังไม่มีให้ Cursor CLI สร้าง Work notes ประจำสัปดาห์แล้วบันทึก
    /// </summary>
    public bool ProcessFridayWorkNotesUpdate { get; init; }

    /// <summary>
    /// โหมด Dry-Run: ดึงข้อมูลและสร้าง Work notes เพื่อแสดงตัวอย่างเท่านั้น โดยไม่กรอกและไม่กดบันทึกบน ServiceNow
    /// </summary>
    public bool DryRun { get; init; }

    /// <summary>
    /// ดึงข้อมูลรายละเอียดเคส (Short Description, Description, Raised By, Raised For และอีเมล) เพื่อใช้ Draft Email แจ้งรับทราบปัญหา
    /// </summary>
    public bool ExtractNotificationContext { get; init; }
}

public sealed class TicketNotificationContext
{
    public bool? IsMainTask { get; init; }
    public string? IncidentNumber { get; init; }
    public string? ShortDescription { get; init; }
    public string? Description { get; init; }
    public string? RaisedByName { get; init; }
    public string? RaisedByEmail { get; init; }
    public string? RaisedForName { get; init; }
    public string? RaisedForEmail { get; init; }
    public string? AssignedToName { get; init; }
    public string? AssignedToEmail { get; init; }
    public string? TicketUrl { get; init; }
}

public sealed class DiscoveredTicketSummary
{
    public required string TicketNumber { get; init; }
    public string? ListDisplayedState { get; init; }
    public string? ListDisplayedDateValue { get; init; }
    public string? ListDisplayedUpdatedOn { get; init; }
    public string? ShortDescription { get; init; }
}

public sealed class TicketUpdateResult
{
    public string? JobName { get; init; }
    public required string TicketNumber { get; init; }
    public required string TableName { get; init; }
    public string? DateFieldName { get; init; }
    public string? PreviousState { get; init; }
    public string? TargetState { get; init; }
    public string? AppliedAction { get; init; }
    public string? PreviousDueDate { get; init; }
    public string? DueDate { get; init; }
    public string? WorkNotesAdded { get; init; }
    public bool IsSuccess { get; init; }
    public bool IsSkipped { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ScreenshotPath { get; init; }
    public TicketNotificationContext? NotificationContext { get; init; }
    public bool AcknowledgmentEmailSent { get; set; }
    public string? AcknowledgmentEmailTo { get; set; }
    public string? AcknowledgmentEmailBcc { get; set; }
    public string? AcknowledgmentEmailSubject { get; set; }
    public string? AcknowledgmentEmailDraftPath { get; set; }
    public string? AcknowledgmentEmailError { get; set; }
    public bool ErrorNotificationEmailSent { get; set; }
    public string? ErrorNotificationEmailTo { get; set; }
    public string? ErrorNotificationEmailError { get; set; }
    public DateTimeOffset ProcessedAt { get; init; } = DateTimeOffset.Now;
}
