# ADR-0022. План v3 S5: доказательный чек (HTML+JSON+SHA-256) с HMAC-проверкой сессий и CLI `journal verify`

- **Статус:** принято
- **Дата:** 2026-12-27
- **Шаг плана:** S5 (`IMPLEMENTATION_PLAN_V3.md`, раздел 7)
- **Базовый коммит:** `a1f9c62` (Plan v3 S4)

## Контекст

Существующий журнал OptiBox защищён HMAC-SHA256 под машинным ключом `journal.key` (ACL только SYSTEM/Administrators) и DPAPI CurrentUser. Не-elevated UI работает в режиме `JournalMac.State == Display` (`CanVerify == false`) и **не может** сам проверить HMAC или подписать файл машинным ключом. Пользователю нужен переносимый отчёт о сессиях («доказательный чек»), который честно отделяет реально проверенную подлинность записей от простого хеша целостности файла.

## Модель угроз: HMAC журнала против SHA-256 файла чека

Это ключевая граница доверия, явно описанная и в ADR, и в подвале каждого HTML-чека:

1. **Подлинность записей журнала (HMAC)** — гарантируется только криптографическим ключом машины, недоступным обычному процессу пользователя. Проверить её может только повышенный агент (`--agent`) с `JournalMac.State == Ready` (`CanVerify == true`). Не-elevated UI не может вычислить HMAC или подписать отчёт машинным ключом.
2. **Целостность экспортированного файла (SHA-256)** — дайджест считается от точных UTF-8 байт `.proof.json` и хранится в sidecar `<имя>.sha256.txt` (стандартная строка `<64hex>  <имя>`), в `<meta name="optibox-proof-sha256">` HTML и возвращается верификатором. Внутри самого `.proof.json` собственного хеша нет (никакой рекурсивной самоссылки).
   - `.sha256.txt` выявляет случайное повреждение и подмену при пересылке **только если** получатель сверил хеш по независимому каналу или доверяет неизменённому sidecar-файлу: любой редактор JSON может изменить содержимое и пересчитать SHA-256.
   - SHA-256 **никогда не называется «подписью»**. Если проверка агентом не выполнялась (UAC отменён, ключ `Keyless`/`Tampered`/`Display`, сессия не найдена/не подписана), отчёт получает `macAuthenticated: false` или `null` и статус `display-only-unverified` / `not-authenticated` — без зелёного бейджа.

## Источники идей и лицензионная чистота (clean-room)

- Идея переносимого проверяемого квитанционного отчёта и мета-тега дайджеста в HTML — собственная архитектура OptiBox, вдохновлённая принципом audit receipts (clean-room, никаких внешних шаблонов, скриптов или сторонних NuGet-библиотек HTML/PDF).
- Формат sidecar `<hex>  <filename>` — стандартная конвенция `sha256sum`/`Get-FileHash`, широко распространённый текстовый формат.

## Решение

### 1. Обратимо совместимое расширение `JournalIntegrity` (0 новых capability)
- В `BrokerJobs` добавлены `JournalIntegrityVerifyPayload(string[]? SessionIds = null)` и `SessionMacResult(Guid SessionId, bool Exists, bool Authenticated, string Reason)`; в существующий `JournalIntegrityDto` добавлены необязательные последние параметры `SessionMacResult[]? SessionResults = null, string? KeyState = null` (старые вызовы `new JournalIntegrityDto(5 аргументов)` и старый JSON без новых полей работают без изменений).
- `AgentHost.JobJournalIntegrity` теперь принимает payload (`{}` или пустая строка → `SessionIds = null`):
  - **до обращения к диску** валидируется `SessionIds` через `JournalSessionVerifier.ValidateSessionIds` (лимит **64** элемента: >64 или не-GUID строка → строгий `ArgumentException`; дубликаты после проверки лимита схлопываются);
  - `SessionIds == null` или `[]` — поведение ровно как раньше, `SessionResults == null`;
  - для непустого списка агент читает ключ через `JournalMac.ReadAndHardenKey` (проверка ACL/владельца), строит временный верификатор `JournalMac.ForKey` и проверяет каждую сессию строгим `RevertJournal.TryLoadSession` (проверка HMAC, DPAPI и `sessionId` против подмены путём), после чего `ZeroMemory` на байты прочитанного ключа. Ничего не возвращается кроме `Exists`/`Authenticated`/короткого `Reason`.
- Чистый класс `src/Wc.Core/Journal/JournalSessionVerifier.cs` позволяет проверять реальную HMAC на временных ключах `JournalMac.ForKey` в офлайн-тестах без UAC.

### 2. Модели, сборщик, маскирование и экспорт (`src/Wc.Core/Journal/ProofReportService.cs`)
- Корневой `ProofReportDocument` (`SchemaVersion = 1`, `ReportKind = "OptiBox.ProofReport"`, `CreatedUtc`, `OptiBoxVersion`, `WindowsBuild`, `Redaction` = `"paths-masked"` или `"full-paths-explicit"`, `JournalIntegrity` секция `KeyState`/`OverallNeedsRepair`/`CheckedByAgent`/`SummaryDetail`, `Sessions`, `Items`). Все свойства имеют setter и реально хранятся (не вычисляемые read-only, чтобы строгий валидатор `JsonUnmappedMemberHandling.Disallow` корректно принимал сериализованные поля).
- `ProofSession` содержит `MacAuthenticated` (`true`/`false`/`null`) и сохраняемую строку `VerificationStatus` (`authenticated-hmac` / `not-authenticated` / `display-only-unverified`), счётчики исходов (`ChangeCount`/`SkipCount`/`RefusedCount`/`FailedCount`/`NotApplicableCount`), `HasRevertSteps` (наличие `BeforeJson` в записях) и `RestorePointSequence`.
- `ProofItem` содержит `Kind`/`Target`/`StatusText`/`Detail`/`BeforeSummary`/`AfterSummary`; каждое поле маскируется при включённом `redactPaths` и ограничивается **2048 символами** с `…` (никаких мегабайт сырого JSON в отчёте).
- `PathRedactor` (чистая функция):
  - заменяет префикс профиля пользователя на `<USER>` только на границе сегмента (регулярка из экранированных сегментов с `(?![A-Za-z0-9_])` — `C:\Users\Ivan` не трогает `C:\Users\Ivan2` и не вырезает случайные подслова);
  - заменяет сегмент `Users\<userName>\` на `<USER>` и SID `S-1-5-21-…` на `<SID>`; при `redactPaths: false` ничего не меняет.

### 3. HTML и файлы экспорта
- При экспорте в выбранную папку записываются **три** файла с общим корнем: `<stem>.proof.json`, `<stem>.proof.html`, `<stem>.sha256.txt`. Запись исключительно через `SafeFileOps.EnsureSafeDirectory` + `SafeFileOps.WriteAllBytesNoFollow` (защита от reparse/hardlink). Кодировка UTF-8 **без BOM** — SHA-256 совпадает с байтами файла и с проверкой `certutil`/`Get-FileHash` по фактическим байтам.
- HTML (`ProofReportExporter.RenderHtml`):
  - `<meta charset="utf-8">` и строгий CSP `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src 'self' data:;">` — внешние ресурсы, скрипты, шрифты, картинки и сетевые запросы запрещены; никакого JavaScript (группы открываются нативными `<details>/<summary>`);
  - CSS встроенный с `color-scheme: light dark`; каждая динамическая строка проходит через `System.Net.WebUtility.HtmlEncode` (XSS через путь/причину `<script>` или `onmouseover=` превращается в безопасные сущности);
  - зелёный бейдж `macAuthenticated: true` рисуется **только** если `MacAuthenticated == true && JournalIntegrity.CheckedByAgent`; иначе выводится предупреждающий текст (`display-only-unverified`/`HMAC не подтверждён`);
  - подвал «Что доказывает этот файл» содержит честное объяснение модели доверия HMAC vs SHA-256.

### 4. Верификатор `ProofReportVerifier`
- `VerifyLocal(jsonPath, expectedSha256Hex, sidecarSha256Path)`:
  - проверяет абсолютный путь, расширение `.json`, существование, `!IsReparsePoint` и размер `1..10 МБ` (внутренний шов `VerifyLocalCore` с параметром `maxBytes` тестирует лимит на малом файле без разреженных многогигабайтных файлов);
  - читает байты через `SafeFileOps.OpenLocalRead` и считает фактический SHA-256;
  - десериализует строгими опциями (`JsonUnmappedMemberHandling.Disallow`, camelCase) и проверяет схему независимо от хеша: `SchemaVersion == 1`, `ReportKind == "OptiBox.ProofReport"`, даты не далеко в будущем (±1 сутки), уникальные ненулевые `SessionId`, лимиты количества (`Items <= 200 000`), отсутствие `items` с `SessionId` сироты и наличие секции `JournalIntegrity`;
  - хеш сравнивает с явным `expectedSha256Hex`, либо с хешом из sidecar (переданного или автоматически найденного `<stem>.sha256.txt`), проверяя формат **ровно 64 hex-символа** и сравнивая байты через `CryptographicOperations.FixedTimeEquals`; при отсутствии хеша или sidecar `HashMatches = false` с честной причиной (не притворяется, что подтвердило файл).
- Результат `ProofVerificationResult` содержит `StructureValid`, `HashMatches`, `Sha256Hex`, `SessionCount`, `ItemCount`, `Errors` (пользователь видит, что именно не сошлось: схема или хеш).

### 5. CLI и UI
- CLI `OptiBox.exe --cli journal verify --in <path> [--expect-sha256 <64hex>]`:
  - проверяется стандартным `FeatureFlags.EnableCli` (по умолчанию `true`);
  - `ValidateVerbOptions` для `"journal"` допускает ключи `in`/`expect-sha256`/`limit` и требует ровно `Positionals = ["verify"]`, обязательный `--in` и корректный 64-hex `--expect-sha256` (иначе exit code **2** до любого чтения/брокера);
  - `ParseOptions` дополнен потреблением значения для `--expect-sha256` и `--limit` (иначе значение без `=` попадало бы в позиционные аргументы);
  - выводит JSON `{ ok, status: "ok"|"failed", structureValid, hashMatches, sha256, sessionCount, itemCount, errors }`; возвращает **0** при `ok` и **1** при провале, **2** при ошибке аргументов.
- UI вкладки «Журнал» (`MainForm.ProofReport.cs`): кнопки «Экспортировать чек сессии…», «Экспортировать сводный чек (до 20 сессий)…», «Проверить файл чека…».
  - Перед экспортом показывается предупреждение о проверяющем агенте/UAC. Чтение сессий, вызов `RunBroker` (`JournalIntegrity` с GUID до 20 штук ≤ лимита 64) и запись файлов выполняются в `Task.Run` с флагом `_proofBusy` и проверкой `IsDisposed`.
  - Если агент недоступен/UAC отменён — показывается отдельный диалог «Экспортировать с пометкой "подпись не проверена"?» с кнопкой **«Нет» по умолчанию** (`MessageBoxDefaultButton.Button2`); при ответе «Нет» экспорт не выполняется.
  - HTML открывается в браузере через `ProcessStartInfo(paths.HtmlPath) { UseShellExecute = true }` (только наш только что записанный локальный `.html`).
  - Результат «Проверить файл чека…» показывается диалогом с цветом `UiTheme.Success` или `UiTheme.Danger`, раздельными строками состояния схемы и хеша и напоминанием о пересчёте хеша.

## Безопасность и обратимость

- Новых `WcCapability` = **0** (45; `JournalIntegrity` — `ReadOnly`). `DeleteRestorePoint` остаётся tombstone. Внешние NuGet-пакеты не добавлены.
- Машинный ключ никогда не попадает в DTO или файлы отчёта; буфер прочитанного ключа затирается `ZeroMemory`. Запись на диск — только `SafeFileOps`.

## Проверка и критерии приёмки

- `tests/Wc.Tests/ProofReportTests.cs` — **17 новых тестовых кейсов** (минимум 14): `PathRedactor` (профиль → `<USER>\Documents`, `Ivanov`/`Ivan2` не задеты, SID скрыт, `redactPaths:false`, Clip 2048), XSS-экранирование `<script>`/`&`/кавычек и наличие CSP/charset/sha meta и отсутствие `https://`, отсутствие зелёного бейджа без проверки агентом, round-trip 3 файлов и совпадение SHA-256, подмена `macAuthenticated` false→true (схема валидна, хеш не совпадает) и правка одного слова в поле, строгие проверки при вычисленном хеше (сиротский `Item`, `SchemaVersion=99`, `ReportKind`, неизвестное поле `"evil": true`), sidecar с мусором/63 hex/отсутствием sidecar и шов `maxBytes`, отклонение `.txt`/относительного пути, обратная совместимость старого JSON `JournalIntegrityDto` и сериализация нового, лимит 64/невалидные GUID → `ArgumentException`, реальная HMAC-проверка временной сессии с правильным ключом (true), чужим ключом (false), display-провайдером (false) и несуществующей сессией (`Exists=false`), `ValidateVerbOptions` и `ParseOptions` для CLI, сквозной запуск `CliRunner.Run` с кодами `0`/`1`/`2` (если хост не отключил `EnableCli`), `KeyStateFor` и EN-пары.
- Полный офлайн-гейт перед локальным коммитом S5: Release `0/0`, каталоги `6 файлов / 210 записей / 0/0` (диск и embedded), статика `54/54`, полный `.trx` — **1058** всего (`1048` вне sandbox / `10` skip / `0` fail; в sandbox `1047` passed / `1` известный отказ `reg.exe` / `10` skip).
