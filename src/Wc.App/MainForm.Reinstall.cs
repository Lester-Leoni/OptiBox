using Wc.Core;
using Wc.Core.Settings;

namespace Wc.App;

public sealed partial class MainForm
{
    private void AddReinstallProfile(FlowLayoutPanel stack)
    {
        var page = new ReinstallOverview(ReinstallProfile.Inspect, section =>
        {
            if (_busy || !_settings.AdvancedMode) return;
            // Navigation only: no automatic scan, checkbox changes or execution.
            NavigateTo(section switch
            {
                ReviewSection.Startup => _pageStartup!,
                ReviewSection.Diagnostics => _pagePrivacy!,
                ReviewSection.Apps => _pageApps!,
                _ => throw new ArgumentOutOfRangeException(nameof(section))
            }, runEnterHook: false);
        });
        _pages.Controls.Add(page);
        AddSectionButton(stack, Loc.Tr("После переустановки"), WcIconKind.Guard, page, null);
    }

    internal enum ReviewSection { Startup, Diagnostics, Apps }

    internal sealed class ReinstallOverview : Panel
    {
        private readonly Func<ReinstallChoices, CancellationToken, ReinstallPlan> _inspect;
        private readonly CheckBox _startup = Choice(Loc.Tr("Проверить автозапуск"));
        private readonly CheckBox _diagnostics = Choice(Loc.Tr("Ограничить необязательную диагностику"));
        private readonly CheckBox _apps = Choice(Loc.Tr("Проверить приложения перед удалением"));
        private readonly Button _scan = MakeAction(Loc.Tr("Собрать план"), true, WcIconKind.Search);
        private readonly Button _cancel = MakeAction(Loc.Tr("Остановить проверку"), false);
        private readonly Button _load = MakeAction(Loc.Tr("Импорт профиля…"), false);
        private readonly Button _save = MakeAction(Loc.Tr("Экспорт профиля…"), false);
        private readonly Label _status = UiTheme.StyleMuted(new Label { AutoSize = true, UseMnemonic = false }, 0, 0);
        private readonly TextBox _result = UiTheme.StyleLog(new TextBox { AccessibleName = Loc.Tr("План без применения изменений") });
        private readonly Button _openStartup = MakeAction(Loc.Tr("К автозапуску"), false, WcIconKind.Startup);
        private readonly Button _openPrivacy = MakeAction(Loc.Tr("К приватности"), false, WcIconKind.Privacy);
        private readonly Button _openApps = MakeAction(Loc.Tr("К приложениям"), false, WcIconKind.Apps);
        private CancellationTokenSource? _pending;

        private static CheckBox Choice(string text) => UiTheme.StyleCheck(new WcCheckBox
            { Text = text, UseMnemonic = false, AccessibleName = text, Margin = new Padding(4, 5, 12, 5) });

        internal ReinstallOverview(Func<ReinstallChoices, CancellationToken, ReinstallPlan> inspect,
            Action<ReviewSection> open)
        {
            _inspect = inspect;
            Dock = DockStyle.Fill;
            BackColor = UiTheme.Bg;
            var (layout, body) = MakePage(Loc.Tr("После переустановки"),
                Loc.Tr("Отметьте, что проверить на этом ПК. План не меняет Windows и не переносит отметки в другие разделы."));
            Controls.Add(body);
            layout.RowStyles[3].Height = 0;
            var column = new TableLayoutPanel { ColumnCount = 1, RowCount = 4, BackColor = UiTheme.Bg };
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 3; i++) column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var choices = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, BackColor = UiTheme.Surface, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(10, 5, 10, 5)
            };
            choices.Controls.AddRange([_startup, _diagnostics, _apps]);
            column.Controls.Add(choices, 0, 0);
            column.Controls.Add(MakeButtonRow(_scan, _cancel, _load, _save), 0, 1);
            column.Controls.Add(_status, 0, 2);
            column.SizeChanged += (_, _) => _status.MaximumSize = new Size(Math.Max(160, column.ClientSize.Width - 12), 0);
            _result.Font = UiTheme.Body;
            _result.WordWrap = true;
            AddToTlp(column, _result, 3);
            AddToTlp(layout, column, 1);
            AddToTlp(layout, MakeButtonRow(_openStartup, _openPrivacy, _openApps), 2);

            foreach (var c in new[] { _startup, _diagnostics, _apps }) c.CheckedChanged += (_, _) => ResetPlan();
            _scan.Click += async (_, _) => await ScanAsync();
            _cancel.Click += (_, _) => Stop();
            _save.Click += (_, _) => Export();
            _load.Click += async (_, _) => await ImportAsync();
            _openStartup.Click += (_, _) => open(ReviewSection.Startup);
            _openPrivacy.Click += (_, _) => open(ReviewSection.Diagnostics);
            _openApps.Click += (_, _) => open(ReviewSection.Apps);
            VisibleChanged += (_, _) =>
            {
                // A formerly valid plan is not current after visiting a different page.
                if (!Visible && !IsDisposed && !Disposing) ResetPlan();
            };
            Disposed += (_, _) => _pending?.Cancel();
            ResetPlan();
        }

        internal ReinstallChoices Choices => new(_startup.Checked, _diagnostics.Checked, _apps.Checked);

        private void Busy(bool value)
        {
            _cancel.Enabled = _cancel.Visible = value;
            _startup.Enabled = _diagnostics.Enabled = _apps.Enabled = _load.Enabled = !value;
            _scan.Enabled = _save.Enabled = !value && Choices.Any;
        }

        private void ResetPlan()
        {
            Stop();
            _openStartup.Enabled = _openPrivacy.Enabled = _openApps.Enabled = false;
            if (_pending is not null) return;
            Busy(false);
            _status.Text = Choices.Any ? Loc.Tr("Проверка ещё не выполнена.") : Loc.Tr("Начните с выбора разделов.");
            _result.Text = Loc.Tr("В файл попадут только три отметки. Нет имён, путей, команд или результатов проверки.")
                + Environment.NewLine + Loc.Tr("Для переноса сохраните профиль на локальный диск или флешку. На другой Windows проверьте его заново.");
        }

        internal void Stop()
        {
            if (_pending is null || _pending.IsCancellationRequested) return;
            _pending.Cancel();
            _cancel.Enabled = false;
            _status.Text = Loc.Tr("Останавливаем после текущего запроса Windows…");
        }

        internal async Task ScanAsync()
        {
            var requested = Choices;
            if (!requested.Any || _pending is not null || IsDisposed || Disposing) return;
            ResetPlan();
            using var operation = _pending = new CancellationTokenSource();
            Busy(true);
            _status.Text = Loc.Tr("Проверяем отмеченные разделы на этом ПК…");
            _result.Clear();
            try
            {
                var plan = await Task.Run(() => _inspect(requested, operation.Token), operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (!IsDisposed && !Disposing && requested == Choices) Present(plan);
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                if (!IsDisposed && !Disposing) _status.Text = Loc.Tr("Проверка остановлена. План не составлен.");
            }
            catch (Exception error) when (Recoverable(error))
            {
                if (!IsDisposed && !Disposing) _status.Text = error is UnauthorizedAccessException
                    ? Loc.Tr("Откройте OptiBox без повышения прав в своей учётной записи.")
                    : Loc.Tr("Не удалось проверить эту Windows. Изменения не применялись.");
            }
            finally
            {
                _pending = null;
                if (!IsDisposed && !Disposing) Busy(false);
            }
        }

        private static bool Recoverable(Exception error) => error is not (OutOfMemoryException or AccessViolationException);

        internal void Present(ReinstallPlan plan)
        {
            if (plan.Requested != Choices || !Choices.Any) return;
            _openStartup.Enabled = _openPrivacy.Enabled = _openApps.Enabled = false;
            if (!plan.Device.Supported)
            {
                _status.Text = Loc.Tr("Совместимость не подтверждена. План недоступен.");
                _result.Text = Loc.Tr("Нужна 64-разрядная клиентская Windows 10/11, сборка 19041 или новее.");
                return;
            }

            string build = plan.Device.Build.ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool incomplete = false;
            var lines = new List<string>();
            if (Choices.Startup)
            {
                lines.Add(Loc.Tr("Автозапуск • пользователь и компьютер"));
                lines.Add(plan.Startup is { } startup
                    ? Loc.Tr($"Регистраций: {startup.Count}. Проверьте, какие программы вам нужны при входе.")
                    : Loc.Tr("Список автозапуска недоступен."));
                if (plan.Startup is { Partial: true }) lines.Add(Loc.Tr("Доступна только часть записей."));
                incomplete |= plan.Startup is not { Partial: false };
                lines.Add(Loc.Tr("Только просмотр. Перезапуск и откат не нужны."));
                lines.Add("");
                _openStartup.Enabled = true;
            }
            if (Choices.Diagnostics)
            {
                var device = plan.Diagnostics?.Device ?? ReinstallPolicy.Unreadable;
                var user = plan.Diagnostics?.User ?? ReinstallPolicy.Unreadable;
                lines.Add(Loc.Tr("Диагностика Windows • цель: без необязательных данных"));
                lines.Add(Loc.Tr($"Политика ПК: {Policy(device)}. Политика пользователя: {Policy(user)}."));
                lines.Add(EditionHint(plan.Device.Edition));
                lines.Add(Loc.Tr("Это записи политик, а не замер передачи данных. Ограничения организации могут иметь приоритет."));
                lines.Add(Loc.Tr("Сверьте уровень в Windows. Для изменений в разделе «Приватность» проверьте план, перезапуск и условия отката."));
                lines.Add("");
                incomplete |= Unclear(device) || Unclear(user) || plan.Device.Edition == ReinstallEdition.Unrecognized;
                _openPrivacy.Enabled = true;
            }
            if (Choices.Apps)
            {
                lines.Add(Loc.Tr("Приложения • текущий пользователь"));
                lines.Add(plan.Apps is { } apps
                    ? Loc.Tr($"Совпадений со списком AppX: {apps.Count}. Это не список для автоматического удаления.")
                    : Loc.Tr("Не удалось проверить пакеты AppX."));
                if (plan.Apps is { Partial: true }) lines.Add(Loc.Tr("Доступна только часть записей."));
                incomplete |= plan.Apps is not { Partial: false };
                lines.Add(Loc.Tr("Решите, что оставить. Для удаления нужна отдельная проверка; возможен перезапуск. Журнал не переустановит приложение."));
                _openApps.Enabled = true;
            }
            _result.Text = string.Join(Environment.NewLine, lines);
            _status.Text = incomplete ? Loc.Tr($"Сборка {build} • часть сведений недоступна. Ничего не изменено.")
                : Loc.Tr($"Сборка {build} • только план. Ничего не изменено.");
        }

        private static bool Unclear(ReinstallPolicy mode) => mode is ReinstallPolicy.Unreadable or ReinstallPolicy.Other;
        internal static string Policy(ReinstallPolicy mode) => mode switch
        {
            ReinstallPolicy.Unconfigured => Loc.Tr("не задана"),
            ReinstallPolicy.Zero => Loc.Tr("уровень 0, зависит от редакции"),
            ReinstallPolicy.Required => Loc.Tr("только обязательные данные"),
            ReinstallPolicy.Optional => Loc.Tr("включая необязательные данные"),
            ReinstallPolicy.Other => Loc.Tr("неизвестное значение"),
            _ => Loc.Tr("нет данных")
        };

        internal static string EditionHint(ReinstallEdition edition) => edition switch
        {
            ReinstallEdition.HomeOrPro => Loc.Tr("Home/Pro: обязательная диагностика остаётся, даже если указано 0."),
            ReinstallEdition.EnterpriseOrEducation => Loc.Tr("Enterprise/Education: доступность уровня 0 зависит от версии и управления устройством."),
            _ => Loc.Tr("Редакция не определена. Допустимый минимум не подтверждён.")
        };


        private static string ProfileFilter => Loc.Tr("Профиль OptiBox") + " (*" + ReinstallFile.Extension + ")|*" + ReinstallFile.Extension;

        internal static string DescribeImport(ReinstallChoices incoming)
        {
            var summary = new List<string> { Loc.Tr("Заменить текущий выбор и проверить эти разделы на этом ПК?") };
            if (incoming.Startup) summary.Add(Loc.Tr("Проверить автозапуск"));
            if (incoming.Diagnostics) summary.Add(Loc.Tr("Ограничить необязательную диагностику"));
            if (incoming.Apps) summary.Add(Loc.Tr("Проверить приложения перед удалением"));
            if (!incoming.Any) summary.Add(Loc.Tr("Пустой профиль: все отметки будут сняты без проверки."));
            summary.Add(Loc.Tr("Будет создан только план. Настройки Windows не изменятся."));
            return string.Join(Environment.NewLine, summary);
        }

        internal void ReplaceChoices(ReinstallChoices incoming)
        {
            if (_pending is not null) return;
            _startup.Checked = incoming.Startup;
            _diagnostics.Checked = incoming.Diagnostics;
            _apps.Checked = incoming.Apps;
            ResetPlan();
        }

        private async Task ImportAsync()
        {
            if (_pending is not null) return;
            try
            {
                using var picker = new OpenFileDialog
                {
                    Title = Loc.Tr("Загрузить профиль OptiBox"), Filter = ProfileFilter, CheckFileExists = true,
                    Multiselect = false, DereferenceLinks = false, RestoreDirectory = true, AddToRecent = false
                };
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                var incoming = ReinstallFile.Import(picker.FileName);
                if (MessageBox.Show(this, DescribeImport(incoming), Loc.Tr("Импорт профиля…"),
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                    != DialogResult.Yes) return;
                ReplaceChoices(incoming);
                if (incoming.Any) await ScanAsync();
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                _status.Text = Loc.Tr("Профиль не загружен. Выберите локальный файл OptiBox с тремя отметками (до 4 КБ).");
            }
        }

        private void Export()
        {
            if (_pending is not null || !Choices.Any) return;
            try
            {
                using var picker = new SaveFileDialog
                {
                    Title = Loc.Tr("Сохранить как новый профиль"), FileName = AppInfo.Name + ReinstallFile.Extension,
                    Filter = ProfileFilter, DefaultExt = ReinstallFile.Extension[1..], AddExtension = true,
                    CheckPathExists = true, DereferenceLinks = false, RestoreDirectory = true, AddToRecent = false,
                    OverwritePrompt = false
                };
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                ReinstallFile.Export(picker.FileName, Choices);
                _status.Text = Loc.Tr("Профиль сохранён. В файле только отметки, не результаты проверки.");
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                _status.Text = Loc.Tr("Не удалось сохранить профиль. Выберите новое имя с окончанием .wcprofile.json на локальном диске или флешке.");
            }
        }
    }
}
