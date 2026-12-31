// Copyright (c) 2026 LMS Developer. See LICENSE.md.
declare module '@novnc/novnc' {
  export default class RFB extends EventTarget {
    constructor(target: HTMLElement, url: string)
    scaleViewport: boolean
    readonly _remoteCapsLock: boolean | null
    readonly _qemuExtKeyEventSupported: boolean
    sendKey(keysym: number, code: string, down?: boolean): void
    focus(): void
    disconnect(): void
  }
}
