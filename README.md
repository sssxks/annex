# Annex

**Run a second Windows desktop without giving up your mouse.**

Let a UI test click through an app while you type. Or play a game on the couch
while someone else uses the same PC. Annex gives each desktop its own pointer
and keyboard focus under the same Windows account.

- **Watch** in picture-in-picture. Click **Takeover** to step in. Hold both Shift keys for half a second to return to view-only mode.
- **Automate** from your terminal. Run commands in Annex and get their output and exit codes back.
- **Stream** just that desktop to Moonlight or Artemis. No virtual display driver required.

## Get started

Windows 11 Pro or higher · [.NET SDK](https://dotnet.microsoft.com/download) · Administrator access for setup

```powershell
git clone -b feat/compact-pip-ui https://github.com/sssxks/annex.git
cd annex
powershell -ExecutionPolicy Bypass -File .\scripts\setup.ps1 -KeepRemoteDesktop
.\Annex.exe
```

Click **Attach** and enter your Windows password (not your PIN). Try this from the same folder:

```powershell
.\Annex.com exec --detach -- notepad.exe
```

Notepad opens in Annex. Your terminal stays on your main desktop.

**For streaming**, open **Streaming host**, install Sunshine, then choose **Start Host**.
Pair using the address shown and keep Annex open while you play.

[Setup and troubleshooting](docs/details.md) · [Upstream project](https://github.com/mattxslv/annex) · [MIT license](LICENSE)
