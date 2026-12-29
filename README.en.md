# EmuWarden

On Windows, EmuWarden lets AI agents read LDPlayer and MuMu instances in parallel, locks ADB writes per instance, yields to your input, shuts down idle instances, warns about LDPlayer memory use and offers low-token UI trees or OCR via MCP.

[![MIT License](https://img.shields.io/badge/license-MIT-green)](LICENSE)
![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-blue)
[![GitHub Release](https://img.shields.io/github/v/release/Jiuhau/emuwarden)](https://github.com/Jiuhau/emuwarden/releases/latest)

[简体中文](README.md) | **English** | [日本語](README.ja.md)

**One-line PowerShell install** · Run only if you trust the repository script. Append `-Version <release-tag>` to override latest. Missing or mismatched `.zip.sha256` files stop installation. Installation interrupts active ADB sessions.

```powershell
& ([scriptblock]::Create((Invoke-RestMethod https://raw.githubusercontent.com/Jiuhau/emuwarden/main/scripts/bootstrap.ps1)))
```

![The EmuWarden page in the optional Agent Console shows emulator ownership and blocked requests using sample data.](docs/images/console-page.png)

<sub>The EmuWarden page in the optional Agent Console shows emulator ownership and blocked requests using sample data.</sub>

## Core features

| Feature | Behavior |
| --- | --- |
| ADB gateway and read/write locking | The gateway listens on `127.0.0.1:5037` and forwards requests to the local ADB server on port 15037. Reads run concurrently. Writes require exclusive access per instance. Conflicts report the owner and idle time. Unknown commands count as writes. With multiple instances running, specify `adb -s <serial>` for writes. |
| User priority | Input within the emulator display pauses foreground AI operations for 30 seconds. Use the overlay or tray to take or relinquish control. Shutdown and restart requests, including forced requests, are rejected during either form of user control. |
| MCP tools | `status` reports state, `power` controls power, `acquire` reserves an instance, `release` relinquishes it, and `read` captures screenshots, recognizes text or waits for specified text. `app` manages apps and the clipboard. |
| Idle shutdown | The default timeout is five minutes, with cancellation available during the final 60 seconds. Reads, writes, reverse engineering tools, user input and remote sessions count as activity. Holding manual control suspends the timer. |
| Memory alerts | When an LDPlayer VM exceeds 6 GiB of private memory, the current AI owner receives an alert and another for each additional GiB. The threshold is configurable. Alerts never trigger restarts. |

- `read(device="ld:0", mode="ui_tree", fallback="ocr")` — Get controls and tap centers in device pixels. Filter by text, description, ID, class or center inside a crop. Games without native controls can fall back to OCR.
- `app(device="ld:0", action="foreground")` — Inspect the foreground activity and third-party packages, launch, stop, clear or uninstall by package, or install an APK by absolute path. Clipboard actions require system support for `cmd clipboard`. Writes respect locks and user priority. Clearing or uninstalling deletes data.
  - `foreground`, `list`, `clipboard_get`, `clipboard_set(text)`
  - `launch(package)`, `force_stop(package)`, `clear(package)`, `uninstall(package)`, `install(apk)`

## Related projects

| Project | Role |
| --- | --- |
| [agent-console](https://github.com/jiuhau/agent-console) | Manages agent tasks and plugins and displays emulator status. |
| [herdwarden](https://github.com/jiuhau/herdwarden) | Manages Herdr windows and task scheduling and supplies window names and task details. |
| [emuwarden](https://github.com/jiuhau/emuwarden) | Runs independently and manages emulator access and power. |

## Installation and verification

Requires 64-bit Windows 10/11 and LDPlayer 9 or MuMu 12. The package includes runtimes and Python for offline installation. Executables are unsigned.

1. Download `emuwarden-<version>.zip` from the [latest release](https://github.com/Jiuhau/emuwarden/releases/latest).
2. Run the following PowerShell command in the download directory, replacing the placeholder with the actual version.

   ```powershell
   Get-FileHash -Algorithm SHA256 -LiteralPath ".\emuwarden-<version>.zip"
   ```

3. Compare the full hash with the SHA-256 on that release page. Stop if they differ.
4. Extract the archive and run `install.cmd` in the extracted directory. EmuWarden starts automatically and takes over port 5037, interrupting active ADB sessions.

- Default installation directory `%LOCALAPPDATA%\Programs\EmuWarden`
- Data directory `%LOCALAPPDATA%\EmuWarden`

## Usage and maintenance

Use `adb` directly. The tray menu controls startup, idle shutdown and forced release. The overlay displays the current owner and action. Implicit ownership expires after ten minutes without commands from the owner. Explicit reservations use heartbeats. For urgent updates, request priority with `priority="update"`.

Run the following command in the installation directory to register the `emuwarden` MCP server, then restart the client. Substitute `codex` or `agy` for `claude` for other clients. For Kimi, paste the generated JSON manually.

```cmd
mcp-clients.cmd register claude
```

If discovery fails, the gateway leaves port 5037 untouched. Set `LdPlayerDir` or `MuMuDir` in `config.json` in the data directory and restart `EmuWarden.exe`. For ADB version conflicts, use the emulator's `adb.exe`.

Use `install.cmd --root <directory>` to choose the installation path. A failed update rolls back to the previous version.

To update, rerun `install.cmd` to retain settings and records. In the installation directory, `doctor.cmd` runs read-only checks. Preview removal with `uninstall.cmd` and confirm with `uninstall.cmd --yes`. Add `--remove-data` to delete data. Remove manual MCP registrations separately.

## Security boundaries

EmuWarden prevents accidental interference. Use separate accounts or virtual machines for strong isolation. The project is independent of emulator and AI client vendors. Vendor updates may affect compatibility.

### Limitations

- The gateway restricts writes only to managed emulators. It forwards physical devices and unidentified targets unchanged. Paused enforcement, a disabled gateway or port conflicts leave writes unprotected.
- The gateway treats `adb forward`, `reverse` and `tcp:`, `localabstract:`, `jdwp:` channels as read-only. It records only the channel creator. Commands sent through these channels can still modify devices.
- Vendor commands, direct connections to port 15037 or emulator ports, and separate ADB servers bypass the gateway. Checks run every 50 milliseconds, two seconds and 30 seconds respectively, so brief activity may go unrecorded. Startup checks flag some ADB address conflicts.
- Simulated desktop input produces a warning and a record. With remote access software present, it counts as user input. Clicks sent directly as window messages are undetectable.

## Data and privacy

EmuWarden communicates over local loopback only, with no telemetry or automatic updates. AI clients handle the screenshots and OCR text they request.

The application reads process lists, command lines, local connections and Claude Code session state. To display model names, it processes local tool calls from the four clients in memory. It can query Herdr and Herdwarden for window and task details.

Global mouse and keyboard hooks detect input within the emulator display without recording keystrokes. Logs, ownership state and event records include window names, task descriptions and action categories, excluding full commands.

## Documentation

[Installation](install.md) · [AI clients](docs/ai-clients.md) · [Usage](docs/usage.md) · [Configuration](docs/configuration.md) · [Maintenance](docs/maintenance.md) · [Interface](docs/interface.md) · [Development](docs/development.md)

[Contributing](https://github.com/Jiuhau/emuwarden/blob/main/CONTRIBUTING.md) · [Changelog](https://github.com/Jiuhau/emuwarden/blob/main/CHANGELOG.md) · [Security reporting](https://github.com/Jiuhau/emuwarden/blob/main/SECURITY.md)

License [MIT](LICENSE).
