// A pretend Queclink tracker (@Track text protocol, as the server reads it): reports positions, sends heartbeats, and accepts
// commands only with its password (ignores them otherwise, like the real thing)
const net = require('net')
const pad = (n) => String(n).padStart(2, '0')
const ts = (d) => `${d.getUTCFullYear()}${pad(d.getUTCMonth() + 1)}${pad(d.getUTCDate())}${pad(d.getUTCHours())}${pad(d.getUTCMinutes())}${pad(d.getUTCSeconds())}`
const luhn = (d14) => { let s = 0; for (let i = 0; i < 14; i++) { let d = +d14[i]; if (i % 2) { d *= 2; if (d > 9) d -= 9 } s += d } return d14 + ((10 - s % 10) % 10) }
const imeiFor = (n) => luhn(('86012345' + String(n).padStart(6, '0')).slice(0, 14))

class Tracker {
  constructor(imei, password, { pv = 'C30100', port = 5004 } = {}) {
    // deaf: takes commands without acknowledging them, like one out of signal
    Object.assign(this, { imei, password, pv, port, count: 0, received: [], acked: [], deaf: false })
  }
  connect() {
    return new Promise((res, rej) => {
      this.sock = net.connect(this.port, '127.0.0.1', res)
      this.sock.on('error', rej)
      let buf = ''
      this.sock.on('data', (d) => {
        buf += d.toString()
        let i
        while ((i = buf.indexOf('$')) >= 0) { const m = buf.slice(0, i + 1); buf = buf.slice(i + 1); this.onMessage(m) }
      })
    })
  }
  next() { return (this.count++ % 0x10000).toString(16).toUpperCase().padStart(4, '0') }
  send(text) { this.sock.write(text) }
  onMessage(m) {
    this.received.push(m)
    const cmd = m.match(/^AT\+(GT\w+)=([^,]*),(.*),(\w{4})\$$/)
    if (!cmd) return
    const [, type, pwd, rest, serial] = cmd
    if (pwd !== this.password || this.deaf) return   // wrong password: silently ignored
    this.acked.push(type)
    const sub = type === 'GTRTO' ? `${rest.split(',')[0] === '1' ? 'RTL' : rest.split(',')[0]},` : ''
    this.send(`+ACK:${type},${this.pv},${this.imei},,${sub}${serial},${ts(new Date())},${this.next()}$`)
  }
  fixBlock(f) { return [f.hdop ?? 1, f.speed ?? 12.3, 90, 220.5, f.lon.toFixed(6), f.lat.toFixed(6), ts(f.time), '0310', '0410', '2D4C', '0A1B2C3', '00'] }
  report(fixes, { battery = 87, prefix = '+RESP' } = {}) {
    const blocks = fixes.flatMap((f) => this.fixBlock(f))
    this.send(`${prefix}:GTFRI,${this.pv},${this.imei},,0,0,${fixes.length},${blocks.join(',')},${battery},${ts(new Date())},${this.next()}$`)
  }
  heartbeat() { const c = this.next(); this.send(`+ACK:GTHBD,${this.pv},${this.imei},,${ts(new Date())},${c}$`); return c }
  close() { this.sock?.destroy() }
}
module.exports = { Tracker, imeiFor, ts }

// From the command line: pretend to be a tracker reporting from one spot.
//   node tools/tracker-sim/sim.cjs <imei> <password> [port] [lng] [lat]
// Prints what the server sends; accepts commands with the right password.
if (require.main === module) {
  const [imei = imeiFor(1), password = 'secret', port = '5004', lng = '-81.519', lat = '41.081'] = process.argv.slice(2)
  const t = new Tracker(imei, password, { port: Number(port) })
  const origin = t.onMessage.bind(t)
  t.onMessage = (m) => { console.log('<-', m); origin(m) }
  t.connect().then(() => {
    console.log(`Connected as ${imei}`)
    const tick = () => t.report([{ lon: Number(lng), lat: Number(lat), time: new Date() }])
    tick(); setInterval(tick, 10000); setInterval(() => t.heartbeat(), 60000)
  }).catch((e) => { console.error(e.message); process.exit(1) })
}
