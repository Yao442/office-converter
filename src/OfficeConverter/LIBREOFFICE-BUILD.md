# Custom LibreOffice runtime

The bundled conversion engine is built from the official LibreOffice
`libreoffice-26.2.4.2` tag at commit
`0229ac93fcf0d7cbc6376066c6f35021cef002dc`.

It is an English-only, release-mode Windows build configured for unattended
conversion. Java, scripting, database connectivity, online update, report
builder, SDK, help, galleries, templates, Skia, PDF import, and remote-control
features are disabled. Network document access, cryptographic document support,
the spreadsheet solver, bundled fonts, and barcode generation are also omitted;
the server uses the fonts installed in Windows. See `autogen.input` in the
corresponding source tree for the exact reproducible configuration.

The full corresponding source remains available from the official repository:
https://git.libreoffice.org/core/+/0229ac93fcf0d7cbc6376066c6f35021cef002dc
