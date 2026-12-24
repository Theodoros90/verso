<#
.SYNOPSIS
  Puts the OCR language data (tessdata_best, Apache-2.0) in a folder for the Worker's Ocr:TessdataPath (ADR 0068), each file checked against its pinned SHA-256.

.DESCRIPTION
  The files come from the official tesseract-ocr/tessdata_best repository at a pinned commit. A file already in the folder with the right SHA-256 is kept;
  one with another SHA-256 is replaced. A download whose SHA-256 differs from the pin is deleted and the script fails: nothing unverified is left behind.

  On a server without internet, use -Source with a folder from the offline bundle that holds the same files (they are checked the same way).
  Default languages: eng and osd (orientation detection, always needed). Add ell (Greek) or others with -Languages; a language without a pin is refused:
  add its pin below after checking the file.

.PARAMETER Destination
  The folder to fill (created when missing). Default: tools/ocr/tessdata (used by Development and the tests; ignored by git).

.PARAMETER Languages
  Tesseract language codes besides osd. Default: eng.

.PARAMETER Source
  A folder to copy the files from instead of downloading them (the offline bundle).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools/ocr/install-tessdata.ps1
  powershell -ExecutionPolicy Bypass -File tools/ocr/install-tessdata.ps1 -Destination D:\Verso\tessdata -Languages eng,ell -Source E:\bundle\tessdata
#>
param(
    [string]$Destination = (Join-Path $PSScriptRoot 'tessdata'),
    [string[]]$Languages = @('eng'),
    [string]$Source = ''
)

$ErrorActionPreference = 'Stop'

# tessdata_best at commit e12c65a915945e4c28e237a9b52bc4a8f39a0cec (read 2026-12-24). Change a pin only after checking the new file.
$commit = 'e12c65a915945e4c28e237a9b52bc4a8f39a0cec'
$pins = @{
    'eng' = '8280AED0782FE27257A68EA10FE7EF324CA0F8D85BD2FD145D1C2B560BCB66BA'
    'ell' = '288B4EA00BAB450CF39893D22F04A2835A8469B673B5B20DCB39B159D1BBC9B8'
    'osd' = '9CF5D576FCC47564F11265841E5CA839001E7E6F38FF7F7AACF46D15A96B00FF'
}

$wanted = @($Languages | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ -and $_ -ne 'osd' }) + 'osd'
foreach ($language in $wanted) {
    if (-not $pins.ContainsKey($language)) { throw "No pinned SHA-256 for '$language'. Add one to $PSCommandPath after checking the file." }
}

New-Item -ItemType Directory -Force $Destination | Out-Null
foreach ($language in $wanted) {
    $file = Join-Path $Destination "$language.traineddata"
    if ((Test-Path $file) -and (Get-FileHash $file -Algorithm SHA256).Hash -eq $pins[$language]) {
        Write-Host "$language.traineddata: already in place"
        continue
    }

    $temporary = "$file.download"
    if ($Source) {
        Copy-Item (Join-Path $Source "$language.traineddata") $temporary -Force
    }
    else {
        $previous = $ProgressPreference
        $ProgressPreference = 'SilentlyContinue'
        try { Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/tesseract-ocr/tessdata_best/$commit/$language.traineddata" -OutFile $temporary }
        finally { $ProgressPreference = $previous }
    }

    $hash = (Get-FileHash $temporary -Algorithm SHA256).Hash
    if ($hash -ne $pins[$language]) {
        Remove-Item $temporary -Force
        throw "$language.traineddata has SHA-256 $hash, expected $($pins[$language]). Not installed."
    }

    Move-Item $temporary $file -Force
    Write-Host "$language.traineddata: installed"
}

$global:LASTEXITCODE = 0
