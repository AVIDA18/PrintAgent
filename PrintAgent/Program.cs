using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace PrintAgent;

internal static class Program
{
    private static readonly object LogLock = new();
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintAgent");
    private static readonly string SettingsPath = Path.Combine(DataFolder, "PrintAgent.settings.json");
    private static readonly string LogPath = Path.Combine(DataFolder, "PrintAgent.log");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static AgentSettings _settings = new();
    private static HttpListener? _listener;
    private static NotifyIcon? _trayIcon;

    [STAThread]
    private static void Main(string[] args)
    {
        Directory.CreateDirectory(DataFolder);

        using Mutex mutex = new(true, "PrintAgent-SingleInstance", out bool isFirstInstance);

        if (!isFirstInstance)
        {
            MessageBox.Show("The print agent is already running.", "Print Agent",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _settings = AgentSettings.Load(SettingsPath, args);

        if (!StartListener())
        {
            MessageBox.Show($"Could not start the print agent on port {_settings.Port}.\nSee {LogPath}.",
                "Print Agent", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        Log($"Print agent listening on http://localhost:{_settings.Port}/ " +
            $"(printer: {(string.IsNullOrWhiteSpace(_settings.PrinterName) ? "Windows default" : _settings.PrinterName)})");

        ApplicationConfiguration.Initialize();

        CreateTrayIcon();

        Application.Run();

        StopListener();
    }

    private static bool StartListener()
    {
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{_settings.Port}/");

        try
        {
            _listener.Start();
        }
        catch (Exception ex)
        {
            Log("Could not start listener: " + ex.Message);
            _listener = null;
            return false;
        }

        var thread = new Thread(ListenLoop)
        {
            IsBackground = true,
            Name = "PrintAgentListener"
        };
        thread.Start();

        return true;
    }

    private static void ListenLoop()
    {
        while (true)
        {
            HttpListener? listener = _listener;

            if (listener == null || !listener.IsListening)
            {
                return;
            }

            HttpListenerContext context;

            try
            {
                context = listener.GetContext();
            }
            catch
            {
                return;
            }

            ThreadPool.QueueUserWorkItem(_ => Handle(context));
        }
    }

    private static void StopListener()
    {
        try
        {
            _listener?.Stop();
            _listener?.Close();
        }
        catch
        {
        }

        _listener = null;
    }

    private static void Handle(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        HttpListenerResponse response = context.Response;

        AddCorsHeaders(request, response);

        try
        {
            if (request.HttpMethod == "OPTIONS")
            {
                response.StatusCode = 204;
                return;
            }

            if (request.HttpMethod != "POST")
            {
                WriteResponse(response, 405, "Only POST is supported.");
                return;
            }

            string jobId = request.QueryString["id"] ?? "";
            string body;

            using (var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8))
            {
                body = reader.ReadToEnd();
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                WriteResponse(response, 400, "Empty print payload.");
                return;
            }

            byte[] imageBytes = DecodePayload(body);
            PrintImage(imageBytes);

            Log($"Printed job {jobId} ({imageBytes.Length} bytes).");
            WriteResponse(response, 200, "Printed " + jobId);
        }
        catch (Exception ex)
        {
            Log("Print failed: " + ex.Message);
            WriteResponse(response, 500, "Print failed: " + ex.Message);
        }
        finally
        {
            response.Close();
        }
    }

    private static byte[] DecodePayload(string body)
    {
        body = body.Trim();

        if (body.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = body.IndexOf(',');

            if (comma < 0)
            {
                throw new FormatException("Malformed data URL.");
            }

            body = body[(comma + 1)..];
        }

        return Convert.FromBase64String(body);
    }

    private static void PrintImage(byte[] imageBytes)
    {
        using var stream = new MemoryStream(imageBytes);
        using var image = Image.FromStream(stream);
        using var document = new PrintDocument();

        if (!string.IsNullOrWhiteSpace(_settings.PrinterName))
        {
            document.PrinterSettings.PrinterName = _settings.PrinterName;
        }

        if (!document.PrinterSettings.IsValid)
        {
            throw new InvalidOperationException(
                $"Printer '{document.PrinterSettings.PrinterName}' is not available.");
        }

        document.PrinterSettings.Copies = 1;
        document.PrinterSettings.Collate = false;

        PageSettings page = document.DefaultPageSettings;
        page.Landscape = false;
        page.Color = false;
        page.Margins = new Margins(0, 0, 0, 0);

        PaperSize? a4 = document.PrinterSettings.PaperSizes
            .Cast<PaperSize>()
            .FirstOrDefault(p => p.Kind == PaperKind.A4);

        if (a4 != null)
        {
            page.PaperSize = a4;
        }

        document.DefaultPageSettings = page;

        document.PrintPage += (sender, e) =>
        {
            if (e.Graphics == null)
            {
                e.HasMorePages = false;
                return;
            }

            Rectangle bounds = e.MarginBounds;

            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                bounds = e.PageBounds;
            }

            double scale = Math.Min((double)bounds.Width / image.Width, (double)bounds.Height / image.Height);
            int width = (int)(image.Width * scale);
            int height = (int)(image.Height * scale);
            int x = bounds.X + (bounds.Width - width) / 2;
            int y = bounds.Y;

            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(image, new Rectangle(x, y, width, height));
            e.HasMorePages = false;
        };

        document.Print();
    }

    private static void AddCorsHeaders(HttpListenerRequest request, HttpListenerResponse response)
    {
        string origin = request.Headers["Origin"] ?? "*";

        response.Headers["Access-Control-Allow-Origin"] = origin;
        response.Headers["Access-Control-Allow-Methods"] = "POST, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
        response.Headers["Access-Control-Allow-Private-Network"] = "true";
        response.Headers["Vary"] = "Origin";
    }

    private static void WriteResponse(HttpListenerResponse response, int statusCode, string message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);

        response.StatusCode = statusCode;
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static void CreateTrayIcon()
    {
        var menu = new ContextMenuStrip();

        menu.Items.Add(new ToolStripMenuItem($"Listening on http://localhost:{_settings.Port}/") { Enabled = false });
        menu.Items.Add(new ToolStripMenuItem(
            $"Printer: {(string.IsNullOrWhiteSpace(_settings.PrinterName) ? "(Windows default)" : _settings.PrinterName)}")
        { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open settings", null, (_, _) => OpenFile(SettingsPath));
        menu.Items.Add("Open log", null, (_, _) => OpenFile(LogPath));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitAgent());

        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = $"Print Agent - port {_settings.Port}",
            Visible = true,
            ContextMenuStrip = menu
        };
    }

    private static void OpenFile(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"Could not open {path}: {ex.Message}");
        }
    }

    private static void ExitAgent()
    {
        StopListener();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        Application.Exit();
    }

    private static void Log(string message)
    {
        lock (LogLock)
        {
            try
            {
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }
}

internal sealed class AgentSettings
{
    public int Port { get; set; } = 10089;

    public string PrinterName { get; set; } = "";

    public static AgentSettings Load(string path, string[] args)
    {
        var settings = new AgentSettings();

        if (File.Exists(path))
        {
            try
            {
                settings = JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(path)) ?? new AgentSettings();
            }
            catch
            {
            }
        }
        else
        {
            try
            {
                File.WriteAllText(path, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch
            {
            }
        }

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length:
                    settings.Port = int.Parse(args[++i]);
                    break;
                case "--printer" when i + 1 < args.Length:
                    settings.PrinterName = args[++i];
                    break;
            }
        }

        return settings;
    }
}
