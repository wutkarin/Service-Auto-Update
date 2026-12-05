using Microsoft.Playwright;
using ServiceNowAutoUpdater.Models;

namespace ServiceNowAutoUpdater.Services;

/// <summary>
/// จัดการ Lifecycle ของ Playwright และ Persistent Browser Context
/// รองรับทั้งโหมดแสดงหน้าจอปกติ (Headless = false) และโหมดเบื้องหลัง (Headless = true ขนาด 1920x1080)
/// พร้อมความสามารถสลับกลับมาเปิดหน้าต่างจริงอัตโนมัติเมื่อต้องล็อกอิน SSO/MFA ใหม่
/// </summary>
public sealed class PlaywrightBrowserManager : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private IPlaywright? _playwright;
    private IBrowserContext? _context;

    public bool IsCurrentlyHeadless { get; private set; }

    public PlaywrightBrowserManager(AppSettings settings)
    {
        _settings = settings;
    }

    public Task<IPage> LaunchAndGetPageAsync(bool? headlessOverride = null)
    {
        var useHeadless = headlessOverride ?? _settings.Headless;
        return LaunchInternalAsync(useHeadless);
    }

    /// <summary>
    /// ปิด Browser โหมด Headless แล้วเปิดใหม่เป็นโหมดแสดงหน้าต่างจริง (Headless = false)
    /// ใช้เมื่อตรวจพบว่า Session SSO/MFA หมดอายุระหว่างรันเบื้องหลัง
    /// </summary>
    public async Task<IPage> RelaunchVisibleForManualLoginAsync()
    {
        if (_context is not null)
        {
            await _context.CloseAsync();
            _context = null;
        }

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("[BROWSER] สลับจากโหมดเบื้องหลัง (Headless) มาเปิดหน้าต่าง Chrome เพื่อให้ล็อกอิน SSO / MFA...");
        Console.ResetColor();

        return await LaunchInternalAsync(headless: false);
    }

    private async Task<IPage> LaunchInternalAsync(bool headless)
    {
        var fullUserDataDir = Path.GetFullPath(_settings.UserDataDir);
        Directory.CreateDirectory(fullUserDataDir);

        IsCurrentlyHeadless = headless;
        var modeText = headless ? "Headless (รันเบื้องหลัง ไม่แสดงหน้าต่าง)" : "Visible (แสดงหน้าต่างปกติ)";
        Console.WriteLine($"[INFO] เริ่มทำงาน Playwright [{modeText}] (Profile: {fullUserDataDir})");

        _playwright ??= await Playwright.CreateAsync();

        var launchOptions = headless
            ? new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = true,
                // สำคัญมากสำหรับโหมด Headless: ต้องกำหนดความกว้าง 1920x1080
                // เพื่อไม่ให้ปุ่ม UI Action บน Header ของ ServiceNow (เช่น Work In Progress) ถูกย่อเข้าเมนู '...'
                ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
                Args = ["--window-size=1920,1080"]
            }
            : new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = false,
                ViewportSize = ViewportSize.NoViewport,
                Args = ["--start-maximized"]
            };

        if (!string.IsNullOrWhiteSpace(_settings.BrowserChannel))
        {
            launchOptions.Channel = _settings.BrowserChannel.Trim();
        }

        _context = await _playwright.Chromium.LaunchPersistentContextAsync(fullUserDataDir, launchOptions);
        _context.SetDefaultTimeout(_settings.ActionTimeoutMs);
        _context.SetDefaultNavigationTimeout(_settings.ActionTimeoutMs);

        var page = _context.Pages.FirstOrDefault() ?? await _context.NewPageAsync();
        return page;
    }

    public async ValueTask DisposeAsync()
    {
        if (_context is not null)
        {
            await _context.CloseAsync();
            _context = null;
        }

        _playwright?.Dispose();
        _playwright = null;
    }
}
