using System.Text;
using System.Text.Json;
using ServiceNowAutoUpdater.Models;

namespace ServiceNowAutoUpdater.Helpers;

public static class TicketInputLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// โหลดรายการเคสจากไฟล์ .json หรือ .csv (หากไม่พบไฟล์ จะคืนค่า Sample List)
    /// </summary>
    public static async Task<IReadOnlyList<TicketUpdateItem>> LoadAsync(string? inputFilePath)
    {
        if (!string.IsNullOrWhiteSpace(inputFilePath) && File.Exists(inputFilePath))
        {
            var extension = Path.GetExtension(inputFilePath).ToLowerInvariant();
            return extension switch
            {
                ".json" => await LoadFromJsonAsync(inputFilePath),
                ".csv" => await LoadFromCsvAsync(inputFilePath),
                _ => throw new NotSupportedException($"ไม่รองรับนามสกุลไฟล์ '{extension}' (รองรับเฉพาะ .json และ .csv)")
            };
        }

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"[WARN] ไม่พบไฟล์ Input '{inputFilePath}' ระบบจะใช้รายการเคสตัวอย่าง (Fallback In-Memory List)");
        Console.ResetColor();

        return GetFallbackSampleList();
    }

    private static async Task<IReadOnlyList<TicketUpdateItem>> LoadFromJsonAsync(string filePath)
    {
        await using var stream = File.OpenRead(filePath);
        var items = await JsonSerializer.DeserializeAsync<List<TicketUpdateItem>>(stream, JsonOptions);
        return items?.Where(t => !string.IsNullOrWhiteSpace(t.TicketNumber)).ToList() ?? [];
    }

    /// <summary>
    /// รองรับ CSV คอลัมน์: TicketNumber,DueDate,TargetState,WorkNotes
    /// </summary>
    private static async Task<IReadOnlyList<TicketUpdateItem>> LoadFromCsvAsync(string filePath)
    {
        var lines = await File.ReadAllLinesAsync(filePath, Encoding.UTF8);
        var results = new List<TicketUpdateItem>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var columns = ParseCsvLine(line);
            if (columns.Count < 2)
            {
                continue;
            }

            if (i == 0 && columns[0].Equals("TicketNumber", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            results.Add(new TicketUpdateItem
            {
                TicketNumber = columns[0].Trim(),
                DueDate = columns.Count >= 2 ? NullIfEmpty(columns[1]) : null,
                TargetState = columns.Count >= 3 ? NullIfEmpty(columns[2]) : null,
                WorkNotes = columns.Count >= 4 ? NullIfEmpty(columns[3]) : null
            });
        }

        return results;
    }

    private static string? NullIfEmpty(string value)
    {
        var trimmed = value.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static List<string> ParseCsvLine(string line)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];

            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == ',' && !inQuotes)
            {
                values.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        values.Add(current.ToString());
        return values;
    }

    private static IReadOnlyList<TicketUpdateItem> GetFallbackSampleList() =>
    [
        new TicketUpdateItem
        {
            TicketNumber = "ITASK0789725",
            DueDate = "2026-12-10 17:00:00"
        }
    ];
}
