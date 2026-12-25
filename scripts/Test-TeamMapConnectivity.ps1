#requires -Version 5.1
<#
.SYNOPSIS
Checks local Tailscale status and the private Fleet and Team Map services.
.DESCRIPTION
Run .\scripts\Test-TeamMapConnectivity.ps1 [-Json] [-RequestRefresh] on an authorized workstation.
The default checks only read four fixed HTTPS URLs. An explicit -RequestRefresh
queues one Fleet-wide collector cycle on TDesk and waits up to 150 seconds for
both the inventory timestamp and the manual check timestamp to advance.
Exit 0 requires both health endpoints to report TDesk with data at most 180 seconds
old, a fresh inventory, the map, and confirmation of any requested refresh.
Offline PCs do not make the services unhealthy. Exit 1 means a check failed.
#>
param([switch]$Json, [switch]$RequestRefresh)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http

function Get-LocalTailState {
    $cli = Get-Command tailscale -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$cli) { return 'CLI unavailable' }
    $proc = [Diagnostics.Process]::new()
    try {
        $proc.StartInfo.FileName = $cli.Source
        $proc.StartInfo.Arguments = 'status --json --peers=false'
        $proc.StartInfo.UseShellExecute = $false
        $proc.StartInfo.RedirectStandardOutput = $true
        $proc.StartInfo.RedirectStandardError = $true
        [void]$proc.Start()
        $output = $proc.StandardOutput.ReadToEndAsync()
        if (!$proc.WaitForExit(5000)) { $proc.Kill(); return 'Timeout' }
        if ($proc.ExitCode -eq 0 -and $output.Wait(1000)) {
            $state = ($output.Result | ConvertFrom-Json).BackendState
            if ($state -cin 'Running','Starting','Stopped','NeedsLogin','NeedsMachineAuth','NoState') { return $state }
        }
    } catch { } finally { $proc.Dispose() }
    return 'Unknown'
}

function Get-SafeLabel($value) {
    if ($value -is [string] -and $value -match '^[a-z][a-z0-9_-]{0,62}\z' -and
        $value -notmatch '^(gh[pousr]_|github_pat_|gsd_|sk-|xox[abprs]-|AKIA|ASIA)') { return $value }
    return 'Unknown'
}
function Get-Reading($value) {
    if (($value -is [int] -or $value -is [long] -or $value -is [double] -or $value -is [decimal] -or $value -is [single]) -and
        $value -ge 0 -and $value -lt 10000000) { return $value }
}

function Get-FleetTimestamp($value) {
    if ($value -is [datetime] -or $value -is [datetimeoffset]) { return [datetimeoffset]$value }
    if ($value -is [string] -and $value -match '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{1,7})?(Z|[+-]\d\d:\d\d)\z') {
        return [datetimeoffset]::Parse($value, [Globalization.CultureInfo]::InvariantCulture)
    }
}

function Get-FleetSample([Threading.CancellationToken]$Token) {
    $response = $client.GetAsync($urls.Inventory, $Token).GetAwaiter().GetResult()
    try {
        if ([int]$response.StatusCode -ne 200) { return }
        $doc = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        $stamp = Get-FleetTimestamp $doc.generated
        $manual = Get-FleetTimestamp $doc.summary.manualCheckAt
        if ($null -eq $stamp -or ($doc.summary.manualCheckAt -and $null -eq $manual) -or
            $doc.pcs -isnot [array] -or $doc.pcs.Count -lt 1 -or $doc.pcs.Count -gt 512) { return }
        return [pscustomobject]@{ Generated = $stamp; Manual = $manual }
    } finally { $response.Dispose() }
}

function Invoke-FleetRefresh {
    $result = [ordered]@{ Service = 'Refresh'; Http = $null; State = 'No baseline'; Server = 'TDesk'; AgeSec = $null }
    try {
        $before = Get-FleetSample ([Threading.CancellationToken]::None)
        if ($null -eq $before) { return [pscustomobject]$result }
        $result.State = 'Request failed'
        $response = $client.PostAsync('https://toriesdesktop-1.tail85d2f2.ts.net:8445/refresh', $null).GetAwaiter().GetResult()
        try { $result.Http = [int]$response.StatusCode } finally { $response.Dispose() }
        # Fleet coalesces requests within 15 seconds. Never repeat the POST.
        if ($result.Http -notin 202,429) { return [pscustomobject]$result }
        $result.State = 'No fresh confirmation'
        $deadline = [Threading.CancellationTokenSource]::new(150000)
        try {
            while (!$deadline.Token.WaitHandle.WaitOne(3000)) {
                try { $next = Get-FleetSample $deadline.Token } catch { continue }
                if ($null -eq $next -or $null -eq $next.Manual -or $deadline.IsCancellationRequested) { continue }
                $now = [datetimeoffset]::UtcNow
                $age = ($now - $next.Generated).TotalSeconds
                if ($next.Generated -gt $before.Generated -and
                    ($null -eq $before.Manual -or $next.Manual -gt $before.Manual) -and
                    $next.Manual -le $next.Generated -and ($now - $next.Manual).TotalSeconds -le 180 -and
                    $age -ge -5 -and $age -le 180) {
                    $result.State = 'Confirmed'
                    $result.AgeSec = [math]::Round($age)
                    break
                }
            }
        } finally { $deadline.Dispose() }
    } catch { }
    return [pscustomobject]$result
}

$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$handler.UseCookies = $false
$handler.UseProxy = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(12)
$client.MaxResponseContentBufferSize = 16MB
$client.DefaultRequestHeaders.CacheControl = [Net.Http.Headers.CacheControlHeaderValue]::new()
$client.DefaultRequestHeaders.CacheControl.NoCache = $true
$client.DefaultRequestHeaders.CacheControl.NoStore = $true
$urls = [ordered]@{
    GamingPC = 'https://gamingpc.tail85d2f2.ts.net/api/health'
    TDesk = 'https://toriesdesktop-1.tail85d2f2.ts.net:8445/api/health'
    Inventory = 'https://toriesdesktop-1.tail85d2f2.ts.net:8445/fleet.json'
    TeamMap = 'https://toriesdesktop-1.tail85d2f2.ts.net/project/51?view=team-map'
}
$tail = Get-LocalTailState
$machines = @()
$vmCount = $null
try {
    if ($RequestRefresh) { $refresh = Invoke-FleetRefresh }
    $checks = foreach ($key in $urls.Keys) {
        $check = [ordered]@{ Service = $key; Http = $null; State = 'Unavailable'; Server = $null; AgeSec = $null }
        $response = $null
        try {
            $response = $client.GetAsync($urls[$key]).GetAwaiter().GetResult()
            $check.Http = [int]$response.StatusCode
            if ($check.Http -eq 200) {
                $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $check.State = 'Invalid response'
                if ($key -eq 'TeamMap') {
                    if ($body -match 'data-testid="station-map"') { $check.State = 'Machine tree' }
                    elseif ($body -match 'data-testid="team-map"') { $check.State = 'Team Map' }
                } elseif ($key -ne 'Inventory') {
                    $health = $body | ConvertFrom-Json
                    $check.Server = Get-SafeLabel $health.pc
                    $check.AgeSec = Get-Reading $health.fleetAgeSec
                    if ($check.Server -cne 'TDesk') { $check.State = 'Unexpected server' }
                    elseif ($null -eq $check.AgeSec -or $check.AgeSec -gt 180) { $check.State = 'Stale or missing age' }
                    elseif ($health.status -is [string] -and $health.status -ceq 'ok') { $check.State = 'Healthy' }
                } else {
                    $data = $body | ConvertFrom-Json
                    $stamp = Get-FleetTimestamp $data.generated
                    if ($null -eq $stamp) { throw 'Invalid Fleet timestamp' }
                    $age = ([DateTimeOffset]::UtcNow - $stamp).TotalSeconds
                    $check.AgeSec = [math]::Round($age)
                    $fresh = $age -ge -5 -and $age -le 180
                    if ($data.pcs -is [array] -and $data.pcs.Count -gt 0 -and $data.pcs.Count -le 512) {
                        if ($data.vms -is [array]) { $vmCount = $data.vms.Count }
                        $machines = @(foreach ($pc in $data.pcs) {
                            $reach = if ($fresh -and $pc.reachable -is [bool]) { $pc.reachable }
                            $m = [ordered]@{ PC = Get-SafeLabel $pc.name; Reachable = $reach
                                Cores = $null; Threads = $null; RamGB = $null; FreeGB = $null; DiskGB = $null
                                Lanes = $null; BusyLanes = $null; StaleLanes = $null; ProbeSec = $null }
                            if ($reach) {
                                $m.Cores = Get-Reading $pc.specs.cores
                                $m.Threads = Get-Reading $pc.specs.threads
                                $m.RamGB = Get-Reading $pc.specs.ramGB
                                $m.FreeGB = Get-Reading $pc.freeMemGB
                                $m.DiskGB = Get-Reading $pc.diskFreeGB
                                $m.ProbeSec = Get-Reading $pc.probeSec
                                if ($pc.lanes -is [array]) {
                                    $lanes = @($pc.lanes | Where-Object {
                                        ($_.inRoster -is [bool] -and $_.inRoster) -or $_.state -cin 'working','finishing'
                                    })
                                    $m.Lanes = $lanes.Count
                                    $m.StaleLanes = @($lanes | Where-Object { $_.staleCard }).Count
                                    $m.BusyLanes = @($lanes | Where-Object {
                                        !$_.staleCard -and $_.state -cin 'working','finishing'
                                    }).Count
                                }
                            }
                            [pscustomobject]$m
                        })
                        $check.State = if ($fresh) { 'Fresh' } else { 'Stale or clock skew' }
                    }
                }
            }
        } catch { } finally { if ($response) { $response.Dispose() } }
        [pscustomobject]$check
    }
    if ($RequestRefresh) { $checks += $refresh }
} finally { $client.Dispose() }
$ok = @($checks | Where-Object { $_.State -notin 'Healthy','Fresh','Team Map','Machine tree','Confirmed' }).Count -eq 0
if ($Json) {
    [pscustomobject]@{ OK = $ok; Tailscale = $tail; Checks = $checks; Machines = $machines; VMsReported = $vmCount } |
        ConvertTo-Json -Depth 5
} else {
    "Local Tailscale $tail"
    $checks | Format-Table -AutoSize | Out-String -Width 160
    "VMs reported $vmCount. Blank readings are unknown. Lane counts belong to Fleet."
    $machines | Format-Table -AutoSize | Out-String -Width 180
}
if (!$ok) { exit 1 }
exit 0
