# SmtpRelay: Specification

A small Windows background service that accepts mail from legacy local clients
(QuickBooks 2017 on the same machine, printers/scanners on the same private VLAN)
and immediately forwards each message to an external provider using credentials
from a JSON config file.

This document is the build brief. Decisions marked **(decided)** were made
deliberately by the owner and should not be revisited or argued during the build.

---

## 1. Platform and tooling

- **.NET 10 (LTS), C#**, Worker Service template, hosted with `UseWindowsService()`.
- Published as **one self-contained single-file 64-bit exe** (`win-x64`), so the
  target machine needs no .NET runtime installed.
- Developed in **Visual Studio 2026** (debugging, publish profiles), with Claude Code
  in the same folder for editing, building and tests.
- NuGet packages:
  - `SmtpServer` (cosullivan) to receive mail
  - `MailKit` / `MimeKit` to send upstream and parse messages
  - `Microsoft.Identity.Client` (MSAL) for OAuth2 tokens
  - Graph calls over plain `HttpClient`; the Graph SDK isn't needed.
- Logging: plain text files (a small custom logger or Serilog's file sink).

## 2. Listeners

| Port (default) | Security | Notes |
|---|---|---|
| 25  | None (plaintext) | AUTH offered without TLS. AUTH optional. |
| 587 | STARTTLS | STARTTLS offered. AUTH allowed before or after TLS. AUTH optional. |
| 465 | Implicit TLS | TLS starts on connect. AUTH optional. |

- Each listener can be enabled or disabled and has a configurable port.
- **Listen addresses default to `*` (all interfaces)** so a DHCP address change
  doesn't break the service. A list of specific IPs is also accepted.
- Log the machine's current IP addresses at startup and on every network change
  (`NetworkChange.NetworkAddressChanged`). Purely informational; nothing is rebound.
- Note: older .NET Framework apps (which QuickBooks 2017 may use) can't do implicit
  TLS on 465. They should use 25 (fine for localhost) or 587.

## 3. Client authentication **(decided)**

- **Any username and password combination is accepted** (`IUserAuthenticator` always
  returns `true`). This is required for legacy hardware.
- `AllowUnsecureAuthentication(true)` on port 25 so AUTH is offered without TLS.
- Clients that don't authenticate at all are also accepted (`AuthenticationRequired(false)`).
- Supported mechanisms: PLAIN and LOGIN (whatever `SmtpServer` supports). Log the
  mechanism used and the username per session.

## 4. Access control

Because client authentication is open, access is controlled by:

- **`AllowedClients`**: list of IPs and CIDR ranges (IPv4 and IPv6, e.g. `127.0.0.1`,
  `::1`, `192.168.50.0/24`). Connections from other addresses are rejected at the start
  of the session (or at MAIL FROM at the latest) with `554` and a log entry.
- Optional **`AllowedRecipients`**: list of addresses or `@domain` patterns. An empty list
  means any recipient is allowed.
- The installer (`--install`) also creates a Windows Firewall inbound rule for the
  enabled ports, limited to the `AllowedClients` ranges (and removes it on `--uninstall`).

## 5. Forwarding behaviour

- **Immediate, synchronous forwarding. No queue.**
  - The message is forwarded to the upstream provider while the client connection is
    still open, at the end of DATA.
  - If the upstream accepts it, the client gets `250 OK`.
  - If the upstream rejects it or fails, the client gets a matching `4xx` or `5xx`
    reply containing the upstream's error text. Connection, timeout and TLS failures
    are returned as `451`.
  - Nothing is stored on disk; the sending client is responsible for retrying.
- The upstream timeout defaults to 30 s (configurable) so a hung provider turns into a
  clean error before the client gives up.
- Envelope recipients (RCPT TO) are used as the delivery list, not the To/Cc headers,
  so Bcc works.

### 5.1 Anti-550 changes (all on by default, all configurable)

- **Rewrite the envelope sender** (MAIL FROM) to `Rewrite.FromAddress`.
- **Rewrite the `From:` header** to `Rewrite.FromAddress` (optional display name;
  default keeps the original display name, e.g. `"HP Scanner" <relay@client.com>`).
- **Move the original From to `Reply-To`** unless the message already has a Reply-To
  (configurable).
- Remove any `Sender:` header that conflicts with the new From.
- **Add a `Date:` header if missing** (old printers often leave it out).
- **Add a `Message-ID:` header if missing**, using the FromAddress domain.
- Normalize bare LF line endings to CRLF before forwarding.
- In Graph mode, the sending mailbox is always `Upstream.Graph.Mailbox`; FromAddress
  should match it or be an address it is allowed to send as.

## 6. Upstream modes

`Upstream.Mode` is one of:

| Mode | Use for | Mechanism |
|---|---|---|
| `Smtp` | ISPs, Gmail app passwords, SMTP2GO, and M365 connector relay (no auth) | MailKit SMTP with user and password, or no auth if the username is empty |
| `SmtpOAuth2` | Microsoft 365 via `smtp.office365.com:587` | MSAL client-credentials token, MailKit `SaslMechanismOAuth2` |
| `Graph` | Microsoft 365 via the Graph API | `POST https://graph.microsoft.com/v1.0/users/{mailbox}/sendMail` with the raw MIME (base64, `Content-Type: text/plain`) |

- `Security` for Smtp: `None`, `StartTls`, `StartTlsWhenAvailable`, `SslOnConnect`
  (mapped to MailKit `SecureSocketOptions`). Option to skip upstream certificate
  validation (default off).
- OAuth2 and Graph:
  - Token scopes: `https://outlook.office365.com/.default` (SMTP) and
    `https://graph.microsoft.com/.default` (Graph).
  - Tokens are cached in memory and renewed before they expire.
  - Config includes `SecretExpires`. A warning is logged daily during the last 30 days,
    and at every startup once it has expired.
- **Graph size limit:** Graph `sendMail` with MIME has a request size limit of about
  4 MB. That's a real risk for scan-to-email. When Graph mode gets a larger message,
  return `552` with a clear log entry, and document that `SmtpOAuth2` mode allows
  larger messages (about 35 MB).
- M365 setup notes, for the README (no code needed):
  - New tenants have SMTP basic auth off by default, so use `SmtpOAuth2` or `Graph`.
  - App registration in Entra ID with a client secret.
  - For SmtpOAuth2:
    - add the `SMTP.SendAsApp` application permission
    - register the app with `New-ServicePrincipal` in Exchange Online
    - grant it `Add-MailboxPermission`
  - For Graph:
    - add the `Mail.Send` application permission
    - limit it to the one sending mailbox (RBAC for Applications or an application
      access policy)
  - A **shared mailbox** (no license) works well as the sending mailbox.

## 7. Configuration file **(decided: plaintext, including passwords and secrets)**

- File name: `relay.json`, located **next to the exe** (`AppContext.BaseDirectory`), not the
  working directory, because a service starts in `System32`.
- **Reloaded automatically on change** (file watcher, short debounce). Changes to ports
  or listeners restart the listeners. If the file has errors, keep the previous config
  and log the error.
- **If `relay.json` is missing when the exe starts, write a default file** with
  placeholder values and comments-by-example:
  - Run interactively: print the full path, tell the user to edit it, exit code 2.
  - Running as a service: write the file, log an error, stop the service.
  - Listeners don't start while the config still has its placeholder values
    (e.g. host `smtp.example.com`). The exe reports that clearly.
- Every default mentioned in this spec is a config setting.

### 7.1 Default `relay.json` (what gets generated)

```json
{
  "Listen": {
    "Addresses": ["*"],
    "Plain":       { "Enabled": true, "Port": 25 },
    "StartTls":    { "Enabled": true, "Port": 587 },
    "ImplicitTls": { "Enabled": true, "Port": 465 },
    "ServerName": "smtprelay.local",
    "MaxMessageSizeMB": 35,
    "ClientIdleTimeoutSeconds": 120
  },

  "AllowedClients": ["127.0.0.1", "::1", "192.168.1.0/24"],
  "AllowedRecipients": [],

  "Certificate": {
    "PfxBase64": "",
    "PfxPassword": "",
    "Thumbprint": "",
    "Expires": "",
    "Hosts": [],
    "Ips": []
  },

  "Upstream": {
    "Mode": "Smtp",
    "TimeoutSeconds": 30,
    "Smtp": {
      "Host": "smtp.example.com",
      "Port": 587,
      "Security": "StartTls",
      "Username": "relay@example.com",
      "Password": "CHANGE_ME",
      "SkipCertificateValidation": false
    },
    "SmtpOAuth2": {
      "Host": "smtp.office365.com",
      "Port": 587,
      "TenantId": "00000000-0000-0000-0000-000000000000",
      "ClientId": "00000000-0000-0000-0000-000000000000",
      "ClientSecret": "CHANGE_ME",
      "SecretExpires": "2028-01-01",
      "Mailbox": "relay@example.com"
    },
    "Graph": {
      "TenantId": "00000000-0000-0000-0000-000000000000",
      "ClientId": "00000000-0000-0000-0000-000000000000",
      "ClientSecret": "CHANGE_ME",
      "SecretExpires": "2028-01-01",
      "Mailbox": "relay@example.com",
      "SaveToSentItems": false
    }
  },

  "Rewrite": {
    "FromAddress": "relay@example.com",
    "FromDisplayName": "",
    "KeepOriginalDisplayName": true,
    "RewriteEnvelopeSender": true,
    "RewriteFromHeader": true,
    "OriginalFromToReplyTo": true,
    "PreserveExistingReplyTo": true,
    "RemoveSenderHeader": true,
    "AddMissingDate": true,
    "AddMissingMessageId": true,
    "NormalizeLineEndings": true
  },

  "TestAddress": "you@example.com",

  "Logging": {
    "Path": "logs",
    "RetentionDays": 30,
    "Level": "Debug",
    "LogProtocol": true,
    "LogCredentials": false,
    "LogMessageHeaders": true,
    "LogMessageBodies": false
  },

  "ReloadOnChange": true
}
```

- `Certificate`: empty means a certificate is generated on first start (see section 9).
- `TestAddress`: the recipient used by `--test-upstream` (see section 8).
- `Logging.Path`: relative paths are resolved from the exe's folder.

## 8. Command line

Same exe, used as an admin tool from a console:

| Switch | Purpose |
|---|---|
| *(no args, console)* | Run in the foreground as a console app (for debugging). Ctrl+C stops it. |
| `--install` | Install as a Windows service (auto start, delayed), set recovery to restart on failure, create the firewall rule. Requires admin. |
| `--uninstall` | Stop and remove the service and the firewall rule. |
| `--start` / `--stop` / `--status` | Convenience wrappers around the service controller. |
| `--regen-cert [--hosts a,b] [--ips x,y] [--years N] [--trust]` | Generate a new self-signed cert and write it into `relay.json` (section 9). |
| `--test-upstream [--to addr] [--subject text]` | Send a test message upstream with verbose console output (section 8.1). |
| `--validate-config` | Load and validate `relay.json`, print problems, exit code 0 or 1. |
| `--help` | Usage. |

### 8.1 `--test-upstream`

- **Works whether the service is installed, running or stopped.**
  - It opens **no listener ports**, so it can't conflict with a running service.
  - It only reads `relay.json` (read-only, shared access).
  - It doesn't need admin rights.
- Sends one test message to `TestAddress`. `--to` overrides it.
- Uses the same upstream code path and rewrite rules as the service, so a passing test
  means the service will work.
- **Verbose terminal output**, timestamped and colour-coded. At minimum:
  - config file path, mode, and the effective upstream settings (secrets masked
    unless `LogCredentials` is true)
  - DNS resolution of the upstream host (all addresses)
  - TCP connect target and the time it took
  - TLS details: protocol version, cipher suite, server certificate subject, issuer,
    SAN, validity dates, chain validation result and errors
  - full SMTP conversation via MailKit `ProtocolLogger` to the console, with AUTH
    lines masked unless `LogCredentials` is true
  - for OAuth2 and Graph:
    - MSAL token request: tenant, client ID, scope, success or failure, AADSTS error
      code and description
    - decoded token claims: `aud`, `roles`, `exp` (helps diagnose permission problems)
  - for Graph: HTTP method, URL, status code, response headers (`request-id`,
    `client-request-id`) and the error body
  - final result: success, or the error with the full exception chain and stack trace
- The test message body includes: machine name, exe version, mode, upstream host, a UTC
  timestamp and a unique test ID, so it's easy to find in the mailbox.
- Exit codes: `0` success, `1` failure, `2` config missing or invalid.
- The test is also written to the normal log file, marked `[TEST]`.
- The test message subject should say "Test [4 digit number] from SmtpRelay" body should say "Hello, this is a test from SMTPRelay sent at [TIME]"

## 9. Certificates (for ports 587 and 465)

- **`--regen-cert`**:
  - creates a self-signed RSA 2048 (or ECDSA P-256) certificate
  - SANs: `--hosts`, defaulting to the machine name and its FQDN, `localhost` and
    `127.0.0.1`, plus anything in `--ips`
  - validity: `--years`, default 10
  - writes `PfxBase64`, `PfxPassword` (random), `Thumbprint`, `Expires`, `Hosts` and
    `Ips` into `relay.json`, preserving the rest of the file
  - prints the thumbprint and expiry
  - `--trust`: imports the public cert into `LocalMachine\Root` (requires admin) so
    Windows apps such as QuickBooks accept it
  - the running service picks up the new cert through config reload
- If the service starts with an empty `Certificate` section, it generates one with the
  default names (as if `--regen-cert` ran without `--trust`), saves it to the JSON and
  logs a note recommending `--regen-cert --trust`.
- A warning is logged 30 days before the certificate expires.
- Prefer hostnames and `127.0.0.1` in the SANs over LAN IPs, so DHCP changes don't make
  the cert invalid. A static IP or DHCP reservation for the relay machine is
  recommended anyway (printers point at an IP).

## 10. Logging

- Daily text files: `logs\relay-YYYYMMDD.log`, older files deleted after `RetentionDays`.
- One line per event: timestamp (local and UTC offset), level, session ID, client
  IP:port, listener port, message.
- Per session, log:
  - connect and disconnect
  - TLS negotiation (protocol and cipher)
  - AUTH mechanism and username (password only if `LogCredentials` is true)
  - MAIL FROM and RCPT TO
  - message size and Subject
  - which rewrites were applied
  - upstream result: response code and text, time taken
- With `LogProtocol` on, log the full SMTP conversation on both sides (client↔relay and
  relay↔upstream). **AUTH payloads are masked unless `LogCredentials` is true (decided:
  config option, default false).**
- Errors: full exception type, message, inner exceptions and stack trace.
- Startup: version, config path, listeners and bound addresses, mode, cert thumbprint
  and expiry, secret expiry.
- Also write startup failures and fatal errors to the Windows Event Log (Application,
  source `SmtpRelay`), for when the log folder itself is the problem.

## 11. Suggested project layout

```
SmtpRelay/
  SPEC.md
  README.md                     setup, M365 steps, troubleshooting
  SmtpRelay.sln
  src/SmtpRelay/
    Program.cs                  command-line routing, host setup
    Config/                     RelayConfig classes, loader, validator, default writer, reload watcher
    Listener/                   SmtpServer setup, AcceptAllAuthenticator, ClientIpFilter, RecipientFilter
    Forwarding/                 ForwardingMessageStore, MessageRewriter
    Upstream/                   IUpstreamSender, SmtpSender, SmtpOAuth2Sender, GraphSender, TokenProvider
    Certificates/               CertificateGenerator, store import
    Cli/                        Install/uninstall, firewall rule, TestUpstream (verbose console)
    Logging/                    file logger, protocol logger with masking
  tests/SmtpRelay.Tests/        unit tests (rewriter, CIDR matching, config defaults, masking)
```

## 12. Acceptance checks

1. Run the exe with no `relay.json`: the default file is created, the path is printed, exit code 2.
2. `--validate-config` flags placeholder values.
3. With a real `Smtp` upstream configured, `--test-upstream` delivers to `TestAddress`
   with the verbose output described above. Run it with the service stopped and again
   with it running.
4. `--install` and then `--start`: the service runs after a reboot with no user logged in.
5. From localhost on port 25 with no auth, the message is delivered and the From is
   rewritten, with the original From in Reply-To.
6. From localhost on port 25 with a made-up username and password, the message is delivered.
7. Port 587 with STARTTLS from a Windows client after `--regen-cert --trust`: no
   certificate errors.
8. Port 465 with implicit TLS from a modern client: the message is delivered.
9. A client IP outside `AllowedClients` is rejected and logged.
10. Upstream password wrong: the client gets a 5xx reply with the upstream's text, and
    the log has the full detail.
11. Upstream unreachable: the client gets a 451 within about 30 s.
12. Edit `relay.json` while the service runs: the change takes effect without a restart.
13. Message missing Date and Message-ID (a typical printer): both are added.
14. Graph mode with a message over 4 MB: 552 and a clear log entry.
15. `LogCredentials` false: no AUTH payloads in logs or test output. True: they appear.

## 13. Out of scope (for now)

- Queueing or retrying on disk
- Multiple upstreams or routing rules
- DKIM signing
- A web or GUI admin interface
- Encrypting the config: Ask about this
