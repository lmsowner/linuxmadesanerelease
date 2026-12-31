# Reporting a security problem

Use [GitHub private vulnerability reporting](https://github.com/lmsowner/linuxmadesanerelease/security/advisories/new). If unavailable, use the [private LMS contact form](https://www.linuxmadesane.com/contact) to request a secure exchange with the maintainer. Send only a short summary in the form. Never post a suspected vulnerability in an issue, discussion or Preview feedback.

Include the affected CE version and platform, expected and actual behaviour, impact and a minimal reproduction using synthetic data. Exclude credentials, personal data, server addresses, tokens and unredacted logs. Please coordinate disclosure with the maintainer while the report is investigated.

The current Stable release is the primary security target. Urgent fixes can ship directly from Stable. Install the replacement Stable release once verified. Older releases and experimental Previews have no guaranteed patch window. Report Preview problems privately too. A Preview may be withdrawn or superseded.

[Verify the signed manifest and package](docs/RELEASES.md) with a separately trusted key for the selected channel. On failure keep the running version and report unexpected changes privately. Never skip verification to complete an upgrade. See the [security model](docs/SECURITY.md) for host configuration.
