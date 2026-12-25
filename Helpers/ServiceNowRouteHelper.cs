using ServiceNowAutoUpdater.Models;

namespace ServiceNowAutoUpdater.Helpers;

public static class ServiceNowRouteHelper
{
    /// <summary>
    /// sys_id มาตรฐานของ Dynamic Filter Option "Me" (gs.getUserID()) ใน ServiceNow ทุก Instance
    /// </summary>
    private const string DynamicMeFilterSysId = "90d1921e5f510100a9ad2572f2b477fe";

    public static string ResolveTableName(string ticketNumber, IReadOnlyDictionary<string, string> prefixMap)
    {
        if (string.IsNullOrWhiteSpace(ticketNumber))
        {
            throw new ArgumentException("TicketNumber ต้องไม่เป็นค่าว่าง", nameof(ticketNumber));
        }

        var normalizedTicket = ticketNumber.Trim();

        foreach (var (prefix, tableName) in prefixMap.OrderByDescending(kvp => kvp.Key.Length))
        {
            if (normalizedTicket.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return tableName;
            }
        }

        throw new InvalidOperationException(
            $"ไม่สามารถระบุชื่อ Table จากเลขเคส '{normalizedTicket}' ได้ กรุณาเพิ่ม Prefix ลงใน TicketPrefixTableMap ใน appsettings.json");
    }

    public static string ResolveDateFieldName(string tableName, IEnumerable<TaskTableTargetSettings> targets)
    {
        var match = targets.FirstOrDefault(t =>
            string.Equals(t.TableName?.Trim(), tableName, StringComparison.OrdinalIgnoreCase));

        return !string.IsNullOrWhiteSpace(match?.DateFieldName)
            ? match.DateFieldName.Trim()
            : "due_date";
    }

    public static string BuildTicketDirectUrl(string baseUrl, string tableName, string ticketNumber)
    {
        var cleanBaseUrl = baseUrl.TrimEnd('/');
        var encodedQuery = Uri.EscapeDataString($"number={ticketNumber.Trim()}");
        var relativeUri = $"{tableName}.do?sysparm_query={encodedQuery}";

        return $"{cleanBaseUrl}/nav_to.do?uri={Uri.EscapeDataString(relativeUri)}";
    }

    /// <summary>
    /// สร้าง Encoded Query สำหรับ Job 1: ดึงเคสที่ Active = true และ Assigned to = Me
    /// </summary>
    public static string BuildMyActiveTasksEncodedQuery(AutoStartAssignedTasksSettings options)
    {
        if (!string.IsNullOrWhiteSpace(options.CustomEncodedQuery))
        {
            return options.CustomEncodedQuery.Trim();
        }

        return $"active=true^assigned_toDYNAMIC{DynamicMeFilterSysId}^ORDERBYsys_created_on";
    }

    /// <summary>
    /// สร้าง Encoded Query สำหรับ Job 4 (วันศุกร์): ดึงเคสที่ Active = true และ Assigned to = Me
    /// </summary>
    public static string BuildFridayWorkNotesEncodedQuery(AutoFridayWorkNotesSettings options)
    {
        if (!string.IsNullOrWhiteSpace(options.CustomEncodedQuery))
        {
            return options.CustomEncodedQuery.Trim();
        }

        return $"active=true^assigned_toDYNAMIC{DynamicMeFilterSysId}^ORDERBYsys_created_on";
    }

    /// <summary>
    /// สร้าง Encoded Query สำหรับดึงเคสที่ Active = true, Assigned to = Me และไม่มีการอัปเดตเกิน InactiveForDays วัน
    /// (sys_updated_on เก่ากว่า N*24 ชั่วโมง)
    /// </summary>
    public static string BuildStaleTasksEncodedQuery(AutoCloseStaleUatTasksSettings options)
    {
        if (!string.IsNullOrWhiteSpace(options.CustomEncodedQuery))
        {
            return options.CustomEncodedQuery.Trim();
        }

        var hoursAgo = Math.Max(1, options.InactiveForDays) * 24;
        var conditions = new List<string>
        {
            "active=true",
            $"assigned_toDYNAMIC{DynamicMeFilterSysId}",
            $"sys_updated_onRELATIVELT@hour@ago@{hoursAgo}",
            "ORDERBYsys_updated_on"
        };

        return string.Join("^", conditions);
    }

    /// <summary>
    /// สร้าง Encoded Query สำหรับ Job ขยายเวลาตามชื่อฟิลด์วันที่ของแต่ละตาราง (เช่น due_date หรือ u_estimated_delivery)
    /// </summary>
    public static string BuildDueSoonEncodedQuery(AutoExtendDueSoonSettings options, string dateFieldName)
    {
        if (!string.IsNullOrWhiteSpace(options.CustomEncodedQuery))
        {
            return options.CustomEncodedQuery.Trim();
        }

        var field = dateFieldName.Trim();
        var hoursAhead = Math.Max(1, options.DueWithinDays) * 24;
        var conditions = new List<string>
        {
            "active=true",
            $"assigned_toDYNAMIC{DynamicMeFilterSysId}",
            $"{field}ISNOTEMPTY"
        };

        if (!options.IncludeOverdue)
        {
            conditions.Add($"{field}RELATIVEGE@minute@ago@0");
        }

        conditions.Add($"{field}RELATIVELE@hour@ahead@{hoursAhead}");
        conditions.Add($"ORDERBY{field}");

        return string.Join("^", conditions);
    }

    public static string BuildTicketListUrl(string baseUrl, string tableName, string encodedQuery)
    {
        var cleanBaseUrl = baseUrl.TrimEnd('/');
        var relativeListUri = $"{tableName}_list.do?sysparm_query={Uri.EscapeDataString(encodedQuery)}";

        return $"{cleanBaseUrl}/nav_to.do?uri={Uri.EscapeDataString(relativeListUri)}";
    }
}
