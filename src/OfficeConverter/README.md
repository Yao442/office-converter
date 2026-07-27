# Office Converter Server

Office Converter is a self-contained Windows server for converting legacy
Microsoft Office documents to modern OOXML formats. The release includes a
purpose-built, English-only LibreOffice runtime and the .NET runtime; neither
LibreOffice nor .NET needs to be installed on the server.

Supported conversions are `.doc` to `.docx`, `.dot` to `.dotx`, `.xls` to
`.xlsx`, `.xlt` to `.xltx`, `.ppt` to `.pptx`, `.pot` to `.potx`, `.pps` to
`.ppsx`, and `.rtf` to `.docx`.

## Install

1. Extract the ZIP to a permanent local directory.
2. From an elevated PowerShell prompt in that directory, run
   `.\install-prerequisites.ps1`.
3. Reboot if the script reports that Windows requires it.
4. Import the TLS certificate into Local Computer/Personal and copy its thumbprint.
5. Run `.\install-iis.ps1 -CertificateThumbprint <thumbprint>`. If the site uses
   a DNS host header, also pass `-HostName converter.example.com`.
6. Open `/admin.html` using a DNS name covered by the certificate.
7. Set the exact AD groups allowed to administer the converter.
8. Create the DNS record for the server name.

The prerequisite script installs the IIS role, Windows Authentication, IIS
Manager, and the Microsoft .NET 8 Hosting Bundle. The IIS installer then creates
an always-running, no-managed-code application pool, grants its identity access
to application data, and configures the site to start automatically after a
reboot. IIS owns port 443 and manages the TLS certificate. The installer removes
plaintext HTTP bindings so uploaded documents cannot cross the network without TLS.
It also installs `OfficeConverterWorker` as a separate LocalService process with a
service SID. The IIS application and worker share only the locked-down `work`
directory and an ACL-protected local named pipe. Converted bytes are streamed back
into the app-only `data/results` directory, so the web process never opens a path
provided by the lower-privilege worker. The worker cannot read the `data` directory
containing administrator credentials, LDAP secrets, runtime settings, or audits.

## Authentication and authorization

The converter page is public and does not require authentication. Conversion jobs
are isolated by an HTTP-only browser session cookie. Windows Integrated
Authentication (Negotiate/Kerberos or NTLM) protects the administrator console;
the application does not collect or store AD passwords.
`Authentication:AdminGroups` controls administrator access.

The admin center always requires authentication and loads its protected features
only after one authentication-gate request succeeds.

Admin logout clears any break-glass session and suppresses automatic Windows
re-authentication with an HTTP-only sign-out cookie. The administrator must choose
**Sign in with Windows** before the browser will negotiate Windows credentials again.

For Kerberos through a load balancer or reverse proxy, terminate Windows
authentication in a supported configuration and preserve the authenticated
identity. A generic proxy cannot simply forward a Negotiate challenge.

## Security and operations

- Every conversion runs in a separate low-privilege Windows worker service, with an
  isolated LibreOffice profile and macros disabled.
- Upload type, signature, file count, size, process concurrency, and execution
  time are bounded. A batch is limited to 200 MB, four uploads may be admitted
  concurrently, and each user may own one active conversion job.
- Conversion requests enter a bounded in-memory queue and run on background
  workers. Documents use temporary local files only; completed results expire
  after 30 minutes, the default queue holds 20 jobs, and queued jobs do not
  survive a service restart.
- Audit logs contain user, source address, outcome, request ID, and counts, but
  no document names or contents. Daily files are retained for 90 days by default.
- Administrative changes require same-origin browser requests and either HTTPS
  or a loopback connection.
- TLS certificates and bindings are managed in IIS and the Local Computer
  certificate store.
- Protect the installation directory from modification by ordinary users and
  forward audit files to your central SIEM for tamper-resistant retention.
- The installer grants the IIS application-pool identity write access to the
  `data` directory because it contains configuration and audit data. The conversion
  worker is deliberately excluded from that ACL.
- Use endpoint protection and OS sandboxing appropriate for a native parser that
  processes untrusted documents.

Settings written by the admin console are stored in `data/runtime-settings.json`.
The health endpoint is `/api/health`.

## Build and package

Build LibreOffice using the pinned source and configuration described in
`LIBREOFFICE-BUILD.md`, then run:

```powershell
.\pack.ps1 -LibreOfficeRoot E:\lo-core\instdir
```

The script publishes a single-file, self-contained Windows x64 server, bundles
the custom LibreOffice runtime, and creates a ZIP plus SHA-256 checksum under
`artifacts`.

## License

Office Converter's original code is MIT licensed. The bundled LibreOffice
runtime and its dependencies retain their respective licenses. See
`THIRD-PARTY-NOTICES.md`, `LIBREOFFICE-BUILD.md`, and the license files inside
the `libreoffice` directory.
