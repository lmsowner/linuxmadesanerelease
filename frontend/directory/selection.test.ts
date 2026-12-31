import { expect, test } from 'vitest'
import { change, changeRange, selectedCount, entries, project, RecentPages } from './selection'

test('sorting and filtering retain original row identities', () => {
  const rows = ['beta','alpha','ALPS','beta'].map((name,index) => ({ name, index, folder:index===2 }))
  expect(project(rows, ' AL ', false).map(x=>x.index)).toEqual([2,1])
  expect(project(rows, '', true).map(x=>x.index)).toEqual([2,0,3,1])
  expect(rows.map(x=>x.index)).toEqual([0,1,2,3])
})

test('20k non-adjacent selections in a 100k directory stay bounded and idempotent', () => {
  const bits = new Uint8Array(12500)
  let count = 0
  for(let pass=0;pass<2;pass++) for(let i=4;i<100000;i+=5) count += change(bits,i,true)
  expect(count).toBe(20000)
  expect(bits[0]).toBe(16)
  expect(change(bits,99999,false)).toBe(-1)
  expect(change(bits,99999,false)).toBe(0)
})

test('a short page retains server indices across sorting and filtering', () => {
  const rows = entries({ offset: 2000, names: ['z', 'a', 'z'], folders: [2] })
  expect(project(rows, 'z', false).map(row => row.index)).toEqual([2002, 2000])
  expect(rows.map(row => row.folder)).toEqual([false, false, true])
})

test('page revisits update eviction order within one snapshot only', () => {
  const pages = new RecentPages()
  const first = [{ index: 0, name: 'a', folder: false }]
  pages.visit(0, first)
  pages.visit(1, [])
  pages.visit(0, pages.get(0)!)
  pages.visit(2, [])
  expect(pages.get(1)).toBeUndefined()
  expect(pages.get(0)).toBe(first)
  expect(new RecentPages().get(0)).toBeUndefined()
  pages.clear()
  expect(pages.get(0)).toBeUndefined()
  expect(pages.get(2)).toBeUndefined()
})

test('filtered ranges change only matching bits and preserve earlier pages', () => {
  const bits = new Uint8Array(126)
  bits[0] = 255
  const rows = entries({offset:1000, names:['x-2','hidden','x-1','x-3'], folders:[]})
  const visible = project(rows, 'x-', false)
  expect(changeRange(bits, visible, 2, 0, true)).toBe(3)
  expect(bits[125]).toBe(13)
  expect(selectedCount(bits)).toBe(11)
  expect(changeRange(bits, visible, 0, 2, true)).toBe(0)
  expect(changeRange(bits, visible, 0, 1, false)).toBe(-2)
  expect(selectedCount(bits)).toBe(9)
  expect(bits[125]).toBe(8)
})

test('counting a full 100k selection does not change the draft', () => {
  const bits = new Uint8Array(12500).fill(255)
  expect(selectedCount(bits)).toBe(100000)
  expect(bits.every(byte => byte === 255)).toBe(true)
  expect(selectedCount(new Uint8Array())).toBe(0)
})
