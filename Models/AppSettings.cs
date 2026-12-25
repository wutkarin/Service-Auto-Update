namespace ServiceNowAutoUpdater.Models;

public sealed class AppSettings
{
    public string ServiceNowBaseUrl { get; set; } = "https://scg.service-now.com";

    /// <summary>
    /// โหมดการทำงานเริ่มต้น:
    /// - "AutomatedJobs"        : รันครบทุก Job อัตโนมัติตามลำดับ (Job 1: รับงานใหม่ -> Job 2: ปิด/ยกเลิกเคส UAT ค้างเกิน 7 วัน -> Job 3: ต่อเวลาเคสใกล้ครบกำหนด -> Job 4: อัปเดต Work notes ประจำวันศุกร์)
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

    /// <summary>
    /// Job ที่ 4 (ทำงานเฉพาะวันศุกร์): อัปเดต Work notes ประจำสัปดาห์ด้วย Cursor CLI
    /// สำหรับเคส incident_task และ sc_task ที่สถานะเป็น Work In Progress หรือ Pending (ข้ามหากมี Work notes ในวันศุกร์นั้นแล้ว)
    /// </summary>
    public AutoFridayWorkNotesSettings AutoFridayWorkNotes { get; set; } = new();

    /// <summary>
    /// ตั้งค่าการส่งอีเมลผ่าน Azure Logic App (HTTP Request Trigger -> Office 365 Send an email V2)
    /// </summary>
    public EmailNotificationSettings EmailNotification { get; set; } = new();

    public string UserDataDir { get; set; } = "./playwright-profile";

    public string LogDirectory { get; set; } = "./logs";

    public string? BrowserChannel { get; set; } = "chrome";

    public bool Headless { get; set; } = false;

    public float ActionTimeoutMs { get; set; } = 30_000;

    /// <summary>
    /// ระยะเวลา Timeout สำหรับการโหลดหน้าเว็บ ServiceNow (page.GotoAsync / iframe#gsft_main) หน่วยมิลลิวินาที
    /// </summary>
    public float NavigationTimeoutMs { get; set; } = 60_000;

    /// <summary>
    /// จำนวนครั้งสูงสุดในการลองโหลดหน้าใหม่เมื่อเกิด Navigation Timeout
    /// </summary>
    public int NavigationMaxRetries { get; set; } = 3;

    public float SilentSsoTimeoutMs { get; set; } = 20_000;

    public float ManualLoginTimeoutMs { get; set; } = 300_000;

    public string DefaultInputFile { get; set; } = "./tickets.json";

    /// <summary>
    /// ให้ Cursor CLI ช่วยคิดและเพิ่ม Work notes ลงใน Task อัตโนมัติทุกการดำเนินการ (Job 1, Job 2, Job 3 และ File Mode) เมื่อไม่ได้ระบุ WorkNotes เอง
    /// </summary>
    public bool AutoGenerateWorkNotesWithCursor { get; set; } = true;

    /// <summary>
    /// วันหยุดพิเศษเพิ่มเติมของไทยหรือบริษัท (รูปแบบ "yyyy-MM-dd" เช่น "2026-12-30") นอกเหนือจากวันหยุดนักขัตฤกษ์ไทยในระบบ
    /// </summary>
    public List<string> AdditionalThaiHolidays { get; set; } = [];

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

    /// <summary>
    /// ตั้งค่าการให้ Cursor CLI ช่วย Draft Email และส่งแจ้ง Raised By / Raised For อัตโนมัติหลัง Job 1 รับงานสำเร็จ
    /// </summary>
    public Job1AcknowledgmentEmailSettings AcknowledgmentEmail { get; set; } = new();
}

public sealed class Job1AcknowledgmentEmailSettings
{
    /// <summary>
    /// เปิด/ปิดการให้ AI ช่วย Draft Email และส่งผ่าน LogicAppEmailService หลัง Job 1 อัปเดตเคสสำเร็จ
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// ผู้ให้บริการ AI ที่ใช้สำหรับ Draft Email และ Work notes:
    /// - "CursorCli"                   : ใช้ Cursor CLI (`agent`) อย่างเดียว
    /// - "CopilotCli"                  : ใช้ GitHub Copilot CLI อย่างเดียว
    /// - "OpenAiApi"                   : ใช้ OpenAI-compatible HTTP API อย่างเดียว
    /// - "CursorCliWithOpenAiFallback" : ลอง Cursor CLI ก่อน หากล้มเหลวหรือชน Limit ให้สลับไปใช้ OpenAI-compatible API อัตโนมัติ
    /// </summary>
    public string AiProvider { get; set; } = "CursorCli";

    /// <summary>
    /// ชื่อคำสั่งหรือพาธของ Cursor CLI (ค่าเริ่มต้น "agent")
    /// </summary>
    public string CursorCliPath { get; set; } = "agent";

    /// <summary>
    /// ชื่อคำสั่งหรือพาธของ GitHub Copilot CLI
    /// </summary>
    public string CopilotCliPath { get; set; } = "copilot";

    /// <summary>
    /// โมเดลสำหรับ Copilot CLI (เว้นว่างเพื่อใช้ค่าเริ่มต้น)
    /// </summary>
    public string? CopilotModel { get; set; } = "";

    /// <summary>
    /// ระยะเวลารอ Copilot CLI สร้างผลลัพธ์ (วินาที)
    /// </summary>
    public int CopilotTimeoutSeconds { get; set; } = 90;

    /// <summary>
    /// ระบุโมเดลที่ต้องการให้ Cursor CLI ใช้ (เว้นว่างเพื่อใช้ค่าเริ่มต้นของ Cursor)
    /// </summary>
    public string? Model { get; set; } = "";

    /// <summary>
    /// Base URL ของ OpenAI-compatible API (เช่น "http://127.0.0.1:20128/v1")
    /// </summary>
    public string? OpenAiBaseUrl { get; set; } = "";

    /// <summary>
    /// API Key สำหรับ Authorization: Bearer {OpenAiApiKey}
    /// </summary>
    public string? OpenAiApiKey { get; set; } = "";

    /// <summary>
    /// ชื่อโมเดลสำหรับ OpenAI-compatible API (หากเว้นว่าง ระบบจะเรียก GET /models เพื่อเลือกโมเดลแรกให้อัตโนมัติ)
    /// </summary>
    public string? OpenAiModel { get; set; } = "";

    /// <summary>
    /// ระยะเวลา Timeout สำหรับรอ Cursor CLI สร้าง Draft Email (วินาที)
    /// </summary>
    public int CursorTimeoutSeconds { get; set; } = 90;

    /// <summary>
    /// หาก Cursor CLI ล้มเหลวหรือ Timeout ให้ใช้เทมเพลตภาษาไทยมาตรฐานแทนหรือไม่
    /// </summary>
    public bool FallbackToTemplateOnError { get; set; } = true;

    /// <summary>
    /// บันทึกสำเนา Draft Email ลงโฟลเดอร์ logs/email-drafts ไว้ตรวจสอบย้อนหลังหรือไม่
    /// </summary>
    public bool SaveDraftCopy { get; set; } = true;

    /// <summary>
    /// ชื่อทีม/ผู้ส่งที่ใช้ลงท้ายในอีเมล
    /// </summary>
    public string TeamSignature { get; set; } = "ทีมสนับสนุนระบบ (IT Support Team)";

    /// <summary>
    /// ส่งอีเมลเฉพาะเคสที่ติ๊ก Checkbox "Main Task" เป็น true เท่านั้น
    /// </summary>
    public bool RequireMainTask { get; set; } = true;

    /// <summary>
    /// รายชื่อฟิลด์ Checkbox "Main Task" บนฟอร์ม ServiceNow (หากไม่พบจะค้นหาจาก Label "Main Task" อัตโนมัติ)
    /// </summary>
    public List<string> MainTaskFieldNames { get; set; } =
    [
        "u_main_task",
        "main_task"
    ];

    /// <summary>
    /// รายชื่อฟิลด์บนฟอร์ม ServiceNow ที่ใช้ค้นหา "Raised By" (ระบบจะค้นหาจาก Label "Raised By" บนหน้าฟอร์มก่อนเป็นอันดับแรก)
    /// </summary>
    public List<string> RaisedByFieldNames { get; set; } =
    [
        "u_raised_by",
        "incident.u_raised_by",
        "incident.opened_by",
        "request_item.u_raised_by",
        "request_item.opened_by",
        "request.opened_by",
        "opened_by"
    ];

    /// <summary>
    /// รายชื่อฟิลด์บนฟอร์ม ServiceNow ที่ใช้ค้นหา "Raised For" (ระบบจะค้นหาจาก Label "Raised For" บนหน้าฟอร์มก่อนเป็นอันดับแรก)
    /// </summary>
    public List<string> RaisedForFieldNames { get; set; } =
    [
        "u_raised_for",
        "incident.u_raised_for",
        "incident.caller_id",
        "sc_req_item.request.requested_for",
        "request_item.request.requested_for",
        "request_item.u_raised_for",
        "request_item.requested_for",
        "request.requested_for",
        "requested_for",
        "caller_id"
    ];

    /// <summary>
    /// อีเมล CC เพิ่มเติม (คั่นด้วย ;)
    /// </summary>
    public string Ccs { get; set; } = "";

    /// <summary>
    /// เพิ่มอีเมลของ Assigned To เข้าช่อง BCC โดยอัตโนมัติ
    /// </summary>
    public bool BccAssignedTo { get; set; } = true;

    /// <summary>
    /// อีเมล BCC เพิ่มเติม (คั่นด้วย ;)
    /// </summary>
    public string Bccs { get; set; } = "";

    /// <summary>
    /// (สำหรับทดสอบ) หากระบุค่าไว้ จะส่งอีเมลไปยังที่อยู่นี้แทน Raised By / Raised For จริง
    /// </summary>
    public string OverrideTos { get; set; } = "";

    /// <summary>
    /// อีเมลสำรองกรณีไม่สามารถดึงอีเมลของ Raised By / Raised For จาก ServiceNow ได้
    /// </summary>
    public string FallbackTos { get; set; } = "";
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

public sealed class AutoFridayWorkNotesSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// วันในสัปดาห์ที่ให้ Job 4 ทำงาน (ค่าเริ่มต้น "Friday")
    /// </summary>
    public string TargetDayOfWeek { get; set; } = "Friday";

    /// <summary>
    /// สถานะของเคสที่ต้องการอัปเดต Work notes ประจำสัปดาห์
    /// </summary>
    public List<string> TargetStates { get; set; } =
    [
        "Work In Progress",
        "Pending"
    ];

    /// <summary>
    /// ข้ามเคสทันทีหากตรวจพบว่ามีการบันทึก Work notes ในวันศุกร์ที่รันแล้ว
    /// </summary>
    public bool SkipIfWorkNotesAddedToday { get; set; } = true;

    /// <summary>
    /// รายชื่อฟิลด์ State reason บนฟอร์ม ServiceNow (ระบบจะค้นหาจาก Label "State reason" เพิ่มเติมด้วย)
    /// </summary>
    public List<string> StateReasonFieldNames { get; set; } =
    [
        "u_state_reason",
        "state_reason",
        "hold_reason",
        "pending_reason",
        "u_pending_reason",
        "u_hold_reason",
        "u_reason"
    ];

    /// <summary>
    /// ข้อความบริบทหรือสถานการณ์ปัจจุบันเพิ่มเติมที่จะส่งให้ Cursor CLI นำไปประกอบการเขียน Work notes ประจำวันศุกร์
    /// (เช่น "ช่วงนี้ติดงานเร่งด่วนเกี่ยวกับ Cyber Security" — เว้นว่างหากไม่มี)
    /// </summary>
    public string? AdditionalContextNote { get; set; } = "";

    /// <summary>
    /// โฟลเดอร์ที่เก็บไฟล์ Timesheet (.xlsx เช่น Timesheet_16Dec2026.xlsx)
    /// ระบบจะเลือกไฟล์ของ Period ล่าสุดโดยอัตโนมัติและส่งเนื้อหาให้ Cursor CLI ใช้ประกอบการคิด Work notes ประจำวันศุกร์
    /// </summary>
    public string? TimesheetFolderPath { get; set; } = "";

    public string? CustomEncodedQuery { get; set; } = "";
}

public sealed class EmailNotificationSettings
{
    /// <summary>
    /// เปิด/ปิดการส่งอีเมลแจ้งเตือนหลังทำงานเสร็จ
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// HTTP POST URL ของ Azure Logic App Trigger (คัดลอกจากหน้า Logic App Designer -> HTTP Trigger)
    /// </summary>
    public string LogicAppUrl { get; set; } = "";

    /// <summary>
    /// อีเมลผู้ส่ง (ถ้ามี)
    /// </summary>
    public string From { get; set; } = "";

    /// <summary>
    /// อีเมลผู้รับหลัก คั่นหลายอีเมลด้วยเครื่องหมาย ; (เช่น "a@company.com;b@company.com")
    /// </summary>
    public string Tos { get; set; } = "";

    /// <summary>
    /// อีเมลผู้รับสำเนา (CC) คั่นด้วย ;
    /// </summary>
    public string Ccs { get; set; } = "";

    /// <summary>
    /// อีเมลผู้รับสำเนาลับ (BCC) คั่นด้วย ;
    /// </summary>
    public string Bccs { get; set; } = "";

    /// <summary>
    /// คำนำหน้าหัวข้ออีเมล
    /// </summary>
    public string SubjectPrefix { get; set; } = "[ServiceNow Auto-Updater]";

    /// <summary>
    /// ส่งอีเมลแม้จะไม่มีรายการเคสที่ถูกอัปเดตในรอบนั้นหรือไม่
    /// </summary>
    public bool SendWhenNoTicketsUpdated { get; set; } = false;

    /// <summary>
    /// แนบไฟล์ summary_*.json ไปกับอีเมลด้วยหรือไม่
    /// </summary>
    public bool AttachSummaryJson { get; set; } = false;

    /// <summary>
    /// ส่งอีเมลแจ้งเตือนไปยัง Assigned To อัตโนมัติเมื่อการอัปเดตเคสเกิด Error (ใช้ LogicAppUrl แม้ EmailNotification.Enabled จะเป็น false)
    /// </summary>
    public bool NotifyAssignedToOnError { get; set; } = true;

    /// <summary>
    /// แนบภาพหน้าจอ (error_*.png) ไปกับอีเมลแจ้งเตือน Error ด้วยหรือไม่
    /// </summary>
    public bool AttachErrorScreenshot { get; set; } = true;

    /// <summary>
    /// ระยะเวลา Timeout สำหรับยิง HTTP ไปยัง Logic App (วินาที)
    /// </summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// จำนวนครั้งสูงสุดในการลองส่งอีเมลผ่าน Azure Logic App เมื่อเกิด Error ชั่วคราว (เช่น SSL/Socket/Network/Timeout/HTTP 5xx)
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// ระยะเวลาหน่วงเริ่มต้นก่อนลองส่งอีเมลใหม่ (มิลลิวินาที) และเพิ่มขึ้นตามจำนวนครั้งที่ลอง
    /// </summary>
    public int RetryDelayMs { get; set; } = 2000;
}
