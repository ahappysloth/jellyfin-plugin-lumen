import type { ComponentProps } from 'preact';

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
