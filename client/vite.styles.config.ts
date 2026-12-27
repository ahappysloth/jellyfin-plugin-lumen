import { defineConfig } from 'vite';
import { target } from './vite.target.ts';

/**
 * Lumen's stylesheets besides lumen.css, each built on its own so a page downloads only the ones it uses:
 * - lumen-secondary.css: the pages in views/secondary's file (styles/secondary.css), linked with that file.
 * - lumen-charts.css: the Top charts page (styles/charts.css), linked with its file (views/charts/lazyCharts.tsx).
 * - lumen-quickconnect.css: Quick Connect's approve page and sign-in screen (styles/quickconnect.css), linked with its
 *   file (views/quickconnect/lazyQuickConnect.tsx).
 * - lumen-push.css: the notifications toggle (styles/push.css), linked with its file (views/push/lazyPush.tsx).
 * - lumen-requests.css: My requests' search, filter chips and "Everyone's requests" (styles/requests.css), linked by
 *   the page (views/catalog/MyRequestsView.tsx).
 * - lumen-player.css: the player's controls (styles/player-controls.css), linked with its file
 *   (views/player/lazyPlayer.tsx). What every page needs of the player (the stock OSD hidden, the loading screen) stays
 *   in lumen.css (styles/player.css).
 * - lumen-segments.css: the player's Skip button and next-episode card (styles/segments.css), linked with their file
 *   (views/player/lazySegments.tsx).
 * - lumen-trailerinfo.css: the Trailer section of a title's Media info (styles/trailerinfo.css), linked with its file
 *   (views/trailerInfo/lazyTrailerInfo.ts).
 * - lumen-compare.css: "Compare with original" (styles/compare.css), linked with its file
 *   (views/compare/lazyCompare.ts); the settings page has it in its own bundle.
 * - lumen-profile.css: the profile page and the settings pages' frame (styles/profile.css), linked with their file
 *   (views/profile/lazyProfile.tsx). The notifications toggle and Quick Connect's approve page, which share a little
 *   of its look, carry those rules in their own sheets.
 * - lumen-stock.css: jellyfin-web's sign-in, settings and admin pages' controls, and its dialogs and menus on every
 *   page (styles/stock.css), while "Restyle Jellyfin's sign-in, settings and Dashboard pages" is on.
 * - lumen-dashboard.css: the admin pages' own look (styles/dashboard.css), on those pages only.
 * The inline guard links the last two (veil/skin.ts).
 */
export default defineConfig({
  build: {
    outDir: 'dist',
    emptyOutDir: false,
    target,
    rollupOptions: {
      input: {
        'lumen-stock': 'src/styles/stock.css',
        'lumen-dashboard': 'src/styles/dashboard.css',
        'lumen-secondary': 'src/styles/secondary.css',
        'lumen-charts': 'src/styles/charts.css',
        'lumen-quickconnect': 'src/styles/quickconnect.css',
        'lumen-push': 'src/styles/push.css',
        'lumen-requests': 'src/styles/requests.css',
        'lumen-player': 'src/styles/player-controls.css',
        'lumen-segments': 'src/styles/segments.css',
        'lumen-trailerinfo': 'src/styles/trailerinfo.css',
        'lumen-compare': 'src/styles/compare.css',
        'lumen-profile': 'src/styles/profile.css',
      },
      output: { assetFileNames: '[name][extname]' },
    },
  },
});
