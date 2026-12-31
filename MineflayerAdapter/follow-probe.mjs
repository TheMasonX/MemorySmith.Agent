import mineflayer from 'mineflayer'
import { setTimeout as delay } from 'node:timers/promises'
import assert from 'node:assert/strict'

const port = Number(process.argv[2])
assert.ok(Number.isInteger(port) && port > 0 && port <= 65535)
const b = mineflayer.createBot({host:'127.0.0.1', port, username:'LanTester'})
b.on('messagestr', s => console.log(s))
const leo = () => b.players.Leo.entity.position.clone()
const distance = () => b.entity.position.distanceTo(leo())
async function walk(yaw) {
  await b.look(yaw, 0, true)
  b.setControlState('forward', true)
  await delay(3000)
  b.clearControlStates()
  await delay(2800)
  console.log('positions', b.entity.position, leo(), distance())
}
b.once('spawn', async () => {
  try {
    await delay(1500)
    b.chat('Leo, follow me')
    for (let i=0; i<20 && distance()>4; i++) await delay(1000)
    console.log('arrival distance', distance())
    assert.ok(distance() < 4)
    const start = leo()
    await walk(-Math.PI/2)
    assert.ok(leo().distanceTo(start) > 5 && distance() < 4)
    b.chat('Leo, stop')
    await delay(3000)
    const stopped = leo()
    await walk(Math.PI/2)
    assert.ok(leo().distanceTo(stopped) < 1 && distance() > 6)
    b.chat('Leo, where am I relative to you and which mobs are nearby?')
    await delay(7000)
  } finally {
    b.quit()
  }
})
