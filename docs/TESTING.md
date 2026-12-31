# Linux installation checks

Use a disposable systemd VM with synthetic data, one per advertised architecture. Check `uname -m` and /etc/os-release. Choose linux-arm64 for a 64-bit Raspberry Pi OS where a compatible release is offered. Do not force a different runtime onto a 32-bit host.

1. Follow [signed installation](INSTALL.md) with independently trusted keys. Confirm the expected CE version, service status and health response.
2. Configure a synthetic user and save a harmless preference. Test the local login and confirm the selected channel after restarting the service.
3. Snapshot the VM. Install the next verified compatible package through Updates. Check the version, preference, credentials, data and optional desktop helper. Review the upgrade journal locally.
4. On a separate copy test an interrupted download and a failed startup. Check the previous application remains usable and customer data has not been replaced with an older copy.
5. Revert or destroy the disposable VM. Never publish raw logs, keys, machine identifiers or configuration.

## Virtualisation Preview

Run the security tests with `dotnet test tests/LinuxMadeSane.Security.Tests -c Release`. Browser checks use `npm test` and `npm run build` in `frontend/directory`. No cloud runner is required.

For the destructive storage drill create a fresh, isolated Ubuntu VM with nested KVM, a minimum of two CPUs, 5 GiB RAM and 8 GiB free disk. Install CE virtualisation and verify its default NAT is active. Use only synthetic data. On this disposable VM build the fixture with the pinned .NET SDK from the private checkout. As root, explicitly mark this boot and launch the test.

```bash
dotnet build tests/VirtualisationFixture -c Release
touch /run/lms-disposable-virtualisation-test
dotnet tests/VirtualisationFixture/bin/Release/net10.0/VirtualisationFixture.dll --disposable "$(cat /proc/sys/kernel/random/boot_id)"
```

The drill creates a scratch guest, tests power and resource changes, attaches and detaches its adapter offline, expands the disk, writes distinct sector patterns, restores a snapshot, checks an independent copy against a later write, and removes only the two newly created definitions. Disk and firmware retention are part of the test. Dispose of the entire test host afterwards. Never run on a customer machine.
