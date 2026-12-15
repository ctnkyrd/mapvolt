# Security

Mapvolt is in early development. Its releases are previews, and only the newest state of `main` gets fixes.

## Report a weakness

Please do not open a public issue. Use **Report a vulnerability** on the **Security** tab of this repository: only the
maintainer sees the report. Helpful is the commit, the request or the configuration that shows the problem, and what
happens.

One person maintains this project, so there is no promised answer time. You will hear when the report was read, and
you are named in the fix if you like.

## What to know before you run it

- Without `clients` in the document every layer is public. The server listens on `127.0.0.1` unless you tell it
  otherwise. Open other addresses only on a network you trust.
- Access keys restrict layers to named clients (see the README). Mapvolt ends no TLS: where the network is not
  trusted, put a proxy with TLS in front, or keys travel readable.
- Give the server a database role that can only read what it serves.
- A password in the configuration document is refused. It belongs in an environment variable or a file.
