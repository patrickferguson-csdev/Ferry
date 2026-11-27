using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Ferry.Core.Net;

/// <summary>
/// A tiny HTTP responder on Ferry's port so another PC (such as a fresh VM) can download Ferry
/// from this one with any browser. It only ever serves this page and the running Ferry.exe.
/// </summary>
internal static class InstallerServer
{
    const int MaxRequestBytes = 8192;

    public static async Task HandleAsync(Socket socket, string? installerPath, string deviceName, CancellationToken cancellationToken)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: true);
        string? method, target;
        using (var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            (method, target) = await ReadRequestLineAsync(stream, requestTimeout.Token).ConfigureAwait(false);
        }

        if (method is null || target is null) return;

        var head = method == "HEAD";
        if (method is not ("GET" or "HEAD"))
        {
            await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain; charset=utf-8", "Method not allowed."u8.ToArray(), head, cancellationToken).ConfigureAwait(false);
            return;
        }

        var path = target.Split('?', 2)[0];
        var installer = installerPath is not null && File.Exists(installerPath) ? new FileInfo(installerPath) : null;

        if (path is "/" or "/index.html")
        {
            var html = Encoding.UTF8.GetBytes(BuildPage(installer, deviceName));
            await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", html, head, cancellationToken).ConfigureAwait(false);
        }
        else if (installer is not null && path.Equals("/Ferry.exe", StringComparison.OrdinalIgnoreCase))
        {
            var headers =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/vnd.microsoft.portable-executable\r\n" +
                $"Content-Length: {installer.Length}\r\n" +
                "Content-Disposition: attachment; filename=\"Ferry.exe\"\r\n" +
                "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken).ConfigureAwait(false);
            if (!head)
            {
                // A client that stops reading can't hold the connection open forever.
                using var downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                downloadTimeout.CancelAfter(TimeSpan.FromMinutes(10));
                await using var file = new FileStream(installer.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, useAsync: true);
                await file.CopyToAsync(stream, 1 << 20, downloadTimeout.Token).ConfigureAwait(false);
            }

            Log.Info($"Served Ferry.exe to {socket.RemoteEndPoint}.");
        }
        else
        {
            await WriteResponseAsync(stream, "404 Not Found", "text/plain; charset=utf-8", "Not found."u8.ToArray(), head, cancellationToken).ConfigureAwait(false);
        }
    }

    static async Task<(string? Method, string? Target)> ReadRequestLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8) >= 0) break;
        }

        var text = Encoding.ASCII.GetString(buffer, 0, total);
        var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
        if (lineEnd <= 0) return (null, null);
        var parts = text[..lineEnd].Split(' ');
        return parts.Length == 3 && parts[2].StartsWith("HTTP/", StringComparison.Ordinal) ? (parts[0], parts[1]) : (null, null);
    }

    static async Task WriteResponseAsync(Stream stream, string status, string contentType, byte[] body, bool headOnly, CancellationToken cancellationToken)
    {
        var headers =
            $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n" +
            "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken).ConfigureAwait(false);
        if (!headOnly) await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    static string BuildPage(FileInfo? installer, string deviceName)
    {
        var name = WebUtility.HtmlEncode(deviceName);
        var action = installer is null
            ? "<p class=\"note\">This copy of Ferry is a developer build, so it can't share itself. Install Ferry on this PC from a published release instead.</p>"
            : $"<a class=\"button\" href=\"/Ferry.exe\">Download Ferry for Windows</a><p class=\"meta\">Ferry.exe &middot; {Formatting.Bytes(installer.Length)}</p>";

        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Get Ferry</title>
            <style>
              :root { color-scheme: light dark; --bg:#f5f6f8; --card:#fff; --text:#15171c; --muted:#5b606b; --line:#e3e5e9; --accent:#2f6feb; }
              @media (prefers-color-scheme: dark) { :root { --bg:#121316; --card:#1c1d22; --text:#ecedef; --muted:#a1a3ab; --line:#2c2d33; --accent:#5b8cff; } }
              * { box-sizing: border-box; }
              body { margin:0; min-height:100vh; display:grid; place-items:center; background:var(--bg); color:var(--text); font:15px/1.55 "Segoe UI", system-ui, sans-serif; padding:24px 16px; }
              main { width:100%; max-width:440px; background:var(--card); border:1px solid var(--line); border-radius:14px; padding:32px; }
              .mark { display:block; width:44px; height:44px; }
              h1 { font-size:22px; margin:18px 0 4px; font-weight:600; }
              p { margin:0 0 16px; color:var(--muted); }
              .button { display:block; text-align:center; background:var(--accent); color:#fff; text-decoration:none; font-weight:600; padding:11px 16px; border-radius:8px; margin-top:8px; }
              .meta { font-size:13px; text-align:center; margin-top:8px; }
              ol { margin:20px 0 0; padding-left:20px; color:var(--muted); }
              li { margin-bottom:6px; }
              .note { background:var(--bg); border:1px solid var(--line); border-radius:8px; padding:12px 14px; }
            </style>
            </head>
            <body>
            <main>
              <svg class="mark" viewBox="0 0 32 32" aria-hidden="true">
                <defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#3b6ff6"/><stop offset="1" stop-color="#12b5cb"/></linearGradient></defs>
                <rect width="32" height="32" rx="7.5" fill="url(#g)"/>
                <path d="M8.6 12.5H22.7M19.2 9L22.7 12.5L19.2 16M23.4 19.5H9.3M12.8 16L9.3 19.5L12.8 23" fill="none" stroke="#fff" stroke-width="2.7" stroke-linecap="round" stroke-linejoin="round"/>
              </svg>
              <h1>Get Ferry</h1>
              <p>Shared from <strong>{{name}}</strong>. Ferry sends files between your PCs and virtual machines, fast and encrypted.</p>
              {{action}}
              <ol>
                <li>Run <strong>Ferry.exe</strong>. If Windows SmartScreen appears, choose <em>More info</em> then <em>Run anyway</em>.</li>
                <li>Allow Ferry through Windows Firewall when asked.</li>
                <li>Ferry finds {{name}} automatically. Pair the two, and you're ready to send.</li>
              </ol>
            </main>
            </body>
            </html>
            """;
    }
}
