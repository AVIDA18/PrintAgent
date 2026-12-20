using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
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

            PrintRequest printRequest;

            try
            {
                printRequest = PrintRequest.Parse(body, request.ContentType);
            }
            catch (JsonException ex)
            {
                WriteResponse(response, 400, "Malformed print settings: " + ex.Message);
                return;
            }

            if (string.IsNullOrWhiteSpace(printRequest.Image))
            {
                WriteResponse(response, 400, "No print image was provided.");
                return;
            }

            byte[] imageBytes;

            try
            {
                imageBytes = DecodeImage(printRequest.Image);
            }
            catch (FormatException ex)
            {
                WriteResponse(response, 400, "Malformed print image: " + ex.Message);
                return;
            }

            PrintImage(imageBytes, printRequest.Options);

            string targetPrinter = printRequest.Options.Printer ?? _settings.PrinterName;

            if (string.IsNullOrWhiteSpace(targetPrinter))
            {
                targetPrinter = "Windows default";
            }

            Log($"Printed job {jobId} ({imageBytes.Length} bytes) on '{targetPrinter}'.");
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

    private static byte[] DecodeImage(string payload)
    {
        payload = payload.Trim();

        if (payload.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = payload.IndexOf(',');

            if (comma < 0)
            {
                throw new FormatException("Malformed data URL.");
            }

            payload = payload[(comma + 1)..];
        }

        payload = payload.Replace(' ', '+');

        return Convert.FromBase64String(payload);
    }

    private static void PrintImage(byte[] imageBytes, PrintOptions options)
    {
        using var stream = new MemoryStream(imageBytes);
        using var image = Image.FromStream(stream);
        using var document = new PrintDocument();

        string printerName = string.IsNullOrWhiteSpace(options.Printer) ? _settings.PrinterName : options.Printer!;

        if (!string.IsNullOrWhiteSpace(printerName))
        {
            document.PrinterSettings.PrinterName = printerName;
        }

        PrinterSettings printerSettings = document.PrinterSettings;

        if (!printerSettings.IsValid)
        {
            throw new InvalidOperationException(
                $"Printer '{printerSettings.PrinterName}' is not available.");
        }

        int copies = Math.Clamp(options.Copies ?? 1, 1, 999);
        printerSettings.Copies = (short)copies;
        printerSettings.Collate = false;

        if (!string.IsNullOrWhiteSpace(options.Duplex))
        {
            Duplex duplex = ParseDuplex(options.Duplex!);

            if (duplex != Duplex.Simplex && !printerSettings.CanDuplex)
            {
                throw new InvalidOperationException(
                    $"Printer '{printerSettings.PrinterName}' does not support duplex printing.");
            }

            printerSettings.Duplex = duplex;
        }

        PageSettings page = document.DefaultPageSettings;

        PaperSize? paperSize = null;

        if (!string.IsNullOrWhiteSpace(options.PaperSize))
        {
            paperSize = ResolvePaperSize(printerSettings, options.PaperSize!);

            if (paperSize == null)
            {
                throw new InvalidOperationException(
                    $"Paper size '{options.PaperSize}' is not supported by printer '{printerSettings.PrinterName}'.");
            }
        }
        else
        {
            paperSize = printerSettings.PaperSizes
                .Cast<PaperSize>()
                .FirstOrDefault(p => p.Kind == PaperKind.A4);
        }

        if (paperSize != null)
        {
            page.PaperSize = paperSize;
        }

        if (!string.IsNullOrWhiteSpace(options.PaperSource))
        {
            PaperSource? source = printerSettings.PaperSources
                .Cast<PaperSource>()
                .FirstOrDefault(s => string.Equals(s.SourceName, options.PaperSource, StringComparison.OrdinalIgnoreCase));

            if (source == null)
            {
                throw new InvalidOperationException(
                    $"Paper source '{options.PaperSource}' is not available on printer '{printerSettings.PrinterName}'.");
            }

            page.PaperSource = source;
        }

        page.Margins = new Margins(options.MarginLeft, options.MarginTop, options.MarginRight, options.MarginBottom);
        page.Landscape = string.Equals(options.Orientation, "Landscape", StringComparison.OrdinalIgnoreCase);
        page.Color = options.Color ?? false;

        document.DefaultPageSettings = page;

        string scaleMode = (options.Scale ?? "fit").Trim().ToLowerInvariant();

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

            double scale;

            switch (scaleMode)
            {
                case "actual":
                case "none":
                case "100":
                    scale = 100.0 / Math.Max(1.0, image.HorizontalResolution);
                    break;
                case "fill":
                case "crop":
                    scale = Math.Max((double)bounds.Width / image.Width, (double)bounds.Height / image.Height);
                    break;
                default:
                    scale = Math.Min((double)bounds.Width / image.Width, (double)bounds.Height / image.Height);
                    break;
            }

            int width = (int)(image.Width * scale);
            int height = (int)(image.Height * scale);
            int x = bounds.X + (bounds.Width - width) / 2;
            int y = bounds.Y;

            if (scaleMode is "fill" or "crop")
            {
                e.Graphics.SetClip(bounds);
            }

            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(image, new Rectangle(x, y, width, height));
            e.HasMorePages = false;
        };

        document.Print();
    }

    private static PaperSize? ResolvePaperSize(PrinterSettings printerSettings, string name)
    {
        PaperSize? size = printerSettings.PaperSizes
            .Cast<PaperSize>()
            .FirstOrDefault(p => string.Equals(p.PaperName, name, StringComparison.OrdinalIgnoreCase));

        if (size == null && Enum.TryParse(name, true, out PaperKind kind))
        {
            size = printerSettings.PaperSizes.Cast<PaperSize>().FirstOrDefault(p => p.Kind == kind);
        }

        return size;
    }

    private static Duplex ParseDuplex(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "horizontal" or "short" or "shortedge" or "short-edge" => Duplex.Horizontal,
            "vertical" or "long" or "longedge" or "long-edge" or "true" => Duplex.Vertical,
            _ => Duplex.Simplex
        };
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

internal sealed class PrintRequest
{
    public string Image { get; set; } = "";

    public PrintOptions Options { get; } = new();

    public static PrintRequest Parse(string body, string? contentType)
    {
        body = body.Trim();

        if (body.StartsWith("{"))
        {
            return ParseJson(body);
        }

        bool looksLikeForm =
            (contentType ?? "").IndexOf("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) >= 0
            || body.StartsWith("image=", StringComparison.OrdinalIgnoreCase)
            || body.Contains("&printSettings=", StringComparison.OrdinalIgnoreCase);

        if (looksLikeForm)
        {
            return ParseForm(body);
        }

        return new PrintRequest { Image = body };
    }

    private static PrintRequest ParseJson(string body)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        var request = new PrintRequest();

        if (TryGetString(root, "image", out string? image)
            || TryGetString(root, "documentImage", out image)
            || TryGetString(root, "data", out image))
        {
            request.Image = image ?? "";
        }

        if (root.TryGetProperty("printSettings", out JsonElement printSettings))
        {
            if (printSettings.ValueKind == JsonValueKind.Object)
            {
                request.Options.Apply(printSettings);
            }
            else if (printSettings.ValueKind == JsonValueKind.String)
            {
                string raw = printSettings.GetString() ?? "";

                if (!string.IsNullOrWhiteSpace(raw))
                {
                    using JsonDocument settingsDocument = JsonDocument.Parse(raw);
                    request.Options.Apply(settingsDocument.RootElement);
                }
            }
        }

        request.Options.Apply(root);

        return request;
    }

    private static PrintRequest ParseForm(string body)
    {
        NameValueCollection values = HttpUtility.ParseQueryString(body);
        var request = new PrintRequest
        {
            Image = values["image"] ?? values["documentImage"] ?? values["data"] ?? ""
        };

        string? printSettings = values["printSettings"];

        if (!string.IsNullOrWhiteSpace(printSettings))
        {
            using JsonDocument settingsDocument = JsonDocument.Parse(printSettings);
            request.Options.Apply(settingsDocument.RootElement);
        }

        if (!string.IsNullOrWhiteSpace(values["printer"]))
        {
            request.Options.Printer = values["printer"];
        }

        if (int.TryParse(values["copies"], out int copies))
        {
            request.Options.Copies = copies;
        }

        return request;
    }

    private static bool TryGetString(JsonElement element, string name, out string? value)
    {
        value = null;

        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement property)
            && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString();
            return true;
        }

        return false;
    }
}

internal sealed class PrintOptions
{
    public string? Printer { get; set; }

    public int? Copies { get; set; }

    public string? PaperSize { get; set; }

    public string? Orientation { get; set; }

    public bool? Color { get; set; }

    public string? Duplex { get; set; }

    public int MarginLeft { get; set; }

    public int MarginTop { get; set; }

    public int MarginRight { get; set; }

    public int MarginBottom { get; set; }

    public string? PaperSource { get; set; }

    public string? Scale { get; set; }

    public void Apply(JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty property in settings.EnumerateObject())
        {
            switch (property.Name.ToLowerInvariant())
            {
                case "printer":
                case "printername":
                    Printer = GetString(property.Value) ?? Printer;
                    break;
                case "copies":
                    Copies = GetInt(property.Value) ?? Copies;
                    break;
                case "papersize":
                    PaperSize = GetString(property.Value) ?? PaperSize;
                    break;
                case "orientation":
                    Orientation = GetString(property.Value) ?? Orientation;
                    break;
                case "color":
                case "colour":
                    Color = GetBool(property.Value) ?? Color;
                    break;
                case "duplex":
                    Duplex = GetDuplex(property.Value) ?? Duplex;
                    break;
                case "margin":
                    SetUniformMargin(GetDouble(property.Value));
                    break;
                case "margins":
                    ApplyMargins(property.Value);
                    break;
                case "papersource":
                case "papersourcename":
                case "tray":
                    PaperSource = GetString(property.Value) ?? PaperSource;
                    break;
                case "scale":
                case "scaling":
                case "fit":
                    Scale = GetString(property.Value) ?? Scale;
                    break;
            }
        }
    }

    private void ApplyMargins(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            SetUniformMargin(value.GetDouble());
            return;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty property in value.EnumerateObject())
        {
            double? millimeters = GetDouble(property.Value);

            if (millimeters == null)
            {
                continue;
            }

            int hundredths = ConvertMillimeters(millimeters.Value);

            switch (property.Name.ToLowerInvariant())
            {
                case "left":
                    MarginLeft = hundredths;
                    break;
                case "top":
                    MarginTop = hundredths;
                    break;
                case "right":
                    MarginRight = hundredths;
                    break;
                case "bottom":
                    MarginBottom = hundredths;
                    break;
                case "all":
                case "uniform":
                    MarginLeft = MarginTop = MarginRight = MarginBottom = hundredths;
                    break;
            }
        }
    }

    private void SetUniformMargin(double? millimeters)
    {
        if (millimeters == null)
        {
            return;
        }

        int hundredths = ConvertMillimeters(millimeters.Value);
        MarginLeft = MarginTop = MarginRight = MarginBottom = hundredths;
    }

    private static int ConvertMillimeters(double millimeters)
    {
        return Math.Max(0, (int)Math.Round(millimeters / 25.4 * 100.0));
    }

    private static string? GetString(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? GetInt(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number))
        {
            return number;
        }

        return null;
    }

    private static double? GetDouble(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), out number))
        {
            return number;
        }

        return null;
    }

    private static bool? GetBool(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.GetDouble() != 0;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            string text = value.GetString()?.Trim().ToLowerInvariant() ?? "";

            return text switch
            {
                "true" or "1" or "yes" or "color" or "colour" => true,
                "false" or "0" or "no" or "mono" or "monochrome" or "grayscale" or "grey" => false,
                _ => null
            };
        }

        return null;
    }

    private static string? GetDuplex(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.True)
        {
            return "vertical";
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            return "simplex";
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string text = value.GetString()?.Trim().ToLowerInvariant() ?? "";

        return text switch
        {
            "true" or "vertical" or "long" or "longedge" or "long-edge" => "vertical",
            "horizontal" or "short" or "shortedge" or "short-edge" => "horizontal",
            "simplex" or "none" or "false" => "simplex",
            _ => null
        };
    }
}
