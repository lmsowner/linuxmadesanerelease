/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

// Copyright (c) 2026 LMS Developer. See LICENSE.
// Runs only in the opaque sandbox. Its CSP blocks direct connections, scripts
// from the network, subframes, browser storage, workers and native form posts.
window.addEventListener('message', async function start(event) {
    if (event.source !== parent || !event.ports[0] || parent === window) return;
    window.removeEventListener('message', start);
    const port = event.ports[0];
    const page = event.data.page;
    let serial = event.data.start;
    let base = page.url;
    const pending = new Map();
    const encode = bytes => {
        if (bytes.length > 2 * 1024 * 1024) throw new RangeError('Request too large');
        let binary = '';
        for (let i=0; i<bytes.length; i+=8192) binary += String.fromCharCode(...bytes.subarray(i,i+8192));
        return btoa(binary);
    };
    const decode = str => Uint8Array.from(atob(str), c => c.charCodeAt(0));
    // Scripts often use location.host to construct API and WebSocket URLs.
    // Treat these as paths on the app. The server still enforces the allowlist.
    const upstream = new URL(page.url);
    const absolute = value => {
        const url = new URL(value, base);
        if (url.host === location.host && /^(https?|wss?):$/.test(url.protocol)) {
            url.host = upstream.host;
            url.port = upstream.port;
            url.protocol = url.protocol.startsWith('ws') ? upstream.protocol.replace('http','ws') : upstream.protocol;
        }
        return url.href;
    };
    const fail = () => port.postMessage({view:'failed'});
    port.onmessage = ({data}) => pending.get(data.id)?.(data);

    async function request(input, init) {
        const original = input instanceof Request ? input : null;
        const req = new Request(original || absolute(input), init);
        const Body = req.body ? encode(new Uint8Array(await req.arrayBuffer())) : null;
        return {Url:original ? absolute(req.url) : req.url, Method:req.method, Headers:Object.fromEntries(req.headers), Body};
    }

    const nativeFetch = window.fetch.bind(window);
    const proxy = async (input, init, hops = 0) => {
        const req = await request(input, init);
        if (/^(blob:|data:)/.test(req.Url)) return nativeFetch(input, init);
        const Id = ++serial;
        const signal = init?.signal ?? input?.signal;
        signal?.throwIfAborted();
        return new Promise((resolve,reject) => {
            const chunks = [];
            let info;
            function finish() {
                pending.delete(Id);
                signal?.removeEventListener('abort', cancel);
            }
            function cancel() {
                finish();
                port.postMessage({Id, Kind:'cancel'});
                reject(new DOMException('Aborted', 'AbortError'));
            }
            signal?.addEventListener('abort', cancel, {once:true});
            pending.set(Id, packet => {
                if (packet.data) chunks.push(decode(packet.data));
                if (packet.status) info = packet;
                if (!packet.done && !packet.error) return;
                finish();
                if (packet.error) return reject(new TypeError(packet.error));
                if (info.location) {
                    if (hops >= 6 || init?.redirect === 'error') return reject(new TypeError('Redirect blocked'));
                    const get = info.status === 303 || (req.Method === 'POST' && [301,302].includes(info.status));
                    return resolve(proxy(info.location, get ? {signal} : {
                        method:req.Method, headers:req.Headers, body:req.Body == null ? null : decode(req.Body), signal
                    }, hops+1));
                }
                try {
                    const empty = [204,205,304].includes(info.status) || req.Method === 'HEAD';
                    const response = new Response(empty ? null : new Blob(chunks), info);
                    Object.defineProperties(response, {url:{value:req.Url},redirected:{value:hops>0}});
                    resolve(response);
                } catch (error) { reject(error); }
            });
            port.postMessage({Id, Kind:'http', ...req});
        });
    };

    // Legacy device UIs use XHR. Keep native parsing and callbacks by delivering
    // the response from a frame-local blob. No app-supplied URL reaches native XHR.
    const NativeXHR = window.XMLHttpRequest;
    class AppXHR extends NativeXHR {
        open(method,url,async=true) {
            if (!async) throw new Error('Synchronous requests require Compatibility Mode');
            this.abort();
            this.options = {method, headers:new Headers()};
            this.address = absolute(url);
            super.open('GET','data:,');
        }
        setRequestHeader(key,value) { this.options.headers.append(key,value); }
        abort() { this.controller?.abort(); super.abort(); }
        send(body) {
            const controller = this.controller = new AbortController();
            const type = this.responseType;
            const timer = this.timeout && setTimeout(()=>controller.abort(),this.timeout);
            proxy(this.address,{...this.options,body,signal:controller.signal}).then(async response => {
                const blob = await response.blob();
                if (controller.signal.aborted) return;
                const local = URL.createObjectURL(blob);
                this.addEventListener('loadend',()=>URL.revokeObjectURL(local),{once:true});
                super.open('GET',local);
                this.responseType = type;
                this.result = response;
                super.send();
            }).catch(() => {
                this.dispatchEvent(new ProgressEvent(controller.signal.aborted?'abort':'error'));
                this.dispatchEvent(new ProgressEvent('loadend'));
            }).finally(()=>clearTimeout(timer));
        }
        get status() { return this.result?.status ?? super.status; }
        get responseURL() { return this.result?.url ?? ''; }
        getResponseHeader(name) { return this.result?.headers.get(name) ?? null; }
        getAllResponseHeaders() { return Array.from(this.result?.headers ?? [], ([k,v])=>k+': '+v+'\r\n').join(''); }
    }

    const events = ['open','message','close','error'];
    class AppSocket extends EventTarget {
        constructor(url,protocols=[]) {
            super();
            this.url = absolute(url).replace(/^http/,'ws');
            this.readyState = 0;
            this.binaryType = 'blob';
            this.bufferedAmount = 0;
            this.id = ++serial;
            const parts = [];
            let length = 0;
            pending.set(this.id, packet => {
                if (packet.connected) {
                    this.protocol = packet.protocol || '';
                    this.readyState = 1;
                    this.dispatchEvent(new Event('open'));
                } else if (packet.error || packet.closed) {
                    pending.delete(this.id);
                    this.readyState = 3;
                    if (packet.error) this.dispatchEvent(new Event('error'));
                    this.dispatchEvent(new CloseEvent('close',{code:packet.error?1006:1000}));
                } else {
                    const bytes = decode(packet.data);
                    if ((length += bytes.length) > 4*1024*1024) return this.close();
                    parts.push(bytes);
                    if (!packet.last) return;
                    const blob = new Blob(parts);
                    parts.length = length = 0;
                    const message = packet.text ? blob.text() : this.binaryType === 'arraybuffer' ? blob.arrayBuffer() : blob;
                    Promise.resolve(message).then(data=>this.dispatchEvent(new MessageEvent('message',{data})));
                }
            });
            port.postMessage({Id:this.id, Kind:'socket', Url:this.url, Protocols:[].concat(protocols)});
        }
        send(value) {
            if (this.readyState !== 1) throw new Error('Socket is not open');
            const send = bytes => port.postMessage({Id:this.id, Kind:'send', Text:typeof value === 'string', Body:encode(bytes)});
            if (value instanceof Blob) value.arrayBuffer().then(b=>send(new Uint8Array(b)));
            else if (typeof value === 'string') send(new TextEncoder().encode(value));
            else send(new Uint8Array(value.buffer ?? value, value.byteOffset, value.byteLength));
        }
        close() {
            if (this.readyState >= 2) return;
            this.readyState = 2;
            port.postMessage({Id:this.id, Kind:'cancel'});
        }
    }
    for (const name of events) Object.defineProperty(AppSocket.prototype, 'on'+name, {
        set(fn) { this.removeEventListener(name,this['_'+name]); this['_'+name]=fn; if(fn)this.addEventListener(name,fn); },
        get() { return this['_'+name]; }
    });
    for (const name of ['CONNECTING','OPEN','CLOSING','CLOSED'])
        AppSocket.prototype[name] = AppSocket[name] = WebSocket[name];

    // Fetch linked files through the same pinned service. Limit parallel reads,
    // including those initiated by large galleries or nested stylesheets.
    let reading = 0;
    const queue = [], cache = new Map();
    async function asset(url, css) {
        if (/^(data:|blob:|#)/i.test(url)) return url;
        const href = absolute(url);
        if (!cache.has(href)) cache.set(href, (async () => {
            if (reading >= 6) await new Promise(resolve => queue.push(resolve));
            reading++;
            let response, blob;
            try {
                response = await proxy(href);
                if (!response.ok) throw new Error('Resource missing');
                blob = await response.blob();
            } finally { reading--; queue.shift()?.(); }
            if (css) blob = new Blob([await styles(await blob.text(), response.url)],{type:'text/css'});
            return URL.createObjectURL(blob);
        })());
        return cache.get(href);
    }
    async function styles(text, url) {
        const matches = [...text.matchAll(/url\(\s*(['"]?)([^'")]+)\1\s*\)/gi)];
        let output = '', at = 0;
        for (const match of matches) {
            output += text.slice(at,match.index);
            try {
                const src = match[2].trim();
                if (src.startsWith('#') || src.startsWith('data:')) output += match[0];
                else if (new URL(src,url).href !== url) output += 'url("' + await asset(new URL(src,url).href,false) + '")';
            } catch { output += 'none'; }
            at = match.index + match[0].length;
        }
        return output + text.slice(at);
    }

    function navigate(url, method = 'GET', body = null) {
        port.postMessage({view:'navigate',url:absolute(url),method,body});
    }
    async function submit(form, button) {
        const fields = new FormData(form,button);
        const target = new URL(button?.getAttribute('formaction') ?? form.getAttribute('action') ?? base,base);
        if ((button?.getAttribute('formmethod') || form.method).toUpperCase() === 'GET') {
            target.search = new URLSearchParams(fields);
            navigate(target.href);
        } else {
            const data = form.enctype === 'multipart/form-data' ? fields : new URLSearchParams(fields);
            const post = await request(target.href,{method:'POST',body:data});
            port.postMessage({view:'navigate', url:post.Url, method:'POST', body:post.Body, headers:post.Headers});
        }
    }
    try {
        const response = await proxy(page.url,{method:page.method, headers:page.headers, body:page.body == null ? null : decode(page.body)});
        base = response.url;
        const text = await response.text();
        if (!response.ok && !text) throw new Error('Application unavailable');
        const doc = new DOMParser().parseFromString(text, 'text/html');
        const declared = doc.querySelector('base[href]')?.getAttribute('href');
        if (declared) base = absolute(declared);
        doc.querySelectorAll('base,meta[http-equiv],link:not([rel~=stylesheet]),iframe,object,embed').forEach(el=>el.remove());
        let incomplete = false;
        await Promise.all([...doc.querySelectorAll('script[src],link[href],img[src],input[type=image][src],style,[style]')].map(async el=>{
            const sheet = el.localName === 'link';
            const key = sheet ? 'href' : 'src';
            try {
                if (el.hasAttribute('style')) el.setAttribute('style', await styles(el.getAttribute('style'),base));
                if (el.localName === 'style') el.textContent = await styles(el.textContent,base);
                if (el.hasAttribute(key)) {
                    el.removeAttribute('srcset');
                    el.setAttribute(key, await asset(el.getAttribute(key),sheet));
                }
            } catch {
                el.removeAttribute(key);
                if (el.localName === 'script' || sheet) incomplete = true;
            }
        }));
        document.open();
        window.fetch = proxy;
        window.XMLHttpRequest = AppXHR;
        window.WebSocket = AppSocket;
        HTMLFormElement.prototype.submit = function () { submit(this).catch(fail); };
        document.addEventListener('submit',e=>{
            if (e.defaultPrevented) return;
            e.preventDefault();
            submit(e.target,e.submitter).catch(fail);
        });
        document.addEventListener('click',e=>{
            const a = e.target.closest('a[href]');
            if (!a || e.defaultPrevented) return;
            const href = a.getAttribute('href');
            e.preventDefault();
            if (href.startsWith('#')) document.getElementById(href.slice(1))?.scrollIntoView();
            else navigate(href);
        });
        window.addEventListener('error',()=>{ incomplete=true; fail(); },{once:true});
        document.write('<!doctype html>'+doc.documentElement.outerHTML);
        document.close();
        port.postMessage({view:incomplete?'failed':'ready'});
    } catch { fail(); }
});
