namespace ServiceNowAutoUpdater.Helpers;

/// <summary>
/// รวม CSS Selectors / Locators ทั้งหมดของ ServiceNow (Classic UI &amp; Next Experience Polaris UI)
/// เพื่อให้ปรับแก้ได้จากจุดเดียวหากองค์กรมีการ Customize หน้าฟอร์ม
/// </summary>
public static class ServiceNowLocators
{
    public const string AuthenticatedShellSelector =
        "sn-polaris-header, now-global-header, iframe#gsft_main, #gsft_nav, [aria-label='All']";

    public const string LocalLoginFormSelector =
        "input#user_name, form#loginPage, button#sysverb_login";

    public const string MainFormIframeSelector = "iframe#gsft_main";

    public const string RecordSysIdInputSelector = "input#sys_uniqueValue";

    public const string UpdateButtonSelector =
        "button#sysverb_update, button#sysverb_update_bottom";

    public const string FormErrorBannerSelector =
        ".outputmsg_error, .notification-error, [role='alert'].outputmsg_error, .fieldmsg.notification-error";

    public static string GetReadonlyNumberSelector(string tableName) =>
        $"input[id='sys_readonly.{tableName}.number'], input[id='{tableName}.number']";

    public static string GetStateDropdownSelector(string tableName) =>
        $"select[id='{tableName}.state'], select[name='{tableName}.state']";

    /// <summary>
    /// คืนค่า Selector ของฟิลด์วันที่ตามชื่อ Table และชื่อฟิลด์
    /// เช่น incident_task + due_date -> input[id='incident_task.due_date']
    /// หรือ sc_task + u_estimated_delivery -> input[id='sc_task.u_estimated_delivery']
    /// </summary>
    public static string GetDateFieldInputSelector(string tableName, string dateFieldName) =>
        $"input[id='{tableName}.{dateFieldName}'], input[name='{tableName}.{dateFieldName}']";

    /// <summary>
    /// คืนค่า Selector ของช่อง Close notes / Resolution notes เช่น textarea[id='incident_task.close_notes']
    /// </summary>
    public static string GetCloseNotesFieldSelector(string tableName, string closeNotesFieldName) =>
        $"textarea[id='{tableName}.{closeNotesFieldName}'], input[id='{tableName}.{closeNotesFieldName}'], [name='{tableName}.{closeNotesFieldName}']";

    public static string GetWorkNotesTextareaSelector(string tableName) =>
        $"textarea#activity-stream-work_notes-textarea, textarea[id='{tableName}.work_notes']";

    public const string CombinedJournalTextareaSelector = "textarea#activity-stream-textarea";
    public const string CombinedWorkNotesCheckboxSelector = "input#work_notes-input";

    public static string GetListContainerReadySelector(string tableName) =>
        $"table[id='{tableName}_table'], table.data_list_table, .list2_no_records";

    public const string ListNextPageButtonSelector = "button[name='vcr_next']";
}
