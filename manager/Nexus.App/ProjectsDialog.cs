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
    private readonly Label message = new() { Dock = DockStyle.Bottom, Height = 52, ForeColor = Color.FromArgb(120, 124, 130) };
    private readonly Button setPassword = new() { Text = "Guardar contraseña…", AutoSize = true };
    private readonly Button removePassword = new() { Text = "Quitar contraseña", AutoSize = true };
    private readonly Label addin = new() { AutoSize = true, MaximumSize = new Size(420, 0), Padding = new Padding(0, 6, 0, 0) };
    private readonly Button installAddin = new() { Text = "Instalar add-in", AutoSize = true };
    private readonly Button removeAddin = new() { Text = "Quitar add-in", AutoSize = true };
    private readonly Button copyPml = new() { Text = "Cargar en un E3D abierto…", AutoSize = true };
    private readonly TextBox init = new() { Width = 360 };
    private readonly TextBox mon = new() { Width = 360 };
    private readonly TextBox product = new() { Width = 100 };
    private readonly TextBox module3d = new() { Width = 100 };
    private readonly ComboBox icons = new() { Width = 360, DropDownStyle = ComboBoxStyle.DropDownList, FormattingEnabled = true };
    private readonly Label launchState = new() { AutoSize = true, MaximumSize = new Size(440, 0), Padding = new Padding(0, 6, 0, 0) };
    private readonly AddinSetup addinSetup = AddinSetup.ForUser();
    private AddinStatus? addinStatus;
    private string? editing;
    private IReadOnlyList<OpenE3dLaunch.Shortcut>? shortcuts;
    private int checkNumber;
    private bool fromIcon; // a draft from an open E3D: its init comes from the person's icon for that project

    public bool Changed { get; private set; }

    public ProjectsDialog(string runtime) : this(runtime, null) { }

    /// <summary>With a draft: opens as a new project filled from an open E3D, for the person to confirm and save.</summary>
    public ProjectsDialog(string runtime, RuntimeProject? draft)
    {
        this.runtime = runtime;
        Text = "Proyectos y contraseñas";
        Font = new Font("Segoe UI", 9.5f);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ClientSize = new Size(820, 700);
        MinimumSize = new Size(720, 560);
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
        Row("Arranque de E3D", icons);
        Row("Fichero de arranque (init)", Browse(init, "Fichero de arranque de E3D (*.init;*.bat)|*.init;*.bat|Todos los ficheros|*.*"));
        Row("mon.exe", Browse(mon, "mon.exe|mon.exe|Programas (*.exe)|*.exe"));
        var advanced = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        advanced.Controls.AddRange([new Label { Text = "producto", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, product,
            new Label { Text = "módulo de arranque", AutoSize = true, Padding = new Padding(8, 6, 0, 0) }, module3d]);
        Row("Avanzado", advanced);
        Row("", launchState);
        Row("Contraseña", login);
        var passwordRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        passwordRow.Controls.AddRange([setPassword, removePassword]);
        Row("", passwordRow);
        var save = new Button { Text = "Guardar proyecto", AutoSize = true };
        var delete = new Button { Text = "Borrar proyecto", AutoSize = true };
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Padding = new Padding(0, 12, 0, 0) };
        actions.Controls.AddRange([save, delete]);
        Row("", actions);
        Row("Add-in de E3D", addin);
        var addinRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        addinRow.Controls.AddRange([installAddin, removeAddin, copyPml]);
        Row("", addinRow);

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
        installAddin.Click += (_, _) => InstallAddin();
        removeAddin.Click += (_, _) => RemoveAddin();
        copyPml.Click += (_, _) => CopyPml();
        auth.SelectedIndexChanged += (_, _) => UpdateLogin();
        user.TextChanged += (_, _) => UpdateLogin();
        project.TextChanged += (_, _) => UpdateLogin();
        icons.Format += (_, e) => e.Value = e.ListItem is OpenE3dLaunch.Shortcut sc ? $"Usar el icono «{sc.Name}»" : e.ListItem?.ToString();
        icons.SelectionChangeCommitted += (_, _) =>
        {
            if (icons.SelectedItem is not OpenE3dLaunch.Shortcut sc) return;
            init.Text = sc.Launch.Init ?? "";
            mon.Text = sc.Launch.Mon ?? "";
            product.Text = sc.Launch.Product ?? "";
            module3d.Text = sc.Launch.Module3d ?? "";
        };
        foreach (var box in new[] { init, mon, project })
            box.TextChanged += (_, _) => _ = CheckLaunchAsync();
        Load(null);
        _ = LoadIconsAsync();
        if (draft is not null)
        {
            fromIcon = true;
            list.ClearSelected();
            Show(null);
            name.Text = draft.Name;
            project.Text = draft.Project;
            mdb.Text = draft.Mdb ?? "";
            module.Text = draft.Module;
            user.Text = draft.User ?? "";
            Say(draft.Project.Length == 0
                ? "Este E3D no tiene Nexus, así que no dice su proyecto: escribe el código y la MDB. El arranque se toma de tu icono de E3D para ese proyecto. Luego «Guardar proyecto»."
                : "Datos leídos del E3D abierto. Revisa el arranque (sale de tu icono de E3D para ese proyecto) y pulsa «Guardar proyecto».");
        }
    }

    private static TextBox Field() => new() { Width = 220 };

    private Control Browse(TextBox box, string filter)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        var button = new Button { Text = "…", Width = 32, Height = box.Height + 2 };
        button.Click += (_, _) =>
        {
            using var pick = new OpenFileDialog { Filter = filter, CheckFileExists = true };
            try { if (File.Exists(box.Text)) pick.InitialDirectory = Path.GetDirectoryName(box.Text); } catch (ArgumentException) { }
            if (pick.ShowDialog(this) == DialogResult.OK) box.Text = pick.FileName;
        };
        row.Controls.AddRange([box, button]);
        return row;
    }

    // ---- How E3D is started ------------------------------------------------------------------------------------

    /// <summary>The person's E3D icons (.lnk), read once and off the interface thread.</summary>
    private async Task LoadIconsAsync()
    {
        icons.Items.Clear();
        icons.Items.Add("buscando tus iconos de E3D…");
        icons.SelectedIndex = 0;
        try { shortcuts = await Task.Run(() => OpenE3dLaunch.Shortcuts()); }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { shortcuts = []; }
        FillIcons();
    }

    private void FillIcons()
    {
        if (shortcuts is null) return;
        icons.Items.Clear();
        icons.Items.Add(shortcuts.Count == 0 ? "no hay iconos de E3D en el escritorio ni en el menú Inicio" : "elegir de un icono de E3D…");
        var code = project.Text.Trim();
        // The icons whose name has the project code first: they are the ones that most likely open it.
        foreach (var sc in shortcuts.OrderByDescending(x => code.Length > 0 && x.Name.Contains(code, StringComparison.OrdinalIgnoreCase)))
            icons.Items.Add(sc);
        icons.SelectedIndex = 0;
        if (editing is null && (fromIcon || string.IsNullOrWhiteSpace(init.Text)) && code.Length > 0)
            _ = PickIconAsync(code);
    }

    /// <summary>For a new project: the first icon whose init defines it fills the launch fields.</summary>
    private async Task PickIconAsync(string code)
    {
        if (shortcuts is null) return;
        var found = await Task.Run(() => OpenE3dLaunch.ShortcutsFor(code, shortcuts));
        if (found.FirstOrDefault() is not { } best || editing is not null || !project.Text.Trim().Equals(code, StringComparison.OrdinalIgnoreCase)) return;
        icons.SelectedItem = best;
        init.Text = best.Launch.Init ?? "";
        mon.Text = best.Launch.Mon ?? "";
        product.Text = best.Launch.Product ?? "";
        module3d.Text = best.Launch.Module3d ?? "";
    }

    private LaunchSettings CurrentLaunch() => new(Blank(init.Text), Blank(mon.Text), Blank(product.Text), Blank(module3d.Text));

    private static string? Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Reads the init chain (often on a network share) off the interface thread; the last call wins.</summary>
    private async Task CheckLaunchAsync()
    {
        var number = ++checkNumber;
        var code = project.Text.Trim();
        var launch = CurrentLaunch();
        if (code.Length == 0) { launchState.Text = "pon el código del proyecto E3D"; launchState.ForeColor = Color.FromArgb(120, 124, 130); return; }
        launchState.Text = "comprobando el arranque…";
        launchState.ForeColor = Color.FromArgb(120, 124, 130);
        await Task.Delay(400);
        if (number != checkNumber) return;
        var check = await Task.Run(() => LaunchCheck.Of(code, launch));
        if (number != checkNumber) return;
        launchState.Text = check.Summary;
        launchState.ForeColor = !check.CanStart ? Color.FromArgb(180, 40, 40)
            : check.Warnings.Count > 0 ? Color.FromArgb(196, 98, 16) : Color.FromArgb(33, 128, 84);
    }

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
        var launch = RuntimeFolder.LaunchOf(runtime, p?.Name);
        init.Text = launch.Init ?? "";
        mon.Text = launch.Mon ?? "";
        product.Text = launch.Product ?? "";
        module3d.Text = launch.Module3d ?? "";
        UpdateLogin();
        FillIcons();
        _ = CheckLaunchAsync();
        _ = UpdateAddinAsync(p?.Name);
    }

    // ---- E3D add-in --------------------------------------------------------------------------------------------

    /// <summary>Reads the project's init chain (it may be on a network share): off the interface thread.</summary>
    private async Task UpdateAddinAsync(string? projectName)
    {
        addinStatus = null;
        installAddin.Enabled = false;
        removeAddin.Enabled = addinSetup.HasInstalled;
        copyPml.Enabled = ProjectAddin.Package(runtime) is not null;
        if (projectName is null) { addin.Text = "guarda el proyecto primero"; addin.ForeColor = Color.FromArgb(120, 124, 130); return; }
        addin.Text = "comprobando…";
        addin.ForeColor = Color.FromArgb(120, 124, 130);
        AddinStatus status;
        try { status = await Task.Run(() => ProjectAddin.Check(runtime, projectName, addinSetup)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            addin.Text = "no se ha podido comprobar: " + e.Message;
            return;
        }
        if (editing != projectName) return;   // another project was picked meanwhile
        addinStatus = status;
        var where = status.CanInstall ? "" : (status.State == AddinState.Ok ? "" : "\n" + status.WhyNoInstall);
        addin.Text = (status.State switch
        {
            AddinState.Ok => "instalado: ",
            AddinState.Missing => "falta: ",
            AddinState.Outdated => "desactualizado: ",
            _ => "",
        }) + status.Detail + where;
        addin.ForeColor = status.State == AddinState.Ok ? Color.FromArgb(33, 128, 84) : Color.FromArgb(196, 98, 16);
        installAddin.Enabled = status.CanInstall && status.State != AddinState.Ok;
        installAddin.Text = status.State == AddinState.Outdated ? "Actualizar add-in" : "Instalar add-in";
    }

    private void InstallAddin()
    {
        if (addinStatus is not { } status || editing is null || ProjectAddin.Package(runtime) is not { } package) return;
        try
        {
            var done = addinSetup.Install(status, package);
            Say("Add-in registrado. Las ventanas de E3D que abras a partir de ahora cargan Nexus. " + string.Join(" · ", done));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Say("No se ha podido registrar: " + e.Message);
        }
        _ = UpdateAddinAsync(editing);
    }

    private void RemoveAddin()
    {
        if (MessageBox.Show(this,
                "¿Quitar el registro del add-in que hizo Nexus?\n\nCada fichero vuelve a estar como antes (su copia .nexus.bak) o se borra si lo creó Nexus. Las ventanas de E3D que abras después no cargarán Nexus.",
                "Quitar add-in", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        try { Say(string.Join(" · ", addinSetup.Remove())); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Say("No se ha podido quitar: " + e.Message); }
        _ = UpdateAddinAsync(editing);
    }

    private void CopyPml()
    {
        if (ProjectAddin.Package(runtime) is not { } package) return;
        var folder = addinSetup.HasInstalled && Directory.Exists(addinSetup.InstalledFolder(package))
            ? addinSetup.InstalledFolder(package) : package.Folder;
        Clipboard.SetText(AddinSetup.PmlToLoad(folder));
        MessageBox.Show(this,
            "PML copiado. En el E3D que ya tienes abierto, pégalo en la ventana de comandos (Command Window) y pulsa Enter: " +
            "Nexus arranca en ese E3D hasta que lo cierres y aparece en la lista de sesiones.\n\n" +
            "No hace falta reiniciar E3D. Si lo desactivas desde aquí, vuelve a pegar el PML para activarlo.",
            "Cargar en un E3D abierto", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
            var launch = CurrentLaunch();
            var check = LaunchCheck.Of(p.Project, launch);
            if (!check.CanStart && MessageBox.Show(this,
                    $"Con este arranque Nexus no podrá abrir {p.Project}:\n\n{check.Summary}\n\n¿Guardar igualmente?",
                    "Arranque de E3D", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            RuntimeFolder.Save(runtime, p, editing, launch);
            Changed = true;
            Say($"Proyecto {p.Name} guardado en {Path.Combine(runtime, "config", "projects.json")} (copia anterior: projects.json.bak)." +
                (check.CanStart && check.Warnings.Count > 0 ? " Aviso: " + check.Summary : ""));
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
