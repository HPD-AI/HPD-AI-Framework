namespace HPD.Agent.ToolHarness.Computer.Windows.Fixture;

/// <summary>One window of known controls, or with --acts one that says what reached it; it stays open until killed.</summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(args is ["--acts"] ? Acts() : Build());
    }

    /// <summary>What a batch does to an app, told by the app: "Said: " and what arrived.</summary>
    private static Form Acts()
    {
        var form = new Form { Text = "Acts fixture", Width = 720, Height = 640, StartPosition = FormStartPosition.Manual, Location = new Point(60, 40) };
        var said = new Label { Text = "Said: ready", AutoSize = true };
        void Say(string what) => said.Text = said.AccessibleName = "Said: " + what;
        string Told(string text) => text.Replace("\r", "").Replace('\n', '|').Replace('\t', '>') is var t && t.Length > 80 ? $"{t.Length} characters ending {t[^4..]}" : t;
        string Held() => Control.ModifierKeys switch { Keys.None => "plain", Keys.Control => "ctrl", Keys.Shift => "shift", var other => other.ToString() };

        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(8) };
        flow.Controls.Add(said);

        // Its handler returns only when the question is answered, and so may the call that pressed it.
        var delete = Named(new Button { Text = "Delete", AutoSize = true }, "Delete");
        delete.Click += (_, _) => Say(MessageBox.Show(form, "Delete everything?", "Acts question", MessageBoxButtons.YesNo) == DialogResult.Yes ? "deleted" : "kept");
        flow.Controls.Add(delete);
        var strip = new ToolStrip { Dock = DockStyle.Top };
        strip.Items.Add(new ToolStripButton("Erase", null, (_, _) => Say(MessageBox.Show(form, "Erase everything?", "Acts question", MessageBoxButtons.YesNo) == DialogResult.Yes ? "erased" : "kept it")));

        var notes = Named(new TextBox { Multiline = true, AcceptsReturn = true, AcceptsTab = true, WordWrap = false, ScrollBars = ScrollBars.Both, MaxLength = 0, Width = 400, Height = 90 }, "Notes");
        notes.TextChanged += (_, _) => Say("notes " + Told(notes.Text));
        flow.Controls.Add(notes);
        var rich = Named(new RichTextBox { AcceptsTab = true, Width = 400, Height = 70 }, "Rich");
        rich.TextChanged += (_, _) => Say("rich " + Told(rich.Text));
        flow.Controls.Add(rich);

        var list = Named(new ListBox { SelectionMode = SelectionMode.MultiExtended, Width = 200, Height = 100 }, "Items");
        list.Items.AddRange(["Item 1", "Item 2", "Item 3", "Item 4", "Item 5"]);
        list.SelectedIndexChanged += (_, _) => Say("items " + string.Join(",", list.SelectedIndices.Cast<int>().Select(i => i + 1)));
        flow.Controls.Add(list);

        var pad = Named(new Panel { Width = 300, Height = 120, BackColor = Color.LightSteelBlue, BorderStyle = BorderStyle.FixedSingle }, "Pad");
        pad.MouseUp += (_, e) => Say($"released {Held()}");
        pad.MouseWheel += (_, e) => Say($"wheel {(e.Delta < 0 ? "down" : "up")} {Held()}");
        pad.MouseEnter += (_, _) => pad.Focus();
        flow.Controls.Add(pad);

        form.Controls.Add(flow);
        form.Controls.Add(strip);
        return form;
    }

    private static T Named<T>(T control, string name) where T : Control
    {
        control.AccessibleName = name;
        return control;
    }

    private static Form Build()
    {
        var form = new Form { Text = "HPD A11y Fixture", Width = 900, Height = 720, StartPosition = FormStartPosition.Manual, Location = new Point(40, 40) };

        // The menu the Act menu walk drives: Open and File > Recent > Report.txt say they ran in the status line.
        var status = new Label { Text = "Fixture status: ready", AutoSize = true };
        var menu = new MenuStrip();
        var file = new ToolStripMenuItem("File");
        file.DropDownItems.Add(new ToolStripMenuItem("Open", null, (_, _) => status.Text = "Fixture status: opened"));
        var recent = new ToolStripMenuItem("Recent");
        recent.DropDownItems.Add(new ToolStripMenuItem("Report.txt", null, (_, _) => status.Text = "Fixture status: opened Report.txt"));
        file.DropDownItems.Add(recent);
        file.DropDownItems.Add(new ToolStripMenuItem("Disabled item") { Enabled = false });
        file.DropDownItems.Add(new ToolStripMenuItem("Autosave") { CheckOnClick = true, Checked = true });
        menu.Items.Add(file);
        form.MainMenuStrip = menu;

        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoScroll = true, Padding = new Padding(8) };
        flow.Controls.Add(Named(new Button { Text = "Fixture button", AutoSize = true }, "Fixture button"));
        flow.Controls.Add(Named(new CheckBox { Text = "Fixture toggle", Appearance = Appearance.Button, Checked = true, AutoSize = true }, "Fixture toggle"));
        flow.Controls.Add(Named(new CheckBox { Text = "Fixture checkbox", Checked = true, AutoSize = true }, "Fixture checkbox"));
        var radios = new FlowLayoutPanel { AutoSize = true };
        radios.Controls.Add(Named(new RadioButton { Text = "Fixture radio A", AutoSize = true }, "Fixture radio A"));
        radios.Controls.Add(Named(new RadioButton { Text = "Fixture radio B", Checked = true, AutoSize = true }, "Fixture radio B"));
        flow.Controls.Add(radios);
        flow.SetFlowBreak(radios, true);

        flow.Controls.Add(Named(new TextBox { Text = "hello", Width = 160 }, "Fixture entry"));
        flow.Controls.Add(Named(new TextBox { Text = "s3cret", UseSystemPasswordChar = true, Width = 160 }, "Fixture password"));
        var combo = Named(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 }, "Fixture combo");
        combo.Items.AddRange(["Alpha", "Beta", "Gamma"]);
        combo.SelectedIndex = 1;
        flow.Controls.Add(combo);
        var spin = Named(new NumericUpDown { Minimum = 0, Maximum = 10, Width = 80 }, "Fixture spin");
        flow.Controls.Add(spin);
        flow.SetFlowBreak(spin, true);

        flow.Controls.Add(Named(new TrackBar { Minimum = 0, Maximum = 100, Value = 40, Width = 300, SmallChange = 1 }, "Fixture slider"));
        flow.Controls.Add(Named(new ProgressBar { Minimum = 0, Maximum = 100, Value = 60, Width = 200 }, "Fixture progress"));
        var link = Named(new LinkLabel { Text = "Fixture link", AutoSize = true }, "Fixture link");
        flow.Controls.Add(link);
        flow.SetFlowBreak(link, true);

        var tree = Named(new TreeView { Width = 220, Height = 90 }, "Fixture tree");
        var node = tree.Nodes.Add("Fixture expander");
        node.Nodes.Add("Hidden detail");
        node.Collapse();
        flow.Controls.Add(tree);

        var grid = Named(new DataGridView { Width = 320, Height = 120, ReadOnly = true, AllowUserToAddRows = false, RowHeadersVisible = false }, "Fixture table");
        grid.Columns.Add("Name", "Name");
        grid.Columns.Add("Value", "Value");
        grid.Rows.Add("Row one", "1");
        grid.Rows.Add("Row two", "2");
        grid.Rows.Add("Row three", "3");
        flow.Controls.Add(grid);

        var tabs = Named(new TabControl { Width = 260, Height = 90 }, "Fixture tabs");
        var one = new TabPage("Tab one");
        one.Controls.Add(new Label { Text = "First page", AutoSize = true });
        var two = new TabPage("Tab two");
        two.Controls.Add(new Label { Text = "Second page", AutoSize = true });
        tabs.TabPages.Add(one);
        tabs.TabPages.Add(two);
        flow.Controls.Add(tabs);
        flow.SetFlowBreak(tabs, true);

        flow.Controls.Add(Named(new Label { Text = "Fixture static text", AutoSize = true }, "Fixture static text"));
        flow.Controls.Add(status);
        flow.SetFlowBreak(status, true);

        // Look-alikes: a Remove button per item, all named the same. Removing one shifts the others into its place.
        foreach (var item in new[] { "Item one", "Item two", "Item three" })
        {
            var label = new Label { Text = item, AutoSize = true };
            var remove = new Button { Text = "Remove", AutoSize = true };
            remove.Click += (_, _) => { flow.Controls.Remove(label); flow.Controls.Remove(remove); status.Text = $"Fixture status: removed {item}"; };
            flow.Controls.Add(label);
            flow.Controls.Add(remove);
        }

        form.Controls.Add(flow);
        form.Controls.Add(menu);
        return form;
    }
}
