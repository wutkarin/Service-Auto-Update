namespace ServiceNowAutoUpdater.Models;

public sealed class AppSettings
{
    /// <summary>
    /// Base URL ของ ServiceNow Instance เช่น https://scg.service-now.com
    /// </summary>
    public string ServiceNowBaseUrl { get; set; } = "https://scg.service-now.com";

    /// <summary>
    /// โหมดการทำงานเริ่มต้น:
    /// - "AutomatedJobs"        : รัน Job 1 (Assigned -> Work In Progress + ศุกร์ที่ 2) ตามด้วย Job 2 (ขยายเวลา +7 วัน) สำหรับทุกตารางใน TaskTableTargets
    /// - "ExtendMyDueSoonTasks" : รันเฉพาะ Job 2 สำหรับทุกตารางใน TaskTableTargets
    /// - "FromFile"             : อ่านรายการเคสจากไฟล์ tickets.json หรือ tickets.csv
    /// </summary>
    public string ExecutionMode { get; set; } = "AutomatedJobs";

    /// <summary>
    /// รายการตารางและชื่อฟิลด์วันที่เป้าหมายที่ต้องการให้ทั้ง Job 1 และ Job 2 ทำงาน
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
    /// Job ที่ 1 (ดำเนินการก่อน): ตรวจสอบเคสที่ State = "Assigned" ให้เป็น "Work In Progress"
    /// พร้อมตั้งค่าฟิลด์วันที่เป็นวันศุกร์ที่ 2 ที่จะถึงนับจากวันปัจจุบัน
    /// </summary>
    public AutoStartAssignedTasksSettings AutoStartAssignedTasks { get; set; } = new();

    /// <summary>
    /// Job ที่ 2 (ดำเนินการถัดมา): ดึงเคสที่ Active + Assign หาตัวเอง + ใกล้ครบกำหนดใน 3 วัน มาขยายเวลา +7 วัน
    /// </summary>
    public AutoExtendDueSoonSettings AutoExtendDueSoon { get; set; } = new();

    /// <summary>
    /// โฟลเดอร์สำหรับเก็บ Browser Profile (Cookies, LocalStorage, SSO/MFA Session)
    /// </summary>
    public string UserDataDir { get; set; } = "./playwright-profile";

    /// <summary>
    /// โฟลเดอร์สำหรับเก็บ Error Screenshot และ Log สรุปผล
    /// </summary>
    public string LogDirectory { get; set; } = "./logs";

    /// <summary>
    /// ระบุ Browser Channel เช่น "chrome", "msedge" หรือเว้นว่าง "" เพื่อใช้ Chromium ของ Playwright
    /// </summary>
    public string? BrowserChannel { get; set; } = "chrome";

    /// <summary>
    /// ต้องเป็น false เพื่อให้สามารถกรอก SSO / MFA ด้วยมือได้และมองเห็นการทำงาน
    /// </summary>
    public bool Headless { get; set; } = false;

    /// <summary>
    /// Timeout พื้นฐานสำหรับการค้นหา Element และ Action ต่างๆ (มิลลิวินาที)
    /// </summary>
    public float ActionTimeoutMs { get; set; } = 30_000;

    /// <summary>
    /// ระยะเวลารอให้ Silent SSO / Token Refresh (เช่น เด้งไป login.microsoftonline.com แล้วเด้งกลับเอง) ทำงานเสร็จอัตโนมัติ
    /// ก่อนที่จะถือว่า Session หมดอายุจริงและเปิดหน้าต่างให้ล็อกอินด้วยมือ (มิลลิวินาที)
    /// </summary>
    public float SilentSsoTimeoutMs { get; set; } = 20_000;

    /// <summary>
    /// Timeout สูงสุดในการรอให้ผู้ใช้ล็อกอิน SSO / MFA ด้วยมือจนเสร็จ (มิลลิวินาที)
    /// </summary>
    public float ManualLoginTimeoutMs { get; set; } = 300_000;

    /// <summary>
    /// ไฟล์ Input เริ่มต้น (.json หรือ .csv) สำหรับโหมด FromFile
    /// </summary>
    public string DefaultInputFile { get; set; } = "./tickets.json";

    /// <summary>
    /// คำสำคัญใน URL ที่บ่งชี้ว่าถูก Redirect ไปหน้า Login / SSO / IdP
    /// </summary>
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

    /// <summary>
    /// Mapping ระหว่าง Prefix ของเลขเคส กับชื่อ Table ใน ServiceNow (ใช้ในโหมด FromFile)
    /// </summary>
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

    /// <summary>
    /// ชื่อ Table ใน ServiceNow เช่น "incident_task" หรือ "sc_task"
    /// </summary>
    public string TableName { get; set; } = "incident_task";

    /// <summary>
    /// ชื่อฟิลด์วันที่เป้าหมายของตารางนั้น เช่น "due_date" (สำหรับ incident_task) หรือ "u_estimated_delivery" (สำหรับ sc_task)
    /// </summary>
    public string DateFieldName { get; set; } = "due_date";

    /// <summary>
    /// (ตัวเลือกเสริม) Override SourceState เฉพาะตารางนี้ หากเว้นว่างจะใช้ค่าจาก AutoStartAssignedTasks.SourceState
    /// </summary>
    public string? SourceStateOverride { get; set; }

    /// <summary>
    /// (ตัวเลือกเสริม) Override TargetState เฉพาะตารางนี้ หากเว้นว่างจะใช้ค่าจาก AutoStartAssignedTasks.TargetState
    /// </summary>
    public string? TargetStateOverride { get; set; }
}

public sealed class AutoStartAssignedTasksSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// สถานะต้นทางที่ต้องการค้นหา เช่น "Assigned"
    /// </summary>
    public string SourceState { get; set; } = "Assigned";

    /// <summary>
    /// สถานะปลายทางที่ต้องการเปลี่ยน เช่น "Work In Progress"
    /// </summary>
    public string TargetState { get; set; } = "Work In Progress";

    /// <summary>
    /// ลำดับของวันศุกร์ที่จะถึงนับจากวันปัจจุบัน (2 = วันศุกร์ที่ 2 ที่จะถึง)
    /// </summary>
    public int UpcomingFridayOccurrence { get; set; } = 2;

    /// <summary>
    /// เวลาเป้าหมายในวันศุกร์ (รูปแบบ HH:mm:ss เช่น "17:00:00")
    /// </summary>
    public string DefaultDueTime { get; set; } = "17:00:00";

    /// <summary>
    /// รายชื่อข้อความบนปุ่ม UI Action บน Header ของฟอร์ม กรณีฟิลด์ State เป็น Read-only แล้วใช้ปุ่มกดเปลี่ยนสถานะ
    /// </summary>
    public List<string> StartWorkActionButtonTexts { get; set; } =
    [
        "Work In Progress",
        "Start Work",
        "Set Work In Progress",
        "In Progress",
        "Accept Task",
        "Accept"
    ];

    /// <summary>
    /// ข้อความ Work notes อัตโนมัติ (เว้นว่าง "" ได้หากไม่ต้องการกรอก)
    /// </summary>
    public string? WorkNotesTemplate { get; set; } = "";

    /// <summary>
    /// (ตัวเลือกเสริม) Custom Encoded Query หากต้องการกำหนดเอง
    /// </summary>
    public string? CustomEncodedQuery { get; set; } = "";
}

public sealed class AutoExtendDueSoonSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// ดึงเฉพาะเคสที่จะครบกำหนดภายในกี่วันข้างหน้า (เช่น 3 วัน = 72 ชั่วโมง)
    /// </summary>
    public int DueWithinDays { get; set; } = 3;

    /// <summary>
    /// รวมเคสที่เลยกำหนดไปแล้วด้วยหรือไม่ (false = เฉพาะเคสที่ยังไม่เลยกำหนด)
    /// </summary>
    public bool IncludeOverdue { get; set; } = false;

    /// <summary>
    /// จำนวนวันที่ต้องการต่ออายุออกไป (เช่น 7 วัน = 1 สัปดาห์)
    /// </summary>
    public int ExtendByDays { get; set; } = 7;

    /// <summary>
    /// ถามยืนยัน (Y/N) ใน Console ก่อนเริ่มอัปเดตหรือไม่ (false = อัปเดตอัตโนมัติทันที)
    /// </summary>
    public bool RequireConfirmation { get; set; } = false;

    /// <summary>
    /// ข้อความ Work notes อัตโนมัติเมื่อต่ออายุ (เว้นว่าง "" ได้หากไม่ต้องการเพิ่ม Work notes)
    /// รองรับตัวแปร {OldDueDate} และ {NewDueDate}
    /// </summary>
    public string? WorkNotesTemplate { get; set; } = "";

    /// <summary>
    /// (ตัวเลือกเสริม) Custom Encoded Query หากต้องการกำหนดเอง
    /// </summary>
    public string? CustomEncodedQuery { get; set; } = "";
}
