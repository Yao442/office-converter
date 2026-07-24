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
   `.\install-service.ps1`.
3. On the server itself, open `http://localhost:5000/admin.html`.
4. Set the exact AD groups allowed to administer and use the converter.
5. Create the DNS record for the server name.
6. Register the HTTP SPN for the service identity if clients use a DNS alias:
   `setspn -S HTTP/converter.example.com DOMAIN\ServiceAccount`.
7. Upload a password-protected PFX in the admin console and restart the service.
   HTTPS listens on port 5443 and HTTP redirects to it after activation.

The default service identity is Network Service. For a domain service account,
run `.\install-service.ps1 -ServiceAccount DOMAIN\ServiceAccount`; the script
prompts securely for its password. Use a group-managed service account where
your Windows policy and service provisioning support one.

Do not expose the initial HTTP listener beyond a trusted administration network.
Certificate upload over HTTP is accepted only from a loopback connection.

## Authentication and authorization

The server uses Windows Integrated Authentication (Negotiate/Kerberos or NTLM);
it does not collect or store AD passwords. `Authentication:AdminGroups` controls
the admin console. `Authentication:UserGroups` controls conversion access; an
empty user-group list permits all authenticated domain users.

For Kerberos through a load balancer or reverse proxy, terminate Windows
authentication in a supported configuration and preserve the authenticated
identity. A generic proxy cannot simply forward a Negotiate challenge.

## Security and operations

- Every conversion runs with an isolated LibreOffice profile and macros disabled.
- Upload type, signature, file count, size, process concurrency, and execution
  time are bounded.
- Audit logs contain user, source address, outcome, request ID, and counts, but
  no document names or contents. Daily files are retained for 90 days by default.
- Administrative changes require same-origin browser requests and either HTTPS
  or a loopback connection.
- PFX passwords are not persisted. Certificates are imported into the Windows
  Current User certificate store of the service identity.
- Protect the installation directory from modification by ordinary users and
  forward audit files to your central SIEM for tamper-resistant retention.
- Use endpoint protection and OS sandboxing appropriate for a native parser that
  processes untrusted documents.

Settings written by the admin console are stored in `runtime-settings.json` and
take effect after a service restart. The health endpoint is `/api/health`.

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
