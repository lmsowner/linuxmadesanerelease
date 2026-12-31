// Copyright (c) 2026 LMS Developer. See LICENSE.md.
import type RFB from '@novnc/novnc'

type Stroke = { code: string, shift: boolean }
function keys(uk: boolean) {
  const map = new Map<string, Stroke>()
  function pair(code: string, plain: string, shifted: string) {
    map.set(plain, { code, shift: false })
    map.set(shifted, { code, shift: true })
  }
  for (const c of 'ABCDEFGHIJKLMNOPQRSTUVWXYZ') pair('Key' + c, c.toLowerCase(), c)
  const symbols = uk ? '!"£$%^&*()' : '!@#$%^&*()'
  Array.from('1234567890', (c, i) => pair('Digit' + c, c, symbols[i]))
  pair('Quote', "'", uk ? '@' : '"')
  pair('Backquote', '`', uk ? '¬' : '~')
  pair(uk ? 'IntlBackslash' : 'Backslash', '\\', '|')
  if (uk) pair('Backslash', '#', '~')
  pair('Minus', '-', '_')
  pair('Equal', '=', '+')
  pair('BracketLeft', '[', '{')
  pair('BracketRight', ']', '}')
  pair('Semicolon', ';', ':')
  pair('Comma', ',', '<')
  pair('Period', '.', '>')
  pair('Slash', '/', '?')
  map.set(' ', { code: 'Space', shift: false })
  return map
}
const gb = keys(true), us = keys(false)

export function prepare(raw: string, layout: string) {
  if (raw.length > 2048) throw Error('Send up to 2,048 characters at a time.')
  const text = raw.replace(/\r\n?/g, '\n').replace(/\n+$/, '')
  if (!text) throw Error('Paste or type the text to send.')
  if (!['gb','us','tty'].includes(layout)) throw Error('Choose the keyboard layout in the VM. LMS remembers it for this VM.')
  const map = layout === 'gb' ? gb : us
  for (const c of text) {
    if (c === '\n') continue
    if (/[\p{Cc}\p{Cf}\p{Cs}\p{Zl}\p{Zp}]/u.test(c))
      throw Error('Remove tabs, hidden controls or invalid characters first.')
    if (layout !== 'tty' && !map.has(c))
      throw Error('This layout cannot type every character. On a Linux text console, choose Unicode.')
  }
  return { text, lines: text.split('\n').length }
}

// Use QEMU physical key codes. Sending a keysym alone lets the VNC server
// reinterpret it using its own layout. Release modifiers before yielding.
export function typeCharacter(rfb: Pick<RFB, 'sendKey'>, layout: string, c: string) {
  if (c === '\n') return rfb.sendKey(0xff0d, 'Enter')
  if (layout === 'tty') {
    // Linux VT in UTF-8 mode accepts decimal code points with Alt + keypad.
    rfb.sendKey(0xffe9, 'AltLeft', true)
    try {
      for (const digit of String(c.codePointAt(0))) rfb.sendKey(0xffb0 + Number(digit), 'Numpad' + digit)
    } finally { rfb.sendKey(0xffe9, 'AltLeft', false) }
    return
  }
  const key = (layout === 'gb' ? gb : us).get(c)!
  if (key.shift) rfb.sendKey(0xffe1, 'ShiftLeft', true)
  try { rfb.sendKey(c.charCodeAt(0), key.code) }
  finally { if (key.shift) rfb.sendKey(0xffe1, 'ShiftLeft', false) }
}
