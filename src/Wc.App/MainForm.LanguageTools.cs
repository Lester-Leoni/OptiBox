using System.Text;
using Wc.Core.Localization;
using Wc.Core.Platform;

namespace Wc.App;

/// <summary>Plan v3 S10: translator template export and pack file validator in Settings.
/// Scope boundary: packs are validated/reported, NOT added to the RU/EN switcher so a partially
/// translated third-party language never leaves half the UI in Russian unexpectedly.</summary>
public sealed partial class MainForm
{
    private Control BuildLanguagePackToolRow()
    {
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = UiTheme.Panel,
            Margin = new Padding(0, 6, 0, 4),
        };
        var btnExport = MakeAction(Loc.Tr("Экспорт шаблона для переводчика…"), accent: false, icon: WcIconKind.Journal);
        btnExport.Click += (_, _) => ExportLanguageTemplateInteractive();

        var btnCheck = MakeAction(Loc.Tr("Проверить файл языкового пакета…"), accent: false, icon: WcIconKind.Search);
        btnCheck.Click += (_, _) => CheckLanguagePackInteractive();

        row.Controls.Add(btnExport);
        row.Controls.Add(btnCheck);
        var note = UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Шаблон содержит все исходные русские строки-ключи и текущие английские значения. Проверка языкового пакета проверяет схему, плейсхолдеры и покрытие строк, не переключая язык интерфейса (переключатель RU/EN сохраняется до стабилизации сторонних пакетов)."),
            AutoSize = true, MaximumSize = new Size(680, 0), UseMnemonic = false, Margin = new Padding(4, 6, 0, 0),
        }, 0, 0);
        row.Controls.Add(note);
        return row;
    }

    private void ExportLanguageTemplateInteractive()
    {
        using var save = new SaveFileDialog
        {
            Title = Loc.Tr("Сохранить шаблон языкового пакета"),
            Filter = "JSON (*.json)|*.json",
            FileName = "optibox-language-template-zz.json",
            AddExtension = true,
            DefaultExt = ".json",
            OverwritePrompt = true,
        };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        var path = save.FileName;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Нужен абсолютный путь с расширением .json.");
                var json = LanguagePacks.BuildTranslationTemplate("en", "zz");
                SafeFileOps.WriteAllTextNoFollow(path, json, new UTF8Encoding(false));
                LogS(Loc.Tr("Шаблон языкового пакета экспортирован: ") + path);
                OnUi(() => MessageBox.Show(this,
                    Loc.Tr($"Шаблон сохранён:\n{path}\n\nКак переводить: ключи словаря `map` — исходные русские строки-шаблоны (не меняйте их!), значения — текущий английский текст; впишите туда перевод на нужный язык. Сохраните все плейсхолдеры (номера в фигурных скобках) и замените `code` пакета с `zz` на код вашего языка (например `de`), `displayName` — на название языка."),
                    Loc.Tr("Шаблон языкового пакета"), MessageBoxButtons.OK, MessageBoxIcon.Information));
            }
            catch (Exception ex)
            {
                LogS(Loc.Tr("[ОШИБКА] экспорт шаблона языка: ") + ex.Message);
                OnUi(() => MessageBox.Show(this, ex.Message, Loc.Tr("Экспорт шаблона"), MessageBoxButtons.OK, MessageBoxIcon.Warning));
            }
        });
    }

    private void CheckLanguagePackInteractive()
    {
        using var open = new OpenFileDialog
        {
            Title = Loc.Tr("Выберите JSON языкового пакета (до 2 МБ)"),
            Filter = "Языковые пакеты (*.json)|*.json",
            CheckFileExists = true,
        };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        var path = open.FileName;
        var ok = LanguagePacks.TryLoadPackFile(path, out var pack, out var issues);
        if (!ok || pack is null)
        {
            MessageBox.Show(this,
                Loc.Tr("Файл языкового пакета НЕ прошёл проверку:") + Environment.NewLine + string.Join(Environment.NewLine, issues.Take(20).Select(i => "• " + i)),
                Loc.Tr("Проверка языкового пакета"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var cov = LanguagePacks.CoverageOf(pack);
        var installIssues = LanguagePacks.ValidatePackForInstall(pack);
        var report = Loc.Tr("Схема и валидация LanguagePacks: УСПЕШНО (0 ошибок).") + Environment.NewLine
            + Loc.Tr($"Код языка: {pack.Code} · название: {pack.DisplayName} · версия пакета: {pack.Version}") + Environment.NewLine
            + Loc.Tr($"Переведено строк из исходных: {cov.CoveredKeys} из {cov.TotalSourceKeys}; не переведено: {cov.MissingKeyCount} (при отсутствии ключа интерфейс показывает исходную русскую строку).")
            + (installIssues.Count > 0 ? Environment.NewLine + Loc.Tr("Для установки требуется исправить: ") + string.Join("; ", installIssues) : "")
            + Environment.NewLine + Environment.NewLine
            + Loc.Tr("Граница версии: основной переключатель языка интерфейса остаётся RU/EN. Этот пакет проверен по тем же правилам, что и LanguagePacks.Register, но язык вашего интерфейса сейчас не изменялся.");

        MessageBox.Show(this, report, Loc.Tr("Проверка языкового пакета"), MessageBoxButtons.OK,
            installIssues.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        LogS(Loc.Tr("Проверен файл языкового пакета ") + path + Loc.Tr($": {pack.Code}, покрыто {cov.CoveredKeys} из {cov.TotalSourceKeys}, ошибок схемы 0."));
    }
}
