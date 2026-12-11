namespace PhenixScaleSync;

public sealed class MainForm : Form
{
    AppConfig _cfg;
    SyncPlan? _plan;
    bool _busy;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly System.Windows.Forms.Timer _timer = new();
    DateTime? _nextAuto;

    readonly Button _preview = new() { Text = "1. Preview changes", AutoSize = true };
    readonly Button _apply = new() { Text = "2. Update scales", AutoSize = true, Enabled = false };
    readonly Button _undo = new() { Text = "Undo last update", AutoSize = true };
    readonly CheckBox _fullReload = new() { Text = "Full Phenix reload", AutoSize = true };
    readonly ComboBox _filter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly Label _status = new() { AutoSize = true, Padding = new Padding(4) };
    readonly Label _summary = new() { AutoSize = true, MaximumSize = new Size(1100, 0), Padding = new Padding(4) };
    readonly Label _autoLabel = new() { AutoSize = true, Padding = new Padding(4), ForeColor = Color.DimGray };
    readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells,
    };
    readonly ListBox _warnings = new() { Dock = DockStyle.Fill, HorizontalScrollbar = true };
    readonly TextBox _log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    readonly NotifyIcon _tray = new() { Text = "Phenix → Scales price sync", Icon = SystemIcons.Application, Visible = true };

    public MainForm(AppConfig cfg)
    {
        _cfg = cfg;
        Text = "Phenix → Mettler Toledo scales – price sync";
        Width = 1200; Height = 800; StartPosition = FormStartPosition.CenterScreen;

        _filter.Items.AddRange(["Show: changes only", "Show: all PLUs", "Show: not in Phenix", "Show: skipped"]);
        _filter.SelectedIndex = 0;

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        top.Controls.AddRange([_preview, _apply, _fullReload, _filter, _undo, _status]);
        var info = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown };
        info.Controls.AddRange([_summary, _autoLabel]);

        var bottomTabs = new TabControl { Dock = DockStyle.Fill };
        bottomTabs.TabPages.Add(new TabPage("Warnings") { Controls = { _warnings } });
        bottomTabs.TabPages.Add(new TabPage("Log") { Controls = { _log } });
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 430 };
        split.Panel1.Controls.Add(_grid);
        split.Panel2.Controls.Add(bottomTabs);

        var syncPage = new TabPage("Sync");
        syncPage.Controls.Add(split); syncPage.Controls.Add(info); syncPage.Controls.Add(top);
        var settings = new SettingsPanel(_cfg);
        settings.Saved += c => { _cfg = c; _plan = null; _apply.Enabled = false; _grid.Rows.Clear(); ScheduleAuto(); };
        var settingsPage = new TabPage("Settings"); settingsPage.Controls.Add(settings);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(syncPage); tabs.TabPages.Add(settingsPage);
        Controls.Add(tabs);
        if (_cfg.Validate(false).Count > 0) tabs.SelectedTab = settingsPage;

        SetupGrid();
        Log.Line += l => BeginInvokeSafe(() => { _log.AppendText(l + Environment.NewLine); });
        _preview.Click += async (_, _) => await PreviewAsync();
        _apply.Click += async (_, _) => await ApplyAsync();
        _undo.Click += async (_, _) => await UndoAsync();
        _filter.SelectedIndexChanged += (_, _) => FillGrid();
        _grid.CurrentCellDirtyStateChanged += (_, _) => { if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _grid.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == 0 && _grid.Rows[e.RowIndex].Tag is PlanRow r && r.Status == RowStatus.LargeChange)
            { r.Approved = (bool)(_grid.Rows[e.RowIndex].Cells[0].Value ?? false); UpdateApplyButton(); }
        };

        _tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
        _tray.ContextMenuStrip = new ContextMenuStrip();
        _tray.ContextMenuStrip.Items.Add("Open", null, (_, _) => { Show(); WindowState = FormWindowState.Normal; });
        _tray.ContextMenuStrip.Items.Add("Exit", null, (_, _) => { _tray.Visible = false; Application.Exit(); });
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized && _cfg.AutoSync) Hide(); };
        FormClosing += (_, e) =>
        {
            if (_busy && e.CloseReason == CloseReason.UserClosing &&
                MessageBox.Show(this, "A sync is running. Close anyway?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                e.Cancel = true;
            else _tray.Visible = false;
        };

        _timer.Interval = 15_000;
        _timer.Tick += async (_, _) => await AutoTickAsync();
        _timer.Start();
        ScheduleAuto();
        RefreshUndo();
        Log.Info("Phenix scale price sync started.");
    }

    void BeginInvokeSafe(Action a) { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }

    void SetupGrid()
    {
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Approve", Width = 60 });
        foreach (var h in new[] { "Status", "PLU", "Item no", "Scale Manager name", "Unit", "Scale price", "New price", "Phenix code", "Phenix name", "Phenix price/kg", "Note" })
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = h, ReadOnly = true });
    }

    void FillGrid()
    {
        _grid.Rows.Clear();
        if (_plan == null) return;
        IEnumerable<PlanRow> rows = _filter.SelectedIndex switch
        {
            1 => _plan.Rows,
            2 => _plan.Rows.Where(r => r.Status == RowStatus.NotInPhenix),
            3 => _plan.Rows.Where(r => r.Status is RowStatus.UnsupportedUnit or RowStatus.ReadOnly),
            _ => _plan.Rows.Where(r => r.Status is RowStatus.Change or RowStatus.LargeChange),
        };
        foreach (var r in rows)
        {
            int i = _grid.Rows.Add(r.Status == RowStatus.LargeChange ? r.Approved : r.Status == RowStatus.Change,
                r.Status switch { RowStatus.Change => "Update", RowStatus.LargeChange => "LARGE change", RowStatus.Unchanged => "Same", RowStatus.NotInPhenix => "Not in Phenix", RowStatus.UnsupportedUnit => "Skipped (unit)", _ => "Skipped (read-only)" },
                r.Plu.PluNo, r.Plu.ItemNo, r.Plu.Name, r.Plu.PriceUnit, r.Plu.UnitPrice.ToString("0.####"), r.NewPrice?.ToString("0.####") ?? "",
                r.Phenix?.Code ?? "", r.Phenix?.Name ?? "", r.Phenix?.KgPrice.ToString("0.####") ?? "", r.Note);
            var row = _grid.Rows[i];
            row.Tag = r;
            row.Cells[0].ReadOnly = r.Status != RowStatus.LargeChange;
            if (r.Status == RowStatus.LargeChange) row.DefaultCellStyle.BackColor = Color.MistyRose;
            else if (r.Status == RowStatus.Change) row.DefaultCellStyle.BackColor = Color.Honeydew;
        }
    }

    void UpdateApplyButton()
    {
        int n = _plan?.Rows.Count(r => r.WillWrite) ?? 0;
        _apply.Text = $"2. Update scales ({n})";
        _apply.Enabled = !_busy && n > 0;
    }

    void RefreshUndo()
    {
        var d = SyncEngine.LastUndoableDescription();
        _undo.Enabled = !_busy && d != null;
        _undo.Text = d == null ? "Undo last update" : $"Undo last update ({d})";
    }

    void SetBusy(bool b)
    {
        _busy = b; _preview.Enabled = !b; _fullReload.Enabled = !b;
        UpdateApplyButton(); RefreshUndo();
        UseWaitCursor = b;
    }

    IProgress<string> Progress => new Progress<string>(s => _status.Text = s);

    async Task PreviewAsync(bool automatic = false)
    {
        if (!await _gate.WaitAsync(0)) return;
        SetBusy(true);
        try
        {
            _status.ForeColor = SystemColors.ControlText;
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            _plan = await new SyncEngine(_cfg).BuildPlanAsync(_fullReload.Checked, Progress, cts.Token);
            _fullReload.Checked = false;
            _summary.Text = _plan.Summary;
            _warnings.Items.Clear();
            foreach (var w in _plan.Warnings) _warnings.Items.Add(w);
            FillGrid();
            _status.Text = $"Preview ready ({_plan.CreatedAt:HH:mm:ss}). Nothing has been written yet.";
            if (!automatic) Log.Info("Preview: " + _plan.Summary);
        }
        catch (Exception ex)
        {
            _plan = null; _grid.Rows.Clear();
            _status.ForeColor = Color.Firebrick; _status.Text = "Preview failed: " + ex.Message;
            Log.Error("Preview failed: " + ex.Message);
        }
        finally { SetBusy(false); _gate.Release(); }
    }

    async Task ApplyAsync()
    {
        if (_plan == null) return;
        if (DateTime.Now - _plan.CreatedAt > TimeSpan.FromMinutes(10))
        { MessageBox.Show(this, "This preview is more than 10 minutes old. Run the preview again first.", Text); return; }
        int n = _plan.Rows.Count(r => r.WillWrite);
        if (MessageBox.Show(this, $"Write {n} new prices to Scale Manager and send them to the scales?", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        await RunApplyAsync(_plan);
    }

    async Task RunApplyAsync(SyncPlan plan)
    {
        if (!await _gate.WaitAsync(0)) return;
        SetBusy(true);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(Math.Max(5, _cfg.SendResultTimeoutMinutes + 5)));
            var msg = await new SyncEngine(_cfg).ApplyAsync(plan, Progress, cts.Token);
            _status.ForeColor = msg.Contains("succeeded.") || msg.StartsWith("No price") ? Color.DarkGreen : Color.DarkOrange;
            _status.Text = msg;
            if (!Visible) _tray.ShowBalloonTip(5000, "Scale prices", msg, ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _status.ForeColor = Color.Firebrick; _status.Text = "Update failed: " + ex.Message;
            Log.Error("Update failed: " + ex.Message);
            if (!Visible) _tray.ShowBalloonTip(8000, "Scale prices – update failed", ex.Message, ToolTipIcon.Error);
        }
        finally { _plan = null; _grid.Rows.Clear(); SetBusy(false); _gate.Release(); }
    }

    async Task UndoAsync()
    {
        var d = SyncEngine.LastUndoableDescription();
        if (d == null) return;
        if (MessageBox.Show(this, $"Put back the prices from before the update of {d} and send them to the scales?", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        if (!await _gate.WaitAsync(0)) return;
        SetBusy(true);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(Math.Max(5, _cfg.SendResultTimeoutMinutes + 5)));
            var msg = await new SyncEngine(_cfg).UndoLastAsync(Progress, cts.Token);
            _status.ForeColor = Color.DarkGreen; _status.Text = msg; Log.Info(msg);
        }
        catch (Exception ex) { _status.ForeColor = Color.Firebrick; _status.Text = "Undo failed: " + ex.Message; Log.Error("Undo failed: " + ex.Message); }
        finally { _plan = null; _grid.Rows.Clear(); SetBusy(false); _gate.Release(); }
    }

    void ScheduleAuto()
    {
        _nextAuto = _cfg.AutoSync && _cfg.Validate(true).Count == 0 ? DateTime.Now.AddMinutes(1) : null;
        _autoLabel.Text = _cfg.AutoSync
            ? (_nextAuto == null ? "Automatic sync is ON but settings are incomplete." : $"Automatic sync every {_cfg.AutoSyncMinutes} min. Next: {_nextAuto:HH:mm}. Large changes are never applied automatically.")
            : "Automatic sync is off (turn it on in Settings).";
    }

    async Task AutoTickAsync()
    {
        if (_nextAuto == null || DateTime.Now < _nextAuto || _busy) return;
        _nextAuto = DateTime.Now.AddMinutes(_cfg.AutoSyncMinutes);
        _autoLabel.Text = $"Automatic sync every {_cfg.AutoSyncMinutes} min. Next: {_nextAuto:HH:mm}. Large changes are never applied automatically.";
        await PreviewAsync(automatic: true);
        var plan = _plan;
        if (plan == null) return;
        int large = plan.Rows.Count(r => r.Status == RowStatus.LargeChange);
        if (large > 0) Log.Warn($"Automatic sync: {large} large price changes were NOT applied. Open the app, preview, and approve them if they are right.");
        if (plan.Rows.Any(r => r.WillWrite)) await RunApplyAsync(plan);
    }
}
