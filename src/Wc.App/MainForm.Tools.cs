using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Network;
using Wc.Core.Platform;

namespace Wc.App;

public sealed partial class MainForm
{
    private Panel? _pageTools;

    private Panel BuildToolsPage()
    {
        var (layout, page) = MakePage(Loc.Tr("СЕТЬ И УТИЛИТЫ"),
            Loc.Tr("Переключение DNS и правки файла hosts выполняются через брокер и сохраняются в «Журнале» для отката. Проверка пинга и блокировок файлов работает без прав администратора."));
        layout.RowStyles[3].Height = 0;

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = UiTheme.Bg };
        UiTheme.ApplyDarkScrollbars(scroll);
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg,
            Padding = new Padding(0, 4, 0, 8),
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        stack.Controls.Add(BuildDnsCard());
        stack.Controls.Add(BuildHostsCard());
        stack.Controls.Add(BuildLocksCard());
        stack.Controls.Add(BuildPortsCard());
        stack.Controls.Add(BuildDuplicatesCard());
        stack.Controls.Add(BuildUsbEjectCard());
        stack.Controls.Add(BuildWslCard());

        scroll.Controls.Add(stack);
        AddToTlp(layout, scroll, 1);
        return page;
    }

    private WcComboBox _dnsAdapterBox = null!;
    private WcComboBox _dnsPresetBox = null!;
    private Label _dnsCurrentLabel = null!;
    private Label _dnsPingResult = null!;
    private DnsAdapterInfo[] _dnsAdapters = [];

    private void RefreshToolsPage()
    {
        RefreshDnsAdapters();
        RefreshHostsList();
        _ = RefreshUsbDrivesSafelyAsync();
        _ = RefreshWslSafelyAsync();
    }

    private Control BuildDnsCard()
    {
        var card = MakeToolCard(Loc.Tr("Сеть и DNS"),
            Loc.Tr("Смена DNS записывается в журнал отката. При выборе «Автоматически (DHCP)» возвращаются адреса от роутера/провайдера."));
        var body = (TableLayoutPanel)card.Controls[0];

        _dnsAdapterBox = new WcComboBox { Width = 320, AccessibleName = Loc.Tr("Сетевой адаптер") };
        _dnsPresetBox = new WcComboBox { Width = 240, AccessibleName = Loc.Tr("Профиль DNS") };
        foreach (var p in DnsService.Presets)
            _dnsPresetBox.Items.Add(Loc.Tr(p.Title));
        _dnsPresetBox.SelectedIndex = 0;

        _dnsCurrentLabel = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 4) });
        _dnsAdapterBox.SelectedIndexChanged += (_, _) => UpdateSelectedAdapterLabel();

        var btnRefreshNic = MakeAction(Loc.Tr("Обновить адаптеры"), accent: false, WcIconKind.Refresh);
        btnRefreshNic.Click += (_, _) => RefreshDnsAdapters();

        var btnApplyDns = MakeAction(Loc.Tr("Применить DNS (UAC)"), accent: true, WcIconKind.NetworkDns);
        btnApplyDns.Click += (_, _) => ApplyDnsPreset();

        var btnFlush = MakeAction(Loc.Tr("Сбросить кэш DNS (UAC)"), accent: false);
        btnFlush.Click += (_, _) => ConfirmThenRun(Loc.Tr("Очистить системный кэш DNS (ipconfig /flushdns)?"), () =>
        {
            var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.FlushDns, "{}"));
            var dto = res.HasResultReceipt ? BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson) : null;
            OnUi(() => _dnsCurrentLabel.Text = dto?.Detail ?? res.Error ?? Loc.Tr("Сбой сброса DNS."));
        });

        body.Controls.Add(MakeButtonRow(_dnsAdapterBox, _dnsPresetBox, btnRefreshNic, btnApplyDns, btnFlush));
        body.Controls.Add(_dnsCurrentLabel);

        var pingHostBox = new TextBox
        {
            Width = 220, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Font = UiTheme.Body,
            BorderStyle = BorderStyle.FixedSingle, Text = "1.1.1.1", AccessibleName = Loc.Tr("Адрес для пинга"),
            Margin = new Padding(2, 6, 8, 4),
        };
        var btnPing = MakeAction(Loc.Tr("Проверить пинг"), accent: false, WcIconKind.Search);
        _dnsPingResult = UiTheme.StyleMuted(new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(8, 9, 0, 4) }, 0, 0);
        btnPing.Click += async (_, _) =>
        {
            btnPing.Enabled = false;
            _dnsPingResult.Text = Loc.Tr("Проверяем отклик…");
            try
            {
                var outcome = await DnsService.PingHostAsync(pingHostBox.Text);
                if (!IsDisposed && !Disposing)
                {
                    _dnsPingResult.Text = outcome.Ok
                        ? Loc.Tr($"{outcome.Host} ({outcome.ResolvedIp}): ответ за {outcome.RoundtripMs} мс")
                        : Loc.Tr($"{outcome.Host}: нет ответа ({outcome.Status})");
                    _dnsPingResult.ForeColor = outcome.Ok ? UiTheme.Success : UiTheme.Warning;
                }
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing)
                {
                    _dnsPingResult.Text = ex.Message;
                    _dnsPingResult.ForeColor = UiTheme.Warning;
                }
            }
            finally { if (!IsDisposed && !Disposing) btnPing.Enabled = true; }
        };
        body.Controls.Add(MakeButtonRow(pingHostBox, btnPing, _dnsPingResult));

        card.ClientSizeChanged += (_, _) => _dnsCurrentLabel.MaximumSize = _dnsPingResult.MaximumSize =
            new Size(Math.Max(200, card.ClientSize.Width - card.Padding.Horizontal - 20), 0);
        return card;
    }

    private int _dnsRefreshSeq;
    private int _hostsRefreshSeq;

    private void RefreshDnsAdapters()
    {
        if (_dnsAdapterBox is null || IsDisposed || Disposing) return;
        var seq = Interlocked.Increment(ref _dnsRefreshSeq);
        _dnsCurrentLabel.Text = Loc.Tr("Обновляем сетевые адаптеры…");
        _ = Task.Run(() => DnsService.ListAdapters().ToArray()).ContinueWith(t =>
        {
            if (IsDisposed || Disposing || seq != Volatile.Read(ref _dnsRefreshSeq)) return;
            if (t.IsFaulted)
            {
                _dnsCurrentLabel.Text = Loc.Tr("Не удалось прочитать сетевые адаптеры.");
                return;
            }
            _dnsAdapters = t.Result;
            _dnsAdapterBox.Items.Clear();
            foreach (var a in _dnsAdapters)
                _dnsAdapterBox.Items.Add($"{a.Name} ({a.Description})");
            if (_dnsAdapters.Length > 0) _dnsAdapterBox.SelectedIndex = 0;
            else _dnsCurrentLabel.Text = Loc.Tr("Активные сетевые адаптеры не найдены.");
            UpdateSelectedAdapterLabel();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void UpdateSelectedAdapterLabel()
    {
        if ((uint)_dnsAdapterBox.SelectedIndex >= (uint)_dnsAdapters.Length) return;
        var a = _dnsAdapters[_dnsAdapterBox.SelectedIndex];
        var v4 = a.ConfiguredV4.Length > 0 ? string.Join(", ", a.ConfiguredV4) : Loc.Tr("DHCP (авто)");
        var v6 = a.ConfiguredV6.Length > 0 ? string.Join(", ", a.ConfiguredV6) : Loc.Tr("DHCP (авто)");
        var live = a.LiveDns.Length > 0 ? string.Join(", ", a.LiveDns) : "—";
        _dnsCurrentLabel.Text = Loc.Tr($"Задано: IPv4 [{v4}] · IPv6 [{v6}] · Активно сейчас: {live}");
    }

    private void ApplyDnsPreset()
    {
        if ((uint)_dnsAdapterBox.SelectedIndex >= (uint)_dnsAdapters.Length) return;
        if ((uint)_dnsPresetBox.SelectedIndex >= (uint)DnsService.Presets.Count) return;
        var adapter = _dnsAdapters[_dnsAdapterBox.SelectedIndex];
        var preset = DnsService.Presets[_dnsPresetBox.SelectedIndex];
        ConfirmThenRun(
            Loc.Tr($"Применить профиль DNS «{Loc.Tr(preset.Title)}» к адаптеру «{adapter.Name}»?")
            + Environment.NewLine + Environment.NewLine
            + Loc.Tr("Прежние настройки DNS сохранятся в «Журнале» — изменение можно откатить."),
            () =>
            {
                var payload = JsonSerializer.Serialize(new BrokerJobs.SetDnsPayload(adapter.InterfaceId, preset.Id));
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetDns, payload));
                var dto = res.HasResultReceipt ? BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson) : null;
                OnUi(() =>
                {
                    RefreshDnsAdapters();
                    _dnsCurrentLabel.Text = dto?.Detail ?? res.Error ?? Loc.Tr("Не удалось изменить DNS.");
                    RefreshJournalListAsync();
                });
            });
    }

    private DataGridView _hostsGrid = null!;
    private HostsEntry[] _hostsEntries = [];
    private Label _hostsStatus = null!;

    private Control BuildHostsCard()
    {
        var card = MakeToolCard(Loc.Tr("Редактор файла hosts"),
            Loc.Tr("Блокировка доменов (0.0.0.0) или добавление записей в C:\\Windows\\System32\\drivers\\etc\\hosts с атомарной записью и откатом в журнале."));
        var body = (TableLayoutPanel)card.Controls[0];

        var ipBox = new TextBox
        {
            Width = 140, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Font = UiTheme.Body,
            BorderStyle = BorderStyle.FixedSingle, Text = "0.0.0.0", AccessibleName = Loc.Tr("IP-адрес"),
            Margin = new Padding(2, 6, 8, 4),
        };
        var hostBox = new TextBox
        {
            Width = 240, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Font = UiTheme.Body,
            BorderStyle = BorderStyle.FixedSingle, PlaceholderText = "example.com", AccessibleName = Loc.Tr("Имя домена"),
            Margin = new Padding(0, 6, 8, 4),
        };
        var btnAdd = MakeAction(Loc.Tr("Добавить запись (UAC)"), accent: true, WcIconKind.Check);
        var btnRemove = MakeAction(Loc.Tr("Удалить выбранную (UAC)"), accent: false, WcIconKind.RecycleBin);
        var btnReset = MakeAction(Loc.Tr("Сбросить hosts (UAC)"), accent: false, WcIconKind.Restore);
        var btnReload = MakeAction(Loc.Tr("Обновить"), accent: false, WcIconKind.Refresh);

        _hostsStatus = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 4) });
        _hostsGrid = new DataGridView
        {
            Height = 190,
            Dock = DockStyle.Top,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            ReadOnly = true, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false, BorderStyle = BorderStyle.FixedSingle,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            EnableHeadersVisualStyles = false, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            Font = UiTheme.Body, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, VirtualMode = true,
            AccessibleName = Loc.Tr("Записи файла hosts"),
        };
        _hostsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "#", Width = 54, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, ReadOnly = true });
        _hostsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("IP-адрес"), FillWeight = 28, MinimumWidth = 110, ReadOnly = true });
        _hostsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Домен"), FillWeight = 44, MinimumWidth = 160, ReadOnly = true });
        _hostsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Комментарий"), FillWeight = 28, MinimumWidth = 100, ReadOnly = true });
        StyleSimpleGrid(_hostsGrid);
        _hostsGrid.CellValueNeeded += (_, e) =>
        {
            if ((uint)e.RowIndex >= (uint)_hostsEntries.Length) return;
            var row = _hostsEntries[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => row.LineNumber.ToString(),
                1 => row.Ip,
                2 => row.Hostname,
                3 => row.Comment,
                _ => "",
            };
        };

        btnReload.Click += (_, _) => RefreshHostsList();
        btnAdd.Click += (_, _) =>
        {
            var ip = ipBox.Text.Trim();
            var host = hostBox.Text.Trim();
            if (!HostsService.IsValidIp(ip)) { _hostsStatus.Text = Loc.Tr("Укажите корректный IPv4 или IPv6 адрес."); return; }
            if (!HostsService.IsValidHostname(host)) { _hostsStatus.Text = Loc.Tr("Укажите корректное имя домена (например, ads.example.com)."); return; }
            RunHostsEdit(
                Loc.Tr($"Добавить запись в hosts: {ip} -> {host}? Предыдущее содержимое сохранится в журнале."),
                new BrokerJobs.EditHostsPayload(nameof(HostsActionKind.Add), ip, host),
                () => hostBox.Clear());
        };
        btnRemove.Click += (_, _) =>
        {
            var idx = _hostsGrid.CurrentCell?.RowIndex ?? -1;
            if ((uint)idx >= (uint)_hostsEntries.Length) { _hostsStatus.Text = Loc.Tr("Выберите строку в таблице hosts."); return; }
            var row = _hostsEntries[idx];
            RunHostsEdit(
                Loc.Tr($"Удалить строку {row.LineNumber} ({row.Ip} {row.Hostname}) из файла hosts?"),
                new BrokerJobs.EditHostsPayload(nameof(HostsActionKind.RemoveLine), LineNumber: row.LineNumber));
        };
        btnReset.Click += (_, _) => RunHostsEdit(
            Loc.Tr("Сбросить файл hosts к стандартному виду Windows? Старая версия сохранится в «Журнале»."),
            new BrokerJobs.EditHostsPayload(nameof(HostsActionKind.RestoreDefault)));

        body.Controls.Add(MakeButtonRow(ipBox, hostBox, btnAdd, btnRemove, btnReset, btnReload));
        body.Controls.Add(_hostsStatus);
        body.Controls.Add(_hostsGrid);
        card.ClientSizeChanged += (_, _) => _hostsStatus.MaximumSize =
            new Size(Math.Max(200, card.ClientSize.Width - card.Padding.Horizontal - 20), 0);
        return card;
    }

    private void RefreshHostsList()
    {
        if (_hostsGrid is null || IsDisposed || Disposing) return;
        var seq = Interlocked.Increment(ref _hostsRefreshSeq);
        _ = Task.Run(() => HostsService.Read()).ContinueWith(t =>
        {
            if (IsDisposed || Disposing || seq != Volatile.Read(ref _hostsRefreshSeq)) return;
            if (t.IsFaulted)
            {
                _hostsStatus.Text = Loc.Tr($"Ошибка чтения hosts: {t.Exception?.GetBaseException().Message}");
                return;
            }
            var (_, entries, error) = t.Result;
            _hostsEntries = entries.ToArray();
            _hostsGrid.RowCount = _hostsEntries.Length;
            _hostsGrid.Invalidate();
            _hostsStatus.Text = error is not null
                ? Loc.Tr($"Ошибка чтения hosts: {error}")
                : Loc.Tr($"Активных записей в hosts: {_hostsEntries.Length}");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void RunHostsEdit(string question, BrokerJobs.EditHostsPayload payload, Action? onSuccessUi = null)
    {
        ConfirmThenRun(question, () =>
        {
            var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.EditHosts, JsonSerializer.Serialize(payload)));
            var dto = res.HasResultReceipt ? BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson) : null;
            OnUi(() =>
            {
                if (dto?.Ok == true) onSuccessUi?.Invoke();
                RefreshHostsList();
                _hostsStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("Не удалось изменить hosts.");
                RefreshJournalListAsync();
            });
        });
    }

    private DataGridView _locksGrid = null!;
    private FileLockProcess[] _lockedProcesses = [];
    private Label _locksStatus = null!;

    private Control BuildLocksCard()
    {
        var card = MakeToolCard(Loc.Tr("Кто держит файл? (Restart Manager)"),
            Loc.Tr("Показывает процессы Windows, которые прямо сейчас удерживают выбранный файл или папку и мешают удалению."));
        var body = (TableLayoutPanel)card.Controls[0];

        var pathBox = new TextBox
        {
            Width = 340, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Font = UiTheme.Body,
            BorderStyle = BorderStyle.FixedSingle, PlaceholderText = Loc.Tr(@"C:\путь\к\файлу_или_папке"),
            AccessibleName = Loc.Tr("Путь к файлу или папке"), Margin = new Padding(2, 6, 8, 4),
        };
        var btnBrowseFile = MakeAction(Loc.Tr("Файл…"), accent: false);
        var btnBrowseFolder = MakeAction(Loc.Tr("Папка…"), accent: false);
        var btnInspect = MakeAction(Loc.Tr("Найти процессы"), accent: true, WcIconKind.Search);
        var btnKill = MakeAction(Loc.Tr("Завершить процесс"), accent: false, WcIconKind.Warning);
        btnKill.Enabled = false;

        _locksStatus = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 4) });
        _locksGrid = new DataGridView
        {
            Height = 170,
            Dock = DockStyle.Top,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            ReadOnly = true, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false, BorderStyle = BorderStyle.FixedSingle,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            EnableHeadersVisualStyles = false, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            Font = UiTheme.Body, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, VirtualMode = true,
            AccessibleName = Loc.Tr("Процессы, удерживающие ресурс"),
        };
        _locksGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "PID", Width = 72, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, ReadOnly = true });
        _locksGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Процесс"), FillWeight = 28, MinimumWidth = 120, ReadOnly = true });
        _locksGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Приложение / служба"), FillWeight = 48, MinimumWidth = 160, ReadOnly = true });
        _locksGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Действие"), FillWeight = 24, MinimumWidth = 110, ReadOnly = true });
        StyleSimpleGrid(_locksGrid);
        _locksGrid.CellValueNeeded += (_, e) =>
        {
            if ((uint)e.RowIndex >= (uint)_lockedProcesses.Length) return;
            var p = _lockedProcesses[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => p.Pid.ToString(),
                1 => p.ProcessName.Length > 0 ? p.ProcessName : "—",
                2 => p.ServiceName.Length > 0 ? $"{p.AppName} ({p.ServiceName})" : (p.AppName.Length > 0 ? p.AppName : "—"),
                3 => p.CanTerminate ? Loc.Tr("Можно завершить") : Loc.Tr("Системный"),
                _ => "",
            };
        };
        var locksInspecting = false;
        void UpdateKillButton()
        {
            if (btnKill is null) return;
            var idx = _locksGrid.CurrentCell?.RowIndex ?? -1;
            btnKill.Enabled = !locksInspecting && (uint)idx < (uint)_lockedProcesses.Length && _lockedProcesses[idx].CanTerminate;
        }
        _locksGrid.SelectionChanged += (_, _) => UpdateKillButton();

        async Task<FileLockReport?> InspectLocksAsync(string target)
        {
            _locksStatus.Text = Loc.Tr("Проверяем блокировки…");
            try { return await Task.Run(() => FileLockInspector.Inspect(target)); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing) _locksStatus.Text = ex.Message;
                return null;
            }
        }

        void ApplyLockReport(FileLockReport report)
        {
            _lockedProcesses = report.Processes.ToArray();
            _locksGrid.RowCount = _lockedProcesses.Length;
            _locksGrid.Invalidate();
            UpdateKillButton();
            _locksStatus.Text = report.Error is not null
                ? report.Error
                : report.Processes.Count == 0
                    ? Loc.Tr($"Блокирующих процессов не найдено (проверено файлов: {report.InspectedFiles}).")
                    : Loc.Tr($"Найдено процессов: {report.Processes.Count} (проверено файлов: {report.InspectedFiles}).");
        }

        async Task RunInspectAsync(string target)
        {
            if (locksInspecting) return;
            locksInspecting = true;
            btnInspect.Enabled = false;
            btnKill.Enabled = false;
            try
            {
                var report = await InspectLocksAsync(target);
                if (report is not null && !IsDisposed && !Disposing) ApplyLockReport(report);
            }
            finally
            {
                locksInspecting = false;
                if (!IsDisposed && !Disposing)
                {
                    btnInspect.Enabled = true;
                    UpdateKillButton();
                }
            }
        }

        btnBrowseFile.Click += async (_, _) =>
        {
            using var dlg = new OpenFileDialog { DereferenceLinks = false, CheckFileExists = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) { pathBox.Text = dlg.FileName; await RunInspectAsync(dlg.FileName); }
        };
        btnBrowseFolder.Click += async (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { ShowNewFolderButton = false };
            if (dlg.ShowDialog(this) == DialogResult.OK) { pathBox.Text = dlg.SelectedPath; await RunInspectAsync(dlg.SelectedPath); }
        };
        btnInspect.Click += async (_, _) => await RunInspectAsync(pathBox.Text);
        btnKill.Click += async (_, _) =>
        {
            if (locksInspecting) return;
            var idx = _locksGrid.CurrentCell?.RowIndex ?? -1;
            if ((uint)idx >= (uint)_lockedProcesses.Length) return;
            var proc = _lockedProcesses[idx];
            if (!proc.CanTerminate) return;
            var label = string.IsNullOrWhiteSpace(proc.ProcessName) ? proc.AppName : proc.ProcessName;
            if (!ConfirmHomeAction(Loc.Tr($"Завершить процесс «{label}» (PID {proc.Pid})? Несохранённые данные в этой программе могут быть потеряны.")))
                return;
            locksInspecting = true;
            btnInspect.Enabled = false;
            btnKill.Enabled = false;
            try
            {
                var (_, detail) = await Task.Run(() => FileLockInspector.TerminateProcess(proc));
                var report = await InspectLocksAsync(pathBox.Text);
                if (!IsDisposed && !Disposing)
                {
                    if (report is not null) ApplyLockReport(report);
                    _locksStatus.Text = detail;
                }
            }
            finally
            {
                locksInspecting = false;
                if (!IsDisposed && !Disposing)
                {
                    btnInspect.Enabled = true;
                    UpdateKillButton();
                }
            }
        };

        body.Controls.Add(MakeButtonRow(pathBox, btnBrowseFile, btnBrowseFolder, btnInspect, btnKill));
        body.Controls.Add(_locksStatus);
        body.Controls.Add(_locksGrid);
        card.ClientSizeChanged += (_, _) => _locksStatus.MaximumSize =
            new Size(Math.Max(200, card.ClientSize.Width - card.Padding.Horizontal - 20), 0);
        return card;
    }

    private WcComboBox _usbDriveBox = null!;
    private DataGridView _usbLocksGrid = null!;
    private Label _usbStatus = null!;
    private Button _usbRefreshBtn = null!;
    private Button _usbScanBtn = null!;
    private Button _usbSafeEjectBtn = null!;
    private Button _usbForceEjectBtn = null!;
    private Button _usbKillLockBtn = null!;
    private RemovableDriveInfo[] _usbDrives = [];
    private DriveLockProcess[] _usbLockProcesses = [];
    private bool _usbBusy;

    private Control BuildUsbEjectCard()
    {
        var card = MakeToolCard(Loc.Tr("USB и внешние диски: извлечение"),
            Loc.Tr("Находит скрытые процессы, удерживающие флешку или внешний диск, и позволяет безопасно или принудительно отключить носитель со сбросом кэша на диск."));
        var body = (TableLayoutPanel)card.Controls[0];

        _usbDriveBox = new WcComboBox { Width = 340, AccessibleName = Loc.Tr("Съёмный или внешний диск") };
        _usbRefreshBtn = MakeAction(Loc.Tr("Обновить диски"), accent: false, WcIconKind.Refresh);
        _usbScanBtn = MakeAction(Loc.Tr("Найти скрытые задачи"), accent: false, WcIconKind.Search);
        _usbSafeEjectBtn = MakeAction(Loc.Tr("Безопасно извлечь"), accent: false, WcIconKind.Disk);
        _usbForceEjectBtn = MakeAction(Loc.Tr("Принудительно отключить (UAC)"), accent: true, WcIconKind.Warning);
        _usbKillLockBtn = MakeAction(Loc.Tr("Завершить задачу"), accent: false, WcIconKind.Warning);
        _usbKillLockBtn.Enabled = false;

        _usbStatus = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 4) });
        _usbStatus.Text = Loc.Tr("Нажмите «Обновить диски», чтобы увидеть подключённые флешки и внешние USB-диски.");

        _usbLocksGrid = new DataGridView
        {
            Height = 140,
            Dock = DockStyle.Top,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            ReadOnly = true, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false, BorderStyle = BorderStyle.FixedSingle,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            EnableHeadersVisualStyles = false, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            Font = UiTheme.Body, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, VirtualMode = true,
            AccessibleName = Loc.Tr("Скрытые задачи на внешнем диске"),
        };
        _usbLocksGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "PID", Width = 72, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, ReadOnly = true });
        _usbLocksGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Процесс"), FillWeight = 26, MinimumWidth = 120, ReadOnly = true });
        _usbLocksGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Открытый путь / ресурс"), FillWeight = 50, MinimumWidth = 180, ReadOnly = true });
        _usbLocksGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Действие"), FillWeight = 24, MinimumWidth = 110, ReadOnly = true });
        StyleSimpleGrid(_usbLocksGrid);

        _usbLocksGrid.CellValueNeeded += (_, e) =>
        {
            if ((uint)e.RowIndex >= (uint)_usbLockProcesses.Length) return;
            var p = _usbLockProcesses[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => p.Pid.ToString(),
                1 => p.ProcessName.Length > 0 ? p.ProcessName : "—",
                2 => p.Detail.Length > 0 ? p.Detail : "—",
                3 => p.CanTerminate ? Loc.Tr("Можно завершить") : Loc.Tr("Системный"),
                _ => "",
            };
        };
        _usbLocksGrid.SelectionChanged += (_, _) => UpdateUsbEjectButtons();
        _usbDriveBox.SelectedIndexChanged += (_, _) => UpdateUsbEjectButtons();

        async void RunUsbUi(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing)
                {
                    _usbStatus.Text = ex.Message;
                    _usbStatus.ForeColor = UiTheme.Warning;
                }
            }
        }
        _usbRefreshBtn.Click += (_, _) => RunUsbUi(() => RefreshUsbDrivesAsync());
        _usbScanBtn.Click += (_, _) => RunUsbUi(() => ScanSelectedUsbLocksAsync());
        _usbSafeEjectBtn.Click += (_, _) => RunUsbUi(() => SafeEjectSelectedUsbAsync());
        _usbForceEjectBtn.Click += (_, _) => ForceEjectSelectedUsb();
        _usbKillLockBtn.Click += (_, _) => RunUsbUi(() => KillSelectedUsbLockAsync());

        body.Controls.Add(MakeButtonRow(_usbDriveBox, _usbRefreshBtn, _usbScanBtn, _usbSafeEjectBtn, _usbForceEjectBtn, _usbKillLockBtn));
        body.Controls.Add(_usbStatus);
        body.Controls.Add(_usbLocksGrid);
        card.ClientSizeChanged += (_, _) => _usbStatus.MaximumSize =
            new Size(Math.Max(200, card.ClientSize.Width - card.Padding.Horizontal - 20), 0);
        UpdateUsbEjectButtons();
        return card;
    }

    private RemovableDriveInfo? SelectedUsbDrive() =>
        _usbDriveBox is not null && (uint)_usbDriveBox.SelectedIndex < (uint)_usbDrives.Length
            ? _usbDrives[_usbDriveBox.SelectedIndex]
            : null;

    private DriveLockProcess? SelectedUsbLock()
    {
        var idx = _usbLocksGrid?.CurrentCell?.RowIndex ?? -1;
        return (uint)idx < (uint)_usbLockProcesses.Length ? _usbLockProcesses[idx] : null;
    }

    private void UpdateUsbEjectButtons()
    {
        if (_usbRefreshBtn is null) return;
        var hasDrive = !_usbBusy && SelectedUsbDrive() is not null;
        var selectedLock = SelectedUsbLock();
        _usbRefreshBtn.Enabled = !_usbBusy;
        _usbScanBtn.Enabled = hasDrive;
        _usbSafeEjectBtn.Enabled = hasDrive;
        _usbForceEjectBtn.Enabled = hasDrive;
        _usbKillLockBtn.Enabled = !_usbBusy && selectedLock is { CanTerminate: true };
    }

    private void SetUsbLockRows(IReadOnlyList<DriveLockProcess> rows)
    {
        _usbLockProcesses = rows.ToArray();
        _usbLocksGrid.RowCount = _usbLockProcesses.Length;
        _usbLocksGrid.Invalidate();
        UpdateUsbEjectButtons();
    }

    private async Task RefreshUsbDrivesSafelyAsync(bool preserveStatus = false)
    {
        try { await RefreshUsbDrivesAsync(preserveStatus); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            if (!IsDisposed && !Disposing && _usbStatus is not null)
            {
                _usbStatus.ForeColor = UiTheme.Warning;
                _usbStatus.Text = ex.Message;
            }
        }
    }

    private async Task RefreshUsbDrivesAsync(bool preserveStatus = false)
    {
        if (_usbRefreshBtn is null || _usbBusy || IsDisposed) return;
        _usbBusy = true;
        var prevLetter = SelectedUsbDrive()?.Letter;
        UpdateUsbEjectButtons();
        if (!preserveStatus)
        {
            _usbStatus.ForeColor = UiTheme.Muted;
            _usbStatus.Text = Loc.Tr("Ищем съёмные и внешние USB-диски…");
        }
        IReadOnlyList<RemovableDriveInfo> list;
        try
        {
            list = await Task.Run(UsbDriveService.ListRemovableDrives);
        }
        finally
        {
            _usbBusy = false;
        }
        if (IsDisposed || Disposing) return;
        _usbDrives = list.ToArray();
        _usbDriveBox.Items.Clear();
        var restoreIndex = 0;
        for (var i = 0; i < _usbDrives.Length; i++)
        {
            var d = _usbDrives[i];
            if (prevLetter is not null && d.Letter.Equals(prevLetter, StringComparison.OrdinalIgnoreCase))
                restoreIndex = i;
            var name = !string.IsNullOrWhiteSpace(d.ModelName)
                ? d.ModelName
                : (!string.IsNullOrWhiteSpace(d.Label) ? d.Label : Loc.Tr("Съёмный диск"));
            var size = d.TotalBytes > 0 ? ByteSize.Format(d.TotalBytes) : Loc.Tr("размер н/д");
            var labelSuffix = !string.IsNullOrWhiteSpace(d.Label) ? $" «{d.Label}»" : "";
            var multiSuffix = d.CompanionVolumes.Contains(',') ? Loc.Tr($" · разделы: {d.CompanionVolumes}") : "";
            _usbDriveBox.Items.Add($"{d.Letter}{labelSuffix} — {name} ({size}{multiSuffix})");
        }
        if (_usbDrives.Length > 0)
        {
            _usbDriveBox.SelectedIndex = restoreIndex;
            if (!preserveStatus)
            {
                _usbStatus.ForeColor = UiTheme.Muted;
                _usbStatus.Text = Loc.Tr($"Найдено съёмных/USB-дисков: {_usbDrives.Length}. Выберите накопитель и действие.");
            }
        }
        else
        {
            SetUsbLockRows([]);
            if (!preserveStatus)
            {
                _usbStatus.ForeColor = UiTheme.Muted;
                _usbStatus.Text = Loc.Tr("Съёмные и внешние USB-диски не обнаружены.");
            }
        }
        UpdateUsbEjectButtons();
    }

    private async Task ScanSelectedUsbLocksAsync()
    {
        var drive = SelectedUsbDrive();
        if (drive is null || _usbBusy || IsDisposed) return;
        _usbBusy = true;
        UpdateUsbEjectButtons();
        _usbStatus.ForeColor = UiTheme.Muted;
        _usbStatus.Text = Loc.Tr($"Проверяем скрытые дескрипторы процессов на диске {drive.Letter}…");
        IReadOnlyList<DriveLockProcess> locks;
        try
        {
            locks = await Task.Run(() => UsbDriveService.InspectDriveLocks(drive.Letter));
        }
        finally
        {
            _usbBusy = false;
        }
        if (IsDisposed || Disposing) return;
        SetUsbLockRows(locks);
        _usbStatus.ForeColor = locks.Count == 0 ? UiTheme.Success : UiTheme.Warning;
        _usbStatus.Text = locks.Count == 0
            ? Loc.Tr($"Открытых дескрипторов на диске {drive.Letter} не найдено (или блокировку держат защищённые системные службы).")
            : Loc.Tr($"На диске {drive.Letter} обнаружено процессов с открытыми дескрипторами: {locks.Count}.");
    }

    private async Task KillSelectedUsbLockAsync()
    {
        var drive = SelectedUsbDrive();
        var proc = SelectedUsbLock();
        if (drive is null || proc is null || !proc.CanTerminate || _usbBusy) return;
        var name = string.IsNullOrWhiteSpace(proc.ProcessName) ? $"PID {proc.Pid}" : proc.ProcessName;
        if (!ConfirmHomeAction(Loc.Tr($"Завершить процесс «{name}» (PID {proc.Pid}), удерживающий {drive.Letter}? Несохранённые данные в этой программе могут быть потеряны.")))
            return;
        _usbBusy = true;
        UpdateUsbEjectButtons();
        try
        {
            var (_, detail) = await Task.Run(() => UsbDriveService.TerminateLockingProcess(proc));
            var refreshed = await Task.Run(() => UsbDriveService.InspectDriveLocks(drive.Letter));
            if (!IsDisposed && !Disposing)
            {
                SetUsbLockRows(refreshed);
                _usbStatus.ForeColor = UiTheme.Muted;
                _usbStatus.Text = detail;
            }
        }
        finally
        {
            _usbBusy = false;
            if (!IsDisposed) UpdateUsbEjectButtons();
        }
    }

    private UsbDeviceIdentity CaptureUsbIdentity(RemovableDriveInfo drive)
    {
        var diskVolumes = _usbDrives
            .Where(d => d.PhysicalDiskNumber >= 0 && d.PhysicalDiskNumber == drive.PhysicalDiskNumber)
            .ToArray();
        if (diskVolumes.Length == 0)
            diskVolumes = [drive];
        return new UsbDeviceIdentity(
            drive.PhysicalDiskNumber,
            drive.DeviceInstanceId,
            drive.SerialNumber,
            drive.ModelName,
            diskVolumes.Select(d => d.Letter).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            diskVolumes.Select(d => d.VolumeGuid).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private async Task SafeEjectSelectedUsbAsync()
    {
        var drive = SelectedUsbDrive();
        if (drive is null || _usbBusy || IsDisposed) return;
        var identity = CaptureUsbIdentity(drive);
        _usbBusy = true;
        UpdateUsbEjectButtons();
        _usbStatus.ForeColor = UiTheme.Muted;
        _usbStatus.Text = Loc.Tr($"Пробуем безопасно извлечь {drive.Letter}…");
        DriveEjectOutcome outcome;
        try
        {
            outcome = await Task.Run(() => UsbDriveService.SafeEjectDrive(drive.Letter, identity));
        }
        finally
        {
            _usbBusy = false;
        }
        if (IsDisposed || Disposing) return;
        SetUsbLockRows(outcome.BlockingProcesses);
        if (outcome.Ok)
            await RefreshUsbDrivesAsync(preserveStatus: true);
        if (IsDisposed || Disposing) return;
        _usbStatus.ForeColor = outcome.Ok ? UiTheme.Success : UiTheme.Warning;
        _usbStatus.Text = outcome.Detail;
        UpdateUsbEjectButtons();
    }

    private void ForceEjectSelectedUsb()
    {
        var drive = SelectedUsbDrive();
        if (drive is null || _usbBusy) return;
        var identity = CaptureUsbIdentity(drive);
        var driveTitle = !string.IsNullOrWhiteSpace(drive.ModelName)
            ? drive.ModelName
            : (!string.IsNullOrWhiteSpace(drive.Label) ? drive.Label : Loc.Tr("съёмный носитель"));
        ConfirmThenRun(
            Loc.Tr($"Принудительно отключить внешний диск {drive.CompanionVolumes} ({driveTitle})?")
            + Environment.NewLine + Environment.NewLine
            + Loc.Tr("OptiBox сбросит все буферы на носитель, принудительно размонтирует том(а) и запросит отключение USB-устройства. Открытые в фоне файлы на этом диске будут закрыты."),
            () =>
            {
                var expected = new BrokerJobs.ForceEjectExpectedIdentity(
                    identity.PhysicalDiskNumber,
                    identity.DeviceInstanceId,
                    identity.SerialNumber,
                    identity.ModelName,
                    identity.ExpectedVolumes,
                    identity.ExpectedVolumeGuids);
                var payload = JsonSerializer.Serialize(new BrokerJobs.ForceEjectPayload(drive.Letter, expected));
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ForceEjectDrive, payload));
                var dto = res.HasResultReceipt ? BrokerResponse.Parse<BrokerJobs.ForceEjectResultDto>(res.ResultJson) : null;
                OnUi(() =>
                {
                    if (dto is not null)
                    {
                        var locks = dto.BlockingProcesses
                            .Select(x => new DriveLockProcess(x.Pid, x.StartTimeUtc, x.ProcessName, x.Detail, x.CanTerminate))
                            .ToArray();
                        SetUsbLockRows(locks);
                        _usbStatus.ForeColor = dto.Ok ? UiTheme.Success : (dto.PartialDismount ? UiTheme.Danger : UiTheme.Warning);
                        _usbStatus.Text = dto.Detail;
                        // Refresh drives only when Windows PnP confirmed detachment; probing dismounted-but-attached volumes could re-mount them.
                        if (dto.Ok && dto.DeviceEjected)
                            _ = RefreshUsbDrivesSafelyAsync(preserveStatus: true);
                    }
                    else
                    {
                        _usbStatus.ForeColor = UiTheme.Warning;
                        _usbStatus.Text = res.Error ?? Loc.Tr("Не удалось выполнить принудительное отключение.");
                    }
                    UpdateUsbEjectButtons();
                });
            });
    }

    private DataGridView _wslGrid = null!;
    private WslDistroInfo[] _wslDistros = [];
    private Label _wslStatus = null!;
    private Button _wslRefreshBtn = null!;
    private Button _wslDefaultBtn = null!;
    private Button _wslMoveBtn = null!;
    private Button _wslExportBtn = null!;
    private Button _wslCancelBtn = null!;
    private Button _wslShutdownBtn = null!;
    private Button _wslUpdateBtn = null!;
    private CancellationTokenSource? _wslOperation;
    private bool _wslBusy;

    private Control BuildWslCard()
    {
        var card = MakeToolCard(Loc.Tr("Служба и дистрибутивы WSL2"),
            Loc.Tr("Просмотр размера виртуальных дисков (ext4.vhdx), остановка WSL, экспорт резервных копий и перенос дистрибутива с диска C: на другой локальный диск."));
        var body = (TableLayoutPanel)card.Controls[0];

        _wslRefreshBtn = MakeAction(Loc.Tr("Обновить WSL"), accent: false, WcIconKind.Refresh);
        _wslDefaultBtn = MakeAction(Loc.Tr("Сделать по умолчанию"), accent: false, WcIconKind.Check);
        _wslMoveBtn = MakeAction(Loc.Tr("Перенести…"), accent: true, WcIconKind.Disk);
        _wslExportBtn = MakeAction(Loc.Tr("Экспорт (.tar)…"), accent: false);
        _wslCancelBtn = MakeAction(Loc.Tr("Отменить экспорт"), accent: false, WcIconKind.Warning);
        _wslCancelBtn.Visible = false;
        _wslCancelBtn.Enabled = false;
        _wslShutdownBtn = MakeAction(Loc.Tr("Остановить WSL"), accent: false, WcIconKind.Warning);
        _wslUpdateBtn = MakeAction(Loc.Tr("Обновить ядро WSL (UAC)"), accent: false, WcIconKind.Maintenance);

        _wslStatus = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 4) });
        _wslStatus.Text = Loc.Tr("Нажмите «Обновить WSL», чтобы загрузить список дистрибутивов.");
        _wslGrid = new DataGridView
        {
            Height = 180,
            Dock = DockStyle.Top,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            ReadOnly = true, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false, BorderStyle = BorderStyle.FixedSingle,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            EnableHeadersVisualStyles = false, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            Font = UiTheme.Body, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, VirtualMode = true,
            AccessibleName = Loc.Tr("Дистрибутивы WSL2"),
        };
        _wslGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Осн."), Width = 54, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, ReadOnly = true });
        _wslGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Дистрибутив"), FillWeight = 24, MinimumWidth = 120, ReadOnly = true });
        _wslGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Состояние"), FillWeight = 16, MinimumWidth = 90, ReadOnly = true });
        _wslGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Версия"), Width = 72, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, ReadOnly = true });
        _wslGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Размер VHDX"), FillWeight = 16, MinimumWidth = 96, ReadOnly = true });
        _wslGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Loc.Tr("Расположение"), FillWeight = 44, MinimumWidth = 160, ReadOnly = true });
        StyleSimpleGrid(_wslGrid);
        _wslGrid.CellValueNeeded += (_, e) =>
        {
            if ((uint)e.RowIndex >= (uint)_wslDistros.Length) return;
            var d = _wslDistros[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => d.IsDefault ? "★" : "—",
                1 => d.Name,
                2 => d.State,
                3 => $"WSL {d.Version}",
                4 => d.DiskBytes is { } b ? ByteSize.Format(b) : "—",
                5 => d.BasePath.Length > 0 ? d.BasePath : "—",
                _ => "",
            };
        };
        _wslGrid.SelectionChanged += (_, _) => UpdateWslButtons();

        async void RunWslUi(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing)
                {
                    _wslStatus.Text = ex.Message;
                    _wslStatus.ForeColor = UiTheme.Warning;
                }
            }
        }
        _wslRefreshBtn.Click += (_, _) => RunWslUi(RefreshWslAsync);
        _wslDefaultBtn.Click += (_, _) => RunWslUi(async () =>
        {
            var distro = SelectedWslDistro();
            if (distro is null) return;
            await RunWslTaskAsync(Loc.Tr($"Назначаем «{distro.Name}» основным дистрибутивом…"),
                () => WslService.SetDefault(distro.Name));
        });
        _wslMoveBtn.Click += (_, _) => RunWslUi(async () =>
        {
            var distro = SelectedWslDistro();
            if (distro is null) return;
            using var dlg = new FolderBrowserDialog
            {
                Description = Loc.Tr($"Выберите пустую локальную папку для переноса «{distro.Name}»"),
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            if (!WslService.IsSafeLocalTargetDirectory(dlg.SelectedPath, out var reason))
            {
                _wslStatus.Text = reason;
                _wslStatus.ForeColor = UiTheme.Warning;
                return;
            }
            if (!ConfirmHomeAction(
                Loc.Tr($"Остановить «{distro.Name}» и перенести его виртуальный диск в:\n{dlg.SelectedPath}?\n\nВо время переноса запущенные WSL-процессы будут остановлены.")))
                return;
            await RunWslTaskAsync(Loc.Tr($"Переносим «{distro.Name}» в {dlg.SelectedPath} (это может занять несколько минут)…"),
                () => WslService.Move(distro.Name, dlg.SelectedPath));
        });
        _wslExportBtn.Click += (_, _) => RunWslUi(async () =>
        {
            var distro = SelectedWslDistro();
            if (distro is null) return;
            using var dlg = new SaveFileDialog
            {
                Filter = "TAR archive (*.tar)|*.tar",
                FileName = $"{distro.Name}-{DateTime.Now:yyyyMMdd}.tar",
                OverwritePrompt = true,
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            if (!WslService.IsSafeExportArchivePath(dlg.FileName, out var reason))
            {
                _wslStatus.Text = reason;
                _wslStatus.ForeColor = UiTheme.Warning;
                return;
            }
            if (!ConfirmHomeAction(
                Loc.Tr($"Экспортировать дистрибутив «{distro.Name}» в архив:\n{dlg.FileName}?")))
                return;
            await RunWslTaskAsync(Loc.Tr($"Экспортируем «{distro.Name}» в .tar…"),
                ct => WslService.Export(distro.Name, dlg.FileName, ct), cancellable: true);
        });
        _wslCancelBtn.Click += (_, _) => CancelWslExport();
        _wslShutdownBtn.Click += (_, _) => RunWslUi(async () =>
        {
            if (!ConfirmHomeAction(Loc.Tr("Остановить все дистрибутивы и виртуальную машину WSL2 (wsl --shutdown)? Несохранённые процессы в Linux будут закрыты.")))
                return;
            await RunWslTaskAsync(Loc.Tr("Останавливаем WSL2…"), WslService.Shutdown);
        });
        _wslUpdateBtn.Click += (_, _) => ConfirmThenRun(
            Loc.Tr("Обновить компоненты и ядро WSL через Windows (wsl --update)?"),
            () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.WslUpdate, "{}"));
                var dto = res.HasResultReceipt ? BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson) : null;
                OnUi(() =>
                {
                    _wslStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("Не удалось обновить WSL.");
                    _wslStatus.ForeColor = dto?.Ok == true ? UiTheme.Success : UiTheme.Warning;
                    _ = RefreshWslSafelyAsync();
                });
            });

        body.Controls.Add(MakeButtonRow(_wslRefreshBtn, _wslDefaultBtn, _wslMoveBtn, _wslExportBtn, _wslCancelBtn, _wslShutdownBtn, _wslUpdateBtn));
        body.Controls.Add(_wslStatus);
        body.Controls.Add(_wslGrid);
        card.ClientSizeChanged += (_, _) => _wslStatus.MaximumSize =
            new Size(Math.Max(200, card.ClientSize.Width - card.Padding.Horizontal - 20), 0);
        UpdateWslButtons();
        return card;
    }

    private WslDistroInfo? SelectedWslDistro()
    {
        var idx = _wslGrid?.CurrentCell?.RowIndex ?? -1;
        return (uint)idx < (uint)_wslDistros.Length ? _wslDistros[idx] : null;
    }

    private void UpdateWslButtons()
    {
        if (_wslRefreshBtn is null || IsDisposed || Disposing) return;
        var hasSelection = SelectedWslDistro() is not null;
        var hasAny = _wslDistros.Length > 0;
        var idle = !_wslBusy;
        _wslRefreshBtn.Enabled = idle;
        _wslUpdateBtn.Enabled = idle;
        _wslShutdownBtn.Enabled = idle && hasAny;
        _wslDefaultBtn.Enabled = idle && hasSelection;
        _wslMoveBtn.Enabled = idle && hasSelection;
        _wslExportBtn.Enabled = idle && hasSelection;
        _wslCancelBtn.Visible = _wslOperation is not null;
        _wslCancelBtn.Enabled = _wslOperation is { IsCancellationRequested: false };
    }

    private void CancelWslExport()
    {
        if (_wslOperation is null || _wslOperation.IsCancellationRequested) return;
        _wslOperation.Cancel();
        _wslCancelBtn.Enabled = false;
        _wslStatus.ForeColor = UiTheme.Warning;
        _wslStatus.Text = Loc.Tr("Отменяем экспорт WSL…");
    }

    private async Task RefreshWslSafelyAsync()
    {
        try { await RefreshWslAsync(); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            if (!IsDisposed && !Disposing && _wslStatus is not null)
            {
                _wslStatus.ForeColor = UiTheme.Warning;
                _wslStatus.Text = ex.Message;
            }
        }
    }

    private async Task RefreshWslAsync()
    {
        if (_wslGrid is null || _wslBusy || IsDisposed || Disposing) return;
        _wslBusy = true;
        UpdateWslButtons();
        _wslStatus.ForeColor = UiTheme.Muted;
        _wslStatus.Text = Loc.Tr("Проверяем дистрибутивы WSL2…");
        try
        {
            var snap = await Task.Run(WslService.Inspect);
            if (IsDisposed || Disposing) return;
            _wslDistros = snap.Distros.ToArray();
            _wslGrid.RowCount = _wslDistros.Length;
            _wslGrid.Invalidate();
            var totalBytes = _wslDistros.Sum(d => d.DiskBytes ?? 0L);
            if (!snap.Available)
            {
                _wslStatus.ForeColor = UiTheme.Warning;
                _wslStatus.Text = snap.Error ?? Loc.Tr("Компонент WSL не найден.");
            }
            else if (snap.Error is not null)
            {
                _wslStatus.ForeColor = UiTheme.Warning;
                _wslStatus.Text = snap.Error;
            }
            else
            {
                _wslStatus.ForeColor = UiTheme.Muted;
                var ver = string.IsNullOrWhiteSpace(snap.VersionSummary) ? "WSL" : snap.VersionSummary;
                _wslStatus.Text = _wslDistros.Length == 0
                    ? Loc.Tr($"{ver} · установленных дистрибутивов не найдено.")
                    : totalBytes > 0
                        ? Loc.Tr($"{ver} · дистрибутивов: {_wslDistros.Length} · занято VHDX: {ByteSize.Format(totalBytes)}")
                        : Loc.Tr($"{ver} · дистрибутивов: {_wslDistros.Length}");
            }
        }
        finally
        {
            _wslBusy = false;
            UpdateWslButtons();
        }
    }

    private Task RunWslTaskAsync(string progressText, Func<WslOpResult> action) =>
        RunWslTaskAsync(progressText, _ => action(), cancellable: false);

    private async Task RunWslTaskAsync(string progressText, Func<CancellationToken, WslOpResult> action, bool cancellable)
    {
        if (_wslBusy || IsDisposed || Disposing) return;
        _wslBusy = true;
        using var cts = cancellable ? new CancellationTokenSource() : null;
        _wslOperation = cts;
        UpdateWslButtons();
        if (cancellable) _wslCancelBtn.Focus();
        _wslStatus.ForeColor = UiTheme.Muted;
        _wslStatus.Text = progressText;
        WslOpResult outcome;
        try
        {
            var token = cts?.Token ?? CancellationToken.None;
            outcome = await Task.Run(() => action(token));
        }
        finally
        {
            _wslOperation = null;
            _wslBusy = false;
        }
        if (IsDisposed || Disposing) return;
        await RefreshWslAsync();
        if (!IsDisposed && !Disposing)
        {
            _wslStatus.ForeColor = outcome.Ok ? UiTheme.Success : UiTheme.Warning;
            _wslStatus.Text = outcome.Detail;
            UpdateWslButtons();
        }
    }

    private static WcSurfaceCard MakeToolCard(string title, string description)
    {
        var card = new WcSurfaceCard
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(18, 14, 18, 14),
            Margin = new Padding(0, 0, 0, 12),
        };
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Panel,
            Margin = Padding.Empty,
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.Controls.Add(UiTheme.StyleTitle(new Label { Text = title, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 4) }));
        var desc = UiTheme.StyleMuted(new Label { Text = description, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 8) }, 0, 0);
        body.Controls.Add(desc);
        card.ClientSizeChanged += (_, _) => desc.MaximumSize = new Size(Math.Max(200, card.ClientSize.Width - card.Padding.Horizontal - 20), 0);
        card.Controls.Add(body);
        return card;
    }

    private static void StyleSimpleGrid(DataGridView grid)
    {
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = false;
        grid.AllowUserToResizeRows = false;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        grid.Font = UiTheme.Body;
        var cellStyle = new DataGridViewCellStyle
        {
            BackColor = UiTheme.Surface, ForeColor = UiTheme.Text,
            SelectionBackColor = UiTheme.ActiveSection, SelectionForeColor = UiTheme.Text,
            Padding = new Padding(4, 2, 4, 2), Font = UiTheme.Body,
        };
        var headerStyle = new DataGridViewCellStyle
        {
            ForeColor = UiTheme.Muted, BackColor = UiTheme.Panel, Font = UiTheme.BodyBold,
            SelectionForeColor = UiTheme.Muted, SelectionBackColor = UiTheme.Panel, Padding = new Padding(4, 5, 4, 5),
        };
        grid.DefaultCellStyle = cellStyle;
        grid.ColumnHeadersDefaultCellStyle = headerStyle;

        void Apply()
        {
            grid.BackgroundColor = UiTheme.Surface;
            grid.BackColor = UiTheme.Surface;
            grid.ForeColor = UiTheme.Text;
            grid.GridColor = UiTheme.SubtleBorder;
            cellStyle.BackColor = UiTheme.Surface;
            cellStyle.ForeColor = UiTheme.Text;
            cellStyle.SelectionBackColor = UiTheme.ActiveSection;
            cellStyle.SelectionForeColor = UiTheme.Text;
            grid.AlternatingRowsDefaultCellStyle.BackColor = UiTheme.AlternateRow;
            headerStyle.ForeColor = UiTheme.Muted;
            headerStyle.BackColor = UiTheme.Panel;
            headerStyle.SelectionForeColor = UiTheme.Muted;
            headerStyle.SelectionBackColor = UiTheme.Panel;
        }
        Apply();
        grid.BackColorChanged += (_, _) => Apply();
        UiTheme.ApplyDarkScrollbars(grid);
    }

    private Control BuildPortsCard()
    {
        var card = MakeToolCard(Loc.Tr("Открытые порты (только чтение)"),
            Loc.Tr("Показывает локальные TCP/UDP порты в состоянии прослушивания без прав администратора."));
        var body = (TableLayoutPanel)card.Controls[0];

        var btnScan = MakeAction(Loc.Tr("Показать порты"), accent: false, WcIconKind.Search);
        var status = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(8, 9, 0, 4) });
        var grid = new DataGridView
        {
            Dock = DockStyle.Top,
            Height = 160,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            AccessibleName = Loc.Tr("Открытые порты (только чтение)"),
            Margin = new Padding(0, 6, 0, 0),
        };
        grid.Columns.Add("proto", Loc.Tr("Протокол"));
        grid.Columns.Add("addr", Loc.Tr("Адрес"));
        grid.Columns.Add("port", Loc.Tr("Порт"));
        grid.Columns.Add("scope", Loc.Tr("Область"));
        StyleSimpleGrid(grid);

        btnScan.Click += async (_, _) =>
        {
            btnScan.Enabled = false;
            status.Text = Loc.Tr("Читаем открытые порты…");
            try
            {
                var ports = await Task.Run(PortInspector.ListActive);
                if (IsDisposed || Disposing) return;
                grid.Rows.Clear();
                const int cap = 500;
                foreach (var p in ports.Take(cap))
                    grid.Rows.Add(p.Protocol, p.Address, p.Port, p.LoopbackOnly ? Loc.Tr("Только этот ПК") : Loc.Tr("Сеть"));
                if (ports.Count == 0)
                    status.Text = Loc.Tr("Активных портов прослушивания не обнаружено.");
                else if (ports.Count > cap)
                    status.Text = Loc.Tr($"Активных портов прослушивания: {ports.Count} (показаны первые {cap}).");
                else
                    status.Text = Loc.Tr($"Активных портов прослушивания: {ports.Count}");
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing) status.Text = ex.Message;
            }
            finally { if (!IsDisposed && !Disposing) btnScan.Enabled = true; }
        };

        body.Controls.Add(MakeButtonRow(btnScan, status));
        body.Controls.Add(grid);
        card.ClientSizeChanged += (_, _) => status.MaximumSize =
            new Size(Math.Max(200, card.ClientSize.Width - card.Padding.Horizontal - 20), 0);
        return card;
    }

    private Control BuildDuplicatesCard()
    {
        var card = MakeToolCard(Loc.Tr("Поиск дубликатов файлов (только чтение)"),
            Loc.Tr("Находит точные копии по размеру и SHA-256 (без удаления и без следования по ссылкам)."));
        var body = (TableLayoutPanel)card.Controls[0];

        var pathBox = new TextBox
        {
            Width = 360, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Font = UiTheme.Body,
            BorderStyle = BorderStyle.FixedSingle,
            PlaceholderText = Loc.Tr(@"C:\путь\к\папке"),
            AccessibleName = Loc.Tr("Папка для поиска дубликатов"),
            Margin = new Padding(2, 6, 8, 4),
        };
        var btnBrowse = MakeAction(Loc.Tr("Обзор…"), accent: false);
        var btnFind = MakeAction(Loc.Tr("Найти дубликаты"), accent: false, WcIconKind.Search);
        var btnStop = MakeAction(Loc.Tr("Остановить"), accent: false);
        btnStop.Enabled = false;
        var status = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 4) });
        var grid = new DataGridView
        {
            Dock = DockStyle.Top,
            Height = 160,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            AccessibleName = Loc.Tr("Поиск дубликатов файлов (только чтение)"),
            Margin = new Padding(0, 4, 0, 0),
        };
        grid.Columns.Add("size", Loc.Tr("Размер"));
        grid.Columns.Add("count", Loc.Tr("Копий"));
        grid.Columns.Add("paths", Loc.Tr("Файлы"));
        StyleSimpleGrid(grid);

        CancellationTokenSource? dupCts = null;
        void CancelDupScan()
        {
            try { dupCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        FormClosing += (_, _) => CancelDupScan();
        card.Disposed += (_, _) => CancelDupScan();

        btnBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = Loc.Tr("Папка для поиска дубликатов"),
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false,
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                pathBox.Text = dlg.SelectedPath;
        };

        btnStop.Click += (_, _) =>
        {
            btnStop.Enabled = false;
            status.Text = Loc.Tr("Останавливаем поиск дубликатов…");
            CancelDupScan();
        };

        btnFind.Click += async (_, _) =>
        {
            var target = pathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
            {
                status.Text = Loc.Tr("Укажите существующую локальную папку.");
                return;
            }
            CancelDupScan();
            using var cts = new CancellationTokenSource();
            dupCts = cts;
            btnFind.Enabled = false;
            btnStop.Enabled = true;
            status.Text = Loc.Tr("Сканируем файлы на дубликаты…");
            try
            {
                var res = await Task.Run(() => Wc.Core.Status.DuplicateFinder.Find(target, minBytes: 1024, cancellationToken: cts.Token), cts.Token);
                if (IsDisposed || Disposing) return;
                grid.Rows.Clear();
                const int cap = 200;
                foreach (var g in res.Groups.Take(cap))
                    grid.Rows.Add(ByteSize.Format(g.FileSizeBytes), g.Paths.Count, string.Join(" | ", g.Paths));
                var msg = res.Groups.Count == 0
                    ? Loc.Tr($"Дубликатов не найдено (проверено файлов: {res.ScannedFiles}).")
                    : Loc.Tr($"Групп дубликатов: {res.Groups.Count}, можно освободить: {ByteSize.Format(res.TotalReclaimableBytes)} (проверено: {res.ScannedFiles}).");
                if (res.Groups.Count > cap)
                    msg += " " + Loc.Tr($"Показаны первые {cap} групп.");
                if (res.Truncated)
                    msg += " " + Loc.Tr("Достигнут лимит сканирования — список может быть неполным.");
                status.Text = msg;
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed && !Disposing) status.Text = Loc.Tr("Поиск дубликатов остановлен.");
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing) status.Text = ex.Message;
            }
            finally
            {
                if (ReferenceEquals(dupCts, cts)) dupCts = null;
                if (!IsDisposed && !Disposing)
                {
                    btnFind.Enabled = true;
                    btnStop.Enabled = false;
                }
            }
        };

        body.Controls.Add(MakeButtonRow(pathBox, btnBrowse, btnFind, btnStop));
        body.Controls.Add(status);
        body.Controls.Add(grid);
        card.ClientSizeChanged += (_, _) => status.MaximumSize =
            new Size(Math.Max(200, card.ClientSize.Width - card.Padding.Horizontal - 20), 0);
        return card;
    }
}
