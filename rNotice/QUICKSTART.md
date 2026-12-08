# rNotice quickstart

Install or upgrade rNotice in four steps. The same steps work for a first install and for an
upgrade.

## 1. Open PowerShell as administrator

Start menu → type **PowerShell** → right-click **Windows PowerShell** → **Run as administrator**.

## 2. Go to the rNotice folder

```powershell
cd C:\Users\RobertSinclair\Documents\ai-tools\rNotice
```

If your copy is somewhere else, use that path. It's the folder with `quickstart.ps1` in it.

## 3. Check the PC

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\quickstart.ps1
```

This only checks. It installs nothing and changes nothing. Each line says **OK**, **WARN** or
**FAIL**, and the last line says what to do:

- **GOOD TO INSTALL**: go to step 4. Read any WARN lines, but they don't stop the install.
- **NOT READY**: fix each FAIL line, then run the check again.

## 4. Install

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\install\Install.ps1 -Launch
```

It builds rNotice, closes the running copy, installs the new one and starts it as you. It ends
with "rNotice x.y.z installed for all users." in green.

**Done.** rNotice is in the notification area (the blue **N**). Press **Ctrl+Alt+Shift+N**, or double-click
the icon, to open the queue.

## What the check looks at

| Check | FAIL or WARN means | Fix |
| --- | --- | --- |
| rNotice folder | You're not in the rNotice folder | `cd` to the folder with `quickstart.ps1` |
| Running as administrator | The window isn't elevated | Step 1: Run as administrator |
| Windows version | Older than Windows 10 1809 | rNotice can't run on this PC |
| 64-bit Windows | 32-bit Windows | rNotice can't run on this PC |
| Execution policy | Group Policy blocks scripts | Ask IT |
| .NET SDK | No .NET 8 SDK | Install it from [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/8.0) |
| .NET 8 Desktop Runtime (WARN) | Runtime not found | Install it, or add `-SelfContained` to the install command |
| nuget.org reachable (WARN) | No internet, or it's blocked | Connect, or the first build can't download packages |
| Disk space (WARN) | Under 1 GB free | Free some space |
| Windows account (WARN) | Not your Bravura Security account | Sign in to Windows as yourself |

The **Version** line shows what's installed now and what this folder will install.

## If something goes wrong

- **Sign-in prompt on first run:** sign in with your Bravura Security account. It won't ask again.
- **The install stops with a red error:** copy the error text and send it, with the output of
  the check.
- **Logs:** tray icon → right-click → **Open log folder**.

More detail: [README.md](README.md) (install, upgrade, uninstall) and [SPEC.md](SPEC.md).
