<#
.SYNOPSIS
  Manifest slot mode of the Windows installer (plan 47a).

.DESCRIPTION
  One machine-wide MSI/Burn installs the management tool and this script's helpers; every slot gets
  its own version directory under <Root>\instances\<slot>\app\<version>, its own SCM service and
  control pipe, its own firewall group, its own loopback WFP isolation and its own data/config/
  secrets under <Root>\instances\<slot>. The installation's PostgreSQL and RabbitMQ are separate
  services under <Root>\installations\<id>\infrastructure with their own ports, data directories,
  Erlang node name, cookie and distribution/EPMD ports. Updating a slot stages a new version and
  switches only that slot's service; a failed switch rolls it back. Uninstalling a slot never
  removes another slot, the shared package or the saved data.
#>

$ErrorActionPreference = 'Stop'

function Get-TaInstallCli([string] $installDir) {
  $cli = Join-Path $installDir 'ta-install\ta-install.exe'
  if (-not (Test-Path $cli)) { throw "ta-install.exe is missing at $cli" }
  return $cli
}

function Invoke-TaInstall([string] $installDir, [string[]] $arguments) {
  $cli = Get-TaInstallCli $installDir
  & $cli @arguments
  if ($LASTEXITCODE -ne 0) { throw "ta-install $($arguments -join ' ') exited with $LASTEXITCODE" }
}

function Invoke-Cmd([string] $line) {
  & cmd.exe /c $line
  if ($LASTEXITCODE -ne 0) { throw "cmd /c $line exited with $LASTEXITCODE" }
}

function Get-ServiceSidOrNull([string] $serviceName) {
  try {
    $account = New-Object System.Security.Principal.NTAccount('NT SERVICE', $serviceName)
    return $account.Translate([System.Security.Principal.SecurityIdentifier]).Value
  } catch {
    return $null
  }
}

function Set-ServiceSidAndAccount([string] $serviceName) {
  & sc.exe sidtype $serviceName unrestricted | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "sc.exe sidtype $serviceName failed: $LASTEXITCODE" }
  Invoke-Cmd ('sc config "' + $serviceName + '" obj= "NT SERVICE\' + $serviceName + '" password= ""')
  & sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
  & sc.exe failureflag $serviceName 1 | Out-Null
}

function Grant-ServiceAccess([string] $path, [string] $serviceName, [switch] $OnlyService) {
  if (-not (Test-Path $path)) { New-Item -ItemType Directory -Force $path | Out-Null }
  $sid = Get-ServiceSidOrNull $serviceName
  if (-not $sid) { throw "cannot resolve the service SID of $serviceName" }
  if ($OnlyService) {
    & icacls.exe $path /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*${sid}:(OI)(CI)F" /Q | Out-Null
  } else {
    & icacls.exe $path /grant "*${sid}:(OI)(CI)F" /Q | Out-Null
  }
  if ($LASTEXITCODE -ne 0) { throw "icacls $path failed: $LASTEXITCODE" }
}

function Grant-ServiceReadAccess([string] $path, [string] $serviceName) {
  if (-not (Test-Path $path)) { return }
  $sid = Get-ServiceSidOrNull $serviceName
  if (-not $sid) { throw "cannot resolve the service SID of $serviceName" }
  & icacls.exe $path /grant "*${sid}:(OI)(CI)RX" /T /Q | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "icacls $path for $serviceName failed: $LASTEXITCODE" }
}

function Get-JsonFile([string] $path) {
  if (-not (Test-Path $path)) { throw "$path is missing: apply the manifest and render the Windows files first" }
  return (Get-Content $path -Raw | ConvertFrom-Json)
}

# The paths of one slot only: no rendered file is read here, so a first install can resolve the
# active manifest before ta-install render has created instance.json and infrastructure.json.
function Get-SlotPaths([string] $slot, [string] $installationId, [string] $root, [string] $registryDir) {
  if (-not $slot) { throw "-Slot is required" }
  if (-not $installationId) { throw "-InstallationId is required with -Slot" }
  if (-not $root) { $root = Join-Path $env:ProgramData 'TreeAlarm\Instances' }
  $root = [IO.Path]::GetFullPath($root)
  if (-not $registryDir) { $registryDir = Join-Path $env:ProgramData 'TreeAlarm\Registry' }
  $registryDir = [IO.Path]::GetFullPath($registryDir)
  return @{
    Slot = $slot
    InstallationId = $installationId
    Root = $root
    RegistryDir = $registryDir
    Manifest = (Join-Path $root ("installations\$installationId\manifest.json"))
    InstanceJson = (Join-Path $root ("instances\$slot\windows\instance.json"))
    InfraJson = (Join-Path $root ("installations\$installationId\infrastructure\windows\infrastructure.json"))
  }
}

# Verifies through the shared C# guard that (installation id, slot) belong to one active manifest,
# the rendered instance/infrastructure files and the host registry. Called before any service stop,
# install, repair, update or uninstall; `manifest` phase runs before render created the JSON files.
function Assert-SlotIdentity([hashtable] $paths, [string] $installDir, [string] $phase = 'full') {
  Invoke-TaInstall $installDir @(
    'slot', 'verify', '--root', $paths.Root, '--installation', $paths.InstallationId,
    '--slot', $paths.Slot, '--registry', $paths.RegistryDir, '--phase', $phase)
}

function Get-SlotContext([string] $installDir, [string] $slot, [string] $installationId, [string] $root,
  [string] $registryDir) {
  $paths = Get-SlotPaths $slot $installationId $root $registryDir
  Assert-SlotIdentity $paths $installDir 'full'
  return @{
    Slot = $paths.Slot
    InstallationId = $paths.InstallationId
    Root = $paths.Root
    RegistryDir = $paths.RegistryDir
    Manifest = $paths.Manifest
    InstanceJson = $paths.InstanceJson
    InfraJson = $paths.InfraJson
    Instance = (Get-JsonFile $paths.InstanceJson)
    Infra = (Get-JsonFile $paths.InfraJson)
  }
}

function Set-SlotServiceBinPath([string] $serviceName, [string] $binPath) {
  $escaped = $binPath.Replace('"', '\"')
  Invoke-Cmd ('sc config "' + $serviceName + '" binPath= "' + $escaped + '"')
}

function Get-SlotServiceBinPath([string] $serviceName) {
  $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $serviceName
  $value = (Get-ItemProperty -Path $key -Name ImagePath -ErrorAction SilentlyContinue).ImagePath
  if ($value) { return $value }
  return $null
}

function Grant-InfraReadAccess([string] $path, [string] $serviceName) {
  $sid = Get-ServiceSidOrNull $serviceName
  if (-not $sid -or -not (Test-Path $path)) { return }
  & icacls.exe $path /grant "*${sid}:(OI)(CI)R" /Q | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "icacls $path for $serviceName failed: $LASTEXITCODE" }
}

# The installation's admin passwords and Erlang cookie are machine secrets: administrators, SYSTEM
# and the slot services that read them (the host verifies/uses the database credentials) only.
function Protect-InfraSecrets([hashtable] $ctx, [string] $ownServiceName) {
  $secrets = $ctx.Infra.paths.secrets
  if (-not (Test-Path $secrets)) { return }
  $sids = New-Object System.Collections.Generic.List[string]
  $ownSid = Get-ServiceSidOrNull $ownServiceName
  if ($ownSid) { $sids.Add($ownSid) }
  $manifest = Get-JsonFile $ctx.Manifest
  foreach ($other in $manifest.instances) {
    $otherSvc = $other.resources.names.windowsService
    if ($otherSvc -and (Get-Service $otherSvc -ErrorAction SilentlyContinue)) {
      $sid = Get-ServiceSidOrNull $otherSvc
      if ($sid -and -not $sids.Contains($sid)) { $sids.Add($sid) }
    }
  }
  $aclArgs = @($secrets, '/inheritance:r', '/grant:r', '*S-1-5-32-544:(OI)(CI)F', '*S-1-5-18:(OI)(CI)F')
  foreach ($sid in $sids) { $aclArgs += @('/grant:r', "*${sid}:(OI)(CI)R") }
  & icacls.exe @($aclArgs + @('/T', '/Q')) | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "icacls $secrets failed: $LASTEXITCODE" }
}

function Install-SlotFirewall([hashtable] $ctx, [string] $stage, [string] $group) {
  Get-NetFirewallRule -Group $group -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  $common = @{ Group = $group; Direction = 'Inbound'; Action = 'Allow'; Profile = 'Any' }
  $instance = $ctx.Instance
  $webPort = $instance.ports.'web-vms.app'
  if ($webPort) {
    $webExe = Join-Path $stage 'dotnet\web_srv.Server\web_srv.Server.exe'
    New-NetFirewallRule @common -DisplayName ("TreeAlarm VMS " + $ctx.Slot + " - web") -Protocol TCP `
      -LocalPort $webPort -Program $webExe | Out-Null
  }
  if ($instance.mediaMtx) {
    $mtx = Join-Path $stage 'mediamtx\mediamtx.exe'
    New-NetFirewallRule @common -DisplayName ("TreeAlarm VMS " + $ctx.Slot + " - RTSP") -Protocol TCP `
      -LocalPort $instance.ports.'mediamtx.rtsp' -Program $mtx | Out-Null
    New-NetFirewallRule @common -DisplayName ("TreeAlarm VMS " + $ctx.Slot + " - WebRTC") -Protocol TCP `
      -LocalPort $instance.ports.'mediamtx.webrtc' -Program $mtx | Out-Null
    New-NetFirewallRule @common -DisplayName ("TreeAlarm VMS " + $ctx.Slot + " - MediaMTX API") -Protocol TCP `
      -LocalPort $instance.ports.'mediamtx.api' -Program $mtx | Out-Null
    New-NetFirewallRule @common -DisplayName ("TreeAlarm VMS " + $ctx.Slot + " - MediaMTX UDP") -Protocol UDP `
      -LocalPort @($instance.ports.'mediamtx.rtp-udp', $instance.ports.'mediamtx.rtcp-udp', $instance.ports.'mediamtx.ice-udp') `
      -Program $mtx | Out-Null
  }
  if ($instance.services | Where-Object { $_.key -eq 'vmsonvif' }) {
    $onvif = Join-Path $stage 'dotnet\VmsOnvif\VmsOnvif.exe'
    if (Test-Path $onvif) {
      # WS-Discovery ProbeMatch replies come back to whatever UDP port the probe left from.
      New-NetFirewallRule @common -DisplayName ("TreeAlarm VMS " + $ctx.Slot + " - ONVIF discovery") `
        -Protocol UDP -Program $onvif | Out-Null
    }
  }
}

function Initialize-InstallationInfra([hashtable] $ctx, [string] $installSource) {
  $infra = $ctx.Infra
  $infraRoot = $infra.root
  foreach ($key in 'postgres', 'rabbitmq', 'logs', 'config') {
    $dir = if ($infra.paths.$key) { $infra.paths.$key } else { Join-Path $infraRoot $key }
    New-Item -ItemType Directory -Force $dir | Out-Null
  }
  # The installation's PostgreSQL and RabbitMQ services run from their own copy of the binaries
  # under the installation root, not from the machine-wide MSI directory. Updating or removing the
  # management tool then never replaces or stops the shared infrastructure of running slots.
  $infraBin = Join-Path $infraRoot 'bin'
  $infraReady = Join-Path $infraBin '.ready'
  if (-not (Test-Path $infraReady)) {
    New-Item -ItemType Directory -Force $infraBin | Out-Null
    foreach ($component in 'pgsql', 'erlang', 'rabbitmq') {
      $from = Join-Path $installSource $component
      if (-not (Test-Path $from)) { throw "infrastructure component '$component' is missing at $from" }
      $to = Join-Path $infraBin $component
      & robocopy.exe $from $to '/MIR' '/NFL' '/NDL' '/NJH' '/NJS' '/NP'
      if ($LASTEXITCODE -ge 8) {
        throw "copying $component for installation $($ctx.InstallationId) failed with robocopy exit $LASTEXITCODE"
      }
    }
    Set-Content -Path $infraReady -Value 'ok'
  }
  $pgBin = Join-Path $infraBin 'pgsql\bin'
  $rabbitSbin = Join-Path $infraBin 'rabbitmq\sbin'
  $erlHome = Join-Path $infraBin 'erlang'
  $pgService = $infra.names.postgresService
  $pgData = $infra.paths.postgres
  $pgPort = $infra.ports.postgres
  $pgPassword = (Get-Content $infra.secrets.postgresAdminPassword -Raw).Trim()

  if (-not (Test-Path (Join-Path $pgData 'PG_VERSION'))) {
    $pwfile = [IO.Path]::GetTempFileName()
    try {
      [IO.File]::WriteAllText($pwfile, $pgPassword)
      & (Join-Path $pgBin 'initdb.exe') -D $pgData -U postgres "--pwfile=$pwfile" -E UTF8 --locale=C -A scram-sha-256
      if ($LASTEXITCODE -ne 0) { throw "initdb for installation $($ctx.InstallationId) failed with $LASTEXITCODE" }
    } finally {
      Remove-Item $pwfile -Force -ErrorAction SilentlyContinue
    }
  }
  $conf = Join-Path $pgData 'postgresql.conf'
  $includeLine = "include = '" + ($infra.config.postgresql -replace '\\', '/') + "'"
  if (-not (Select-String -Path $conf -SimpleMatch $includeLine -Quiet)) {
    Add-Content $conf "`r`n# TreeAlarm VMS manifest slot`r`n$includeLine`r`n"
  }
  $hba = Join-Path $pgData 'pg_hba.conf'
  $hbaLine = "include '" + ($infra.config.pgHba -replace '\\', '/') + "'"
  if (-not (Select-String -Path $hba -SimpleMatch $hbaLine -Quiet)) {
    Add-Content $hba "`r`n# TreeAlarm VMS manifest slot`r`n$hbaLine`r`n"
  }
  if (-not (Get-Service $pgService -ErrorAction SilentlyContinue)) {
    # Register non-interactively under NetworkService, then give the service its own virtual
    # account and service SID (pg_ctl register would prompt for a password for NT SERVICE).
    & (Join-Path $pgBin 'pg_ctl.exe') register -N $pgService -U "NT AUTHORITY\NetworkService" -D $pgData -S auto -w
    if ($LASTEXITCODE -ne 0) { throw "pg_ctl register $pgService failed with $LASTEXITCODE" }
    Set-ServiceSidAndAccount $pgService
    & sc.exe description $pgService ("PostgreSQL for TreeAlarm VMS installation " + $ctx.InstallationId) | Out-Null
  }
  Grant-ServiceAccess $pgData $pgService -OnlyService
  Grant-ServiceReadAccess $infraBin $pgService
  Grant-InfraReadAccess $infra.paths.config $pgService
  if ((Get-Service $pgService).Status -ne 'Running') { Start-Service $pgService }
  $deadline = (Get-Date).AddSeconds(120)
  while ((Get-Date) -lt $deadline) {
    & (Join-Path $pgBin 'pg_isready.exe') -h 127.0.0.1 -p $pgPort -q
    if ($LASTEXITCODE -eq 0) { break }
    Start-Sleep -Seconds 2
  }
  & (Join-Path $pgBin 'pg_isready.exe') -h 127.0.0.1 -p $pgPort -q
  if ($LASTEXITCODE -ne 0) { throw "PostgreSQL $pgService is not ready on 127.0.0.1:$pgPort" }

  $rmqService = $infra.names.rabbitmqService
  $rmqBase = $infra.paths.rabbitmq
  $env:ERLANG_HOME = $erlHome
  $env:RABBITMQ_BASE = $rmqBase
  $env:RABBITMQ_SERVICENAME = $rmqService
  $env:ERL_EPMD_PORT = [string]$infra.ports.epmd
  $env:ERL_EPMD_ADDRESS = '127.0.0.1'
  Copy-Item $infra.config.rabbitmqEnv (Join-Path $rmqBase 'rabbitmq-env-conf.bat') -Force
  $lines = @(
    '# Generated by the TreeAlarm VMS installer for this installation.',
    ('listeners.tcp.1 = 127.0.0.1:' + $infra.ports.rabbitmq),
    'management.tcp.ip = 127.0.0.1',
    ('management.tcp.port = ' + $infra.ports.'rabbitmq-management'),
    ('distribution.listener.port_range.min = ' + $infra.ports.'erlang-distribution'),
    ('distribution.listener.port_range.max = ' + $infra.ports.'erlang-distribution'),
    'distribution.listener.interface = 127.0.0.1',
    'vm_memory_high_watermark.relative = 0.4',
    'disk_free_limit.absolute = 1GB'
  )
  [IO.File]::WriteAllLines((Join-Path $rmqBase 'rabbitmq.conf'), [string[]]$lines)
  [IO.File]::WriteAllText((Join-Path $rmqBase 'enabled_plugins'), '[rabbitmq_management].')
  $cookiePath = $infra.secrets.rabbitmqCookie
  $cookie = (Get-Content $cookiePath -Raw).Trim()
  if (-not (Get-Service $rmqService -ErrorAction SilentlyContinue)) {
    & (Join-Path $rabbitSbin 'rabbitmq-service.bat') install
    if ($LASTEXITCODE -ne 0) { throw "rabbitmq-service.bat install failed with $LASTEXITCODE" }
    & sc.exe config $rmqService start= auto | Out-Null
    Set-ServiceSidAndAccount $rmqService
    & sc.exe description $rmqService ("RabbitMQ for TreeAlarm VMS installation " + $ctx.InstallationId) | Out-Null
  }
  Grant-ServiceAccess $rmqBase $rmqService -OnlyService
  Grant-ServiceAccess $infra.paths.logs $rmqService
  Grant-ServiceReadAccess $infraBin $rmqService
  Grant-InfraReadAccess $infra.paths.config $rmqService
  if ((Get-Service $rmqService).Status -ne 'Running') { Start-Service $rmqService }
  $ctl = Join-Path $rabbitSbin 'rabbitmqctl.bat'
  $deadline = (Get-Date).AddSeconds(180)
  while ($true) {
    & $ctl --erlang-cookie $cookie await_startup --timeout 10 2>$null
    if ($LASTEXITCODE -eq 0) { break }
    if ((Get-Date) -gt $deadline) { throw "RabbitMQ $rmqService did not start" }
    Start-Sleep -Seconds 3
  }
  $adminUser = $infra.rabbitmqAdminUser
  $adminPass = (Get-Content $infra.secrets.rabbitmqAdminPassword -Raw).Trim()
  $users = & $ctl --erlang-cookie $cookie list_users --silent
  $found = $false
  foreach ($line in $users) {
    if (($line -split '\s+')[0] -eq $adminUser) { $found = $true }
  }
  if ($found) {
    & $ctl --erlang-cookie $cookie change_password $adminUser $adminPass | Out-Null
  } else {
    & $ctl --erlang-cookie $cookie add_user $adminUser $adminPass | Out-Null
  }
  & $ctl --erlang-cookie $cookie set_permissions -p / $adminUser '.*' '.*' '.*' | Out-Null
  & $ctl --erlang-cookie $cookie set_user_tags $adminUser administrator | Out-Null
}

function Install-TaVmsSlot([string] $installDir, [string] $slot, [string] $installationId, [string] $root,
  [string] $version, [string] $registryDir) {
  if (-not $version) {
    $hostExe = Join-Path $installDir 'host\TaVmsHost.exe'
    $version = (Get-Item $hostExe).VersionInfo.ProductVersion
    if (-not $version) { $version = '0.0.0' }
  }
  $installDir = [IO.Path]::GetFullPath($installDir)
  # First install: only the applied manifest and the host registry exist yet. Resolve the pair and
  # paths, verify the active manifest, render instance.json/infrastructure.json, and only then
  # read the full context.
  $paths = Get-SlotPaths $slot $installationId $root $registryDir
  Assert-SlotIdentity $paths $installDir 'manifest'
  Invoke-TaInstall $installDir @(
    'render', $paths.Manifest, '--platform', 'windows', '--root', $paths.Root, '--out', $paths.Root,
    '--apply', '--base-env', (Join-Path $installDir 'config\ta_vms.env'),
    '--assets', (Join-Path $installDir 'assets'), '--registry', $paths.RegistryDir)
  $ctx = Get-SlotContext $installDir $slot $installationId $root $registryDir
  $instance = $ctx.Instance
  $svc = $instance.names.windowsService
  $slotRoot = $instance.paths.root
  $appRoot = Join-Path $slotRoot 'app'
  $stage = Join-Path $appRoot $version
  $stagingId = [guid]::NewGuid().ToString('N')
  $stagingDir = Join-Path $appRoot ('.staging-' + $stagingId)
  $backupDir = Join-Path $appRoot ('.backup-' + $stagingId)
  $logDir = Join-Path $slotRoot 'install-logs'
  New-Item -ItemType Directory -Force $logDir | Out-Null
  Start-Transcript -Path (Join-Path $logDir ('install-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))) | Out-Null
  $serviceExisted = $null -ne (Get-Service $svc -ErrorAction SilentlyContinue)
  $oldBinPath = Get-SlotServiceBinPath $svc
  $newServiceCreated = $false
  $serviceStopped = $false
  $backupMoved = $false
  $stageInstalled = $false
  $exe = $null
  $previousVersion = $version
  try {
    Write-Host "Installing TreeAlarm VMS slot $slot (installation $installationId, version $version)"
    New-Item -ItemType Directory -Force $appRoot | Out-Null
    New-Item -ItemType Directory -Force $stagingDir | Out-Null
    # Stage into a sibling directory first. Paths are passed as separate arguments to robocopy,
    # so spaces in Program Files or the root stay one argument; robocopy exits 0..7 on success.
    & robocopy.exe $installDir $stagingDir '/MIR' '/XD' 'redist' '/NFL' '/NDL' '/NJH' '/NJS' '/NP'
    if ($LASTEXITCODE -ge 8) {
      throw "copying the stage to $stage failed with robocopy exit $LASTEXITCODE"
    }

    # Stop only this slot after staging succeeded: a failed copy leaves a running previous version
    # untouched, and no other slot or the installation's infrastructure is stopped.
    if ($serviceExisted -and (Get-Service $svc).Status -ne 'Stopped') {
      Stop-Service $svc -Force
      (Get-Service $svc).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
      $serviceStopped = $true
    }
    if (Test-Path $stage) { Move-Item $stage $backupDir; $backupMoved = $true }
    Move-Item $stagingDir $stage
    $stageInstalled = $true

    $exe = Join-Path $stage 'host\TaVmsHost.exe'
    $binPath = '"' + $exe + '" --root "' + $ctx.Root + '" --installation "' + $installationId + '" --slot "' + $slot + '"'
    if ($serviceExisted) {
      Set-SlotServiceBinPath $svc $binPath
    } else {
      New-Service -Name $svc -DisplayName ("TreeAlarm VMS " + $slot) -StartupType Automatic `
        -BinaryPathName $binPath -Description ("TreeAlarm VMS slot " + $slot + " of installation " + $installationId) | Out-Null
      Set-ServiceSidAndAccount $svc
      $newServiceCreated = $true
    }

    $paths = $instance.paths
    foreach ($key in 'root', 'data', 'storage', 'exports', 'logs', 'secrets', 'config', 'components', 'staging') {
      if ($paths.$key) { New-Item -ItemType Directory -Force $paths.$key | Out-Null }
    }
    Grant-ServiceAccess $slotRoot $svc -OnlyService
    Grant-ServiceAccess $paths.root $svc
    $keycloakData = Join-Path $installDir 'keycloak\data'
    if ($instance.role -eq 'site' -and (Test-Path $keycloakData)) {
      Grant-ServiceAccess $keycloakData $svc
    }

    Initialize-InstallationInfra $ctx $stage
    Protect-InfraSecrets $ctx $svc

    # Provision this slot's roles, databases and vhost with the generated admin credentials.
    $pgPort = $ctx.Infra.ports.postgres
    $mgmtPort = $ctx.Infra.ports.'rabbitmq-management'
    $pgPassword = (Get-Content $ctx.Infra.secrets.postgresAdminPassword -Raw).Trim()
    $rmqPassword = (Get-Content $ctx.Infra.secrets.rabbitmqAdminPassword -Raw).Trim()
    $oldPgPort = $env:TAVMS_PROVISION_POSTGRES_PORT
    $oldPgPass = $env:TAVMS_PROVISION_POSTGRES_PASSWORD
    $oldRmq = $env:TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL
    try {
      $env:TAVMS_PROVISION_POSTGRES_HOST = '127.0.0.1'
      $env:TAVMS_PROVISION_POSTGRES_PORT = [string]$pgPort
      $env:TAVMS_PROVISION_POSTGRES_USER = 'postgres'
      $env:TAVMS_PROVISION_POSTGRES_PASSWORD = $pgPassword
      $env:TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL = 'http://' + $ctx.Infra.rabbitmqAdminUser + ':' +
        $rmqPassword + '@127.0.0.1:' + $mgmtPort
      Invoke-TaInstall $installDir @(
        'apply', $ctx.Manifest, '--root', $ctx.Root, '--registry', $ctx.RegistryDir,
        '--no-check-host-ports', '--provision', '--base-env', (Join-Path $installDir 'config\ta_vms.env'))
    } finally {
      $env:TAVMS_PROVISION_POSTGRES_PORT = $oldPgPort
      $env:TAVMS_PROVISION_POSTGRES_PASSWORD = $oldPgPass
      $env:TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL = $oldRmq
    }

    & $exe isolation apply --root $ctx.Root --installation $installationId --slot $slot --registry $ctx.RegistryDir
    if ($LASTEXITCODE -ne 0) {
      throw "WFP loopback isolation could not be applied for slot $slot; refusing to start it"
    }

    $regKey = 'HKLM:\' + $instance.names.registryKey
    $storedVersion = (Get-ItemProperty -Path $regKey -Name Version -ErrorAction SilentlyContinue).Version
    if ($storedVersion) { $previousVersion = $storedVersion }

    Start-Service $svc
    # Readiness is an operation in this slot (its own databases and RabbitMQ vhost, then the
    # supervisor reporting that its ordered startup finished), not just the SCM's Running state.
    & $exe ready --root $ctx.Root --installation $installationId --slot $slot `
      --registry $ctx.RegistryDir --timeout 120
    if ($LASTEXITCODE -ne 0) {
      throw "slot $slot is not ready on version $version (TaVmsHost ready exited with $LASTEXITCODE)"
    }
    if ((Get-Service $svc).Status -ne 'Running') {
      throw "slot $slot service $svc is not running after its ready check"
    }
    # Firewall rules and the per-slot registry key switch only after the new version is ready, so
    # a failed start leaves the previous version's rules and metadata untouched.
    Install-SlotFirewall $ctx $stage $instance.names.firewallGroup
    New-Item -Path $regKey -Force | Out-Null
    Set-ItemProperty -Path $regKey -Name InstallFolder -Value $stage
    Set-ItemProperty -Path $regKey -Name Version -Value $version
    Set-ItemProperty -Path $regKey -Name InstallationId -Value $installationId
    Set-ItemProperty -Path $regKey -Name Root -Value $ctx.Root
    Set-ItemProperty -Path $regKey -Name ServiceName -Value $svc
    if ($backupMoved -and (Test-Path $backupDir)) {
      Remove-Item -Path $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Host "Slot $slot installed: service $svc, version $version, data $($instance.paths.root)"
    Write-Host "Done."
    Set-Content -Path (Join-Path $logDir 'last-result.txt') -Value 'installed'
    Stop-Transcript | Out-Null
    exit 0
  } catch {
    Write-Host "SLOT INSTALL FAILED: $_"
    Write-Host $_.ScriptStackTrace
    if ($stagingDir -and (Test-Path $stagingDir)) {
      Remove-Item -Path $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($serviceExisted -and $oldBinPath -and ($serviceStopped -or $backupMoved -or $stageInstalled)) {
      try {
        Write-Host "Slot $slot failed on version $version; rolling back to $previousVersion"
        Stop-Service $svc -Force -ErrorAction SilentlyContinue
        if ($stageInstalled -and (Test-Path $stage)) {
          Remove-Item -Path $stage -Recurse -Force -ErrorAction SilentlyContinue
        }
        if ($backupMoved -and (Test-Path $backupDir)) { Move-Item $backupDir $stage -ErrorAction SilentlyContinue }
        Set-SlotServiceBinPath $svc $oldBinPath
        Start-Service $svc -ErrorAction SilentlyContinue
      } catch { Write-Host "Could not restart the previous slot version: $_" }
    } elseif ($newServiceCreated) {
      if ($exe -and (Test-Path $exe)) {
        & $exe isolation remove --root $ctx.Root --installation $installationId --slot $slot --registry $ctx.RegistryDir 2>$null | Out-Null
      }
      Stop-Service $svc -Force -ErrorAction SilentlyContinue
      sc.exe delete $svc | Out-Null
      Get-NetFirewallRule -Group $instance.names.firewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
      if ($stageInstalled -and (Test-Path $stage)) {
        Remove-Item -Path $stage -Recurse -Force -ErrorAction SilentlyContinue
      }
      if ($backupMoved -and (Test-Path $backupDir)) { Move-Item $backupDir $stage -ErrorAction SilentlyContinue }
    }
    try { Stop-Transcript | Out-Null } catch { }
    exit 1
  }
}

function Stop-TaVmsSlot([string] $installDir, [string] $slot, [string] $installationId, [string] $root,
  [string] $registryDir) {
  $paths = Get-SlotPaths $slot $installationId $root $registryDir
  Invoke-TaInstall $installDir @(
    'slot', 'stop', '--root', $paths.Root, '--installation', $installationId,
    '--slot', $slot, '--registry', $paths.RegistryDir)
}

function Uninstall-TaVmsSlot([string] $installDir, [string] $slot, [string] $installationId, [string] $root,
  [string] $registryDir) {
  $installDir = [IO.Path]::GetFullPath($installDir)
  $ctx = Get-SlotContext $installDir $slot $installationId $root $registryDir
  $instance = $ctx.Instance
  $logDir = Join-Path $instance.paths.root 'install-logs'
  New-Item -ItemType Directory -Force $logDir | Out-Null
  Start-Transcript -Path (Join-Path $logDir ('uninstall-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))) | Out-Null
  try {
    Stop-TaVmsSlot $installDir $slot $installationId $root $registryDir
    if (Test-Path (Join-Path $installDir 'host\TaVmsHost.exe')) {
      & (Join-Path $installDir 'host\TaVmsHost.exe') isolation remove --root $ctx.Root `
        --installation $installationId --slot $slot --registry $ctx.RegistryDir | Out-Null
    }
    # Verified stop + service delete + stage removal via the shared CLI; only this slot's service
    # and its own app directory are touched.
    Invoke-TaInstall $installDir @(
      'slot', 'uninstall', '--root', $ctx.Root, '--installation', $installationId,
      '--slot', $slot, '--registry', $ctx.RegistryDir)
    Get-NetFirewallRule -Group $instance.names.firewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Remove-Item -Path ('HKLM:\' + $instance.names.registryKey) -Recurse -Force -ErrorAction SilentlyContinue

    # Infrastructure is shared by the slots of this installation: remove it only when no other slot
    # service of this installation remains. Saved data is kept either way.
    $otherSlots = $false
    $manifest = Get-JsonFile $ctx.Manifest
    foreach ($other in $manifest.instances) {
      if ($other.slot -eq $slot) { continue }
      $otherSvc = $other.resources.names.windowsService
      if ($otherSvc -and (Get-Service $otherSvc -ErrorAction SilentlyContinue)) { $otherSlots = $true }
    }
    if (-not $otherSlots) {
      foreach ($name in @($ctx.Infra.names.postgresService, $ctx.Infra.names.rabbitmqService)) {
        if ($name -and (Get-Service $name -ErrorAction SilentlyContinue)) {
          Stop-Service $name -Force -ErrorAction SilentlyContinue
          sc.exe delete $name | Out-Null
        }
      }
    }
    Write-Host "Slot $slot removed. Data kept in $($instance.paths.root)"
    Stop-Transcript | Out-Null
    exit 0
  } catch {
    Write-Host "SLOT UNINSTALL FAILED: $_"
    try { Stop-Transcript | Out-Null } catch { }
    exit 1
  }
}

# The shared MSI package must stay while any manifest slot (registered on this host or still a
# service) or its infrastructure service exists.
function Assert-NoSlotsForLegacyUninstall([string] $installDir, [string] $registryDir) {
  $cli = Get-TaInstallCli $installDir
  if (-not $registryDir) { $registryDir = Join-Path $env:ProgramData 'TreeAlarm\Registry' }
  $out = & $cli slot legacy-check --registry ([IO.Path]::GetFullPath($registryDir)) 2>&1
  if ($LASTEXITCODE -ne 0) { throw ($out -join "`n") }
}
