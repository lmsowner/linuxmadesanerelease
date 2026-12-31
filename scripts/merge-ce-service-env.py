#!/usr/bin/env python3
# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE for details.
"""Merge CE installer defaults without discarding installed service settings."""
import os
import re
import shlex
from pathlib import Path
import sys
from urllib.parse import urlsplit


def validate_assignment(line):
    # Only single-line assignments are safe for line-by-line policy replacement.
    if '\x00' in line or '\r' in line or '\n' in line or line.rstrip().endswith('\\'):
        raise ValueError('Review multiline or invalid service settings before installation.')
    if not line.strip() or line.lstrip().startswith(('#', ';')):
        return
    key, separator, value = line.partition('=')
    if not separator or not re.fullmatch(r'[A-Za-z_][A-Za-z_0-9]*', key.strip()):
        raise ValueError('Review malformed service settings before installation.')
    if value.lstrip().startswith(("'", '"')):
        shlex.split(value)


def merge(existing, defaults, restricted=False):
    lines = existing.splitlines()
    if restricted:
        for line in lines:
            validate_assignment(line)
    values = {line.partition('=')[0].strip().casefold(): line.partition('=')[2]
              for line in lines if '=' in line and not line.lstrip().startswith(('#', ';'))}
    for setting in defaults:
        validate_assignment(setting)
    updates = dict(line.split('=', 1) for line in defaults)
    # Installer defaults only apply to new installations. Restricted profiles
    # retain their authoritative disabled policy even across reconfiguration.
    if not restricted:
        for preference in ("Enabled", "CheckIntervalMinutes", "InstallAutomatically"):
            name = "ApplicationUpdates__" + preference
            if name in updates and name.casefold() in values:
                updates[name] = values[name.casefold()]
    # Listener URLs belong to the existing installation, including its TLS endpoint.
    if values.get('aspnetcore_urls'):
        updates['ASPNETCORE_URLS'] = values['aspnetcore_urls']
    effective = values | {key.casefold(): value for key, value in updates.items()}
    https = next((urlsplit(url.strip()) for url in effective.get('aspnetcore_urls', '').strip('"\'').split(';')
                  if url.strip().startswith('https://')), None)
    if https is not None:
        if 'server__enablehttpsredirection' not in effective:
            updates['Server__EnableHttpsRedirection'] = 'true'
        if 'aspnetcore_https_port' not in effective:
            updates['ASPNETCORE_HTTPS_PORT'] = str(https.port or 443)
    # systemd keeps the last exact assignment. .NET also accepts case variants
    # and host-prefixed configuration. Emit one canonical managed value.
    canonical = {name.casefold(): name for name in updates}
    result = []
    for line in lines:
        key = line.partition('=')[0].strip().casefold()
        name = canonical.get(key)
        for prefix in ('aspnetcore_', 'dotnet_'):
            if name is None and key.startswith(prefix):
                name = canonical.get(key[len(prefix):])
        if name is None:
            result.append(line)
        elif name in updates:
            result.append(f'{name}={updates.pop(name)}')
    result.extend(f'{key}={value}' for key, value in updates.items())
    return '\n'.join(result) + '\n'


if __name__ == '__main__':
    restricted = sys.argv[1] == '--restricted'
    args = sys.argv[2:] if restricted else sys.argv[1:]
    destination = Path(args[0])
    try:
        output = merge(destination.read_text() if destination.exists() else '', args[1:], restricted)
    except ValueError:
        sys.exit("Invalid or ambiguous service settings. Review service.env and installer arguments.")
    # Preserve existing owner/mode; new service configuration contains secrets.
    fd = os.open(destination, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, 'w') as stream:
        stream.write(output)
