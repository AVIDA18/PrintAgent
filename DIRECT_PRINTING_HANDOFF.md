# Direct Printing – Work Log & Handoff

Date: 2026-12-15
Status: Implementation complete, compiles cleanly. Runtime testing with a real printer/agent still pending.

## Goal

Add direct printing (no browser print dialog, no `window.print()`) for the report
designs. Frontend sends static print settings to an ASP.NET Core endpoint; the
backend validates them, enforces one copy, and dispatches the job.

## Key decision (deployment reality)

- `cstc.web.api` is a remote ASP.NET Core Web API (IIS/Kestrel, remote SQL server).
- Report designs run in the client browser. Existing designs already post the
  rendered bill image to a local Windows print agent at `http://localhost:10089`
  (`criticalPrintPart()` in `js.txt`).
- Therefore the printer is normally attached to the **client PC**. A remote API
  cannot reach a client USB printer, so the API validates/records the job and the
  browser forwards it to the local agent (`Mode = ClientAgent`).
- A true server-side spooler path (`Mode = Server`) is implemented for printers
  installed/shared on the API host.

## Backend changes (`cstc.web.api`)

New files:

- `Model/Printing/PrintSettingsDto.cs` – Copies, PaperSize, Orientation, Color, Duplex.
- `Model/Printing/PrintRequestDto.cs` – DocumentNumber, DocumentName, DocumentImage (base64 data URL), PrintSettings.
- `Model/Printing/PrintJob.cs` – validated job passed to the service.
- `Model/Printing/PrintResult.cs` – Success, Message, PrintMode, PrintJobId, AgentUrl + factories.
- `Services/Printing/IPrintingService.cs` – `Task<PrintResult> PrintAsync(PrintJob, CancellationToken)`.
- `Services/Printing/PrintingOptions.cs` – config options + `PrintingModes`.
- `Services/Printing/PrintingService.cs` – normalizes settings, prints via Windows spooler or routes to client agent.
- `Controllers/PrintController.cs` – `POST api/print/PrintDocument?qr={passCode}`.

Modified files:

- `Program.cs` – registered options and service:
  - `builder.Services.Configure<PrintingOptions>(builder.Configuration.GetSection(PrintingOptions.SectionName));`
  - `builder.Services.AddScoped<IPrintingService, PrintingService>();`
- `appsettings.json` – added `Printing` section.
- `cstc.web.api.csproj` – added `System.Drawing.Common` (Windows print spooler access).

### Endpoint contract

`POST /api/print/PrintDocument?qr={passCode}` (JSON body):

```json
{
  "documentNumber": "SB-0001",
  "documentName": "SalesBill/SB_TESTFIRST",
  "documentImage": "data:image/png;base64,....",
  "printSettings": {
    "copies": 1,
    "paperSize": "A4",
    "orientation": "Portrait",
    "color": false,
    "duplex": false
  }
}
```

Response (`PrintResult`):

```json
{ "success": true, "message": "...", "printMode": "Server|ClientAgent", "printJobId": "...", "agentUrl": "http://localhost:10089" }
```

Behavior:

- Validates `qr`, DTO, document number, and image data URL.
- Resolves company DB with the existing `GetDBNameByPassCode`.
- Forces `copies = 1` in the controller and again in the service.
- Always applies A4 / portrait / black-and-white / single-sided.
- Server mode prints to `Printing:PrinterName` (or host default) through the spooler.
- ClientAgent mode returns the agent URL + job id so the browser can forward the job.
- Exceptions are caught, logged, and returned as `{ success: false, message }`.

### Configuration

```json
"Printing": {
  "Enabled": true,
  "Mode": "ClientAgent",
  "PrinterName": "",
  "AgentUrl": "http://localhost:10089",
  "MaxDocumentBytes": 10485760
}
```

- `Mode: "Server"` – API host prints; set `PrinterName` (empty = host default).
- `Mode: "ClientAgent"` – browser forwards to the local Windows print agent.

## Frontend changes

- `html.txt` – added a Print toolbar/button (`#direct_print_toolbar`, `#btn_direct_print`)
  with `data-html2canvas-ignore="true"` so it is not captured in the printed image.
- `js.txt` – added at the top:
  - `DIRECT_PRINT_SETTINGS` (the static settings object).
  - `directPrintBill()` – renders `#container` with the existing `html2canvas`, POSTs to the API with Fetch, shows success/error, and forwards to the local agent when the API returns `printMode: "ClientAgent"`.
  - `sendToLocalPrintAgent()`, `getDirectPrintApiUrl()`, `setDirectPrintButtonState()`.
- No `window.print()`, no browser print dialog, no print settings form.

## Verification done

- `dotnet build cstc.web.api.csproj -c Debug` → Build succeeded, 0 errors.
- `node --check` on the modified `js.txt` → syntax OK.
- `appsettings.json` parses as valid JSON.

## Where to continue tomorrow

1. Runtime test with a real printer:
   - Client printer: run the Windows print agent on `localhost:10089`, open a bill, click Print.
   - Server/network printer: set `Printing:Mode = "Server"` and `Printing:PrinterName`, click Print.
   - Send `copies: 5` from a client to confirm the backend still prints one copy.
2. The local Windows print agent is not part of this repository; confirm its
   contract (`?id=` + image body) matches `sendToLocalPrintAgent()`.
3. Authorization follow-up: `PrintController` is a dedicated controller, so the
   global `AccountsApiAccessFilter` (which only checks `accountsApi`) does not
   apply to it. Decide whether to add JWT/permission checks for the print endpoint.
4. Not implemented (out of scope for this stage): print settings UI, PDF download,
   PDF preview. The settings are intentionally static in `js.txt` for now.

## Useful commands

```powershell
cd C:\Users\ADMIN\Downloads\test1\cstc.web.api
dotnet build cstc.web.api.csproj -c Debug
dotnet run --project cstc.web.api.csproj
```
