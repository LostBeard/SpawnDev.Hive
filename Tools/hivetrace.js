if (window.trace) return 'there'; window.trace = [];
const note = w => window.trace.push(Date.now() + ' ' + w), id = s => [...(s ?? '')].slice(0, 3).map(c => c.charCodeAt(0).toString(16).padStart(2, '0')).join('');
const say = d => { try { const m = JSON.parse(typeof d === 'string' ? d : new TextDecoder().decode(d)); const from = m.peer_id ? ' peer ' + id(m.peer_id) : '';
  if (m.action === 'turn_credentials') return 'turn';
  if (m.answer) return 'answer to offer ' + id(m.offer_id) + from + (m.to_peer_id ? ' for ' + id(m.to_peer_id) : '');
  if (m.offer) return 'offer ' + id(m.offer_id) + from;
  return 'announce' + from + (m.event ? ' ' + m.event : '') + (m.offers ? ' offers ' + m.offers.map(o => id(o.offer_id)).join(',') : '') + (m.complete === undefined && m.incomplete === undefined ? '' : ' room ' + ((m.complete ?? 0) + (m.incomplete ?? 0))); } catch { return 'something'; } };
let sockets = 0, links = 0;
window.WebSocket = class extends WebSocket { constructor(...a) { super(...a); const n = ++sockets; note('socket ' + n + ' new');
  for (const e of ['open', 'error', 'close']) this.addEventListener(e, () => note('socket ' + n + ' ' + e)); this.addEventListener('message', e => note('< ' + say(e.data))); }
  send(d) { note('> ' + say(d)); super.send(d); } };
window.RTCPeerConnection = class extends RTCPeerConnection { constructor(...a) { super(...a); const n = this.nr = ++links; note('link ' + n + ' new');
  for (const [e, p] of [['connectionstatechange', 'connectionState'], ['iceconnectionstatechange', 'iceConnectionState'], ['icegatheringstatechange', 'iceGatheringState'], ['signalingstatechange', 'signalingState']])
    this.addEventListener(e, () => note('link ' + n + ' ' + e.slice(0, -11) + ' ' + this[p])); this.addEventListener('datachannel', e => note('link ' + n + ' channel ' + e.channel.label)); }
  setRemoteDescription(d) { note('link ' + this.nr + ' takes ' + d.type); return super.setRemoteDescription(d); }
  close() { note('link ' + this.nr + ' closed here (' + this.connectionState + ')'); super.close(); } };
return 'set';
