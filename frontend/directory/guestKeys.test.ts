// Copyright (c) 2026 LMS Developer. See LICENSE.md.
import { expect, test } from 'vitest'
import { prepare, typeCharacter } from './guestKeys'

function sequence(layout: string, raw: string) {
  const events: string[] = []
  const sink = {sendKey(_: number, code: string, down?: boolean) {
    events.push((down === undefined ? '' : down ? '+' : '-') + code)
  }}
  for (const c of prepare(raw, layout).text) typeCharacter(sink, layout, c)
  return events
}

test('UK and US emit different physical keys for the same punctuation', () => {
  const shift = (key: string) => ['+ShiftLeft',key,'-ShiftLeft']
  expect(sequence('gb', '@"#£~|\\')).toEqual([...shift('Quote'),...shift('Digit2'),'Backslash',
    ...shift('Digit3'),...shift('Backslash'),...shift('IntlBackslash'),'IntlBackslash'])
  expect(sequence('us', '@"#~|\\')).toEqual([...shift('Digit2'),...shift('Quote'),...shift('Digit3'),
    ...shift('Backquote'),...shift('Backslash'),'Backslash'])
  for (const layout of ['gb','us']) {
    const ascii = Array.from({length:95},(_,i)=>String.fromCharCode(i+32))
    expect(new Set(ascii.map(c=>sequence(layout,c).join(','))).size).toBe(95)
  }
})

test('Linux VT uses Alt and decimal keypad digits with release even for repeated digits', () => {
  expect(sequence('tty','£d')).toEqual(['+AltLeft','Numpad1','Numpad6','Numpad3','-AltLeft',
    '+AltLeft','Numpad1','Numpad0','Numpad0','-AltLeft'])
})

test('validate all text before sending any keys and never press a final Enter', () => {
  expect(prepare(' a\r\nb \r\n\n','gb')).toEqual({text:' a\nb ',lines:2})
  expect(sequence('us','a\rb\n')).toEqual(['KeyA','Enter','KeyB'])
  for (const invalid of ['','\n','a\tb','x\x1b','\u202e','\u200b','a'.repeat(2049)])
    expect(()=>prepare(invalid,'tty')).toThrow()
  expect(()=>prepare('x','unknown')).toThrow()
  expect(()=>prepare('a\n£','us')).toThrow()
})
