#Requires -Version 5.1
<#
.SYNOPSIS
    Установка PharmacyAI (DataAPI, UI, AdminPanel) на Windows.

.DESCRIPTION
    Скрипт ставит недостающие компоненты и разворачивает приложение как службы Windows:
      1. .NET 8 SDK (сборка и запуск приложений);
      2. PostgreSQL 17 (если на компьютере нет PostgreSQL и сервер БД локальный);
      3. Git (только если исходники нужно скачать из репозитория);
      4. Ollama и модель ИИ (по ключу -InstallOllama);
    затем:
      5. создаёт пользователя PostgreSQL для приложения и базу данных
         (таблицы и индексы при первом запуске создаёт DataAPI);
      6. публикует DataAPI, UI и AdminPanel в каталог установки;
      7. пишет appsettings.Production.json (строка подключения, порты, первый администратор);
      8. регистрирует и запускает службы PharmacyAI.DataAPI, PharmacyAI.UI, PharmacyAI.Admin;
      9. открывает порт веб-интерфейса в брандмауэре Windows;
     10. проверяет вход первого администратора и убирает его пароль из файла конфигурации.

    Повторный запуск обновляет приложение: сборка, копирование файлов и перезапуск служб.
    Настройки (appsettings.Production.json) при обновлении сохраняются; чтобы задать их заново,
    укажите -Reconfigure.

    Компоненты ставятся через winget; если его нет (Windows Server), .NET ставится скриптом
    dotnet-install.ps1, PostgreSQL и Ollama — загрузкой установщика с официального сайта.

.EXAMPLE
    .\install.ps1
    Установка с параметрами по умолчанию; пароли будут запрошены.

.EXAMPLE
    .\install.ps1 -InstallDir D:\PharmacyAI -UiPort 8080 -InstallOllama -OllamaModel qwen3:8b

.EXAMPLE
    .\install.ps1 -PgHost db.local -PgSuperUser postgres
    Использовать существующий сервер PostgreSQL на другом компьютере.

.NOTES
    Запускать от имени администратора: install.cmd делает это сам.
#>
[CmdletBinding()]
param(
    # Каталог установки приложений.
    [string]$InstallDir = 'C:\PharmacyAI',

    # Каталог исходников (где лежит PharmacyAI.sln). По умолчанию — корень репозитория относительно скрипта.
    [string]$SourceDir,

    # Если исходников нет рядом со скриптом — откуда их скачать.
    [string]$RepoUrl = 'https://github.com/Ivan-Verblub/PharmacyAI.git',
    [string]$Branch = 'master',

    # Порты приложений.
    [int]$ApiPort = 5298,
    [int]$UiPort = 5287,
    [int]$AdminPort = 5300,

    # Веб-интерфейс доступен с других компьютеров; админ-панель и API — только локально, если не указано иное.
    [switch]$AdminListenAll,
    [switch]$ApiListenAll,
    [switch]$NoFirewall,

    # PostgreSQL.
    [string]$PgHost = 'localhost',
    [int]$PgPort = 5432,
    [string]$PgSuperUser = 'postgres',
    [SecureString]$PgSuperPassword,
    [string]$DbName = 'pharmacy_ai',
    [string]$AppDbUser = 'pharmacy_ai',
    [SecureString]$AppDbPassword,
    [string]$PostgresInstallerUrl = 'https://get.enterprisedb.com/postgresql/postgresql-17.12-2-windows-x64.exe',

    # Первый администратор системы (создаётся при первом запуске DataAPI).
    [string]$AdminLogin = 'admin',
    [string]$AdminEmail = 'admin@example.com',
    [SecureString]$AdminPassword,

    # ИИ-модель для анализа (локальная через Ollama).
    [switch]$InstallOllama,
    [string]$OllamaModel = 'gemma4:31b',

    # Каталог, из которого разрешён импорт файлов.
    [string]$ImportDir,

    # Задать настройки заново при повторной установке.
    [switch]$Reconfigure,

    # Пропустить шаги.
    [switch]$SkipPrerequisites,
    [switch]$SkipDatabase
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

# Вывод dotnet, winget и psql читается как UTF-8 — иначе русские сообщения в журнале искажаются.
try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false) } catch { }
$OutputEncoding = New-Object Text.UTF8Encoding($false)
$env:PGCLIENTENCODING = 'UTF8'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# ---------------------------------------------------------------------------
# Общие функции
# ---------------------------------------------------------------------------

$script:StepNumber = 0

function Write-Step([string]$Text) {
    $script:StepNumber++
    Write-Host ''
    Write-Host ("[{0}] {1}" -f $script:StepNumber, $Text) -ForegroundColor Cyan
}

function Write-Info([string]$Text) { Write-Host "    $Text" }
function Write-Ok([string]$Text) { Write-Host "    $Text" -ForegroundColor Green }
function Write-Warn([string]$Text) { Write-Host "    ВНИМАНИЕ: $Text" -ForegroundColor Yellow }

function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Update-SessionPath {
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = ($machine, $user | Where-Object { $_ }) -join ';'
}

function ConvertTo-PlainText([SecureString]$Value) {
    if ($null -eq $Value) { return $null }
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Value)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

function New-RandomPassword([int]$Length = 24) {
    $chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'.ToCharArray()
    $bytes = New-Object byte[] $Length
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    return -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
}

# Пароли попадают в командную строку установщика PostgreSQL и в строку подключения,
# поэтому двойные кавычки в них запрещены.
function Read-Password([string]$Prompt, [int]$MinLength = 8, [switch]$Confirm) {
    while ($true) {
        $first = ConvertTo-PlainText (Read-Host -Prompt $Prompt -AsSecureString)
        if ([string]::IsNullOrEmpty($first) -or $first.Length -lt $MinLength) {
            Write-Warn "пароль должен быть не короче $MinLength символов."
            continue
        }
        if ($first.Contains('"')) {
            Write-Warn 'пароль не должен содержать двойные кавычки.'
            continue
        }
        if ($Confirm) {
            $second = ConvertTo-PlainText (Read-Host -Prompt 'Повторите пароль' -AsSecureString)
            if ($first -ne $second) {
                Write-Warn 'пароли не совпадают.'
                continue
            }
        }
        return $first
    }
}

function Assert-Password([string]$Value, [string]$Name, [int]$MinLength = 8) {
    if ($Value.Length -lt $MinLength) { throw "$Name должен быть не короче $MinLength символов." }
    if ($Value.Contains('"')) { throw "$Name не должен содержать двойные кавычки." }
}

# Значение для строки подключения Npgsql: в кавычках, если есть спецсимволы.
function Format-ConnectionValue([string]$Value) {
    if ($Value -match '[;=''\s]') { return '"' + $Value + '"' }
    return $Value
}

# Запуск внешней программы с проверкой кода возврата.
# В PowerShell 5.1 вывод в stderr при ErrorActionPreference=Stop прерывает скрипт,
# поэтому внутри функции используется Continue. -Display — текст для сообщения об ошибке
# (аргументы с паролями в журнал не выводятся).
function Invoke-Native {
    param([string]$FilePath, [string[]]$Arguments, [int[]]$AllowedExitCodes = @(0), [switch]$Quiet, [string]$Display)
    $ErrorActionPreference = 'Continue'
    if ($Quiet) {
        $output = & $FilePath @Arguments 2>&1
    }
    else {
        & $FilePath @Arguments
    }
    $code = $LASTEXITCODE
    if ($AllowedExitCodes -notcontains $code) {
        if ($Quiet -and $output) { $output | ForEach-Object { Write-Host "    $_" } }
        if (-not $Display) { $Display = "$FilePath $($Arguments -join ' ')" }
        throw "Команда '$Display' завершилась с кодом $code."
    }
    return $code
}

function Test-Winget {
    return [bool](Get-Command winget.exe -ErrorAction SilentlyContinue)
}

# Установка пакета winget. Коды «уже установлено» и «обновление не требуется» считаются успехом.
function Install-WingetPackage([string]$Id, [string]$Override) {
    $arguments = @('install', '--exact', '--id', $Id, '--source', 'winget',
        '--accept-package-agreements', '--accept-source-agreements', '--silent')
    if ($Override) { $arguments += @('--override', $Override) }
    Write-Info "winget install $Id"
    $ErrorActionPreference = 'Continue'
    & winget.exe @arguments
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    # 0x8A15002B — обновление не требуется, 0x8A150061 — пакет уже установлен.
    $ok = @(0, -1978335189, -1978335135)
    if ($ok -notcontains $code) { throw "winget не смог установить $Id (код $code)." }
    Update-SessionPath
}

function Save-Download([string]$Url, [string]$FileName) {
    $path = Join-Path $env:TEMP $FileName
    Write-Info "Загрузка $Url"
    Invoke-WebRequest -Uri $Url -OutFile $path -UseBasicParsing
    return $path
}

function Write-JsonFile([string]$Path, $Object) {
    $json = $Object | ConvertTo-Json -Depth 10
    [IO.File]::WriteAllText($Path, $json, (New-Object Text.UTF8Encoding($false)))
}

function Test-PortListening([int]$Port) {
    return [bool](Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)
}

# Ожидание ответа HTTP. Любой ответ сервера (в том числе 401/404) означает, что приложение запущено.
function Wait-Http([string]$Url, [int]$TimeoutSeconds = 120) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 5 | Out-Null
            return $true
        }
        catch [Net.WebException] {
            if ($_.Exception.Response) { return $true }
        }
        catch {
            if ($_.Exception.PSObject.Properties['Response'] -and $_.Exception.Response) { return $true }
        }
        Start-Sleep -Seconds 2
    }
    return $false
}

function Get-PsqlPath {
    $candidates = @()
    $command = Get-Command psql.exe -ErrorAction SilentlyContinue
    if ($command) { $candidates += $command.Source }
    $candidates += Get-ChildItem -Path "$env:ProgramFiles\PostgreSQL\*\bin\psql.exe" -ErrorAction SilentlyContinue |
        Sort-Object { [int]($_.Directory.Parent.Name -replace '\D', '0') } -Descending |
        Select-Object -ExpandProperty FullName
    return $candidates | Select-Object -First 1
}

function Get-PostgresService {
    return Get-Service -Name 'postgresql*' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
}

function Test-LocalHost([string]$HostName) {
    return @('localhost', '127.0.0.1', '::1', '.', $env:COMPUTERNAME) -contains $HostName
}

# ---------------------------------------------------------------------------
# Проверки и параметры
# ---------------------------------------------------------------------------

if (-not (Test-Administrator)) {
    throw 'Запустите скрипт от имени администратора (или используйте install.cmd).'
}

$InstallDir = [IO.Path]::GetFullPath($InstallDir)
if (-not $ImportDir) { $ImportDir = Join-Path $InstallDir 'import' }
$ImportDir = [IO.Path]::GetFullPath($ImportDir)

New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
$logPath = Join-Path $InstallDir ("install-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))
Start-Transcript -Path $logPath | Out-Null

$services = @(
    [pscustomobject]@{ Name = 'PharmacyAI.DataAPI'; Project = 'DataAPI'; Exe = 'DataAPI.exe'; Display = 'PharmacyAI — сервис данных (DataAPI)'; Port = $ApiPort },
    [pscustomobject]@{ Name = 'PharmacyAI.UI'; Project = 'UI'; Exe = 'UI.exe'; Display = 'PharmacyAI — веб-интерфейс'; Port = $UiPort },
    [pscustomobject]@{ Name = 'PharmacyAI.Admin'; Project = 'AdminPanel'; Exe = 'AdminPanel.exe'; Display = 'PharmacyAI — админ-панель'; Port = $AdminPort }
)

$apiConfigPath = Join-Path $InstallDir 'DataAPI\appsettings.Production.json'
$isUpdate = (Test-Path $apiConfigPath) -and -not $Reconfigure
$isLocalDb = Test-LocalHost $PgHost

try {
    Write-Host ''
    Write-Host 'Установка PharmacyAI' -ForegroundColor White
    Write-Info "Каталог установки: $InstallDir"
    Write-Info "Журнал установки: $logPath"
    if ($isUpdate) { Write-Info 'Режим: обновление (настройки сохраняются; -Reconfigure — задать заново).' }

    # Пароли нужны только при первичной настройке.
    $pgSuperPasswordText = $null
    $adminPasswordText = $null
    $appDbPasswordText = $null

    if (-not $isUpdate) {
        if ($PgSuperPassword) {
            $pgSuperPasswordText = ConvertTo-PlainText $PgSuperPassword
            Assert-Password $pgSuperPasswordText 'Пароль суперпользователя PostgreSQL' 4
        }
        elseif ($isLocalDb -and -not $SkipDatabase -and -not (Get-PostgresService)) {
            Write-Info 'PostgreSQL не найден и будет установлен.'
            $pgSuperPasswordText = Read-Password "Задайте пароль пользователя '$PgSuperUser' PostgreSQL" 8 -Confirm
        }
        else {
            $pgSuperPasswordText = Read-Password "Пароль пользователя '$PgSuperUser' PostgreSQL ($PgHost)" 1
        }

        if ($AdminPassword) {
            $adminPasswordText = ConvertTo-PlainText $AdminPassword
            Assert-Password $adminPasswordText 'Пароль администратора' 8
        }
        else {
            $adminPasswordText = Read-Password "Задайте пароль первого администратора '$AdminLogin'" 8 -Confirm
        }

        if ($AppDbPassword) {
            $appDbPasswordText = ConvertTo-PlainText $AppDbPassword
            Assert-Password $appDbPasswordText 'Пароль пользователя БД' 8
        }
        else {
            $appDbPasswordText = New-RandomPassword
        }
    }

    # -----------------------------------------------------------------------
    # Исходники
    # -----------------------------------------------------------------------

    Write-Step 'Исходный код'

    if (-not $SourceDir) {
        $candidate = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
        if (Test-Path (Join-Path $candidate 'PharmacyAI.sln')) { $SourceDir = $candidate }
    }

    if (-not $SourceDir) {
        if (-not (Get-Command git.exe -ErrorAction SilentlyContinue)) {
            if (-not (Test-Winget)) { throw 'Исходники не найдены, а Git и winget недоступны. Укажите -SourceDir.' }
            Install-WingetPackage 'Git.Git'
        }
        $SourceDir = Join-Path $env:TEMP 'PharmacyAI-src'
        if (Test-Path $SourceDir) { Remove-Item $SourceDir -Recurse -Force }
        Write-Info "Клонирование $RepoUrl ($Branch)"
        Invoke-Native 'git.exe' @('clone', '--depth', '1', '--branch', $Branch, $RepoUrl, $SourceDir) | Out-Null
    }

    if (-not (Test-Path (Join-Path $SourceDir 'PharmacyAI.sln'))) {
        throw "В каталоге $SourceDir нет PharmacyAI.sln."
    }
    # Версия без админ-панели и поддержки служб Windows этим скриптом не устанавливается
    # (например, ветка master до слияния многопользовательского режима).
    $missing = @('DataAPI\DataAPI.csproj', 'UI\UI.csproj', 'AdminPanel\AdminPanel.csproj') |
        Where-Object { -not (Test-Path (Join-Path $SourceDir $_)) }
    $windowsService = Select-String -Path (Join-Path $SourceDir 'DataAPI\Program.cs') -Pattern 'UseWindowsService' -Quiet -ErrorAction SilentlyContinue
    if ($missing -or -not $windowsService) {
        throw ("Исходники в $SourceDir устарели: нет " + $(if ($missing) { ($missing -join ', ') } else { 'поддержки запуска как служба Windows' }) +
            ". Запустите install.cmd из полного архива проекта или укажите ветку: -Branch feature/multiuser-analytics.")
    }
    # Файлы, удалённые из проекта в прежних версиях. Если новый архив распакован поверх старой папки,
    # они остаются на диске, попадают в сборку и ломают её (например, FileImportReader.cs).
    $obsoleteFiles = @(
        'DataAPI\Infrastructure\RavenDbOptions.cs',
        'DataAPI\Infrastructure\RavenDbService.cs',
        'DataAPI\Services\DataMigrationService.cs',
        'DataAPI\Services\FileImportReader.cs',
        'DataAPI\Services\IntegrationSettingsStore.cs',
        'UI\Components\Shared\ImportSettingsCard.razor'
    )
    foreach ($relative in $obsoleteFiles) {
        $path = Join-Path $SourceDir $relative
        if (Test-Path $path) {
            Remove-Item $path -Force
            Write-Warn "Удалён файл прежней версии: $relative (архив распакован поверх старой папки)."
        }
    }
    # Старые результаты сборки тоже могут мешать: очищаем obj и bin проектов.
    foreach ($project in @('DataAPI', 'UI', 'AdminPanel')) {
        foreach ($dir in @('obj', 'bin')) {
            $path = Join-Path $SourceDir "$project\$dir"
            if (Test-Path $path) { Remove-Item $path -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }
    Write-Ok "Исходники: $SourceDir"

    # -----------------------------------------------------------------------
    # Компоненты
    # -----------------------------------------------------------------------

    if (-not $SkipPrerequisites) {
        Write-Step '.NET 8 SDK'
        Update-SessionPath
        $hasSdk = $false
        if (Get-Command dotnet.exe -ErrorAction SilentlyContinue) {
            $ErrorActionPreference = 'Continue'
            $hasSdk = [bool](& dotnet.exe --list-sdks 2>$null | Where-Object { $_ -match '^8\.' })
            $ErrorActionPreference = 'Stop'
        }
        if ($hasSdk) {
            Write-Ok '.NET 8 SDK уже установлен.'
        }
        elseif (Test-Winget) {
            Install-WingetPackage 'Microsoft.DotNet.SDK.8'
        }
        else {
            $installer = Save-Download 'https://dot.net/v1/dotnet-install.ps1' 'dotnet-install.ps1'
            & $installer -Channel 8.0 -InstallDir "$env:ProgramFiles\dotnet"
            $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
            if ($machinePath -notlike "*$env:ProgramFiles\dotnet*") {
                [Environment]::SetEnvironmentVariable('Path', "$machinePath;$env:ProgramFiles\dotnet", 'Machine')
            }
            Update-SessionPath
        }
        if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) { throw '.NET SDK не найден после установки.' }
        Write-Info ("dotnet " + (& dotnet.exe --version))

        Write-Step 'PostgreSQL'
        $pgService = Get-PostgresService
        if (-not $isLocalDb) {
            Write-Ok "Используется сервер $PgHost`:$PgPort, локальная установка не нужна."
        }
        elseif ($pgService) {
            Write-Ok "PostgreSQL уже установлен (служба $($pgService.Name))."
        }
        elseif ($isUpdate -or $SkipDatabase) {
            Write-Warn 'служба PostgreSQL не найдена, установка пропущена (режим обновления или -SkipDatabase).'
        }
        else {
            $pgArgs = "--mode unattended --unattendedmodeui none --superaccount `"$PgSuperUser`" --superpassword `"$pgSuperPasswordText`" " +
                "--serverport $PgPort --disable-components pgAdmin,stackbuilder"
            if (Test-Winget) {
                Install-WingetPackage 'PostgreSQL.PostgreSQL.17' $pgArgs
            }
            else {
                $installer = Save-Download $PostgresInstallerUrl 'postgresql-windows-x64.exe'
                $process = Start-Process -FilePath $installer -ArgumentList $pgArgs -Wait -PassThru
                if ($process.ExitCode -ne 0) { throw "Установщик PostgreSQL завершился с кодом $($process.ExitCode)." }
            }
            $pgService = Get-PostgresService
            if (-not $pgService) { throw 'Служба PostgreSQL не появилась после установки.' }
            Write-Ok "PostgreSQL установлен (служба $($pgService.Name))."
        }
        if ($pgService -and $pgService.Status -ne 'Running') {
            Start-Service $pgService.Name
        }

        if ($InstallOllama) {
            Write-Step "Ollama и модель $OllamaModel"
            Update-SessionPath
            if (-not (Get-Command ollama.exe -ErrorAction SilentlyContinue)) {
                if (Test-Winget) {
                    Install-WingetPackage 'Ollama.Ollama'
                }
                else {
                    $installer = Save-Download 'https://ollama.com/download/OllamaSetup.exe' 'OllamaSetup.exe'
                    $process = Start-Process -FilePath $installer -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru
                    if ($process.ExitCode -ne 0) { throw "Установщик Ollama завершился с кодом $($process.ExitCode)." }
                    Update-SessionPath
                }
            }
            $ollama = Get-Command ollama.exe -ErrorAction SilentlyContinue
            if (-not $ollama) {
                $ollama = Get-ChildItem "$env:LOCALAPPDATA\Programs\Ollama\ollama.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
            }
            if (-not $ollama) { throw 'ollama.exe не найден после установки.' }
            $ollamaExe = if ($ollama -is [Management.Automation.CommandInfo]) { $ollama.Source } else { $ollama.FullName }

            if (-not (Test-PortListening 11434)) {
                Start-Process -FilePath $ollamaExe -ArgumentList 'serve' -WindowStyle Hidden
                Start-Sleep -Seconds 5
            }
            Write-Info "Загрузка модели $OllamaModel (может занять долгое время)"
            Invoke-Native $ollamaExe @('pull', $OllamaModel) | Out-Null
            Write-Ok 'Модель загружена.'
        }
    }

    # -----------------------------------------------------------------------
    # База данных
    # -----------------------------------------------------------------------

    $dbUser = $AppDbUser
    $dbPassword = $appDbPasswordText

    if (-not $isUpdate -and $SkipDatabase) {
        # Подготовка БД пропущена: приложение подключается от имени указанного пользователя.
        $dbUser = $PgSuperUser
        $dbPassword = $pgSuperPasswordText
    }

    if (-not $isUpdate -and -not $SkipDatabase) {
        Write-Step "База данных $DbName"
        $psql = Get-PsqlPath

        if (-not $psql) {
            # psql нет (удалённый сервер): DataAPI подключится от имени указанного пользователя
            # и сам создаст базу, таблицы и индексы.
            Write-Warn "psql не найден, отдельный пользователь БД не создаётся; DataAPI подключится как $PgSuperUser."
            $dbUser = $PgSuperUser
            $dbPassword = $pgSuperPasswordText
        }
        elseif ($AppDbUser -eq $PgSuperUser) {
            $dbPassword = $pgSuperPasswordText
            Write-Ok "Приложение будет подключаться как $PgSuperUser."
        }
        else {
            # Пользователь приложения — владелец базы, без прав суперпользователя.
            # Если база уже есть (переустановка), владельцем её объектов становится пользователь приложения.
            $sql = @'
\set ON_ERROR_STOP on
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L', :'app_user', :'app_pw')
 WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'app_user') \gexec
SELECT format('ALTER ROLE %I LOGIN PASSWORD %L', :'app_user', :'app_pw') \gexec
SELECT format('CREATE DATABASE %I OWNER %I ENCODING %L TEMPLATE template0', :'db', :'app_user', 'UTF8')
 WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = :'db') \gexec
SELECT format('ALTER DATABASE %I OWNER TO %I', :'db', :'app_user') \gexec
\connect :"db"
CREATE EXTENSION IF NOT EXISTS pg_trgm;
SELECT format('ALTER SCHEMA public OWNER TO %I', :'app_user') \gexec
SELECT format('ALTER TABLE %I.%I OWNER TO %I', schemaname, tablename, :'app_user')
  FROM pg_tables WHERE schemaname = 'public' \gexec
SELECT format('ALTER SEQUENCE %I.%I OWNER TO %I', sequence_schema, sequence_name, :'app_user')
  FROM information_schema.sequences WHERE sequence_schema = 'public' \gexec
'@
            $sqlPath = Join-Path $env:TEMP 'pharmacyai-db.sql'
            [IO.File]::WriteAllText($sqlPath, $sql, (New-Object Text.UTF8Encoding($false)))
            $env:PGPASSWORD = $pgSuperPasswordText
            try {
                Invoke-Native $psql @('-h', $PgHost, '-p', $PgPort, '-U', $PgSuperUser, '-d', 'postgres', '-q',
                    '-v', "app_user=$AppDbUser", '-v', "app_pw=$appDbPasswordText", '-v', "db=$DbName",
                    '-f', $sqlPath) -Quiet -Display "psql -h $PgHost -U $PgSuperUser (создание пользователя и базы)" | Out-Null
            }
            finally {
                Remove-Item Env:\PGPASSWORD -ErrorAction SilentlyContinue
                Remove-Item $sqlPath -Force -ErrorAction SilentlyContinue
            }
            Write-Ok "Пользователь $AppDbUser и база $DbName готовы."
        }
    }

    # -----------------------------------------------------------------------
    # Сборка
    # -----------------------------------------------------------------------

    Write-Step 'Сборка приложений'
    $staging = Join-Path $InstallDir '.staging'
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    foreach ($service in $services) {
        $project = Join-Path $SourceDir "$($service.Project)\$($service.Project).csproj"
        Write-Info "dotnet publish $($service.Project)"
        Invoke-Native 'dotnet.exe' @('publish', $project, '-c', 'Release', '-o', (Join-Path $staging $service.Project), '--nologo', '-v', 'q') -Quiet | Out-Null
    }
    Write-Ok 'Сборка завершена.'

    # -----------------------------------------------------------------------
    # Остановка служб и копирование файлов
    # -----------------------------------------------------------------------

    Write-Step 'Копирование файлов'
    [array]::Reverse($services)
    foreach ($service in $services) {
        $existing = Get-Service -Name $service.Name -ErrorAction SilentlyContinue
        if ($existing -and $existing.Status -ne 'Stopped') {
            Write-Info "Остановка $($service.Name)"
            Stop-Service -Name $service.Name -Force
            $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
        }
    }
    [array]::Reverse($services)

    foreach ($service in $services) {
        $target = Join-Path $InstallDir $service.Project
        # /MIR удаляет устаревшие файлы; appsettings.Production.json и журналы не трогаются.
        & robocopy.exe (Join-Path $staging $service.Project) $target /MIR /NFL /NDL /NJH /NJS /NP /R:3 /W:2 `
            /XF appsettings.Production.json /XD logs | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "Не удалось скопировать файлы $($service.Project) (robocopy $LASTEXITCODE)." }
    }
    Remove-Item $staging -Recurse -Force
    New-Item -ItemType Directory -Path $ImportDir -Force | Out-Null
    Write-Ok "Файлы скопированы, каталог импорта: $ImportDir"

    # -----------------------------------------------------------------------
    # Конфигурация
    # -----------------------------------------------------------------------

    Write-Step 'Настройки'
    $apiHost = if ($ApiListenAll) { '0.0.0.0' } else { 'localhost' }
    $adminHost = if ($AdminListenAll) { '0.0.0.0' } else { 'localhost' }
    $apiBaseUrl = "http://localhost:$ApiPort/"

    if ($isUpdate) {
        Write-Ok 'Сохранены прежние настройки (appsettings.Production.json).'
    }
    else {
        $connectionString = "Host=$PgHost;Port=$PgPort;Database=$DbName;Username=$dbUser;Password=$(Format-ConnectionValue $dbPassword)"

        $apiConfig = [ordered]@{
            Kestrel           = [ordered]@{ Endpoints = [ordered]@{ Http = [ordered]@{ Url = "http://$($apiHost):$ApiPort" } } }
            ConnectionStrings = [ordered]@{ PharmacyDb = $connectionString }
            Postgres          = [ordered]@{ InitializeOnStartup = $true; CreateDatabaseIfMissing = $true }
            Bootstrap         = [ordered]@{
                Administrator = [ordered]@{ Login = $AdminLogin; Email = $AdminEmail; Password = $adminPasswordText }
            }
            Import            = [ordered]@{ AllowedRootPath = $ImportDir }
        }
        if ($InstallOllama) {
            $apiConfig['Integration'] = [ordered]@{
                Ai = [ordered]@{ Provider = 'Ollama'; BaseUrl = 'http://localhost:11434/v1/'; Model = $OllamaModel }
            }
        }
        Write-JsonFile $apiConfigPath $apiConfig

        Write-JsonFile (Join-Path $InstallDir 'UI\appsettings.Production.json') ([ordered]@{
                Kestrel = [ordered]@{ Endpoints = [ordered]@{ Http = [ordered]@{ Url = "http://0.0.0.0:$UiPort" } } }
                DataApi = [ordered]@{ BaseUrl = $apiBaseUrl }
            })

        Write-JsonFile (Join-Path $InstallDir 'AdminPanel\appsettings.Production.json') ([ordered]@{
                Kestrel = [ordered]@{ Endpoints = [ordered]@{ Http = [ordered]@{ Url = "http://$($adminHost):$AdminPort" } } }
                DataApi = [ordered]@{ BaseUrl = $apiBaseUrl }
            })

        # В файле DataAPI пароли — доступ только администраторам и системе.
        & icacls.exe $apiConfigPath /inheritance:r /grant:r '*S-1-5-32-544:F' '*S-1-5-18:F' | Out-Null
        Write-Ok 'Записаны appsettings.Production.json для DataAPI, UI и AdminPanel.'
    }

    # Порты должны быть свободны (службы уже остановлены).
    foreach ($service in $services) {
        if (Test-PortListening $service.Port) {
            Write-Warn "порт $($service.Port) занят другим процессом, $($service.Name) может не запуститься."
        }
    }

    # -----------------------------------------------------------------------
    # Службы
    # -----------------------------------------------------------------------

    Write-Step 'Службы Windows'
    $pgService = Get-PostgresService
    foreach ($service in $services) {
        $exe = Join-Path $InstallDir "$($service.Project)\$($service.Exe)"
        $binPath = "`"$exe`""
        $depends = switch ($service.Project) {
            'DataAPI' { if ($isLocalDb -and $pgService) { $pgService.Name } else { '' } }
            default { 'PharmacyAI.DataAPI' }
        }
        $dependArg = if ($depends) { $depends } else { '/' }

        if (Get-Service -Name $service.Name -ErrorAction SilentlyContinue) {
            Invoke-Native 'sc.exe' @('config', $service.Name, 'binPath=', $binPath, 'start=', 'delayed-auto', 'depend=', $dependArg) -Quiet | Out-Null
            Write-Info "Обновлена служба $($service.Name)"
        }
        else {
            Invoke-Native 'sc.exe' @('create', $service.Name, 'binPath=', $binPath, 'start=', 'delayed-auto',
                'DisplayName=', $service.Display, 'depend=', $dependArg) -Quiet | Out-Null
            Write-Info "Создана служба $($service.Name)"
        }
        Invoke-Native 'sc.exe' @('description', $service.Name, "PharmacyAI: $($service.Display). Порт $($service.Port).") -Quiet | Out-Null
        # Перезапуск при сбое: через 5 с, 15 с, затем через 60 с; счётчик сбрасывается раз в сутки.
        Invoke-Native 'sc.exe' @('failure', $service.Name, 'reset=', '86400', 'actions=', 'restart/5000/restart/15000/restart/60000') -Quiet | Out-Null
    }

    if (-not $NoFirewall) {
        $rules = @(@{ Name = 'PharmacyAI UI'; Port = $UiPort })
        if ($AdminListenAll) { $rules += @{ Name = 'PharmacyAI Admin'; Port = $AdminPort } }
        if ($ApiListenAll) { $rules += @{ Name = 'PharmacyAI DataAPI'; Port = $ApiPort } }
        foreach ($rule in $rules) {
            Get-NetFirewallRule -DisplayName $rule.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
            New-NetFirewallRule -DisplayName $rule.Name -Direction Inbound -Protocol TCP -LocalPort $rule.Port -Action Allow -Profile Domain, Private | Out-Null
            Write-Info "Брандмауэр: открыт порт $($rule.Port) ($($rule.Name), профили Domain и Private)"
        }
    }

    # -----------------------------------------------------------------------
    # Запуск и проверка
    # -----------------------------------------------------------------------

    Write-Step 'Запуск'
    Start-Service -Name 'PharmacyAI.DataAPI'
    Write-Info 'DataAPI: подготовка базы данных и запуск...'
    if (-not (Wait-Http "http://localhost:$ApiPort/api/auth/me" 180)) {
        throw "DataAPI не ответил за 3 минуты. Смотрите журнал событий Windows (Приложение, источник DataAPI) и $apiConfigPath."
    }
    Write-Ok "DataAPI запущен: http://localhost:$ApiPort"

    Start-Service -Name 'PharmacyAI.UI'
    Start-Service -Name 'PharmacyAI.Admin'
    foreach ($check in @(@{ Name = 'Веб-интерфейс'; Port = $UiPort }, @{ Name = 'Админ-панель'; Port = $AdminPort })) {
        if (Wait-Http "http://localhost:$($check.Port)/account/login" 90) {
            Write-Ok "$($check.Name) запущен: http://localhost:$($check.Port)"
        }
        else {
            Write-Warn "$($check.Name) не ответил на порту $($check.Port)."
        }
    }

    # Первый администратор создан — пароль из файла конфигурации больше не нужен.
    if ($adminPasswordText) {
        $body = @{ login = $AdminLogin; password = $adminPasswordText } | ConvertTo-Json
        try {
            Invoke-RestMethod -Method Post -Uri "http://localhost:$ApiPort/api/auth/login" -Body ([Text.Encoding]::UTF8.GetBytes($body)) `
                -ContentType 'application/json; charset=utf-8' -TimeoutSec 30 | Out-Null
            $config = Get-Content $apiConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $config.Bootstrap.Administrator.PSObject.Properties.Remove('Password')
            Write-JsonFile $apiConfigPath $config
            Write-Ok "Вход администратора '$AdminLogin' проверен, пароль удалён из файла конфигурации."
        }
        catch {
            Write-Warn "не удалось войти как '$AdminLogin': $($_.Exception.Message). Если администратор уже существовал, используйте его прежний пароль."
        }
    }

    # -----------------------------------------------------------------------
    # Итог
    # -----------------------------------------------------------------------

    $hostName = [Net.Dns]::GetHostName()
    Write-Host ''
    Write-Host 'Установка завершена.' -ForegroundColor Green
    Write-Host ''
    Write-Host "  Веб-интерфейс:  http://$($hostName):$UiPort   (локально http://localhost:$UiPort)"
    Write-Host "  Админ-панель:   http://localhost:$AdminPort$(if ($AdminListenAll) { "   (в сети http://$($hostName):$AdminPort)" })"
    Write-Host "  DataAPI:        http://localhost:$ApiPort"
    Write-Host "  Администратор:  $AdminLogin"
    Write-Host "  Каталог:        $InstallDir"
    Write-Host "  Импорт файлов:  $ImportDir"
    Write-Host "  Журнал:         $logPath"
    Write-Host ''
    Write-Host '  Дальше: войдите в админ-панель, создайте организацию и её пользователей;'
    Write-Host '  пути к файлам импорта указываются в настройках организации внутри каталога импорта.'
    if (-not $isUpdate -and $dbUser -eq $AppDbUser -and -not $AppDbPassword) {
        Write-Host "  Пароль пользователя БД '$AppDbUser' сгенерирован и хранится только в DataAPI\appsettings.Production.json."
    }
}
finally {
    Stop-Transcript | Out-Null
}
