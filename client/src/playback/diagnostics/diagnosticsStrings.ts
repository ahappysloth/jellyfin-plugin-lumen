/** The playback diagnostics' own strings (see strings.ts): they download with its file, not at startup. */
export const diagnosticsStrings = {
  title: 'Playback problem',
  details: 'Details',
  copy: 'Copy details',
  copied: 'copied',
  copyDone: 'Copied',
  copyFailed: "Couldn't copy",
  close: 'Close',
  converted: 'converted',
  on: 'on',
  off: 'off',
  yes: 'yes',
  no: 'no',
  unknown: 'unknown',
  kinds: {
    decoder: "This device's decoder failed",
    unsupported: "The browser couldn't open this stream",
    network: 'The stream stopped downloading',
    stall: 'Playback stopped moving, with no error reported',
    player: 'The player reported an error',
  },
  /** What it means, in the dialog. */
  help: {
    decoder:
      'The stream arrived, but this browser could not decode it. The file itself may be fine: other devices may play it.',
    unsupported:
      "The browser refused the stream. It may not support this format, or the server didn't send the file.",
    network: 'The connection to the server dropped or the server answered with an error.',
    stall: 'No decoder error was reported. A slow server, conversion or connection can also cause this.',
    player: "Jellyfin's player reported a problem it didn't explain further.",
  },
  /** Added for a file the server may convert, when nothing else was tried. */
  tryConversion:
    'To have the server convert the video, choose a quality below this file’s bitrate in Settings → Playback, then play it again.',
  outcomes: {
    checking: 'checking',
    retrying: 'another stream was requested and has not started yet',
    recovered: 'another stream is playing',
    resumed: 'playback continued on the same stream',
    notRetried: 'no further stream was tried',
    gaveUp: 'playback ended',
  },
  stalled: 'Playback has stopped moving.',
  failed: 'Playback ran into a problem.',
  lastProblem: 'Problem',
  result: 'Result',
  reportTitle: 'Playback report',
  time: 'Time',
  position: 'Position',
  beforeFirstFrame: 'before the first frame',
  method: 'Method',
  file: 'File',
  subtitles: 'Subtitles',
  sent: 'Server sends',
  claimed: 'Browser says it can play this video',
  canConvert: 'Server can convert it',
} as const;
