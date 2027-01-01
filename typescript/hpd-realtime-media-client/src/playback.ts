// Hand-written runtime: the elements that play the server's media. The generator copies this file unchanged.
import type { PlaybackState, RealtimeCallOptions } from './types.js';

/** The server's live tracks. */
export interface RemoteTracks {
  audio: MediaStreamTrack | null;
  video: MediaStreamTrack | null;
  screen: MediaStreamTrack | null;
  screenAudio: MediaStreamTrack | null;
}

/** One element and the stream it plays, kept while the tracks in it change, so a change of picture never cuts the voice. */
class Output {
  private stream: MediaStream | null = null;

  constructor(readonly element: HTMLMediaElement) {}

  /** Puts exactly these tracks in the element; true when something changed and there is something to play. */
  set(tracks: MediaStreamTrack[]): boolean {
    if (tracks.length === 0) {
      const had = this.stream !== null;
      this.stream = null;
      if (had) {
        this.element.srcObject = null;
      }
      return false;
    }
    if (!this.stream) {
      this.stream = new MediaStream(tracks);
      this.element.srcObject = this.stream;
      return true;
    }
    let changed = false;
    for (const old of this.stream.getTracks()) {
      if (!tracks.includes(old)) {
        this.stream.removeTrack(old);
        changed = true;
      }
    }
    for (const track of tracks) {
      if (!this.stream.getTracks().includes(track)) {
        this.stream.addTrack(track);
        changed = true;
      }
    }
    return changed;
  }

  get playing(): boolean {
    return this.stream !== null;
  }
}

/** Puts the remote tracks in the right elements, and reports when the browser will not play them. */
export class Playback {
  private voice: Output | null = null;
  private screen: Output | null = null;
  private screenSound: Output | null = null;
  private hidden: HTMLAudioElement | null = null;
  private readonly blocked = new Set<Output>();
  private state: PlaybackState | null = null;
  // Nothing is received to be heard, so the voice's element is muted.
  private silent: boolean;

  constructor(private readonly options: RealtimeCallOptions, private readonly report: (state: PlaybackState) => void) {
    this.silent = options.receiveAudio === false;
  }

  /** Follows whether the server's voice is received. Only a mute of this client's own is taken back. */
  setSilent(silent: boolean): void {
    if (silent === this.silent) {
      return;
    }
    this.silent = silent;
    if (!this.voice) {
      return;
    }
    this.voice.element.muted = silent;
    // A browser that would not play it with sound says so now.
    if (!silent && this.voice.playing) {
      void this.play(this.voice);
    }
  }

  update(tracks: RemoteTracks): void {
    if ((this.options.playback ?? true) === false) {
      return;
    }
    const video = this.options.videoElement;
    const voiceTracks = [tracks.audio, video ? tracks.video : null].filter((track): track is MediaStreamTrack => track !== null);
    if (voiceTracks.length > 0) {
      this.voice ??= this.createVoice();
    }
    if (tracks.screen && this.options.screenElement) {
      this.screen ??= this.prepare(this.options.screenElement, true);
    }
    if (tracks.screenAudio) {
      this.screenSound ??= this.createScreenSound();
    }
    this.apply(this.voice, voiceTracks);
    this.apply(this.screen, tracks.screen ? [tracks.screen] : []);
    this.apply(this.screenSound, tracks.screenAudio ? [tracks.screenAudio] : []);
  }

  /** The page's element this client plays a picture in, if there is one. */
  elementFor(kind: 'video' | 'screen'): HTMLVideoElement | null {
    if ((this.options.playback ?? true) === false) {
      return null;
    }
    return (kind === 'video' ? this.options.videoElement : this.options.screenElement) ?? null;
  }

  /** Plays every element that has something to play; call it from a click when playback is `blocked`. */
  async start(): Promise<void> {
    // Every play() is called before the first wait, so each one is inside the click.
    const outputs = [this.voice, this.screen, this.screenSound];
    await Promise.all(outputs.filter((output): output is Output => !!output?.playing).map(output => this.play(output)));
  }

  release(): void {
    this.voice?.set([]);
    this.screen?.set([]);
    this.screenSound?.set([]);
    this.hidden?.remove();
    this.screenSound?.element.remove();
  }

  private createVoice(): Output | null {
    const silent = this.silent;
    if (this.options.videoElement) {
      return this.prepare(this.options.videoElement, silent);
    }
    const playback = this.options.playback ?? true;
    if (typeof playback === 'object') {
      return this.prepare(playback, silent);
    }
    // Chrome feeds remote WebRTC audio into Web Audio only while a media element plays it.
    this.hidden = this.createAudioElement();
    return this.hidden && this.prepare(this.hidden, silent);
  }

  /**
   * The screen's sound plays in an element of its own, so that a browser that blocks sound does not block the picture too.
   * Whether the voice is received says nothing of it, so it is never muted here.
   */
  private createScreenSound(): Output | null {
    const element = this.createAudioElement();
    return element && this.prepare(element, false);
  }

  private createAudioElement(): HTMLAudioElement | null {
    if (typeof document === 'undefined') {
      return null;
    }
    const element = document.createElement('audio');
    element.style.display = 'none';
    document.body.appendChild(element);
    return element;
  }

  private prepare(element: HTMLMediaElement, muted: boolean): Output {
    element.autoplay = true;
    if ('playsInline' in element) {
      (element as HTMLVideoElement).playsInline = true;
    }
    // An element with nothing to say is muted, so no browser blocks it.
    if (muted) {
      element.muted = true;
    }
    return new Output(element);
  }

  private apply(output: Output | null, tracks: MediaStreamTrack[]): void {
    if (!output) {
      return;
    }
    if (output.set(tracks)) {
      void this.play(output);
    } else if (!output.playing) {
      this.blocked.delete(output);
    }
  }

  private async play(output: Output): Promise<void> {
    try {
      await output.element.play?.();
    } catch (error) {
      // Only the autoplay policy is for the page to solve; an AbortError means the source changed meanwhile.
      if ((error as { name?: string } | null)?.name === 'NotAllowedError') {
        this.blocked.add(output);
        this.announce('blocked');
      }
      return;
    }
    this.blocked.delete(output);
    if (this.blocked.size === 0) {
      this.announce('playing');
    }
  }

  private announce(state: PlaybackState): void {
    if (state !== this.state) {
      this.state = state;
      this.report(state);
    }
  }
}
