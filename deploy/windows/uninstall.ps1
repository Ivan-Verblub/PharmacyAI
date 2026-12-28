#Requires -Version 5.1
<#
.SYNOPSIS
    Удаление служб PharmacyAI с Windows.

.DESCRIPTION
    Останавливает и удаляет службы PharmacyAI.Admin, PharmacyAI.UI, PharmacyAI.DataAPI
    и правила брандмауэра. Файлы и база данных по умолчанию сохраняются:
      -RemoveFiles   — удалить каталог установки (включая appsettings.Production.json и каталог импорта);
      -DropDatabase  — удалить базу данных и пользователя PostgreSQL приложения.
    .NET, PostgreSQL и Ollama не удаляются (при необходимости: winget uninstall <Id>).

.EXAMPLE
    .\uninstall.ps1
.EXAMPLE
    .\uninstall.ps1 -RemoveFiles -DropDatabase
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\PharmacyAI',
    [switch]$RemoveFiles,
    [switch]$DropDatabase,
    [string]$PgHost = 'localhost',
    [int]$PgPort = 5432,
    [string]$PgSuperUser = 'postgres',
    [string]$DbName = 'pharmacy_ai',
    [string]$AppDbUser = 'pharmacy_ai'
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Запустите скрипт от имени администратора (или используйте uninstall.cmd).'
}

foreach ($name in @('PharmacyAI.Admin', 'PharmacyAI.UI', 'PharmacyAI.DataAPI')) {
    $service = Get-Service -Name $name -ErrorAction SilentlyContinue
    if (-not $service) { continue }
    if ($service.Status -ne 'Stopped') {
        Write-Host "Остановка $name"
        Stop-Service -Name $name -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
    & sc.exe delete $name | Out-Null
    Write-Host "Удалена служба $name"
}

foreach ($rule in @('PharmacyAI UI', 'PharmacyAI Admin', 'PharmacyAI DataAPI')) {
    Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
}
Write-Host 'Правила брандмауэра удалены.'

if ($DropDatabase) {
    $psql = Get-ChildItem -Path "$env:ProgramFiles\PostgreSQL\*\bin\psql.exe" -ErrorAction SilentlyContinue |
        Select-Object -Last 1 -ExpandProperty FullName
    if (-not $psql) { $psql = (Get-Command psql.exe -ErrorAction SilentlyContinue).Source }
    if (-not $psql) { throw 'psql.exe не найден, база не удалена.' }

    $answer = Read-Host "Удалить базу '$DbName' и все её данные без возможности восстановления? Введите имя базы для подтверждения"
    if ($answer -ne $DbName) {
        Write-Host 'База данных не удалена.'
    }
    else {
        $password = Read-Host -Prompt "Пароль пользователя '$PgSuperUser' PostgreSQL" -AsSecureString
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($password)
        $env:PGPASSWORD = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
        $sql = @'
\set ON_ERROR_STOP on
SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = :'db' AND pid <> pg_backend_pid();
SELECT format('DROP DATABASE IF EXISTS %I', :'db') \gexec
SELECT format('DROP ROLE IF EXISTS %I', :'app_user') WHERE :'app_user' <> current_user \gexec
'@
        $sqlPath = Join-Path $env:TEMP 'pharmacyai-drop.sql'
        [IO.File]::WriteAllText($sqlPath, $sql, (New-Object Text.UTF8Encoding($false)))
        try {
            $ErrorActionPreference = 'Continue'
            & $psql -h $PgHost -p $PgPort -U $PgSuperUser -d postgres -q -v "db=$DbName" -v "app_user=$AppDbUser" -f $sqlPath
            $code = $LASTEXITCODE
            $ErrorActionPreference = 'Stop'
            if ($code -ne 0) { throw "psql завершился с кодом $code." }
            Write-Host "База $DbName и пользователь $AppDbUser удалены."
        }
        finally {
            Remove-Item Env:\PGPASSWORD -ErrorAction SilentlyContinue
            Remove-Item $sqlPath -Force -ErrorAction SilentlyContinue
        }
    }
}

if ($RemoveFiles -and (Test-Path $InstallDir)) {
    Remove-Item -Path $InstallDir -Recurse -Force
    Write-Host "Каталог $InstallDir удалён."
}

Write-Host 'Готово.' -ForegroundColor Green
