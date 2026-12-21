# Security policy

This is a lab reference project, not a production service. It has no supported releases.

## Reporting a security issue

Open a private security advisory on the GitHub repository. Please do not open a public issue for it.
Include what you found, where, and how to reproduce it. This is a one-person project, so replies are best effort.

## What this repo must never contain

Secrets, keys, tokens, AWS account IDs, real personal data and cluster or network identifiers. All data in
this repo is synthetic. Gitleaks scans every pull request, with an extra rule for AWS account IDs.

## How the repo is protected

- Every GitHub Action is pinned to a full commit SHA; Dependabot proposes updates after a 7-day cooldown.
- Workflows run with a read-only token. `actionlint` and `zizmor` check the workflow files.
- Settings and branch rules are listed in the platform project notes and applied with the GitHub CLI.
