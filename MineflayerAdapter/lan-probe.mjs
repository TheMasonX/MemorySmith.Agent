import mineflayer from 'mineflayer'
import { setTimeout as delay } from 'node:timers/promises'

const [port, ...requests] = process.argv.slice(2)
if (!Number.isInteger(Number(port)) || Number(port) < 1 || Number(port) > 65535 || !requests.length) {
  throw new Error('Usage: node lan-probe.mjs PORT "Leo, status" [more messages...]')
}
const client = mineflayer.createBot({ host: '127.0.0.1', port: Number(port), username: 'LanTester' })
const timeout = setTimeout(() => { process.exitCode = 1; client.quit() }, 30000 + requests.length * 20000)
client.on('messagestr', message => console.log(message))
client.on('end', () => clearTimeout(timeout))
client.once('spawn', async () => {
  try {
    await delay(2000)
    if (!client.players.Leo) throw new Error('Leo is offline')
    const observe = () => console.log('Leo', client.players.Leo?.entity?.position, 'tester', client.entity.position)
    observe()
    for (const request of requests) {
      client.chat(request)
      await delay(8500)
      observe()
    }
  } finally {
    client.quit()
  }
})
