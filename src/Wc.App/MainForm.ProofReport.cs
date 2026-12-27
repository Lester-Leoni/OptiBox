using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Platform;

namespace Wc.App;

/// <summary>Plan v3 S5: UI wiring for Proof Report export (with optional agent HMAC check) and
/// local proof file verification on the Journal tab.</summary>
public sealed partial class MainForm
{
    private bool _proofBusy;

    private Control[] BuildProofJournalButtons()
    {
        var btnOne = MakeAction(Loc.Tr("Экспортировать чек сессии…"), accent: false, icon: WcIconKind.Journal);
        btnOne.Click += async (_, _) => await RunProofExportSafeAsync(selectedOnly: true);

        var btnSummary = MakeAction(Loc.Tr("Экспортировать сводный чек (до 20 сессий)…"), accent: false, icon: WcIconKind.Journal);
        btnSummary.Click += async (_, _) => await RunProofExportSafeAsync(selectedOnly: false);

        var btnVerify = MakeAction(Loc.Tr("Проверить файл чека…"), accent: false, icon: WcIconKind.Search);
        btnVerify.Click += (_, _) => VerifyProofFileInteractive();

        return [btnOne, btnSummary, btnVerify];
    }

    private async Task RunProofExportSafeAsync(bool selectedOnly)
    {
        try { await ExportProofInteractiveAsync(selectedOnly); }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing) AppendLog(_logJournal, Loc.Tr("[ОШИБКА] экспорт чека: ") + ex.Message);
        }
        finally { _proofBusy = false; }
    }

    private async Task ExportProofInteractiveAsync(bool selectedOnly)
    {
        if (_proofBusy) return;
        var targets = new List<(Guid SessionId, DateTime StartedUtc)>();
        if (selectedOnly)
        {
            if (SelectedJournalSession() is not { } sel)
            {
                AppendLog(_logJournal, Loc.Tr("Сначала выберите сессию в списке."));
                return;
            }
            targets.Add((sel.SessionId, sel.StartedUtc));
        }
        else
        {
            foreach (var s in _journalSessions.Take(20)) targets.Add((s.SessionId, s.StartedUtc));
            targets.Reverse(); // chronological order in the report
        }
        if (targets.Count == 0)
        {
            AppendLog(_logJournal, Loc.Tr("Журнал пуст — экспортировать чек нечего."));
            return;
        }

        var go = MessageBox.Show(this,
            Loc.Tr($"Будет запрошена проверка HMAC у агента OptiBox для сессий: {targets.Count} (возможен запрос UAC). Если агент недоступен или запуск отменён, OptiBox отдельно спросит, делать ли отчёт с пометкой «не проверено». Продолжить?"),
            Loc.Tr("Доказательный чек"), MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1);
        if (go != DialogResult.Yes) return;

        _proofBusy = true;
        AppendLog(_logJournal, Loc.Tr("Экспорт чека: проверяем HMAC через агента и читаем сессии…"));

        var brokerPayload = JsonSerializer.Serialize(
            new BrokerJobs.JournalIntegrityVerifyPayload(targets.Select(t => t.SessionId.ToString()).ToArray()),
            BrokerJson.Options);

        var collected = await Task.Run(() =>
        {
            var loaded = new List<ProofSourceSession>();
            var reader = new RevertJournal(mac: JournalMac.Unsigned());
            foreach (var (id, started) in targets)
            {
                if (reader.TryLoadSessionForDisplay(id, out var entries, out _))
                {
                    var lastWrite = entries.Count > 0 ? entries.Max(e => e.TimestampUtc) : started;
                    loaded.Add(new ProofSourceSession(id, started, lastWrite, Loc.Tr("журнал отката"), "display", null, entries));
                }
            }
            BrokerJobs.JournalIntegrityDto? integrity = null;
            var brokerOk = false;
            try
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.JournalIntegrity, brokerPayload));
                brokerOk = res.Ok;
                if (res.Ok && !string.IsNullOrWhiteSpace(res.ResultJson))
                    integrity = BrokerResponse.Parse<BrokerJobs.JournalIntegrityDto>(res.ResultJson);
            }
            catch { brokerOk = false; }
            return (loaded, integrity, brokerOk);
        });

        if (IsDisposed || Disposing) return;

        var macById = new Dictionary<Guid, bool>();
        var checkedByAgent = false;
        var keyState = "Display";
        var needsRepair = false;
        var summaryDetail = Loc.Tr("Проверка HMAC не была выполнена — отчёт помечен как display-only-unverified.");

        if (collected.brokerOk && collected.integrity is { } dto && dto.SessionResults is not null)
        {
            checkedByAgent = true;
            foreach (var r in dto.SessionResults) macById[r.SessionId] = r.Authenticated;
            keyState = dto.KeyState ?? dto.State;
            needsRepair = dto.NeedsRepair;
            summaryDetail = dto.Detail;
        }
        else
        {
            var allowUnverified = MessageBox.Show(this,
                Loc.Tr("Проверить HMAC не удалось (агент недоступен, отменён UAC или ключ не позволяет проверку).\n\nЭкспортировать чек с пометкой «подпись не проверена»? По умолчанию рекомендуется «Нет»."),
                Loc.Tr("Доказательный чек — проверка HMAC не выполнена"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            if (!allowUnverified)
            {
                AppendLog(_logJournal, Loc.Tr("Экспорт чека отменён пользователем (проверка HMAC не выполнена)."));
                return;
            }
        }

        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(MainForm).Assembly.GetName().Version?.ToString() ?? "3.0.0";
        var windowsBuild = Environment.OSVersion.Version.Build.ToString(System.Globalization.CultureInfo.InvariantCulture);

        using var save = new SaveFileDialog
        {
            Title = Loc.Tr("Сохранить доказательный чек"),
            Filter = "OptiBox proof (*.proof.json)|*.proof.json|JSON (*.json)|*.json",
            FileName = $"optibox-{DateTime.Now:yyyyMMdd-HHmmss}.proof.json",
            AddExtension = true,
            DefaultExt = ".proof.json",
            OverwritePrompt = true,
        };
        if (save.ShowDialog(this) != DialogResult.OK) return;

        var paths = await Task.Run(() =>
        {
            var doc = ProofReportBuilder.Build(collected.loaded, new ProofIntegritySection
            {
                KeyState = keyState,
                OverallNeedsRepair = needsRepair,
                CheckedByAgent = checkedByAgent,
                SummaryDetail = summaryDetail,
            }, version, windowsBuild, redactPaths: true, userProfile: UserContext.UserProfile);

            foreach (var s in doc.Sessions)
            {
                if (macById.TryGetValue(s.SessionId, out var auth)) s.MacAuthenticated = auth;
                else s.MacAuthenticated = checkedByAgent ? false : null;
                s.VerificationStatus = s.MacAuthenticated switch
                {
                    true => "authenticated-hmac",
                    false => "not-authenticated",
                    null => "display-only-unverified",
                };
            }
            return ProofReportExporter.Export(save.FileName, doc);
        });

        var msg = Loc.Tr("Доказательный чек сохранён (3 согласованных файла):") + Environment.NewLine
            + paths.JsonPath + Environment.NewLine + paths.HtmlPath + Environment.NewLine + paths.Sha256SidecarPath
            + Environment.NewLine + Environment.NewLine + Loc.Tr("Открыть HTML-чек в браузере?");
        if (MessageBox.Show(this, msg, Loc.Tr("Доказательный чек"), MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
        {
            try { Process.Start(new ProcessStartInfo(paths.HtmlPath) { UseShellExecute = true })?.Dispose(); } catch { }
        }
        AppendLog(_logJournal, Loc.Tr("Чек экспортирован: ") + paths.JsonPath);
    }

    private void VerifyProofFileInteractive()
    {
        using var open = new OpenFileDialog
        {
            Title = Loc.Tr("Выберите файл доказательного чека"),
            Filter = "OptiBox proof (*.proof.json)|*.proof.json|JSON (*.json)|*.json",
            CheckFileExists = true,
        };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        var result = ProofReportVerifier.VerifyLocal(open.FileName);

        using var dialog = new Form
        {
            Text = Loc.Tr("Проверка файла чека"),
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(620, 340),
            BackColor = UiTheme.Bg,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body,
            ShowInTaskbar = false,
            MinimizeBox = false,
            MaximizeBox = false,
        };
        UiTheme.ApplyTitleBar(dialog);
        var label = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            MaximumSize = new Size(570, 0),
            Padding = new Padding(16),
            Text = (result.Ok ? Loc.Tr("Целостность файла подтверждена (SHA-256 совпадает).") : Loc.Tr("Проверка чека НЕ пройдена — файл повреждён, подменён или схема недействительна."))
                + Environment.NewLine + Environment.NewLine
                + Loc.Tr("Структура схемы корректна: ") + (result.StructureValid ? Loc.Tr("да") : Loc.Tr("нет"))
                + Loc.Tr("; SHA-256 совпадает: ") + (result.HashMatches ? Loc.Tr("да") : Loc.Tr("нет"))
                + Environment.NewLine + Loc.Tr($"Сессий: {result.SessionCount}, записей: {result.ItemCount}")
                + (result.Errors.Length > 0 ? Environment.NewLine + string.Join(Environment.NewLine, result.Errors) : "")
                + Environment.NewLine + Loc.Tr("Напоминание: метки macAuthenticated в самом JSON могут быть переписаны вместе с пересчётом SHA-256 — подлинность сессий гарантируется только повторной HMAC-проверкой агентом на исходной машине."),
            ForeColor = result.Ok ? UiTheme.Success : UiTheme.Danger,
        };
        var close = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Закрыть"), AutoSize = true, MinimumSize = new Size(100, 36) }, true);
        close.Click += (_, _) => dialog.Close();
        close.Location = new Point(450, 250);
        dialog.Controls.Add(label);
        dialog.Controls.Add(close);
        dialog.CancelButton = close;
        dialog.ShowDialog(this);
    }
}
