const construction = /(?:_planks|_slab|_stairs|_fence|_door|_trapdoor|_pane|_bricks|_wall|_bed|_wool)$|^(?:glass|chest|torch|crafting_table|furnace|lantern|bricks)$/;

// Verify again at dig time. The terrain or the bot's footing may have changed
// while the pathfinder was running.
export function canHarvest(bot, pos, salvage = false) {
  const feet = bot.entity.position.floored();
  if (feet.x === pos.x && feet.z === pos.z && pos.y < feet.y) return false;
  const name = bot.blockAt(pos)?.name;
  if (salvage && name && (name.endsWith('_planks') || name.endsWith('_log') ||
      name.endsWith('_stem') || name==='cobblestone')) return true;
  if (!name || construction.test(name)) return false;
  if (name === 'dirt' || name === 'grass_block') {
    return bot.blockAt(pos.offset(0, 1, 0))?.boundingBox === 'empty';
  }
  if (!name.endsWith('_log') && !name.endsWith('_stem')) return true;

  // Refuse timber in structures. Look along the trunk for a canopy and
  // reject finished materials even when leaves are part of a nearby garden.
  let canopy = false;
  for (let y = -1; y <= 12; y++) {
    const center = bot.blockAt(pos.offset(0, y, 0))?.name;
    if (!center || construction.test(center)) return false;
    if (center.endsWith('_leaves') || center.endsWith('_wart_block')) canopy = true;
    if (y > 0 && center !== name) break;
    for (const [dx, dz] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
      const side = bot.blockAt(pos.offset(dx, y, dz))?.name;
      if (!side || construction.test(side)) return false;
      if (side.endsWith('_leaves') || side.endsWith('_wart_block')) canopy = true;
    }
  }
  return canopy;
}
