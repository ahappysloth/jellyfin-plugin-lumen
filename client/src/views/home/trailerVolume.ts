import { useState } from 'preact/hooks';

// Keep the last audible level across previews on this visit. Each page still decides whether to start muted.
let lastVolume = 100;

export function useTrailerVolume() {
  const [volume, setLevel] = useState(lastVolume);
  const setVolume = (level: number): void => {
    lastVolume = level;
    setLevel(level);
  };
  return { volume, setVolume };
}
