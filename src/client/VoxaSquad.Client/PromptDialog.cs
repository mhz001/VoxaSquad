namespace VoxaSquad.Client;

/// <summary>Мини-диалог ввода строки (без Microsoft.VisualBasic).</summary>
public sealed class PromptDialog : Form
{
    private readonly TextBox _box = new();

    private PromptDialog(string title, string prompt, string initial)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(360, 110);

        var label = new Label { Text = prompt, AutoSize = true, Location = new Point(12, 14) };
        _box.Text = initial;
        _box.Location = new Point(12, 38);
        _box.Width = 336;

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(180, 72), Width = 80 };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Location = new Point(268, 72), Width = 80 };

        Controls.Add(label);
        Controls.Add(_box);
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    public static string? Ask(IWin32Window owner, string title, string prompt, string initial)
    {
        using var dlg = new PromptDialog(title, prompt, initial);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg._box.Text : null;
    }
}