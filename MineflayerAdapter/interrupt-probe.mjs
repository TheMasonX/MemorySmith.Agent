import mineflayer from 'mineflayer'
import assert from 'node:assert/strict'
import { once } from 'node:events'
import { setTimeout as delay } from 'node:timers/promises'

const port = Number(process.argv[2])
assert.ok(Number.isInteger(port) && port > 0 && port <= 65535)
const bot = mineflayer.createBot({host: '127.0.0.1', port, username: 'LanTester'})
const position = () => bot.players.Leo?.entity?.position.clone()
const replies = []
bot.on('chat', (name, text) => {
  if (name === 'Leo') replies.push(text)
  console.log(name, text)
})
async function until(predicate, description) {
  for (let i = 0; i < 150; i++) {
    await delay(100)
    if (predicate()) return
  }
  throw new Error('Timed out waiting for ' + description)
}
try {
  await once(bot, 'spawn', { signal: AbortSignal.timeout(15000) })
  await until(position, 'Leo')
  await delay(1000)
  const start = position()
  const target = start.floored().offset(36, 0, 0)
  bot.chat('Leo, go to ' + target.toArray().join(' '))
  await until(() => position()?.distanceTo(start) > 4, 'movement')
  bot.chat('Leo, stop')
  await delay(2200)
  const stopped = position()
  await delay(2500)
  console.log({start, stopped, end: position()})
  assert.ok(position().distanceTo(stopped) < 0.5, 'still moving')
  assert.ok(position().distanceTo(target) > 10, 'reached target instead of stopping')
  bot.chat('Leo, go to ' + start.floored().toArray().join(' '))
  await until(() => position()?.distanceTo(start) < 2, 'return after interruption')
  await delay(2000)
  const below = start.floored().offset(0,-1,0)
  const expected = bot.blockAt(below)?.name
  assert.ok(expected)
  bot.chat('Leo, what block is at ' + below.toArray().join(' ') + '?')
  await until(() => replies.some(text => text.includes(expected)), 'verified block reply')
} finally { bot.quit() }
