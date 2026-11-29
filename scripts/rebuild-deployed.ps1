<#
.SYNOPSIS
  Project Hub runs this when local main moves. Builds only committed local main and installs it to
  %LOCALAPPDATA%\Programs\DrivePartitionTool, which the desktop shortcut opens.
.DESCRIPTION
  Never closes a running copy: it may be finishing file jobs in the tray. When the installed app is
  open, the finished build waits beside the install as .pending and the script exits 3; the next run
  swaps it in within seconds once the app is closed.
  Exit codes: 0 installed or already current, 3 built and waiting for the app to close, other = failed.
#>
param(
    [string]$Source = (Split-Path $PSScriptRoot -Parent),
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'Programs\DrivePartitionTool'),
    [string]$BuildRoot = (Join-Path $env:LOCALAPPDATA 'DrivePartitionToolDeployment\source')
)
$ErrorActionPreference = 'Stop'
$sourcePath = (Resolve-Path -LiteralPath $Source).ProviderPath
$destinationPath = [IO.Path]::GetFullPath($Destination)
$buildPath = [IO.Path]::GetFullPath($BuildRoot)
if ($buildPath -eq $sourcePath -or $buildPath.StartsWith($sourcePath + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The deployment checkout must be outside the source repository.'
}
$parent = Split-Path $destinationPath -Parent
if (!$parent -or $destinationPath -eq $buildPath -or $buildPath.StartsWith($destinationPath + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The deployment checkout and the installation must be separate directories.'
}
$backup = $destinationPath + '.previous'
$pending = $destinationPath + '.pending'
$stage = $destinationPath + '.staged-' + [Guid]::NewGuid().ToString('N')
$markerName = 'installed-commit.txt'
$exeName = 'DrivePartitionTool.exe'
New-Item -ItemType Directory -Path $parent -Force | Out-Null

function Invoke-DeploymentGit {
    & git @args
    if ($LASTEXITCODE -ne 0) { throw 'Git could not prepare the DrivePartitionTool deployment checkout.' }
}

function Get-Marker([string]$directory) {
    $marker = Join-Path $directory $markerName
    if (!(Test-Path -LiteralPath $marker -PathType Leaf) -or !(Test-Path -LiteralPath (Join-Path $directory $exeName) -PathType Leaf)) { return $null }
    return (Get-Content -LiteralPath $marker -Raw).Trim()
}

# The app, its catalog service or its disk worker running from the install keeps files open.
function Test-InstalledCopyRunning {
    $prefix = $destinationPath + '\'
    $running = @(Get-CimInstance Win32_Process -Property ExecutablePath | Where-Object {
        $_.ExecutablePath -and $_.ExecutablePath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
    })
    return $running.Count -gt 0
}

function Remove-DeploymentDirectory([string]$path) {
    if (!(Test-Path -LiteralPath $path)) { return }
    $directory = Get-Item -LiteralPath $path -Force
    if (!$directory.PSIsContainer -or $directory.Parent.FullName -ne $parent -or
        ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected deployment directory: $path"
    }
    Remove-Item -LiteralPath $directory.FullName -Recurse -Force
}

# Builds $revision in the dedicated checkout and leaves the verified package at $pending.
function Build-Pending([string]$revision) {
    Write-Output "Building DrivePartitionTool $revision from local main."
    New-Item -ItemType Directory -Path (Split-Path $buildPath -Parent) -Force | Out-Null
    $checkoutLock = [IO.File]::Open($buildPath + '.build.lock', 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        $checkoutMarker = Join-Path $buildPath '.git\dpt-deployment'
        if (!(Test-Path -LiteralPath $checkoutMarker -PathType Leaf)) {
            if (Test-Path -LiteralPath $buildPath) { throw "Deployment checkout is already occupied: $buildPath" }
            Invoke-DeploymentGit init $buildPath
            Set-Content -LiteralPath $checkoutMarker -Value 'DrivePartitionTool deployment checkout' -Encoding ascii
        }
        Invoke-DeploymentGit -C $buildPath fetch --no-tags $sourcePath $revision
        Invoke-DeploymentGit -C $buildPath checkout --detach --force $revision
        # publish.ps1 builds and verifies a package in a unique folder under the stage and returns its path.
        $package = $null
        & (Join-Path $buildPath 'publish.ps1') -OutputDirectory $stage | ForEach-Object {
            if ($_ -is [psobject] -and $_.PSObject.Properties['PackageDirectory']) { $package = $_.PackageDirectory } else { $_ }
        }
        if (!$package -or !(Test-Path -LiteralPath (Join-Path $package $exeName) -PathType Leaf)) { throw 'publish.ps1 did not produce a package.' }
        Set-Content -LiteralPath (Join-Path $package $markerName) -Value $revision -Encoding ascii
        Remove-DeploymentDirectory $pending
        [IO.Directory]::Move($package, $pending)
    }
    finally { $checkoutLock.Dispose() }
}

function Install-Pending([string]$revision) {
    Remove-DeploymentDirectory $backup
    if (Test-Path -LiteralPath $destinationPath) { [IO.Directory]::Move($destinationPath, $backup) }
    try { [IO.Directory]::Move($pending, $destinationPath) }
    catch {
        if (Test-Path -LiteralPath $backup) { [IO.Directory]::Move($backup, $destinationPath) }
        throw
    }
    Write-Output "Installed DrivePartitionTool $revision."
}

$exitCode = 0
# Serialize installation and checkout changes across overlapping Hub requests.
$deploymentLock = [IO.File]::Open($destinationPath + '.update.lock', 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if (!(Test-Path -LiteralPath $destinationPath) -and (Test-Path -LiteralPath $backup)) {
        [IO.Directory]::Move($backup, $destinationPath)
    }
    $revision = (Invoke-DeploymentGit -C $sourcePath rev-parse --verify refs/heads/main).Trim()
    if ((Get-Marker $destinationPath) -eq $revision) {
        Remove-DeploymentDirectory $pending
        Write-Output "DrivePartitionTool $revision is already installed. Skipping build."
    }
    else {
        if ((Get-Marker $pending) -ne $revision) { Build-Pending $revision }
        if (Test-InstalledCopyRunning) {
            Write-Output "DrivePartitionTool $revision is ready. It installs after you close the open copy."
            $exitCode = 3
        }
        else { Install-Pending $revision }
    }
}
finally {
    try { Remove-DeploymentDirectory $stage }
    finally { $deploymentLock.Dispose() }
}
exit $exitCode
