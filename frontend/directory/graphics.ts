// Copyright (c) 2026 LMS Developer. See LICENSE.md.
import RFB from '@novnc/novnc'
import { prepare, typeCharacter } from './guestKeys'

function openConsole(target: HTMLElement, status: HTMLElement, reconnect: HTMLButtonElement) {
  window.opener = null
  const guest = target.dataset.vmConsole
  if (!guest || location.protocol !== 'https:') return
  const path = '/api/virtualisation/' + encodeURIComponent(guest) + '/graphics'
  const url = new URL(path, location.origin)
  url.protocol = 'wss:'
  const button = (id: string) => document.querySelector<HTMLButtonElement>('#vm-' + id)!
  const forceStop = button('force-stop')
  let stopping = false
  const paste = button('paste'), reset = button('reset'), confirm = button('confirm-reset')
  const eject = button('eject'), ejectPanel = document.getElementById('vm-eject-panel')!
  const send = button('send'), cancel = button('cancel-paste')
  const pastePanel = document.getElementById('vm-paste-panel')!
  const resetPanel = document.getElementById('vm-reset-panel')!
  const input = document.querySelector<HTMLTextAreaElement>('#vm-text')!
  const layout = document.querySelector<HTMLSelectElement>('#vm-map')!
  const help = document.getElementById('vm-paste-help')!
  const storageKey = 'lms.vm.keyboard.' + guest
  try { layout.value = localStorage.getItem(storageKey) || '' } catch { /* Storage may be blocked. */ }
  const normal = 'Connected for up to 10 minutes. Sign out before closing.'
  let active: RFB | undefined
  let generation = 0, typing = false, ready = false
  function closeTools(message = normal) {
    generation++
    typing = false
    input.value = ''
    input.disabled = layout.disabled = false
    pastePanel.hidden = ejectPanel.hidden = resetPanel.hidden = true
    target.inert = false
    paste.disabled = eject.disabled = forceStop.disabled = reset.disabled = !ready
    status.textContent = message
    if (ready) active?.focus()
  }
  function validate() {
    send.disabled = true
    if (!active?._qemuExtKeyEventSupported) {
      help.textContent = 'This display cannot send physical keys. Reconnect and try again.'
      return
    }
    if (layout.value !== 'tty' && active._remoteCapsLock) {
      help.textContent = 'Turn Caps Lock off in the VM before pasting.'
      return
    }
    try {
      const { lines } = prepare(input.value, layout.value)
      const advice = layout.value === 'tty' ? 'Use only at a Linux text console (tty), outside the desktop.'
        : 'Match the VM keyboard and turn Caps Lock off.'
      help.textContent = advice + (lines > 1 ? ' Sending these ' + lines + ' lines may run commands. The last line waits for Enter.'
        : ' Press Enter in the guest when ready.')
      send.disabled = false
    } catch (error) { help.textContent = (error as Error).message }
  }
  function showPaste(text: string) {
    if (!ready || paste.disabled) return
    generation++
    status.textContent = normal
    paste.disabled = eject.disabled = forceStop.disabled = reset.disabled = target.inert = true
    pastePanel.hidden = false
    input.value = text
    input.focus()
    validate()
  }
  paste.onclick = async () => {
    showPaste('')
    const request = generation
    try {
      const text = await navigator.clipboard.readText()
      if (generation === request && !input.value && !typing) {
        input.value = text
        validate()
      }
    } catch { /* The focused field also accepts native paste without permission. */ }
  }
  input.oninput = () => { generation++; validate() }
  layout.onchange = () => {
    try { localStorage.setItem(storageKey, layout.value) } catch { /* Session only. */ }
    validate()
  }
  target.addEventListener('paste', e => {
    e.preventDefault()
    showPaste(e.clipboardData?.getData('text/plain') ?? '')
  })
  // Let the browser paste into the review field instead of typing the shortcut in the guest.
  target.addEventListener('keydown', e => {
    if (e.code !== 'KeyV' || !(e.metaKey || (e.ctrlKey && e.shiftKey)) || paste.disabled) return
    e.stopImmediatePropagation()
    for (const [key, code] of [[0xffeb, 'MetaLeft'], [0xffec, 'MetaRight'], [0xffe3, 'ControlLeft'],
      [0xffe4, 'ControlRight'], [0xffe1, 'ShiftLeft'], [0xffe2, 'ShiftRight']] as const) active?.sendKey(key, code, false)
    showPaste('')
  }, true)
  cancel.onclick = () => closeTools(typing ? 'Stopped. Check what reached the VM before sending more.' : normal)
  window.addEventListener('blur', () => { if (typing) cancel.click() })
  window.addEventListener('keydown', e => {
    if (e.key === 'Escape' && (!pastePanel.hidden || !ejectPanel.hidden || !resetPanel.hidden)) {
      e.preventDefault()
      e.stopImmediatePropagation()
      if (!pastePanel.hidden) cancel.click()
      else closeTools()
    }
  }, true)
  send.onclick = async () => {
    const rfb = active
    if (!ready || !rfb || typing || pastePanel.hidden) return
    validate()
    if (send.disabled) return
    const mode = layout.value
    const { text } = prepare(input.value, mode)
    const request = ++generation
    typing = input.disabled = layout.disabled = send.disabled = true
    input.value = ''
    cancel.focus()
    let count = 0
    try {
      for (const c of text) {
        if (request !== generation || active !== rfb) return
        typeCharacter(rfb, mode, c)
        help.textContent = 'Sending text… ' + (count += c.length) + ' / ' + text.length
        await new Promise(resolve => setTimeout(resolve, c === '\n' ? 100 : mode === 'tty' ? 48 : 24))
      }
      if (request === generation) closeTools('Text sent. Check the guest before pressing Enter.')
    } catch { if (request === generation) closeTools('Paste interrupted. Check the guest before retrying.') }
  }
  forceStop.onclick = async () => {
    if (!ready || forceStop.disabled || stopping) return
    stopping = true
    target.inert = paste.disabled = eject.disabled = forceStop.disabled = reset.disabled = true
    status.textContent = 'Turning off the VM…'
    const request = ++generation
    let message = 'Check the VM status before trying again.'
    try {
      const token = resetPanel.querySelector<HTMLInputElement>('input[name="__RequestVerificationToken"]')!
      const response = await fetch(path + '/force-stop', { method: 'POST', redirect: 'error', headers: {
        RequestVerificationToken: token.value, 'X-LMS-Display': url.searchParams.get('connection')!
      } })
      if (response.status === 202) message = 'Power off requested. Check Virtualisation for the result.'
      if (response.status === 403 || response.status === 400) message = 'Access expired. Open the console again.'
      if (response.status === 409) message = 'VM busy or changed. Check Virtualisation.'
    } catch { /* Never repeat a power action automatically. */ }
    if (request !== generation) return
    stopping = false
    closeTools(message)
  }
  function control(action: 'reset' | 'eject', tool: HTMLButtonElement, panel: HTMLElement, submit: HTMLButtonElement) {
    const isEject = action === 'eject'
    const dismiss = button('cancel-' + action)
    tool.onclick = () => {
      target.inert = paste.disabled = eject.disabled = forceStop.disabled = reset.disabled = true
      panel.hidden = submit.disabled = false
      dismiss.focus()
    }
    dismiss.onclick = () => closeTools()
    submit.onclick = async () => {
      if (!ready || panel.hidden || submit.disabled) return
      const request = ++generation
      submit.disabled = panel.hidden = true
      status.textContent = isEject ? 'Ejecting media…' : 'Requesting reset…'
      let message = 'Check the VM and operation history before trying again.'
      try {
        const token = resetPanel.querySelector<HTMLInputElement>('input[name="__RequestVerificationToken"]')!
        const response = await fetch(path + '/' + action, { method: 'POST', redirect: 'error', headers: {
          RequestVerificationToken: token.value, 'X-LMS-Display': url.searchParams.get('connection')!
        } })
        if (response.status === 202) message = isEject ? 'Eject requested. Check Virtualisation for the result.' : 'Reset requested. Watch the VM restart.'
        if (response.status === 403 || response.status === 400) message = 'Access expired. Open the console again.'
        if (isEject && response.status === 409) message = 'Check for a mounted disc. If the guest is using it, shut down the VM and eject from Overview.'
        if (isEject && response.status === 204 && request === generation) {
          eject.hidden = true
          message = 'Media ejected. The VM disk and image file are unchanged.'
        }
      } catch { /* Never replay a request when its outcome is uncertain. */ }
      if (request === generation) closeTools(message)
    }
  }
  control('reset', reset, resetPanel, confirm)
  control('eject', eject, ejectPanel, button('confirm-eject'))
  function start() {
    if (active) return
    reconnect.disabled = true
    status.textContent = 'Connecting to the guest display…'
    url.searchParams.set('connection', crypto.randomUUID())
    const rfb = new RFB(target, url.href)
    active = rfb
    rfb.scaleViewport = true
    const expiry = window.setTimeout(() => rfb.disconnect(), 10 * 60 * 1000)
    rfb.addEventListener('connect', () => {
      ready = true
      closeTools()
    })
    rfb.addEventListener('credentialsrequired', () => rfb.disconnect())
    rfb.addEventListener('disconnect', () => {
      window.clearTimeout(expiry)
      const connected = ready
      ready = false
      closeTools(stopping ? 'Display closed. Check Virtualisation for the power state.' : connected ? 'Session ended. Choose Reconnect to open the display again.'
        : 'Check that the machine is running and its console is not already open.')
      stopping = false
      target.replaceChildren()
      active = undefined
      reconnect.disabled = false
    })
  }
  reconnect.addEventListener('click', start)
  window.addEventListener('pagehide', () => { ready = false; closeTools(); active?.disconnect() })
  start()
}

const target = document.querySelector<HTMLElement>('[data-vm-console]')
const status = document.getElementById('vm-console-status')
const reconnect = document.getElementById('vm-reconnect')
if (target && status && reconnect instanceof HTMLButtonElement) openConsole(target, status, reconnect)
