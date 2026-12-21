namespace Nexus.Manager.Ui;

/// <summary>The Manager window's page, embedded in the executable (Ui/manager.html), so the single-file publish carries it.</summary>
public static class Page
{
    public static string Html { get; } = Load();

    /// <summary>The answer to an unknown, used or expired link.</summary>
    public const string Expired = """
        <!doctype html><html lang="es"><head><meta charset="utf-8"><title>Nexus Manager</title></head>
        <body style="font:14px system-ui,sans-serif;padding:24px"><h1 style="font-size:16px">Nexus Manager</h1>
        <p>El enlace ha caducado o ya se ha usado. Vuelve a abrir la ventana con <code>nexus ui</code>.</p></body></html>
        """;

    private static string Load()
    {
        using var stream = typeof(Page).Assembly.GetManifestResourceStream("Nexus.Manager.Ui.manager.html")
            ?? throw new InvalidOperationException("Embedded resource Ui/manager.html is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
