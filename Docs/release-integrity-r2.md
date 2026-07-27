# FASE 5A.1-R2 Backend Release Integrity

Release `phase-5a1-20260727` and tag `phase-5a1-complete` remain immutable. The
historical bundle is internally consistent but its migration and NuGet lock hashes
were produced from CRLF checkout bytes. It is superseded for staging/production and
must not be used as production migration-ledger provenance.

The replacement release is `phase-5a1-r2-20260727` with tag
`phase-5a1-r2-complete`. Backend migration SQL content and dependency versions are
unchanged.

Repository `.gitattributes` pins SQL, JSON, C# source, project files, scripts, and
documentation to LF. Binary assets are excluded. Release tooling reads exact Git
blobs from an explicit backend commit/tag and materializes these files into an
isolated release staging root:

- `packages.lock.json` for the API;
- every tool/test `packages.lock.json`, each identified by full relative path;
- all tracked `Docs/sql/*.sql` migrations and rollback files.

The generated migration inventory records Git-blob SHA-256, artifact-copy SHA-256,
size, backend commit, backend tag, and equality. A mismatch fails closed. It does
not read migration bytes from the development working tree.

The permanent acceptance runner accepts explicit expected frontend/backend branch
names for pre-merge verification. It continues to require exact commits, QA database
allowlisting, mutation guards, full browser/public/custom-CSS/media smoke, fixture
cleanup, locked restore, vulnerability checks, and production-safe QA flags.

Artifact bit-for-bit reproducibility remains `unknown` until two independent clean
builds match. This does not weaken mandatory exact source, lock, migration, artifact
checksum, or approval-chain verification.
