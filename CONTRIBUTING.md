# Contributing

## Conventions

- Code, comments, commit messages and documentation are in English. User interface text is in European Portuguese.
- The repository holds no real data: no company names, Odoo addresses, VAT numbers, email addresses or invoices. Tests use synthetic data.
- Secrets never enter the repository. Local values go in user secrets or in git-ignored `*.local.*` files.

## Build rules

- Warnings are treated as errors, and `dotnet format InvoiceDrop.slnx --verify-no-changes` must pass. CI enforces both.
- Package versions are managed centrally in `Directory.Packages.props`, and each project has a `packages.lock.json`. CI restores in locked mode. After changing a package version, run `dotnet restore InvoiceDrop.slnx` and commit the updated lock files.

## Git hooks

Enable the repository's hooks once per clone:

```sh
git config core.hooksPath .githooks
```

The hooks block a commit when a tracked file or the commit message contains a blocked term, such as a company name, a host, a VAT number or an authorship credit that does not belong in the project. The terms are kept outside the repository, one per line, in `~/.config/invoice-drop/private-terms` and `~/.config/invoice-drop/authorship-terms`. `INVOICEDROP_BLOCKED_TERMS`, a colon-separated list of files, overrides those paths. Only file names are printed, never the terms.

The pre-commit hook also runs `gitleaks` on the staged changes when it is installed.
