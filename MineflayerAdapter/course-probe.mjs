import mineflayer from 'mineflayer'
import assert from 'node:assert/strict'
import { once } from 'node:events'
import { setTimeout as delay } from 'node:timers/promises'

const [port, mode] = process.argv.slice(2)
assert.ok(Number.isInteger(+port) && +port > 0 && +port <= 65535)
assert.ok(['setup', 'run', 'cleanup'].includes(mode))
const observer = mode === 'run'
const bot = mineflayer.createBot({host:'127.0.0.1', port:+port, username:observer ? 'LanTester' : 'Leo'})
const barriers = [[98,4,112,98,4,120], [101,4,112,101,5,117], [105,4,115,105,5,120]]
const material = 'cyan_wool'
function inspect([x1,y1,z1,x2,y2,z2], expected) {
  for (let x=x1;x<=x2;x++) for (let y=y1;y<=y2;y++) for(let z=z1;z<=z2;z++)
    assert.equal(bot.blockAt(bot.entity.position.clone().set(x,y,z))?.name,expected, `Unexpected block at ${x},${y},${z}`)
}
bot.on('messagestr', s=>console.log(s))
try {
  await once(bot,'spawn')
  await bot.waitForChunksToLoad()
  if (!observer) {
    assert.equal(bot.game.gameMode,'creative')
    for (const box of barriers) inspect(box, mode === 'setup' ? 'air' : material)
    for (const box of barriers) {
      const operation = mode === 'setup' ? material+' keep' : 'air replace '+material
      bot.chat('/fill '+box.join(' ')+' '+operation)
      await delay(500)
      inspect(box, mode === 'setup' ? material : 'air')
    }
  } else {
    for (const box of barriers) inspect(box,material)
    const position = () => bot.players.Leo?.entity?.position
    const trace = []
    async function walk(x) {
      bot.chat('Leo, go to '+x+' 4 116')
      for (let i=0;i<250;i++) {
        await delay(100)
        const p=position()
        if (!p) continue
        trace.push([p.x,p.y,p.z])
        if (Math.hypot(p.x-x-0.5,p.y-4,p.z-116.5)<1.8) return
      }
      throw new Error('Arrival timeout: '+JSON.stringify(position()))
    }
    await walk(96)
    await delay(3200)
    trace.length=0
    await walk(108)
    console.log('Route', trace.map(p=>p.map(n=>Math.round(n*10)/10).join(',')).join(' '))
    console.log('Finish',position(),'samples',trace.length,'highest Y',Math.max(...trace.map(p=>p[1])))
    for (const box of barriers) inspect(box,material)
    assert.ok(trace.some(([x,y,z])=>x>97 && x<100 && (y>=5 || z<112 || z>120)))
  }
} finally { bot.quit() }
