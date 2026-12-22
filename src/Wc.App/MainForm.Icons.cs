using System.Diagnostics;
using Wc.Core.Primitives;

namespace Wc.App;

public sealed partial class MainForm
{
    private const string BlankIconHelp =
        "https://learn.microsoft.com/en-us/troubleshoot/windows-client/shell-experience/application-shortcuts-show-blank-icons";

    private async Task RunIconTaskAsync(IconIntent intent)
    {
        if (_busy || Disposing || IsDisposed) return;
        _busy = true;
        string? result = null;
        bool openingHelp = false;
        try
        {
            string? SelectFile()
            {
                using var picker = CreateIconPicker();
                if (picker.ShowDialog(this) != DialogResult.OK) return null;
                SetHomeResult(Loc.Tr("Проверяем значок…"));
                return picker.FileName;
            }

            bool Approve(IconPreview plan) =>
                !Disposing && !IsDisposed && Visible && ConfirmHomeAction(IconPreviewText(plan));

            var outcome = await new IconRepair().RunAsync(intent, SelectFile, Approve);
            if (Disposing || IsDisposed) return;
            var message = result = IconOutcomeText(outcome);
            SetHomeResult(message);
            if (outcome == IconOutcome.Cancelled || !Visible) return;
            if (outcome != IconOutcome.RefreshRequested)
            {
                MessageBox.Show(this, message, Loc.Tr("Значки Windows"), MessageBoxButtons.OK,
                    outcome is IconOutcome.Shown or IconOutcome.AlreadyVisible
                        ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return;
            }
            // No automatic web request. The guide is separate from the local action.
            var close = TaskDialogButton.Close;
            var help = new TaskDialogButton(Loc.Tr("Инструкция Microsoft в браузере"));
            var page = new TaskDialogPage
            {
                Caption = Loc.Tr("Значки Windows"),
                Heading = message,
                Text = IconHelpText(),
                Buttons = { close, help },
                DefaultButton = close,
                AllowCancel = true
            };
            if (TaskDialog.ShowDialog(this, page) != help) return;
            openingHelp = true;
            using var browser = Process.Start(new ProcessStartInfo(BlankIconHelp) { UseShellExecute = true });
        }
        catch (Exception)
        {
            if (!Disposing && !IsDisposed)
                SetHomeResult((result ?? IconOutcomeText(IconOutcome.Unknown)) +
                    (openingHelp ? " " + Loc.Tr("Не удалось открыть инструкцию Microsoft.") : ""));
        }
        finally { _busy = false; }
    }

    internal static OpenFileDialog CreateIconPicker() => new()
    {
        Title = Loc.Tr("Выберите один локальный файл или ярлык с белым значком"),
        DereferenceLinks = false, Multiselect = false, AddToRecent = false, AddExtension = false,
        RestoreDirectory = true, CheckFileExists = true, CheckPathExists = true
    };

    internal static string IconPreviewText(IconPreview plan)
    {
        if (plan.Intent == IconIntent.ShowHidden)
            return Loc.Tr("Значки скрыты. Показать их на рабочем столе?");
        var lines = new List<string> { Loc.Tr("Обновить значок этого файла в Проводнике?"), plan.Path! };
        if (plan.Target != null) lines.Add(Loc.Tr("Путь из ярлыка найден: ") + plan.Target);
        if (plan.Icon != null) lines.Add(Loc.Tr("Источник значка: ") + plan.Icon);
        lines.Add("");
        lines.Add(Loc.Tr("Файл не запустится. OptiBox не удалит кэш и не перезапустит Проводник."));
        return string.Join(Environment.NewLine, lines);
    }

    internal static string IconOutcomeText(IconOutcome result) => result switch
    {
        IconOutcome.Cancelled => Loc.Tr("Ничего не меняли."),
        IconOutcome.NoLocalShell => Loc.Tr("Откройте OptiBox без прав администратора в своей учётной записи с работающим Проводником."),
        IconOutcome.Managed => Loc.Tr("Значки рабочего стола скрыты политикой Windows."),
        IconOutcome.Hidden => Loc.Tr("Значки скрыты. Сначала нажмите «Показать скрытые»."),
        IconOutcome.AlreadyVisible => Loc.Tr("Значки рабочего стола уже видны."),
        IconOutcome.MissingFile => Loc.Tr("Выбранный файл не найден. Проверьте его расположение."),
        IconOutcome.MissingTarget => Loc.Tr("По сохранённому пути объект не найден. Если ярлык не открывается, проверьте поле «Объект» в его свойствах. Обновление значка не восстановит файл."),
        IconOutcome.MissingIcon => Loc.Tr("Источник значка не найден. Проверьте его в свойствах ярлыка: «Сменить значок»."),
        IconOutcome.Unsupported => Loc.Tr("Подойдёт один файл на локальном диске или обычный ярлык на локальный объект. Сетевые, облачные и специальные ярлыки пропускаем."),
        IconOutcome.Changed => Loc.Tr("Файл, настройки или сеанс изменились. Проверьте заново."),
        IconOutcome.Shown => Loc.Tr("Показ значков рабочего стола включён."),
        IconOutcome.VisibilityNotConfirmed => Loc.Tr("Windows не подтвердила изменение показа значков."),
        IconOutcome.RefreshRequested => Loc.Tr("Проводнику отправлен запрос. Проверьте, появился ли значок."),
        IconOutcome.RequestFailed => Loc.Tr("Windows не подтвердила выполнение запроса. Проверьте результат вручную."),
        _ => Loc.Tr("Не удалось подтвердить состояние значка или доступ к файлу. Запрос не отправлен.")
    };

    internal static string IconHelpText() => Loc.Tr("Если значок всё ещё белый, но файл открывается, возможна проблема кэша. Для его очистки по инструкции Microsoft придётся перезапустить Проводник. Сохраните работу: панель задач временно исчезнет, окна папок могут закрыться.");
}
