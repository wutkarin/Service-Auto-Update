using System.Globalization;
using System.Text;

namespace ServiceNowAutoUpdater.Helpers;

/// <summary>
/// บันทึกข้อความที่แสดงทาง Console ลงไฟล์ ./logs/run_yyyyMMdd.log ควบคู่กันไปอัตโนมัติ
/// เพื่อให้ตรวจสอบย้อนหลังได้แม้สั่งรันแบบซ่อนหน้าต่างเบื้องหลัง (Background / Task Scheduler)
/// </summary>
public sealed class DualConsoleFileWriter : TextWriter
{
    private readonly TextWriter _originalConsoleOut;
    private readonly StreamWriter _fileWriter;

    public string LogFilePath { get; }

    public DualConsoleFileWriter(TextWriter originalConsoleOut, string logDirectory)
    {
        _originalConsoleOut = originalConsoleOut;
        Directory.CreateDirectory(logDirectory);

        var datePart = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        LogFilePath = Path.GetFullPath(Path.Combine(logDirectory, $"run_{datePart}.log"));

        var stream = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _fileWriter = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };
        _fileWriter.WriteLine();
        _fileWriter.WriteLine($"===== เริ่มรันเมื่อ {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} =====");
    }

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        _originalConsoleOut.Write(value);
        _fileWriter.Write(value);
    }

    public override void Write(string? value)
    {
        _originalConsoleOut.Write(value);
        if (value is not null)
        {
            _fileWriter.Write(value);
        }
    }

    public override void WriteLine(string? value)
    {
        _originalConsoleOut.WriteLine(value);
        _fileWriter.WriteLine(value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Console.SetOut(_originalConsoleOut);
            _fileWriter.Dispose();
        }
        base.Dispose(disposing);
    }
}
