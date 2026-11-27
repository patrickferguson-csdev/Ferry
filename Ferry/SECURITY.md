# Security

Ferry is built so that being on the same network as someone doesn't give them a way into your PC. This page explains how, what was found and fixed in the security review, and the limits you should know about.

## How Ferry protects you

- **Only devices you pair can send you files.** Pairing needs a person at each device to confirm that both screens show the same six-digit code. Ferry never pairs on its own.
- **Every connection is encrypted and authenticated.** All traffic uses TLS 1.2 or newer, with certificates on both ends. Each device's ID is the SHA-256 fingerprint of its own certificate. Paired devices pin each other's fingerprints, so an impostor can't take a paired device's place.
- **The pairing code resists eavesdroppers and impostors.** It's computed from both certificates *and* a fresh random number from each device. The responding device commits to its number before it sees the other's. Someone in the middle of the connection therefore can't arrange for both screens to show the same code. This is the same idea as Bluetooth's numeric-comparison pairing.
- **Strangers can do very little.** A device that isn't paired can see Ferry's discovery broadcast (the device name and ID). It can ask to pair, which you must approve, and download Ferry itself from the optional share page. It can't send files, read anything, or see your transfers.
- **Received files stay where they belong.** Every incoming path is checked before anything touches the disk. Ferry rejects `..`, absolute paths, alternate data streams, reserved names like `CON`, invisible direction characters, and files nested inside files. Files are written to a hidden staging folder and moved into your download folder only when complete. Existing files are never overwritten.
- **Received files are treated like downloads.** Ferry adds the same "Mark of the Web" tag browsers do. Windows SmartScreen therefore checks received programs before they run, and Office opens received documents in Protected View. Ferry never opens or runs received files itself.
- **Your device key is encrypted.** The private key is stored with Windows DPAPI, so only your Windows account can use it.
- **Nothing leaves your network.** There are no accounts, cloud servers, telemetry or auto-updates.

## Security review — Ferry 0.1

Each finding below was fixed, and each fix is covered by an automated test that reproduces the attack.

| # | Finding | Severity | Fix |
| --- | --- | --- | --- |
| 1 | The pairing code depended only on the two device IDs, which are broadcast on the network. An attacker on the same network could precompute certificates that made both screens show the same code, then sit between the two devices. | High | Codes now include committed random nonces from both sides (protocol version 2). Each attempt succeeds with probability one in a million, and a failed attempt shows mismatched codes. |
| 2 | Before identifying itself, any device could announce a 64 MB message, and Ferry reserved that memory up front. A few dozen connections could exhaust memory. | High | Messages from unpaired devices are capped at 16 KB, checked before any memory is reserved. Connections still being set up are capped at 128 in total and 32 per address. |
| 3 | The "wants to send you …" prompt showed a name chosen by the sender, so `virus.exe` could be labeled "photos.zip". | Medium | The receiver builds the shown name from the validated item names and ignores the sender's label. |
| 4 | Unicode direction characters could make a name like `photo‮gpj.exe` display as `photoexe.jpg`. | Medium | Rejected in file names; stripped from device names and from messages sent by other devices. |
| 5 | Received files didn't carry Mark of the Web, so Windows' "downloaded file" protections didn't apply to them. | Medium | Files are tagged as downloads (Settings → *Treat received files like downloads*, on by default). |
| 6 | Unlimited pairing requests from throwaway identities could spam you with popups or wear you down into approving one. | Low | One request at a time, at most three per two minutes, and a quiet period after any declined request. The prompt also shows where the request came from. |
| 7 | Some resources had no upper bound: transfers from one paired device, piece counts, the Nearby list (fed by spoofable broadcasts), and downloads from the share page. | Low | At most 32 unfinished incoming transfers per device, at most 8M pieces per transfer, at most 64 Nearby entries, and at most 4 share-page downloads at a time, each limited to 10 minutes. |
| 8 | TLS versions were left to Windows' defaults. | Low | TLS 1.2 and 1.3 only. |
| 9 | The private key was stored unencrypted. | Low | Encrypted with DPAPI; older key files are upgraded automatically. |

At the time of the review, `dotnet list package --vulnerable --include-transitive` reported no known-vulnerable dependencies. Ferry depends only on Microsoft's `System.IO.Hashing` and `System.Security.Cryptography.ProtectedData` packages.

## Known limitations

- **A paired device is trusted to send you files.** If one is compromised, for example a VM you use to try untrusted software, it can send you malicious files. They're still tagged as downloads, and you can turn off *Auto-accept* for that device so you approve each transfer.
- **The share page is plain HTTP.** On a network where someone can intercept traffic, they could tamper with `Ferry.exe` while it downloads. Inside a VirtualBox NAT VM, the `http://10.0.2.2:52830` address never leaves your PC. Elsewhere, prefer a release from GitHub and compare its SHA-256 checksum.
- **Discovery announces the device name and ID** on every network you're connected to, including public Wi-Fi. Windows Firewall blocks incoming connections on public networks unless you allowed Ferry there.
- **Someone on your network can use up the pairing-request allowance** (three per two minutes) and briefly delay a real pairing. That's a nuisance, not a way in.
- **Ferry.exe isn't code-signed yet**, so Windows SmartScreen warns the first time it runs.

## Reporting a vulnerability

Please report security problems privately, using **Report a vulnerability** on this repository's **Security** tab, rather than in a public issue. Include steps to reproduce if you can.
