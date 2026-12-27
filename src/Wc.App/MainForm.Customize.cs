using System.Text.Json;
using Wc.Core.Customize;
using Wc.Core.Elevation;

namespace Wc.App;

public sealed partial class MainForm
{
    private Panel? _pageCustomize;
    private readonly WcCheckList _customizeList = new();
    private readonly TextBox _customizeDetail = UiTheme.StyleLog(new TextBox { AccessibleName = Loc.Tr("Подробности настройки") });
    private readonly WcSearchBox _customizeSearch = new(Loc.Tr("поиск настройки или ID…"));
    private readonly WcComboBox _customizeGroupFilter = new();
    private readonly Label _customizeCount = UiTheme.StyleStatus(new Label());
    private readonly List<CustomizeSettingDef> _customizeVisible = [];
    private readonly Dictionary<string, bool> _customizeLive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _customizePending = new(StringComparer.Ordinal);
    private string[] _customizeGroups = [];
    private bool _customizeSuppressItemCheck;
    private int _customizeProbeGen;

    private Panel BuildCustomizePage()
    {
        var (tlp, page) = MakePage(Loc.Tr("ПЕРСОНАЛИЗАЦИЯ WINDOWS"),
            Loc.Tr("Безопасные настройки Проводника, панели задач, рабочего стола и системы. Все изменения записываются в «Журнал» для отката, а интерфейс обновляется без перезапуска Explorer."));

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = UiTheme.Bg,
            Margin = Padding.Empty,
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));

        var applicable = CustomizeService.Applicable();
        _customizeGroups = ["", .. applicable.Select(s => s.Group).Distinct(StringComparer.Ordinal)];
        _customizeGroupFilter.Width = 200;
        _customizeGroupFilter.AccessibleName = Loc.Tr("Группа настроек");
        _customizeGroupFilter.Items.Add(Loc.Tr("Все группы"));
        foreach (var g in _customizeGroups.Skip(1))
            _customizeGroupFilter.Items.Add(Loc.Tr(g));
        _customizeGroupFilter.SelectedIndex = 0;
        _customizeGroupFilter.SelectedIndexChanged += (_, _) => ApplyCustomizeFilter();

        var toolbar = BuildFilterToolbar(_customizeSearch, _customizeCount, Loc.Tr("СБРОСИТЬ ОЖИДАНИЕ"), () =>
        {
            _customizePending.Clear();
            ApplyCustomizeFilter();
        }, _customizeGroupFilter);
        _customizeSearch.SearchChanged += (_, _) => ApplyCustomizeFilter();
        body.Controls.Add(toolbar, 0, 0);

        _customizeList.Dock = DockStyle.Fill;
        _customizeList.ItemCheck += (_, e) =>
        {
            if (_customizeSuppressItemCheck || e.Index < 0 || e.Index >= _customizeVisible.Count)
                return;
            var def = _customizeVisible[e.Index];
            var target = e.NewValue == CheckState.Checked;
            var live = _customizeLive.TryGetValue(def.Id, out var current) && current;
            if (target == live) _customizePending.Remove(def.Id);
            else _customizePending[def.Id] = target;

            var idx = e.Index;
            BeginInvoke(() =>
            {
                if (!IsDisposed) RefreshCustomizeRowAndCounter(idx);
            });
        };
        _customizeList.SelectedIndexChanged += (_, _) => UpdateCustomizeDetail();
        _customizeDetail.Font = UiTheme.Small;
        _customizeDetail.WordWrap = true;
        _customizeDetail.Margin = new Padding(0, 6, 0, 0);
        body.Controls.Add(_customizeList, 0, 1);
        body.Controls.Add(_customizeDetail, 0, 2);
        ApplyCustomizeFilter();
        AddToTlp(tlp, body, 1);

        var note = UiTheme.StyleStatus(new Label
        {
            Text = Loc.Tr("Изменения применяются одним пакетом и обновляют оболочку Windows (WM_SETTINGCHANGE / SHChangeNotify). Для параметров с пометкой «перезагрузка» может потребоваться повторный вход."),
            AutoSize = true,
            UseMnemonic = false,
            Margin = new Padding(4, 4, 4, 4),
        });

        var btnRefresh = MakeAction(Loc.Tr("ОБНОВИТЬ СТАТУСЫ"), accent: false, icon: WcIconKind.Refresh);
        btnRefresh.Click += async (_, _) => await RefreshCustomizeStatesAsync();

        var btnApply = MakeAction(Loc.Tr("ПРИМЕНИТЬ ИЗМЕНЕНИЯ (UAC)"), accent: true, icon: WcIconKind.Check);
        btnApply.Click += (_, _) => ApplyCustomizePendingConfirmed();

        var btnRevert = MakeAction(Loc.Tr("ОТКАТИТЬ ПОСЛЕДНЮЮ СЕССИЮ"), accent: false, icon: WcIconKind.Restore);
        btnRevert.Click += (_, _) => ConfirmThenRun(Loc.Tr("Откатить изменения последней сессии (по журналу)?"), () => RevertLastSession(Log));

        var actions = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 2, AutoSize = true, Dock = DockStyle.Fill, BackColor = UiTheme.Bg,
            Padding = new Padding(0, 4, 0, 0),
        };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        actions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        actions.Controls.Add(note, 0, 0);
        actions.Controls.Add(MakeButtonRow(btnRefresh, btnApply, btnRevert), 0, 1);
        actions.SizeChanged += (_, _) => note.MaximumSize = new Size(Math.Max(320, actions.ClientSize.Width - 16), 0);
        note.MaximumSize = new Size(640, 0);
        AddToTlp(tlp, actions, 2);

        AddToTlp(tlp, _log, 3);
        return page;
    }

    private async Task RefreshCustomizeStatesAsync()
    {
        if (IsDisposed || Disposing) return;
        var gen = Interlocked.Increment(ref _customizeProbeGen);
        try
        {
            var states = await Task.Run(() => CustomizeService.ProbeAll());
            if (IsDisposed || Disposing || gen != _customizeProbeGen) return;
            OnUi(() =>
            {
                if (IsDisposed || Disposing || gen != _customizeProbeGen) return;
                _customizeLive.Clear();
                foreach (var s in states)
                {
                    if (!s.Applicable) continue;
                    _customizeLive[s.Id] = s.Enabled;
                    if (_customizePending.TryGetValue(s.Id, out var pending) && pending == s.Enabled)
                        _customizePending.Remove(s.Id);
                }
                ApplyCustomizeFilter();
            });
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            Log(Loc.Tr("[ОШИБКА] ") + ex.Message);
        }
    }

    private void ApplyCustomizeFilter()
    {
        var applicable = CustomizeService.Applicable();
        var filter = _customizeSearch.SearchText.Trim();
        var groupIdx = _customizeGroupFilter.SelectedIndex;
        var group = groupIdx > 0 && groupIdx < _customizeGroups.Length ? _customizeGroups[groupIdx] : "";

        _customizeVisible.Clear();
        _customizeSuppressItemCheck = true;
        _customizeList.BeginUpdate();
        try
        {
            _customizeList.ClearItems();
            foreach (var def in applicable)
            {
                if (group.Length > 0 && !string.Equals(def.Group, group, StringComparison.Ordinal))
                    continue;
                var title = Loc.Tr(def.Title);
                if (filter.Length > 0
                    && !title.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !def.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !Loc.Tr(def.Group).Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                _customizeVisible.Add(def);
                var item = BuildCustomizeRowItem(def, out var desiredChecked);
                _customizeList.AddItem(item, desiredChecked);
            }
        }
        finally
        {
            _customizeList.EndUpdate();
            _customizeSuppressItemCheck = false;
        }
        UpdateCustomizeCounter();
        UpdateCustomizeDetail();
    }

    private void UpdateCustomizeDetail()
    {
        if (IsDisposed || Disposing) return;
        var idx = _customizeList.SelectedIndex;
        var def = (uint)idx < (uint)_customizeVisible.Count ? _customizeVisible[idx] : null;
        bool? live = def is not null && _customizeLive.TryGetValue(def.Id, out var st) ? st : null;
        _customizeDetail.Text = FormatCustomizeDetail(def, live);
    }

    internal static string FormatCustomizeDetail(CustomizeSettingDef? def, bool? liveState)
    {
        if (def is null)
            return Loc.Tr("Выберите настройку в списке, чтобы увидеть затрагиваемые ключи реестра.");

        var scopeText = def.RequiresAdmin ? Loc.Tr("Требуется UAC (HKLM)") : Loc.Tr("Профиль пользователя (HKCU)");
        var stateText = liveState switch
        {
            true => Loc.Tr("Включено"),
            false => Loc.Tr("Выключено"),
            null => Loc.Tr("Проверка…"),
        };
        var line1 = $"{Loc.Tr(def.Title)}  •  ID: {def.Id}  •  {scopeText}  •  {Loc.Tr("Сейчас:")} {stateText}";
        var targets = string.Join("; ", def.Bindings.Select(b =>
            $"{b.Path}\\{(b.Name.Length == 0 ? "(Default)" : b.Name)} ({(b.RemoveOnOff ? Loc.Tr("ключ") : b.Kind.ToString())})"));
        var line2 = Loc.Tr("Реестр: ") + targets
            + (def.RefreshScope != CustomizeRefreshScope.None ? $"  •  Shell: {def.RefreshScope}" : "");
        return line1 + Environment.NewLine + line2;
    }

    private WcCheckListItem BuildCustomizeRowItem(CustomizeSettingDef def, out bool desiredChecked)
    {
        var hasLive = _customizeLive.TryGetValue(def.Id, out var live);
        var hasPending = _customizePending.TryGetValue(def.Id, out var pending);
        desiredChecked = hasPending ? pending : live;

        var title = Loc.Tr(def.Title);
        var groupLabel = Loc.Tr(def.Group).ToUpperInvariant();
        string? subtitle = def.RequiresRebootOrSignOut ? Loc.Tr("нужен перезапуск/вход") : null;
        var (hint, hintColor) = hasPending
            ? (pending ? Loc.Tr("Изменить → ВКЛ") : Loc.Tr("Изменить → ВЫКЛ"), UiTheme.Warning)
            : !hasLive
                ? (Loc.Tr("Проверка…"), UiTheme.Muted)
                : (live ? Loc.Tr("Включено") : Loc.Tr("Выключено"), live ? UiTheme.Success : UiTheme.Muted);

        return new WcCheckListItem(title, groupLabel, UiTheme.Accent, hint, hintColor, subtitle);
    }

    private void RefreshCustomizeRowAndCounter(int index)
    {
        if (index >= 0 && index < _customizeVisible.Count)
        {
            var top = _customizeList.TopIndex;
            ApplyCustomizeFilter();
            if (index < _customizeList.ItemCount)
                _customizeList.SelectedIndex = index;
            if (top >= 0 && top < _customizeList.ItemCount)
                _customizeList.TopIndex = top;
        }
        else
        {
            UpdateCustomizeCounter();
        }
    }

    private void UpdateCustomizeCounter()
    {
        var total = CustomizeService.Applicable().Count;
        _customizeCount.Text = Loc.Tr($"показано: {_customizeVisible.Count} из {total} · ожидает: {_customizePending.Count}");
    }

    private void ApplyCustomizePendingConfirmed()
    {
        if (_customizePending.Count == 0)
        {
            Log(Loc.Tr("Изменений в «Персонализации» не выбрано."));
            return;
        }

        var items = CustomizeService.Applicable()
            .Where(d => _customizePending.ContainsKey(d.Id))
            .Select(d => (Def: d, Target: _customizePending[d.Id]))
            .ToArray();
        if (items.Length == 0) return;

        var onList = items.Where(x => x.Target).Select(x => "  + " + Loc.Tr(x.Def.Title)).ToArray();
        var offList = items.Where(x => !x.Target).Select(x => "  - " + Loc.Tr(x.Def.Title)).ToArray();
        var lines = new List<string>
        {
            Loc.Tr($"Применить настройки персонализации ({items.Length})? Изменения запишутся в «Журнал».")
        };
        if (onList.Length > 0) lines.Add(Loc.Tr("Включить:") + Environment.NewLine + string.Join(Environment.NewLine, onList));
        if (offList.Length > 0) lines.Add(Loc.Tr("Выключить:") + Environment.NewLine + string.Join(Environment.NewLine, offList));

        ConfirmThenRun(string.Join(Environment.NewLine + Environment.NewLine, lines), () => ApplyCustomizeBatch(items));
    }

    private void ApplyCustomizeBatch((CustomizeSettingDef Def, bool Target)[] items)
    {
        Log(Loc.Tr($"Применение настроек персонализации ({items.Length}) через брокер..."));
        var payload = JsonSerializer.Serialize(new BrokerJobs.ApplyCustomizePayload(
            items.Select(x => new BrokerJobs.CustomizeItemPayload(x.Def.Id, x.Target)).ToArray()));
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ApplyCustomizations, payload));
        if (!result.Ok)
        {
            Log(Loc.Tr($"   [ОТКАЗ] {result.Error}"));
            return;
        }

        var dto = BrokerResponse.Parse<BrokerJobs.ApplyCustomizeResultDto>(result.ResultJson);
        if (dto is null)
        {
            Log(Loc.Tr("   [ОШИБКА] ответ агента не разобран."));
            return;
        }
        Log(Loc.Tr($"Персонализация: применено {dto.Applied}, уже в целевом состоянии {dto.Skipped}, отказано {dto.Refused}."));
        foreach (var d in dto.Details)
            Log("   " + d);

        if (dto.Applied > 0 && dto.RefreshScope != 0)
        {
            OnUi(() => ShellRefresh.Apply((CustomizeRefreshScope)dto.RefreshScope));
            Log(Loc.Tr("Оболочка Windows обновлена без перезапуска Explorer."));
        }

        OnUi(() =>
        {
            _customizePending.Clear();
            _ = RefreshCustomizeStatesAsync();
        });
    }
}
