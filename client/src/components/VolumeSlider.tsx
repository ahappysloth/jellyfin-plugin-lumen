import type { ComponentProps } from 'preact';
import type { Layout } from '../compat/jellyfin';
import type { PlaybackManager, Player } from '../compat/playbackManager';

/** Only the full desktop player uses wheel steps. Sliders keep their one-point precision. */
export function playerVolumeWheel(layout: Layout, manager: PlaybackManager, player: Player) {
  if (layout !== 'desktop' || player.isLocalPlayer === false) return;
  return (e: WheelEvent) => {
    // Jellyfin listens on document. Keep it from adding another step or changing volume as a menu scrolls.
    e.stopPropagation();
    if (
      e.defaultPrevented ||
      e.ctrlKey ||
      e.metaKey ||
      Math.abs(e.deltaY) <= Math.abs(e.deltaX) ||
      (e.target as Element).closest('.lmn-panel, .lmn-player-info') ||
      document.querySelector('.dialogContainer .dialog.opened')
    )
      return;
    e.preventDefault();
    try {
      // Wheel events can arrive faster than the player's UI refreshes.
      const level = manager.getVolume(player) + (e.deltaY < 0 ? 5 : -5);
      manager.setVolume(Math.max(0, Math.min(100, level)), player);
    } catch {
      // The player may have closed or have no software volume control.
    }
  };
}

/** The keys a range input handles itself. */
const SLIDER_KEYS = ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End', 'PageUp', 'PageDown'];

interface Props {
  class?: string;
  label: string;
  level: number;
  tv?: boolean;
  onPointerDown: ComponentProps<'input'>['onPointerDown'];
  onInput: ComponentProps<'input'>['onInput'];
}

export function VolumeSlider({ class: className, label, level, tv, onPointerDown, onInput }: Props) {
  return (
    <input
      class={`lmn-volume-slider ${className ?? ''}`}
      type="range"
      min={0}
      max={100}
      step={1}
      value={level}
      aria-label={label}
      aria-valuetext={`${level}%`}
      style={{ '--lmn-fill': `${level}%` }}
      onPointerDown={onPointerDown}
      onKeyDown={(e) => {
        // The slider's own keys are the slider's: jellyfin-web's shortcuts would also seek (arrows left and right,
        // Home, End), skip chapters (Page Up and Down) or change the volume a second time (arrows up and down). In
        // the TV layout up and down stay jellyfin-web's, which moves focus with them (and keeps them from the slider).
        if (!SLIDER_KEYS.includes(e.key) || (tv && (e.key === 'ArrowUp' || e.key === 'ArrowDown'))) return;
        e.stopPropagation();
      }}
      onInput={onInput}
    />
  );
}

export function TrailerVolumePopup({
  level,
  onChange,
}: {
  level: number;
  onChange: (level: number) => void;
}) {
  return (
    <span class="lmn-trailer-volume__popup">
      <span class="lmn-pill">
        <VolumeSlider
          label="Trailer volume"
          level={level}
          onPointerDown={(e) => e.stopPropagation()}
          onInput={(e) => onChange(e.currentTarget.valueAsNumber)}
        />
        <span aria-hidden="true">{level}%</span>
      </span>
    </span>
  );
}
