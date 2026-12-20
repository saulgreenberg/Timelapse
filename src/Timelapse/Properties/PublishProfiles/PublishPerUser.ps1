# PublishPerUser.ps1
# Publishes only the per-user version of Timelapse: the SelfContained build and the PerUser MSI installer.
# A shorter alternative to PublishAll.ps1, which also builds the RequiresDotNet10 publish, the zip and the PerMachine MSI.
#
# Checksums: only the PerUser MSI's line in checksums-SHA256.txt is replaced, so the lines for the other installers
# (from the last PublishAll) are kept; VerifyChecksums.ps1 is then regenerated from the whole file.

param(
    [string]$ProjectPath = "$PSScriptRoot\..\..\Timelapse.csproj",
    [string]$InstallersDir = "$PSScriptRoot\..\..\..\..\Installers",
    [string]$SignTool = (Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\10.*\x64\signtool.exe' -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
        Select-Object -First 1 -ExpandProperty FullName),
    [string]$Thumbprint = 'B6FF9831D50B47E1500DD47A0612E01E371CABC4',
    [string]$TimestampUrl = 'http://timestamp.certum.pl'
)

if (-not $SignTool -or -not (Test-Path $SignTool)) {
    throw "signtool.exe not found under any installed Windows 10 SDK version. Install the Windows 10 SDK, or pass -SignTool <path> explicitly."
}

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "Timelapse Publish Script: per-user version only" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host ""

$projectDir = Split-Path $ProjectPath -Parent
$selfContainedDir = "$projectDir\bin\Publish\SelfContained-win-x64"
$releaseDir = "$InstallersDir\bin\Release"
$msiName = 'TimelapseInstaller-PerUser.msi'

function Sign-Binaries([string]$Directory) {
    & "$PSScriptRoot\SignBinaries.ps1" `
        -Directory $Directory `
        -SignTool $SignTool `
        -Thumbprint $Thumbprint `
        -TimestampUrl $TimestampUrl
    if ($LASTEXITCODE -ne 0) {
        throw "Signing failed in: $Directory"
    }
}

function Sign-File([string]$FilePath) {
    Write-Host "  Signing: $FilePath" -ForegroundColor Cyan
    & $SignTool sign /sha1 $Thumbprint /fd SHA256 /tr $TimestampUrl /td sha256 /v $FilePath
    if ($LASTEXITCODE -ne 0) {
        throw "signtool failed for: $FilePath"
    }
    Write-Host "  Signing complete." -ForegroundColor Green
}

try {
    # Step 1: Publish SelfContained-win-x64 (the per-user MSI includes .NET 10)
    Write-Host "[1/4] Publishing SelfContained-win-x64..." -ForegroundColor Yellow
    & dotnet publish $ProjectPath -p:PublishProfile=SelfContained-win-x64 -p:Configuration=Release
    if ($LASTEXITCODE -ne 0) {
        throw "SelfContained-win-x64 publish failed"
    }
    Write-Host "[DONE] SelfContained-win-x64 publish completed" -ForegroundColor Green
    Write-Host ""

    # Step 1b: Sign every binary in the SelfContained publish folder that is not already validly signed
    Write-Host "[1b/4] Signing SelfContained binaries (authorize on phone when prompted)..." -ForegroundColor Yellow
    Sign-Binaries $selfContainedDir
    Write-Host "[DONE] SelfContained binaries signed" -ForegroundColor Green
    Write-Host ""

    # Step 2: Build PerUser Installer
    Write-Host "[2/4] Building PerUser MSI Installer..." -ForegroundColor Yellow
    $perUserScriptPath = Join-Path $InstallersDir "TimelapseInstaller-PerUser\BuildInstaller.bat"
    $perUserWorkingDir = Join-Path $InstallersDir "TimelapseInstaller-PerUser"

    Push-Location $perUserWorkingDir
    try {
        cmd /c "`"$perUserScriptPath`""
        if ($LASTEXITCODE -ne 0) {
            throw "PerUser installer build failed"
        }
    } finally {
        Pop-Location
    }
    Write-Host "[DONE] PerUser installer created" -ForegroundColor Green
    Write-Host ""

    # Step 2b: Sign PerUser MSI
    Write-Host "[2b/4] Signing PerUser MSI (authorize on phone when prompted)..." -ForegroundColor Yellow
    Sign-File "$releaseDir\$msiName"
    Write-Host "[DONE] PerUser MSI signed" -ForegroundColor Green
    Write-Host ""

    # Step 3: Verify the per-user signatures
    Write-Host "[3/4] Verifying signatures..." -ForegroundColor Yellow
    & "$PSScriptRoot\VerifySignatures.ps1" `
        -SelfContainedDir    $selfContainedDir `
        -InstallersOutputDir $releaseDir `
        -Msis                $msiName `
        -SignTool $SignTool
    if ($LASTEXITCODE -ne 0) {
        throw "Signature verification failed - one or more files did not verify"
    }
    Write-Host "[DONE] All signatures verified" -ForegroundColor Green
    Write-Host ""

    # Step 4: Update the PerUser MSI's SHA-256 checksum, keeping the other installers' lines
    Write-Host "[4/4] Updating SHA-256 checksum..." -ForegroundColor Yellow
    $checksumFile = "$releaseDir\checksums-SHA256.txt"
    $hash = (Get-FileHash "$releaseDir\$msiName" -Algorithm SHA256).Hash
    $lines = @()
    if (Test-Path $checksumFile) {
        $lines = @(Get-Content $checksumFile | Where-Object { $_.Trim() -and -not $_.EndsWith("  $msiName") })
    }
    $lines += "$hash  $msiName"
    $lines | Set-Content $checksumFile -Encoding UTF8
    Write-Host "[DONE] Checksum updated in: $checksumFile" -ForegroundColor Green
    Write-Host ""
    Write-Host "  SHA-256 checksums (copy to website; only the PerUser line changed):" -ForegroundColor Cyan
    foreach ($line in $lines) {
        Write-Host "  $line" -ForegroundColor White
    }
    Write-Host ""

    # Regenerate VerifyChecksums.ps1 with baked-in hashes, from the whole checksum file (as PublishAll.ps1 does)
    $verifyScript = "$releaseDir\VerifyChecksums.ps1"
    $scriptLines = @()
    $scriptLines += '# Run this script from the folder containing the installer files to verify their integrity.'
    $scriptLines += '# Usage:  powershell -ExecutionPolicy Bypass -File VerifyChecksums.ps1'
    $scriptLines += ''
    $scriptLines += '$checksums = @{'
    foreach ($line in $lines) {
        $parts = $line -split '  ', 2
        $scriptLines += "    '$($parts[1])' = '$($parts[0])'"
    }
    $scriptLines += '}'
    $scriptLines += ''
    $scriptLines += '$dir = $PSScriptRoot'
    $scriptLines += '$allOk = $true'
    $scriptLines += 'foreach ($file in $checksums.Keys) {'
    $scriptLines += '    $path = Join-Path $dir $file'
    $scriptLines += '    if (-not (Test-Path $path)) {'
    $scriptLines += '        Write-Host "MISSING  $file" -ForegroundColor Red'
    $scriptLines += '        $allOk = $false'
    $scriptLines += '        continue'
    $scriptLines += '    }'
    $scriptLines += '    $actual = (Get-FileHash $path -Algorithm SHA256).Hash'
    $scriptLines += '    if ($actual -eq $checksums[$file]) {'
    $scriptLines += '        Write-Host "OK       $file" -ForegroundColor Green'
    $scriptLines += '    } else {'
    $scriptLines += '        Write-Host "FAIL     $file" -ForegroundColor Red'
    $scriptLines += '        Write-Host "  Expected: $($checksums[$file])"'
    $scriptLines += '        Write-Host "  Got:      $actual"'
    $scriptLines += '        $allOk = $false'
    $scriptLines += '    }'
    $scriptLines += '}'
    $scriptLines += ''
    $scriptLines += 'if ($allOk) {'
    $scriptLines += '    Write-Host ""'
    $scriptLines += '    Write-Host "All checksums verified OK." -ForegroundColor Green'
    $scriptLines += '} else {'
    $scriptLines += '    Write-Host ""'
    $scriptLines += '    Write-Host "One or more checksums FAILED." -ForegroundColor Red'
    $scriptLines += '    exit 1'
    $scriptLines += '}'
    $scriptLines | Set-Content $verifyScript -Encoding UTF8
    Write-Host "[DONE] Verification script written to: $verifyScript" -ForegroundColor Green
    Write-Host ""

    # Summary
    Write-Host "========================================" -ForegroundColor Green
    Write-Host "PublishPerUser Process Completed Successfully!" -ForegroundColor Green
    Write-Host "========================================" -ForegroundColor Green
    Write-Host ""
    Write-Host "Output locations:" -ForegroundColor Cyan
    Write-Host "  - SelfContained:    $selfContainedDir\" -ForegroundColor White
    Write-Host "  - PerUser MSI:      $releaseDir\$msiName" -ForegroundColor White
    Write-Host ""
    Write-Host "Not rebuilt: RequiresDotNet10 publish, zip, PerMachine MSI (use PublishAll for those)." -ForegroundColor Cyan
    Write-Host ""

    exit 0

} catch {
    Write-Host ""
    Write-Host "========================================" -ForegroundColor Red
    Write-Host "PublishPerUser Process Failed!" -ForegroundColor Red
    Write-Host "========================================" -ForegroundColor Red
    Write-Host ""
    Write-Host "Error: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host ""

    exit 1
}
