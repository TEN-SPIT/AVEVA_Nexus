using System.Diagnostics;
using Nexus.Manager.Config;
using Nexus.Manager.Control;
using Nexus.Manager.Launch;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;

namespace Nexus.App;

internal sealed class MainForm : Form
{
    private static readonly Color Ink = Color.FromArgb(28, 33, 40);
    private static readonly Color Paper = Color.FromArgb(246, 245, 241);
    private static readonly Color On = Color.FromArgb(33, 128, 84);
    private static readonly Color Edit = Color.FromArgb(196, 98, 16);
    private static readonly Color Muted = Color.FromArgb(120, 124, 130);

    private readonly PipeNames names;
    private readonly Nexus.Manager.Sessions.ManagerHost registry;
    private readonly ControlClient control;
    private readonly ConfigStore store = ConfigStore.FromEnvironment();
    private readonly ListView list = new();
    private readonly Button enable = Action("Activar Nexus aquí");
    private readonly Button disable = Action("Desactivar");
    private readonly Button edit = Action("Permitir edición");
    private readonly Button readOnly = Action("Solo lectura");
    private readonly ComboBox projects = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, FormattingEnabled = true };
    private readonly TextBox mdb = new() { Width = 200, PlaceholderText = "MDB (vacío: la del proyecto)" };
    private readonly Button login = Action("Proyectos y contraseñas…");
    private readonly Button close = Action("Cerrar sesión");
    private readonly Button launch = Action("Abrir sesión en segundo plano");
    private readonly Button saveAsProject = Action("Guardar como proyecto…");
    private readonly Label status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Muted };
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 2000 };
    private IReadOnlyList<Session> sessions = [];
    private bool busy;
    private string? selectNext; // a session just opened from here: selected as soon as it is in the list

    public MainForm(PipeNames names, Nexus.Manager.Sessions.ManagerHost registry)
    {
        this.names = names;
        this.registry = registry;
        control = new ControlClient(names);
        Text = "Nexus";
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Paper;
        MinimumSize = new Size(900, 520);
        Size = new Size(1080, 600);
        StartPosition = FormStartPosition.CenterScreen;

        var header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Ink };
        header.Controls.Add(new Label
        {
            Text = "NEXUS", ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 18f), AutoSize = true,
            Location = new Point(18, 10),
        });
        header.Controls.Add(new Label
        {
            Text = "Sesiones de E3D abiertas en este PC. Elige una y activa Nexus para que Claude trabaje en ella.",
            ForeColor = Color.FromArgb(190, 196, 204), AutoSize = true, Location = new Point(21, 42),
        });

        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.MultiSelect = false;
        list.HideSelection = false;
        list.BorderStyle = BorderStyle.None;
        list.Font = new Font("Segoe UI", 10f);
        foreach (var (title, width) in new[] { ("Nexus", 90), ("Permiso", 100), ("Proyecto", 90), ("MDB", 170), ("Módulo", 90),
                     ("Usuario", 90), ("Tipo", 110), ("Puerto", 70), ("PID", 70), ("Id", 90) })
            list.Columns.Add(title, width);
        list.SelectedIndexChanged += (_, _) => UpdateButtons();

        var actions = Row(DockStyle.Top, 52, enable, disable, Spacer(), edit, readOnly, Spacer(), close, Spacer(), saveAsProject);
        saveAsProject.Click += (_, _) => SaveAsProject();
        close.Click += async (_, _) => await CloseAsync();
        enable.Click += async (_, _) => await ChangeAsync("enable");
        disable.Click += async (_, _) => await ChangeAsync("disable");
        edit.Click += async (_, _) =>
        {
            if (Selected() is not { } s)
                return;
            var answer = MessageBox.Show(this,
                $"Claude podrá crear, cambiar y borrar elementos en {s.Project} {s.Mdb} ({s.Module}) en vivo.\n\n" +
                "Guardar (SAVEWORK) sigue siendo aparte: Claude solo puede guardar con save_work, base de datos a base de datos.\n\n¿Permitir edición?",
                "Permitir edición", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer == DialogResult.Yes)
                await ChangeAsync("edit");
        };
        readOnly.Click += async (_, _) => await ChangeAsync("readonly");

        var launchBox = new GroupBox
        {
            Text = "Abrir una sesión nueva en segundo plano (sin ventana, solo lectura al empezar)",
            Dock = DockStyle.Bottom, Height = 76, Padding = new Padding(10, 6, 10, 6),
        };
        var launchRow = Row(DockStyle.Fill, 40, new Label { Text = "Proyecto", AutoSize = true, Padding = new Padding(0, 8, 0, 0) },
            projects, mdb, login, launch);
        launchBox.Controls.Add(launchRow);
        login.Click += (_, _) => EditProjects();
        projects.Format += (_, e) =>
        {
            if (e.ListItem is RuntimeProject p)
                e.Value = $"{p.Name}  ({p.Project} {p.Mdb}){(p.Login == "missing" ? "  · sin contraseña" : "")}";
        };
        projects.SelectedIndexChanged += (_, _) => UpdateButtons();
        launch.Click += async (_, _) => await LaunchAsync();

        var footer = new Panel { Dock = DockStyle.Bottom, Height = 28, Padding = new Padding(12, 0, 12, 0) };
        footer.Controls.Add(status);

        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 6, 12, 6) };
        body.Controls.Add(list);
        Controls.Add(body);
        Controls.Add(actions);
        Controls.Add(launchBox);
        Controls.Add(footer);
        Controls.Add(header);

        refresh.Tick += async (_, _) => await RefreshAsync();
        Shown += async (_, _) =>
        {
            LoadProjects();
            await RefreshAsync();
            refresh.Start();
        };
        UpdateButtons();
    }

    private static Button Action(string text) => new()
    {
        Text = text, AutoSize = true, Height = 32, Padding = new Padding(10, 0, 10, 0), FlatStyle = FlatStyle.System,
        Margin = new Padding(0, 10, 8, 0),
    };

    private static Control Spacer() => new Panel { Width = 24, Height = 1 };

    private static FlowLayoutPanel Row(DockStyle dock, int height, params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = dock, Height = height, Padding = new Padding(12, 0, 12, 0), WrapContents = false };
        foreach (var c in controls)
        {
            if (c is TextBox or ComboBox)
                c.Margin = new Padding(0, 13, 8, 0);
            row.Controls.Add(c);
        }
        return row;
    }

    private Session? Selected() =>
        list.SelectedItems.Count == 1 ? list.SelectedItems[0].Tag as Session : null;

    private void UpdateButtons()
    {
        var s = Selected();
        enable.Enabled = !busy && s is { Enabled: false };
        disable.Enabled = !busy && s is { Enabled: true, Graphical: true }; // a background one is closed, not switched off
        edit.Enabled = !busy && s is { Enabled: true, Writable: false };
        readOnly.Enabled = !busy && s is { Writable: true };
        launch.Enabled = !busy && projects.SelectedItem is not null;
        login.Enabled = !busy;
        close.Enabled = !busy && s is not null && SessionStopper.WhyNot(s) is null;
        saveAsProject.Enabled = !busy && list.SelectedItems.Count == 1;
    }

    private async Task RefreshAsync()
    {
        try
        {
            var live = await control.ListAsync();
            if (live is null)
            {
                Status("Arrancando el registro de sesiones…", Muted);
                return;
            }
            sessions = live;
            Fill();
        }
        catch (Exception e)
        {
            Status(e.Message, Edit);
        }
    }

    private void Fill()
    {
        var keep = selectNext ?? Selected()?.SessionId;
        if (selectNext is not null && sessions.Any(s => s.SessionId == selectNext))
            selectNext = null;
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var s in sessions.OrderBy(s => s.Project).ThenBy(s => s.Module))
        {
            var item = new ListViewItem([
                s.Enabled ? "● activo" : "○ apagado",
                s.Writable ? "edición" : "lectura",
                s.Project ?? "?", s.Mdb ?? "?", s.Module ?? "?", s.User ?? "", s.Graphical ? "con ventana" : "segundo plano",
                s.Enabled ? s.Port.ToString() : "-", s.Pid.ToString(), s.SessionId[..8],
            ]) { Tag = s, UseItemStyleForSubItems = false };
            item.SubItems[0].ForeColor = s.Enabled ? On : Muted;
            item.SubItems[1].ForeColor = s.Writable ? Edit : Muted;
            if (s.Writable)
                item.SubItems[1].Font = new Font(list.Font, FontStyle.Bold);
            list.Items.Add(item);
            if (s.SessionId == keep)
            {
                item.Selected = true;
                item.Focused = true;
            }
        }
        var known = sessions.Select(s => s.Pid).ToHashSet();
        var unregistered = 0;
        var loading = 0;
        foreach (var p in OpenE3d().Where(p => !known.Contains(p.Id)))
        {
            unregistered++;
            if (StillLoading(p)) loading++;
            var item = new ListViewItem(["no registrado", "", "", "", p.ProcessName, "", "con ventana", "-", p.Id.ToString(), ""])
            { ForeColor = Muted, ToolTipText = "Este E3D no se ha registrado en esta ventana: no tiene el add-in, aún está cargando, o lo registró otro programa Nexus." };
            list.Items.Add(item);
        }
        if (list.SelectedItems.Count == 0 && list.Items.Count > 0 && list.Items[0].Tag is Session)
            list.Items[0].Selected = true; // nothing chosen yet: the first session, so the buttons are ready
        list.EndUpdate();
        // An E3D registers when its module has finished loading, which takes a minute or two: until then it is only
        // "no registrado". Another Nexus program holding the registry (Claude Code's nexus.exe) is normal use.
        if (unregistered > 0 && loading == unregistered)
            Status("E3D está cargando: aparecerá con Nexus cuando termine de abrir el módulo.", Muted);
        else if (unregistered > 0)
            Status("Hay un E3D sin registrar. Si no tiene el add-in, usa «Cargar en un E3D abierto…» en Proyectos y contraseñas, " +
                   "o ábrelo de nuevo después de registrar el add-in." +
                   (!registry.IsOwner && OtherManagers() is { Length: > 0 } others ? $" El registro de sesiones lo lleva {others}." : ""), Edit);
        else if (list.Items.Count == 0)
            Status("No hay ningún E3D abierto con Nexus. Abre E3D como siempre: aparecerá aquí cuando acabe de cargar.", Muted);
        else if (!busy)
            Status($"{sessions.Count} sesión(es) con Nexus. Selecciona una para activarla o cambiar su permiso.", Muted);
        UpdateButtons();
    }

    /// <summary>An E3D opened less than three minutes ago, which may still be loading its module.</summary>
    private static bool StillLoading(Process p)
    {
        try { return DateTime.Now - p.StartTime < TimeSpan.FromMinutes(3); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Other Nexus processes (an old <c>nexus serve</c> or <c>nexus mcp</c>), for the warning.</summary>
    private static string OtherManagers()
    {
        var me = Environment.ProcessId;
        return string.Join(", ", new[] { "nexus", "NexusApp" }.SelectMany(n => Process.GetProcessesByName(n))
            .Where(p => p.Id != me)
            .Select(p =>
            {
                try { return $"{p.ProcessName}.exe PID {p.Id}, abierto a las {p.StartTime:HH:mm}"; }
                catch (Exception) { return $"{p.ProcessName}.exe PID {p.Id}"; }
            }));
    }

    private static IEnumerable<Process> OpenE3d() =>
        new[] { "des", "cata", "draft", "admin" }.SelectMany(n =>
        {
            try { return Process.GetProcessesByName(n); }
            catch (InvalidOperationException) { return []; }
        });

    private async Task ChangeAsync(string op)
    {
        if (Selected() is not { } s)
            return;
        await RunAsync(op switch
        {
            "enable" => "Activando Nexus…", "disable" => "Desactivando Nexus…",
            "edit" => "Permitiendo edición…", _ => "Pasando a solo lectura…",
        }, async () =>
        {
            var now = op is "enable" or "disable"
                ? await control.SwitchAsync(s.SessionId, op == "enable")
                : await control.SetAccessAsync(s.SessionId, op == "edit");
            if (now is null)
                throw new InvalidOperationException("El registro de sesiones no responde.");
            Status(now.Enabled
                ? $"Nexus activo en {now.Project} {now.Mdb} ({now.Module}), puerto {now.Port}, {(now.Writable ? "con edición" : "solo lectura")}."
                : $"Nexus apagado en {now.Project} {now.Mdb}. E3D sigue abierto.", now.Writable ? Edit : On);
        });
    }

    private async Task RunAsync(string doing, Func<Task> work)
    {
        busy = true;
        UpdateButtons();
        Status(doing, Muted);
        try
        {
            await work();
        }
        catch (Exception e)
        {
            Status(e.Message.Replace("Nexus Manager: ", ""), Edit);
            if (e.Message.Contains("Unknown op"))
                MessageBox.Show(this, "El registro lo lleva otro Nexus más antiguo (por ejemplo un 'nexus serve' abierto). " +
                    "Ciérralo y vuelve a abrir este programa.", "Nexus", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            busy = false;
            await RefreshAsync();
        }
    }

    private void LoadProjects()
    {
        projects.Items.Clear();
        try
        {
            var runtime = RuntimeFolder.Find(store);
            if (runtime is null)
            {
                Status("Falta la carpeta del runtime de Nexus para abrir sesiones: elígela en «Proyectos y contraseñas…».", Edit);
                return;
            }
            foreach (var p in RuntimeFolder.Projects(runtime))
                projects.Items.Add(p);
            if (projects.Items.Count > 0)
                projects.SelectedIndex = 0;
        }
        catch (Exception e)
        {
            Status(e.Message, Edit);
        }
    }

    /// <summary>
    /// Opens the projects dialog with a new project filled from the selected E3D: code, MDB, module and user from its
    /// registration (nothing for an E3D without Nexus, but the module), the init file from the person's icon for that
    /// project. Nothing is saved until they press Guardar; the password is never read from anywhere.
    /// </summary>
    private void SaveAsProject()
    {
        if (list.SelectedItems.Count != 1) return;
        var runtime = RuntimeFolder.Find(store) ?? ChooseRuntime();
        if (runtime is null) return;
        var item = list.SelectedItems[0];
        var s = item.Tag as Session;
        var module = s?.Module ?? item.SubItems[4].Text switch
        {
            "des" => "DESIGN", "cata" => "PARAGON", "draft" => "DRAW", _ => null,
        };
        if (module is "Monitor" or "MONITOR") module = null;
        IEnumerable<string> names;
        try { names = RuntimeFolder.Projects(runtime).Select(p => p.Name).ToList(); }
        catch (InvalidOperationException) { names = []; }
        var draft = RuntimeFolder.Draft(names, s?.Project, s?.Mdb, module, s?.User);
        using var dialog = new ProjectsDialog(runtime, draft);
        dialog.ShowDialog(this);
        if (dialog.Changed) LoadProjects();
    }

    private void EditProjects()
    {
        var runtime = RuntimeFolder.Find(store) ?? ChooseRuntime();
        if (runtime is null)
            return;
        var keep = (projects.SelectedItem as RuntimeProject)?.Name;
        using var dialog = new ProjectsDialog(runtime);
        dialog.ShowDialog(this);
        if (!dialog.Changed)
            return;
        LoadProjects();
        var index = projects.Items.Cast<RuntimeProject>().ToList().FindIndex(p => p.Name == keep);
        if (index >= 0)
            projects.SelectedIndex = index;
    }

    /// <summary>
    /// No runtime folder configured yet: ask for it (the folder with Start-Nexus.ps1 and config\projects.json) and keep
    /// it in the Nexus config, as `nexus runtime &lt;folder&gt;` does.
    /// </summary>
    private string? ChooseRuntime()
    {
        using var pick = new FolderBrowserDialog
        {
            Description = "Carpeta del runtime de Nexus (la que tiene Start-Nexus.ps1)", UseDescriptionForTitle = true,
        };
        if (pick.ShowDialog(this) != DialogResult.OK)
            return null;
        var dir = pick.SelectedPath;
        if (!File.Exists(Path.Combine(dir, "Start-Nexus.ps1")))
        {
            Status($"{dir} no tiene Start-Nexus.ps1: no es la carpeta del runtime.", Edit);
            return null;
        }
        try
        {
            store.Save(store.Load() with { Runtime = dir });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status(e.Message, Edit);
            return null;
        }
        Status($"Carpeta del runtime: {dir}.", On);
        LoadProjects();
        return dir;
    }

    private async Task CloseAsync()
    {
        if (Selected() is not { } s || SessionStopper.WhyNot(s) is not null)
            return;
        var answer = MessageBox.Show(this,
            $"Se cerrará el E3D en segundo plano {s.Project} {s.Mdb} ({s.Module}), PID {s.Pid}.\n\n" +
            "No se guarda nada: lo que no se haya guardado con save_work se pierde.\n\n¿Cerrar la sesión?",
            "Cerrar sesión", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;
        await RunAsync("Cerrando la sesión…", () =>
        {
            SessionStopper.Stop(s);
            Status($"Sesión {s.Project} {s.Mdb} cerrada.", On);
            return Task.CompletedTask;
        });
    }

    private async Task LaunchAsync()
    {
        if (projects.SelectedItem is not RuntimeProject p)
            return;
        var wanted = string.IsNullOrWhiteSpace(mdb.Text) ? null : mdb.Text.Trim();
        await RunAsync($"Abriendo {p.Name} en segundo plano…", async () =>
        {
            var runtime = RuntimeFolder.Require(store);
            var addinNote = await Task.Run(() => EnsureAddin(runtime, p.Name));
            var launcher = new SessionLauncher(runtime, names);
            var result = await launcher.StartAsync(p.Name, wanted, ct => control.ListAsync(ct), SessionLauncher.DefaultTimeout,
                seconds => BeginInvoke(() => Status($"Abriendo {p.Name}: esperando a E3D ({seconds} s)…", Muted)),
                CancellationToken.None);
            Status(result.Message + addinNote, result.Session is null ? Edit : On);
            selectNext = result.Session?.SessionId;
        });
    }

    /// <summary>
    /// Opening a project also registers the E3D add-in for it when it is missing or outdated, so the E3D windows the
    /// user opens later load Nexus too (background sessions load it from their start macro anyway). Never fails the
    /// launch: what happened, or why it could not, comes back as a sentence for the status line.
    /// </summary>
    private static string EnsureAddin(string runtime, string project)
    {
        try
        {
            var setup = AddinSetup.ForUser();
            var status = ProjectAddin.Check(runtime, project, setup);
            if (status.State is AddinState.Ok or AddinState.Unknown) return "";
            if (!status.CanInstall) return " Add-in de E3D sin registrar: " + status.WhyNoInstall;
            setup.Install(status, ProjectAddin.Package(runtime)!);
            return " Add-in de E3D registrado para este proyecto (Proyectos y contraseñas → Quitar add-in lo deshace).";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return " Add-in de E3D no registrado: " + e.Message;
        }
    }

    private void Status(string text, Color color)
    {
        status.Text = text;
        status.ForeColor = color;
    }
}

internal sealed class LoginDialog : Form
{
    private readonly TextBox password = new() { UseSystemPasswordChar = true, Width = 260 };

    public string Password => password.Text;

    public LoginDialog(string project, string user)
    {
        Text = "Contraseña de E3D";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(320, 150);
        var label = new Label
        {
            Text = $"Proyecto {project}, usuario {user}.\nSe guarda en el Administrador de credenciales de Windows, nunca en un fichero.",
            Location = new Point(16, 12), Size = new Size(290, 50),
        };
        password.Location = new Point(16, 68);
        var ok = new Button { Text = "Guardar", DialogResult = DialogResult.OK, Location = new Point(140, 108), Width = 80 };
        var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Location = new Point(226, 108), Width = 80 };
        Controls.AddRange([label, password, ok, cancel]);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}
