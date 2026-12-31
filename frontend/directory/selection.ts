export interface Entry { index: number; name: string; folder: boolean }
interface Page { offset: number; names: string[]; folders: number[] }

export function entries(page: Page): Entry[] {
  const rows = page.names.map((name, i) => ({ index: page.offset + i, name, folder: false }))
  for (const index of page.folders) rows[index].folder = true
  return rows
}

export interface Bridge {
  invokeMethodAsync(method: 'DirectoryPageV2', revision: string, page: number): Promise<Page | null>
  invokeMethodAsync(method: 'ApplyDirectoryV1', revision: string, bits: Uint8Array): Promise<boolean>
}

export function change(bits: Uint8Array, index: number, checked: boolean) {
  const mask = 1 << (index & 7)
  const offset = index >> 3
  if (Boolean(bits[offset] & mask) === checked) return 0
  bits[offset] ^= mask
  return checked ? 1 : -1
}

// Return the count delta once per gesture, even for discontiguous matches on a sorted page.
export function changeRange(bits: Uint8Array, rows: readonly Entry[], a: number, b: number, value: boolean) {
  let delta = 0
  for (let i = Math.min(a, b); i <= Math.max(a, b); i++)
    delta += change(bits, rows[i].index, value)
  return delta
}

export function selectedCount(bits: Uint8Array) {
  let count = 0
  for (const byte of bits) {
    for (let remaining = byte; remaining; remaining &= remaining - 1) count++
  }
  return count
}

export function project(rows: Entry[], query: string, descending: boolean) {
  const filter = query.trim().toLowerCase()
  return rows.filter(row => row.name.toLowerCase().includes(filter))
    .sort((a,b) => Number(b.folder) - Number(a.folder) ||
      (descending ? -1 : 1) * a.name.localeCompare(b.name) || a.index - b.index)
}

// Owned by one mounted snapshot. Retain only the current and previous page.
export class RecentPages {
  private pages = new Map<number, Entry[]>()
  get(index: number) { return this.pages.get(index) }
  visit(index: number, rows: Entry[]) {
    this.pages.delete(index)
    this.pages.set(index, rows)
    if (this.pages.size > 2) this.pages.delete(this.pages.keys().next().value!)
  }
  clear() { this.pages.clear() }
}
