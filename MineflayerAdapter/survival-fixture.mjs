import mineflayer from 'mineflayer'
import assert from 'node:assert/strict'
import { once } from 'node:events'
import { setTimeout as delay } from 'node:timers/promises'
import { Vec3 } from 'vec3'

// Local flat test map. Setup and cleanup use Leo while the host is offline.
const [port, mode, variant] = process.argv.slice(2)
assert.ok(Number.isInteger(+port) && +port > 0 && +port <= 65535)
assert.ok(['setup','inspect','verify','cleanup'].includes(mode))
const observer = mode === 'inspect' || mode === 'verify'
const bot = mineflayer.createBot({host:'127.0.0.1',port:+port,username:observer?'BlockObserver':'Leo'})
const boxes = [
  [102,27,112,114,27,120,'sea_lantern'],
  [102,28,112,114,29,112,'glass'], [102,28,120,114,29,120,'glass'],
  [102,28,113,102,29,119,'glass'], [114,28,113,114,29,119,'glass'],
  [111,28,116,111,30,116,'birch_log'], [111,31,116,111,31,116,'birch_leaves[persistent=true]']
]
const builds = [
  [105,28,117,109,28,118,'oak_planks'],
  [105,28,115,105,29,115,'oak_planks'], [107,28,115,107,29,115,'oak_planks'],
  [105,30,115,107,30,115,'oak_planks']
]
if (mode === 'cleanup' || mode === 'verify') boxes.push(...builds)
if (variant === 'creative' && (mode === 'cleanup' || mode === 'verify'))
  boxes.push([112,28,118,112,28,118,'emerald_block'],[112,28,117,112,28,117,'gold_block'])
const expected = new Map()
function cells([x1,y1,z1,x2,y2,z2], check) {
  for(let x=x1;x<=x2;x++) for(let y=y1;y<=y2;y++) for(let z=z1;z<=z2;z++) check(new Vec3(x,y,z))
}
for(const box of boxes) cells(box,p=>expected.set(p.toString(),box[6].split('[')[0]))
const read = p => bot.blockAt(p)?.name
const send = async command => { bot.chat(command); await delay(450) }
bot.on('messagestr',s=>console.log(s))
try {
  await once(bot,'spawn',{signal:AbortSignal.timeout(15000)})
  await bot.waitForChunksToLoad()
  const counts = {}
  cells([102,27,112,114,32,120],p=>{
    const name = read(p)
    assert.ok(name)
    if(mode === 'verify') {
      const wanted = expected.get(p.toString())
      assert.equal(name, !wanted || (variant !== 'creative' && wanted === 'birch_log') ? 'air' : wanted,p.toString())
    }
    if(name === 'air') return
    counts[name] = (counts[name] ?? 0)+1
    if(!observer) assert.equal(name,mode==='setup'? 'air':expected.get(p.toString()),p.toString())
  })
  console.log(counts, 'Leo',bot.players.Leo?.entity?.position)
  if(!observer) {
    assert.equal(bot.game.gameMode,'creative')
    if(mode==='cleanup') {
      for (const player of Object.values(bot.players)) {
        const p=player.entity?.position
        if (p && player.entity !== bot.entity) assert.ok(p.y < 27 || p.x<102 || p.x>=115 || p.z<112 || p.z>=121)
      }
      assert.equal(read(new Vec3(108,3,116)), 'grass_block')
      for (const y of [4,5]) assert.equal(read(new Vec3(108,y,116)), 'air')
      await send('/tp @s 108.5 4 116.5')
      assert.ok(bot.entity.position.distanceTo(new Vec3(108.5,4,116.5)) < 1)
    }
    for(const box of mode==='setup'?boxes:[...boxes].reverse()) {
      const operation = mode==='setup'?box[6]+' keep':'air replace '+box[6].split('[')[0]
      await send('/fill '+box.slice(0,6).join(' ')+' '+operation)
      cells(box,p=>assert.equal(read(p),mode==='setup'?expected.get(p.toString()):'air'))
    }
    if(mode==='setup') {
      await send('/tp @s 106.5 28 116.5')
      assert.ok(bot.entity.position.distanceTo(new Vec3(106.5,28,116.5)) < 1)
    }
  }
} finally { bot.quit() }

