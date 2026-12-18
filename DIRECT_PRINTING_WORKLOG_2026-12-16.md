# Direct Printing - Work Log (2026-12-16)

Status: Direct printing works end to end (API -> client print agent -> Windows printer).
Open issue: after printing, the print window and the sales list page close automatically.

## 1. Problem reported

- Clicking Print opened the normal browser print preview; no API hit.
- After fixing that: the API call worked, but printing failed with
  `POST http://localhost:10089/ net::ERR_CONNECTION_REFUSED` - nothing was listening
  on port 10089 (the local Windows print agent did not exist).

## 2. Root cause analysis

- The design's live print paths still called `window.print()` / `printJS()`
  (`criticalPrintPart()` and the auto-print block at the end of `MasterTermsFunc()`).
  `directPrintBill()` was only wired to the new toolbar button, so the Print the user
  clicked never reached the API.
- The design files actually served by the API (`Document_Designs/...`) did not contain
  the direct print code at all - only the local `js.txt`/`html.txt` copies did.
- The backend was fine: `POST /api/print/PrintDocument` returns
  `printMode: "ClientAgent"` + `agentUrl` + `printJobId`, and the browser must then
  forward the rendered image to the local agent at `http://localhost:10089`.
  That agent did not exist.

## 3. Frontend changes (`js.txt`)

Only `js.txt` is changed. `SB_TESTFIRST.html` / `SB_TESTFIRST.js` in
`Document_Designs/RONTESTCOMP8283/SalesBill/` were temporarily updated and then
restored to their original content (no net change).

- `directPrintBill()` now calls the API with the app's jQuery convention:

  ```js
  $.ajax({
      url: getDirectPrintApiUrl(),
      contentType: 'application/json; charset=utf-8',
      data: JSON.stringify(printRequest),
      method: 'post',
      success: ...,
      error: ...,
      complete: ...
  });
  ```

- `getDirectPrintApiUrl()`:

  ```js
  var apiBase = (typeof Api_rootname !== "undefined" && Api_rootname) ? Api_rootname : "";
  return apiBase + '/api/print/PrintDocument?v=' + (new Date().getMilliseconds()) +
         '&qr=' + sessionStorage.getItem("hr_info_system_session_PassCode");
  ```

- `sendToLocalPrintAgent()` now uses `$.ajax` (`text/plain`, 60 s timeout) against
  `agentUrl + "?id=" + encodeURIComponent(printJobId)` with the image data URL as body.
- `criticalPrintPart()` and the auto-print block in `MasterTermsFunc()` now start with
  `directPrintBill(); return;` - the old `window.print()` / `printJS()` code below is
  dead code, so no browser print preview opens.
- `node --check` passes.

Request body sent to the API:

```json
{
  "documentNumber": "SB/0002",
  "documentName": "<report title>",
  "documentImage": "data:image/png;base64,....",
  "printSettings": { "copies": 1, "paperSize": "A4", "orientation": "Portrait", "color": false, "duplex": false }
}
```

The backend forces one copy and A4 / portrait / B&W / single-sided.

## 4. New Local Print Agent (`test1/PrintAgent/`)

A small Windows tray app that receives the job from the browser and prints it.

Files:

- `PrintAgent.csproj` - `WinExe`, `net8.0-windows`, WinForms (tray), PerMonitorV2 DPI,
  `System.Drawing.Common`.
- `Program.cs` - the agent:
  - `HttpListener` on `http://localhost:10089/` (localhost only, no admin needed).
  - Accepts `POST /?id=<jobId>` with a base64 / data-URL image body.
  - Prints through the Windows spooler (`PrintDocument`): one copy, A4, portrait,
    black-and-white, image scaled to the page, centered horizontally.
  - Printer: `PrinterName` from settings, otherwise the Windows default.
  - Returns plain text (`Printed <id>` / `Print failed: ...`) with CORS headers
    (`Access-Control-Allow-Origin`, `-Methods`, `-Headers`, `-Private-Network`).
  - Tray icon menu: status, printer, Open settings, Open log, Exit.
  - Single instance (mutex); background listener thread.
  - Settings: `%LOCALAPPDATA%\PrintAgent\PrintAgent.settings.json`
    (`{ "Port": 10089, "PrinterName": "" }`), created with defaults on first run.
    Command line overrides: `--port <n>`, `--printer "<name>"` (not persisted).
  - Log: `%LOCALAPPDATA%\PrintAgent\PrintAgent.log`.
- `app.manifest` - Windows 10/11 compatibility.
- `install.ps1` - publishes a self-contained single-file exe and installs it:
  - `dotnet publish -c Release -r win-x64 --self-contained true
     -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
     -p:EnableCompressionInSingleFile=true`
  - Copies `PrintAgent.exe` (~72 MB, no .NET needed on the client) to
    `%LOCALAPPDATA%\PrintAgent\app\`.
  - Creates `Print Agent.lnk` in the user's Startup folder (runs at logon).
  - Creates the settings file if missing and starts the agent.
  - Usage: `install.ps1 [-PrinterName "Canon MF110/910"] [-Port 10089] [-NoStart]`
- `uninstall.ps1` - stops the agent, removes the Startup shortcut and
  `%LOCALAPPDATA%\PrintAgent`.
- `publish/PrintAgent.exe` - built single-file executable.

HTTP contract between browser and agent:

```
POST http://localhost:10089/?id=<printJobId>
Content-Type: text/plain

data:image/png;base64,....
```

Response: `200 Printed <printJobId>` or `500 Print failed: <reason>`.

## 5. Verification performed

- `dotnet build PrintAgent.csproj -c Release` -> 0 warnings, 0 errors.
- Self-contained single-file publish -> `PrintAgent.exe` (~71.5 MB compressed).
- Runtime test of the published exe:
  - starts and listens on 10089;
  - test POST returns `500 Print failed: Printer '__NOPE__' is not available.`
    (validates listener, payload decoding, CORS headers, error path, logging);
  - settings file stays at defaults when `--printer` is passed on the command line;
  - log records the listening state and the failed job.
- `install.ps1 -NoStart` then `uninstall.ps1` round trip:
  exe installed, Startup shortcut created, then everything removed again.
  The agent is NOT currently installed on this machine.

## 6. Deployment notes

- The print agent must run on every client PC (printer is attached there), started at
  logon. Install with:

  ```powershell
  cd C:\Users\ADMIN\Downloads\test1\PrintAgent
  powershell -ExecutionPolicy Bypass -File .\install.ps1 -PrinterName "Canon MF110/910"
  ```

- The updated design (`js.txt`, and the toolbar in `html.txt` if wanted) must be
  deployed to the server's `Document_Designs` folder (via the design editor /
  `API_Doc_Design_Update`) - editing the local copies alone has no effect.
- If the printer is attached to the API host instead, set `Printing:Mode` to
  `"Server"` and `Printing:PrinterName` in `appsettings.json`; no agent is needed then.

## 7. Open issue

After a bill prints, both the print window and the sales list page close.

- Nothing in `js.txt` or the print agent closes windows.
- The closing comes from the host app (`jsSales_Invoice_infos.js`), most likely its
  post-print cleanup: previously `window.print()` blocked the page until the dialog
  was dismissed; now the direct print finishes fast and the cleanup closes the
  windows immediately.
- Not fixed yet - needs the host app source (`jsSales_Invoice_infos.js`, around
  lines 11400-11480) to locate and adjust the close logic.
