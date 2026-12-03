# SignBinaries.ps1
# Signs every .dll and .exe in a publish folder (and its sub-folders) that is not already validly signed.
# Requires SimplySign Desktop to be running and logged in.
#
# Rules:
#   1. A file that already has a valid signature keeps it (e.g. the .NET runtime files, signed by Microsoft).
#   2. Every other file is signed with our certificate. That includes:
#        - our own binaries (Timelapse.exe, Timelapse.dll, ...);
#        - third-party files that ship unsigned (NuGet DLLs, ffmpeg.exe, the exiftool launcher and its Perl files);
#        - third-party DLLs whose vendor signature was removed when ReadyToRun recompiled them (e.g. Newtonsoft.Json).
#      Windows Smart App Control and App Control policies block unsigned code, even inside a signed app,
#      so a single unsigned DLL can crash Timelapse when it is first loaded.
#   A signature here means "distributed by us, unchanged since"; it does not claim authorship.
#
# Running it again on an already-signed folder signs nothing, as every file is then valid.

param(
    [Parameter(Mandatory)][string]$Directory,
    [string]$SignTool = (Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\10.*\x64\signtool.exe' -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
        Select-Object -First 1 -ExpandProperty FullName),
    [string]$Thumbprint = 'B6FF9831D50B47E1500DD47A0612E01E371CABC4',
    [string]$TimestampUrl = 'http://timestamp.certum.pl'
)

if (-not $SignTool -or -not (Test-Path $SignTool)) {
    throw "signtool.exe not found under any installed Windows 10 SDK version. Install the Windows 10 SDK, or pass -SignTool <path> explicitly."
}

if (-not (Test-Path $Directory)) {
    Write-Host "  ERROR: Publish folder not found: $Directory" -ForegroundColor Red
    exit 1
}
# PublishAll.ps1 passes a path containing '..' segments; use the resolved path, so it matches the
# start of the file paths Get-ChildItem returns
$Directory = (Resolve-Path $Directory).Path.TrimEnd('\')

$binaries = @(Get-ChildItem -Path $Directory -Recurse -File -Include '*.dll', '*.exe' | Sort-Object FullName)
if ($binaries.Count -eq 0) {
    Write-Host "  ERROR: No .dll or .exe files found in: $Directory" -ForegroundColor Red
    exit 1
}

$toSign = @()
$alreadySigned = @{}   # signer name -> count
foreach ($file in $binaries) {
    $signature = Get-AuthenticodeSignature -FilePath $file.FullName
    if ($signature.Status -eq 'Valid') {
        $signer = ($signature.SignerCertificate.Subject -split ',')[0] -replace '^CN=', ''
        $alreadySigned[$signer] = 1 + [int]$alreadySigned[$signer]
    } else {
        if ($signature.Status -ne 'NotSigned') {
            # e.g. HashMismatch: a signature that no longer matches the file; signing replaces it
            Write-Host "  Note: $($file.Name) has an invalid signature ($($signature.Status)); it will be re-signed." -ForegroundColor Yellow
        }
        $toSign += $file.FullName
    }
}

Write-Host "  $($binaries.Count) binaries found in $Directory"
foreach ($signer in ($alreadySigned.Keys | Sort-Object)) {
    Write-Host ("    {0,4} already signed by {1} - kept" -f $alreadySigned[$signer], $signer)
}

if ($toSign.Count -eq 0) {
    Write-Host "  Nothing to sign: every binary already has a valid signature." -ForegroundColor Green
    exit 0
}

Write-Host "  Signing $($toSign.Count) file(s):" -ForegroundColor Cyan
$toSign | ForEach-Object { Write-Host "    $($_.Substring($Directory.Length + 1))" }

# Sign in batches, so the command line stays well under Windows' length limit.
# SimplySign caches the session, so one phone authorization covers all batches.
$batchSize = 40
for ($i = 0; $i -lt $toSign.Count; $i += $batchSize) {
    $batch = $toSign[$i..([Math]::Min($i + $batchSize, $toSign.Count) - 1)]
    & $SignTool sign /sha1 $Thumbprint /fd SHA256 /tr $TimestampUrl /td sha256 /v $batch
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  ERROR: signtool failed (exit code $LASTEXITCODE)" -ForegroundColor Red
        exit $LASTEXITCODE
    }
}

Write-Host "  Signing complete." -ForegroundColor Green
exit 0
