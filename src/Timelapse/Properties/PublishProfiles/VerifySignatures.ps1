# VerifySignatures.ps1
# Verifies Authenticode signatures on every .dll and .exe in both publish folders, and on the MSI installers.
# Called automatically at the end of PublishAll.ps1, and of PublishPerUser.ps1 (which passes only the SelfContained
# folder and the PerUser MSI: an empty -RequiresDotNet10Dir is skipped, and -Msis says which installers to check).
#
# Checks:
#   - our own binaries and the MSIs: verified with signtool, and must be signed with our certificate;
#   - every other .dll and .exe (third-party and .NET runtime files): must have a valid signature,
#     whether ours or the vendor's (see SignBinaries.ps1 for why nothing may ship unsigned).

param(
    [string]$RequiresDotNet10Dir = '',
    [Parameter(Mandatory)][string]$SelfContainedDir,
    [Parameter(Mandatory)][string]$InstallersOutputDir,
    [string[]]$Msis = @('TimelapseInstaller-PerMachine.msi', 'TimelapseInstaller-PerUser.msi'),
    [string]$SignTool = (Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\10.*\x64\signtool.exe' -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
        Select-Object -First 1 -ExpandProperty FullName),
    [string]$Thumbprint = 'B6FF9831D50B47E1500DD47A0612E01E371CABC4'
)

if (-not $SignTool -or -not (Test-Path $SignTool)) {
    throw "signtool.exe not found under any installed Windows 10 SDK version. Install the Windows 10 SDK, or pass -SignTool <path> explicitly."
}

$firstParty = @(
    'Timelapse.exe',
    'Timelapse.dll',
    'Timelapse-ViewOnly.exe',
    'TimelapseTemplateEditor.exe',
    'TimelapseWpf.Toolkit.dll',
    'DialogUpgradeFiles.dll'
)

$pass = 0
$fail = 0

# Our own binaries and the MSIs: signtool verification, and signed with our certificate
$publishDirs = @($RequiresDotNet10Dir, $SelfContainedDir) | Where-Object { $_ }
$ownFiles = @()
foreach ($name in $firstParty) {
    foreach ($dir in $publishDirs) {
        $ownFiles += Join-Path $dir $name
    }
}
foreach ($msi in $Msis) {
    $ownFiles += Join-Path $InstallersOutputDir $msi
}

foreach ($f in $ownFiles) {
    $name = (Split-Path $f -Parent | Split-Path -Leaf) + '\' + (Split-Path $f -Leaf)
    $ok = $false
    if (Test-Path $f) {
        & $SignTool verify /pa $f 2>&1 | Out-Null
        $ok = ($LASTEXITCODE -eq 0) -and
              ((Get-AuthenticodeSignature -FilePath $f).SignerCertificate.Thumbprint -eq $Thumbprint)
    }
    if ($ok) {
        Write-Host "  PASS  $name" -ForegroundColor Green
        $pass++
    } else {
        Write-Host "  FAIL  $name" -ForegroundColor Red
        $fail++
    }
}

# Every other .dll and .exe in the publish folders: any valid signature
$ownNames = $firstParty | ForEach-Object { $_.ToLowerInvariant() }
foreach ($dir in $publishDirs) {
    # PublishAll.ps1 passes paths containing '..' segments; use the resolved path, so it matches the
    # start of the file paths Get-ChildItem returns
    $dir = (Resolve-Path $dir).Path.TrimEnd('\')
    $dirName = Split-Path $dir -Leaf
    $others = @(Get-ChildItem -Path $dir -Recurse -File -Include '*.dll', '*.exe' |
        Where-Object { -not ($_.DirectoryName -eq $dir -and $ownNames -contains $_.Name.ToLowerInvariant()) })
    $unsigned = @($others | Where-Object { (Get-AuthenticodeSignature -FilePath $_.FullName).Status -ne 'Valid' })
    $good = $others.Count - $unsigned.Count
    $pass += $good
    $fail += $unsigned.Count
    if ($unsigned.Count -eq 0) {
        Write-Host "  PASS  $dirName\ all $good other binaries have valid signatures" -ForegroundColor Green
    } else {
        foreach ($u in $unsigned) {
            Write-Host "  FAIL  $dirName\$($u.FullName.Substring($dir.Length + 1)) - not validly signed" -ForegroundColor Red
        }
    }
}

Write-Host ""
if ($fail -eq 0) {
    Write-Host "  All $pass signatures verified successfully." -ForegroundColor Green
} else {
    Write-Host "  $pass passed, $fail FAILED." -ForegroundColor Red
    exit 1
}
