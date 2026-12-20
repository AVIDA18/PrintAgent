# PrintAgent: From Zero to Hero

A step-by-step guide to building, understanding, and shipping the PrintAgent project.
Every step explains **what** we do, **why** we do it, and answers the questions that
usually come up along the way.

---

## 0. The mental model

Before touching code, get the shape of the thing in your head.

```
Browser / frontend (html2canvas renders the bill to a PNG)
        |
        |  HTTP POST  http://localhost:10089/?id=<jobId>
        |  body: image (+ optional printSettings)
        v
PrintAgent.exe  (a small .NET 8 Windows tray app)
        |
        |  System.Drawing.Printing.PrintDocument
        v
Windows print spooler  ->  whichever printer is selected
```

Three ideas drive the whole project:

1. **Browsers cannot print silently to a chosen printer.** `window.print()` opens a
   dialog. To print without a dialog, you need a native helper. PrintAgent is that helper.
2. **It is a local HTTP server, not a web app.** `HttpListener` listens on
   `localhost:10089`; anything on the same machine can POST a job to it.
3. **The payload is an image.** The frontend renders the bill with `html2canvas`,
   sends the PNG, and the agent draws that PNG onto a printed page.

---

## 1. Prerequisites

| Tool | Why |
| --- | --- |
| Windows 10/11 | The app uses WinForms, the tray icon, and the Windows print spooler. |
| .NET 8 SDK | To build. (`dotnet --version` should print `8.x`.) |
| A code editor | Visual Studio 2022, Rider, or VS Code with the C# extension. |
| A printer (physical or "Microsoft Print to PDF") | To test printing. |

Check your setup:

```powershell
dotnet --version
dotnet --list-sdks
```

**Q: Why .NET 8 and not something older?**
It is the current LTS at the time of writing, and `net8.0-windows` gives you WinForms,
`System.Drawing.Printing`, and the tray icon in one framework with no extra runtime
dependencies on the target machine (if you publish self-contained).

---

## 2. Create the project

From an empty folder:

```powershell
dotnet new winforms -n PrintAgent
cd PrintAgent
```

**Q: Why the WinForms template?**
The agent has no visible window, but it does use WinForms types: `NotifyIcon` for the
tray icon and `Application.Run()` for the message loop. A WinForms project wires those
up correctly, including the `[STAThread]` entry point requirement.

**Q: Why does the entry point need `[STAThread]`?**
Windows UI objects (tray icon, dialogs, clipboard) use COM under the hood and expect a
single-threaded apartment. Without `[STAThread]`, the tray icon and `MessageBox` can
behave unpredictably or throw.

If you prefer starting from a console template, the only real difference is the csproj:

```xml
<OutputType>WinExe</OutputType>
<UseWindowsForms>true</UseWindowsForms>
<TargetFramework>net8.0-windows</TargetFramework>
```

**Q: Why `WinExe` and not `Exe`?**
`WinExe` produces a GUI subsystem executable: no console window pops up when the user
double-clicks it. `Exe` would open a black console window alongside the tray icon.

---

## 3. Understand the csproj

The project file is deliberately small:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <UseWindowsForms>true</UseWindowsForms>
    <ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>
    <RootNamespace>PrintAgent</RootNamespace>
    <AssemblyName>PrintAgent</AssemblyName>
    <ApplicationManifest>app.manifest</ApplicationManifest>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="System.Drawing.Common" Version="9.0.0" />
  </ItemGroup>
</Project>
```

Line by line:

- **`TargetFramework net8.0-windows`** - the `-windows` suffix unlocks Windows-only APIs
  (WinForms, registry, printing). Without it, `System.Drawing.Printing` is not available.
- **`ImplicitUsings`** - auto-adds common `using` lines (`System`, `System.IO`, `System.Linq`, ...).
- **`Nullable`** - the compiler warns when a reference could be `null`. It is why the code
  is full of `?` (`HttpListener? _listener`).
- **`ApplicationHighDpiMode PerMonitorV2`** - makes the app scale correctly on high-DPI
  and mixed-DPI monitors instead of looking blurry.
- **`ApplicationManifest app.manifest`** - declares DPI awareness to Windows at startup.
- **`System.Drawing.Common`** - supplies `Image` and `PrintDocument` on Windows.

**Q: Is `System.Drawing.Common` cross-platform?**
No. Since .NET 6 it is Windows-only. That is fine here because the whole app is Windows-only.

---

## 4. The application skeleton

The entry point does five things, in order:

```csharp
[STAThread]
private static void Main(string[] args)
{
    Directory.CreateDirectory(DataFolder);

    using Mutex mutex = new(true, "PrintAgent-SingleInstance", out bool isFirstInstance);
    if (!isFirstInstance)
    {
        MessageBox.Show("The print agent is already running.", ...);
        return;
    }

    _settings = AgentSettings.Load(SettingsPath, args);

    if (!StartListener()) { /* show error, return */ }

    ApplicationConfiguration.Initialize();
    CreateTrayIcon();
    Application.Run();
    StopListener();
}
```

Why each step:

1. **Create the data folder first** - settings and logs live in
   `%LocalAppData%\PrintAgent\`, which may not exist on a fresh machine.
2. **Mutex = single instance.** Two agents on the same port would fight over the listener.
   The mutex is named and system-wide, so the second copy exits immediately.
   *Trade-off:* because the name is fixed, you cannot run two agents on two different
   ports for two printers. That is a known limitation of the current design.
3. **Load settings** - from JSON, then let command-line arguments override them.
4. **Start the listener** - if the port is taken, tell the user and exit.
5. **Tray icon + message loop** - `Application.Run()` keeps the process alive with no
   console; the tray menu gives the user "Open settings", "Open log", and "Exit".

**Q: Why keep the process alive at all? If the listener is a background thread, wouldn't it die?**
`ListenLoop` runs on a background thread. In .NET, a process exits when all *foreground*
threads finish. `Application.Run()` runs the UI message loop on the main (foreground)
thread, so the process stays alive until the user exits from the tray menu.

---

## 5. The HTTP listener

```csharp
_listener = new HttpListener();
_listener.Prefixes.Add($"http://localhost:{_settings.Port}/");
_listener.Start();
```

Then a background thread accepts requests forever:

```csharp
while (true)
{
    HttpListenerContext context = listener.GetContext();   // blocks
    ThreadPool.QueueUserWorkItem(_ => Handle(context));    // handle concurrently
}
```

**Q: Why `HttpListener` instead of ASP.NET Core?**
`HttpListener` is part of the base framework, needs no NuGet packages, no startup
configuration, and no extra files. For a single endpoint on localhost it is the smallest
possible server. The trade-off is that it is Windows-only and lower level.

**Q: Why bind to `localhost` and not `+` or `0.0.0.0`?**
Binding to `localhost` means only the same machine can connect. Binding wider would let
other machines print through your PC, and typically requires an administrator URL ACL
(`netsh http add urlacl ...`). Localhost keeps it safe and admin-free.

**Q: Why `ThreadPool.QueueUserWorkItem`?**
`GetContext()` returns one request at a time. If you printed on the accept thread, the
agent would reject/delay every other request while one job prints. Handing each request
to the thread pool keeps the listener responsive. Each request creates its own
`PrintDocument`, so jobs do not share print state.

**Q: Why is there a `try/catch` around `GetContext()` that just returns?**
When the listener is stopped (user clicks Exit), `GetContext()` throws. Returning then
ends the loop cleanly instead of crashing the background thread.

---

## 6. Handling a request

`Handle` is the request pipeline:

1. **Add CORS headers** (see section 10).
2. **`OPTIONS` -> 204.** Browsers send a preflight before cross-origin POSTs.
3. **Anything other than `POST` -> 405.** There is nothing to GET.
4. **Read `?id=`** - used only in the log and the response text.
5. **Read the body** with the request's encoding.
6. **Parse the payload** into an image plus options.
7. **Decode and print.**
8. **Always `response.Close()`** in `finally`, or the client hangs.

Status codes used:

| Code | Meaning here |
| --- | --- |
| 200 | Printed (handed to the spooler). |
| 204 | CORS preflight succeeded. |
| 400 | Empty body, missing image, bad base64, or bad settings JSON. |
| 405 | Method was not POST. |
| 500 | The print itself failed (printer missing, bad paper size, ...). |

**Q: Why does 200 not guarantee ink on paper?**
`document.Print()` hands the job to the Windows spooler. If the printer is offline, the
job is queued or fails later in the spooler. The agent only knows that spooling succeeded.

---

## 7. Payload parsing (the flexible part)

The agent accepts three body shapes, in this order:

### 7.1 Raw image (the original API)

```
POST http://localhost:10089/?id=123
Content-Type: text/plain

data:image/png;base64,iVBORw0KGgo...
```

Anything that is not JSON and not form-encoded is treated as the image itself.

### 7.2 Form-encoded (what jQuery sends by default)

If you pass an object to `$.ajax({ data: {...} })`, jQuery serializes it as
`application/x-www-form-urlencoded`:

```
image=data%3Aimage%2Fpng%3Bbase64%2C...&printSettings=%7B%22copies%22%3A1%7D
```

The agent parses it with `HttpUtility.ParseQueryString`.

### 7.3 JSON

```json
{
  "image": "data:image/png;base64,...",
  "printSettings": {
    "printer": "Canon MF110/910",
    "copies": 1,
    "paperSize": "A4",
    "orientation": "Portrait",
    "color": false,
    "duplex": false
  }
}
```

`printSettings` may be an object or a JSON *string* (handy when a client does
`JSON.stringify` on it). `image` may also be sent as `documentImage` or `data`.
Settings can also be placed at the root of the JSON object.

**Q: Why support all three?**
Because clients evolved: the first frontend sent a raw data URL, jQuery sends form data,
and JSON is the cleanest for structured settings. Supporting all three means old and new
frontends keep working without coordination.

**Q: How is the image decoded?**

```csharp
if (payload.StartsWith("data:")) payload = payload[(payload.IndexOf(',') + 1)..];
payload = payload.Replace(' ', '+');        // undo form decoding of '+'
return Convert.FromBase64String(payload);
```

A `data:` URL is `<mime>;base64,<data>`, so we keep only what follows the comma.
The `' '` to `'+'` fix handles clients that sent a literal `+` in base64 and had it
decoded as a space by form parsing.

**Q: What happens if the body is not an image?**
`Image.FromStream` throws, the exception is logged, and the client gets 500. There is no
text or PDF support - the payload must be a raster image the GDI+ decoder understands.

---

## 8. Printing an image

The core is `PrintImage(byte[] imageBytes, PrintOptions options)`:

```csharp
using var image = Image.FromStream(new MemoryStream(imageBytes));
using var document = new PrintDocument();

if (printerName != "") document.PrinterSettings.PrinterName = printerName;
if (!document.PrinterSettings.IsValid) throw ...;

printerSettings.Copies = (short)copies;
printerSettings.Duplex = ...;          // only if requested

PageSettings page = document.DefaultPageSettings;
page.PaperSize  = paperSize;           // requested, else A4 if available
page.PaperSource = source;             // optional tray
page.Margins    = new Margins(...);    // in 1/100 inch
page.Landscape  = orientation == "Landscape";
page.Color      = options.Color ?? false;

document.PrintPage += (sender, e) => {
    Rectangle bounds = e.MarginBounds;
    double scale = ...;                // fit / actual / fill
    e.Graphics.DrawImage(image, new Rectangle(x, y, width, height));
    e.HasMorePages = false;
};

document.Print();
```

Key concepts:

- **`PrinterSettings` vs `PageSettings`.** The first is about the *device* (name, copies,
  duplex, available paper sizes). The second is about the *page* (paper size, orientation,
  color, margins, tray).
- **`IsValid`** tells you whether the printer name exists on this machine. Check it before
  touching `PaperSizes`, which throws for an invalid printer.
- **Set the printer first, then look up paper sizes.** `PaperSizes` and `PaperSources`
  are the capabilities *of that printer*, so they must be queried after the name is set.
- **`e.MarginBounds`** is the printable rectangle in page units after margins. If margins
  are zero and the driver reports a zero printable area, the code falls back to
  `e.PageBounds`.
- **Page units are 1/100 inch** (GraphicsUnit.Display is the default for printing). That is
  why "actual size" is computed as `100 / image.HorizontalResolution`: a 300 px image at
  96 DPI is about 3.125 inch, i.e. 312.5 hundredths of an inch.

Scaling modes:

| `scale` | Math | Effect |
| --- | --- | --- |
| `fit` (default) | `min(bounds/image)` | Whole image visible, aspect preserved. |
| `actual` | `100 / dpi` | Physical size, may overflow the page. |
| `fill` / `crop` | `max(bounds/image)` | Fills the page, clipped to margins. |

**Q: Why force A4 when no paper size is given?**
It was the original behaviour for invoice printing. If the driver offers A4 it is chosen;
otherwise the printer default is used. Sending `paperSize` overrides it.

**Q: Why `Color = false` by default?**
Invoices are mostly black text. Forcing grayscale is faster and avoids surprising color
output. Send `"color": true` to change it.

**Q: What does `duplex: true` mean?**
Long-edge binding (`Duplex.Vertical`). `"short"`/`"horizontal"` selects short-edge.
The agent refuses duplex on printers that report `CanDuplex == false`.

---

## 9. Settings and logging

Settings live in `%LocalAppData%\PrintAgent\PrintAgent.settings.json`:

```json
{ "Port": 10089, "PrinterName": "" }
```

- Empty `PrinterName` means "use the Windows default printer".
- The file is created with defaults on first run.
- Command-line arguments override it for that run:

```powershell
PrintAgent.exe --port 10090 --printer "Canon MF110/910"
```

**Q: Why a JSON file instead of the registry?**
It is portable, readable, editable by hand, and easy to back up. The tray menu can open it
directly in Notepad.

**Q: Why arguments *and* a file?**
The file is persistent configuration; arguments are convenient for development and for
running a one-off instance with different settings.

Logging appends one line per event to `%LocalAppData%\PrintAgent\PrintAgent.log`, guarded
by a `lock` because multiple request threads can log at once:

```
2026-12-20 11:56:56 Printed job SB/0001-... (48213 bytes) on 'Canon MF110/910'.
```

**Q: Why swallow exceptions in `Log`?**
Logging must never crash the agent. If the disk is full or the file is locked, printing
should still work.

---

## 10. Security: know the boundaries

The current design is a **trusted-local helper**:

- Binds to **localhost only** - other machines cannot reach it.
- **No authentication** - any process or web page on the machine can POST a job.
- CORS reflects the `Origin` header and allows any origin, plus
  `Access-Control-Allow-Private-Network: true` so Chrome allows a public page to call
  localhost (Private Network Access).
- Any installed printer can be targeted per job.

**Q: Is that dangerous?**
It is a real consideration: a malicious page open in your browser could print junk if it
knows the port. The mitigations are the localhost binding and the fact that printing is
low-impact. If you need more, add a shared token header, or restrict allowed origins and
printer names (the code has extension points for both).

---

## 11. Build and run

```powershell
dotnet build                     # Debug
dotnet run                       # launches the tray app
dotnet build -c Release          # optimized
```

**Q: Where do build outputs go?**
`bin\Debug\net8.0-windows\` and `bin\Release\net8.0-windows\`. These are generated files -
never commit them. The repo `.gitignore` already excludes `bin/` and `obj/`.

**Q: What is in `obj/`?**
Intermediate files: restored NuGet assets, generated `AssemblyInfo`, caches. Delete it any
time to force a clean restore/build.

---

## 12. Publish (ship it)

The agent is published as a **self-contained, single-file, compressed** executable:

```powershell
dotnet publish PrintAgent.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=embedded `
    -o publish
```

What each flag does and why:

| Flag | Why |
| --- | --- |
| `-c Release` | Optimized, no debug overhead. |
| `-r win-x64` | Runtime identifier: this exact OS/architecture. |
| `--self-contained true` | Bundles the .NET runtime so the client needs **no** .NET install. |
| `PublishSingleFile=true` | One `PrintAgent.exe` instead of hundreds of DLLs. |
| `IncludeNativeLibrariesForSelfExtract=true` | Native DLLs are packed too; they are extracted to a temp dir at startup. |
| `EnableCompressionInSingleFile=true` | Roughly halves the size (about 71 MB), at the cost of a small startup delay. |
| `DebugType=embedded` | Keeps PDB info inside the exe instead of shipping a separate `.pdb`. |

**Q: Self-contained or framework-dependent?**
Framework-dependent is tiny but requires the matching .NET runtime on every client.
Self-contained is ~70 MB but "copy and run" on any Windows x64 machine. For an installer
helper that must just work, self-contained wins.

**Q: Why is the exe so big?**
It contains the whole .NET runtime and the WinForms/GDI stacks. Compression gets it to
about 71 MB. That is normal for self-contained .NET apps.

**Q: Why did publishing fail with "file is being used by another process"?**
The agent was running from `publish\PrintAgent.exe`, so the file was locked. Stop it
first (`Stop-Process -Name PrintAgent`), publish, then start the new exe.

---

## 13. Install and uninstall

`install.ps1` automates deployment for end users:

```powershell
.\install.ps1 -PrinterName "Canon MF110/910" -Port 10089
```

What it does:

1. Publishes (deleting the old `publish/` folder first).
2. Stops any running `PrintAgent`.
3. Copies `PrintAgent.exe` to `%LocalAppData%\PrintAgent\app\`.
4. Writes the settings file if it does not exist.
5. Creates a shortcut in the user's Startup folder so the agent starts at login.
6. Starts it unless `-NoStart` is passed.

`uninstall.ps1` reverses this (stops the process, removes the app folder and shortcut).

**Q: Why install to `%LocalAppData%` instead of `Program Files`?**
No administrator rights are needed, and each Windows user can have their own settings and
printer choice.

**Q: Why a Startup shortcut instead of a Windows service?**
A service runs in session 0 with no user context - it cannot show a tray icon and may see
different default printers. Per-user startup matches how printing actually works here.

---

## 14. Test it from the command line

With the agent running and a test image `bill.png`:

```powershell
$img = [Convert]::ToBase64String([IO.File]::ReadAllBytes("bill.png"))
$dataUrl = "data:image/png;base64,$img"

# 1) Raw image body
Invoke-WebRequest -Uri "http://localhost:10089/?id=TEST-RAW" -Method POST `
    -ContentType "text/plain" -Body $dataUrl

# 2) JSON with settings
$settings = @{ copies = 1; paperSize = "A4"; orientation = "Portrait"; color = $false; duplex = $false }
$payload = @{ image = $dataUrl; printSettings = $settings } | ConvertTo-Json -Depth 5 -Compress
Invoke-WebRequest -Uri "http://localhost:10089/?id=TEST-JSON" -Method POST `
    -ContentType "application/json" -Body $payload

# 3) Form-encoded (jQuery style)
$form = "image=" + [uri]::EscapeDataString($dataUrl) + `
        "&printSettings=" + [uri]::EscapeDataString(($settings | ConvertTo-Json -Compress))
Invoke-WebRequest -Uri "http://localhost:10089/?id=TEST-FORM" -Method POST `
    -ContentType "application/x-www-form-urlencoded" -Body $form
```

Expected response: `Printed TEST-RAW` (plain text), and a matching line in the log.

**Q: Can I test without a physical printer?**
Yes - install "Microsoft Print to PDF" and set it as the default, or send
`"printer": "Microsoft Print to PDF"`. You get a PDF save prompt instead of paper.

---

## 15. Troubleshooting

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| "Could not start the print agent on port 10089" | Port already in use | `netstat -ano \| findstr :10089` then stop the process, or use `--port`. |
| "The print agent is already running." | The single-instance mutex | Exit the tray instance, or kill `PrintAgent`. |
| 500 "Printer 'X' is not available." | Name mismatch | `Get-Printer` and copy the exact name. |
| 500 "Paper size 'X' is not supported" | Driver has no such size | Use a size the printer reports, or omit `paperSize`. |
| 500 "does not support duplex" | Printer has no duplex unit | Send `duplex: false` or omit it. |
| 400 "Malformed print settings" | Invalid JSON in `printSettings` | Validate the JSON string. |
| 400 "Malformed print image" | Not valid base64 / not a data URL | Check the payload prefix and encoding. |
| 405 | Used GET | Use POST. |
| 200 but nothing prints | Spooler/offline printer | Check the printer queue and the log. |
| Publish fails: file in use | Agent running from `publish\` | Stop the process, publish, restart. |
| Browser call blocked | CORS / Private Network Access | The agent already sends the needed CORS headers; make sure you call `localhost`. |

---

## 16. Frequently asked questions

**Does it work with all printers?**
It works with any printer that Windows has a driver for and that can render an image,
but the content must be an image, and by default it forces A4, portrait, grayscale, one
copy. Specialized devices (raw receipt printers, label printers) usually need their own
command languages (ESC/POS, ZPL) instead of GDI image printing.

**Can it print to multiple printers?**
Yes per job now, via `printSettings.printer`, but you cannot run multiple agent instances
(the fixed mutex blocks it). One agent can dispatch to any installed printer.

**What are the defaults?**
Port `10089`; printer = empty (Windows default); copies 1; A4 if available; portrait;
grayscale; zero margins; fit-to-page.

**If I pass a printer name, does it print there?**
Yes. It sets `PrinterSettings.PrinterName` and validates it. If it is wrong, the job fails
with 500 and nothing prints.

**What does the port accept as input?**
HTTP on `localhost:<port>`: `POST` with an image body (raw, form-encoded, or JSON) and an
optional `?id=`. `OPTIONS` is answered for CORS; everything else is rejected.

**How does it know what to print?**
The POST body *is* the document: it is decoded to image bytes and drawn on the page. The
`?id=` is only a label for logs and the response.

**Are `paperSize`, `copies`, ... printer settings?**
Mixed: `printer`, `copies`, `paperSize`, `tray`, `duplex` are device capabilities;
`orientation`, `color`, `margins`, `scale` are page/document settings.

**Why is `id` in the query string instead of the body?**
It was the original contract and it keeps the body purely the image. It is optional.

**Why does the agent use `http://` and not `https://`?**
Traffic never leaves the machine, and HTTPS would require a certificate that every client
trusts - a lot of friction for no real benefit on localhost.

**Why no authentication?**
It is a local helper for a local user. Adding auth is a reasonable hardening step if other
processes on the machine are not trusted (see section 10).

---

## 17. Exercises (go from hero to legend)

1. Add an `allowedPrinters` list to the settings file and reject other printer names.
2. Add a `token` setting; require `X-Print-Token` on every request.
3. Support plain text payloads (`{"text": "..."}`) by drawing with `Graphics.DrawString`.
4. Support multiple pages by paginating a long image in `PrintPage`.
5. Make the mutex name include the port so two agents can run side by side.
6. Add a `/health` GET endpoint that returns the agent version and printer list.
7. Package the agent as a Windows service (and discuss why the tray icon then disappears).
8. Add unit tests for `PrintRequest.Parse` and `PrintOptions.Apply` with xUnit.

---

## Cheat sheet

```powershell
# Build / run
dotnet build
dotnet run

# Publish single-file, self-contained
dotnet publish PrintAgent.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish

# Install for the current user
.\install.ps1 -PrinterName "Canon MF110/910"

# Send a test job
Invoke-WebRequest "http://localhost:10089/?id=TEST" -Method POST -ContentType text/plain `
    -Body ("data:image/png;base64," + [Convert]::ToBase64String([IO.File]::ReadAllBytes("bill.png")))
```
