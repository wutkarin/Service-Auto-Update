namespace ServiceNowAutoUpdater.Models;

public sealed class TicketUpdateItem
{
    public required string TicketNumber { get; init; }

    /// <summary>
    /// ชื่อ Job เช่น "Job1_AssignedToWIP (incident_task)" หรือ "Job2_ExtendDate (sc_task)"
    /// </summary>
    public string? JobName { get; init; }

    /// <summary>
    /// ระบุชื่อตารางตรงๆ (เช่น "incident_task" หรือ "sc_task") หากไม่ระบุจะแยกจาก Prefix ของเลขเคส
    /// </summary>
    public string? ExplicitTableName { get; init; }

    /// <summary>
    /// ชื่อฟิลด์วันที่เป้าหมาย เช่น "due_date" หรือ "u_estimated_delivery"
    /// (หากไม่ระบุ จะดึงตามตารางที่ตั้งค่าใน TaskTableTargets หรือใช้ค่าเริ่มต้น "due_date")
    /// </summary>
    public string? DateFieldName { get; init; }

    /// <summary>
    /// สถานะต้นทางที่คาดหวัง (ถ้าตั้งค่าไว้ ระบบจะตรวจบนฟอร์มก่อนว่ายังเป็นสถานะนี้อยู่จริง เช่น "Assigned")
    /// </summary>
    public string? ExpectedCurrentState { get; init; }

    /// <summary>
    /// สถานะที่ต้องการเปลี่ยน เช่น "Work In Progress"
    /// </summary>
    public string? TargetState { get; init; }

    /// <summary>
    /// ค่าวันที่ที่ต้องการระบุเป็นข้อความตรงๆ เช่น "2026-12-18 17:00:00"
    /// </summary>
    public string? DueDate { get; init; }

    /// <summary>
    /// วันที่เป้าหมายแบบ DateTime (ระบบจะจัด Format ตามชนิดฟิลด์ Date/DateTime และโปรไฟล์ผู้ใช้บนฟอร์มอัตโนมัติ)
    /// </summary>
    public DateTime? TargetDueDateTime { get; init; }

    /// <summary>
    /// จำนวนวันที่ต้องการบวกเพิ่มจากค่าวันที่เดิมบนฟอร์มอัตโนมัติ (เช่น 7 = ต่อออกไป 1 สัปดาห์)
    /// </summary>
    public int? ExtendDueDateByDays { get; init; }

    /// <summary>
    /// ข้อความบันทึกในช่อง Work notes (ถ้ามี)
    /// </summary>
    public string? WorkNotes { get; init; }
}

public sealed class DiscoveredTicketSummary
{
    public required string TicketNumber { get; init; }
    public string? ListDisplayedState { get; init; }
    public string? ListDisplayedDateValue { get; init; }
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
    public string? PreviousDueDate { get; init; }
    public string? DueDate { get; init; }
    public bool IsSuccess { get; init; }
    public bool IsSkipped { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ScreenshotPath { get; init; }
    public DateTimeOffset ProcessedAt { get; init; } = DateTimeOffset.Now;
}
