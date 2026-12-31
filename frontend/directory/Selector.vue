<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, shallowRef } from 'vue'
import { change, changeRange, selectedCount, entries, project, RecentPages, type Bridge, type Entry } from './selection'

const props = defineProps<{ bridge: Bridge; revision: string; total: number; bits: Uint8Array }>()
const bits = props.bits.length ? props.bits.slice() : new Uint8Array(Math.ceil(props.total / 8))
const checked = (i: number) => !!(bits[i >> 3] & (1 << (i & 7)))
const count = ref(selectedCount(props.bits))
const size = 1000
const page = ref(0), query = ref(''), desc = ref(false)
const rows = shallowRef<Entry[]>([])
const visible = computed(() => project(rows.value, query.value, desc.value))
const list = ref<HTMLElement>()
const active = ref(0), top = ref(0), height = ref(400)
const rowHeight = 36
const start = computed(() => Math.max(0, Math.floor(top.value / rowHeight) - 4))
const windowRows = computed(() => visible.value.slice(start.value, start.value + Math.ceil(height.value / rowHeight) + 9))
const pending = ref(false), error = ref('')
const pages = new RecentPages()
let generation = 0
let disconnected = false
let applying = false
let locked = false
let observer: ResizeObserver
let anchor = 0
let drag: { pointer: number; last: number; value: boolean } | undefined
const revision = ref(0)
function set(i: number, value: boolean) {
  count.value += change(bits, i, value)
  revision.value++
}
function range(a: number, b: number, value: boolean) {
  const delta = changeRange(bits, visible.value, a, b, value)
  if (delta) {
    count.value += delta
    revision.value++
  }
}
function reset() {
  drag = undefined
  anchor = active.value = top.value = 0
  if (list.value) list.value.scrollTop = 0
}
function invalidate() {
  generation++
  drag = undefined
  pages.clear()
  rows.value = []
  pending.value = true
}
function expire(message: string) {
  invalidate()
  locked = true
  error.value = message + ' Close and reopen batch selection.'
}
function connection(event: Event) {
  if (locked) return
  const state = (event as CustomEvent).detail.state
  if (state === 'hide') {
    if (!disconnected) return
    disconnected = pending.value = false
    void request(page.value)
  } else {
    disconnected = true
    if (applying) expire('Selection outcome unknown.')
    else {
      invalidate()
      error.value = 'Connection interrupted. Waiting to verify the directory.'
    }
  }
}
async function request(next: number | 'apply') {
  if (pending.value) return
  const ticket = ++generation
  pending.value = true
  applying = next === 'apply'
  drag = undefined
  error.value = ''
  try {
    if (next === 'apply') {
      const accepted = await props.bridge.invokeMethodAsync('ApplyDirectoryV1', props.revision, bits)
      if (ticket === generation && !accepted) expire('Selection expired.')
    } else {
      let result = pages.get(next)
      if (!result) {
        const data = await props.bridge.invokeMethodAsync('DirectoryPageV2', props.revision, next)
        if (ticket !== generation) return
        if (!data) return expire('Directory changed.')
        result = entries(data)
      }
      pages.visit(next, result)
      rows.value = result
      page.value = next
      reset()
    }
  } catch {
    if (ticket === generation) expire(applying ? 'Selection outcome unknown.' : 'Cannot verify directory.')
  } finally {
    if (ticket === generation) applying = pending.value = false
  }
}
function filterKey(event: KeyboardEvent) {
  if (event.isComposing || (event.key !== 'Enter' && event.key !== 'Escape')) return
  event.preventDefault()
  event.stopPropagation()
  if (event.key === 'Escape') {
    query.value = ''
    reset()
  }
  list.value?.focus({ preventScroll: true })
}
function key(event: KeyboardEvent) {
  if (event.key === 'Escape' && query.value) {
    filterKey(event)
    return
  }
  if (pending.value || !visible.value.length) return
  if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 'a') {
    event.preventDefault()
    range(0, visible.value.length - 1, true)
    return
  }
  const i = active.value
  const last = visible.value.length - 1
  const step = Math.max(1, Math.floor(height.value / rowHeight))
  const target: Record<string, number> = { ArrowUp: i-1, ArrowDown: i+1, Home: 0, End: last,
    PageUp: i-step, PageDown: i+step, ' ': i }
  if (!Object.hasOwn(target, event.key)) return
  event.preventDefault()
  active.value = Math.max(0, Math.min(last, target[event.key]))
  if (event.shiftKey) range(anchor, active.value, true)
  else {
    anchor = active.value
    if (event.key === ' ') toggle(i)
  }
  const el = list.value!
  const y = active.value * rowHeight
  if (y < el.scrollTop) el.scrollTop = y
  else if (y + rowHeight > el.scrollTop + el.clientHeight) el.scrollTop = y + rowHeight - el.clientHeight
  top.value = el.scrollTop
}
function toggle(i: number) {
  if (pending.value) return
  anchor = active.value = i
  const id = visible.value[i].index
  set(id, !checked(id))
}
function down(e: PointerEvent, i: number) {
  if (pending.value || e.button !== 0 || e.pointerType === 'touch') return
  list.value!.focus({ preventScroll: true })
  list.value!.setPointerCapture(e.pointerId)
  if (e.shiftKey) { range(anchor, i, true); active.value = i }
  else toggle(i)
  drag = { pointer: e.pointerId, last: i, value: checked(visible.value[i].index) }
}
function move(e: PointerEvent) {
  if (!drag || drag.pointer !== e.pointerId) return
  const el = list.value!
  const i = Math.floor((e.clientY - el.getBoundingClientRect().top + el.scrollTop) / rowHeight)
  if (i < 0 || i >= visible.value.length || i === drag.last) return
  range(drag.last, i, drag.value)
  active.value = drag.last = i
}
onMounted(() => {
  observer = new ResizeObserver(() => { height.value = list.value!.clientHeight })
  observer.observe(list.value!)
  document.addEventListener('components-reconnect-state-changed', connection, true)
  void request(0)
})
onUnmounted(() => {
  document.removeEventListener('components-reconnect-state-changed', connection, true)
  invalidate()
  observer.disconnect()
})
</script>

<template>
  <div class="tools">
    <button :disabled="pending || !page" @click="request(page-1)">Previous</button>
    <span aria-live="polite" aria-atomic="true">Page {{ page+1 }} of {{ Math.ceil(total/size) }}</span>
    <button :disabled="pending || (page+1)*size >= total" @click="request(page+1)">Next</button>
    <input v-model="query" aria-label="Filter this page" placeholder="Filter this page" aria-describedby="filter-help" @input="reset" @keydown="filterKey">
    <button :aria-label="desc ? 'Sort page by name ascending' : 'Sort page by name descending'" @click="desc = !desc; reset()">Page name {{ desc ? '↓' : '↑' }}</button>
    <button :disabled="pending || !visible.length" @click="range(0,visible.length-1,true)">Select matches</button>
    <button :disabled="pending" @click="bits.fill(0); count=0; revision++">Clear all</button>
    <button :disabled="pending || !rows.length" @click="request('apply')">Apply selection</button>
  </div>
  <span id="filter-help" hidden>Enter focuses the list. Escape clears the filter and focuses the list.</span>
  <div id="key-help">Space toggles a file. Shift + arrows selects a range. Ctrl+A or ⌘A selects matches on this page.</div>
  <div role="status" aria-atomic="true">{{ error || (pending ? 'Working…' : count + ' selected across all pages · Draft only. Apply before using file actions. · ' + visible.length + ' matches on this page') }}</div>
  <div ref="list" role="listbox" aria-label="Batch file selection" aria-multiselectable="true"
    aria-describedby="key-help" aria-keyshortcuts="Control+A Meta+A" :aria-busy="pending"
    :aria-activedescendant="visible.length && active >= start && active < start + windowRows.length ? 'r'+active : undefined"
    :data-version="revision" tabindex="0" @keydown="key" @scroll="top=list!.scrollTop"
    @pointermove="move" @lostpointercapture="drag=undefined">
    <div :style="{height: visible.length * rowHeight+'px'}">
      <div v-for="(row,j) in windowRows" :key="row.index" :id="'r'+(start+j)" role="option"
        :class="{ active: active === start+j }" :aria-selected="checked(row.index)"
        :aria-posinset="start+j+1" :aria-setsize="visible.length"
        :style="{ transform: 'translateY('+start*rowHeight+'px)' }"
        @pointerdown="down($event,start+j)" @click="(!$event.detail || ($event as PointerEvent).pointerType === 'touch') && toggle(start+j)">
        <span aria-hidden="true">{{ checked(row.index) ? '☑' : '☐' }}</span> {{ row.name }}{{ row.folder ? '/' : '' }}
      </div>
    </div>
  </div>
</template>

<style>
:host {display:grid;gap:.5rem;min-height:0;grid-template-rows:auto auto auto minmax(9rem,1fr);height:100%}
.tools {display:flex;align-items:center;gap:.4rem;flex-wrap:wrap}
button,input {font:inherit;color:inherit;background:transparent;border:1px solid currentColor;border-radius:.4rem;padding:.35rem .55rem}
button:not(:disabled) {cursor:pointer}
button:disabled {opacity:.5}
[role=listbox] {overflow:auto;max-height:55vh;min-height:9rem;user-select:none}
[role=option] {line-height:36px;height:36px;white-space:pre;width:max-content;min-width:100%;cursor:pointer}
[aria-selected=true],button:hover {background:rgba(var(--color-accent-rgb,80,155,220),.2)}
:focus .active {outline:2px solid currentColor;outline-offset:-2px}
</style>
