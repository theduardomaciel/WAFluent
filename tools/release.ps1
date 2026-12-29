<#
.SYNOPSIS
  Cuts a release: writes the version into the files that carry one, commits them, tags the commit
  and pushes it. The release workflow builds the installer from the tag and publishes it.

.EXAMPLE
  tools\release.ps1 -Version 0.2.0

.EXAMPLE
  tools\release.ps1 -Version 0.2.0 -WhatIf
  Prints every file change and git command without touching anything.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
  [Parameter(Mandatory = $true, Position = 0)]
  [string]$Version,

  [string]$Remote = 'origin'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
  if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must look like 0.2.0, not '$Version'."
  }

  $tag = "v$Version"

  # The tag has to name the release commit alone, so nothing may be left uncommitted.
  $uncommitted = git status --porcelain
  if ($LASTEXITCODE -ne 0) { throw 'git status failed.' }
  if ($uncommitted) {
    throw "There are uncommitted changes. Commit or stash them, then release again."
  }

  $branch = git rev-parse --abbrev-ref HEAD
  if ($LASTEXITCODE -ne 0) { throw 'git rev-parse failed.' }
  if ($branch -eq 'HEAD') { throw 'HEAD is detached. Check out the branch to release from.' }

  if (git tag --list $tag) { throw "$tag already exists here. Bump the version instead." }
  if (git ls-remote --tags $Remote "refs/tags/$tag") { throw "$tag already exists on $Remote. Bump the version instead." }

  # Each file that spells out a version, and every place in it that does.
  $changed = @(
    @{
      Path  = 'tools\installer.iss'
      Edits = @(
        @{ Pattern = '(?m)^#define Version "\d+\.\d+\.\d+"$'; Replacement = "#define Version `"$Version`"" }
        @{ Pattern = '(-p:Version=)\d+\.\d+\.\d+'; Replacement = '${1}' + $Version }
      )
    }
    @{
      # The version a build from source reports to Services/Updater.cs: the release workflow passes
      # the tag's version instead, and this keeps a local build from claiming to be newer than it.
      Path  = 'src\WhatsAppNative.csproj'
      Edits = @(
        @{ Pattern = '(?m)^(\s*<Version>)\d+\.\d+\.\d+(</Version>)$'; Replacement = '${1}' + $Version + '${2}' }
      )
    }
    @{
      Path  = 'README.md'
      Edits = @(
        @{ Pattern = '(-p:Version=)\d+\.\d+\.\d+'; Replacement = '${1}' + $Version }
        @{ Pattern = '(version-v)\d+\.\d+\.\d+'; Replacement = '${1}' + $Version }
        @{ Pattern = '(version v)\d+\.\d+\.\d+'; Replacement = '${1}' + $Version }
      )
    }
  )

  foreach ($file in $changed) {
    $path = Join-Path $root $file.Path
    $before = [System.IO.File]::ReadAllText($path)
    $text = $before
    foreach ($edit in $file.Edits) {
      $text = $text -replace $edit.Pattern, $edit.Replacement
    }
    if ($text -eq $before) {
      throw "Nothing in $($file.Path) matched a version to replace. Update tools\release.ps1."
    }
    if ($PSCmdlet.ShouldProcess($file.Path, "write version $Version")) {
      # Byte-for-byte apart from the version: UTF-8 without a BOM, and the line endings it found.
      [System.IO.File]::WriteAllText($path, $text)
    }
  }

  $released = $PSCmdlet.ShouldProcess("$branch -> $Remote", "commit, tag $tag and push")
  if ($released) {
    git add tools/installer.iss src/WhatsAppNative.csproj README.md
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    git commit -m "Release $tag"
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
    git tag -a $tag -m "WAFluent $Version"
    if ($LASTEXITCODE -ne 0) { throw 'git tag failed.' }
    git push $Remote $branch
    if ($LASTEXITCODE -ne 0) { throw 'Pushing the commit failed, so the tag was not pushed either.' }
    git push $Remote $tag
    if ($LASTEXITCODE -ne 0) { throw "Pushing the tag failed. Push it with: git push $Remote $tag" }
  }

  $url = git remote get-url $Remote
  $repo = if ($url -match '[:/]([^/:]+/[^/]+?)(\.git)?$') { $Matches[1] } else { $null }
  if ($released) {
    Write-Host "Tagged $tag. The release workflow builds and publishes it:"
  }
  else {
    Write-Host "Nothing was changed. Without -WhatIf this would tag $tag and push it:"
  }
  if ($repo) { Write-Host "  https://github.com/$repo/actions/workflows/release.yml" }
}
finally {
  Pop-Location
}
