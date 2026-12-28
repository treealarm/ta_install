# ta-install — installation manifest v1 (plan 47a)

Shared library and CLI for describing, reserving and materializing product installations.
`TaVmsHost` references the same library; the Linux scripts and dev scripts call the CLI.

```
ta-install validate <manifest.json>
ta-install plan <manifest.json> [--registry <dir>] [--host <name>] [--import-legacy] [--check-host-ports]
ta-install apply <manifest.json> --root <dir> [--registry <dir>] [--provision] [--no-check-host-ports]
ta-install recover --root <dir> [--registry <dir>]
ta-install import-legacy <home> <data> --installation-id <id> [--role standalone|core|node]
ta-install reserve-instance-ports --ports-file <ports.json> --owner <owner> --apps a,b
ta-install status [--registry <dir>]
```

The default host registry is `%ProgramData%\TreeAlarm\Registry` on Windows and
`/var/lib/treealarm/registry` on Linux; `TAVMS_REGISTRY_DIR` overrides it for tests and
development. The manifest and generated configuration are strict JSON/KEY=VALUE; secrets live in
owner-only files under the installation root and are never printed by `plan` or `apply`.

`apply --provision` expects administrative connection settings in the caller's environment:
`TAVMS_PROVISION_POSTGRES_HOST/PORT/USER/PASSWORD` and
`TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL` (http://user:password@host:port). These are never written
to per-service env files.
