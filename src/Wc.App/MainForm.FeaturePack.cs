using Wc.Core;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

public sealed partial class MainForm
{
    private CancellationTokenSource? _diskScan;

    private Control BuildFeaturePackCard()
    {
        var card = MakeToolCard(
            Loc.Tr("Расширенные инструменты и диагностика"),
            Loc.Tr("Инвентарь расширений браузеров, безопасное сжатие SQLite закрытых браузеров, анализ типов и больших файлов, битые ярлыки, время загрузки, расширения Проводника, статус OneDrive, защита сети, бандл WinGet и шаблон autounattend.xml."));
        var body = (TableLayoutPanel)card.Controls[0];
        var status = SysLabel();
        body.Controls.Add(status);

        var btnExtensions = SysButton(Loc.Tr("Расширения браузеров"), false, WcIconKind.Search);
        var btnVacuum = SysButton(Loc.Tr("Сжать БД браузеров (VACUUM)"), false, WcIconKind.Clean);
        var btnDiskTypes = SysButton(Loc.Tr("Типы и топ-10 файлов…"), false, WcIconKind.Dashboard);
        var btnShortcuts = SysButton(Loc.Tr("Битые ярлыки…"), false, WcIconKind.Clean);
        var btnBoot = SysButton(Loc.Tr("Время загрузки (Event 100)"), false, WcIconKind.Diagnostics);
        var btnShellEx = SysButton(Loc.Tr("Расширения Проводника"), false, WcIconKind.Settings);
        var btnHardening = SysButton(Loc.Tr("Защита сети и Firewall"), false, WcIconKind.Guard);
        var btnOneDrive = SysButton(Loc.Tr("Статус OneDrive"), false, WcIconKind.Search);
        var btnBundle = SysButton(Loc.Tr("Экспорт всего каталога WinGet…"), false, WcIconKind.Apps);
        var btnUnattend = SysButton(Loc.Tr("Шаблон autounattend.xml…"), false, WcIconKind.Settings);
        var btnPicker = SysButton(Loc.Tr("Прицел окна (3 с)…"), false, WcIconKind.Search);

        btnExtensions.Click += async (_, _) => await RunSysUi(async () =>
        {
            var rows = await Task.Run(BrowserExtensionsService.ReadAll);
            OnUi(() =>
            {
                status.Text = Loc.Tr($"Найдено расширений браузеров: {rows.Count}.");
                SysLog(status.Text);
                foreach (var r in rows.Take(60))
                    SysLog($"  [{r.Browser}] {r.Name} v{r.Version} (perms: {r.PermissionCount}{(r.SideloadedOrUnpacked ? ", sideloaded" : "")})");
            });
        });

        btnVacuum.Click += async (_, _) => await RunToolAsync(btnVacuum, async () =>
        {
            var dbs = await Task.Run(BrowserDatabaseVacuumService.DiscoverDatabases);
            if (dbs.Count == 0) { OnUi(() => status.Text = Loc.Tr("Не найдено баз данных закрытых браузеров для сжатия.")); return; }
            if (!ConfirmHomeAction(Loc.Tr("Сжать перечисленные базы закрытых браузеров?") + Environment.NewLine
                + string.Join(Environment.NewLine, dbs.Select(d => d.DbPath)))) return;
            var results = await Task.Run(() => dbs.Select(d => BrowserDatabaseVacuumService.VacuumFile(d.DbPath, d.ProcessName)).ToArray());
            var ok = results.Count(r => r.Ok);
            var saved = results.Where(r => r.Ok).Sum(r => Math.Max(0, r.BytesBefore - r.BytesAfter));
            OnUi(() =>
            {
                status.Text = Loc.Tr($"БД браузеров: сжато {ok} из {results.Length}, сэкономлено {ByteSize.Format(saved)}.");
                SysLog(status.Text);
                foreach (var r in results.Where(x => !x.Ok))
                    SysLog($"  [SKIP] {Path.GetFileName(r.Path)}: {r.Detail}");
            });
        });

        btnDiskTypes.Click += async (_, _) => await RunSysUi(async () =>
        {
            if (_diskScan is not null) { _diskScan.Cancel(); return; }
            using var fbd = new FolderBrowserDialog { Description = Loc.Tr("Выберите папку для анализа файлов") };
            if (fbd.ShowDialog(this) != DialogResult.OK) return;
            var path = fbd.SelectedPath;
            using var cts = new CancellationTokenSource();
            _diskScan = cts;
            var label = btnDiskTypes.Text;
            btnDiskTypes.Text = Loc.Tr("Отменить анализ");
            DiskInsightResult res;
            try { res = await Task.Run(() => DiskInsightService.Scan(path, ct: cts.Token)); }
            catch (OperationCanceledException) { SysLog(Loc.Tr("Анализ отменён.")); return; }
            finally
            {
                _diskScan = null;
                if (!btnDiskTypes.IsDisposed) btnDiskTypes.Text = label;
            }
            OnUi(() =>
            {
                if (res.Truncated) SysLog(Loc.Tr("Достигнут лимит файлов. Сканирование неполное."));
                if (res.Unreadable > 0) SysLog(Loc.Tr($"Не удалось прочитать файлов или каталогов: {res.Unreadable}."));
                SysLog(Loc.Tr($"Категории файлов (всего {res.FilesVisited} файлов, {ByteSize.Format(res.TotalBytes)}):"));
                foreach (var c in res.Categories) SysLog($"  • {c.Category}: {c.Files} — {ByteSize.Format(c.Bytes)}");
                SysLog(Loc.Tr("Топ-10 самых больших файлов:"));
                foreach (var f in res.LargestFiles.Take(10)) SysLog($"  • {ByteSize.Format(f.Bytes)} — {f.Path}");
            });
        });

        btnShortcuts.Click += async (_, _) => await RunSysUi(async () =>
        {
            var found = await Task.Run(BrokenShortcutFinder.ScanDefaultLocations);
            OnUi(() =>
            {
                if (found.Count == 0) { status.Text = Loc.Tr("Битые ярлыки не найдены."); SysLog(status.Text); return; }
                status.Text = Loc.Tr($"Битых ярлыков: {found.Count}.");
                var candidates = found.Select(s => new PathChecklistItem(s.ShortcutPath, Path.GetFileName(s.ShortcutPath), 0, 1, s.Reason)).ToArray();
                using var dlg = new PathChecklistDialog(
                    Loc.Tr("Проверка битых ярлыков"),
                    Loc.Tr("Отметьте ярлыки для перемещения в Корзину Windows (по умолчанию ничего не выбрано)."),
                    candidates,
                    Loc.Tr("Удалить выбранные ярлыки в Корзину"));
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.SelectedPaths.Count == 0) return;
                var results = DuplicateCleaner.Recycle(dlg.SelectedPaths, Handle);
                var moved = results.Count(r => r.Outcome == DeleteOutcome.DeletedRecycled);
                var skipped = results.Count - moved;
                status.Text = Loc.Tr($"Удалено ярлыков в корзину: {moved}, не перемещено: {skipped}.");
                SysLog(status.Text);
            });
        });

        btnBoot.Click += async (_, _) => await RunSysUi(async () =>
        {
            var snap = await Task.Run(BootPerformanceService.Read);
            OnUi(() =>
            {
                if (snap.BootTimeMs is null) { status.Text = snap.Error ?? Loc.Tr("Журнал Diagnostics-Performance недоступен."); SysLog(status.Text); return; }
                static string Ms(int? ms) => ms is null ? Loc.Tr("н/д") : $"{ms} ms";
                status.Text = $"Boot={Ms(snap.BootTimeMs)}, MainPath={Ms(snap.MainPathBootTimeMs)}, PostBoot={Ms(snap.BootPostBootTimeMs)}";
                SysLog(status.Text);
                if (snap.Error is not null) SysLog(snap.Error);
                if (snap.SlowItems.Count > 0) SysLog(Loc.Tr("История разных загрузок: общее время по событиям, мс."));
                foreach (var s in snap.SlowItems) SysLog($"  • [ID {s.EventId}] {s.Name}: {s.DegradationTimeMs} ms");
            });
        });

        btnShellEx.Click += async (_, _) => await RunSysUi(async () =>
        {
            var (handlers, sendTo) = await Task.Run(() =>
                (ShellExtensionService.ReadContextMenuHandlers(), ShellExtensionService.ReadSendToItems()));
            OnUi(() =>
            {
                status.Text = Loc.Tr($"Обработчиков контекстного меню: {handlers.Count}; элементов «Отправить»: {sendTo.Count}.");
                SysLog(status.Text);
                foreach (var h in handlers.Take(30)) SysLog($"  [{h.Scope}] {h.Name} {(h.IsBlocked ? "(blocked)" : "")}");
            });
        });

        btnHardening.Click += async (_, _) => await RunSysUi(async () =>
        {
            var st = await Task.Run(OsHardeningProbe.Read);
            OnUi(() =>
            {
                string Fmt(bool? b) => b is null ? Loc.Tr("н/д") : (b.Value ? "true" : "false");
                SysLog($"Hardening: LLMNR off={Fmt(st.LlmnrDisabled)}, SMBv1 on={Fmt(st.Smb1Enabled)}, RDP off={Fmt(st.RdpDisabled)}, RA off={Fmt(st.RemoteAssistanceDisabled)}, FW(D/P/Pub)={Fmt(st.FirewallDomainEnabled)}/{Fmt(st.FirewallPrivateEnabled)}/{Fmt(st.FirewallPublicEnabled)}");
                if (!string.IsNullOrWhiteSpace(st.Note)) SysLog("  " + st.Note);
            });
        });

        btnOneDrive.Click += async (_, _) => await RunSysUi(async () =>
        {
            var st = await Task.Run(OneDriveStatusService.Read);
            OnUi(() =>
            {
                status.Text = st.Detail;
                SysLog($"OneDrive: installed={st.Installed}, running={st.Running}, roots={st.RegisteredSyncRoots}, cloudWarn={st.HasCloudItemsWarning}. {st.Detail}");
            });
        });

        btnBundle.Click += (_, _) =>
        {
            using var sfd = new SaveFileDialog { Filter = "WinGet bundle (*.json)|*.json", FileName = "optibox-winget-bundle.json" };
            if (sfd.ShowDialog(this) != DialogResult.OK) return;
            var ids = InstallCatalogStore.LoadEmbedded().Entries.Select(e => e.WingetId);
            var (ok, detail) = WingetBundleService.ExportToFile(sfd.FileName, ids);
            status.Text = detail;
            SysLog((ok ? "" : "[ОШИБКА] ") + detail);
        };

        btnUnattend.Click += (_, _) =>
        {
            using var sfd = new SaveFileDialog { Filter = "XML (*.xml)|*.xml", FileName = "autounattend.xml" };
            if (sfd.ShowDialog(this) != DialogResult.OK) return;
            var full = MessageBox.Show(this,
                Loc.Tr("Да — локаль, параметры OOBE, BypassNRO, политики телеметрии и облачного содержимого. Нет — только локаль."),
                AppInfo.Name, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (full == DialogResult.Cancel) return;
            var locale = Loc.Code(Loc.Language) == "en" ? "en-US" : "ru-RU";
            var opts = new UnattendOptions(locale, locale,
                SkipOobePrivacyPrompts: full == DialogResult.Yes,
                DisableTelemetryPolicy: full == DialogResult.Yes,
                DisableCloudContent: full == DialogResult.Yes,
                BypassNro: full == DialogResult.Yes) { LocaleOnly = full == DialogResult.No };
            var (ok, detail) = UnattendGenerator.Export(sfd.FileName, opts);
            status.Text = detail;
            SysLog((ok ? "" : "[ОШИБКА] ") + detail);
        };

        btnPicker.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => status.Text = Loc.Tr("Определите окно: через 3 секунды наведите курсор на нужное окно и подождите."));
            await Task.Delay(3000);
            var pos = Cursor.Position;
            var info = WindowInspectorService.InspectAtScreenPoint(pos.X, pos.Y);
            OnUi(() =>
            {
                if (info is null) { status.Text = Loc.Tr("Не удалось определить окно под курсором."); return; }
                status.Text = Loc.Tr($"Окно под курсором: {info.ProcessName} (PID {info.Pid}), память {ByteSize.Format(info.PrivateBytes)}, подпись: {info.Signature}.");
                SysLog(status.Text + (string.IsNullOrEmpty(info.ImagePath) ? "" : " | " + info.ImagePath));
            });
        });

        body.Controls.Add(MakeButtonRow(btnExtensions, btnVacuum, btnDiskTypes, btnShortcuts));
        body.Controls.Add(MakeButtonRow(btnBoot, btnShellEx, btnHardening, btnOneDrive));
        body.Controls.Add(MakeButtonRow(btnBundle, btnUnattend, btnPicker));
        return card;
    }
}
