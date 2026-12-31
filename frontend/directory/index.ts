import { defineCustomElement } from 'vue'
import Selector from './Selector.vue'
import type { Bridge } from './selection'

const tag = 'lms-directory-v1'
if (!customElements.get(tag)) customElements.define(tag, defineCustomElement(Selector))

export function mount(host: HTMLElement, bridge: Bridge, revision: string, total: number, bits: Uint8Array) {
  if (!host.isConnected) return
  const element = document.createElement(tag)
  Object.assign(element, { bridge, revision, total, bits })
  host.replaceChildren(element)
}
