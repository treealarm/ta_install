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

function Get-JsonFile([string] $path) {
  if (-not (Test-Path $path)) { throw "$path is missing: apply the manifest and render the Windows files first" }
  return (Get-Content $path -Raw | ConvertFrom-Json)
}

function Get-SlotContext([string] $slot, [string] $installationId, [string] $root, [string] $registryDir) {
  if (-not $slot) { throw "-Slot is required" }
  if (-not $installationId) { throw "-InstallationId is required with -Slot" }
  if (-not $root) { $root = Join-Path $env:ProgramData 'TreeAlarm\Instances' }
  $root = [IO.Path]::GetFullPath($root)
  if (-not $registryDir) { $registryDir = Join-Path $env:ProgramData 'TreeAlarm\Registry' }
  $registryDir = [IO.Path]::GetFullPath($registryDir)
  $manifest = Join-Path $root ("installations\$installationId\manifest.json")
  $instanceJson = Join-Path $root ("instances\$slot\windows\instance.json")
  $infraJson = Join-Path $root ("installations\$installationId\infrastructure\windows\infrastructure.json")
  return @{
    Slot = $slot
    InstallationId = $installationId
    Root = $root
    RegistryDir = $registryDir
    Manifest = $manifest
    InstanceJson = $instanceJson
    InfraJson = $infraJson
    Instance = (Get-JsonFile $instanceJson)
    Infra = (Get-JsonFile $infraJson)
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

function Initialize-InstallationInfra([hashtable] $ctx, [string] $installDir) {
  $infra = $ctx.Infra
  $infraRoot = $infra.root
  foreach ($key in 'postgres', 'rabbitmq', 'logs', 'config') {
    $dir = if ($infra.paths.$key) { $infra.paths.$key } else { Join-Path $infraRoot $key }
    New-Item -ItemType Directory -Force $dir | Out-Null
  }
  $pgService = $infra.names.postgresService
  $pgData = $infra.paths.postgres
  $pgPort = $infra.ports.postgres
  $pgPassword = (Get-Content $infra.secrets.postgresAdminPassword -Raw).Trim()

  if (-not (Test-Path (Join-Path $pgData 'PG_VERSION'))) {
    $bin = Join-Path $installDir 'pgsql\bin'
    $pwfile = [IO.Path]::GetTempFileName()
    try {
      [IO.File]::WriteAllText($pwfile, $pgPassword)
      & (Join-Path $bin 'initdb.exe') -D $pgData -U postgres "--pwfile=$pwfile" -E UTF8 --locale=C -A scram-sha-256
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
    & (Join-Path $installDir 'pgsql\bin\pg_ctl.exe') register -N $pgService -U "NT AUTHORITY\NetworkService" -D $pgData -S auto -w
    if ($LASTEXITCODE -ne 0) { throw "pg_ctl register $pgService failed with $LASTEXITCODE" }
    Set-ServiceSidAndAccount $pgService
    & sc.exe description $pgService ("PostgreSQL for TreeAlarm VMS installation " + $ctx.InstallationId) | Out-Null
  }
  Grant-ServiceAccess $pgData $pgService -OnlyService
  Grant-InfraReadAccess $infra.paths.config $pgService
  if ((Get-Service $pgService).Status -ne 'Running') { Start-Service $pgService }
  $deadline = (Get-Date).AddSeconds(120)
  while ((Get-Date) -lt $deadline) {
    & (Join-Path $installDir 'pgsql\bin\pg_isready.exe') -h 127.0.0.1 -p $pgPort -q
    if ($LASTEXITCODE -eq 0) { break }
    Start-Sleep -Seconds 2
  }
  & (Join-Path $installDir 'pgsql\bin\pg_isready.exe') -h 127.0.0.1 -p $pgPort -q
  if ($LASTEXITCODE -ne 0) { throw "PostgreSQL $pgService is not ready on 127.0.0.1:$pgPort" }

  $rmqService = $infra.names.rabbitmqService
  $rmqBase = $infra.paths.rabbitmq
  $env:ERLANG_HOME = Join-Path $installDir 'erlang'
  $env:RABBITMQ_BASE = $rmqBase
  $env:RABBITMQ_SERVICENAME = $rmqService
  $env:ERL_EPMD_PORT = [string]$infra.ports.epmd
  $env:ERL_EPMD_ADDRESS = '127.0.0.1'
  Copy-Item $infra.config.rabbitmqEnv (Join-Path $rmqBase 'rabbitmq-env-conf.bat') -Force
  $lines = @(
    '# Generated by the TreeAlarm VMS installer for this installation.',
    ('listeners.tcp.1 = 127.0.0.1:' + $infra.ports.rabbitmq),
    'management.tcp.ip = 127.0.0.1',
    ('management.tcp.port = ' + $infra.ports.'rabbitmq-management')
  )
  [IO.File]::WriteAllLines((Join-Path $rmqBase 'rabbitmq.conf'), [string[]]$lines)
  [IO.File]::WriteAllText((Join-Path $rmqBase 'enabled_plugins'), '[rabbitmq_management].')
  $cookiePath = $infra.secrets.rabbitmqCookie
  $cookie = (Get-Content $cookiePath -Raw).Trim()
  if (-not (Get-Service $rmqService -ErrorAction SilentlyContinue)) {
    & (Join-Path $installDir 'rabbitmq\sbin\rabbitmq-service.bat') install
    if ($LASTEXITCODE -ne 0) { throw "rabbitmq-service.bat install failed with $LASTEXITCODE" }
    & sc.exe config $rmqService start= auto | Out-Null
    Set-ServiceSidAndAccount $rmqService
    & sc.exe description $rmqService ("RabbitMQ for TreeAlarm VMS installation " + $ctx.InstallationId) | Out-Null
  }
  Grant-ServiceAccess $rmqBase $rmqService -OnlyService
  Grant-ServiceAccess $infra.paths.logs $rmqService
  Grant-InfraReadAccess $infra.paths.config $rmqService
  if ((Get-Service $rmqService).Status -ne 'Running') { Start-Service $rmqService }
  $ctl = Join-Path $installDir 'rabbitmq\sbin\rabbitmqctl.bat'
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
  $ctx = Get-SlotContext $slot $installationId $root $registryDir
  Invoke-TaInstall $installDir @(
    'render', $ctx.Manifest, '--platform', 'windows', '--root', $ctx.Root, '--out', $ctx.Root,
    '--apply', '--base-env', (Join-Path $installDir 'config\ta_vms.env'),
    '--assets', (Join-Path $installDir 'assets'), '--registry', $ctx.RegistryDir)
  $ctx = Get-SlotContext $slot $installationId $root $registryDir
  $instance = $ctx.Instance
  $svc = $instance.names.windowsService
  $slotRoot = $instance.paths.root
  $stage = Join-Path $slotRoot ("app\$version")
  $logDir = Join-Path $slotRoot 'install-logs'
  New-Item -ItemType Directory -Force $logDir | Out-Null
  Start-Transcript -Path (Join-Path $logDir ('install-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))) | Out-Null
  $serviceExisted = $null -ne (Get-Service $svc -ErrorAction SilentlyContinue)
  $oldBinPath = Get-SlotServiceBinPath $svc
  $newServiceCreated = $false
  try {
    Write-Host "Installing TreeAlarm VMS slot $slot (installation $installationId, version $version)"
    # Stop this slot only, before staging: a repair over the same version replaces files the
    # service holds open; other slots and the shared infrastructure are untouched.
    if ($serviceExisted -and (Get-Service $svc).Status -ne 'Stopped') {
      Stop-Service $svc -Force
      (Get-Service $svc).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
    }
    New-Item -ItemType Directory -Force $stage | Out-Null
    $copy = Start-Process -FilePath 'robocopy.exe' -ArgumentList @(
      $installDir, $stage, '/MIR', '/XD', 'redist', '/NFL', '/NDL', '/NJH', '/NJS', '/NP') -Wait -PassThru
    if ($copy.ExitCode -ge 8) { throw "copying the stage to $stage failed with robocopy exit $($copy.ExitCode)" }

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

    Initialize-InstallationInfra $ctx $installDir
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
    $previousVersion = (Get-ItemProperty -Path $regKey -Name Version -ErrorAction SilentlyContinue).Version
    if (-not $previousVersion) { $previousVersion = $version }

    Start-Service $svc
    Start-Sleep -Seconds 3
    if ((Get-Service $svc).Status -ne 'Running') {
      if ($serviceExisted -and $oldBinPath) {
        Write-Host "Slot $slot did not stay running on version $version; rolling back to $previousVersion"
        Stop-Service $svc -Force -ErrorAction SilentlyContinue
        Set-SlotServiceBinPath $svc $oldBinPath
        Start-Service $svc
        throw "slot $slot failed to start on version $version; rolled back"
      }
      throw "slot $slot did not stay running on version $version"
    }
    # Firewall rules and the per-slot registry key switch only after the new version is running,
    # so a failed start leaves the previous version's rules and metadata untouched.
    Install-SlotFirewall $ctx $stage $instance.names.firewallGroup
    New-Item -Path $regKey -Force | Out-Null
    Set-ItemProperty -Path $regKey -Name InstallFolder -Value $stage
    Set-ItemProperty -Path $regKey -Name Version -Value $version
    Set-ItemProperty -Path $regKey -Name InstallationId -Value $installationId
    Set-ItemProperty -Path $regKey -Name Root -Value $ctx.Root
    Set-ItemProperty -Path $regKey -Name ServiceName -Value $svc
    Write-Host "Slot $slot installed: service $svc, version $version, data $($instance.paths.root)"
    Write-Host "Done."
    Set-Content -Path (Join-Path $logDir 'last-result.txt') -Value 'installed'
    Stop-Transcript | Out-Null
    exit 0
  } catch {
    Write-Host "SLOT INSTALL FAILED: $_"
    Write-Host $_.ScriptStackTrace
    if ($serviceExisted -and $oldBinPath) {
      try {
        Stop-Service $svc -Force -ErrorAction SilentlyContinue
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
    }
    try { Stop-Transcript | Out-Null } catch { }
    exit 1
  }
}

function Stop-TaVmsSlot([string] $slot, [string] $installationId, [string] $root, [string] $registryDir) {
  $ctx = Get-SlotContext $slot $installationId $root $registryDir
  $svc = $ctx.Instance.names.windowsService
  $service = Get-Service $svc -ErrorAction SilentlyContinue
  if ($service -and $service.Status -ne 'Stopped') {
    Write-Host "stopping $svc"
    Stop-Service $svc -Force
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
  }
  $appPrefix = (Join-Path $ctx.Instance.paths.root 'app').TrimEnd('\') + '\'
  Get-Process | Where-Object {
    $path = $_.Path
    $path -and $path.StartsWith($appPrefix, [StringComparison]::OrdinalIgnoreCase)
  } | ForEach-Object {
    Write-Host "ending $($_.Name) ($($_.Id))"
    Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
  }
}

function Uninstall-TaVmsSlot([string] $installDir, [string] $slot, [string] $installationId, [string] $root,
  [string] $registryDir) {
  $installDir = [IO.Path]::GetFullPath($installDir)
  $ctx = Get-SlotContext $slot $installationId $root $registryDir
  $instance = $ctx.Instance
  $svc = $instance.names.windowsService
  $logDir = Join-Path $instance.paths.root 'install-logs'
  New-Item -ItemType Directory -Force $logDir | Out-Null
  Start-Transcript -Path (Join-Path $logDir ('uninstall-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))) | Out-Null
  try {
    Stop-TaVmsSlot $slot $installationId $root $registryDir
    if (Test-Path (Join-Path $installDir 'host\TaVmsHost.exe')) {
      & (Join-Path $installDir 'host\TaVmsHost.exe') isolation remove --root $ctx.Root `
        --installation $installationId --slot $slot --registry $ctx.RegistryDir | Out-Null
    }
    if (Get-Service $svc -ErrorAction SilentlyContinue) { sc.exe delete $svc | Out-Null }
    Get-NetFirewallRule -Group $instance.names.firewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Remove-Item -Path ('HKLM:\' + $instance.names.registryKey) -Recurse -Force -ErrorAction SilentlyContinue
    $app = Join-Path $instance.paths.root 'app'
    if (Test-Path $app) { Remove-Item $app -Recurse -Force -ErrorAction SilentlyContinue }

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

function Assert-NoSlotsForLegacyUninstall {
  $slots = @(Get-Service -Name 'TaVmsHost-ta*' -ErrorAction SilentlyContinue)
  if ($slots.Count -gt 0) {
    throw ("Manifest slots are still installed (" + (($slots | ForEach-Object { $_.Name }) -join ', ') +
      "): uninstall each slot before removing the shared package")
  }
}
