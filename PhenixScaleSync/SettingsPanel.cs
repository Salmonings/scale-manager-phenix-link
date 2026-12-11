namespace PhenixScaleSync;

/// <summary>Settings tab. Edits a copy of the config; Save writes it.</summary>
public sealed class SettingsPanel : UserControl
{
    readonly TextBox _host = new() { Width = 200 }, _user = new() { Width = 200 }, _pass = new() { Width = 200, UseSystemPasswordChar = true };
    readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Width = 80 };
    readonly ComboBox _company = new() { Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly ComboBox _branch = new() { Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly TextBox _pattern = new() { Width = 200 }, _kilo = new() { Width = 200 };
    readonly TextBox _smDir = new() { Width = 360 }, _smConn = new() { Width = 360 }, _smUser = new() { Width = 200 }, _smPass = new() { Width = 200, UseSystemPasswordChar = true };
    readonly ComboBox _match = new() { Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly NumericUpDown _offset = new() { Minimum = 0, Maximum = 99999999, Width = 90 };
    readonly NumericUpDown _task = new() { Minimum = 0, Maximum = 999999, Width = 80 };
    readonly NumericUpDown _large = new() { Minimum = 1, Maximum = 1000, Width = 80 };
    readonly CheckBox _auto = new() { Text = "Sync automatically every", AutoSize = true };
    readonly NumericUpDown _autoMin = new() { Minimum = 1, Maximum = 1440, Width = 70 };
    readonly NumericUpDown _fullHours = new() { Minimum = 1, Maximum = 168, Width = 70 };
    readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(700, 0) };

    public event Action<AppConfig>? Saved;
    AppConfig _cfg;

    sealed record Choice(int Id, string Name) { public override string ToString() => $"{Id} – {Name}"; }

    public SettingsPanel(AppConfig cfg)
    {
        _cfg = cfg.Clone();
        Dock = DockStyle.Fill; AutoScroll = true;
        // Order must follow the MatchBy enum: the selected index is cast to it.
        _match.Items.AddRange(["Scale Manager item number = Phenix code", "Scale Manager PLU number = Phenix code", "Scale Manager PLU number + offset = Phenix code"]);
        _match.SelectedIndexChanged += (_, _) => _offset.Enabled = _match.SelectedIndex == (int)MatchBy.PluPlusOffset;

        var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Padding = new Padding(10), Dock = DockStyle.Top };
        void Head(string s) { t.Controls.Add(new Label { Text = s, Font = new Font(Font, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 10, 0, 2) }); t.SetColumnSpan(t.Controls[^1], 2); }
        void Row(string label, Control c) { t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }); t.Controls.Add(c); }
        Control Flow(params Control[] cs) { var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false }; f.Controls.AddRange(cs); return f; }

        var loadCompanies = new Button { Text = "Load companies", AutoSize = true };
        var loadBranches = new Button { Text = "Load branches", AutoSize = true };
        var testPhenix = new Button { Text = "Test Phenix login", AutoSize = true };
        var testSm = new Button { Text = "Test Scale Manager", AutoSize = true };
        var save = new Button { Text = "Save settings", AutoSize = true, Font = new Font(Font, FontStyle.Bold) };

        Head("Phenix server");
        Row("Server address", Flow(_host, new Label { Text = "port", AutoSize = true, Anchor = AnchorStyles.Left }, _port));
        Row("Company", Flow(_company, loadCompanies));
        Row("Branch (prices)", Flow(_branch, loadBranches));
        Row("Username", _user);
        Row("Password", Flow(_pass, testPhenix));
        Head("Weighed items in Phenix");
        Row("Item barcode pattern", Flow(_pattern, new Label { Text = @"(regex; ^\d{6}$ = exactly 6 digits)", AutoSize = true, Anchor = AnchorStyles.Left }));
        Row("Kilo unit name", Flow(_kilo, new Label { Text = "price of this unit = price per kg", AutoSize = true, Anchor = AnchorStyles.Left }));
        Head("Scale Manager");
        Row("Install folder", _smDir);
        Row("DB connection (optional)", Flow(_smConn, new Label { Text = "empty = read from Scale Manager", AutoSize = true, Anchor = AnchorStyles.Left }));
        Row("Match PLUs by", Flow(_match, new Label { Text = "offset", AutoSize = true, Anchor = AnchorStyles.Left }, _offset,
            new Label { Text = "(100000: PLU 1149 = Phenix item 101149)", AutoSize = true, Anchor = AnchorStyles.Left }));
        Row("Send task number", Flow(_task, new Label { Text = "scheduled task in Scale Manager that sends PLUs to the scales", AutoSize = true, Anchor = AnchorStyles.Left }));
        Row("Scale Manager user", _smUser);
        Row("Scale Manager password", Flow(_smPass, testSm));
        Head("Safety and schedule");
        Row("Large change (%)", Flow(_large, new Label { Text = "bigger changes need a tick in the preview; auto-sync skips them", AutoSize = true, Anchor = AnchorStyles.Left }));
        Row("Automatic", Flow(_auto, _autoMin, new Label { Text = "minutes", AutoSize = true, Anchor = AnchorStyles.Left }));
        Row("Full Phenix reload every", Flow(_fullHours, new Label { Text = "hours", AutoSize = true, Anchor = AnchorStyles.Left }));
        t.Controls.Add(new Label()); t.Controls.Add(Flow(save));
        t.Controls.Add(new Label()); t.Controls.Add(_status);
        Controls.Add(t);

        LoadFields();
        // A branch belongs to one company: changing the company clears the branch so a wrong pair cannot be saved.
        _company.SelectedIndexChanged += (_, _) =>
        {
            if (_company.SelectedItem is Choice co && co.Id != _cfg.CompanyId) { _branch.Items.Clear(); _branch.SelectedIndex = -1; }
        };
        loadCompanies.Click += async (_, _) => await Run(async ct =>
        {
            using var c = new PhenixClient(_host.Text, (int)_port.Value);
            var list = await c.CompaniesAsync(ct);
            _company.Items.Clear();
            foreach (var x in list) _company.Items.Add(new Choice(x.id, x.name));
            return $"{list.Count} companies loaded. Pick one, then load branches.";
        });
        loadBranches.Click += async (_, _) => await Run(async ct =>
        {
            if (_company.SelectedItem is not Choice co) return "Pick a company first.";
            using var c = new PhenixClient(_host.Text, (int)_port.Value);
            var list = await c.BranchesAsync(co.Id, ct);
            _branch.Items.Clear();
            foreach (var x in list.OrderBy(b => b.id)) _branch.Items.Add(new Choice(x.id, x.name));
            if (_branch.Items.Count == 1) _branch.SelectedIndex = 0;
            return $"{list.Count} branches loaded.";
        });
        testPhenix.Click += async (_, _) => await Run(async ct =>
        {
            var cfg = ReadFields();
            using var c = new PhenixClient(cfg.PhenixHost, cfg.PhenixPort);
            await c.LoginAsync(cfg.CompanyId, cfg.BranchId, cfg.PhenixUser, cfg.PhenixPassword, ct);
            await c.LogoutAsync();
            return "Phenix login OK.";
        });
        testSm.Click += async (_, _) => await Run(async ct =>
        {
            var cfg = ReadFields();
            var db = new ScaleManagerDb(cfg);
            var plus = await db.ReadPlusAsync(ct);
            var problems = await db.CheckSendSetupAsync(ct);
            return $"Scale Manager database OK ({plus.Count} PLUs). " + (problems.Count == 0 ? "Send task and login OK." : "Problems: " + string.Join(" ", problems));
        });
        save.Click += (_, _) =>
        {
            var cfg = ReadFields();
            var errs = cfg.Validate(forApply: false);
            cfg.Save();
            _cfg = cfg;
            Saved?.Invoke(cfg.Clone());
            _status.ForeColor = errs.Count == 0 ? Color.DarkGreen : Color.DarkOrange;
            _status.Text = errs.Count == 0 ? "Saved." : "Saved, but: " + string.Join(" ", errs);
            Log.Info($"Settings saved (server {cfg.PhenixHost}, company {cfg.CompanyId}, branch {cfg.BranchId} \"{cfg.BranchName}\", match by {cfg.MatchBy}{(cfg.MatchBy == MatchBy.PluPlusOffset ? $" {cfg.PluOffset}" : "")}, task {cfg.SendTaskNo}, auto {cfg.AutoSync}/{cfg.AutoSyncMinutes} min).");
        };
    }

    async Task Run(Func<CancellationToken, Task<string>> f)
    {
        Enabled = false; _status.ForeColor = SystemColors.ControlText; _status.Text = "Working…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var msg = await f(cts.Token);
            _status.ForeColor = msg.Contains("Problems") ? Color.DarkOrange : Color.DarkGreen; _status.Text = msg;
        }
        catch (Exception ex) { _status.ForeColor = Color.Firebrick; _status.Text = ex.Message; }
        finally { Enabled = true; }
    }

    void LoadFields()
    {
        var c = _cfg;
        _host.Text = c.PhenixHost; _port.Value = c.PhenixPort; _user.Text = c.PhenixUser; _pass.Text = c.PhenixPassword;
        _company.Items.Clear(); if (c.CompanyId >= 0) { _company.Items.Add(new Choice(c.CompanyId, c.CompanyName)); _company.SelectedIndex = 0; }
        _branch.Items.Clear(); if (c.BranchId >= 0) { _branch.Items.Add(new Choice(c.BranchId, c.BranchName)); _branch.SelectedIndex = 0; }
        _pattern.Text = c.BarcodePattern; _kilo.Text = c.KiloUnitName;
        _smDir.Text = c.ScaleManagerDir; _smConn.Text = c.ScaleManagerConnectionString;
        _match.SelectedIndex = (int)c.MatchBy;
        _offset.Value = Math.Clamp(c.PluOffset, 0, 99999999); _offset.Enabled = c.MatchBy == MatchBy.PluPlusOffset;
        _task.Value = Math.Clamp(c.SendTaskNo, 0, 999999); _smUser.Text = c.SmUser; _smPass.Text = c.SmPassword;
        _large.Value = Math.Clamp(c.LargeChangePercent, 1, 1000);
        _auto.Checked = c.AutoSync; _autoMin.Value = Math.Clamp(c.AutoSyncMinutes, 1, 1440); _fullHours.Value = Math.Clamp(c.FullReloadHours, 1, 168);
    }

    AppConfig ReadFields()
    {
        var c = _cfg.Clone();
        c.PhenixHost = _host.Text.Trim(); c.PhenixPort = (int)_port.Value; c.PhenixUser = _user.Text.Trim(); c.PhenixPassword = _pass.Text;
        if (_company.SelectedItem is Choice co) { c.CompanyId = co.Id; c.CompanyName = co.Name; }
        if (_branch.SelectedItem is Choice br) { c.BranchId = br.Id; c.BranchName = br.Name; }
        else { c.BranchId = -1; c.BranchName = ""; }
        c.BarcodePattern = _pattern.Text.Trim(); c.KiloUnitName = _kilo.Text.Trim();
        c.ScaleManagerDir = _smDir.Text.Trim(); c.ScaleManagerConnectionString = _smConn.Text.Trim();
        c.MatchBy = (MatchBy)Math.Max(0, _match.SelectedIndex); c.PluOffset = (int)_offset.Value;
        c.SendTaskNo = (int)_task.Value; c.SmUser = _smUser.Text.Trim(); c.SmPassword = _smPass.Text;
        c.LargeChangePercent = _large.Value;
        c.AutoSync = _auto.Checked; c.AutoSyncMinutes = (int)_autoMin.Value; c.FullReloadHours = (int)_fullHours.Value;
        return c;
    }
}
