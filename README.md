<div align="center">
<h1><picture><source media="(prefers-color-scheme: dark)" srcset="images/title-dark.png"><img src="images/title-light.png" width="640" alt="Hyper-V Manager Tray"></picture></h1>
<p><picture><source media="(prefers-color-scheme: dark)" srcset="images/slogan-dark.png"><img src="images/slogan-light.png" width="580" alt="Virtual machines switch networks, start automatically"></picture></p>
<p><sub><a href="https://0z0.xyz/hypervmanagertray/">More about Hyper-V Manager Tray on 0z0.xyz</a></sub></p>
</div>

A Windows system-tray application that switches Hyper-V virtual machines to the right network as the computer moves between networks, and starts them automatically when a known network appears: it recognises the network the host is on and connects the chosen machines to the matching virtual switch, with a dashboard for their state and power. Controllable over MQTT, for example from Home Assistant.

---

## What it does

When you move between networks — office LAN, home Wi-Fi, mobile hotspot — the virtual machine needs a different network connection:

| Host network | VM should use |
|---|---|
| Office LAN (`10.0.0.0/23`, adapter `AA:BB:CC:DD:EE:FF`) | **Bridged** switch (full LAN access) |
| Anything else | **Default Switch** (NAT, always works) |

The app watches for network changes in the background. The moment the host connects to a recognised network, the VM's NIC is automatically reconnected to the right Hyper-V virtual switch. If no rule matches, it falls back to the configured fallback switch (the Hyper-V **Default Switch** on a fresh install). All Hyper-V interaction — switch binding, VM NIC reconnects, VM status and power — goes through the native Hyper-V WMI providers (`root\virtualization\v2`); no PowerShell is involved. When a reconnect or switch bind **fails**, the app says so rather than pretending: the tray icon turns red and a balloon reports what could not be done.

The tray icon shows the outcome: grey while the network is being established, green on the physical network, blue on the fallback, amber when the physical network's switch has no uplink, and red when a change fails. A yellow screen in the icon means a machine is running.

It also includes a **WinUI 3 dashboard** (left-click the tray icon) that shows the live host-network/switch status, the two Hyper-V services with Start and Stop, and a control card per managed VM — state, CPU / memory / VHD-size meters, and power buttons appropriate to the state. A rule can optionally **auto-start** its VMs when its network becomes active, and each managed VM can be paused, saved or shut down after a delay when the bridged network is lost. Status and controls can be handed to **Home Assistant over MQTT** for remote control; it is off until switched on. Updates come from signed releases, and can install on their own while the machine is idle. A **Settings window** (right-click → **Settings…**) covers the whole configuration — managed VMs, network rules, fallback, adapter renaming, remote control, updates, logging — so nothing requires hand-editing a file (though that stays supported).

<p align="center">
<img src="images/screenshot-dashboard.webp" width="350" alt="The dashboard: host network, the two Hyper-V services, and one running virtual machine with its meters and power buttons">
<img src="images/screenshot-tray-menu.webp" width="335" alt="The tray menu: Settings, Re-check network now, Override VM switch, Manage VMs, Check for updates, Launch at startup, About and Exit">
</p>
<p align="center"><img src="images/screenshot-network-rules.webp" width="720" alt="Settings, Network: three rules that recognise an adapter on a subnet and connect a machine to the Bridged switch, the Default Switch as fallback, and the temporary switch override"></p>
<p align="center"><img src="images/screenshot-managed-vms.webp" width="720" alt="Settings, Managed VMs: one managed machine with its network adapter and the action for when the bridged network is lost"></p>

---

## Requirements

- Windows 11 host with **Hyper-V** enabled
- An administrator account: the app always runs elevated, so each start asks for administrator rights unless **Launch at startup** starts it at sign-in
- The virtual switches your rules and fallback name must exist in Hyper-V Virtual Switch Manager (a fresh install references only the built-in **Default Switch**)
- To **run** the installed app: the **.NET 11 Desktop Runtime**. The app is published **framework-dependent** — the installer checks for the runtime and offers to install it if missing. The Windows App SDK is bundled, so no separate Windows App Runtime install is needed.
- To **build** from source: the .NET 11 SDK, and a credential for the studio's GitHub Packages feed, which the shared ZeroZero components restore from and which authenticates every read. Register it once against the user-level NuGet configuration — `dotnet nuget add source https://nuget.pkg.github.com/0z00z0/index.json --name 0z00z0 --username <github-user> --password <token with read:packages> --store-password-in-clear-text` — and every restore on the machine picks it up. No token belongs in this repository. See [Shared components](#shared-components).

---

## Setup

1. Run or publish the application (see below). There is **nothing to edit first** — the app creates a blank-slate `config.json` in `%APPDATA%\HyperVManagerTray\` and tells you it did.
2. A tray icon appears. **Left-click** it for the status dashboard + VM controls; **right-click** for the quick-command menu (re-check the network, a temporary switch override, manage VMs) and the **Settings** window.
3. Add your first VM from the tray's **Manage VMs** menu or from **Settings → Managed VMs**, and your rules from **Settings → Network**. Hand-editing `config.json` stays fully supported ([Configuration](#configuration) below) — the file is watched, so a saved edit applies without a restart. An edit that doesn't parse is rejected and announced with a tray balloon; the settings already loaded keep running until you fix it.

> The blank-slate `config.json` is deliberately **empty** — no example rule, no example VM. A sample that looks configured but targets a VM you don't have is a trap, not a starting point: it matches nothing and only warns to a log file. The annotated, fully-populated example lives under [Configuration](#configuration).

---

## Running

### Development / debug run

```powershell
dotnet run
```

> The app requires elevation (UAC prompt) because it controls Hyper-V switches.

### Install (recommended)

Download `HyperVManagerTray-Setup-<version>.exe` from the
[latest release](https://github.com/0z00z0/HyperVManagerTray/releases/latest) and run it. The
installer is per-user: no admin is needed to install, and the app elevates itself at runtime.

Updating means downloading the current installer from the same page and running it over the
existing install. `config.json` is untouched by an upgrade.

An update accepted from **Check for updates** installs unattended: no wizard and no page to
advance. The app closes, the installer shows its progress window only, and the app starts again on
the new version. At the next start a tray notification states whether the update landed; one that
did not complete names both versions and the installer's log,
`%AppData%\HyperVManagerTray\installer-<previous version>.log`.

The setup offers one optional task:

- **Run at startup** — a `/RL HIGHEST` logon task (one UAC prompt, only if ticked) so the
  elevated app auto-starts at sign-in with no boot-time prompt.

It installs to `%LocalAppData%\Programs\HyperVManagerTray`. `config.json` lives in
`%APPDATA%\HyperVManagerTray\`, outside the install folder, so an upgrade never touches it.

> The app and installer are Authenticode-signed (SHA-256, timestamped) by
> `CN=ZeroZero Software`. The certificate is self-signed, so first run may still show a
> SmartScreen / "Unknown Publisher" prompt — see [`docs/SIGNING.md`](docs/SIGNING.md) to verify
> the signature or optionally trust the publisher.

### Build the installer from source

A **per-user Inno Setup installer** builds from `installer\`:

```powershell
# one-time, if Inno Setup 7 or later is missing (the script refuses an older one):
winget install JRSoftware.InnoSetup

.\installer\build-installer.ps1   # auto-bumps the patch version
```

This publishes the app **framework-dependent** (`--self-contained false`, with the Windows App SDK
bundled) and compiles `installer\Output\HyperVManagerTray-Setup-<version>.exe`. Keeping the .NET
runtime out of the payload keeps the installer small; the installer detects a missing **.NET 11
Desktop Runtime** on the target and offers to install it (via winget, falling back to a direct
download). See [`installer/README.md`](installer/README.md) for how the elevation is handled.

> **Releases** are automated: pushing a `vX.Y.Z` tag triggers `.github/workflows/release.yml`,
> which runs the tests, builds and signs the installer, and creates the GitHub Release with the
> installer and its SHA-256 attached.

### Publish manually (no installer)

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:WindowsAppSDKSelfContained=true
```

Output folder: `bin\Release\net11.0-windows10.0.26100.0\win-x64\publish\` (run `HyperVManagerTray.exe` from there; the `.pri` next to it is required). This matches what the installer ships: framework-dependent, so the machine needs the .NET 11 Desktop Runtime. Passing `--self-contained true` instead also works if you want a folder that runs without any runtime install — the shipped builds don't do this.

### Auto-start with Windows

The tray menu's **Launch at startup** checkmark toggles auto-start at sign-in. It is the only place the setting is shown or changed.

Because this app requires elevation (UAC), it **cannot** auto-start from a `HKCU\...\Run` entry — Windows launches Run-key items with a standard token and silently skips apps that demand administrator rights. Instead, the toggle creates a **Scheduled Task** with "Run with highest privileges" and a logon trigger. The task runs in your interactive session, so the tray icon still appears, with no UAC prompt at logon.

The toggle is equivalent to:

```powershell
# Enable
schtasks /Create /TN "HyperVManagerTray" /TR "\"%LOCALAPPDATA%\Programs\HyperVManagerTray\HyperVManagerTray.exe\"" /SC ONLOGON /RL HIGHEST /F
# Disable
schtasks /Delete /TN "HyperVManagerTray" /F
```

**Where it's stored** — the task named `HyperVManagerTray` lives in:

| | |
|---|---|
| **Task Scheduler** | Task Scheduler Library → `HyperVManagerTray` |
| **On disk** | `C:\Windows\System32\Tasks\HyperVManagerTray` (XML definition) |
| **Registry** | `HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\HyperVManagerTray` |

To inspect or verify it from PowerShell:

```powershell
schtasks /Query /TN "HyperVManagerTray" /V /FO LIST
```

> **Migration note:** older versions wrote a value named `HyperVManagerTray` under `HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Run`. That entry never worked for this elevated app and is now removed automatically the first time you toggle **Launch at startup**.

---

## Dashboard (left-click the tray icon)

A borderless Mica popup titled **"Hyper-V Manager"** near the tray:

- **HOST NETWORK** — Adapter, IP, Gateway, DNS of the active host network, and the rule row reports the actual apply **outcome**, not just which rule matched. The icon at the right of the heading re-checks the network, turns while any check runs, and shows the time of the last check on hover; a check also runs on its own once Virtual Machine Management reaches running.
- **HYPER-V SERVICES** — the state of Hyper-V Virtual Machine Management and the Hyper-V Host Compute Service, each with a **Start** or **Stop** button. A stop is refused while any VM on the host is running or paused — managed or not — with an offer to save them all first and then stop. Stopping the Host Compute Service asks first. Stopping it also stops WSL 2, Windows Sandbox and Docker, and anything running in them. Virtual machines stop with it and cannot run until it is started again. The service start type is never changed, so a stop lasts until the next restart.
- **Per-VM cards** (one per **managed** VM) — switch name and active rule shown as a subtitle; state (Running/Off/Paused/Saved, plus live transition states such as "Restoring (10%)"); CPU / memory / VHD-size meters when running; power buttons appropriate to the state: **Start**, **Shutdown**, **Pause**, **Resume**, **Save**, **Connect**, **Start & Connect**. A power action shows its progress on the card and reports failure rather than going quiet. The buttons share the card's width, each as close to the others as its caption allows. **Connect** carries a small arrow, and its one entry — **Connection settings…** — opens Hyper-V's own connection settings for that machine: display size, saved credentials, and which local resources the session may reach. While a Hyper-V service is stopped the cards are greyed and offer only **Start**, which starts the stopped services and then the VM; with Virtual Machine Management stopped the cards show no values at all, since nothing about the VMs can be read.

Metrics refresh every ~2.5 s **only while the dashboard is open**, so a closed dashboard costs no CPU.

The dashboard is the app's **only** VM power surface — the tray menu deliberately carries no power verbs (see below). A consequence worth knowing: since the cards cover managed VMs only, the app offers **no power controls for unmanaged VMs** — manage the VM first (one click in the tray's Manage VMs list) or use Hyper-V Manager.

## Context menu (right-click the tray icon)

The tray menu is the **quick-command surface**; the Settings window is the complete superset. Everything here (except Exit) is also reachable from Settings.

| Item | Description |
|---|---|
| **⬆ Update available: vX.Y.Z** | Only shown when a newer release is published — opens the GitHub releases page |
| **Settings…** | Opens the [Settings window](#settings-window) |
| **Re-check network now** | Re-runs rule matching, applies any change, and reports the result |
| **Override VM switch (until next network change) ▶** | Force a managed VM onto a specific switch — transient, undone by the next network change |
| **Manage VMs ▶** | Every VM on the host as a checkable list: a checkmark means this app manages it. Click an unmanaged VM to start managing it, a managed one to stop (with one confirmation) |
| **Check for updates** | Runs an update check now and reports the answer either way — including "you're up to date", which the badge above can never say |
| **Launch at startup** | Checkmark: the app starts at sign-in through an elevated scheduled task. The tick is re-read from the task itself each time the menu opens |
| **About…** | Version, links, licences, check for updates |
| **Exit** | Stops the application |

Items from older versions didn't vanish — they moved to Settings: **Repair host networking** and the config/log actions are under Settings → App diagnostics, and **Add current network as bridged** is under Settings → Network.

## Settings window

Right-click the tray icon → **Settings…**. Five sections in a sidebar, Managed VMs first; every change is saved to `config.json` as you make it. The window remembers its size and position between opens.

| Section | What's there |
|---|---|
| **Managed VMs** | The VMs this app looks after: add one from the host's VMs or remove one, the network adapter each is reconnected through, and an optional action (pause / save / shutdown, after a configurable delay) when the bridged network is lost. Settings that name something not identified on this host are listed here as needing attention. The **Advanced** group (closed until opened) lists every VM on the host |
| **Network** | Group **Rules** (open): the rules editor — add, edit, remove and re-prioritise rules; **Add current network** captures the live adapter's MAC and subnet in one step; the fallback switch and target VMs; the transient per-VM switch override. Each rule can also start or stop each Hyper-V service when it becomes active: a start runs before any VM starts, and a stop waits for the rule's delay, is dropped if the network changes first, saves every running VM on the host before stopping, and is skipped while the rule auto-starts VMs. Group **Adapters** (closed): rename a physical adapter. Note this renames the adapter's **description** (what Device Manager, Hyper-V Manager and this app show) — not its Windows connection name/alias. Renaming briefly drops that adapter's connection; only real physical NICs are listed, and a rename can be reset to the factory name |
| **Remote control** | Publishing to an MQTT server for Home Assistant: on/off, connection status, device name and ID, the server, what to publish, and removing the published device from the server |
| **App diagnostics** | Group **Logging**: the log level for all of the app's log files, and the three log files and the logs folder. Group **Configuration**: open `config.json`, or reload it from disk (a reload that can't parse says so and changes nothing). Group **Network tools**: re-check the network, and repair host networking (for the "host offline but VM online" duplicate-vNIC state after a dock cycle) |
| **About** | The same brand/about content as the About window, embedded, with **Check for updates** and **Install updates automatically**: a button that switches On or Off, a daily check that installs a new release on its own while the screen is locked or the machine has gone ten minutes untouched |

### Moving a VM to another PC

**Settings → Managed VMs → Advanced** lists every VM on the host, managed or not, with its state, processors, memory with the limits of dynamic memory, disks, network and IP address. Each has **Export…**, **Files…**, **Compact…**, **Clone empty…** and **Rename…**. **Export…** opens a window that asks for the platform, Hyper-V or Proxmox, and for the destination. **Hyper-V** copies a VM that is shut down, with its disks and its checkpoints, into one new folder named after the VM; if that folder exists already, the export is refused. Pressing **Export…** for a VM in any other state, saved included, shows why it is refused. A VM is never stopped by an export. While it runs, the total and each disk are shown with the amount copied, the percentage and a bar, along with the elapsed time; past four disks, the rest share one line. The figures for each disk are estimates when Hyper-V reports only the total, and are left out when the destination cannot be read. A VM with a virtual TPM cannot start on another PC without two certificates from this one, so these are saved as `.pfx` files under a password chosen at export. The `.pfx` files are as sensitive as the VM's own disk: with the password they open the virtual TPM of every VM made on this PC.

```
<destination>\<VM name>\
    Virtual Machines\      configuration
    Virtual Hard Disks\    disks
    Snapshots\             checkpoints
    vm-export.json         written last: the export is complete
    *.pfx                  certificates, for a VM with a virtual TPM
```

The **destination** is typed or chosen with **Browse…**, and is offered again until Settings closes. The window lists what a network path needs, and says why a VM or a destination is refused:

- A fixed physical disk is accepted. A mapped network drive, a virtual disk, a removable drive and a RAM drive are refused.
- A network path such as `\\server\share\folder` is accepted. Hyper-V writes there with the computer account and the app with the signed-in user, so both need share permission Change and NTFS permission Modify. A computer account needs a domain; on a workgroup PC, export to a local disk. An export to Proxmox needs access for the signed-in user only.

On the new PC:

1. Install the app and choose **Import…**. If Hyper-V is not enabled, the app offers to enable it; restart Windows, then choose **Import…** again.
2. Choose the folder named after the VM, or the folder around it when it holds only one export, and enter the password if the VM has a virtual TPM. The certificates are added first, and certificates already there are never replaced.
3. Choose where the VM is kept. A VM that is already on the PC can be imported as a copy, with a new ID and new MAC addresses. A copy in another folder can also make that folder Hyper-V's default for new VMs, once the import has succeeded. The default for virtual hard disks is not changed. Either **Copy to** option shows the total and each virtual disk with the exact amount copied, the percentage and a bar, along with the elapsed time; past four disks, the rest share one line, and the other files share another. After the copy, a line names the step under way: adding certificates, defining the VM, connecting the disks, finishing the VM. **Use the files where they are** copies nothing, so only the step is shown.
4. Connect the network adapter to a virtual switch if the import says its old one is missing, then start the VM.

**Export…** with **Proxmox** copies the disks of a VM that is shut down and has no checkpoints, together with a script that recreates the VM on a Proxmox VE server and an instruction file to follow. A virtual TPM cannot be moved there: if Windows in the VM uses BitLocker, save the recovery key outside the VM and suspend BitLocker before exporting, or the data cannot be opened without that key.

### Moving a VM's files and compacting its disks

**Files…** lists a VM's configuration, disks and checkpoints with their sizes, and marks what lies outside the VM's own folder. The window can be resized to show long paths. **Move** gathers them in one folder named after the VM, in Hyper-V's default location or on another fixed disk, laid out as an export is:

- The VM must be shut down or saved. A running VM is shut down only after a question.
- Refused: two disks with the same file name, a physical disk, too little free space, a folder that already holds files, and a folder inside the VM's current one.
- Afterwards the paths are read again, and empty folders in the old folder are deleted. Nothing else is.
- The chosen location can be made the default for new VMs. This applies to the whole PC until it is changed.

**Compact…** shrinks the file of a dynamic VHDX disk while the VM is shut down or saved, and shows file size, used space and the last runs on the disk. **Quick**, **Full** and **Trim** attach the disk read-only to this PC while they run; **Already trimmed** and **Already zeroed** do not. A disk that a checkpoint or another disk depends on is refused.

### Cloning a VM with empty disks

**Clone empty…** creates a new VM with the same settings as one that is shut down. The window asks for a name and a folder, and lists what is copied and what is left out. The original is only read, and the new VM is not started.

- Each disk is created empty as a new VHDX file of the same size and type, on the same controller and slot. A disk with checkpoints, or one that depends on another disk, becomes one independent disk. Where a file name contains the name of the original VM, the new file has the new name instead.
- The new VM has its own ID, serial numbers and MAC addresses, and no checkpoints. A virtual TPM keeps the identity of the original, and the certificates of the original on this PC open it. Exporting the clone to another PC takes those certificates along.
- Left out: devices assigned directly to the VM and virtual Fibre Channel adapters.
- Refused: a VM that is not shut down, a physical disk, a shared disk, a persistent memory disk, a disk file that cannot be read, a shielded VM and a VM with guest state isolation.
- The files are kept in a new folder named after the VM. A failure or a cancel removes what was created.

### Renaming a VM

**Rename…**, beside the name of a VM in either list, changes its name in Hyper-V in any state, without a restart. A name another VM on the PC has is refused.

- Where attached disk files contain the old name, one tick gives them the new one. This needs the VM shut down and without checkpoints.
- A disk file keeps its name when the new name is taken, or when another disk or VM uses the file.
- A disk file that Hyper-V does not accept under its new name gets the old name back, and the message says which.
- Folders and the computer name inside the VM keep their names.

---

## Configuration

`config.json` is loaded from `%APPDATA%\HyperVManagerTray\`, beside the log files. Upgrading from a build that kept it next to the `.exe` copies the old file across on first run and leaves the original where it was, so a rollback to that build still finds it. Everything in it can be edited from the Settings window, so hand-editing is a choice, not a requirement. It is watched for changes — edits take effect immediately without a restart. If the file is missing the app writes the blank-slate default below and carries on; if an edit doesn't parse, the app keeps the last good config, says so in a tray balloon, and re-reads the file on your next save.

**Identifiers, not names.** Every VM, virtual switch, network adapter and rule is identified by the identifier its platform assigns — the VM ID, the switch ID, the adapter ID, a rule ID the app generates — and a name is kept beside it only to be shown. Two VMs sharing a name are two VMs. A file written by an earlier version names things instead; on the first start that can read Hyper-V, each name that matches exactly one object on the host is replaced by that object's identifier and the file is rewritten. A name that matches no object, or several, is kept as it is, reported once in the log and in a tray balloon, and listed in Settings as needing attention; nothing acts on it until it is fixed or forgotten there. A file migrated this way is not understood by an earlier version.

The default the app ships (and self-heals to) is just this — a fallback switch and nothing else. It names the Default Switch, which the first start that can read Hyper-V turns into that host's switch ID:

```json
{
  "logLevel": "Debug",
  "virtualMachines": [],
  "rules": [],
  "fallback": {
    "virtualSwitch": "Default Switch",
    "targetVmIds": []
  }
}
```

Everything below is the annotated **reference** for the full format — copy from it as needed:

```jsonc
{
  "logLevel": "Debug",                     // Minimum severity for ALL log files; "None" disables logging
  "virtualMachines": [
    {
      "id":                       "00000000-0000-0000-0000-000000000001", // VM ID — identifies the VM
      "name":                     "MyVM",             // the VM's name as last seen; shown only
      "nicId":                    "00000000-0000-0000-0000-00000000000a", // adapter ID; omitted = the
                                                      // VM's only adapter
      "nicName":                  "Network Adapter",  // the adapter's name as last seen; shown only
      "onBridgeLostAction":       "pause",            // optional: "pause" | "save" | "shutdown" when the
                                                      // bridged network is lost; null/"none" = do nothing
      "onBridgeLostDelaySeconds": 30                  // wait before acting; cancelled if the bridge returns
    }
  ],
  "rules": [
    {
      "id":            "0123456789abcdef0123456789abcdef", // generated by the app; identifies the rule
      "name":          "Office LAN",       // Shown in the tray status
      "priority":      1,                  // Lower = evaluated first
      "conditions": {
        "adapterMac":  "AA:BB:CC:DD:EE:FF", // Host NIC MAC (optional)
        "ipCidr":      "10.0.0.0/23"         // Host IP must fall in this range (optional)
      },
      "switchId":    "00000000-0000-0000-0000-0000000000b1", // virtual switch ID to connect to
      "switchName":  "Bridged",            // the switch's name as last seen; shown only
      "targetVmIds": ["00000000-0000-0000-0000-000000000001"], // VM IDs of managed VMs to reconnect
      "autoStart":     false,              // start/resume the target VMs when this rule activates;
                                           // a stopped Hyper-V service is started first
      "vmManagementService":     "Stop",   // optional: "Start" | "Stop" for Hyper-V Virtual Machine
                                           // Management when this rule activates; omitted = left
                                           // alone. A stop saves every running VM first and is
                                           // ignored while autoStart is on
      "hostComputeService":      "Start",  // optional: "Start" only. The Host Compute Service is
                                           // stopped only from the dashboard. Stopping it also stops
                                           // WSL 2, Windows Sandbox and Docker, and anything running
                                           // in them. Virtual machines stop with it and cannot run
                                           // until it is started again. A stored "Stop" is read as
                                           // left alone
      "serviceStopDelaySeconds": 30        // wait before a stop; cancelled if the network changes
    }
  ],
  "fallback": {
    "switchId":    "00000000-0000-0000-0000-0000000000b2", // used when no rule matches
    "switchName":  "Default Switch",
    "targetVmIds": ["00000000-0000-0000-0000-000000000001"]
  }
}
```

The app also writes a few keys of its own into the same file — `adapterNames` (the saved original
descriptions behind the adapter-rename Reset) and `settingsWindow*` (the Settings window's last
position/size). Leave them alone; they are not configuration you need to author.

### Adding a new network rule

**Option A — from Settings:** Connect to the network, then **Settings → Network → Add current network**. The app reads the current adapter's MAC and subnet automatically. (This action used to live on the tray menu.)

**Option B — the rules editor:** **Settings → Network → Add rule** gives a blank rule to fill in by hand.

**Option C — manually:** Add an object to the `rules` array in `config.json`. Both `adapterMac` and `ipCidr` are optional; omitting both means the rule matches any active adapter.

---

## Project structure

```
HyperVManagerTray/
├─ App.xaml(.cs)            WinUI app entry point — owns services, tray icon, dashboard
├─ MainWindow.xaml(.cs)     hidden host window (keeps the app alive)
├─ Services/                UI-agnostic logic (no WinUI dependency)
│  ├─ NetworkMonitor.cs        watches NICs, debounces, drives switch changes
│  ├─ AdapterMatcher.cs        rule evaluation (MAC + CIDR), adapter selection
│  ├─ VmService.cs             VM status/metrics/power/guest IPs via native WMI (event-driven)
│  ├─ HyperVManager.cs         switch binding + host-vNIC repair via native WMI
│  ├─ SwitchWmiHelpers.cs      pure classification/matching logic behind HyperVManager
│  ├─ HostInventory.cs         one cold read of the host's VMs/switches/adapters for Settings
│  ├─ ConfigManager.cs         loads/watches/writes config.json
│  ├─ StartupManager.cs        "run at startup" scheduled task (schtasks)
│  ├─ UpdateChecker.cs         GitHub release check behind the update badge
│  ├─ ProcessRunner.cs         shared process-spawning helper (timeout, stream capture)
│  └─ FileLogger.cs            category-routing ILogger file sink (switcher/vm-power/ui logs)
├─ Models/                  POCOs: AppConfig, NetworkRule, VmTarget, VmStatus,
│                           DiscoveredVm, VmOperation
├─ UI/                      DashboardWindow (Mica popup + VM cards), SettingsWindow (sidebar + editors),
│                           TrayMenu, RenameAdapterWindow + AdapterRenameFlow, shared action classes
│                           (NetworkActions, ManagedVmActions), UpdatePrompt, UiActivityLog
├─ Helpers/                 icon generation, adapter renaming (SetupAPI), window placement,
│                           title-bar theming, UI text builders, WMI mapping, small shared utilities
├─ Tests/                   xUnit tests (links the pure Services/Models/Helpers sources)
├─ installer/              per-user Inno Setup installer (.iss + build script)
└─ config.json             the blank-slate default, as the app writes it to %APPDATA%\HyperVManagerTray\
```

## Tests

```powershell
dotnet test
```

`Tests/` is an xUnit project (1605 tests) covering the pure logic — CIDR/MAC matching
(`AdapterMatcher`), the VM status maths (`VmStatus`), the `config.json` contract, the WMI
classification helpers (`SwitchWmiHelpers`, `WmiVmMapper`), log routing (`FileLogger`), and the
UI's text/state helpers. It **links** the relevant source files rather than referencing the WinUI
app, so `dotnet test` needs no Windows App SDK runtime. The windows themselves and the live WMI
calls are exercised by building and running the app, not by this suite.

## Development notes

Non-obvious Hyper-V / Windows-networking gotchas and the reasoning behind the design choices
are written up in [`DEVELOPMENT_NOTES.md`](DEVELOPMENT_NOTES.md) — read it before changing how
the app talks to Hyper-V or the host network.

---

## Built with

- **Language / UI:** C# on **.NET 11**, **WinUI 3 / Windows App SDK** (`net11.0-windows10.0.26100.0`, unpackaged, Mica backdrop)
- **OS integration:** Win32 P/Invoke (`iphlpapi.dll` `GetBestInterface`, `user32.dll`/`Shcore.dll` for popup positioning + message boxes, SetupAPI for the adapter rename); all Hyper-V interaction — VM status/metrics/power/guest IPs, switch binding, host-vNIC repair — via native WMI (`root\virtualization\v2`, `System.Management`), event-driven and PowerShell-free (metrics poll only while the dashboard is open); `schtasks.exe` for the auto-start task

## External libraries

Every third-party package the app references (`HyperVManagerTray.csproj`). The studio's own shared
components are packages too and are listed under [Shared components](#shared-components); the About
window shows both lists together.

| Name | Version | Author / Publisher | Purpose | License |
|---|---|---|---|---|
| [Microsoft.WindowsAppSDK](https://www.nuget.org/packages/Microsoft.WindowsAppSDK) | 2.7.2 | Microsoft | WinUI 3 framework (windowing, XAML, Mica) | MS-EULA¹ |
| [Microsoft.Windows.SDK.BuildTools](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools) | 10.0.28000.3231 | Microsoft | Windows SDK build tooling for the App SDK | MS-EULA¹ |
| [H.NotifyIcon.WinUI](https://github.com/HavenDV/H.NotifyIcon) | 2.4.1 | HavenDV | System-tray icon + native context menu for WinUI 3 | MIT |
| [System.Drawing.Common](https://www.nuget.org/packages/System.Drawing.Common) | 11.0.1 | Microsoft | Renders the tray `.ico` at runtime | MIT |
| [Microsoft.Extensions.Logging](https://www.nuget.org/packages/Microsoft.Extensions.Logging) | 11.0.1 | Microsoft | Logging abstraction the whole app codes against; the sink behind it is NLog | MIT |
| [NLog](https://nlog-project.org/) | 6.2.2 | Jarek Kowalski, Kim Christensen, Julian Verdurmen (NLog Project) | File sink behind the logging abstraction — writes `switcher.log` / `vm-power.log` / `ui.log` and rotates them at 2 MB (issue #55) | BSD-3-Clause² |
| [System.Management](https://www.nuget.org/packages/System.Management) | 11.0.1 | Microsoft | WMI access (`root\virtualization\v2`) for VM status/power and switch binding — replaced the earlier PowerShell path | MIT |
| [System.ServiceProcess.ServiceController](https://www.nuget.org/packages/System.ServiceProcess.ServiceController) | 11.0.1 | Microsoft | Reads, starts and stops the Hyper-V services through the Service Control Manager (issue #114) | MIT |
| [TaskScheduler](https://github.com/dahall/taskscheduler) | 2.12.2 | David Hall | Typed Task Scheduler API under `ZeroZero.Startup`, which registers and repairs the logon task — `schtasks /Create` cannot set the power settings that decide whether the task starts the app | MIT |
| [MessageFormat](https://github.com/jeffijoe/messageformat.net) | 8.0.0 | Jeff Hansen | Counted texts in the MQTT settings panel; arrives through `ZeroZero.Mqtt.WinUI` rather than a reference of its own | MIT³ |

¹ The NuGet packages ship under the Microsoft Software License Terms; the Windows App SDK
*source* is MIT on [GitHub](https://github.com/microsoft/WindowsAppSDK).

² NLog is Copyright © 2004-2026 NLog Project — <https://nlog-project.org/>. BSD-3-Clause requires the
copyright notice, the licence text and the disclaimer to travel with redistributions, and forbids using
the NLog name to endorse this app; the full text is at
[LICENSE.txt](https://github.com/NLog/NLog/blob/master/LICENSE.txt).

³ MessageFormat is Copyright © 2014 Jeff Hansen, under the MIT licence. The package ships no licence
text, so the notice travels here and in the About window.

The **non-Microsoft** runtime dependencies are **H.NotifyIcon.WinUI** (the tray icon — used the same
way as in the sibling ChargeKeeper app), **NLog** (the file sink) and **TaskScheduler** (the logon
task). The same list is credited in the About window; `Tests\AboutCreditsTests.cs` fails if this
table's source of truth — the csproj's `PackageReference` items — gains a package the credits miss.

The test project ([`Tests/HyperVManagerTray.Tests.csproj`](Tests/HyperVManagerTray.Tests.csproj))
additionally uses, at **test time only** (nothing ships in the app):

| Name | Version | Author / Publisher | Purpose | License |
|---|---|---|---|---|
| [xunit](https://github.com/xunit/xunit) | 2.9.3 | .NET Foundation & contributors | Unit-test framework | Apache-2.0 |
| [xunit.runner.visualstudio](https://github.com/xunit/visualstudio.xunit) | 4.0.2 | .NET Foundation & contributors | VSTest adapter so `dotnet test` discovers xUnit tests | Apache-2.0 |
| [Microsoft.NET.Test.Sdk](https://github.com/microsoft/vstest) | 18.13.0 | Microsoft | .NET test host / VSTest platform | MIT |

## Shared components

Nine components come from [0z0-shared](https://github.com/0z00z0/0z0-shared), the shared components
library used across ZeroZero Software apps, taken as packages from the studio's GitHub Packages feed:

| Package | Version | What it provides |
|---|---|---|
| [ZeroZero.Brand.WinUI](https://github.com/0z00z0/0z0-shared) | 0.14.0 | The **About** window (`BrandAboutWindow`), the studio mark, the typeface (Cascadia Code) and the palette. Its bracket action button carries a symbol of its own and can share one width with its neighbours, and the About window holds its dismissal while another window of this app is on screen. Its own texts follow the UI language, with Norwegian bokmål built in |
| [ZeroZero.Mqtt.WinUI](https://github.com/0z00z0/0z0-shared) | 0.15.0 | The MQTT module — broker connection, Home Assistant discovery and the settings panel, which carries a certificate-trust row of its own offering two modes, the platform's own trust and accept any certificate. This app stores the platform's own trust. A connection that fails after its certificate was accepted reports the failure it actually hit rather than an untrusted certificate, so what `mqtt.log` records for a failed connection reads differently. The panel's setup is built from the live connection, so the activity feed, the connection state and the publish-now call are read from it rather than written out in `Services/MqttService.cs`; the remembered endpoint is still stated there, because this application's copy is the persisted one in `config.json` rather than the connection's. Applying settings no longer opens a second test connection when the newest test passed on the same values. Every published entity carries a short text Home Assistant shows as its `description` attribute. The panel's texts are the module's own, in the UI language with Norwegian bokmål built in; this app supplies only the default device name, what it publishes, what the publishing switch does here, and the last command's label. The panel and `mqtt.log` say server and remote control rather than broker, and the master switch reads "Remote control (MQTT)". The panel's last section removes the published device from the broker after a confirmation. Delivers `ZeroZero.Config`, `ZeroZero.Mqtt`, `ZeroZero.Mqtt.Discovery` and `MessageFormat` with it |
| [ZeroZero.Lifecycle](https://github.com/0z00z0/0z0-shared) | 0.8.0 | The single-instance lock and its four outcomes, and the relaunch after a clean exit nobody asked for, limited to three in ten minutes. Wired up in `Helpers/AppLifecycle.cs` |
| [ZeroZero.Startup](https://github.com/0z00z0/0z0-shared) | 0.9.0 | The logon task behind `Services/StartupManager.cs` — its power-safe elevated definition with no execution time limit, registration, the enabled read, deletion, and the repair at start of a task an older build or the installer registered, including one that points at an old install path |
| [ZeroZero.Update.WinUI](https://github.com/0z00z0/0z0-shared) | 0.18.0 | The self-update flow behind `Services/AppUpdate.cs` — the release check, the download verified against its published SHA-256 and against the publisher certificate before it is allowed to run, and the one window that carries the question, the download's progress and the answer. The component can be told to accept a self-signed release on the publisher name alone; this app does not ask for that, so the pinned certificate is still required. Its `UnattendedUpdatePolicy` is what the About setting "Install updates automatically" switches on: a check a day, retried every ten minutes, installing on its own but only while the screen is locked or the machine has gone ten minutes untouched. That ten minutes belongs to the component and cannot be loosened here. While a machine is waiting out its bridge-lost delay, which a restart would drop, every install is held, the one started from the update window included, and the window says why. While a release is held back, the policy keeps checking on its cadence and a strictly newer release takes the held one's place. With the setting off, nothing is checked in the background at all. Delivers `ZeroZero.Update.Win32` and `ZeroZero.Update` with it |
| [ZeroZero.Win32](https://github.com/0z00z0/0z0-shared) | 0.10.0 | The count of this app's own short-lived windows, asked by the dashboard before it hides itself on lost focus so the update window does not close it |
| [ZeroZero.Tray.WinUI](https://github.com/0z00z0/0z0-shared) | 0.12.0 | The start of the tray icon: it waits up to 15 seconds for the taskbar and offers the icon up to five times, a second apart. No window opens until the icon exists |
| [ZeroZero.Diagnostics](https://github.com/0z00z0/0z0-shared) | 0.9.0 | The crash handlers. A failure before the app has finished starting ends the process, and the relaunch starts it again within its limit of three in ten minutes. Every crash is written to `crash.log` |
| [ZeroZero.Controls.WinUI](https://github.com/0z00z0/0z0-shared) | 0.12.0 | Hides a window from the taskbar and Alt+Tab without failing when the taskbar does not exist yet |

The versions live in [`Directory.Packages.props`](Directory.Packages.props); the project files carry
package names alone, so the app and the test project cannot resolve a component at two different
versions. [`nuget.config`](nuget.config) names the feed and maps `ZeroZero.*` to it.

**The feed authenticates every read**, so a restore needs a token carrying `read:packages` — see
[Requirements](#requirements). Each component is pre-1.0, where a minor bump may break the API and a patch never
does, so raising one of these numbers means reading that component's release notes under
`docs/release-notes/<key>/` in the 0z0-shared repository first.

## Credits & acknowledgements

- **[H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon)** by **HavenDV** (MIT) — the WinUI 3
  tray-icon support this whole app hangs off. It continues the earlier
  [Hardcodet NotifyIcon for WPF](https://github.com/hardcodet/wpf-notifyicon) by Philipp Sumi.
- **[NLog](https://nlog-project.org/)** by the **NLog Project** — Jarek Kowalski, Kim Christensen and
  Julian Verdurmen (BSD-3-Clause, Copyright © 2004-2026) — the file sink behind every log this app
  writes, and the log rotation that replaced a hand-rolled writer which had none.
- **[0z0-shared](https://github.com/0z00z0/0z0-shared)** (MIT) — ZeroZero Software's shared
  branding/components library provides the About window (see [Shared components](#shared-components)).
- **[fsharplu](https://github.com/microsoft/fsharplu)** (Microsoft, MIT) — its
  `ManagementHypervisor.fs` was the reference used to pin down the `RequestedState` values a
  Hyper-V **V2** WMI host actually accepts for `RequestStateChange` (Start/Resume = 2,
  Pause = 9, Save = 6), where the official docs list V1-only codes that a V2 host rejects.
  See [`DEVELOPMENT_NOTES.md`](DEVELOPMENT_NOTES.md). No code was copied — used as documentation.
- **Hyper-V Manager (MMC)** — the event-driven WMI model in `VmService` (push events + async
  `Msvm_ConcreteJob` tracking instead of polling) deliberately mirrors how Microsoft's own
  Hyper-V Manager behaves.

**Tooling:** the installer is built with **[Inno Setup](https://jrsoftware.org/isinfo.php)** by
Jordan Russell & Martijn Laan (free, with attribution under its license), and distributed as a
signed installer attached to each GitHub release.

---

## License

[MIT](LICENSE) © ZeroZero Software — see [`LICENSE`](LICENSE) for the full text.

---

## Logging

Logs are written to `%APPDATA%\HyperVManagerTray\`, split by concern:

| File | What lands there |
|---|---|
| `switcher.log` | Switch changes, rule evaluation, network events, errors — the catch-all |
| `vm-power.log` | A begin + outcome audit line for every VM power action, with its origin |
| `ui.log` | Tray-menu commands, window open/close, rename-flow events, and interactive-path latency |

One setting governs all three: the log level in **Settings → App diagnostics** (or `logLevel` in
`config.json`); `None` silences them, and a change applies immediately — no restart. A crash
additionally writes `crash.log` in the same folder. All of them are reachable from
**Settings → App diagnostics**.

**A crash at a native boundary leaves nothing in these logs.** A fault inside a native component —
a stowed Windows Runtime exception, an access violation, a fail-fast raised by the operating system —
ends the process without passing through any managed exception handler, so no crash entry is written.
The evidence is then a full memory dump under `%APPDATA%\HyperVManagerTray\dumps\` and the
application error record in the Windows Application event log. `crash.log` also receives start and
exit lines, so it is seldom empty: the sign of such a crash is a vanished tray icon with no crash
entry at that time, not an empty file.

**Rotation** (issue #55). Each log rotates at **2 MB**, keeping **5** archives beside it
(`switcher_00.log`, `switcher_01.log`, …), oldest discarded first. The live file always keeps its own
name, so the App diagnostics links always open the current log. That bounds each log at ~12 MB and the set
at ~48 MB; before this they grew without limit.

Rotation bounds a log's *size*; it cannot repair one already damaged. A log whose head has become NUL
bytes — an append NTFS sized but whose data a power cut never committed to disk, which is what happened
to `switcher.log` on the dev machine — is repaired at startup: the NUL run is dropped and the surviving
entries are kept, so the history is salvaged rather than discarded. Note this failure mode is a property
of buffered file writes and not of the old sink specifically: NLog flushes to the same OS cache and can
produce it again, which is why the repair exists rather than being assumed away.

**Latency lines** (`ui.log`) exist to answer "why did that feel slow" with numbers rather than
impressions. The startup milestones — time from process start to the tray icon, and to the icon first
showing an established (non-grey) state — are logged at `Information`, so an ordinary boot records them.
The per-interaction lines — the tray right-click and the balloon hop — are logged at `Debug`, so set the
log level to **Debug** before reproducing a slow interaction or they will not appear.

Each line names its own boundaries, because every one of these figures is a *subset* of the delay you
actually feel and none should be read as the whole of it. In particular the right-click line reports the
app-side menu **rebuild**, which is not menu-open latency: the shell's dispatch before the handler, and
the native Win32 menu that H.NotifyIcon builds and paints after it returns, are both outside this
process and cannot be timed from within it. What the line does carry is the working set at the moment
the click arrived, and the idle gap since the previous right-click — enough to tell a paged-out process
from a slow one by comparing two consecutive opens.

---

## Troubleshooting

| Symptom | Likely cause |
|---|---|
| UAC prompt on every launch | Normal — required for Hyper-V access. Enable the tray menu's **Launch at startup** for a prompt-free elevated auto-start. |
| Status shows "Fallback" on the office LAN | MAC or CIDR in the rule does not match — check `switcher.log` |
| VM card shows "Unknown" / no CPU·memory meters | The managed VM is no longer found on the host (Settings → Managed VMs lists it as needing attention), or the VM isn't running (only running VMs report metrics) |
| Tray icon turns red / a balloon reports a failure | A switch bind or VM reconnect failed — commonly the account lacks Hyper-V Administrator rights, or the named switch doesn't exist. Details in `switcher.log`. |
| Host has no network but the VM does (after a dock cycle) | A duplicate host vNIC — **Settings → App diagnostics → Repair host networking** |
| Dashboard opens blank / `0xC000027B` at startup | The `.pri` resource index isn't next to the exe — re-run the installer or copy the whole publish folder |
| App won't start after a manual (non-installer) copy | The .NET 11 Desktop Runtime is missing — the build is framework-dependent (the installer normally handles this) |
