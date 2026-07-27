param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-f0-9]{40}$')]
    [string]$ExpectedFrontendCommit,

    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-f0-9]{40}$')]
    [string]$ExpectedBackendCommit,

    [string]$ExpectedFrontendBranch = 'fix/phase-5a1-r2-release-integrity',

    [string]$ExpectedBackendBranch = 'fix/phase-5a1-r2-release-integrity',

    [string]$FrontendRoot,
    [string]$ReportPath = (Join-Path $env:TEMP 'skpd-phase5a1-acceptance.latest.json'),
    [string]$QaOutputRoot = (Join-Path $env:TEMP 'skpd-phase5a1-qa-output')
)

$ErrorActionPreference = 'Stop'
$apiRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$FrontendRoot = if ([string]::IsNullOrWhiteSpace($FrontendRoot)) {
    (Resolve-Path (Join-Path $PSScriptRoot '..\..\skpd-multi-tenant-web')).Path
}
else {
    (Resolve-Path $FrontendRoot).Path
}
$stages = [System.Collections.Generic.List[object]]::new()
$apiProcess = $null
$webProcess = $null
$publicPassed = $false
$browserPassed = $false
$cssPassed = $false
$failed = $false
$stageNames = @{
    1 = 'Release source verification'; 2 = 'Locked restore/build';
    3 = 'API role/security matrix'; 4 = 'QA same-origin preflight';
    5 = 'Browser auth/session'; 6 = 'Admin visual';
    7 = 'Read-only public tenant render'; 8 = 'Custom CSS recurring smoke';
    9 = 'Media smoke'; 10 = 'Metadata head verification';
    11 = 'Sitemap/robots smoke'; 12 = 'Fixture cleanup';
    13 = 'Artifact packaging'; 14 = 'Manifest finalization'
}
$QaOutputRoot = [System.IO.Path]::GetFullPath($QaOutputRoot)
$roleReport = Join-Path $QaOutputRoot 'role-matrix.md'
$browserReport = Join-Path $QaOutputRoot 'browser-smoke.md'
$browserJson = Join-Path $QaOutputRoot 'browser-smoke.json'
$browserScreenshots = Join-Path $QaOutputRoot 'browser-screenshots'
$publicReport = Join-Path $QaOutputRoot 'public-render.md'
$publicJson = Join-Path $QaOutputRoot 'public-render.json'
$publicScreenshots = Join-Path $QaOutputRoot 'public-screenshots'
New-Item -ItemType Directory -Path $QaOutputRoot -Force | Out-Null

function Add-Stage([int]$Number, [string]$Name, [string]$Status, [long]$DurationMs, [string]$Reason) {
    $safeReason = (($Reason -replace '[\r\n]+', ' ') -replace '[^\x20-\x7E]', '?')
    if ($safeReason.Length -gt 180) { $safeReason = $safeReason.Substring(0, 180) }
    $stages.Add([ordered]@{
        number = $Number
        name = $Name
        status = $Status
        durationMs = $DurationMs
        reason = $safeReason
    })
}

function Invoke-Stage([int]$Number, [string]$Name, [scriptblock]$Action) {
    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        & $Action
        $timer.Stop()
        Add-Stage $Number $Name 'PASS' $timer.ElapsedMilliseconds 'ok'
        return $true
    }
    catch {
        $timer.Stop()
        Add-Stage $Number $Name 'FAIL' $timer.ElapsedMilliseconds $_.Exception.Message
        $script:failed = $true
        return $false
    }
}

function Skip-Stage([int]$Number, [string]$Name, [string]$Reason) {
    Add-Stage $Number $Name 'SKIPPED' 0 $Reason
}

function Invoke-CommandChecked([string]$File, [string[]]$Arguments, [string]$WorkingDirectory) {
    Push-Location $WorkingDirectory
    try {
        & $File @Arguments | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "$File exited with code $LASTEXITCODE" }
    }
    finally {
        Pop-Location
    }
}

function Wait-Http([string]$Url, [int]$Seconds = 40) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $status = & curl.exe -sS --max-time 2 -o NUL -w '%{http_code}' $Url
        if ($LASTEXITCODE -eq 0 -and [int]$status -ge 200 -and [int]$status -lt 400) { return }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)
    throw "service readiness timeout"
}

function Get-HostStatus([string]$HostHeader, [string]$Path) {
    $value = & curl.exe -sS -o NUL -w '%{http_code}' -H "Host: $HostHeader" "http://127.0.0.1:3005$Path"
    if ($LASTEXITCODE -ne 0) { throw "host request failed" }
    return [int]$value
}

function Assert-Status([int]$Actual, [int]$Expected, [string]$Label) {
    if ($Actual -ne $Expected) { throw "$Label expected $Expected, actual $Actual" }
}

try {
    $sourceReady = Invoke-Stage 1 'Release source verification' {
        $frontendHead = (& git -C $FrontendRoot rev-parse HEAD).Trim()
        $backendHead = (& git -C $apiRoot rev-parse HEAD).Trim()
        if ($frontendHead -ne $ExpectedFrontendCommit) { throw 'frontend source commit mismatch' }
        if ($backendHead -ne $ExpectedBackendCommit) { throw 'backend source commit mismatch' }
        if ((& git -C $FrontendRoot branch --show-current).Trim() -ne $ExpectedFrontendBranch) {
            throw 'frontend branch mismatch'
        }
        if ((& git -C $apiRoot branch --show-current).Trim() -ne $ExpectedBackendBranch) {
            throw 'backend branch mismatch'
        }
    }

    if (-not $sourceReady) {
        2..12 | ForEach-Object { Skip-Stage $_ "Blocked stage $_" 'source verification failed' }
    }
    else {
        if ([string]::IsNullOrWhiteSpace($env:QA_DATABASE_ALLOWED_HOSTS) -or
            [string]::IsNullOrWhiteSpace($env:QA_DATABASE_ALLOWED_NAMES) -or
            $env:ALLOW_QA_DATABASE_MUTATION -ne 'true') {
            throw 'Explicit QA database mutation allowlist is required.'
        }

        $env:SKPD_DEPLOYMENT_ENV = 'qa'
        $env:SKPD_QA_API_REWRITE = '1'
        $env:API_ORIGIN = 'http://127.0.0.1:5102'
        $env:MAIN_ORIGIN = 'http://localhost:3005'
        $env:MAIN_HOSTNAME = 'merauke.go.id'
        $env:TENANT_ROOT_DOMAIN = 'merauke.go.id'
        $env:TENANT_INTERNAL_PREFIX = '/tenant-site'
        $env:MEDIA_ORIGIN = 'http://127.0.0.1:5102'
        $env:MAIN_SEO_INDEXING_ENABLED = 'false'
        $env:TENANT_SEO_INDEXING_ENABLED = 'false'
        $keyBytes = New-Object byte[] 32
        $generator = [System.Security.Cryptography.RandomNumberGenerator]::Create()
        try { $generator.GetBytes($keyBytes) }
        finally { $generator.Dispose() }
        $env:TENANT_INTERNAL_REWRITE_SECRET = [BitConverter]::ToString($keyBytes).Replace('-', '').ToLowerInvariant()

        $buildReady = Invoke-Stage 2 'Locked restore/build' {
            Invoke-CommandChecked 'npm.cmd' @('ci') $FrontendRoot
            Invoke-CommandChecked 'npm.cmd' @('run', 'lint') $FrontendRoot
            Invoke-CommandChecked 'npm.cmd' @('test') $FrontendRoot
            Invoke-CommandChecked 'npm.cmd' @('run', 'build') $FrontendRoot
            Invoke-CommandChecked 'npm.cmd' @('audit', '--audit-level=high') $FrontendRoot
            Invoke-CommandChecked 'npm.cmd' @('audit', '--omit=dev', '--audit-level=high') $FrontendRoot

            $projects = @(
                'skpd-multi-tenant-api.csproj',
                'tests\SecurityBaselineTests\SecurityBaselineTests.csproj',
                'tools\CustomCssLegacyImport\CustomCssLegacyImport.csproj',
                'tools\CustomCssPilotQa\CustomCssPilotQa.csproj',
                'tools\SectionContractRoleQa\SectionContractRoleQa.csproj',
                'tools\SqlMigrationRunner\SqlMigrationRunner.csproj'
            )
            foreach ($project in $projects) {
                Invoke-CommandChecked 'dotnet' @('restore', $project, '--locked-mode') $apiRoot
            }
            foreach ($project in $projects) {
                Invoke-CommandChecked 'dotnet' @('build', $project, '-c', 'Release', '--no-restore') $apiRoot
            }
            Invoke-CommandChecked 'dotnet' @('test', 'tests\SecurityBaselineTests\SecurityBaselineTests.csproj', '-c', 'Release', '--no-restore') $apiRoot
            Invoke-CommandChecked 'dotnet' @('publish', 'skpd-multi-tenant-api.csproj', '-c', 'Release', '-r', 'linux-x64', '--self-contained', 'false', '--no-restore') $apiRoot
            Invoke-CommandChecked 'dotnet' @('list', 'skpd-multi-tenant-api.csproj', 'package', '--vulnerable', '--include-transitive') $apiRoot
        }

        if (-not $buildReady) {
            3..12 | ForEach-Object { Skip-Stage $_ "Blocked stage $_" 'locked build failed' }
        }
        else {
            foreach ($port in 3005, 5102) {
                if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) {
                    throw "QA port $port is already in use"
                }
            }
            $env:ASPNETCORE_ENVIRONMENT = 'Development'
            $env:BrowserSecurity__MainOrigin = 'http://localhost:3005'
            $env:Smtp__DisableSend = 'true'
            $apiOut = Join-Path $env:TEMP 'skpd-phase5a1-api.out.log'
            $apiErr = Join-Path $env:TEMP 'skpd-phase5a1-api.err.log'
            $webOut = Join-Path $env:TEMP 'skpd-phase5a1-web.out.log'
            $webErr = Join-Path $env:TEMP 'skpd-phase5a1-web.err.log'
            $apiDll = Join-Path $apiRoot 'bin\Release\net10.0\skpd-multi-tenant-api.dll'
            $nextCli = Join-Path $FrontendRoot 'node_modules\next\dist\bin\next'
            $apiProcess = Start-Process dotnet -ArgumentList @($apiDll, '--urls', 'http://127.0.0.1:5102') -WorkingDirectory $apiRoot -WindowStyle Hidden -RedirectStandardOutput $apiOut -RedirectStandardError $apiErr -PassThru
            $webProcess = Start-Process node -ArgumentList @($nextCli, 'start', '-H', '127.0.0.1', '-p', '3005') -WorkingDirectory $FrontendRoot -WindowStyle Hidden -RedirectStandardOutput $webOut -RedirectStandardError $webErr -PassThru
            Wait-Http 'http://127.0.0.1:5102/health/ready'
            Wait-Http 'http://localhost:3005/health/live'

            Invoke-Stage 3 'API role/security matrix' {
                Invoke-CommandChecked 'dotnet' @('run', '-c', 'Release', '--no-build', '--project', 'tools\SectionContractRoleQa\SectionContractRoleQa.csproj', '--', '--api-base', 'http://127.0.0.1:5102/api/v1', '--frontend-base', 'http://localhost:3005', '--report', $roleReport) $apiRoot
            } | Out-Null

            Invoke-Stage 4 'QA same-origin preflight' {
                Assert-Status (Get-HostStatus 'localhost:3005' '/') 200 'main'
                Assert-Status (Get-HostStatus 'qa-render-contract.merauke.go.id:3005' '/') 200 'known tenant'
                Assert-Status (Get-HostStatus 'unknown-qa.merauke.go.id:3005' '/') 404 'unknown tenant'
                Assert-Status (Get-HostStatus 'qa-render-contract.merauke.go.id:3005' '/tenant-site/qa-render-contract.merauke.go.id') 404 'direct internal'
                Assert-Status (Get-HostStatus 'api.merauke.go.id:3005' '/') 404 'reserved host'
                Assert-Status (Get-HostStatus 'qa-render-contract.merauke.go.id:3005' '/api/v1/public/render-config') 404 'tenant api'
            } | Out-Null

            $browserPassed = Invoke-Stage 5 'Browser auth/session' {
                Invoke-CommandChecked 'dotnet' @('run', '-c', 'Release', '--no-build', '--project', 'tools\SectionContractRoleQa\SectionContractRoleQa.csproj', '--', '--browser-smoke', '--api-base', 'http://127.0.0.1:5102/api/v1', '--frontend-base', 'http://localhost:3005', '--report', $roleReport, '--browser-report', $browserReport, '--browser-json', $browserJson, '--browser-screenshot-dir', $browserScreenshots) $apiRoot
            }
            if ($browserPassed) { Add-Stage 6 'Admin visual' 'PASS' 0 'covered by browser smoke screenshots and redirects' }
            else { Skip-Stage 6 'Admin visual' 'browser auth/session failed' }

            $publicPassed = Invoke-Stage 7 'Read-only public tenant render' {
                Invoke-CommandChecked 'dotnet' @('run', '-c', 'Release', '--no-build', '--project', 'tools\SectionContractRoleQa\SectionContractRoleQa.csproj', '--', '--public-render-smoke', '--api-base', 'http://127.0.0.1:5102/api/v1', '--frontend-base', 'http://localhost:3005', '--frontend-root', $FrontendRoot, '--public-render-report', $publicReport, '--public-render-json', $publicJson, '--public-render-screenshot-dir', $publicScreenshots) $apiRoot
            }

            if ($publicPassed) {
                $env:CUSTOM_CSS_PILOT_QA_API = 'http://127.0.0.1:5102/api/v1'
                $env:CUSTOM_CSS_PILOT_QA_ENVIRONMENT = 'Development'
                $cssPassed = Invoke-Stage 8 'Custom CSS recurring smoke' {
                    Invoke-CommandChecked 'dotnet' @('run', '-c', 'Release', '--no-build', '--project', 'tools\CustomCssPilotQa\CustomCssPilotQa.csproj') $apiRoot
                }
            }
            else { Skip-Stage 8 'Custom CSS recurring smoke' 'public render failed; mutation skipped' }

            Invoke-Stage 9 'Media smoke' {
                Invoke-CommandChecked 'dotnet' @('test', 'tests\SecurityBaselineTests\SecurityBaselineTests.csproj', '-c', 'Release', '--no-build', '--filter', 'FullyQualifiedName~Phase4C2MediaContractTests') $apiRoot
            } | Out-Null

            Invoke-Stage 10 'Metadata head verification' {
                $html = & curl.exe -sS -H 'Host: qa-render-contract.merauke.go.id:3005' 'http://127.0.0.1:3005/'
                if ($LASTEXITCODE -ne 0 -or $html -notmatch 'rel="canonical"' -or $html -notmatch 'property="og:url"' -or $html -match '/tenant-site/') {
                    throw 'tenant metadata contract failed'
                }
            } | Out-Null

            Invoke-Stage 11 'Sitemap/robots smoke' {
                Assert-Status (Get-HostStatus 'qa-render-contract.merauke.go.id:3005' '/sitemap.xml') 404 'disabled tenant sitemap'
                Assert-Status (Get-HostStatus 'qa-render-contract.merauke.go.id:3005' '/robots.txt') 200 'tenant robots'
                $robots = (& curl.exe -sS -H 'Host: qa-render-contract.merauke.go.id:3005' 'http://127.0.0.1:3005/robots.txt') -join "`n"
                if ($LASTEXITCODE -ne 0 -or $robots -notmatch 'Disallow:\s*/' -or $robots -match '(?im)^Sitemap:') {
                    throw 'disabled tenant robots policy failed'
                }
            } | Out-Null

            Invoke-Stage 12 'Fixture cleanup' {
                if (-not $publicPassed -or -not $cssPassed) { throw 'mutation smoke did not complete cleanup' }
                $public = Get-Content -Raw $publicJson | ConvertFrom-Json
                $cleanup = $public.checks | Where-Object { $_.label -eq 'Fixture cleanup' }
                if (-not $cleanup.pass) { throw 'public fixture cleanup failed' }
            } | Out-Null
        }
    }

    Skip-Stage 13 'Artifact packaging' 'post-merge/tag release step'
    Skip-Stage 14 'Manifest finalization' 'post-merge/tag release step'
}
catch {
    $failed = $true
    $missing = 1..14 | Where-Object { $number = $_; -not ($stages | Where-Object { $_.number -eq $number }) }
    if ($missing.Count -gt 0) {
        $first = $missing[0]
        Add-Stage $first $stageNames[$first] 'FAIL' 0 $_.Exception.Message
        $missing | Select-Object -Skip 1 | ForEach-Object {
            Skip-Stage $_ $stageNames[$_] "blocked by stage $first failure"
        }
    }
}
finally {
    foreach ($process in @($webProcess, $apiProcess)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }

    $reportDirectory = Split-Path -Parent $ReportPath
    if ($reportDirectory) { New-Item -ItemType Directory -Path $reportDirectory -Force | Out-Null }
    $report = [ordered]@{
        generatedAtUtc = [DateTime]::UtcNow.ToString('O')
        frontendCommit = $ExpectedFrontendCommit
        backendCommit = $ExpectedBackendCommit
        pass = -not $failed
        stages = $stages
    }
    $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath -Encoding utf8
    Write-Output "Acceptance report: $ReportPath"
}

if ($failed) { exit 1 }
exit 0
