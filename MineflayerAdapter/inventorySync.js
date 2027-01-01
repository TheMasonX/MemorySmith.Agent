// Coalesce bursts of slot changes from pickups, crafting and server commands.
export function watchInventory(player, publish, delayMs = 100) {
  const inventory = player.inventory;
  let refresh;
  const changed = () => {
    if (refresh !== undefined) return;
    refresh = setTimeout(() => {
      refresh = undefined;
      publish(player);
    }, delayMs);
  };
  inventory.on('updateSlot', changed);
  player.once('end', () => {
    clearTimeout(refresh);
    inventory.removeListener('updateSlot', changed);
  });
}
