import type { BaseItem } from '../api/types';
import type { ViewContext } from '../views/context';
import { resolveSeriesPlayTarget } from '../views/details/smartPlay';
import { playItem, resumeTicks } from './play';
import { clearStarting, showStarting, startingFor, startingInfo } from './starting';

/**
 * Plays any card's item: a series resumes or starts its next episode; anything else plays from its resume point.
 * Resolves false if the caller should fall back to details. A superseded request needs no fallback.
 */
export async function startPlayback(
  ctx: ViewContext,
  item: BaseItem,
  refreshWhile?: () => boolean,
): Promise<boolean> {
  const info = startingFor(ctx.client, item);
  showStarting(info);
  try {
    // A Continue Watching card can outlive its resume position, even after Home refreshes.
    if (refreshWhile) {
      try {
        item = await ctx.api.getItem(item.Id);
      } catch (error) {
        if (startingInfo() !== info) return true;
        throw error;
      }
      if (startingInfo() !== info) return true; // expired or superseded, leave the newer action alone
      if (!refreshWhile() || ctx.client.getCurrentUserId() !== ctx.userId) {
        clearStarting();
        return false;
      }
    }
    const started = await start(ctx, item);
    if (!started) clearStarting();
    return started;
  } catch (error) {
    if (startingInfo() === info) clearStarting();
    throw error;
  }
}

async function start(ctx: ViewContext, item: BaseItem): Promise<boolean> {
  if (item.Type === 'Series') {
    const userId = ctx.client.getCurrentUserId();
    const target = await resolveSeriesPlayTarget(ctx.api, item.Id);
    if (!target) return false;
    if (ctx.client.getCurrentUserId() !== userId) return false; // signed out meanwhile
    await playItem(ctx.api, ctx.client, target.episodeId, target.startTicks);
    return true;
  }
  await playItem(ctx.api, ctx.client, item, resumeTicks(item));
  return true;
}
