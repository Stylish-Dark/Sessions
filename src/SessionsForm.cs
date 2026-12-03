namespace WindowsSessions;

internal sealed class SessionsForm : Form
{
    private readonly SessionManager manager;
    private readonly ListView rows = new();
    private readonly Label feedback = new();
    private readonly NotifyIcon tray = new();
    private readonly FlowLayoutPanel commands = new();
    private readonly Button create, open, rename, save, close, delete, refresh;
    private readonly ToolStripMenuItem recover = new("Restore Last Save");
    private readonly ToolStripMenuItem exit = new("Exit");
    private bool busy;
    private bool exiting;

    public SessionsForm(SessionManager manager)
    {
        this.manager = manager;
        Text = "Windows Sessions";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(655, 355);
        MinimumSize = new Size(530, 285);
        AutoScaleMode = AutoScaleMode.Dpi;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        rows.Dock = DockStyle.Fill;
        rows.View = View.Details;
        rows.FullRowSelect = true;
        rows.MultiSelect = false;
        rows.HideSelection = false;
        rows.Columns.Add("Session", 350);
        rows.Columns.Add("Status", 165);
        rows.SelectedIndexChanged += (_, _) => UpdateActions();
        rows.ItemActivate += (_, _) => open?.PerformClick();
        rows.ContextMenuStrip = new ContextMenuStrip();
        rows.ContextMenuStrip.Items.Add(recover);
        recover.Click += async (_, _) => await WithSelection(manager.Recover, "Saved state restored");
        layout.Controls.Add(rows, 0, 0);

        commands.Dock = DockStyle.Fill;
        commands.AutoSize = true;
        commands.WrapContents = true;
        commands.Padding = new Padding(0, 5, 0, 0);
        layout.Controls.Add(commands, 0, 1);

        create = Add("New", () => Run(() =>
        {
            var name = EnterName("");
            if (name is not null) manager.New(name);
            return Task.CompletedTask;
        }, "Ready"));
        open = Add("Open", () => WithSelection(manager.Open, "Session opened"));
        rename = Add("Rename", () => WithSelection(row =>
        {
            var name = EnterName(row.Name);
            if (name is not null) manager.Rename(row, name);
            return Task.CompletedTask;
        }, "Ready"));
        save = Add("Save", () => WithSelection(row => manager.Save(row, false), "Session saved"));
        close = Add("Save && Close", () => Selected is { } row ? Run(async () =>
        {
            bool closed = await manager.Save(row, true, ConfirmBrowserClose);
            feedback.Text = closed ? "Session saved and closed" : "Close cancelled";
        }, null) : Task.CompletedTask);
        delete = Add("Delete Save", () => WithSelection(row =>
        {
            if (MessageBox.Show(this, $"Delete the saved state for “{row.Name}”?", Text,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                manager.Delete(row);
            return Task.CompletedTask;
        }, "Ready"));
        refresh = Add("Refresh", () => Run(() => Task.CompletedTask, "Ready"));

        feedback.Dock = DockStyle.Fill;
        feedback.AutoSize = true;
        feedback.Padding = new Padding(0, 5, 0, 2);
        layout.Controls.Add(feedback, 0, 2);

        tray.Icon = SystemIcons.Application;
        tray.Text = Text;
        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Show Windows Sessions", null, (_, _) => ShowManager());
        tray.ContextMenuStrip.Items.Add("Browser Setup", null, (_, _) => SetupBrowser());
        tray.ContextMenuStrip.Items.Add(exit);
        tray.DoubleClick += (_, _) => ShowManager();
        tray.Visible = true;
        exit.Click += (_, _) => { if (!busy) { exiting = true; Close(); } };
        Shown += (_, _) => RefreshRows();
        FormClosing += (_, eventArgs) =>
        {
            if (eventArgs.CloseReason == CloseReason.UserClosing && !exiting)
            {
                eventArgs.Cancel = true;
                Hide();
            }
        };
        FormClosed += (_, _) =>
        {
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            rows.ContextMenuStrip?.Dispose();
            tray.Dispose();
        };
        UpdateActions();
    }

    private DesktopRow? Selected =>
        rows.SelectedItems.Count == 1 ? (DesktopRow)rows.SelectedItems[0].Tag! : null;

    private Button Add(string label, Func<Task> action)
    {
        var button = new Button { Text = label, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(5, 0, 5, 0) };
        button.Click += async (_, _) => await action();
        commands.Controls.Add(button);
        return button;
    }

    private void ShowManager()
    {
        RecreateManagerWindowOnCurrentDesktop();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Show();
        Activate();
        if (!busy) RefreshRows();
    }

    private void RecreateManagerWindowOnCurrentDesktop(bool duringOperation = false)
    {
        // Win32 assigns a newly created HWND to the current native desktop.
        // The tray icon belongs to a separate message window.
        if (!IsHandleCreated || busy && !duringOperation) return;
        try
        {
            using var desktops = new VirtualDesktops();
            if (!desktops.OnCurrentDesktop(Handle))
            {
                Hide();
                RecreateHandle();
            }
        }
        catch (Exception error) when (error is PlatformNotSupportedException or System.Runtime.InteropServices.COMException)
        {
            feedback.Text = error.Message;
        }
    }

    private Task WithSelection(Func<DesktopRow, Task> action, string done) =>
        Selected is { } row ? Run(() => action(row), done) : Task.CompletedTask;

    private async Task Run(Func<Task> action, string? done)
    {
        if (busy) return;
        busy = true;
        feedback.Text = "Working…";
        UpdateActions();
        try
        {
            await action();
            if (done is not null) feedback.Text = done;
        }
        catch (Exception error)
        {
            feedback.Text = error.Message.Split('\n')[0];
            ReopenForMessage(error.Message);
        }
        finally
        {
            busy = false;
            RefreshRows();
        }
    }

    private void SetupBrowser()
    {
        if (busy) return;
        try
        {
            var folder = BrowserWire.RegisterHost();
            ReopenForMessage($"In your browser's extensions settings, enable Developer mode and load this folder as an unpacked extension:{Environment.NewLine}{Environment.NewLine}{folder}");
        }
        catch (Exception error)
        {
            ReopenForMessage(error.Message);
        }
    }

    private bool ConfirmBrowserClose()
    {
        RecreateManagerWindowOnCurrentDesktop(duringOperation: true);
        if (!Visible) Show();
        Activate();
        return MessageBox.Show(this,
            "Browser tabs reopen from their addresses. Save page drafts and finish uploads, downloads or ongoing work before closing. Navigation history and Opera workspace assignments are unavailable.",
            Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK;
    }

    private void ReopenForMessage(string message)
    {
        RecreateManagerWindowOnCurrentDesktop(duringOperation: true);
        if (!Visible) Show();
        Activate();
        MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void RefreshRows()
    {
        var selected = Selected;
        try
        {
            var current = manager.List();
            rows.BeginUpdate();
            try
            {
                rows.Items.Clear();
                foreach (var row in current)
                {
                    var item = new ListViewItem([row.Name, row.State]) { Tag = row };
                    rows.Items.Add(item);
                    if ((selected?.Session is { } old && row.Session?.Id == old.Id) ||
                        (selected?.Desktop is { } prior && row.Desktop?.Id == prior.Id))
                        item.Selected = true;
                }
                if (rows.SelectedItems.Count == 0 && rows.Items.Count != 0)
                    rows.Items[0].Selected = true;
            }
            finally { rows.EndUpdate(); }
        }
        catch (Exception error)
        {
            rows.Items.Clear();
            feedback.Text = error.Message;
        }
        UpdateActions();
    }

    private void UpdateActions()
    {
        var row = Selected;
        bool available = !busy && row is not null;
        create.Enabled = refresh.Enabled = !busy;
        exit.Enabled = !busy;
        open.Enabled = rename.Enabled = available;
        open.Text = row?.Desktop is not null && row.Session?.RestorePending == true ? "Retry Restore" : "Open";
        save.Enabled = close.Enabled = available && row?.Desktop is not null && row.Session?.RestorePending != true;
        delete.Enabled = recover.Enabled = available && row?.Session is not null;
    }

    private string? EnterName(string original)
    {
        using var dialog = new Form
        {
            Text = original.Length == 0 ? "New session" : "Rename session",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            ShowInTaskbar = false,
            MinimizeBox = false,
            MaximizeBox = false,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(345, 96)
        };
        var name = new TextBox { Text = original, MaxLength = 120, Left = 12, Top = 12, Width = 321 };
        var accept = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 168, Top = 53, Enabled = !string.IsNullOrWhiteSpace(original) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 258, Top = 53 };
        name.TextChanged += (_, _) => accept.Enabled = !string.IsNullOrWhiteSpace(name.Text);
        dialog.Controls.AddRange([name, accept, cancel]);
        dialog.AcceptButton = accept;
        dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => { name.Select(); name.SelectAll(); };
        return dialog.ShowDialog(this) == DialogResult.OK ? name.Text.Trim() : null;
    }
}
