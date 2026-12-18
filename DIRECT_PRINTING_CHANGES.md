# Direct Printing – Change Log (actual file changes)

Date: 2026-12-15
Source: `git diff` / `git status` in `cstc.web.api` plus the edited frontend files.
Note: XML doc comments are omitted below for brevity; the code otherwise matches the files.

## Backend (`cstc.web.api`) – git status

```
 M Controllers/accountsApiController.cs
 M Program.cs
 M cstc.web.api.csproj
?? Controllers/PrintController.cs
?? Model/Printing/
?? Services/Printing/
```

(`appsettings.json` is gitignored, so it does not appear in git status.)

### `Program.cs` (modified)

```diff
 using cstc.web.api.Services;
+using cstc.web.api.Services.Printing;
 using Hangfire;
@@
 builder.Services.AddScoped<JwtService>();

+// Register direct printing service
+builder.Services.Configure<PrintingOptions>(
+    builder.Configuration.GetSection(PrintingOptions.SectionName));
+builder.Services.AddScoped<IPrintingService, PrintingService>();
+
```

### `cstc.web.api.csproj` (modified)

```diff
     <PackageReference Include="RestSharp" Version="114.0.0" />
+    <PackageReference Include="System.Drawing.Common" Version="9.0.0" />
     <PackageReference Include="Swashbuckle.AspNetCore" Version="6.6.2" />
```

### `appsettings.json` (modified, gitignored)

Added after the `DatabasePublisher` section:

```json
"Printing": {
  "Enabled": true,
  "Mode": "ClientAgent",
  "PrinterName": "",
  "AgentUrl": "http://localhost:10089",
  "MaxDocumentBytes": 10485760
},
```

### `Controllers/accountsApiController.cs` (modified)

Added endpoint `getPrintDoc_Format_sales` (returns the HTML design from `Document_Designs`):

```csharp
[HttpPost("getPrintDoc_Format_sales")]
[Tags("System Update Report")]
public async Task<IActionResult> getPrintDoc_Format_sales(
    [FromQuery] string qr,
    Dictionary<string, string> data)
{
    var dynamicObj = new
    {
        hasspasscode = qr,
        Bill_Number = data.GetValueOrDefault("Doc_Num") ?? ""
    };

    var repo = new Repository<object>(
        DBConnectionType.Main,
        GetDBNameByPassCode(qr)
    );

    var resultSet = repo.GetRecordset(
        dynamicObj,
        "dbo.getPrintDoc_Format_sales"
    );

    if (resultSet != null &&
        resultSet.Tables.Count > 0 &&
        resultSet.Tables[0].Rows.Count > 0)
    {
        string htmlPath = "Document_Designs/" + (data.GetValueOrDefault("doc_name") ?? "") + ".html";

        if (string.IsNullOrWhiteSpace(htmlPath))
            return BadRequest("HTML document path is missing.");

        if (!System.IO.File.Exists(htmlPath))
            return NotFound("HTML document not found.");

        string htmlContent = await System.IO.File.ReadAllTextAsync(htmlPath);

        return Content(htmlContent, "text/html");
    }

    return Ok("[]");
}
```

### `Controllers/PrintController.cs` (new)

```csharp
[ApiController]
[Route("api/print")]
[Tags("Printing")]
public class PrintController : BaseController<PrintController>
{
    private readonly IPrintingService _printingService;

    public PrintController(
        ILogger<PrintController> logger,
        IConfiguration configuration,
        JwtService jwtService,
        IPrintingService printingService)
        : base(logger, configuration, jwtService)
    {
        _printingService = printingService;
    }

    [HttpPost("PrintDocument")]
    [Consumes("application/json")]
    public async Task<IActionResult> PrintDocument(
        [FromQuery] string qr,
        [FromBody] PrintRequestDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(qr))
                return Unauthorized(PrintResult.Fail("Missing company pass code (qr)."));

            if (request == null)
                return BadRequest(PrintResult.Fail("Print request is required."));

            if (!ModelState.IsValid)
                return BadRequest(PrintResult.Fail("Invalid print request."));

            if (string.IsNullOrWhiteSpace(request.DocumentNumber))
                return BadRequest(PrintResult.Fail("Document number is required."));

            if (string.IsNullOrWhiteSpace(request.DocumentImage) ||
                !request.DocumentImage.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                return BadRequest(PrintResult.Fail("A rendered document image is required."));

            string companyDatabase = GetDBNameByPassCode(qr) ?? "";
            if (string.IsNullOrWhiteSpace(companyDatabase))
                return Unauthorized(PrintResult.Fail("Invalid company pass code."));

            request.PrintSettings ??= new PrintSettingsDto();
            request.PrintSettings.Copies = 1; // one copy regardless of client value

            var job = new PrintJob
            {
                DocumentNumber = request.DocumentNumber.Trim(),
                DocumentName = request.DocumentName,
                DocumentImage = request.DocumentImage,
                Settings = request.PrintSettings,
                CompanyDatabase = companyDatabase
            };

            PrintResult result = await _printingService.PrintAsync(job, cancellationToken);

            if (result.Success)
                return Ok(result);

            return StatusCode(StatusCodes.Status500InternalServerError, result);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Unhandled error while processing a print request.");
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                PrintResult.Fail("Printing failed: " + ex.Message));
        }
    }
}
```

### `Model/Printing/PrintSettingsDto.cs` (new)

```csharp
public class PrintSettingsDto
{
    public int Copies { get; set; } = 1;
    public string PaperSize { get; set; } = "A4";
    public string Orientation { get; set; } = "Portrait";
    public bool Color { get; set; }
    public bool Duplex { get; set; }
}
```

### `Model/Printing/PrintRequestDto.cs` (new)

```csharp
public class PrintRequestDto
{
    [Required]
    public string DocumentNumber { get; set; } = "";
    public string? DocumentName { get; set; }
    [Required]
    public string DocumentImage { get; set; } = "";
    public PrintSettingsDto PrintSettings { get; set; } = new();
}
```

### `Model/Printing/PrintJob.cs` (new)

```csharp
public class PrintJob
{
    public string DocumentNumber { get; set; } = "";
    public string? DocumentName { get; set; }
    public string DocumentImage { get; set; } = "";
    public PrintSettingsDto Settings { get; set; } = new();
    public string CompanyDatabase { get; set; } = "";
}
```

### `Model/Printing/PrintResult.cs` (new)

```csharp
public class PrintResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string PrintMode { get; set; } = "Server";
    public string? PrintJobId { get; set; }
    public string? AgentUrl { get; set; }

    public static PrintResult Ok(string printJobId, string message = "Document sent to printer successfully.")
        => new PrintResult { Success = true, Message = message, PrintMode = "Server", PrintJobId = printJobId };

    public static PrintResult ForClientAgent(string printJobId, string agentUrl, string message)
        => new PrintResult { Success = true, Message = message, PrintMode = "ClientAgent", PrintJobId = printJobId, AgentUrl = agentUrl };

    public static PrintResult Fail(string message)
        => new PrintResult { Success = false, Message = message };
}
```

### `Services/Printing/IPrintingService.cs` (new)

```csharp
public interface IPrintingService
{
    Task<PrintResult> PrintAsync(PrintJob job, CancellationToken cancellationToken = default);
}
```

### `Services/Printing/PrintingOptions.cs` (new)

```csharp
public class PrintingOptions
{
    public const string SectionName = "Printing";
    public bool Enabled { get; set; } = true;
    public string Mode { get; set; } = PrintingModes.Server;
    public string PrinterName { get; set; } = "";
    public string AgentUrl { get; set; } = "http://localhost:10089";
    public long MaxDocumentBytes { get; set; } = 10 * 1024 * 1024;
}

public static class PrintingModes
{
    public const string Server = "Server";
    public const string ClientAgent = "ClientAgent";
}
```

### `Services/Printing/PrintingService.cs` (new)

```csharp
public class PrintingService : IPrintingService
{
    private const int SingleAuthorizedCopy = 1;
    private readonly PrintingOptions _options;
    private readonly ILogger<PrintingService> _logger;

    public PrintingService(IOptions<PrintingOptions> options, ILogger<PrintingService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PrintResult> PrintAsync(PrintJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        string printJobId = $"{job.DocumentNumber}-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        PrintSettingsDto settings = NormalizeSettings(job.Settings);

        try
        {
            if (!_options.Enabled)
                return PrintResult.Fail("Printing is disabled by server configuration.");

            if (string.Equals(_options.Mode, PrintingModes.ClientAgent, StringComparison.OrdinalIgnoreCase))
                return PrintResult.ForClientAgent(
                    printJobId,
                    _options.AgentUrl,
                    "Print request validated. Continue on the local print agent.");

            (byte[] imageBytes, string contentType) = DecodeDataUrl(job.DocumentImage);

            if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return PrintResult.Fail("Only image documents can be printed by the server printer.");
            if (imageBytes.Length == 0)
                return PrintResult.Fail("The document image is empty.");
            if (imageBytes.Length > _options.MaxDocumentBytes)
                return PrintResult.Fail($"The document image exceeds the {_options.MaxDocumentBytes} byte limit.");

            await Task.Run(() => PrintImage(imageBytes, settings, job, printJobId), cancellationToken);

            return PrintResult.Ok(printJobId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Print job {PrintJobId} for document {DocumentNumber} failed.", printJobId, job.DocumentNumber);
            return PrintResult.Fail("Printing failed: " + ex.Message);
        }
    }

    private PrintSettingsDto NormalizeSettings(PrintSettingsDto? received)
    {
        received ??= new PrintSettingsDto();

        if (received.Copies != SingleAuthorizedCopy)
            _logger.LogWarning("Requested copies {Copies} reduced to the single authorized copy.", received.Copies);

        return new PrintSettingsDto
        {
            Copies = SingleAuthorizedCopy,
            PaperSize = "A4",
            Orientation = "Portrait",
            Color = false,
            Duplex = false
        };
    }

    private void PrintImage(byte[] imageBytes, PrintSettingsDto settings, PrintJob job, string printJobId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Server-side printing requires a Windows host.");

        using var stream = new MemoryStream(imageBytes);
        using var image = Image.FromStream(stream);
        using var printDocument = new PrintDocument();

        if (!string.IsNullOrWhiteSpace(_options.PrinterName))
            printDocument.PrinterSettings.PrinterName = _options.PrinterName;

        if (!printDocument.PrinterSettings.IsValid)
            throw new InvalidOperationException($"Printer '{printDocument.PrinterSettings.PrinterName}' is not available on the print server.");

        printDocument.PrinterSettings.Copies = (short)settings.Copies;
        printDocument.PrinterSettings.Collate = false;
        printDocument.PrinterSettings.Duplex = Duplex.Simplex;

        PageSettings pageSettings = printDocument.DefaultPageSettings;
        pageSettings.Landscape = false;
        pageSettings.Color = false;
        pageSettings.Margins = new Margins(0, 0, 0, 0);

        PaperSize? a4 = printDocument.PrinterSettings.PaperSizes
            .Cast<PaperSize>()
            .FirstOrDefault(p => p.Kind == PaperKind.A4);
        if (a4 != null)
            pageSettings.PaperSize = a4;

        printDocument.DefaultPageSettings = pageSettings;

        printDocument.PrintPage += (sender, e) =>
        {
            if (e.Graphics == null) { e.HasMorePages = false; return; }

            Rectangle bounds = e.MarginBounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
                bounds = e.PageBounds;

            double scale = Math.Min((double)bounds.Width / image.Width, (double)bounds.Height / image.Height);
            int width = (int)(image.Width * scale);
            int height = (int)(image.Height * scale);
            int x = bounds.X + (bounds.Width - width) / 2;
            int y = bounds.Y;

            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(image, new Rectangle(x, y, width, height));
            e.HasMorePages = false;
        };

        printDocument.Print();
    }

    private static (byte[] Bytes, string ContentType) DecodeDataUrl(string dataUrl)
    {
        if (string.IsNullOrWhiteSpace(dataUrl) || !dataUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Document image must be a base64 data URL.");

        int commaIndex = dataUrl.IndexOf(',');
        if (commaIndex < 0)
            throw new FormatException("Document image data URL is malformed.");

        string metadata = dataUrl.Substring(5, commaIndex - 5);
        if (!metadata.Contains("base64", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Document image must be base64 encoded.");

        string contentType = metadata.Split(';')[0];
        byte[] bytes = Convert.FromBase64String(dataUrl.Substring(commaIndex + 1));

        return (bytes, contentType);
    }
}
```

## Frontend (not in a git repo, no diff available)

### `html.txt` (modified) – added at the top of `#container`

```html
<!-- Direct print toolbar (excluded from the rendered document) -->
<div id="direct_print_toolbar" data-html2canvas-ignore="true"
     style="display:flex;justify-content:flex-end;align-items:center;gap:10px;padding:6px 10px;">
    <span id="direct_print_status" style="font-size:14px;color:#333;"></span>
    <button id="btn_direct_print" type="button" onclick="directPrintBill();"
            style="padding:6px 18px;font-size:14px;font-weight:bold;cursor:pointer;">
        Print
    </button>
</div>
```

### `js.txt` (modified) – added block at the top of the file

```javascript
var DIRECT_PRINT_SETTINGS = {
    copies: 1,
    paperSize: "A4",
    orientation: "Portrait",
    color: false,
    duplex: false
};

var DIRECT_PRINT_DOCUMENT_NAME = "";

function directPrintBill() {
    var documentNumber = nullToString($("#invoice_number").text()).trim();

    if (documentNumber === "") {
        showErrorMessage("Printing Error ! :: Document number not found.");
        return;
    }

    var container = document.getElementById("container");

    if (!container || typeof html2canvas === "undefined") {
        showErrorMessage("Printing Error ! :: Print container is not available.");
        return;
    }

    setDirectPrintButtonState(true);

    html2canvas(container, { scale: 2 }).then(function (canvas) {
        var documentImage = canvas.toDataURL("image/png", 1);

        var printRequest = {
            documentNumber: documentNumber,
            documentName: DIRECT_PRINT_DOCUMENT_NAME || nullToString($("#title").html()).trim(),
            documentImage: documentImage,
            printSettings: DIRECT_PRINT_SETTINGS
        };

        return fetch(getDirectPrintApiUrl(), {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(printRequest)
        }).then(function (response) {
            return response.json().catch(function () { return {}; })
                .then(function (body) { return { ok: response.ok, body: body }; });
        }).then(function (result) {
            if (!result.ok || !result.body.success) {
                throw new Error(result.body.message || "Printing failed.");
            }

            if (result.body.printMode === "ClientAgent" && result.body.agentUrl) {
                return sendToLocalPrintAgent(result.body.agentUrl, result.body.printJobId, documentImage);
            }

            showSuccessMessage(result.body.message || "Printed successfully.");
        });
    }).catch(function (error) {
        showErrorMessage("Printing Error ! :: " + (error && error.message ? error.message : error));
    }).then(function () {
        setDirectPrintButtonState(false);
    });
}

function sendToLocalPrintAgent(agentUrl, printJobId, documentImage) {
    return fetch(agentUrl + "?id=" + encodeURIComponent(printJobId), {
        method: "POST",
        headers: { "Content-Type": "text/plain" },
        body: documentImage
    }).then(function (response) {
        if (!response.ok) {
            throw new Error("Local print agent failed (HTTP " + response.status + ").");
        }
        return response.text().catch(function () { return ""; });
    }).then(function (agentResponse) {
        showSuccessMessage(agentResponse || "Sent to the local print agent successfully.");
    });
}

function getDirectPrintApiUrl() {
    var apiBase = (typeof Api_rootname !== "undefined" && Api_rootname) ? Api_rootname : "";
    var passCode = sessionStorage.getItem("hr_info_system_session_PassCode") || "";
    return apiBase + "/api/print/PrintDocument?qr=" + encodeURIComponent(passCode);
}

function setDirectPrintButtonState(isPrinting) {
    var button = document.getElementById("btn_direct_print");
    var status = document.getElementById("direct_print_status");

    if (button) {
        button.disabled = isPrinting;
        button.innerHTML = isPrinting ? "Printing..." : "Print";
    }

    if (status) {
        status.innerHTML = isPrinting ? "Sending print request..." : "";
    }
}
```

## Behavior notes

- The controller and the service both force `copies = 1`.
- Always A4 / portrait / black-and-white / single-sided.
- `Mode = "Server"`: prints on the API host via the Windows spooler (`Printing:PrinterName`, empty = host default).
- `Mode = "ClientAgent"`: returns the agent URL + job id; the browser forwards the job to `http://localhost:10089`.
- Exceptions are caught, logged, and returned as `{ success: false, message }`.

## Verification

- `dotnet build cstc.web.api.csproj -c Debug` → build succeeded, 0 errors.
- `node --check` on the modified `js.txt` → syntax OK.
- `appsettings.json` parses as valid JSON.

## Not yet done

- Runtime test with a real printer/agent.
- Confirm the local Windows print agent contract (`?id=` + image body) matches `sendToLocalPrintAgent()`.
- Decide on authorization for `PrintController` (the global `AccountsApiAccessFilter` does not apply to it).
- Print settings UI, PDF download, and PDF preview are out of scope for this stage.
