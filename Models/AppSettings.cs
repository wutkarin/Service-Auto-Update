namespace ServiceNowAutoUpdater.Models;

public sealed class AppSettings
{
    public string ServiceNowBaseUrl { get; set; } = "https://scg.service-now.com";

    /// <summary>
    /// โหมดการทำงานเริ่มต้น:
    /// - "AutomatedJobs"        : รันครบทุก Job อัตโนมัติตามลำดับ (Job 1: รับงานใหม่ -> Job 2: ปิด/ยกเลิกเคส UAT ค้างเกิน 7 วัน -> Job 3: ต่อเวลาเคสใกล้ครบกำหนด)
    /// - "ExtendMyDueSoonTasks" : รันเฉพาะโหมดต่อเวลาเคสใกล้ครบกำหนดอย่างเดียว
    /// - "FromFile"             : อ่านรายการเคสจากไฟล์ tickets.json หรือ tickets.csv
    /// </summary>
    public string ExecutionMode { get; set; } = "AutomatedJobs";

    /// <summary>
    /// รายการตารางและชื่อฟิลด์วันที่เป้าหมายสำหรับ Job รับงานใหม่ และ Job ขยายเวลา
    /// </summary>
    public List<TaskTableTargetSettings> TaskTableTargets { get; set; } =
    [
        new TaskTableTargetSettings
        {
            Enabled = true,
            TableName = "incident_task",
            DateFieldName = "due_date"
        },
        new TaskTableTargetSettings
        {
            Enabled = true,
            TableName = "sc_task",
            DateFieldName = "u_estimated_delivery"
        }
    ];

    /// <summary>
    /// Job ที่ 1: ตรวจสอบเคสที่ State = "Assigned" ให้เป็น "Work In Progress" + วันศุกร์ที่ 2 ที่จะถึง
    /// </summary>
    public AutoStartAssignedTasksSettings AutoStartAssignedTasks { get; set; } = new();

    /// <summary>
    /// Job ที่ 2 (รันก่อนต่อเวลา Due Date): ตรวจสอบ incident_task ที่ Assign หาฉัน + State = "UAT" + ไม่มีการอัปเดตเกิน 7 วัน
    /// อ่านคำสั่งจาก close_notes ("[Resolved] ..." -> resolved_incident, "[Cancel] ..." -> cancel_incident_task)
    /// </summary>
    public AutoCloseStaleUatTasksSettings AutoCloseStaleUatTasks { get; set; } = new();

    /// <summary>
    /// Job ที่ 3: ดึงเคสที่ Active + Assign หาฉัน + ใกล้ครบกำหนดใน 3 วัน มาขยายเวลา +7 วัน
    /// </summary>
    public AutoExtendDueSoonSettings AutoExtendDueSoon { get; set; } = new();

    public string UserDataDir { get; set; } = "./playwright-profile";

    public string LogDirectory { get; set; } = "./logs";

    public string? BrowserChannel { get; set; } = "chrome";

    public bool Headless { get; set; } = false;

    public float ActionTimeoutMs { get; set; } = 30_000;

    public float SilentSsoTimeoutMs { get; set; } = 20_000;

    public float ManualLoginTimeoutMs { get; set; } = 300_000;

    public string DefaultInputFile { get; set; } = "./tickets.json";

    public List<string> LoginRedirectKeywords { get; set; } =
    [
        "login",
        "login.do",
        "external_logout_complete.do",
        "microsoftonline",
        "sso",
        "saml",
        "okta",
        "auth0",
        "adfs",
        "oauth2"
    ];

    public Dictionary<string, string> TicketPrefixTableMap { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ITASK"] = "incident_task",
        ["SCTASK"] = "sc_task",
        ["CTASK"] = "sc_task",
        ["TASK"] = "sc_task",
        ["INC"] = "incident",
        ["RITM"] = "sc_req_item",
        ["REQ"] = "sc_request",
        ["CHG"] = "change_request",
        ["PRB"] = "problem"
    };
}

public sealed class TaskTableTargetSettings
{
    public bool Enabled { get; set; } = true;
    public string TableName { get; set; } = "incident_task";
    public string DateFieldName { get; set; } = "due_date";
    public string? SourceStateOverride { get; set; }
    public string? TargetStateOverride { get; set; }
}

public sealed class AutoStartAssignedTasksSettings
{
    public bool Enabled { get; set; } = true;
    public string SourceState { get; set; } = "Assigned";
    public string TargetState { get; set; } = "Work In Progress";
    public int UpcomingFridayOccurrence { get; set; } = 2;
    public string DefaultDueTime { get; set; } = "17:00:00";

    public List<string> StartWorkActionButtonTexts { get; set; } =
    [
        "Work In Progress",
        "Start Work",
        "Set Work In Progress",
        "In Progress",
        "Accept Task",
        "Accept"
    ];

    public string? WorkNotesTemplate { get; set; } = "";
    public string? CustomEncodedQuery { get; set; } = "";
}

public sealed class AutoCloseStaleUatTasksSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// ตารางที่ต้องการตรวจสอบ เช่น "incident_task"
    /// </summary>
    public string TableName { get; set; } = "incident_task";

    /// <summary>
    /// สถานะที่ต้องการตรวจสอบ เช่น "UAT"
    /// </summary>
    public string UatState { get; set; } = "UAT";

    /// <summary>
    /// จำนวนวันที่ไม่มีการอัปเดต (sys_updated_on เก่ากว่า N วัน) เช่น 7 วัน
    /// </summary>
    public int InactiveForDays { get; set; } = 7;

    /// <summary>
    /// ชื่อฟิลด์ที่ใช้อ่านเงื่อนไข [Resolved] / [Cancel] เช่น "close_notes"
    /// </summary>
    public string CloseNotesFieldName { get; set; } = "close_notes";

    /// <summary>
    /// คำนำหน้าใน close_notes สำหรับสั่ง Resolve เคส
    /// </summary>
    public string ResolvePrefix { get; set; } = "[Resolved]";

    /// <summary>
    /// คำนำหน้าใน close_notes สำหรับสั่ง Cancel เคส
    /// </summary>
    public string CancelPrefix { get; set; } = "[Cancel]";

    /// <summary>
    /// ตัดคำนำหน้า [Resolved] / [Cancel] ออกให้เหลือเฉพาะเนื้อหาจริงก่อนกดปุ่มบันทึก
    /// </summary>
    public bool StripPrefixBeforeSave { get; set; } = true;

    /// <summary>
    /// รายชื่อ id / action_name หรือข้อความบนปุ่มสำหรับสั่ง Resolve เคส
    /// </summary>
    public List<string> ResolveActionIdentifiers { get; set; } =
    [
        "resolved_incident",
        "resolve_incident",
        "resolve_incident_task",
        "Resolve Incident Task",
        "Resolve"
    ];

    /// <summary>
    /// รายชื่อ id / action_name หรือข้อความบนปุ่มสำหรับสั่ง Cancel เคส
    /// </summary>
    public List<string> CancelActionIdentifiers { get; set; } =
    [
        "cancel_incident_task",
        "cancel_task",
        "cancel_incident",
        "Cancel Task",
        "Cancel Incident Task",
        "Cancel"
    ];

    public string? CustomEncodedQuery { get; set; } = "";
}

public sealed class AutoExtendDueSoonSettings
{
    public bool Enabled { get; set; } = true;
    public int DueWithinDays { get; set; } = 3;
    public bool IncludeOverdue { get; set; } = false;
    public int ExtendByDays { get; set; } = 7;
    public bool RequireConfirmation { get; set; } = false;
    public string? WorkNotesTemplate { get; set; } = "";
    public string? CustomEncodedQuery { get; set; } = "";
}
