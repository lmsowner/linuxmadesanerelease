// The host element owns the listeners, even when the transport drops during navigation.
class OverviewVisibility extends HTMLElement {
    notify = () => {
        this.target?.invokeMethodAsync('SetOverviewHidden', document.hidden).catch(() => {})
    }
    reconnect = event => {
        if (event.detail.state === 'hide') this.notify()
    }
    connectedCallback() {
        document.addEventListener('visibilitychange', this.notify)
        document.addEventListener('components-reconnect-state-changed', this.reconnect, true)
        this.notify()
    }
    disconnectedCallback() {
        document.removeEventListener('visibilitychange', this.notify)
        document.removeEventListener('components-reconnect-state-changed', this.reconnect, true)
    }
}
customElements.define('lms-overview-visibility', OverviewVisibility)
export function watch(host, component) {
    if (!host?.isConnected) return
    host.target = component
    host.notify()
}
