<p align="center">
  <img src="assets/ferry-256.png" width="88" alt="Ferry logo">
</p>

<h1 align="center">Ferry</h1>

<p align="center">
  Fast, encrypted file transfers between your Windows PCs and virtual machines.
</p>

<p align="center">
  <img src="docs/screenshots/transfers-dark.png" width="880" alt="Ferry's Transfers page showing live transfers, a throughput graph and an incoming request">
</p>

Ferry moves files between computers you own: a desktop and a laptop, or your PC and the VirtualBox VM running on it. Pair two devices once by comparing a six-digit code, then drag files onto the window. Transfers are split into verified pieces and sent over several encrypted connections at once, and they pick up where they left off if anything interrupts them.

## Features

- **Fast.** Like BitTorrent, Ferry splits files into pieces and streams them over several parallel connections. Thousands of small files share pieces, so a folder of source code moves as quickly as one big file. On a single PC over loopback it sustains roughly 350–420 MB/s, limited by the disk.
- **Resumes automatically.** A dropped connection, a sleeping VM or a restarted app doesn't lose progress. The receiver keeps a record of every verified piece on disk, and the transfer continues with only what's missing.
- **Verified.** Every piece carries an XXH3-128 checksum that's checked on arrival. Received files sit in a hidden staging folder and are moved into place only once every piece is present and every size matches.
- **Private by design.** All traffic is TLS-encrypted and mutually authenticated. Devices identify themselves with their own certificates, pinned at pairing time. Unpaired devices can't send you anything.
- **Safe to receive.** Files can't land outside the download folder and never overwrite anything. They're tagged like browser downloads, so Windows checks received programs before they run. See [SECURITY.md](SECURITY.md) for the full security model and review.
- **Made for virtual machines.** Inside a VirtualBox NAT VM, Ferry finds the host through the VM's gateway automatically. Host-only and bridged networks are discovered both ways. Add by address covers everything else.
- **Easy VM setup.** A fresh VM can download Ferry straight from your PC. Open `http://<your-pc>:52830` in its browser.
- **A real Windows app.** Native WPF with light and dark themes, drag and drop, a notification-area icon, Windows notifications, start-with-Windows, and a single self-contained `Ferry.exe` with nothing to install.

<p align="center">
  <img src="docs/screenshots/devices-light.png" width="430" alt="Devices page in light theme">
  <img src="docs/screenshots/pairing-dark.png" width="430" alt="Pairing dialog showing a six-digit code">
</p>

## Getting started

1. Build `Ferry.exe` (see [Building](#building)).
2. Run it on both machines. When Windows Firewall asks, allow Ferry so the other device can reach it.
3. Open **Devices**. The other machine appears under **Nearby**. Select **Pair** and check that both screens show the same code, then confirm on both.
4. Drag files or folders onto Ferry, or use **Send files**. The other device saves them to `Downloads\Ferry` by default.

### With VirtualBox

| VM network mode | What to do |
| --- | --- |
| **NAT** (default) | Run Ferry inside the VM. It finds your PC through the VM's gateway (`10.0.2.2`). Pair from inside the VM; after that, files flow both ways. |
| **Host-only** or **Bridged** | Both sides discover each other automatically. This is the fastest option, especially with the **Paravirtualized Network (virtio-net)** adapter type. |

To get Ferry into a fresh VM, open the address shown under **Devices → Set up Ferry on another PC** in the VM's browser. Windows SmartScreen may warn about an unsigned app; choose *More info → Run anyway*.

If the two machines can't see each other, it's almost always Windows Firewall. VirtualBox host-only networks are usually classified as **Public**. Either allow Ferry on public networks, or set that network adapter's category to Private.

## How it works

Ferry has two parts: **Ferry.Core**, a UI-free transfer engine, and **Ferry.App**, the WPF desktop app.

**Identity and pairing.** On first run, each device creates a self-signed certificate, with its private key encrypted by Windows DPAPI. The SHA-256 fingerprint of that certificate *is* the device's ID. During pairing, both screens show a six-digit code derived from both fingerprints and a fresh random number from each device. The responding device commits to its number before seeing the other's, so someone intercepting the connection can't make the two codes match. Once you confirm, each device pins the other's fingerprint.

**Connections.** Every connection is mutual TLS 1.2 or newer. After the handshake, peers exchange a small hello saying what the connection is for: a quick probe, pairing, the control channel, or a data channel. Until a device has proven it's paired, its messages are limited to 16 KB. A paired session has one control connection for small JSON messages plus several data connections that carry pieces in both directions. If any of them fails, the whole session closes and reconnects with backoff. The same port also answers plain HTTP, but only to serve the Ferry download page.

**Transfers.** The sender builds a *manifest*: every file and folder, laid end to end in one byte range cut into 1–4 MiB pieces. The receiver validates every path (no `..`, no reserved names like `CON`, no files nested inside files) and checks free space. It then answers with a bitfield of the pieces it already has, so a transfer resumes the same way it starts. Pieces are written in place into sparse files, so arriving out of order doesn't make NTFS zero-fill the gaps. When everything has been sent, the sender asks which pieces are missing and re-sends only those still missing a few seconds later.

**Discovery.** Devices broadcast a small UDP beacon on every local subnet. Beacons are only hints; identity is always proven over TLS. Inside a NAT'ed VM, Ferry also probes the default gateway, which is how it finds the host.

### Where things are stored

| What | Where |
| --- | --- |
| Identity, settings, paired devices, transfer state | `%LOCALAPPDATA%\Ferry` |
| Logs (kept 7 days) | `%LOCALAPPDATA%\Ferry\logs` |
| Received files | `Downloads\Ferry` (changeable in Settings) |
| Partial downloads | a hidden `.ferry-partial` folder inside the download folder |

## Building

Requirements: Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download) or newer.

```powershell
dotnet build
dotnet test
```

To produce the single-file, self-contained `Ferry.exe` (no .NET needed on the target PC):

```powershell
powershell -ExecutionPolicy Bypass -File build/publish.ps1
```

The executable and its SHA-256 checksum land in `artifacts/publish/win-x64`. Pass `-Runtime win-arm64` for ARM devices.

### Developer options

| Option | Purpose |
| --- | --- |
| `--profile <name>` | Use separate settings, identity and transfers, so two copies can run on one PC. |
| `--local-only` | Accept connections from this PC only, with no discovery. Useful for testing without firewall prompts. |
| `--snapshot <folder>` | Render every screen with sample data to PNG files, then exit. |
| `--minimized` | Start in the notification area. |

To try a transfer on one PC, start `Ferry.exe --profile a --local-only` and `Ferry.exe --profile b --local-only`. Then use **Add by address** with `127.0.0.1:52831`.

Set `FERRY_BENCH=1` before `dotnet test` to also run the throughput benchmark.

## Project layout

```
src/Ferry.Core      Transfer engine: protocol, TLS sessions, discovery, pairing, pieces, resume
src/Ferry.App       WPF app: views, view models, theme, notification-area icon
tests/Ferry.Tests   Unit tests and end-to-end tests that run two real nodes over loopback
build/publish.ps1   Produces the self-contained Ferry.exe
tools/make-icon.ps1 Regenerates the app icon from the logo geometry
```

## Roadmap

- "Send with Ferry" in the File Explorer right-click menu
- Shared clipboard between paired devices
- Optional bandwidth limit
- Signed releases and a winget package
