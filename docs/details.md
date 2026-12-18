# Details

## How it works

Windows Pro can run one *child session* per user: a second logon session that lives inside your own.
Annex enables it, signs it in through the built-in RDP control over loopback, and shows it in its window.
A small helper starts with that session and runs Sunshine there when you click **Start Host**.
The child session only has a display while Annex is connected. Use **Minimize to tray** to keep the display active for streaming.
Choose **Detach** in the tray menu to exit Annex and leave the desktop signed in.
Reopen Annex to resume it. **Shutdown** in the tray menu immediately signs out the desktop, closes its apps and exits Annex.
Closing the window asks for confirmation first. **Session → Shutdown** signs out and leaves Annex open.

With a saved password, Annex starts or resumes the desktop automatically. Uncheck **Auto-start desktop**
in the tray menu to choose Start or Resume manually. This sets `auto_start_desktop = false` under `[launcher]`
in `annex.toml` and keeps the saved password.

Annex rejects unknown keys and tables in `annex.toml`. If a reload fails, the last valid settings stay in effect.

## Release input without the mouse

While Annex has focus, hold **both Shift keys together for half a second** to switch to view-only mode. This works in PiP and fullscreen, including when a game hides the pointer and the toolbar. Click **Takeover** to resume.

## What setup changes

- Enables child sessions, uses RDP over loopback,
  and raises the session frame rate (`DWMFRAMEINTERVAL`).
- Turns on the policy *Use hardware graphics adapters for all Remote Desktop Services sessions*
  (`bEnumerateHWBeforeSW`). Without it Windows 10 draws the Annex desktop on the CPU, which makes it
  slow and laggy.
- Adds `annex-helper.lnk` to your Startup folder. It launches `Annex.exe -agent` directly.
- Registers this folder under **Windows Settings → Apps → Installed apps**.
- Leaves the existing Windows firewall rules unchanged. Install optional Sunshine from
  **Streaming host**. Windows may ask for network access when you first start it.

## Restoring Windows settings

Keep `annex.state` beside `Annex.exe`. It stores the original and applied Windows settings,
the protected sign-in, preview and host selection. Treat this file as private.
Setup and Troubleshoot record each original value before changing it. Uninstall restores
only recorded settings that still match the applied value. Windows changes made later are kept.

If this file is damaged or has an unsupported version, Annex refuses to overwrite it.
Recover a good copy from this installation. A missing snapshot cannot reconstruct old Windows settings.

Sign out of the child desktop before uninstalling. Choose **Uninstall Annex** from the tray menu
or run `.\Annex.exe --uninstall` after closing the launcher. Uninstall never removes the entire folder.
It can remove the optional Sunshine it installed. External hosts and unrelated files stay in place.
Review the separate option for isolated browser and VS Code profiles before confirming.

## Resolution and scale

Edit the `[display]` section in `annex.toml` next to `Annex.exe`. Save to refresh
the preset menu immediately, even while it is open. Selecting a preset saves
its width, height and scale. Editing a preset alone only changes the menu.

```toml
[display]
width = 1920
height = 1080
scale = 100
presets = [
  "1280x720x100 720p",
  "1920x1080x100 Full HD",
  "1920x1080x125 Full HD",
  "2560x1440x150 QHD",
  "3840x2160xAuto 4K"
]
```

Each preset requires a scale. Use a percentage from 100 to 500 or `xAuto` to
reconnect with RDP's default scaling. Set `scale = "auto"` for the same behavior
in `[display]`. The label after the numbers is optional.
To change the running desktop, edit `width`, `height` and `scale` together and save.
Annex applies the last valid settings after a short delay. Auto scaling or a failed
live resize reconnects the viewer. Invalid edits keep the previous display active.
Replace legacy `x0` and omitted scales with `xAuto` or a percentage, and replace
`scale = 0` with `scale = "auto"`.

Machine-managed runtime state (saved DPAPI credential, blurred
backdrop, remembered host, and launch receipts) is stored in `annex.state`.

## Troubleshooting

Open **Session → Troubleshoot…** or use the tray menu. Opening the panel and choosing **Check again**
only read settings and probe the connected helper. Each change requires confirmation. Annex checks
the result before reporting success.

- **Connection** — For a black or frozen picture, choose **Reconnect**. This reattaches the viewer
  and reloads display settings. A failed reconnect leaves the desktop signed in. **Shutdown**
  closes apps and discards unsaved work.
- **Apps** — Check the helper, its sign-in command and the recorded installation folder separately.
  If the helper has stopped, first check **Helper at sign-in**. In the Annex desktop, enter
  `shell:startup` in File Explorer and run `annex-helper.lnk`. Choose **Check again**.
- **Performance** — Review optional settings individually. A default graphics policy does not tell
  you which GPU an app uses. A verified change means Windows stored the requested setting.
- **Copy diagnostics** — Copies the Windows version and check results to the clipboard. The report
  excludes paths, command lines, logs and account details.

- **"Helper is from a different or older Annex.exe"**: you updated Annex while an Annex desktop was
  signed in. Click **Shutdown**, then **Start**.
- **Touch or controller input fails in a game running as administrator.** Setup protects the
  selected external Apollo or Sunshine profile when it is new. For an existing profile, check
  that you trust the paired devices and their commands, then stop the streaming host.
  Choose **Troubleshoot… → Apps → Game input permissions → Protect** and start the host again.
  This lets the host run as administrator and restricts edits to its Annex profile to administrators.
  You can leave the desktop and game running. Review custom apps or settings manually if Annex
  declines to protect them. Portable Sunshine runs without administrator rights.
- **Sign-in fails**: use your Windows account password, not the Windows Hello PIN.
  - **Microsoft account**: use your Microsoft account password. If you have only ever signed in with a
    PIN on this PC, lock the PC and sign in once with the password so Windows learns it.
  - If **Settings → Accounts → Sign-in options → "For improved security, only allow Windows Hello sign-in
    for Microsoft accounts on this device"** is on, Windows refuses every password, so turn it off.
    Annex links to it when it's on.
  - **Account without a password**: press Save twice with an empty field. If Windows refuses it,
    set a password for the account.
  - When Windows refuses a saved password, Annex deletes it and asks again instead of retrying, so it
    can't lock the account. Tray menu → **Forget saved password** clears it by hand.
- **"Windows has the Annex helper turned off in Startup apps"**: turn `annex-helper` back on in
  Settings → Apps → Startup, then choose **Check again** on the **Apps** tab.
- **"Sunshine stopped answering" after Apply or Restart on its web page**: Sunshine restarts itself only when
  it runs as a Windows service, which the Annex desktop's copy does not. Choose **Start Host** in Annex: it closes the
  stuck copy (Windows may ask for approval) and starts a fresh one.
- Logs: `launcher.log` (its `start:` line lists the Windows build, account type and these settings; attach it
  to issues), `autostart.log` and `Sunshine\Sunshine\config\sunshine.log` in the Annex folder.

## Streaming addresses

In **Streaming host**, use the arrow beside the address to choose a network. Click the
address to copy it with the current host port. For a custom hostname or IP, omit the port
and enter IPv6 without brackets. Annex remembers the source in `annex.toml` and uses it
again when available. If the source disappears, check the displayed fallback before copying.

Annex checks active LAN adapters with an IPv4 gateway and the official Windows Tailscale
client in Program Files. It offers the computer name as a fallback. Use a Tailscale IPv4
address when the connecting device cannot resolve the MagicDNS name.

To include a running sing-box endpoint, set the local API service URL in `annex.toml`.
Use the port configured for your API service, which may differ from the example below.
This integration uses the gRPC-Web status stream over loopback HTTP without credentials.
Leave the integration disabled if your API requires a secret.

```toml
[sing_box]
api_url = "http://127.0.0.1:9091"
```

## Streaming limits

- One child session per Windows user. The desktop is SDR only, with a practical frame rate limit of about 120 fps.
- On PCs with two GPUs, check Sunshine's log if hardware encoding is unavailable. Windows may have assigned the desktop to the integrated GPU.
- Vibepollo cannot run a second instance inside Annex. Use the portable Sunshine installation instead.

## Build and package

Run `scripts\build.ps1` to build without changing Windows settings, `scripts\test.ps1` to run the
regression checks, or `scripts\package.ps1` to produce the executable, archives and SHA-256 checksums.

## Credits

- [Duo](https://github.com/DuoStream/Duo), for proving the idea.
- [ocr1n](https://github.com/ocr1n), for the launcher rework in [#2](https://github.com/mattxslv/annex/pull/2):
  host discovery, the app picker, isolated host settings and the test suite.
- [Sunshine](https://github.com/LizardByte/Sunshine), [Moonlight](https://moonlight-stream.org) and
  [Artemis](https://github.com/ClassicOldSong/moonlight-android).

MIT license. Provided as-is.
