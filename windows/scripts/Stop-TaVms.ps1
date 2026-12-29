<#
.SYNOPSIS
  Stops every TreeAlarm VMS process on this machine, so that its files can be replaced or removed.

.DESCRIPTION
  Run by the MSI when an upgrade removes the version before it, and by Uninstall-TaVms.ps1. Stops the
  services in dependency order, then ends anything still running from its component directories:
  epmd, which the Erlang runtime leaves behind when RabbitMQ stops, and any child a crashed
  supervisor did not take down with it. Windows PowerShell 5.1.
#>
param(
  [Parameter(Mandatory)] [string] $InstallDir,
  [string] $Slot = '',
  [string] $InstallationId = '',
  [string] $Root = '',
  [string] $RegistryDir = ''
)

$ErrorActionPreference = 'Stop'
if ($Slot) {
  $InstallDir = [IO.Path]::GetFullPath($InstallDir)
  . (Join-Path $PSScriptRoot 'TaVmsSlots.ps1')
  Stop-TaVmsSlot $InstallDir $Slot $InstallationId $Root $RegistryDir
  exit 0
}
# The MSI passes directories as "<dir>\.", a bare trailing backslash would escape the closing quote.
$InstallDir = [IO.Path]::GetFullPath($InstallDir)

foreach ($name in 'TaVmsHost', 'TaVms.RabbitMQ', 'TaVms.Postgres') {
  $service = Get-Service $name -ErrorAction SilentlyContinue
  if ($service -and $service.Status -ne 'Stopped') {
    Write-Host "stopping $name"
    Stop-Service $name -Force
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
  }
}

# Never end a process belonging to a manifest slot service (TaVmsHost-<slot>,
# TaVms.Postgres-<installation>, TaVms.RabbitMQ-<installation>), or a child of one: the shared
# installation directory can hold infrastructure binaries an older slot install started, and an
# MSI upgrade's legacy stop must not take down a neighbour's database, broker or slot.
function Get-ManifestSlotProcessIds {
  $protected = New-Object 'System.Collections.Generic.HashSet[int]'
  $processes = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)
  $frontier = New-Object 'System.Collections.Generic.List[int]'
  $services = @(Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object {
    $_.Name -like 'TaVmsHost-*' -or $_.Name -like 'TaVms.Postgres-*' -or $_.Name -like 'TaVms.RabbitMQ-*'
  })
  foreach ($service in $services) {
    $servicePid = [int]$service.ProcessId
    if ($servicePid -gt 0 -and $protected.Add($servicePid)) { $frontier.Add($servicePid) }
  }
  while ($frontier.Count -gt 0) {
    $parent = $frontier[0]
    $frontier.RemoveAt(0)
    foreach ($child in $processes | Where-Object { [int]$_.ParentProcessId -eq $parent }) {
      $childPid = [int]$child.ProcessId
      if ($protected.Add($childPid)) { $frontier.Add($childPid) }
    }
  }
  return $protected
}

# Only the component directories: nothing else in the installation directory runs. mt_admin is
# no longer shipped, but an upgrade over a version that had it still has to stop its process.
# Not $root: that is the typed [string] $Root parameter above, and PowerShell keeps the type
# constraint for the scope, which would turn a PathInfo into a plain string.
$installRoot = Resolve-Path -LiteralPath $InstallDir -ErrorAction SilentlyContinue
if ($installRoot) {
  $protected = Get-ManifestSlotProcessIds
  $prefixes = 'host', 'vms', 'dotnet', 'dapr', 'consul', 'mediamtx', 'pgsql', 'erlang', 'rabbitmq', 'keycloak', 'jre', 'mt_admin' |
    ForEach-Object { (Join-Path $installRoot.Path $_) + '\' }
  Get-Process | Where-Object {
    $path = $_.Path
    $path -and ($prefixes | Where-Object { $path.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }) -and
      -not $protected.Contains($_.Id)
  } | ForEach-Object {
    Write-Host "ending $($_.Name) ($($_.Id))"
    Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
  }
}
exit 0
