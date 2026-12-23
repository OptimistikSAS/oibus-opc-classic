# Security Policy

`@oibus/opc-classic` is developed and maintained by [Optimistik](https://optimistik.com) for
[OIBus](https://github.com/OptimistikSAS/OIBus).

## Supported versions

Security fixes are released in a new version of the latest major line, published on npm. They are not backported to
older versions: upgrade to the latest release to get them.

## Reporting a vulnerability

**Do not report a vulnerability through a public GitHub issue or pull request.**

Report it privately, in one of these ways:

- **GitHub private vulnerability reporting** (preferred): open the
  [new advisory form](https://github.com/OptimistikSAS/oibus-opc-classic/security/advisories/new) of this repository. Only its
  maintainers can read the report.
- **Email**: write to [oibus@optimistik.com](mailto:oibus@optimistik.com).

Include the version of the package, the OPC server and the version of Windows concerned, what an attacker can do and what
access they need first, and the steps to reproduce the issue. Remove any secret first.

Reports are handled as described in the
[security policy of OIBus](https://github.com/OptimistikSAS/OIBus/blob/main/SECURITY.md), which also covers coordinated
disclosure and credit.

A vulnerability in an OPC server, or in the OPC Core Components installed on the machine, is to be reported to its vendor:
this package does not include them.
