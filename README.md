# ServiceNow Task Auto-Updater (.NET 10 + Playwright)

เครื่องมืออัตโนมัติ (Browser Automation) พัฒนาด้วย **C# (.NET 10)** และ **Microsoft.Playwright** สำหรับรับงานและบริหารจัดการวันครบกำหนด (`due_date` / `u_estimated_delivery`) ของเคสใน **ServiceNow (Next Experience UI)** แบบอัตโนมัติ โดยรองรับการจำ Session SSO / Microsoft Entra ID (MFA) และการรันเบื้องหลังแบบไม่รบกวนหน้าจอ

---

## ความสามารถหลัก (Features)

- **Persistent SSO Session:** เก็บ Cookies / Token การล็อกอินไว้ในโฟลเดอร์ `./playwright-profile` ล็อกอิน MFA ด้วยมือเพียงครั้งแรก รอบถัดไปทำงานต่อได้ทันที
- **Smart Silent SSO & Headless Fallback:**
  - รองรับโหมดซ่อนหน้าต่าง (`--headless` ความละเอียดเสมือน `1920x1080`)
  - รอจังหวะ **Silent Token Refresh** (`login.microsoftonline.com` -> `service-now.com`) ให้อัตโนมัติโดยไม่เด้งหน้าต่างกวนใจ
  - สลับเปิดหน้าต่าง Chrome จริงขึ้นมาเฉพาะเมื่อ Session หมดอายุจริงและต้องกดยืนยัน MFA ใหม่เท่านั้น
- **Next Experience UI Ready:** รองรับโครงสร้าง **Shadow DOM** และ `iframe#gsft_main` ของ ServiceNow รวมถึงการเปิดแท็บซ่อน (`tabs2_section`) การเปลี่ยนสถานะผ่านปุ่ม Header UI Action และการอัปเดตฟิลด์ซ่อนผ่าน `g_form`
- **Post-Update Verification (`[VERIFY]`):** เปิดตรวจสอบค่าจริงหลังบันทึกทุกครั้ง เพื่อยืนยันว่าทั้ง `State` และฟิลด์วันที่ถูกบันทึกลงฐานข้อมูลของ ServiceNow สำเร็จจริง
- **Full Audit Logs & Error Screenshots:** บันทึก Log ทุกบรรทัดลง `./logs/run_yyyyMMdd.log`, สรุปผลเป็น JSON `./logs/summary_*.json` และแคปภาพหน้าจออัตโนมัติ `./logs/error_{ticket}_{timestamp}.png` เมื่อเกิดข้อผิดพลาด

---

## ลำดับการทำงานอัตโนมัติ (Automated Jobs)

เมื่อสั่งรันในโหมดเริ่มต้น (`ExecutionMode = "AutomatedJobs"`) ระบบจะทำงานตามลำดับดังนี้:

### Job 1: รับงานอัตโนมัติ (`Assigned` -> `Work In Progress`)
- ค้นหาเคสที่ **`Active = true`** และ **`Assigned to = Me`** ซึ่งมีสถานะ **`Assigned`**
- เปลี่ยนสถานะเป็น **`Work In Progress`**
- ตั้งค่าวันส่งมอบเป็น **วันศุกร์ที่ 2 ที่จะถึงนับจากวันปัจจุบัน เวลา `17:00:00`**:
  - ตาราง `incident_task` -> อัปเดตฟิลด์ `due_date`
  - ตาราง `sc_task` -> อัปเดตฟิลด์ `u_estimated_delivery`

### Job 2: ปิดหรือยกเลิกเคส `UAT` ที่ค้างเกิน 7 วันอัตโนมัติ (`AutoCloseStaleUatTasks`)
- ค้นหา `incident_task` ที่ **`Active = true`**, **`Assigned to = Me`**, **`State = "UAT"`** และ **ไม่มีการอัปเดตเกิน 7 วัน** (`sys_updated_on` เกิน 168 ชั่วโมง)
- ตรวจสอบข้อความที่เตรียมไว้ในช่อง **`incident_task.close_notes`**:
  - ขึ้นต้นด้วย **`[Resolved] {ข้อความ}`** -> ตัดคำว่า `[Resolved]` ออกให้เหลือเฉพาะข้อความจริง แล้วสั่ง **`resolved_incident`** (`Resolve Incident Task`)
  - ขึ้นต้นด้วย **`[Cancel] {ข้อความ}`** -> ตัดคำว่า `[Cancel]` ออกให้เหลือเฉพาะข้อความจริง แล้วสั่ง **`cancel_incident_task`** (`Cancel Task`)
  - กรณีว่างเปล่าหรือไม่ได้ระบุคำสั่งข้างต้น -> ข้ามเคส (`Skip`) โดยไม่แตะต้องข้อมูล

### Job 3: ขยายเวลาเคสใกล้ครบกำหนด (`+7 วัน`)
- ค้นหาเคสที่ **`Active = true`** และ **`Assigned to = Me`** ที่ยังไม่เลยกำหนด แต่จะครบกำหนดภายใน **3 วันข้างหน้า**
- บวกวันเพิ่มออกไปอีก **`+7 วัน` (1 สัปดาห์)** ตามรูปแบบวันที่ของโปรไฟล์ผู้ใช้โดยไม่บวกซ้ำซ้อนในรอบรันถัดไป:
  - ตาราง `incident_task` -> ขยายเวลาฟิลด์ `due_date`
  - ตาราง `sc_task` -> ขยายเวลาฟิลด์ `u_estimated_delivery`

### Job 4: อัปเดต Work notes ประจำวันศุกร์ด้วย AI (`AutoFridayWorkNotes`)
- ทำงานอัตโนมัติ **ทุกวันศุกร์** (หรือสั่งรันเองได้ทุกวันด้วย `--job4` / `--friday`)
- ค้นหาเคสทั้ง **`incident_task`** และ **`sc_task`** ที่ **`Active = true`**, **`Assigned to = Me`** และมีสถานะ **`Work In Progress`** หรือ **`Pending`**
- **กันการรันซ้ำในวันเดียวกัน:** ตรวจสอบประวัติ `work_notes` จาก ServiceNow (`sys_journal_field` + Activity Stream) หากมีการบันทึก Work notes ในวันศุกร์นั้นแล้วจะข้าม (`Skip`) อัตโนมัติ
- ให้ AI ที่ตั้งค่าไว้ช่วยเขียน Work notes ภาษาไทยอย่างกระชับ โดยตั้งเป้า 2–3 ประโยค ประมาณ 180–250 ตัวอักษร และอ้างอิงจาก:
  - กำหนดแล้วเสร็จ (`incident_task.due_date` / `sc_task.u_estimated_delivery`)
  - สถานะปัจจุบันและเหตุผลสถานะ (`State reason`)
  - บริบทหรือสถานการณ์ปัจจุบันเพิ่มเติมที่กำหนดไว้ใน `AutoFridayWorkNotes.AdditionalContextNote` ใน `appsettings.json` (เช่น `"ช่วงนี้ติดงานเร่งด่วนเกี่ยวกับ Cyber Security"`)
  - ข้อมูลงานจากไฟล์ Timesheet รอบล่าสุด (`.xlsx` เช่น `Timesheet_16Dec2026.xlsx`) ในโฟลเดอร์ที่กำหนดใน `AutoFridayWorkNotes.TimesheetFolderPath` เพื่อให้ AI เข้าใจภาระงานและกิจกรรมล่าสุดของผู้รับผิดชอบ
- หาก `State reason` เป็น `Ranking` จะไม่ส่งค่าจากฟิลด์กำหนดแล้วเสร็จให้ AI และจะใช้ข้อความสำรองเมื่อตรวจพบข้อความคาดการณ์กำหนดแล้วเสร็จในรูปแบบที่รองรับ

---

## ความต้องการของระบบ (Prerequisites)

- **Windows 10 / 11**
- **[.NET 10 SDK](https://dotnet.microsoft.com/download)**
- **Google Chrome** หรือ **Microsoft Edge** ที่ติดตั้งในเครื่อง (หรือใช้ Chromium ของ Playwright)

---

## เลือกใช้ GitHub Copilot CLI

ติดตั้งและล็อกอิน GitHub Copilot CLI ด้วย `copilot login` ก่อน จากนั้นตั้งค่าใน
`AutoStartAssignedTasks.AcknowledgmentEmail` ของ `appsettings.json`:

```json
{
  "AiProvider": "CopilotCli",
  "CopilotCliPath": "copilot",
  "CopilotModel": "",
  "CopilotTimeoutSeconds": 90
}
```

ค่าดังกล่าวใช้ทั้งการร่างอีเมลและ Work notes โดย `CopilotModel` ที่ว่างจะใช้โมเดลเริ่มต้นของ CLI
และ timeout จำกัดอยู่ระหว่าง 15–300 วินาที หากรันเบื้องหลังแล้วไม่พบคำสั่ง ให้ระบุพาธเต็มของ
`copilot.exe` ใน `CopilotCliPath` การเลือก Copilot จะส่งข้อมูลเคสที่ใช้สร้างข้อความไปยังบริการ Copilot;
ตรวจสอบนโยบายข้อมูลขององค์กรก่อนใช้งาน

---

## การติดตั้งครั้งแรก (Initial Setup)

1. Clone โปรเจกต์และสั่ง Build:
   ```powershell
   dotnet restore
   dotnet build
   ```
   *(ทางเลือก: หากไม่ได้ใช้ Chrome/Edge ในเครื่องและต้องการใช้ Bundled Chromium ของ Playwright ให้ตั้ง `"BrowserChannel": ""` ใน `appsettings.json` แล้วรัน `powershell -ExecutionPolicy Bypass -File .\bin\Debug\net10.0\playwright.ps1 install chromium`)*

2. ตรวจสอบไฟล์ตั้งค่า `appsettings.json`:
   ```json
   {
     "ServiceNowBaseUrl": "https://scg.service-now.com",
     "ExecutionMode": "AutomatedJobs",
     "TaskTableTargets": [
       {
         "Enabled": true,
         "TableName": "incident_task",
         "DateFieldName": "due_date"
       },
       {
         "Enabled": true,
         "TableName": "sc_task",
         "DateFieldName": "u_estimated_delivery"
       }
     ],
     "AutoStartAssignedTasks": {
       "Enabled": true,
       "SourceState": "Assigned",
       "TargetState": "Work In Progress",
       "UpcomingFridayOccurrence": 2,
       "DefaultDueTime": "17:00:00"
     },
     "AutoExtendDueSoon": {
       "Enabled": true,
       "DueWithinDays": 3,
       "IncludeOverdue": false,
       "ExtendByDays": 7,
       "RequireConfirmation": false
     },
     "AutoFridayWorkNotes": {
       "Enabled": true,
       "TargetDayOfWeek": "Friday",
       "TargetStates": [
         "Work In Progress",
         "Pending"
       ],
       "SkipIfWorkNotesAddedToday": true,
       "AdditionalContextNote": "",
       "TimesheetFolderPath": "C:\\Users\\karin.pakkeeree\\OneDrive - Accenture\\Work\\time-sheet"
     },
     "BrowserChannel": "chrome",
     "Headless": false
   }
   ```

3. **รันครั้งแรกเพื่อบันทึก Session SSO / MFA:**
   ```powershell
   dotnet run
   ```
   หน้าต่าง Google Chrome จะเปิดขึ้นมา ให้ล็อกอินและยืนยัน MFA จนเข้าสู่หน้าหลักของ ServiceNow ระบบจะจดจำ Session เก็บไว้ใน `./playwright-profile` และเริ่มอัปเดตเคสต่อให้อัตโนมัติ

---

## วิธีสั่งรันใช้งาน (CLI Commands)

### 1. โหมดอัตโนมัติ (Job 1–4)
```powershell
# รันปกติแบบแสดงหน้าต่าง Chrome (Job 4 จะรันเพิ่มอัตโนมัติเฉพาะวันศุกร์)
dotnet run

# รันแบบซ่อนหน้าต่าง Chrome (Headless) แต่ยังดู Log สดใน Terminal ได้
dotnet run -- --headless

# รันแยกโปรเซสเบื้องหลังแบบเงียบสนิท 100% (ซ่อนทั้ง Console และ Chrome)
powershell -ExecutionPolicy Bypass -File .\run-background.ps1 -Detach

# หรือดับเบิลคลิก / เรียกผ่าน Task Scheduler ด้วย run-hidden.vbs
wscript .\run-hidden.vbs
```

### 2. เลือกรันเฉพาะ Job หรือเฉพาะตาราง
```powershell
# รันเฉพาะตาราง sc_task อย่างเดียว
dotnet run -- --table sc_task

# รันเฉพาะตาราง incident_task อย่างเดียว
dotnet run -- --table incident_task

# รันเฉพาะ Job 1 (Assigned -> Work In Progress + วันศุกร์ที่ 2)
dotnet run -- --job1

# รันเฉพาะ Job 2 (ปิด/ยกเลิกเคส UAT ค้างเกิน 7 วันตาม close_notes)
dotnet run -- --uat

# รันเฉพาะ Job 3 (ขยายเวลาเคสใกล้ครบกำหนด +7 วัน)
dotnet run -- --extend

# รันเฉพาะ Job 4 (อัปเดต Work notes ประจำวันศุกร์ด้วย Cursor CLI สำหรับ WIP / Pending)
dotnet run -- --job4

# ทดสอบ Job 4 แบบ Dry-Run (เปิดดึงข้อมูลและให้ Cursor CLI สร้างตัวอย่าง Work notes โดยไม่บันทึกลง ServiceNow)
dotnet run -- --job4 --dry-run
dotnet run -- --job4 --dry-run --table incident_task --headless

# ผสมตัวกรอง เช่น รันเฉพาะ Job 2 (UAT) แบบซ่อนหน้าต่าง
dotnet run -- --headless --uat
```

### 3. โหมดระบุรายการเคสเองจากไฟล์ (`tickets.json` / `tickets.csv`)
```powershell
dotnet run -- .\tickets.json
dotnet run -- .\tickets.csv
```

ตัวอย่างรูปแบบไฟล์ `tickets.json`:
```json
[
  {
    "TicketNumber": "ITASK0789725",
    "DueDate": "2026-12-18 17:00:00",
    "TargetState": "Work In Progress",
    "WorkNotes": "รับเรื่องและกำลังดำเนินการตรวจสอบ"
  }
]
```

### 4. โหมด Manual ส่งอีเมลซ้ำด้วย TicketNumber (`--retry-email`)
ใช้สำหรับส่งอีเมลซ้ำแบบ Manual (ไม่เปิด Chrome) โดยดึงข้อมูลเคสล่าสุดจากไฟล์ `./logs/summary_*.json` และอัปเดตสถานะการส่งกลับลงในไฟล์ Summary ให้อัตโนมัติ

```powershell
# ส่งอีเมลซ้ำสำหรับเคสเดียว (ตรวจจับประเภทอีเมลอัตโนมัติ: Error Notification หรือ Acknowledgment Email)
dotnet run -- --retry-email TASK1766641

# ส่งอีเมลซ้ำพร้อมกันหลายเคส (คั่นด้วยเครื่องหมายจุลภาค)
dotnet run -- --retry-email TASK1766641,ITASK0797013

# ระบุตัวเลือกเพิ่มเติม
dotnet run -- --retry-email TASK1766641 --type error                  # บังคับส่งอีเมลแจ้งเตือน Error (error | ack | auto)
dotnet run -- --retry-email TASK1766641 --to someone@example.com      # เปลี่ยนผู้รับอีเมลเฉพาะรอบนี้
dotnet run -- --retry-email TASK1766641 --summary .\logs\summary_20261222_101318.json  # ระบุไฟล์ Summary เอง
dotnet run -- --retry-email TASK1766641 --force                       # บังคับส่งซ้ำแม้ในไฟล์ระบุว่าส่งสำเร็จแล้ว
```

### 5. โหมด Manual ส่ง Acknowledgment Email ทั้ง `sc_task` และ `incident_task` (`--send-ack`)
ใช้สำหรับเปิดดึงข้อมูลจริงจาก ServiceNow แบบ Read-Only (ไม่แก้ไข State หรือ Due Date บนฟอร์ม) แล้วให้ Cursor CLI ช่วย Draft และส่ง Acknowledgment Email แบบ Manual (รองรับทั้ง `sc_task` โดยดึงผู้รับจาก `sc_req_item.request.requested_for` / `Opened by` และ `incident_task` โดยดึงจาก `Raised For` / `Raised By`)

```powershell
# ส่ง Acknowledgment Email สำหรับ sc_task
dotnet run -- --send-ack TASK1766641

# ส่ง Acknowledgment Email สำหรับ incident_task
dotnet run -- --send-ack ITASK0797013

# ส่งพร้อมกันหลายเคส (ผสมทั้ง sc_task และ incident_task ได้) แบบซ่อนหน้าต่าง Chrome
dotnet run -- --send-ack TASK1766641,ITASK0797013 --headless

# ตัวเลือกเสริม
dotnet run -- --send-ack TASK1766641 --dry-run                        # ทดสอบดึงข้อมูล + Draft Email + แสดงผู้รับ โดยยังไม่ส่งจริง
dotnet run -- --send-ack TASK1766641 --to someone@example.com         # เปลี่ยนผู้รับอีเมลเฉพาะรอบนี้
dotnet run -- --send-ack TASK1766641 --table sc_task                  # ระบุชื่อตารางเองกรณี Prefix ไม่ตรงกับค่าเริ่มต้น
```

---

## การตั้งเวลาทำงานอัตโนมัติ (Windows Task Scheduler)

สามารถตั้งให้ Windows รันงานเบื้องหลังให้อัตโนมัติ เช่น ทุกวัน **จันทร์–ศุกร์ เวลา 09:00 น.** ด้วยคำสั่ง PowerShell นี้ (แก้ไขพาธโฟลเดอร์ให้ตรงกับเครื่องของคุณ):

```powershell
$projectDir = "C:\work\workspace\Service-Auto-Update"
$scriptPath = Join-Path $projectDir "run-background.ps1"

$action = New-ScheduledTaskAction `
    -Execute "powershell.exe" `
    -Argument "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$scriptPath`"" `
    -WorkingDirectory $projectDir

$trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Monday,Tuesday,Wednesday,Thursday,Friday -At 9:00AM
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable

Register-ScheduledTask `
    -TaskName "ServiceNow-TaskAutoUpdater" `
    -Action $action `
    -Trigger $trigger `
    -Settings $settings `
    -Description "Auto update ServiceNow incident_task & sc_task"
```

หากต้องการลบ Scheduled Task ในภายหลัง:
```powershell
Unregister-ScheduledTask -TaskName "ServiceNow-TaskAutoUpdater" -Confirm:$false
```

---

## โครงสร้างโปรเจกต์และการตรวจสอบ Log

```text
├── Program.cs                              # จุดเริ่มต้นโปรแกรม จัดลำดับ Job 1 -> Job 2 -> Job 3 -> Job 4 และ CLI Options
├── appsettings.json                        # ไฟล์ตั้งค่าระบบ ตารางเป้าหมาย และเงื่อนไขวันเวลา
├── run-background.ps1                      # สคริปต์สำหรับสั่งรันเบื้องหลัง / ผูกกับ Task Scheduler
├── run-hidden.vbs                          # สคริปต์ VBScript สำหรับรันแบบซ่อนหน้าต่าง Console และ Chrome
├── tickets.json / tickets.csv              # ไฟล์ข้อมูลตัวอย่างสำหรับโหมดระบุเลขเคสเอง
├── Models/
│   ├── AppSettings.cs                      # โครงสร้างข้อมูล Configuration
│   ├── EmailModels.cs                      # โมเดลสำหรับส่งอีเมลผ่าน Azure Logic App
│   └── TicketModels.cs                     # โมเดลรับส่งข้อมูลเคสและผลลัพธ์
├── Helpers/
│   ├── ServiceNowLocators.cs               # รวม CSS Selectors ทั้งหมดของหน้าเว็บ ServiceNow ไว้จุดเดียว
│   ├── ServiceNowRouteHelper.cs            # สร้าง URL ตรงและ Encoded Query (sysparm_query)
│   ├── ServiceNowDateHelper.cs             # แปลง Format วันที่และคำนวณวันศุกร์ที่ N / บวกวันเพิ่ม
│   ├── ThaiHolidayCalendar.cs              # ปฏิทินวันหยุดนักขัตฤกษ์ไทยสำหรับเลื่อนวันทำการถัดไป
│   ├── TimesheetReader.cs                  # อ่านไฟล์ Timesheet (.xlsx) รอบล่าสุดสำหรับส่งให้ Cursor CLI ใน Job 4
│   ├── TicketInputLoader.cs                # ตัวอ่านไฟล์ JSON และ CSV
│   └── DualConsoleFileWriter.cs            # บันทึกข้อความออกทั้งหน้าจอ Console และไฟล์ Log พร้อมกัน
└── Services/
    ├── PlaywrightBrowserManager.cs         # จัดการ Persistent Browser Context และโหมด Headless/Visible
    ├── ServiceNowAuthService.cs            # ตรวจจับ Silent SSO Refresh และการรอ Login/MFA
    ├── ServiceNowTicketDiscoveryService.cs # กวาดรายการเคสจากหน้าตาราง List (รองรับหลายหน้า)
    ├── ServiceNowTicketUpdater.cs          # อัปเดตฟิลด์บนฟอร์ม กดปุ่ม UI Action และ Verify ค่าหลังบันทึก
    ├── CursorEmailDrafterService.cs        # เรียก Cursor CLI ช่วย Draft Email และ Work notes ภาษาไทย
    └── LogicAppEmailService.cs             # ส่งอีเมลแจ้งรับทราบเคสและแจ้งเตือน Error ผ่าน Azure Logic App
```

### ตำแหน่งไฟล์ผลลัพธ์ในโฟลเดอร์ `./logs/`
- `run_yyyyMMdd.log` — บันทึกการทำงานรายบรรทัดทั้งหมดของวันนั้น (ใช้ดูย้อนหลังเมื่อรันเบื้องหลัง)
- `summary_yyyyMMdd_HHmmss.json` — รายงานสรุปผลการอัปเดตรายเคส (ค่าเก่า -> ค่าใหม่ และสถานะความสำเร็จ)
- `error_{TicketNumber}_{Timestamp}.png` — ภาพแคปหน้าจอเต็มใบ ณ จุดที่เกิดปัญหา

---

## ข้อควรระวังด้านความปลอดภัย (Security Note)

โฟลเดอร์ `playwright-profile/` (เก็บ Cookies/Session การล็อกอิน SSO ของคุณ) และ `logs/` ถูกกำหนดให้อยู่ใน `.gitignore` แล้ว **ห้ามลบออกจาก `.gitignore` หรือนำโฟลเดอร์ `playwright-profile/` ขึ้นระบบ Git สาธารณะโดยเด็ดขาด**
