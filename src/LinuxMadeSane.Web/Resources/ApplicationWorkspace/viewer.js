'use strict';
const $ = (s) => document.querySelector(s);
const ce=document.querySelector('meta[name=ce-view]');
const args = new URLSearchParams(location.search);
const id = args.get('id'),
  codec = ce?.dataset.codec || args.get('codec') || 'stock';
const slot = 'lab-' + id;
if (location.hash.length > 1) sessionStorage.setItem(slot, location.hash.slice(1));
history.replaceState(null, '', location.pathname + location.search);
let ticket = ce?null:sessionStorage.getItem(slot);
const endpoint = ce?'wss://'+location.host+location.pathname+'/socket':'ws://' + location.host + '/view/' + id + '?codec=' + codec;
const screenView = $('main'),
  stage = $('#stage'),
  info = $('#info');
let hello, send, parser, scale;
window.painted = 0;
const viewport = $('#viewport'), sizing = $('#sizing');
let resizing, timer, firstFrame = true;
let pending, controlTimeout, resizeTimeout, feedback='', active=document.hasFocus(), releasing=false;
function notice(text) {
  feedback=text;
  if (ce && info.textContent!==text) info.textContent=text;
}
function visibleWindow() {
  return active && !document.hidden && !!hello && !!window.sample && stage.style.visibility==='visible';
}
function interactive() {
  return visibleWindow() && window.sample.owned && !releasing;
}
// One explicit focus request per activation, never a background polling race.
// The host serialises a take before any following event, verifies the foreground
// and generation for each event, and drops events if Windows refused activation.
function activate() {
  if (!visibleWindow() || pending || interactive()) return;
  releasing=false;
  pending={rejected:window.sample.rejected};
  notice('');
  route('take');
  controlTimeout=setTimeout(()=>{
    if (!pending) return;
    pending=undefined;
    notice('Windows did not respond. Click the app to retry.');
  },3000);
}
function deactivate() {
  resetPointer();
  active=false;
  clearTimeout(timer);
  clearTimeout(controlTimeout);
  if (hello && !releasing) route('release');
  pending=undefined;
  releasing=true;
  notice('');
}
function focusApp() {
  if (document.hidden) return;
  active=true;
  if (document.activeElement===document.body) screenView.focus({preventScroll:true});
  activate();
}
function appInput(op,...args) {
  if (!visibleWindow()) return;
  activate();
  if (interactive() || pending) route(op,...args);
}
// One selector per viewer. Child IDs are short-lived opaque ordinals from this stream.
const family=document.createElement('select');
family.id='application-window';
family.setAttribute('aria-label','Application window');
family.title='Switch windows within this application';
family.hidden=true;
sizing.before(family);
let familyKey;
function showFamily(windows){
  const ids=windows?.dialogs;
  if(!Array.isArray(ids)||!ids.length){
    family.hidden=true;familyKey=undefined;return;
  }
  const signature=JSON.stringify(windows);
  if(signature===familyKey)return;
  familyKey=signature;
  const root=new Option('Main window','0');
  root.disabled=!windows.main;
  family.replaceChildren(root);
  for(const id of ids.slice(0,16)){
    if(Number.isSafeInteger(id)&&id>0)family.add(new Option('Dialog '+id,String(id)));
  }
  family.value=String(windows.current);
  family.disabled=family.options.length<2;
  family.hidden=false;
}
family.onchange=()=>{
  if(!window.sample?.windows)return;
  const id=family.value;
  family.value=String(window.sample.windows.current);
  route('take','window',id);
  screenView.focus();
};
if (ce) {
  if(ce.dataset.admin==='1') info.textContent='Approve the Windows prompt on the PC or in Remote Desktop.';
  $('#codec').hidden = true;
  document.title = $('#name').textContent = ce.dataset.label;
  $('#name').title = ce.dataset.machine;
}
function fit() {
  if (!hello || !viewport.clientWidth || !viewport.clientHeight) return;
  const w=viewport.clientWidth, h=viewport.clientHeight;
  scale = Math.min(w / hello.w, h / hello.h);
  screenView.style.width = hello.w * scale + 'px';
  screenView.style.height = hello.h * scale + 'px';
  stage.style.width = hello.w+'px';
  stage.style.height = hello.h+'px';
  stage.style.transform = 'scale(' + scale + ')';
}
function requestSize() {
  clearTimeout(timer);
  if (sizing.value!=='native' || !hello?.resizable || hello.modal || !interactive()) return;
  const generation=hello.g;
  timer=setTimeout(()=>{
    if (generation!==hello?.g || !interactive() || sizing.value!=='native') return;
    const w=viewport.clientWidth & ~1, h=viewport.clientHeight & ~1;
    if (w<320 || h<200) { notice('Enlarge this window to resize the app.'); return; }
    if (Math.abs(w-hello.w)<3 && Math.abs(h-hello.h)<3) { notice(''); return; }
    resizing = generation;
    clearTimeout(resizeTimeout);
    notice('');
    resizeTimeout=setTimeout(()=>{
      resizing=undefined;
      if (interactive() && sizing.value==='native') notice('Windows kept the current size. Try a smaller window.');
    },1800);
    route('resize',Math.min(w,3840),Math.min(h,2160));
  },300);
}
new ResizeObserver(()=>{fit();requestSize()}).observe(viewport);
sizing.onchange=()=>{
  fit();
  clearTimeout(resizeTimeout);
  resizing=undefined;
  notice('');
  screenView.focus({preventScroll:true});
  focusApp();
  requestSize();
};
function controls() {
  sizing.querySelector('[value=native]').hidden=!hello?.resizable || !!hello.modal;
  sizing.disabled=!hello?.resizable || !!hello.modal || !window.sample;
  sizing.title=hello?.resizable && !hello.modal?'Match the Windows application to this window':'Only display scaling is available for this window';
  if (!hello?.resizable || hello.modal) sizing.value='fit';
}
function pause(reason) {
  resetPointer();
  clearTimeout(timer);
  clearTimeout(controlTimeout);
  clearTimeout(resizeTimeout);
  pending=resizing=undefined;
  releasing=false;
  feedback='';
  window.sample = hello = null;
  showFamily(null);
  sizing.disabled=true;
  stage.style.visibility = 'hidden';
  info.textContent = reason;
}
function recordPaint() {
  window.painted++;
  window.lastDraw = performance.now();
  if (hello && stage.style.visibility!=='visible') {
    stage.style.visibility='visible';
    if (window.sample) activate();
  }
}
// Play the paired application's 10 ms Opus frames through Voxl's decoder and
// jitter buffer. Only a user gesture creates an AudioContext. No microphone.
const sound=$('#sound');
let playback, muted=false;
function soundLabel(text, on=false) {
  sound.textContent=text;
  sound.setAttribute('aria-pressed',String(on));
}
function stopSound(reason='Sound off') {
  const player=playback;
  playback=undefined;
  if (player) {
    if (player.connected) {
      if (codec==='png') send?.('au,0');
      else player.decoder.postMessage({t:'audioPort',port:null});
    }
    if (codec==='png') player.decoder?.terminate();
    player.node?.disconnect();
    player.context.close().catch(()=>{});
  }
  soundLabel(reason);
}
async function startSound() {
  if (playback || !hello?.audio || sound.disabled) return;
  const player={};
  try {
    player.context=new AudioContext({sampleRate:48000,latencyHint:'interactive'});
    playback=player;
    soundLabel('Starting…');
    await player.context.resume();
    const supported=await AudioDecoder.isConfigSupported({codec:'opus',sampleRate:48000,numberOfChannels:2});
    if (!supported.supported) throw Error();
    await player.context.audioWorklet.addModule('audio.js?v=1');
    if (playback!==player) return;
    player.node=new AudioWorkletNode(player.context,'pcm-player',{outputChannelCount:[2]});
    player.node.connect(player.context.destination);
    const channel=new MessageChannel();
    player.node.port.postMessage({port:channel.port2},[channel.port2]);
    player.decoder=codec==='png' ? new Worker('worker.js?v=5') : worker;
    player.decoder.postMessage({t:'audioPort',port:channel.port1},[channel.port1]);
    player.connected=true;
    if (codec==='png') send('au,1');
  } catch {
    if (!player.context || playback===player) {
      muted=true;
      stopSound('Sound unavailable');
    }
  }
}
function mediaGesture(){
  if (!muted && hello?.autoSound) startSound();
}
sound.onclick=()=>{
  muted=!!playback;
  if (muted) stopSound(); else startSound();
  screenView.focus({preventScroll:true});
};
addEventListener('pagehide',()=>stopSound());
function message(m) {
  if (m.t === 'hello') {
    const resized=resizing!==undefined && !m.modal;
    pause('Waiting for frame');
    if(resized) resizing=m.g;
    retries=0;hello = window.geometry = m;
    sound.hidden=!m.audio;
    sound.disabled=!window.AudioDecoder || !window.AudioWorkletNode || !window.AudioContext;
    if (!m.audio || sound.disabled) stopSound('Sound unavailable');
    $('#name').textContent = document.title = (ce?.dataset.label || m.name) + (m.modal ? ' · Dialog' : '');
    controls();
    if(firstFrame) { firstFrame=false; window.lmsAppWindows?.changed(); }
    fit();
  }
  if (m.t === 'paint') recordPaint();
  if (m.t === 'state' && hello) {
    if (m.g!=null && m.g!==hello.g) return;
    const previous=window.sample;
    window.sample=m;
    if (playback?.connected) {
      if (m.sound==='on') soundLabel('Sound on',true);
      if (m.sound==='unavailable') {
        muted=true;
        stopSound('Sound unavailable');
      }
    }
    showFamily(m.windows);
    if (previous?.owned && !m.owned) resetPointer();
    if (!m.owned) releasing=false;
    if (m.owned && (!active || document.hidden) && !releasing) deactivate();
    const owned=m.owned && !releasing;
    if (pending && (owned || m.rejected>pending.rejected)) {
      clearTimeout(controlTimeout);
      pending=undefined;
      if (!owned) notice('Windows refused focus. Select the app in Remote Desktop and retry.');
    }
    if (owned && !previous?.owned) {
      notice('');
      if (resizing!==hello.g) requestSize();
    }
    if (!previous) {
      resizing=undefined;
      if (active && document.activeElement===document.body) screenView.focus({preventScroll:true});
      activate();
    }
    controls();
    stage.style.cursor = m.cursor;
    const details = codec+' · '+m.frames+' frames · '+Math.round(m.bytes/1024)+' KiB';
    info.title=details;
    const label=ce ? feedback : details;
    if(info.textContent!==label)info.textContent=label;
  }
  if (m.t === 'paused') { stopSound(); pause('Paused · restore or check the native window'); }
  if (m.t === 'status' && m.s === 'closed') interrupted();
  if (m.t === 'log') console.warn(m.s);
}
function png() {
  const socket = new WebSocket(endpoint, ['windowlab', ticket]);
  socket.binaryType = 'arraybuffer';
  send = (d) => {
    if (socket.readyState === 1) socket.send(d);
  };
  socket.onclose = () => {
    interrupted();
    if(!ce)setTimeout(png, 1000);
  };
  socket.onmessage = (e) => {
    if (typeof e.data !== 'string') {
      if (new Uint8Array(e.data)[0]===2) {
        playback?.decoder?.postMessage({t:'audioPacket',data:e.data},[e.data]);
        return;
      }
      return parser.receive(new TextDecoder().decode(e.data));
    }
    const m = JSON.parse(e.data);
    message(m);
    if (m.t !== 'hello') return;
    const tunnel = new Guacamole.Tunnel(),
      client = new Guacamole.Client(tunnel);
    parser = new Guacamole.Parser();
    tunnel.connect = tunnel.disconnect = () => {};
    tunnel.sendMessage = (op, seq) => {
      if (op === 'sync' && m === hello) {
        recordPaint();
        send('a,' + m.g + ',' + seq);
      }
    };
    client.connect('');
    parser.oninstruction = (op,argv) => {
      if(!['size','copy','img','blob','end','sync'].includes(op) ||
         (op==='img' && argv[3]!=='image/png') ||
         (op==='size' && ! (argv[0]==='0' && +argv[1]===m.w && +argv[2]===m.h))) {
        socket.close();return;
      }
      tunnel.oninstruction(op,argv);
    };
    stage.replaceChildren(client.getDisplay().getElement());
  };
}
$('#codec').value = codec;
$('#codec').onchange = (e) => {
  args.set('codec', e.target.value);
  location.search = args.toString();
};
let retries=0,worker;
function interrupted(){
    stopSound();
    pause('Disconnected · retrying');
    if(!ce)return;
    worker?.terminate();
    worker=send=undefined;
    if(ce.dataset.admin==='1'){pause('Administrator session ended. Return to Workspace to launch again.');return;}
    if(++retries>4){pause('Window unavailable · check the host or close the other view, then reload');return}
    setTimeout(start,Math.min(5000,1000*retries));
}
async function start(){
if(ce){
    $('#codec').disabled=true;
    try{
        const result=await fetch(location.pathname+'/ticket',{method:'POST',headers:{RequestVerificationToken:ce.content},redirect:'error'});
        if(result.status===409){interrupted();return}
        if(!result.ok){pause('Access ended · return to Application Workspace');return}
        ticket=await result.text();
    }catch{interrupted();return}
}
if (!ticket) pause('Use a private link from the host');
else if (codec === 'png') png();
else if (!window.VideoDecoder) pause('WebCodecs unavailable · select Guacamole PNG');
else {
  if(ce)stage.replaceChildren(document.createElement('canvas'));
  worker = new Worker('worker.js?v=5');
  const canvas = $('canvas').transferControlToOffscreen();
  worker.onmessage = (e) => message(e.data);
  worker.postMessage({ t: 'init', canvas, url: endpoint + '#' + ticket, presentToMain: false }, [canvas]);
  send = (d) => worker.postMessage({ t: 'send', d });
}
}
function route(op, ...args) {
  if (hello && send) send([op, hello.g, ...args].join(','));
}
addEventListener('blur',deactivate);
addEventListener('focus',focusApp);
document.addEventListener('visibilitychange',()=>{
  if (document.hidden) deactivate();
  else if (document.hasFocus()) focusApp();
});
screenView.onfocus=focusApp;
screenView.onkeydown = (e) => {
  if (!visibleWindow() || e.isComposing || e.metaKey || e.altKey) return;
  e.preventDefault();
  mediaGesture();
  const code = e.key === 'Enter' && e.code !== 'NumpadEnter' ? 'Enter' : e.code;
  if (e.ctrlKey) appInput('key', code, e.shiftKey ? 'cs' : 'c');
  else if (e.key.length === 1) appInput('text', e.key.charCodeAt(0));
  else if (!['Shift', 'Control'].includes(e.key)) appInput('key', code, e.shiftKey ? 's' : 'n');
};
function point(e, clamp=false) {
  const r = screenView.getBoundingClientRect();
  if (!visibleWindow() || !r.width || !r.height) return;
  const x=Math.floor((e.clientX-r.left)*hello.w/r.width);
  const y=Math.floor((e.clientY-r.top)*hello.h/r.height);
  if (!clamp && (x<0 || y<0 || x>=hello.w || y>=hello.h)) return;
  return [Math.max(0, Math.min(hello.w-1, x)), Math.max(0, Math.min(hello.h-1, y))];
}
let held, lastMove=0, scrollTimer, scrollPoint, horizontal=0, vertical=0;
function finishPointer(pos) {
  if (!held) return;
  const {id,button}=held;
  held=undefined;
  if (screenView.hasPointerCapture(id)) screenView.releasePointerCapture(id);
  // Always release, even outside the picture. Never request focus on release.
  route('lift', ...(pos || [-1,-1]), button);
}
function resetPointer() {
  finishPointer();
  clearTimeout(scrollTimer);
  scrollTimer=scrollPoint=undefined;
  horizontal=vertical=0;
}
screenView.oncontextmenu = screenView.onauxclick = e=>e.preventDefault();
screenView.onpointerdown = e=>{
  if (!e.isPrimary || held || e.button<0 || e.button>4) return;
  screenView.focus({preventScroll:true});
  focusApp();
  if (e.button===0) mediaGesture();
  if (!hello?.pointer) return;
  e.preventDefault();
  const pos=point(e);
  if (!pos) return;
  flushScroll();
  screenView.setPointerCapture(e.pointerId);
  held={id:e.pointerId,button:e.button};
  const mods=(e.ctrlKey || e.metaKey ? 'c' : '')+(e.shiftKey ? 's' : '');
  appInput('press',...pos,e.button,mods || 'n');
};
screenView.onpointermove = e=>{
  if (!e.isPrimary || (held && held.id!==e.pointerId)) return;
  if (held && !(e.buttons & [1,4,2,8,16][held.button])) return finishPointer();
  const now=performance.now();
  if (now-lastMove < (held ? 16 : 32)) return;
  const pos=point(e,!!held);
  if (pos && (interactive() || (held && pending))) {
    route('move',...pos);
    lastMove=now;
  }
};
screenView.onpointerup = e=>{
  if (held?.id===e.pointerId) finishPointer(point(e,true));
};
screenView.onlostpointercapture = screenView.onpointercancel = e=>{
  if (held?.id===e.pointerId) finishPointer();
};
// During a rolling upgrade older clients only understand atomic left clicks.
screenView.onclick = e=>{
  if (hello?.pointer) return;
  const pos=point(e);
  if (pos) appInput('click',...pos);
};
// Preserve fractional trackpad input, coalescing bursts to bound relay traffic.
// Windows wheel units are 120 per notch (roughly three lines).
function flushScroll() {
  clearTimeout(scrollTimer);
  scrollTimer=undefined;
  if (!scrollPoint) return;
  const x=Math.trunc(horizontal), y=Math.trunc(vertical);
  horizontal-=x; vertical-=y;
  if (x || y) route('wheel',...scrollPoint,y,x);
}
screenView.addEventListener('wheel',e=>{
  e.preventDefault();
  const pos=point(e);
  if (!pos || e.ctrlKey || e.metaKey) return;
  if (!hello.pointer) {
    if (e.deltaY) appInput(e.deltaY>0?'down':'up',...pos);
    return;
  }
  screenView.focus({preventScroll:true});
  activate();
  const units=[1.2,40,960][e.deltaMode] || 1.2;
  const sideways=e.shiftKey && !e.deltaX;
  const limit=n=>Math.max(-1200,Math.min(1200,n));
  horizontal=limit(horizontal+units*(sideways?e.deltaY:e.deltaX));
  if (!sideways) vertical=limit(vertical-units*e.deltaY);
  scrollPoint=pos;
  scrollTimer ??= setTimeout(flushScroll,16);
},{passive:false});
start();
