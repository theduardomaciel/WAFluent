<#
.SYNOPSIS
  Drafts a release: the commits since the last tag, the commits not yet on the remote's main,
  and a suggested next version. READ-ONLY — it prints, it never writes, commits or pushes.
  Turning the commit list into user-facing notes is the AI's (or human's) job; the procedure
  is in docs/releasing.md.

.EXAMPLE
  tools\draft-release.ps1

.EXAMPLE
  tools\draft-release.ps1 -Remote origin
#>
[CmdletBinding()]
param(
  [string]$Remote = 'origin'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
  # The last tag names the previous release; everything after it is this release's content.
  $lastTag = git describe --tags --abbrev=0 2>$null
  if ($LASTEXITCODE -ne 0 -or -not $lastTag) {
    throw 'No tag found. This repo releases from tags (vX.Y.Z); tag the first release by hand.'
  }
  $lastTag = $lastTag.Trim()

  $range = "$lastTag..HEAD"
  $subjects = @(git log --no-merges --pretty=format:'%s' $range)
  if ($LASTEXITCODE -ne 0) { throw "git log failed for $range." }
  $subjects = @($subjects | Where-Object { $_ })

  Write-Host "Last release: $lastTag"
  Write-Host "Commits since ${lastTag}: $($subjects.Count)"
  if ($subjects.Count -eq 0) {
    Write-Host 'Nothing to release: HEAD is exactly the last tag.'
    return
  }

  # What has not reached the remote's main yet (the local ref may be stale; fetch to refresh).
  git rev-parse --verify --quiet "$Remote/main" > $null
  if ($LASTEXITCODE -ne 0) {
    Write-Host "warning: $Remote/main is not known locally — run git fetch $Remote to refresh it." -ForegroundColor Yellow
    $notPushed = @()
  } else {
    $notPushed = @(git log --no-merges --pretty=format:'%s' "$Remote/main..HEAD" | Where-Object { $_ })
  }

  # Suggest the next version from the content: breaking -> major, features -> minor, else patch.
  $breaking = @($subjects | Where-Object { $_ -match '^[a-z]+(\([^)]*\))?!:' })
  $bodies = @(git log --no-merges --pretty=format:'%b' $range)
  if ($bodies | Select-String -Pattern 'BREAKING CHANGE' -Quiet) { $breaking += 'footer' }
  $features = @($subjects | Where-Object { $_ -match '^feat(\(|:)' })

  if ($lastTag -notmatch '^v(\d+)\.(\d+)\.(\d+)$') { throw "Last tag '$lastTag' is not vX.Y.Z." }
  $major, $minor, $patch = [int]$Matches[1], [int]$Matches[2], [int]$Matches[3]
  if ($breaking.Count -gt 0) { $major++; $minor = 0; $patch = 0; $why = 'breaking changes present' }
  elseif ($features.Count -gt 0) { $minor++; $patch = 0; $why = "$($features.Count) feat commit(s)" }
  else { $patch++; $why = 'fixes only' }
  $suggested = "$major.$minor.$patch"

  Write-Host "Suggested version: $suggested ($why)" -ForegroundColor Cyan
  Write-Host "Commits not yet on $Remote/main: $($notPushed.Count)"
  Write-Host ''
  Write-Host '--- Commits since the last tag (raw material for the notes) ---'
  foreach ($s in $subjects) { Write-Host "- $s" }
  Write-Host ''
  Write-Host "Next steps (docs/releasing.md): rewrite these as user-facing notes in"
  Write-Host "docs/release-notes/v$suggested.md, commit them, get human approval, then:"
  Write-Host "  tools\release.ps1 -Version $suggested"
}
finally {
  Pop-Location
}
