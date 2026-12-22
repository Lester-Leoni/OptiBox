# =====================================================================
# HISTORICAL / ARCHIVED SCRIPT — DO NOT RUN FOR ROUTINE CATALOG UPDATES
# =====================================================================
# catalog/cleaning.json is the hand-curated source of truth.
# This script depends on external _kudu_review/ data outside the repo,
# carries pre-audit paths/titles/risk grades, and does NOT reproduce the
# current catalog/cleaning.json. Running it would overwrite manual wave-1
# risk grades and audit fixes.
#
# To run it intentionally for historical reference only, pass:
#   -AllowHistoricalRun
#
# Original header:
# gen-cleaning.ps1 - converts selected MIT rules from the Kudu catalog
# (rules/win32/apps.json) into WinControl cleaning.json (schema v1).
# Policy deltas vs source (all deliberate):
#   - every path gets minAgeDays (1 for caches, 7 for logs/crash dumps):
#     fresh files are always protected, even when the source had none;
#   - rules whose paths are too broad for our default catalog (whole app
#     folders, mail profiles, settings dirs) are NOT converted;
#   - attribution goes into verification.references (MIT requires notice
#     for copied data; paths here are data).
# Usage: powershell -File gen-cleaning.ps1 -AllowHistoricalRun [-KuduApps <apps.json>] [-Out <cleaning.json>]
# =====================================================================
param(
    [switch]$AllowHistoricalRun,
    [string]$KuduApps = (Join-Path $PSScriptRoot '..\_kudu_review\kudu-main\rules\win32\apps.json'),
    [string]$Out = (Join-Path $PSScriptRoot '..\catalog\cleaning.json')
)
$ErrorActionPreference = 'Stop'

if (-not $AllowHistoricalRun) {
    Write-Error "gen-cleaning.ps1 is historical and does NOT reproduce the current hand-curated catalog/cleaning.json (it depends on external _kudu_review/ and would revert wave-1 risk grades and audit fixes). Edit catalog/cleaning.json directly, or pass -AllowHistoricalRun to execute intentionally."
    exit 1
}

# id -> [title, group]; anything not listed is intentionally not converted.
$Picks = @{
    'discord'         = @('Discord — кэши и логи', 'Мессенджеры')
    'teams'           = @('Microsoft Teams — кэш', 'Мессенджеры')
    'slack'           = @('Slack — кэши и логи', 'Мессенджеры')
    'zoom'            = @('Zoom — кэши и логи', 'Мессенджеры')
    'telegram'        = @('Telegram Desktop — кэш пользовательских данных и emoji', 'Мессенджеры')
    'signal'          = @('Signal — кэш', 'Мессенджеры')
    'whatsapp'        = @('WhatsApp — кэши', 'Мессенджеры')
    'notion'          = @('Notion — кэши и логи', 'Мессенджеры')
    'obsidian'        = @('Obsidian — кэши', 'Мессенджеры')
    'bitwarden'       = @('Bitwarden — кэши', 'Мессенджеры')
    '1password'       = @('1Password — кэши', 'Мессенджеры')
    'vscode'          = @('VS Code — кэши и логи', 'Разработка')
    'cursor'          = @('Cursor — кэши и логи', 'Разработка')
    'npm'             = @('npm — кэш пакетов', 'Разработка')
    'yarn'            = @('Yarn — кэш пакетов', 'Разработка')
    'pnpm'            = @('pnpm — хранилище и кэш', 'Разработка')
    'pip'             = @('pip — кэш пакетов', 'Разработка')
    'pipenv'          = @('pipenv — кэш', 'Разработка')
    'nuget'           = @('NuGet — кэши', 'Разработка')
    'sccache'         = @('sccache — кэш компиляции', 'Разработка')
    'cargo'           = @('Cargo — кэши реестра и checkouts', 'Разработка')
    'go'              = @('Go — кэш модулей', 'Разработка')
    'gradle'          = @('Gradle — кэши и daemon', 'Разработка')
    'composer'        = @('Composer — кэш', 'Разработка')
    'node-gyp'        = @('node-gyp — кэш', 'Разработка')
    'electron'        = @('Electron — кэш сборок', 'Разработка')
    'electron-builder'= @('electron-builder — кэш', 'Разработка')
    'ffmpeg-static'   = @('ffmpeg-static — кэш', 'Разработка')
    'sublime-text'    = @('Sublime Text — кэш', 'Разработка')
    'bun'             = @('Bun — кэш установок', 'Разработка')
    'docker'          = @('Docker Desktop — кэши и логи', 'Разработка')
    'postman'         = @('Postman — кэш', 'Разработка')
    'figma'           = @('Figma — кэш', 'Разработка')
    'github-desktop'  = @('GitHub Desktop — кэш', 'Разработка')
    'termius'         = @('Termius — кэш', 'Разработка')
    'claude'          = @('Claude Desktop — кэши', 'AI-приложения')
    'chatgpt-desktop-cache' = @('ChatGPT Desktop — кэши', 'AI-приложения')
    'obs'             = @('OBS Studio — логи и профайлер', 'Медиа и графика')
    'spotify'         = @('Spotify — офлайн-кэш и хранилище', 'Медиа и графика')
    'vlc'             = @('VLC — кэш обложек', 'Медиа и графика')
    'google-earth'    = @('Google Earth — кэш', 'Медиа и графика')
    'inkscape'        = @('Inkscape — кэш', 'Медиа и графика')
    'krita'           = @('Krita — кэш', 'Медиа и графика')
    'filezilla'       = @('FileZilla — кэш', 'Медиа и графика')
    'teamviewer'      = @('TeamViewer — логи', 'Медиа и графика')
    'adobe'           = @('Adobe — кэши CEF и медиа-кэш', 'Медиа и графика')
    'unity'           = @('Unity — кэш', 'Разработка')
}

# A6: skipIfRunning for app caches with unambiguous process names - deleting cache
# under a live Electron/Win32 app produces locked files at best. Names verified against
# the installed binaries; ambiguous ones (github-desktop, adobe, termius - several
# helper processes each) are deliberately left without the guard, documented here.
$SkipExe = @{
    'discord'               = @('Discord.exe')
    'teams'                 = @('ms-teams.exe', 'Teams.exe')
    'slack'                 = @('slack.exe')
    'zoom'                  = @('Zoom.exe')
    'telegram'              = @('Telegram.exe')
    'signal'                = @('Signal.exe')
    'whatsapp'              = @('WhatsApp.exe')
    'notion'                = @('Notion.exe')
    'obsidian'              = @('Obsidian.exe')
    'bitwarden'             = @('Bitwarden.exe')
    '1password'             = @('1Password.exe')
    'vscode'                = @('Code.exe')
    'cursor'                = @('Cursor.exe')
    'docker'                = @('Docker Desktop.exe')
    'postman'               = @('Postman.exe')
    'figma'                 = @('Figma.exe')
    'claude'                = @('Claude.exe')
    'chatgpt-desktop-cache' = @('ChatGPT.exe')
    'obs'                   = @('obs64.exe')
    'spotify'               = @('Spotify.exe')
    'vlc'                   = @('vlc.exe')
    'google-earth'          = @('googleearth.exe')
    'inkscape'              = @('inkscape.exe')
    'krita'                 = @('krita.exe')
    'filezilla'             = @('filezilla.exe')
    'teamviewer'            = @('TeamViewer.exe')
    'unity'                 = @('Unity.exe')
    'sublime-text'          = @('sublime_text.exe')
}

$src = Get-Content $KuduApps -Raw -Encoding UTF8 | ConvertFrom-Json
$entries = New-Object System.Collections.Generic.List[object]
$converted = 0
foreach ($app in $src.apps) {
    if (-not $Picks.ContainsKey($app.id)) { continue }
    $title, $group = $Picks[$app.id]

    $paths = @()
    foreach ($p in $app.paths) {
        # deliberate policy delta: logs and crash reports get a longer grace period
        $age = 1
        if ($p -match '(?i)logs|crashpad|log/host|log/vm') { $age = 7 }
        $paths += [ordered]@{ path = $p; minAgeDays = $age }
    }

    $entries.Add([ordered]@{
        id = "clean.app." + ($app.id -replace '[^a-z0-9-]', '-')
        category = 'cleaning'
        group = $group
        title = $title
        risk = 'low'
        defaultSelected = $false
        requiresAdmin = $false
        requiresReboot = $false
        verification = [ordered]@{
            evidence = "Пути и семантика из каталога Kudu (MIT); политика: minAgeDays добавлен нами, свежие файлы всегда защищены"
            verifiedAt = '2026-11-21'
            references = @('github.com/adventdevinc/kudu rules/win32/apps.json (MIT) — data conversion')
        }
        paths = $paths
    })
    if ($SkipExe.ContainsKey($app.id)) {
        $entries[-1]['skipIfRunning'] = $SkipExe[$app.id]
    }
    $converted++
}

# --- Own rules: System Optimization maintenance targets (2.1.3 parity, Фаза 4) ---
# A6: minAgeDays=0 on wu-cache/do-cache is justified in evidence: downloaded update
# parts are one-shot payloads; already-installed updates are never stored there.
$OwnRules = @(
    @{ id='clean.system.user-temp';   title='Временные файлы пользователя (%LOCALAPPDATA%\Temp)'; paths=@(@{ path='${LOCALAPPDATA}/Temp'; minAgeDays=1 }); admin=$false }
    @{ id='clean.system.windows-temp'; title='Временные файлы Windows (\Windows\Temp)'; paths=@(@{ path='${WINDIR}/Temp'; minAgeDays=1 }); admin=$true }
    @{ id='clean.system.wu-cache';    title='Кэш Центра обновлений (\Windows\SoftwareDistribution\Download)'; paths=@(@{ path='${WINDIR}/SoftwareDistribution/Download'; minAgeDays=0 }); admin=$true;
       note='minAgeDays=0 осознанно: здесь лежат одноразовые части недокачанных/распакованных обновлений; установленные обновления хранятся в другом месте и не затрагиваются' }
    @{ id='clean.system.do-cache';    title='Кэш Delivery Optimization'; paths=@(@{ path='${WINDIR}/ServiceProfiles/NetworkService/AppData/Local/Microsoft/Windows/DeliveryOptimization/Cache'; minAgeDays=0 }); admin=$true;
       note='minAgeDays=0 осознанно: одноразовые куски P2P-раздачи обновлений; удалить безопасно, Windows перекачает при необходимости' }
    @{ id='clean.system.crashdumps';  title='Дампы памяти приложений (CrashDumps)'; paths=@(@{ path='${LOCALAPPDATA}/CrashDumps'; minAgeDays=1 }); admin=$false }
    @{ id='clean.system.d3dscache';   title='Кэш Direct3D (D3DSCache)'; paths=@(@{ path='${LOCALAPPDATA}/D3DSCache'; minAgeDays=1 }); admin=$false }
    @{ id='clean.system.gpu-amd';     title='Шейдерные кэши AMD (DxCache, GLCache)'; paths=@(@{ path='${LOCALAPPDATA}/AMD/DxCache'; minAgeDays=1 }, @{ path='${LOCALAPPDATA}/AMD/GLCache'; minAgeDays=1 }); admin=$false }
    @{ id='clean.system.gpu-nvidia';  title='Шейдерный кэш NVIDIA (GLCache)'; paths=@(@{ path='${LOCALAPPDATA}/NVIDIA/GLCache'; minAgeDays=1 }); admin=$false }
    @{ id='clean.system.recent-docs'; title='Список последних документов (Recent)'; paths=@(@{ path='${APPDATA}/Microsoft/Windows/Recent'; minAgeDays=7 }); admin=$false }
)
foreach ($r in $OwnRules) {
    $entries.Add([ordered]@{
        id = $r.id
        category = 'cleaning'
        group = 'Системное обслуживание'
        title = $r.title
        risk = 'low'
        defaultSelected = $false
        requiresAdmin = $r.admin
        requiresReboot = $false
        verification = [ordered]@{
            evidence = "Цели перенесены из модуля System Optimization 2.1.3 (проверены живыми прогонами 2.x)" + $(if ($r.note) { " " + $r.note } else { "" })
            verifiedAt = '2026-11-21'
            references = @('WinControl-v2.1.3/Modules_Sources/System_Optimization.ps1:147-207')
        }
        paths = $r.paths
    })
    $converted++
}

# --- Own rules: browser caches (our rules, not from Kudu) ---
# Chromium layout: <User Data>\<profile>\{Cache\Cache_Data, Code Cache, GPUCache} plus
# shared shader caches in <User Data>. '*' = every existing profile folder (Default,
# Profile N, Guest Profile). Only disposable caches: never cookies, history, passwords,
# sessions, IndexedDB/Service Worker storage (those log you out or break web apps).
# skipIfRunning: the whole rule is skipped while the browser runs.
# minAgeDays=0 here is DELIBERATE and justified (A6): cache entries are one-shot -
# useless the moment the page session ends, the browser rebuilds them on demand; the
# live browser is guarded by skipIfRunning, and cookies/history/passwords/sessions
# live in other folders that these rules never touch.
function Get-ChromiumPaths([string]$userData) {
    return @(
        @{ path = "`${LOCALAPPDATA}/$userData/*/Cache/Cache_Data"; minAgeDays = 0 }
        @{ path = "`${LOCALAPPDATA}/$userData/*/Code Cache";       minAgeDays = 0 }
        @{ path = "`${LOCALAPPDATA}/$userData/*/GPUCache";         minAgeDays = 0 }
        @{ path = "`${LOCALAPPDATA}/$userData/ShaderCache";        minAgeDays = 0 }
        @{ path = "`${LOCALAPPDATA}/$userData/GrShaderCache";      minAgeDays = 0 }
        @{ path = "`${LOCALAPPDATA}/$userData/GraphiteDawnCache";  minAgeDays = 0 }
    )
}
$BrowserRules = @(
    @{ id='clean.browser.chrome';  title='Google Chrome — кэш страниц, скриптов и шейдеров (все профили)';  paths=(Get-ChromiumPaths 'Google/Chrome/User Data');           exe=@('chrome.exe') }
    @{ id='clean.browser.edge';    title='Microsoft Edge — кэш страниц, скриптов и шейдеров (все профили)'; paths=(Get-ChromiumPaths 'Microsoft/Edge/User Data');           exe=@('msedge.exe') }
    @{ id='clean.browser.yandex';  title='Яндекс Браузер — кэш страниц, скриптов и шейдеров (все профили)'; paths=(Get-ChromiumPaths 'Yandex/YandexBrowser/User Data');     exe=@('browser.exe') }
    @{ id='clean.browser.brave';   title='Brave — кэш страниц, скриптов и шейдеров (все профили)';          paths=(Get-ChromiumPaths 'BraveSoftware/Brave-Browser/User Data'); exe=@('brave.exe') }
    @{ id='clean.browser.vivaldi'; title='Vivaldi — кэш страниц, скриптов и шейдеров (все профили)';        paths=(Get-ChromiumPaths 'Vivaldi/User Data');                  exe=@('vivaldi.exe') }
    @{ id='clean.browser.opera';   title='Opera — кэш страниц и скриптов';
       paths=@(
           @{ path='${LOCALAPPDATA}/Opera Software/Opera Stable/Cache/Cache_Data'; minAgeDays=0 }
           @{ path='${LOCALAPPDATA}/Opera Software/Opera Stable/Default/Cache/Cache_Data'; minAgeDays=0 }
           @{ path='${APPDATA}/Opera Software/Opera Stable/Code Cache'; minAgeDays=0 }
           @{ path='${APPDATA}/Opera Software/Opera Stable/Default/Code Cache'; minAgeDays=0 }
       ); exe=@('opera.exe') }
    @{ id='clean.browser.firefox'; title='Mozilla Firefox — кэш страниц и стартовый кэш (все профили)';
       paths=@(
           @{ path='${LOCALAPPDATA}/Mozilla/Firefox/Profiles/*/cache2'; minAgeDays=0 }
           @{ path='${LOCALAPPDATA}/Mozilla/Firefox/Profiles/*/startupCache'; minAgeDays=0 }
       ); exe=@('firefox.exe') }
)
foreach ($r in $BrowserRules) {
    $entries.Add([ordered]@{
        id = $r.id
        category = 'cleaning'
        group = 'Браузеры'
        title = $r.title
        risk = 'low'
        defaultSelected = $false
        requiresAdmin = $false
        requiresReboot = $false
        verification = [ordered]@{
            evidence = "Только одноразовые кэши (браузер пересоздаёт их сам); куки, история, пароли, сессии и хранилища сайтов не затрагиваются. minAgeDays=0 осознанно: записи кэша одноразовые и бесполезны после закрытия страницы, браузер пересоздаёт их по требованию; защита живого браузера — skipIfRunning. Структура профилей проверена на живой системе 22.11.2026 (Chrome 25 профилей, Edge, Яндекс, Brave, Firefox)"
            verifiedAt = '2026-11-22'
            references = @('Chromium: chrome/common/chrome_paths (User Data layout), net/disk_cache', 'Firefox: profile cache2 / startupCache in LOCALAPPDATA')
        }
        paths = $r.paths
        skipIfRunning = $r.exe
    })
    $converted++
}

$doc = [ordered]@{
    '$schemaVersion' = 1
    category = 'cleaning'
    entries = $entries
}

$json = $doc | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText($Out, $json, (New-Object System.Text.UTF8Encoding($true)))
Write-Host "Converted: $converted rules -> $Out" -ForegroundColor Green
if ($converted -lt 35) { Write-Host "WARNING: fewer rules than expected" -ForegroundColor Yellow; exit 1 }
