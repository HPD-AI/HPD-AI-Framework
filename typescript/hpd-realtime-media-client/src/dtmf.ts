// Hand-written runtime: RFC 4733 digits through the browser's RTCDTMFSender. The generator copies this file unchanged.
import { RealtimeMediaError } from './http.js';

/** The DTMF characters `RTCDTMFSender.insertDTMF` accepts: digits, `*`, `#`, A-D, and `,` for a two-second pause. */
const DtmfTones = /^[0-9A-Da-d#*,]+$/;

/** Refuses tones and durations the browser would not play, before anything touches it. */
export function checkDtmf(tones: string, durationMs: number, gapMs: number): void {
  if (typeof tones !== 'string' || !DtmfTones.test(tones)) {
    throw new RangeError('DTMF tones are 0-9, *, #, A-D, and , (a two-second pause).');
  }
  if (!(durationMs >= 40 && durationMs <= 6000)) {
    throw new RangeError('A DTMF tone lasts from 40 to 6000 ms.');
  }
  if (!(gapMs >= 30)) {
    throw new RangeError('The gap between DTMF tones is at least 30 ms.');
  }
}

/** Plays the tones and resolves when the sender's buffer runs out. */
export function playDtmf(dtmf: RTCDTMFSender | null, tones: string, durationMs: number, gapMs: number): Promise<void> {
  if (!dtmf) {
    throw new RealtimeMediaError('dtmf_unavailable', 'The call has no audio sender with DTMF; it only receives, or the browser lacks RTCDTMFSender.');
  }
  if (!dtmf.canInsertDTMF) {
    throw new RealtimeMediaError('dtmf_unavailable', 'The browser cannot send DTMF on this call: telephone-event was not negotiated or the call is not sending.');
  }

  return new Promise<void>((resolve, reject) => {
    // The sender reports each tone as it starts and an empty tone when its buffer runs out.
    const pauses = (tones.match(/,/g) ?? []).length;
    const expected = (tones.length - pauses) * (durationMs + gapMs) + pauses * 2000;
    const timer = setTimeout(done, expected + 2000);
    function done() {
      clearTimeout(timer);
      dtmf!.removeEventListener('tonechange', changed);
      resolve();
    }
    function changed(event: Event) {
      if ((event as RTCDTMFToneChangeEvent).tone === '') done();
    }
    dtmf.addEventListener('tonechange', changed);
    try {
      dtmf.insertDTMF(tones, durationMs, gapMs);
    } catch (error) {
      clearTimeout(timer);
      dtmf.removeEventListener('tonechange', changed);
      reject(new RealtimeMediaError('dtmf_unavailable', `The browser refused the DTMF tones: ${String(error)}`));
    }
  });
}
