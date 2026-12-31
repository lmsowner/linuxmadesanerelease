# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.
import importlib.util
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("service_env", Path(__file__).resolve().parents[1] / "scripts/merge-ce-service-env.py")
env = importlib.util.module_from_spec(spec)
spec.loader.exec_module(env)


class ManagedSettingsTests(unittest.TestCase):
    def test_duplicate_aliases_cannot_override_the_authoritative_setting(self):
        managed = "ApplicationUpdates__AllowManagedInstallation"
        current = (f"{managed}=false\n{managed}=true\n  {managed.lower()} =true\n"
                   f"DOTNET_{managed}=true\nASPNETCORE_{managed}=true\nCustom=one=two\n")
        actual = env.merge(current, [managed + "=false"])
        self.assertEqual(f"{managed}=false\nCustom=one=two\n", actual)
        self.assertEqual(actual, env.merge(actual, [managed + "=false"]))

    def test_update_preferences_survive_defaults(self):
        old = "ApplicationUpdates__Enabled=false\nApplicationUpdates__InstallAutomatically=false\nApplicationUpdates__CheckIntervalMinutes=810\n"
        defaults = ["ApplicationUpdates__Enabled=true", "ApplicationUpdates__InstallAutomatically=true",
                    "ApplicationUpdates__CheckIntervalMinutes=360"]
        self.assertEqual(old, env.merge(old, defaults))
        self.assertEqual("ApplicationUpdates__Enabled=false\n", env.merge(
            "ApplicationUpdates__Enabled=true\n", ["ApplicationUpdates__Enabled=false"], restricted=True))

    def test_https_uses_last_listener_and_preserves_explicit_settings(self):
        current = ("ASPNETCORE_URLS=http://localhost:5000\nASPNETCORE_URLS=https://localhost:5443\n"
                   "Server__EnableHttpsRedirection=false\n# keep\nApp__Key=a=b\n")
        actual = env.merge(current, ["ASPNETCORE_URLS=http://0.0.0.0:5080"])
        self.assertEqual(1, actual.count("ASPNETCORE_URLS="))
        self.assertIn("ASPNETCORE_URLS=https://localhost:5443\n", actual)
        self.assertIn("ASPNETCORE_HTTPS_PORT=5443\n", actual)
        self.assertIn("Server__EnableHttpsRedirection=false\n# keep\nApp__Key=a=b\n", actual)

    def test_multiline_and_invalid_legacy_entries_block_restricted_migration(self):
        for value in ("Name=value\\\nAnother=x", 'Name="abc\nAnother=x"', "Invalid key=value", "Custom=bad\x00"):
            with self.subTest(value=value):
                with self.assertRaises(ValueError):
                    env.merge(value, [], restricted=True)

    def test_line_injection_via_installer_values_is_rejected(self):
        with self.assertRaises(ValueError):
            env.merge("", ["Custom=test\nLocalHostBootstrap__Enabled=true"])

    def test_validation_failure_preserves_file_and_does_not_disclose_values(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root) / "service.env"
            old = 'Sample="synthetic-sensitive\nKey=other\n'
            path.write_text(old)
            run = subprocess.run([sys.executable, "-I", env.__file__, "--restricted", str(path),
                                  "LocalHostBootstrap__Enabled=false"], capture_output=True)
            self.assertNotEqual(0, run.returncode)
            self.assertNotIn(b"synthetic-sensitive", run.stdout + run.stderr)
            self.assertEqual(old, path.read_text())

    def test_installer_uses_last_database_setting_before_rewriting_duplicates(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root) / "service.env"
            path.write_text("ConnectionStrings__LinuxMadeSane=Data Source=/first\n"
                            " connectionstrings__linuxmadesane =Data Source=/last\n")
            common = Path(env.__file__).parent / "lib/deploy-common.sh"
            run = subprocess.run(["bash", "-c", 'source "$1"; lms_read_env_value "$2" ConnectionStrings__LinuxMadeSane',
                                  "test", str(common), str(path)], check=True, capture_output=True, text=True)
            self.assertEqual("Data Source=/last", run.stdout)
            result = env.merge(path.read_text(), ["ConnectionStrings__LinuxMadeSane=" + run.stdout], restricted=True)
            self.assertEqual("ConnectionStrings__LinuxMadeSane=Data Source=/last\n", result)

    def test_unrelated_values_and_comments_survive_restriction(self):
        old = "# a\nCustom='a=b c'\nSecret=one=two\nLocalHostBootstrap__Enabled=true\n"
        new = env.merge(old, ["LocalHostBootstrap__Enabled=false"], restricted=True)
        self.assertEqual(old.replace("=true", "=false"), new)


if __name__ == "__main__":
    unittest.main()
