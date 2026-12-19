using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using SqlFlow.ControlPlane.Configuration;

namespace SqlFlow.ControlPlane.Security;

/// <summary>
/// Serves <c>GET /device</c>, the <c>verificationUri</c> advertised by the device-authorization grant. Where the control
/// plane knows the GUI's address the request goes on to the GUI's own <c>/device</c> page, which sits behind the GUI's
/// sign-in: that is the one place a person signs in with Microsoft Entra, since the GUI's origin is the redirect URI an
/// app registration names, so a client's browser sign-in is single sign-on with nothing more to register. Without a GUI
/// address it answers with a self-contained page that signs the user in against <c>/api/v1/auth/login</c> and then calls
/// <c>/api/v1/auth/device/approve</c> with the entered code, so a human can approve a headless client (the MCP server)
/// without any separate front-end deployment. That page is inlined, has no external dependencies, and takes a local
/// account's password, so it cannot serve an account that signs in with Entra alone; while password sign-in is the
/// break-glass account's alone (<see cref="ControlPlaneOptions.LocalSignInMode"/>) it says so, and shows the control
/// plane's refusal for any other account. It is sent with a policy of its own (<see cref="ContentSecurityPolicy"/>) that
/// runs its inline style and script and nothing else.
/// </summary>
public static class DeviceApprovalPage
{
    public static IEndpointRouteBuilder MapDeviceApprovalPage(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/device", (string? code, IOptions<ControlPlaneOptions> options, HttpContext context) =>
            {
                if (GuiApprovalUrl(options.Value, code) is { } gui)
                {
                    return Results.Redirect(gui);
                }

                context.Response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
                return Results.Content(Html, "text/html; charset=utf-8");
            })
            .AllowAnonymous()
            .WithName("DeviceApprovalPage")
            .DisableRateLimiting();
        return app;
    }

    /// <summary>
    /// The GUI's device page for a user code, or null when the control plane does not know the GUI's address: its
    /// configured base URL, else the one origin the deployment allows to call it, which on a separate-origin GUI is the
    /// GUI. Several origins name no single GUI, so they are read as none. The address comes from configuration alone and
    /// the code travels escaped as a query value, so a request cannot steer the redirect anywhere else.
    /// </summary>
    internal static string? GuiApprovalUrl(ControlPlaneOptions options, string? code)
    {
        ArgumentNullException.ThrowIfNull(options);

        var origins = options.Cors.AllowedOrigins.Where(origin => !string.IsNullOrWhiteSpace(origin)).ToArray();
        var gui = !string.IsNullOrWhiteSpace(options.Notifications.GuiBaseUrl)
            ? options.Notifications.GuiBaseUrl
            : origins.Length == 1 ? origins[0] : null;
        if (gui is null)
        {
            return null;
        }

        var page = $"{gui.Trim().TrimEnd('/')}/device";
        return string.IsNullOrWhiteSpace(code) ? page : $"{page}?code={Uri.EscapeDataString(code.Trim())}";
    }

    /// <summary>
    /// The page's own policy: it loads nothing from anywhere, runs exactly its inline style and script (each allowed by
    /// the hash of its text, so no other inline code runs), calls the control plane's own API, submits no form anywhere
    /// (the script posts the sign-in), and no page frames it. The hashes are taken from the page itself, so they always
    /// match what is served.
    /// </summary>
    internal static readonly string ContentSecurityPolicy =
        $"default-src 'none'; style-src '{Hash(Inline(Html, "style"))}'; script-src '{Hash(Inline(Html, "script"))}'; "
        + "connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";

    /// <summary>The text between an inline element's opening and closing tag, as a browser hashes it.</summary>
    internal static string Inline(string html, string element)
    {
        var open = $"<{element}>";
        var start = html.IndexOf(open, StringComparison.Ordinal);
        var end = html.IndexOf($"</{element}>", StringComparison.Ordinal);
        if (start < 0 || end < start)
        {
            throw new InvalidOperationException($"The device approval page has no inline <{element}> element to allow.");
        }

        return html[(start + open.Length)..end];
    }

    /// <summary>A CSP hash source for <paramref name="text"/>: <c>sha256-</c> and the base64 of its UTF-8 bytes' SHA-256.</summary>
    internal static string Hash(string text)
        => "sha256-" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    private const string Html = """
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>SQLFlow · Approve device</title>
  <style>
    :root { color-scheme: light dark; }
    body { font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif; margin: 0;
           display: grid; place-items: center; min-height: 100vh; background: #0f172a; color: #e2e8f0; }
    .card { width: min(92vw, 420px); background: #1e293b; border: 1px solid #334155;
            border-radius: 12px; padding: 28px; box-shadow: 0 10px 30px rgba(0,0,0,.35); }
    h1 { font-size: 1.25rem; margin: 0 0 4px; }
    p.sub { margin: 0 0 20px; color: #94a3b8; font-size: .9rem; }
    label { display: block; font-size: .8rem; color: #cbd5e1; margin: 14px 0 4px; }
    input { width: 100%; box-sizing: border-box; padding: 10px 12px; border-radius: 8px;
            border: 1px solid #475569; background: #0f172a; color: #e2e8f0; font-size: 1rem; }
    input[readonly] { color: #93c5fd; letter-spacing: .12em; font-weight: 600; }
    button { margin-top: 20px; width: 100%; padding: 11px; border: 0; border-radius: 8px; cursor: pointer;
             background: #2563eb; color: white; font-size: 1rem; font-weight: 600; }
    button:disabled { opacity: .6; cursor: default; }
    .msg { margin-top: 16px; font-size: .9rem; min-height: 1.2em; }
    .ok { color: #4ade80; } .err { color: #f87171; }
    .note { margin: 0 0 12px; padding: 10px 12px; border-radius: 8px; background: #0f172a; color: #cbd5e1; font-size: .85rem; }
  </style>
</head>
<body>
  <div class="card">
    <h1>Approve device sign-in</h1>
    <p class="sub">Sign in to authorize a SQLFlow client (such as the MCP server) to act with your read/operate access.</p>
    <p id="breakglass" class="note" hidden>Password sign-in here is the administrator's break-glass account only. Everyone else signs in with Microsoft, which this page cannot do: approve the client from the product's own sign-in.</p>
    <form id="f">
      <label for="code">Device code</label>
      <input id="code" name="code" required autocomplete="off" />
      <label for="user">Username</label>
      <input id="user" name="user" required autocomplete="username" />
      <label for="pass">Password</label>
      <input id="pass" name="pass" type="password" required autocomplete="current-password" />
      <button id="btn" type="submit">Approve</button>
      <div id="msg" class="msg"></div>
    </form>
  </div>
  <script>
    const qs = new URLSearchParams(location.search);
    const codeEl = document.getElementById('code');
    if (qs.get('code')) { codeEl.value = qs.get('code'); }
    const msg = document.getElementById('msg');
    const btn = document.getElementById('btn');
    fetch('/api/v1/auth/providers')
      .then((r) => (r.ok ? r.json() : null))
      .then((p) => { if (p && p.localSignIn === 'breakGlass') { document.getElementById('breakglass').hidden = false; } })
      .catch((e) => console.warn('The sign-in options could not be read; a refused sign-in still says why.', e));
    document.getElementById('f').addEventListener('submit', async (e) => {
      e.preventDefault();
      msg.className = 'msg'; msg.textContent = 'Signing in…'; btn.disabled = true;
      try {
        const login = await fetch('/api/v1/auth/login', {
          method: 'POST', headers: { 'content-type': 'application/json' },
          body: JSON.stringify({ username: document.getElementById('user').value, password: document.getElementById('pass').value })
        });
        if (!login.ok) {
          const problem = await login.json().catch(() => ({}));
          throw new Error(problem.detail || problem.title || ('Sign-in failed (' + login.status + ')'));
        }
        const session = await login.json();
        const approve = await fetch('/api/v1/auth/device/approve', {
          method: 'POST',
          headers: { 'content-type': 'application/json', 'authorization': 'Bearer ' + session.accessToken },
          body: JSON.stringify({ userCode: codeEl.value })
        });
        if (approve.status === 204) {
          msg.className = 'msg ok'; msg.textContent = 'Approved. You can close this window and return to your client.';
        } else {
          const body = await approve.json().catch(() => ({}));
          throw new Error(body.title || ('Approval failed (' + approve.status + ')'));
        }
      } catch (err) {
        msg.className = 'msg err'; msg.textContent = err.message || 'Something went wrong.'; btn.disabled = false;
      }
    });
  </script>
</body>
</html>
""";
}
