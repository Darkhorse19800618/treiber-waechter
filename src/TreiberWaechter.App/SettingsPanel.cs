using TreiberWaechter.Core;

namespace TreiberWaechter.App;

/// <summary>Einstellungen: Modus (auch je Geräteklasse), Wartezeit, Intervall, Sicherheit, Ausschlüsse.</summary>
internal sealed class SettingsPanel : UserControl
{
    private readonly ComboBox _mode = ModeCombo();
    private readonly NumericUpDown _waitDays = new() { Minimum = 0, Maximum = 90, Width = 70 };
    private readonly NumericUpDown _interval = new() { Minimum = 1, Maximum = 720, Width = 70 };
    private readonly NumericUpDown _battery = new() { Minimum = 0, Maximum = 100, Width = 70 };
    private readonly NumericUpDown _batteryInstall = new() { Minimum = 10, Maximum = 100, Width = 70 };
    private readonly CheckBox _restorePoint = new() { Text = "Ohne Wiederherstellungspunkt nichts installieren (empfohlen)", AutoSize = true };
    private readonly CheckBox _metered = new() { Text = "Bei getakteten Verbindungen (z. B. Mobilfunk) nicht laden", AutoSize = true };
    private readonly CheckBox _preferPc = new() { Text = "Notebook: Treiber des PC-Herstellers (Lenovo, Dell, HP, ASUS) bevorzugen, auch wenn sie älter sind", AutoSize = true };
    private readonly CheckBox _autoUpdate = new() { Text = "Treiber-Wächter selbst aktuell halten (empfohlen)", AutoSize = true };
    private readonly Button _updateNow = new() { Text = "Jetzt nach neuer Version suchen", AutoSize = true };
    private readonly Label _updateInfo = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly Button _licenses = new() { Text = "Lizenzen und Bedingungen", AutoSize = true };
    private readonly DataGridView _classes = new()
    {
        Height = 170, Width = 520, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
    };
    private readonly ListView _exclusions = new() { View = View.Details, FullRowSelect = true, Height = 130, Width = 720, HideSelection = false };
    private readonly Button _removeExclusion = new() { Text = "Ausschluss aufheben", AutoSize = true, Enabled = false };
    private readonly Button _save = new() { Text = "Speichern", AutoSize = true };

    private Settings _current = new();

    public bool Loaded { get; private set; }
    public event Func<Task>? Saved;

    public SettingsPanel()
    {
        AutoScroll = true;
        var classColumn = new DataGridViewTextBoxColumn { HeaderText = "Geräteart", ReadOnly = true, FillWeight = 55 };
        var modeColumn = new DataGridViewComboBoxColumn { HeaderText = "Modus", FillWeight = 45, FlatStyle = FlatStyle.Flat };
        modeColumn.Items.Add("Wie Standard");
        foreach (var m in Enum.GetValues<UpdateMode>()) modeColumn.Items.Add(Texts.Mode(m));
        _classes.Columns.AddRange(classColumn, modeColumn);
        _exclusions.Columns.Add("Gerät", 260);
        _exclusions.Columns.Add("Version", 110);
        _exclusions.Columns.Add("Grund", 330);

        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        layout.Controls.Add(Row("Standard-Modus:", _mode));
        layout.Controls.Add(Row("Neue Treiber erst installieren nach", _waitDays, new Label { Text = "Tagen nach dem ersten Fund (vorher über „Installieren“ selbst freigeben)", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }));
        layout.Controls.Add(Row("Prüfen alle", _interval, new Label { Text = "Stunden", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }));
        layout.Controls.Add(Row("Im Akkubetrieb nicht suchen unter", _battery, new Label { Text = "% Akku", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }));
        layout.Controls.Add(Row("Im Akkubetrieb nur installieren ab", _batteryInstall, new Label { Text = "% Akku", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }));
        layout.Controls.Add(_restorePoint);
        layout.Controls.Add(_metered);
        layout.Controls.Add(_preferPc);
        layout.Controls.Add(_autoUpdate);
        layout.Controls.Add(Row($"Version {Texts.Version}", _updateNow, _updateInfo));
        layout.Controls.Add(_licenses);
        layout.Controls.Add(new Label { Text = "Modus je Geräteart:", AutoSize = true, Padding = new Padding(0, 12, 0, 2), Font = new Font(Font, FontStyle.Bold) });
        layout.Controls.Add(_classes);
        layout.Controls.Add(new Label { Text = "Ausschlüsse:", AutoSize = true, Padding = new Padding(0, 12, 0, 2), Font = new Font(Font, FontStyle.Bold) });
        layout.Controls.Add(_exclusions);
        layout.Controls.Add(_removeExclusion);
        layout.Controls.Add(new Label { Height = 8 });
        layout.Controls.Add(_save);
        Controls.Add(layout);

        _exclusions.SelectedIndexChanged += (_, _) => _removeExclusion.Enabled = _exclusions.SelectedItems.Count == 1;
        _removeExclusion.Click += async (_, _) =>
        {
            if (_exclusions.SelectedItems.Count != 1 || _exclusions.SelectedItems[0].Tag is not Exclusion e) return;
            var r = await ServiceClient.SendAsync(Commands.RemoveExclusion, new ExcludeRequest(e.InstanceId, e.OfferKey));
            if (!r.Ok) Warn(r.Message);
            Loaded = false;
            await LoadAsync(_classNames);
        };
        _updateNow.Click += async (_, _) =>
        {
            var r = await ServiceClient.SendAsync(Commands.UpdateProgram);
            if (r.Ok) _updateInfo.Text = "Suche läuft. Gibt es eine neue Version, startet der Treiber-Wächter gleich neu.";
            else Warn(r.Message);
        };
        _licenses.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Path.Combine(AppContext.BaseDirectory, "lizenzen", "LIZENZEN.txt")) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception ex) { Warn($"Die Lizenztexte ließen sich nicht öffnen: {ex.Message}"); }
        };
        _save.Click += async (_, _) => await SaveAsync();
    }

    private IEnumerable<string> _classNames = [];

    public void ShowProgramUpdate(StatusDto status)
    {
        _updateNow.Enabled = !status.IsBusy;
        if (!status.IsBusy && status.ProgramUpdateMessage is { } m) _updateInfo.Text = m;
    }

    public async Task LoadAsync(IEnumerable<string> deviceClasses)
    {
        _classNames = deviceClasses.Distinct().ToList();
        var settings = await ServiceClient.GetAsync<Settings>(Commands.GetSettings);
        if (settings is null) return;
        _current = settings;
        _mode.SelectedIndex = (int)settings.Mode;
        _waitDays.Value = settings.WaitDays;
        _interval.Value = settings.CheckIntervalHours;
        _battery.Value = settings.MinBatteryPercentForSearch;
        _batteryInstall.Value = Math.Clamp(settings.MinBatteryPercentForInstall, 10, 100);
        _restorePoint.Checked = settings.RequireRestorePoint;
        _metered.Checked = settings.PauseOnMeteredConnection;
        _preferPc.Checked = settings.PreferPcManufacturer;
        _autoUpdate.Checked = settings.AutoUpdateProgram;

        _classes.Rows.Clear();
        foreach (var cls in _classNames.Concat(settings.ModeByClass.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(Texts.DeviceClass))
        {
            var mode = settings.ModeByClass.TryGetValue(cls, out var m) ? Texts.Mode(m) : "Wie Standard";
            var row = _classes.Rows[_classes.Rows.Add(Texts.DeviceClass(cls), mode)];
            row.Tag = cls;
        }

        _exclusions.Items.Clear();
        foreach (var e in settings.Exclusions)
            _exclusions.Items.Add(new ListViewItem([e.DeviceName, e.OfferKey is null ? "alle" : e.Version ?? "eine Version", e.Reason]) { Tag = e });
        Loaded = true;
    }

    private async Task SaveAsync()
    {
        var byClass = new Dictionary<string, UpdateMode>(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in _classes.Rows)
        {
            var text = row.Cells[1].Value as string;
            var mode = Enum.GetValues<UpdateMode>().Cast<UpdateMode?>().FirstOrDefault(m => Texts.Mode(m!.Value) == text);
            if (mode is not null && row.Tag is string cls) byClass[cls] = mode.Value;
        }

        if (!_restorePoint.Checked && _current.RequireRestorePoint &&
            MessageBox.Show(this, "Ohne Wiederherstellungspunkt lässt sich ein Fehler, der Windows nicht mehr starten lässt, schwerer beheben. Trotzdem ausschalten?",
                "Treiber-Wächter", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            _restorePoint.Checked = true;
            return;
        }

        var settings = _current with
        {
            Mode = (UpdateMode)_mode.SelectedIndex,
            WaitDays = (int)_waitDays.Value,
            CheckIntervalHours = (int)_interval.Value,
            MinBatteryPercentForSearch = (int)_battery.Value,
            MinBatteryPercentForInstall = (int)_batteryInstall.Value,
            RequireRestorePoint = _restorePoint.Checked,
            PauseOnMeteredConnection = _metered.Checked,
            PreferPcManufacturer = _preferPc.Checked,
            AutoUpdateProgram = _autoUpdate.Checked,
            ModeByClass = byClass,
        };
        var response = await ServiceClient.SendAsync(Commands.SaveSettings, settings);
        if (!response.Ok)
        {
            Warn(response.Message);
            return;
        }
        _current = settings;
        MessageBox.Show(this, "Einstellungen gespeichert.", "Treiber-Wächter", MessageBoxButtons.OK, MessageBoxIcon.Information);
        if (Saved is not null) await Saved();
    }

    private void Warn(string? message) =>
        MessageBox.Show(this, message, "Treiber-Wächter", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private static ComboBox ModeCombo()
    {
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
        foreach (var m in Enum.GetValues<UpdateMode>()) combo.Items.Add(Texts.Mode(m));
        return combo;
    }

    private static FlowLayoutPanel Row(string label, params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        row.Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        row.Controls.AddRange(controls);
        return row;
    }
}
