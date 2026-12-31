# Copyright (c) 2026 LMS Developer. See LICENSE.md.
"""One-shot local worker. Only generated LMS disk names may become mutation targets."""
import json
import os
from pathlib import Path
import re
import stat
import struct
import subprocess
import sys
import uuid
from xml.etree import ElementTree as ET

ROOT = Path('/var/lib/libvirt/images')
MANAGED = 'metadata/{urn:linuxmadesane:virtualisation:1}managed'
CHANGED = 'The machine or disk changed. Refresh and review again.'
GIB = 1 << 30


class Refused(Exception):
    pass


def check(ok, message=CHANGED):
    if not ok:
        raise Refused(message)


def run(*args, data=None):
    result = subprocess.run(args, input=data, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                            env={'LC_ALL': 'C', 'PATH': '/usr/sbin:/usr/bin'}, timeout=20, check=True)
    return result.stdout.strip()


def virsh(*args, data=None):
    return run('/usr/bin/virsh', '--connect', 'qemu:///system', *args, data=data)


def ids(*opts):
    result = virsh('list', '--all', '--uuid', *opts).split()
    check(len(result) <= 512 and all(str(uuid.UUID(x)) == x for x in result))
    return set(result)


def domain(uid, live=False):
    xml = ET.fromstring(virsh('dumpxml', uid, *([] if live else ['--inactive'])))
    check(xml.tag == 'domain' and xml.findtext('uuid') == uid and xml.find('devices') is not None)
    return xml


def path(key):
    check(re.fullmatch('[0-9a-f]{32}', key))
    return ROOT / ('lms-' + key) / 'disk.qcow2'


def trusted(folder):
    s = folder.lstat()
    check(stat.S_ISDIR(s.st_mode) and s.st_uid == 0 and not s.st_mode & 0o022,
          'Check the ownership and permissions of the LMS disk folder.')


def stamp(file):
    s = file.lstat()
    check(stat.S_ISREG(s.st_mode) and s.st_nlink == 1 and not file.is_mount())
    return f'{s.st_dev}-{s.st_ino}-{s.st_ctime_ns}-{s.st_size}'


def describe(key, owner, target, blocked):
    file = path(key)
    trusted(file.parent)
    s = file.lstat()
    if not blocked and (s.st_uid or s.st_mode & 0o022):
        blocked = 'Disk ownership or permissions have changed.'
    if not stat.S_ISREG(s.st_mode) or s.st_nlink != 1 or file.is_mount():
        return dict(Key=key, Guest=owner, Name='Disk ' + key[:8], Target=target, Blocked='Check disk links.',
                    Stamp='', SizeGiB=0, UsedMiB=0)
    # Read only the fixed header while QEMU owns the disk. Never traverse backing files.
    with file.open('rb') as handle:
        header = handle.read(104)
    size = 0
    if len(header) < 104 or header[:4] != b'QFI\xfb' or int.from_bytes(header[4:8], 'big') not in (2, 3):
        blocked = 'Check the disk format.'
    else:
        size = struct.unpack_from('>Q', header, 24)[0]
        if any(header[8:20]) or any(header[32:36]) or (header[7] == 3 and header[79] & 4):
            blocked = 'This disk needs another file or an encryption key.'
    try:
        label = os.getxattr(file, 'user.lms.origin').decode('ascii')
    except (OSError, UnicodeError):
        label = ''
    if not re.fullmatch('[A-Za-z0-9._-]{1,80} vd[a-z]', label):
        label = 'Disk'
    return dict(Key=key, Guest=owner, Name=f'{label} · {key[:8]}', Target=target, Blocked=blocked,
                Stamp=stamp(file), SizeGiB=(size + GIB-1)//GIB, UsedMiB=(s.st_blocks+2047)//2048)


def inventory():
    for folder in [*reversed(ROOT.parents), ROOT]:
        trusted(folder)
    keys = sorted(p.name[4:] for p in ROOT.iterdir() if re.fullmatch('lms-[a-f0-9]{32}', p.name))
    check(len(keys) <= 1024, 'Too many LMS disks to verify in one pass.')
    files = {}
    for key in keys:
        file = path(key)
        trusted(file.parent)
        if file.exists() or file.is_symlink():
            files[str(file)] = key

    # Check both persistent and running definitions, including machines outside LMS.
    guests, stopped = ids(), ids('--state-shutoff')
    simple = ids('--without-managed-save', '--without-checkpoint', '--without-snapshot')
    references = {key: set() for key in files.values()}
    blocked = {}
    domains = {}
    uncertain = False
    for uid in sorted(guests):
        xml = domains[uid] = domain(uid)
        definitions = [xml] if uid in stopped else [xml, domain(uid, True)]
        if uid not in simple:
            uncertain = True
        for definition in definitions:
            if any(node.tag.endswith('}commandline') for node in definition):
                uncertain = True
            for other in definition.findall('.//source'):
                if other.get('file') and other not in definition.findall('devices/disk/source'):
                    key = files.get(os.path.realpath(other.get('file')))
                    if key:
                        blocked[key] = 'Another device needs this file.'
            for device in definition.findall('devices/disk'):
                source = device.find('source')
                if source is None:
                    continue
                name = source.get('file')
                if not name:
                    if device.get('type') == 'volume':
                        uncertain = True
                    continue
                key = files.get(os.path.realpath(name))
                if key is None:
                    # A custom overlay can reference a managed disk outside the domain XML.
                    if device.find('driver') is None or device.find('driver').get('type') != 'raw':
                        uncertain = True
                    continue
                target = device.find('target').get('dev', '')
                references[key].add((uid, target))
                if (name != str(path(key)) or definition.find(MANAGED) is None or
                        device.get('device') != 'disk' or device.get('type') != 'file' or
                        not re.fullmatch('vd[a-z]', target) or device.find('target').get('bus') != 'virtio' or
                        device.find('driver') is None or device.find('driver').get('type') != 'qcow2' or
                        any(device.find(tag) is not None for tag in ('shareable', 'readonly', 'encryption', 'backingStore/source'))):
                    blocked[key] = 'Managed outside LMS or shared. Check this disk in libvirt.'
                if uid not in stopped:
                    blocked[key] = 'Shut down the VM to change this disk.'
    check(guests == ids() and stopped == ids('--state-shutoff'))
    disks = {}
    for key, refs in references.items():
        uid, target = min(refs) if refs else (None, '')
        if len(refs) > 1:
            blocked[key] = 'More than one device uses this disk.'
        disks[key] = describe(key, uid, target, blocked.get(key))
        if disks[key]['Blocked'] == 'This disk needs another file or an encryption key.':
            uncertain = True
    if uncertain:
        for disk in disks.values():
            disk['Blocked'] = disk['Blocked'] or 'Check external disk dependencies, saved state or libvirt snapshots first.'
    return disks, domains


def standalone(disk, growing=False):
    file = path(disk['Key'])
    check(not disk['Blocked'] and stamp(file) == disk['Stamp'])
    info = json.loads(run('/usr/bin/qemu-img', 'info', '-f', 'qcow2', '--output=json', str(file)))
    check(info['virtual-size'] == disk['SizeGiB'] * GIB and not info.get('encrypted') and
          'backing-filename' not in info and '"data-file"' not in json.dumps(info),
          'Only standalone LMS disks can be changed.')
    check(not growing or not info.get('snapshots'), 'This disk contains snapshots. Keep its size unchanged.')


def remember(file, name, target):
    try:
        os.setxattr(file, 'user.lms.origin', f'{name} {target}'.encode('ascii'))
    except (OSError, UnicodeError):
        pass  # The stable disk ID also works on filesystems without extended attributes.


def remove_file(disk):
    file = path(disk['Key'])
    trusted(file.parent)
    standalone(disk)
    file.unlink()
    try:
        file.parent.rmdir()  # Never recurse. Keep unrecognised contents.
    except OSError:
        pass


def stopped_vm(uid, name):
    check(uid in ids('--state-shutoff') and uid not in ids('--with-managed-save'))
    xml = domain(uid)
    check(xml.find(MANAGED) is not None and xml.findtext('name') == name)
    check(not virsh('snapshot-list', uid, '--name') and not virsh('checkpoint-list', uid, '--name'),
          'Resolve libvirt snapshots and checkpoints first.')
    return xml


def delete_vm(uid, name, xml, disks, expected, keep, apply):
    attached = [d for d in disks.values() if d['Guest'] == uid]
    check(sorted(expected, key=lambda d: d['Key']) == attached)
    devices = [d for d in xml.findall('devices/disk') if d.get('device') != 'cdrom']
    if not keep:
        check(len(devices) == len(attached) and all(not d['Blocked'] for d in attached),
              'LMS cannot confirm exclusive ownership of all disks. Keep the disks or check the VM in libvirt.')
        for disk in attached:
            standalone(disk)
    names = ', '.join(f"{d['Name']} ({d['SizeGiB']} GiB)" for d in attached)
    summary = f'Delete {name}. '
    if keep:
        summary += 'Keep all disks. Attach retained LMS disks from Disks. '
    elif attached:
        summary += 'Permanently delete these disks and their internal snapshots. '
    if names:
        summary += names + '. '
    summary += 'Installer images and separate backups stay on this host.'
    if not apply:
        return summary
    check(ET.tostring(stopped_vm(uid, name)) == ET.tostring(xml))
    # Never call --remove-all-storage. A failed undefine must leave every disk untouched.
    nvram = xml.find('os/nvram')
    own_vars = (nvram is not None and re.fullmatch('[A-Za-z0-9._-]+', name) and
                nvram.text in (f'/var/lib/libvirt/qemu/nvram/{name}_VARS.fd',
                               str(path(uid.replace('-', '')).parent / 'nvram.fd')) and
                all(nvram.text not in virsh('dumpxml', other, '--inactive') for other in ids() - {uid}))
    virsh('undefine', uid, '--nvram' if own_vars and not keep else '--keep-nvram')
    check(uid not in ids(), 'Could not verify VM removal. Check the machine and disks.')
    try:
        remaining, domains = inventory()
        for disk in attached:
            if keep and disk['Blocked']:
                continue
            free = remaining.get(disk['Key'])
            check(free and free['Guest'] is None and free['Stamp'] == disk['Stamp'])
            if not keep:
                remove_file(free)
            elif not free['Blocked']:
                remember(path(free['Key']), name, disk['Target'])
        seed = path(uid.replace('-', '')).parent / 'seed.iso'
        mounted = any(d.get('device') == 'cdrom' and d.find('source') is not None and
                      d.find('source').get('file') == str(seed) for d in xml.findall('devices/disk'))
        if not keep and mounted and seed.exists() and not any(str(seed) in ET.tostring(x, encoding='unicode') for x in domains.values()):
            trusted(seed.parent)
            if seed.lstat().st_uid == 0 and stamp(seed):
                seed.unlink()
                if not any(seed.parent.iterdir()):
                    seed.parent.rmdir()
    except Exception as exc:
        raise Refused('VM removed. Check remaining files in Disks before retrying cleanup.') from exc
    return summary


def change(req, action, name, disks, domains, apply):
    uid, selected, size = req['Guest'], req['Disk'], req['SizeGiB']
    if selected:
        check(disks.get(selected['Key']) == selected and not selected['Blocked'])
        standalone(selected, action == 'Grow')
        file, target = path(selected['Key']), selected['Target']
        label = f"{selected['Name']} ({selected['SizeGiB']} GiB)"
    if action == 'Delete':
        check(selected['Guest'] is None)
        if apply:
            remove_file(selected)
        return f'Permanently delete {label}, including all data and internal snapshots. This cannot be undone.'

    xml = stopped_vm(uid, name)
    check(ET.tostring(xml) == ET.tostring(domains[uid]))
    if action in ('DeleteVm', 'KeepVmDisks'):
        return delete_vm(uid, name, xml, disks, req['Attached'], action == 'KeepVmDisks', apply)
    if action in ('Create', 'Grow'):
        check(0 < size <= 65536 and (size + 4) * GIB <= os.statvfs(ROOT).f_bavail * os.statvfs(ROOT).f_frsize,
              'Choose a smaller disk. Leave 4 GiB free for the host.')
    if action in ('Detach', 'Grow'):
        check(selected['Guest'] == uid)
        device, = [d for d in xml.findall('devices/disk') if d.find('source') is not None and
                   d.find('source').get('file') == str(file) and d.find('target').get('dev') == target]
        if action == 'Grow':
            check(size > selected['SizeGiB'])
            if apply:
                run('/usr/bin/qemu-img', 'resize', '-f', 'qcow2', str(file), f'{size}G')
                check(describe(selected['Key'], uid, target, None)['SizeGiB'] == size)
            return f'Expand {label} on {name} to {size} GiB. You may need to extend the partition inside the VM.'
        if apply:
            virsh('detach-device', uid, '/dev/stdin', '--config', data=ET.tostring(device, encoding='unicode'))
            check(not any(d.get('file') == str(file) for d in domain(uid).findall('devices/disk/source')))
            remember(file, name, target)
        warning = ' The VM may no longer boot.' if target == 'vda' else ''
        return f'Detach {label} from {name} ({target}). Its files stay intact. Reattach it from Disks.{warning}'

    check(action in ('Attach', 'Create'))
    taken = {dev.get('dev') for dev in xml.findall('devices/disk/target')}
    target = next(('vd' + c for c in 'abcdefghijklmnop' if 'vd' + c not in taken), None)
    check(target, 'All 16 disk slots are in use.')
    if action == 'Create':
        file = path(uuid.uuid4().hex)
        summary = f'Create a blank {size} GiB disk on {name} as {target}. Format it inside the guest before use.'
    else:
        check(selected['Guest'] is None)
        summary = f'Attach {label} to {name} as {target}. This VM will have access to all its files.'
    if apply:
        if action == 'Create':
            file.parent.mkdir(mode=0o711)
            file.parent.chmod(0o711)
            try:
                run('/usr/bin/qemu-img', 'create', '-f', 'qcow2', str(file), f'{size}G')
                file.chmod(0o600)
                remember(file, name, target)
            except Exception:
                file.unlink(missing_ok=True)
                file.parent.rmdir()
                raise
        device = ET.Element('disk', type='file', device='disk')
        ET.SubElement(device, 'driver', name='qemu', type='qcow2')
        ET.SubElement(device, 'source', file=str(file))
        ET.SubElement(device, 'target', dev=target, bus='virtio')
        try:
            virsh('attach-device', uid, '/dev/stdin', '--config', data=ET.tostring(device, encoding='unicode'))
            check(any(d.find('target').get('dev') == target and d.find('source') is not None and
                      d.find('source').get('file') == str(file) for d in domain(uid).findall('devices/disk')))
        except Exception as exc:
            # Never discard an image when libvirt may already have accepted the change.
            raise Refused('Could not confirm attachment. Check Disks before retrying. The disk was kept.') from exc
    return summary


def main():
    request = json.load(sys.stdin)
    disks, domains = inventory()
    if request['Request'] is None:
        return dict(Disks=list(disks.values()))
    return dict(Summary=change(request['Request'], request['Action'], request['Name'], disks, domains, request['Apply']))


if __name__ == '__main__':
    try:
        print(json.dumps(main()))
    except Refused as error:
        print(json.dumps(dict(Error=str(error))))
    except (OSError, subprocess.SubprocessError, ValueError, ET.ParseError):
        print(json.dumps(dict(Error='Could not verify the disk change. Refresh Disks and check libvirt before retrying.')))
