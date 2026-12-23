<#
.SYNOPSIS
  Fail when a file under -Folder carries this PC's user name, user profile path or repo folder.
.DESCRIPTION
  Every file is searched as raw bytes, whatever its extension, for UTF-8 and UTF-16LE text, ignoring case, with either slash.
  What to look for comes from this PC at run time. The user name counts only as a folder in a path (a slash before it and no
  letter, digit, _ or - after it, or its short NAME~1 form), so a user name that is also an ordinary word does not trip on
  other people's files. A .pdb stores a path in pieces without slashes, so there the bare user name counts. Compressed content (a zip, a packed .xll) is not opened: check those files before they are packed.
  Output names files and kinds of hit only, never the text found. Exit 0: clean. Exit 1: a hit, or nothing could be checked.
.PARAMETER Folder
  The folder to check, with everything under it.
.PARAMETER Allow
  A text that is there on purpose; it is blanked out before the search. Only a -LocalOnly build uses it.
#>
#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [string]$Allow
)
$ErrorActionPreference = 'Stop'

# One byte = one char, so the regex engine searches the bytes themselves, at odd and even offsets alike.
$latin1 = [Text.Encoding]::Latin1
$encodings = [ordered]@{ 'UTF-8' = [Text.UTF8Encoding]::new($false); 'UTF-16' = [Text.Encoding]::Unicode }
$options = [Text.RegularExpressions.RegexOptions]'IgnoreCase, CultureInvariant'

function Get-Bytes([string]$text, $encoding) { [regex]::Escape($latin1.GetString($encoding.GetBytes($text))) }
function Get-PathPattern([string]$path, $encoding) {
    $slash = '(?:' + (Get-Bytes '\' $encoding) + '|' + (Get-Bytes '/' $encoding) + ')'
    $parts = foreach ($part in ($path -split '[\\/]+' | Where-Object { $_ })) {
        # IgnoreCase folds single bytes only, so a letter outside ASCII needs its other cases spelled out.
        '(?:' + ((@($part, $part.ToLowerInvariant(), $part.ToUpperInvariant()) | ForEach-Object { Get-Bytes $_ $encoding }) -join '|') + ')'
    }
    $parts -join "$slash+"
}

$user = $env:USERNAME
$userProfilePath = $env:USERPROFILE
if (-not $user -or -not $userProfilePath) { Write-Host 'FAIL: USERNAME or USERPROFILE is not set, so there is nothing to look for.'; exit 1 }
$repo = Split-Path -Parent $PSScriptRoot

$searches = foreach ($name in $encodings.Keys) {
    $encoding = $encodings[$name]
    $slash = '(?:' + (Get-Bytes '\' $encoding) + '|' + (Get-Bytes '/' $encoding) + ')'
    $wordByte = if ($name -eq 'UTF-16') { '[A-Za-z0-9_-]\x00' } else { '[A-Za-z0-9_-]' }
    $userPattern = $slash + (Get-PathPattern $user $encoding) + "(?!$wordByte)"
    $stem = $user -replace '[ .]', ''
    if ($stem.Length -gt 6) { $userPattern += '|' + $slash + (Get-Bytes ($stem.Substring(0, 6) + '~') $encoding) }
    [pscustomobject]@{ Kind = "user name ($name)"; Regex = [regex]::new($userPattern, $options) }
    [pscustomobject]@{ Kind = "profile path ($name)"; Regex = [regex]::new((Get-PathPattern $userProfilePath $encoding), $options) }
    [pscustomobject]@{ Kind = "repo folder ($name)"; Regex = [regex]::new((Get-PathPattern $repo $encoding), $options) }
}
$pdbSearches = foreach ($name in $encodings.Keys) {
    [pscustomobject]@{ Kind = "bare user name ($name)"; Regex = [regex]::new((Get-PathPattern $user $encodings[$name]), $options) }
}
$allowed = if ($Allow) { foreach ($encoding in $encodings.Values) { [regex]::new((Get-PathPattern $Allow $encoding), $options) } }

if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { Write-Host 'FAIL: the folder to check does not exist.'; exit 1 }
$root = (Resolve-Path -LiteralPath $Folder).ProviderPath
try { $files = @(Get-ChildItem -LiteralPath $root -Recurse -File -Force) }
catch { Write-Host 'FAIL: the folder could not be listed.'; exit 1 }
if ($files.Count -eq 0) { Write-Host 'FAIL: the folder to check is empty.'; exit 1 }

$bad = 0
foreach ($file in $files) {
    # The file's own name is printed, so it must not carry what the search is for.
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName) -replace [regex]::Escape($user), '***'
    try { $text = $latin1.GetString([IO.File]::ReadAllBytes($file.FullName)) }
    catch { Write-Host "  ${relative}: could not be read"; $bad++; continue }
    foreach ($a in $allowed) { $text = $a.Replace($text, "`u{1}") }
    $wanted = if ($file.Extension -eq '.pdb') { @($searches) + @($pdbSearches) } else { $searches }
    $kinds = @($wanted | Where-Object { $_.Regex.IsMatch($text) } | ForEach-Object Kind)
    if ($kinds) { Write-Host "  ${relative}: $($kinds -join ', ')"; $bad++ }
}

if ($bad) { Write-Host "FAIL: $bad of $($files.Count) files carry a local name or path, or could not be read."; exit 1 }
Write-Host "OK: $($files.Count) files checked, no local name or path."
exit 0
