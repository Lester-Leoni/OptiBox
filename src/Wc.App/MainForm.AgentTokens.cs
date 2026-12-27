using System.Drawing.Drawing2D;
using Wc.Core.Settings;

namespace Wc.App;

/// <summary>Plan v3 S8: GUI section for issuing 5-minute single-use confirmation tokens.
/// Human selects parameters directly (same fields CLI hashes), sees the human-readable command
/// description and computed hash, then clicks to issue. Only SHA-256(token) is stored (DPAPI).</summary>
public sealed partial class MainForm
{
    private WcComboBox _agentPresetBox = null!;
    private TextBox _agentRulesBox = null!;
    private WcCheckBox _agentElevateChk = null!;
    private WcCheckBox _agentPermanentChk = null!;
    private Label _agentHashDescLabel = null!;
    private TextBox _agentTokenOutBox = null!;

    private Control BuildAgentTokenPanel()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            BackColor = UiTheme.Panel,
            Padding = new Padding(10),
            Margin = new Padding(0, 8, 0, 4),
        };
        var tlp = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 6, BackColor = UiTheme.Panel };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        tlp.Controls.Add(UiTheme.StyleHeading(new Label { Text = Loc.Tr("Агентский доступ: одноразовые токены подтверждения (на 5 минут)"), AutoSize = true }), 0, 0);
        tlp.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Как работает безопасная выдача: AI-агент запускает «--cli clean ... --request-token» БЕЗ --yes и получает requestHash. Здесь вы задаёте ТЕ ЖЕ параметры (хеш должен совпасть с requestHash из ответа агента), видите человекочитаемое описание команды и нажимаете кнопку. Токен показывается один раз для копирования; на диске хранится только его SHA-256 в DPAPI. Изменение любого параметра команды делает токен недействительным."),
            AutoSize = true, MaximumSize = new Size(980, 0), UseMnemonic = false, Margin = new Padding(0, 2, 0, 6),
        }, 0, 0), 0, 1);

        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, BackColor = UiTheme.Panel };
        row.Controls.Add(UiTheme.StyleMuted(new Label { Text = Loc.Tr("Пресет:"), AutoSize = true, Margin = new Padding(0, 7, 4, 0) }, 0, 0));
        _agentPresetBox = new WcComboBox { Width = 110, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = Loc.Tr("Пресет токена очистки") };
        _agentPresetBox.Items.AddRange(["safe", "standard", "advanced"]);
        _agentPresetBox.SelectedIndex = 0;
        row.Controls.Add(_agentPresetBox);

        row.Controls.Add(UiTheme.StyleMuted(new Label { Text = Loc.Tr("Правила (--rules, через запятую; пусто = по пресету):"), AutoSize = true, Margin = new Padding(12, 7, 4, 0) }, 0, 0));
        _agentRulesBox = new TextBox { Width = 260, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, BorderStyle = BorderStyle.FixedSingle, Font = UiTheme.Body };
        row.Controls.Add(_agentRulesBox);

        _agentElevateChk = new WcCheckBox { Text = Loc.Tr("через агента (--elevate)"), AutoSize = true, Margin = new Padding(10, 6, 8, 0), ForeColor = UiTheme.Text, Font = UiTheme.Body };
        _agentPermanentChk = new WcCheckBox { Text = Loc.Tr("навсегда (--permanent)"), AutoSize = true, Margin = new Padding(4, 6, 0, 0), ForeColor = UiTheme.Text, Font = UiTheme.Body, Enabled = false };
        _agentElevateChk.CheckedChanged += (_, _) =>
        {
            _agentPermanentChk.Enabled = _agentElevateChk.Checked;
            if (!_agentElevateChk.Checked) _agentPermanentChk.Checked = false;
        };
        row.Controls.Add(_agentElevateChk);
        row.Controls.Add(_agentPermanentChk);
        tlp.Controls.Add(row, 0, 2);

        _agentHashDescLabel = UiTheme.StyleMuted(new Label { AutoSize = true, MaximumSize = new Size(980, 0), UseMnemonic = false, Margin = new Padding(0, 4, 0, 4) }, 0, 0);
        tlp.Controls.Add(_agentHashDescLabel, 0, 3);

        var btnIssue = SysButton(Loc.Tr("Выдать одноразовый токен на 5 минут"), false, WcIconKind.Guard);
        btnIssue.Click += (_, _) => IssueAgentTokenInteractive();
        tlp.Controls.Add(btnIssue, 0, 4);

        _agentTokenOutBox = new TextBox
        {
            ReadOnly = true,
            Dock = DockStyle.Top,
            BackColor = UiTheme.Surface,
            ForeColor = UiTheme.Success,
            Font = UiTheme.Body,
            BorderStyle = BorderStyle.FixedSingle,
            Text = "",
        };
        _agentTokenOutBox.AccessibleName = Loc.Tr("Выданный одноразовый токен (показан для копирования)");
        tlp.Controls.Add(_agentTokenOutBox, 0, 5);

        void RefreshPreview()
        {
            var preset = _agentPresetBox.SelectedItem?.ToString() ?? "safe";
            var hash = CliConfirmationService.ComputeCleanRequestHash(preset, _agentRulesBox.Text, _agentElevateChk.Checked,
                _agentPermanentChk.Checked, whatIf: false);
            _agentHashDescLabel.Text = Loc.Tr("requestHash: ") + hash + Environment.NewLine
                + CliConfirmationService.DescribeCleanRequest(preset, _agentRulesBox.Text, _agentElevateChk.Checked, _agentPermanentChk.Checked, false);
        }
        _agentPresetBox.SelectedIndexChanged += (_, _) => RefreshPreview();
        _agentRulesBox.TextChanged += (_, _) => RefreshPreview();
        _agentElevateChk.CheckedChanged += (_, _) => RefreshPreview();
        _agentPermanentChk.CheckedChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        panel.Controls.Add(tlp);
        return panel;
    }

    private void IssueAgentTokenInteractive()
    {
        var preset = _agentPresetBox.SelectedItem?.ToString() ?? "safe";
        var hash = CliConfirmationService.ComputeCleanRequestHash(preset, _agentRulesBox.Text, _agentElevateChk.Checked,
            _agentPermanentChk.Checked, whatIf: false);
        var desc = CliConfirmationService.DescribeCleanRequest(preset, _agentRulesBox.Text, _agentElevateChk.Checked, _agentPermanentChk.Checked, false);
        var ok = MessageBox.Show(this,
            Loc.Tr("Проверьте параметры перед выдачей токена:\n\n") + desc + "\n\n" + Loc.Tr("requestHash: ") + hash + "\n\n" + Loc.Tr("Токен сработает только на точно такие же аргументы CLI, поглощается после первого использования и истекает через 5 минут. Выдать?"),
            Loc.Tr("Выдача одноразового токена"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1) == DialogResult.Yes;
        if (!ok) return;
        try
        {
            var token = new CliConfirmationService().IssueToken(hash, DateTime.UtcNow);
            _agentTokenOutBox.Text = token;
            SysLog(Loc.Tr("Выдан одноразовый токен для параметров: ") + desc + " (на диске сохранён только SHA-256).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Loc.Tr("Не удалось сохранить хранилище токенов: ") + ex.Message, Loc.Tr("Ошибка токенов"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
