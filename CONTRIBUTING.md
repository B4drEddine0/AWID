# Contributing to AWID

Thank you for your interest in AWID. The project is owned and maintained by Badr Eddine Massaalkhayr
([@B4drEddine0](https://github.com/B4drEddine0)). Everyone taking part follows the [Code of Conduct](CODE_OF_CONDUCT.md).

* **Bugs and ideas:** open an issue with the matching template. Search the existing issues first.
* **Security problems:** never in a public issue; see [SECURITY.md](SECURITY.md).
* **Larger changes** (new features, protocol, database schema, deployment, billing): open an issue to agree on the
  approach before writing code. A pull request that arrives without that discussion may be declined.

## Development setup

Prerequisites (also listed in [README.md](README.md#prerequisites)):

* .NET SDK 10.0.302 or later
* Node.js 24 or later, for the dashboard
* PostgreSQL (the tests and `docker-compose.dev.yml` use 18), or Docker to run it (`docker compose -f docker-compose.dev.yml up -d`), for accounts,
  the dashboard and the database tests
* Docker, for the deployment and container tests

[README.md](README.md) explains how to run the gateway, the CLI and the dashboard locally, with or without a database.
[docs/development.md](docs/development.md) has the full build, test and troubleshooting guide, and
[docs/configuration.md](docs/configuration.md) the configuration reference.
[docs/architecture.md](docs/architecture.md) and [docs/deploy-architecture.md](docs/deploy-architecture.md) describe the
design and the threat model; read the relevant part before changing security-sensitive code.

**Secrets never go into the repository.** Use `dotnet user-secrets` for the gateway's local settings and the ignored
`.env` files for Compose. That includes test and sandbox credentials. Test fixtures must be obviously fake (for
example `FAKE_TEST_VALUE`), never a copy of a real value.

## Tests

```powershell
dotnet build Awid.slnx
dotnet test Awid.slnx                         # PostgreSQL tests are skipped (reported as skipped)
$env:AWID_TEST_POSTGRES = "Host=127.0.0.1;Port=5432;Username=postgres;Password=..."
dotnet test Awid.slnx                         # everything; each test uses a throwaway database
cd dashboard; npm ci; npm test; npm run build
```

Continuous integration (`.github/workflows/ci.yml`) runs on every pull request to `main`:

* .NET build and tests on Linux with PostgreSQL 18, so the database tests run too;
* .NET build and tests on Windows;
* dashboard tests, production build and `npm audit`;
* Docker images and the Compose stack, with a smoke test of the gateway container.

All of them must pass before a pull request is merged.

Changing a runbook in `docs/` or a host file in `deploy/` or `deploy-vm/`? Check that the Claude skill in
`.claude/skills/awid-infrastructure-setup/` still agrees with it (its reference files name the runbooks they follow), and run its tests:
`bash .claude/skills/awid-infrastructure-setup/tests/run-tests.sh` (no Azure needed).

## Pull requests

1. Fork the repository, or create a branch if you have access, from an up-to-date `main`.
2. Keep each pull request to one topic. Do not mix refactoring, formatting or dependency updates into a feature or a fix.
3. Add or update tests for every behaviour change. A bug fix comes with a test that fails without it.
4. Update the documentation the change affects: `README.md`, `docs/`, the website's documentation in `dashboard/src`,
   and `CHANGELOG.md` for changes users will notice.
5. Database changes are EF Core migrations, additive where possible; say in the pull request if one is not.
6. Fill in the pull request template, including how you tested the change.

Commit messages follow the style already in the history: a type and an optional scope, then a short summary in the
imperative, for example `fix(cli): keep the stored token when the gateway is unreachable`. Common types are `feat`,
`fix`, `test`, `docs`, `ci` and `chore`.

The maintainer reviews every pull request and may ask for changes. Merging is at the maintainer's discretion.

## Releases

Releases are made by the maintainer only. The CLI, the gateway image and the Deploy package have separate versions;
the CLI release procedure is in [README.md](README.md#releasing-a-new-cli-version). Contributors do not create tags.

## License

AWID is licensed under the [Apache License 2.0](LICENSE). As section 5 of that license says, unless you state
otherwise, any contribution you intentionally submit for inclusion is licensed under the same terms, without any
additional conditions. Only submit work you have the right to contribute, and keep the license and copyright notices
of any third-party code you add, recording it in [NOTICE](NOTICE).
