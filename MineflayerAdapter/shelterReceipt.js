import { URL } from 'node:url';
import { readFileSync, writeFileSync, mkdirSync, unlinkSync } from 'node:fs';

const directory = new URL('../logs/',import.meta.url);
const file = new URL('owned-shelter.json',directory);

function key(bot) {
  return [process.env.MC_HOST,process.env.MC_PORT,bot.username,bot.game?.dimension].join('/');
}

function snapshot(bot, feet) {
  return [[1,0],[0,1],[-1,0],[0,-1]].flatMap(([x,z]) =>
    [0,1].map(y=>bot.blockAt(feet.offset(x,y,z))?.name));
}

// One short-lived receipt. A shape match alone never authorizes digging.
export function saveReceipt(bot, feet, underground) {
  if (!process.env.MC_PORT || !bot.username) return;
  try {
    mkdirSync(directory,{recursive:true});
    writeFileSync(file,JSON.stringify({key:key(bot),feet:feet.toString(),underground,
      walls:snapshot(bot,feet),roof:bot.blockAt(feet.offset(0,2,0))?.name,at:Date.now()}));
  } catch (e) { console.warn('Cannot save shelter receipt',e.message); }
}

function read(bot) {
  if (!process.env.MC_PORT || !bot.username) return;
  try {
    const record = JSON.parse(readFileSync(file,'utf8'));
    if (record.key===key(bot)) return record;
  } catch (e) { if (e.code!=='ENOENT') console.warn('Cannot read shelter receipt',e.message); }
}

export function clearReceipt(bot) {
  if (read(bot)) {
    try { unlinkSync(file); } catch (e) { console.warn('Cannot remove shelter receipt',e.message); }
  }
}

export function matchesReceipt(record, bot, feet) {
  if (!record || !Number.isFinite(record.at) || Math.abs(Date.now()-record.at)>3600000 ||
      record.feet!==feet.toString() || record.roof!==bot.blockAt(feet.offset(0,2,0))?.name) return false;
  return snapshot(bot,feet).every((name,i)=>name && name===record.walls?.[i]);
}

export function restoreReceipt(bot, remember) {
  const record = read(bot);
  if (!record) return;
  bot.waitForChunksToLoad().then(()=>{
    const feet = bot.entity.position.floored();
    if (matchesReceipt(record,bot,feet)) remember(bot,feet,record.underground);
  }).catch(e=>console.warn('Cannot restore shelter receipt',e.message));
}
