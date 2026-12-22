using System.Diagnostics;
using System.Text.Json;
using Wc.Core;
using Wc.Core.Elevation;
using Wc.Core.Status;

namespace Wc.App;

public sealed partial class MainForm
{
    private Control MakeDefenderControls(Control page)
    {
        var state = default(DefenderState);
        var probing = false;
        var switching = false;
        var status = UiTheme.StyleStatus(new Label { AutoSize = true, Name = "DefenderProtectionStatus" });
        var toggle = MakeAction(Loc.Tr("Открыть Безопасность Windows"), false, WcIconKind.Guard);
        toggle.Name = "DefenderProtectionAction";
        var refresh = MakeAction(Loc.Tr("Обновить статус"), false, WcIconKind.Refresh);
        var note = UiTheme.StyleStatus(new Label { AutoSize = true, Text = Loc.Tr("Отката через журнал нет. Защиту можно снова включить здесь или в Безопасности Windows.") });
        var row = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill };
        row.Controls.Add(status, 0, 0);
        row.SizeChanged += (_, _) => status.MaximumSize = note.MaximumSize = new Size(Math.Max(200, row.ClientSize.Width - 12), 0);
        row.Controls.Add(note, 0, 1);
        row.Controls.Add(MakeButtonRow(toggle, refresh), 0, 2);

        void Render()
        {
            status.Text = DefenderStatusText(state);
            toggle.Text = !state.CanSwitch
                ? Loc.Tr("Открыть Безопасность Windows")
                : state.Realtime == true ? Loc.Tr("Выключить защиту") : Loc.Tr("Включить защиту");
            toggle.Enabled = !probing && !switching;
            refresh.Enabled = !probing && !switching;
        }

        async Task RefreshAsync()
        {
            if (!_settings.AdvancedMode || !page.Visible || page.IsDisposed || probing || switching) return;
            probing = true;
            Render();
            status.Text = Loc.Tr("Читаем состояние Microsoft Defender…");
            try { state = await Task.Run(DefenderControl.Read); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                if (!page.IsDisposed && !IsDisposed) status.Text = ex.Message;
            }
            finally
            {
                probing = false;
                if (!page.IsDisposed && !IsDisposed) Render();
            }
        }

        bool OpenSettings()
        {
            try { Process.Start(new ProcessStartInfo(DefenderControl.SettingsUri) { UseShellExecute = true })?.Dispose(); return true; }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                status.Text = Loc.Tr("Не удалось открыть Безопасность Windows. Откройте её через меню «Пуск».");
                return false;
            }
        }

        refresh.Click += async (_, _) => await RefreshAsync();
        page.VisibleChanged += async (_, _) => await RefreshAsync();
        async void OnActivated(object? sender, EventArgs e) => await RefreshAsync();
        Activated += OnActivated;
        page.Disposed += (_, _) => Activated -= OnActivated;
        toggle.Click += (_, _) =>
        {
            if (switching || probing || _busy || !_settings.AdvancedMode) return;
            if (!state.CanSwitch) { OpenSettings(); return; }
            bool enable = state.Realtime == false;
            void Apply()
            {
                var result = RunBroker(new BrokerJobRunner.JobRequest(
                    enable ? WcCapability.EnableDefenderRealtime : WcCapability.DisableDefenderRealtime, "{}"));
                var verified = DefenderControl.Read();
                OnUi(() =>
                {
                    if (page.IsDisposed) return;
                    state = verified;
                    switching = false;
                    Render();
                    if (result.Cancelled) return;
                    if (!result.Ok || result.ResultJson is null)
                    {
                        status.Text = Loc.Tr("Не удалось подтвердить изменение защиты.") + " " + DefenderStatusText(verified);
                        return;
                    }
                    var response = JsonSerializer.Deserialize<DefenderSwitchResult>(result.ResultJson);
                    if (response == DefenderSwitchResult.OpenWindowsSecurity && page.Visible && _settings.AdvancedMode)
                    {
                        if (OpenSettings()) status.Text = Loc.Tr("Windows не подтвердила переключение. Открыта страница настроек защиты.") + " " + DefenderStatusText(verified);
                    }
                    else if (response != DefenderSwitchResult.Verified || verified.Realtime != enable)
                        status.Text = Loc.Tr("Не удалось подтвердить изменение защиты.") + " " + DefenderStatusText(verified);
                });
            }

            if (!enable && MessageBox.Show(this, Loc.Tr("Временно выключить защиту Microsoft Defender в реальном времени? Windows может включить её снова автоматически."),
                    AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            switching = true;
            Render();
            StartConfirmedOperation(() =>
            {
                try { Apply(); }
                finally { OnUi(() => { if (switching && !page.IsDisposed) { switching = false; Render(); } }); }
            });
        };
        Render();
        return row;
    }

    internal static string DefenderStatusText(DefenderState state)
    {
        var label = state.Realtime switch
        {
            true => Loc.Tr("Microsoft Defender: защита в реальном времени включена."),
            false => Loc.Tr("Microsoft Defender: защита в реальном времени выключена."),
            null => Loc.Tr("Microsoft Defender: состояние защиты не определено."),
        };
        return state.TamperProtected == true
            ? label + " " + Loc.Tr("Действует защита от подделки. Переключение доступно через Windows.")
            : label;
    }
}
