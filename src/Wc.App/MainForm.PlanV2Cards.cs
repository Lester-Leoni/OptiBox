using System.Text;
using System.Text.Json;
using Wc.Core;
using Wc.Core.Applications;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Network;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v2 cards in the Windows Center: W8 user cleaner import, W9 secure wipe,
/// W11 install catalog, W12 default apps / folder relocation / optional features, W13 context
/// menu and user PATH, W14 OEM all-users removal, W15 DoH / network diagnostics / hardware health.</summary>
public sealed partial class MainForm
{
    private readonly Label _sysRulesStatus = new(), _sysWipeStatus = new(), _sysInstallStatus = new(),
        _sysAppsStatus = new(), _sysNetStatus = new(), _sysHealthStatus = new(), _sysOemStatus = new();
    private WcComboBox _sysInstallCatalog = null!, _sysKnownFolders = null!, _sysOptionalFeatures = null!,
        _sysDohPresets = null!, _sysOemApps = null!, _sysMenuVerbs = null!, _sysNetAdapters = null!;
    private WcCheckBox _sysSysprepEnabled = null!;
    private WcCheckBox _sysWipeEnabled = null!, _sysOptionalEnabled = null!;
    private WcComboBox _sysWipePasses = null!, _sysWipeDrives = null!;
    private readonly List<string> _sysWipeDriveRoots = [];

    /// <summary>W8: re-reads the embedded catalog + user files and refreshes the cleaning page
    /// live (group filter, list, remembered selection).</summary>
    private void ReloadCleanRulesFromStore()
    {
        _cleanRules.Clear();
        _cleanRules.AddRange(CleanRuleStore.LoadEmbedded().Entries.Concat(UserCleanerStore.LoadRules()));
        var known = new HashSet<string>(_cleanGroupKeys, StringComparer.Ordinal);
        var added = new List<string>(_cleanGroupKeys);
        foreach (var g in _cleanRules.Select(r => r.Group).Where(g => !string.IsNullOrEmpty(g)).Distinct(StringComparer.Ordinal))
        {
            if (known.Contains(g)) continue;
            known.Add(g);
            added.Add(g);
            _cleanGroupFilter.Items.Add(CatalogText.Group(g));
        }
        _cleanGroupKeys = added.ToArray();
        _checkedClean.RemoveWhere(id => _cleanRules.All(r => !string.Equals(r.Id, id, StringComparison.Ordinal)));
        ApplyCleanFilter();
        SaveRememberedCleanRules();
    }

    private CleanRule[] CustomCleanRulesFor(string[] ruleIds) =>
        _cleanRules.Where(r => r.Id.StartsWith("user.clean.", StringComparison.Ordinal)
            && ruleIds.Contains(r.Id, StringComparer.Ordinal)).ToArray();

    // ---------------- W8 + W9 + W11: cleanup extras ----------------

    private Control BuildCleanupExtrasCard()
    {
        var card = MakeToolCard(Loc.Tr("Дополнительная очистка и установка программ"),
            Loc.Tr("Импорт собственных правил очистки (файл в формате INI-секций с FileKey), безвозвратное затирание выбранных файлов и установка программ из собственного каталога WinGet. Правила пользователя не поставляются с программой и требуют предпросмотра."));
        var body = (TableLayoutPanel)card.Controls[0];

        var importedFiles = UserCleanerStore.ListFiles();
        _sysRulesStatus.Text = importedFiles.Count == 0
            ? Loc.Tr("Пользовательские правила очистки не импортированы.")
            : Loc.Tr($"Импортировано файлов правил: {importedFiles.Count} ({string.Join(", ", importedFiles.Take(3))}).");
        body.Controls.Add(_sysRulesStatus);
        var btnImportRules = SysButton(Loc.Tr("Импортировать правила очистки…"), false, WcIconKind.Clean);
        var btnShowRules = SysButton(Loc.Tr("Показать импортированные"), false, WcIconKind.Search);
        var btnDeleteRules = SysButton(Loc.Tr("Удалить импортированные…"), false, WcIconKind.Warning);
        btnShowRules.Click += (_, _) =>
        {
            var files = UserCleanerStore.ListFiles();
            if (files.Count == 0) { SysLog(Loc.Tr("Импортированных правил нет.")); return; }
            SysLog(Loc.Tr($"Файлы правил ({files.Count}): ") + string.Join(", ", files));
            foreach (var r in UserCleanerStore.LoadRules()) SysLog($"   {r.Title} — {r.Paths.Count} " + Loc.Tr("путей"));
        };
        btnDeleteRules.Click += (_, _) =>
        {
            var files = UserCleanerStore.ListFiles();
            if (files.Count == 0) { SysLog(Loc.Tr("Импортированных правил нет.")); return; }
            if (!OnUi(() => ConfirmHomeAction(Loc.Tr($"Удалить все импортированные правила ({files.Count} файл(ов))? Файлы: {string.Join(", ", files.Take(5))}.")))) return;
            var removed = UserCleanerStore.RemoveAll();
            ReloadCleanRulesFromStore();
            _sysRulesStatus.Text = Loc.Tr($"Импортированные правила удалены (файлов: {removed}).");
            SysLog(_sysRulesStatus.Text);
        };
        btnImportRules.Click += async (_, _) => await RunSysUi(async () =>
        {
            using var dlg = new OpenFileDialog { Filter = "Правила очистки (*.ini;*.txt)|*.ini;*.txt|Все файлы (*.*)|*.*", Multiselect = false };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var path = dlg.FileName;
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            if (info.Length > UserCleanerImportService.MaxBytes)
            {
                SysLog(Loc.Tr($"Файл больше {UserCleanerImportService.MaxBytes / 1024} КБ — импорт отклонён."));
                return;
            }
            var text = await Task.Run(() => Wc.Core.Platform.SafeFileOps.ReadAllTextNoFollowLimited(path, UserCleanerImportService.MaxBytes, Encoding.UTF8));
            var parsed = UserCleanerImportService.Parse(text, Path.GetFileName(path));
            var lines = new List<string>
            {
                Loc.Tr($"Найдено правил: {parsed.Rules.Count}."),
            };
            foreach (var r in parsed.Rules.Take(12)) lines.Add($"• {r.Title} ({r.Paths.Count} " + Loc.Tr("путей") + ")");
            foreach (var w in parsed.Warnings.Take(5)) lines.Add(Loc.Tr("Предупреждение: ") + w);
            foreach (var rj in parsed.Rejected.Take(5)) lines.Add(Loc.Tr("Отклонено: ") + rj);
            if (parsed.Rules.Count == 0)
            {
                SysLog(string.Join(Environment.NewLine, lines));
                return;
            }
            lines.Add("");
            lines.Add(Loc.Tr("Все импортированные правила имеют риск high, не отмечены по умолчанию и требуют обычного предпросмотра перед очисткой. Сохранить правила локально?"));
            if (!OnUi(() => ConfirmHomeAction(string.Join(Environment.NewLine, lines)))) return;
            var (ok, detail) = UserCleanerStore.Save(Path.GetFileName(path), text);
            SysLog(detail);
            if (ok)
            {
                ReloadCleanRulesFromStore();
                _sysRulesStatus.Text = detail;
                SysLog(Loc.Tr("Правила добавлены в раздел «Правила очистки» (группа «Пользовательские правила»)."));
            }
        });

        _sysWipeEnabled = new WcCheckBox { Text = Loc.Tr("Разрешить безвозвратное затирание (необратимо)"), AutoSize = true, Checked = _settings.FeatureFlags.EnableSecureWipe };
        _sysWipeEnabled.CheckedChanged += (_, _) => { _settings.FeatureFlags.EnableSecureWipe = _sysWipeEnabled.Checked; SaveSettings(); };
        _sysWipeStatus.Text = Loc.Tr("Затирание перезаписывает файл случайными данными и удаляет его. На SSD/TRIM физическое уничтожение не гарантируется.");
        body.Controls.Add(_sysWipeStatus);
        var btnWipeFiles = SysButton(Loc.Tr("Затереть файлы…"), false, WcIconKind.Warning);
        var btnWipeFree = SysButton(Loc.Tr("Затереть свободное место…"), false, WcIconKind.Disk);
        _sysWipePasses = new WcComboBox { Width = 90, AccessibleName = Loc.Tr("Число проходов затирания") };
        foreach (var n in new[] { 1, 3, 7 }) _sysWipePasses.Items.Add(n);
        _sysWipePasses.SelectedIndex = 0;
        _sysWipeDrives = new WcComboBox { Width = 260, AccessibleName = Loc.Tr("Диск для затирания свободного места") };
        _sysWipeDriveRoots.Clear();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                _sysWipeDriveRoots.Add(d.RootDirectory.FullName);
                _sysWipeDrives.Items.Add($"{d.Name.TrimEnd('\\')} — " + Loc.Tr($"свободно {ByteSize.Format(d.AvailableFreeSpace)}"));
            }
        }
        catch { /* drives may be unavailable */ }
        if (_sysWipeDrives.Items.Count > 0) _sysWipeDrives.SelectedIndex = 0;
        btnWipeFiles.Click += (_, _) =>
        {
            if (!_settings.FeatureFlags.EnableSecureWipe) { SysLog(Loc.Tr("Сначала включите «Разрешить безвозвратное затирание».")); return; }
            var paths = OnUi(() =>
            {
                using var dlg = new OpenFileDialog { Multiselect = true, Title = Loc.Tr("Файлы для безвозвратного затирания") };
                return dlg.ShowDialog(this) == DialogResult.OK ? dlg.FileNames : [];
            });
            if (paths.Length == 0) return;
            if (paths.Length > SecureWipeService.MaxFiles) { SysLog(Loc.Tr($"Максимум {SecureWipeService.MaxFiles} файлов за один раз.")); return; }
            var passes = _sysWipePasses.SelectedItem is int p ? p : 1;
            ConfirmThenRun(Loc.Tr($"Безвозвратно затереть и удалить {paths.Length} файл(ов) в {passes} проход(ов)? Восстановление невозможно; на SSD/TRIM гарантия физического уничтожения не даётся."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SecureWipe,
                    JsonSerializer.Serialize(new BrokerJobs.SecureWipePayload(paths, passes))));
                var receipt = BrokerResponse.Parse<WipeReceipt>(res.ResultJson);
                var text = receipt is null
                    ? res.Error ?? Loc.Tr("Затирание не выполнено.")
                    : Loc.Tr($"Затёрто: {receipt.Wiped}, ошибок: {receipt.Failed}, объём: {ByteSize.Format(receipt.Bytes)}.") + (receipt.Cancelled ? " " + Loc.Tr("Операция отменена.") : "");
                OnUi(() => { _sysWipeStatus.Text = text; SysLog(text); });
            });
        };
        btnWipeFree.Click += (_, _) =>
        {
            if (!_settings.FeatureFlags.EnableSecureWipe) { SysLog(Loc.Tr("Сначала включите «Разрешить безвозвратное затирание».")); return; }
            var idx = _sysWipeDrives.SelectedIndex;
            if ((uint)idx >= (uint)_sysWipeDriveRoots.Count) { SysLog(Loc.Tr("Нет доступных фиксированных дисков.")); return; }
            var root = _sysWipeDriveRoots[idx];
            var text = OnUi(() => PromptText(Loc.Tr("Затирание свободного места"),
                Loc.Tr("Сколько мегабайт свободного места перезаписать (64–16384)? Потребуется UAC; операцию можно отменить кнопкой ОТМЕНА.")));
            if (!int.TryParse(text, out var mb) || mb <= 0) return;
            var limit = Math.Clamp(mb, 64, 16384) * 1024L * 1024L;
            var passes = _sysWipePasses.SelectedItem is int p ? p : 1;
            ConfirmThenRun(Loc.Tr($"Перезаписать до {limit / 1024 / 1024} МБ свободного места на диске {root.TrimEnd('\\')} в {passes} проход(ов)? Файл создаётся в корне диска; на SSD/TRIM гарантия не даётся."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SecureWipe,
                    JsonSerializer.Serialize(new BrokerJobs.SecureWipePayload([], passes, FreeSpaceRoot: root, MaxBytes: limit))));
                var receipt = BrokerResponse.Parse<WipeReceipt>(res.ResultJson);
                var msg = receipt?.Items.FirstOrDefault()?.Detail ?? res.Error ?? Loc.Tr("Затирание свободного места не выполнено.");
                if (receipt is { Cancelled: true }) msg += " " + Loc.Tr("Операция отменена.");
                OnUi(() => { _sysWipeStatus.Text = msg; SysLog(msg); });
            });
        };

        _sysInstallStatus.Text = Loc.Tr("Каталог установки: выберите программу и нажмите «Установить» (WinGet, тихая установка).");
        body.Controls.Add(_sysInstallStatus);
        _sysInstallCatalog = new WcComboBox { Width = 340, AccessibleName = Loc.Tr("Программа для установки") };
        foreach (var e in InstallCatalogStore.LoadEmbedded().Entries)
            _sysInstallCatalog.Items.Add($"{e.Title} — {Loc.Tr(e.Group)} ({e.WingetId})");
        if (_sysInstallCatalog.Items.Count > 0) _sysInstallCatalog.SelectedIndex = 0;
        var btnInstall = SysButton(Loc.Tr("Установить выбранное…"), true, WcIconKind.Apps);
        var btnRollback = SysButton(Loc.Tr("Откатить обновление WinGet…"), false, WcIconKind.Restore);
        var btnStore = SysButton(Loc.Tr("Открыть Microsoft Store"), false, WcIconKind.Search);
        btnRollback.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => _sysInstallStatus.Text = Loc.Tr("Ищем установленные пакеты с доступной предыдущей версией…"));
            var candidates = await Task.Run(PackageUpdates.RollbackCandidates);
            if (candidates.Count == 0)
            {
                OnUi(() => { _sysInstallStatus.Text = Loc.Tr("Пакетов с единственной доступной предыдущей версией не найдено."); SysLog(_sysInstallStatus.Text); });
                return;
            }
            var labels = candidates.Select(c => $"{c.Offer.Name} — {c.Offer.InstalledVersion} → {c.TargetVersion} ({c.Offer.Id})").ToArray();
            var picked = OnUi(() => PickFromList(Loc.Tr("Откат обновления WinGet"),
                Loc.Tr("Выберите пакет. Откат устанавливает предыдущую версию из каталога WinGet; текущая версия будет заменена."), labels));
            if (picked is null) return;
            var index = Array.IndexOf(labels, picked);
            if ((uint)index >= (uint)candidates.Count) return;
            var candidate = candidates[index];
            if (!OnUi(() => ConfirmHomeAction(Loc.Tr($"Откатить «{candidate.Offer.Name}» с {candidate.Offer.InstalledVersion} до {candidate.TargetVersion}? Потребуется подтверждение условий WinGet, если они появятся.")))) return;
            OnUi(() => _sysInstallStatus.Text = Loc.Tr($"Откат: {candidate.Offer.Name}…"));
            var result = await Task.Run(() => PackageUpdates.RollbackAsync(candidate, () => false,
                p => OnUi(() => _sysInstallStatus.Text = $"{candidate.Offer.Name}: {p.Stage} {p.Percent}% {p.Detail}")));
            OnUi(() => { _sysInstallStatus.Text = result.Detail; SysLog($"{candidate.Offer.Name}: {result.Detail}"); });
            if (result.Installed) UpdateHistoryService.Record("WinGet rollback", candidate.Offer.Name, true, result.Detail);
        });
        btnInstall.Click += async (_, _) => await RunSysUi(async () =>
        {
            var idx = _sysInstallCatalog.SelectedIndex;
            var entries = InstallCatalogStore.LoadEmbedded().Entries;
            if ((uint)idx >= (uint)entries.Count) return;
            var entry = entries[idx];
            if (!OnUi(() => ConfirmHomeAction(Loc.Tr($"Установить «{entry.Title}» (WinGet ID: {entry.WingetId})? {Loc.Tr(entry.Note)}. Условия лицензии WinGet не принимаются автоматически — при необходимости откроется запрос.")))) return;
            OnUi(() => _sysInstallStatus.Text = Loc.Tr($"Установка: {entry.Title}…"));
            var result = await Task.Run(() => PackageUpdates.InstallByIdAsync(entry.WingetId, () => false,
                p => OnUi(() => _sysInstallStatus.Text = $"{entry.Title}: {p.Stage} {p.Percent}% {p.Detail}")));
            OnUi(() =>
            {
                _sysInstallStatus.Text = result.Detail;
                SysLog($"{entry.Title}: {result.Detail}");
            });
            if (result.Installed) UpdateHistoryService.Record("WinGet install", entry.Title, true, result.Detail);
        });
        btnStore.Click += (_, _) => OpenSysUri("ms-windows-store://downloadsandupdates");

        body.Controls.Add(MakeButtonRow(btnImportRules, btnShowRules, btnDeleteRules));
        body.Controls.Add(MakeButtonRow(_sysWipeEnabled));
        body.Controls.Add(MakeButtonRow(UiTheme.StyleMuted(new Label { Text = Loc.Tr("Проходов:"), AutoSize = true, Margin = new Padding(0, 7, 6, 0) }, 0, 0), _sysWipePasses, _sysWipeDrives));
        body.Controls.Add(MakeButtonRow(btnWipeFiles, btnWipeFree));
        body.Controls.Add(MakeButtonRow(_sysInstallCatalog, btnInstall, btnRollback, btnStore));
        return card;
    }

    /// <summary>Simple modal picker (dark themed) used by a few plan v2 flows.</summary>
    private static string ContextBranchLabel(string keyPath)
    {
        const string marker = @"HKCU:\Software\Classes\";
        if (!keyPath.StartsWith(marker, StringComparison.OrdinalIgnoreCase)) return keyPath;
        var rest = keyPath[marker.Length..];
        var parts = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[0] + (parts[1] == "Background" ? " → фон папки" : parts[0] == "*" ? " → файлы" : " → папки") : rest;
    }

    private string? PickFromList(string title, string hint, string[] items)
    {
        using var dlg = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(600, 340), BackColor = UiTheme.Bg,
            ForeColor = UiTheme.Text, Font = UiTheme.Body, Padding = new Padding(12),
        };
        UiTheme.ApplyTitleBar(dlg);
        var lbl = UiTheme.StyleMuted(new Label { Text = hint, Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(560, 0) }, 0, 0);
        var list = new ListBox
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Panel, ForeColor = UiTheme.Text,
            BorderStyle = BorderStyle.FixedSingle, IntegralHeight = false, Margin = new Padding(0, 8, 0, 8),
        };
        foreach (var item in items) list.Items.Add(item);
        if (items.Length > 0) list.SelectedIndex = 0;
        var ok = new Button { Text = Loc.Tr("ОК"), DialogResult = DialogResult.OK, Width = 100, Height = 30, BackColor = UiTheme.Button, ForeColor = UiTheme.Text, FlatStyle = FlatStyle.Flat };
        var cancel = new Button { Text = Loc.Tr("Отмена"), DialogResult = DialogResult.Cancel, Width = 100, Height = 30, BackColor = UiTheme.Button, ForeColor = UiTheme.Text, FlatStyle = FlatStyle.Flat };
        var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, BackColor = UiTheme.Bg, Padding = new Padding(0, 8, 0, 0) };
        row.Controls.Add(cancel);
        row.Controls.Add(ok);
        var spacer = new Panel { Dock = DockStyle.Top, Height = 8, BackColor = UiTheme.Bg };
        dlg.Controls.Add(list);
        dlg.Controls.Add(spacer);
        dlg.Controls.Add(lbl);
        dlg.Controls.Add(row);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        return dlg.ShowDialog(this) == DialogResult.OK && list.SelectedIndex >= 0 ? items[list.SelectedIndex] : null;
    }

    // ---------------- W12 + W13 + W14 + W15: system extras ----------------

    private Control BuildSystemExtrasCard()
    {
        var card = MakeToolCard(Loc.Tr("Система, сеть и оборудование"),
            Loc.Tr("Приложения по умолчанию (только чтение и переход в параметры), перенос папок пользователя, компоненты Windows из списка, пункт контекстного меню, пользовательский PATH, OEM-приложения, DoH, диагностика сети и здоровье дисков."));
        var body = (TableLayoutPanel)card.Controls[0];

        _sysAppsStatus.Text = Loc.Tr("Ассоциации приложений можно экспортировать; назначение по умолчанию — только через параметры Windows.");
        body.Controls.Add(_sysAppsStatus);
        var btnAssocExport = SysButton(Loc.Tr("Экспорт ассоциаций…"), false, WcIconKind.Journal);
        var btnDefaultApps = SysButton(Loc.Tr("Приложения по умолчанию…"), false, WcIconKind.Apps);
        _sysKnownFolders = new WcComboBox { Width = 220, AccessibleName = Loc.Tr("Папка пользователя") };
        foreach (var f in FolderRelocationService.ReadCurrent())
            _sysKnownFolders.Items.Add($"{f.Id}|{f.Title}: {f.CurrentPath}");
        if (_sysKnownFolders.Items.Count > 0) _sysKnownFolders.SelectedIndex = 0;
        var btnRelocate = SysButton(Loc.Tr("Перенести папку…"), false, WcIconKind.Disk);
        btnAssocExport.Click += (_, _) =>
        {
            using var dlg = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "associations.json", OverwritePrompt = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var (ok, detail) = DefaultAppsService.Export(dlg.FileName);
            SysLog(detail);
        };
        btnDefaultApps.Click += (_, _) =>
        {
            SysLog(DefaultAppsService.ImportHandoff());
            OpenSysUri("ms-settings:defaultapps");
        };
        btnRelocate.Click += (_, _) =>
        {
            var idx = _sysKnownFolders.SelectedIndex;
            if ((uint)idx >= (uint)_sysKnownFolders.Items.Count) return;
            var id = _sysKnownFolders.Items[idx]?.ToString()?.Split('|')[0];
            if (string.IsNullOrWhiteSpace(id)) return;
            using var dlg = new FolderBrowserDialog { Description = Loc.Tr("Новая папка для выбранного расположения"), ShowNewFolderButton = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var target = dlg.SelectedPath;
            var answer = OnUi(() => MessageBox.Show(this,
                Loc.Tr($"Перенести папку в «{target}»?\n\n«Да» — изменить путь и перенести файлы.\n«Нет» — только изменить путь (файлы останутся на месте).\n«Отмена» — отменить."),
                AppInfo.Name, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2));
            if (answer == DialogResult.Cancel) return;
            var moveFiles = answer == DialogResult.Yes;
            ConfirmThenRun(Loc.Tr($"{(moveFiles ? Loc.Tr("Перенести файлы и изменить путь папки") : Loc.Tr("Изменить только путь папки"))} → «{target}»? Путь и перенесённые файлы можно вернуть через журнал изменений."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RelocateUserFolder,
                    JsonSerializer.Serialize(new BrokerJobs.RelocateFolderPayload(id!, target, moveFiles))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Папка не изменена."));
            });
        };
        body.Controls.Add(MakeButtonRow(btnAssocExport, btnDefaultApps, _sysKnownFolders, btnRelocate));

        _sysOptionalEnabled = new WcCheckBox { Text = Loc.Tr("Разрешить изменение компонентов Windows (DISM)"), AutoSize = true, Checked = _settings.FeatureFlags.EnableOptionalFeatures };
        _sysOptionalEnabled.CheckedChanged += (_, _) => { _settings.FeatureFlags.EnableOptionalFeatures = _sysOptionalEnabled.Checked; SaveSettings(); };
        _sysOptionalFeatures = new WcComboBox { Width = 320, AccessibleName = Loc.Tr("Компонент Windows") };
        foreach (var f in OptionalFeaturesService.Allowlist) _sysOptionalFeatures.Items.Add($"{f.Name} — {Loc.Tr(f.Title)}");
        if (_sysOptionalFeatures.Items.Count > 0) _sysOptionalFeatures.SelectedIndex = 0;
        var btnFeatures = SysButton(Loc.Tr("Показать компоненты"), false, WcIconKind.Search);
        var btnFeatureOn = SysButton(Loc.Tr("Включить компонент…"), false, WcIconKind.Check);
        var btnFeatureOff = SysButton(Loc.Tr("Отключить компонент…"), false, WcIconKind.Warning);
        btnFeatures.Click += (_, _) => ConfirmThenRun(Loc.Tr("Прочитать состояние компонентов Windows? Потребуется UAC (DISM)."), () =>
        {
            var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ReadOptionalFeatures, "{}"));
            var rows = BrokerResponse.Parse<OptionalFeatureRow[]>(res.ResultJson);
            if (rows is null || rows.Length == 0)
            {
                SysLog(res.Error ?? Loc.Tr("Состояние компонентов недоступно."));
                return;
            }
            foreach (var r in rows) SysLog($"   {r.Name}: {r.State}");
        });
        void SetFeature(bool enable)
        {
            if (!_settings.FeatureFlags.EnableOptionalFeatures) { SysLog(Loc.Tr("Сначала включите «Разрешить изменение компонентов Windows».")); return; }
            var idx = _sysOptionalFeatures.SelectedIndex;
            var allow = OptionalFeaturesService.Allowlist;
            if ((uint)idx >= (uint)allow.Count) return;
            var name = allow[idx].Name;
            ConfirmThenRun(Loc.Tr($"{(enable ? Loc.Tr("Включить") : Loc.Tr("Отключить"))} компонент {name}? Потребуется UAC и точка восстановления; может понадобиться перезагрузка."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ManageOptionalFeatures,
                    JsonSerializer.Serialize(new BrokerJobs.OptionalFeaturePayload(name, enable))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Компонент не изменён."));
            });
        }
        btnFeatureOn.Click += (_, _) => SetFeature(true);
        btnFeatureOff.Click += (_, _) => SetFeature(false);
        body.Controls.Add(MakeButtonRow(_sysOptionalEnabled));
        body.Controls.Add(MakeButtonRow(_sysOptionalFeatures, btnFeatures, btnFeatureOn, btnFeatureOff));

        var btnMenuAdd = SysButton(Loc.Tr("Пункт меню: добавить"), false, WcIconKind.Check);
        var btnMenuRemove = SysButton(Loc.Tr("Пункт меню: убрать"), false, WcIconKind.Warning);
        var btnPathShow = SysButton(Loc.Tr("Показать пользовательский PATH"), false, WcIconKind.Search);
        var btnPathAdd = SysButton(Loc.Tr("Добавить папку в PATH…"), false, WcIconKind.Check);
        var btnPathRemove = SysButton(Loc.Tr("Убрать папку из PATH…"), false, WcIconKind.Warning);
        _sysMenuVerbs = new WcComboBox { Width = 260, AccessibleName = Loc.Tr("Пункт контекстного меню") };
        var menuVerbDefs = ContextMenuService.Verbs(_agentPath);
        foreach (var v in menuVerbDefs) _sysMenuVerbs.Items.Add(Loc.Tr(v.Title) + " — " + ContextBranchLabel(v.KeyPath));
        if (_sysMenuVerbs.Items.Count > 0) _sysMenuVerbs.SelectedIndex = 0;
        void SetVerb(bool enable)
        {
            var idx = _sysMenuVerbs.SelectedIndex;
            if ((uint)idx >= (uint)menuVerbDefs.Count) return;
            var verb = menuVerbDefs[idx];
            ConfirmThenRun(Loc.Tr($"{(enable ? Loc.Tr("Добавить") : Loc.Tr("Убрать"))} пункт «{Loc.Tr(verb.Title)}» ({ContextBranchLabel(verb.KeyPath)})? Только HKCU, обратимо через подписанный журнал; потребуется UAC для записи журнала."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ApplyContextMenu,
                    JsonSerializer.Serialize(new BrokerJobs.ContextMenuPayload(verb.Id, enable))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Пункт меню не изменён."));
            });
        }
        btnMenuAdd.Click += (_, _) => SetVerb(true);
        btnMenuRemove.Click += (_, _) => SetVerb(false);
        btnPathShow.Click += (_, _) =>
        {
            var entries = UserPathService.Read();
            SysLog(entries.Length == 0 ? Loc.Tr("Пользовательский PATH пуст.") : Loc.Tr("PATH пользователя: ") + string.Join("; ", entries));
        };
        btnPathAdd.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = Loc.Tr("Папка для добавления в пользовательский PATH"), ShowNewFolderButton = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var folder = Path.GetFullPath(dlg.SelectedPath);
            if (!UserPathService.IsValidEntry(folder, out var why)) { SysLog(Loc.Tr("Папка отклонена: ") + why); return; }
            var entries = UserPathService.Read().Append(folder).ToArray();
            ConfirmThenRun(Loc.Tr($"Добавить «{folder}» в пользовательский PATH (HKCU\\Environment, обратимо через журнал)?"), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetUserPath,
                    JsonSerializer.Serialize(new BrokerJobs.UserPathPayload(entries))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("PATH не изменён."));
            });
        };
        btnPathRemove.Click += (_, _) =>
        {
            var entries = UserPathService.Read();
            if (entries.Length == 0) { SysLog(Loc.Tr("Пользовательский PATH пуст.")); return; }
            for (var i = 0; i < entries.Length; i++) SysLog($"   {i + 1}. {entries[i]}");
            var text = OnUi(() => PromptText(Loc.Tr("Убрать папку из PATH"),
                Loc.Tr($"Введите номер записи для удаления (1–{entries.Length}). Список — в журнале.")));
            if (!int.TryParse(text, out var number) || number < 1 || number > entries.Length)
            {
                SysLog(Loc.Tr("Некорректный номер записи PATH."));
                return;
            }
            var remaining = entries.Where((_, i) => i != number - 1).ToArray();
            ConfirmThenRun(Loc.Tr($"Убрать «{entries[number - 1]}» из пользовательского PATH (HKCU\\Environment, обратимо через журнал)?"), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetUserPath,
                    JsonSerializer.Serialize(new BrokerJobs.UserPathPayload(remaining))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("PATH не изменён."));
            });
        };
        body.Controls.Add(MakeButtonRow(_sysMenuVerbs, btnMenuAdd, btnMenuRemove));
        body.Controls.Add(MakeButtonRow(btnPathShow, btnPathAdd, btnPathRemove));
        var btnUacShow = SysButton(Loc.Tr("Состояние UAC"), false, WcIconKind.Search);
        var btnUacOpen = SysButton(Loc.Tr("Параметры UAC…"), false, WcIconKind.Settings);
        var btnRegion = SysButton(Loc.Tr("Регион и язык…"), false, WcIconKind.Search);
        var btnDateTime = SysButton(Loc.Tr("Дата и время…"), false, WcIconKind.Journal);
        var btnWallpaper = SysButton(Loc.Tr("Обои рабочего стола…"), false, WcIconKind.BrandToolbox);
        btnRegion.Click += (_, _) => OpenSysUri("intl.cpl");
        btnDateTime.Click += (_, _) => OpenSysUri("ms-settings:dateandtime");
        btnWallpaper.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Filter = "Изображения (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp", Multiselect = false, Title = Loc.Tr("Файл обоев рабочего стола") };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            if (!WallpaperService.IsAllowedImage(dlg.FileName, out var why)) { SysLog(Loc.Tr("Файл отклонён: ") + why); return; }
            if (!OnUi(() => ConfirmHomeAction(Loc.Tr("Сменить обои рабочего стола? Предыдущие обои можно вернуть через журнал изменений.")))) return;
            var wallpaperPath = dlg.FileName;
            ConfirmThenRun(Loc.Tr("Подтвердить смену обоев рабочего стола (потребуется UAC для подписанной записи журнала)?"), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetDesktopWallpaper,
                    JsonSerializer.Serialize(new BrokerJobs.SetWallpaperPayload(wallpaperPath))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Обои не изменены."));
            });
        };
        btnUacShow.Click += (_, _) =>
        {
            var u = UacInfoService.Read();
            SysLog(Loc.Tr($"UAC: EnableLUA={u.EnableLua}, ConsentPromptBehaviorAdmin={u.ConsentPromptBehaviorAdmin}, PromptOnSecureDesktop={u.PromptOnSecureDesktop}."));
            SysLog(Loc.Tr("OptiBox не изменяет UAC: слишком высокий риск блокировки входа. Настройка — в параметрах Windows."));
        };
        btnUacOpen.Click += (_, _) => OpenSysUri("UserAccountControlSettings.exe");
        body.Controls.Add(MakeButtonRow(btnUacShow, btnUacOpen, btnRegion, btnDateTime, btnWallpaper));

        _sysOemStatus.Text = Loc.Tr("OEM-приложения: удаление для всех пользователей доступно только для записей собственного каталога OEM.");
        body.Controls.Add(_sysOemStatus);
        _sysOemApps = new WcComboBox { Width = 320, AccessibleName = Loc.Tr("OEM-приложение") };
        foreach (var e in OemCatalogStore.LoadEmbedded().Entries)
            _sysOemApps.Items.Add($"{e.Title} ({e.Package})");
        if (_sysOemApps.Items.Count > 0) _sysOemApps.SelectedIndex = 0;
        var btnOemRemove = SysButton(Loc.Tr("Удалить для всех пользователей…"), false, WcIconKind.Warning);
        btnOemRemove.Click += (_, _) =>
        {
            var idx = _sysOemApps.SelectedIndex;
            var entries = OemCatalogStore.LoadEmbedded().Entries;
            if ((uint)idx >= (uint)entries.Count) return;
            var entry = entries[idx];
            ConfirmThenRun(Loc.Tr($"Удалить «{entry.Title}» ({entry.Package}) для ВСЕХ пользователей и запретить установку новым профилям? Потребуется UAC, точка восстановления; удаление необратимо."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RemoveBloatware,
                    JsonSerializer.Serialize(new BrokerJobs.RemoveBloatwarePayload([entry.Id], [], Deprovision: true, AllUsers: true))));
                var dto = BrokerResponse.Parse<BrokerJobs.RemoveBloatwareResultDto>(res.ResultJson);
                var text = dto is null ? res.Error ?? Loc.Tr("Удаление не выполнено.")
                    : Loc.Tr($"Удалено: {dto.Removed}, отказов: {dto.Refused}, ошибок: {dto.Failed}.") + " " + string.Join("; ", dto.Steps.Select(s => s.Reason).Take(3));
                OnUi(() => { _sysOemStatus.Text = text; SysLog(text); });
            });
        };
        var btnOemInstalled = SysButton(Loc.Tr("Показать установленные OEM"), false, WcIconKind.Search);
        btnOemInstalled.Click += async (_, _) => await RunSysUi(async () =>
        {
            var installed = await Task.Run(ProvisioningService.InstalledOemPackages);
            OnUi(() =>
            {
                _sysOemStatus.Text = installed.Count == 0
                    ? Loc.Tr("Установленных приложений из каталога OEM не найдено.")
                    : Loc.Tr($"Установлено OEM-приложений из каталога: {installed.Count}.");
                foreach (var name in installed) SysLog("   " + name);
            });
        });
        body.Controls.Add(MakeButtonRow(_sysOemApps, btnOemRemove, btnOemInstalled));
        _sysSysprepEnabled = new WcCheckBox
        {
            Text = Loc.Tr("Разрешить Sysprep (только одноразовая виртуальная машина!)"),
            AutoSize = true,
            Checked = _settings.FeatureFlags.EnableSysprep,
        };
        _sysSysprepEnabled.CheckedChanged += (_, _) => { _settings.FeatureFlags.EnableSysprep = _sysSysprepEnabled.Checked; SaveSettings(); };
        var btnSysprep = SysButton(Loc.Tr("Sysprep /audit /reboot (только VM)…"), false, WcIconKind.Warning);
        btnSysprep.Click += (_, _) =>
        {
            if (!_settings.FeatureFlags.EnableSysprep) { SysLog(Loc.Tr("Сначала включите «Разрешить Sysprep».")); return; }
            if (!ProvisioningService.IsVirtualMachine())
            {
                SysLog(Loc.Tr("Sysprep заблокирован: обнаружено физическое оборудование (разрешён только на виртуальной машине)."));
                return;
            }
            if (!OnUi(() => MessageBox.Show(this,
                Loc.Tr("Sysprep переведёт Windows в режим аудита и перезагрузит машину. Это действие только для одноразовой виртуальной машины и необратимо меняет установку.\n\nПродолжить?"),
                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)) return;
            ConfirmThenRun(Loc.Tr("Последнее подтверждение: запустить sysprep.exe /audit /reboot?"), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RunSysprep, "{}"));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Sysprep не запущен."));
            });
        };
        body.Controls.Add(MakeButtonRow(_sysSysprepEnabled, btnSysprep));

        _sysNetStatus.Text = Loc.Tr("DoH доступен в Windows 11 (сборка 22000+). Диагностика сети — только чтение; сброс стека требует перезагрузки.");
        body.Controls.Add(_sysNetStatus);
        _sysDohPresets = new WcComboBox { Width = 260, AccessibleName = Loc.Tr("DoH-профиль") };
        foreach (var p in DohService.Presets) _sysDohPresets.Items.Add(p.Title);
        if (_sysDohPresets.Items.Count > 0) _sysDohPresets.SelectedIndex = 0;
        var btnDohOn = SysButton(Loc.Tr("Включить DoH…"), false, WcIconKind.NetworkDns);
        var btnDohOff = SysButton(Loc.Tr("Сбросить DoH…"), false, WcIconKind.Warning);
        var btnNetShow = SysButton(Loc.Tr("Диагностика сети"), false, WcIconKind.Search);
        var btnNetReset = SysButton(Loc.Tr("Сбросить стек сети…"), false, WcIconKind.Warning);
        btnDohOn.Click += (_, _) =>
        {
            var idx = _sysDohPresets.SelectedIndex;
            if ((uint)idx >= (uint)DohService.Presets.Count) return;
            var preset = DohService.Presets[idx];
            ConfirmThenRun(Loc.Tr($"Включить DNS-over-HTTPS «{preset.Title}»? Потребуется UAC; DNS адаптера нужно указать на этот профиль в разделе DNS."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetDoh,
                    JsonSerializer.Serialize(new BrokerJobs.SetDohPayload(preset.Id))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                OnUi(() => { _sysNetStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("DoH не изменён."); SysLog(_sysNetStatus.Text); });
            });
        };
        btnDohOff.Click += (_, _) => ConfirmThenRun(Loc.Tr("Удалить все DoH-записи, созданные OptiBox? Потребуется UAC."), () =>
        {
            var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetDoh,
                JsonSerializer.Serialize(new BrokerJobs.SetDohPayload("", Clear: true))));
            var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
            OnUi(() => { _sysNetStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("DoH не изменён."); SysLog(_sysNetStatus.Text); });
        });
        btnNetShow.Click += async (_, _) => await RunSysUi(async () =>
        {
            var adapters = await Task.Run(NetworkDiagnosticsService.ReadAdapters);
            var tcp = await Task.Run(() => NetworkDiagnosticsService.ReadTcpConnections(30));
            OnUi(() =>
            {
                foreach (var a in adapters)
                    SysLog($"   {a.Name} [{a.Status}] · IPv4: {a.Ipv4} · шлюз: {a.Gateway} · DNS: {a.Dns} · MTU {a.Mtu}");
                SysLog(Loc.Tr($"Активных TCP-соединений: {tcp.Count}. Показаны первые 15."));
                foreach (var c in tcp.Take(15)) SysLog($"   {c.Local} → {c.Remote} [{c.State}]");
            });
        });
        btnNetReset.Click += (_, _) => ConfirmThenRun(Loc.Tr("Сбросить стек TCP/IP и Winsock (netsh winsock reset, netsh int ip reset)? Потребуется перезагрузка; параметры DNS адаптеров могут сброситься."), () =>
        {
            var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ResetNetwork, "{}"));
            var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
            OnUi(() => { _sysNetStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("Сброс сети не выполнен."); SysLog(_sysNetStatus.Text); });
        });
        _sysNetAdapters = new WcComboBox { Width = 260, AccessibleName = Loc.Tr("Сетевой адаптер") };
        foreach (var a in NetworkDiagnosticsService.ReadAdapters()) _sysNetAdapters.Items.Add(a.Name);
        if (_sysNetAdapters.Items.Count > 0) _sysNetAdapters.SelectedIndex = 0;
        var btnDhcp = SysButton(Loc.Tr("Обновить DHCP адаптера…"), false, WcIconKind.Refresh);
        btnDhcp.Click += (_, _) =>
        {
            var name = _sysNetAdapters.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(name)) { SysLog(Loc.Tr("Сетевой адаптер не выбран.")); return; }
            ConfirmThenRun(Loc.Tr($"Обновить DHCP-аренду адаптера «{name}» (ipconfig /renew)? Потребуется UAC; соединение может кратковременно прерваться."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ResetNetwork,
                    JsonSerializer.Serialize(new BrokerJobs.ResetNetworkPayload(name))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                OnUi(() => { _sysNetStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("DHCP-аренда не обновлена."); SysLog(_sysNetStatus.Text); });
            });
        };
        body.Controls.Add(MakeButtonRow(_sysNetAdapters, btnDhcp));
        var btnHealth = SysButton(Loc.Tr("Здоровье дисков и датчики"), false, WcIconKind.Diagnostics);
        btnHealth.Click += async (_, _) => await RunSysUi(async () =>
        {
            var h = await Task.Run(HardwareHealthService.Read);
            OnUi(() =>
            {
                _sysHealthStatus.Text = h.SmartDetail + " " + h.TemperatureDetail;
                SysLog(h.SmartDetail);
                SysLog(h.TemperatureCelsius is { } t ? Loc.Tr($"Температура: {t:F1} °C. {h.TemperatureDetail}") : h.TemperatureDetail);
                foreach (var d in h.Disks) SysLog("   " + d);
                foreach (var a in h.DiskActivity) SysLog(a);
            });
        });
        _sysHealthStatus.Text = Loc.Tr("Датчики читаются по возможности; при отсутствии данных показывается «н/д».");
        body.Controls.Add(_sysHealthStatus);
        body.Controls.Add(MakeButtonRow(_sysDohPresets, btnDohOn, btnDohOff));
        body.Controls.Add(MakeButtonRow(btnNetShow, btnNetReset, btnHealth));
        return card;
    }
}
