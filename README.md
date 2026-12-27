# DropZone

A small Windows tray tool that moves photos, video and files between an iPhone and a PC —
and between PCs — without iTunes and without an Apple account.

Two independent paths:

| Path | Direction | How |
|---|---|---|
| **Cable** | iPhone → PC only | Windows' inbox MTP/WPD driver. No iTunes, no Apple Mobile Device Support. |
| **Wireless** | both ways | LocalSend v2 protocol, so it interoperates with the stock LocalSend apps. |

DropZone is **not** a fork of LocalSend. It is an independent implementation of the
[published protocol](https://github.com/localsend/protocol).

## Features

**Sending and receiving (wireless)**

- Send to and receive from the LocalSend apps and other DropZone PCs, both ways
- Files and whole folders, by button or drag-and-drop; the folder structure is kept
- Text messages, shown in the history and copied with a click
- Finds devices by itself; **Scan** also asks every address nearby, **IP…** adds one by hand
- Accept automatically (default) or be asked before every transfer
- Optional PIN for incoming transfers
- Filing rules: choose the folder by file name, extension or sender, or send `folder Invoices` from the phone
- History with names, size, date and time
- Receiving can be switched off

**iPhone by cable**

- Import photos and videos without iTunes, newest first, all or only the selected ones
- Thumbnails, and a filter by month
- Import new photos or videos by itself when the iPhone is plugged in (off by default)
- Sorted into folders by year and month
- Skips what was imported before, and never overwrites a different file of the same name

**Scripts**

- Run your own scripts (`.ps1`, `.py`, `.bat`, `.cmd`, `.js`, `.sh`) from the panel, with a parameter
- Start them from the phone with a text message; `help` returns the list
- See output and exit code of the last runs, and stop a running script
- The device that started a script is told how it ended
- Start scripts on another DropZone PC
- Remote start is off by default, enabled per script, and only for paired devices

**Automation and app**

- MCP server, so Claude can send, import and run scripts, see [below](#driving-it-from-claude)
- Command line for finding devices, sending files and text, and importing from the iPhone, with `--json`
- Tray panel that can be pinned open, optional start with Windows
- Installs without administrator rights

## Install

Grab `DropZone-win-x64` from the latest [Actions run](../../actions) or
[release](../../releases), unzip it, then:

```powershell
.\install.ps1                              # installs to B:\DropZone
.\install.ps1 -InstallDir 'D:\Tools\DropZone'
.\install.ps1 -Autostart                   # also start with Windows
```

No administrator rights required. It creates a Start Menu shortcut and, with `-Autostart`,
one `HKCU\...\Run` entry.

**Prerequisite:** the .NET 10 Desktop Runtime.

```powershell
winget install Microsoft.DotNet.DesktopRuntime.10
```

## Uninstall

```powershell
.\uninstall.ps1                    # keeps your files and settings
.\uninstall.ps1 -RemoveData        # also deletes them
```

It stops the app, removes the install folder, the Start Menu shortcut and the autostart
entry. Everything DropZone writes lives in exactly two places:

- `%USERPROFILE%\DropZone` — received files, imports, scripts, history
- `%APPDATA%\DropZone` — settings

## Using it

The tray icon opens a panel in the corner with four tabs.

- **Send** — pick a device, add files or folders (button or drag-and-drop), Send. **Scan** also
  asks every address around yours, and **IP…** adds a device by hand. The text box below
  sends a plain message; `run <script>` starts a script on the other device.
- **Receive** — the on/off switch, whether to accept automatically or ask first, an optional
  PIN, and a history with names, size and date. Click an entry to open the files, or to copy
  a message.
- **iPhone** — Scan, then choose what to import. Split into photos and videos, newest first,
  with thumbnails for the rows on screen (fetched when the scan is over). **From / to** limits
  the list to those months, and with it what **All** ticks. **Import by itself** (off by default,
  separately for photos and videos) takes everything not imported yet once each time a phone is
  attached and unlocked, then shows a notification. What was left out because the
  phone locked on the way is fetched as soon as it is unlocked again. The first time that is the whole library, and
  every time the phone is walked once, which takes minutes.
- **Scripts** — everything in `Scripts/`, each with a parameter box, Run, Edit and a
  per-script Remote toggle. **Last runs** shows how each run ended and what it printed, and
  stops one that is still going.

📌 pins the panel open when it loses focus. Turn it on before dragging files in — otherwise
the drag steals focus and the panel hides mid-drag.

Quit from the tray icon's right-click menu.

## Where received files go

Every transfer lands in a dated folder below `Received`, unless you say otherwise:

- **Filing rules** on the Receive tab: part of the name (or a pattern such as `INV-*`), an ending
  and a sender, and the folder for files that match all fields you filled in. The first matching
  rule wins. Each file is looked at on its own; files from a sent folder keep their subfolders.
- **From the phone:** send the message `folder Invoices`. It means the transfer that device is
  sending right now; if there is none, the last one it completed, if that was in the last
  10 minutes; or else its next one. It
  overrides the rules and works only for a **paired** device; the first time, DropZone asks you.

Folders are always below `Received`; `Invoices/2026` is fine; `..`, drive letters, Windows
device names and links (junctions, symlinks) that lead elsewhere are refused. The history shows
where the files ended up.

## Scripts

Scripts live in `%USERPROFILE%\DropZone\Scripts`. `Timer.ps1` and `Commands.ps1` are created
on first run.

To start one from your phone, send a LocalSend **text message** with the script name:

```
Timer 5
```

That is the whole command — no prefix needed. `run Timer 5` also works if you prefer it. The
Scripts tab shows the exact text to send for each script, so you never have to open the file
to find out.

When the script has ended, a second message follows with its exit code and the end of its output,
as much as fits into one message (8 KB). A phone takes no message while it still shows the last one,
so DropZone keeps trying for 10 minutes.

Send **`help`** and DropZone texts back the list of everything you are allowed to start.

### What may run

Three things must all be true before anything executes:

1. **Remote start** is on in the Scripts tab (off by default)
2. that specific script has **Remote** ticked (off by default)
3. the device is **paired**. The first time one asks, DropZone asks you; its certificate is
   remembered, so another device cannot pass itself off as it

Anything else is an ordinary message. A word matching no enabled script does nothing, and
only the **first line** is ever considered, so a pasted document cannot smuggle a command in
further down.

### Interpreters

Each extension maps to a command line, editable under **Interpreters** in the Scripts tab and
stored in `settings.json`:

| Extension | Default |
|---|---|
| `.ps1` | `powershell -NoProfile -ExecutionPolicy Bypass -File` |
| `.py` | `py -3` |
| `.bat`, `.cmd` | `cmd /c` |
| `.js` | `node` |
| `.sh` | `bash` |

DropZone appends the quoted script path and any parameter, so `.py` runs
`py -3 "C:\...\Timer.py" 5`. Change `py -3` to `python3`, or point `.ps1` at `pwsh`, if you
prefer — the Scripts tab shows the resolved command line under **Runs**.

### Runs

DropZone keeps the last 20 runs until it is closed: running, finished, stopped or failed with
its exit code, and the last 64 KB each one wrote. **Stop** ends the script and everything it
started, also what runs on after its own parent has gone. Scripts run without
a window, so nobody can answer a prompt: a batch file with `pause` waits until you stop it, other
scripts read an empty input. Closing DropZone does not end a running script, but nobody reads its
output any more, which can make it fail.

## Driving it from Claude

DropZone ships an MCP server, so Claude — or anything else that speaks the Model Context
Protocol — can work the phone and the network on your behalf. `DropZone.Mcp.exe` sits next
to the app in the install folder and talks stdio. Register it once:

```powershell
claude mcp add -s user dropzone B:\DropZone\DropZone.Mcp.exe
```

If Claude runs inside WSL, point it at the same file through the drive mount instead:
`/mnt/b/DropZone/DropZone.Mcp.exe`.

| Tool | What it does |
|---|---|
| `dropzone_status` | is the app running, is it receiving, which alias and folders are in use |
| `phone_status` | whether an iPhone is attached and unlocked |
| `phone_scan` | list media newest-first with their month, stopping once it has `limit` files |
| `phone_import` | copy photos and videos into dated folders, optionally only one `kind` and only `since_month` (2025-08) |
| `discover_peers` | find the PCs and phones on this network |
| `add_peer` | add a device by IP address, when discovery does not find it |
| `send_files` | send files to a peer, matched on alias or fingerprint, with a `pin` if it wants one |
| `send_text` | send a message — the Send tab's message box; takes a `pin` too |
| `set_receiving` | the Receive tab's on/off switch |
| `transfer_history` | the transfers the tray app has recorded |
| `list_scripts` | this PC's scripts, and which are ticked for remote start |
| `create_script` | write a new script into the Scripts folder |
| `run_script` | run one of this PC's scripts, wait up to `wait_seconds` for it and return exit code and output |
| `list_remote_scripts` | ask another device what it will let this PC start |
| `run_remote_script` | start a script on another device |

### How it reaches the app

The receiver, the peer list and any reply coming back from a peer belong to the tray app —
only one process can hold port 53317, so a second copy could never see them. `DropZone.Mcp.exe`
therefore forwards to the running app over a named pipe, and does the work itself only when the
app is closed:

```
Claude ──stdio──> DropZone.Mcp.exe ──pipe──> DropZone.App (tray)
                        │
                        └── app closed: phone, sending and local scripts still work;
                            receiving and remote scripts say so instead
```

Because it is the same instance, a send from Claude lands in the history the UI shows, and a
script it writes appears in the Scripts tab.

**Remote scripts stay a human decision.** An agent can create and run scripts here, and start a
script on a peer that you already ticked — but it cannot tick one, and it cannot touch the
master switch. Both remain UI-only, deliberately.

Imports share the tray app's ledger, so a file taken by one is not taken again by the other. While
one of them imports, the other is told so and refuses; **Import by itself** waits for its turn.
Scanning the phone from the app and from an agent at the same time is not supported.

## Why the cable is one-way

iOS exposes its camera roll over MTP read-only. Writing is refused at the driver level:

```
NewFolder -> Zugriff verweigert (HRESULT: 0x80030005 STG_E_ACCESSDENIED)
CopyHere  -> silently rejected, item count unchanged
```

So PC → iPhone transfers go over the wireless path instead. This is a limitation of iOS,
not of the tool.

**The phone must be unlocked** whenever you scan or import. iOS hides the camera roll while
the screen is locked, even after you have tapped Trust, so DropZone will say so rather than
claim no phone is attached.

## Layout on the phone

iOS does **not** present a `DCIM` folder over MTP. Internal Storage contains date-coded
folders directly — `202508_b`, `202607__`, `YYYYMM` plus a two-character suffix. DropZone
parses these and files imports into `iPhone/2025/2025-08/`. Anything unparseable lands in
`Unsorted/`.

## Build from source

The projects target `net10.0-windows`, so build on Windows:

```powershell
dotnet build DropZone.slnx
dotnet test  DropZone.slnx
dotnet publish src/DropZone.App/DropZone.App.csproj -c Release -r win-x64 `
  --self-contained false -p:PublishSingleFile=true -o publish
dotnet publish src/DropZone.Mcp/DropZone.Mcp.csproj -c Release -r win-x64 `
  --self-contained false -p:PublishSingleFile=true -o publish
```

Note the solution is `DropZone.slnx`, not `.sln` — .NET 10 emits the XML solution format.

If you keep the source in WSL and build with the Windows SDK over a `\\wsl.localhost\...`
UNC path, set an explicit local `ContentRootPath` on any ASP.NET host: the default
`WebApplication.CreateBuilder()` hangs forever when the content root is a UNC path.

```
src/DropZone.Core        settings, scripts, history — shared by the app and the MCP server
src/DropZone.Mtp         cable import: folder parsing, planning, ledger, MediaDevices source
src/DropZone.LocalSend   protocol v2: discovery, Kestrel receiver, sender
src/DropZone.Client      sending through the running app or without it, shared by Cli and Mcp
src/DropZone.App         WPF tray app (H.NotifyIcon)
src/DropZone.Cli         command line: cable diagnostics, discovery, sending
src/DropZone.Mcp         MCP server exposing the above as agent tools
tests/                   xunit
```

### Diagnostics

```powershell
DropZone.Cli status            # is a phone connected and unlocked?
DropZone.Cli scan              # list media the phone exposes
DropZone.Cli import <folder>   # run a full import
```

### Sending from a shell

`DropZone.Cli` also works the network. While the tray app runs, `send` and `text` go through it and
show up in its history; otherwise the command line sends by itself:

```powershell
DropZone.Cli discover                            # devices on this network
DropZone.Cli send "Living room" C:\a.pdf C:\Album # files and whole folders
DropZone.Cli text 192.168.1.20 "Timer 5"         # by alias, fingerprint or address
```

`--pin <pin>` answers a device that asks for one, `discover --seconds <n>` listens longer, and
`--json` makes `status`, `scan` and `discover` print one JSON document on stdout. Exit codes: 0 done,
1 failed, incomplete or nothing found, 2 wrong usage.

## Networking notes

A device that DropZone knows with encryption is not replaced by one that claims to be the same
without it. If you switch encryption off in LocalSend on purpose, add the device again by its
address, or restart DropZone.

Discovery joins the multicast group and announces on **every** up, multicast-capable
interface rather than letting Windows choose. Windows picks by route metric, and a
Hyper-V/WSL virtual adapter advertises 10 Gbps against real WiFi's ~780 Mbps — so the
default choice announces into the virtual network where no phone can hear it.

The status line at the bottom of the panel shows which addresses are actually joined.

## Security notes

- Incoming filenames are untrusted: path components are stripped and the resolved path is
  asserted to stay inside the download folder.
- Upload tokens are compared in fixed time and pinned to the originating IP.
- One transfer session at a time; a second concurrent request gets `409`.
- Peers use self-signed certificates by design — the protocol pins trust to the
  certificate's SHA-256 ("fingerprint") rather than a CA chain.
- This PC's own certificate is kept in `%APPDATA%\DropZone\identity.pfx`. Both sides check the
  other's fingerprint against the certificate actually presented.
- Remote script execution is off by default at two independent levels, and limited to paired
  devices. Batch scripts refuse arguments containing `& | < > ^ %`, which `cmd` would execute.

## Known gaps

- The cable path's `MediaDevicesPhoneSource` has **not** been verified against a real
  unlocked iPhone yet. Everything above it is covered by tests using a fake source.
- Interoperability is tested against the official LocalSend **CLI**, not against the phone apps.
  Set `LOCALSEND_CLI` to its path to run those tests locally.
- `list_remote_scripts` and `run_remote_script` have **not** been exercised against a second
  device. The reply plumbing they rely on — asking a peer and matching its answer back to the
  question — has only been tested through its failure path.

## Licence

MIT — see [LICENSE](LICENSE).
