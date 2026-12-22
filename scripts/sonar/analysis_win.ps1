# Local SonarQube analysis (Windows / PowerShell 7). The Linux/macOS twin is analysis_mac.sh; both do the same steps and print the same messages.
# See README.md in this folder.
#
# Usage:    ./scripts/sonar/analysis_win.ps1      (SONAR_TOKEN comes from scripts/sonar/.env, or from the environment)
# Optional: $env:SONAR_HOST_URL (default http://localhost:9002), $env:SONAR_PROJECT_KEY (default hsnsoft-base-framework)
$ErrorActionPreference = "Stop"

function Write-Info
{
    param([string]$Message)
    Write-Host "[INFO] $Message" -ForegroundColor Blue
}

function Format-Elapsed
{
    param([TimeSpan]$Span)
    "{0}m {1:00}s" -f [int][math]::Floor($Span.TotalMinutes), $Span.Seconds
}

function Assert-LastExitCode
{
    param([string]$Step)
    if ($LASTEXITCODE -ne 0)
    {
        throw "$Step failed (exit code $LASTEXITCODE)"
    }
}

# Settings from the git-ignored .env next to this script; a variable already set in the environment wins.
$envFile = Join-Path $PSScriptRoot ".env"
if (Test-Path $envFile)
{
    foreach ($line in Get-Content $envFile)
    {
        if ($line -match '^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*"?(.*?)"?\s*$' -and -not [Environment]::GetEnvironmentVariable($Matches[1]))
        {
            [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2])
        }
    }
}

if (-not $env:SONAR_TOKEN)
{
    throw "SONAR_TOKEN is required (put it in scripts/sonar/.env, see .env.example; a user token from SonarQube: My Account > Security)"
}
$sonarHostUrl = if ($env:SONAR_HOST_URL) { $env:SONAR_HOST_URL } else { "http://localhost:9002" }
$sonarProjectKey = if ($env:SONAR_PROJECT_KEY) { $env:SONAR_PROJECT_KEY } else { "hsnsoft-base-framework" }

$rootFolder = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$testOutputDir = Join-Path $rootFolder "TestResults"
$env:PATH += [IO.Path]::PathSeparator + (Join-Path $HOME ".dotnet/tools")
Set-Location $rootFolder
$startedAt = Get-Date

# a clean screen for the run (only on a terminal, not when the output goes to a file)
if (-not [Console]::IsOutputRedirected) { Clear-Host }

" "
Write-Info "================================================================================"
Write-Info "== PROJECT FOLDER => '$rootFolder' START ($(Get-Date -Format HH:mm:ss))"
Write-Info "================================================================================"
" "
Write-Info "## CHECKING THE ENVIRONMENT ----------------------------------------------------"
try
{
    $status = Invoke-RestMethod "$sonarHostUrl/api/system/status"
}
catch
{
    throw "SonarQube is not reachable at $sonarHostUrl (start it: docker compose -f docker/sonarqube.compose.yml up -d)"
}
if ($status.status -ne "UP")
{
    throw "SonarQube at $sonarHostUrl is not ready (status: $($status.status))"
}
Write-Host "SonarQube is up at $sonarHostUrl"
docker info *> $null
if ($LASTEXITCODE -ne 0)
{
    throw "Docker is not running: the integration tests will fail"
}
Write-Host "Docker is running (the integration tests need it)"
" "
Write-Info "## SONAR SCANNER INSTALL -------------------------------------------------------"
if (dotnet tool list -g | Select-String "dotnet-sonarscanner")
{
    Write-Host "dotnet-sonarscanner already installed"
}
else
{
    dotnet tool install --global dotnet-sonarscanner
    Assert-LastExitCode "dotnet-sonarscanner install"
}
Write-Info "## SONAR SCANNER INSTALL COMPLETED ---------------------------------------------"
" "
Write-Info "## TEST FOLDER CLEANING --------------------------------------------------------"
if (Test-Path $testOutputDir)
{
    Write-Host "Cleaning temporary Test Output path $testOutputDir"
    Remove-Item $testOutputDir -Recurse -Force
}
Write-Info "## TEST FOLDER CLEANING COMPLETED ----------------------------------------------"
" "
Write-Info "## SONAR SCANNER ANALYSIS STARTED ($(Get-Date -Format HH:mm:ss)) -----------------------------"
dotnet sonarscanner begin `
    /k:"$sonarProjectKey" `
    /d:sonar.host.url="$sonarHostUrl" `
    /d:sonar.token="$env:SONAR_TOKEN" `
    /d:sonar.cs.vstest.reportsPaths="$testOutputDir/**/*.trx" `
    /d:sonar.cs.opencover.reportsPaths="$testOutputDir/**/coverage.opencover.xml" `
    /d:sonar.coverage.exclusions="test/**,scripts/**,**/Migrations/**,**/*Test*.cs,**/*Test*/**,**/tmp/**,**/Tmp/**,**/TMP/**,**/*.js,**/*.css,**/node_modules/**" `
    /d:sonar.inclusions="src/**/*.cs,src/**/*.js,src/**/*.css" `
    /d:sonar.exclusions="test/**,scripts/**,**/Migrations/**,**/*Test*.cs,**/*Test*/**,**/tmp/**,**/Tmp/**,**/TMP/**,**/*.js,**/*.css,**/node_modules/**,**/data/**,**/logs/**,**/sample/**" `
    /d:sonar.issue.ignore.multicriteria=tests,rS3776,rS107,rS3358 `
    /d:sonar.issue.ignore.multicriteria.tests.ruleKey="*" `
    /d:sonar.issue.ignore.multicriteria.tests.resourceKey="test/**" `
    /d:sonar.issue.ignore.multicriteria.rS3776.ruleKey="csharpsquid:S3776" `
    /d:sonar.issue.ignore.multicriteria.rS3776.resourceKey="**" `
    /d:sonar.issue.ignore.multicriteria.rS107.ruleKey="csharpsquid:S107" `
    /d:sonar.issue.ignore.multicriteria.rS107.resourceKey="**" `
    /d:sonar.issue.ignore.multicriteria.rS3358.ruleKey="csharpsquid:S3358" `
    /d:sonar.issue.ignore.multicriteria.rS3358.resourceKey="**"
Assert-LastExitCode "sonarscanner begin"
" "
Write-Info "## DOTNET RESTORE --------------------------------------------------------------"
dotnet restore --force --verbosity minimal
Assert-LastExitCode "dotnet restore"
" "
Write-Info "## DOTNET BUILD ----------------------------------------------------------------"
dotnet build --no-restore --no-incremental --verbosity minimal -c Release -p:TreatWarningsAsErrors=true
Assert-LastExitCode "dotnet build"
" "
Write-Info "## DOTNET TEST -----------------------------------------------------------------"
# the unit tests first, the integration tests (Docker, the slow ones) last: a broken unit test is found at once, not after the containers
$allTestProjects = Get-ChildItem -Path (Join-Path $rootFolder "test") -Recurse -Filter *.csproj | Sort-Object FullName
$testProjects = @($allTestProjects | Where-Object { $_.BaseName -notlike "*IntegrationTests" }) + @($allTestProjects | Where-Object { $_.BaseName -like "*IntegrationTests" })
$number = 0
$testsStartedAt = Get-Date
foreach ($proj in $testProjects)
{
    $number++
    $projName = $proj.BaseName
    $outDir = Join-Path $testOutputDir $projName
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null

    " "
    Write-Info "## TEST $number/$($testProjects.Count) [ $projName ] STARTED ($(Get-Date -Format HH:mm:ss))"
    " "
    $projectStartedAt = Get-Date
    dotnet test $proj.FullName `
        --no-build --no-restore --configuration Release `
        --settings (Join-Path $rootFolder "test/coverlet.runsettings") `
        --collect:"XPlat Code Coverage" `
        --results-directory $outDir `
        --logger "trx;LogFileName=$projName.trx" `
        --logger "console;verbosity=normal"
    Assert-LastExitCode "tests of $projName"
    Write-Info "## TEST $number/$($testProjects.Count) [ $projName ] COMPLETED in $(Format-Elapsed ((Get-Date) - $projectStartedAt))"
}
" "
Write-Info "## DOTNET TEST COMPLETED in $(Format-Elapsed ((Get-Date) - $testsStartedAt)) ---------------------------------------"
" "
Write-Info "## SONAR SCANNER CHECKING RESULTS ----------------------------------------------"
dotnet sonarscanner end /d:sonar.token="$env:SONAR_TOKEN"
Assert-LastExitCode "sonarscanner end"
" "
Write-Info "## SONAR SCANNER ANALYSIS COMPLETED ($(Get-Date -Format HH:mm:ss), $(Format-Elapsed ((Get-Date) - $startedAt)) since the start) ---------"
Write-Info "## DASHBOARD => $sonarHostUrl/dashboard?id=$sonarProjectKey"
" "
Write-Info "## SONAR OVERVIEW --------------------------------------------------------------"
# SonarQube processes the uploaded report in the background: wait for that task, then read the project's measures.
$ceTaskUrl = (Select-String -Path (Join-Path $rootFolder ".sonarqube/out/.sonar/report-task.txt") -Pattern "^ceTaskUrl=(.*)$").Matches[0].Groups[1].Value.Trim()
$basic = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("$($env:SONAR_TOKEN):"))
$headers = @{ Authorization = "Basic $basic" }
$taskStatus = "PENDING"
for ($i = 0; $i -lt 60; $i++)
{
    $taskStatus = (Invoke-RestMethod $ceTaskUrl -Headers $headers).task.status
    if ($taskStatus -notin @("PENDING", "IN_PROGRESS"))
    {
        break
    }
    Start-Sleep -Seconds 2
}
if ($taskStatus -ne "SUCCESS")
{
    Write-Host "SonarQube did not finish processing the report (status $taskStatus); the numbers are not shown."
}
else
{
    $keys = "alert_status,software_quality_security_rating,software_quality_reliability_rating,software_quality_maintainability_rating,security_hotspots_reviewed,security_review_rating,coverage,line_coverage,tests,test_failures,duplicated_lines_density,ncloc,software_quality_security_issues,software_quality_reliability_issues,software_quality_maintainability_issues"
    $response = Invoke-RestMethod "$sonarHostUrl/api/measures/component?component=$sonarProjectKey&metricKeys=$keys" -Headers $headers
    $m = @{}
    foreach ($measure in $response.component.measures)
    {
        $m[$measure.metric] = $measure.value
    }
    function Get-Rating($key) { if ($m.ContainsKey($key)) { "ABCDE"[[int][double]::Parse($m[$key], [Globalization.CultureInfo]::InvariantCulture) - 1] } else { "-" } }
    function Get-Percent($key) { if ($m.ContainsKey($key)) { ([double]::Parse($m[$key], [Globalization.CultureInfo]::InvariantCulture)).ToString("0.0", [Globalization.CultureInfo]::InvariantCulture) + " %" } else { "-" } }
    function Get-Value($key) { if ($m.ContainsKey($key)) { $m[$key] } else { "-" } }

    $rows = [ordered]@{
        "Quality Gate"                = $(if ((Get-Value "alert_status") -eq "OK") { "Passed" } else { "FAILED" })
        "Security"                    = "$(Get-Rating 'software_quality_security_rating')   ($(Get-Value 'software_quality_security_issues') open issues)"
        "Reliability"                 = "$(Get-Rating 'software_quality_reliability_rating')   ($(Get-Value 'software_quality_reliability_issues') open issues)"
        "Maintainability"             = "$(Get-Rating 'software_quality_maintainability_rating')   ($(Get-Value 'software_quality_maintainability_issues') open issues)"
        "Security hotspots"           = "$(Get-Rating 'security_review_rating')   ($(Get-Percent 'security_hotspots_reviewed') reviewed)"
        "Coverage (lines + branches)" = Get-Percent "coverage"
        "Line coverage"               = Get-Percent "line_coverage"
        "Tests"                       = "$(Get-Value 'tests')   ($(Get-Value 'test_failures') failed)"
        "Duplications"                = Get-Percent "duplicated_lines_density"
        "Lines of code"               = Get-Value "ncloc"
    }
    $width = ($rows.Keys | Measure-Object -Property Length -Maximum).Maximum
    foreach ($name in $rows.Keys)
    {
        Write-Host "  $($name.PadRight($width))  $($rows[$name])"
    }
}
Write-Info "## SONAR OVERVIEW COMPLETED ----------------------------------------------------"
" "
Write-Info "================================================================================"
Write-Info "== PROJECT FOLDER => '$rootFolder' FINISHED ($(Get-Date -Format HH:mm:ss), total $(Format-Elapsed ((Get-Date) - $startedAt)))"
Write-Info "================================================================================"
" "
