param(
    [switch]$Detach
)

$ErrorActionPreference = "Stop"
Set-Location -Path $PSScriptRoot

$exePath = Join-Path $PSScriptRoot "bin\Debug\net10.0\ServiceNowAutoUpdater.exe"

# หากยังไม่มีไฟล์ .exe ให้สั่ง Build ก่อนหนึ่งครั้ง
if (-not (Test-Path $exePath)) {
    dotnet build --nologo
}

if ($Detach) {
    # สั่งรันแยกโปรเซสแบบซ่อนหน้าต่างทั้ง Console และ Chrome ทันที (คืน Prompt ให้ทำงานอื่นต่อได้เลย)
    $proc = Start-Process -FilePath $exePath -ArgumentList "--headless" -WorkingDirectory $PSScriptRoot -WindowStyle Hidden -PassThru
    Write-Host "[BACKGROUND] สั่งรันเบื้องหลังเรียบร้อยแล้ว (PID: $($proc.Id)) ตรวจสอบผลได้ที่โฟลเดอร์ .\logs\" -ForegroundColor Green
}
else {
    # สำหรับเรียกผ่าน Windows Task Scheduler (ซ่อนหน้าต่าง Chrome ด้วย --headless)
    & $exePath --headless
    exit $LASTEXITCODE
}
