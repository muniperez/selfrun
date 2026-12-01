#!/usr/bin/env python3
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location('storage', Path(__file__).with_name('storage-volume.py'))
storage = importlib.util.module_from_spec(spec)
spec.loader.exec_module(storage)


class StorageTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve() / 'volumes'
        self.fstab = Path(self.temp.name) / 'fstab'
        self.fstab.write_text('# original\n')
        self.mounted = False
        self.calls = []
        self.device = '/dev/disk/by-id/scsi-0HC_Volume_901'
        self.mount = dict(volume_id='901', uid=os.getuid(), gid=os.getgid())
        self.fs = 'ext4'
        self.source = self.device

    def command(self, *args):
        self.calls.append(args)
        if args[0] == 'blkid':
            return self.fs if args[2] == 'TYPE' else '12345678-1234-1234-1234-123456789abc'
        if args[0] == 'findmnt':
            if not self.mounted:
                raise subprocess.CalledProcessError(1, args)
            if args[3] == 'FSTYPE':
                return 'autofs' if self.source == 'systemd-1' else self.fs
            return self.source
        if args[0] == 'mount':
            self.mounted = True
        return ''

    def prepare(self, **kwargs):
        storage.prepare(self.mount, root=self.root, fstab=self.fstab, command=self.command,
                        wait=lambda _: None, block_device=lambda _: True, **kwargs)

    def test_redeploy_preserves_data_and_fstab_is_idempotent(self):
        self.prepare()
        sentinel = self.root / '901/data/upload.txt'
        sentinel.write_text('customer data')
        self.prepare()
        self.assertEqual(sentinel.read_text(), 'customer data')
        self.assertEqual(self.fstab.read_text().count('UUID='), 1)
        self.assertEqual(sum(c[0] == 'mount' for c in self.calls), 1)
        self.assertFalse(any('mkfs' in c[0] for c in self.calls))

    def test_missing_disk_does_not_create_data_or_mount(self):
        with self.assertRaisesRegex(ValueError, 'missing'):
            storage.prepare(self.mount, root=self.root, fstab=self.fstab, command=self.command,
                            wait=lambda _: None, block_device=lambda _: False)
        self.assertFalse((self.root / '901/data').exists())
        self.assertEqual(self.calls, [])

    def test_wrong_filesystem_is_never_formatted(self):
        self.fs = 'xfs'
        with self.assertRaisesRegex(ValueError, 'refusing to format'):
            self.prepare()
        self.assertFalse(self.mounted)

    def test_wrong_mounted_device_is_rejected(self):
        self.mounted = True
        self.source = '/dev/other'
        with self.assertRaisesRegex(ValueError, 'unexpected device'):
            self.prepare()

    def test_malformed_mounted_source_is_not_treated_as_unmounted(self):
        self.mounted = True
        for source in ('', self.device + '\n' + self.device):
            with self.subTest(source=source):
                self.source = source
                with self.assertRaisesRegex(ValueError, 'Malformed'):
                    self.prepare()
        self.assertFalse(any(c[0] in ('mount', 'resize2fs') for c in self.calls))
        self.assertFalse((self.root / '901/data').exists())

    def test_visible_stacked_mount_is_verified_with_real_findmnt(self):
        self.prepare()
        sentinel = self.root / '901/data/upload.txt'
        sentinel.write_text('customer data')
        target = self.root / '901'
        mountinfo = Path(self.temp.name) / 'mountinfo'
        for filesystem, source in (('ext4', self.device), ('ext4', '/dev/other'),
                                   ('autofs', 'systemd-1'), ('xfs', self.device)):
            with self.subTest(filesystem=filesystem, source=source):
                mountinfo.write_text(
                    '10 1 0:1 / / rw - ext4 /dev/root rw\n'
                    f'11 10 0:2 / {target} rw - autofs systemd-1 rw\n'
                    f'12 11 8:16 / {target} rw - ext4 {self.device} rw\n'
                    f'13 12 8:17 / {target} rw - {filesystem} {source} rw\n')
                def command(*args):
                    if args[0] == 'findmnt':
                        return storage.run('findmnt', '--tab-file', str(mountinfo), *args[1:])
                    return self.command(*args)
                if filesystem == 'ext4' and source == self.device:
                    storage.prepare(self.mount, root=self.root, fstab=self.fstab, command=command,
                                    wait=lambda _: None, block_device=lambda _: True)
                else:
                    with self.assertRaises(ValueError):
                        storage.prepare(self.mount, root=self.root, fstab=self.fstab, command=command,
                                        wait=lambda _: None, block_device=lambda _: True)
                self.assertEqual(sentinel.read_text(), 'customer data')
        self.assertEqual(sum(c[0] == 'mount' for c in self.calls), 1)

    def test_dormant_automount_must_resolve_to_expected_device_before_redeploy(self):
        self.prepare()
        sentinel = self.root / '901/data/upload.txt'
        sentinel.write_text('customer data')
        for resolved in (self.device, 'systemd-1', '/dev/other'):
            with self.subTest(resolved=resolved):
                self.source = 'systemd-1'
                def activate(_):
                    self.source = resolved
                    return iter([])
                with patch.object(Path, 'iterdir', activate):
                    if resolved == self.device:
                        self.prepare()
                    else:
                        with self.assertRaisesRegex(ValueError, 'unexpected device'):
                            self.prepare()
                self.assertEqual(sentinel.read_text(), 'customer data')
        self.assertEqual(sum(c[0] == 'mount' for c in self.calls), 1)

    def test_local_files_are_not_hidden_by_mount(self):
        target = self.root / '901'
        target.mkdir(parents=True)
        (target / 'existing').write_text('keep')
        with self.assertRaisesRegex(ValueError, 'hide existing files'):
            self.prepare()
        self.assertEqual((target / 'existing').read_text(), 'keep')

    def test_symlink_and_changed_ownership_are_rejected(self):
        self.prepare()
        data = self.root / '901/data'
        data.rmdir()
        data.symlink_to(self.root, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, 'symlink'):
            self.prepare()
        data.unlink()
        self.mount['uid'] += 1
        with self.assertRaisesRegex(ValueError, 'ownership does not match'):
            self.prepare()

    def test_conflicting_fstab_is_not_overwritten(self):
        self.fstab.write_text(f'UUID=other {self.root}/901 ext4 defaults 0 2\n')
        with self.assertRaisesRegex(ValueError, 'Conflicting'):
            self.prepare()
        self.assertIn('UUID=other', self.fstab.read_text())

    def test_managed_legacy_fstab_migrates_without_changing_other_mounts(self):
        other = '# operator mount\nUUID=other /srv/other ext4 defaults 0 2\n'
        self.fstab.write_text(other +
                              f'UUID=12345678-1234-1234-1234-123456789abc {self.root}/901 ext4 defaults 0 2 # retained\n')
        self.fstab.chmod(0o640)
        self.prepare()
        updated = self.fstab.read_text()
        self.assertTrue(updated.startswith(other))
        self.assertIn(' # retained\n', updated)
        self.assertIn(storage.MOUNT_OPTIONS, updated)
        self.assertEqual(self.fstab.stat().st_mode & 0o777, 0o640)
        self.prepare()
        self.assertEqual(self.fstab.read_text(), updated)

    def test_modified_or_duplicate_fstab_entries_are_not_rewritten(self):
        source = 'UUID=12345678-1234-1234-1234-123456789abc'
        legacy = f'{source} {self.root}/901 ext4 defaults 0 2\n'
        for contents in (legacy.replace('defaults', 'defaults,ro'),
                         legacy + legacy,
                         legacy + f'UUID=other {self.root}/901 ext4 defaults 0 2\n',
                         legacy + f'{source} /srv/other ext4 defaults 0 2\n'):
            with self.subTest(contents=contents):
                self.fstab.write_text(contents)
                with self.assertRaisesRegex(ValueError, 'Conflicting'):
                    self.prepare()
                self.assertEqual(self.fstab.read_text(), contents)

    def test_ownership_mismatch_does_not_migrate_fstab(self):
        self.prepare()
        legacy = self.fstab.read_text().replace(storage.MOUNT_OPTIONS, 'defaults')
        self.fstab.write_text(legacy)
        self.mount['uid'] += 1
        with self.assertRaisesRegex(ValueError, 'ownership does not match'):
            self.prepare()
        self.assertEqual(self.fstab.read_text(), legacy)

    @unittest.skipUnless(Path('/lib/systemd/system-generators/systemd-fstab-generator').exists(),
                         'Requires the Linux systemd fstab generator')
    def test_generated_boot_dependencies_do_not_require_detached_device(self):
        generator = '/lib/systemd/system-generators/systemd-fstab-generator'
        target = Path('/var/lib/selfrun/customer-storage/901')
        uuid = '12345678-1234-1234-1234-123456789abc'
        self.fstab.write_text(f'UUID={uuid} {target} ext4 defaults 0 2\n')
        unit = 'var-lib-selfrun-customer\\x2dstorage-901'
        for migrated in (False, True):
            with self.subTest(migrated=migrated):
                if migrated:
                    storage.configure_fstab(uuid, target, self.fstab)
                output = Path(self.temp.name) / str(migrated)
                directories = [output / name for name in ('normal', 'early', 'late')]
                for directory in directories:
                    directory.mkdir(parents=True)
                subprocess.run([generator, *map(str, directories)], check=True, capture_output=True,
                               env={**os.environ, 'SYSTEMD_FSTAB': str(self.fstab),
                                    'SYSTEMD_SYSROOT_FSTAB': '/dev/null', 'SYSTEMD_IN_INITRD': '0',
                                    'SYSTEMD_SYSFS_CHECK': '0'})
                normal = directories[0]
                required = normal / 'local-fs.target.requires' / (unit + '.mount')
                self.assertEqual(required.is_symlink(), not migrated)
                if migrated:
                    self.assertTrue((normal / (unit + '.automount')).exists())
                    self.assertTrue((normal / 'local-fs.target.requires' / (unit + '.automount')).is_symlink())
                    self.assertFalse((normal / 'local-fs.target.wants' / (unit + '.mount')).is_symlink())

    def test_duplicate_shared_disk_is_prepared_once(self):
        with patch.object(storage, 'prepare') as prepare:
            storage.main(dict(services=[dict(storage_mounts=[self.mount]), dict(storage_mounts=[self.mount])]))
            prepare.assert_called_once_with(self.mount)


if __name__ == '__main__':
    unittest.main()
