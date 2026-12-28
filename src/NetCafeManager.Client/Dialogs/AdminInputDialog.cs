using System.Text.Json;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Dialogs;

internal sealed class AdminInputDialog : Form
{
    private readonly TableLayoutPanel _fields = new()
    {
        Dock = DockStyle.Fill,
        AutoScroll = true,
        ColumnCount = 1,
        Padding = new Padding(18)
    };

    public AdminInputDialog(string title, string acceptText = "Lưu")
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(470, 500);
        MinimizeBox = false;
        MaximizeBox = false;

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 58,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(10)
        };
        var save = new Button
        {
            Text = acceptText,
            DialogResult = DialogResult.OK,
            AutoSize = true
        };
        var cancel = new Button
        {
            Text = "Hủy",
            DialogResult = DialogResult.Cancel,
            AutoSize = true
        };
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        Controls.Add(_fields);
        Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = cancel;
    }

    public TextBox AddText(
        string label,
        string value = "",
        bool isPassword = false)
    {
        var input = new TextBox
        {
            Text = value,
            UseSystemPasswordChar = isPassword,
            Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 10.5f)
        };
        AddField(label, input);
        return input;
    }

    public NumericUpDown AddNumber(
        string label,
        decimal value,
        decimal minimum,
        decimal maximum,
        int decimalPlaces)
    {
        var input = new NumericUpDown
        {
            Minimum = minimum,
            Maximum = maximum,
            Value = Math.Clamp(value, minimum, maximum),
            DecimalPlaces = decimalPlaces,
            ThousandsSeparator = true,
            Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 10.5f)
        };
        AddField(label, input);
        return input;
    }

    /// <summary>Dòng giải thích ngay dưới ô vừa thêm.</summary>
    public Label AddNote()
    {
        var note = new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI", 9f),
            ForeColor = Theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 12)
        };
        AddControl(note);
        return note;
    }

    public CheckBox AddCheck(string label, bool value)
    {
        var input = new CheckBox
        {
            Text = label,
            Checked = value,
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 12)
        };
        AddControl(input);
        return input;
    }

    public ComboBox AddCombo<T>(
        string label,
        IEnumerable<T> values,
        Func<T, string> display)
        where T : notnull
    {
        var input = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 10.5f),
            FormattingEnabled = true // nếu tắt, sự kiện Format không chạy và ô hiện giá trị nội bộ
        };
        foreach (T value in values)
        {
            input.Items.Add(value);
        }
        input.Format += (_, eventArgs) =>
        {
            if (eventArgs.ListItem is T item)
            {
                eventArgs.Value = display(item);
            }
        };
        if (input.Items.Count > 0) input.SelectedIndex = 0;
        AddField(label, input);
        return input;
    }

    /// <summary>Ô ngày giờ chỉ dùng được khi đã đánh dấu; Enabled cho biết có hẹn hay không.</summary>
    public DateTimePicker AddMoment(string question, DateTime suggestion)
    {
        CheckBox wanted = AddCheck(question, false);
        var input = new DateTimePicker
        {
            Format = DateTimePickerFormat.Custom,
            CustomFormat = "HH:mm  dd/MM/yyyy",
            Value = suggestion,
            Enabled = false,
            Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 10.5f)
        };
        wanted.CheckedChanged += (_, _) => input.Enabled = wanted.Checked;
        AddControl(input);
        return input;
    }

    public CheckedListBox AddCheckedList<T>(
        string label,
        IEnumerable<T> values,
        Func<T, string> display)
        where T : notnull
    {
        var input = new CheckedListBox
        {
            CheckOnClick = true,
            IntegralHeight = false,
            Height = 150,
            Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 10f),
            FormattingEnabled = true
        };
        input.Format += (_, eventArgs) =>
        {
            if (eventArgs.ListItem is T item)
            {
                eventArgs.Value = display(item);
            }
        };
        foreach (T value in values)
        {
            input.Items.Add(value);
        }
        AddField(label, input);
        return input;
    }

    private void AddField(string label, Control input)
    {
        AddControl(new Label
        {
            Text = label,
            AutoSize = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Margin = new Padding(0, 4, 0, 3)
        });
        input.Margin = new Padding(0, 0, 0, 12);
        AddControl(input);
    }

    private void AddControl(Control control)
    {
        int row = _fields.RowCount++;
        _fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _fields.Controls.Add(control, 0, row);
    }
}
