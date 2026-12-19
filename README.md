<div align="center">

<img src="Assets/Images/Logo.png" alt="Tyxov Tools" width="180"/>

# Tyxov Tools

An all-in-one Windows toolbox for gamers — system tuning, cleaning, software
management, a game HUD with a live voice changer, and a music island.

[![Download for Windows](https://img.shields.io/badge/Download_for_Windows-TyxovTools--Setup.exe-2ea44f?style=for-the-badge&logo=windows&logoColor=white)](https://github.com/Tyxov/TyxovTools/releases/latest)

</div>

---

## Install

One line in PowerShell. No admin, no .NET to install first.

```powershell
irm https://raw.githubusercontent.com/Tyxov/TyxovTools/main/install.ps1 | iex
```

That finds the newest release, downloads its setup wizard, installs quietly into
your own profile (`%LocalAppData%\Programs\Tyxov Tools`), and starts the app.
No elevation prompt appears at any point.

Prefer to click through it yourself? Grab the wizard from the
[latest release](https://github.com/Tyxov/TyxovTools/releases/latest) —
`TyxovTools-Setup-*.exe`.

> **"Windows protected your PC" is expected.** The build is unsigned, so
> SmartScreen flags it as an unknown publisher on first run. Click **More info →
> Run anyway**. The warning is about the missing code-signing certificate, not
> about anything found in the app — every unsigned installer shows it.

### Requirements

- Windows 10 1809+ or Windows 11
- 64-bit

Nothing else. The build is self-contained — the .NET runtime travels inside it.

### Updating

Re-run the same one-liner. It always pulls the newest release and installs over
the old copy. Check [Releases](https://github.com/Tyxov/TyxovTools/releases) to
see what changed.

### Uninstalling

Settings → Apps → **Tyxov Tools** → Uninstall. Or Start Menu → *Uninstall Tyxov
Tools*. Your preferences live in `%LocalAppData%\TyxovTools\settings.json` and
are left behind, so a reinstall keeps them.

---

## What's inside

| Area | What it does |
| --- | --- |
| **Dashboard** | At-a-glance system summary and quick actions |
| **Optimizer** | Gaming performance profiles, applied against a detected hardware assessment |
| **Cleaner** | Scans and clears junk, with a log of what went |
| **Software Manager** | Inventory of installed apps, with removal support |
| **Compressor** | Finds and compresses what NTFS can shrink |
| **Game Space** | Game library plus the always-on-top performance HUD |
| **Safety Center** | Restore points and change tracking |
| **Settings** | Appearance, behaviour, and the voice changer |

**Game HUD** — docked to the bottom edge, click-through when you want it out of
the way. Live FPS / RAM / CPU ring gauges, scaling from 50–150%, an adjustable
glass opacity, and a settings deck that rises out of the bar. Hide it into the
edge and a thin lip stays peeking, so a click always brings it back.

**Voice changer** — a real WASAPI capture→effect→output pipeline with pitch,
formant, noise gate, and a catalogue of character, pitch and space effects. Runs
in **Cable** mode (through a virtual audio cable, so the game's mic hears the
changed voice) or **Direct** mode (straight to your speakers, no cable needed).
Direct mode carries a soft limiter, runaway-feedback detection that mutes for a
couple of seconds, and an inline warning that unaltered voices and game audio
will leak through.

---

## Build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/Tyxov/TyxovTools.git
cd TyxovTools
dotnet build TyxovTools.csproj -c Debug
dotnet run   --project TyxovTools.csproj
```

Run the tests:

```powershell
dotnet test TyxovTools.Tests/TyxovTools.Tests.csproj
```

## Build the installer

Needs [Inno Setup 6](https://jrsoftware.org/isdl.php) (`winget install
JRSoftware.InnoSetup`). One command does the publish and the wizard:

```powershell
powershell -ExecutionPolicy Bypass -File installer\package.ps1
```

Output lands in `dist\TyxovTools-Setup-<version>.exe`.

## Cut a release

The version Windows reports comes from `<Version>` in `TyxovTools.csproj`.

```powershell
# bump <Version> in TyxovTools.csproj first
git commit -am "Release 1.0.1"
git tag v1.0.1
git push origin v1.0.1
```

[.github/workflows/release.yml](.github/workflows/release.yml) then runs the
tests, builds the installer on a clean Windows runner, and attaches the wizard
to a new GitHub Release. `install.ps1` picks it up automatically.

## Layout

```
TyxovTools.csproj          app project (net10.0-windows, WPF)
install.ps1                the command-line installer people run
installer/
  TyxovTools.iss           Inno Setup definition
  package.ps1              publish + compile the wizard
Assets/                    fonts, art, and the baked loader sprites
Controls/  Models/  Services/  ViewModels/  Views/
TyxovTools.Tests/          xUnit suite
```

## Notes

- Installs per-user. The app runs `asInvoker` and never asks for elevation.
- The only system change it makes on its own is the optional "start with
  Windows" entry, which you turn on yourself in the HUD settings deck.

## License

[MIT](LICENSE) © 2026 Tyxov
