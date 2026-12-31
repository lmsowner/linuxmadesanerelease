#!/usr/bin/env python3
"""Temporary synthetic CE upgrades. No network, real service calls or host state."""
import hashlib
import importlib.machinery
import importlib.util
import json
import shutil
import sqlite3
import subprocess
import tarfile
import tempfile
import unittest
import tracemalloc
from pathlib import Path
from unittest.mock import Mock, patch

loader = importlib.machinery.SourceFileLoader('updater', str(Path(__file__).resolve().parents[1] / 'lms-ce-update'))
u = importlib.util.module_from_spec(importlib.util.spec_from_loader(loader.name, loader))
loader.exec_module(u)


class Download(unittest.TestCase):
    def test_stream_memory(self):
        class Response:
            status = 200

            def __init__(self):
                self.left = 8 * u.MIB

            def read(self, count):
                self.assert_positive(count)
                length = min(count, self.left)
                self.left -= length
                return bytes(length)

            @staticmethod
            def assert_positive(count):
                if not 0 < count <= 256 * 1024:
                    raise AssertionError('Unbounded download')

        with tempfile.TemporaryDirectory() as work, patch.object(u.http.client, 'HTTPSConnection') as constructor:
            constructor.return_value.getresponse.side_effect = Response
            tracemalloc.start()
            try:
                target = Path(work) / 'test'
                for _ in range(3):
                    u.fetch('test', target, 8 * u.MIB)
                    self.assertEqual(target.stat().st_size, 8 * u.MIB)
                    target.unlink()
                self.assertLess(tracemalloc.get_traced_memory()[1], 2 * u.MIB)
            finally:
                tracemalloc.stop()


def openssl(*args):
    subprocess.run(['openssl', *args], check=True, capture_output=True)


class TestUpdate(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        directory = tempfile.TemporaryDirectory()
        cls.addClassCleanup(directory.cleanup)
        cls.key = Path(directory.name) / 'temporary'
        openssl('genrsa', '-out', cls.key, '2048')

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        d = Path(temporary.name).resolve()
        u.ROOT, u.DATA, u.CONFIG, u.KEYS = d / 'ce', d / 'data', d / 'config', d / 'keys'
        self.state = u.ROOT / '.updates'
        self.previous = u.ROOT / 'releases' / 'legacy'
        self.channel = 'stable'
        self.version = '1.0.0'
        self.archive = d / 'served'
        for path in [self.state, self.previous, u.DATA, u.CONFIG, u.KEYS / 'stable', self.archive]:
            path.mkdir(parents=True)
        openssl('rsa', '-in', self.key, '-pubout', '-out', u.KEYS / 'stable/test.pem')
        (self.previous / 'version.txt').write_text('v2026.12.30.11.06')
        u.switch(self.previous)
        (u.CONFIG / 'service.env').write_text(
            f'DataProtection__KeyDirectory={u.DATA}/protection-keys\n'
            f'ConnectionStrings__LinuxMadeSane=Data Source={u.DATA}/linuxmadesane.db\n'
            'ASPNETCORE_URLS=http://0.0.0.0:5080\nApplicationUpdates__InstallAutomatically=false\n')
        self.keyfile = u.DATA / 'protection-keys' / 'credential'
        self.keyfile.parent.mkdir()
        self.keyfile.write_text('synthetic')
        self.keyfile.chmod(0o600)
        db = sqlite3.connect(u.DATA / 'linuxmadesane.db')
        db.execute('CREATE TABLE fixture(value)')
        db.execute('INSERT INTO fixture VALUES(42)')
        db.commit()
        db.close()
        u.service = Mock()
        u.health = Mock()
        u.trusted = Mock()
        self.addCleanup(setattr, u, 'fetch', u.fetch)
        u.fetch = lambda name, output, limit: shutil.copyfile(self.archive / name, output)
        self.package()

    def sign(self, path):
        openssl('dgst', '-sha256', '-sign', self.key, '-out', str(path) + '.sig', path)

    def manifest(self):
        path = self.archive / (self.channel + '.json')
        path.write_text(json.dumps(self.meta))
        self.sign(path)

    def package(self):
        build = dict(product='Linux Made Sane', edition='CE', version=self.version, channel=self.channel,
                     buildId='f'*32, runtimeIdentifier=u.RID, databaseSchemaVersion=1)
        source = self.archive / 'input'
        source.mkdir(exist_ok=True)
        (source / 'build.json').write_text(json.dumps(build))
        (source / 'VERSION').write_text(self.version)
        (source / 'LinuxMadeSane.Web').touch(mode=0o755)
        name = f'{self.version}/lms-ce-{self.version}-{u.RID}.tar.gz'
        self.payload = self.archive / name
        self.payload.parent.mkdir(exist_ok=True)
        with tarfile.open(self.payload, 'w:gz') as package:
            package.add(source, arcname='.')
        self.sign(self.payload)
        asset = dict(runtimeIdentifier=u.RID, size=self.payload.stat().st_size,
                     sha256=hashlib.sha256(self.payload.read_bytes()).hexdigest(),
                     url='https://' + u.HOST + u.BASE + name)
        self.meta = dict(build, artifacts=[asset], schemaVersion=1, minimumUpgradeVersion='0.0.0', sequence=1,
                         publishedUtc='2026-01-01T00:00:00Z', sourceAvailable=self.channel == 'stable',
                         sourceUrl=f'https://github.com/lmsowner/linuxmadesanerelease/tree/v{self.version}'
                         if self.channel == 'stable' else None)
        self.manifest()

    def perform(self):
        u.update(self.state, self.channel, self.version)

    def test_rollback_image_is_bound_to_exact_stable_build(self):
        installed = 'v2026.12.28.17.33'
        stem = f'linux-made-sane-ce-{installed}-{u.RID}'
        legacy = self.payload.parent / 'legacy'
        legacy.mkdir()
        for name, value in [('version.txt', installed), ('source-commit.txt', 'a'*40),
                            ('edition.txt', 'ce'), ('LinuxMadeSane.Web', 'original')]:
            (self.previous / name).write_text(value)
        package = legacy / (stem + '.tar.gz')
        with tarfile.open(package, 'w:gz') as tar:
            tar.add(self.previous, arcname=stem + '/app')
        receipt = legacy / (stem + '.json')
        receipt.write_text(json.dumps(dict(stableBuildId='f'*32, package=stem, commit='a'*40,
                                           size=package.stat().st_size,
                                           sha256=hashlib.sha256(package.read_bytes()).hexdigest())))
        self.sign(receipt)
        with self.assertRaisesRegex(ValueError, 'Unapproved'):
            u.rollback_image(self.state, self.version, installed, 'b'*32)
        result = u.rollback_image(self.state, self.version, installed, 'f'*32)
        self.assertEqual((result / 'LinuxMadeSane.Web').read_text(), 'original')
        raw = package.read_bytes()
        package.write_bytes(raw[:-1] + bytes([raw[-1] ^ 1]))
        with self.assertRaisesRegex(ValueError, 'archive mismatch'):
            u.rollback_image(self.state, self.version, installed, 'f'*32)
        receipt.write_text('{}')
        with self.assertRaisesRegex(ValueError, 'invalid stable signature'):
            u.rollback_image(self.state, self.version, installed, 'f'*32)
        u.service.assert_not_called()

    def test_legacy_conversion_no_preview(self):
        with self.assertRaisesRegex(ValueError, 'Stable first'):
            u.migrate_legacy('preview', '1.0.0-preview.1')
        u.service.assert_not_called()

    def test_transition_cleanup_never_targets_archive_or_parent(self):
        marker = u.transition_file()
        outside = u.ROOT.parent / '.ce-legacy-abcdefgh'
        outside.mkdir()
        for work in (outside.name, '../.ce-stage-abcdefgh', str(self.state)):
            u.write_json(marker, dict(work=work, policy='.ce-policy-' + '1'*32))
            with self.assertRaisesRegex(ValueError, 'Invalid transition record'):
                u.recover_transition()
            self.assertTrue(outside.exists() and self.previous.exists())
        u.service.assert_not_called()

    def test_legacy_data_preserves_nested_keys(self):
        import sys
        key = self.previous / 'share-mounts/sshfs-keys/example'
        key.parent.mkdir(parents=True)
        key.write_bytes(b'synthetic')
        subprocess.run([sys.executable, '-I', '-c', u.COPY_DATA, self.previous],
                       cwd=self.state, check=True)
        copied = self.state / key.relative_to(self.previous)
        self.assertEqual(copied.read_bytes(), key.read_bytes())
        self.assertEqual(copied.stat().st_mode & 0o777, 0o600)
        self.assertNotEqual(copied.stat().st_ino, key.stat().st_ino)

    def test_legacy_data_rejects_links(self):
        import sys
        (self.previous / 'link').symlink_to(self.keyfile)
        result = subprocess.run([sys.executable, '-I', '-c', u.COPY_DATA, self.previous],
                                cwd=self.state, capture_output=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse((self.state / 'link').exists())
        self.assertEqual(self.keyfile.read_text(), 'synthetic')

    def test_local_install_staging(self):
        repo = Path(__file__).resolve().parents[2]
        prefix = self.archive / 'stage'
        app = self.archive / 'local/app'
        app.mkdir(parents=True)
        (app.parent / 'version.txt').write_text('1.0.0')
        (app / 'LinuxMadeSane.Web').touch(mode=0o755)
        subprocess.run(['bash', repo / 'install.sh', '--artifact', app.parent, '--dest-root', prefix,
                        '--no-start', '--no-local-ssh', '--skip-system-packages', '--no-desktop-helper'],
                       check=True, stdout=subprocess.DEVNULL, env={'PATH': '/usr/bin:/bin:/usr/sbin:/sbin'})
        self.assertTrue((prefix / 'opt/linuxmadesane/ce/current/LinuxMadeSane.Web').exists())
        config = (prefix / 'etc/linuxmadesane/ce/service.env').read_text()
        self.assertIn('ApplicationUpdates__Channel=stable', config)
        self.assertIn('ApplicationUpdates__InstallAutomatically=false', config)

    def test_signed_bridge_and_replay(self):
        self.perform()
        self.assertEqual((u.ROOT / 'current/VERSION').read_text(), self.version)
        backup, = self.state.glob('backup-*')
        self.assertEqual((backup / 'data/protection-keys/credential').read_text(), 'synthetic')
        self.assertEqual((backup / 'data/protection-keys/credential').stat().st_mode & 0o777, 0o600)
        db = sqlite3.connect(backup / 'data/linuxmadesane.db')
        self.assertEqual(db.execute('SELECT * FROM fixture').fetchone(), (42,))
        db.close()
        self.assertEqual((u.CONFIG / 'service.env').read_bytes(), (backup / 'config/service.env').read_bytes())
        with self.assertRaisesRegex(ValueError, 'replayed'):
            self.perform()

    def test_recovery_after_failed_health(self):
        u.health.side_effect = [None, ValueError('startup'), None]
        with self.assertRaisesRegex(ValueError, 'startup'):
            self.perform()
        self.assertEqual((u.ROOT / 'current').resolve(), self.previous)
        self.assertEqual(self.keyfile.read_text(), 'synthetic')
        self.assertFalse((self.state / 'pending.json').exists())
        u.health.side_effect = None
        self.perform()

    def test_interrupted_switch(self):
        u.write_json(self.state / 'pending.json', dict(previous=str(self.previous), version='legacy',
                                                        port=5080, phase='prepared'))
        u.switch(u.ROOT / 'releases' / 'broken')
        u.recover(self.state)
        u.recover(self.state)
        self.assertEqual((u.ROOT / 'current').resolve(), self.previous)
        u.health.assert_called_once()

    def test_killed_worker_cleanup_requires_healthy_rollback(self):
        candidate = self.previous.parent / ('signed-' + 'a' * 32)
        candidate.mkdir()
        work = self.state / 'staging-test'
        work.mkdir()
        pending = dict(previous=str(self.previous), candidate=candidate.name,
                       version='legacy', port=5080, phase='prepared')
        for i in range(3):
            backup = self.state / f'backup-{i}'
            backup.mkdir()
            u.write_json(backup / 'previous.json', pending)
        u.write_json(self.state / 'pending.json', pending)
        u.switch(candidate)
        u.health.side_effect = ValueError('unhealthy')
        with self.assertRaises(ValueError):
            u.recover_interrupted(self.state)
        self.assertTrue(candidate.exists() and work.exists())
        self.assertEqual(len(list(self.state.glob('backup-*'))), 3)
        u.health.side_effect = None
        u.recover_interrupted(self.state)
        u.recover_interrupted(self.state)
        self.assertEqual((u.ROOT / 'current').resolve(strict=True), self.previous)
        self.assertFalse(candidate.exists() or work.exists())
        self.assertEqual(len(list(self.state.glob('backup-*'))), 2)

    def test_interrupted_download(self):
        self.payload.unlink()
        with self.assertRaises(FileNotFoundError):
            self.perform()
        self.assertEqual(list(self.state.iterdir()), [])
        u.service.assert_not_called()

    def test_bounded_recovery(self):
        (u.CONFIG.parent / 'update-retain').write_text('1')
        self.perform()
        for sequence in [2, 3]:
            self.version = '1.0.' + str(sequence)
            self.package()
            self.meta['sequence'] = sequence
            self.manifest()
            self.perform()
        self.assertEqual(len(list(self.state.glob('backup-*'))), 1)
        self.assertEqual(len(list((u.ROOT / 'releases').glob('signed-*'))), 2)
        self.assertTrue(self.previous.exists())  # never delete pre-existing operator-owned releases
        self.assertEqual((u.ROOT / 'current/VERSION').read_text(), self.version)

    def test_completed_interruption(self):
        u.write_json(self.state / 'pending.json', dict(phase='healthy', sequences={'stable': 7}))
        u.recover(self.state)
        self.assertEqual(json.loads((self.state / 'sequences.json').read_bytes()), {'stable': 7})
        u.service.assert_not_called()

    def test_semver_and_channel_boundaries(self):
        versions = ['1.0.0-preview.9', '1.0.0-preview.10', '1.0.0-rc.1', '1.0.0', '1.0.1']
        self.assertEqual(sorted(reversed(versions), key=u.version_key), versions)
        for channel, version in [('development', '1.0.0'), ('stable', '1.0.0-rc.1'),
                                 ('preview', '1.0.0'), ('preview', '1.0.0-preview.01')]:
            with self.assertRaises(ValueError):
                u.validate_target(channel, version)

    def test_invalid_signature(self):
        (self.archive / 'stable.json').write_text('invalid')
        with self.assertRaisesRegex(ValueError, 'signature'):
            self.perform()
        u.service.assert_not_called()

    def test_bad_package_signature(self):
        self.payload.write_bytes(b'broken')
        with self.assertRaisesRegex(ValueError, 'signature'):
            self.perform()
        u.service.assert_not_called()

    def test_refresh_replay(self):
        (u.DATA / 'update-channel.json.stable.checkpoint').write_text('{"sequence":2,"hash":"newer"}')
        with self.assertRaisesRegex(ValueError, 'changed'):
            self.perform()
        u.service.assert_not_called()

    def test_wrong_sha(self):
        self.meta['artifacts'][0]['sha256'] = 'a'*64
        self.manifest()
        with self.assertRaisesRegex(ValueError, 'integrity'):
            self.perform()
        u.service.assert_not_called()

    def test_architecture(self):
        self.meta['artifacts'][0]['runtimeIdentifier'] = 'wrong'
        self.manifest()
        with self.assertRaisesRegex(ValueError, 'architecture'):
            self.perform()
        u.service.assert_not_called()

    def test_metadata(self):
        for field, value in [('edition', 'pro'), ('databaseSchemaVersion', 2), ('channel', 'preview'),
                             ('minimumUpgradeVersion', '0.1.0'), ('schemaVersion', 2)]:
            before = self.meta[field]
            self.meta[field] = value
            self.manifest()
            with self.assertRaises(ValueError):
                self.perform()
            self.meta[field] = before
        u.service.assert_not_called()

    def test_consent_and_channel_keys(self):
        self.channel, self.version = 'preview', '1.1.0-preview.10'
        self.package()
        with self.assertRaisesRegex(ValueError, 'signature'):
            self.perform()
        (u.KEYS / 'stable').rename(u.KEYS / 'preview')
        consent = u.DATA / 'update-channel.json'
        consent.write_text('{"channel":"preview"}')
        with self.assertRaisesRegex(ValueError, 'Confirm Preview'):
            self.perform()
        u.service.assert_not_called()
        consent.write_text('{"channel":"preview","previewConfirmed":true}')
        self.perform()

    def test_https_first_uses_http_loopback_without_changing_listeners(self):
        path = u.CONFIG / 'service.env'
        original = path.read_text()
        urls = 'https://0.0.0.0:5443;http://0.0.0.0:5080'
        path.write_text(original.replace('http://0.0.0.0:5080', urls))
        self.assertEqual(u.installation_port(), 5080)
        self.assertIn(urls, path.read_text())
        for invalid in ['https://0.0.0.0:5443', 'http://192.0.2.1:5080', 'http://localhost:65536']:
            path.write_text(original.replace('http://0.0.0.0:5080', invalid))
            with self.assertRaisesRegex(ValueError, 'HTTP listener'):
                u.installation_port()
        u.service.assert_not_called()

    def test_pinned_key_setup_is_idempotent_and_separates_channels(self):
        source = self.archive / 'key.pem'
        (u.KEYS / 'stable/test.pem').rename(source)
        pin = hashlib.sha256(subprocess.check_output(
            ['openssl', 'pkey', '-pubin', '-in', source, '-outform', 'DER'])).hexdigest()
        with self.assertRaisesRegex(ValueError, 'fingerprint'):
            u.add_key('stable', '0'*64, source)
        with self.assertRaisesRegex(ValueError, 'public key'):
            u.add_key('stable', pin, self.key)
        self.assertFalse(u.channel_keys('stable'))
        u.add_key('stable', pin, source)
        u.add_key('stable', pin, source)
        self.assertEqual(len(u.channel_keys('stable')), 1)
        self.assertEqual(u.channel_keys('stable')[0].read_bytes(), source.read_bytes())
        with self.assertRaisesRegex(ValueError, 'separate'):
            u.add_key('preview', pin, source)
        self.assertFalse(u.channel_keys('preview'))
        u.service.assert_not_called()

    def test_legacy_preflight_checks_the_rollback_without_switching(self):
        old = self.previous
        rollback = self.archive / 'approved'
        rollback.mkdir()
        helper = self.archive / 'helper'
        helper.write_bytes(Path(u.__file__).read_bytes())
        policy = self.archive / 'policy'
        policy.write_text(u.ACCOUNT + ' ALL=(root) NOPASSWD: ' + str(helper) + ' stable *, ' + str(helper) + ' preview *\n')
        with patch.object(u, 'HELPER', str(helper)), patch.object(u, '__file__', str(helper)), \
                patch.object(u, 'POLICY', policy), patch.object(u, 'legacy_layout', return_value=(old, 'v2026.12.30.11.06')), \
                patch.object(u, 'validate_storage'), patch.object(u, 'rollback_image', return_value=rollback), \
                patch.object(u, 'verify_previous') as verify, patch.object(u.subprocess, 'check_output', return_value=u.ACCOUNT):
            u.migrate_legacy('stable', '1.0.0', check_only=True)
            verify.assert_called_once_with(old, rollback)
            verify.side_effect = ValueError('Changed installation')
            with self.assertRaisesRegex(ValueError, 'Changed installation'):
                u.migrate_legacy('stable', '1.0.0')
        self.assertEqual((u.ROOT / 'current').resolve(), old)
        u.service.assert_not_called()

    def test_unsafe_archive(self):
        for name, kind in [('../escape', tarfile.REGTYPE), ('/absolute', tarfile.REGTYPE),
                           ('link', tarfile.SYMTYPE), ('alias', tarfile.LNKTYPE), ('fifo', tarfile.FIFOTYPE)]:
            with tarfile.open(self.payload, 'w:gz') as package:
                entry = tarfile.TarInfo(name)
                entry.type = kind
                package.addfile(entry)
            with self.assertRaises(ValueError):
                u.extract(self.payload, self.state)


if __name__ == '__main__':
    unittest.main()
