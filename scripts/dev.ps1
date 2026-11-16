<#  Run Waypoint locally with demo data.
    ./scripts/dev.ps1                              -> http://localhost:5080, database waypoint_dev
    ./scripts/dev.ps1 -Name people -Port 5091      -> isolated database waypoint_dev_people (for parallel work)
    ./scripts/dev.ps1 -Reset                       -> drop the database first (needed after model changes until migrations exist) #>
param([string]$Name = '', [int]$Port = 5080, [switch]$Reset, [switch]$NoBuild)
$database = if ($Name) { "waypoint_dev_$Name" } else { 'waypoint_dev' }
$env:ConnectionStrings__Default = "Host=localhost;Port=5446;Database=$database;Username=postgres;Password=postgres"
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:App__BaseUrl = "http://localhost:$Port"
$env:Storage__RootPath = "App_Data/files-$database"
if ($Reset) {
    $psql = Join-Path $(if ($env:WAYPOINT_PG_BIN) { $env:WAYPOINT_PG_BIN } else { Join-Path $env:USERPROFILE 'pg18-postgis\pgsql\bin' }) 'psql.exe'
    $env:PGPASSWORD = 'postgres'
    & $psql -h localhost -p 5446 -U postgres -c "DROP DATABASE IF EXISTS $database WITH (FORCE);" | Out-Null
}
$extra = if ($NoBuild) { @('--no-build') } else { @() }
dotnet run --project (Join-Path $PSScriptRoot '..\src\Waypoint.Web') --no-launch-profile @extra -- --urls "http://localhost:$Port"