# Security Policy

## Reporting a vulnerability

Please report suspected vulnerabilities privately to **vuln@mvct.com**.  Do not open a public issue for security reports.

You should receive an acknowledgment within a few business days.  Please include steps to reproduce, the version affected, and any relevant environment details.

## Scope notes

- This tool transfers SQL Server password **hashes** between instances.  It never handles plaintext passwords.
- `--script-only` output contains password hashes and should be treated as sensitive material.
