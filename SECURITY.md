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
- Give the server a database role that can only read what it serves, never a superuser. A published view can call
  functions, and so can a row-level security policy on a table that a view reads. That code runs with the rights of
  the server's role, so a role that can only read limits what it can do.
- A view reads its tables with the rights of its owner, unless it was created `WITH (security_invoker = true)`
  (PostgreSQL 15 and newer). Without it, a published view can show rows and columns that are closed to the server's
  role.
- Some roles can make the server run their code, so you must trust them. They are the owners of the database; of the
  schema that holds PostGIS and of PostGIS's own functions, operators and types, and of its table `spatial_ref_sys`;
  of every published table and view and of the schema that holds it; and of everything that a published view or such
  a policy uses: tables, views, functions, operators, types and casts. An owner of a type can add a cast, for
  example, that a view then runs. The owner of a schema can rename a published table and put a view of their own
  under its name. The members of these roles count too. So does any role that can make itself a member: a superuser,
  a role with ADMIN OPTION on one of them, and, on PostgreSQL 15 and older, a role with CREATEROLE. In most
  installations these are you and your colleagues. Give these rights only to people you trust. A view of theirs can
  also be slow or use much memory, and so stop more than its own layer. No other role can make the server run its
  code through the queries that the server writes itself.
- A role that may create objects in the schema that holds PostGIS can make a layer fail. It adds a function with the
  name of a PostGIS function and one more argument that has a default. PostgreSQL then cannot choose between the two
  and refuses the call. The server never runs the added function. If `spatial_ref_sys` is missing there, such a role
  can also put a view of that name in its place, and the server runs its code. So do not remove that table. A role
  that may write `spatial_ref_sys` can make layers in other systems than EPSG:3857 and EPSG:4326 be refused, which
  also stops the next start of the server, or make their data appear in the wrong place. Before PostgreSQL 15 every
  role could create objects in the schema `public`, and a database upgraded from 14 or older keeps that right. In
  psql, `\dn+ public` shows who may create objects there. To close it, run
  `REVOKE CREATE ON SCHEMA public FROM PUBLIC;` as the owner of the schema or a superuser. Check first that no
  application creates tables in `public`: it would stop working. To undo it, run
  `GRANT CREATE ON SCHEMA public TO PUBLIC;`. If PostGIS is in another schema, use that name. The server writes a
  warning about such roles to the log when it inspects a layer. Versions up to 0.1.0-alpha.3 did not write it. On a
  managed database service the warning may list the administrator role of the service. That role is trusted, and the
  warning stays.
- `mapvolt init` only sends reads, but it inspects every view that its role can read, and a view runs code of its owner
  with the rights of that role. So it refuses a superuser, a role with `REPLICATION`, and roles that can run programs or
  read or write files on the database server, also through a membership. It warns about `BYPASSRLS`,
  `pg_read_all_data` and `pg_maintain`: closed tables and rows could then end up in the draft.
- A draft makes a public layer of every table that the role can read. Read it before you serve it. `--output` makes a
  new file that only you can read. A draft on standard output gets the rights that your shell gives the file.
- A password in the configuration document is refused. It belongs in an environment variable or a file.
- The log is for the operator. It names tables, columns and roles, and an error message of PostgreSQL in it can hold a
  value of a row, also of a layer that is closed to clients. The messages of the common errors that quote a value
  (SQLSTATE classes 22, 23 and P0) are left out, but other errors can quote one too. Give the log only to people who
  may see that data, and check this before you send it to another service.
- A server with a data directory takes commands through a socket in it. Every process that runs as the user of the
  server, or as root, can use it: there is no login. This includes other containers that mount the same directory,
  even if they mount it read-only. Such a container can also change which revision is served. Do not share the directory with programs
  that you do not trust.
- Only the user of the server should be able to write to the data directory. Whoever else can write there can replace
  a revision, stop the commands from working, or keep the server from starting.
- The data directory holds every revision of the document as it was sent, and revisions are never deleted. `apply`
  refuses a document that holds the password of one of its sources, but it knows only the passwords of the
  connections it can read, and `rollback` does not refuse: it can bring back an old text with a password in it, and
  names the lines. Change a password that was ever stored. Keep backups of the directory as safe as the document.
