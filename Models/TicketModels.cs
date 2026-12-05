namespace ServiceNowAutoUpdater.Models;

public sealed class TicketUpdateItem
{
    public required string TicketNumber { get; init; }
    public string? JobName { get; init; }
    public string? ExplicitTableName { get; init; }
    public string? DateFieldName { get; init; }
    public string? ExpectedCurrentState { get; init; }
    public string? TargetState { get; init; }
    public string? DueDate { get; init; }
    public DateTime? TargetDueDateTime { get; init; }
    public int? ExtendDueDateByDays { get; init; }
    public string? WorkNotes { get; init; }

    /// <summary>
    /// เปิดโหมดอ่านคำสั่ง [Resolved] / [Cancel] จากฟิลด์ close_notes เพื่อกดปุ่มปิดหรือยกเลิกเคสอัตโนมัติ
    /// </summary>
    public bool ProcessCloseNotesDirective { get; init; }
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
    public bool IsSuccess { get; init; }
    public bool IsSkipped { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ScreenshotPath { get; init; }
    public DateTimeOffset ProcessedAt { get; init; } = DateTimeOffset.Now;
}
