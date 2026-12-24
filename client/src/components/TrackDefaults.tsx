import { useEffect, useState } from 'preact/hooks';
import type { JellyfinApiClient } from '../compat/jellyfin';
import { Dropdown, type DropdownOption } from './Dropdown';
import { toggleOnEnter } from './toggleOnEnter';

export interface Tracks {
  Audio?: string | null;
  Subtitles?: string | null;
  RememberAudio: boolean;
}
export type Languages = DropdownOption<string>[];

export async function languages(client: JellyfinApiClient): Promise<Languages> {
  const cultures = (await client.ajax({
    type: 'GET',
    url: client.getUrl('Localization/Cultures'),
    dataType: 'json',
  })) as { DisplayName: string; ThreeLetterISOLanguageName?: string }[];
  const choices = new Map<string, string>();
  for (const culture of cultures) {
    const code = culture.ThreeLetterISOLanguageName;
    if (code && !choices.has(code)) choices.set(code, culture.DisplayName);
  }
  if (!choices.size) throw new Error('No language list');
  const list = Array.from(choices, ([value, label]) => ({ value, label }));
  // Keep English within one D-pad step of the file default, ahead of Jellyfin's full list.
  const english = list.findIndex((choice) => choice.value === 'eng');
  if (english > 0) list.unshift(...list.splice(english, 1));
  return list;
}

export function TrackFields({
  tracks,
  options,
  update,
  disabled,
}: {
  tracks: Tracks;
  options: Languages;
  update: (tracks: Tracks) => void;
  disabled?: boolean;
}) {
  const picker = (field: 'Audio' | 'Subtitles') => {
    const choices: Languages =
      field === 'Audio'
        ? [{ value: 'default', label: 'File default' }, ...options]
        : [{ value: 'off', label: 'Off' }, { value: 'default', label: 'Jellyfin default' }, ...options];
    const code = tracks[field] ?? '';
    if (!choices.some((o) => o.value === code))
      choices.unshift({ value: code, label: 'Custom (Jellyfin)', disabled: true });
    return (
      <Dropdown
        label={field}
        value={code}
        options={choices}
        disabled={disabled}
        onChange={(value) => update({ ...tracks, [field]: value })}
      />
    );
  };
  return (
    <>
      {picker('Audio')}
      {picker('Subtitles')}
    </>
  );
}

export function PersonalTracks({ client, userId }: { client: JellyfinApiClient; userId: string }) {
  const [options, setOptions] = useState<Languages>([]);
  const [saved, setSaved] = useState<Tracks>();
  const [tracks, setTracks] = useState<Tracks>();
  const [busy, setBusy] = useState(false);
  const [status, setStatus] = useState('');
  const [attempt, retry] = useState(0);
  const url = client.getUrl('Lumen/Tracks');
  useEffect(() => {
    let active = true;
    void Promise.all([languages(client).catch(() => []), client.ajax({ type: 'GET', url, dataType: 'json' })])
      .then(([list, current]) => {
        if (!active) return;
        setOptions(list);
        if (!list.length) setStatus('Language list unavailable. Reopen your profile to retry.');
        setSaved(current as Tracks);
        setTracks(current as Tracks);
      })
      .catch(() => {
        if (active) setStatus('Couldn’t load your audio and subtitle settings.');
      });
    return () => {
      active = false;
    };
  }, [attempt, userId]);
  if (!tracks || !saved)
    return status ? (
      <div role="alert">
        {status}{' '}
        <button
          class="lmn-button lmn-button--secondary"
          onClick={() => {
            setStatus('');
            retry(attempt + 1);
          }}
        >
          Retry
        </button>
      </div>
    ) : null;
  const changes = {
    Audio: tracks.Audio !== saved.Audio ? tracks.Audio : undefined,
    Subtitles: tracks.Subtitles !== saved.Subtitles ? tracks.Subtitles : undefined,
    RememberAudio: tracks.RememberAudio !== saved.RememberAudio ? tracks.RememberAudio : undefined,
  };
  const update = (next: Tracks) => {
    setStatus('');
    setTracks(next);
  };
  const save = async () => {
    if (client.getCurrentUserId() !== userId || busy) return;
    setBusy(true);
    setStatus('');
    try {
      await client.ajax({
        type: 'POST',
        url,
        contentType: 'application/json',
        data: JSON.stringify(changes),
      });
      setSaved(tracks);
      setStatus('Defaults saved for this profile.');
    } catch {
      setStatus('Couldn’t save your defaults. Check your account permissions and try again.');
    } finally {
      setBusy(false);
    }
  };
  return (
    <section aria-label="Audio and subtitles">
      <h2 class="lmn-profile__group-title">Audio and subtitles</h2>
      <div class="lmn-profile__list lmn-profile__tracks">
        <div class="lmn-profile__pickers">
          <TrackFields tracks={tracks} options={options} update={update} disabled={busy} />
        </div>
        <label class="lmn-profile__switch">
          <input
            type="checkbox"
            onKeyDown={toggleOnEnter}
            role="switch"
            checked={tracks.RememberAudio}
            disabled={busy}
            onChange={() => update({ ...tracks, RememberAudio: !tracks.RememberAudio })}
          />
          Remember audio choices
        </label>
        <p class="lmn-profile__hint">
          Turn this off to prefer your audio language over past choices. Setting subtitles to Off hides them
          until you select a track in the player.
        </p>
        <div class="lmn-profile__actions">
          <button
            type="button"
            class="lmn-button lmn-button--secondary"
            disabled={busy || !Object.values(changes).some((value) => value !== undefined)}
            onClick={() => void save()}
          >
            {busy ? 'Saving…' : 'Save defaults'}
          </button>
          <span role="status">{status}</span>
        </div>
      </div>
    </section>
  );
}
