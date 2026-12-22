# =====================================================================
# HISTORICAL / ARCHIVED SCRIPT — DO NOT RUN FOR ROUTINE CATALOG UPDATES
# =====================================================================
# catalog/apps.json is the hand-curated source of truth.
# This script hardcodes only 25 protectedPackages vs 40 in the current
# catalog/apps.json and does NOT reproduce manual edits. Running it
# would silently downgrade the protected AppX whitelist.
#
# To run it intentionally for historical reference only, pass:
#   -AllowHistoricalRun
#
# Original header:
# gen-apps.ps1 - generates catalog/apps.json from the Debloat Manager 2.1.3
# catalog (parity migration, Фаза 4). Same packages, same hard whitelist.
# =====================================================================
param(
    [switch]$AllowHistoricalRun,
    [string]$Out = (Join-Path $PSScriptRoot '..\catalog\apps.json')
)
$ErrorActionPreference = 'Stop'

if (-not $AllowHistoricalRun) {
    Write-Error "gen-apps.ps1 is historical and does NOT reproduce the current hand-curated catalog/apps.json (it only contains 25 protectedPackages vs 40 in the current catalog and would silently downgrade protection). Edit catalog/apps.json directly, or pass -AllowHistoricalRun to execute intentionally."
    exit 1
}

# From Debloat_Manager.ps1 $script:Catalog (Name, Title)
$Catalog = @(
    @('Microsoft.BingNews',                   'Microsoft News (новости MSN)'),
    @('Microsoft.BingWeather',                'Погода Bing'),
    @('Microsoft.GetHelp',                    'Получить помощь (Get Help)'),
    @('Microsoft.Getstarted',                 'Советы / Начало работы (Tips)'),
    @('Microsoft.MicrosoftSolitaireCollection', 'Solitaire Collection'),
    @('Microsoft.People',                     'Люди (People)'),
    @('Microsoft.Todos',                      'Microsoft To Do'),
    @('Microsoft.WindowsFeedbackHub',         'Центр отзывов (Feedback Hub)'),
    @('Microsoft.YourPhone',                  'Связь с телефоном (Phone Link)'),
    @('Microsoft.ZuneMusic',                  'Медиаплеер (Groove / Media Player)'),
    @('Microsoft.ZuneVideo',                  'Кино и ТВ (Movies & TV)'),
    @('Microsoft.MicrosoftOfficeHub',         'Office Hub (реклама Microsoft 365)'),
    @('Microsoft.SkypeApp',                   'Skype (потребительский)'),
    @('MicrosoftTeams',                       'Teams (потребительский чат)'),
    @('Microsoft.Clipchamp',                  'Clipchamp (видеоредактор)'),
    @('MicrosoftCorporationII.MicrosoftFamily', 'Microsoft Family'),
    @('SpotifyAB.SpotifyMusic',               'Spotify (предустановленный ярлык)'),
    @('BytedancePte.Ltd.TikTok',              'TikTok (предустановленный)'),
    @('king.com.CandyCrushSaga',              'Candy Crush Saga'),
    @('Disney.37853FC22B2CE',                 'Disney+ (предустановленный)'),
    @('Microsoft.BingSearch',                 'Bing Search (веб-поиск в Пуске)'),
    @('Microsoft.WindowsAlarms',              'Часы (Будильники и часы)'),
    @('Microsoft.WindowsMaps',                'Карты Windows'),
    @('Microsoft.MixedReality.Portal',        'Портал смешанной реальности'),
    @('Microsoft.MicrosoftStickyNotes',       'Записки (Sticky Notes)'),
    @('Microsoft.Paint3D',                    'Paint 3D (устаревший)')
)

# From Debloat_Manager.ps1 $script:ProtectedPackages - hard whitelist, never removed
$Protected = @(
    'Microsoft.WindowsStore', 'Microsoft.StorePurchaseApp', 'Microsoft.DesktopAppInstaller',
    'Microsoft.Windows.ShellExperienceHost', 'Microsoft.Windows.StartMenuExperienceHost',
    'Microsoft.SecHealthUI', 'Microsoft.SecHealth', 'Microsoft.WindowsCalculator',
    'Microsoft.WindowsNotepad', 'Microsoft.Paint', 'Microsoft.ScreenSketch',
    'Microsoft.Windows.Photos', 'Microsoft.HEIFImageExtension', 'Microsoft.VP9VideoExtensions',
    'Microsoft.WebMediaExtensions', 'Microsoft.WebpImageExtension', 'Microsoft.RawImageExtension',
    'Microsoft.UI.Xaml.2.8', 'Microsoft.NET.Native.Framework.2.2', 'Microsoft.NET.Native.Runtime.2.2',
    'Microsoft.VCLibs.140.00', 'Microsoft.VCLibs.140.00.UWPDesktop', 'Microsoft.WindowsTerminal',
    'Microsoft.LanguageExperiencePackru-RU', 'Microsoft.LanguageExperiencePacken-US'
)

$entries = New-Object System.Collections.Generic.List[object]
foreach ($item in $Catalog) {
    $name = $item[0]
    $title = $item[1]
    $entries.Add([ordered]@{
        id = 'apps.bloat.' + ($name.ToLowerInvariant() -replace '[^a-z0-9.-]', '-')
        category = 'apps'
        title = $title
        risk = 'low'
        defaultSelected = $false
        requiresAdmin = $true
        requiresReboot = $false
        verification = [ordered]@{
            evidence = "Перенос с модуля Debloat Manager 2.1.3: удаление для текущего пользователя (возврат из Store), deprovision - только явной галочкой; белый список проверяется на серверной стороне"
            verifiedAt = '2026-11-21'
            references = @('WinControl-v2.1.3/Modules_Sources/Debloat_Manager.ps1:36-76')
        }
        payload = @([ordered]@{ op = 'appx'; package = $name; deprovision = $false })
    })
}

$doc = [ordered]@{
    '$schemaVersion' = 1
    category = 'apps'
    protectedPackages = $Protected
    entries = $entries
}

$json = $doc | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText($Out, $json, (New-Object System.Text.UTF8Encoding($true)))
Write-Host "Generated: $($entries.Count) app entries, $($Protected.Count) protected -> $Out" -ForegroundColor Green
