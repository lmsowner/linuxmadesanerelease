// Copyright (c) 2026 LMS Developer. See LICENSE.md.
import { readFileSync, writeFileSync } from 'node:fs'
const source = 'node_modules/@novnc/novnc/'
const destination = '../../src/LinuxMadeSane.Web/wwwroot/lib/novnc/'
const { version } = JSON.parse(readFileSync(source + 'package.json', 'utf8'))
const notice = 'Includes noVNC ' + version + ' (MPL-2.0) and pako (MIT).'
const files = ['LICENSE.txt', 'AUTHORS', 'docs/LICENSE.MPL-2.0', 'docs/LICENSE.BSD-3-Clause',
  'docs/LICENSE.BSD-2-Clause', 'vendor/pako/LICENSE']
const archive = 'https://registry.npmjs.org/@novnc/novnc/-/novnc-' + version + '.tgz'
writeFileSync(destination + 'NOTICES.txt', [notice, 'Unmodified upstream source available from ' + archive,
  ...files.map(file => readFileSync(source + file, 'utf8').replace(/[ \t]+$/gm, '').trim())].join('\n\n') + '\n')
const viewer = destination + 'viewer.js'
writeFileSync(viewer, '/*! ' + notice + ' See NOTICES.txt for source and licences. */\n' + readFileSync(viewer, 'utf8'))
