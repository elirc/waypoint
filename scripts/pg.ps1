<#  Start/stop the local PostgreSQL cluster used for development and tests (port 5446).
    Usage: ./scripts/pg.ps1 start | stop | status
    Override locations with WAYPOINT_PG_BIN / WAYPOINT_PG_DATA. #>
param([ValidateSet('start', 'stop', 'status')][string]$Action = 'status')
$bin = if ($env:WAYPOINT_PG_BIN) { $env:WAYPOINT_PG_BIN } else { Join-Path $env:USERPROFILE 'pg18-postgis\pgsql\bin' }
$data = if ($env:WAYPOINT_PG_DATA) { $env:WAYPOINT_PG_DATA } else { Join-Path $env:USERPROFILE 'pgdata-pebllclone2' }
switch ($Action) {
    'start' { Start-Process -FilePath (Join-Path $bin 'pg_ctl.exe') -ArgumentList "-D `"$data`" -o `"-p 5446`" -l `"$data\server.log`" start" -WindowStyle Hidden }
    'stop' { & (Join-Path $bin 'pg_ctl.exe') -D $data stop -m fast }
    'status' { & (Join-Path $bin 'pg_ctl.exe') -D $data status }
}