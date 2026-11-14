# SmtpRelay

A small Windows background service that accepts mail from legacy local clients
(QuickBooks 2017 on the same machine, printers and scanners on the same private network)
and immediately forwards each message to an external provider, using credentials from a
JSON config file.

- One self-contained single-file `win-x64` exe. No .NET runtime needed on the target machine.
- Listens on ports 25 (plain), 587 (STARTTLS) and 465 (implicit TLS).
- Forwards through plain SMTP, Microsoft 365 SMTP with OAuth2, or the Microsoft Graph API.
- **No queue.** The message is forwarded while the client is still connected. If the upstream
  refuses it, the client gets the upstream's error, and the sending device is responsible for retrying.

See [SPEC.md](SPEC.md) for the full design.

> **Security note.** By design, any username and password is accepted from clients, and
> `relay.json` holds your upstream password or secret in plain text. Access is controlled
> by `AllowedClients` (IPs and CIDR ranges) and the Windows Firewall rule that `--install`
> creates. Keep the relay on a private network and restrict who can read the install folder.

## Quick start

1. Publish (or copy) `SmtpRelay.exe` to a folder, for example `C:\SmtpRelay\`.
2. Run it once with no arguments. It writes a default `relay.json` next to the exe,
   prints the path, and exits with code 2.
3. Edit `relay.json` (see [Configuration](#configuration)). At minimum set the upstream
   details and `Rewrite.FromAddress`.
4. Check it: `SmtpRelay.exe --validate-config`
5. Send a test message: `SmtpRelay.exe --test-upstream`
6. From an **administrator** prompt:
   ```
   SmtpRelay.exe --install
   SmtpRelay.exe --regen-cert --trust
   SmtpRelay.exe --start
   ```
7. Point your clients at this machine (see [Client settings](#client-settings)).

The service starts automatically (delayed start) after a reboot, with no user logged in, and
restarts itself if it crashes.

### Building from source

```
dotnet build SmtpRelay.slnx
dotnet test  SmtpRelay.slnx
dotnet publish src/SmtpRelay -c Release -o publish
```

`publish\SmtpRelay.exe` is the single-file self-contained exe. In Visual Studio 2026 you can open
`SmtpRelay.slnx` and publish the same way.

## Command line

| Switch | Purpose |
|---|---|
| *(none)* | Run in the foreground as a console app (Ctrl+C stops). If `relay.json` is missing it is created and the exe exits with code 2. |
| `--install` | Install the service (automatic, delayed start), restart on failure, add a firewall rule for the enabled ports limited to `AllowedClients`. Admin. |
| `--uninstall` | Stop and remove the service and the firewall rule. Admin. |
| `--start` / `--stop` | Start or stop the service. Admin. |
| `--status` | Show whether the service is installed and running. |
| `--regen-cert [--hosts a,b] [--ips x,y] [--years N] [--trust]` | Create a new self-signed certificate and write it into `relay.json`. `--trust` imports it into `LocalMachine\Root` (admin). |
| `--test-upstream [--to addr] [--subject text]` | Send one test message upstream with verbose output. |
| `--validate-config` | Validate `relay.json`. Exit 0 = OK, 1 = problems (placeholders count as problems). |
| `--help` | Usage. |

### `--test-upstream`

Works whether the service is installed, running or stopped, and needs no admin rights: it opens no
listening ports and only reads `relay.json`. It uses the same sending code and rewrite rules as the
service, so a passing test means the service will work.

It prints, with timestamps and colours: the effective settings (secrets masked unless
`Logging.LogCredentials` is true), DNS results, the TCP connect time, TLS details (protocol, cipher,
certificate subject, issuer, SANs, validity, chain errors), the full SMTP conversation (AUTH
payloads masked), and for OAuth2 and Graph the token request result with the decoded `aud`, `roles` and
`exp` claims, the HTTP status, `request-id` headers and error body. The same lines go to the normal log
file, tagged `[TEST]`.

Exit codes: `0` success, `1` failure, `2` config missing or invalid.

## Configuration

`relay.json` lives **next to the exe** (not in the working directory). The service reloads it
automatically a moment after you save. If the new file has errors, the previous settings stay in
effect and the error is logged. Changing ports, addresses or enabled listeners restarts the listeners;
everything else applies immediately. (Setting `ReloadOnChange` to `false` turns reloading off.)

While `relay.json` still contains placeholder values (for example host `smtp.example.com`), the
listeners do not start and the exe says so.

| Section | What it does |
|---|---|
| `Listen` | Which listeners are on, their ports, bind addresses (`"*"` = all interfaces, or a list of IPs), `ServerName`, `MaxMessageSizeMB`, idle timeout. |
| `AllowedClients` | IPs and CIDR ranges (IPv4 and IPv6) that may connect. Others get `554` and a log line. |
| `AllowedRecipients` | Optional. Addresses or `@domain` patterns. Empty means any recipient. |
| `Certificate` | Written by `--regen-cert`. Empty means one is generated on first start. |
| `Upstream` | `Mode` (`Smtp`, `SmtpOAuth2`, `Graph`), timeout, and the settings for each mode. |
| `Rewrite` | The "anti-550" changes (below). |
| `TestAddress` | Recipient for `--test-upstream`. |
| `Logging` | Folder, retention, level, protocol logging, whether credentials appear in logs. |

### Rewrite rules (all on by default)

Providers often refuse mail whose sender doesn't match the authenticated account (the classic
"550 sender not allowed"). By default the relay:

- sets the envelope sender (MAIL FROM) and the `From:` header to `Rewrite.FromAddress`, keeping the
  original display name (for example `"HP Scanner" <relay@yourdomain.com>`)
- moves the original From to `Reply-To` unless one already exists
- removes a conflicting `Sender:` header
- adds `Date:` and `Message-ID:` when missing (old printers often omit them)
- converts bare LF line endings to CRLF

The envelope recipients (RCPT TO) are the delivery list, so Bcc works.

### Upstream modes

| Mode | Use for |
|---|---|
| `Smtp` | ISPs, Gmail app passwords, SMTP2GO, and Microsoft 365 connector relay (leave `Username` empty for no auth). `Security` is `None`, `StartTls`, `StartTlsWhenAvailable` or `SslOnConnect`. |
| `SmtpOAuth2` | Microsoft 365 through `smtp.office365.com:587` with an app registration. Supports messages up to about 35 MB. |
| `Graph` | Microsoft 365 through the Graph API. **Messages over about 4 MB are refused with `552`.** Scanned documents can easily exceed that, so prefer `SmtpOAuth2` if you scan large files. |

**Choosing the login method (`Upstream.Smtp.AuthMechanism`).** The default, `Auto`, lets the relay use the
strongest method the upstream server offers. If your server refuses plain authentication, or you want to
force a particular method, set one of:

| Value | Notes |
|---|---|
| `Auto` | Default. The best method the server advertises. |
| `Plain`, `Login` | Send the password (base64). Fine over TLS (`StartTls` or `SslOnConnect`). |
| `CramMd5`, `DigestMd5` | Challenge-response: the password itself is not sent. |
| `ScramSha1`, `ScramSha256` | Modern challenge-response. Preferred when offered. |
| `Ntlm` | Windows "Secure Password Authentication" (SPA). The username may be `DOMAIN\user`. |

If you pick a method the server does not offer, the send fails with a `535` that lists what the server does
offer (also visible in `--test-upstream` and the log). Set `Security` to `StartTls` or `SslOnConnect` first if the
server only offers methods after TLS starts.

`SecretExpires` is the date your client secret expires. The relay logs a warning daily during the last
30 days, and at every startup once it has expired.

Note for `Graph`: `SaveToSentItems` cannot be applied when sending a raw MIME message, so Graph decides
whether a Sent Items copy is kept.

## Microsoft 365 setup

New tenants have SMTP basic authentication turned off, so use `SmtpOAuth2` or `Graph`. A
**shared mailbox** (no license) works well as the sending mailbox. `Rewrite.FromAddress` should be that
mailbox (or an address it is allowed to send as).

### Both modes: app registration

1. In the Entra admin center, create an **App registration** (single tenant).
2. Copy the **Directory (tenant) ID** and **Application (client) ID** into `relay.json`.
3. Under **Certificates & secrets**, create a client secret. Copy the *value* into `ClientSecret` and
   its expiry date into `SecretExpires`.

### `SmtpOAuth2` mode

1. **API permissions** > Add > *APIs my organization uses* > **Office 365 Exchange Online** >
   *Application permissions* > **SMTP.SendAsApp**. Grant admin consent.
2. In Exchange Online PowerShell register the app and let it use the mailbox. The service principal's
   object ID comes from **Enterprise applications** (not from the App registration):
   ```powershell
   Connect-ExchangeOnline
   New-ServicePrincipal -AppId <ClientId> -ObjectId <enterprise-app-object-id>
   Add-MailboxPermission -Identity relay@yourdomain.com -User <enterprise-app-object-id> -AccessRights FullAccess
   ```
3. Make sure SMTP client submission is allowed for that mailbox:
   ```powershell
   Set-CASMailbox -Identity relay@yourdomain.com -SmtpClientAuthenticationDisabled $false
   ```
4. Set `Upstream.Mode` to `SmtpOAuth2` and fill in `Upstream.SmtpOAuth2`
   (`Mailbox` is the sending mailbox).

### `Graph` mode

1. **API permissions** > Microsoft Graph > *Application permissions* > **Mail.Send**. Grant admin consent.
2. **Limit the app to the one sending mailbox.** `Mail.Send` otherwise lets the app send as *anyone* in
   the tenant. Use RBAC for Applications in Exchange Online (recommended), or an application access
   policy:
   ```powershell
   New-ApplicationAccessPolicy -AppId <ClientId> -PolicyScopeGroupId relay-senders@yourdomain.com `
       -AccessRight RestrictAccess -Description "SmtpRelay may only send as the relay mailbox"
   Test-ApplicationAccessPolicy -Identity relay@yourdomain.com -AppId <ClientId>
   ```
   (The group is a mail-enabled security group containing only the sending mailbox. Policies can take
   up to an hour to apply.)
3. Set `Upstream.Mode` to `Graph` and fill in `Upstream.Graph`.

Run `SmtpRelay.exe --test-upstream`: it shows the token's `roles` claim, which tells you right away if
the permission or the admin consent is missing.

## Certificates (ports 587 and 465)

Ports 587 and 465 need a certificate. If `relay.json` has none, one is generated on first start. The
default is a self-signed RSA 2048 certificate that is valid for 10 years, with the machine name,
its FQDN, `localhost` and `127.0.0.1` as names.

Windows apps such as QuickBooks only accept it if it is trusted, so run this once from an
administrator prompt:

```
SmtpRelay.exe --regen-cert --trust
```

Add extra names if clients connect by another name or address:
`--hosts relay,relay.corp.local --ips 192.168.50.10`. Prefer host names and `127.0.0.1` over LAN
IPs so a DHCP change doesn't invalidate the certificate. A warning is logged 30 days before the
certificate expires. Rewriting the certificate rewrites `relay.json` as plain JSON, so hand-written
`//` comments are lost.

## Client settings

| Client | Settings |
|---|---|
| QuickBooks on the same machine | Server `127.0.0.1` (or the machine name), port **25** (no encryption needed on localhost) or **587** with TLS. Any username and password; or none. |
| Printer or scanner | Server: this machine's IP (use a static IP or DHCP reservation), port 25 or 587. Authentication optional; any username and password works. |
| Older .NET Framework apps | Use 25 or 587. They usually can't do implicit TLS on 465. |

The machine's IP addresses are written to the log at startup and every time the network changes.
Clients that connect from an address not in `AllowedClients` are refused, so add your printers'
subnet there.

## Logging

Daily files in `logs\relay-YYYYMMDD.log` next to the exe (configurable), deleted after
`Logging.RetentionDays`. Each line has the local time with UTC offset, level, session ID, client
`IP:port` and listener port. Per session the log records connect and disconnect, AUTH username, MAIL
FROM and RCPT TO, message size and subject, which rewrites were applied, and the upstream result with the
time it took. AUTH payloads and passwords are masked unless `Logging.LogCredentials` is `true`. When it is on, passwords
are written in square brackets, for example `password [ my pass ]`, so stray leading or trailing spaces are visible. The relay never
trims the passwords in `relay.json`; they are used exactly as written. Turn `LogCredentials` off again when you are done debugging.


### Seeing the full client conversation

With `Logging.LogProtocol` on (the default) and `Logging.Level` set to `Debug`, every line of the SMTP
conversation between a client and the relay is logged, `C:` for what the client sent and `S:` for the
reply. STARTTLS sessions are logged through the upgrade: you see `C: STARTTLS`, then a
`-- TLS negotiated` marker, then the decrypted conversation. This is the quickest way to see why a
printer or old application is being refused or confused.

- `AUTH` payloads show as `***` unless `Logging.LogCredentials` is `true`.
- Message content is summarised as `[message data: N line(s), M bytes not logged]` unless
  `Logging.LogMessageBodies` is `true`. (Subjects are always logged.)
- The data summary and the closing `C: .` are written when the relay has finished reading the message,
  which is after it has forwarded it. In the log they can therefore appear just after the upstream result.
- Turning `LogProtocol` off keeps the shorter per-session summary (MAIL FROM, RCPT TO, the AUTH mechanism
  and username, rewrites, upstream result).

## Troubleshooting

| Symptom | What to check |
|---|---|
| Service stops right after starting | `relay.json` is missing, invalid or still has placeholder values. Run `--validate-config`, and read the newest file in `logs\`. |
| Client gets `554 ... not allowed to relay` | The client's IP is not in `AllowedClients`. |
| Client gets `5xx` with the provider's text | The upstream refused the message. Run `--test-upstream` for the full conversation. `550` sender errors: check `Rewrite.FromAddress` is a mailbox the account may send as. |
| Client gets `535` | Wrong upstream password or token (the text says which). For OAuth2/Graph, `--test-upstream` shows the AADSTS error and the token roles. |
| Client gets `451` | Upstream unreachable, a TLS failure or a timeout. `--test-upstream` shows where it fails (DNS, TCP, TLS, auth). |
| Client gets `552` | Graph mode and the message is over about 4 MB. Use `SmtpOAuth2`. |
| Certificate errors from Windows apps | Run `--regen-cert --trust` as admin, and make sure the client uses a name listed in the certificate. |
| A listener is missing at startup | The log says why: port already in use, or no certificate for a TLS listener. |
| Clients can't reach it from another machine | Check `--status` shows the firewall rule, and that the client's subnet is in `AllowedClients` (the rule uses that list). |
| Nothing arrives, but the client reported success | Check the upstream mailbox's spam/junk folder, and the `Rewrite.FromAddress` domain's SPF/DKIM. |

## Not included (by design)

No queueing or retrying on disk, no multiple upstreams or routing rules, no DKIM signing, no web or
GUI admin interface, and no config encryption.
