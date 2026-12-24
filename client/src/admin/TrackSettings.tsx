import { useEffect, useState } from 'preact/hooks';
import { TrackFields, type Languages } from '../components/TrackDefaults';
import { isResponse, type AdminApi, type LumenConfig } from './adminApi';
import { Card, Switch } from './controls';

export function TrackSettings({
  api,
  config,
  update,
  confirm,
  disabled,
}: {
  api: AdminApi;
  config: LumenConfig;
  update: (patch: Partial<LumenConfig>) => void;
  confirm: (message: string) => boolean;
  disabled: boolean;
}) {
  const [options, setOptions] = useState<Languages>();
  const [applying, setApplying] = useState(false);
  const [message, setMessage] = useState('');
  const enabled = config.SeedTrackDefaults ?? false;
  useEffect(() => {
    if (!enabled) return;
    let active = true;
    void api
      .languages()
      .then((list) => {
        if (active) setOptions(list);
      })
      .catch(() => {
        if (active) setOptions([]);
      });
    return () => {
      active = false;
    };
  }, [enabled]);
  useEffect(() => setMessage(''), [config]);
  const tracks = {
    Audio: config.DefaultAudio ?? 'eng',
    Subtitles: config.DefaultSubtitles ?? 'off',
    RememberAudio: config.RememberAudio ?? true,
  };
  const apply = async () => {
    if (
      !confirm(
        'Replace audio and subtitle preferences for every existing account, including yours? People can change them again in their profile.',
      )
    )
      return;
    setApplying(true);
    setMessage('');
    try {
      const { Updated } = await api.applyTracks(config.ConfigVersion);
      setMessage(`Updated ${Updated} ${Updated === 1 ? 'account' : 'accounts'}.`);
    } catch (error) {
      setMessage(
        isResponse(error) && error.status === 409
          ? 'Settings changed. No accounts were updated. Reload settings and try again.'
          : 'Couldn’t finish applying defaults. Some accounts may have changed. Reload settings and try again.',
      );
    } finally {
      setApplying(false);
    }
  };
  return (
    <Card
      title="Audio and subtitles"
      intro="Choose starting preferences for new Jellyfin accounts. Everyone can change their own defaults in their profile."
    >
      <Switch
        label="Set defaults for new accounts"
        checked={enabled}
        onChange={(v) => update({ SeedTrackDefaults: v })}
      />
      {enabled && (
        <>
          {!options ? (
            <p>Loading languages…</p>
          ) : !options.length ? (
            <p role="alert">Couldn’t load languages. Reload settings to try again.</p>
          ) : (
            <div class="lmna-grid" style={{ marginBottom: '14px' }}>
              <TrackFields
                options={options}
                tracks={tracks}
                update={(value) => update({ DefaultAudio: value.Audio, DefaultSubtitles: value.Subtitles })}
                disabled={applying}
              />
            </div>
          )}
          <Switch
            label="Remember audio choices"
            hint="Remembered tracks can take priority over the preferred language."
            checked={tracks.RememberAudio}
            onChange={(v) => update({ RememberAudio: v })}
          />
          <p>
            Save settings first. Applying these defaults replaces existing accounts’ audio and subtitle
            preferences once. Media files stay unchanged.
          </p>
          <div class="lmna-row">
            <button
              type="button"
              class="lmna-btn"
              disabled={disabled || !config.Enabled || !options?.length || applying}
              onClick={() => void apply()}
            >
              {applying ? 'Applying…' : 'Apply to existing accounts'}
            </button>
            <span role="status">{message}</span>
          </div>
        </>
      )}
    </Card>
  );
}
