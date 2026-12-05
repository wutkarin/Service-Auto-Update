using System.Diagnostics;
using Microsoft.Playwright;
using ServiceNowAutoUpdater.Helpers;
using ServiceNowAutoUpdater.Models;

namespace ServiceNowAutoUpdater.Services;

/// <summary>
/// ตรวจสอบสถานะการ Login / Session หมดอายุ (SSO, Microsoft Entra ID, Okta, Local Login)
/// รองรับการรอ Silent SSO Token Refresh อัตโนมัติ (เช่น เด้งไป login.microsoftonline.com ชั่วคราวแล้วเด้งกลับเอง)
/// โดยจะสลับเปิดหน้าต่าง Chrome จริงก็ต่อเมื่อค้างอยู่ที่หน้า Login เกินเวลา SilentSsoTimeoutMs เท่านั้น
/// </summary>
public sealed class ServiceNowAuthService
{
    private readonly AppSettings _settings;
    private readonly PlaywrightBrowserManager _browserManager;
    private readonly string _serviceNowHost;

    public ServiceNowAuthService(AppSettings settings, PlaywrightBrowserManager browserManager)
    {
        _settings = settings;
        _browserManager = browserManager;

        if (!Uri.TryCreate(_settings.ServiceNowBaseUrl, UriKind.Absolute, out var baseUri))
        {
            throw new ArgumentException(
                $"ค่า ServiceNowBaseUrl '{_settings.ServiceNowBaseUrl}' ไม่ถูกต้อง ต้องเป็น URL เต็ม เช่น https://scg.service-now.com");
        }

        _serviceNowHost = baseUri.Host;
    }

    public async Task<IPage> EnsureAuthenticatedAsync(IPage page)
    {
        Console.WriteLine($"[AUTH] กำลังเปิดหน้า ServiceNow เพื่อตรวจสอบ Session: {_settings.ServiceNowBaseUrl}");

        await page.GotoAsync(_settings.ServiceNowBaseUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = _settings.ActionTimeoutMs
        });

        var (_, activePage) = await WaitIfLoginRequiredWithPageUpgradeAsync(page);
        return activePage;
    }

    public async Task<bool> WaitIfLoginRequiredAsync(IPage page)
    {
        var (reloggedIn, _) = await WaitIfLoginRequiredWithPageUpgradeAsync(page);
        return reloggedIn;
    }

    private async Task<(bool ReloggedIn, IPage ActivePage)> WaitIfLoginRequiredWithPageUpgradeAsync(IPage page)
    {
        // ขั้นที่ 1: รอให้ Silent SSO / Token Refresh (เช่น Redirect ไป login.microsoftonline.com แล้วเด้งกลับเอง)
        // ดำเนินการจนโหลดหน้าหลักของ ServiceNow เสร็จภายในเวลา SilentSsoTimeoutMs (เช่น 20 วินาที)
        if (await TryWaitForSilentSsoCompletionAsync(page, _settings.SilentSsoTimeoutMs))
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[AUTH] ยืนยัน Session สำเร็จ (รวมถึง Silent SSO Refresh) พร้อมดำเนินการต่อ");
            Console.ResetColor();
            return (false, page);
        }

        // หากพ้นช่วง SilentSsoTimeoutMs แล้วยังอยู่บนโดเมน ServiceNow ปกติ (แค่เน็ตช้าแต่ไม่ได้ติดหน้า Login)
        if (!await IsOnLoginScreenAsync(page))
        {
            var shellOnSlowPage = page.Locator(ServiceNowLocators.AuthenticatedShellSelector).First;
            await shellOnSlowPage.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = _settings.ActionTimeoutMs
            });

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("[AUTH] เข้าสู่หน้าหลัก ServiceNow เรียบร้อยแล้ว");
            Console.ResetColor();
            return (false, page);
        }

        // ขั้นที่ 2: ค้างอยู่หน้า Login / Microsoft MFA เกินกำหนด SilentSsoTimeoutMs แปลว่าต้องกรอกรหัสหรือกด MFA ด้วยมือจริงๆ
        if (_browserManager.IsCurrentlyHeadless)
        {
            page = await _browserManager.RelaunchVisibleForManualLoginAsync();
            await page.GotoAsync(_settings.ServiceNowBaseUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = _settings.ActionTimeoutMs
            });

            // เผื่อจังหวะเปิดหน้าต่างใหม่แล้ว Silent SSO ผ่านได้เองก็ไม่ต้องบังคับรอซ้ำ
            if (await TryWaitForSilentSsoCompletionAsync(page, 10_000))
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("[AUTH] ยืนยัน Session สำเร็จ กำลังทำงานต่อ...");
                Console.ResetColor();
                return (true, page);
            }
        }

        var maxWaitMinutes = Math.Round(_settings.ManualLoginTimeoutMs / 60_000f, 1);
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("=========================================================================");
        Console.WriteLine(" [ACTION REQUIRED] Session หมดอายุจริง (ติดหน้ายืนยันตัวตนเกินเวลา Silent SSO)");
        Console.WriteLine($" URL ปัจจุบัน: {page.Url}");
        Console.WriteLine(" กรุณาล็อกอิน (SSO / MFA) ในหน้าต่าง Browser ด้วยมือจนเข้าสู่หน้าหลัก ServiceNow");
        Console.WriteLine($" ระบบกำลังรออัตโนมัติ (สูงสุด {maxWaitMinutes} นาที) และจะทำงานต่อทันทีเมื่อสำเร็จ...");
        Console.WriteLine("=========================================================================");
        Console.ResetColor();

        await page.WaitForURLAsync(
            url => IsAuthenticatedServiceNowUrl(url),
            new PageWaitForURLOptions
            {
                Timeout = _settings.ManualLoginTimeoutMs,
                WaitUntil = WaitUntilState.DOMContentLoaded
            });

        var localLoginForm = page.Locator(ServiceNowLocators.LocalLoginFormSelector).First;
        if (await localLoginForm.IsVisibleAsync())
        {
            await localLoginForm.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Hidden,
                Timeout = _settings.ManualLoginTimeoutMs
            });
        }

        var shellLocator = page.Locator(ServiceNowLocators.AuthenticatedShellSelector).First;
        await shellLocator.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = _settings.ManualLoginTimeoutMs
        });

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("[AUTH] ล็อกอินสำเร็จ! บันทึก Session ลงใน Persistent Profile เรียบร้อยแล้ว กำลังทำงานต่อ...");
        Console.ResetColor();
        Console.WriteLine();

        return (true, page);
    }

    /// <summary>
    /// รอให้การ Redirect ชั่วคราวของ SSO (เช่น scg.service-now.com -> login.microsoftonline.com -> scg.service-now.com)
    /// เสร็จสิ้นและแสดง Header หลักของ ServiceNow ภายในเวลาที่กำหนด
    /// </summary>
    private async Task<bool> TryWaitForSilentSsoCompletionAsync(IPage page, float timeoutMs)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            if (!IsAuthenticatedServiceNowUrl(page.Url))
            {
                Console.WriteLine($"[AUTH] ตรวจพบการ Redirect ไปยัง SSO ({TryGetHost(page.Url)}) กำลังรอ Silent Token Refresh อัตโนมัติ...");

                await page.WaitForURLAsync(
                    url => IsAuthenticatedServiceNowUrl(url),
                    new PageWaitForURLOptions
                    {
                        Timeout = timeoutMs,
                        WaitUntil = WaitUntilState.DOMContentLoaded
                    });
            }

            var remainingMs = Math.Max(3_000f, timeoutMs - sw.ElapsedMilliseconds);
            var shellLocator = page.Locator(ServiceNowLocators.AuthenticatedShellSelector).First;

            await shellLocator.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = remainingMs
            });

            // ตรวจสอบซ้ำว่าไม่ได้ถูกส่งกลับไปหน้า Login อีก
            return !await IsOnLoginScreenAsync(page);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (PlaywrightException)
        {
            // กรณีเกิด Navigation ซ้อนระหว่าง SAML POST Redirect ให้ลองรอ URL กลับมาอีกครั้งในช่วงเวลาที่เหลือ
            var remainingMs = timeoutMs - sw.ElapsedMilliseconds;
            if (remainingMs <= 1_500f)
            {
                return false;
            }

            try
            {
                await page.WaitForURLAsync(
                    url => IsAuthenticatedServiceNowUrl(url),
                    new PageWaitForURLOptions
                    {
                        Timeout = remainingMs,
                        WaitUntil = WaitUntilState.DOMContentLoaded
                    });

                var shellLocator = page.Locator(ServiceNowLocators.AuthenticatedShellSelector).First;
                await shellLocator.WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = Math.Max(3_000f, timeoutMs - sw.ElapsedMilliseconds)
                });

                return !await IsOnLoginScreenAsync(page);
            }
            catch
            {
                return false;
            }
        }
    }

    private static string TryGetHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

    private async Task<bool> IsOnLoginScreenAsync(IPage page)
    {
        if (!IsAuthenticatedServiceNowUrl(page.Url))
        {
            return true;
        }

        var localLoginLocator = page.Locator(ServiceNowLocators.LocalLoginFormSelector).First;
        return await localLoginLocator.IsVisibleAsync();
    }

    private bool IsAuthenticatedServiceNowUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!uri.Host.Equals(_serviceNowHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var pathAndQuery = uri.PathAndQuery;
        foreach (var keyword in _settings.LoginRedirectKeywords)
        {
            if (!string.IsNullOrWhiteSpace(keyword) &&
                pathAndQuery.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
