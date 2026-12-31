#!/usr/bin/env python3
# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.
"""Offline restricted CE transition. Never resolve or print any credential."""
import os
from pathlib import Path
import pwd
import re
import sqlite3
import stat
import sys
import time

LOCAL_ID = '2F9C87A6-5E8D-4B0A-B5FC-0A5B1FE9D13F'
PURPOSE = 'local-managed-host-private-key'
DATABASE = Path('/var/lib/linuxmadesane/ce/linuxmadesane.db')


def identifier(name):
    return '"' + name.replace('"', '""') + '"'


def has_other_consumer(db, reference):
    # CE keeps references both in dedicated columns and serialized settings.
    # Look for the GUID alone to tolerate JSON-escaped slashes. Never load a
    # protected value into this process or print a matching row.
    for (table,) in db.execute("SELECT name FROM sqlite_schema WHERE type='table'"):
        if table == 'protected_secrets' or table.startswith('sqlite_'):
            continue
        # A custom FK could cascade through a consumer whose field name is unknown.
        if any(key[2].casefold() == 'protected_secrets'
               for key in db.execute(f'PRAGMA foreign_key_list({identifier(table)})')):
            return True
        columns = [identifier(row[1]) for row in db.execute(f'PRAGMA table_info({identifier(table)})')
                   if re.search('reference|ref$|json|secret|credential|config|settings', row[1], re.I)]
        if columns:
            where = ' OR '.join(f'instr(lower({column}), ?1)' for column in columns)
            if db.execute(f'SELECT 1 FROM {identifier(table)} WHERE {where} LIMIT 1',
                          (reference[len('secret://'):],)).fetchone():
                return True
    return False


def retire(db):
    db.execute('PRAGMA trusted_schema=OFF')
    db.execute('PRAGMA foreign_keys=ON')
    with db:
        db.execute('BEGIN IMMEDIATE')
        if not db.execute("SELECT 1 FROM sqlite_schema WHERE type='table' AND name='managed_hosts'").fetchone():
            return 'No initialized local host store.'
        row = db.execute("""
            SELECT PrivateKeySecretReference FROM managed_hosts
            WHERE Id=? AND Username='linuxmadesane-runner' AND Kind=1
              AND Hostname='localhost' AND Port=22
              AND DefaultWorkingDirectory='/var/lib/linuxmadesane/runner/workspace'
              AND PrimaryAuthenticationType=1 AND FallbackAuthenticationType IS NULL
              AND PasswordSecretReference IS NULL AND PrivateKeyPassphraseSecretReference IS NULL
              AND UseKeyboardInteractiveFallback=0
            """, (LOCAL_ID,)).fetchone()
        if not row or not isinstance(row[0], str) or not re.fullmatch(r'secret://[0-9a-f]{32}', row[0]):
            return 'No standard local runner binding. Review custom credentials separately.'
        reference = row[0]
        if not db.execute('SELECT 1 FROM protected_secrets WHERE Reference=? AND Purpose=?',
                          (reference, PURPOSE)).fetchone():
            return 'Unrecognized local key preserved for manual review.'

        # Match an unconfigured local host. Keep identity, saved commands and profiles.
        updated = db.execute("""
            UPDATE managed_hosts SET PrivateKeySecretReference=NULL, Username='linuxmadesane',
                PrimaryAuthenticationType=0, DefaultWorkingDirectory='/'
            WHERE Id=? AND PrivateKeySecretReference=?
            """, (LOCAL_ID, reference))
        if updated.rowcount != 1:
            raise RuntimeError('Ambiguous local host identity.')
        if has_other_consumer(db, reference):
            event = 'local-runner-detached-shared-key-retained'
        else:
            deleted = db.execute('DELETE FROM protected_secrets WHERE Reference=? AND Purpose=?',
                                 (reference, PURPOSE))
            if deleted.rowcount != 1:
                raise RuntimeError('Unable to retire local runner key.')
            event = 'local-runner-credential-retired'
        audit = db.execute('INSERT INTO installation_security_audit (AtUtc, Event, Actor) VALUES (?, ?, ?)',
                           (int(time.time()), event, 'restricted-local-installer'))
        if audit.rowcount != 1:
            raise RuntimeError('Unable to audit credential retirement.')
        return event


def main():
    if pwd.getpwuid(os.geteuid()).pw_name != 'linuxmadesane':
        sys.exit('Restricted credential retirement requires the CE service account.')
    try:
        info = DATABASE.lstat()
    except FileNotFoundError:
        return
    if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_uid != os.geteuid():
        sys.exit('Review CE database ownership and links before restricted migration.')
    with sqlite3.connect(DATABASE.as_uri() + '?mode=rw', uri=True) as db:
        print(retire(db))


if __name__ == '__main__':
    try:
        main()
    except (OSError, sqlite3.Error, RuntimeError):
        sys.exit('Failed to retire local runner credential. Review database and retry from console.')
