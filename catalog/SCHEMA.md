# Каталог OptiBox — схема v1

Каталог = данные, исполнитель = отдельно. Каждая запись проходит валидацию на сборке
C#-валидатором `Wc.Core.Catalog.CatalogValidator` (alpha16; раньше — `catalog\validate.ps1`):
`build.ps1` вызывает `OptiBox.exe --validate-catalogs catalog`, а тот же код покрыт
тестами `CatalogValidatorTests`. Сломанная запись не доживает до рантайма (паттерн
MangoDisk `build.rs`, проверено).

## Поля записи (обязательные, кроме помеченных ?)

| Поле | Тип | Правило |
|---|---|---|
| `id` | string | `^\w+(\.\w[\w-]*){2,}$` (3+ сегмента: категория.группа.имя), уникален глобально |
| `category` | enum | `privacy` \| `cleaning` \| `apps` \| `startup` \| `system` |
| `title` | string | 1–120 символов, человекочитаемо |
| `risk` | enum | `low` \| `medium` \| `high` |
| `defaultSelected` | bool | **всегда false** в наших базах (ничего не предвыбрано) |
| `requiresAdmin` | bool | без прав → в отчёте «пропущено (причина)», никогда тихий no-op |
| `requiresReboot` | bool | ? — нужно ли для полного эффекта |
| `applicability` | object | `minBuild`/`maxBuild` (int или null), проверяется рантаймом по текущей сборке Windows |
| `verification` | object | `evidence` (строка), `verifiedAt` (ISO-дата), `references[]` (ссылки на источники) |
| `payload[]` | array | ≥1 операция; типы ниже |

## Типы операций payload

```json
{ "op": "registry", "path": "HKLM:\\SOFTWARE\\...", "name": "AllowTelemetry",
  "type": "dword", "value": "0", "remove": false }        // remove=true = <RemoveEntry>: целевое состояние «значения нет»
{ "op": "service",  "name": "DiagTrack", "startup": "Disabled" }   // Disabled|Manual|Automatic (или startNow: true)
{ "op": "task",     "path": "\\Microsoft\\Windows\\...", "name": "Proxy", "state": "Disabled" } // Enabled|Disabled; name ? (все задачи в path)
{ "op": "appx",     "package": "Microsoft.Example", "deprovision": false } // удаление допущенного AppX (с проверкой protectedPackages)
```

## Записи очистки (категория `cleaning`, формат paths)

Отличаются от privacy-записей: вместо `payload[]` — `paths[]` с шаблонами путей.
Движок удаляет **только файлы**, найденные по этим шаблонам (каталог — единственный
источник целей; произвольные пользовательские пути невозможны по построению).

```json
{
  "id": "clean.app.discord",
  "category": "cleaning",
  "group": "Мессенджеры",
  "title": "Discord — кэши и логи",
  "risk": "low",
  "defaultSelected": false,
  "requiresAdmin": false,
  "verification": { "evidence": "...", "verifiedAt": "2026-11-21", "references": ["..."] },
  "paths": [
    { "path": "${APPDATA}/discord/Cache/Cache_Data", "minAgeDays": 1 },
    { "path": "${APPDATA}/discord/logs", "minAgeDays": 7 }
  ]
}
```

- `path` — **обязателен хотя бы один `${VAR}`** из allowlist; прямой абсолютный путь в правиле запрещён.
- `minAgeDays` — обязателен (0..3650): свежие файлы всегда защищены; логи/crash-дампы — 7.
- Шаблоны конвертированы из MIT-каталога Kudu с нашими дельтами политики (age-guard
  на всё, отсев слишком широких правил) — attribution в `verification.references`.

## Правила валидации

1. **Неизвестные поля запрещены** (strict) — опечатка в поле = ошибка сборки, не молчание.
2. `registry.path` — только полный путь с известным корнем: `HKLM:\`, `HKCU:\`, `HKEY_USERS\`.
3. `registry.type` — `dword|qword|string|expandstring|multistring|binary`; для dword/qword `value` — целое строкой.
4. `task.state` / `service.startup` — только значения enum.
5. Дубликаты `id` (внутри файла и между файлами) — ошибка. `verification.verifiedAt` старше 12 месяцев → WARN на сборке (не блокирует).
6. Шаблоны `${VAR}` в путях (для cleaning.json) — только из allowlist: HOME, LOCALAPPDATA, APPDATA, WINDIR, PROGRAMDATA, PROGRAMFILES, PROGRAMFILES_X86, SYSTEMDRIVE, TMPDIR.
7. Записи `risk: high` не включаются ни в один пресет по умолчанию (политика риска). Необязательные поля: `group`, `skipIfRunning`, `skipIfPendingReboot` (bool, только для `paths` — пропуск при маркере перезагрузки Windows), `protectedPackages` (на уровне `apps.json`).
8. `id`, `risk`, `defaultSelected`, `title` проверяются у **всех** записей, включая правила
   очистки (alpha16: раньше ветка `paths` возвращала управление до этих проверок — находка аудита).
9. Проверить каталог руками: `OptiBox.exe --validate-catalogs <папка catalog>`;
   без аргумента — копии, встроенные в exe. Код 0 = чисто, 1 = ошибки, 2 = нет такой папки.

## Откат (вне каталога, но контракт)

Откат рождается из записи: примитив читает «до», пишет Change с IRevertStep в ChangeSet;
журнал DPAPI-шифрован; при откате — перечитать живое значение и классифицировать
`already-restored / restore / conflict`. Целевое состояние `remove: true` при откате
восстанавливает сохранённое «до» или удаляет значение, если «до» тоже не было.
