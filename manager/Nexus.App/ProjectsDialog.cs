using Nexus.Manager.Launch;

namespace Nexus.App;

/// <summary>
/// Projects the runtime can open in the background (config\projects.json) and their E3D passwords, which go only to
/// the Windows Credential Manager. A password is never shown, logged or written to a file.
/// </summary>
internal sealed class ProjectsDialog : Form
{
    private readonly string runtime;
    private readonly ListBox list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly TextBox name = Field();
    private readonly TextBox project = Field();
    private readonly TextBox mdb = Field();
    private readonly ComboBox module = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox user = Field();
    private readonly ComboBox auth = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label login = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly Label message = new() { Dock = DockStyle.Bottom, Height = 34, ForeColor = Color.FromArgb(120, 124, 130) };
    private readonly Button setPassword = new() { Text = "Guardar contraseña…", AutoSize = true };
    private readonly Button removePassword = new() { Text = "Quitar contraseña", AutoSize = true };
    private string? editing;

    public bool Changed { get; private set; }

    public ProjectsDialog(string runtime)
    {
        this.runtime = runtime;
        Text = "Proyectos y contraseñas";
        Font = new Font("Segoe UI", 9.5f);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ClientSize = new Size(720, 400);
        MinimumSize = new Size(640, 380);
        module.Items.AddRange(["DESIGN", "PARAGON", "DRAW", "ISODRAFT"]);
        auth.Items.AddRange(["password", "windows"]);

        var left = new Panel { Dock = DockStyle.Left, Width = 230, Padding = new Padding(12) };
        var newButton = new Button { Text = "Nuevo", Dock = DockStyle.Bottom, Height = 30 };
        left.Controls.Add(list);
        left.Controls.Add(newButton);

        var form = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(8, 12, 12, 0), AutoScroll = true };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        void Row(string label, Control c)
        {
            form.Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
            form.Controls.Add(c);
        }
        Row("Nombre en Nexus", name);
        Row("Proyecto E3D", project);
        Row("MDB por defecto", mdb);
        Row("Módulo", module);
        Row("Usuario", user);
        Row("Inicio de sesión", auth);
        Row("Contraseña", login);
        var passwordRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        passwordRow.Controls.AddRange([setPassword, removePassword]);
        Row("", passwordRow);
        var save = new Button { Text = "Guardar proyecto", AutoSize = true };
        var delete = new Button { Text = "Borrar proyecto", AutoSize = true };
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Padding = new Padding(0, 12, 0, 0) };
        actions.Controls.AddRange([save, delete]);
        Row("", actions);

        Controls.Add(form);
        Controls.Add(left);
        Controls.Add(message);

        list.Format += (_, e) => { if (e.ListItem is RuntimeProject p) e.Value = p.Name; };
        list.FormattingEnabled = true;
        list.SelectedIndexChanged += (_, _) => Show(list.SelectedItem as RuntimeProject);
        newButton.Click += (_, _) => { list.ClearSelected(); Show(null); name.Focus(); };
        save.Click += (_, _) => Save();
        delete.Click += (_, _) => Delete();
        setPassword.Click += (_, _) => SetPassword();
        removePassword.Click += (_, _) => RemovePassword();
        auth.SelectedIndexChanged += (_, _) => UpdateLogin();
        user.TextChanged += (_, _) => UpdateLogin();
        project.TextChanged += (_, _) => UpdateLogin();
        Load(null);
    }

    private static TextBox Field() => new() { Width = 220 };

    private void Load(string? select)
    {
        list.Items.Clear();
        try
        {
            foreach (var p in RuntimeFolder.Projects(runtime))
                list.Items.Add(p);
        }
        catch (InvalidOperationException e)
        {
            Say(e.Message);
        }
        var index = list.Items.Cast<RuntimeProject>().ToList().FindIndex(p => p.Name.Equals(select, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            list.SelectedIndex = index;
        else if (list.Items.Count > 0)
            list.SelectedIndex = 0;
        else
            Show(null);
    }

    private void Show(RuntimeProject? p)
    {
        editing = p?.Name;
        name.Text = p?.Name ?? "";
        project.Text = p?.Project ?? "";
        mdb.Text = p?.Mdb ?? "";
        module.Text = p?.Module ?? "DESIGN";
        user.Text = p?.User ?? "";
        auth.SelectedItem = p?.Auth ?? "password";
        UpdateLogin();
    }

    private void UpdateLogin()
    {
        var windows = auth.SelectedItem as string == "windows";
        var known = !string.IsNullOrWhiteSpace(project.Text) && !string.IsNullOrWhiteSpace(user.Text);
        var stored = !windows && known && SafeHas(project.Text.Trim(), user.Text.Trim());
        login.Text = windows ? "no hace falta (autenticación de Windows)"
            : !known ? "pon proyecto y usuario"
            : stored ? $"guardada ({CredentialStore.Target(project.Text.Trim(), user.Text.Trim())})"
            : "falta: guárdala para abrir sesiones sin preguntar";
        login.ForeColor = windows || stored ? Color.FromArgb(33, 128, 84) : Color.FromArgb(196, 98, 16);
        setPassword.Enabled = !windows && known;
        removePassword.Enabled = stored;
    }

    private static bool SafeHas(string p, string u)
    {
        try { return CredentialStore.Has(p, u); }
        catch (IOException) { return false; }
    }

    private RuntimeProject Current() => new(
        name.Text.Trim(), project.Text.Trim().ToUpperInvariant(),
        string.IsNullOrWhiteSpace(mdb.Text) ? null : (mdb.Text.Trim().StartsWith('/') ? mdb.Text.Trim() : "/" + mdb.Text.Trim()),
        module.Text.Trim().ToUpperInvariant(), string.IsNullOrWhiteSpace(user.Text) ? null : user.Text.Trim().ToUpperInvariant(),
        auth.SelectedItem as string ?? "password");

    private void Save()
    {
        try
        {
            var p = Current();
            RuntimeFolder.Save(runtime, p, editing);
            Changed = true;
            Say($"Proyecto {p.Name} guardado en {Path.Combine(runtime, "config", "projects.json")} (copia anterior: projects.json.bak).");
            Load(p.Name);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            Say(e.Message);
        }
    }

    private void Delete()
    {
        if (editing is null)
            return;
        if (MessageBox.Show(this, $"¿Borrar el proyecto {editing} de la lista? Su contraseña guardada no se toca.", "Borrar proyecto",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        try
        {
            RuntimeFolder.Remove(runtime, editing);
            Changed = true;
            Say($"Proyecto {editing} borrado de la lista.");
            Load(null);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            Say(e.Message);
        }
    }

    private void SetPassword()
    {
        var p = Current();
        if (p.User is null)
            return;
        using var dialog = new LoginDialog(p.Project, p.User);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Password.Length == 0)
            return;
        try
        {
            CredentialStore.Write(p.Project, p.User, dialog.Password);
            Changed = true;
            Say($"Contraseña de {p.Project}/{p.User} guardada en el Administrador de credenciales de Windows.");
        }
        catch (IOException e)
        {
            Say(e.Message);
        }
        UpdateLogin();
    }

    private void RemovePassword()
    {
        var p = Current();
        if (p.User is null)
            return;
        if (MessageBox.Show(this, $"¿Quitar la contraseña guardada de {p.Project}/{p.User}? Afecta a todos los proyectos con ese código y usuario.",
                "Quitar contraseña", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        CredentialStore.Delete(p.Project, p.User);
        Changed = true;
        Say($"Contraseña de {p.Project}/{p.User} quitada.");
        UpdateLogin();
    }

    private void Say(string text) => message.Text = "  " + text;
}
