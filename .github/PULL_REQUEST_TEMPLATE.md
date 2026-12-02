## What and why

<!-- What does this change, and why? Link the issue it addresses: "Fixes #123". -->

## Component

<!-- Delete the ones that do not apply. -->

- CLI (`Awid.Cli`)
- Gateway, tunnels or API (`Awid.Gateway`, `Awid.Contracts`, `Awid.ControlPlane`)
- Dashboard or website (`dashboard/`)
- AWID Deploy (`Awid.Deploy`, `Awid.Runtime`, `deploy-vm/`)
- Billing
- Installers or release pipeline (`install.ps1`, `install.sh`, `Awid.Release`, `.github/workflows/`)
- Documentation

## How it was tested

<!-- The tests you added or changed, the commands you ran, and anything you checked by hand. -->

## Checklist

- [ ] Tests cover the change, and `dotnet test Awid.slnx` (and `npm test` for the dashboard) pass locally.
- [ ] Documentation and `CHANGELOG.md` are updated where users will notice the change.
- [ ] Database changes are migrations; any non-additive change is explained above.
- [ ] No secrets, tokens, personal data, local paths or temporary tunnel URLs are included (fixtures are obviously fake).
- [ ] I have the right to submit this work under the Apache License 2.0, and any third-party code keeps its notices.
