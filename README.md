# Annex

**Run a second Windows desktop without giving up your mouse.**

Let a UI test click through an app while you type. Or play a game on the couch
while someone else uses the same PC. Annex gives each desktop its own pointer
and keyboard focus under the same Windows account.

- **Watch** in picture-in-picture. Click **Takeover** to step in. Hold both Shift keys for half a second to return to view-only mode.
- **Automate** from your terminal. Run commands in Annex and get their output and exit codes back.
- **Stream** just that desktop to Moonlight or Artemis. No virtual display driver required.

## Get started

On Windows 11 Pro or higher, save **Annex.exe** in a writable folder of its own and open it.
Choose **Set up** to enable child sessions and Remote Desktop, apply graphics settings and
register the helper at sign-in. Administrator approval is required. Existing firewall rules stay unchanged.
Keep the executable in that folder alongside the settings it creates.

Click **Start** and enter your Windows password (not your PIN). Try this from the same folder:

```powershell
.\Annex.exe exec --detach -- notepad.exe | Out-Host
```

Notepad opens in Annex. Your terminal stays on your main desktop.

PowerShell waits for the GUI executable when you pipe its output. The optional **Annex.com**
in the portable ZIP provides normal console behavior in PowerShell and Command Prompt.

**For streaming**, open **Streaming host**, install Sunshine, then choose **Start Host**.
Pair using the address shown and keep Annex open while you play.

[Setup and troubleshooting](docs/details.md) · [Upstream project](https://github.com/mattxslv/annex) · [MIT license](LICENSE)

## Remove a standalone installation

Sign out of the Annex desktop and close Annex. Run `.\Annex.exe -restore` from its folder
to restore the saved Windows settings and remove the sign-in shortcut. Then remove the folder
if you no longer need its settings or optional Sunshine files. For installer-based installations,
use Windows Settings > Apps instead.

## Build from source

With the .NET SDK installed, run `scripts\package.ps1` from a Git checkout.
Share `dist\Annex.exe` for standalone use, or `dist\Annex-portable.zip` for the optional console launcher and notices.
